using System.Reflection;
using HardwareTest.Core.Engine;
using HardwareTest.Core.Hardware;
using HardwareTest.Core.Hardware.Safety;
using Xunit;

namespace HardwareTest.Tests.Hardware.Safety;

public sealed class BenchMapHandoffTests
{
    private static TaskCompletionSource Signal() => new(TaskCreationOptions.RunContinuationsAsynchronously);
    private sealed class Adapter(Action callback) : ISafetyController
    {
        public bool IsArmed => true;
        public string StatusText => "synthetic map fixture";
        public IReadOnlyList<string> Channels => [];
        public void SafeIdle() => callback();
    }
    private sealed class Launcher(BenchOwnedWorkKind target, Exception? preparation = null, Exception? rejection = null,
        Action<Thread>? start = null, Action? beforeEntry = null, Action? beforeExit = null, Action? beforePage = null,
        Action? afterPage = null, Action<BenchPageResource>? policyExit = null, Action? beforeRegistration = null,
        Action? beforePublication = null, Action<BenchPageResource>? policyEntry = null) : IBenchOwnedThreadLauncher
    {
        public void Prepare(BenchOwnedWorkKind kind) { if (kind == target && preparation is not null) throw preparation; }
        public void Start(BenchOwnedWorkKind kind, Thread thread)
        {
            if (kind == target)
            { if (rejection is not null) throw rejection; if (start is not null) { start(thread); return; } }
            thread.UnsafeStart();
        }
        public void BeforeObserverRegistration(BenchOwnedWorkKind kind) { if (kind == target) beforeRegistration?.Invoke(); }
        public void BeforeObservationPublication(BenchOwnedWorkKind kind) { if (kind == target) beforePublication?.Invoke(); }
        public void BeforePagePolicyEntry(BenchPageResource resource) => policyEntry?.Invoke(resource);
        public void BeforeObserverEntry(BenchOwnedWorkKind kind) { if (kind == target) beforeEntry?.Invoke(); }
        public void BeforeObserverExit(BenchOwnedWorkKind kind) { if (kind == target) beforeExit?.Invoke(); }
        public void BeforePageRetirementRequest() => beforePage?.Invoke();
        public void AfterPageRetirementRequest() => afterPage?.Invoke();
        public void BeforePagePolicyExit(BenchPageResource resource) => policyExit?.Invoke(resource);
    }
    private static BenchEpochWriter Writer(BenchSafetyCoordinator owner)
        => (BenchEpochWriter)typeof(BenchSafetyCoordinator).GetField("_writer", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(owner)!;
    private static object Attempt(BenchSafetyCoordinator owner)
        => typeof(BenchSafetyCoordinator).GetField("_stopping", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(owner)!;
    [Theory]
    [InlineData(0, false)]
    [InlineData(0, true)]
    [InlineData(1, false)]
    [InlineData(1, true)]
    public async Task Map_roles_reject_preparation_or_start_without_actual_entry_and_preserve_first_actual_emergency(int role, bool preparing)
    {
        var kind = role == 0 ? BenchOwnedWorkKind.MapSupervisor : BenchOwnedWorkKind.MapRelease;
        var error = new IOException("map handoff rejection"); var adapterCalls = 0;
        var launcher = new Launcher(kind, preparation: preparing ? error : null, rejection: preparing ? null : error);
        using var owner = new BenchSafetyCoordinator(new Adapter(() => Interlocked.Increment(ref adapterCalls)), launcher);
        var request = owner.RequestShutdown(); var map = await request.Map.Completion.WaitAsync(TimeSpan.FromSeconds(5));
        var work = await (role == 0 ? request.Map.Work! : request.Map.PageWork!).Completion.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(BenchOwnedHandoffState.Rejected, work.Handoff); Assert.False(work.ActualEntered);
        Assert.Same(error, preparing ? work.PreparationFailure : work.LauncherFailure);
        if (role == 0)
        {
            Assert.Equal(BenchMapRetirementState.SupervisionFailed, map.State); Assert.Same(error, map.SupervisionFailure);
            Assert.False(request.Map.LiveFacts!.Value.PageRequested); Assert.Equal(BenchOwnedHandoffState.Prepared, request.Map.PageWork!.Current.Handoff);
        }
        else
        {
            Assert.True(request.Map.LiveFacts!.Value.PageRequested); Assert.False(map.Page!.Value.OwnershipConfirmed);
            Assert.All(map.Page.Value.Resources!, resource => Assert.False(resource.NativeEntered));
        }
        var frozen = await request.SettlementCompletion.WaitAsync(TimeSpan.FromSeconds(5)); Assert.Equal(BenchOwnershipSettlement.Unresolved, frozen.Ownership);
        var emergency = owner.RequestStop(); Assert.Equal(BenchEmergencyOutcome.Invoked, (await emergency.AdapterCompletion.WaitAsync(TimeSpan.FromSeconds(5))).Outcome);
        Assert.Equal(1, adapterCalls); Assert.Equal(SafetyStopDisposition.RefusedQuarantined, owner.RequestStop().Disposition);
    }
    [Fact]
    public async Task Close_failure_before_page_request_settles_without_waiting_for_a_dormant_page_task()
    {
        var error = new IOException("writer before page request");
        using var owner = new BenchSafetyCoordinator(new NoOpSafetyController(), new Launcher(BenchOwnedWorkKind.MapSupervisor, beforePage: () => throw error));
        var request = owner.RequestShutdown(); var map = await request.Map.Completion.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(BenchMapRetirementState.SupervisionFailed, map.State); Assert.Same(error, map.CloseFailure);
        Assert.False(request.Map.LiveFacts!.Value.PageRequested); Assert.False(request.Map.LiveFacts.Value.PageWorkJoined);
        Assert.Equal(BenchPageReleaseStage.NotRequested, Writer(owner).ReleaseStage); Assert.Null(request.Map.PageCompletion);
        Assert.False(request.Map.LiveFacts.Value.PageProjectionPending); Assert.False(request.Map.PageWork!.Completion.IsCompleted);
        Assert.True(request.Map.Work!.Completion.IsCompleted); Assert.Equal(BenchOwnershipSettlement.Unresolved, (await request.SettlementCompletion.WaitAsync(TimeSpan.FromSeconds(5))).Ownership);
    }
    [Fact]
    public async Task Close_failure_after_page_request_retains_actual_pinned_page_lifetime_until_it_finishes()
    {
        var error = new IOException("writer after real page producer"); var adapterCalls = 0;
        using var owner = new BenchSafetyCoordinator(new Adapter(() => Interlocked.Increment(ref adapterCalls)),
            new Launcher(BenchOwnedWorkKind.MapSupervisor, afterPage: () => throw error));
        var export = Writer(owner).RetainLifetime(); var request = owner.RequestShutdown();
        try
        {
            Assert.True(SpinWait.SpinUntil(() => request.Map.Current.CloseFailure is not null, TimeSpan.FromSeconds(5)));
            Assert.Same(error, request.Map.Current.CloseFailure); Assert.True(request.Map.LiveFacts!.Value.PageRequested);
            Assert.False(request.Map.Completion.IsCompleted); Assert.False(request.Map.PageWork!.Completion.IsCompleted);
            Assert.False(request.Map.PageWork.Current.ActualEntered); Assert.False(request.Map.Work!.Completion.IsCompleted);
            var emergency = owner.RequestStop(); Assert.Equal(BenchEmergencyOutcome.Invoked, (await emergency.AdapterCompletion.WaitAsync(TimeSpan.FromSeconds(5))).Outcome);
            Assert.Equal(1, adapterCalls);
            Assert.Equal(SafetyStopDisposition.RefusedQuarantined, owner.RequestStop().Disposition);
            var early = await request.SettlementCompletion.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(BenchMapRetirementState.Pending, early.MapAtSettlement.State); Assert.False(request.Map.Completion.IsCompleted);
            export.Dispose();
            var map = await request.Map.Completion.WaitAsync(TimeSpan.FromSeconds(5)); Assert.Same(error, map.CloseFailure);
            Assert.True(map.Page!.Value.OwnershipConfirmed); Assert.True(map.WorkFacts!.Value.PageWorkJoined);
            Assert.Equal(BenchOwnershipSettlement.Unresolved, (await request.SettlementCompletion.WaitAsync(TimeSpan.FromSeconds(5))).Ownership);
        }
        finally { export.Dispose(); }
    }
    [Fact]
    public async Task Normal_reopen_closes_only_unused_map_supervisor_and_preserves_live_page()
    {
        using var owner = new BenchSafetyCoordinator(new NoOpSafetyController()); var request = owner.RequestStop();
        Assert.True((await request.DrainCompletion.WaitAsync(TimeSpan.FromSeconds(5))).AdmissionReopened);
        Assert.Equal(BenchMapRetirementState.NotApplicable, request.Map.Current.State);
        Assert.Equal(BenchOwnedHandoffState.NotStarted, (await request.Map.Work!.Completion.WaitAsync(TimeSpan.FromSeconds(5))).Handoff);
        Assert.False(request.Map.LiveFacts!.Value.PageRequested); Assert.False(request.Map.LiveFacts.Value.PageProjectionPending);
        Assert.Null(request.Map.PageCompletion); Assert.Equal(BenchOwnedHandoffState.Prepared, request.Map.PageWork!.Current.Handoff);
    }
    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public async Task Positive_map_completion_waits_for_actual_role_work_after_native_wrappers_finish(int role)
    {
        var kind = role == 0 ? BenchOwnedWorkKind.MapSupervisor : BenchOwnedWorkKind.MapRelease;
        var tail = Signal(); BenchSafetyCoordinator? owner = null;
        var launcher = new Launcher(kind, start: thread =>
        {
            var flags = BindingFlags.Instance | BindingFlags.NonPublic;
            var work = role == 0 ? (BenchOwnedOperation)Attempt(owner!).GetType().GetField("MapWork", flags)!.GetValue(Attempt(owner!))!
                : (BenchOwnedOperation)typeof(BenchEpochPage).GetField("_releaseWork", flags)!.GetValue(typeof(BenchEpochWriter).GetField("_page", flags)!.GetValue(Writer(owner!)))!;
            var field = typeof(BenchOwnedOperation).GetField("_body", flags)!; var original = (Func<BenchOwnedOperation, Task>)field.GetValue(work)!;
            field.SetValue(work, (Func<BenchOwnedOperation, Task>)(operation => Task.WhenAll(original(operation), tail.Task))); thread.UnsafeStart();
        });
        owner = new(new NoOpSafetyController(), launcher);
        using (owner)
        {
            var request = owner.RequestShutdown(); var work = role == 0 ? request.Map.Work! : request.Map.PageWork!;
            try
            {
                Assert.True(SpinWait.SpinUntil(() => work.Current.ActualReturned, TimeSpan.FromSeconds(5)));
                if (role == 0)
                {
                    var actualPage = Assert.IsType<BenchCompletion<BenchPageRetirement>>(request.Map.PageCompletion);
                    Assert.True((await actualPage.WaitAsync(TimeSpan.FromSeconds(5))).OwnershipConfirmed);
                }
                Assert.False(work.Completion.IsCompleted); Assert.False(request.Map.Completion.IsCompleted); Assert.False(request.DrainCompletion.IsCompleted);
                tail.SetResult(); Assert.True((await request.Map.Completion.WaitAsync(TimeSpan.FromSeconds(5))).Page!.Value.OwnershipConfirmed);
                Assert.Equal(BenchOwnershipSettlement.Drained, (await request.DrainCompletion.WaitAsync(TimeSpan.FromSeconds(5))).Ownership);
            }
            finally { _ = tail.TrySetResult(); }
        }
    }
    [Theory]
    [InlineData(0, false)]
    [InlineData(0, true)]
    [InlineData(1, false)]
    [InlineData(1, true)]
    public async Task Actual_map_observer_finalization_is_joined_and_a_fault_blocks_positive_seal(int role, bool failExit)
    {
        var kind = role == 0 ? BenchOwnedWorkKind.MapSupervisor : BenchOwnedWorkKind.MapRelease;
        var entered = Signal(); using var allowExit = new ManualResetEventSlim(); var error = new IOException("map observer finalization");
        var launcher = new Launcher(kind, beforeExit: () => { entered.SetResult(); Assert.True(allowExit.Wait(TimeSpan.FromSeconds(5))); if (failExit) throw error; });
        using var owner = new BenchSafetyCoordinator(new NoOpSafetyController(), launcher); var request = owner.RequestShutdown();
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5)); Assert.False(request.Map.Completion.IsCompleted); Assert.False(request.DrainCompletion.IsCompleted);
            Assert.True((role == 0 ? request.Map.Work! : request.Map.PageWork!).Completion.IsCompleted); allowExit.Set();
            var map = await request.Map.Completion.WaitAsync(TimeSpan.FromSeconds(5));
            var result = await request.SettlementCompletion.WaitAsync(TimeSpan.FromSeconds(5));
            if (failExit)
            {
                Assert.Equal(BenchOwnershipSettlement.Unresolved, result.Ownership);
                if (role == 0) Assert.Same(error, map.WorkFacts!.Value.FinalizationFailure); else Assert.Same(error, map.Page!.Value.FinalizationFailure);
            }
            else { Assert.Equal(BenchOwnershipSettlement.Drained, result.Ownership); Assert.True(map.Page!.Value.OwnershipConfirmed); }
        }
        finally { allowExit.Set(); }
    }
    private sealed class Policy(Exception policyFailure) : IBenchPageRelease
    {
        internal int Calls;
        public BenchPageReleaseReceipt Release(BenchPageReleaseOperation operation)
        { _ = Interlocked.Increment(ref Calls); var receipt = operation.Release(); if (operation.Resource == BenchPageResource.View) throw policyFailure; return receipt; }
    }
    [Fact]
    public async Task Native_policy_error_is_not_masked_by_delivery_finalization_and_other_wrappers_still_release()
    {
        var policyError = new IOException("actual policy"); var delivery = new IOException("delivery restoration phase"); var policy = new Policy(policyError);
        var launcher = new Launcher(BenchOwnedWorkKind.MapRelease, policyExit: resource => { if (resource == BenchPageResource.View) throw delivery; });
        using var page = BenchEpochPage.Create(out _, policy, launcher); page.Dispose();
        var result = await page.Retirement.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(result.WrapperDisposalsCompleted); Assert.False(result.OwnershipConfirmed); Assert.Same(policyError, Assert.Single(result.ReleaseFailures));
        var view = Assert.Single(result.Resources!, resource => resource.Resource == BenchPageResource.View);
        Assert.Same(policyError, view.PolicyFailure); Assert.Same(delivery, view.DeliveryFailure); Assert.True(view.NativeSucceeded);
        Assert.All(result.Resources!, resource => { Assert.True(resource.NativeReturned); Assert.True(resource.NativeSucceeded); }); Assert.Equal(result.Resources!.Count, policy.Calls);
    }
    private static BenchOwnedOperation RoleWork(BenchSafetyCoordinator owner, int role)
    {
        var flags = BindingFlags.Instance | BindingFlags.NonPublic;
        if (role == 0) { var attempt = Attempt(owner); return (BenchOwnedOperation)attempt.GetType().GetField("MapWork", flags)!.GetValue(attempt)!; }
        var page = typeof(BenchEpochWriter).GetField("_page", flags)!.GetValue(Writer(owner));
        return (BenchOwnedOperation)typeof(BenchEpochPage).GetField("_releaseWork", flags)!.GetValue(page)!;
    }
    [Theory]
    [InlineData(0, 0)]
    [InlineData(0, 1)]
    [InlineData(0, 2)]
    [InlineData(1, 0)]
    [InlineData(1, 1)]
    [InlineData(1, 2)]
    public async Task Map_observer_preflight_entry_or_publication_failure_has_a_finite_negative_result(int role, int phase)
    {
        var kind = role == 0 ? BenchOwnedWorkKind.MapSupervisor : BenchOwnedWorkKind.MapRelease;
        var error = new IOException("private map observer phase");
        var launcher = new Launcher(kind, beforeRegistration: () => { if (phase == 0) throw error; },
            beforeEntry: () => { if (phase == 1) throw error; }, beforePublication: () => { if (phase == 2) throw error; });
        using var owner = new BenchSafetyCoordinator(new NoOpSafetyController(), launcher); var request = owner.RequestShutdown();
        var map = await request.Map.Completion.WaitAsync(TimeSpan.FromSeconds(5));
        var work = role == 0 ? request.Map.Work! : request.Map.PageWork!;
        _ = await work.Completion.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(phase == 0 ? BenchOwnedHandoffState.NotStarted : BenchOwnedHandoffState.WorkerOwned, work.Current.Handoff);
        if (phase == 0) Assert.False(work.Current.ActualEntered);
        if (role == 0)
        {
            Assert.Same(error, map.SupervisionFailure);
        }
        else
        {
            var page = Assert.IsType<BenchPageRetirement>(map.Page);
            Assert.Same(error, phase == 2 ? page.ObservationPublicationFailure : page.ObserverFailure);
            Assert.False(page.OwnershipConfirmed);
        }
        Assert.Equal(BenchOwnershipSettlement.Unresolved, (await request.SettlementCompletion.WaitAsync(TimeSpan.FromSeconds(5))).Ownership);
    }
    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public async Task A_real_worker_can_fail_setup_before_actual_map_or_native_entry_without_becoming_a_launcher_rejection(int role)
    {
        var kind = role == 0 ? BenchOwnedWorkKind.MapSupervisor : BenchOwnedWorkKind.MapRelease;
        BenchSafetyCoordinator? owner = null;
        var launcher = new Launcher(kind, start: thread =>
        {
            var work = RoleWork(owner!, role); var field = typeof(BenchOwnedOperation).GetField("_body", BindingFlags.Instance | BindingFlags.NonPublic)!;
            var original = (Func<BenchOwnedOperation, Task>)field.GetValue(work)!;
            field.SetValue(work, (Func<BenchOwnedOperation, Task>)(operation => { using var publication = BenchCallOrigin.EnterPublication(); return original(operation); }));
            thread.UnsafeStart();
        });
        owner = new(new NoOpSafetyController(), launcher);
        using (owner)
        {
            var request = owner.RequestShutdown(); var map = await request.Map.Completion.WaitAsync(TimeSpan.FromSeconds(5));
            var work = (role == 0 ? request.Map.Work! : request.Map.PageWork!).Current;
            Assert.Equal(BenchOwnedHandoffState.WorkerOwned, work.Handoff); Assert.False(work.ActualEntered); Assert.NotNull(work.SupervisorFailure);
            Assert.Null(work.LauncherFailure); Assert.Equal(BenchOwnershipSettlement.Unresolved, (await request.SettlementCompletion.WaitAsync(TimeSpan.FromSeconds(5))).Ownership);
            if (role == 0) Assert.Same(work.SupervisorFailure, map.SupervisionFailure);
            else Assert.All(map.Page!.Value.Resources!, resource => Assert.False(resource.NativeEntered));
        }
    }
    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public async Task A_delayed_thread_after_rejected_handoff_cannot_enter_either_map_body(int role)
    {
        var kind = role == 0 ? BenchOwnedWorkKind.MapSupervisor : BenchOwnedWorkKind.MapRelease;
        var error = new IOException("reject then delayed thread"); Thread? delayed = null;
        var launcher = new Launcher(kind, start: thread => { delayed = thread; throw error; });
        using var owner = new BenchSafetyCoordinator(new NoOpSafetyController(), launcher); var request = owner.RequestShutdown();
        _ = await request.Map.Completion.WaitAsync(TimeSpan.FromSeconds(5)); var work = role == 0 ? request.Map.Work! : request.Map.PageWork!;
        Assert.Equal(BenchOwnedHandoffState.Rejected, work.Current.Handoff); Assert.NotNull(delayed);
        delayed.UnsafeStart(); Assert.True(delayed.Join(TimeSpan.FromSeconds(5)));
        Assert.False(work.Current.BodyEntered); Assert.False(work.Current.ActualEntered); Assert.Same(error, work.Current.LauncherFailure);
        Assert.Equal(BenchOwnershipSettlement.Unresolved, (await request.SettlementCompletion.WaitAsync(TimeSpan.FromSeconds(5))).Ownership);
    }
    [Theory]
    [InlineData(0, false)]
    [InlineData(0, true)]
    [InlineData(1, false)]
    [InlineData(1, true)]
    public async Task A_worker_winning_before_a_launcher_error_keeps_held_or_completed_actual_map_lifetime_owned(int role, bool finishedFirst)
    {
        var kind = role == 0 ? BenchOwnedWorkKind.MapSupervisor : BenchOwnedWorkKind.MapRelease;
        var tail = Signal(); var late = new IOException("late map launcher"); BenchSafetyCoordinator? owner = null;
        var launcher = new Launcher(kind, start: thread =>
        {
            var work = RoleWork(owner!, role);
            if (!finishedFirst)
            {
                var field = typeof(BenchOwnedOperation).GetField("_body", BindingFlags.Instance | BindingFlags.NonPublic)!;
                var original = (Func<BenchOwnedOperation, Task>)field.GetValue(work)!;
                field.SetValue(work, (Func<BenchOwnedOperation, Task>)(operation => Task.WhenAll(original(operation), tail.Task)));
            }
            thread.UnsafeStart();
            Assert.True(SpinWait.SpinUntil(() => finishedFirst ? work.Completion.IsCompleted : work.Current.ActualReturned, TimeSpan.FromSeconds(5)));
            throw late;
        });
        owner = new(new NoOpSafetyController(), launcher);
        using (owner)
        {
            var request = owner.RequestShutdown(); var work = role == 0 ? request.Map.Work! : request.Map.PageWork!;
            try
            {
                Assert.True(SpinWait.SpinUntil(() => work.Current.LauncherFailure is not null, TimeSpan.FromSeconds(5)));
                Assert.Same(late, work.Current.LauncherFailure); Assert.Equal(BenchOwnedHandoffState.WorkerOwned, work.Current.Handoff);
                if (!finishedFirst)
                {
                    Assert.False(work.Completion.IsCompleted); Assert.False(request.Map.Completion.IsCompleted); tail.SetResult();
                }
                var map = await request.Map.Completion.WaitAsync(TimeSpan.FromSeconds(5)); Assert.True(map.Page!.Value.OwnershipConfirmed);
                var terminal = await work.Completion.WaitAsync(TimeSpan.FromSeconds(5));
                if (finishedFirst) Assert.Null(terminal.LauncherFailure); else Assert.Same(late, terminal.LauncherFailure);
                Assert.Equal(BenchOwnershipSettlement.Drained, (await request.DrainCompletion.WaitAsync(TimeSpan.FromSeconds(5))).Ownership);
            }
            finally { _ = tail.TrySetResult(); }
        }
    }
    private sealed class FailedTarget(Exception error) : IBenchStopTarget
    {
        public BenchStopInitiation RequestStop(BenchStopContext context) => context.Initiated;
        public BenchTargetRelease ReleaseResources() => BenchTargetRelease.FromTask(Task.FromException(error));
    }
    [Fact]
    public async Task A_permanent_participant_block_closes_unused_map_work_with_idle_preparation_error_without_writer_calls()
    {
        var preparation = new IOException("unused map preparation"); var wrapper = new IOException("participant wrapper"); var adapterCalls = 0;
        using var owner = new BenchSafetyCoordinator(new Adapter(() => Interlocked.Increment(ref adapterCalls)),
            new Launcher(BenchOwnedWorkKind.MapSupervisor, preparation: preparation));
        Assert.True(owner.TryEnter(BenchOperation.Run, out var lease, out _));
        var participant = owner.RegisterParticipant(Assert.IsType<BenchSafetyCoordinator.Lease>(lease), new FailedTarget(wrapper)); lease!.Dispose();
        var request = owner.RequestShutdown(); _ = await request.StopCompletion.WaitAsync(TimeSpan.FromSeconds(5)); participant.MarkRetired();
        var map = await request.Map.Completion.WaitAsync(TimeSpan.FromSeconds(5)); var work = await request.Map.Work!.Completion.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(BenchMapRetirementState.BlockedByParticipantRelease, map.State); Assert.Equal(BenchOwnedHandoffState.NotStarted, work.Handoff);
        Assert.Same(preparation, work.PreparationFailure); Assert.False(work.ActualEntered); Assert.False(request.Map.LiveFacts!.Value.PageRequested);
        Assert.Null(request.Map.PageCompletion); Assert.Equal(BenchOwnedHandoffState.Prepared, request.Map.PageWork!.Current.Handoff);
        var emergency = owner.RequestStop(); Assert.Equal(BenchEmergencyOutcome.Invoked, (await emergency.AdapterCompletion.WaitAsync(TimeSpan.FromSeconds(5))).Outcome); Assert.Equal(1, adapterCalls);
    }
    private sealed class CaptureWithoutRelease : IBenchPageRelease
    {
        internal BenchPageReleaseOperation? Captured;
        public BenchPageReleaseReceipt Release(BenchPageReleaseOperation operation)
        { if (operation.Resource == BenchPageResource.View) { Captured = operation; return new(new object()); } return operation.Release(); }
    }
    [Fact]
    public async Task An_escaped_opaque_operation_is_frozen_before_the_policy_exit_hook_runs()
    {
        var policy = new CaptureWithoutRelease(); var refused = 0;
        var launcher = new Launcher(BenchOwnedWorkKind.MapRelease, policyExit: resource =>
        {
            if (resource != BenchPageResource.View) return;
            _ = Assert.Throws<InvalidOperationException>(() => policy.Captured!.Release()); _ = Interlocked.Increment(ref refused);
        });
        using var page = BenchEpochPage.Create(out _, policy, launcher); page.Dispose();
        var result = await page.Retirement.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(1, refused); Assert.False(result.OwnershipConfirmed);
        Assert.False(Assert.Single(result.Resources!, resource => resource.Resource == BenchPageResource.View).NativeEntered);
        Assert.All(result.Resources!.Skip(1), resource => Assert.True(resource.NativeSucceeded));
    }
    [Fact]
    public async Task Paired_delivery_setup_and_exit_failures_remain_distinct_without_consuming_actual_policy_error_capacity()
    {
        var setup = new IOException("delivery setup"); var exit = new IOException("delivery exit"); var policy = new Policy(new IOException("not invoked for view"));
        var launcher = new Launcher(BenchOwnedWorkKind.MapRelease, policyEntry: resource => { if (resource == BenchPageResource.View) throw setup; },
            policyExit: resource => { if (resource == BenchPageResource.View) throw exit; });
        using var page = BenchEpochPage.Create(out _, policy, launcher); page.Dispose(); var result = await page.Retirement.WaitAsync(TimeSpan.FromSeconds(5));
        var view = Assert.Single(result.Resources!, resource => resource.Resource == BenchPageResource.View);
        Assert.False(view.PolicyEntered); Assert.False(view.NativeEntered); Assert.Same(setup, view.DeliverySetupFailure); Assert.Same(exit, view.DeliveryExitFailure);
        Assert.Same(setup, view.DeliveryFailure); Assert.Empty(result.ReleaseFailures); Assert.False(result.OwnershipConfirmed);
        Assert.Equal(result.ExpectedResources - 1, policy.Calls); Assert.All(result.Resources!.Skip(1), resource => Assert.True(resource.NativeSucceeded));
    }
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private static (WeakReference Owner, BenchCompletion<BenchPageRetirement> Completion) AbandonPage()
    {
        var page = BenchEpochPage.Create(out _); return (new WeakReference(page), page.Retirement);
    }
    [Fact]
    public async Task A_finalizable_page_graph_still_completes_its_preowned_obligation_after_collection()
    {
        var (abandoned, completion) = AbandonPage();
        for (var index = 0; index < 5 && !completion.IsCompleted; index++)
        { GC.Collect(); GC.WaitForPendingFinalizers(); await Task.Yield(); }
        var result = await completion.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(result.OwnershipConfirmed); Assert.False(abandoned.IsAlive);
    }

    [Fact]
    public async Task An_actual_page_policy_failure_after_pin_suspension_keeps_early_pin_facts_distinct_from_later_native_outcomes()
    {
        var error = new IOException("policy after real pin wait"); var policy = new Policy(error);
        using var owner = new BenchSafetyCoordinator(new NoOpSafetyController(), pageRelease: policy);
        var export = Writer(owner).RetainLifetime(); var request = owner.RequestShutdown();
        try
        {
            Assert.True(SpinWait.SpinUntil(() => Writer(owner).ReleaseStage == BenchPageReleaseStage.WaitingForPins, TimeSpan.FromSeconds(5)));
            var pending = request.Map.PageLifetime!.Current;
            Assert.True(pending.Requested); Assert.False(pending.PinsDrained); Assert.True(pending.BorrowsDrained);
            Assert.Equal(0, policy.Calls); Assert.All(request.Map.PageLifetime.Resources, resource => Assert.False(resource.Current.NativeEntered));
            export.Dispose(); var result = await request.Map.Completion.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Same(error, Assert.Single(result.Page!.Value.ReleaseFailures)); Assert.True(result.Page.Value.WrapperDisposalsCompleted);
            Assert.True(request.Map.PageLifetime.Current.PinsDrained); Assert.True(request.Map.PageLifetime.Current.BorrowsDrained);
            Assert.False(pending.PinsDrained); Assert.Equal(BenchOwnershipSettlement.Unresolved, (await request.SettlementCompletion.WaitAsync(TimeSpan.FromSeconds(5))).Ownership);
        }
        finally { export.Dispose(); }
    }
    [Fact]
    public async Task A_held_exact_native_release_closure_does_not_certify_wrapper_return_from_handle_state()
    {
        var entered = Signal(); using var allowReturn = new ManualResetEventSlim();
        using var page = BenchEpochPage.Create(out _);
        var flags = BindingFlags.Instance | BindingFlags.NonPublic;
        var resources = (BenchPageReleaseOperation[])typeof(BenchEpochPage).GetField("_releaseOperations", flags)!.GetValue(page)!;
        var view = resources[0]; var field = typeof(BenchPageReleaseOperation).GetField("_release", flags)!; var original = (Action)field.GetValue(view)!;
        // Hold the exact one-use closure return AFTER it calls the real runtime
        // Dispose. This is a private boundary fixture, not a claim that the BCL
        // or OS syscall itself is stalled or that IsClosed proves completion.
        field.SetValue(view, () => { original(); entered.SetResult(); Assert.True(allowReturn.Wait(TimeSpan.FromSeconds(5))); });
        page.Dispose();
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5)); var lifetime = page.Lifetime.Current;
            Assert.True(lifetime.PinsDrained); Assert.True(lifetime.BorrowsDrained); Assert.True(lifetime.Work.ActualEntered);
            Assert.False(page.Retirement.IsCompleted); var current = page.Lifetime.Resources[0].Current;
            Assert.True(current.NativeEntered); Assert.False(current.NativeReturned); Assert.False(current.NativeSucceeded);
            allowReturn.Set(); Assert.True((await page.Retirement.WaitAsync(TimeSpan.FromSeconds(5))).OwnershipConfirmed);
        }
        finally { allowReturn.Set(); }
    }

    private static void AssertPageProgressCoherent(BenchPageLifetimeFact fact)
    {
        if (fact.Stage != BenchPageReleaseStage.NotRequested) Assert.True(fact.Requested);
        if (fact.Stage is BenchPageReleaseStage.WaitingForPins or BenchPageReleaseStage.WaitingForBorrows or BenchPageReleaseStage.Releasing)
            Assert.True(fact.Work.BodyEntered);
        if (fact.Stage is BenchPageReleaseStage.WaitingForBorrows or BenchPageReleaseStage.Releasing) Assert.True(fact.PinsDrained);
        if (fact.Stage == BenchPageReleaseStage.Releasing) { Assert.True(fact.BorrowsDrained); Assert.True(fact.Work.ActualEntered); }
        if (fact.Projection is { OwnershipConfirmed: true })
        { Assert.True(fact.Requested); Assert.True(fact.Work.ActualReturned); Assert.False(fact.Work.BodyTaskPending); }
    }
    [Fact]
    public async Task Actual_page_request_drain_and_release_progress_respect_live_snapshot_prerequisites()
    {
        using var page = BenchEpochPage.Create(out _); var pin = page.Acquire();
        var progress = Task.Run(page.Dispose);
        try
        {
            // Concurrent invariant supplement; it does not claim to force the
            // exact instruction boundary of the previous sampling order.
            for (var index = 0; index < 1024; index++) AssertPageProgressCoherent(page.Lifetime.Current);
            await progress; Assert.True(page.Lifetime.Current.Requested); Assert.False(page.Lifetime.Current.PinsDrained);
            pin.Dispose();
            for (var index = 0; index < 1024; index++) AssertPageProgressCoherent(page.Lifetime.Current);
            Assert.True((await page.Retirement.WaitAsync(TimeSpan.FromSeconds(5))).OwnershipConfirmed);
            AssertPageProgressCoherent(page.Lifetime.Current);
        }
        finally { pin.Dispose(); }
    }
    [Fact]
    public async Task A_map_supervisor_body_fault_after_real_page_suspension_keeps_the_positive_page_result_distinct()
    {
        var error = new IOException("map body after actual page wait"); BenchSafetyCoordinator? owner = null;
        var launcher = new Launcher(BenchOwnedWorkKind.MapSupervisor, start: thread =>
        {
            var work = RoleWork(owner!, 0); var field = typeof(BenchOwnedOperation).GetField("_body", BindingFlags.Instance | BindingFlags.NonPublic)!;
            var original = (Func<BenchOwnedOperation, Task>)field.GetValue(work)!;
            async Task AfterActualPage(BenchOwnedOperation operation)
            {
                await original(operation).ConfigureAwait(false);
                // Controlled private body failure after its actual OS-backed
                // page dependency completed, not a native Dispose exception.
                throw error;
            }
            field.SetValue(work, (Func<BenchOwnedOperation, Task>)AfterActualPage); thread.UnsafeStart();
        });
        owner = new(new NoOpSafetyController(), launcher);
        using (owner)
        {
            var pin = Writer(owner).RetainLifetime(); var request = owner.RequestShutdown();
            try
            {
                Assert.True(SpinWait.SpinUntil(() => request.Map.Work!.Current.ActualTaskPending, TimeSpan.FromSeconds(5)));
                Assert.False(request.Map.Completion.IsCompleted); Assert.False(request.Map.Work!.Completion.IsCompleted);
                pin.Dispose(); var result = await request.Map.Completion.WaitAsync(TimeSpan.FromSeconds(5));
                Assert.True(result.Page!.Value.OwnershipConfirmed); Assert.Null(result.CloseFailure); Assert.Same(error, result.SupervisionFailure);
                Assert.Same(error, request.Map.Work.Current.BodyTaskFailure);
                Assert.Equal(BenchOwnershipSettlement.Unresolved, (await request.SettlementCompletion.WaitAsync(TimeSpan.FromSeconds(5))).Ownership);
            }
            finally { pin.Dispose(); }
        }
    }

}
