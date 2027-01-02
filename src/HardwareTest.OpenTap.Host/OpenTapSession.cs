using System.Collections.Frozen;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Text.Json;
using HardwareTest.Core.BenchReferences;
using HardwareTest.Core.Hardware;
using HardwareTest.Core.Runs;
using HardwareTest.Core.Settings;
using HardwareTest.Core.Spectra;
using HardwareTest.Core.Time;
using HardwareTest.MachinePolicy;
using HardwareTest.OpenTap.Plugins.Basic;
using OpenTap;
using Serilog;
using ILogger = Serilog.ILogger;

namespace HardwareTest.OpenTap.Host;

/// OpenTAP-backed run session used by the killable worker process.
/// Façade over <see cref="OpenTapRunContext"/>, <see cref="OpenTapHostCatalog"/>, and station/plan helpers.
/// Host tests may construct this in-process as the documented test-only host
/// (serial <c>OpenTapSerial</c> suite). The UI process uses <c>OpenTapWorkerClient</c>.
public sealed partial class OpenTapSession : IOpenTapSession, INotifyPropertyChanged
{
    private readonly ILogger _logger;
    private readonly AppSettings _settings;
    private readonly object _sync = new();
    private readonly OpenTapHostCatalog _catalog;
    private readonly Func<PhysicalPolicySnapshot> _machinePolicy;
    private TestPlan? _plan;
    private PlanExecutionAdmission? _executionAdmission;
    private IReadOnlyDictionary<string, string> _stationSlotAddresses = FrozenDictionary<string, string>.Empty;
    private List<Instrument> _instruments = [];
    private HardwareDut? _dut;
    private DutIdentity? _dutIdentity;
    private List<OpenTapStepNode> _stepTree = [];
    private OpenTapStepTree.RootPathHistory _rootPaths = new();
    private List<OpenTapInstrumentSlot> _slots = [];
    private readonly IBenchOperationCoordinator? _bench;
    private readonly bool _cancelExecuteWithToken;
    private readonly IClock _clock;
    private readonly ExecutionResourceLimits? _resourceLimits;
    private readonly Action<TestPlan>? _bindFixtureDevices;
    internal SimulatedDcStation? SimulatedShutdown { get; init; }
    /// 0 = idle, 1 = a run holds the single-flight gate.
    private int _runGate;
    private bool _editingPlan;
    private RunStopState? _admittedRunStop;
    private sealed class RunStopState(CancellationTokenSource source)
    {
        internal readonly CancellationTokenSource Source = source;
        internal int Controls;
        internal bool Terminal;
        internal readonly TaskCompletionSource Drained = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }
    private Exception? _bindingRestoreFailure;
    private OpenTapRunContext? _activeContext;
    private bool _pausedBeforeRun;
    private bool _referenceAcceptancePrepared;
    private long _planGeneration;
    private long _stationGeneration;

    /// <param name="cancelExecuteWithToken">
    /// The Worker registers the run token to abort the isolated engine thread during
    /// <c>TestPlan.Execute</c>. With the default false, ordinary in-process stops are cooperative.
    /// Both modes explicitly stop the engine when a physical handoff fails or is declined.
    /// </param>
    public OpenTapSession(
        AppSettings? settings = null,
        ILogger? logger = null,
        IVisaBroker? visaBroker = null,
        IBenchOperationCoordinator? bench = null,
        bool cancelExecuteWithToken = false,
        IClock? clock = null)
        : this(settings, logger, visaBroker, bench, cancelExecuteWithToken, clock, null, null) { }
    internal OpenTapSession(AppSettings? settings, ILogger? logger, IVisaBroker? visaBroker,
        IBenchOperationCoordinator? bench, bool cancelExecuteWithToken, IClock? clock,
        Func<string, Ivi.Visa.AccessModes, int, Ivi.Visa.IVisaSession>? nativeOpen,
        Func<PhysicalPolicySnapshot>? machinePolicy = null, Action<TestPlan>? bindFixtureDevices = null,
        ExecutionResourceLimits? resourceLimits = null)
    {
        _settings = settings ?? new AppSettings();
        _logger = logger ?? Serilog.Log.ForContext<OpenTapSession>();
        _bench = bench;
        _cancelExecuteWithToken = cancelExecuteWithToken;
        _clock = clock ?? SystemClock.Instance;
        _resourceLimits = resourceLimits;
        _bindFixtureDevices = bindFixtureDevices;
        _machinePolicy = machinePolicy ?? (() => PhysicalAdmissionPolicy.LoadInstalled(AppContext.BaseDirectory));
        _serialDataDirectory = _settings.DataDirectory;
        _serialEndpoints = StationSerialEndpoint.Canonicalize(_settings.SerialEndpoints, allowMock: _settings.UseMockVisa && _settings.NativeGpibSimulation is not null)
            .ToFrozenDictionary(endpoint => endpoint.Slot, StringComparer.OrdinalIgnoreCase);
        _catalog = new OpenTapHostCatalog(_settings, _logger, visaBroker, false, true, nativeOpen);
    }

    public string? LoadedPlanPath { get; private set; }
    public string? LoadedPlanName { get; private set; }
    public OpenTapProgramArtifactIdentity? LoadedProgramArtifactIdentity { get; private set; }
    public string? LoadedPlanSha256 => LoadedProgramArtifactIdentity?.PlanSha256;
    public string? LoadedProgramSidecarSha256 => LoadedProgramArtifactIdentity?.ProgramSidecarSha256;
    public IReadOnlyList<OpenTapStepNode> StepTree => _stepTree;
    public IReadOnlyList<OpenTapInstrumentSlot> InstrumentSlots => _slots;
    public bool IsExecuting => Volatile.Read(ref _runGate) != 0;
    public bool IsAwaitingOperator => _activeContext?.IsAwaitingOperator ?? false;
    public string? OperatorPromptMessage => _activeContext?.OperatorPromptMessage;
    public OperatorInteractionRequest? PendingInteraction => _activeContext?.PendingInteraction;

    public event PropertyChangedEventHandler? PropertyChanged;

