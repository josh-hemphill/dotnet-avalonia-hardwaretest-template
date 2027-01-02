using System.Globalization;
using HardwareTest.Core.Credentials;
using HardwareTest.Core.IO;
using HardwareTest.Core.Runs;
using HardwareTest.Core.Serialization;
using HardwareTest.Core.Settings;
using HardwareTest.Reporting.Pdf;
using Serilog;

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
    private readonly Lazy<TypstPdfRenderer> _compiler = new(() => new TypstPdfRenderer());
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
        var normalized = NormalizeKinds(kinds);
        foreach (var kind in normalized) RequireAllowedReport(run, kind, compileIdentity);
        var request = ReportRevisions.Clone(run);
        var directory = useSuiteAggregate
            ? _runStore.GetRunDirectory(request.RunId)
            : await FileRunStore.PrepareReportDirectoryAsync(_runStore, request, cancellationToken).ConfigureAwait(false);
        ReportEvidenceWriteGuard.RequireReportWritable(request, directory);
        // The suite store already holds this gate together with its members.
        using var operation = useSuiteAggregate ? null
            : await ReportRevisions.LockAsync(directory, cancellationToken).ConfigureAwait(false);
        var (candidate, baseline) = await ReportRevisions.CaptureInputsAsync(request, _runStore, cancellationToken,
            useSuiteAggregate ? FileSuiteRunStore.Publication.Aggregate : FileSuiteRunStore.Publication.SingleRun).ConfigureAwait(false);
        RequireMatchingScope(request, baseline?.Run);
        if (useSuiteAggregate)
        {
            candidate = request;
            if (baseline is not null) ReportRevisions.MergeHistory(candidate, baseline.Run, publishingAggregate: true);
        }
        ReportEvidenceWriteGuard.RequireCompletedAttempt(candidate);
        var artifacts = await GenerateReportsCoreAsync(candidate, normalized, history, compileIdentity, baseline, useSuiteAggregate, cancellationToken).ConfigureAwait(false);
        ReportRevisions.PublishHistory(run, candidate);
        return artifacts;
    }

    private async Task<IReadOnlyList<RunReportArtifact>> GenerateReportsCoreAsync(
        TestRunRecord run,
        IReadOnlyList<string> kinds,
        DutHistoryReport? history,
        ReportAttestation? compileIdentity,
        RunEvidenceSnapshot? baseline,
        bool useSuiteAggregate,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var dir = _runStore.GetRunDirectory(run.RunId);
        ReportEvidenceWriteGuard.RequireReportWritable(run, dir);
        var compiled = new List<(string Kind, string Title, byte[] Pdf, ReportPlotPolicy PlotPolicy)>();
        var fallback = ReportPlotPolicy.FromSettings(_settings);
        foreach (var kind in kinds)
        {
            var plotPolicy = ResolvePlotPolicy(run, kind, preview: false) ?? fallback;
            var title = KindTitle(kind);
            var pdfBytes = await Task.Run(
                    () => CompileTemplateCore(
                        PrepareTemplate(run, kind, history, title, cancellationToken, compileIdentity, plotPolicy), cancellationToken),
                    cancellationToken)
                .ConfigureAwait(false);
            compiled.Add((kind, title, pdfBytes, plotPolicy));
        }

        ReportEvidenceWriteGuard.RequireReportWritable(run, dir);
        var artifacts = new List<RunReportArtifact>();
        var now = DateTimeOffset.UtcNow;
        var generation = Guid.NewGuid().ToString("N");
        var saveAttempted = false;
        try
        {
            foreach (var (Kind, Title, Pdf, PlotPolicy) in compiled)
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
                    PlotPolicy = PlotPolicy,
                });
                _logger.Information("Wrote {Kind} PDF for run {RunId} to {Path}", Kind, run.RunId, path);
            }

            MergeGeneratedArtifacts(run, artifacts);
            saveAttempted = true;
            if (useSuiteAggregate && _runStore is FileRunStore files)
                await files.PublishSuiteAggregateAsync(run, baseline, kinds, cancellationToken).ConfigureAwait(false);
            else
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

    private static void RequireMatchingScope(TestRunRecord run, TestRunRecord? stored)
    {
        if (run.HasWorkerLoss || stored?.HasWorkerLoss == true)
            throw new InvalidOperationException("Partial worker diagnostics cannot be reported.");
        if (stored is null) return;
        RunSimulationEvidence.RequireMode(run, stored.Simulation is not null);
        if (stored.InitialPlotPolicy != run.InitialPlotPolicy)
            throw new InvalidOperationException("The saved initial plot policy differs. Reload the original run before reporting.");
        if (stored.Selection != run.Selection)
            throw new InvalidOperationException("Reload the original step selection before reporting.");
        if (stored.IsDiagnosticSelection != run.IsDiagnosticSelection)
            throw new InvalidOperationException("The saved diagnostic scope differs. Reload the original evidence before reporting.");
    }

    public async Task<string> GenerateSuitePdfAsync(SuiteRunRecord suiteRun, CancellationToken cancellationToken = default)
    {
        ReportEvidenceWriteGuard.RequireDistinctRunDirectories(suiteRun);
        var store = _suiteRunStore switch
        {
            FileSuiteRunStore files => files,
            null => new FileSuiteRunStore(_runStore, Path.GetDirectoryName(FileRunStore.DestinationPath(_runStore, suiteRun.SuiteRunId))!),
            _ => throw new InvalidOperationException("Suite reporting requires a store that locks the complete suite during publication."),
        };
        return await store.PublishReportAsync(suiteRun, _runStore, candidate => RenderSuiteAsync(candidate, cancellationToken),
            persistSuite: _suiteRunStore is not null, cancellationToken).ConfigureAwait(false);
    }

    private async Task<string> RenderSuiteAsync(SuiteRunRecord suiteRun, CancellationToken cancellationToken)
    {
        // Each child has already passed RequireReportWritable independently. Preserve its
        // boundaries in the flattened report because another plan may reuse its step IDs.
        var aggregate = new TestRunRecord
        {
            SchemaVersion = SchemaVersions.TestRunRecord,
            RunId = suiteRun.SuiteRunId,
            PlanId = suiteRun.SuiteId,
            PlanName = suiteRun.SuiteName,
            StartedAt = suiteRun.StartedAt,
            CompletedAt = suiteRun.CompletedAt,
            ExecutionScope = suiteRun.PlanRuns.Any(run => run.IsDiagnosticSelection) ? RunExecutionScopes.DiagnosticSelection : null,
            Simulation = suiteRun.PlanRuns.Select(run => run.Simulation).FirstOrDefault(mode => mode is not null),
            // Preserve the map even when empty. It identifies an aggregate in
            // existing run files, including reports created without a suite link.
            SuiteHealthVariances = suiteRun.PlanRuns.Where(run => run.StationHealth is { VariancePending: true })
                .ToDictionary(run => run.RunId, run => run.StationHealth!),
            Result = suiteRun.Result,
            ErrorMessage = suiteRun.ErrorMessage,
            Commissioning = [.. suiteRun.PlanRuns.SelectMany(p => p.Commissioning).DistinctBy(entry => entry.Key)],
            CommissioningUses = [.. suiteRun.PlanRuns.SelectMany(p => p.CommissioningUses)],
            SuiteCommissioningScopes = suiteRun.PlanRuns.Any(p => p.CommissioningUses.Count > 0)
                ? [.. suiteRun.PlanRuns.Select(p => new SuiteCommissioningScope(p.RunId, p.CommissioningUses.Count, p.Steps.Count, p.Samples.Count))]
                : null,
            Samples = [.. suiteRun.PlanRuns.SelectMany(p => p.Samples)],
            Steps = [.. suiteRun.PlanRuns.SelectMany(p => p.Steps)],
            SuiteTimedWaits = SuiteTimedWaits(suiteRun.PlanRuns),
        };

        var reports = await GenerateReportsAsync(aggregate, [ReportKinds.Status], history: null, compileIdentity: null,
            useSuiteAggregate: true, cancellationToken).ConfigureAwait(false);
        return reports.Single().PdfPath;
    }

    public Task<byte[]> CompileTemplateAsync(TestRunRecord run, CancellationToken cancellationToken = default)
        => CompileReportAsync(run, ReportKinds.Status, cancellationToken);

    public async Task<byte[]> CompileReportAsync(
        TestRunRecord run,
        string kind,
        CancellationToken cancellationToken = default,
        ReportAttestation? compileIdentity = null)
    {
        var normalized = NormalizeKinds([kind]);
        var resolved = normalized[0];
        RequireAllowedReport(run, resolved, compileIdentity);
        cancellationToken.ThrowIfCancellationRequested();
        // Capture the source before preparing the caller's mutable data for the queue.
        var source = string.IsNullOrWhiteSpace(run.RunId) ? null : new RunEvidenceFiles.PreviewSource(_runStore, run.RunId);
        var scope = new TestRunRecord
        {
            RunId = run.RunId,
            ExecutionScope = run.ExecutionScope,
            Selection = run.Selection,
            Simulation = run.Simulation,
            InitialPlotPolicy = run.InitialPlotPolicy,
            SchemaVersion = run.SchemaVersion,
            SuiteHealthVariances = run.SuiteHealthVariances is null ? null : [],
        };
        var request = PrepareTemplate(run, resolved, history: null, KindTitle(resolved), cancellationToken, compileIdentity);
        return await Task.Run(async () =>
        {
            if (source is null) return CompileTemplateCore(request, cancellationToken);
            var revision = await ReadPreviewRevisionAsync(scope, request, cancellationToken).ConfigureAwait(false);
            source.RequireUnchanged();
            var pdf = CompileTemplateCore(request, cancellationToken);
            await source.ConfirmAsync(revision, cancellationToken).ConfigureAwait(false);
            return pdf;
        }, cancellationToken).ConfigureAwait(false);
    }

    private async Task<byte[]?> ReadPreviewRevisionAsync(TestRunRecord scope, TemplateRequest request, CancellationToken cancellationToken)
    {
        await FileSuiteRunStore.RequireCompatibleAggregateAsync(scope, _runStore, cancellationToken).ConfigureAwait(false);
        var baseline = await _runStore.LoadEvidenceSnapshotAsync(scope.RunId, cancellationToken).ConfigureAwait(false);
        var stored = baseline?.Run;
        // Stores without a file-backed revision can still have a saved diagnostic scope.
        if (stored is null && _runStore is not FileRunStore)
            stored = await _runStore.LoadAsync(scope.RunId, cancellationToken).ConfigureAwait(false);
        RequireMatchingScope(scope, stored);
        if (stored is not null && ResolvePlotPolicy(stored, request.Kind, preview: true) is { } policy && policy != request.PlotPolicy)
            throw new InvalidOperationException("The saved plot policy differs. Reload the original run before reporting.");
        return baseline?.Json;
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
            if (!ReportTemplateRules.IsKindId(kind)) throw new InvalidDataException($"Invalid report kind '{raw}'.");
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

    private static void RequireAllowedReport(TestRunRecord run, string kind, ReportAttestation? compileIdentity)
    {
        if (run.HasWorkerLoss) throw new InvalidOperationException("Partial worker diagnostics cannot be reported.");
        if (run.IsDiagnosticSelection && (kind != ReportKinds.Status || compileIdentity is not null))
            throw new InvalidDataException("Diagnostic selections support unsigned status reports only.");
        if (run.Simulation is not null && kind != ReportKinds.Status)
            throw new InvalidDataException("Simulation runs support diagnostic reports only.");
    }

    private ReportPlotPolicy? ResolvePlotPolicy(TestRunRecord run, string kind, bool preview)
    {
        // Missing metadata on a later revision does not reset a recorded policy.
        var working = run.Reports.LastOrDefault(report => ReportArtifactRoles.IsWorking(report.Role)
            && string.Equals(report.Kind, kind, StringComparison.OrdinalIgnoreCase));
        var saved = working?.PlotPolicy ?? ReportRevisions.LatestWithPlotPolicy(run, kind)?.PlotPolicy ?? run.InitialPlotPolicy;
        if (saved is not null || !preview || working is null) return saved;

        // A pre-policy working copy used the built-in preview layout until explicit regeneration.
        return ReportPlotPolicy.Default with { EmbedPlots = _settings.EmbedPlotsInReport };
    }

    private sealed record TemplateRequest(string RunId, string Kind, bool BundledOnly, ReportTemplateIdentity? Template,
        ReportPlotPolicy PlotPolicy,
        bool Variance, Dictionary<string, string> Inputs, string RunJson);

    private TemplateRequest PrepareTemplate(
        TestRunRecord run,
        string kind,
        DutHistoryReport? history,
        string title,
        CancellationToken cancellationToken,
        ReportAttestation? compileIdentity = null,
        ReportPlotPolicy? plotPolicy = null)
    {
        cancellationToken.ThrowIfCancellationRequested();
        RunEvidenceFiles.RequireCompleteEvidence(run);
        RunExecutionScopes.RequireConsistentEvidence(run);
        StationHealthEvidence.Validate(run);
        _ = CommissioningKey.Resolve(run);
        RequireAllowedReport(run, kind, compileIdentity);
        plotPolicy ??= ResolvePlotPolicy(run, kind, preview: true) ?? ReportPlotPolicy.FromSettings(_settings);
        var includePlots = plotPolicy.EmbedPlots && run.Samples.Count > 0;
        var includeHistory = string.Equals(kind, ReportKinds.Status, StringComparison.OrdinalIgnoreCase)
                             && history is not null
                             && !string.IsNullOrWhiteSpace(history.OperatorSummary);
        var historySummary = includeHistory ? history!.OperatorSummary : string.Empty;
        var historySeverity = includeHistory ? history!.OverallSeverity.ToString() : string.Empty;
        var historyMetrics = includeHistory ? FormatHistoryMetrics(history!) : string.Empty;
        var operatorName = string.IsNullOrWhiteSpace(run.OperatorName) ? "n/a" : run.OperatorName;
        var attestation = compileIdentity is not null
            && string.Equals(compileIdentity.ReportKind, kind, StringComparison.OrdinalIgnoreCase)
            ? compileIdentity
            : null;
        ReportAttestationStamp.FormatInputs(attestation, out var attestationKind, out var attestationDetail, out var attestationAt);

        var variance = run.StationHealth is { VariancePending: true } || run.SuiteHealthVariances is { Count: > 0 };
        var health = run.SuiteHealthVariances is { Count: > 0 } approvals
            ? string.Join("\n\n", approvals.Select(pair => $"Child run {pair.Key}\n{pair.Value.Describe()}"))
            : run.StationHealth?.Describe() ?? string.Empty;
        var inputs = new Dictionary<string, string>
        {
            ["title"] = title,
            ["runId"] = run.RunId,
            ["planName"] = run.PlanName,
            ["planSha256"] = run.PlanSha256 ?? "Not recorded",
            ["programSidecarSha256"] = run.ProgramSidecarSha256
                ?? (run.PlanSha256 is null ? "Not recorded" : "Not present"),
            ["stationHealth"] = health,
            ["stationHealthVariance"] = variance ? "pending" : string.Empty,
            ["executionScope"] = run.ExecutionScopeText,
            ["executionScopeKind"] = run.ExecutionScope ?? string.Empty,
            ["referenceEvidence"] = HardwareTest.Core.BenchReferences.BenchReferenceEvidence.Describe(run),
            ["includeReferenceEvidence"] = run.ReferenceRules.Count > 0 || run.ReferenceUses.Count > 0 ? "true" : "false",
            ["dutSerial"] = run.DutSerial ?? "n/a",
            ["measurementResult"] = run.Result.ToString(),
            ["result"] = variance && run.Result == RunResult.Passed ? "Variance pending" : run.Result.ToString(),
            ["startedAt"] = run.StartedAt.ToString("u", CultureInfo.InvariantCulture),
            ["completedAt"] = run.CompletedAt?.ToString("u", CultureInfo.InvariantCulture) ?? "n/a",
            ["sampleCount"] = run.Samples.Count.ToString(CultureInfo.InvariantCulture),
            ["appVersion"] = run.AppVersion ?? "unknown",
            ["appCommit"] = run.AppCommitSha ?? "unknown",
            ["notes"] = includePlots
                ? $"Generated by HardwareTest {run.AppVersion ?? "unknown"} (commit {run.AppCommitSha ?? "unknown"}). Samples={run.Samples.Count}. Trace={run.TraceId}. Charts from sample data."
                : $"Generated by HardwareTest {run.AppVersion ?? "unknown"} (commit {run.AppCommitSha ?? "unknown"}). Samples={run.Samples.Count}. Trace={run.TraceId}.",
            ["attemptSummary"] = FormatAttemptSummary(run),
            ["measurementOutcomes"] = string.Join("\n", run.Steps
                .Where(step => step.TimedWait is null && !string.IsNullOrWhiteSpace(step.OutcomeDetail))
                .Select(step => $"{step.StepPath}: {step.OutcomeDetail}")),
            ["timedWaits"] = FormatTimedWaits(run),
            ["includePlots"] = includePlots ? "true" : "false",
            ["plotSectionEnabled"] = plotPolicy.EmbedPlots ? "true" : "false",
            ["typedPlotCap"] = ReportPlotPolicy.ClampTypedCap(plotPolicy.TypedCap).ToString(CultureInfo.InvariantCulture),
            ["logFrequencyPlots"] = plotPolicy.LogFrequency ? "true" : "false",
            ["prioritizeAcceptancePlots"] = plotPolicy.PrioritizeAcceptance ? "true" : "false",
            ["includeHistory"] = includeHistory ? "true" : "false",
            ["historySummary"] = historySummary,
            ["historySeverity"] = historySeverity,
            ["historyMetrics"] = historyMetrics,
            ["operatorName"] = operatorName,
            ["simulation"] = run.Simulation is { } simulation
                ? $"Simulated run · {simulation.Mode} · {simulation.Scenario ?? "scenario not recorded"} · SHA-256 {simulation.Digest}"
                : string.Empty,
            ["attestationKind"] = attestationKind,
            ["attestationDetail"] = attestationDetail,
            ["attestationAt"] = attestationAt,
            ["proofFormat"] = attestation?.SignatureFormat ?? (attestation is null ? "unsigned" : "presence"),
            ["proofInstructions"] = ReportAttestationStamp.ProofInstructions(attestation),
        };
        var bundledOnly = run.IsDiagnosticSelection || run.Simulation is not null;
        ReportTemplateIdentity? template = null;
        if (!bundledOnly && run.ReportTemplates.TryGetValue(kind, out template) && template is null)
            throw new InvalidDataException($"Report kind '{kind}' has no saved Typst template.");
        return new TemplateRequest(run.RunId, kind, bundledOnly, template, plotPolicy, variance, inputs, run.SerializeForTemplate(kind));
    }

    private byte[] CompileTemplateCore(TemplateRequest request, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var kind = request.Kind;
        var assets = request.BundledOnly
            ? TypstReportAssets.Load("test-report.typ", dataDirectory: null, cancellationToken)
            : request.Template is { } template
            ? ReportTemplateSnapshot.Read(FileRunStore.DestinationPath(_runStore, request.RunId), kind, template, cancellationToken)
            : kind is ReportKinds.Status or ReportKinds.Certification
                ? TypstReportAssets.Load(ResolveTemplateName(kind), _settings.DataDirectory, cancellationToken)
                : throw new InvalidDataException($"Report kind '{kind}' has no saved Typst template.");

        // A station library can use runJson indirectly, even with a bundled entry
        // point. Check the original entry before inserting proof or variance text.
        if (!assets.IsBundled && !UsesRunFileOnly(assets.Template))
            request.Inputs["runJson"] = request.RunJson;
        assets = assets with { Template = AdaptLegacyProof(assets.Template) };
        if (request.Variance)
        {
            // Prepend independent, printable evidence even for a saved or product-specific template.
            // All operator content goes through sys.inputs and cannot become Typst source.
            const string reviewPage = """
                #page[
                  = Engineering variance review pending
                  #block(stroke: 1pt, inset: 10pt, width: 100%)[
                    *EXPIRED STATION HEALTH* #linebreak()
                    The operator approved use of a previous result for this run only.
                    Engineering acceptance is pending regardless of the measurement verdict.
                  ]
                  *Run* #sys.inputs.runId #linebreak()
                  *Program* #sys.inputs.planName #linebreak()
                  *Measurement result* #sys.inputs.measurementResult
                  #v(1em)
                  #for row in sys.inputs.stationHealth.split("\n") [#row #linebreak()]
                ]
                """;
            assets = assets with { Template = reviewPage + "\n" + assets.Template };
        }
        return _compiler.Value.Compile(assets, request.Inputs,
            new Dictionary<string, string> { ["run.json"] = request.RunJson }, cancellationToken);
    }

    private static bool UsesRunFileOnly(string template)
    {
        const string header = "// HardwareTest: run.json-only v1";
        return template.StartsWith(header, StringComparison.Ordinal)
            && (template.Length == header.Length || template[header.Length] is '\r' or '\n');
    }

    // Change only the known old proof claims in the in-memory copy. The identity
    // block is conditional, so unsigned instructions must sit outside that block.
    private static string AdaptLegacyProof(string template)
    {
        const string oldProof = "Cryptographic proof, when used, is the detached attestation sidecar hashed to this PDF.";
        if (!template.Contains(oldProof, StringComparison.Ordinal)) return template;
        const string oldHeading = "#text(fill: green)[*CERTIFIED PASS — full suite*]";
        const string heading = """
            #if sys.inputs.proofFormat == "PAdES-B-B" [
              #text(fill: green)[*CERTIFIED PASS — full suite*]
            ] else [
              #text(fill: green)[*FULL SUITE PASSED*]
            ]
            """;
        return "#sys.inputs.proofInstructions\n\n" + template
            .Replace(oldProof, string.Empty, StringComparison.Ordinal)
            .Replace("== Certified by", "== Badge attestation", StringComparison.Ordinal)
            .Replace("The person who certifies this report may differ from the session operator.", string.Empty, StringComparison.Ordinal)
            .Replace(oldHeading, heading, StringComparison.Ordinal);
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

    /// One line per wait. A wait that ran more than once, in a loop or again in the session, lists each attempt.
    private static string FormatTimedWaits(TestRunRecord run)
        => string.Join("\n", run.SuiteTimedWaits is { } suite
            ? suite.Select(wait => $"- {wait.Program}: {Line(wait.StepPath, wait.Attempt, wait.Wait)}")
            : TimedWaits(run).Select(wait => "- " + Line(wait.Step.StepPath, wait.Attempt, wait.Step.TimedWait!)));

    private static string Line(string path, int? attempt, TimedWaitResult wait)
        => $"{path}{(attempt is { } number ? $", attempt {number}" : "")}: {wait.Describe()}";

    private static IEnumerable<(StepResultRecord Step, int? Attempt)> TimedWaits(TestRunRecord run)
    {
        var session = run.StepAttempts.SelectMany(ledger => ledger.Attempts)
            .Where(attempt => attempt.TimedWait is not null).ToLookup(attempt => attempt.StepPath);
        return run.Steps.Where(step => step.TimedWait is not null).OrderBy(step => step.StartedAt)
            .GroupBy(step => step.StepPath).SelectMany(rows =>
            {
                // The session's attempts already include this run's rows.
                StepResultRecord[] own = [.. rows], attempts = [.. session[rows.Key]];
                var all = attempts.Length >= own.Length ? attempts : own;
                return all.Select((step, index) => (step, all.Length > 1 ? index + 1 : (int?)null));
            });
    }

    /// Reads each program's own attempts before the suite joins the rows, because programs can share step names.
    private static List<SuiteTimedWait>? SuiteTimedWaits(IReadOnlyList<TestRunRecord> runs)
    {
        var waits = new List<SuiteTimedWait>();
        // A program that runs twice in one session carries its earlier attempts along.
        var listed = new HashSet<(string Plan, string Path, int Attempt, DateTimeOffset StartedAt)>();
        var runsOf = runs.CountBy(run => run.PlanName).ToDictionary();
        var seen = new Dictionary<string, int>();
        foreach (var run in runs)
        {
            var number = seen[run.PlanName] = seen.GetValueOrDefault(run.PlanName) + 1;
            var program = runsOf[run.PlanName] > 1 ? $"{run.PlanName} (run {number})" : run.PlanName;
            waits.AddRange(TimedWaits(run)
                .Where(wait => listed.Add((run.PlanId, wait.Step.StepPath, wait.Attempt ?? 1, wait.Step.StartedAt)))
                .Select(wait => new SuiteTimedWait(run.RunId, program, wait.Step.StepPath, wait.Attempt, wait.Step.TimedWait!)));
        }

        return waits.Count > 0 ? waits : null;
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
                (a.SkippedCount > 0 ? $" / {a.SkippedCount} skipped" : "") +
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
