using System.Diagnostics;
using HardwareTest.Core.Hardware.Safety;
using Microsoft.Win32.SafeHandles;

namespace HardwareTest.OpenTap.Host.Worker;

internal readonly record struct WorkerKernelExitResult(BenchKernelProcessSample Actual,
    BenchOwnedOperationSnapshot Work, bool WorkJoined, Exception? BindingFailure,
    Exception? ObserverPreparationFailure, Exception? JoinFailure, Exception? ObserverEntryFailure,
    Exception? ObserverExitFailure, Exception? ScopeRestorationFailure, Exception? LeaseReleaseFailure)
{
    internal bool ExitConfirmed => Actual.State == BenchKernelProcessState.Exited;
    internal bool OwnershipConfirmed => WorkJoined && BindingFailure is null && ObserverPreparationFailure is null
        && JoinFailure is null && ObserverEntryFailure is null && ObserverExitFailure is null
        && ScopeRestorationFailure is null && LeaseReleaseFailure is null
        && Work is
        {
            Handoff: BenchOwnedHandoffState.WorkerOwned, BodyEntered: true, BodyReturned: true,
            BodyTaskPending: false, ActualEntered: true, ActualReturned: true, ActualTaskPending: false,
            ReturnedOwnershipUnresolved: false, PreparationFailure: null,
            SupervisorFailure: null, BodyTaskFailure: null, PublicationFailure: null, ActualTaskFailure: null,
            AttachmentFailure: null, RawResultFailure: null, SourceSupervisionFailure: null
        };
}

