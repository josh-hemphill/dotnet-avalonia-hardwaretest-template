using System.Collections.Frozen;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text.Json;
using HardwareTest.Core.BenchReferences;
using HardwareTest.Core.Hardware;
using HardwareTest.Core.Runs;
using HardwareTest.Core.Settings;
using HardwareTest.Core.Spectra;
using HardwareTest.Core.Time;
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
    private TestPlan? _plan;
    private readonly List<Instrument> _instruments = [];
    private HardwareDut? _dut;
    private DutIdentity? _dutIdentity;
    private List<OpenTapStepNode> _stepTree = [];
    private List<OpenTapInstrumentSlot> _slots = [];
    private List<StoredSample> _lastSamples = [];
    private List<StoredEvent> _lastEvents = [];
    private readonly IBenchOperationCoordinator? _bench;
    private readonly bool _cancelExecuteWithToken;
    private readonly IClock _clock;
    /// 0 = idle, 1 = a run holds the single-flight gate.
    private int _runGate;
    private OpenTapRunContext? _activeContext;
    private bool _pausedBeforeRun;
    private bool _referenceAcceptancePrepared;
    private bool _referenceAcquisition;

    /// <param name="cancelExecuteWithToken">
    /// When true (OpenTAP worker), pass the run CTS into <c>TestPlan.ExecuteAsync</c>.
    /// When false (in-process test-only host), keep <c>Execute</c> with
    /// <see cref="CancellationToken.None"/> so cooperative Abort cannot poison TapThread.
    /// </param>
    public OpenTapSession(
        AppSettings? settings = null,
        ILogger? logger = null,
        IVisaBroker? visaBroker = null,
        IBenchOperationCoordinator? bench = null,
        bool cancelExecuteWithToken = false,
        IClock? clock = null)
    {
        _settings = settings ?? new AppSettings();
        _logger = logger ?? Serilog.Log.ForContext<OpenTapSession>();
        _bench = bench;
        _cancelExecuteWithToken = cancelExecuteWithToken;
        _clock = clock ?? SystemClock.Instance;
        _catalog = new OpenTapHostCatalog(_settings, _logger, visaBroker, enablePhysicalExecution: true);
    }

    public string? LoadedPlanPath { get; private set; }
    public string? LoadedPlanName { get; private set; }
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
        BindPlan(plan, SampleProgramFactory.EmbeddedName, "Sample Hardware Suite (Demo)");
        return Task.CompletedTask;
    }

    public Task LoadBoardDemoProgramAsync(CancellationToken cancellationToken = default)
    {
        ClearReferencePreparation();
        cancellationToken.ThrowIfCancellationRequested();
        _catalog.EnsurePlugins();
        var plan = BoardDemoProgramFactory.Create();
        BindPlan(plan, BoardDemoProgramFactory.EmbeddedName, BoardDemoProgramFactory.DisplayName);
        return Task.CompletedTask;
    }

    public Task LoadSweepDemoProgramAsync(CancellationToken cancellationToken = default)
    {
        ClearReferencePreparation();
        cancellationToken.ThrowIfCancellationRequested();
        _catalog.EnsurePlugins();
        var plan = SweepDemoProgramFactory.Create();
        BindPlan(plan, SweepDemoProgramFactory.EmbeddedName, SweepDemoProgramFactory.DisplayName);
        return Task.CompletedTask;
    }

    public Task LoadTimingDemoProgramAsync(CancellationToken cancellationToken = default)
    {
        ClearReferencePreparation();
        cancellationToken.ThrowIfCancellationRequested();
        _catalog.EnsurePlugins();
        var plan = TimingDemoProgramFactory.Create();
        BindPlan(plan, TimingDemoProgramFactory.EmbeddedName, TimingDemoProgramFactory.DisplayName);
        return Task.CompletedTask;
    }

    public Task LoadEnvelopeSweepDemoProgramAsync(CancellationToken cancellationToken = default)
    {
        ClearReferencePreparation();
        cancellationToken.ThrowIfCancellationRequested();
        _catalog.EnsurePlugins();
        var plan = EnvelopeSweepDemoProgramFactory.Create();
        BindPlan(plan, EnvelopeSweepDemoProgramFactory.EmbeddedName, EnvelopeSweepDemoProgramFactory.DisplayName);
        return Task.CompletedTask;
    }

    public Task LoadStationHealthDemoProgramAsync(CancellationToken cancellationToken = default)
    {
        ClearReferencePreparation();
        cancellationToken.ThrowIfCancellationRequested();
        _catalog.EnsurePlugins();
        var plan = StationHealthDemoProgramFactory.Create();
        BindPlan(plan, StationHealthDemoProgramFactory.EmbeddedName, StationHealthDemoProgramFactory.DisplayName);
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
        BindPlan(Create(), fixtureFileName, display);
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

        var source = File.ReadAllBytes(tapPlanPath);
        using var stream = new MemoryStream(source, writable: false);
        var plan = TestPlan.Load(stream, Path.GetFullPath(tapPlanPath));
        var provenance = plan.ChildTestSteps.OfType<IProcedureSourceIdentity>().ToArray();
        if (provenance.Length > 0)
        {
            var hash = Convert.ToHexStringLower(SHA256.HashData(source));
            foreach (var owner in provenance) owner.BindPlanSha256(hash);
        }
        LogicalInstrumentBindings.Canonicalize(plan, tapPlanPath);
        IReadOnlyList<SpectrumEnvelope> spectrumEnvelopes = [];
        var sidecarPath = Path.ChangeExtension(tapPlanPath, ".program.json");
        if (File.Exists(sidecarPath))
        {
            var raw = File.ReadAllText(sidecarPath);
            ProgramReferenceDeclarations.RequireSupportedJson(raw);
            var sidecar = JsonSerializer.Deserialize(raw, ProgramCatalogJsonContext.Default.ProgramSidecar)
                ?? throw new InvalidOperationException("The program's operator settings are empty. Prepare the complete program again.");
            spectrumEnvelopes = sidecar.SpectrumEnvelopes ?? [];
            if (SpectrumEnvelopeEvaluator.DeclarationError(spectrumEnvelopes) is { } spectrumError)
                throw new InvalidOperationException(spectrumError);
            var ruleErrors = BenchReferenceEvaluator.ValidateRules(sidecar.ReferenceRules ?? []);
            if (ruleErrors.Count > 0)
                throw new InvalidOperationException("The program's reference acceptance rules are invalid: " + string.Join(" ", ruleErrors));
            if (sidecar.ReferenceRules is { Count: > 0 }
                && !OpenTapStepTree.Flatten(plan).Any(step => step is RequireOperatorReferenceAcceptanceStep))
            {
                throw new InvalidOperationException("OPERATOR_REFERENCE_GUARD_MISSING: This program declares reference acceptance but its compiled plan has no operator capability guard. Recompile with the current authoring app and prepare the complete program again.");
            }
        }
        BindPlan(plan, tapPlanPath, string.IsNullOrWhiteSpace(plan.Name) ? Path.GetFileNameWithoutExtension(tapPlanPath) : plan.Name,
            spectrumEnvelopes);
        return Task.CompletedTask;
    }

    private IReadOnlyList<SpectrumEnvelope> _spectrumEnvelopes = [];

    private Task<IReadOnlyList<SpectrumEnvelopeUse>> FreezeSpectrumAsync(CancellationToken cancellationToken)
        => SpectrumEnvelopeAudit.FreezeAsync(_settings.DataDirectory, Path.GetFileNameWithoutExtension(LoadedPlanPath) ?? "",
            _spectrumEnvelopes, _clock.UtcNow, cancellationToken);

    private void BindPlan(TestPlan plan, string path, string displayName, IReadOnlyList<SpectrumEnvelope>? spectrumEnvelopes = null)
    {
        lock (_sync)
        {
            ThrowIfExecuting("load or bind a plan");
            _referenceAcceptancePrepared = false;
            _referenceAcquisition = false;
            global::HardwareTest.OpenTap.Plugins.Instruments.RegisteredDevices.SharePlanResources(plan);
            _plan = plan;
            _spectrumEnvelopes = spectrumEnvelopes ?? [];
            _instruments.Clear();
            foreach (var instr in InstrumentResourceAccess.CollectFromPlan(plan))
            {
                _instruments.Add(instr);
            }

            _dut = OpenTapStepTree.FindDut(plan);
            LoadedPlanPath = path;
            LoadedPlanName = displayName;
            _stepTree = OpenTapStepTree.Build(plan);
            _slots = [.. InstrumentSlotCollector.FromPlan(plan)];
        }

        Raise(nameof(LoadedPlanPath));
        Raise(nameof(LoadedPlanName));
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
            // Failed station preparation must not leave a previous capability available.
            _referenceAcceptancePrepared = false;
            _referenceAcquisition = false;
            _dutIdentity = dut with { SessionFields = dut.SessionFields.ToFrozenDictionary(StringComparer.OrdinalIgnoreCase) };
            if (_dut is not null)
            {
                _dut.SerialNumber = dut.Serial;
                _dut.PartNumber = dut.PartNumber ?? string.Empty;
                _dut.Revision = dut.Revision ?? string.Empty;
                _dut.Family = dut.Family;
                _dut.SetSessionFields(_dutIdentity.SessionFields);
            }

            foreach (var slot in _slots)
            {
                if (station.SlotToResource.TryGetValue(slot.Name, out var resource)
                    && !string.IsNullOrWhiteSpace(resource))
                {
                    _ = TryBindSlotResource_NoLock(slot.Name, resource);
                }
            }
            _referenceAcceptancePrepared = station.ReferenceAcceptancePrepared;
            _referenceAcquisition = station.ReferenceAcceptancePrepared && station.ReferenceAcquisition;
        }

        Raise(nameof(InstrumentSlots));
        return Task.CompletedTask;
    }

    public async Task<OpenTapRunSummary> RunSelectionAsync(
        string stepPath,
        IProgress<OpenTapProgress>? progress = null,
        CancellationToken cancellationToken = default,
        string? runId = null,
        bool includeCleanup = true)
    {
        if (_plan is null)
        {
            ClearReferencePreparation();
            throw new InvalidOperationException("Load a plan before running.");
        }

        var selected = FindStepByPath(stepPath);
        if (selected is null)
        {
            ClearReferencePreparation();
            throw new InvalidOperationException($"Step not found: {stepPath}");
        }
        var mask = OpenTapStepTree.Flatten(_plan).ToDictionary(s => s.Id, s => s.Enabled);

        // Reset only steps that will execute (subtree + optional SafeShutdown). Ancestors stay enabled for
        // OpenTAP structure but keep prior live status; rollup refreshes them afterward.
        var resetStepIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var sampleScopePaths = new List<string>();
        foreach (var step in OpenTapStepTree.Flatten(_plan))
        {
            var isCleanup = includeCleanup && OpenTapStepKinds.IsSafeShutdown(step);
            if (!OpenTapStepTree.IsInSubtree(step, selected) && !isCleanup
                && step is not RequireOperatorReferenceAcceptanceStep)
            {
                continue;
            }

            _ = resetStepIds.Add(step.Id.ToString());
            var node = OpenTapStepTree.FindNode(_stepTree, step.Id.ToString());
            if (node is not null && !string.IsNullOrWhiteSpace(node.Path))
            {
                sampleScopePaths.Add(node.Path);
            }
        }

        try
        {
            var cleanupSteps = includeCleanup
                ? OpenTapStepTree.Flatten(_plan).Where(OpenTapStepKinds.IsSafeShutdown).ToList()
                : [];
            var referenceGuards = OpenTapStepTree.Flatten(_plan).OfType<RequireOperatorReferenceAcceptanceStep>().ToArray();
            foreach (var step in OpenTapStepTree.Flatten(_plan))
            {
                var keep = OpenTapStepTree.IsInSubtree(step, selected)
                           || OpenTapStepTree.IsAncestorOf(step, selected)
                           || cleanupSteps.Any(c =>
                               ReferenceEquals(step, c) || OpenTapStepTree.IsAncestorOf(step, c))
                           || referenceGuards.Any(guard => ReferenceEquals(step, guard) || OpenTapStepTree.IsAncestorOf(step, guard));
                step.Enabled = keep;
            }

            // Also reset ancestors of cleanup so live status is refreshed.
            foreach (var cleanup in cleanupSteps)
            {
                foreach (var step in OpenTapStepTree.Flatten(_plan))
                {
                    if (ReferenceEquals(step, cleanup) || OpenTapStepTree.IsAncestorOf(step, cleanup))
                    {
                        _ = resetStepIds.Add(step.Id.ToString());
                    }
                }
            }

            RefreshTreeEnabled();
            return await RunAsyncCore(progress, cancellationToken, resetStepIds, sampleScopePaths, runId)
                .ConfigureAwait(false);
        }
        finally
        {
            foreach (var step in OpenTapStepTree.Flatten(_plan))
            {
                if (mask.TryGetValue(step.Id, out var enabled))
                {
                    step.Enabled = enabled;
                }
            }

            RefreshTreeEnabled();
        }
    }

    public Task<OpenTapRunSummary> RunAsync(
        IProgress<OpenTapProgress>? progress = null,
        CancellationToken cancellationToken = default,
        string? runId = null)
        => RunAsyncCore(progress, cancellationToken, resetStepIds: null, sampleScopePaths: null, runId);

    private async Task<OpenTapRunSummary> RunAsyncCore(
        IProgress<OpenTapProgress>? progress,
        CancellationToken cancellationToken,
        HashSet<string>? resetStepIds,
        IReadOnlyList<string>? sampleScopePaths,
        string? runId = null)
    {
        IDisposable? benchLease = null;
        if (_bench is not null && !_bench.TryEnter(BenchOperation.Run, out benchLease, out var busy))
        {
            ClearReferencePreparation();
            throw new InvalidOperationException(busy);
        }

        if (Interlocked.CompareExchange(ref _runGate, 1, 0) != 0)
        {
            ClearReferencePreparation();
            benchLease?.Dispose();
            throw new InvalidOperationException("A run is already in progress.");
        }

        Raise(nameof(IsExecuting));
        try
        {
            return await RunAsyncCoreUnderGate(
                    progress,
                    cancellationToken,
                    resetStepIds,
                    sampleScopePaths,
                    runId)
                .ConfigureAwait(false);
        }
        finally
        {
            _ = Interlocked.Exchange(ref _runGate, 0);
            Raise(nameof(IsExecuting));
            benchLease?.Dispose();
        }
    }

    private async Task<OpenTapRunSummary> RunAsyncCoreUnderGate(
        IProgress<OpenTapProgress>? progress,
        CancellationToken cancellationToken,
        HashSet<string>? resetStepIds,
        IReadOnlyList<string>? sampleScopePaths,
        string? runId)
    {
        TestPlan plan;
        List<StoredSample>? preservedSamples = null;
        List<StoredEvent>? preservedEvents = null;
        OpenTapRunContext context;
        lock (_sync)
        {
            var referencePrepared = _referenceAcceptancePrepared;
            var referenceAcquisition = _referenceAcquisition;
            _referenceAcceptancePrepared = false;
            _referenceAcquisition = false;
            plan = _plan ?? throw new InvalidOperationException("Load a plan before running.");
            if (OpenTapStepTree.Flatten(plan).Any(step => step is RequireOperatorReferenceAcceptanceStep)
                && !referencePrepared)
            {
                throw new InvalidOperationException(RequireOperatorReferenceAcceptanceStep.RequiredMessage);
            }

            if (sampleScopePaths is not null)
            {
                preservedSamples = [.. _lastSamples];
                preservedEvents = [.. _lastEvents];
            }

            OpenTapStepTree.ResetLiveState(_stepTree, resetStepIds);
            context = new OpenTapRunContext(_settings, _logger, _cancelExecuteWithToken, _clock,
                referencePrepared, referenceAcquisition);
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
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            var deviceIssues = OpenTapStepTree.Flatten(plan).OfType<Plugins.Instruments.DeviceOperationStep>()
                .Where(step => step.Enabled).Select(step => (Step: step.Name, Issue: step.ValidationIssue() ??
                    step.ConfiguredTransportIssue(step.Instrument is null ? null : _catalog.NativeGpib?.Capabilities(step.Instrument.VisaAddress)))).Where(item => item.Issue is not null).ToArray();
            if (deviceIssues.Length > 0)
            {
                _lastSamples = []; _lastEvents = [];
                return new OpenTapRunSummary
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
            if (sampleScopePaths is null && !context.IsReferenceAcquisition)
            {
                try
                {
                    spectrum = await FreezeSpectrumAsync(cancellationToken).ConfigureAwait(false);
                }
                catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException or JsonException or FormatException)
                {
                    _lastSamples = []; _lastEvents = [];
                    return new OpenTapRunSummary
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
            var summary = await context.ExecuteAsync(
                    plan,
                    LoadedPlanName,
                    _dutIdentity,
                    _dut,
                    progress,
                    cancellationToken,
                    runId ?? string.Empty,
                    UpdateNodeLive,
                    ResolveStepPath,
                    preservedSamples,
                    preservedEvents,
                    sampleScopePaths,
                    spectrum)
                .ConfigureAwait(false);
            _lastSamples = [.. summary.Samples];
            _lastEvents = [.. summary.Events];
            return summary;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            _lastSamples = [];
            _lastEvents = [];
            return new OpenTapRunSummary
            {
                RunId = runId ?? string.Empty,
                PlanName = LoadedPlanName ?? plan.Name,
                StartedAt = startedAt,
                CompletedAt = _clock.UtcNow,
                Result = RunResult.Cancelled,
                Verdict = "Aborted",
            };
        }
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

            context.OperatorStateChanged -= RaiseOperatorState;
            context.Dispose();
            RaiseOperatorState();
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

    private void Resume(OperatorInteractionResponse? response, bool transportOnly)
    {
        lock (_sync)
        {
            _pausedBeforeRun = false;
            _activeContext?.Resume(response, transportOnly);
        }

        RaiseOperatorState();
    }

    public void Abort(bool safetyStop = false)
    {
        lock (_sync)
        {
            _referenceAcceptancePrepared = false;
            _referenceAcquisition = false;
            _pausedBeforeRun = false;
            _activeContext?.Abort();
        }

        RaiseOperatorState();
        _logger.Warning("OpenTAP abort requested (safety={Safety})", safetyStop);
    }

    private void ClearReferencePreparation()
    {
        lock (_sync)
        {
            _referenceAcceptancePrepared = false;
            _referenceAcquisition = false;
        }
    }

    private void UpdateNodeLive(string stepId, string? name, string status, string verdict, string? keyValue)
    {
        var node = OpenTapStepTree.FindNode(_stepTree, stepId) ?? OpenTapStepTree.FindNodeByName(_stepTree, name);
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

    private string? ResolveStepPath(string stepId, string? name)
    {
        var node = OpenTapStepTree.FindNode(_stepTree, stepId) ?? OpenTapStepTree.FindNodeByName(_stepTree, name);
        return node?.Path;
    }

    private ITestStep? FindStepByPath(string stepPath)
    {
        if (_plan is null || string.IsNullOrWhiteSpace(stepPath))
        {
            return null;
        }

        return OpenTapStepTree.Flatten(_plan).FirstOrDefault(s =>
        {
            var node = OpenTapStepTree.FindNode(_stepTree, s.Id.ToString());
            return (node is not null && string.Equals(node.Path, stepPath, StringComparison.OrdinalIgnoreCase))
                   || string.Equals(s.Name, stepPath, StringComparison.OrdinalIgnoreCase);
        });
    }

    private void RefreshTreeEnabled()
    {
        if (_plan is null)
        {
            return;
        }

        static void Sync(OpenTapStepNode node, ITestStep step)
        {
            node.Enabled = step.Enabled;
            for (var i = 0; i < Math.Min(node.Children.Count, step.ChildTestSteps.Count); i++)
            {
                Sync(node.Children[i], step.ChildTestSteps[i]);
            }
        }

        for (var i = 0; i < Math.Min(_stepTree.Count, _plan.ChildTestSteps.Count); i++)
        {
            Sync(_stepTree[i], _plan.ChildTestSteps[i]);
        }

        Raise(nameof(StepTree));
    }

    public IReadOnlyList<OpenTapPluginDirectoryInfo> ListPluginDirectories()
        => _catalog.ListPluginDirectories();

    public IReadOnlyList<OpenTapPackageInfo> ListInstalledPackages()
        => _catalog.ListInstalledPackages();

    public IReadOnlyList<OpenTapDiscoveredAddress> ListDiscoveredDeviceAddresses()
        => _catalog.ListDiscoveredDeviceAddresses();

    private void ThrowIfExecuting(string action)
    {
        if (IsExecuting)
        {
            throw new InvalidOperationException($"Cannot {action} while a run is in progress.");
        }
    }

    private void RaiseOperatorState()
    {
        Raise(nameof(IsAwaitingOperator));
        Raise(nameof(OperatorPromptMessage));
        Raise(nameof(PendingInteraction));
    }

    private void Raise([CallerMemberName] string? name = null)
        => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}