    public Task LoadSampleProgramAsync(CancellationToken cancellationToken = default)
    {
        ClearReferencePreparation();
        cancellationToken.ThrowIfCancellationRequested();
        _catalog.EnsurePlugins();
        var plan = SampleProgramFactory.Create();
        BindAdmittedPlan(plan, SampleProgramFactory.EmbeddedName, "Sample Hardware Suite (Demo)",
            PlanExecutionAdmission.ForBuiltIn("sample", ProgramRequirements.Sample));
        return Task.CompletedTask;
    }

    public Task LoadBoardDemoProgramAsync(CancellationToken cancellationToken = default)
    {
        ClearReferencePreparation();
        cancellationToken.ThrowIfCancellationRequested();
        _catalog.EnsurePlugins();
        var plan = BoardDemoProgramFactory.Create();
        BindAdmittedPlan(plan, BoardDemoProgramFactory.EmbeddedName, BoardDemoProgramFactory.DisplayName,
            PlanExecutionAdmission.ForBuiltIn("board-demo", ProgramRequirements.Sample));
        return Task.CompletedTask;
    }

    public Task LoadSweepDemoProgramAsync(CancellationToken cancellationToken = default)
    {
        ClearReferencePreparation();
        cancellationToken.ThrowIfCancellationRequested();
        _catalog.EnsurePlugins();
        var plan = SweepDemoProgramFactory.Create();
        BindAdmittedPlan(plan, SweepDemoProgramFactory.EmbeddedName, SweepDemoProgramFactory.DisplayName,
            PlanExecutionAdmission.ForBuiltIn("sweep-demo", ProgramRequirements.Sample));
        return Task.CompletedTask;
    }

    public Task LoadTimingDemoProgramAsync(CancellationToken cancellationToken = default)
    {
        ClearReferencePreparation();
        cancellationToken.ThrowIfCancellationRequested();
        _catalog.EnsurePlugins();
        var plan = TimingDemoProgramFactory.Create();
        BindAdmittedPlan(plan, TimingDemoProgramFactory.EmbeddedName, TimingDemoProgramFactory.DisplayName,
            PlanExecutionAdmission.ForBuiltIn("timing-demo", ProgramRequirements.Sample));
        return Task.CompletedTask;
    }

    public Task LoadEnvelopeSweepDemoProgramAsync(CancellationToken cancellationToken = default)
    {
        ClearReferencePreparation();
        cancellationToken.ThrowIfCancellationRequested();
        _catalog.EnsurePlugins();
        var plan = EnvelopeSweepDemoProgramFactory.Create();
        BindAdmittedPlan(plan, EnvelopeSweepDemoProgramFactory.EmbeddedName, EnvelopeSweepDemoProgramFactory.DisplayName,
            PlanExecutionAdmission.ForBuiltIn("envelope-sweep-demo", ProgramRequirements.Sample));
        return Task.CompletedTask;
    }

    public Task LoadStationHealthDemoProgramAsync(CancellationToken cancellationToken = default)
    {
        ClearReferencePreparation();
        cancellationToken.ThrowIfCancellationRequested();
        _catalog.EnsurePlugins();
        var plan = StationHealthDemoProgramFactory.Create();
        BindAdmittedPlan(plan, StationHealthDemoProgramFactory.EmbeddedName, StationHealthDemoProgramFactory.DisplayName,
            PlanExecutionAdmission.ForBuiltIn(StationHealthDemoProgramFactory.CatalogId,
                new ProgramRequirements { RequireSerial = false, RequireOperator = false }));
        return Task.CompletedTask;
    }

    public Task LoadPlanShapeAsync(string fixtureFileName, CancellationToken cancellationToken = default)
    {
        ClearReferencePreparation();
        cancellationToken.ThrowIfCancellationRequested();
        _catalog.EnsurePlugins();
        var (FileName, Create) = PlanShapeFixtures.All.FirstOrDefault(f =>
            string.Equals(f.FileName, fixtureFileName, StringComparison.OrdinalIgnoreCase));
        if (Create is null)
        {
            throw new ArgumentException($"Unknown plan-shape fixture '{fixtureFileName}'.", nameof(fixtureFileName));
        }

        var display = Path.GetFileNameWithoutExtension(fixtureFileName);
        BindAdmittedPlan(Create(), fixtureFileName, display,
            PlanExecutionAdmission.ForBuiltIn(display, ProgramRequirements.Sample));
        return Task.CompletedTask;
    }

