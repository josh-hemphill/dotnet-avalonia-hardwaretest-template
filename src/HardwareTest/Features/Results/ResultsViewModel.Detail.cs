using System.Collections.ObjectModel;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;
using HardwareTest.Core.Credentials;
using HardwareTest.Core.Reporting;
using HardwareTest.Core.Runs;
using HardwareTest.Core.Storage;
using HardwareTest.Core.Text;
using HardwareTest.Features.Presentation;
using HardwareTest.OpenTap.Host;
using HardwareTest.UiThreading;
using ReactiveUI;
using ReactiveUI.SourceGenerators;

namespace HardwareTest.Features.Results;

/// Detail pane, default-report open, history tiles, and regenerate — not list/filter chrome.
public partial class ResultsViewModel
{
    /// Caps sidebar step/sample rows — ItemsControl is not virtualized inside the detail scroller.
    private const int SidebarDetailCap = 200;

    /// Test seam: routes UI work synchronously instead of through the Avalonia dispatcher.
    public Action<Action>? UiScheduler { get; set; }

    private void PostToUi(Action action) => UiDispatch.Post(action, UiScheduler);

    private Task RunOnUiAsync(Action action) => UiDispatch.RunAsync(action, UiScheduler);

    private long _detailVersion;
    private long _openingVersion;

    private bool OwnsDetail(long version, string? runId)
        => Volatile.Read(ref _detailVersion) == version
            && string.Equals(SelectedRun?.RunId, runId, StringComparison.OrdinalIgnoreCase);

    private void OnRunSelectionChanged()
    {
        if (OpenedRun is { } open && !string.Equals(open.RunId, SelectedRun?.RunId, StringComparison.OrdinalIgnoreCase))
        {
            ApplyOpenedRun(null);
        }

        if (SelectedRun is not null) _ = OpenAsync();
        // The list also clears its selection while it reloads. Only another choice, or closing
        // the detail, may replace a result someone asked to open.
        else if (Volatile.Read(ref _openingVersion) != Volatile.Read(ref _detailVersion))
            _ = Interlocked.Increment(ref _detailVersion);
    }

    public ObservableCollection<TestRunSummary> Runs { get; }
    public ObservableCollection<string> StepDetails { get; }
    public ObservableCollection<string> SampleDetails { get; }
    public ObservableCollection<PresentationTileViewModel> PresentationTiles { get; }
    public ObservableCollection<PresentationTileViewModel> WaveformTiles { get; } = [];
    [Reactive] private PresentationTileViewModel? _selectedWaveform;
    [Reactive] private bool _hasWaveforms;
    public ObservableCollection<MeasurementEventMark> TimingEvents { get; } = [];
    public ObservableCollection<DutHistoryMetricRow> HistoryMetrics { get; }
    public ObservableCollection<RunReportItemViewModel> ReportItems { get; }
    public ObservableCollection<ExportTarget> ExportTargets { get; }
    public ObservableCollection<string> ResultFilterOptions { get; }
    public ObservableCollection<string> PlanFilterOptions { get; }
    public ObservableCollection<string> DutFilterOptions { get; }
    public ReactiveCommand<ReactiveUI.Primitives.RxVoid, ReactiveUI.Primitives.RxVoid> RefreshCommand { get; }
    public ReactiveCommand<ReactiveUI.Primitives.RxVoid, ReactiveUI.Primitives.RxVoid> OpenCommand { get; }
    public ReactiveCommand<ReactiveUI.Primitives.RxVoid, ReactiveUI.Primitives.RxVoid> OpenDefaultReportCommand { get; }
    public ReactiveCommand<ReactiveUI.Primitives.RxVoid, ReactiveUI.Primitives.RxVoid> ReprintCommand { get; }
    public ReactiveCommand<RunReportItemViewModel?, ReactiveUI.Primitives.RxVoid> OpenReportCommand { get; }
    public ReactiveCommand<ReactiveUI.Primitives.RxVoid, ReactiveUI.Primitives.RxVoid> ExportPackageCommand { get; }
    public ReactiveCommand<ReactiveUI.Primitives.RxVoid, ReactiveUI.Primitives.RxVoid> CaptureAttestationCommand { get; }
    public ReactiveCommand<ReactiveUI.Primitives.RxVoid, ReactiveUI.Primitives.RxVoid> UsePresenceAttestationCommand { get; }
    public ReactiveCommand<ReactiveUI.Primitives.RxVoid, ReactiveUI.Primitives.RxVoid> CancelAttestationCommand { get; }
    public ReactiveCommand<ReactiveUI.Primitives.RxVoid, ReactiveUI.Primitives.RxVoid> CloseDetailCommand { get; }
    public ReactiveCommand<ReactiveUI.Primitives.RxVoid, ReactiveUI.Primitives.RxVoid> NavigateToRunCommand { get; }
    public ReactiveCommand<ReactiveUI.Primitives.RxVoid, ReactiveUI.Primitives.RxVoid> ClearFailedStepsFilterCommand { get; }

