using System.Collections.Frozen;
using System.Text.Json;
using HardwareTest.Core.Hardware;
using HardwareTest.Core.IO;
using HardwareTest.Core.Runs;
using HardwareTest.Core.Settings;
using HardwareTest.Core.Spectra;
using HardwareTest.Core.Time;
using HardwareTest.OpenTap.Plugins.Basic;
using OpenTap;
using Serilog;
using ILogger = Serilog.ILogger;
using RegisteredDevices = HardwareTest.OpenTap.Plugins.Instruments.RegisteredDevices;

namespace HardwareTest.OpenTap.Host;

/// One execute: CTS, pause/interaction, samples, step results, and <see cref="IStepRuntime"/>.
/// Production <see cref="OpenTapSession"/> still single-flights; unit tests may construct two contexts.
public sealed partial class OpenTapRunContext : IPhysicalInterventionRuntime, IOperatorReferenceAcceptanceRuntime, IDisposable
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
    private IProgress<OpenTapProgress>? _progress;
    private readonly bool _ownsControl;
    internal RestorationAttempt? RestorationOwner { get; init; }
    private RestorationAttempt? _restoration;
    private volatile TapThread? _interventionEngine;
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
        bool referenceAcceptancePrepared, bool referenceAcquisition, OpenTapRunControlState? admittedControl)
    {
        _ownsControl = admittedControl is null;
        Control = admittedControl ?? new OpenTapRunControlState();
        _settings = settings;
        _logger = logger;
        _cancelExecuteWithToken = cancelExecuteWithToken;
        _clock = clock ?? SystemClock.Instance;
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

    public bool IsAwaitingOperator => Control.IsAwaitingOperator;

    public string? OperatorPromptMessage => Control.OperatorPromptMessage;

    public OperatorInteractionRequest? PendingInteraction => Control.PendingInteraction;

    public event Action? OperatorStateChanged;

    public void BeginRun(CancellationToken cancellationToken) => Control.BeginRun(cancellationToken);

    public void Pause() => Control.Pause();

    public void Resume(OperatorInteractionResponse? response = null, bool transportOnly = false) => Control.Resume(response, transportOnly);

    public void Abort() => Control.Abort();

    public void WaitIfPaused() => Control.WaitIfPaused();

    public OperatorInteractionResponse RequestInteraction(OperatorInteractionRequest request)
        => RequestPrompt(request, null, live: false);

    public OperatorInteractionResponse RequestInteraction(OperatorInteractionRequest request, Func<CancellationToken, double?> read)
        => RequestPrompt(request, read, live: true);

    private OperatorInteractionResponse RequestPrompt(OperatorInteractionRequest request, Func<CancellationToken, double?>? read, bool live)
    {
        var granted = false;
        try
        {
            if (live)
            {
                ArgumentNullException.ThrowIfNull(read);
                if (request.Readout is null) throw new ArgumentException("A live prompt needs a readout label and unit.", nameof(request));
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
        _progress?.Report(new OpenTapProgress
        {
            Message = request.Message,
            StepId = request.ProducerStepId?.ToString(),
            StepName = request.ProducerStepName,
            AwaitingOperator = true,
            OperatorPromptMessage = request.Message,
            InteractionRequest = request,
            StatusText = "Awaiting operator",
        });
        var update = request;
        var response = Control.WaitForInteractionResponse(request.Id, read is null ? null : () =>
        {
            if (Control.Token.IsCancellationRequested) return;
            double? value = null;
            try
            {
                value = read(Control.Token);
            }
            catch (Exception error) when (error is not (OutOfMemoryException or StackOverflowException))
            {
                _logger.Debug(error, "Operator readout unavailable for {PromptId}", request.Id);
            }
            if (value is { } measured && !double.IsFinite(measured)) value = null;
            update = update with { Readout = request.Readout! with { Value = value }, ReadoutSequence = update.ReadoutSequence + 1 };
            if (Control.UpdatePendingReadout(update))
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
        if (!response.Cancelled && notice is not null)
        {
            Control.Token.ThrowIfCancellationRequested();
            _ = _restoration!.Confirm(notice);
        }
        return response;
    }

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
        Func<IReadOnlyList<StoredSample>, Task<IReadOnlyList<SpectrumEnvelopeUse>>>? observedSpectrum = null)
    {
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
        Control.BeginRun(cancellationToken);

        var started = _clock.UtcNow;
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
                _commissioningUses);

            var journal = new DeviceOperationJournal(plan, Guid.NewGuid(),
                DeviceRecoveryPolicy.Read(Environment.GetEnvironmentVariable(DeviceRecoveryPolicy.Variable)),
                _clock, started, Control.Token, Control.WaitIfPaused, deviceFailures.Enqueue);
            var inheritedConnector = global::HardwareTest.OpenTap.Plugins.Instruments.RegisteredDevices.Connector;
            var inheritedResolver = global::HardwareTest.OpenTap.Plugins.Instruments.RegisteredDevices.BindingResolver;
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
                    global::HardwareTest.OpenTap.Plugins.Instruments.RegisteredDevices.WaitForExecution = WaitIfPaused;
                    global::HardwareTest.OpenTap.Plugins.Instruments.RegisteredDevices.OperationFailure = (operation, error) =>
                    {
                        if (error is not global::HardwareTest.OpenTap.Plugins.Instruments.WorkflowExecutionException
                            && Control.IsCancellationRequested && (error.GetBaseException() is OperationCanceledException
                                or InstrumentComponents.Drivers.DriverException { Kind: InstrumentComponents.Drivers.DriverErrorKind.Cancelled or InstrumentComponents.Drivers.DriverErrorKind.CancelledBeforeDispatch }))
                        {
                            return;
                        }

                        deviceFailures.Enqueue(operation + ": " + error.Message);
                    };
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
                        try { return plan.Execute(listeners, []); }
                        finally
                        {
                            plan.BreakOffered -= journal.Starting;
                            _interventionEngine = null;
                            journal.Finish(listener, _events);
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
                            exportListener?.Close();
                        }
                    }
                }).ConfigureAwait(false);

            var guidance = _events.LastOrDefault(mark => string.Equals(mark.Name, "OperatorGuidance", StringComparison.OrdinalIgnoreCase))?.Label;

            var verdict = planRun.Verdict;
            if (!deviceFailures.IsEmpty) verdict = Verdict.Error;
            var result = !deviceFailures.IsEmpty ? RunResult.Error : MapVerdict(verdict, cancelled: Control.IsCancellationRequested);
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
                    : (!deviceFailures.IsEmpty ? DeviceFailureText()
                        : verdict == Verdict.Fail ? "One or more steps failed" : verdict == Verdict.Error ? guidance : null));

            summary = await ApplySpectrumAsync(summary, spectrum ?? [], observedSpectrum).ConfigureAwait(false);
            MergePreservedSamples(preservedSamples, sampleScopePaths);
            MergePreservedEvents(preservedEvents, sampleScopePaths);
            return sampleScopePaths is null ? summary : summary with { Samples = [.. _samples], Events = [.. _events] };
        }
        catch (Exception ex) when (Control.IsCancellationRequested && (ex is OperationCanceledException || ex.GetType().Name.Contains("Abort", StringComparison.Ordinal)))
        {
            MergePreservedSamples(preservedSamples, sampleScopePaths);
            MergePreservedEvents(preservedEvents, sampleScopePaths);
            var stoppedResult = deviceFailures.IsEmpty ? RunResult.Cancelled : RunResult.Error;
            var summary = BuildSummary(
                runId,
                planDisplayName ?? plan.Name,
                dutIdentity,
                dut,
                stoppedResult,
                started,
                stoppedResult == RunResult.Cancelled ? "Aborted" : "Error",
                deviceFailures.IsEmpty ? "Safety stop" : DeviceFailureText());
            return summary with { SpectrumEnvelopes = spectrum ?? [] };
        }
        finally
        {
            _progress = null;
        }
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
