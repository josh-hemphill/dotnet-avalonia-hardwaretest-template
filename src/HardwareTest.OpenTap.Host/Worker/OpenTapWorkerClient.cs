using System.ComponentModel;
using System.Runtime.CompilerServices;
using HardwareTest.Core.Crash;
using HardwareTest.Core.Diagnostics;
using HardwareTest.Core.Engine;
using HardwareTest.Core.Hardware;
using HardwareTest.Core.Runs;
using HardwareTest.Core.Settings;
using HardwareTest.Core.Time;
using HardwareTest.MachinePolicy;
using HardwareTest.OpenTap.Plugins.Basic;
using Serilog;
using ILogger = Serilog.ILogger;

namespace HardwareTest.OpenTap.Host.Worker;

/// A completed run outcome retained when progress or response delivery fails.
public sealed class OpenTapWorkerRunException(OpenTapRunSummary summary, Exception deliveryFailure)
    : InvalidOperationException("Worker run outcome: " + summary.Result + ". " + summary.ErrorMessage + " Worker delivery failed. " + deliveryFailure.Message, deliveryFailure)
{
    public OpenTapRunSummary Summary { get; } = summary;
}

/// UI-process <see cref="IOpenTapSession"/> façade over the killable OpenTAP worker.
public sealed partial class OpenTapWorkerClient : IOpenTapSession, INotifyPropertyChanged, IDisposable
{
    private readonly AppSettings _settings;
    private readonly IRunStore? _runStore;
    private readonly ILogger _logger;
    private readonly ISafetyController _safety;
    private readonly IBenchOperationCoordinator? _bench;
    private readonly CrashDossierWriter? _crashWriter;
    private readonly BuildInfo? _buildInfo;
    private readonly IClock _clock;
    private readonly TimeSpan _killTimeout;
    private Timer? _killTimer;
    private long _killStarted;
    private bool _terminalProgress;
    private readonly OpenTapWorkerProcess _process;
    private readonly object _killLock = new();
    private List<OpenTapStepNode> _stepTree = [];
    private List<OpenTapInstrumentSlot> _slots = [];
    private long _loadedProgramArtifactGeneration;
    private int _runGate;
    private readonly object _interactionSync = new();
    private int _interactionVersion;
    private OperatorInteractionRequest? _pendingInteraction;
    // An older control reply can still describe a wait that has ended, on screen or behind another prompt.
    private readonly HashSet<string> _closedInteractions = new(StringComparer.Ordinal);
    private CancellationTokenSource? _killCts;
    private Task _killTask = Task.CompletedTask;
    private bool _killEligible;
    [ThreadStatic] private static OpenTapWorkerClient? _retirementCallbackOwner;
    private long _currentGeneration;
    private WorkerStartupConfiguration? _generationStartup;
    private RunSimulationEvidence? _generationSimulation;
    private long _runGeneration;
    private bool _startupStopRequested;
    private string? _runAttempt;
    private SafetyCallback? _safetyCallback;
    private bool _runRetiring;
    // One generation can own retirement; local references keep an old observation
    // isolated even if an out-of-band safety callback outlives its child.
    private SafetyObservation? _safetyObservation;
    private sealed class SafetyObservation(long generation)
    {
        internal readonly long Generation = generation;
        internal SafetyAttemptStatus Status;
    }
    private sealed class SafetyCallback(long generation, Task permit, bool noOp, string failureMessage)
    {
        internal readonly long Generation = generation;
        internal readonly Task Permit = permit;
        internal readonly bool NoOp = noOp;
        internal readonly string FailureMessage = failureMessage;
        internal readonly TaskCompletionSource StartedSource = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource CompletionSource = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource RetirementSource = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal Task Started => StartedSource.Task;
        internal Task Completion => CompletionSource.Task;
        internal Task Retirement => RetirementSource.Task;
        internal bool RetainForRun;
        internal bool RetirementCommitted;
    }
    private readonly record struct RetirementClaim(SafetyCallback Callback, bool Dispatch, bool OwnsRetirement);
    private int _disposed;
    private readonly SemaphoreSlim _startupGate = new(1, 1);
    private readonly SemaphoreSlim _runControlGate = new(1, 1);
    private readonly SemaphoreSlim _idleRequestGate = new(1, 1);
    private long _runVersion;
    private TaskCompletionSource? _pausedBeforeRun;
    private readonly CancellationTokenSource _shutdown = new();
    private readonly CancellationToken _shutdownToken;
    private CancellationTokenSource? _runStartup;
    // The application client and its isolated commissioning Worker share the same station.
    private sealed class PhysicalAvailability
    {
        internal int Unavailable;
        // How often it became unavailable. The station can recover before anybody asks it here,
        // so the state alone does not tell which operation was the cause.
        internal int Failures;

        internal void Fail()
        {
            _ = Interlocked.Increment(ref Failures);
            _ = Interlocked.CompareExchange(ref Unavailable, 1, 0);
        }
    }

    private PhysicalAvailability PhysicalState { get; init; } = new();
    internal TimeSpan ReadinessTimeout { get; init; } = TimeSpan.FromSeconds(15);
    /// Test-only policy injection used by the separately built Worker fixture. Production
    /// composition has no setter and always resolves the platform machine location.
    internal PhysicalPolicySnapshot? TestMachinePolicy { get; init; }

    public OpenTapWorkerClient(
        AppSettings settings,
        ILogger? logger = null,
        ISafetyController? safety = null,
        IBenchOperationCoordinator? bench = null,
        CrashDossierWriter? crashWriter = null,
        BuildInfo? buildInfo = null,
        TimeSpan? killTimeout = null,
        string? executablePath = null,
        IClock? clock = null,
        TimeSpan? initializationTimeout = null,
        IRunStore? runStore = null)
    {
        _runStore = runStore;
        _settings = settings;
        _shutdownToken = _shutdown.Token;
        _logger = logger ?? Log.ForContext<OpenTapWorkerClient>();
        _safety = safety ?? new NoOpSafetyController();
        _bench = bench;
        _crashWriter = crashWriter;
        _buildInfo = buildInfo;
        _clock = clock ?? SystemClock.Instance;
        _killTimeout = killTimeout is { } overrideTimeout && overrideTimeout > TimeSpan.Zero
            ? overrideTimeout
            : TimeSpan.FromMilliseconds(Math.Clamp(
                settings.OpenTapWorkerKillTimeoutMilliseconds,
                AppSettings.MinOpenTapWorkerKillTimeoutMilliseconds,
                AppSettings.MaxOpenTapWorkerKillTimeoutMilliseconds));
        if (_killTimeout.Ticks > WorkerProtocol.MaxWatchdogTicks) throw new ArgumentOutOfRangeException(nameof(killTimeout));
        _process = new OpenTapWorkerProcess(_logger, executablePath, initializationTimeout) { LostConnectionRetirement = RetireLostConnectionAsync };
    }

    public string? LoadedPlanPath { get; private set; }
    public string? LoadedPlanName { get; private set; }
    public OpenTapProgramArtifactIdentity? LoadedProgramArtifactIdentity
    {
        get
        {
            lock (_interactionSync)
            {
                return _loadedProgramArtifactGeneration == _currentGeneration
                    ? field : null;
            }
        }

        private set;
    }
    public string? LoadedPlanSha256 => LoadedProgramArtifactIdentity?.PlanSha256;
    public string? LoadedProgramSidecarSha256 => LoadedProgramArtifactIdentity?.ProgramSidecarSha256;
    public IReadOnlyList<OpenTapStepNode> StepTree => _stepTree;
    public IReadOnlyList<OpenTapInstrumentSlot> InstrumentSlots => _slots;
    public bool IsExecuting { get; private set; }
    public bool OwnsSafetyStopCallback => true;
    public bool IsAwaitingOperator { get; private set; }
    public string? OperatorPromptMessage { get; private set; }
    public OperatorInteractionRequest? PendingInteraction => Volatile.Read(ref _pendingInteraction);

    internal int InteractionVersion => Volatile.Read(ref _interactionVersion);

    public event PropertyChangedEventHandler? PropertyChanged;

    internal void SetExecutableArguments(params string[] arguments)
        => _process.SetExecutableArguments(arguments);

    public Task LoadPlanAsync(string tapPlanPath, CancellationToken cancellationToken = default)
        => LoadAsync(WorkerProtocol.LoadPlan, cancellationToken, path: tapPlanPath);

    public Task LoadSampleProgramAsync(CancellationToken cancellationToken = default)
        => LoadAsync(WorkerProtocol.LoadSample, cancellationToken);

    public Task LoadBoardDemoProgramAsync(CancellationToken cancellationToken = default)
        => LoadAsync(WorkerProtocol.LoadBoardDemo, cancellationToken);

    public Task LoadSweepDemoProgramAsync(CancellationToken cancellationToken = default)
        => LoadAsync(WorkerProtocol.LoadSweepDemo, cancellationToken);

    public Task LoadTimingDemoProgramAsync(CancellationToken cancellationToken = default)
        => LoadAsync(WorkerProtocol.LoadTimingDemo, cancellationToken);

    public Task LoadEnvelopeSweepDemoProgramAsync(CancellationToken cancellationToken = default)
        => LoadAsync(WorkerProtocol.LoadEnvelopeSweepDemo, cancellationToken);

    public Task LoadStationHealthDemoProgramAsync(CancellationToken cancellationToken = default)
        => LoadAsync(WorkerProtocol.LoadStationHealthDemo, cancellationToken);

    /// Test-only fixture load (not on <see cref="IOpenTapSession"/>).
    public Task LoadPlanShapeAsync(string fixtureFileName, CancellationToken cancellationToken = default)
        => LoadAsync(WorkerProtocol.LoadPlanShape, cancellationToken, fixture: fixtureFileName);

