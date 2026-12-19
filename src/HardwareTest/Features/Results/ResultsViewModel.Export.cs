using HardwareTest.Core.Credentials;
using HardwareTest.Core.Runs;
using HardwareTest.Core.Storage;
using HardwareTest.OpenTap.Host;

namespace HardwareTest.Features.Results;

public partial class ResultsViewModel
{
    private sealed record ExportRequest(string RunId, long DetailVersion, ExportTarget? Target)
    {
        internal Guid Transition { get; } = Guid.NewGuid();
    }
    private ExportRequest? _pendingExportRequest;

    private async Task RefreshResultsAndExportTargetsAsync()
    {
        await RefreshAsync().ConfigureAwait(false);
        await RunOnUiAsync(RefreshAvailableExportTargets).ConfigureAwait(false);
    }

    private void RefreshAvailableExportTargets()
    {
        var previous = SelectedExportTarget;
        try
        {
            // A refresh never chooses another destination on the operator's behalf.
            // The target captured for a pending certification request remains independent.
            RefreshExportTargets(previous, selectDefault: false);
            if (previous is not null && SelectedExportTarget is null)
                Status = $"Selected export destination is no longer available: {previous.DisplayName}. Choose a destination and retry.";
        }
        catch (Exception ex)
        {
            ExportTargets.Clear();
            SelectedExportTarget = null;
            HasExportTargets = false;
            Status = $"Cannot refresh export destinations: {ex.Message}. Correct Settings or reconnect the destination, then Refresh and choose a destination.";
        }
    }

    private void RefreshExportTargets(ExportTarget? previousTarget = null, bool selectDefault = true)
    {
        ExportTargets.Clear();
        if (_exportTargets is null)
        {
            HasExportTargets = false;
            SelectedExportTarget = null;
            return;
        }

        foreach (var target in _exportTargets.ListTargets())
        {
            ExportTargets.Add(target);
        }

        HasExportTargets = ExportTargets.Count > 0;
        SelectedExportTarget = previousTarget is null
            ? selectDefault ? ExportTargets.FirstOrDefault() : null
            : ExportTargets.FirstOrDefault(target => SameExportTarget(target, previousTarget));
    }

    private static bool SameExportTarget(ExportTarget left, ExportTarget right)
        => string.Equals(left.Id, right.Id, StringComparison.Ordinal)
            && ReportAttestationService.PathEquals(
                Path.TrimEndingDirectorySeparator(Path.GetFullPath(left.RootPath)),
                Path.TrimEndingDirectorySeparator(Path.GetFullPath(right.RootPath)));

    private Task ExportPackageAsync()
    {
        if (OpenedRun is not { } opened)
        {
            Status = "Open a run first.";
            return Task.CompletedTask;
        }

        return ExportPackageCoreAsync(new ExportRequest(opened.RunId, Volatile.Read(ref _detailVersion), SelectedExportTarget));
    }

    private bool OwnsExportRequest(ExportRequest request)
        => Volatile.Read(ref _detailVersion) == request.DetailVersion
            && string.Equals(OpenedRun?.RunId, request.RunId, StringComparison.OrdinalIgnoreCase)
            && (SelectedRun is null || string.Equals(SelectedRun.RunId, request.RunId, StringComparison.OrdinalIgnoreCase));

