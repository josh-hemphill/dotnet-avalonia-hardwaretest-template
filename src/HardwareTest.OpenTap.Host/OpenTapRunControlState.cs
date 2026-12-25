using System.Diagnostics;
using HardwareTest.OpenTap.Plugins.Basic;
using InstrumentComponents.Workflows;

namespace HardwareTest.OpenTap.Host;

/// CTS, pause gate, and request-owned operator completions for one execute (no OpenTAP types).
/// <see cref="OpenTapRunContext"/> and <c>FakeOpenTapSession</c> share these run controls.
public sealed class OpenTapRunControlState : IDisposable
{
    private readonly object _sync = new();
    private readonly Dictionary<string, TaskCompletionSource<OperatorInteractionResponse>> _interactions = new(StringComparer.Ordinal);
    private readonly Dictionary<string, bool> _seenPrompts = new(StringComparer.Ordinal);
    private long? _readoutTimestamp;
    private static readonly TimeSpan MaximumReadoutAge = TimeSpan.FromSeconds(1);
    private CancellationTokenSource? _cts;
    private bool _safetyStopLatched;
    private readonly Dictionary<CancellationTokenSource, int> _cancelLeases = [];
    private readonly HashSet<CancellationTokenSource> _retired = [];
    private readonly ManualResetEventSlim _pauseGate = new(true);
    private bool _disposed;
    private bool _manualPause;
    private WaitClock? _waitClock;

    /// Counts a running wait. Pause and Resume stop and start it at the moment they arrive.
    private sealed class WaitClock(bool freezes)
    {
        private long? _started = Stopwatch.GetTimestamp();
        public TimeSpan Counted
        {
            get => field + (_started is { } at ? Stopwatch.GetElapsedTime(at) : TimeSpan.Zero);
            private set;
        }

        public void Pause()
        {
            if (!freezes) return;
            Counted = Counted; // Bank the running interval before stopping the clock.
            _started = null;
        }

        public void Resume() => _started ??= Stopwatch.GetTimestamp();
    }

    // A readout belongs to the synchronous callback only. Neither a sibling
    // step nor a queued continuation may inherit admission through the prompt.
    private sealed record Readout(OpenTapRunControlState Control, string Id, TaskCompletionSource<OperatorInteractionResponse> Completion);
    [ThreadStatic] private static Readout? _readout;
    internal sealed class ReadoutEndedException : OperationCanceledException;

    public bool IsPaused
    {
        get { lock (_sync) return field; }

        private set;
    }

    public bool IsAwaitingOperator
    {
        get { lock (_sync) return field; }
        set { lock (_sync) field = value; }
    }

    public string? OperatorPromptMessage { get; set; }

    public OperatorInteractionRequest? PendingInteraction
    {
        get { lock (_sync) return field; }
        private set;
    }

    public OperatorInteractionResponse? LastInteractionResponse { get; set; }

    public CancellationToken Token
    {
        get
        {
            lock (_sync)
            {
                return _cts?.Token ?? CancellationToken.None;
            }
        }
    }

    public bool IsCancellationRequested
    {
        get
        {
            lock (_sync)
            {
                return _cts?.IsCancellationRequested == true;
            }
        }
    }

    public event Action? OperatorStateChanged;

    /// Starts the run CTS and clears the current interaction state. Does not write the pause gate —
    /// Pause/Resume already mutated it, and a snapshot-apply here would overwrite a
    /// Pause or Resume that landed after the session assigned this context (worker IPC
    /// loop vs background Run). Preserve live pause so WaitIfPaused at execute-start
    /// can still block short plans.
    public void BeginRun(CancellationToken externalToken)
    {
        lock (_sync)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_cts is not null)
            {
                return;
            }

