using HardwareTest.Core.Credentials;
using HardwareTest.Core.Hardware;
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
            RunEvidenceSnapshot? snapshot;
            TestRunRecord run;
            try
            {
                snapshot = await _runStore.LoadEvidenceSnapshotAsync(runId).ConfigureAwait(true);
                if (snapshot is null)
                {
                    Status = $"Export blocked: saved run.json is missing for {runId}. Restore this run's saved data or choose another run, then retry export. No package was written.";
                    return;
                }
                run = snapshot.Run;
                RunEvidenceFiles.Validate(run, runDir);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException
                                       or System.Text.Json.JsonException
                                       or HardwareTest.Core.Serialization.UnsupportedDocumentSchemaException
                                       or HardwareTest.Core.Serialization.SchemaReadOnlyException)
            {
                if (OwnsExportRequest(request))
                    Status = "Export blocked: saved report evidence could not be verified. Restore the original issued PDFs, snapshots, and attestation sidecars or choose another run, then retry export. No package was written. " + ex.Message;
                return;
            }
            if (!OwnsExportRequest(request)) return;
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
                var captured = CaptureExportEvidence(run, runDir, scratch);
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
                    foreach (var csv in EnumerateOwnedCsvFiles(csvDir))
                    {
                        var capturedCsv = Path.Combine(scratch, Guid.NewGuid().ToString("N"));
                        RunEvidenceFiles.CopyTo(runDir, csv, RunEvidenceLocation.OpenTapResults, capturedCsv);
                        files.Add((capturedCsv, Path.Combine("opentap-results", Path.GetRelativePath(csvDir, csv))));
                    }
                }

                var traces = CaptureInstrumentTraces(runDir, scratch);
                files.AddRange(traces);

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

                var publication = new ExportPublicationAuthorization(() => OwnsExportRequest(request)
                    && (authorization is not null || _attestation is null
                        || !_attestation.NeedsAttestation(run, ReportAttestationService.PackageKind)), authorization);
                var dest = _exportTargets.ExportPackage(target, $"run-{run.RunId}", files, publication);
                Status = $"Exported package to {dest}" + (traces.Count == 0 ? string.Empty : ". It includes the recorded instrument commands.");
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

    /// Support files, not evidence: one that cannot be read must not stop the export.
    private static List<(string SourcePath, string RelativeName)> CaptureInstrumentTraces(string runDir, string scratch)
    {
        var captured = new List<(string, string)>();
        foreach (var name in new[] { InstrumentIoTrace.FileName, InstrumentIoTrace.PreviousFileName })
        {
            try
            {
                var source = Path.Combine(runDir, name);
                if (!File.Exists(source)) continue;
                var copy = Path.Combine(scratch, Guid.NewGuid().ToString("N"));
                RunEvidenceFiles.CopyTo(runDir, source, RunEvidenceLocation.RunRoot, copy);
                captured.Add((copy, name));
            }
            catch (Exception error) { Serilog.Log.Warning(error, "Exporting without {TraceFile}.", name); }
        }
        return captured;
    }

    private static IReadOnlyList<string> EnumerateOwnedCsvFiles(string root)
    {
        var files = new List<string>();
        var pending = new Stack<DirectoryInfo>();
        pending.Push(new DirectoryInfo(root));
        while (pending.TryPop(out var directory))
        {
            RequireOrdinary(directory);
            foreach (var entry in directory.EnumerateFileSystemInfos())
            {
                entry.Refresh();
                if (!entry.Exists) throw new InvalidDataException("OpenTAP result evidence changed during export.");
                if ((entry.Attributes & FileAttributes.ReparsePoint) != 0 || entry.LinkTarget is not null)
                    throw new InvalidDataException("OpenTAP result evidence cannot traverse a filesystem link.");
                if ((entry.Attributes & FileAttributes.Directory) != 0)
                    pending.Push(new DirectoryInfo(entry.FullName));
                else if (string.Equals(entry.Extension, ".csv", StringComparison.OrdinalIgnoreCase))
                    files.Add(entry.FullName);
            }
            RequireOrdinary(directory);
        }
        return files;

        static void RequireOrdinary(DirectoryInfo directory)
        {
            directory.Refresh();
            if (!directory.Exists || (directory.Attributes & FileAttributes.ReparsePoint) != 0
                || directory.LinkTarget is not null)
            {
                throw new InvalidDataException("OpenTAP result evidence must use ordinary directories.");
            }
        }
    }

    private static Dictionary<string, string> CaptureExportEvidence(TestRunRecord run, string runDirectory, string scratch)
    {
        var captured = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var report in run.Reports)
        {
            var location = RunEvidenceFiles.LocationFor(report);
            Copy(report.PdfPath, location);
            if (ReportArtifactRoles.IsIssued(report.Role)) Copy(report.RunSnapshotPath, location);
        }
        foreach (var stamp in run.Attestations)
            Copy(stamp.SidecarPath, RunEvidenceFiles.LocationFor(stamp));
        return captured;

        void Copy(string? source, RunEvidenceLocation location)
        {
            if (string.IsNullOrWhiteSpace(source) || captured.ContainsKey(source)) return;
            var destination = Path.Combine(scratch, Guid.NewGuid().ToString("N"));
            RunEvidenceFiles.CopyTo(runDirectory, source, location, destination);
            captured.Add(source, destination);
        }
    }

    private static string? ExportEvidenceProblem(TestRunRecord run, Func<string, string>? resolvePath = null)
    {
        string Locate(string path)
        {
            return resolvePath?.Invoke(path) ?? path;
        }

        if (run.HasWorkerLoss) return "Partial worker diagnostics cannot be exported as a report package.";
        if (run.IsInProgress) return "Export blocked: wait for the run to finish.";
        if (run.IsDiagnosticSelection) return "Diagnostic selections support unsigned status PDFs only.";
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