    [Reactive] private TestRunSummary? _selectedRun;
    [Reactive] private TestRunRecord? _openedRun;
    [Reactive] private RunReportItemViewModel? _selectedReportItem;
    [Reactive] private bool _showDetail;
    [Reactive] private string _status = "Loading runs…";
    [Reactive] private string _historySummary = string.Empty;
    [Reactive] private string _historySeverity = string.Empty;
    [Reactive] private bool _hasHistory;
    [Reactive] private bool _hasPresentationTiles;
    [Reactive] private bool _hasTimingStrip;
    [Reactive] private double _timingDurationSec;
    [Reactive] private IReadOnlyList<(double T0, double T1)> _timingSpans = [];
    [Reactive] private bool _hasReports;
    [Reactive] private bool _hasAttestation;
    [Reactive] private string _attestationSummary = string.Empty;
    [Reactive] private string _searchText = string.Empty;
    [Reactive] private string _resultFilter = AllFilter;
    [Reactive] private string _planFilter = AllFilter;
    [Reactive] private string _dutFilter = AllFilter;
    [Reactive] private string _filterStatus = string.Empty;
    [Reactive] private string _schemaBadge = string.Empty;
    [Reactive] private bool _hasSchemaBadge;
    [Reactive] private string _schemaWarning = string.Empty;
    [Reactive] private bool _hasSchemaWarning;
    [Reactive] private ExportTarget? _selectedExportTarget;
    [Reactive] private bool _hasExportTargets;
    [Reactive] private bool _isBusy;

    public event EventHandler<string>? ReportOpened;
    public event EventHandler<ReportActionAuthorization>? CertifiedPrintReady;

    public bool HasRuns => Runs.Count > 0;

    public bool HasSchemaDrift => _allRuns.Any(r => r.IsSchemaReadOnly);

    public string SchemaDriftSummary =>
        HasSchemaDrift
            ? "One or more runs use a read-only schema on this app."
            : string.Empty;

    /// Raised when the operator wants to navigate to the Run page from the empty state.
    public event EventHandler? NavigateToRunRequested;

    public async Task OpenSelectedRunAsync() => await OpenAsync();

    /// Opens the catalog-configured default PDF for the selected/opened run (double-click).
    public Task OpenSelectedRunDefaultReportAsync() => OpenDefaultReportAsync();

    public Task LoadRunsAsync() => RefreshAsync();

