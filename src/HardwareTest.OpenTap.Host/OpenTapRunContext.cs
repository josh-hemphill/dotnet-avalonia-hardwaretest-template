using System.Collections.Frozen;
using System.Text.Json;
using HardwareTest.Core.Hardware;
using HardwareTest.Core.IO;
using HardwareTest.Core.Runs;
using HardwareTest.Core.Settings;
using HardwareTest.Core.Spectra;
using HardwareTest.Core.Storage;
using HardwareTest.Core.Time;
using HardwareTest.OpenTap.Plugins.Basic;
using OpenTap;
using Serilog;
using ILogger = Serilog.ILogger;
using RegisteredDevices = HardwareTest.OpenTap.Plugins.Instruments.RegisteredDevices;

namespace HardwareTest.OpenTap.Host;

/// One execute: CTS, pause/interaction, samples, step results, and <see cref="IStepRuntime"/>.
/// Production <see cref="OpenTapSession"/> still single-flights; unit tests may construct two contexts.
public sealed partial class OpenTapRunContext : IPhysicalInterventionRuntime, IOperatorReferenceAcceptanceRuntime, IExecutionResourceBudget, IDisposable
{
    private readonly List<StoredSample> _samples = [];
    private readonly List<StoredEvent> _events = [];
    private readonly List<CommissioningEvidence> _commissioning = [];
    private readonly List<CommissioningUse> _commissioningUses = [];
    private readonly List<StepResultRecord> _steps = [];
    private readonly Dictionary<string, DateTimeOffset> _stepStarted = new(StringComparer.OrdinalIgnoreCase);
    private readonly AppSettings _settings;
    private readonly ILogger _logger;
    private readonly bool _cancelExecuteWithToken;
    private readonly IClock _clock;
    private readonly ExecutionResourceLimits _resourceLimits;
    private readonly object _safetyCleanupCreditSync = new();
    private IProgress<OpenTapProgress>? _progress;
    private readonly object _announceSync = new();
    private string? _announcedId;
    private readonly bool _ownsControl;
    internal WorkerShutdown? Shutdown { get; set; }
    internal RestorationAttempt? RestorationOwner { get; init; }
    private RestorationAttempt? _restoration;
    private volatile TapThread? _interventionEngine;
    private long _hardwareOperations;
    private long _safetyCleanupOperations;
    private int _safetyCleanupCredit;
    private int _safetyCleanupCreditThreadId;
    private string? _resourceLimitMessage;
    private DateTimeOffset _runStartedAt;
    private string? _activeRunId;
    internal Action? InstallExecutionTransport { get; init; }

    public OpenTapRunContext(
        AppSettings settings,
        ILogger logger,
        bool cancelExecuteWithToken = false,
        IClock? clock = null,
        bool referenceAcceptancePrepared = false,
        bool referenceAcquisition = false)
        : this(settings, logger, cancelExecuteWithToken, clock, referenceAcceptancePrepared, referenceAcquisition, null) { }

    internal OpenTapRunContext(AppSettings settings, ILogger logger, bool cancelExecuteWithToken, IClock? clock,
        bool referenceAcceptancePrepared, bool referenceAcquisition, OpenTapRunControlState? admittedControl,
        ExecutionResourceLimits? resourceLimits = null)
    {
        _ownsControl = admittedControl is null;
        Control = admittedControl ?? new OpenTapRunControlState();
        _settings = settings;
        _logger = logger;
        _cancelExecuteWithToken = cancelExecuteWithToken;
        _clock = clock ?? SystemClock.Instance;
        _resourceLimits = resourceLimits ?? ExecutionResourceLimits.Default;
        _resourceLimits.Validate();
        IsOperatorReferenceAcceptancePrepared = referenceAcceptancePrepared;
        IsReferenceAcquisition = referenceAcceptancePrepared && referenceAcquisition;
        Control.OperatorStateChanged += ForwardOperatorState;
    }

    public IReadOnlyDictionary<string, JsonElement> SessionFields { get; private set; } = FrozenDictionary<string, JsonElement>.Empty;

    public OpenTapRunControlState Control { get; }
    public bool IsOperatorReferenceAcceptancePrepared { get; }
    public bool IsReferenceAcquisition { get; }

    public IReadOnlyList<StoredSample> Samples => _samples;

    public IReadOnlyList<StoredEvent> Events => _events;

    public IReadOnlyList<StepResultRecord> Steps => _steps;

    internal long ReservedHardwareOperations => Volatile.Read(ref _hardwareOperations);
    internal long ReservedSafetyCleanupOperations => Volatile.Read(ref _safetyCleanupOperations);
    internal string? ResourceLimitMessage => Volatile.Read(ref _resourceLimitMessage);

    public bool IsAwaitingOperator => Control.IsAwaitingOperator;

    public string? OperatorPromptMessage => Control.OperatorPromptMessage;

    public OperatorInteractionRequest? PendingInteraction => Control.PendingInteraction;

    public event Action? OperatorStateChanged;

    public void BeginRun(CancellationToken cancellationToken)
    {
        _runStartedAt = _clock.UtcNow;
        Control.BeginRun(cancellationToken);
    }

