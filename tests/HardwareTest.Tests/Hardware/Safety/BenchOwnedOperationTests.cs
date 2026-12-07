using System.Threading.Tasks.Sources;
using HardwareTest.Core.Crash;
using HardwareTest.Core.Engine;
using HardwareTest.Core.Hardware;
using HardwareTest.Core.Hardware.Safety;
using Xunit;

namespace HardwareTest.Tests.Hardware.Safety;

public sealed class BenchOwnedOperationTests
{
    private static TaskCompletionSource Signal() => new(TaskCreationOptions.RunContinuationsAsynchronously);
    private sealed class Launcher(Action<BenchOwnedWorkKind>? prepare = null, Action<Thread>? start = null) : IBenchOwnedThreadLauncher
    {
        internal int Starts;
        internal Thread? Prepared;
        public void Prepare(BenchOwnedWorkKind kind) => prepare?.Invoke(kind);
        public void Start(BenchOwnedWorkKind kind, Thread thread)
        { Prepared = thread; _ = Interlocked.Increment(ref Starts); if (start is null) thread.UnsafeStart(); else start(thread); }
    }
    [Theory]
    [InlineData(0, false)]
    [InlineData(0, true)]
    [InlineData(1, false)]
    [InlineData(1, true)]
    [InlineData(2, false)]
    [InlineData(2, true)]
    [InlineData(3, false)]
    [InlineData(3, true)]
    [InlineData(4, false)]
    [InlineData(4, true)]
    [InlineData(5, false)]
    [InlineData(5, true)]
    public async Task Every_finite_role_retains_preparation_or_launch_rejection_with_zero_body_entry(int role, bool preparing)
    {
        var key = new object(); var failure = new IOException("owned handoff rejection"); var bodies = 0; var publications = 0;
        var launcher = new Launcher(preparing ? _ => throw failure : null, _ => throw failure);
        var operation = new BenchOwnedOperation(key, (BenchOwnedWorkKind)role,
            unused => { _ = Interlocked.Increment(ref bodies); return Task.CompletedTask; },
            (unused, error) =>
            {
                Assert.Same(failure, error); _ = Interlocked.Increment(ref publications);
                Assert.True(BenchSafetyCoordinator.DeniesOrdinaryAuthority);
                Assert.False(BenchCallOrigin.CanReportRetirement(new object()));
                _ = Assert.Throws<InvalidOperationException>(BenchSafetyCoordinator.EnsureCanWait);
            }, BenchOriginKind.Teardown, launcher: launcher);
        operation.Start(key); var receipt = await operation.Completion.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(BenchOwnedHandoffState.Rejected, receipt.Handoff); Assert.False(receipt.BodyEntered);
        Assert.Same(failure, receipt.LauncherFailure); Assert.Equal(preparing ? failure : null, receipt.PreparationFailure);
        Assert.Null(receipt.PublicationFailure); Assert.Equal(preparing ? 0 : 1, launcher.Starts);
        Assert.Equal(0, bodies); Assert.Equal(1, publications);
        _ = Assert.Throws<InvalidOperationException>(() => operation.Start(key));
    }
    [Fact]
    public async Task A_thread_started_after_caller_rejection_cannot_enter_the_body()
    {
        var key = new object(); var failure = new IOException("reject before entry"); var bodies = 0;
        var launcher = new Launcher(start: _ => throw failure);
        var operation = new BenchOwnedOperation(key, BenchOwnedWorkKind.Adapter,
            unused => { _ = Interlocked.Increment(ref bodies); return Task.CompletedTask; }, (_, _) => { }, BenchOriginKind.SafetyCallback, launcher: launcher);
        operation.Start(key); _ = await operation.Completion.WaitAsync(TimeSpan.FromSeconds(5));
        launcher.Prepared!.UnsafeStart(); Assert.True(launcher.Prepared.Join(TimeSpan.FromSeconds(5)));
        Assert.Equal(0, bodies); Assert.Equal(BenchOwnedHandoffState.Rejected, operation.Current.Handoff);
    }
    [Fact]
    public async Task Worker_claim_then_launch_error_retains_held_work_without_caller_failure_publication()
    {
        var key = new object(); var failure = new IOException("launcher after claim"); var finish = Signal();
        using var entered = new ManualResetEventSlim(); var bodies = 0; var failures = 0;
        var launcher = new Launcher(start: thread =>
        {
            thread.UnsafeStart(); Assert.True(entered.Wait(TimeSpan.FromSeconds(5))); throw failure;
        });
        var operation = new BenchOwnedOperation(key, BenchOwnedWorkKind.Control,
            unused => { _ = Interlocked.Increment(ref bodies); entered.Set(); return finish.Task; },
            (_, _) => { _ = Interlocked.Increment(ref failures); }, BenchOriginKind.StopControl, launcher: launcher);
        operation.Start(key);
        try
        {
            Assert.Equal(BenchOwnedHandoffState.WorkerOwned, operation.Current.Handoff);
            Assert.Same(failure, operation.Current.LauncherFailure); Assert.False(operation.Completion.IsCompleted);
        }
        finally { _ = finish.TrySetResult(); }
        _ = await operation.Completion.WaitAsync(TimeSpan.FromSeconds(5)); Assert.Equal(1, bodies); Assert.Equal(0, failures);
    }
    [Fact]
    public async Task A_launch_error_after_actual_worker_completion_is_a_separate_live_fact()
    {
        var key = new object(); var failure = new IOException("late launcher"); var bodies = 0; var failures = 0;
        BenchOwnedOperation? operation = null;
        var launcher = new Launcher(start: thread =>
        {
            thread.UnsafeStart(); Assert.True(SpinWait.SpinUntil(() => operation!.Completion.IsCompleted, TimeSpan.FromSeconds(5)));
            throw failure;
        });
        operation = new(key, BenchOwnedWorkKind.Adapter,
            unused => { _ = Interlocked.Increment(ref bodies); return Task.CompletedTask; },
            (_, _) => { _ = Interlocked.Increment(ref failures); }, BenchOriginKind.SafetyCallback, launcher: launcher);
        operation.Start(key); var earlierReceipt = await operation.Completion;
        Assert.Null(earlierReceipt.LauncherFailure); Assert.Same(failure, operation.Current.LauncherFailure);
        Assert.Equal(BenchOwnedHandoffState.WorkerOwned, earlierReceipt.Handoff); Assert.Equal(1, bodies); Assert.Equal(0, failures);
    }
    [Fact]
    public async Task A_real_suspended_body_fault_is_retained_without_inherited_authority()
    {
        var key = new object(); var ambient = new AsyncLocal<object?> { Value = new object() };
        var finish = Signal(); var failure = new IOException("after actual suspension"); var failures = 0;
        async Task Body(BenchOwnedOperation operation)
        {
            Assert.Null(ambient.Value); Assert.True(BenchSafetyCoordinator.DeniesOrdinaryAuthority);
            operation.RecordActualEntry(key); operation.RetainActualTask(key, finish.Task); operation.RecordActualReturn(key, null);
            await finish.Task.ConfigureAwait(false); throw failure;
        }
        var owned = new BenchOwnedOperation(key, BenchOwnedWorkKind.Participant, Body,
            (unused, error) => { Assert.Same(failure, error); _ = Interlocked.Increment(ref failures); }, BenchOriginKind.SafetyCallback);
        owned.Start(key);
        try
        {
            // The async body has returned its pending Task, so its await has
            // actually suspended before the harness releases the prerequisite.
            Assert.True(SpinWait.SpinUntil(() => owned.Current.BodyReturned, TimeSpan.FromSeconds(5)));
            Assert.True(owned.Current.ActualTaskPending); Assert.False(owned.Completion.IsCompleted);
        }
        finally { _ = finish.TrySetResult(); ambient.Value = null; }
        var receipt = await owned.Completion.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Same(failure, receipt.SupervisorFailure); Assert.False(receipt.BodyTaskPending);
        Assert.False(receipt.ActualTaskPending); Assert.Equal(1, failures);
    }
    private sealed class FailedAttachment : IValueTaskSource
    {
        internal readonly IOException Failure = new("continuation attachment failed after registration");
        internal int Registrations, Results;
        private Action<object?>? _continuation;
        private object? _state;
        public ValueTaskSourceStatus GetStatus(short token) => ValueTaskSourceStatus.Pending;
        public void OnCompleted(Action<object?> continuation, object? state, short token, ValueTaskSourceOnCompletedFlags flags)
        { _continuation = continuation; _state = state; Registrations++; throw Failure; }
        public void GetResult(short token) { Results++; throw new InvalidOperationException("Disposal never completed."); }
        internal bool HasRegisteredContinuation => _continuation is not null && _state is not null;
    }
    [Fact]
    public async Task Raw_disposal_survives_indeterminate_attachment_without_second_consumption()
    {
        var key = new object(); var source = new FailedAttachment(); var failures = 0;
        var operation = new BenchOwnedOperation(key, BenchOwnedWorkKind.TargetRelease, owned =>
        {
            owned.RecordActualEntry(key);
            owned.RetainRawValueTask(key, new ValueTask(source, 0));
            owned.RecordActualReturn(key, null);
            try { return owned.AttachRetainedValueTask(key); }
            catch
            {
                _ = Assert.Throws<InvalidOperationException>(() => { _ = owned.AttachRetainedValueTask(key); });
                throw;
            }
        }, (unused, error) => { Assert.Same(source.Failure, error); _ = Interlocked.Increment(ref failures); }, BenchOriginKind.Teardown);
        operation.Start(key); var receipt = await operation.Completion.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(receipt.RawValueTaskRetained); Assert.True(receipt.AttachmentAttempted);
        Assert.Same(source.Failure, receipt.AttachmentFailure); Assert.True(receipt.ActualEntered); Assert.True(receipt.ActualReturned);
        Assert.True(source.HasRegisteredContinuation); Assert.Equal(1, source.Registrations); Assert.Equal(0, source.Results);
        _ = Assert.Throws<InvalidOperationException>(() => { _ = operation.AttachRetainedValueTask(key); });
        Assert.Equal(1, source.Registrations); Assert.Equal(1, failures);
        var sibling = new BenchOwnedOperation(key, BenchOwnedWorkKind.Adapter, _ => Task.CompletedTask,
            (_, _) => Assert.Fail("Independent sibling must not fail."), BenchOriginKind.SafetyCallback);
        sibling.Start(key); Assert.Null((await sibling.Completion.WaitAsync(TimeSpan.FromSeconds(5))).SupervisorFailure);
    }
    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public async Task Actual_work_remains_owned_after_a_distinct_body_returns_or_fails(int bodyMode)
    {
        var key = new object(); var first = Signal(); var second = Signal();
        var actual = Task.WhenAll(first.Task, second.Task);
        var supervisorFailure = new IOException("body supervision"); var actualOne = new IOException("actual one"); var actualTwo = new IOException("actual two");
        Exception? published = null;
        var operation = new BenchOwnedOperation(key, BenchOwnedWorkKind.TargetRelease, owned =>
        {
            owned.RecordActualEntry(key); owned.RetainActualTask(key, actual); owned.RecordActualReturn(key, null);
            if (bodyMode == 1) throw supervisorFailure;
            return bodyMode == 2 ? Task.FromException(supervisorFailure) : bodyMode == 3 ? actual : Task.CompletedTask;
        }, (unused, error) => published = error, BenchOriginKind.Teardown);
        operation.Start(key);
        try
        {
            Assert.True(SpinWait.SpinUntil(() => bodyMode == 1 ? operation.Current.SupervisorFailure is not null : operation.Current.BodyReturned, TimeSpan.FromSeconds(5)));
            Assert.True(operation.Current.ActualTaskPending); Assert.False(operation.Completion.IsCompleted);
            if (bodyMode is 1 or 2) Assert.True(SpinWait.SpinUntil(() => operation.Current.SupervisorFailure is not null, TimeSpan.FromSeconds(5)));
        }
        finally { _ = first.TrySetException(actualOne); _ = second.TrySetException(actualTwo); }
        var receipt = await operation.Completion.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.False(receipt.ActualTaskPending); Assert.False(receipt.BodyTaskPending);
        var both = Assert.IsType<AggregateException>(receipt.ActualTaskFailure).Flatten();
        Assert.Contains(actualOne, both.InnerExceptions); Assert.Contains(actualTwo, both.InnerExceptions);
        Assert.Same(bodyMode is 0 or 3 ? null : supervisorFailure, receipt.SupervisorFailure);
        Assert.Same(bodyMode is 0 or 3 ? receipt.ActualTaskFailure : supervisorFailure, published);
    }

