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
    // Every request without an answer, oldest first. Steps of parallel branches can ask at the same time.
    private readonly List<OperatorInteractionRequest> _open = [];
    private string? _shownId;
    private long? _readoutTimestamp;
    // Changes with every pause and with the request on screen. A reading that spans a change is not a new one.
    private long _readoutPeriod;
    private static readonly TimeSpan MaximumReadoutAge = TimeSpan.FromSeconds(1);
    private CancellationTokenSource? _cts;
    private bool _safetyStopLatched;
    private readonly Dictionary<CancellationTokenSource, int> _cancelLeases = [];
    private readonly HashSet<CancellationTokenSource> _retired = [];
    private readonly ManualResetEventSlim _pauseGate = new(true);
    private bool _disposed;
    private bool _manualPause;
    // A stop has arrived. Its token can take a while to reach every open request.
    private bool _stopping;
    // Steps that keep the program held between two requests of their own.
    private int _holds;
    private CancellationTokenRegistration _stopRegistration;
    // Keyed by request: another prompt can cover a running wait on screen without ending it.
    private readonly Dictionary<string, WaitClock> _waitClocks = new(StringComparer.Ordinal);
    private readonly TimeProvider _time;

    public OpenTapRunControlState() : this(TimeProvider.System) { }

    internal OpenTapRunControlState(TimeProvider time) => _time = time;

    /// Counts a running wait. It counts nothing before Start. Pause and Resume stop and start it at the moment they arrive,
    /// and one moment applies to all countdowns. Every member is used under the control lock.
    private sealed class WaitClock(TimeProvider time, TimeSpan duration, bool freezes)
    {
        private long? _started;
        private TimeSpan _beforePause;
        private TaskCompletionSource? _frozen;
        private bool _ended;

        public TimeSpan Counted(long? now = null)
            => _beforePause + (_started is { } at ? time.GetElapsedTime(at, now ?? time.GetTimestamp()) : TimeSpan.Zero);

        /// Completes when a frozen countdown resumes. Null while the clock runs.
        public Task? Frozen => _frozen?.Task;

        public void Start(bool paused)
        {
            if (paused && freezes) _frozen = new(TaskCreationOptions.RunContinuationsAsynchronously);
            else _started = time.GetTimestamp();
        }

        public void Pause(long now)
        {
            if (!freezes || _started is null) return;
            _beforePause = Counted(now);
            _started = null;
            _frozen = new(TaskCreationOptions.RunContinuationsAsynchronously);
        }

        public void Resume(long now)
        {
            if (_ended || _started is not null) return;
            _started = now;
            _frozen?.SetResult();
            _frozen = null;
        }

        /// Fixes the counted time when an answer arrives, before the plan thread wakes. The same reading
        /// decides whether the answer came in time. Returns false when the time was already up. Ending it again changes nothing.
        public bool End(long? now = null)
        {
            _beforePause = Counted(now);
            _started = null;
            _ended = true;
            return _beforePause < duration;
        }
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

    /// The request that the operator sees: the newest one that needs an answer, otherwise the newest countdown.
    /// When it closes, the one that it covered returns.
    public OperatorInteractionRequest? PendingInteraction
    {
        get { lock (_sync) return _open.FindLast(request => request.Wait is not { Running: true }) ?? _open.LastOrDefault(); }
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
            _open.Clear();
            IsAwaitingOperator = false;
            OperatorPromptMessage = null;
            LastInteractionResponse = null;
            var source = _cts;
            _cancelLeases[source] = 0;
            _ = source.Token.Register(() => OnRunCancelled(source));
            // Callbacks run in the opposite order, so this one precedes everything that the run's own token starts.
            // A stop that the session relays calls Abort instead, which also ends the countdowns first.
            _stopRegistration = externalToken.Register(() =>
            {
                lock (_sync)
                {
                    if (!ReferenceEquals(_cts, source)) return;
                    BeginStop_NoLock();
                }

                StopArrived?.Invoke();
            });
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
            _readoutPeriod++;
            PauseWaitClocks_NoLock();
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
            var pending = PendingInteraction;
            // The stop has decided every open request, also while it is still closing them. It also ends every pause.
            if (_stopping) return false;
            if (transportOnly && pending is not null)
            {
                if (!_manualPause) return false;
                // Withdraw the operator's pause. The request itself stays open. A pause stops live readings, so a
                // prompt that needs one could otherwise never be answered. It must be read again after the pause.
                _manualPause = false;
                _readoutTimestamp = null;
                ResumeWaitClocks_NoLock();
                return true;
            }

            if (response is null && pending?.RequiresDeliberateConfirmation == true) return false;
            // A delayed or duplicate response must not complete a newer request.
            if (response is not null && (pending is null || response.RequestId != pending.Id)) return false;
            if (response is { Cancelled: true } && pending is { ContinueOnly: true }) return false;
            // Skipping is an answer to a wait that offers it, never to an ordinary or Safety prompt.
            // A wait whose time is already up has elapsed, even if the plan thread has not noticed yet.
            if (response is { Skipped: true })
            {
                if (pending is not { Wait.CanSkip: true }
                    || (_waitClocks.TryGetValue(pending.Id, out var clock) && !clock.End()))
                {
                    return false;
                }
            }
            // Otherwise only the host clock can end a running wait.
            else if (pending?.Wait is { Running: true })
            {
                return false;
            }

            // Answering a wait must not discard a pause the operator asked for, also one that arrived as it opened.
            var keepPause = _manualPause && pending?.Wait is not null;
            if (pending is not null)
            {
                if (response?.Cancelled != true && pending.Readout is { RequireInRange: true }
                    && (_manualPause || _cts?.IsCancellationRequested == true
                        || response?.ReadoutSequence != pending.ReadoutSequence || !pending.CanContinueWithReadout()
                        || _readoutTimestamp is not { } timestamp || Stopwatch.GetElapsedTime(timestamp) > MaximumReadoutAge))
                {
                    return false;
                }

                LastInteractionResponse = CompleteInteraction_NoLock(response
                    ?? OperatorInteractionResponse.Continue(pending.Id));
            }

            _manualPause = keepPause;
            ShowOpen_NoLock();
            // A wait that a parallel prompt covered must not stay frozen without a pause.
            if (!keepPause)
                ResumeWaitClocks_NoLock();
        }

        RaiseOperatorState();
        return true;
    }

    internal Worker.WorkerStopWatchdog? StopWatchdog { get; set; }

    /// Test seam: runs after a stop has ended the countdowns and before the run's token is signalled.
    internal Action? StopArrived { get; set; }

    public void Abort()
    {
        StopWatchdog?.Start();
        CancellationTokenSource? cancellation;
        lock (_sync)
        {
            BeginStop_NoLock();
            if (PendingInteraction is { } shown)
                LastInteractionResponse = CompleteInteraction_NoLock(OperatorInteractionResponse.Cancel(shown.Id));
            _open.Clear();
            IsAwaitingOperator = false;
            OperatorPromptMessage = null;
            cancellation = _cts;
            // During a run, OnRunCancelled opens the pause gate after the token is signalled.
            if (cancellation is null)
            {
                _manualPause = false;
                CancelInteractions_NoLock();
            }
            else
            {
                _cancelLeases[cancellation]++;
            }
        }

        StopArrived?.Invoke();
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
                paused = IsHeld;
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
                    if (!IsHeld) return;
                }
            }
            _ = _pauseGate.Wait(waitMs, stop);
        }
    }

    internal double? ReadPending(string id, Func<CancellationToken, double?> read) => ReadPending(id, read, out _);

    /// The period belongs to <see cref="UpdatePendingReadout"/>, which refuses a reading from an earlier one.
    internal double? ReadPending(string id, Func<CancellationToken, double?> read, out long period)
    {
        var previous = _readout;
        CancellationToken token;
        lock (_sync)
        {
            period = _readoutPeriod;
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

    /// A paused run cannot take the live reading that a guarded prompt needs, so it waits here
    /// where Resume is still offered. Returns early on cancellation, which ends the prompt itself.
    internal void WaitBeforePrompt(OperatorInteractionRequest request)
    {
        if (request.Readout is not { RequireInRange: true }) return;
        while (true)
        {
            lock (_sync)
            {
                if (!_manualPause || _cts is null || _cts.IsCancellationRequested) return;
            }
            _ = _pauseGate.Wait(50);
        }
    }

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
            _open.Add(request);
            LastInteractionResponse = null;
            ShowOpen_NoLock();
            if (_cts?.IsCancellationRequested == true)
                OnRunCancelled(_cts);
        }

        RaiseOperatorState();
    }

    /// Returns true when the operator sees the new reading. A covered request keeps it for its return.
    public bool UpdatePendingReadout(OperatorInteractionRequest update) => UpdatePendingReadout(update, period: null);

    internal bool UpdatePendingReadout(OperatorInteractionRequest update, long? period)
    {
        lock (_sync)
        {
            // This reading started before a pause, or before another request covered the prompt.
            if (period is not null && period != _readoutPeriod) return false;
            var index = _open.FindIndex(request => request.Id == update.Id);
            if (index < 0 || _cts?.IsCancellationRequested == true || update.ReadoutSequence <= _open[index].ReadoutSequence) return false;
            var pending = _open[index];
            // A paused prompt takes no readings. Say once that it has none, then stay quiet.
            if (_manualPause && pending.Readout?.Value is null) return false;
            // Readout refreshes cannot change the active prompt contract.
            var value = update.Readout?.Value;
            if (value is { } measured && !double.IsFinite(measured)) value = null;
            _open[index] = pending with
            {
                Readout = pending.Readout is { } readout ? readout with { Value = value } : null,
                ReadoutSequence = update.ReadoutSequence,
            };
            if (PendingInteraction!.Id != update.Id) return false;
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
        lock (_sync) _ = _interactions.Remove(requestId);
        // The engine can end an offer without an answer, and then a request that it covered shows again.
        if (response.Cancelled) RaiseOperatorState();
        return response;
    }

    /// Holds the plan thread until the wait elapses, the operator skips it or the run stops.
    internal OperatorInteractionResponse WaitForElapsed(string requestId, TimeSpan duration, Action<TimeSpan> tick, bool freezes = false)
    {
        Task<OperatorInteractionResponse> completion;
        var clock = new WaitClock(_time, duration, freezes);
        lock (_sync)
        {
            if (!_interactions.TryGetValue(requestId, out var source))
                throw new InvalidOperationException("The operator interaction is not outstanding.");
            completion = source.Task;
            // The answer or the pause may have arrived just before the countdown. Start it under the lock,
            // so that time after an earlier skip or stop never counts.
            if (completion.IsCompleted || _stopping) _ = clock.End();
            else clock.Start(_manualPause);
            _waitClocks.Add(requestId, clock);
        }

        TimeSpan counted;
        while (true)
        {
            Task? frozen;
            lock (_sync)
            {
                counted = clock.Counted();
                frozen = clock.Frozen;
                // Decide and complete under one lock, so a skip cannot land on an expired wait.
                if (completion.IsCompleted || counted >= duration)
                {
                    CompleteElapsedWait_NoLock(requestId);
                    _ = _waitClocks.Remove(requestId);
                    _ = _interactions.Remove(requestId);
                    break;
                }
            }

            var remaining = duration - counted;
            tick(remaining);
            if (frozen is not null) _ = Task.WaitAny(completion, frozen);
            else _ = completion.Wait(UntilNextSecond(remaining));
        }

        var response = completion.Result;
        // An accepted skip has already been announced.
        if (!response.Skipped) RaiseOperatorState();
        return new()
        {
            RequestId = response.RequestId,
            Cancelled = response.Cancelled,
            Skipped = response.Skipped,
            WaitElapsed = response.WaitElapsed,
            WaitedSeconds = counted.TotalSeconds,
        };
    }

    /// The engine ended only the branch of this wait, for example when a Time Guard ran out. A stop of the run
    /// decides its waits itself. Returns false when it did, or when the wait was already over.
    internal bool EndWait(string requestId)
    {
        lock (_sync)
        {
            if (_stopping || !_interactions.TryGetValue(requestId, out var completion) || completion.Task.IsCompleted) return false;
            var response = CompleteInteraction_NoLock(OperatorInteractionResponse.Cancel(requestId));
            ShowOpen_NoLock();
            return response.Cancelled;
        }
    }

    /// Milliseconds until the remaining whole seconds change, which is all that a countdown shows.
    internal static int UntilNextSecond(TimeSpan remaining)
        => Math.Max((int)Math.Ceiling(remaining.TotalMilliseconds - ((Math.Ceiling(remaining.TotalSeconds) - 1) * 1_000)), 1);

    private static OperatorInteractionResponse Elapsed(string requestId) => new() { RequestId = requestId, WaitElapsed = true };

    private void CompleteElapsedWait_NoLock(string requestId)
    {
        // A skip or stop that arrived first already owns the answer.
        var elapsed = Elapsed(requestId);
        if (!_interactions[requestId].TrySetResult(elapsed)) return;
        if (PendingInteraction?.Id == requestId) LastInteractionResponse = elapsed;
        // During a stop, the pause gate opens only after the token is signalled.
        if (_open.RemoveAll(request => request.Id == requestId) == 0) return;
        // Unlike an operator's Continue, the clock must not release a manual pause.
        ShowOpen_NoLock();
    }

    /// Any open request holds the program, and so does the operator's own pause.
    private void ShowOpen_NoLock()
    {
        var shown = PendingInteraction;
        // A reading authorizes Continue only for the request that was on screen when it arrived, and only until another
        // one covers that request. The card must not offer it afterwards.
        if (shown?.Id != _shownId)
        {
            _readoutPeriod++;
            _readoutTimestamp = null;
            var covered = _open.FindIndex(request => request.Id == _shownId);
            // A fixed reading has no sequence and nobody takes it again.
            if (covered >= 0 && _open[covered] is { Wait: null, ReadoutSequence: > 0, Readout: { } reading } request)
                _open[covered] = request with { Readout = reading with { Value = null } };
        }

        _shownId = shown?.Id;
        IsAwaitingOperator = shown is not null;
        OperatorPromptMessage = shown?.Message;
        IsPaused = _manualPause || shown is not null;
        SetPauseGate_NoLock();
    }

    /// A stop has ended the countdowns, and the token that ends the program is not signalled yet. No step may start in between.
    private bool IsStopOnItsWay => _stopping && _cts is { IsCancellationRequested: false };

    private bool IsHeld => IsPaused || IsStopOnItsWay || _holds > 0;

    private void SetPauseGate_NoLock()
    {
        if (IsHeld) _pauseGate.Reset();
        else _pauseGate.Set();
    }

    /// Keeps other steps from starting until it is disposed, also while no request is open.
    internal IDisposable HoldOtherSteps() => new StepHold(this);

    private sealed class StepHold : IDisposable
    {
        private OpenTapRunControlState? _control;

        public StepHold(OpenTapRunControlState control)
        {
            _control = control;
            Change(control, 1);
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _control, null) is { } control) Change(control, -1);
        }

        private static void Change(OpenTapRunControlState control, int by)
        {
            lock (control._sync)
            {
                control._holds += by;
                control.SetPauseGate_NoLock();
            }
        }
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
            _manualPause = false;
            CancelInteractions_NoLock();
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
            _manualPause = false;
            CancelInteractions_NoLock();
        }
    }

    private CancellationTokenSource? DetachCts_NoLock()
    {
        var source = _cts;
        _cts = null;
        _stopping = false;
        SetPauseGate_NoLock();
        _ = _stopRegistration.Unregister();
        if (source is null) return null;
        if (_cancelLeases[source] != 0) { _ = _retired.Add(source); return null; }
        _ = _cancelLeases.Remove(source);
        return source;
    }

    /// Returns the answer that counts for the request.
    private OperatorInteractionResponse CompleteInteraction_NoLock(OperatorInteractionResponse response)
    {
        if (!_interactions.TryGetValue(response.RequestId, out var completion)) return response;
        // A stop that arrives after the time is up cannot take the finished wait back.
        if (_waitClocks.TryGetValue(response.RequestId, out var clock) && !clock.End()) response = Elapsed(response.RequestId);
        _ = completion.TrySetResult(response);
        _ = _open.RemoveAll(request => request.Id == response.RequestId);
        return response;
    }

    /// The moment a stop arrives decides how long each wait ran and whether it was over, also behind another request.
    /// The waits return when the token is signalled.
    private void BeginStop_NoLock()
    {
        _stopping = _cts is not null;
        SetPauseGate_NoLock();
        if (_waitClocks.Count == 0) return;
        var now = _time.GetTimestamp();
        foreach (var clock in _waitClocks.Values) _ = clock.End(now);
    }

    private void PauseWaitClocks_NoLock()
    {
        if (_waitClocks.Count == 0) return;
        var now = _time.GetTimestamp();
        foreach (var clock in _waitClocks.Values) clock.Pause(now);
    }

    private void ResumeWaitClocks_NoLock()
    {
        if (_waitClocks.Count == 0) return;
        var now = _time.GetTimestamp();
        foreach (var clock in _waitClocks.Values) clock.Resume(now);
    }

    private void CancelInteractions_NoLock()
    {
        foreach (var id in _interactions.Keys)
            _ = CompleteInteraction_NoLock(OperatorInteractionResponse.Cancel(id));
        _open.Clear();
        ShowOpen_NoLock();
    }

    private void RaiseOperatorState() => OperatorStateChanged?.Invoke();
}