// Construct before launch, bind once after the exact Process.Start succeeds.
// Its native observation survives an early/blocked managed Exited notification.
internal sealed class WorkerKernelExitObserver
{
    private readonly object _key = new();
    private readonly Process _process;
    private readonly BenchOwnedOperation _work;
    private readonly IBenchOwnedThreadLauncher _launcher;
    private readonly BenchCallOrigin _observerOrigin = new(BenchOriginKind.Teardown);
    private readonly TaskCompletionSource<WorkerKernelExitResult> _completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource<BenchKernelProcessSample> _exitOnly = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly Exception _notBound = new InvalidOperationException("Kernel observation has no successful launch binding.");
    private SafeProcessHandle? _handle;
    private bool _bound;
    private int _handleLease;
    private int _started;
    private BenchKernelProcessSample _actual = new(BenchKernelProcessState.Pending);
    private Task? _observer;
    private Exception? _bindingFailure, _observerPreparationFailure, _joinFailure, _observerEntryFailure,
        _observerExitFailure, _scopeRestorationFailure, _leaseReleaseFailure;
    internal WorkerKernelExitObserver(Process process, IBenchOwnedThreadLauncher? launcher = null)
    {
        ArgumentNullException.ThrowIfNull(process); _process = process;
        _launcher = launcher ?? BenchOwnedThreadLauncher.Instance;
        _work = new(_key, BenchOwnedWorkKind.ProcessExit, ProbeUntilExit,
            (operation, error) => { /* Exact operation retains dispatch/supervision failure. */ },
            BenchOriginKind.StopControl, _key, launcher: _launcher);
    }
    internal Task<WorkerKernelExitResult> Completion => _completion.Task;
    // This exact kernel fact deliberately does not join stream/RPC or observer
    // cleanup. Resource release must still join Completion AND JoinObserver.
    internal Task<BenchKernelProcessSample> ExitOnly => _exitOnly.Task;
    internal BenchOwnedOperationObservation Work => _work.Observation;
    internal Task JoinObserver()
        => _observer ?? (_completion.Task.IsCompleted ? Task.CompletedTask : throw _notBound);
    internal void BindSuccessfulLaunchAndStart()
    {
        if (Interlocked.Exchange(ref _started, 1) != 0) throw new InvalidOperationException("Kernel observation is one-use.");
        try
        {
            if (OperatingSystem.IsWindows())
            {
                _handle = _process.SafeHandle;
                var added = false;
                try { _handle.DangerousAddRef(ref added); }
                finally { if (added) Volatile.Write(ref _handleLease, 1); }
                if (_handle.IsInvalid || _handle.IsClosed) throw _notBound;
            }
            else if (!OperatingSystem.IsLinux() || _process.EnableRaisingEvents)
            {
                throw new InvalidOperationException("The finite Unix observer requires a private events-disabled process.");
            }

            _bound = true;
        }
        catch (Exception error)
        { _actual = new(BenchKernelProcessState.Unknown, Failure: error); _bindingFailure = error; }
        try
        {
            _launcher.BeforeObserverRegistration(BenchOwnedWorkKind.ProcessExit);
            _ = BenchCallOrigin.PrepareObserver(() =>
            {
                // Store before any post-install hook or caller-flow restore.
                // An installed observer remains the sole cleanup actor even
                // when preparation does not return successfully to this caller.
                _observer = ObserveOwnership();
                _launcher.AfterObserverRegistration(BenchOwnedWorkKind.ProcessExit);
                return _observer;
            });
            if (_observer is null || _observer.IsCompleted) throw _observerEntryFailure ?? _joinFailure ?? _notBound;
        }
        catch (Exception error)
        {
            _observerPreparationFailure = error;
            _ = _exitOnly.TrySetResult(new(BenchKernelProcessState.Unknown, Failure: error));
            _work.CompleteWithoutStart(_key);
            if (_observer is null)
            {
                // No observer was installed and no probe entered. Only this
                // path owns cleanup; an installed observer always closes it.
                ReleaseHandleLease();
                _ = _completion.TrySetResult(Result(new(BenchKernelProcessState.Unknown,
                    Failure: _observerPreparationFailure), _work.Current, true));
            }
            return;
        }
        _work.Start(_key);
    }
    private async Task ProbeUntilExit(BenchOwnedOperation operation)
    {
        operation.RecordActualEntry(_key);
        while (_bound)
        {
            if (OperatingSystem.IsWindows())
            {
                _actual = BenchKernelProcessProbe.Windows(_handle!);
            }
            else
            {
                try
                {
                    _actual = _process.EnableRaisingEvents ? new(BenchKernelProcessState.Unknown)
                        : new(_process.WaitForExit(0) ? BenchKernelProcessState.Exited : BenchKernelProcessState.Pending);
                }
                catch (Exception error) { _actual = new(BenchKernelProcessState.Unknown, Failure: error); }
            }
            if (_actual.State != BenchKernelProcessState.Pending) break;
            await Task.Delay(10).ConfigureAwait(false);
        }
        if (!_bound) _actual = new(BenchKernelProcessState.Unknown, Failure: _bindingFailure ?? _notBound);
        operation.RecordActualReturn(_key, _actual.Failure);
        _ = _exitOnly.TrySetResult(_actual);
    }
    private async Task ObserveOwnership()
    {
        var joined = false; IDisposable? flowed = null;
        try
        {
            try { _ = await _work.JoinOwnedCompletion(_key).ConfigureAwait(false); joined = true; }
            catch (Exception error) { _joinFailure = error; }
            if (!_work.Current.ActualReturned)
            {
                _ = _exitOnly.TrySetResult(new(BenchKernelProcessState.Unknown, Failure: _observerPreparationFailure ?? _bindingFailure ?? _joinFailure
                    ?? _work.Current.PreparationFailure ?? _work.Current.LauncherFailure ?? _work.Current.SupervisorFailure ?? _notBound));
            }

            using var publication = BenchCallOrigin.EnterPublication();
            _launcher.BeforeObserverEntry(BenchOwnedWorkKind.ProcessExit);
            flowed = _observerOrigin.EnterFlowed();
        }
        catch (Exception error) { _observerEntryFailure = error; }
        finally
        {
            using var publication = BenchCallOrigin.EnterPublication();
            try { _launcher.BeforeObserverExit(BenchOwnedWorkKind.ProcessExit); }
            catch (Exception error) { _observerExitFailure = error; }
            finally
            {
                try { flowed?.Dispose(); }
                catch (Exception error) { _scopeRestorationFailure = error; }
                finally { _observerOrigin.Retire(); }
                ReleaseHandleLease();
            }
        }
        var work = _work.Current;
        var actual = work.ActualReturned ? _actual : new(BenchKernelProcessState.Unknown, Failure: _observerPreparationFailure ?? _bindingFailure ?? _joinFailure ?? _observerEntryFailure
            ?? work.PreparationFailure ?? work.LauncherFailure ?? work.SupervisorFailure ?? _notBound);
        _ = _completion.TrySetResult(Result(actual, work, joined));
    }
    private WorkerKernelExitResult Result(BenchKernelProcessSample actual, BenchOwnedOperationSnapshot work, bool joined)
        => new(actual, work, joined, _bindingFailure, _observerPreparationFailure, _joinFailure,
            _observerEntryFailure, _observerExitFailure, _scopeRestorationFailure, _leaseReleaseFailure);
    private void ReleaseHandleLease()
    {
        if (Interlocked.Exchange(ref _handleLease, 0) == 0) return;
        try { _handle!.DangerousRelease(); }
        catch (Exception error) { _leaseReleaseFailure = error; }
    }
}