    [Fact]
    public async Task Actual_facts_require_the_exact_live_phase_and_cannot_be_overwritten()
    {
        var key = new object(); var known = new IOException("known return");
        var operation = new BenchOwnedOperation(key, BenchOwnedWorkKind.Adapter, owned =>
        {
            _ = Assert.Throws<InvalidOperationException>(() => owned.RecordActualReturn(key, null));
            _ = Assert.Throws<InvalidOperationException>(() => owned.RetainActualTask(key, Task.CompletedTask));
            _ = Assert.Throws<InvalidOperationException>(() => owned.RetainRawValueTask(key, ValueTask.CompletedTask));
            owned.RecordActualEntry(key);
            _ = Assert.Throws<InvalidOperationException>(() => owned.RecordActualEntry(key));
            owned.RecordActualReturn(key, known);
            _ = Assert.Throws<InvalidOperationException>(() => owned.RecordActualReturn(key, null));
            return Task.CompletedTask;
        }, (_, _) => Assert.Fail("No supervisor failure expected."), BenchOriginKind.SafetyCallback);
        _ = Assert.Throws<InvalidOperationException>(() => operation.RecordActualEntry(key));
        _ = Assert.Throws<InvalidOperationException>(() => operation.RecordActualReturn(key, null));
        operation.Start(key); var receipt = await operation.Completion.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Same(known, receipt.ActualFailure); Assert.True(receipt.ActualReturned);
        _ = Assert.Throws<InvalidOperationException>(() => operation.RecordActualReturn(key, null));
        _ = Assert.Throws<InvalidOperationException>(() => operation.RetainActualTask(key, Task.CompletedTask));
    }
    private sealed class ProbeDisposable : IDisposable
    {
        internal int Calls;
        public void Dispose() => Calls++;
    }
    [Fact]
    public async Task Rejection_publication_cannot_deliver_callbacks_beneath_a_live_outer_origin()
    {
        var key = new object(); var rejection = new IOException("nested rejection"); using var cancellation = new CancellationTokenSource();
        var callbackCalls = 0; using var registration = cancellation.Token.Register(() => callbackCalls++); var resource = new ProbeDisposable();
        var inner = new BenchOwnedOperation(key, BenchOwnedWorkKind.Control, _ => Task.CompletedTask, (_, _) =>
        {
            _ = Assert.Throws<InvalidOperationException>(() => { using var ignored = BenchCallOrigin.EnterDelivery(); });
            _ = Assert.Throws<InvalidOperationException>(() => BenchCallOrigin.DeliverCancellation(cancellation));
            _ = Assert.Throws<InvalidOperationException>(() => BenchCallOrigin.DisposeResource(resource));
        }, BenchOriginKind.StopControl, launcher: new Launcher(start: _ => throw rejection));
        var outer = new BenchOwnedOperation(key, BenchOwnedWorkKind.Participant, _ => { inner.Start(key); return Task.CompletedTask; },
            (_, _) => Assert.Fail("Outer operation should progress."), BenchOriginKind.SafetyCallback);
        outer.Start(key); _ = await outer.Completion.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Null((await inner.Completion.WaitAsync(TimeSpan.FromSeconds(5))).PublicationFailure);
        Assert.Equal(0, callbackCalls); Assert.Equal(0, resource.Calls);
    }
    private sealed class DelayedSource(BenchSafetyCoordinator bench) : IValueTaskSource
    {
        internal readonly TaskCompletionSource Registered = Signal();
        private Action<object?>? _continuation;
        private object? _state;
        private int _done;
        internal int Results;
        public ValueTaskSourceStatus GetStatus(short token)
        {
            Assert.True(BenchSafetyCoordinator.DeniesOrdinaryAuthority);
            return Volatile.Read(ref _done) == 0 ? ValueTaskSourceStatus.Pending : ValueTaskSourceStatus.Succeeded;
        }
        public void OnCompleted(Action<object?> continuation, object? state, short token, ValueTaskSourceOnCompletedFlags flags)
        {
            Assert.True(BenchSafetyCoordinator.DeniesOrdinaryAuthority);
            _continuation = continuation; _state = state; Registered.SetResult();
        }
        public void GetResult(short token)
        {
            Results++;
            Assert.True(BenchSafetyCoordinator.DeniesOrdinaryAuthority);
            Assert.False(bench.TryEnter(BenchOperation.Run, out _, out _));
            _ = Assert.Throws<InvalidOperationException>(bench.RequestStop);
            Assert.Equal(1, Volatile.Read(ref _done));
        }
        internal void CompleteOnNeutralThread()
        {
            Assert.False(BenchSafetyCoordinator.DeniesOrdinaryAuthority);
            Volatile.Write(ref _done, 1); _continuation!(_state);
        }
    }
    [Fact]
    public async Task Delayed_disposal_GetResult_is_guarded_on_its_actual_neutral_delivery_thread()
    {
        var key = new object(); using var bench = new BenchSafetyCoordinator(new NoOpSafetyController()); var source = new DelayedSource(bench);
        var operation = new BenchOwnedOperation(key, BenchOwnedWorkKind.TargetRelease, owned =>
        {
            owned.RecordActualEntry(key); owned.RetainRawValueTask(key, new ValueTask(source, 0)); owned.RecordActualReturn(key, null);
            return owned.AttachRetainedValueTask(key);
        }, (_, _) => Assert.Fail("The actual disposal should complete."), BenchOriginKind.Teardown);
        operation.Start(key); await source.Registered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.False(operation.Completion.IsCompleted); Assert.True(operation.Current.ActualTaskPending);
        var thread = new Thread(source.CompleteOnNeutralThread) { IsBackground = true }; thread.UnsafeStart();
        var receipt = await operation.Completion.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Null(receipt.SupervisorFailure); Assert.Null(receipt.ActualTaskFailure); Assert.Null(receipt.AttachmentFailure);
        Assert.False(receipt.ActualTaskPending); Assert.Equal(1, source.Results);
        Assert.True(bench.TryEnter(BenchOperation.Run, out var independent, out _)); independent!.Dispose();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Retained_raw_disposal_without_attachment_is_explicitly_unresolved_and_cannot_be_replaced(bool bodyThrows)
    {
        var key = new object(); var source = new FailedAttachment(); var bodyFailure = new IOException("before attachment");
        var operation = new BenchOwnedOperation(key, BenchOwnedWorkKind.TargetRelease, owned =>
        {
            owned.RecordActualEntry(key); owned.RetainRawValueTask(key, new ValueTask(source, 0)); owned.RecordActualReturn(key, null);
            _ = Assert.Throws<InvalidOperationException>(() => owned.RetainActualTask(key, Task.CompletedTask));
            if (bodyThrows) throw bodyFailure;
            return Task.CompletedTask;
        }, (_, _) => { }, BenchOriginKind.Teardown);
        operation.Start(key); var receipt = await operation.Completion.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(receipt.AdoptionClosed); Assert.True(receipt.ReturnedOwnershipUnresolved);
        Assert.False(receipt.AttachmentAttempted); Assert.NotNull(receipt.AttachmentFailure);
        Assert.Equal(0, source.Registrations); Assert.Equal(0, source.Results);
        if (bodyThrows) Assert.Same(bodyFailure, receipt.SupervisorFailure);
    }
    [Fact]
    public async Task A_captured_body_context_cannot_publish_after_the_owned_adoption_cut()
    {
        var key = new object(); var held = Signal(); ExecutionContext? captured = null;
        var operation = new BenchOwnedOperation(key, BenchOwnedWorkKind.Control, owned =>
        {
            owned.RecordActualEntry(key); owned.RetainActualTask(key, held.Task); captured = ExecutionContext.Capture();
            return Task.CompletedTask; // Deliberately omit the actual invocation's return fact.
        }, (_, _) => { }, BenchOriginKind.StopControl);
        operation.Start(key);
        try
        {
            Assert.True(SpinWait.SpinUntil(() => operation.Current.AdoptionClosed, TimeSpan.FromSeconds(5)));
            Assert.False(operation.Completion.IsCompleted); Assert.NotNull(captured);
            ExecutionContext.Run(captured, unused =>
            {
                _ = Assert.Throws<InvalidOperationException>(() => operation.RecordActualReturn(key, null));
                _ = Assert.Throws<InvalidOperationException>(() => operation.RetainRawValueTask(key, ValueTask.CompletedTask));
            }, null);
        }
        finally { _ = held.TrySetResult(); }
        var receipt = await operation.Completion.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(receipt.ReturnedOwnershipUnresolved); Assert.False(receipt.ActualReturned); Assert.NotNull(receipt.SupervisorFailure);
    }
    private sealed class DescendantSource(BenchSafetyCoordinator bench, bool rejectRegistration) : IValueTaskSource, IDisposable
    {
        internal readonly IOException RegistrationFailure = new("registered before failure");
        internal readonly TaskCompletionSource Registered = Signal();
        internal readonly TaskCompletionSource DescendantEntered = Signal();
        internal readonly TaskCompletionSource DescendantFinish = Signal();
        internal readonly ManualResetEventSlim ReturnGetResult = new();
        internal ExecutionContext? Captured;
        internal Task? Descendant;
        private Action<object?>? _continuation; private object? _state;
        public ValueTaskSourceStatus GetStatus(short token) => ValueTaskSourceStatus.Pending;
        public void OnCompleted(Action<object?> continuation, object? state, short token, ValueTaskSourceOnCompletedFlags flags)
        { _continuation = continuation; _state = state; Registered.SetResult(); if (rejectRegistration) throw RegistrationFailure; }
        private void CheckDenied()
        {
            Assert.True(BenchSafetyCoordinator.DeniesOrdinaryAuthority);
            Assert.False(bench.TryEnter(BenchOperation.Run, out _, out _));
            _ = Assert.Throws<InvalidOperationException>(bench.RequestStop);
        }
        public void GetResult(short token)
        {
            CheckDenied(); Captured = ExecutionContext.Capture();
            Descendant = Task.Run(async () =>
            {
                CheckDenied(); DescendantEntered.SetResult();
                await DescendantFinish.Task.ConfigureAwait(false); CheckDenied();
            });
            Assert.True(ReturnGetResult.Wait(TimeSpan.FromSeconds(5)));
        }
        internal void Deliver()
        { Assert.False(BenchSafetyCoordinator.DeniesOrdinaryAuthority); _continuation!(_state); }
        internal void CheckCapturedDenial()
        { Assert.NotNull(Captured); ExecutionContext.Run(Captured, unused => CheckDenied(), null); }
        public void Dispose() { ReturnGetResult.Set(); _ = DescendantFinish.TrySetResult(); ReturnGetResult.Dispose(); }
    }
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Actual_neutral_GetResult_preserves_denial_in_live_and_stale_descendants_even_after_attachment_failed(bool rejectRegistration)
    {
        var key = new object(); using var bench = new BenchSafetyCoordinator(new NoOpSafetyController());
        using var source = new DescendantSource(bench, rejectRegistration);
        var operation = new BenchOwnedOperation(key, BenchOwnedWorkKind.TargetRelease, owned =>
        {
            owned.RecordActualEntry(key); owned.RetainRawValueTask(key, new ValueTask(source, 0)); owned.RecordActualReturn(key, null);
            return owned.AttachRetainedValueTask(key);
        }, (_, _) => { }, BenchOriginKind.Teardown);
        operation.Start(key); await source.Registered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        if (rejectRegistration)
        {
            var early = await operation.Completion.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Same(source.RegistrationFailure, early.AttachmentFailure); Assert.True(early.ReturnedOwnershipUnresolved);
        }
        var delivered = Signal();
        var thread = new Thread(() =>
        {
            try { source.Deliver(); _ = delivered.TrySetResult(); }
            catch (Exception error) { _ = delivered.TrySetException(error); }
        })
        { IsBackground = true }; thread.UnsafeStart();
        try
        {
            await source.DescendantEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.False(delivered.Task.IsCompleted); Assert.True(operation.Current.ActualTaskPending);
            source.ReturnGetResult.Set(); await delivered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            source.CheckCapturedDenial(); source.DescendantFinish.SetResult();
            Assert.NotNull(source.Descendant); await source.Descendant.WaitAsync(TimeSpan.FromSeconds(5));
            var receipt = await operation.Completion.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.True(operation.Current.RawConsumptionEntered); Assert.False(operation.Current.ActualTaskPending);
            if (!rejectRegistration)
            {
                Assert.Null(receipt.SupervisorFailure);
            }
            else { Assert.True(receipt.ReturnedOwnershipUnresolved); Assert.True(operation.Current.ReturnedOwnershipUnresolved); }
        }
        finally { source.ReturnGetResult.Set(); _ = source.DescendantFinish.TrySetResult(); }
        Assert.True(bench.TryEnter(BenchOperation.Run, out var independent, out _)); independent!.Dispose();
    }

    private sealed class InlineThenFailedRegistration : IValueTaskSource
    {
        internal readonly IOException Failure = new("inline completion then registration throw");
        internal int Results;
        public ValueTaskSourceStatus GetStatus(short token) => ValueTaskSourceStatus.Pending;
        public void OnCompleted(Action<object?> continuation, object? state, short token, ValueTaskSourceOnCompletedFlags flags)
        { continuation(state); throw Failure; }
        public void GetResult(short token) { Results++; Assert.True(BenchSafetyCoordinator.DeniesOrdinaryAuthority); }
    }
    [Fact]
    public async Task Registration_failure_remains_unresolved_when_the_source_completes_inline_before_throwing()
    {
        var key = new object(); var source = new InlineThenFailedRegistration();
        var operation = new BenchOwnedOperation(key, BenchOwnedWorkKind.TargetRelease, owned =>
        {
            owned.RecordActualEntry(key); owned.RetainRawValueTask(key, new ValueTask(source, 0)); owned.RecordActualReturn(key, null);
            return owned.AttachRetainedValueTask(key);
        }, (_, _) => { }, BenchOriginKind.Teardown);
        operation.Start(key); var receipt = await operation.Completion.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(receipt.RawConsumptionEntered); Assert.False(receipt.ActualTaskPending); Assert.Equal(1, source.Results);
        Assert.Same(source.Failure, receipt.AttachmentFailure);
        Assert.True(receipt.ReturnedOwnershipUnresolved); Assert.True(operation.Current.ReturnedOwnershipUnresolved);
    }
    [Fact]
    public async Task A_flowed_descendant_cannot_start_source_registration_outside_the_synchronous_invocation()
    {
        var key = new object(); var source = new FailedAttachment(); var checkedChild = Signal(); Task? child = null;
        var operation = new BenchOwnedOperation(key, BenchOwnedWorkKind.TargetRelease, owned =>
        {
            owned.RecordActualEntry(key); owned.RetainRawValueTask(key, new ValueTask(source, 0)); owned.RecordActualReturn(key, null);
            child = Task.Run(() =>
            {
                Assert.False(owned.Current.AdoptionClosed);
                _ = Assert.Throws<InvalidOperationException>(() => { _ = owned.AttachRetainedValueTask(key); }); checkedChild.SetResult();
            });
            // Hold this actual body until the descendant has attempted attach.
            Assert.True(SpinWait.SpinUntil(() => checkedChild.Task.IsCompleted, TimeSpan.FromSeconds(5)));
            return Task.CompletedTask;
        }, (_, _) => { }, BenchOriginKind.Teardown);
        operation.Start(key); var receipt = await operation.Completion.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.NotNull(child); await child.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.False(receipt.AttachmentAttempted); Assert.True(receipt.ReturnedOwnershipUnresolved); Assert.Equal(0, source.Registrations);
    }
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_shared_canceled_task_is_one_actual_outcome_without_an_independent_supervisor_failure(bool asyncCancellation)
    {
        var key = new object(); using var stop = new CancellationTokenSource(); stop.Cancel();
        var original = new OperationCanceledException("actual async cancellation", stop.Token);
        async Task CanceledAsync() { await Task.Yield(); throw original; }
        var actual = asyncCancellation ? CanceledAsync() : Task.FromCanceled(stop.Token);
        var operation = new BenchOwnedOperation(key, BenchOwnedWorkKind.Control, owned =>
        {
            owned.RecordActualEntry(key); owned.RetainActualTask(key, actual); owned.RecordActualReturn(key, null); return actual;
        }, (_, _) => { }, BenchOriginKind.StopControl);
        operation.Start(key); var receipt = await operation.Completion.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(actual.IsCanceled); Assert.Null(receipt.SupervisorFailure); Assert.Null(receipt.BodyTaskFailure);
        _ = Assert.IsAssignableFrom<OperationCanceledException>(receipt.ActualTaskFailure);
        if (asyncCancellation) Assert.Same(original, receipt.ActualTaskFailure);
    }

    [Fact]
    public async Task Private_observer_registration_restores_ingress_flow_before_handoff_and_drops_caller_context_on_resume()
    {
        var ambient = new AsyncLocal<object?> { Value = new object() }; var callerValue = ambient.Value;
        var held = Signal(); var marker = new BenchCallOrigin(BenchOriginKind.Teardown); ExecutionContext? captured = null;
        async Task Observe()
        {
            await held.Task.ConfigureAwait(false);
            using var publication = BenchCallOrigin.EnterPublication(); using var flowed = marker.EnterFlowed();
            try
            {
                Assert.Null(ambient.Value); Assert.True(BenchSafetyCoordinator.DeniesOrdinaryAuthority);
                captured = ExecutionContext.Capture();
            }
            finally { marker.Retire(); }
        }
        var observer = BenchCallOrigin.PrepareObserver(Observe);
        Assert.False(ExecutionContext.IsFlowSuppressed()); Assert.Same(callerValue, ambient.Value);
        held.SetResult(); await observer.WaitAsync(TimeSpan.FromSeconds(5)); Assert.NotNull(captured);
        ExecutionContext.Run(captured, unused => Assert.True(BenchSafetyCoordinator.DeniesOrdinaryAuthority), null);
        Assert.False(BenchSafetyCoordinator.DeniesOrdinaryAuthority); Assert.Same(callerValue, ambient.Value); ambient.Value = null;
    }

}