    /// Reloads the run list and selects the matching run when present.
    public async Task OpenRunByIdAsync(string? runId)
    {
        if (string.IsNullOrWhiteSpace(runId))
        {
            await RefreshAsync().ConfigureAwait(false);
            return;
        }

        var version = Interlocked.Increment(ref _detailVersion);
        Volatile.Write(ref _openingVersion, version);
        await RefreshAsync().ConfigureAwait(false);
        var found = false;
        await RunOnUiAsync(() =>
        {
            if (Volatile.Read(ref _detailVersion) != version) return;
            Volatile.Write(ref _openingVersion, 0);
            var stored = _allRuns.FirstOrDefault(r => string.Equals(r.RunId, runId, StringComparison.OrdinalIgnoreCase));
            if (stored is null)
            {
                ApplyOpenedRun(null);
                Status = $"Run '{ShortId.Display(runId)}' not found in history.";
                return;
            }

            if (stored.Result == RunResult.Failed)
            {
                ResultFilter = nameof(RunResult.Failed);
                ApplyFilters();
            }

            var match = Runs.FirstOrDefault(r => string.Equals(r.RunId, runId, StringComparison.OrdinalIgnoreCase));
            if (match is null)
            {
                WidenFiltersForHiddenRun(stored.Result == RunResult.Failed);
                match = Runs.FirstOrDefault(r => string.Equals(r.RunId, runId, StringComparison.OrdinalIgnoreCase));
            }

            if (match is null)
            {
                ApplyOpenedRun(null);
                Status = $"Run '{ShortId.Display(runId)}' not found in history.";
                return;
            }

            var wasSuppressed = _suppressAutoOpen;
            _suppressAutoOpen = true;
            try { SelectedRun = match; }
            finally { _suppressAutoOpen = wasSuppressed; }
            if (OpenedRun is { } open && !string.Equals(open.RunId, runId, StringComparison.OrdinalIgnoreCase))
                ApplyOpenedRun(null);
            found = true;
        }).ConfigureAwait(false);
        if (found) await OpenAsync(version, runId).ConfigureAwait(false);
    }

    private async Task RefreshAsync()
    {
        await _busyGate.WaitAsync().ConfigureAwait(false);
        try
        {
            await RunOnUiAsync(() => IsBusy = true).ConfigureAwait(false);
            _operatorSession?.TouchActivity();
            var listed = await _runStore.ListAsync().ConfigureAwait(false);
            await RunOnUiAsync(() =>
            {
                _allRuns.Clear();
                foreach (var run in listed)
                {
                    _allRuns.Add(run);
                }

                RebuildFilterOptions();
                ApplyFilters();
                Status = _allRuns.Count == 0 ? "No runs yet." : $"Loaded {_allRuns.Count} run(s).";
            }).ConfigureAwait(false);
        }
        finally
        {
            await RunOnUiAsync(() => IsBusy = false).ConfigureAwait(false);
            _ = _busyGate.Release();
        }
    }

    private Task OpenAsync()
        => OpenAsync(Interlocked.Increment(ref _detailVersion), SelectedRun?.RunId);

    private async Task OpenAsync(long version, string? runId)
    {
        if (runId is null)
        {
            await PublishDetailAsync(version, runId, () => Status = "Select a run first.").ConfigureAwait(false);
            return;
        }

        try
        {
            TestRunRecord? opened;
            try
            {
                opened = await _runStore.LoadAsync(runId).ConfigureAwait(false);
            }
            catch (InvalidDataException error)
            {
                await PublishDetailAsync(version, runId, () =>
                {
                    ApplyOpenedRun(null);
                    Status = $"Cannot open this saved result. {error.Message}";
                }).ConfigureAwait(false);
                return;
            }

            await PublishDetailAsync(version, runId, () => ApplyOpenedRun(opened)).ConfigureAwait(false);
            if (opened is null || opened.HasWorkerLoss || !OwnsDetail(version, runId)) return;
            if (_comparison is not null)
            {
                var comparison = await _comparison.CompareToPreviousAsync(opened).ConfigureAwait(false);
                await PublishDetailAsync(version, runId, () => ApplyComparison(comparison)).ConfigureAwait(false);
            }

            if (_dutHistory is not null && OwnsDetail(version, runId))
            {
                var report = await _dutHistory.AnalyzeAsync(opened).ConfigureAwait(false);
                await PublishDetailAsync(version, runId, () => ApplyDutHistory(report)).ConfigureAwait(false);
            }
        }
        catch (Exception error)
        {
            await PublishDetailAsync(version, runId, () => Status = $"Open failed: {error.Message}").ConfigureAwait(false);
        }
    }