    public Task ApplyStationAndDutAsync(StationProfile station, DutIdentity dut, CancellationToken cancellationToken = default)
        => MutateAsync(
            WorkerProtocol.ApplyStationAndDut,
            new WorkerStationDutRequest
            {
                SlotToResource = new Dictionary<string, string>(station.SlotToResource, StringComparer.OrdinalIgnoreCase),
                Serial = dut.Serial,
                PartNumber = dut.PartNumber,
                Revision = dut.Revision,
                Family = dut.Family,
                OperatorName = dut.OperatorName,
                SessionFields = new(dut.SessionFields, StringComparer.OrdinalIgnoreCase),
                ReferenceAcceptancePrepared = station.ReferenceAcceptancePrepared,
                ReferenceAcquisition = station.ReferenceAcquisition,
            },
            WorkerJsonContext.Default.WorkerStationDutRequest,
            cancellationToken);

    public Task<OpenTapRunSummary> RunAsync(
        IProgress<OpenTapProgress>? progress = null,
        CancellationToken cancellationToken = default,
        string? runId = null)
        => ExecuteAsync(CaptureAdmission(null, true), null, true, progress, cancellationToken, runId);

    public Task<OpenTapRunSummary> RunSelectionAsync(
        string stepPath,
        IProgress<OpenTapProgress>? progress = null,
        CancellationToken cancellationToken = default,
        string? runId = null,
        bool includeCleanup = true)
    {
        ArgumentNullException.ThrowIfNull(stepPath);
        return ExecuteAsync(CaptureAdmission(stepPath, includeCleanup), stepPath, includeCleanup, progress, cancellationToken, runId);
    }

    public void Pause()
    {
        long version;
        lock (_killLock)
        {
            if (!_killEligible) { _pausedBeforeRun ??= new(TaskCreationOptions.RunContinuationsAsynchronously); return; }
            version = _runVersion;
        }
        _ = SendRunControlAsync(WorkerProtocol.Pause, version);
    }

    public void Resume(OperatorInteractionResponse? response = null)
        => _ = ResumeCurrentAsync(response, transportOnly: false, implicitContinue: true);
    public Task<bool> SubmitOperatorResponseAsync(OperatorInteractionResponse response)
        => ResumeCurrentAsync(response, transportOnly: false, implicitContinue: false);
    public void ResumeTransport() => _ = ResumeCurrentAsync(null, transportOnly: true, implicitContinue: false);

    private Task<bool> ResumeCurrentAsync(OperatorInteractionResponse? response, bool transportOnly, bool implicitContinue)
    {
        long version;
        lock (_killLock)
        {
            _ = _pausedBeforeRun?.TrySetResult(); _pausedBeforeRun = null;
            version = _runVersion;
            if (implicitContinue && response is null && PendingInteraction is { RequiresDeliberateConfirmation: false } current
                && current.Readout is not { RequireInRange: true })
            {
                response = OperatorInteractionResponse.Continue(current.Id);
            }
        }
        return SendRunControlAsync(WorkerProtocol.Resume, version, new WorkerResumeRequest { Response = response, TransportOnly = transportOnly || response is null });
    }

    private void ClearPreadmissionPause()
    {
        lock (_killLock) { _ = _pausedBeforeRun?.TrySetResult(); _pausedBeforeRun = null; }
    }

    private async Task<bool> SendRunControlAsync(string method, long version, WorkerResumeRequest? resume = null)
    {
        try
        {
            await _runControlGate.WaitAsync(_shutdownToken).ConfigureAwait(false);
            try
            {
                if (!IsExecuting || Volatile.Read(ref _runVersion) != version) return false;
                var interactionVersion = InteractionVersion;
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(_shutdownToken);
                timeout.CancelAfter(TimeSpan.FromSeconds(5));
                long generation; string? attempt;
                lock (_killLock)
                {
                    if (_runGate == 0 || _runVersion != version) return false;
                    generation = _runGeneration; attempt = _runAttempt;
                }
                var request = resume is null
                    ? _process.RequestGeneration(generation, method, new WorkerResumeRequest(), WorkerJsonContext.Default.WorkerResumeRequest, timeout.Token, runAttempt: attempt)
                    : _process.RequestGeneration(generation, method, resume, WorkerJsonContext.Default.WorkerResumeRequest, timeout.Token, runAttempt: attempt);
                var envelope = await request.WaitAsync(timeout.Token).ConfigureAwait(false);
                ThrowIfFailed(envelope);
                var snapshot = WorkerProtocol.ReadPayload(envelope, WorkerJsonContext.Default.WorkerSnapshot);
                if (snapshot is null) return false;
                if (IsExecuting && Volatile.Read(ref _runVersion) == version)
                {
                    ApplySnapshot(snapshot, interactionVersion, generation);
                }
                // A different prompt (or a terminal run) is not proof that this
                // particular response was accepted by the Worker.
                return resume?.Response is null || snapshot.OperatorResponseAccepted == true;
            }
            finally { _ = _runControlGate.Release(); }
        }
        catch (OperationCanceledException) when (_shutdownToken.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            _logger.Warning(ex, "OpenTAP worker {Method} failed.", method);
        }
        return false;
    }

    public void StopRun(Action cancelPreparation) => Abort(safetyStop: true, cancelPreparation);

    public void Abort(bool safetyStop = false) => Abort(safetyStop, cancelPreparation: null);

    private void Abort(bool safetyStop, Action? cancelPreparation)
    {
        StopStationIdentity();
        CancellationTokenSource? startup; long generation; long version; string? attempt;
        long? armedAt = null;
        TaskCompletionSource? permit = null;
        SafetyCallback? safety = null;
        var dispatchSafety = false;
        var waitForIdleSafety = false;
        lock (_killLock)
        {
            if (_runGate == 0 && cancelPreparation is not null)
            {
                // Mark the caller's token cancelled while admission is still excluded.
                // The Operator uses CancelAsync so preparation callbacks run outside this gate.
                cancelPreparation();
                return;
            }
            _ = _pausedBeforeRun?.TrySetResult(); _pausedBeforeRun = null;
            startup = _runStartup; generation = _runGate == 0 ? Interlocked.Read(ref _currentGeneration) : _runGeneration;
            version = _runVersion; attempt = _runGate == 0 ? string.Empty : _runAttempt;
            if (_runGate != 0)
            {
                _startupStopRequested = true;
                if (_killEligible) armedAt = ArmKillTimer(version, generation);
            }
            if (safetyStop && (_runGate == 0 || !_runRetiring))
            {
                permit = new(TaskCreationOptions.RunContinuationsAsynchronously);
                var safetyGeneration = generation == 0 ? _process.Generation : generation;
                safety = JoinOrStartSafetyCallbackUnderLock(safetyGeneration, permit.Task,
                    _runGate != 0, "ISafetyController.SafeIdle failed during safety abort.", out dispatchSafety);
                if (!dispatchSafety) permit = null;
                waitForIdleSafety = _runGate == 0;
            }
        }
        if (dispatchSafety) DispatchSafetyCallback(safety!);
        try
        {
            if (startup is not null)
            {
                try { startup.Cancel(); } catch (ObjectDisposedException) { }
                return;
            }
            if (generation == 0) return;
            try
            {
                _ = ObserveAbortAsync(_process.RequestGeneration(generation, WorkerProtocol.Abort,
                    new WorkerAbortRequest { SafetyStop = safetyStop, WatchdogArmedAt = armedAt }, WorkerJsonContext.Default.WorkerAbortRequest,
                    CancellationToken.None, runAttempt: attempt));
            }
            catch (Exception error) { _logger.Warning(error, "OpenTAP worker cooperative abort failed."); }
        }
        finally
        {
            // The callback is retained before dispatch and starts after the Worker stop is submitted.
            _ = permit?.TrySetResult();
            if (waitForIdleSafety && safety is not null && !ReferenceEquals(_retirementCallbackOwner, this))
                safety.Completion.GetAwaiter().GetResult();
        }
    }

    private async Task ObserveAbortAsync(Task<WorkerEnvelope> request)
    {
        try { ThrowIfFailed(await request.ConfigureAwait(false)); }
        catch (Exception error) { _logger.Warning(error, "OpenTAP worker cooperative abort failed."); }
    }

    public bool TrySetStepEnabled(string stepPath, bool enabled)
        => TryBool(
            WorkerProtocol.TrySetStepEnabled,
            new WorkerSetEnabledRequest { StepPath = stepPath, Enabled = enabled },
            WorkerJsonContext.Default.WorkerSetEnabledRequest);

    public bool TryGetStepConditionSummary(string stepPath, out string? summary)
    {
        var result = TryBoolResult(
            WorkerProtocol.TryGetStepConditionSummary,
            new WorkerPathRequest { Path = stepPath },
            WorkerJsonContext.Default.WorkerPathRequest);
        summary = result?.Value;
        return result?.Ok == true;
    }

    public bool TrySetAcquireSettings(string stepPath, int? sampleCount, int? intervalMs)
        => TryBool(
            WorkerProtocol.TrySetAcquireSettings,
            new WorkerAcquireSettingsRequest
            {
                StepPath = stepPath,
                SampleCount = sampleCount,
                IntervalMs = intervalMs,
            },
            WorkerJsonContext.Default.WorkerAcquireSettingsRequest);

    public bool TrySetMeanGteThreshold(string stepPath, double threshold)
        => TryBool(
            WorkerProtocol.TrySetMeanGteThreshold,
            new WorkerMeanGteRequest { StepPath = stepPath, Threshold = threshold },
            WorkerJsonContext.Default.WorkerMeanGteRequest);

    public bool TryBindSlotResource(string slotName, string resource)
        => TryBool(
            WorkerProtocol.TryBindSlotResource,
            new WorkerBindSlotRequest { SlotName = slotName, Resource = resource },
            WorkerJsonContext.Default.WorkerBindSlotRequest);