    private async Task ExportPackageCoreAsync(
        ExportRequest request,
        ReportActionAuthorization? authorization = null)
    {
        if (!OwnsExportRequest(request) || !_busyGate.Wait(0))
        {
            authorization?.Dispose();
            return;
        }

        IsBusy = true;
        try
        {
            var runId = request.RunId;
            var runDir = _runStore.GetRunDirectory(runId);
            var snapshot = File.Exists(Path.Combine(runDir, "run.json"))
                ? await _runStore.LoadEvidenceSnapshotAsync(runId).ConfigureAwait(true)
                : null;
            if (!OwnsExportRequest(request)) return;
            if (snapshot is null)
            {
                Status = $"Export blocked: saved run.json is missing for {runId}. Restore this run's saved data or choose another run, then retry export. No package was written.";
                return;
            }

            var run = snapshot.Run;
            var incomplete = ExportEvidenceProblem(run);
            if (incomplete is not null)
            {
                Status = incomplete;
                return;
            }
            _pendingPrintPath = null;
            if (authorization is null && !TryBeginCertifiedAction(
                    run,
                    ReportAttestationService.PackageKind,
                    PendingExport,
                    ReportActionKind.ExportPackage,
                    issuedPdfPath: null,
                    allowNewRevision: true,
                    out authorization))
            {
                _pendingExportRequest = ShowAttestationPrompt ? request : null;
                return;
            }

            if (authorization is not null && !authorization.TryBindTransition(request.Transition)) return;
            var requestedTarget = request.Target;
            RefreshExportTargets(requestedTarget, selectDefault: false);
            if (!OwnsExportRequest(request)) return;
            var target = SelectedExportTarget;
            if (target is null || _exportTargets is null)
            {
                Status = requestedTarget is not null
                    ? $"Selected export destination is no longer available: {requestedTarget.DisplayName}. Choose a destination and retry."
                    : HasExportTargets
                        ? "Choose an export destination and retry."
                        : "No export target available. Set ExportDirectory or insert removable media.";
                return;
            }

            var scratch = Directory.CreateTempSubdirectory("hwtest-export-").FullName;
            try
            {
                var captured = CaptureExportEvidence(run, scratch);
                string ResolveCapturedPath(string path)
                {
                    return captured[path];
                }

                var stagedProblem = ExportEvidenceProblem(run, ResolveCapturedPath);
                if (stagedProblem is not null)
                {
                    Status = stagedProblem;
                    return;
                }

                var files = CollectExportReportFiles(run, includeMissing: true, requireCurrentCanonicalReport: true, ResolveCapturedPath)
                    .Select(file => (SourcePath: ResolveCapturedPath(file.SourcePath), file.RelativeName)).ToList();
                var csvDir = Path.Combine(runDir, "opentap-results");
                if (Directory.Exists(csvDir))
                {
                    files.AddRange(Directory.EnumerateFiles(csvDir, "*.csv")
                        .Select(csv => (csv, Path.Combine("opentap-results", Path.GetFileName(csv)))));
                }

                var snapshotPath = Path.Combine(scratch, "run.json");
                var diagnosticsPath = Path.Combine(scratch, "diagnostics.txt");
                File.WriteAllBytes(snapshotPath, snapshot.Json);
                File.WriteAllText(diagnosticsPath, BuildExportDiagnostics(run));
                files.Add((snapshotPath, "run.json"));
                files.Add((diagnosticsPath, "diagnostics.txt"));
                if (!OwnsExportRequest(request)) return;
                if (authorization is not null)
                {
                    var artifact = run.Reports.FirstOrDefault(item => ReportArtifactRoles.IsIssued(item.Role)
                        && string.Equals(item.RevisionId, authorization.RevisionId, StringComparison.Ordinal)
                        && string.Equals(item.Kind, authorization.ReportKind, StringComparison.OrdinalIgnoreCase));
                    if (artifact is null || !authorization.TryAdopt(
                            request.Transition,
                            run.RunId,
                            artifact.RevisionId!,
                            artifact.Kind,
                            artifact.PdfPath))
                    {
                        Status = "Export authorization no longer matches the loaded report revision.";
                        return;
                    }
                }

                var dest = _exportTargets.ExportPackage(target, $"run-{run.RunId}", files, authorization);
                Status = $"Exported package to {dest}";
            }
            finally { TryDeleteExportScratch(scratch); }
        }
        catch (Exception ex)
        {
            if (OwnsExportRequest(request)) Status = $"Export failed: {ex.Message}";
        }
        finally
        {
            authorization?.Dispose();
            IsBusy = false;
            _ = _busyGate.Release();
        }
    }

    private static Dictionary<string, string> CaptureExportEvidence(TestRunRecord run, string scratch)
    {
        var captured = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var report in run.Reports)
        {
            Copy(report.PdfPath);
            if (ReportArtifactRoles.IsIssued(report.Role)) Copy(report.RunSnapshotPath);
        }
        foreach (var stamp in run.Attestations) Copy(stamp.SidecarPath);
        return captured;

