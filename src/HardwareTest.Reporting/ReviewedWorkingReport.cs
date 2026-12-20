using System.Security.Cryptography;
using HardwareTest.Core.Reporting;
using HardwareTest.Core.Runs;

namespace HardwareTest.Core.Credentials;

/// <summary>Immutable identity of the working PDF shown and the saved inputs used to recompile it.</summary>
public sealed class ReviewedWorkingReport
{
    private readonly byte[] _renderHash;
    private readonly string _kind;
    private readonly byte[] _runHash;
    private readonly byte[] _pdfHash;
    private readonly long _length;

    public string RunId { get; }
    public string Path { get; }

    public ReviewedWorkingReport(RunEvidenceSnapshot evidence, string kind, string path,
        ReadOnlySpan<byte> pdfHash, long length)
    {
        RunId = evidence.Run.RunId;
        _kind = kind;
        Path = path;
        // Include generation metadata as well as the rendered run fields. Even a
        // byte-identical PDF must be reviewed again if the saved revision changed.
        _runHash = SHA256.HashData(evidence.Json);
        _renderHash = SHA256.HashData(ReportRevisions.RenderedEvidenceIdentity(evidence.Run));
        _pdfHash = pdfHash.ToArray();
        _length = length;
    }

    // Regeneration retires the previous filename. Only follow the selected
    // run and kind, never the default kind or the most recent issued copy.
    public async Task<(string Path, TestRunRecord Run)> ResolveRefreshAsync(
        IRunStore store, IReportService reports, CancellationToken token)
    {
        var current = await store.LoadAsync(RunId, token).ConfigureAwait(false);
        if (current is null || current.RunId != RunId || current.IsSchemaReadOnly || current.IsDiagnosticSelection)
            throw new InvalidDataException("The selected run is no longer available for signing.");
        var path = ReportAttestationService.ResolveWorkingPdfPath(current, _kind)
            ?? throw new InvalidDataException("Regenerate the working report in Results before signing.");

        // A save can leave the PDF behind the run data, even after a filename
        // rotation. The run can also revert to the original values while a
        // different generation remains on disk. Rebuild on either change.
        if (!ReportAttestationService.PathEquals(path, Path)
            || !_renderHash.AsSpan().SequenceEqual(SHA256.HashData(ReportRevisions.RenderedEvidenceIdentity(current))))
        {
            var generated = await reports.GenerateReportsAsync(current, [_kind], cancellationToken: token).ConfigureAwait(false);
            path = generated.Single(r => ReportArtifactRoles.IsWorking(r.Role)
                && string.Equals(r.Kind, _kind, StringComparison.OrdinalIgnoreCase)).PdfPath;
        }
        return (path, current);
    }

    public bool MatchesRefresh(TestRunRecord expected, RunEvidenceSnapshot? working, string kind)
        => working is not null && working.Run.RunId == RunId
            && string.Equals(kind, _kind, StringComparison.OrdinalIgnoreCase)
            && ReportRevisions.SameRenderedEvidence(expected, working.Run);

    public async Task<bool> IsCurrentAsync(IRunStore store, string runId, string kind, CancellationToken token)
    {
        if (runId != RunId) return false;
        try
        {
            var current = await store.LoadEvidenceSnapshotAsync(runId, token).ConfigureAwait(false);
            return Matches(current, kind, token);
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    internal bool Matches(RunEvidenceSnapshot? evidence, string kind, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (evidence is null || evidence.Run.RunId != RunId
            || !string.Equals(kind, _kind, StringComparison.OrdinalIgnoreCase)
            || !ReportAttestationService.PathEquals(ReportAttestationService.ResolveWorkingPdfPath(evidence.Run, kind), Path)
            || !_runHash.AsSpan().SequenceEqual(SHA256.HashData(evidence.Json)))
        {
            return false;
        }

        try
        {
            return RunEvidenceFiles.MatchesWorkingPdf(evidence.Run, Path, _length, _pdfHash, token);
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException)
        {
            return false;
        }
    }
}
