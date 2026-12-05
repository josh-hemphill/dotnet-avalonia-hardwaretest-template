using System.Globalization;
using System.Text;
using System.Text.Json;
using HardwareTest.Core.Credentials;
using HardwareTest.Core.IO;
using HardwareTest.Core.Runs;
using HardwareTest.Core.Serialization;
using HardwareTest.Core.Settings;
using Serilog;
using TypstInterop;

namespace HardwareTest.Core.Reporting;

public interface IReportService
{
    Task<string> GeneratePdfAsync(TestRunRecord run, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<RunReportArtifact>> GenerateReportsAsync(
        TestRunRecord run,
        IReadOnlyList<string> kinds,
        DutHistoryReport? history = null,
        CancellationToken cancellationToken = default,
        ReportAttestation? compileIdentity = null);
    Task<string> GenerateSuitePdfAsync(SuiteRunRecord suiteRun, CancellationToken cancellationToken = default);
    Task<byte[]> CompileTemplateAsync(TestRunRecord run, CancellationToken cancellationToken = default);
    /// Compiles one kind with an optional overlay and does not write run files or invalidate stamps.
    Task<byte[]> CompileReportAsync(
        TestRunRecord run,
        string kind,
        CancellationToken cancellationToken = default,
        ReportAttestation? compileIdentity = null);
}

/// Compiles Typst templates to PDF and writes them beside run folders.
public sealed class TypstReportService(
    IRunStore runStore,
    AppSettings settings,
    ISuiteRunStore? suiteRunStore = null,
    ILogger? logger = null) : IReportService, IDisposable
{
    private readonly IRunStore _runStore = runStore;
    private readonly ISuiteRunStore? _suiteRunStore = suiteRunStore;
    private readonly AppSettings _settings = settings;
    private readonly Lazy<TypstCompiler> _compiler = new(() => new TypstCompiler());
    private readonly ILogger _logger = logger ?? Log.ForContext<TypstReportService>();
    private bool _disposed;

    public async Task<string> GeneratePdfAsync(TestRunRecord run, CancellationToken cancellationToken = default)
    {
        var artifacts = await GenerateReportsAsync(run, [ReportKinds.Status], history: null, cancellationToken)
            .ConfigureAwait(false);
        return artifacts.Single(a => string.Equals(a.Kind, ReportKinds.Status, StringComparison.OrdinalIgnoreCase)).PdfPath;
    }

    public Task<IReadOnlyList<RunReportArtifact>> GenerateReportsAsync(
        TestRunRecord run,
        IReadOnlyList<string> kinds,
        DutHistoryReport? history = null,
        CancellationToken cancellationToken = default,
        ReportAttestation? compileIdentity = null)
        => GenerateReportsAsync(run, kinds, history, compileIdentity, useSuiteAggregate: false, cancellationToken);

    private async Task<IReadOnlyList<RunReportArtifact>> GenerateReportsAsync(
        TestRunRecord run, IReadOnlyList<string> kinds, DutHistoryReport? history, ReportAttestation? compileIdentity,
        bool useSuiteAggregate, CancellationToken cancellationToken)
    {
        ReportAttestationService.RequireReportWritable(run, _runStore.GetRunDirectory(run.RunId));
        using var operation = await ReportRevisions.LockAsync(_runStore.GetRunDirectory(run.RunId), cancellationToken).ConfigureAwait(false);
        var (candidate, baseline) = await ReportRevisions.CaptureInputsAsync(run, _runStore, cancellationToken).ConfigureAwait(false);
        if (useSuiteAggregate)
        {
            candidate = ReportRevisions.Clone(run);
            if (baseline is not null) ReportRevisions.MergeHistory(candidate, baseline.Run);
        }
        ReportAttestationService.RequireCompletedAttempt(candidate);
        var normalized = NormalizeKinds(kinds);
        var artifacts = await GenerateReportsCoreAsync(candidate, normalized, history, compileIdentity, baseline, cancellationToken).ConfigureAwait(false);
        ReportRevisions.PublishHistory(run, candidate);
        return artifacts;
    }

    private async Task<IReadOnlyList<RunReportArtifact>> GenerateReportsCoreAsync(
        TestRunRecord run,
        IReadOnlyList<string> kinds,
        DutHistoryReport? history,
        ReportAttestation? compileIdentity,
        RunEvidenceSnapshot? baseline,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var dir = _runStore.GetRunDirectory(run.RunId);
        ReportAttestationService.RequireReportWritable(run, dir);
        var compiled = new List<(string Kind, string Title, byte[] Pdf)>();
        foreach (var kind in kinds)
        {
            var title = KindTitle(kind);
            var pdfBytes = await Task.Run(
                    () => CompileTemplateCore(run, kind, history, title, cancellationToken, compileIdentity),
                    cancellationToken)
                .ConfigureAwait(false);
            compiled.Add((kind, title, pdfBytes));
        }

        ReportAttestationService.RequireReportWritable(run, dir);
        var artifacts = new List<RunReportArtifact>();
        var now = DateTimeOffset.UtcNow;
        var generation = Guid.NewGuid().ToString("N");
        var saveAttempted = false;
        try
        {
            foreach (var (Kind, Title, Pdf) in compiled)
            {
                var path = Path.Combine(dir, $"{Kind}-working-{generation}.pdf");
                await AtomicFile.WriteAllBytesAsync(path, Pdf, cancellationToken).ConfigureAwait(false);
                artifacts.Add(new RunReportArtifact
                {
                    Kind = Kind,
                    Title = Title,
                    PdfPath = path,
                    GeneratedAt = now,
                    Role = ReportArtifactRoles.Working,
                });
                _logger.Information("Wrote {Kind} PDF for run {RunId} to {Path}", Kind, run.RunId, path);
            }

            MergeGeneratedArtifacts(run, artifacts);
            saveAttempted = true;
            await _runStore.PublishReportEvidenceAsync(run, baseline, kinds, cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            await DiscardUnpublishedReportsAsync(run.RunId, artifacts, saveAttempted).ConfigureAwait(false);
            throw;
        }
        return artifacts;
    }

    private async Task DiscardUnpublishedReportsAsync(string runId, List<RunReportArtifact> artifacts, bool saveAttempted)
    {
        try
        {
            // Read back the committed metadata before deleting files after an ambiguous save failure.
            var persisted = saveAttempted ? await _runStore.LoadAsync(runId, CancellationToken.None).ConfigureAwait(false) : null;
            foreach (var artifact in artifacts)
            {
                if (persisted is null || !ReportAttestationService.RunOwnsPdf(persisted, artifact.PdfPath))
                    File.Delete(artifact.PdfPath);
            }
        }
        catch (Exception ex)
        {
            _logger.Warning(ex, "Could not discard unpublished reports for run {RunId}", runId);
        }
    }

    public async Task<string> GenerateSuitePdfAsync(SuiteRunRecord suiteRun, CancellationToken cancellationToken = default)
    {
        foreach (var child in suiteRun.PlanRuns)
        {
            ReportAttestationService.RequireReportWritable(child, _runStore.GetRunDirectory(child.RunId));
        }
        if (suiteRun.IsSchemaReadOnly)
        {
            var storedVersion = Math.Max(suiteRun.StoredSchemaVersion, suiteRun.SchemaVersion);
            if (storedVersion > SchemaVersions.SuiteRunRecord)
            {
                throw new SchemaReadOnlyException(DocumentSchemaGate.Evaluate(
                    SchemaDocumentTypes.SuiteRunRecord, storedVersion, SchemaVersions.SuiteRunRecord));
            }
            throw new InvalidOperationException("This suite run is read-only; reports cannot be regenerated.");
        }
        DocumentSchemaGate.RequireWritable(SchemaDocumentTypes.SuiteRunRecord, suiteRun.SchemaVersion,
            SchemaVersions.SuiteRunRecord,
            _suiteRunStore is null ? null : Path.Combine(_suiteRunStore.GetSuiteRunDirectory(suiteRun.SuiteRunId), "suite-run.json"));
        if (_suiteRunStore is not null)
        {
            await CurrentDocumentFile.ValidateWriteDestinationAsync(
                Path.Combine(_suiteRunStore.GetSuiteRunDirectory(suiteRun.SuiteRunId), "suite-run.json"),
                AppJsonContext.Default.SuiteRunRecord, SchemaDocumentTypes.SuiteRunRecord, SchemaVersions.SuiteRunRecord,
                cancellationToken).ConfigureAwait(false);
        }
        var aggregate = new TestRunRecord
        {
            SchemaVersion = SchemaVersions.TestRunRecord,
            RunId = suiteRun.SuiteRunId,
            PlanId = suiteRun.SuiteId,
            PlanName = suiteRun.SuiteName,
            StartedAt = suiteRun.StartedAt,
            CompletedAt = suiteRun.CompletedAt,
            Result = suiteRun.Result,
            ErrorMessage = suiteRun.ErrorMessage,
            Samples = [.. suiteRun.PlanRuns.SelectMany(p => p.Samples)],
            Steps = [.. suiteRun.PlanRuns.SelectMany(p => p.Steps)],
        };

        var reports = await GenerateReportsAsync(aggregate, [ReportKinds.Status], history: null, compileIdentity: null,
            useSuiteAggregate: true, cancellationToken).ConfigureAwait(false);
        var path = reports.Single().PdfPath;
        suiteRun.ReportPdfPath = path;
        if (_suiteRunStore is not null)
        {
            await _suiteRunStore.SaveAsync(suiteRun, CancellationToken.None).ConfigureAwait(false);
        }

        return path;
    }

    public Task<byte[]> CompileTemplateAsync(TestRunRecord run, CancellationToken cancellationToken = default)
        => Task.Run(
            () => CompileTemplateCore(
                run,
                ReportKinds.Status,
                history: null,
                KindTitle(ReportKinds.Status),
                cancellationToken),
            cancellationToken);

    public Task<byte[]> CompileReportAsync(
        TestRunRecord run,
        string kind,
        CancellationToken cancellationToken = default,
        ReportAttestation? compileIdentity = null)
    {
        var normalized = NormalizeKinds([kind]);
        var resolved = normalized[0];
        return Task.Run(
            () => CompileTemplateCore(
                run,
                resolved,
                history: null,
                KindTitle(resolved),
                cancellationToken,
                compileIdentity),
            cancellationToken);
    }

    /// Replaces working artifacts for regenerated kinds; issued copies stay frozen.
    private static void MergeGeneratedArtifacts(TestRunRecord run, List<RunReportArtifact> artifacts)
    {
        var generatedKinds = artifacts
            .Select(a => a.Kind)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var merged = run.Reports
            .Where(existing =>
                !ReportArtifactRoles.IsWorking(existing.Role)
                || !generatedKinds.Contains(existing.Kind))
            .ToList();
        merged.AddRange(artifacts);
        run.Reports = merged;
    }

    private static IReadOnlyList<string> NormalizeKinds(IReadOnlyList<string> kinds)
    {
        if (kinds.Count == 0)
        {
            return [ReportKinds.Status];
        }

        var list = new List<string>();
        foreach (var raw in kinds)
        {
            if (string.IsNullOrWhiteSpace(raw))
            {
                continue;
            }

            var kind = raw.Trim().ToLowerInvariant();
            if (!ReportTemplateSnapshot.IsKindId(kind)) throw new InvalidDataException($"Invalid report kind '{raw}'.");
            if (!list.Contains(kind, StringComparer.OrdinalIgnoreCase))
            {
                list.Add(kind);
            }
        }

        return list.Count == 0 ? [ReportKinds.Status] : list;
    }

    private string ResolveTemplateName(string kind)
    {
        if (string.Equals(kind, ReportKinds.Certification, StringComparison.OrdinalIgnoreCase))
        {
            return "certification-report.typ";
        }

        // Honor ReportTemplateName including the default (test-report.typ) so a
        // {DataDirectory}/reports/ override of that filename wins.
        if (!string.IsNullOrWhiteSpace(_settings.ReportTemplateName))
        {
            return _settings.ReportTemplateName.Trim();
        }

        return "test-report.typ";
    }

    private static string KindTitle(string kind) => ReportKinds.Title(kind);

    private byte[] CompileTemplateCore(
        TestRunRecord run,
        string kind,
        DutHistoryReport? history,
        string title,
        CancellationToken cancellationToken,
        ReportAttestation? compileIdentity = null)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var assets = run.ReportTemplates.TryGetValue(kind, out var template)
            ? ReportTemplateSnapshot.Read(_runStore.GetRunDirectory(run.RunId), kind, template, cancellationToken)
            : kind is ReportKinds.Status or ReportKinds.Certification
                ? TypstReportAssets.Load(ResolveTemplateName(kind), _settings.DataDirectory, cancellationToken)
                : throw new InvalidDataException($"Report kind '{kind}' has no saved Typst template.");
        var snapshot = JsonSerializer.Deserialize(
            JsonSerializer.Serialize(run, AppJsonContext.Default.TestRunRecord),
            AppJsonContext.Default.TestRunRecord)
            ?? throw new InvalidOperationException("Could not snapshot the run for Typst.");
        _ = snapshot.Attestations.RemoveAll(a =>
            string.Equals(a.ReportKind, kind, StringComparison.OrdinalIgnoreCase));
        var resultJson = JsonSerializer.Serialize(snapshot, AppJsonContext.Default.TestRunRecord);
        var includePlots = _settings.EmbedPlotsInReport && run.Samples.Count > 0;
        var includeHistory = string.Equals(kind, ReportKinds.Status, StringComparison.OrdinalIgnoreCase)
                             && history is not null
                             && !string.IsNullOrWhiteSpace(history.OperatorSummary);
        return CompileOnce(assets, run, resultJson, includePlots, includeHistory, history, title, kind, compileIdentity, cancellationToken);
    }

    private byte[] CompileOnce(
        TypstReportAssets assets,
        TestRunRecord run,
        string resultJson,
        bool includePlots,
        bool includeHistory,
        DutHistoryReport? history,
        string title,
        string kind,
        ReportAttestation? compileIdentity,
        CancellationToken cancellationToken)
    {
        var historySummary = includeHistory ? history!.OperatorSummary : string.Empty;
        var historySeverity = includeHistory ? history!.OverallSeverity.ToString() : string.Empty;
        var historyMetrics = includeHistory ? FormatHistoryMetrics(history!) : string.Empty;
        var operatorName = string.IsNullOrWhiteSpace(run.OperatorName) ? "n/a" : run.OperatorName;
        var attestation = compileIdentity is not null
            && string.Equals(compileIdentity.ReportKind, kind, StringComparison.OrdinalIgnoreCase)
            ? compileIdentity
            : null;
        ReportAttestationStamp.FormatInputs(attestation, out var attestationKind, out var attestationDetail, out var attestationAt);

        var result = _compiler.Value.Compile(c =>
        {
            var builder = c
                .WithSource(assets.Template)
                .WithFile("run.json", resultJson, Encoding.UTF8)
                .WithInput("title", title)
                .WithInput("runId", run.RunId)
                .WithInput("planName", run.PlanName)
                .WithInput("executionScope", run.ExecutionScopeText)
                .WithInput("executionScopeKind", run.ExecutionScope ?? string.Empty)
                .WithInput("referenceEvidence", HardwareTest.Core.BenchReferences.BenchReferenceEvidence.Describe(run))
                .WithInput("includeReferenceEvidence", run.ReferenceRules.Count > 0 || run.ReferenceUses.Count > 0 ? "true" : "false")
                .WithInput("dutSerial", run.DutSerial ?? "n/a")
                .WithInput("result", run.Result.ToString())
                .WithInput("startedAt", run.StartedAt.ToString("u", CultureInfo.InvariantCulture))
                .WithInput("completedAt", run.CompletedAt?.ToString("u", CultureInfo.InvariantCulture) ?? "n/a")
                .WithInput("sampleCount", run.Samples.Count.ToString(CultureInfo.InvariantCulture))
                .WithInput("appVersion", run.AppVersion ?? "unknown")
                .WithInput("appCommit", run.AppCommitSha ?? "unknown")
                .WithInput(
                    "notes",
                    includePlots
                        ? $"Generated by HardwareTest {run.AppVersion ?? "unknown"} (commit {run.AppCommitSha ?? "unknown"}). Samples={run.Samples.Count}. Trace={run.TraceId}. Charts from sample data."
                        : $"Generated by HardwareTest {run.AppVersion ?? "unknown"} (commit {run.AppCommitSha ?? "unknown"}). Samples={run.Samples.Count}. Trace={run.TraceId}.")
                .WithInput("attemptSummary", FormatAttemptSummary(run))
                .WithInput("measurementOutcomes", string.Join("\n", run.Steps
                    .Where(step => !string.IsNullOrWhiteSpace(step.OutcomeDetail))
                    .Select(step => $"{step.StepPath}: {step.OutcomeDetail}")))
                .WithInput("runJson", resultJson)
                .WithInput("includePlots", includePlots ? "true" : "false")
                .WithInput("includeHistory", includeHistory ? "true" : "false")
                .WithInput("historySummary", historySummary)
                .WithInput("historySeverity", historySeverity)
                .WithInput("historyMetrics", historyMetrics)
                .WithInput("operatorName", operatorName)
                .WithInput("attestationKind", attestationKind)
                .WithInput("attestationDetail", attestationDetail)
                .WithInput("attestationAt", attestationAt);

            return assets.RegisterLibraries(builder, cancellationToken);
        });

        if (!result.IsSuccess)
        {
            throw new InvalidOperationException($"Typst compilation failed: {result.ErrorMessage}");
        }

        return result.Output.ToArray();
    }

    private static string FormatHistoryMetrics(DutHistoryReport history)
    {
        if (history.Metrics.Count == 0)
        {
            return string.Empty;
        }

        var lines = history.Metrics.Select(m =>
        {
            var prior = m.PriorMean?.ToString("G6", CultureInfo.InvariantCulture) ?? "n/a";
            var pct = m.PercentDelta is { } d
                ? d.ToString("0.#", CultureInfo.InvariantCulture) + "%"
                : "n/a";
            return $"- {m.Channel}: current={m.CurrentMean.ToString("G6", CultureInfo.InvariantCulture)}, prior={prior}, delta={pct}, {m.Severity}";
        });
        return string.Join("\n", lines);
    }

    private static string FormatAttemptSummary(TestRunRecord run)
    {
        if (run.StepAttempts.Count == 0)
        {
            return string.Empty;
        }

        var lines = run.StepAttempts
            .OrderBy(a => a.StepPath)
            .Select(a =>
                $"- {a.StepName}: {a.AttemptCount} attempts ({a.MeasurementFailureCount} failed / {a.PassedCount} passed" +
                (a.ErrorCount + a.CancelledCount > 0 ? $" / {a.ErrorCount} errors / {a.CancelledCount} cancelled" : "") +
                $"); latest={a.LatestOutcome.ToUpperInvariant()}");
        return string.Join("\n", lines);
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        if (_compiler.IsValueCreated)
        {
            _compiler.Value.Dispose();
        }

        _disposed = true;
    }
}