        void Copy(string? source)
        {
            if (string.IsNullOrWhiteSpace(source) || captured.ContainsKey(source)) return;
            var destination = Path.Combine(scratch, Guid.NewGuid().ToString("N"));
            File.Copy(source, destination);
            captured.Add(source, destination);
        }
    }

    private static string? ExportEvidenceProblem(TestRunRecord run, Func<string, string>? resolvePath = null)
    {
        string Locate(string path)
        {
            return resolvePath?.Invoke(path) ?? path;
        }

        if (run.IsInProgress) return "Export blocked: wait for the run to finish.";
        if (run.Simulation is not null) return "Simulation runs are available as diagnostic reports.";

        if (run.Attestations.Any(stamp => !string.IsNullOrWhiteSpace(stamp.SidecarPath) && !File.Exists(Locate(stamp.SidecarPath))))
        {
            return "Export blocked: a declared report attestation sidecar is missing. Restore the original report evidence or choose another run, then retry export. No package was written.";
        }

        // The package includes declared history as well as the current report. Do not
        // silently replace missing issued evidence with a working PDF or a partial copy.
        foreach (var report in run.Reports)
        {
            var issued = ReportArtifactRoles.IsIssued(report.Role);
            if (string.IsNullOrWhiteSpace(report.PdfPath) || !File.Exists(Locate(report.PdfPath)))
            {
                return issued
                    ? $"Export blocked: the declared issued {report.Kind} PDF ({report.RevisionId ?? "unrevisioned"}) is missing. Restore the original issued file or choose another run, then retry export. No package was written."
                    : $"Export blocked: the declared working {report.Kind} PDF is missing. Regenerate working reports or restore the missing file, then retry export. No package was written.";
            }

            if (issued && !string.IsNullOrWhiteSpace(report.RunSnapshotPath) && !File.Exists(Locate(report.RunSnapshotPath)))
            {
                return "Export blocked: a declared issued report snapshot is missing. Restore the original report evidence or choose another run, then retry export. No package was written.";
            }

            if (issued && !ReportAttestationService.HasIntactIssuedFiles(run, report, resolvePath))
                return "Export blocked: a declared issued report or its evidence failed verification. Restore the original evidence or choose another run.";
        }

        return null;
    }

    private string BuildExportDiagnostics(TestRunRecord? requestedRun = null)
    {
        var run = requestedRun ?? OpenedRun;
        var block = _buildInfo?.FormatSupportBlock() ?? "HardwareTest diagnostics";
        var catalog = ProgramCatalog.SelfCheck();
        var catalogBlock = catalog.Count == 0
            ? "Catalog self-check: ok"
            : "Catalog self-check:" + Environment.NewLine + string.Join(Environment.NewLine, catalog);
        return string.Join(
            Environment.NewLine,
            block,
            $"RunId: {run?.RunId}",
            $"PlanId: {run?.PlanId}",
            $"ExecutionScope: {run?.ExecutionScopeText ?? "Not recorded"}",
            $"Result: {run?.Result}",
            $"Backend execution: {run?.ReferenceBackendResult?.ToString() ?? "Not separately recorded"}",
            run is null ? string.Empty : HardwareTest.Core.BenchReferences.BenchReferenceEvidence.Describe(run),
            $"SchemaVersion: {run?.StoredSchemaVersion}",
            $"AppVersion: {run?.AppVersion ?? "unknown"}",
            catalogBlock);
    }

    private static void TryDeleteExportScratch(string path)
    {
        try { Directory.Delete(path, recursive: true); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            System.Diagnostics.Trace.TraceWarning($"Could not delete export scratch directory '{path}': {ex.Message}");
        }
    }

    /// Latest issued PDFs export as `{kind}.pdf`, working copies under `working/`, and revision evidence under `history/`.
    public static IEnumerable<(string SourcePath, string RelativeName)> CollectExportReportFiles(TestRunRecord run)
        => CollectExportReportFiles(run, includeMissing: false, requireCurrentCanonicalReport: false);

    private static IEnumerable<(string SourcePath, string RelativeName)> CollectExportReportFiles(TestRunRecord run, bool includeMissing,
        bool requireCurrentCanonicalReport, Func<string, string>? resolvePath = null)
    {
        var files = new List<(string SourcePath, string RelativeName)>();
        var destinations = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        void Add(string? source, string destination)
        {
            if (string.IsNullOrWhiteSpace(source) || (!includeMissing && !File.Exists(source))) return;
            if (!destinations.Add(destination))
                throw new InvalidDataException($"Report evidence has a duplicate destination '{destination}'.");
            files.Add((source, destination));
        }
        foreach (var group in run.Reports.GroupBy(r => r.Kind, StringComparer.OrdinalIgnoreCase))
        {
            var issued = ReportRevisions.Latest(run, group.Key);
            if (requireCurrentCanonicalReport && issued is not null && !ReportAttestationService.MatchesCurrentRun(run, issued, resolvePath))
                issued = null;
            var working = group.FirstOrDefault(r => ReportArtifactRoles.IsWorking(r.Role));
            var kind = Uri.EscapeDataString(group.Key);
            if (issued is not null)
            {
                Add(issued.PdfPath, $"{kind}.pdf");
                Add(working?.PdfPath, Path.Combine("working", $"{kind}.pdf"));
            }
            else
            {
                Add(working?.PdfPath, $"{kind}.pdf");
            }

            var historyIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var revision in group.Where(r => ReportArtifactRoles.IsIssued(r.Role)))
            {
                var artifactId = revision.RevisionId ?? Path.GetFileNameWithoutExtension(revision.PdfPath);
                var baseId = Uri.EscapeDataString(string.IsNullOrWhiteSpace(artifactId) ? "unidentified" : artifactId);
                var id = baseId;
                var index = 1;
                while (!historyIds.Add(id))
                    id = FormattableString.Invariant($"{baseId}-{++index}");
                var history = Path.Combine("history", kind, id);
                Add(revision.PdfPath, Path.Combine(history, $"{kind}.pdf"));
                Add(revision.RunSnapshotPath, Path.Combine(history, "run.snapshot.json"));
                var stamp = includeMissing || ReportAttestationService.HasIntactIssuedFiles(run, revision)
                    ? ReportAttestationService.FindRecordedAttestation(run, revision)
                    : null;
                Add(stamp?.SidecarPath, Path.Combine(history, $"{kind}.attestation.json"));
                if (ReferenceEquals(revision, issued)) Add(stamp?.SidecarPath, $"{kind}.attestation.json");
            }
        }

        return files;
    }
}
