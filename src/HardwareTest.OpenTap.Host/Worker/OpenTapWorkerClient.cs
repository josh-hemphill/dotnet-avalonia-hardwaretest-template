using System.ComponentModel;
using System.Runtime.CompilerServices;
using HardwareTest.Core.Crash;
using HardwareTest.Core.Diagnostics;
using HardwareTest.Core.Engine;
using HardwareTest.Core.Hardware;
using HardwareTest.Core.Runs;
using HardwareTest.Core.Settings;
using HardwareTest.Core.Time;
using HardwareTest.OpenTap.Plugins.Basic;
using Serilog;
using ILogger = Serilog.ILogger;

namespace HardwareTest.OpenTap.Host.Worker;

/// UI-process <see cref="IOpenTapSession"/> façade over the killable OpenTAP worker.
public sealed class OpenTapWorkerClient : IOpenTapSession, INotifyPropertyChanged, IDisposable
{
    private readonly AppSettings _settings;
    private readonly ILogger _logger;
    private readonly ISafetyController _safety;
    private readonly IBenchOperationCoordinator? _bench;
    private readonly CrashDossierWriter? _crashWriter;
    private readonly BuildInfo? _buildInfo;
    private readonly IClock _clock;
    private readonly TimeSpan _killTimeout;
    private readonly OpenTapWorkerProcess _process;
    private readonly object _killLock = new();
    private List<OpenTapStepNode> _stepTree = [];
    private List<OpenTapInstrumentSlot> _slots = [];
    private int _runGate;
    private readonly object _interactionSync = new();
    private int _interactionVersion;
    private OperatorInteractionRequest? _pendingInteraction;
    private CancellationTokenSource? _killCts;
    private Task _killTask = Task.CompletedTask;
    private bool _killEligible;
    private int _killCallbackThreadId;
    private bool _workerUseMockVisa;
    private int _disposed;
    private readonly SemaphoreSlim _startupGate = new(1, 1);
    private readonly SemaphoreSlim _runControlGate = new(1, 1);
    private long _runVersion;
    private TaskCompletionSource? _pausedBeforeRun;
    private readonly CancellationTokenSource _shutdown = new();
    private readonly CancellationToken _shutdownToken;
    private CancellationTokenSource? _runStartup;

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
        TimeSpan? initializationTimeout = null)
    {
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
        _process = new OpenTapWorkerProcess(_logger, executablePath, initializationTimeout);
    }

    public string? LoadedPlanPath { get; private set; }
    public string? LoadedPlanName { get; private set; }
    public IReadOnlyList<OpenTapStepNode> StepTree => _stepTree;
    public IReadOnlyList<OpenTapInstrumentSlot> InstrumentSlots => _slots;
    public bool IsExecuting { get; private set; }
    public bool IsAwaitingOperator { get; private set; }
    public string? OperatorPromptMessage { get; private set; }
    public OperatorInteractionRequest? PendingInteraction => Volatile.Read(ref _pendingInteraction);

    internal int InteractionVersion => Volatile.Read(ref _interactionVersion);

    public event PropertyChangedEventHandler? PropertyChanged;

    public Task LoadPlanAsync(string tapPlanPath, CancellationToken cancellationToken = default)
        => MutateAsync(
            WorkerProtocol.LoadPlan,
            new WorkerPathRequest { Path = tapPlanPath },
            WorkerJsonContext.Default.WorkerPathRequest,
            cancellationToken);

    public Task LoadSampleProgramAsync(CancellationToken cancellationToken = default)
        => MutateAsync(WorkerProtocol.LoadSample, cancellationToken);

    public Task LoadBoardDemoProgramAsync(CancellationToken cancellationToken = default)
        => MutateAsync(WorkerProtocol.LoadBoardDemo, cancellationToken);

    public Task LoadSweepDemoProgramAsync(CancellationToken cancellationToken = default)
        => MutateAsync(WorkerProtocol.LoadSweepDemo, cancellationToken);

    public Task LoadTimingDemoProgramAsync(CancellationToken cancellationToken = default)
        => MutateAsync(WorkerProtocol.LoadTimingDemo, cancellationToken);

    public Task LoadEnvelopeSweepDemoProgramAsync(CancellationToken cancellationToken = default)
        => MutateAsync(WorkerProtocol.LoadEnvelopeSweepDemo, cancellationToken);

    public Task LoadStationHealthDemoProgramAsync(CancellationToken cancellationToken = default)
        => MutateAsync(WorkerProtocol.LoadStationHealthDemo, cancellationToken);

    /// Test-only fixture load (not on <see cref="IOpenTapSession"/>).
    public Task LoadPlanShapeAsync(string fixtureFileName, CancellationToken cancellationToken = default)
        => MutateAsync(
            WorkerProtocol.LoadPlanShape,
            new WorkerFixtureRequest { FixtureFileName = fixtureFileName },
            WorkerJsonContext.Default.WorkerFixtureRequest,
            cancellationToken);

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
    {
        var id = string.IsNullOrWhiteSpace(runId) ? Guid.NewGuid().ToString("N") : runId;
        return RunCoreAsync(
            WorkerProtocol.Run,
            new WorkerRunRequest { RunId = id },
            WorkerJsonContext.Default.WorkerRunRequest,
            progress,
            cancellationToken,
            id);
    }

    public Task<OpenTapRunSummary> RunSelectionAsync(
        string stepPath,
        IProgress<OpenTapProgress>? progress = null,
        CancellationToken cancellationToken = default,
        string? runId = null,
        bool includeCleanup = true)
    {
        var id = string.IsNullOrWhiteSpace(runId) ? Guid.NewGuid().ToString("N") : runId;
        return RunCoreAsync(
            WorkerProtocol.RunSelection,
            new WorkerRunSelectionRequest
            {
                StepPath = stepPath,
                IncludeCleanup = includeCleanup,
                RunId = id,
            },
            WorkerJsonContext.Default.WorkerRunSelectionRequest,
            progress,
            cancellationToken,
            id);
    }

    public void Pause()
    {
        lock (_killLock)
        {
            if (!_killEligible)
            {
                _pausedBeforeRun ??= new(TaskCreationOptions.RunContinuationsAsynchronously);
                return;
            }
        }
        _ = SendRunControlAsync(WorkerProtocol.Pause);
    }

    public void Resume(OperatorInteractionResponse? response = null)
    {
        if (response is null && PendingInteraction is { } current)
            response = OperatorInteractionResponse.Continue(current.Id);
        ClearPreadmissionPause();
        _ = SendRunControlAsync(WorkerProtocol.Resume, new WorkerResumeRequest
        {
            Response = response,
            TransportOnly = response is null,
        });
    }

    public Task<bool> SubmitOperatorResponseAsync(OperatorInteractionResponse response)
    {
        ClearPreadmissionPause();
        return SendRunControlAsync(WorkerProtocol.Resume, new WorkerResumeRequest { Response = response });
    }

    public void ResumeTransport()
    {
        ClearPreadmissionPause();
        _ = SendRunControlAsync(WorkerProtocol.Resume, new WorkerResumeRequest { TransportOnly = true });
    }

    private void ClearPreadmissionPause()
    {
        lock (_killLock)
        {
            _ = _pausedBeforeRun?.TrySetResult();
            _pausedBeforeRun = null;
        }
    }

    private async Task<bool> SendRunControlAsync(string method, WorkerResumeRequest? resume = null)
    {
        var version = Volatile.Read(ref _runVersion);
        try
        {
            await _runControlGate.WaitAsync(_shutdownToken).ConfigureAwait(false);
            try
            {
                if (!IsExecuting || Volatile.Read(ref _runVersion) != version) return false;
                var interactionVersion = InteractionVersion;
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(_shutdownToken);
                timeout.CancelAfter(TimeSpan.FromSeconds(5));
                var request = resume is null
                    ? _process.Request(method, timeout.Token)
                    : _process.Request(method, resume, WorkerJsonContext.Default.WorkerResumeRequest, timeout.Token);
                var envelope = await request.WaitAsync(timeout.Token).ConfigureAwait(false);
                if (IsExecuting && Volatile.Read(ref _runVersion) == version)
                {
                    ThrowIfFailed(envelope);
                    ApplySnapshotEnvelope(envelope, interactionVersion);
                    return resume?.Response is not { } response || PendingInteraction?.Id != response.RequestId;
                }
                return false;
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

    public void Abort(bool safetyStop = false)
    {
        if (safetyStop)
        {
            TrySafeIdle("ISafetyController.SafeIdle failed during safety abort.");
        }

        lock (_killLock)
        {
            ClearPreadmissionPause();
            if (_runStartup is { } startup)
            {
                startup.Cancel();
                return;
            }
        }

        try
        {
            if (_process.IsAlive)
            {
                _ = _process.Request(
                    WorkerProtocol.Abort,
                    new WorkerAbortRequest { SafetyStop = safetyStop },
                    WorkerJsonContext.Default.WorkerAbortRequest,
                    CancellationToken.None);
            }
        }
        catch (Exception ex)
        {
            _logger.Warning(ex, "OpenTAP worker cooperative abort failed.");
        }

        ArmKillTimer();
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
        var envelope = await RequestControlAsync(WorkerProtocol.EnumerateParameters, token => _process.Request(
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
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        _shutdown.Cancel();
        lock (_killLock) _runStartup?.Cancel();
        var killCompletion = CompleteRunKillTimerAsync();
        if (Volatile.Read(ref _killCallbackThreadId) == Environment.CurrentManagedThreadId)
        {
            _ = DisposeProcessAfterKillAsync(killCompletion);
            return;
        }

        DisposeProcessAfterKillAsync(killCompletion).GetAwaiter().GetResult();
    }

    private async Task MutateAsync(string method, CancellationToken cancellationToken)
    {
        await EnsureStartedAsync(cancellationToken).ConfigureAwait(false);
        var interactionVersion = InteractionVersion;
        var envelope = await _process.Request(method, cancellationToken).ConfigureAwait(false);
        ThrowIfFailed(envelope);
        ApplySnapshotEnvelope(envelope, interactionVersion);
    }

    private async Task MutateAsync<T>(
        string method,
        T payload,
        System.Text.Json.Serialization.Metadata.JsonTypeInfo<T> typeInfo,
        CancellationToken cancellationToken)
    {
        await EnsureStartedAsync(cancellationToken).ConfigureAwait(false);
        var interactionVersion = InteractionVersion;
        var envelope = await _process.Request(method, payload, typeInfo, cancellationToken).ConfigureAwait(false);
        ThrowIfFailed(envelope);
        ApplySnapshotEnvelope(envelope, interactionVersion);
    }

    private async Task<OpenTapRunSummary> RunCoreAsync<T>(
        string method,
        T payload,
        System.Text.Json.Serialization.Metadata.JsonTypeInfo<T> typeInfo,
        IProgress<OpenTapProgress>? progress,
        CancellationToken cancellationToken,
        string runId)
    {
        if (Interlocked.CompareExchange(ref _runGate, 1, 0) != 0)
        {
            throw new InvalidOperationException("A run is already in progress.");
        }
        try
        {
            return await RunAdmittedAsync(method, payload, typeInfo, progress, cancellationToken, runId).ConfigureAwait(false);
        }
        finally
        {
            _ = Interlocked.Exchange(ref _runGate, 0);
        }
    }

    private async Task<OpenTapRunSummary> RunAdmittedAsync<T>(
        string method,
        T payload,
        System.Text.Json.Serialization.Metadata.JsonTypeInfo<T> typeInfo,
        IProgress<OpenTapProgress>? progress,
        CancellationToken cancellationToken,
        string runId)
    {
        IDisposable? benchLease = null;
        if (_bench is not null && !_bench.TryEnter(BenchOperation.Run, out benchLease, out var busy))
        {
            throw new InvalidOperationException(busy);
        }

        using var admittedBench = benchLease;
        var startedAt = _clock.UtcNow;
        var planName = LoadedPlanName ?? Path.GetFileNameWithoutExtension(LoadedPlanPath) ?? string.Empty;
        try
        {
            Task<WorkerEnvelope> requestTask;
            using (var startup = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
            {
                lock (_killLock) _runStartup = startup;
                try
                {
                    await EnsureStartedAsync(startup.Token).ConfigureAwait(false);
                    while (true)
                    {
                        Task? paused;
                        lock (_killLock)
                        {
                            startup.Token.ThrowIfCancellationRequested();
                            paused = _pausedBeforeRun?.Task;
                            if (paused is null && IsExecuting)
                            {
                                // Queue Run under the same lock that owns pre-dispatch Abort.
                                requestTask = _process.Request(method, payload, typeInfo, CancellationToken.None,
                                    onEvent: ev => HandleRunEvent(ev, progress));
                                _killEligible = true;
                                _runStartup = null;
                                break;
                            }
                            if (paused is null)
                            {
                                _ = Interlocked.Increment(ref _runVersion);
                                IsExecuting = true;
                            }
                        }
                        if (paused is null) Raise(nameof(IsExecuting));
                        else await paused.WaitAsync(startup.Token).ConfigureAwait(false);
                    }
                }
                catch (OperationCanceledException) when (startup.IsCancellationRequested)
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
                if (cancellationToken.IsCancellationRequested)
                {
                    Abort(safetyStop: false);
                }

                var envelope = await requestTask.ConfigureAwait(false);
                ThrowIfFailed(envelope);
                var result = WorkerProtocol.ReadPayload(envelope, WorkerJsonContext.Default.WorkerRunResult)
                             ?? throw new InvalidOperationException("Worker run response was empty.");
                if (result.Snapshot is not null)
                {
                    ApplySnapshot(result.Snapshot);
                }

                return result.Summary;
            }
        }
        catch (Exception ex) when (!_process.IsAlive || ex is OpenTapWorkerProcessException)
        {
            HandleWorkerDeath(ex, runId);
            return CancelledSummary(runId, planName, startedAt);
        }
        finally
        {
            await CompleteRunKillTimerAsync().ConfigureAwait(false);
            if (IsExecuting)
            {
                IsExecuting = false;
                Raise(nameof(IsExecuting));
            }
            ClearInteractionState();
        }
    }

    private void HandleRunEvent(WorkerEnvelope envelope, IProgress<OpenTapProgress>? progress)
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

        ApplyFromProgress(reported);
        progress?.Report(reported);
    }

    internal void ApplyFromProgress(OpenTapProgress progress)
    {
        lock (_interactionSync)
        {
            // Listener telemetry cannot acknowledge a pending prompt. Resume and terminal
            // progress own that transition.
            if (!progress.AwaitingOperator && !progress.IsCompleted && _pendingInteraction is not null)
                return;

            if (progress.IsInteractionUpdate)
            {
                if (progress.InteractionRequest is { } update && _pendingInteraction is { } pending
                    && update.Id == pending.Id && update.ReadoutSequence > pending.ReadoutSequence)
                {
                    _pendingInteraction = update;
                }
                return;
            }

            IsAwaitingOperator = progress.AwaitingOperator;
            OperatorPromptMessage = progress.OperatorPromptMessage;
            if (progress.InteractionRequest is not null)
                _pendingInteraction = progress.InteractionRequest;
            else if (!progress.AwaitingOperator)
                _pendingInteraction = null;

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
        var envelope = await RequestControlAsync(method, token => _process.Request(method, payload, typeInfo, token), cancellationToken)
            .ConfigureAwait(false);
        if (!envelope.Ok)
        {
            _logger.Warning("OpenTAP worker {Method} failed: {Message}", method, envelope.Error);
            return null;
        }

        var result = WorkerProtocol.ReadPayload(envelope, WorkerJsonContext.Default.WorkerBoolResult);
        if (result?.Snapshot is not null) ApplySnapshot(result.Snapshot, interactionVersion);
        return result;
    }

    private async Task<WorkerEnvelope> RequestControlAsync(string method, Func<CancellationToken, Task<WorkerEnvelope>> request,
        CancellationToken cancellationToken)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _shutdownToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(5));
        try
        {
            await EnsureStartedAsync(deadline.Token).ConfigureAwait(false);
            return await request(deadline.Token).WaitAsync(deadline.Token).ConfigureAwait(false);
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
            var envelope = RequestControlAsync(method, token => _process.Request(method, token), CancellationToken.None)
                .GetAwaiter().GetResult();
            ThrowIfFailed(envelope);
            var result = WorkerProtocol.ReadPayload(envelope, typeInfo);
            return result is null ? [] : select(result) ?? [];
        }
        catch (Exception ex)
        {
            _logger.Warning(ex, "OpenTAP worker {Method} failed.", method);
            return [];
        }
    }

    private async Task EnsureStartedAsync(CancellationToken cancellationToken)
    {
        using var startup = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _shutdownToken);
        await _startupGate.WaitAsync(startup.Token).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            var useMockVisa = _settings.UseMockVisa;
            if (_process.IsAlive && (_workerUseMockVisa == useMockVisa || IsExecuting)) return;

            await _process.StartAsync(_settings, startup.Token).ConfigureAwait(false);
            _workerUseMockVisa = useMockVisa;
        }
        finally
        {
            _ = _startupGate.Release();
        }
    }

    private void ApplySnapshotEnvelope(WorkerEnvelope envelope, int interactionVersion)
    {
        var snapshot = WorkerProtocol.ReadPayload(envelope, WorkerJsonContext.Default.WorkerSnapshot);
        if (snapshot is not null)
        {
            ApplySnapshot(snapshot, interactionVersion);
        }
    }

    internal void ApplySnapshot(WorkerSnapshot snapshot, int? interactionVersion = null)
    {
        lock (_interactionSync)
        {
            // A new prompt can arrive on the run stream before the old Resume reply.
            if (interactionVersion is not null && interactionVersion != _interactionVersion)
                return;

            LoadedPlanPath = snapshot.LoadedPlanPath;
            LoadedPlanName = snapshot.LoadedPlanName;
            _stepTree = snapshot.StepTree;
            _slots = snapshot.InstrumentSlots;
            // Execution belongs to the admitted request. A control reply can describe
            // the Worker immediately before it begins that request.
            IsAwaitingOperator = snapshot.IsAwaitingOperator;
            OperatorPromptMessage = snapshot.OperatorPromptMessage;
            if (_pendingInteraction?.Id != snapshot.PendingInteraction?.Id)
                _interactionVersion++;
            _pendingInteraction = snapshot.PendingInteraction;
        }

        Raise(nameof(LoadedPlanPath));
        Raise(nameof(LoadedPlanName));
        Raise(nameof(StepTree));
        Raise(nameof(InstrumentSlots));
        RaiseInteractionState();
    }

    private void ArmKillTimer()
    {
        lock (_killLock)
        {
            if (!_killEligible || _killCts is not null)
            {
                return;
            }

            var cts = new CancellationTokenSource();
            _killCts = cts;
            _killTask = Task.Run(async () =>
            {
                try
                {
                    await Task.Delay(_killTimeout, cts.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    return;
                }

                lock (_killLock)
                {
                    if (!ReferenceEquals(_killCts, cts))
                    {
                        return;
                    }
                }

                Volatile.Write(ref _killCallbackThreadId, Environment.CurrentManagedThreadId);
                try
                {
                    KillWorkerAfterTimeout();
                }
                finally
                {
                    Volatile.Write(ref _killCallbackThreadId, 0);
                }
            });
        }
    }

    private async Task DisposeProcessAfterKillAsync(Task killCompletion)
    {
        try
        {
            await killCompletion.ConfigureAwait(false);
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
            task = _killTask;
            _killTask = Task.CompletedTask;
        }

        try
        {
            cts?.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // ignore
        }

        await task.ConfigureAwait(false);
        cts?.Dispose();
    }

    private void KillWorkerAfterTimeout()
    {
        TrySafeIdle("ISafetyController.SafeIdle failed before worker kill.");

        var stderr = _process.StderrTail;
        _process.KillTree();
        var exit = _process.ExitCode;
        _process.Stop(writeDossier: false);
        ApplyDeadSnapshot();
        WriteWorkerDossier(exit, stderr, new TimeoutException("OpenTAP worker kill timeout."));
    }

    private void HandleWorkerDeath(Exception ex, string runId)
    {
        TrySafeIdle("ISafetyController.SafeIdle failed after worker death.");

        WriteWorkerDossier(_process.ExitCode, _process.StderrTail, ex, runId);
        _process.Stop(writeDossier: false);
        ApplyDeadSnapshot();
    }

    private void TrySafeIdle(string failureMessage)
    {
        try
        {
            _safety.SafeIdle();
        }
        catch (Exception ex)
        {
            _logger.Warning(ex, "{FailureMessage}", failureMessage);
        }
    }

    private void ApplyDeadSnapshot()
    {
        IsExecuting = false;
        Raise(nameof(IsExecuting));
        ClearInteractionState();
    }

    private void ClearInteractionState()
    {
        lock (_interactionSync)
        {
            IsAwaitingOperator = false;
            OperatorPromptMessage = null;
            _pendingInteraction = null;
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

    private void WriteWorkerDossier(int? exitCode, string stderr, Exception? exception, string? runId = null)
    {
        if (_crashWriter is null || !_settings.CrashEnabled)
        {
            return;
        }

        try
        {
            var report = CrashDossierWriter.BuildReport(
                exception,
                isFatal: false,
                source: "opentap-worker",
                SafeStopOutcome.Confirmed,
                _buildInfo,
                activeRunId: runId,
                activePlanId: LoadedPlanPath,
                redact: _settings.RedactIdentifiersInDiagnostics);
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

    private static void ThrowIfFailed(WorkerEnvelope envelope)
    {
        if (!envelope.Ok)
        {
            throw new InvalidOperationException(envelope.Error ?? "OpenTAP worker request failed.");
        }
    }

    private void Raise([CallerMemberName] string? name = null)
        => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}