    public IReadOnlyList<OpenTapParameterInfo> EnumerateParameters(
        OpenTapParameterScope scope,
        string? stepPath = null,
        bool includeReadOnly = false,
        OpenTapParameterListing listing = OpenTapParameterListing.StationOverrides)
    {
        try
        {
            return EnumerateParametersAsync(scope, stepPath, includeReadOnly, listing).GetAwaiter().GetResult();
        }
        catch (Exception ex)
        {
            _logger.Warning(ex, "OpenTAP worker enumerate parameters failed.");
            return [];
        }
    }

    public async Task<IReadOnlyList<OpenTapParameterInfo>> EnumerateParametersAsync(OpenTapParameterScope scope,
        string? stepPath, bool includeReadOnly, OpenTapParameterListing listing, CancellationToken cancellationToken = default)
    {
        var envelope = await RequestControlAsync(WorkerProtocol.EnumerateParameters, (generation, token) => _process.RequestGeneration(generation,
            WorkerProtocol.EnumerateParameters, new WorkerEnumerateParametersRequest
            {
                Scope = scope,
                StepPath = stepPath,
                IncludeReadOnly = includeReadOnly,
                Listing = listing,
            }, WorkerJsonContext.Default.WorkerEnumerateParametersRequest, token), cancellationToken).ConfigureAwait(false);
        ThrowIfFailed(envelope);
        return WorkerProtocol.ReadPayload(envelope, WorkerJsonContext.Default.WorkerParameterListResult)?.Items ?? [];
    }

    public bool TryGetParameter(string memberKey, out string? value)
    {
        var result = TryBoolResult(
            WorkerProtocol.TryGetParameter,
            new WorkerMemberKeyRequest { MemberKey = memberKey },
            WorkerJsonContext.Default.WorkerMemberKeyRequest);
        value = result?.Value;
        return result?.Ok == true;
    }

    public bool TrySetParameter(string memberKey, string value)
        => TryBool(
            WorkerProtocol.TrySetParameter,
            new WorkerMemberKeyRequest { MemberKey = memberKey, Value = value },
            WorkerJsonContext.Default.WorkerMemberKeyRequest);

    public async Task<bool> TrySetParameterAsync(string memberKey, string value, CancellationToken cancellationToken = default)
        => (await TryBoolResultAsync(WorkerProtocol.TrySetParameter,
            new WorkerMemberKeyRequest { MemberKey = memberKey, Value = value },
            WorkerJsonContext.Default.WorkerMemberKeyRequest, cancellationToken).ConfigureAwait(false))?.Ok == true;

    public IReadOnlyList<OpenTapPluginDirectoryInfo> ListPluginDirectories()
        => List(
            WorkerProtocol.ListPluginDirectories,
            WorkerJsonContext.Default.WorkerPluginDirectoryListResult,
            r => r.Items);

    public IReadOnlyList<OpenTapPackageInfo> ListInstalledPackages()
        => List(
            WorkerProtocol.ListInstalledPackages,
            WorkerJsonContext.Default.WorkerPackageListResult,
            r => r.Items);

    public IReadOnlyList<OpenTapDiscoveredAddress> ListDiscoveredDeviceAddresses()
        => List(
            WorkerProtocol.ListDiscoveredDeviceAddresses,
            WorkerJsonContext.Default.WorkerDiscoveredAddressListResult,
            r => r.Items);

    public void Dispose()
    {
        var generation = _process.Generation;
        var ownsGeneration = _process.OwnsGeneration(generation);
        RetirementClaim? retirement = null;
        lock (_killLock)
        {
            if (_disposed != 0) return;
            Volatile.Write(ref _disposed, 1);
            _killEligible = false;
            if (ownsGeneration && _process.Generation == generation)
                retirement = JoinOrStartRetirementUnderLock(generation);
        }

        if (retirement is { Dispatch: true } dispatch) DispatchSafetyCallback(dispatch.Callback);
        var retirementCompletion = retirement is { } claim
            ? CompleteRetirementAsync(claim, () => RetireUnresponsiveWorkerCoreAsync(claim.Callback, timedOut: false))
            : Task.CompletedTask;
        _shutdown.Cancel();
        CancellationTokenSource? startup; lock (_killLock) { startup = _runStartup; _startupStopRequested = true; }
        try { startup?.Cancel(); } catch (ObjectDisposedException) { }
        var killCompletion = CompleteRunKillTimerAsync();
        if (ReferenceEquals(_retirementCallbackOwner, this))
        {
            _ = DisposeProcessAfterKillAsync(killCompletion, retirementCompletion);
            return;
        }

        DisposeProcessAfterKillAsync(killCompletion, retirementCompletion).GetAwaiter().GetResult();
    }

    private Task LoadAsync(string method, CancellationToken cancellationToken, string? path = null, string? fixture = null)
        => MutateAsync(method, new WorkerPlanLoadRequest
        {
            Path = path,
            FixtureFileName = fixture,
            PlanSlotOverrides = [.. _settings.PlanSlotOverrides.Select(item => new PlanSlotOverride
            {
                PlanId = item.PlanId,
                SlotName = item.SlotName,
                Resource = item.Resource,
            })],
        }, WorkerJsonContext.Default.WorkerPlanLoadRequest, cancellationToken);

    private async Task MutateAsync<T>(string method, T payload,
        System.Text.Json.Serialization.Metadata.JsonTypeInfo<T> typeInfo, CancellationToken cancellationToken)
    {
        var envelope = await RequestIdleAsync((generation, stop) => _process.RequestGeneration(generation, method, payload, typeInfo, stop),
            ReadSnapshot, cancellationToken, payload is WorkerPlanLoadRequest load ? load.Path : null).ConfigureAwait(false);
        ThrowIfFailed(envelope);
    }

    private static WorkerSnapshot? ReadSnapshot(WorkerEnvelope envelope)
        => WorkerProtocol.ReadPayload(envelope, WorkerJsonContext.Default.WorkerSnapshot);

