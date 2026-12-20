using System.Threading;
using System.Threading.Tasks;
using HardwareTest.Core.BenchReferences;
using HardwareTest.Core.Credentials;
using HardwareTest.Core.Diagnostics;
using HardwareTest.Core.Engine;
using HardwareTest.Core.Reporting;
using HardwareTest.Core.Runs;
using HardwareTest.Core.Settings;
using HardwareTest.Core.Storage;
using HardwareTest.Core.Time;
using HardwareTest.OpenTap.Host;
using ReactiveUI;
using ReactiveUI.SourceGenerators;

namespace HardwareTest.Features.Results;

public sealed class DutHistoryMetricRow
{
    public required string Channel { get; init; }
    public required string CurrentMeanText { get; init; }
    public required string PriorMeanText { get; init; }
    public required string PercentDeltaText { get; init; }
    public required string Severity { get; init; }
}

public sealed partial class RunReportItemViewModel : ReactiveObject
{
    public required string Kind { get; init; }
    public required string Title { get; init; }
    public required string PdfPath { get; init; }
    public required string GeneratedAtText { get; init; }
    public string Role { get; init; } = ReportArtifactRoles.Working;
    public string RoleLabel { get; init; } = "Working";
    public bool IsIssued { get; init; }
    [Reactive] private string _verificationText = "Unsigned";
    public string? RevisionId { get; init; }
    public int RevisionNumber { get; init; }
    public bool IsDefault { get; init; }
}

public partial class ResultsViewModel : ReactiveObject
{
    public const string AllFilter = "All";
    public const string NoneDutFilter = "(none)";
    public const string RegenerateReportsTip =
        "Recompiles working Typst PDFs from this run's saved run.json. This is full PDF generation (not a lighter intermediate-only refresh). Issued signed copies stay in place; regenerate does not replace them.";
    public const string ExportPackageHelp =
        "Copies working and issued PDFs, run.json, attestation sidecars, and optional CSV. When an issued copy exists it is exported as the {kind}.pdf operators hand off. Destinations come from inserted removable media and Settings → Export directory. Local exports under the data folder are listed only when neither of those is available.";
    private readonly IRunStore _runStore;
    private readonly IReportService _reportService;
    private readonly IDutHistoryService? _dutHistory;
    private readonly IExportTargetService? _exportTargets;
    private readonly OperatorSession? _operatorSession;
    private readonly IClock _clock;
    private readonly IRunComparisonService? _comparison;
    private readonly BuildInfo? _buildInfo;
    private readonly IReportAttestationService? _attestation;
    private readonly AppSettings? _settings;
    private readonly List<TestRunSummary> _allRuns = [];
    private readonly SemaphoreSlim _busyGate = new(1, 1);
    private bool _suppressAutoOpen;