    public void Pause() => Control.Pause();

    public void Resume(OperatorInteractionResponse? response = null, bool transportOnly = false) => Control.Resume(response, transportOnly);

    public void Abort() => Control.Abort();

    public void WaitIfPaused() => Control.WaitIfPaused();

    public IDisposable HoldOtherSteps() => Control.HoldOtherSteps();

    void IExecutionResourceBudget.ReserveHardwareOperations(int count)
        => ReserveHardwareOperations(count);

    void IExecutionResourceBudget.ReserveSafetyCleanupOperations(int count)
        => ReserveSafetyCleanupOperations(count);

    internal void ReserveHardwareOperations(int count)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(count);
        Control.Token.ThrowIfCancellationRequested();
        if (!ContinueOrdinaryWork())
        {
            throw ResourceLimitException();
        }

        while (true)
        {
            var current = Volatile.Read(ref _hardwareOperations);
            if (count > _resourceLimits.MaximumHardwareOperations - current)
            {
                StopForResourceLimit("Run exceeded the hardware-operation budget.");
                throw ResourceLimitException();
            }

            if (Interlocked.CompareExchange(ref _hardwareOperations, current + count, current) == current)
            {
                Control.Token.ThrowIfCancellationRequested();
                return;
            }
        }
    }

    internal void ReserveSafetyCleanupOperations(int count)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(count);
        count = ConsumeSafetyCleanupCredit(count);
        if (count < 0)
        {
            StopForResourceLimit("Independent safety cleanup exceeded its declared operation bound.");
            throw ResourceLimitException();
        }

        if (count == 0)
        {
            return;
        }

        while (true)
        {
            var current = Volatile.Read(ref _safetyCleanupOperations);
            if (count > _resourceLimits.MaximumSafetyCleanupOperations - current)
            {
                StopForResourceLimit("Run exceeded the safety-cleanup-operation budget.");
                throw ResourceLimitException();
            }

            if (Interlocked.CompareExchange(ref _safetyCleanupOperations, current + count, current) == current)
            {
                return;
            }
        }
    }

    private int ConsumeSafetyCleanupCredit(int count)
    {
        lock (_safetyCleanupCreditSync)
        {
            if (_safetyCleanupCreditThreadId != Environment.CurrentManagedThreadId)
            {
                return count;
            }

            if (count > _safetyCleanupCredit)
            {
                return -1;
            }

            _safetyCleanupCredit -= count;
            return 0;
        }
    }

    public OperatorInteractionResponse RequestInteraction(OperatorInteractionRequest request)
        => RequestPrompt(request, null, live: false);

    public OperatorInteractionResponse RequestInteraction(OperatorInteractionRequest request, Func<CancellationToken, double?> read)
        => RequestPrompt(request, read, live: true);

    private OperatorInteractionResponse RequestPrompt(OperatorInteractionRequest request, Func<CancellationToken, double?>? read, bool live)
    {
        var granted = false;
        try
        {
            request.Readout?.Validate();
            request = request with { ReadoutSequence = 0 }; // Only a live reading counts up.
            if (live)
            {
                ArgumentNullException.ThrowIfNull(read);
                if (request.Readout is null) throw new ArgumentException("A live prompt needs a readout label and unit.", nameof(request));
                request = request with { Readout = request.Readout with { Value = null } };
            }
            else if (request.Readout is { RequireInRange: true })
            {
                throw new ArgumentException("RequireInRange needs a live measurement callback.", nameof(request));
            }

            if (request.Wait is { } wait)
            {
                BasicExecutionLimits.ValidateWait(wait.Seconds, nameof(request));
                if (live || request.Restoration is not null || request.Fields.Count > 0 || request.Severity != OperatorPromptSeverity.Normal)
                    throw new ArgumentException("A timed wait cannot collect input or a live reading, or carry a Safety duty.", nameof(request));
            }

            var response = PresentPrompt(request, read);
            granted = !response.Cancelled;
            return response;
        }
        finally
        {
            if (!granted && request.Restoration is not null)
            {
                // Break conditions are user configurable and local to the current group.
                // End forward execution across the isolated plan, even on a lost receipt.
                try
                {
                    Control.Abort();
                }
                finally
                {
                    // A state observer may throw, or a competing cancellation may still
                    // be running callbacks ahead of the engine registration. Stop this
                    // plan directly before returning to OpenTAP in either host mode.
                    _interventionEngine?.Abort();
                }
            }
        }
    }

    private OperatorInteractionResponse PresentPrompt(OperatorInteractionRequest request, Func<CancellationToken, double?>? read)
    {
        Control.WaitBeforePrompt(request);
        RestorationNotice? notice = null;
        if (request.Restoration is { } duty)
        {
            if (_restoration is null || _activeRunId is null || request.ProducerStepId is not { } step
                || string.IsNullOrWhiteSpace(request.Message) || request.Severity != OperatorPromptSeverity.Safety)
            {
                throw new InvalidOperationException("Physical restoration requires a station directory and an identified Safety step.");
            }

            Control.Token.ThrowIfCancellationRequested();
            // This synchronous host receipt precedes both the Worker snapshot and progress paths.
            notice = _restoration.Register(_activeRunId, step, duty.ActionId, request.Id, duty.Instructions, _clock.UtcNow);
            Control.Token.ThrowIfCancellationRequested();
        }
        Control.BeginPendingInteraction(request);
        Announce(opened: request);
        if (request.Wait is { } wait) return PresentWait(request, wait);
        var update = request;
        var response = Control.WaitForInteractionResponse(request.Id, read is null ? null : () =>
        {
            if (Control.Token.IsCancellationRequested) return;
            double? value = null;
            var period = 0L;
            try
            {
                value = Control.ReadPending(request.Id, read, out period);
            }
            catch (Exception error) when (error is not (OutOfMemoryException or StackOverflowException))
            {
                _logger.Debug(error, "Operator readout unavailable for {PromptId}", request.Id);
            }
            if (value is { } measured && !double.IsFinite(measured)) value = null;
            update = update with { Readout = request.Readout! with { Value = value }, ReadoutSequence = update.ReadoutSequence + 1 };
            if (Control.UpdatePendingReadout(update, period))
            {
                _progress?.Report(new OpenTapProgress
                {
                    Message = string.Empty,
                    AwaitingOperator = true,
                    OperatorPromptMessage = request.Message,
                    InteractionRequest = update,
                    IsInteractionUpdate = true,
                });
            }
        });
        Announce(closed: request.Id);
        if (!response.Cancelled && notice is not null)
        {
            Control.Token.ThrowIfCancellationRequested();
            _ = _restoration!.Confirm(notice);
        }
        return response;
    }

    private OperatorInteractionResponse PresentWait(OperatorInteractionRequest request, OperatorWait wait)
    {
        var ended = false;
        OperatorInteractionResponse response;
        // Disposing the registration waits for its callback, so the flag is settled afterwards.
        using (TapThread.Current.AbortToken.Register(() => ended = Control.EndWait(request.Id)))
            response = wait.Running ? CountDown(request, wait) : Control.WaitForInteractionResponse(request.Id);
        // The countdown of a started wait replaces the offer. A stop ends the whole run.
        Announce(closed: response.WaitElapsed || response.Skipped || ended ? request.Id : null);
        return response;
    }

    private OperatorInteractionResponse CountDown(OperatorInteractionRequest request, OperatorWait wait)
    {
        var update = request;
        return Control.WaitForElapsed(request.Id, TimeSpan.FromSeconds(wait.Seconds), remaining =>
        {
            var seconds = Math.Ceiling(remaining.TotalSeconds);
            if (seconds == update.Readout?.Value) return;
            update = update with
            {
                Readout = new("Time remaining", "s", seconds),
                ReadoutSequence = update.ReadoutSequence + 1,
            };
            if (!Control.UpdatePendingReadout(update)) return;
            _progress?.Report(new OpenTapProgress
            {
                Message = string.Empty,
                AwaitingOperator = true,
                OperatorPromptMessage = request.Message,
                InteractionRequest = update,
                IsInteractionUpdate = true,
            });
        }, freezes: wait.Pause == WaitPausePolicy.FreezeCountdown);
    }

    /// Tells the client which request is on screen now, also when one returns after a parallel prompt covered it.
    /// Reading and reporting under one lock keeps the frames of parallel branches in order.
    private void Announce(string? closed = null, OperatorInteractionRequest? opened = null)
    {
        lock (_announceSync)
        {
            if (closed is not null)
            {
                _progress?.Report(new OpenTapProgress { Message = string.Empty, ClosedInteractionId = closed });
                // A step of another branch can already have asked again with the same ID.
                if (_announcedId == closed) _announcedId = null;
            }

            var shown = Control.PendingInteraction;
            // Covered from the start: it has no card yet, but its row must show its state and follow a pause.
            if (opened is not null && shown is not null && shown.Id != opened.Id)
            {
                _progress?.Report(new OpenTapProgress
                {
                    Message = string.Empty,
                    StepId = opened.ProducerStepId?.ToString(),
                    AwaitingOperator = true,
                    InteractionRequest = opened,
                    IsInteractionUpdate = true,
                    StatusText = RowStatus(opened),
                });
            }

            if (shown?.Id == _announcedId) return;
            _announcedId = shown?.Id;
            if (shown is null) return;
            _progress?.Report(new OpenTapProgress
            {
                Message = shown.Message,
                StepId = shown.ProducerStepId?.ToString(),
                StepName = shown.ProducerStepName,
                AwaitingOperator = true,
                OperatorPromptMessage = shown.Message,
                InteractionRequest = shown,
                StatusText = RowStatus(shown),
            });
        }
    }

    private static string RowStatus(OperatorInteractionRequest request) => request.Wait is { Running: true } ? "Running" : "Awaiting operator";

    public Task<OpenTapRunSummary> ExecuteAsync(
        TestPlan plan,
        string? planDisplayName,
        DutIdentity? dutIdentity,
        HardwareDut? dut,
        IProgress<OpenTapProgress>? progress,
        CancellationToken cancellationToken,
        string runId,
        Action<string, string?, string, string, string?> updateNode,
        Func<string, string?, string?> resolvePath,
        IReadOnlyList<StoredSample>? preservedSamples,
        IReadOnlyList<StoredEvent>? preservedEvents,
        IReadOnlyList<string>? sampleScopePaths,
        IReadOnlyList<SpectrumEnvelopeUse>? spectrum = null,
        IReadOnlyDictionary<Guid, string>? authoredSlots = null, Guid? compositionOwner = null)
        => ExecuteOwnedAsync(plan, planDisplayName, dutIdentity, dut, progress, cancellationToken,
            runId, updateNode, resolvePath, preservedSamples, preservedEvents, sampleScopePaths,
            spectrum, authoredSlots, compositionOwner, publishTerminal: true);

    internal async Task<OpenTapRunSummary> ExecuteOwnedAsync(
        TestPlan plan,
        string? planDisplayName,
        DutIdentity? dutIdentity,
        HardwareDut? dut,
        IProgress<OpenTapProgress>? progress,
        CancellationToken cancellationToken,
        string runId,
        Action<string, string?, string, string, string?> updateNode,
        Func<string, string?, string?> resolvePath,
        IReadOnlyList<StoredSample>? preservedSamples,
        IReadOnlyList<StoredEvent>? preservedEvents,
        IReadOnlyList<string>? sampleScopePaths,
        IReadOnlyList<SpectrumEnvelopeUse>? spectrum = null,
        IReadOnlyDictionary<Guid, string>? authoredSlots = null, Guid? compositionOwner = null, bool publishTerminal = true,
        Func<IReadOnlyList<StoredSample>, Task<IReadOnlyList<SpectrumEnvelopeUse>>>? observedSpectrum = null,
        FinalPlanAdmission? executionAdmission = null)
    {
        if (PlanExecutionAdmission.RequiresPhysicalAdmission(_settings) && executionAdmission is null)
        {
            throw new InvalidOperationException(
                "Physical execution requires a worker-owned plan admission. Run the plan through OpenTapSession.");
        }

        OpenTapRunSummary summary;
        using var standalone = RestorationOwner is null ? RestorationAttempt.Admit(_settings.DataDirectory) : null;
        _restoration = RestorationOwner ?? standalone;
        try
        {
            summary = await ExecuteCoreAsync(plan, planDisplayName, dutIdentity, dut, progress,
                cancellationToken, runId, updateNode, resolvePath, preservedSamples, preservedEvents,
                sampleScopePaths, spectrum, authoredSlots, compositionOwner, observedSpectrum).ConfigureAwait(false);
        }
        finally
        {
            _progress = null;
            _activeRunId = null;
            _restoration = null;
            if (_ownsControl) Control.CompleteRun();
        }
        if (publishTerminal) TerminalProgress.Publish(progress, summary);
        return summary;
    }

    private async Task<OpenTapRunSummary> ExecuteCoreAsync(
        TestPlan plan,
        string? planDisplayName,
        DutIdentity? dutIdentity,
        HardwareDut? dut,
        IProgress<OpenTapProgress>? progress,
        CancellationToken cancellationToken,
        string runId,
        Action<string, string?, string, string, string?> updateNode,
        Func<string, string?, string?> resolvePath,
        IReadOnlyList<StoredSample>? preservedSamples,
        IReadOnlyList<StoredEvent>? preservedEvents,
        IReadOnlyList<string>? sampleScopePaths,
        IReadOnlyList<SpectrumEnvelopeUse>? spectrum = null,
        IReadOnlyDictionary<Guid, string>? authoredSlots = null, Guid? compositionOwner = null,
        Func<IReadOnlyList<StoredSample>, Task<IReadOnlyList<SpectrumEnvelopeUse>>>? observedSpectrum = null)
    {
        SessionFields = dutIdentity?.SessionFields ?? FrozenDictionary<string, JsonElement>.Empty;
        progress = HardwareObserverContext.Wrap(progress);
        _progress = progress;
        _samples.Clear();
        _events.Clear();
        _steps.Clear();
        _stepStarted.Clear();
        _commissioning.Clear();
        _commissioningUses.Clear();
        _ = Interlocked.Exchange(ref _hardwareOperations, 0);
        _ = Interlocked.Exchange(ref _safetyCleanupOperations, 0);
        lock (_safetyCleanupCreditSync)
        {
            _safetyCleanupCredit = 0;
            _safetyCleanupCreditThreadId = 0;
        }
        Volatile.Write(ref _resourceLimitMessage, null);
        Control.BeginRun(cancellationToken);

        var started = _clock.UtcNow;
        _runStartedAt = started;
        runId = string.IsNullOrWhiteSpace(runId) ? Guid.NewGuid().ToString("N") : runId.Trim();
        _activeRunId = runId;
        progress?.Report(new OpenTapProgress { Message = $"Starting '{planDisplayName ?? plan.Name}'", OverallPercent = 0 });

        var deviceFailures = new System.Collections.Concurrent.ConcurrentQueue<string>();
        string DeviceFailureText()
        {
            return deviceFailures.IsEmpty ? string.Empty
            : "Device I/O failed: " + string.Join("; ", deviceFailures) + ". Check Instruments bindings, timeout and device state before retrying.";
        }

        try
        {
            try
            {
                PlanExecutionBudget.Validate(plan, _resourceLimits, PlanExecutionAdmission.RequiresPhysicalAdmission(_settings),
                    Shutdown?.MaximumOperations ?? 0);
            }
            catch (InvalidDataException error)
            {
                return BuildSummary(
                    runId,
                    planDisplayName ?? plan.Name,
                    dutIdentity,
                    dut,
                    RunResult.Error,
                    started,
                    "Error",
                    error.Message);
            }

            OpenTapFileResultExporter? exportListener = null;
            if (_settings.ExportOpenTapResults)
            {
                if (string.IsNullOrWhiteSpace(_settings.DataDirectory))
                {
                    _logger.Warning(
                        "ExportOpenTapResults is enabled but DataDirectory is empty; skipping CSV export.");
                }
                else
                {
                    var exportDir = Path.Combine(
                        RunSimulationEvidence.RunsDirectory(_settings.DataDirectory, _settings.NativeGpibSimulation is not null),
                        SanitizeRunId(runId),
                        "opentap-results");
                    exportListener = new OpenTapFileResultExporter(exportDir, _logger);
                }
            }

            var retentionBudget = new ResultRetentionBudget(
                _resourceLimits.MaximumRetainedRows,
                _resourceLimits.MaximumRetainedBytes);
            var listener = new ProgressResultListener(
                progress,
                _samples,
                _events,
                _steps,
                _stepStarted,
                updateNode,
                resolvePath,
                plan,
                _clock,
                () => Control.IsCancellationRequested,
                exportListener,
                deviceFailures.Enqueue,
                authoredSlots,
                _commissioning,
                _commissioningUses,
                StopForResourceLimit,
                retentionBudget,
                ContinueOrdinaryWork,
                CanRetainCancellationEvidence);

            var journal = new DeviceOperationJournal(plan, Guid.NewGuid(),
                DeviceRecoveryPolicy.Read(Environment.GetEnvironmentVariable(DeviceRecoveryPolicy.Variable), _logger),
                _clock, started, Control.Token, Control, deviceFailures.Enqueue,
                ReserveHardwareOperations, retentionBudget, StopForResourceLimit);
            var abortedRetries = new List<string>();
            var inheritedConnector = global::HardwareTest.OpenTap.Plugins.Instruments.RegisteredDevices.Connector;
            var inheritedResolver = global::HardwareTest.OpenTap.Plugins.Instruments.RegisteredDevices.BindingResolver;
            using var instrumentTrace = StartInstrumentTrace(plan, planDisplayName, runId, started);
            var planRun = await RunInEngineContextAsync(() =>
                {
                    global::HardwareTest.OpenTap.Plugins.Instruments.RegisteredDevices.Connector = inheritedConnector;
                    global::HardwareTest.OpenTap.Plugins.Instruments.RegisteredDevices.BindingResolver = inheritedResolver;
                    InstallExecutionTransport?.Invoke();
                    global::HardwareTest.OpenTap.Plugins.Instruments.RegisteredDevices.CompositionOwner = compositionOwner;
                    var previousJournal = RegisteredDevices.Journal;
                    RegisteredDevices.Journal = journal;
                    var previousRecorder = RegisteredDevices.RegisterCommissioning;
                    RegisteredDevices.RegisterCommissioning = listener.RegisterCommissioning;
                    var previousSlots = global::HardwareTest.OpenTap.Plugins.Instruments.RegisteredDevices.AuthoredSlots;
                    global::HardwareTest.OpenTap.Plugins.Instruments.RegisteredDevices.AuthoredSlots = authoredSlots;
                    var previousDeviceCancellation = BrokerDeviceConnector.RunCancellation;
                    var previousDeviceFailure = BrokerDeviceConnector.OnDeviceFailure;
                    var previousWorkflowCancellation = global::HardwareTest.OpenTap.Plugins.Instruments.RegisteredDevices.RunCancellation;
                    var previousOperationFailure = global::HardwareTest.OpenTap.Plugins.Instruments.RegisteredDevices.OperationFailure;
                    var previousExecutionGate = global::HardwareTest.OpenTap.Plugins.Instruments.RegisteredDevices.WaitForExecution;
                    var previousExecutionBudget = global::HardwareTest.OpenTap.Plugins.Instruments.RegisteredDevices.ReserveHardwareOperations;
                    global::HardwareTest.OpenTap.Plugins.Instruments.RegisteredDevices.WaitForExecution = WaitIfPaused;
                    global::HardwareTest.OpenTap.Plugins.Instruments.RegisteredDevices.ReserveHardwareOperations = ReserveHardwareOperations;
                    RegisteredDevices.OperationFailure = journal.ReportPermanent;
                    BrokerDeviceConnector.OnDeviceFailure = deviceFailures.Enqueue;
                    BrokerDeviceConnector.RunCancellation = Control.Token;
                    global::HardwareTest.OpenTap.Plugins.Instruments.RegisteredDevices.RunCancellation = Control.Token;
                    Exception? executionFailure = null;
                    try
                    {
                        StepRuntimeBinder.Attach(plan, this);
                        WaitIfPaused();
                        ResultListener[] listeners = [listener];
                        // ResourceTaskManager retains CLR context on the sync engine
                        // path. Abort only this owned TapThread hierarchy in the killable
                        // Worker; the UI caller and other engine contexts remain outside it.
                        var engineThread = TapThread.Current;
                        using var abort = _cancelExecuteWithToken ? Control.Token.Register(() => engineThread.Abort()) : default;
                        _interventionEngine = engineThread;
                        plan.BreakOffered += journal.Starting;
                        if (instrumentTrace is not null) plan.BreakOffered += MarkStartingStep;
                        try
                        {
                            using var deadline = new Timer(
                                _ => StopForResourceLimit("Run exceeded the execution-duration budget."),
                                null,
                                _resourceLimits.MaximumRunDuration,
                                Timeout.InfiniteTimeSpan);
                            if (Shutdown is { } shutdown)
                            {
                                ReserveSafetyCleanupOperations(shutdown.MaximumOperations);
                                shutdown.Arm(runId);
                            }
                            return plan.Execute(listeners, []);
                        }
                        finally
                        {
                            plan.BreakOffered -= journal.Starting;
                            plan.BreakOffered -= MarkStartingStep;
                            _interventionEngine = null;
                            if (Shutdown is null) RunIndependentSafetyCleanup(plan, deviceFailures.Enqueue);
                            else Shutdown.Finish(deviceFailures.Enqueue);
                            journal.Finish(listener, _events, abortedRetries);
                        }
                    }
                    catch (Exception error) { executionFailure = error; throw; }
                    finally
                    {
                        try { StepRuntimeBinder.Detach(plan); }
                        catch (Exception cleanup) when (executionFailure is not null)
                        { throw new AggregateException("Execution and runtime detachment both failed.", executionFailure, cleanup); }
                        finally
                        {
                            RegisteredDevices.Journal = previousJournal;
                            RegisteredDevices.RegisterCommissioning = previousRecorder;
                            global::HardwareTest.OpenTap.Plugins.Instruments.RegisteredDevices.AuthoredSlots = previousSlots;
                            BrokerDeviceConnector.RunCancellation = previousDeviceCancellation;
                            global::HardwareTest.OpenTap.Plugins.Instruments.RegisteredDevices.RunCancellation = previousWorkflowCancellation;
                            BrokerDeviceConnector.OnDeviceFailure = previousDeviceFailure;
                            global::HardwareTest.OpenTap.Plugins.Instruments.RegisteredDevices.OperationFailure = previousOperationFailure;
                            global::HardwareTest.OpenTap.Plugins.Instruments.RegisteredDevices.WaitForExecution = previousExecutionGate;
                            global::HardwareTest.OpenTap.Plugins.Instruments.RegisteredDevices.ReserveHardwareOperations = previousExecutionBudget;
                            exportListener?.Close();
                        }
                    }
                }).ConfigureAwait(false);

            // The engine has closed its instruments. Finish the file before the run is reported.
            instrumentTrace?.Dispose();
            var guidance = _events.LastOrDefault(mark => string.Equals(mark.Name, "OperatorGuidance", StringComparison.OrdinalIgnoreCase))?.Label;

            var verdict = planRun.Verdict;
            var result = MapVerdict(verdict, cancelled: Control.IsCancellationRequested);
            // An aborted child does not prove recovery. A parent can replace
            // that verdict, so preserve cancellation only for an actual stop.
            if (result != RunResult.Cancelled)
                foreach (var fault in abortedRetries) deviceFailures.Enqueue(fault);
            if (!deviceFailures.IsEmpty)
            {
                verdict = Verdict.Error;
                result = RunResult.Error;
            }
            else if (Volatile.Read(ref _resourceLimitMessage) is not null)
            {
                verdict = Verdict.Error;
                result = RunResult.Error;
            }
            else if (result == RunResult.Passed && journal.RecoveredStepFailed)
            {
                verdict = Verdict.Fail;
                result = RunResult.Failed;
            }
            var summary = BuildSummary(
                runId,
                planDisplayName ?? plan.Name,
                dutIdentity,
                dut,
                result,
                started,
                verdict.ToString(),
                result == RunResult.Cancelled
                    ? (Control.IsCancellationRequested ? "Safety stop" : "Cancelled") + (deviceFailures.IsEmpty ? "" : ". " + DeviceFailureText())
                    : (Volatile.Read(ref _resourceLimitMessage) is { } resourceLimit
                        ? "Execution resource limit exceeded: " + resourceLimit
                        : !deviceFailures.IsEmpty ? DeviceFailureText()
                        : verdict == Verdict.Fail ? "One or more steps failed" : verdict == Verdict.Error ? guidance : null));

            listener.SettleRowVerdicts();
            summary = await ApplySpectrumAsync(summary, spectrum ?? [], observedSpectrum).ConfigureAwait(false);
            summary = listener.CompleteObservations(summary);
            MergePreservedSamples(preservedSamples, sampleScopePaths);
            MergePreservedEvents(preservedEvents, sampleScopePaths);
            return sampleScopePaths is null ? summary : summary with { Samples = [.. _samples], Events = [.. _events] };
        }
        catch (Exception ex) when (Control.IsCancellationRequested && (ex is OperationCanceledException || ex.GetType().Name.Contains("Abort", StringComparison.Ordinal)))
        {
            MergePreservedSamples(preservedSamples, sampleScopePaths);
            MergePreservedEvents(preservedEvents, sampleScopePaths);
            var resourceLimit = Volatile.Read(ref _resourceLimitMessage);
            var stoppedResult = deviceFailures.IsEmpty && resourceLimit is null ? RunResult.Cancelled : RunResult.Error;
            var summary = BuildSummary(
                runId,
                planDisplayName ?? plan.Name,
                dutIdentity,
                dut,
                stoppedResult,
                started,
                stoppedResult == RunResult.Cancelled ? "Aborted" : "Error",
                resourceLimit is not null
                    ? "Execution resource limit exceeded: " + resourceLimit
                    : deviceFailures.IsEmpty ? "Safety stop" : DeviceFailureText());
            return summary with { SpectrumEnvelopes = spectrum ?? [] };
        }
        finally
        {
            _progress = null;
        }
    }

    private void StopForResourceLimit(string message)
    {
        if (Interlocked.CompareExchange(ref _resourceLimitMessage, message, null) is not null)
        {
            return;
        }

        try { Control.Abort(); }
        catch (Exception error) when (error is not (OutOfMemoryException or StackOverflowException))
        {
            _logger.Warning(error, "A run-control observer failed while stopping exhausted ordinary work.");
        }
        finally
        {
            try { _interventionEngine?.Abort(); }
            catch (Exception) { /* Cancellation remains authoritative and the worker watchdog is active. */ }
        }
    }

    private void RunIndependentSafetyCleanup(TestPlan plan, Action<string> reportFailure)
    {
        if (Volatile.Read(ref _resourceLimitMessage) is null)
        {
            return;
        }

        var attempted = new HashSet<Guid>();
        foreach (var step in OpenTapStepTree.Flatten(plan))
        {
            var cleanupOperations = PlanExecutionBudget.IndependentSafetyCleanupOperations(step);
            if (step is not TestStep cleanup
                || !PlanDeviceOverlay.IsEnabled(step)
                || !OpenTapStepKinds.IsSafeShutdown(step)
                || _stepStarted.ContainsKey(step.Id.ToString())
                || !attempted.Add(step.Id)
                || cleanupOperations is null)
            {
                continue;
            }

            try
            {
                // Ordinary cancellation remains latched. Bounded cleanup uses only
                // its separately metered authority and does not reopen ordinary work.
                ReserveSafetyCleanupOperations(cleanupOperations.Value);
                lock (_safetyCleanupCreditSync)
                {
                    _safetyCleanupCredit = cleanupOperations.Value;
                    _safetyCleanupCreditThreadId = Environment.CurrentManagedThreadId;
                }
                try
                {
                    cleanup.Run();
                }
                finally
                {
                    lock (_safetyCleanupCreditSync)
                    {
                        _safetyCleanupCredit = 0;
                        _safetyCleanupCreditThreadId = 0;
                    }
                }
            }
            catch (Exception error) when (error is not (OutOfMemoryException or StackOverflowException))
            {
                reportFailure($"Independent safety cleanup '{step.Name}' failed: {error.Message}");
                try { _logger.Warning(error, "Independent safety cleanup failed for {Step}.", step.Name); }
                catch { /* Diagnostics cannot strand run ownership. */ }
            }
        }
    }

    private bool CanRetainCancellationEvidence()
    {
        if (!Control.IsCancellationRequested || ResourceLimitMessage is not null) return false;
        var elapsed = _clock.UtcNow - _runStartedAt;
        return elapsed >= TimeSpan.Zero && elapsed < _resourceLimits.MaximumRunDuration;
    }

    private bool ContinueOrdinaryWork()
    {
        if (Control.IsCancellationRequested)
        {
            return false;
        }

        if (Volatile.Read(ref _resourceLimitMessage) is not null)
        {
            return false;
        }

        var elapsed = _clock.UtcNow - _runStartedAt;
        if (elapsed >= TimeSpan.Zero && elapsed < _resourceLimits.MaximumRunDuration)
        {
            return true;
        }

        StopForResourceLimit(elapsed < TimeSpan.Zero
            ? "Run clock regressed while enforcing the execution-duration budget."
            : "Run exceeded the execution-duration budget.");
        return false;
    }

    private OperationCanceledException ResourceLimitException()
    {
        var message = Volatile.Read(ref _resourceLimitMessage) ?? "Run exceeded an execution resource limit.";
        return new OperationCanceledException(message, Control.Token);
    }

    private static Task<T> RunInEngineContextAsync<T>(Func<T> execute)
    {
        var completion = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        _ = ThreadPool.UnsafeQueueUserWorkItem<object?>(unusedState =>
        {
            try
            {
                T result = default!;
                TapThread.WithNewContext(() =>
                {
                    using var scope = Session.Create(SessionOptions.None);
                    result = execute();
                }, null!);
                _ = completion.TrySetResult(result);
            }
            catch (Exception error) { _ = completion.TrySetException(error); }
            finally { global::HardwareTest.OpenTap.Plugins.Instruments.RegisteredDevices.ClearClrComposition(); }
        }, null, preferLocal: false);
        return completion.Task;
    }

    private void ForwardOperatorState()
    {
        foreach (Action observer in (OperatorStateChanged?.GetInvocationList() ?? []).Cast<Action>())
            HardwareObserverContext.Invoke(observer);
    }
    public void Dispose()
    {
        Control.OperatorStateChanged -= ForwardOperatorState;
        if (_ownsControl) Control.Dispose();
    }

    private void MergePreservedSamples(
        IReadOnlyList<StoredSample>? preservedSamples,
        IReadOnlyList<string>? sampleScopePaths)
    {
        if (preservedSamples is null || preservedSamples.Count == 0 || sampleScopePaths is null)
        {
            return;
        }

        var prior = preservedSamples
            .Where(s => !OpenTapStepTree.IsPathUnderAnyScope(s.StepPath, sampleScopePaths))
            .ToList();
        var runSamples = _samples.ToList();
        var producedChannels = runSamples
            .Select(s => s.Channel)
            .Where(c => !string.IsNullOrWhiteSpace(c))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        // Prior samples already exclude the selection scope by path. Drop path-less prior
        // samples when this run produced the same channel so new samples win.
        var kept = prior
            .Where(s => !(producedChannels.Contains(s.Channel) && string.IsNullOrWhiteSpace(s.StepPath)))
            .ToList();

        _samples.Clear();
        _samples.AddRange(kept);
        _samples.AddRange(runSamples);
    }

    private void MergePreservedEvents(
        IReadOnlyList<StoredEvent>? preservedEvents,
        IReadOnlyList<string>? sampleScopePaths)
    {
        if (preservedEvents is null || preservedEvents.Count == 0 || sampleScopePaths is null)
        {
            return;
        }

        var prior = preservedEvents
            .Where(e => !OpenTapStepTree.IsPathUnderAnyScope(e.StepPath, sampleScopePaths))
            .ToList();
        var runEvents = _events.ToList();
        _events.Clear();
        _events.AddRange(prior);
        _events.AddRange(runEvents);
    }

    private OpenTapRunSummary BuildSummary(
        string runId,
        string planName,
        DutIdentity? dutIdentity,
        HardwareDut? dut,
        RunResult result,
        DateTimeOffset started,
        string verdict,
        string? error)
        => new()
        {
            RunId = runId,
            PlanName = planName,
            Result = result,
            ErrorMessage = error,
            DutSerial = dutIdentity?.Serial ?? dut?.SerialNumber,
            DutPartNumber = dutIdentity?.PartNumber ?? dut?.PartNumber,
            DutRevision = dutIdentity?.Revision ?? dut?.Revision,
            StartedAt = started,
            CompletedAt = _clock.UtcNow,
            Commissioning = [.. _commissioning],
            CommissioningUses = [.. _commissioningUses],
            Samples = [.. _samples],
            Events = [.. _events],
            Steps = [.. _steps],
            Verdict = verdict,
        };

    private InstrumentIoTrace? StartInstrumentTrace(TestPlan plan, string? planDisplayName, string runId, DateTimeOffset started)
    {
        if (!_settings.TraceInstrumentIo || string.IsNullOrWhiteSpace(_settings.DataDirectory)) return null;
        // Read on the trace's own thread. Traces must never be what fills the disk and blocks the next run.
        var storage = new StorageHealthService(_settings, _settings.DataDirectory);
        return InstrumentIoTrace.TryStart(
            Path.Combine(RunSimulationEvidence.RunsDirectory(_settings.DataDirectory, _settings.NativeGpibSimulation is not null), SanitizeRunId(runId)),
            $"Instrument I/O of run {runId}, program {planDisplayName ?? plan.Name}", started,
            () => storage.GetDataVolumeHealth().Level == StorageHealthLevel.Ok, _logger);
    }

    private static void MarkStartingStep(object? sender, BreakOfferedEventArgs args)
    {
        if (args.IsTestStepStarting) InstrumentIoTrace.Mark("step: " + args.TestStepRun?.TestStepName);
    }

    private static string SanitizeRunId(string runId)
        => PortableFileNames.Sanitize(runId);

    private static RunResult MapVerdict(Verdict verdict, bool cancelled)
    {
        if (cancelled)
        {
            return RunResult.Cancelled;
        }

        return verdict switch
        {
            Verdict.Pass => RunResult.Passed,
            Verdict.Fail => RunResult.Failed,
            Verdict.Error => RunResult.Error,
            Verdict.Aborted => RunResult.Cancelled,
            _ => RunResult.Unknown,
        };
    }
}