    private Task PublishDetailAsync(long version, string? runId, Action publish)
        => RunOnUiAsync(() =>
        {
            if (OwnsDetail(version, runId)) publish();
        });

    private void ClearTimingPresentation()
    {
        TimingEvents.Clear();
        HasTimingStrip = false;
        TimingDurationSec = 0;
        TimingSpans = [];
    }

    private void ClearPresentationTiles()
    {
        SelectedWaveform = null;
        WaveformTiles.Clear();
        PresentationTiles.Clear();
        ResetGauges();
        HasWaveforms = false;
        HasPresentationTiles = false;
    }

    private void ApplyOpenedRun(TestRunRecord? opened)
    {
        // A store may return the same object when a closed detail is reopened.
        if (opened is not null && ReferenceEquals(OpenedRun, opened)) ResetEvaluatedRows();
        OpenedRun = opened;
        ShowRecoveryPage();
        SampleDetails.Clear();
        ClearPresentationTiles();
        ConfigureWaveformOverlay(opened);
        ClearTimingPresentation();
        ClearComparison();
        HistorySummary = string.Empty;
        HistorySeverity = string.Empty;
        HasHistory = false;
        HistoryMetrics.Clear();
        ReportItems.Clear();
        HasReports = false;
        HasAttestation = false;
        AttestationSummary = string.Empty;
        SchemaBadge = string.Empty;
        HasSchemaBadge = false;
        SchemaWarning = string.Empty;
        HasSchemaWarning = false;
        if (OpenedRun is null)
        {
            ShowDetail = false;
            Status = "Run not found.";
            RebuildStepDetails();
            return;
        }

        ShowDetail = true;
        if (OpenedRun.IsSchemaReadOnly)
        {
            SchemaBadge = "Read-only";
            HasSchemaBadge = true;
            SchemaWarning = HardwareTest.Core.Serialization.DocumentSchemaGate.Evaluate(
                HardwareTest.Core.Serialization.SchemaDocumentTypes.TestRunRecord,
                OpenedRun.StoredSchemaVersion > 0 ? OpenedRun.StoredSchemaVersion : OpenedRun.SchemaVersion,
                HardwareTest.Core.Serialization.SchemaVersions.TestRunRecord, OpenedRun.AppVersion).FormatOperatorWarning();
            HasSchemaWarning = true;
        }

        ShowFailedStepsOnly = OpenedRun.Result == RunResult.Failed;
        RebuildStepDetails();

        foreach (var sample in OpenedRun.Samples.Take(SidebarDetailCap))
        {
            SampleDetails.Add(sample.ToDisplayLine());
        }

        if (OpenedRun.Samples.Count > SidebarDetailCap)
        {
            SampleDetails.Add($"…and {OpenedRun.Samples.Count - SidebarDetailCap} more samples (see run.json / report).");
        }

        var marks = SeriesTimingChrome.ToMarks(OpenedRun.Events);
        foreach (var mark in marks)
        {
            TimingEvents.Add(mark);
        }

        foreach (var tile in PresentationRoleMap.BuildFromStoredSamples(OpenedRun.Samples))
        {
            if (tile.IsChart && tile.UsesTimeAxis)
            {
                tile.SetTimingChrome(
                    marks,
                    SeriesTimingChrome.OutOfBandSpans(
                        tile.Xs,
                        tile.Ys,
                        tile.YsLength,
                        tile.LimitLow,
                        tile.LimitHigh));
            }

            PresentationTiles.Add(tile);
            if (tile.IsChart) WaveformTiles.Add(tile);
        }

        SelectedWaveform = WaveformTiles.FirstOrDefault(tile => tile.IsCapture) ?? WaveformTiles.FirstOrDefault();
        HasWaveforms = WaveformTiles.Count > 0;
        ResetGauges();
        HasPresentationTiles = PresentationTiles.Any(t => !t.IsStrip);
        var chart = PresentationTiles.FirstOrDefault(t => t.IsChart && t.UsesTimeAxis);
        TimingSpans = chart?.OutOfBandSpans ?? [];
        TimingDurationSec = SeriesTimingChrome.StripDurationSec(
            TimingEvents,
            chart is { YsLength: > 0 } ? chart.Xs[chart.YsLength - 1] : null);
        HasTimingStrip = TimingEvents.Count > 0 || TimingSpans.Count > 0 || PresentationTiles.Any(t => t.IsStrip);
        LoadReportItems(OpenedRun);
        LoadAttestation(OpenedRun);

        Status = OpenedRun.WorkerDeliveryResult is { } original
            ? $"Worker delivery failed. Original result {original}. Retained {OpenedRun.Samples.Count} samples for review only."
            : OpenedRun.WorkerLoss?.Description ?? $"Opened run {ShortId.Display(OpenedRun.RunId)} ({OpenedRun.Result}) · {OpenedRun.Steps.Count} steps · {OpenedRun.Samples.Count} samples";

        // Detail pane only — default PDF is opened via double-click / OpenDefaultReportCommand.
    }