    public Task LoadPlanAsync(string tapPlanPath, CancellationToken cancellationToken = default)
    {
        ClearReferencePreparation();
        cancellationToken.ThrowIfCancellationRequested();
        _catalog.EnsurePlugins();
        if (!File.Exists(tapPlanPath))
        {
            throw new FileNotFoundException("Test plan not found.", tapPlanPath);
        }

        var (source, sidecarSource) = PlanExecutionAdmission.ReadArtifactPair(tapPlanPath);
        var planSha256 = BenchProgramHandoff.Hash(source);
        using var stream = new MemoryStream(source, writable: false);
        var plan = TestPlan.Load(stream, Path.GetFullPath(tapPlanPath));
        var provenance = plan.ChildTestSteps.OfType<IProcedureSourceIdentity>().ToArray();
        if (provenance.Length > 0)
        {
            foreach (var owner in provenance) owner.BindPlanSha256(planSha256);
        }
        LogicalInstrumentBindings.Canonicalize(plan, tapPlanPath);
        IReadOnlyList<SpectrumEnvelope> spectrumEnvelopes = [];
        string? simulationScenario = null;
        ProgramSidecar? sidecar = null;
        var sidecarPath = Path.ChangeExtension(tapPlanPath, ".program.json");
        if (sidecarSource is not null)
        {
            using var sidecarStream = new MemoryStream(sidecarSource, writable: false);
            using var sidecarReader = new StreamReader(sidecarStream, new System.Text.UTF8Encoding(false, true),
                detectEncodingFromByteOrderMarks: true);
            var raw = sidecarReader.ReadToEnd();
            ProgramSidecar.RequireSupportedJson(raw);
            sidecar = JsonSerializer.Deserialize(raw, ProgramCatalogJsonContext.Default.ProgramSidecar)
                ?? throw new InvalidOperationException("The program's operator settings are empty. Prepare the complete program again.");
            spectrumEnvelopes = sidecar.SpectrumEnvelopes ?? [];
            simulationScenario = sidecar.NativeGpibSimulationScenario;
            if ((sidecar.SessionDeclarationError()
                 ?? ProgramSpectrumDeclarations.ProducerError(spectrumEnvelopes, plan)) is { } spectrumError)
            {
                throw new InvalidOperationException(spectrumError);
            }
            var ruleErrors = BenchReferenceEvaluator.ValidateRules(sidecar.ReferenceRules ?? []);
            if (ruleErrors.Count > 0)
                throw new InvalidOperationException("The program's reference acceptance rules are invalid: " + string.Join(" ", ruleErrors));
            if (sidecar.ReferenceRules is { Count: > 0 }
                && !OpenTapStepTree.Flatten(plan).Any(step => step is RequireOperatorReferenceAcceptanceStep))
            {
                throw new InvalidOperationException("OPERATOR_REFERENCE_GUARD_MISSING: This program declares reference acceptance but its compiled plan has no operator capability guard. Recompile with the current authoring app and prepare the complete program again.");
            }
        }
        if (_settings.NativeGpibSimulation?.Scenarios is [{ } selected]
            && (selected.ProgramId != Path.GetFileNameWithoutExtension(tapPlanPath) || selected.Scenario != simulationScenario))
        {
            throw new InvalidDataException("The program and its native GPIB scenario differ from the approved Worker selection.");
        }
        _bindFixtureDevices?.Invoke(plan);
        var admission = PlanExecutionAdmission.ForFile(tapPlanPath, source, sidecarSource, sidecar, plan);
        BindAdmittedPlan(plan, tapPlanPath, string.IsNullOrWhiteSpace(plan.Name) ? Path.GetFileNameWithoutExtension(tapPlanPath) : plan.Name,
            admission, spectrumEnvelopes, simulationScenario);
        return Task.CompletedTask;
    }

    private IReadOnlyList<SpectrumEnvelope> _spectrumEnvelopes = [];
    private string? _simulationScenario;
    internal string? NativeGpibSimulationScenario => _catalog.Simulation?.Scenario;
    internal string? NativeGpibSimulationDigest => _catalog.Simulation?.Digest;
    private readonly FrozenDictionary<string, StationSerialEndpoint> _serialEndpoints;
    private readonly string _serialDataDirectory;

    internal bool NativeGpibInterfaceClearEnabled => _catalog.NativeGpib?.InterfaceClearEnabled == true;

    internal void RequestNativeGpibSafetyStop()
    {
        _catalog.Simulation?.RequestSafetyStop();
        _catalog.NativeGpib?.RequestSafetyStop();
    }

    private IDisposable? BeginNativeSimulation()
    {
        if (_catalog.Simulation is not { } simulation)
        {
            if (_settings.UseMockVisa && _simulationScenario is not null)
                throw new InvalidDataException("This program declares a native GPIB scenario. Configure its approved transcript before running in mock mode.");
            return null;
        }
        if (!string.Equals(_simulationScenario, simulation.Scenario, StringComparison.Ordinal))
            throw new InvalidDataException("The program must declare the approved native GPIB simulation scenario.");
        return simulation.BeginAttempt();
    }

    private OpenTapRunSummary DescribeNativeSimulation(OpenTapRunSummary summary)
        => _catalog.Simulation is { } simulation
            ? summary with { Simulation = new("native-gpib", simulation.Digest, simulation.Scenario) }
            : summary;

    private OpenTapRunSummary CompleteNativeSimulation(OpenTapRunSummary summary)
    {
        if (_catalog.Simulation is not { } simulation) return summary;
        var applied = DescribeNativeSimulation(summary);
        if (summary.Result == RunResult.Cancelled || simulation.CompletionError() is not { } error) return applied;

        return applied with
        {
            Result = RunResult.Error,
            Verdict = "Error",
            ErrorMessage = string.IsNullOrWhiteSpace(summary.ErrorMessage) ? error : summary.ErrorMessage + " " + error,
        };
    }

    private Task<IReadOnlyList<SpectrumEnvelopeUse>> FreezeSpectrumAsync(IReadOnlyList<SpectrumEnvelope> envelopes, CancellationToken cancellationToken)
        => SpectrumEnvelopeAudit.FreezeAsync(_settings.DataDirectory, Path.GetFileNameWithoutExtension(LoadedPlanPath) ?? "",
            envelopes, _clock.UtcNow, cancellationToken);

    private Task<IReadOnlyList<SpectrumEnvelopeUse>> FreezeObservedSpectrumAsync(IReadOnlyList<StoredSample> samples, CancellationToken cancellationToken)
    {
        var captures = SpectrumEnvelopeEvaluator.FrequencyPublications(samples).ToLookup(group => group.Key.MetricKey);
        bool IsDeclaredSource(StoredSample row)
        {
            return _spectrumEnvelopes.Any(envelope => envelope.MetricKey == row.EffectiveMetricKey && envelope.Unit == row.Unit
                && (envelope.CaptureProducerStepId is null || envelope.CaptureProducerStepId == row.ProducerStepId));
        }
        var observed = _spectrumEnvelopes.Where(envelope => envelope.CaptureProducerStepId is null
            && captures[envelope.MetricKey].Any(capture => capture.Any(row => row.IsCapture
                && (row.Unit == envelope.Unit || !IsDeclaredSource(row))))).ToArray();
        return FreezeSpectrumAsync(observed, cancellationToken);
    }

    // In-memory test fixtures only. All production loaders supply explicit admission.
    internal void BindPlan(TestPlan plan, string path, string displayName,
        IReadOnlyList<SpectrumEnvelope>? spectrumEnvelopes, string? simulationScenario)
    {
        if (PlanExecutionAdmission.RequiresPhysicalAdmission(_settings))
            throw new InvalidOperationException("Synthetic plans require isolated mock settings.");
        BindAdmittedPlan(plan, path, displayName, PlanExecutionAdmission.ForBuiltIn(displayName, ProgramRequirements.Sample),
            spectrumEnvelopes, simulationScenario);
    }

