using System.Globalization;
using System.Text.Json;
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
        ReportEvidenceWriteGuard.RequireReportWritable(run, _runStore.GetRunDirectory(run.RunId));
        using var operation = await ReportRevisions.LockAsync(_runStore.GetRunDirectory(run.RunId), cancellationToken).ConfigureAwait(false);
        var (candidate, baseline) = await ReportRevisions.CaptureInputsAsync(run, _runStore, cancellationToken).ConfigureAwait(false);
        RequireMatchingScope(run, baseline?.Run);
        if (useSuiteAggregate)
        {
            candidate = ReportRevisions.Clone(run);
            if (baseline is not null) ReportRevisions.MergeHistory(candidate, baseline.Run);
        }
        ReportEvidenceWriteGuard.RequireCompletedAttempt(candidate);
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
        ReportEvidenceWriteGuard.RequireReportWritable(run, dir);
        var compiled = new List<(string Kind, string Title, byte[] Pdf, ReportPlotPolicy PlotPolicy)>();
        var plotPolicy = ReportPlotPolicy.FromSettings(_settings);
        foreach (var kind in kinds)
        {
            var title = KindTitle(kind);
            var pdfBytes = await Task.Run(
                    () => CompileTemplateCore(ReportRevisions.Clone(run), kind, history, title, cancellationToken, compileIdentity, plotPolicy),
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
        if (stored is not null && stored.IsDiagnosticSelection != run.IsDiagnosticSelection)
            throw new InvalidOperationException("The saved diagnostic scope differs. Reload the original evidence before reporting.");
    }

    public async Task<string> GenerateSuitePdfAsync(SuiteRunRecord suiteRun, CancellationToken cancellationToken = default)
    {
        ReportEvidenceWriteGuard.RequireDistinctRunDirectories(suiteRun);
        foreach (var child in suiteRun.PlanRuns)
        {
            ReportEvidenceWriteGuard.RequireReportWritable(child, _runStore.GetRunDirectory(child.RunId));
            var stored = await _runStore.LoadAsync(child.RunId, cancellationToken).ConfigureAwait(false);
            RequireMatchingScope(child, stored);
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
            var previous = await _suiteRunStore.LoadAsync(suiteRun.SuiteRunId, cancellationToken).ConfigureAwait(false);
            if (previous is not null)
            {
                var included = suiteRun.PlanRuns.Where(child => child.IsDiagnosticSelection).Select(child => child.RunId).ToHashSet(StringComparer.Ordinal);
                if (previous.PlanRuns.Any(child => child.IsDiagnosticSelection && !included.Contains(child.RunId)))
                    throw new InvalidOperationException("A diagnostic member is missing from the suite. Reload it before reporting.");
            }
            await CurrentDocumentFile.ValidateWriteDestinationAsync(
                Path.Combine(_suiteRunStore.GetSuiteRunDirectory(suiteRun.SuiteRunId), "suite-run.json"),
                AppJsonContext.Default.SuiteRunRecord, SchemaDocumentTypes.SuiteRunRecord, SchemaVersions.SuiteRunRecord,
                cancellationToken).ConfigureAwait(false);
        }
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
        => CompileReportAsync(run, ReportKinds.Status, cancellationToken);

    public Task<byte[]> CompileReportAsync(
        TestRunRecord run,
        string kind,
        CancellationToken cancellationToken = default,
        ReportAttestation? compileIdentity = null)
    {
        var normalized = NormalizeKinds([kind]);
        var resolved = normalized[0];
        return Task.Run(async () =>
        {
            var snapshot = ReportRevisions.Clone(run);
            if (!string.IsNullOrWhiteSpace(snapshot.RunId))
            {
                var stored = await _runStore.LoadAsync(snapshot.RunId, cancellationToken).ConfigureAwait(false);
                RequireMatchingScope(snapshot, stored);
            }
            return CompileTemplateCore(snapshot, resolved, history: null, KindTitle(resolved), cancellationToken, compileIdentity);
        }, cancellationToken);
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

    private byte[] CompileTemplateCore(
        TestRunRecord run,
        string kind,
        DutHistoryReport? history,
        string title,
        CancellationToken cancellationToken,
        ReportAttestation? compileIdentity = null,
        ReportPlotPolicy? plotPolicy = null)
    {
        cancellationToken.ThrowIfCancellationRequested();
        RunExecutionScopes.RequireConsistentEvidence(run);
        StationHealthEvidence.Validate(run);
        _ = CommissioningKey.Resolve(run);
        if (run.Simulation is not null && kind != ReportKinds.Status)
            throw new InvalidDataException("Simulation runs support diagnostic reports only.");

        if (run.IsDiagnosticSelection && (kind != ReportKinds.Status || compileIdentity is not null))
            throw new InvalidDataException("Diagnostic selections support unsigned status reports only.");

        var assets = run.IsDiagnosticSelection || run.Simulation is not null
            ? TypstReportAssets.Load("test-report.typ", dataDirectory: null, cancellationToken)
            : run.ReportTemplates.TryGetValue(kind, out var template)
            ? ReportTemplateSnapshot.Read(_runStore.GetRunDirectory(run.RunId), kind, template, cancellationToken)
            : kind is ReportKinds.Status or ReportKinds.Certification
                ? TypstReportAssets.Load(ResolveTemplateName(kind), _settings.DataDirectory, cancellationToken)
                : throw new InvalidDataException($"Report kind '{kind}' has no saved Typst template.");
        // The caller supplied a private snapshot for this one template.
        _ = run.Attestations.RemoveAll(a =>
            string.Equals(a.ReportKind, kind, StringComparison.OrdinalIgnoreCase));
        var resultJson = JsonSerializer.Serialize(run, AppJsonContext.Default.TestRunRecord);
        var working = run.Reports.LastOrDefault(report => ReportArtifactRoles.IsWorking(report.Role)
            && string.Equals(report.Kind, kind, StringComparison.OrdinalIgnoreCase));
        plotPolicy ??= working?.PlotPolicy ?? (working is null
            ? ReportPlotPolicy.FromSettings(_settings)
            : new ReportPlotPolicy(_settings.EmbedPlotsInReport, ReportPlotPolicy.DefaultTypedCap, false, false));
        var includePlots = plotPolicy.EmbedPlots && run.Samples.Count > 0;
        var includeHistory = string.Equals(kind, ReportKinds.Status, StringComparison.OrdinalIgnoreCase)
                             && history is not null
                             && !string.IsNullOrWhiteSpace(history.OperatorSummary);
        return CompileOnce(assets, run, resultJson, includePlots, plotPolicy, includeHistory, history, title, kind, compileIdentity, cancellationToken);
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

    private byte[] CompileOnce(
        TypstReportAssets assets,
        TestRunRecord run,
        string resultJson,
        bool includePlots,
        ReportPlotPolicy plotPolicy,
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

        assets = assets with { Template = AdaptLegacyProof(assets.Template) };

        var variance = run.StationHealth is { VariancePending: true } || run.SuiteHealthVariances is { Count: > 0 };
        var health = run.SuiteHealthVariances is { Count: > 0 } approvals
            ? string.Join("\n\n", approvals.Select(pair => $"Child run {pair.Key}\n{pair.Value.Describe()}"))
            : run.StationHealth?.Describe() ?? string.Empty;
        if (variance)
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
        return _compiler.Value.Compile(assets, new Dictionary<string, string>
        {
            ["title"] = title,
            ["runId"] = run.RunId,
            ["planName"] = run.PlanName,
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
                .Where(step => !string.IsNullOrWhiteSpace(step.OutcomeDetail))
                .Select(step => $"{step.StepPath}: {step.OutcomeDetail}")),
            ["runJson"] = resultJson,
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
        }, new Dictionary<string, string> { ["run.json"] = resultJson }, cancellationToken);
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