            _cts = CancellationTokenSource.CreateLinkedTokenSource(externalToken);
            _safetyStopLatched = false;
            _seenPrompts.Clear();
            IsAwaitingOperator = false;
            OperatorPromptMessage = null;
            PendingInteraction = null;
            LastInteractionResponse = null;
            var source = _cts;
            _cancelLeases[source] = 0;
            _ = source.Token.Register(() => OnRunCancelled(source));
        }

        RaiseOperatorState();
    }

    internal void LatchSafetyStop(Action requestTransportStop)
    {
        CancellationToken token;
        lock (_sync)
        {
            if (_cts is null || _safetyStopLatched) return;
            _safetyStopLatched = true;
            token = _cts.Token;
        }

        // Cancellation may already be in progress on a different RPC. The callback belongs to
        // this source for the whole attempt, including a stop that returns before the link fires.
        _ = token.UnsafeRegister(static callback => ((Action)callback!).Invoke(), requestTransportStop);
    }

    public void Pause()
    {
        lock (_sync)
        {
            _manualPause = true;
            _waitClock?.Pause();
            IsPaused = true;
            _pauseGate.Reset();
        }
    }

    public void Resume(OperatorInteractionResponse? response = null, bool transportOnly = false)
        => _ = TryResume(response, transportOnly);

    internal bool TryResume(OperatorInteractionResponse? response, bool transportOnly)
    {
        lock (_sync)
        {
            if (transportOnly && PendingInteraction is { } open)
            {
                if (open.Wait is not { Running: true }) return false;
                // Withdraw the operator's pause. The countdown itself stays open.
                _manualPause = false;
                _waitClock?.Resume();
                return true;
            }

            if (response is null && PendingInteraction?.RequiresDeliberateConfirmation == true) return false;
            // A delayed or duplicate response must not complete a newer request.
            if (response is not null && (PendingInteraction is null || response.RequestId != PendingInteraction.Id)) return false;
            if (response is { Cancelled: true } && PendingInteraction is { ContinueOnly: true }) return false;
            // Only the host clock can end a running wait. The operator can skip it if the plan allows.
            if (PendingInteraction?.Wait is { } wait
                && (response!.Skipped ? !wait.CanSkip : wait.Running))
            {
                return false;
            }

            // Skipping a running wait must not discard a pause the operator asked for.
            var keepPause = _manualPause && PendingInteraction?.Wait is { Running: true };
            if (PendingInteraction is { } pending)
            {
                if (response?.Cancelled != true && pending.Readout is { RequireInRange: true }
                    && (_manualPause || _cts?.IsCancellationRequested == true
                        || response?.ReadoutSequence != pending.ReadoutSequence || !pending.CanContinueWithReadout()
                        || _readoutTimestamp is not { } timestamp || Stopwatch.GetElapsedTime(timestamp) > MaximumReadoutAge))
                {
                    return false;
                }

                LastInteractionResponse = response
                    ?? OperatorInteractionResponse.Continue(pending.Id);
                CompleteInteraction_NoLock(LastInteractionResponse);
            }

            IsAwaitingOperator = false;
            OperatorPromptMessage = null;
            PendingInteraction = null;
            _manualPause = IsPaused = keepPause;
            if (!keepPause) _pauseGate.Set();
        }

        RaiseOperatorState();
        return true;
    }

    internal Worker.WorkerStopWatchdog? StopWatchdog { get; set; }

    public void Abort()
    {
        StopWatchdog?.Start();
        CancellationTokenSource? cancellation;
        lock (_sync)
        {
            if (PendingInteraction is not null)
            {
                LastInteractionResponse = OperatorInteractionResponse.Cancel(PendingInteraction.Id);
                CompleteInteraction_NoLock(LastInteractionResponse);
            }

            IsAwaitingOperator = false;
            OperatorPromptMessage = null;
            PendingInteraction = null;
            cancellation = _cts;
            // During a run, OnRunCancelled opens the pause gate after the token is signalled.
            if (cancellation is null)
            {
                _manualPause = IsPaused = false;
                _pauseGate.Set();
            }
            else
            {
                _cancelLeases[cancellation]++;
            }
        }

        try
        {
            cancellation?.Cancel();
        }
        catch
        {
            // ignore
        }
        finally
        {
            CancellationTokenSource? retired = null;
            lock (_sync)
            {
                if (cancellation is not null && --_cancelLeases[cancellation] == 0 && _retired.Remove(cancellation))
                { _ = _cancelLeases.Remove(cancellation); retired = cancellation; }
            }
            retired?.Dispose();
        }
        RaiseOperatorState();
    }

    public void WaitIfPaused() => WaitIfPaused(CancellationToken.None);

    private void WaitIfPaused(CancellationToken stop, WorkflowOptions? options = null)
    {
        var origin = options?.ForwardOrigin;
        TimeSpan? last = null;
        while (true)
        {
            bool paused;
            lock (_sync)
            {
                stop.ThrowIfCancellationRequested();
                _cts?.Token.ThrowIfCancellationRequested();
                paused = IsPaused;
            }

            // Never call a product clock under the control lock. A pause must
            // not strand a procedure before its independent cleanup can run.
            if (!paused && last is null) return;
            var waitMs = 50;
            if (options is not null)
            {
                var now = options.Clock.Now;
                stop.ThrowIfCancellationRequested();
                origin ??= now;
                if (now < TimeSpan.Zero || now < origin || now < last)
                    throw new WorkflowException(WorkflowErrorCode.InvalidPlan, "Workflow clock regressed during pause.");
                last = now;
                var remaining = options.Timeout - (now - origin.Value);
                if (remaining <= TimeSpan.Zero)
                    throw new WorkflowException(WorkflowErrorCode.Deadline, "Workflow forward deadline expired during pause.");
                waitMs = Math.Min(waitMs, (int)Math.Ceiling(remaining.TotalMilliseconds));
            }
            // A clock callback can race a new Pause during the final sample.
            if (!paused)
            {
                lock (_sync)
                {
                    stop.ThrowIfCancellationRequested();
                    _cts?.Token.ThrowIfCancellationRequested();
                    if (!IsPaused) return;
                }
            }
            _ = _pauseGate.Wait(waitMs, stop);
        }
    }

    internal double? ReadPending(string id, Func<CancellationToken, double?> read)
    {
        var previous = _readout;
        CancellationToken token;
        lock (_sync)
        {
            if (_manualPause || PendingInteraction?.Id != id || _cts is null || _cts.IsCancellationRequested
                || !_interactions.TryGetValue(id, out var completion) || completion.Task.IsCompleted)
            {
                return null;
            }
            // Retire the previous sample before leaving the lock. A slow or failed
            // callback cannot authorize Continue using the previous good reading.
            _readoutTimestamp = null;
            token = _cts.Token;
            _readout = new(this, id, completion);
        }
        try { return read(token); }
        finally { _readout = previous; }
    }

    internal bool InReadout => _readout?.Control == this;

    internal void WaitForDevice(CancellationToken stop, bool measurement, WorkflowOptions? options = null)
    {
        if (_readout is not { } scope || scope.Control != this)
        {
            WaitIfPaused(stop, options);
            return;
        }

        lock (_sync)
        {
            stop.ThrowIfCancellationRequested();
            if (_manualPause || scope.Completion.Task.IsCompleted || PendingInteraction?.Id != scope.Id
                || _interactions.GetValueOrDefault(scope.Id) != scope.Completion)
            {
                throw new ReadoutEndedException();
            }

            if (!measurement)
                throw new InvalidOperationException("Live readouts require an approved 34401A DC voltage measurement. Finish the prompt before other operations or recovery.");
        }
    }

    public bool WaitPauseGate(int millisecondsTimeout) => _pauseGate.Wait(millisecondsTimeout);

    public void BeginPendingInteraction(OperatorInteractionRequest request)
    {
        request.Readout?.Validate();
        lock (_sync)
        {
            // A delayed reply to an earlier prompt must never authorize a new intervention.
            var needsUniqueId = request.RequiresDeliberateConfirmation || request.Readout is { RequireInRange: true };
            if ((needsUniqueId && string.IsNullOrWhiteSpace(request.Id))
                || (_seenPrompts.TryGetValue(request.Id, out var reserved) && (reserved || needsUniqueId)))
            {
                throw new InvalidOperationException("Each Safety or range decision requires a new interaction ID.");
            }

            if (!_interactions.TryAdd(request.Id, new(TaskCreationOptions.RunContinuationsAsynchronously)))
                throw new InvalidOperationException("An operator interaction with this ID is already outstanding.");
            _seenPrompts[request.Id] = needsUniqueId;
            _readoutTimestamp = null;
            PendingInteraction = request;
            LastInteractionResponse = null;
            IsPaused = true;
            _pauseGate.Reset();
            IsAwaitingOperator = true;
            OperatorPromptMessage = request.Message;
            if (_cts?.IsCancellationRequested == true)
                OnRunCancelled(_cts);
        }

        RaiseOperatorState();
    }

    public bool UpdatePendingReadout(OperatorInteractionRequest update)
    {
        lock (_sync)
        {
            if (PendingInteraction is not { } pending || pending.Id != update.Id || _cts?.IsCancellationRequested == true
                || update.ReadoutSequence <= pending.ReadoutSequence)
            {
                return false;
            }
            // Readout refreshes cannot change the active prompt contract.
            var value = update.Readout?.Value;
            if (value is { } measured && !double.IsFinite(measured)) value = null;
            PendingInteraction = pending with
            {
                Readout = pending.Readout is { } readout ? readout with { Value = value } : null,
                ReadoutSequence = update.ReadoutSequence,
            };
            _readoutTimestamp = Stopwatch.GetTimestamp();
            return true;
        }
    }

    public OperatorInteractionResponse WaitForInteractionResponse(string requestId, Action? read = null)
    {
        TaskCompletionSource<OperatorInteractionResponse> completion;
        lock (_sync)
        {
            if (!_interactions.TryGetValue(requestId, out completion!))
                throw new InvalidOperationException("The operator interaction is not outstanding.");
        }

        // A notification may already have published another request while this
        // request's waiter is returning. Consume only this request's completion.
        if (read is not null)
        {
            // One synchronous reader on the owning step thread. Start immediately,
            // then wait a full interval after each callback, including slow reads.
            while (!completion.Task.IsCompleted)
            {
                read();
                if (completion.Task.Wait(250)) break;
            }
        }
        var response = completion.Task.GetAwaiter().GetResult();
        var stateChanged = false;
        lock (_sync)
        {
            _ = _interactions.Remove(requestId);
            stateChanged = response.Cancelled && PendingInteraction is null;
            if (PendingInteraction?.Id == requestId)
            {
                PendingInteraction = null;
                IsAwaitingOperator = false;
                OperatorPromptMessage = null;
                stateChanged = true;
            }
        }

        if (stateChanged) RaiseOperatorState();
        return response;
    }

    /// Holds the plan thread until the wait elapses, the operator skips it or the run stops.
    internal OperatorInteractionResponse WaitForElapsed(string requestId, TimeSpan duration, Action<TimeSpan> tick, bool freezes = false)
    {
        Task<OperatorInteractionResponse> completion;
        var clock = new WaitClock(freezes);
        lock (_sync)
        {
            if (!_interactions.TryGetValue(requestId, out var source))
                throw new InvalidOperationException("The operator interaction is not outstanding.");
            completion = source.Task;
            // The pause may have arrived just before the countdown.
            if (_manualPause) clock.Pause();
            _waitClock = clock;
        }

        while (!completion.IsCompleted)
        {
            TimeSpan remaining;
            lock (_sync) remaining = duration - clock.Counted;
            if (remaining <= TimeSpan.Zero)
            {
                CompleteElapsedWait(requestId);
                break;
            }

            tick(remaining);
            _ = completion.Wait((int)Math.Ceiling(Math.Min(remaining.TotalMilliseconds, 200)));
        }

        double counted;
        lock (_sync)
        {
            counted = clock.Counted.TotalSeconds;
            _waitClock = null;
        }

        var response = WaitForInteractionResponse(requestId);
        return new()
        {
            RequestId = response.RequestId,
            Cancelled = response.Cancelled,
            Skipped = response.Skipped,
            WaitElapsed = response.WaitElapsed,
            WaitedSeconds = counted,
        };
    }

    private void CompleteElapsedWait(string requestId)
    {
        lock (_sync)
        {
            // A skip or stop that won the race already completed this request.
            if (PendingInteraction?.Id != requestId) return;
            LastInteractionResponse = new() { RequestId = requestId, WaitElapsed = true };
            CompleteInteraction_NoLock(LastInteractionResponse);
            IsAwaitingOperator = false;
            OperatorPromptMessage = null;
            PendingInteraction = null;
            // Unlike an operator's Continue, the clock must not release a manual pause.
            IsPaused = _manualPause;
            if (!_manualPause) _pauseGate.Set();
        }

        RaiseOperatorState();
    }

    public OperatorInteractionResponse HandleInteraction(OperatorInteractionRequest request)
    {
        BeginPendingInteraction(request);
        return WaitForInteractionResponse(request.Id);
    }

    public void EndRun()
    {
        CancellationTokenSource? retired;
        lock (_sync) retired = DetachCts_NoLock();
        retired?.Dispose();
    }

    public void CompleteRun()
    {
        CancellationTokenSource? retired;
        lock (_sync)
        {
            CancelInteractions_NoLock();
            IsAwaitingOperator = false;
            OperatorPromptMessage = null;
            PendingInteraction = null;
            _manualPause = IsPaused = false;
            _pauseGate.Set();
            retired = DetachCts_NoLock();
        }
        try { RaiseOperatorState(); } finally { retired?.Dispose(); }
    }

    public void Dispose()
    {
        lock (_sync) { if (_disposed) return; _disposed = true; }
        try { CompleteRun(); }
        finally { StopWatchdog?.Complete(); }
    }

    private void OnRunCancelled(CancellationTokenSource source)
    {
        lock (_sync)
        {
            if (!ReferenceEquals(_cts, source)) return;
            CancelInteractions_NoLock();
            IsAwaitingOperator = false;
            OperatorPromptMessage = null;
            PendingInteraction = null;
            _manualPause = IsPaused = false;
            _pauseGate.Set();
        }
    }

    private CancellationTokenSource? DetachCts_NoLock()
    {
        var source = _cts;
        _cts = null;
        if (source is null) return null;
        if (_cancelLeases[source] != 0) { _ = _retired.Add(source); return null; }
        _ = _cancelLeases.Remove(source);
        return source;
    }

    private void CompleteInteraction_NoLock(OperatorInteractionResponse response)
    {
        if (_interactions.TryGetValue(response.RequestId, out var completion))
            _ = completion.TrySetResult(response);
    }

    private void CancelInteractions_NoLock()
    {
        foreach (var interaction in _interactions)
            _ = interaction.Value.TrySetResult(OperatorInteractionResponse.Cancel(interaction.Key));
    }

    private void RaiseOperatorState() => OperatorStateChanged?.Invoke();
}