    private async Task<WorkerEnvelope> RequestIdleAsync(Func<long, CancellationToken, Task<WorkerEnvelope>> request,
        Func<WorkerEnvelope, WorkerSnapshot?>? readSnapshot, CancellationToken cancellationToken, string? loadPath = null)
    {
        var generation = await EnsureStartedAsync(cancellationToken, loadPath).ConfigureAwait(false);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _shutdownToken);
        await _idleRequestGate.WaitAsync(stop.Token).ConfigureAwait(false);
        Task<WorkerEnvelope>? pending = null;
        var changed = false;
        try
        {
            stop.Token.ThrowIfCancellationRequested();
            var interactionVersion = InteractionVersion;
            // Cancelling the caller's wait does not release a server attempt
            // that can still be evaluating metadata or mutating the plan.
            pending = request(generation, _shutdownToken);
            var reply = await pending.WaitAsync(stop.Token).ConfigureAwait(false);
            if (reply.Ok && readSnapshot?.Invoke(reply) is { } snapshot)
                changed = UpdateSnapshot(snapshot, interactionVersion, generation);
            return reply;
        }
        finally
        {
            if (pending is { IsCompleted: false }) _ = DrainIdleRequestAsync(pending);
            else _ = _idleRequestGate.Release();
            if (changed) RaiseSnapshotProperties();
        }
    }

    private async Task DrainIdleRequestAsync(Task<WorkerEnvelope> pending)
    {
        try { _ = await pending.ConfigureAwait(false); }
        catch (Exception error) { _logger.Warning(error, "The interrupted Worker plan request failed during cleanup."); }
        finally { _ = _idleRequestGate.Release(); }
    }

    private async Task<OpenTapRunSummary> RunCoreAsync<T>(
        string method,
        T payload,
        System.Text.Json.Serialization.Metadata.JsonTypeInfo<T> typeInfo,
        IProgress<OpenTapProgress>? progress,
        CancellationToken cancellationToken,
        string runId)
    {
        IDisposable? benchLease = null;
        if (_bench is not null && !_bench.TryEnter(BenchOperation.Run, out benchLease, out var busy))
            throw new InvalidOperationException(busy);
        using var admittedBench = benchLease;
        var startedAt = _clock.UtcNow;
        var planName = LoadedPlanName ?? Path.GetFileNameWithoutExtension(LoadedPlanPath) ?? string.Empty;
        using var startup = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _shutdownToken);
        await _idleRequestGate.WaitAsync(startup.Token).ConfigureAwait(false);
        try { await _startupGate.WaitAsync(startup.Token).ConfigureAwait(false); }
        catch { _ = _idleRequestGate.Release(); throw; }
        var previousGeneration = Interlocked.Read(ref _currentGeneration);
        var admitted = false;
        try
        {
            lock (_killLock)
            {
                if (_runGate != 0) throw new InvalidOperationException("A run is already in progress.");
                cancellationToken.ThrowIfCancellationRequested();
                startup.Token.ThrowIfCancellationRequested();
                _runGate = 1;
                _runGeneration = 0;
                admitted = true;
                _runStartup = startup;
                _startupStopRequested = false;
                _runRetiring = false;
                _runVersion = checked(_runVersion + 1);
                _runAttempt = _runVersion.ToString(System.Globalization.CultureInfo.InvariantCulture);
            }
            var generation = await EnsureStartedUnderGateAsync(startup.Token, forRun: true).ConfigureAwait(false);
            lock (_killLock) _runGeneration = generation;
        }
        catch (OperationCanceledException) when (startup.IsCancellationRequested && admitted)
        {
            await ReleaseRunAdmissionAsync().ConfigureAwait(false);
            return CancelledSummary(runId, planName, startedAt, "OpenTAP worker startup was cancelled.");
        }
        catch
        {
            if (admitted) await ReleaseRunAdmissionAsync().ConfigureAwait(false);
            throw;
        }
        finally
        {
            _ = _startupGate.Release();
            _ = _idleRequestGate.Release();
        }
        OpenTapRunSummary? outcome = null;
        Exception? failure = null;
        try
        {
            if (previousGeneration != Interlocked.Read(ref _currentGeneration)) RaiseSnapshotProperties();
            outcome = await RunAdmittedAsync(method, payload, typeInfo, progress, cancellationToken, runId, startup).ConfigureAwait(false);
            return outcome;
        }
        catch (Exception error)
        {
            outcome = (error as OpenTapWorkerRunException)?.Summary;
            failure = error;
            throw;
        }
        finally
        {
            try { await ReleaseRunAdmissionAsync().ConfigureAwait(false); }
            catch (Exception error) { throw RetirementFailure(error, outcome, failure); }
        }
    }

    private async Task ReleaseRunAdmissionAsync()
    {
        lock (_killLock)
        {
            _runRetiring = true;
        }
        try
        {
            while (true)
            {
                SafetyCallback? safety;
                lock (_killLock)
                {
                    safety = _safetyCallback?.Generation == _runGeneration ? _safetyCallback : null;
                    if (safety is null)
                    {
                        ClearAdmissionUnderLock();
                        return;
                    }
                }
                await safety.Completion.ConfigureAwait(false);
                Task? retirement;
                lock (_killLock)
                {
                    if (!ReferenceEquals(_safetyCallback, safety)) continue;
                    retirement = safety.RetirementCommitted ? safety.Retirement : null;
                    if (retirement is null)
                    {
                        safety.RetainForRun = false;
                        ReleaseSafetyCallbackUnderLock(safety);
                        ClearAdmissionUnderLock();
                        return;
                    }
                }
                await retirement.ConfigureAwait(false);
                lock (_killLock)
                {
                    safety.RetainForRun = false;
                    ReleaseSafetyCallbackUnderLock(safety);
                    ClearAdmissionUnderLock();
                    return;
                }
            }
        }
        catch
        {
            lock (_killLock)
            {
                if (_safetyCallback?.Generation == _runGeneration && _safetyCallback is { } safety)
                {
                    safety.RetainForRun = false;
                    ReleaseSafetyCallbackUnderLock(safety);
                }
                ClearAdmissionUnderLock();
            }
            throw;
        }

        void ClearAdmissionUnderLock()
        {
            _runStartup = null;
            _runAttempt = null;
            _runGate = 0;
        }
    }

    private async Task<OpenTapRunSummary> RunAdmittedAsync<T>(
        string method,
        T payload,
        System.Text.Json.Serialization.Metadata.JsonTypeInfo<T> typeInfo,
        IProgress<OpenTapProgress>? progress,
        CancellationToken cancellationToken,
        string runId, CancellationTokenSource startup)
    {
        var startedAt = _clock.UtcNow;
        var planName = LoadedPlanName ?? Path.GetFileNameWithoutExtension(LoadedPlanPath) ?? string.Empty;
        var evidence = payload switch
        {
            WorkerRunRequest run => run.Admission?.Evidence,
            WorkerRunSelectionRequest selected => selected.Admission?.Evidence,
            _ => null,
        };
        // The admitted generation owns the simulation. The editable settings can name
        // several scripts or change after dispatch, including while retiring a lost Worker.
        var generationStartup = _generationStartup ?? throw new InvalidOperationException("Missing Worker startup configuration.");
        var simulation = _generationSimulation;
        using var recovery = new WorkerProgressRecovery(runId, _runGeneration, _runVersion, () => OpenRecoverySpool(runId, simulation is not null));
        OpenTapRunSummary? outcome = null;
        var dispatched = false;
        var receivedEnvelope = false;
        IPhysicalRunLease? physicalLease = null;
        CancellationTokenRegistration withdrawal = default;
        var terminalSafetyConfirmed = false;
        var physicalDisableAttempted = 0;
        var physicalDisableCompletion = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        Exception? runFailure = null;
        async Task<bool> DisablePhysicalEnableOnceAsync(string message)
        {
            if (Interlocked.Exchange(ref physicalDisableAttempted, 1) == 0)
            {
                try
                {
                    using var deadline = CancellationTokenSource.CreateLinkedTokenSource(_shutdownToken);
                    deadline.CancelAfter(_killTimeout);
                    await physicalLease!.DisablePhysicalEnableAsync(deadline.Token)
                        .WaitAsync(deadline.Token).ConfigureAwait(false);
                    _ = physicalDisableCompletion.TrySetResult(true);
                }
                catch (Exception error)
                {
                    _logger.Warning(error, "{Message}", message);
                    _ = physicalDisableCompletion.TrySetResult(false);
                }
            }
            return await physicalDisableCompletion.Task.ConfigureAwait(false);
        }
        try
        {
            while (true)
            {
                Task? paused;
                lock (_killLock)
                {
                    if (_startupStopRequested) throw new OperationCanceledException(startup.Token);
                    startup.Token.ThrowIfCancellationRequested();
                    paused = _pausedBeforeRun?.Task;
                }
                if (paused is null) break;
                await paused.WaitAsync(startup.Token).ConfigureAwait(false);
            }
            if (evidence?.ExecutionScope == RunExecutionScopes.DiagnosticSelection) RequireEngineerMode();
            physicalLease = await PreparePhysicalLeaseAsync(method, payload, runId, startup.Token).ConfigureAwait(false);
            if (physicalLease is not null)
            {
                withdrawal = physicalLease.Withdrawal.Register(() =>
                {
                    TryInvalidatePhysicalRecovery("The physical-enable lease was withdrawn before terminal station feedback.");
                    _ = DisablePhysicalEnableOnceAsync("Physical enable withdrawal failed.");
                    Abort(safetyStop: true);
                });
            }
            Task<WorkerEnvelope> requestTask;
            {
                try
                {
                    while (true)
                    {
                        Task? paused;
                        await _idleRequestGate.WaitAsync(startup.Token).ConfigureAwait(false);
                        try
                        {
                            lock (_killLock)
                            {
                                if (_startupStopRequested) throw new OperationCanceledException(startup.Token);
                                startup.Token.ThrowIfCancellationRequested();
                                paused = _pausedBeforeRun?.Task;
                                if (paused is null && IsExecuting)
                                {
                                    if (evidence?.ExecutionScope == RunExecutionScopes.DiagnosticSelection) RequireEngineerMode();
                                    // Queue Run under the same lock that owns pre-dispatch Abort.
                                    var version = _runVersion;
                                    var generation = _runGeneration;
                                    _terminalProgress = false;
                                    requestTask = _process.RequestGeneration(generation, method, payload, typeInfo, CancellationToken.None,
                                        onEvent: ev => HandleRunEvent(ev, progress, recovery), runAttempt: _runAttempt,
                                        watchdog: _killTimeout, onStop: started => ArmKillTimer(version, generation, started));
                                    dispatched = true;
                                    _killEligible = true;
                                    _runStartup = null;
                                    break;
                                }
                                if (paused is null)
                                {
                                    IsExecuting = true;
                                }
                            }
                        }
                        finally { _ = _idleRequestGate.Release(); }
                        if (paused is null) Raise(nameof(IsExecuting));
                        else await paused.WaitAsync(startup.Token).ConfigureAwait(false);
                    }
                }
                catch (OperationCanceledException) when (startup.IsCancellationRequested || Volatile.Read(ref _startupStopRequested))
                {
                    ClearPreadmissionPause();
                    return CancelledSummary(runId, planName, startedAt, "OpenTAP worker startup was cancelled.");
                }
                catch
                {
                    ClearPreadmissionPause();
                    throw;
                }
                finally
                {
                    lock (_killLock) _runStartup = null;
                }
            }

            using (cancellationToken.Register(() => Abort(safetyStop: false)))
            {
                var envelope = await requestTask.ConfigureAwait(false);
                receivedEnvelope = true;
                if (!envelope.Ok && envelope.Payload is null) ThrowIfFailed(envelope);
                var result = WorkerProtocol.ReadPayload(envelope, WorkerJsonContext.Default.WorkerRunResult)
                             ?? throw new InvalidOperationException("Worker run response was empty.");
                // A failure response can carry a legitimate terminal summary. Apply
                // the same identity checks before exposing it through an exception.
                if (envelope.Method != method || result.Summary.RunId != runId
                    // OpenTAP maps Inconclusive and NotSet to Unknown. They are
                    // completed observations, even though neither qualifies a run.
                    || !Enum.IsDefined(result.Summary.Result)
                    || evidence is null || result.Summary.Selection != evidence)
                {
                    throw new InvalidOperationException("Worker returned a missing or mismatched execution scope.");
                }

                if (envelope.Ok && result.Snapshot is not null)
                {
                    ApplySnapshot(result.Snapshot, expectedGeneration: _runGeneration);
                }

                generationStartup.RequireSimulationEvidence(result.Summary.Simulation, simulation?.Scenario);

                var summary = result.Summary;
                if (!envelope.Ok && physicalLease is not null)
                {
                    // Keep the original verdict on the exception for comparison and
                    // audit. The failed RPC never confirms safety or returns success.
                    // The finally block withdraws the lease and latches physical reuse.
                    summary = summary with
                    {
                        DeliveryFailed = true,
                        ErrorMessage = $"{summary.ErrorMessage} Physical Worker delivery failed. Terminal safety is unconfirmed.".Trim(),
                    };
                }
                else if (physicalLease is not null)
                {
                    using var terminalDeadline = CancellationTokenSource.CreateLinkedTokenSource(_shutdownToken);
                    terminalDeadline.CancelAfter(_killTimeout);
                    try
                    {
                        terminalSafetyConfirmed = await physicalLease
                            .ConfirmTerminalSafeStateAsync(terminalDeadline.Token)
                            .WaitAsync(terminalDeadline.Token).ConfigureAwait(false);
                    }
                    catch (Exception error)
                    {
                        _logger.Warning(error, "Independent terminal station safety feedback was unavailable.");
                        terminalSafetyConfirmed = false;
                    }
                    if (!await DisablePhysicalEnableOnceAsync("Physical enable retirement failed.").ConfigureAwait(false))
                        terminalSafetyConfirmed = false;
                    if (!terminalSafetyConfirmed)
                    {
                        PhysicalState.Fail();
                        summary = summary with
                        {
                            Result = RunResult.Error,
                            Verdict = "Error",
                            // The identity caller adds recovery guidance after its private
                            // Worker retires. Keep the query failure it needs to report.
                            ErrorMessage = method == WorkerProtocol.QueryStationIdentity
                                ? summary.ErrorMessage ?? "The instrument identity could not be accepted."
                                : "Independent station safety did not confirm terminal shutdown; physical reuse is latched unavailable.",
                        };
                    }
                }
                outcome = summary;
                if (!envelope.Ok)
                    throw new OpenTapWorkerRunException(summary, new InvalidOperationException(envelope.Error ?? "Worker run delivery failed."));
                return outcome;
            }
        }
        catch (Exception ex) when (dispatched && (!_process.IsAlive || ConnectionFailed(ex)))
        {
            runFailure = ex;
            try { await HandleWorkerDeathAsync(ex, runId).ConfigureAwait(false); }
            catch (Exception retirement) { runFailure = RetirementFailure(retirement, null, ex); }
            if (outcome is null)
            {
                // A rejected response remains an error even if the worker also
                // exited. Do not disguise it as an interrupted request.
                if (receivedEnvelope)
                {
                    if (!ReferenceEquals(runFailure, ex)) throw runFailure;
                    throw;
                }
                var reason = physicalLease is null ? "OpenTAP worker was terminated."
                    : "Physical Worker state was lost before independent terminal shutdown feedback; reuse is latched unavailable.";
                outcome = CancelledSummary(runId, planName, startedAt, reason + " " + ex.Message) with
                {
                    Selection = evidence,
                    Simulation = simulation,
                    WorkerLoss = recovery.Recover(),
                    Result = physicalLease is null ? RunResult.Cancelled : RunResult.Error,
                    Verdict = physicalLease is null ? "Aborted" : "Error",
                };
            }
            if (!ReferenceEquals(runFailure, ex)) throw new OpenTapWorkerRunException(outcome, runFailure);
            if (ex is OpenTapWorkerRunException) throw;
            return outcome;
        }
        catch (Exception error) { runFailure = error; throw; }
        finally
        {
            withdrawal.Dispose();
            if (physicalLease is not null)
            {
                try
                {
                    if (!terminalSafetyConfirmed)
                    {
                        PhysicalState.Fail();
                        TryInvalidatePhysicalRecovery("Physical execution ended without matched terminal station safety feedback.");
                    }
                    if (!await DisablePhysicalEnableOnceAsync("Physical enable retirement failed.").ConfigureAwait(false))
                    {
                        terminalSafetyConfirmed = false;
                        TryInvalidatePhysicalRecovery("Physical enable could not be withdrawn after terminal feedback.");
                    }
                    if (!terminalSafetyConfirmed)
                    {
                        SafetyCallback? callback;
                        bool dispatch;
                        lock (_killLock)
                        {
                            callback = JoinOrStartSafetyCallbackUnderLock(_runGeneration, Task.CompletedTask,
                                true, "Physical run ended without matched terminal station safety feedback.", out dispatch);
                        }

                        if (dispatch) DispatchSafetyCallback(callback!);
                        if (callback is not null) await callback.Completion.ConfigureAwait(false);
                    }
                }
                finally
                {
                    try { physicalLease.Dispose(); }
                    catch (Exception error) { _logger.Warning(error, "Physical interlock lease disposal failed."); }
                }
            }
            Exception? retirementFailure = null;
            try { await CompleteRunKillTimerAsync().ConfigureAwait(false); }
            catch (Exception error) { retirementFailure = error; }
            finally
            {
                if (IsExecuting) { IsExecuting = false; Raise(nameof(IsExecuting)); }
                ClearInteractionState();
            }
            if (retirementFailure is not null)
                throw RetirementFailure(retirementFailure, outcome, runFailure);
        }
    }

    private async Task<IPhysicalRunLease?> PreparePhysicalLeaseAsync<T>(string method, T payload,
        string runId, CancellationToken cancellationToken)
    {
        string? stepPath = null;
        string[]? stepPaths = null;
        var includeCleanup = true;
        switch (payload)
        {
            case WorkerRunRequest:
                break;
            case WorkerRunSelectionRequest selected:
                stepPath = selected.StepPath;
                stepPaths = selected.StepPaths;
                includeCleanup = selected.IncludeCleanup;
                break;
            default:
                throw new InvalidOperationException($"Unsupported run payload for {method}.");
        }

        var generation = _runGeneration;
        var channel = _process.ReadinessFor(generation);
        if (channel is null) return null; // Only mock initialization omits the channel.
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        budget.CancelAfter(ReadinessTimeout);
        var token = budget.Token;
        var prepared = await channel.ExchangeAsync(new WorkerPrepareRunRequest
        {
            RunId = runId,
            StepPath = stepPath,
            StepPaths = stepPaths,
            IncludeCleanup = includeCleanup,
        }, token).ConfigureAwait(false);
        if (prepared.Error is { } errorMessage) throw new InvalidOperationException(errorMessage);
        if (!prepared.Required) throw new InvalidOperationException("Worker did not require physical readiness.");
        var challenge = prepared.Challenge ?? throw new InvalidOperationException("Worker omitted its physical readiness challenge.");
        var operatorPolicy = TestMachinePolicy is { } fixturePolicy
            ? fixturePolicy.Revalidate()
            : HardwareTest.MachinePolicy.PhysicalAdmissionPolicy.LoadInstalled(AppContext.BaseDirectory);
        if (!string.Equals(challenge.PolicyDigest, operatorPolicy.Digest, StringComparison.Ordinal)
            || !string.Equals(challenge.StationId, operatorPolicy.Policy.StationId, StringComparison.Ordinal))
        {
            throw new InvalidOperationException("Operator and Worker no longer agree on the current machine policy; physical enable was not requested.");
        }
        if (_safety is not IPhysicalRunInterlock interlock)
            throw new InvalidOperationException("Physical execution requires a recording station interlock adapter; the no-op controller is never accepted.");
        var expiry = DateTimeOffset.FromUnixTimeMilliseconds(challenge.ExpiresAtUnixMilliseconds);
        var recovery = new PhysicalRecoveryChallenge(challenge.StationId, challenge.SessionGeneration,
            challenge.PolicyDigest, challenge.Nonce, expiry);
        IPhysicalRunLease lease;
        Task<IPhysicalRunLease>? acquisition = null;
        try
        {
            var feedback = await Task.Run(() => interlock.ConfirmRecoveryAsync(recovery, token), token)
                .WaitAsync(token).ConfigureAwait(false);
            if (!interlock.IsArmed || !feedback.Safe || feedback.Challenge != recovery || expiry <= _clock.UtcNow)
                throw new InvalidOperationException("Physical execution remains unavailable until fresh independent recovery feedback matches this station.");
            if (Volatile.Read(ref PhysicalState.Unavailable) == 2)
                throw new InvalidOperationException("Interlock failed to persist recovery invalidation. Service is required.");
            acquisition = Task.Run(() => interlock.AcquireAsync(new PhysicalRunChallenge(challenge.StationId,
                challenge.Nonce, expiry, challenge.CanonicalBytes()), token), token);
            lease = await acquisition.WaitAsync(token).ConfigureAwait(false);
        }
        catch
        {
            TryInvalidatePhysicalRecovery("Physical recovery or enable was not confirmed before admission.");
            if (acquisition is not null) _ = WithdrawLateAcquisitionAsync(acquisition);
            throw;
        }
        try
        {
            if (!lease.IsPhysicalEnableAsserted || lease.Signature.Length == 0 || string.IsNullOrWhiteSpace(lease.SignerId))
                throw new InvalidOperationException("Station interlock did not return signed current safe-state feedback and physical enable.");
            var permit = new WorkerRunPermit
            {
                Challenge = challenge,
                SignerId = lease.SignerId,
                Signature = [.. lease.Signature],
            };
            var receipt = await channel.ExchangeAsync(new WorkerPrepareRunRequest { ControlPermit = permit }, token)
                .ConfigureAwait(false);
            if (!receipt.Accepted || expiry <= _clock.UtcNow || _process.Generation != generation)
                throw new InvalidOperationException(receipt.Error ?? "Worker did not accept the current permit.");
            if (Interlocked.CompareExchange(ref PhysicalState.Unavailable, 0, 1) == 2)
                throw new InvalidOperationException("Interlock recovery invalidation remains unresolved.");
            return lease;
        }
        catch
        {
            try
            {
                using var deadline = new CancellationTokenSource(_killTimeout);
                await lease.DisablePhysicalEnableAsync(deadline.Token)
                    .WaitAsync(deadline.Token).ConfigureAwait(false);
            }
            catch (Exception error)
            {
                TryInvalidatePhysicalRecovery("Rejected physical interlock lease could not withdraw enable.");
                _logger.Warning(error, "Rejected physical interlock lease could not withdraw enable.");
            }
            finally { lease.Dispose(); }
            throw;
        }
    }

    private async Task WithdrawLateAcquisitionAsync(Task<IPhysicalRunLease> acquisition)
    {
        try
        {
            using var lease = await acquisition.ConfigureAwait(false);
            using var stop = new CancellationTokenSource(_killTimeout);
            await lease.DisablePhysicalEnableAsync(stop.Token).WaitAsync(stop.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (acquisition.IsCanceled) { }
        catch (Exception error) { _logger.Warning(error, "Failed or delayed station acquisition remained unavailable."); }
    }

    private void HandleRunEvent(WorkerEnvelope envelope, IProgress<OpenTapProgress>? progress, WorkerProgressRecovery recovery)
    {
        if (!string.Equals(envelope.Method, WorkerProtocol.Progress, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        var reported = WorkerProtocol.ReadPayload(envelope, WorkerJsonContext.Default.OpenTapProgress);
        if (reported is null)
        {
            return;
        }

        recovery.Receive(reported);
        if (reported.IsCompleted)
        {
            lock (_killLock) _terminalProgress = true;
        }
        ApplyFromProgress(reported);
        progress?.Report(reported);
    }

    internal void ApplyFromProgress(OpenTapProgress progress)
    {
        lock (_interactionSync)
        {
            if (progress.ClosedInteractionId is { } closed)
            {
                _ = _closedInteractions.Add(closed);
                if (_pendingInteraction?.Id != closed) return;
                _pendingInteraction = null;
            }

            // Listener telemetry cannot acknowledge a pending prompt. Resume, an elapsed
            // wait and terminal progress own that transition.
            if (!progress.AwaitingOperator && !progress.IsCompleted && _pendingInteraction is not null)
                return;

            if (progress.IsInteractionUpdate)
            {
                if (progress.InteractionRequest is { } update && _pendingInteraction is { } pending
                    && update.Id == pending.Id && update.ReadoutSequence > pending.ReadoutSequence)
                {
                    _pendingInteraction = pending with { Readout = update.Readout, ReadoutSequence = update.ReadoutSequence };
                }
                return;
            }

            // A control snapshot may already carry a newer reading by the time
            // the original guarded prompt reaches the progress callback.
            if (!progress.IsCompleted && progress.AwaitingOperator && progress.InteractionRequest is { } opened
                && _pendingInteraction is { Readout.RequireInRange: true } current
                && current.Id == opened.Id && current.ReadoutSequence > opened.ReadoutSequence)
            {
                return;
            }

            IsAwaitingOperator = progress.AwaitingOperator;
            OperatorPromptMessage = progress.OperatorPromptMessage;
            if (progress.InteractionRequest is { } shown)
            {
                _pendingInteraction = shown;
                _ = _closedInteractions.Remove(shown.Id);
            }
            else if (!progress.AwaitingOperator)
            {
                _pendingInteraction = null;
            }

            if (progress.InteractionRequest is not null || progress.IsCompleted)
                _interactionVersion++;
        }

        RaiseInteractionState();
    }

    private bool TryBool<T>(string method, T payload, System.Text.Json.Serialization.Metadata.JsonTypeInfo<T> typeInfo)
        => TryBoolResult(method, payload, typeInfo)?.Ok == true;

    private WorkerBoolResult? TryBoolResult<T>(
        string method,
        T payload,
        System.Text.Json.Serialization.Metadata.JsonTypeInfo<T> typeInfo)
    {
        try
        {
            return TryBoolResultAsync(method, payload, typeInfo, CancellationToken.None).GetAwaiter().GetResult();
        }
        catch (Exception ex)
        {
            _logger.Warning(ex, "OpenTAP worker {Method} failed.", method);
            return null;
        }
    }

    private async Task<WorkerBoolResult?> TryBoolResultAsync<T>(string method, T payload,
        System.Text.Json.Serialization.Metadata.JsonTypeInfo<T> typeInfo, CancellationToken cancellationToken)
    {
        var interactionVersion = InteractionVersion;
        var envelope = await RequestControlAsync(method, (generation, token) => _process.RequestGeneration(generation, method, payload, typeInfo, token), cancellationToken)
            .ConfigureAwait(false);
        if (!envelope.Ok)
        {
            _logger.Warning("OpenTAP worker {Method} failed: {Message}", method, envelope.Error);
            return null;
        }

        var result = WorkerProtocol.ReadPayload(envelope, WorkerJsonContext.Default.WorkerBoolResult);

        return result;
    }

    private async Task<WorkerEnvelope> RequestControlAsync(string method, Func<long, CancellationToken, Task<WorkerEnvelope>> request,
        CancellationToken cancellationToken)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _shutdownToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(5));
        try
        {
            var readSnapshot = method is WorkerProtocol.EnumerateParameters or WorkerProtocol.ListPluginDirectories
                or WorkerProtocol.ListInstalledPackages or WorkerProtocol.ListDiscoveredDeviceAddresses
                ? (Func<WorkerEnvelope, WorkerSnapshot?>?)null
                : envelope => WorkerProtocol.ReadPayload(envelope, WorkerJsonContext.Default.WorkerBoolResult)?.Snapshot;
            return await RequestIdleAsync(request, readSnapshot, deadline.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested && !_shutdownToken.IsCancellationRequested)
        {
            throw new TimeoutException($"OpenTAP worker did not respond to {method}.");
        }
    }

    private IReadOnlyList<TItem> List<TResult, TItem>(
        string method,
        System.Text.Json.Serialization.Metadata.JsonTypeInfo<TResult> typeInfo,
        Func<TResult, List<TItem>?> select)
    {
        try
        {
            var envelope = RequestControlAsync(method, (generation, token) => _process.RequestGeneration(generation, method, token), CancellationToken.None)
                .GetAwaiter().GetResult();
            ThrowIfFailed(envelope);
            var result = WorkerProtocol.ReadPayload(envelope, typeInfo);
            return result is null ? [] : select(result) ?? [];
        }
        catch (Exception ex)
        {
            // An empty list means that nothing is installed or connected. Callers show this instead.
            _logger.Warning(ex, "OpenTAP worker {Method} failed.", method);
            throw;
        }
    }

    private async Task<long> EnsureStartedAsync(CancellationToken cancellationToken, string? loadPath)
    {
        using var startup = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _shutdownToken);
        await _startupGate.WaitAsync(startup.Token).ConfigureAwait(false);
        long generation;
        var previousGeneration = Interlocked.Read(ref _currentGeneration);
        try { generation = await EnsureStartedUnderGateAsync(startup.Token, forRun: false, loadPath).ConfigureAwait(false); }
        finally
        {
            _ = _startupGate.Release();
            if (previousGeneration != Interlocked.Read(ref _currentGeneration)) RaiseSnapshotProperties();
        }
        return generation;
    }

    // The gate reserves startup before run admission. Once admitted, even a dead
    // generation stays pinned until that run has consumed terminal cleanup.
    private async Task<long> EnsureStartedUnderGateAsync(CancellationToken stop, bool forRun, string? loadPath = null)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        _process.RequireRetirementComplete();
        if (!forRun && Volatile.Read(ref _runGate) != 0)
        {
            if (!_process.IsAlive || _currentGeneration == 0)
                throw new OpenTapWorkerProcessException("The admitted Worker generation is unavailable; wait for run cleanup.");
            return _currentGeneration;
        }
        var prepared = WorkerStartupConfiguration.PrepareForPlan(_settings, TestMachinePolicy,
            loadPath ?? LoadedPlanPath, verifyFile: forRun || loadPath is not null);
        if (_process.IsAlive && _generationStartup?.Identity == prepared.Identity && _currentGeneration == _process.Generation)
            return _currentGeneration;
        stop.ThrowIfCancellationRequested();
        _ = OpenTapWorkerProcess.ResolveExecutablePath(_process.ExecutablePath);
        var confirmed = await _process.StartPreparedAsync(prepared, stop, () =>
        {
            lock (_interactionSync)
            {
                _currentGeneration = 0;
                _planLoadId = null; _acquisition = false;
                LoadedPlanPath = null; LoadedPlanName = null; _stepTree = []; _slots = [];
                LoadedProgramArtifactIdentity = null; _loadedProgramArtifactGeneration = 0;
                _pendingInteraction = null; IsAwaitingOperator = false; OperatorPromptMessage = null;
                _interactionVersion++;
            }
        }).ConfigureAwait(false);
        lock (_interactionSync)
        {
            _generationStartup = prepared;
            _generationSimulation = prepared.SimulationDigest is { } digest
                ? new RunSimulationEvidence("native-gpib", digest, confirmed.EffectiveNativeGpibSimulationScenario) : null;
            _currentGeneration = _process.Generation;
            return _currentGeneration;
        }
    }

    private void RaiseSnapshotProperties()
    {
        Raise(nameof(LoadedPlanPath)); Raise(nameof(LoadedPlanName));
        Raise(nameof(LoadedProgramArtifactIdentity));
        Raise(nameof(LoadedPlanSha256)); Raise(nameof(LoadedProgramSidecarSha256));
        Raise(nameof(StepTree)); Raise(nameof(InstrumentSlots)); RaiseInteractionState();
    }

    internal void ApplySnapshot(WorkerSnapshot snapshot, int? interactionVersion = null, long? expectedGeneration = null)
    {
        if (UpdateSnapshot(snapshot, interactionVersion, expectedGeneration)) RaiseSnapshotProperties();
    }

    private bool UpdateSnapshot(WorkerSnapshot snapshot, int? interactionVersion, long? expectedGeneration)
    {
        lock (_interactionSync)
        {
            if (expectedGeneration is not null && expectedGeneration != _currentGeneration) return false;
            // A new prompt can arrive on the run stream before the old Resume reply.
            if (interactionVersion is not null && interactionVersion != _interactionVersion)
                return false;

            _planLoadId = snapshot.PlanLoadId;
            _acquisition = snapshot.ReferenceAcquisition;
            LoadedPlanPath = snapshot.LoadedPlanPath;
            LoadedPlanName = snapshot.LoadedPlanName;
            LoadedProgramArtifactIdentity = snapshot.LoadedProgramArtifactIdentity;
            _loadedProgramArtifactGeneration = snapshot.LoadedProgramArtifactIdentity is null
                ? 0 : expectedGeneration ?? _currentGeneration;
            _stepTree = snapshot.StepTree;
            _slots = snapshot.InstrumentSlots;
            // Execution belongs to the admitted request. A control reply can describe
            // the Worker immediately before it begins that request.
            var next = snapshot.PendingInteraction is { } described && _closedInteractions.Contains(described.Id) ? null : snapshot.PendingInteraction;
            var ended = next is null && snapshot.PendingInteraction is not null;
            IsAwaitingOperator = snapshot.IsAwaitingOperator && !ended;
            OperatorPromptMessage = ended ? null : snapshot.OperatorPromptMessage;
            if (_pendingInteraction?.Id != next?.Id)
                _interactionVersion++;
            // Live updates do not advance the prompt version and can overtake a control reply.
            if (_pendingInteraction is not { } current || next is not { } incoming
                || incoming.Id != current.Id || incoming.ReadoutSequence >= current.ReadoutSequence)
            {
                _pendingInteraction = next;
            }
        }

        return true;
    }

    private long? ArmKillTimer(long version, long generation, long? workerStop = null)
    {
        lock (_killLock)
        {
            if (_disposed != 0 || !_killEligible || _runGate == 0 || _runVersion != version
                || _runGeneration != generation || (workerStop.HasValue && (_terminalProgress
                    || _process.Generation != generation || IsRetirementCommittedUnderLock(generation))))
            {
                return null;
            }

            TimeSpan Remaining()
            {
                var left = _killTimeout - System.Diagnostics.Stopwatch.GetElapsedTime(_killStarted);
                return left > TimeSpan.Zero ? left : TimeSpan.Zero;
            }

            if (_killCts is not null)
            {
                if (_killCts.IsCancellationRequested || _killTask.IsCompleted) return null;
                // A local Stop can overtake an earlier worker notice on the pipe.
                // Only shorten the existing deadline. Never replace its owner.
                if (workerStop is { } earlier && earlier < _killStarted)
                {
                    _killStarted = earlier;
                    _ = _killTimer!.Change(Remaining(), Timeout.InfiniteTimeSpan);
                }
                return _killStarted;
            }

            // Start the delay before acknowledging. The callback uses the same
            // local monotonic clock and charges RPC transit to this attempt.
            _killStarted = workerStop ?? System.Diagnostics.Stopwatch.GetTimestamp();
            var cts = new CancellationTokenSource();
            var deadline = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            _killTimer = new Timer(_ => deadline.TrySetResult(), null, Remaining(), Timeout.InfiniteTimeSpan);
            var attempt = _runAttempt;
            _killCts = cts;
            _killTask = Task.Run(async () =>
            {
                try
                {
                    await deadline.Task.WaitAsync(cts.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    return;
                }

                // A completed execution can still own a blocked progress acknowledgement.
                // Ask about this exact private attempt; IsExecuting alone is insufficient.
                try
                {
                    using var probe = CancellationTokenSource.CreateLinkedTokenSource(cts.Token);
                    probe.CancelAfter(WorkerStopWatchdog.ProbeTimeout);
                    var reply = await _process.RequestGeneration(generation, WorkerProtocol.GetRunAttemptState,
                        new WorkerResumeRequest(), WorkerJsonContext.Default.WorkerResumeRequest, probe.Token, runAttempt: attempt)
                        .WaitAsync(probe.Token).ConfigureAwait(false);
                    if (reply.Ok && WorkerProtocol.ReadPayload(reply, WorkerJsonContext.Default.WorkerBoolResult)?.Ok == true) return;
                }
                catch (OperationCanceledException) when (cts.IsCancellationRequested) { return; }
                catch (Exception error) { try { _logger.Warning(error, "Worker attempt-state probe did not confirm terminal execution."); } catch { } }

                RetirementClaim? retirement;
                lock (_killLock)
                {
                    // This is the single escalation commitment. Completion/disposal either
                    // cancels before it, or joins this exact task before releasing admission.
                    if (_disposed != 0 || !ReferenceEquals(_killCts, cts) || cts.IsCancellationRequested || !_killEligible
                        || _runGate == 0 || _runVersion != version || _runGeneration != generation || _runAttempt != attempt
                        || _process.Generation != generation)
                    {
                        return;
                    }

                    retirement = JoinOrStartRetirementUnderLock(generation);
                }
                if (retirement is { Dispatch: true } dispatch) DispatchSafetyCallback(dispatch.Callback);
                if (retirement is { } claim)
                    await CompleteRetirementAsync(claim, () => RetireUnresponsiveWorkerCoreAsync(claim.Callback, timedOut: true)).ConfigureAwait(false);
            });
            return _killStarted;
        }
    }

    private async Task DisposeProcessAfterKillAsync(Task killCompletion, Task retirementCompletion)
    {
        try
        {
            await Task.WhenAll(killCompletion, retirementCompletion).ConfigureAwait(false);
            await _process.WaitForLostConnectionRetirementAsync().ConfigureAwait(false);
        }
        finally
        {
            await _startupGate.WaitAsync().ConfigureAwait(false);
            try
            {
                _process.Dispose();
                _shutdown.Dispose();
            }
            finally
            {
                _ = _startupGate.Release();
            }
        }
    }

    private async Task CompleteRunKillTimerAsync()
    {
        CancellationTokenSource? cts;
        Task task;
        lock (_killLock)
        {
            _killEligible = false;
            cts = _killCts;
            _killCts = null;
            _killTimer?.Dispose();
            _killTimer = null;
            task = _killTask;
            // Every concurrent joiner observes the same escalation drain task.
        }

        try
        {
            cts?.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // ignore
        }

        try { await task.ConfigureAwait(false); }
        finally
        {
            lock (_killLock)
                if (ReferenceEquals(_killTask, task)) _killTask = Task.CompletedTask;
            cts?.Dispose();
        }
    }

    private async Task RetireUnresponsiveWorkerCoreAsync(SafetyCallback safety, bool timedOut)
    {
        await safety.Started.ConfigureAwait(false);
        var generation = safety.Generation;
        var stderr = string.Empty;
        var stopped = false;
        try
        {
            var graceExpired = await Task.WhenAny(safety.Completion, Task.Delay(WorkerStopWatchdog.SafetyGrace)).ConfigureAwait(false) != safety.Completion;
            RunRetirementCallback(() =>
            {
                stderr = _process.StderrTail;
                stopped = _process.StopGeneration(generation);
                if (graceExpired)
                {
                    try { _logger.Warning("Station safety callback exceeded its Worker shutdown grace period."); }
                    catch { /* Diagnostics cannot interrupt retirement. */ }
                }
                if (stopped && timedOut)
                {
                    ApplyDeadSnapshot(generation);
                }
            });
        }
        finally
        {
            // Terminate the exact child on time and retain parent bench admission until its adapter finishes.
            await safety.Completion.ConfigureAwait(false);
        }
        if (stopped && timedOut)
            WriteWorkerDossier(generation, _process.ExitCode, stderr, new TimeoutException("OpenTAP worker kill timeout."));
    }

    internal TaskScheduler SafetyScheduler { get; init; } = TaskScheduler.Default;

    private bool IsRetirementCommittedUnderLock(long generation)
        => _safetyCallback is { RetirementCommitted: true } safety && safety.Generation == generation;

    private SafetyCallback? JoinOrStartSafetyCallbackUnderLock(long generation, Task permit,
        bool retainForRun, string failureMessage, out bool dispatch)
    {
        dispatch = false;
        if (_process.Generation != generation) return null;
        if (_safetyCallback is { } current)
        {
            ReleaseSafetyCallbackUnderLock(current);
            if (_safetyCallback is { } retained && retained.Generation == generation)
            {
                retained.RetainForRun |= retainForRun;
                return retained;
            }
        }

        var safety = new SafetyCallback(generation, permit, _safety is NoOpSafetyController, failureMessage)
        {
            RetainForRun = retainForRun
        };
        _safetyCallback = safety;
        dispatch = true;
        return safety;
    }

    private RetirementClaim? JoinOrStartRetirementUnderLock(long generation)
    {
        var retainForRun = _runGate != 0 && _runGeneration == generation;
        var safety = JoinOrStartSafetyCallbackUnderLock(generation, Task.CompletedTask, retainForRun,
            "ISafetyController.SafeIdle failed during Worker stop.", out var dispatch);
        if (safety is null) return null;
        var ownsRetirement = !safety.RetirementCommitted;
        safety.RetirementCommitted = true;
        return new(safety, dispatch, ownsRetirement);
    }

    private void DispatchSafetyCallback(SafetyCallback safety)
    {
        if (safety.NoOp)
        {
            _ = safety.StartedSource.TrySetResult();
            CompleteSafetyCallback(safety);
            return;
        }

        void Invoke(Exception? schedulingError = null)
        {
            try
            {
                safety.Permit.GetAwaiter().GetResult();
                RunRetirementCallback(() => TrySafeIdle(safety));
            }
            finally
            {
                CompleteSafetyCallback(safety);
            }
            if (schedulingError is null) return;
            try { _logger.Warning(schedulingError, "Station safety callback used the thread pool after dedicated scheduling failed."); }
            catch { /* Diagnostics cannot interrupt retirement. */ }
        }

        try
        {
            _ = Task.Factory.StartNew(() => Invoke(), CancellationToken.None,
                TaskCreationOptions.LongRunning, SafetyScheduler);
        }
        catch (Exception error)
        {
            // A refused dedicated thread must not prevent the cooperative Stop
            // or fault the timer before child retirement. Retain the same permit,
            // grace and bench ownership while using the default pool instead.
            _ = RunOnPoolAsync(error);
        }

        async Task RunOnPoolAsync(Exception error)
        {
            await safety.Permit.ConfigureAwait(ConfigureAwaitOptions.ForceYielding);
            Invoke(error);
        }
    }

    private void CompleteSafetyCallback(SafetyCallback safety)
    {
        _ = safety.CompletionSource.TrySetResult();
        lock (_killLock) ReleaseSafetyCallbackUnderLock(safety);
    }

    private void ReleaseSafetyCallbackUnderLock(SafetyCallback safety)
    {
        if (!ReferenceEquals(_safetyCallback, safety) || !safety.Completion.IsCompleted || safety.RetainForRun
            || (safety.RetirementCommitted && !safety.Retirement.IsCompleted))
        {
            return;
        }

        _safetyCallback = null;
    }

    private async Task CompleteRetirementAsync(RetirementClaim claim, Func<Task> retire)
    {
        if (!claim.OwnsRetirement)
        {
            await claim.Callback.Retirement.ConfigureAwait(false);
            return;
        }

        Exception? failure = null;
        try
        {
            await retire().ConfigureAwait(false);
        }
        catch (Exception error)
        {
            failure = error;
        }
        finally
        {
            // Every retirement outcome retains its generation owner until the
            // independent adapter has returned, including process-wait failures.
            await claim.Callback.Completion.ConfigureAwait(false);
            if (failure is null) _ = claim.Callback.RetirementSource.TrySetResult();
            else _ = claim.Callback.RetirementSource.TrySetException(failure);
            lock (_killLock) ReleaseSafetyCallbackUnderLock(claim.Callback);
        }
        await claim.Callback.Retirement.ConfigureAwait(false);
    }

    private void RunRetirementCallback(Action callback)
    {
        var previous = _retirementCallbackOwner;
        _retirementCallbackOwner = this;
        try { callback(); }
        finally { _retirementCallbackOwner = previous; }
    }

    private async Task HandleWorkerDeathAsync(Exception ex, string runId)
    {
        TryInvalidatePhysicalRecovery("Worker communication was lost before matched terminal station feedback.");
        try { await RetireLostConnectionAsync(_runGeneration).ConfigureAwait(false); }
        finally
        {
            WriteWorkerDossier(_runGeneration, _process.ExitCode, _process.StderrTail, ex, runId);
            ApplyDeadSnapshot(_runGeneration); // Run dispatch has released the startup gate before notifications.
        }
    }

    private async Task RetireLostConnectionAsync(long generation)
    {
        RetirementClaim? retirement;
        lock (_killLock)
        {
            retirement = JoinOrStartRetirementUnderLock(generation);
        }
        if (retirement is not { } claim) return;
        if (claim.Dispatch) DispatchSafetyCallback(claim.Callback);
        await CompleteRetirementAsync(claim, () => RetireLostConnectionCoreAsync(claim.Callback)).ConfigureAwait(false);
    }

    private async Task RetireLostConnectionCoreAsync(SafetyCallback safety)
    {
        // Committing connection-loss retirement also commits independent station
        // safety. Ensure the adapter has entered before observing or stopping the child.
        await safety.Started.ConfigureAwait(false);
        var generation = safety.Generation;
        TryInvalidatePhysicalRecovery("Worker generation was lost and requires fresh independent recovery feedback.");
        // Channel loss is not proof of child exit. After safety dispatch this budget
        // begins while RequestCore still owns its local drain and remains tied to this child.
        var exited = await _process.WaitForExitGenerationAsync(generation, _killTimeout).ConfigureAwait(false);
        if (!exited)
        {
            await RetireUnresponsiveWorkerCoreAsync(safety, timedOut: false).ConfigureAwait(false);
        }
        else
        {
            try { _ = _process.StopGeneration(generation); }
            finally { await safety.Completion.ConfigureAwait(false); }
        }
        // Init can be awaiting this drain while it owns the startup gate. Its
        // caller publishes state after gate release; retirement must not notify.
    }

    private void TrySafeIdle(SafetyCallback safety)
    {
        SafetyObservation? observation = null;
        var current = false;
        lock (_killLock)
        {
            current = safety.Generation == _process.Generation;
            if (current && safety.Generation > 0)
            {
                if (_safetyObservation?.Generation != safety.Generation) _safetyObservation = new(safety.Generation);
                observation = _safetyObservation;
                // Concurrent requests already share the generation's callback. A completed
                // earlier stop is not the entry signal for a new retirement.
                if (observation.Status != SafetyAttemptStatus.Failed) observation.Status = SafetyAttemptStatus.Unverified;
            }
        }
        // Publish callback entry only after the exact-generation check, then call
        // the adapter immediately without another lock, await or identity lookup.
        _ = safety.StartedSource.TrySetResult();
        if (!current) return;
        try
        {
            _safety.SafeIdle();
        }
        catch (Exception ex)
        {
            lock (_killLock)
            {
                if (observation is { } failedObservation) failedObservation.Status = SafetyAttemptStatus.Failed;
            }
            try { _logger.Warning(ex, "{FailureMessage}", safety.FailureMessage); } catch { /* Diagnostics cannot bypass process retirement. */ }
        }
    }

    private void TryInvalidatePhysicalRecovery(string reason)
    {
        if (_safety is not IPhysicalRunInterlock interlock) return;
        PhysicalState.Fail();
        try { interlock.InvalidateRecovery(reason); }
        catch (Exception error)
        {
            Volatile.Write(ref PhysicalState.Unavailable, 2);
            try { _logger.Warning(error, "Station interlock recovery invalidation failed; physical reuse remains locally latched."); }
            catch { /* Diagnostics cannot clear the local physical-unavailable latch. */ }
        }
    }

    private void ApplyDeadSnapshot(long generation)
    {
        lock (_interactionSync)
        {
            if (_loadedProgramArtifactGeneration == generation)
            {
                LoadedProgramArtifactIdentity = null;
                _loadedProgramArtifactGeneration = 0;
            }
        }
        IsExecuting = false;
        Raise(nameof(IsExecuting));
        Raise(nameof(LoadedProgramArtifactIdentity));
        Raise(nameof(LoadedPlanSha256));
        Raise(nameof(LoadedProgramSidecarSha256));
        ClearInteractionState();
    }

    private void ClearInteractionState()
    {
        lock (_interactionSync)
        {
            IsAwaitingOperator = false;
            OperatorPromptMessage = null;
            _pendingInteraction = null;
            _closedInteractions.Clear();
            _interactionVersion++;
        }

        RaiseInteractionState();
    }

    private void RaiseInteractionState()
    {
        Raise(nameof(IsAwaitingOperator));
        Raise(nameof(OperatorPromptMessage));
        Raise(nameof(PendingInteraction));
    }

    private void WriteWorkerDossier(long generation, int? exitCode, string stderr, Exception? exception, string? runId = null)
    {
        if (_crashWriter is null || !_settings.CrashEnabled)
        {
            return;
        }

        try
        {
            SafetyAttemptStatus attempt;
            lock (_killLock) attempt = _safetyObservation?.Generation == generation ? _safetyObservation.Status : SafetyAttemptStatus.NotAttempted;
            var report = CrashDossierWriter.BuildReport(
                exception,
                isFatal: false,
                source: "opentap-worker",
                attempt == SafetyAttemptStatus.NotAttempted ? SafeStopOutcome.NotAttempted : SafeStopOutcome.Failed,
                _buildInfo,
                activeRunId: runId,
                activePlanId: LoadedPlanPath,
                redact: _settings.RedactIdentifiersInDiagnostics);
            report.SafetyAttempt = attempt;
            report.WorkerExitCode = exitCode;
            report.WorkerStdErrTail = string.IsNullOrWhiteSpace(stderr) ? null : stderr;
            _ = _crashWriter.TryWrite(new CrashCaptureContext
            {
                Report = report,
                LogTail = CrashDossierWriter.CaptureLogTail() + Environment.NewLine + stderr,
            });
        }
        catch (Exception ex)
        {
            _logger.Warning(ex, "Failed to write OpenTAP worker crash dossier.");
        }
    }

    private OpenTapRunSummary CancelledSummary(string runId, string planName, DateTimeOffset startedAt,
        string reason = "OpenTAP worker was terminated.")
        => new()
        {
            RunId = runId,
            PlanName = planName,
            Result = RunResult.Cancelled,
            ErrorMessage = reason,
            StartedAt = startedAt,
            CompletedAt = _clock.UtcNow,
            Verdict = "Aborted",
        };

    internal static void ThrowIfFailed(WorkerEnvelope envelope, WorkerStartupConfiguration? startup = null)
    {
        if (!envelope.Ok)
        {
            var failure = new InvalidOperationException(envelope.Error ?? "OpenTAP worker request failed.");
            if (envelope.Method is WorkerProtocol.Run or WorkerProtocol.RunSelection or WorkerProtocol.QueryStationIdentity && envelope.Payload is not null
                && WorkerProtocol.ReadPayload(envelope, WorkerJsonContext.Default.WorkerRunResult) is { } result)
            {
                startup?.RequireSimulationEvidence(result.Summary.Simulation);
                throw new OpenTapWorkerRunException(result.Summary, failure);
            }

            throw failure;
        }
    }

    private void Raise([CallerMemberName] string? name = null)
    {
        foreach (PropertyChangedEventHandler observer in (PropertyChanged?.GetInvocationList() ?? []).Cast<PropertyChangedEventHandler>())
        {
            try { observer(this, new PropertyChangedEventArgs(name)); }
            catch (Exception error) { _logger.Warning(error, "Worker state observer failed for {Property}.", name); }
        }
    }
}