    private void ApplyDutHistory(DutHistoryReport report)
    {
        HistorySummary = report.OperatorSummary;
        HistorySeverity = report.OverallSeverity.ToString();
        HasHistory = !string.IsNullOrWhiteSpace(report.OperatorSummary);
        HistoryMetrics.Clear();
        foreach (var metric in report.Metrics)
        {
            HistoryMetrics.Add(new DutHistoryMetricRow
            {
                Channel = metric.Channel,
                CurrentMeanText = metric.CurrentMean.ToString("G6", CultureInfo.InvariantCulture),
                PriorMeanText = metric.PriorMean?.ToString("G6", CultureInfo.InvariantCulture) ?? "—",
                PercentDeltaText = metric.PercentDelta is { } d
                    ? d.ToString("0.#", CultureInfo.InvariantCulture) + "%"
                    : "—",
                Severity = metric.Severity.ToString(),
            });
        }
    }

    private void LoadReportItems(TestRunRecord run)
    {
        var selectedPath = SelectedReportItem?.PdfPath;
        ReportItems.Clear();
        var defaultKind = run.DefaultReportKind ?? ProgramCatalog.ResolveDefaultReportKind(run.PlanId);
        if (run.Reports.Count > 0)
        {
            foreach (var artifact in run.Reports
                         .Where(a => !string.IsNullOrWhiteSpace(a.PdfPath))
                         .OrderBy(a => a.Kind, StringComparer.OrdinalIgnoreCase)
                         .ThenBy(a => ReportArtifactRoles.IsIssued(a.Role) ? 1 : 0))
            {
                var issued = ReportArtifactRoles.IsIssued(artifact.Role);
                var stamp = issued ? ReportAttestationService.FindRecordedAttestation(run, artifact) : null;
                ReportItems.Add(new RunReportItemViewModel
                {
                    Kind = artifact.Kind,
                    Title = string.IsNullOrWhiteSpace(artifact.Title) ? artifact.Kind : artifact.Title,
                    PdfPath = artifact.PdfPath,
                    GeneratedAtText = artifact.GeneratedAt.ToString("u", CultureInfo.InvariantCulture),
                    Role = artifact.Role,
                    RoleLabel = issued ? "Issued" : ReportArtifactRoles.IsWorking(artifact.Role) ? "Working" : artifact.Role,
                    IsIssued = issued,
                    RevisionId = artifact.RevisionId,
                    RevisionNumber = artifact.RevisionNumber,
                    VerificationText = issued
                        ? $"Verifying · {stamp?.DisplayName ?? "Unknown signer"} · {stamp?.CapturedAt:u} · revision {artifact.RevisionNumber}"
                        : "Unsigned · working copy",
                    IsDefault = ReportArtifactRoles.IsWorking(artifact.Role)
                                && string.Equals(artifact.Kind, defaultKind, StringComparison.OrdinalIgnoreCase),
                });
            }
        }


        SelectedReportItem = ReportItems.FirstOrDefault(r => ReportAttestationService.PathEquals(r.PdfPath, selectedPath)) ?? ReportItems.FirstOrDefault(r => r.IsDefault) ?? ReportItems.FirstOrDefault();
        HasReports = ReportItems.Count > 0;
        _ = VerifyReportItemsAsync(run, [.. ReportItems.Where(r => r.IsIssued)]);
    }

