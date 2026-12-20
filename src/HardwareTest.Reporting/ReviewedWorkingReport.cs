using System.Security.Cryptography;
using HardwareTest.Core.Runs;

namespace HardwareTest.Core.Credentials;

/// <summary>Immutable identity of the working PDF shown and the saved inputs used to recompile it.</summary>
public sealed class ReviewedWorkingReport
{
    private readonly string _runId;
    private readonly string _kind;
    private readonly byte[] _runHash;
    private readonly byte[] _pdfHash;
    private readonly long _length;

    public string Path { get; }

    public ReviewedWorkingReport(RunEvidenceSnapshot evidence, string kind, string path,
        ReadOnlySpan<byte> pdfHash, long length)
    {
        _runId = evidence.Run.RunId;
        _kind = kind;
        Path = path;
        // Include generation metadata as well as the rendered run fields. Even a
        // byte-identical PDF must be reviewed again if the saved revision changed.
        _runHash = SHA256.HashData(evidence.Json);
        _pdfHash = pdfHash.ToArray();
        _length = length;
    }

    public async Task<bool> IsCurrentAsync(IRunStore store, string runId, string kind, CancellationToken token)
    {
        if (runId != _runId) return false;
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
        if (evidence is null || evidence.Run.RunId != _runId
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