    public ResultsViewModel(
        IRunStore runStore,
        IReportService reportService,
        IDutHistoryService? dutHistory = null,
        IExportTargetService? exportTargets = null,
        OperatorSession? operatorSession = null,
        IClock? clock = null,
        IRunComparisonService? comparison = null,
        BuildInfo? buildInfo = null,
        IReportAttestationService? attestation = null,
        AppSettings? settings = null,
        IBenchReferenceStore? benchReferenceStore = null,
        IRunControl? runControl = null,
        ISettingsStore? settingsStore = null)
    {
        _runStore = runStore;
        _reportService = reportService;
        _dutHistory = dutHistory;
        _exportTargets = exportTargets;
        _operatorSession = operatorSession;
        _clock = clock ?? SystemClock.Instance;
        _comparison = comparison;
        _buildInfo = buildInfo;
        _attestation = attestation;
        _settings = settings;
        ReferencePromotion = new BenchReferencePromotionViewModel(benchReferenceStore, _clock,
            () => _settings?.IsEngineerDebugMode == true && runControl?.IsRunning != true, RunOnUiAsync);
        settingsStore?.AppSettingsSaved += (_, _) => PostToUi(() =>
            {
                RefreshAvailableExportTargets();
                ReferencePromotion.RefreshPermissions();
                this.RaisePropertyChanged(nameof(ShowReferencePromotion));
            });

        runControl?.PropertyChanged += (_, _) => PostToUi(ReferencePromotion.RefreshPermissions);
        Runs = [];
        StepDetails = [];
        SampleDetails = [];
        PresentationTiles = [];
        HistoryMetrics = [];
        ComparisonMetrics = [];
        ReportItems = [];
        ExportTargets = [];
        ResultFilterOptions = [AllFilter, nameof(RunResult.Passed), nameof(RunResult.Failed), "Other"];
        PlanFilterOptions = [AllFilter];
        DutFilterOptions = [AllFilter];
        ResultFilter = AllFilter;
        PlanFilter = AllFilter;
        DutFilter = AllFilter;
        OperatorFilter = AllFilter;
        DateFilter = DateAll;
        ClearFailedStepsFilterCommand = ReactiveCommand.Create(() =>
        {
            ShowFailedStepsOnly = false;
        });
        RefreshCommand = ReactiveCommand.CreateFromTask(RefreshResultsAndExportTargetsAsync);
        OpenCommand = ReactiveCommand.CreateFromTask(OpenAsync);
        OpenDefaultReportCommand = ReactiveCommand.CreateFromTask(OpenDefaultReportAsync);
        ReprintCommand = ReactiveCommand.CreateFromTask(ReprintAsync);
        OpenReportCommand = ReactiveCommand.CreateFromTask<RunReportItemViewModel?>(OpenReportAsync);
        ExportPackageCommand = ReactiveCommand.CreateFromTask(ExportPackageAsync);
        CaptureAttestationCommand = ReactiveCommand.CreateFromTask(CaptureAttestationAsync);
        UsePresenceAttestationCommand = ReactiveCommand.CreateFromTask(UsePresenceAttestationAsync);
        CancelAttestationCommand = ReactiveCommand.Create(CancelAttestation);
        ClearFiltersCommand = ReactiveCommand.Create(ResetFilters);
        CloseDetailCommand = ReactiveCommand.Create(() =>
        {
            _ = Interlocked.Increment(ref _detailVersion);
            ShowDetail = false;
            HistorySummary = string.Empty;
            HistorySeverity = string.Empty;
            HasHistory = false;
            HistoryMetrics.Clear();
            ClearPresentationTiles();
            ClearTimingPresentation();
            ReportItems.Clear();
            HasReports = false;
            HasAttestation = false;
            AttestationSummary = string.Empty;
            SchemaBadge = string.Empty;
            HasSchemaBadge = false;
            SchemaWarning = string.Empty;
            HasSchemaWarning = false;
            ShowFailedStepsOnly = false;
            FirstFailSummary = string.Empty;
            HasFirstFail = false;
            TriageSummary = string.Empty;
            DismissAttestationPrompt();
            ClearComparison();
        });
        NavigateToRunCommand = ReactiveCommand.Create(
            () => NavigateToRunRequested?.Invoke(this, EventArgs.Empty));

        WaveformOverlay.PropertyChanged += (_, args) =>
        {
            if (args.PropertyName == nameof(WaveformOverlay.SelectedReferenceRun))
                _ = LoadWaveformComparisonAsync(WaveformOverlay.SelectedReferenceRun);
        };
        PropertyChanged += (_, args) =>
        {
            if (args.PropertyName == nameof(SelectedWaveform)) RefreshWaveformOverlay();
            if (args.PropertyName == nameof(OpenedRun))
            {
                this.RaisePropertyChanged(nameof(RunIdentityText));
                this.RaisePropertyChanged(nameof(ReferenceEvidenceText));
                this.RaisePropertyChanged(nameof(HasReferenceEvidence));
                this.RaisePropertyChanged(nameof(ShowReferencePromotion));
                ReferencePromotion.Configure(OpenedRun?.HasWorkerLoss == true ? null : OpenedRun);
                ResetEvaluatedRows();
            }
            if (args.PropertyName == nameof(OpenedRun) && !ReferenceEquals(OpenedRun, _pendingAttestationRun)) DismissAttestationPrompt();
            if (args.PropertyName is nameof(EvaluatedSearch) or nameof(ShowFailedMetricsOnly))
                RebuildEvaluatedRows();
            if (args.PropertyName is nameof(SearchText) or nameof(ResultFilter)
                or nameof(PlanFilter) or nameof(DutFilter)
                or nameof(OperatorFilter) or nameof(DateFilter))
            {
                if (!_resettingFilters) ApplyFilters();
            }
            else if (args.PropertyName == nameof(ShowFailedStepsOnly) && OpenedRun is not null)
            {
                RebuildStepDetails();
            }
            else if (args.PropertyName == nameof(SelectedRun) && !_suppressAutoOpen)
            {
                OnRunSelectionChanged();
            }
        };

        RefreshExportTargets();
    }

    public BenchReferencePromotionViewModel ReferencePromotion { get; }
    public bool HasReferenceEvidence => OpenedRun is { IsDiagnosticSelection: false, ReferenceRules.Count: > 0 } or { ReferenceUses.Count: > 0 };
    public bool ShowReferencePromotion => _settings?.IsEngineerDebugMode == true && OpenedRun is { HasWorkerLoss: false, IsDiagnosticSelection: false, ReferenceRules.Count: > 0 };
    public string ReferenceEvidenceText => OpenedRun is { } run
        ? $"Backend execution: {run.ReferenceBackendResult?.ToString() ?? "Not separately recorded"}\n{BenchReferenceEvidence.Describe(run)}" : string.Empty;
}