    private async Task VerifyReportItemsAsync(TestRunRecord run, RunReportItemViewModel[] items)
    {
        var labels = await Task.Run(() => items.Select(item =>
        {
            var artifact = run.Reports.FirstOrDefault(a => a.RevisionId == item.RevisionId
                && ReportAttestationService.PathEquals(a.PdfPath, item.PdfPath) && string.Equals(a.Kind, item.Kind, StringComparison.OrdinalIgnoreCase));
            var stamp = artifact is null ? null : ReportAttestationService.FindForArtifact(run, artifact);
            var label = "Verification failed";
            try
            {
                if (string.Equals(stamp?.Kind, AttestationKind.Presence, StringComparison.OrdinalIgnoreCase))
                    label = "Presence recorded · fresh capture required";
                else if (_attestation?.HasValidAttestationForPdf(run, item.Kind, item.PdfPath) == true)
                    label = stamp?.Algorithm == AttestationAlgorithm.MockHmac ? "Digitally signed (mock)" : "Digitally signed";
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Text.Json.JsonException) { }
            return $"{label} · {stamp?.DisplayName ?? "Unknown signer"} · {stamp?.CapturedAt:u} · revision {item.RevisionNumber}";
        }).ToArray()).ConfigureAwait(false);
        await RunOnUiAsync(() =>
        {
            if (!ReferenceEquals(OpenedRun, run)) return;
            for (var i = 0; i < items.Length; i++) if (ReportItems.Contains(items[i])) items[i].VerificationText = labels[i];
        }).ConfigureAwait(false);
    }

    private void LoadAttestation(TestRunRecord run)
    {
        var attestation = ReportAttestationService.Find(run, ReportKinds.Certification);
        HasAttestation = attestation is not null;
        AttestationSummary = attestation is null ? string.Empty : ReportAttestationStamp.FormatSummary(attestation);
    }

    private string? DetailActionRunId => SelectedRun?.RunId ?? (ShowDetail ? OpenedRun?.RunId : null);

    private bool OwnsDetailAction(long version, string? runId)
        => Volatile.Read(ref _detailVersion) == version
            && string.Equals(DetailActionRunId, runId, StringComparison.OrdinalIgnoreCase);

    private Task PublishDetailActionAsync(long version, string? runId, Action publish)
        => RunOnUiAsync(() =>
        {
            if (OwnsDetailAction(version, runId)) publish();
        });