    private void BindAdmittedPlan(TestPlan plan, string path, string displayName, PlanExecutionAdmission admission,
        IReadOnlyList<SpectrumEnvelope>? spectrumEnvelopes = null, string? simulationScenario = null)
    {
        lock (_sync)
        {
            ThrowIfExecuting("load or bind a plan");
            using var edit = EnterPlanEdit_NoLock();
            // Build all fallible metadata before publishing the new plan or
            // clearing a prior restoration fence. Failed load keeps the old state.
            global::HardwareTest.OpenTap.Plugins.Instruments.RegisteredDevices.SharePlanResources(plan);
            var instruments = InstrumentResourceAccess.CollectFromPlan(plan).ToList();
            var dut = OpenTapStepTree.FindDut(plan);
            var tree = OpenTapStepTree.Build(plan, physical: PlanExecutionAdmission.RequiresPhysicalAdmission(_settings));
            var authored = AuthoredSteps(plan);
            var addresses = StationDeviceContext.SavedSlotAddresses(admission.ProgramId, _settings.PlanSlotOverrides);
            var slots = DescribeStationSlots(plan, admission.ProgramId, addresses);
            _referenceAcceptancePrepared = false; ReferenceAcquisition = false;
            _rootPaths = new();
            _planGeneration = checked(_planGeneration + 1);
            _stationGeneration = checked(_stationGeneration + 1);
            InvalidateRunChallenge();
            admission.BindGeneration(plan, _planGeneration);
            _plan = plan; _executionAdmission = admission; _bindingRestoreFailure = null;
            // Prior program inputs cannot supply a newly loaded plan's session evidence.
            if (_dutIdentity is { SessionFields.Count: > 0 } prior)
                _dutIdentity = prior with { SessionFields = FrozenDictionary<string, JsonElement>.Empty };
            _authored = authored;
            PlanLoadId = Guid.NewGuid();
            _stationSlotAddresses = addresses;
            _simulationScenario = simulationScenario;
            _spectrumEnvelopes = spectrumEnvelopes ?? []; _instruments = instruments; _dut = dut;
            LoadedPlanPath = path; LoadedPlanName = displayName;
            LoadedProgramArtifactIdentity = admission.PlanSha256 is { } planHash
                ? new OpenTapProgramArtifactIdentity(planHash, admission.SidecarSha256)
                : null;
            _stepTree = tree; _slots = slots;
        }

        Raise(nameof(LoadedPlanPath));
        Raise(nameof(LoadedPlanName));
        Raise(nameof(LoadedProgramArtifactIdentity));
        Raise(nameof(LoadedPlanSha256));
        Raise(nameof(LoadedProgramSidecarSha256));
        Raise(nameof(StepTree));
        Raise(nameof(InstrumentSlots));
    }

    public Task ApplyStationAndDutAsync(StationProfile station, DutIdentity dut, CancellationToken cancellationToken = default)
    {
        ClearReferencePreparation();
        cancellationToken.ThrowIfCancellationRequested();
        lock (_sync)
        {
            ThrowIfExecuting("apply station or DUT bindings");
            using var edit = EnterPlanEdit_NoLock();
            ClearReferencePreparation();
            // Failed station preparation must not leave a previous capability available.
            _referenceAcceptancePrepared = false;
            ReferenceAcquisition = false;
            // Materialize all fallible declarations and passive diagnostics before
            // changing the live projection or DUT fields.
            var addresses = station.SlotToResource.Where(pair => !string.IsNullOrWhiteSpace(pair.Value))
                .ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.OrdinalIgnoreCase).ToFrozenDictionary(StringComparer.OrdinalIgnoreCase);
            var identity = dut with
            {
                SessionFields = dut.SessionFields.ToDictionary(pair => pair.Key, pair => pair.Value.Clone(), StringComparer.OrdinalIgnoreCase)
                    .ToFrozenDictionary(StringComparer.OrdinalIgnoreCase),
            };
            var slots = DescribeStationSlots_NoLock(addresses);
            if (_dut is not null)
            {
                _dut.SerialNumber = dut.Serial;
                _dut.PartNumber = dut.PartNumber ?? string.Empty;
                _dut.Revision = dut.Revision ?? string.Empty;
                _dut.Family = dut.Family;
                _dut.SetSessionFields(identity.SessionFields);
            }
            _dutIdentity = identity; _stationSlotAddresses = addresses; _slots = slots;
            _stationGeneration = checked(_stationGeneration + 1);
            InvalidateRunChallenge();
            _referenceAcceptancePrepared = station.ReferenceAcceptancePrepared;
            ReferenceAcquisition = station.ReferenceAcceptancePrepared && station.ReferenceAcquisition;
        }