    private async Task OpenDefaultReportAsync()
    {
        var runId = DetailActionRunId;
        var version = Volatile.Read(ref _detailVersion);
        try
        {
            var run = runId is null ? null : OpenedRun is { } open && string.Equals(open.RunId, runId, StringComparison.OrdinalIgnoreCase)
                ? open : await _runStore.LoadAsync(runId).ConfigureAwait(false);
            await PublishDetailActionAsync(version, runId, () =>
            {
                if (run is null)
                {
                    Status = "Select a run first.";
                    return;
                }

                var path = ResolveDefaultReportPath(run);
                if (path is null || !File.Exists(path))
                {
                    Status = "Default report PDF not found.";
                    return;
                }

                var openedKind = run.Reports.First(report => ReportArtifactRoles.IsWorking(report.Role) && report.PdfPath == path).Kind;
                ReportOpened?.Invoke(this, path);
                Status = $"Opened default report ({openedKind}).";
            }).ConfigureAwait(false);
        }
        catch (Exception error) when (error is InvalidDataException or IOException or System.Text.Json.JsonException or UnauthorizedAccessException)
        {
            await PublishDetailActionAsync(version, runId, () => Status = $"Cannot open this saved result. {error.Message}").ConfigureAwait(false);
        }
    }

    /// Picks the catalog default working PDF, then status, then the first working artifact.
    public static string? ResolveDefaultReportPath(TestRunRecord run)
        => ReportAttestationService.ResolveDefaultWorkingPdfPath(run,
            run.DefaultReportKind ?? ProgramCatalog.ResolveDefaultReportKind(run.PlanId));

    private Task OpenReportAsync(RunReportItemViewModel? item)
    {
        if (item is null || string.IsNullOrWhiteSpace(item.PdfPath) || !File.Exists(item.PdfPath))
        {
            Status = "Report PDF not found.";
            return Task.CompletedTask;
        }

        ReportOpened?.Invoke(this, item.PdfPath);
        Status = $"Opened {item.Title}.";
        return Task.CompletedTask;
    }

    private async Task ReprintAsync()
    {
        var runId = DetailActionRunId;
        var version = Volatile.Read(ref _detailVersion);
        if (runId is null)
        {
            Status = "Select a run first.";
            return;
        }

        await _busyGate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (!OwnsDetailAction(version, runId)) return;
            await RunOnUiAsync(() => IsBusy = true).ConfigureAwait(false);
            try
            {
                var run = await _runStore.LoadAsync(runId).ConfigureAwait(false);
                if (run is null || run.HasWorkerLoss)
                {
                    var reason = run is null ? "Run not found." : "Partial worker diagnostics cannot generate reports.";
                    await PublishDetailActionAsync(version, runId, () => Status = reason).ConfigureAwait(false);
                    return;
                }
                var history = _dutHistory is null ? null : await _dutHistory.AnalyzeAsync(run).ConfigureAwait(false);
                IReadOnlyList<string> kinds = run.Reports
                    .Where(r => ReportArtifactRoles.IsWorking(r.Role))
                    .Select(r => r.Kind)
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToArray();
                if (run.IsDiagnosticSelection)
                {
                    kinds = [ReportKinds.Status];
                }
                else if (kinds.Count == 0)
                {
                    kinds = run.RequestedReportKinds.Count > 0 ? run.RequestedReportKinds : ProgramCatalog.ResolveReportKinds(run.PlanId);
                }

                if (!OwnsDetailAction(version, runId)) return;
                var artifacts = await _reportService.GenerateReportsAsync(run, kinds, history).ConfigureAwait(false);
                await PublishDetailActionAsync(version, runId, () =>
                {
                    OpenedRun = run;
                    LoadReportItems(run);
                    LoadAttestation(run);
                    Status = $"Regenerated {artifacts.Count} report(s).";
                    var primary = ResolveDefaultReportPath(run);
                    if (primary is not null) ReportOpened?.Invoke(this, primary);
                }).ConfigureAwait(false);
            }
            catch (Exception error)
            {
                await PublishDetailActionAsync(version, runId, () => Status = $"Regenerate failed: {error.Message}").ConfigureAwait(false);
            }
        }
        finally
        {
            try { await RunOnUiAsync(() => IsBusy = false).ConfigureAwait(false); }
            finally { _ = _busyGate.Release(); }
        }
    }
}