        Raise(nameof(InstrumentSlots));
        return Task.CompletedTask;
    }

    private List<OpenTapInstrumentSlot> DescribeStationSlots_NoLock(IReadOnlyDictionary<string, string> addresses)
        => _plan is null ? [] : DescribeStationSlots(_plan, _executionAdmission!.ProgramId, addresses);

    private List<OpenTapInstrumentSlot> DescribeStationSlots(TestPlan plan, string planId, IReadOnlyDictionary<string, string> addresses)
    {
        var context = _catalog.NativeGpib?.CreateContext(planId, addresses)
            ?? StationDeviceContext.ForStation(planId, [], addresses);
        return [.. InstrumentSlotCollector.FromPlan(plan, context, planId, _serialEndpoints, _catalog.Simulation is not null)];
    }

    private async Task<OpenTapRunSummary> RunSelectionUnderGateAsync(
        RestorationAttempt? restoration, RunSelectionEvidence selection, OpenTapDiagnosticSelection? diagnostic,
        IProgress<OpenTapProgress>? progress = null,
        CancellationToken cancellationToken = default,
        string? runId = null,
        OpenTapRunControlState? workerControl = null, Worker.WorkerRunPermit? permit = null)
    {
        if (_plan is null)
        {
            ClearReferencePreparation();
            throw new InvalidOperationException("Load a plan before running.");
        }

        var stepPath = selection.StepPath;
        // DescribeRun resolved this ID from the live plan. The display tree
        // is mutable and cannot decide which subtree runs after admission.
        var selected = selection.StepId is null ? null : FindStepById(selection.StepId);
        if (diagnostic is null && (selected is null || !PlanDeviceOverlay.IsEnabled(selected)))
        {
            ClearReferencePreparation();
            throw new InvalidOperationException($"Enabled step not found: {stepPath}");
        }
        var mask = OpenTapStepTree.Flatten(_plan).Select(step => (Step: step, step.Enabled, Effective: PlanDeviceOverlay.IsEnabled(step))).ToArray();

        // List runs reset the entire effective union. Single-step runs keep
        // their existing parent rollup and optional mock cleanup behavior.
        var resetStepIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        OpenTapRunSummary? selectedOutcome = null; Exception? selectionFailure = null;
        try
        {
            if (diagnostic is not null)
            {
                resetStepIds.UnionWith(diagnostic.EnabledIds);
                foreach (var entry in mask)
                    entry.Step.Enabled = diagnostic.EnabledIds.Contains(entry.Step.Id.ToString());
                if (mask.Any(entry => PlanDeviceOverlay.IsEnabled(entry.Step) != diagnostic.EnabledIds.Contains(entry.Step.Id.ToString())))
                    throw new InvalidOperationException("The applied diagnostic steps differ from the verified selection.");
            }
            else
            {
                // Mock selections retain the existing explicit cleanup behavior. Physical
                // operation requires an enabled shutdown and all its ancestors enabled.
                var physical = PlanExecutionAdmission.RequiresPhysicalAdmission(_settings);
                var cleanupSteps = PlanExecutionAdmission.IncludeCleanup(selection.IncludeCleanup, _settings)
                    ? OpenTapStepTree.Flatten(_plan).Where(step => OpenTapStepKinds.IsSafeShutdown(step)
                        && (!physical || PlanDeviceOverlay.IsEnabled(step))).ToList()
                    : [];
                var referenceGuards = OpenTapStepTree.Flatten(_plan).OfType<RequireOperatorReferenceAcceptanceStep>().ToArray();
                foreach (var (step, _, effective) in mask)
                {
                    var inSelection = effective && OpenTapStepTree.IsInSubtree(step, selected!);
                    var cleanupSupport = cleanupSteps.Any(c => ReferenceEquals(step, c) || OpenTapStepTree.IsAncestorOf(step, c));
                    var referenceSupport = referenceGuards.Any(guard => ReferenceEquals(step, guard) || OpenTapStepTree.IsAncestorOf(step, guard));
                    step.Enabled = inSelection || (effective && OpenTapStepTree.IsAncestorOf(step, selected!)) || cleanupSupport || referenceSupport;
                    if (inSelection || cleanupSupport || step is RequireOperatorReferenceAcceptanceStep)
                    {
                        _ = resetStepIds.Add(step.Id.ToString());
                    }
                }
            }

            RefreshTreeSettings();
            selectedOutcome = await RunAsyncCoreUnderGate(restoration, progress, cancellationToken, resetStepIds,
                runId, workerControl, permit, selection).ConfigureAwait(false);
            return selectedOutcome;
        }
        catch (Exception error) { selectionFailure = error; throw; }
        finally
        {
            List<Exception>? failures = null;
            foreach (var entry in mask)
                try { entry.Step.Enabled = entry.Enabled; } catch (Exception error) { (failures ??= []).Add(error); }
            try { RefreshTreeSettings(); } catch (Exception error) { (failures ??= []).Add(error); }
            if (failures is not null)
            {
                if (selectionFailure is not null) failures.Insert(0, selectionFailure);
                else if (selectedOutcome is { Result: not RunResult.Passed } outcome)
                    failures.Insert(0, new InvalidOperationException($"Selected run ended {outcome.Result}: {outcome.ErrorMessage}"));
                throw new PlanBindingRestoreException("Selected-step state could not be restored. Reload the plan.", new AggregateException(failures));
            }
        }
    }

    public Task<OpenTapRunSummary> RunSelectionAsync(string stepPath, IProgress<OpenTapProgress>? progress = null,
        CancellationToken cancellationToken = default, string? runId = null, bool includeCleanup = true)
        => RunAsyncCore(progress, cancellationToken, runId, stepPath ?? throw new ArgumentNullException(nameof(stepPath)), includeCleanup);

    public Task<OpenTapRunSummary> RunSelectionAsync(IReadOnlyList<string> stepPaths, IProgress<OpenTapProgress>? progress = null,
        CancellationToken cancellationToken = default, string? runId = null)
        => RunAsyncCore(progress, cancellationToken, runId, stepPaths: stepPaths ?? throw new ArgumentNullException(nameof(stepPaths)));

    public Task<OpenTapRunSummary> RunAsync(
        IProgress<OpenTapProgress>? progress = null,
        CancellationToken cancellationToken = default,
        string? runId = null)
        => RunAsyncCore(progress, cancellationToken, runId);

    internal Task<OpenTapRunSummary> RunWorkerAsync(IProgress<OpenTapProgress> progress, OpenTapRunControlState control,
        string? runId, string? selectionPath = null, bool includeCleanup = true, Worker.WorkerRunPermit? permit = null,
        OpenTapRunAdmission? expected = null, IReadOnlyList<string>? stepPaths = null, StationIdentityTarget? identity = null)
        => RunAsyncCore(progress, control.Token, runId, selectionPath, includeCleanup, control, permit, expected, stepPaths, identity);

    private async Task<OpenTapRunSummary> RunAsyncCore(
        IProgress<OpenTapProgress>? progress,
        CancellationToken cancellationToken,
        string? runId = null, string? selectionPath = null, bool includeCleanup = true,
        OpenTapRunControlState? workerControl = null, Worker.WorkerRunPermit? permit = null,
        OpenTapRunAdmission? expected = null, IReadOnlyList<string>? stepPaths = null, StationIdentityTarget? identity = null)
    {
        IDisposable? benchLease = null;
        if (_bench is not null && !_bench.TryEnter(BenchOperation.Run, out benchLease, out var busy))
        {
            throw new InvalidOperationException(busy);
        }

        CancellationTokenSource acceptedStop;
        RunStopState stopState;
        try
        {
            lock (_sync)
            {
                if (_runGate != 0 || _editingPlan) throw new InvalidOperationException("A run or plan edit is already in progress.");
                if (_bindingRestoreFailure is { } restoreFailure)
                    throw new InvalidOperationException("Reload the plan after unresolved run binding restoration.", restoreFailure);
                acceptedStop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                stopState = new(acceptedStop);
                _admittedRunStop = stopState;
                Volatile.Write(ref _runGate, 1);
            }
        }
        catch { benchLease?.Dispose(); throw; }

        var failures = new List<Exception>();
        OpenTapRunSummary? summary = null;
        CancellationTokenRegistration relay = default;
        RestorationAttempt? restoration = null;
        try
        {
            try
            {
                var admission = DescribeRun(selectionPath, includeCleanup, stepPaths, out var diagnostic);
                expected?.RequireMatch(admission);
                restoration = RestorationAttempt.Admit(_serialDataDirectory);
                if (workerControl is not null)
                {
                    relay = acceptedStop.Token.Register(() =>
                { if (!workerControl.IsCancellationRequested) workerControl.Abort(); });
                }

                Raise(nameof(IsExecuting));
                RequireSelectionMode(admission.Evidence);
                if (identity is not null)
                {
                    if (selectionPath is not null || diagnostic is not null)
                        throw new InvalidOperationException("An identity query cannot execute a step or diagnostic list.");
                    summary = await QueryIdentityUnderGateAsync(identity, runId ?? string.Empty, acceptedStop.Token,
                        permit, admission.Evidence).ConfigureAwait(false);
                }
                else if (selectionPath is not null || diagnostic is not null)
                {
                    summary = await RunSelectionUnderGateAsync(restoration, admission.Evidence, diagnostic, progress, acceptedStop.Token,
                        runId, workerControl, permit).ConfigureAwait(false);
                }
                else
                {
                    summary = await RunAsyncCoreUnderGate(restoration, progress, acceptedStop.Token, resetStepIds: null,
                        runId, workerControl, permit, admission.Evidence).ConfigureAwait(false);
                }
                summary = summary with { Selection = admission.Evidence };
            }
            catch (Exception error)
            {
                failures.Add(error);
                ClearReferencePreparation();
                if (error is PlanBindingRestoreException) lock (_sync) _bindingRestoreFailure = error;
            }
            finally
            {
                OpenTapRunContext? abandoned;
                lock (_sync)
                {
                    abandoned = _activeContext; _activeContext = null;
                    if (ReferenceEquals(_admittedRunStop, stopState)) _admittedRunStop = null;
                    stopState.Terminal = true;
                    if (stopState.Controls == 0) _ = stopState.Drained.TrySetResult();
                }
                try { abandoned?.Dispose(); } catch (Exception error) { failures.Add(error); }
                await stopState.Drained.Task.ConfigureAwait(false);
                try { relay.Dispose(); } catch (Exception error) { failures.Add(error); }
                try { restoration?.Dispose(); } catch (Exception error) { failures.Add(error); }
                try { acceptedStop.Dispose(); } catch (Exception error) { failures.Add(error); }
                try { benchLease?.Dispose(); } catch (Exception error) { failures.Add(error); }
            }
            if (failures.Count == 1) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failures[0]).Throw();
            if (failures.Count > 1) throw new AggregateException("Run execution and cleanup failed.", failures);
            if (summary is null) throw new InvalidOperationException("Run completed without an outcome.");
            summary = DescribeNativeSimulation(summary);
            TerminalProgress.Publish(progress, summary);
            return summary;
        }
        finally
        {
            _ = Interlocked.Exchange(ref _runGate, 0);
            Raise(nameof(IsExecuting));
        }
    }

    private async Task<OpenTapRunSummary> RunAsyncCoreUnderGate(
        RestorationAttempt? restoration, IProgress<OpenTapProgress>? progress,
        CancellationToken cancellationToken,
        HashSet<string>? resetStepIds,
        string? runId, OpenTapRunControlState? workerControl,
        Worker.WorkerRunPermit? permit, RunSelectionEvidence selection)
    {
        TestPlan plan;
        PlanExecutionAdmission admission;
        OpenTapRunContext context;
        lock (_sync)
        {
            var referencePrepared = _referenceAcceptancePrepared;
            var referenceAcquisition = ReferenceAcquisition;
            _referenceAcceptancePrepared = false;
            ReferenceAcquisition = false;
            plan = _plan ?? throw new InvalidOperationException("Load a plan before running.");
            admission = _executionAdmission
                ?? throw new InvalidOperationException("Reload the plan before running; its execution admission is missing.");
            if (OpenTapStepTree.Flatten(plan).Any(step => step is RequireOperatorReferenceAcceptanceStep)
                && !referencePrepared)
            {
                throw new InvalidOperationException(RequireOperatorReferenceAcceptanceStep.RequiredMessage);
            }

            OpenTapStepTree.ResetLiveState(_stepTree, resetStepIds);
            context = new OpenTapRunContext(_settings, _logger, _cancelExecuteWithToken, _clock,
                referencePrepared, referenceAcquisition, workerControl, _resourceLimits)
            { InstallExecutionTransport = _catalog.ExecutionTransportInstaller, RestorationOwner = restoration };
            _activeContext = context;
            // Begin CTS before releasing the lock so Abort in the worker IPC loop cannot
            // miss the run token. Apply live pause here (not a snapshot into BeginRun).
            // Subscribe after BeginRun so its OperatorStateChanged cannot re-enter Pause
            // on this lock via PropertyChanged handlers.
            context.BeginRun(cancellationToken);
            context.OperatorStateChanged += RaiseOperatorState;
            if (_pausedBeforeRun)
            {
                context.Pause();
            }
        }

        RaiseOperatorState();
        var startedAt = _clock.UtcNow;
        PlanDeviceOverlay? overlay = null;
        OpenTapRunSummary? completedSummary = null;
        Exception? executionFailure = null;
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            using var simulation = BeginNativeSimulation();
            await using var nativeStop = _catalog.NativeGpib?.BeginStopAttempt();
            var planId = Path.GetFileNameWithoutExtension(LoadedPlanPath) ?? "plan";
            var station = _catalog.NativeGpib?.CreateContext(planId, _stationSlotAddresses)
                ?? new StationDeviceContext(planId, [], _stationSlotAddresses, HostBusOwnership.SealApprovedAliases());
            overlay = PlanDeviceOverlay.Apply(plan, station, _serialEndpoints, scriptedNativeGpib: _catalog.Simulation is not null, stationDataDirectory: _serialDataDirectory);
            var deviceIssues = OpenTapStepTree.Flatten(plan).Where(PlanDeviceOverlay.IsEnabled).Select(step => (Step: step.Name, Issue: step switch
            {
                Plugins.Instruments.IRegisteredDeviceTransportStep operation => operation.ValidationIssue(operation.Instrument?.EffectiveBinding)
                    ?? operation.ConfiguredTransportIssue(operation.Instrument is null ? null : station.Capabilities(operation.Instrument.EffectiveBinding.Address), managedTextKnown: true, operation.Instrument?.EffectiveBinding),
                _ => null,
            })).Where(item => item.Issue is not null).ToArray();
            if (deviceIssues.Length > 0)
            {
                return completedSummary = new OpenTapRunSummary
                {
                    RunId = runId ?? string.Empty,
                    PlanName = LoadedPlanName ?? plan.Name,
                    Result = RunResult.Error,
                    Verdict = "Error",
                    StartedAt = _clock.UtcNow,
                    CompletedAt = _clock.UtcNow,
                    ErrorMessage = "Device configuration needs authoring review: " + string.Join("; ", deviceIssues.Select(item => item.Step + ": " + item.Issue))
                };
            }
            IReadOnlyList<SpectrumEnvelopeUse> spectrum = [];
            Func<IReadOnlyList<StoredSample>, Task<IReadOnlyList<SpectrumEnvelopeUse>>>? observedSpectrum = null;
            if (!context.IsReferenceAcquisition && _spectrumEnvelopes.Count > 0)
            {
                try
                {
                    var selected = resetStepIds is not null;
                    var enabled = OpenTapStepTree.Flatten(plan).Where(PlanDeviceOverlay.IsEnabled).Select(step => step.Id).ToHashSet();
                    var expected = _spectrumEnvelopes.Where(envelope => envelope.CaptureProducerStepId is { } producer
                        ? enabled.Contains(producer) : !selected).ToArray();
                    foreach (var envelope in expected)
                    {
                        if (SpectrumEnvelopeEvaluator.SessionFrequencyError(envelope, _dutIdentity?.SessionFields) is { } frequencyError)
                            throw new InvalidDataException(frequencyError);
                        if (envelope.FrequencyBinding?.ProducerStepId is { } input && !enabled.Contains(input))
                            throw new InvalidDataException($"Envelope '{envelope.Id}' needs its earlier frequency producer in this selection. Run the enclosing suite.");
                    }
                    spectrum = await FreezeSpectrumAsync(expected, cancellationToken).ConfigureAwait(false);
                    if (selected && _spectrumEnvelopes.Any(envelope => envelope.CaptureProducerStepId is null))
                    {
                        observedSpectrum = samples => FreezeObservedSpectrumAsync(samples, cancellationToken);
                    }
                }
                catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException or JsonException or FormatException)
                {
                    return completedSummary = new OpenTapRunSummary
                    {
                        RunId = runId ?? string.Empty,
                        PlanName = LoadedPlanName ?? plan.Name,
                        StartedAt = _clock.UtcNow,
                        CompletedAt = _clock.UtcNow,
                        Result = RunResult.Error,
                        Verdict = "Error",
                        ErrorMessage = error.Message,
                    };
                }
            }
            var finalAdmission = admission.ValidateBeforeExecution(plan, _settings, _dutIdentity,
                PlanExecutionAdmission.RequiresPhysicalAdmission(_settings) ? _machinePolicy() : null,
                _planGeneration, _stationGeneration, PlanExecutionAdmission.SelectionDigest(plan));
            RequireSelectionMode(selection);
            var paths = OpenTapStepTree.CapturePaths(plan);
            ConsumeRunPermit(finalAdmission, runId ?? string.Empty, selection, permit);
            context.Shutdown = SimulatedShutdown?.Prepare(_settings, overlay, finalAdmission, restoration, context.Control);
            completedSummary = await context.ExecuteOwnedAsync(
                    plan,
                    LoadedPlanName,
                    _dutIdentity,
                    _dut,
                    progress,
                    cancellationToken,
                    runId ?? string.Empty,
                    UpdateNodeLive,
                    (id, _) => paths.GetValueOrDefault(id),
                    preservedSamples: null,
                    preservedEvents: null,
                    sampleScopePaths: null,
                    spectrum,
                    overlay.AuthoredSlots, overlay.Owner, publishTerminal: false, observedSpectrum: observedSpectrum,
                    executionAdmission: finalAdmission)
                .ConfigureAwait(false);
            completedSummary = CompleteNativeSimulation(completedSummary);
            return completedSummary;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return completedSummary = new OpenTapRunSummary
            {
                RunId = runId ?? string.Empty,
                PlanName = LoadedPlanName ?? plan.Name,
                StartedAt = startedAt,
                CompletedAt = _clock.UtcNow,
                Result = RunResult.Cancelled,
                Verdict = "Aborted",
            };
        }
        catch (Exception error) { executionFailure = error; throw; }
        finally
        {
            lock (_sync)
            {
                if (ReferenceEquals(_activeContext, context))
                {
                    _activeContext = null;
                }

                _pausedBeforeRun = false;
            }

            try { context.OperatorStateChanged -= RaiseOperatorState; context.Dispose(); }
            finally
            {
                try { overlay?.Dispose(); }
                catch (Exception error)
                {
                    lock (_sync) _bindingRestoreFailure = error;
                    if (executionFailure is not null) throw new PlanBindingRestoreException("Execution and binding restoration both failed.", new AggregateException(executionFailure, error));
                    if (completedSummary is { Result: not RunResult.Passed } outcome)
                        throw new PlanBindingRestoreException($"Run ended {outcome.Result}: {outcome.ErrorMessage}. Binding restoration also failed.", error);
                    throw;
                }
                finally { RaiseOperatorState(); }
            }
        }
    }

    public void Pause()
    {
        lock (_sync)
        {
            _pausedBeforeRun = true;
            _activeContext?.Pause();
        }
    }

    public void Resume(OperatorInteractionResponse? response = null) => Resume(response, transportOnly: false);

    public void ResumeTransport() => Resume(null, transportOnly: true);

    Task<bool> IOpenTapRunSession.SubmitOperatorResponseAsync(OperatorInteractionResponse response)
        => Task.FromResult(Resume(response, transportOnly: false));

    private bool Resume(OperatorInteractionResponse? response, bool transportOnly)
    {
        bool accepted;
        lock (_sync)
        {
            _pausedBeforeRun = false;
            accepted = _activeContext?.Control.TryResume(response, transportOnly) == true;
        }

        RaiseOperatorState();
        return accepted;
    }

    public void Abort(bool safetyStop = false)
    {
        RunStopState? stop;
        OpenTapRunContext? context;
        lock (_sync)
        {
            _referenceAcceptancePrepared = false;
            ReferenceAcquisition = false;
            InvalidateRunChallenge();
            _pausedBeforeRun = false;
            stop = _admittedRunStop;
            context = _activeContext;
            if (stop is not null) stop.Controls++;
        }
        RaiseOperatorState();
        try
        {
            if (safetyStop) context?.Control.LatchSafetyStop(RequestNativeGpibSafetyStop);
            try { stop?.Source.Cancel(); }
            finally { context?.Abort(); }
        }
        finally
        {
            lock (_sync)
                if (stop is not null && --stop.Controls == 0 && stop.Terminal) _ = stop.Drained.TrySetResult();
        }
        _logger.Warning("OpenTAP abort requested (safety={Safety})", safetyStop);
    }

    private void ClearReferencePreparation()
    {
        lock (_sync)
        {
            _referenceAcceptancePrepared = false;
            ReferenceAcquisition = false;
        }
    }

    private void UpdateNodeLive(string stepId, string? name, string status, string verdict, string? keyValue)
    {
        var node = OpenTapStepTree.FindNode(_stepTree, stepId);
        if (node is null)
        {
            return;
        }

        node.StatusText = status;
        node.Verdict = verdict;
        if (keyValue is not null)
        {
            node.KeyValue = keyValue;
        }

        Raise(nameof(StepTree));
    }

    private ITestStep? FindStepByPath(string stepPath)
    {
        if (_plan is null || OpenTapStepNode.Resolve(_stepTree, stepPath) is not { } node) return null;
        return FindStepById(node.Id);
    }

    private ITestStep? FindStepById(string id)
    {
        if (_plan is null) return null;
        var matches = OpenTapStepTree.Flatten(_plan).Where(step => step.Id.ToString() == id).Take(2).ToArray();
        return matches.Length == 1 ? matches[0] : null;
    }

    private void RefreshTreeSettings()
    {
        if (_plan is null)
        {
            return;
        }

        OpenTapStepTree.RefreshSettings(_plan, _stepTree, _rootPaths);
        Raise(nameof(StepTree));
    }

    public IReadOnlyList<OpenTapPluginDirectoryInfo> ListPluginDirectories()
        => _catalog.ListPluginDirectories();

    public IReadOnlyList<OpenTapPackageInfo> ListInstalledPackages()
        => _catalog.ListInstalledPackages();

    public IReadOnlyList<OpenTapDiscoveredAddress> ListDiscoveredDeviceAddresses()
        => _catalog.ListDiscoveredDeviceAddresses();

    // Executable property getters reserve the plan in both directions, through
    // actual callback completion. No callback runs while the admission lock is held.
    private IDisposable? TryEnterPlanRead()
    {
        lock (_sync)
        {
            if (_runGate != 0 || _editingPlan) return null;
            return EnterPlanEdit_NoLock();
        }
    }

    private IDisposable EnterPlanEdit_NoLock()
    {
        if (_runGate != 0 || _editingPlan) throw new InvalidOperationException("A run or plan edit is already in progress.");
        _editingPlan = true; return new PlanEditLease(this);
    }
    private sealed class PlanEditLease(OpenTapSession owner) : IDisposable
    {
        private OpenTapSession? _owner = owner;
        public void Dispose() { if (Interlocked.Exchange(ref _owner, null) is { } current) { lock (current._sync) current._editingPlan = false; } }
    }

    private void ThrowIfExecuting(string action)
    {
        if (IsExecuting || _editingPlan)
        {
            throw new InvalidOperationException($"Cannot {action} while a run or plan edit is in progress.");
        }
    }

    private void RaiseOperatorState()
    {
        Raise(nameof(IsAwaitingOperator));
        Raise(nameof(OperatorPromptMessage));
        Raise(nameof(PendingInteraction));
    }

    private void Raise([CallerMemberName] string? name = null)
    {
        // Observers cannot strand device ownership or the run admission gate.
        if (PropertyChanged is not { } observers) return;
        foreach (PropertyChangedEventHandler observer in observers.GetInvocationList().Cast<PropertyChangedEventHandler>())
        {
            try { HardwareObserverContext.Invoke(() => observer(this, new PropertyChangedEventArgs(name))); }
            catch (Exception error) { try { _logger.Warning(error, "Property observer failed for {Property}", name); } catch { /* Diagnostics cannot strand the run. */ } }
        }
    }
}
