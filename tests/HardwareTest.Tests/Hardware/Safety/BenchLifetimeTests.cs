using HardwareTest.Core.Engine;
using HardwareTest.Core.Hardware;
using HardwareTest.Core.Hardware.Safety;
using Xunit;

namespace HardwareTest.Tests.Hardware.Safety;

public sealed class BenchLifetimeTests
{
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(10);
    private static TaskCompletionSource Signal() => new(TaskCreationOptions.RunContinuationsAsynchronously);
    /// A body that reports after an await needs this first. It can resume before the coordinator holds its task,
    /// and the coordinator refuses reports until then.
    private static async Task RequireRegistration(BenchLifetimeContext context)
        => Assert.True((await context.InvocationReady.ConfigureAwait(false)).Registered);
    private static BenchSafetyCoordinator.Lease Admit(BenchSafetyCoordinator owner)
    {
        Assert.True(owner.TryEnter(BenchOperation.Run, out var lease, out _));
        return Assert.IsType<BenchSafetyCoordinator.Lease>(lease);
    }
    private sealed class Target(Func<BenchLifetimeContext, Task> run) : IBenchLifetimeTarget
    {
        private int _entries, _releases;
        internal int Entries => Volatile.Read(ref _entries);
        internal int Releases => Volatile.Read(ref _releases);
        public Task RunLifetimeAsync(BenchLifetimeContext context)
        { _ = Interlocked.Increment(ref _entries); return run(context); }
        public BenchStopInitiation RequestStop(BenchStopContext context) => context.Initiated;
        public BenchTargetRelease ReleaseResources()
        { _ = Interlocked.Increment(ref _releases); return BenchTargetRelease.Completed; }
    }

    [Theory]
    [InlineData("cancel")]
    [InlineData("lease")]
    [InlineData("stop")]
    public async Task Root_closes_abandoned_reservation_without_a_launch_or_host_report(string mode)
    {
        using var owner = new BenchSafetyCoordinator(new NoOpSafetyController());
        using var admission = Admit(owner);
        var target = new Target(_ => throw new InvalidOperationException("No lifetime body may enter."));
        var lifetime = owner.RegisterLifetime(admission, target, TimeSpan.FromSeconds(1));
        BenchSafetyRequest? stop = null;
        if (mode == "cancel") lifetime.CancelStartup();
        else if (mode == "lease") admission.Dispose();
        else stop = owner.RequestStop();
        var fact = await lifetime.Completion.WaitAsync(Limit);
        Assert.Equal(BenchLifetimeStartState.NeverStarted, fact.Start);
        Assert.True(fact.ResourceRetirementReported); Assert.True(fact.WorkJoined); Assert.True(fact.ObserverJoined);
        Assert.False(fact.StartupActivityPending); Assert.False(fact.Work.ActualEntered);
        Assert.All(Assert.IsAssignableFrom<IReadOnlyList<BenchControlOwnershipOutcome>>(fact.Controls), control =>
        { Assert.True(control.Actual.NoStart); Assert.False(control.OwnershipUnresolved); });
        admission.Dispose();
        Assert.Null((await lifetime.Participant.Observation.Release.WaitAsync(Limit)).Failure);
        if (stop is not null) _ = await stop.DrainCompletion.WaitAsync(Limit);
        Assert.Equal(0, target.Entries); Assert.Equal(1, target.Releases);
        Assert.Equal(BenchLifetimeStartResult.ClosedBeforeCommit, lifetime.TryStart(admission));
    }

    [Fact]
    public async Task Exact_original_admission_and_one_global_target_transfer_are_required()
    {
        using var owner = new BenchSafetyCoordinator(new NoOpSafetyController());
        using var other = new BenchSafetyCoordinator(new NoOpSafetyController());
        using var admission = Admit(owner); using var wrong = Admit(other);
        var target = new Target(_ => Task.CompletedTask);
        var lifetime = owner.RegisterLifetime(admission, target, TimeSpan.FromSeconds(1));
        Assert.Equal(BenchLifetimeStartResult.InvalidAdmission, lifetime.TryStart(wrong));
        _ = Assert.Throws<InvalidOperationException>(() => owner.RegisterParticipant(admission, target));
        _ = Assert.Throws<InvalidOperationException>(() => other.RegisterLifetime(wrong, target, TimeSpan.FromSeconds(1)));
        lifetime.CancelStartup(); _ = await lifetime.Completion.WaitAsync(Limit); admission.Dispose();
        _ = await lifetime.Participant.Observation.Release.WaitAsync(Limit);
        using var later = Admit(owner);
        Assert.Equal(BenchLifetimeStartResult.InvalidAdmission, lifetime.TryStart(later));
        _ = Assert.Throws<InvalidOperationException>(() => owner.RegisterLifetime(later, target, TimeSpan.FromSeconds(1)));
        Assert.Equal(0, target.Entries); Assert.Equal(1, target.Releases);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Retirement_report_never_releases_the_still_running_reporter(bool emergency)
    {
        using var owner = new BenchSafetyCoordinator(new NoOpSafetyController());
        using var admission = Admit(owner);
        var ready = Signal(); var retire = Signal(); var reported = Signal(); var finish = Signal();
        BenchLifetimeContext? captured = null;
        var target = new Target(async context =>
        {
            captured = context; context.ReportInitialized(); ready.SetResult();
            await retire.Task.ConfigureAwait(false); await RequireRegistration(context).ConfigureAwait(false);
            context.ReportResourcesRetired(); reported.SetResult();
            await finish.Task.ConfigureAwait(false);
        });
        var lifetime = owner.RegisterLifetime(admission, target, TimeSpan.FromSeconds(1));
        Assert.Equal(BenchLifetimeStartResult.Committed, lifetime.TryStart(admission));
        Assert.Equal(BenchLifetimeStartResult.AlreadyCommitted, lifetime.TryStart(admission));
        try
        {
            await ready.Task.WaitAsync(Limit); admission.Dispose();
            _ = Assert.Throws<InvalidOperationException>(lifetime.Participant.MarkRetired);
            _ = Assert.Throws<InvalidOperationException>(() => captured!.ReportResourcesRetired());
            BenchSafetyRequest? stop = emergency ? owner.RequestStop() : null;
            retire.SetResult(); await reported.Task.WaitAsync(Limit);
            Assert.True(lifetime.Current.ResourceRetirementReported);
            Assert.False(lifetime.Completion.IsCompleted); Assert.Equal(0, target.Releases);
            Assert.False(lifetime.Participant.Observation.Release.IsCompleted);
            if (stop is not null) Assert.False(stop.DrainCompletion.IsCompleted);
        }
        finally { _ = retire.TrySetResult(); _ = finish.TrySetResult(); }
        var final = await lifetime.Completion.WaitAsync(Limit);
        Assert.True(final.WorkJoined); Assert.True(final.ObserverJoined);
        Assert.Null((await lifetime.Participant.Observation.Release.WaitAsync(Limit)).Failure);
        Assert.Equal(1, target.Releases);
        _ = Assert.Throws<InvalidOperationException>(() => captured!.ReportResourcesRetired());
    }

    [Fact]
    public async Task Disposing_committed_startup_latches_retirement_and_keeps_the_activity_until_actual_retirement()
    {
        using var owner = new BenchSafetyCoordinator(new NoOpSafetyController());
        using var admission = Admit(owner); var entered = Signal(); var proceed = Signal();
        BenchLifetimeContext? captured = null;
        var failure = new OperationCanceledException("Startup was revoked.");
        var target = new Target(async context =>
        {
            captured = context; entered.SetResult(); await proceed.Task.ConfigureAwait(false);
            await RequireRegistration(context).ConfigureAwait(false);
            _ = Assert.Throws<InvalidOperationException>(context.ReportInitialized);
            context.ReportInitializationFailure(failure); context.ReportResourcesRetired();
        });
        var lifetime = owner.RegisterLifetime(admission, target, TimeSpan.FromMilliseconds(20));
        Assert.Equal(BenchLifetimeStartResult.Committed, lifetime.TryStart(admission));
        try
        {
            await entered.Task.WaitAsync(Limit); admission.Dispose();
            Assert.True(lifetime.Current.StartupActivityPending); Assert.False(owner.TryEnter(BenchOperation.Run, out _, out _));
            var request = captured!.Retirement.Current; Assert.True(request.Requested); _ = Assert.NotNull(request.Deadline);
            lifetime.CancelStartup(); Assert.Equal(request.Deadline, captured.Retirement.Current.Deadline);
            Assert.Equal(0, target.Releases);
        }
        finally { _ = proceed.TrySetResult(); }
        var initialized = await lifetime.Initialization.WaitAsync(Limit); Assert.False(initialized.Succeeded); Assert.Same(failure, initialized.Failure);
        var final = await lifetime.Completion.WaitAsync(Limit); Assert.Same(failure, final.InitializationFailure);
        Assert.Null(final.InvocationFailure); Assert.Null(final.BookkeepingFailure);
        Assert.Null((await lifetime.Participant.Observation.Release.WaitAsync(Limit)).Failure);
        Assert.Equal(1, target.Releases);
    }

    [Fact]
    public async Task Ready_publication_releases_startup_activity_before_ordinary_lease_disposal()
    {
        using var owner = new BenchSafetyCoordinator(new NoOpSafetyController()); using var admission = Admit(owner);
        var finish = Signal(); BenchLifetimeContext? captured = null;
        var target = new Target(async context =>
        { captured = context; context.ReportInitialized(); await finish.Task.ConfigureAwait(false); context.ReportResourcesRetired(); });
        var lifetime = owner.RegisterLifetime(admission, target, TimeSpan.FromSeconds(1));
        Assert.Equal(BenchLifetimeStartResult.Committed, lifetime.TryStart(admission));
        try
        {
            Assert.True((await lifetime.Initialization.WaitAsync(Limit)).Succeeded);
            Assert.False(lifetime.Current.StartupActivityPending); admission.Dispose(); lifetime.CancelStartup();
            Assert.False(captured!.Retirement.Current.Requested);
            using var next = Admit(owner); using var activity = lifetime.AcquireActivity(next);
            Assert.Equal(0, target.Releases);
        }
        finally { _ = finish.TrySetResult(); }
        _ = await lifetime.Completion.WaitAsync(Limit);
        Assert.Null((await lifetime.Participant.Observation.Release.WaitAsync(Limit)).Failure);
    }

    [Fact]
    public async Task Preowned_controls_remain_independent_and_release_waits_for_all_of_them()
    {
        using var owner = new BenchSafetyCoordinator(new NoOpSafetyController()); using var admission = Admit(owner);
        var cancellation = Signal(); var abort = Signal(); var watchdog = Signal(); var reported = Signal();
        var cancellationEntered = Signal(); var abortEntered = Signal(); var watchdogEntered = Signal();
        var target = new Target(context =>
        {
            context.Controls[0].Start(() => { cancellationEntered.SetResult(); return cancellation.Task; });
            context.Controls[1].Start(() => { abortEntered.SetResult(); return abort.Task; });
            context.Controls[2].Start(() => { watchdogEntered.SetResult(); return watchdog.Task; });
            context.ReportInitialized(); context.ReportResourcesRetired(); reported.SetResult(); return Task.CompletedTask;
        });
        var lifetime = owner.RegisterLifetime(admission, target, TimeSpan.FromSeconds(1));
        Assert.Equal(BenchLifetimeStartResult.Committed, lifetime.TryStart(admission));
        try
        {
            await Task.WhenAll(reported.Task, cancellationEntered.Task, abortEntered.Task, watchdogEntered.Task).WaitAsync(Limit);
            admission.Dispose(); Assert.Equal(0, target.Releases); Assert.False(lifetime.Completion.IsCompleted);
            cancellation.SetResult(); abort.SetResult(); Assert.False(lifetime.Participant.Observation.Release.IsCompleted);
        }
        finally { _ = cancellation.TrySetResult(); _ = abort.TrySetResult(); _ = watchdog.TrySetResult(); }
        var fact = await lifetime.Completion.WaitAsync(Limit);
        Assert.All(fact.Controls!, control => { Assert.True(control.Actual.Started); Assert.False(control.OwnershipUnresolved); });
        Assert.Null((await lifetime.Participant.Observation.Release.WaitAsync(Limit)).Failure); Assert.Equal(1, target.Releases);
    }

    private sealed class Launcher(Exception? launch = null, Exception? entry = null, Exception? exit = null) : IBenchOwnedThreadLauncher
    {
        public void Prepare(BenchOwnedWorkKind kind) { }
        public void Start(BenchOwnedWorkKind kind, Thread thread)
        { if (kind == BenchOwnedWorkKind.Lifetime && launch is not null) throw launch; thread.UnsafeStart(); }
        public void BeforeObserverEntry(BenchOwnedWorkKind kind) { if (kind == BenchOwnedWorkKind.Lifetime && entry is not null) throw entry; }
        public void BeforeObserverExit(BenchOwnedWorkKind kind) { if (kind == BenchOwnedWorkKind.Lifetime && exit is not null) throw exit; }
    }

    [Fact]
    public async Task Captured_control_join_and_initialization_waiters_cannot_join_their_own_or_another_owner()
    {
        using var owner = new BenchSafetyCoordinator(new NoOpSafetyController()); using var admission = Admit(owner);
        var done = Signal(); BenchSafetyCoordinator.Lifetime? lifetime = null;
        var assigned = Signal();
        var target = new Target(async context =>
        {
            var join = context.JoinControls(); var captured = join.GetAwaiter();
            context.Controls[0].Start(async () =>
            {
                await assigned.Task.ConfigureAwait(false);
                _ = Assert.Throws<InvalidOperationException>(() => context.JoinControls());
                _ = Assert.Throws<InvalidOperationException>(() => captured.IsCompleted);
                _ = Assert.Throws<InvalidOperationException>(() => captured.GetResult());
                _ = Assert.Throws<InvalidOperationException>(() => join.ConfigureAwait(false).GetAwaiter());
                _ = Assert.Throws<InvalidOperationException>(() => lifetime!.Initialization.GetAwaiter());
                _ = Assert.Throws<InvalidOperationException>(() => lifetime!.CancelStartup());
                _ = Assert.Throws<InvalidOperationException>(() => { _ = lifetime!.JoinOwnedControls(new object()); });
                _ = Assert.Throws<InvalidOperationException>(() => context.InvocationReady.GetAwaiter());
                done.SetResult();
            });
            context.ReportInitialized(); await done.Task.ConfigureAwait(false);
            await RequireRegistration(context).ConfigureAwait(false);
            _ = await join.ConfigureAwait(false); context.ReportResourcesRetired();
        });
        lifetime = owner.RegisterLifetime(admission, target, TimeSpan.FromSeconds(1)); assigned.SetResult();
        Assert.Equal(BenchLifetimeStartResult.Committed, lifetime.TryStart(admission));
        var fact = await lifetime.Completion.WaitAsync(Limit); admission.Dispose();
        Assert.Null(fact.InvocationFailure); Assert.Null(fact.BookkeepingFailure);
        Assert.Null((await lifetime.Participant.Observation.Release.WaitAsync(Limit)).Failure); Assert.Equal(1, target.Releases);
    }

    [Fact]
    public async Task Rejected_launch_proves_zero_body_entry_without_fabricating_never_started()
    {
        var error = new IOException("lifetime handoff rejected");
        using var owner = new BenchSafetyCoordinator(new NoOpSafetyController(), launcher: new Launcher(launch: error));
        using var admission = Admit(owner); var target = new Target(_ => throw new InvalidOperationException("No entry."));
        var lifetime = owner.RegisterLifetime(admission, target, TimeSpan.FromSeconds(1));
        Assert.Equal(BenchLifetimeStartResult.Committed, lifetime.TryStart(admission));
        var fact = await lifetime.Completion.WaitAsync(Limit); admission.Dispose();
        Assert.Equal(BenchLifetimeStartState.LaunchNotEntered, fact.Start); Assert.False(fact.Work.ActualEntered);
        Assert.Same(error, fact.Work.LauncherFailure); Assert.True(fact.ResourceRetirementReported);
        Assert.Null((await lifetime.Participant.Observation.Release.WaitAsync(Limit)).Failure);
        Assert.Equal(0, target.Entries); Assert.Equal(1, target.Releases);
        Assert.Equal(BenchLifetimeStartResult.AlreadyCommitted, lifetime.TryStart(admission));
    }

    [Fact]
    public async Task Work_cancellation_winning_before_ready_cannot_publish_success_under_the_same_live_lease()
    {
        using var owner = new BenchSafetyCoordinator(new NoOpSafetyController()); using var admission = Admit(owner);
        var entered = Signal(); var proceed = Signal();
        var cancelled = new OperationCanceledException("Exact startup work was cancelled.");
        var target = new Target(async context =>
        {
            entered.SetResult(); await proceed.Task.ConfigureAwait(false);
            await RequireRegistration(context).ConfigureAwait(false);
            try { context.ReportInitialized(); }
            catch (InvalidOperationException) { context.ReportInitializationFailure(cancelled); }
            context.ReportResourcesRetired();
        });
        var lifetime = owner.RegisterLifetime(admission, target, TimeSpan.FromSeconds(1));
        Assert.Equal(BenchLifetimeStartResult.Committed, lifetime.TryStart(admission));
        try { await entered.Task.WaitAsync(Limit); lifetime.CancelStartup(); }
        finally { _ = proceed.TrySetResult(); }
        var initialized = await lifetime.Initialization.WaitAsync(Limit);
        _ = await lifetime.Completion.WaitAsync(Limit); admission.Dispose();
        _ = await lifetime.Participant.Observation.Release.WaitAsync(Limit);
        Assert.False(initialized.Succeeded); Assert.Same(cancelled, initialized.Failure);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Unconfirmed_idle_owner_fences_new_and_already_held_admission_without_requiring_a_central_stop(bool holdNext)
    {
        using var owner = new BenchSafetyCoordinator(new NoOpSafetyController()); using var admission = Admit(owner);
        var finish = Signal(); var target = new Target(async context =>
        { context.ReportInitialized(); await finish.Task.ConfigureAwait(false); });
        var lifetime = owner.RegisterLifetime(admission, target, TimeSpan.FromSeconds(1));
        Assert.Equal(BenchLifetimeStartResult.Committed, lifetime.TryStart(admission));
        Assert.True((await lifetime.Initialization.WaitAsync(Limit)).Succeeded); admission.Dispose();
        using var next = holdNext ? Admit(owner) : null;
        finish.SetResult(); _ = await lifetime.Completion.WaitAsync(Limit);
        Assert.NotNull((await lifetime.Participant.Observation.Release.WaitAsync(Limit)).Failure);
        Assert.Equal(0, target.Releases);
        if (next is not null)
        {
            Assert.False(next.Grant.TryCommit());
            _ = Assert.Throws<InvalidOperationException>(() => owner.RegisterLifetime(next,
                new Target(_ => Task.CompletedTask), TimeSpan.FromSeconds(1)));
        }
        else
        {
            var admitted = owner.TryEnter(BenchOperation.Run, out var unexpected, out _); unexpected?.Dispose();
            Assert.False(admitted);
        }
        var stop = owner.RequestStop(); _ = await stop.StopCompletion.WaitAsync(Limit);
        Assert.Equal(SafetyStopDisposition.NoAdapter, stop.Disposition);
    }

    [Fact]
    public async Task Independent_observer_failures_preserve_both_causes_and_permanently_block_wrapper_release()
    {
        var entry = new IOException("observer entry"); var exit = new IOException("observer exit");
        using var owner = new BenchSafetyCoordinator(new NoOpSafetyController(), launcher: new Launcher(entry: entry, exit: exit));
        using var admission = Admit(owner);
        var target = new Target(context => { context.ReportInitialized(); context.ReportResourcesRetired(); return Task.CompletedTask; });
        var lifetime = owner.RegisterLifetime(admission, target, TimeSpan.FromSeconds(1));
        Assert.Equal(BenchLifetimeStartResult.Committed, lifetime.TryStart(admission));
        var fact = await lifetime.Completion.WaitAsync(Limit); admission.Dispose();
        Assert.Same(entry, fact.ObserverFailure); Assert.Same(exit, fact.ObserverExitFailure); Assert.Null(fact.RestorationFailure);
        var release = await lifetime.Participant.Observation.Release.WaitAsync(Limit);
        Assert.Equal(BenchParticipantReleaseKind.BlockedByLifetime, release.Kind); Assert.NotNull(release.Failure);
        Assert.Equal(0, target.Releases); Assert.False(owner.TryEnter(BenchOperation.Run, out _, out _));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Unreported_body_terminal_wakes_fixed_controls_without_an_independent_stop(bool faulted)
    {
        using var owner = new BenchSafetyCoordinator(new NoOpSafetyController()); using var admission = Admit(owner);
        var finishBody = Signal(); var woke = Signal(); var holdControl = Signal();
        var failure = new IOException("lifetime body");
        var target = new Target(async context =>
        {
            context.Controls[0].Start(async () =>
            { await context.Retirement.Requested.ConfigureAwait(false); woke.SetResult(); await holdControl.Task.ConfigureAwait(false); });
            context.ReportInitialized(); await finishBody.Task.ConfigureAwait(false);
            if (faulted) throw failure;
        });
        var lifetime = owner.RegisterLifetime(admission, target, TimeSpan.FromSeconds(1));
        Assert.Equal(BenchLifetimeStartResult.Committed, lifetime.TryStart(admission));
        try
        {
            Assert.True((await lifetime.Initialization.WaitAsync(Limit)).Succeeded); admission.Dispose(); finishBody.SetResult();
            await woke.Task.WaitAsync(Limit);
            var release = await lifetime.Participant.Observation.Release.WaitAsync(Limit);
            Assert.NotNull(release.Failure); Assert.Equal(BenchParticipantReleaseKind.BlockedByLifetime, release.Kind);
            Assert.False(lifetime.Current.ResourceRetirementReported); Assert.False(lifetime.Completion.IsCompleted);
            Assert.False(owner.TryEnter(BenchOperation.Run, out _, out _)); Assert.Equal(0, target.Releases);
        }
        finally { _ = finishBody.TrySetResult(); _ = holdControl.TrySetResult(); }
        var final = await lifetime.Completion.WaitAsync(Limit);
        Assert.Same(faulted ? failure : null, final.InvocationFailure); Assert.True(final.WorkJoined); Assert.True(final.ObserverJoined);
        Assert.All(final.Controls!, control => Assert.False(control.OwnershipUnresolved)); Assert.Equal(0, target.Releases);
    }

    [Fact]
    public async Task Failed_initialization_signals_retirement_before_the_reporting_body_joins_controls()
    {
        using var owner = new BenchSafetyCoordinator(new NoOpSafetyController()); using var admission = Admit(owner);
        var failure = new IOException("semantic init failure"); var woke = Signal();
        var target = new Target(async context =>
        {
            context.Controls[0].Start(async () => { await context.Retirement.Requested.ConfigureAwait(false); woke.SetResult(); });
            context.ReportInitializationFailure(failure);
            _ = await context.JoinControls().ConfigureAwait(false); context.ReportResourcesRetired();
        });
        var lifetime = owner.RegisterLifetime(admission, target, TimeSpan.FromSeconds(1));
        Assert.Equal(BenchLifetimeStartResult.Committed, lifetime.TryStart(admission));
        Assert.Same(failure, (await lifetime.Initialization.WaitAsync(Limit)).Failure);
        await woke.Task.WaitAsync(Limit); var final = await lifetime.Completion.WaitAsync(Limit); admission.Dispose();
        Assert.Same(failure, final.InitializationFailure); Assert.Null(final.InvocationFailure);
        Assert.True(final.ResourceRetirementReported); Assert.Null((await lifetime.Participant.Observation.Release.WaitAsync(Limit)).Failure);
        Assert.Equal(1, target.Releases);
    }

    private sealed class LateLauncher(Action awaitWorker) : IBenchOwnedThreadLauncher
    {
        internal readonly IOException Error = new("late launcher diagnostic");
        public void Prepare(BenchOwnedWorkKind kind) { }
        public void Start(BenchOwnedWorkKind kind, Thread thread)
        {
            thread.UnsafeStart(); if (kind != BenchOwnedWorkKind.Lifetime) return;
            awaitWorker(); throw Error;
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Exact_worker_ownership_survives_a_late_launcher_error_before_or_after_actual_completion(bool completeFirst)
    {
        var finish = Signal(); BenchSafetyCoordinator.Lifetime? lifetime = null;
        var launcher = new LateLauncher(() =>
        {
            Assert.True(SpinWait.SpinUntil(() => completeFirst ? lifetime!.Work.Completion.IsCompleted : lifetime!.Work.Current.ActualEntered, Limit));
        });
        using var owner = new BenchSafetyCoordinator(new NoOpSafetyController(), launcher: launcher); using var admission = Admit(owner);
        var target = new Target(async context =>
        {
            context.ReportInitialized();
            if (!completeFirst) { await finish.Task.ConfigureAwait(false); await RequireRegistration(context).ConfigureAwait(false); }
            context.ReportResourcesRetired();
        });
        lifetime = owner.RegisterLifetime(admission, target, TimeSpan.FromSeconds(1));
        try { Assert.Equal(BenchLifetimeStartResult.Committed, lifetime.TryStart(admission)); }
        finally { _ = finish.TrySetResult(); }
        var fact = await lifetime.Completion.WaitAsync(Limit); admission.Dispose();
        Assert.True(fact.ResourceRetirementReported); Assert.Null(fact.BookkeepingFailure);
        Assert.Null((await lifetime.Participant.Observation.Release.WaitAsync(Limit)).Failure); Assert.Equal(1, target.Releases);
        Assert.Same(launcher.Error, lifetime.Current.Work.LauncherFailure);
        Assert.Equal(BenchOwnedHandoffState.WorkerOwned, lifetime.Current.Work.Handoff);
    }

    private sealed class ReleaseGateLauncher : IBenchOwnedThreadLauncher
    {
        internal readonly TaskCompletionSource ReleaseEntered = Signal();
        internal readonly ManualResetEventSlim ContinueRelease = new();
        internal Action? PrepareEligibleSibling;
        public void Prepare(BenchOwnedWorkKind kind) { }
        public void BeforeObserverEntry(BenchOwnedWorkKind kind)
        { if (kind == BenchOwnedWorkKind.Lifetime) throw new IOException("lifetime observer"); }
        public void BeforeObserverExit(BenchOwnedWorkKind kind)
        { if (kind == BenchOwnedWorkKind.Lifetime) PrepareEligibleSibling!(); }
        public void Start(BenchOwnedWorkKind kind, Thread thread)
        {
            if (kind == BenchOwnedWorkKind.TargetRelease)
            {
                _ = ReleaseEntered.TrySetResult();
                if (!ContinueRelease.Wait(Limit)) throw new TimeoutException("Release scheduling was not resumed.");
            }
            thread.UnsafeStart();
        }
    }

    [Fact]
    public async Task Observer_quarantine_schedules_ready_siblings_outside_the_outermost_admission_monitor()
    {
        var launcher = new ReleaseGateLauncher(); using var owner = new BenchSafetyCoordinator(new NoOpSafetyController(), launcher: launcher);
        using var admission = Admit(owner);
        // IBenchLifetimeTarget cannot use the legacy path; this independent pure
        // participant represents an already-retired wrapper ready for dispatch.
        var sibling = owner.RegisterParticipant(admission, new ReleaseOnlyTarget());
        const System.Reflection.BindingFlags flags = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic;
        var states = (System.Collections.IDictionary)typeof(BenchSafetyCoordinator).GetField("_participants", flags)!.GetValue(owner)!;
        var state = states[sibling]!;
        launcher.PrepareEligibleSibling = () =>
        {
            // Exact test-only scheduling seam: make the sibling eligible without
            // also invoking its normal scheduler. No native operation is faked.
            state.GetType().GetField("ResourceRetired", flags)!.SetValue(state, true);
        };
        var target = new Target(context => { context.ReportInitialized(); context.ReportResourcesRetired(); return Task.CompletedTask; });
        var lifetime = owner.RegisterLifetime(admission, target, TimeSpan.FromSeconds(1));
        Assert.Equal(BenchLifetimeStartResult.Committed, lifetime.TryStart(admission));
        try
        {
            await launcher.ReleaseEntered.Task.WaitAsync(Limit);
            _ = await Task.Run(() => owner.Current).WaitAsync(Limit);
            Assert.False(sibling.Observation.Release.IsCompleted);
        }
        finally { launcher.ContinueRelease.Set(); }
        _ = await lifetime.Completion.WaitAsync(Limit); admission.Dispose();
        Assert.NotNull((await lifetime.Participant.Observation.Release.WaitAsync(Limit)).Failure);
        Assert.Null((await sibling.Observation.Release.WaitAsync(Limit)).Failure); launcher.ContinueRelease.Dispose();
    }
    private sealed class ReleaseOnlyTarget : IBenchStopTarget
    {
        public BenchStopInitiation RequestStop(BenchStopContext context) => context.Initiated;
        public BenchTargetRelease ReleaseResources() => BenchTargetRelease.Completed;
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Pre_ready_body_terminal_publishes_negative_readiness_before_held_controls_join(bool faulted)
    {
        using var owner = new BenchSafetyCoordinator(new NoOpSafetyController()); using var admission = Admit(owner);
        var hold = Signal(); var woke = Signal(); var error = new IOException("pre-ready failure");
        var target = new Target(context =>
        {
            context.Controls[0].Start(async () =>
            { await context.Retirement.Requested.ConfigureAwait(false); woke.SetResult(); await hold.Task.ConfigureAwait(false); });
            return faulted ? Task.FromException(error) : Task.CompletedTask;
        });
        var lifetime = owner.RegisterLifetime(admission, target, TimeSpan.FromSeconds(1));
        Assert.Equal(BenchLifetimeStartResult.Committed, lifetime.TryStart(admission));
        try
        {
            var ready = await lifetime.Initialization.WaitAsync(Limit); Assert.False(ready.Succeeded); Assert.NotNull(ready.Failure);
            if (faulted) Assert.Same(error, ready.Failure);
            await woke.Task.WaitAsync(Limit); Assert.False(lifetime.Completion.IsCompleted);
            Assert.True(lifetime.Current.StartupActivityPending); Assert.Equal(0, target.Releases);
            Assert.NotNull((await lifetime.Participant.Observation.Release.WaitAsync(Limit)).Failure);
        }
        finally { _ = hold.TrySetResult(); }
        _ = await lifetime.Completion.WaitAsync(Limit); Assert.Equal(0, target.Releases);
    }

    private sealed class FirstControlObserverFailure : IBenchOwnedThreadLauncher
    {
        private int _failed;
        internal readonly IOException Error = new("fixed control observer");
        public void Prepare(BenchOwnedWorkKind kind) { }
        public void Start(BenchOwnedWorkKind kind, Thread thread) => thread.UnsafeStart();
        public void BeforeObserverEntry(BenchOwnedWorkKind kind)
        { if (kind == BenchOwnedWorkKind.Control && Interlocked.CompareExchange(ref _failed, 1, 0) == 0) throw Error; }
    }

    [Fact]
    public async Task Failed_fixed_observer_wakes_siblings_and_preserves_exact_live_cleanup_and_later_resource_facts()
    {
        var launcher = new FirstControlObserverFailure();
        using var owner = new BenchSafetyCoordinator(new NoOpSafetyController(), launcher: launcher); using var admission = Admit(owner);
        var failControl = Signal(); var woke = Signal(); var holdSibling = Signal(); var cleaned = Signal();
        var target = new Target(async context =>
        {
            context.Controls[0].Start(() => failControl.Task);
            context.Controls[1].Start(async () =>
            { await context.Retirement.Requested.ConfigureAwait(false); woke.SetResult(); await holdSibling.Task.ConfigureAwait(false); });
            context.Controls[2].Start(async () => await context.Retirement.Requested.ConfigureAwait(false));
            context.ReportInitialized();
            var facts = await context.JoinControls().ConfigureAwait(false);
            Assert.Contains(facts, fact => fact.OwnershipUnresolved);
            context.RequestRetirement(); context.ReportResourcesRetired(); cleaned.SetResult();
        });
        var lifetime = owner.RegisterLifetime(admission, target, TimeSpan.FromSeconds(1));
        Assert.Equal(BenchLifetimeStartResult.Committed, lifetime.TryStart(admission));
        try
        {
            Assert.True((await lifetime.Initialization.WaitAsync(Limit)).Succeeded); admission.Dispose(); failControl.SetResult();
            await woke.Task.WaitAsync(Limit); Assert.NotNull((await lifetime.Participant.Observation.Release.WaitAsync(Limit)).Failure);
            Assert.False(cleaned.Task.IsCompleted); Assert.False(lifetime.Completion.IsCompleted); Assert.Equal(0, target.Releases);
            Assert.False(owner.TryEnter(BenchOperation.Run, out _, out _));
        }
        finally { _ = failControl.TrySetResult(); _ = holdSibling.TrySetResult(); }
        await cleaned.Task.WaitAsync(Limit); var final = await lifetime.Completion.WaitAsync(Limit);
        Assert.Null(final.InvocationFailure); Assert.True(final.ResourceRetirementReported); Assert.Equal(0, target.Releases);
        Assert.Contains(final.Controls!, fact => ReferenceEquals(fact.ObservationFailure, launcher.Error));
        Assert.NotNull((await lifetime.Participant.Observation.Release.WaitAsync(Limit)).Failure);
    }

    [Fact]
    public async Task Captured_descendant_cannot_report_after_actual_body_return_while_outer_work_still_joins_controls()
    {
        using var owner = new BenchSafetyCoordinator(new NoOpSafetyController()); using var admission = Admit(owner);
        var holdControl = Signal(); var releaseDescendant = Signal(); var finishBody = Signal(); var descendantDone = Signal();
        Task? descendant = null;
        var target = new Target(async context =>
        {
            context.Controls[0].Start(() => holdControl.Task);
            descendant = Task.Run(async () =>
            {
                await releaseDescendant.Task.ConfigureAwait(false);
                _ = Assert.Throws<InvalidOperationException>(context.ReportInitialized);
                _ = Assert.Throws<InvalidOperationException>(context.ReportResourcesRetired);
                _ = Assert.Throws<InvalidOperationException>(() => context.JoinControls());
                descendantDone.SetResult();
            });
            await finishBody.Task.ConfigureAwait(false);
        });
        var lifetime = owner.RegisterLifetime(admission, target, TimeSpan.FromSeconds(1));
        Assert.Equal(BenchLifetimeStartResult.Committed, lifetime.TryStart(admission));
        try
        {
            Assert.True(SpinWait.SpinUntil(() => lifetime.Work.Current is { BodyReturned: true, ActualTaskPending: true }, Limit));
            finishBody.SetResult();
            Assert.True(SpinWait.SpinUntil(() => lifetime.Work.Current is { BodyTaskPending: true, ActualTaskPending: false }, Limit));
            releaseDescendant.SetResult(); await descendantDone.Task.WaitAsync(Limit); await descendant!.WaitAsync(Limit);
            Assert.False(lifetime.Current.ResourceRetirementReported); Assert.False(lifetime.Completion.IsCompleted);
            Assert.False((await lifetime.Initialization.WaitAsync(Limit)).Succeeded);
        }
        finally { _ = finishBody.TrySetResult(); _ = releaseDescendant.TrySetResult(); _ = holdControl.TrySetResult(); }
        _ = await lifetime.Completion.WaitAsync(Limit); admission.Dispose(); Assert.Equal(0, target.Releases);
    }

    [Fact]
    public async Task Genuine_async_continuation_waits_for_exact_task_registration_before_reporting_or_cleanup()
    {
        using var owner = new BenchSafetyCoordinator(new NoOpSafetyController()); using var admission = Admit(owner);
        using var returnInvocation = new ManualResetEventSlim(); var resumedBeforeReturn = Signal(); var registered = Signal();
        var target = new Target(context =>
        {
            // Both pending joins depend on this prolog returning. A direct
            // result read must refuse rather than synchronously self-join.
            _ = Assert.Throws<InvalidOperationException>(() => context.JoinControls().GetAwaiter().GetResult());
            _ = Assert.Throws<InvalidOperationException>(() => context.InvocationReady.GetAwaiter().GetResult());
            var actual = Body();
            if (!returnInvocation.Wait(Limit)) throw new TimeoutException("Invocation was not permitted to return its task.");
            return actual;

            async Task Body()
            {
                await Task.Yield();
                var registration = context.InvocationReady.GetAwaiter(); Assert.False(registration.IsCompleted);
                resumedBeforeReturn.SetResult();
                var result = await context.InvocationReady.ConfigureAwait(false);
                Assert.True(result.Registered); Assert.Null(result.Failure); registered.SetResult();
                context.ReportInitialized(); _ = await context.JoinControls().ConfigureAwait(false); context.ReportResourcesRetired();
            }
        });
        var lifetime = owner.RegisterLifetime(admission, target, TimeSpan.FromSeconds(1));
        Assert.Equal(BenchLifetimeStartResult.Committed, lifetime.TryStart(admission));
        try
        {
            await resumedBeforeReturn.Task.WaitAsync(Limit);
            Assert.False(registered.Task.IsCompleted); Assert.False(lifetime.Initialization.IsCompleted);
            Assert.True(lifetime.Work.Current.ActualEntered); Assert.False(lifetime.Work.Current.ActualReturned);
        }
        finally { returnInvocation.Set(); }
        await registered.Task.WaitAsync(Limit); Assert.True((await lifetime.Initialization.WaitAsync(Limit)).Succeeded);
        var final = await lifetime.Completion.WaitAsync(Limit); admission.Dispose();
        Assert.Null(final.InvocationFailure); Assert.Null(final.BookkeepingFailure);
        Assert.True(final.ResourceRetirementReported); Assert.Null((await lifetime.Participant.Observation.Release.WaitAsync(Limit)).Failure);
        Assert.Equal(1, target.Releases);
    }

    private sealed class UnusedControlClosureFailure : IBenchOwnedThreadLauncher
    {
        private int _failed;
        internal readonly IOException Error = new("unused fixed control closure");
        public void Prepare(BenchOwnedWorkKind kind) { }
        public void Start(BenchOwnedWorkKind kind, Thread thread) => thread.UnsafeStart();
        public void AfterUnusedWorkClosed(BenchOwnedWorkKind kind)
        { if (kind == BenchOwnedWorkKind.Control && Interlocked.CompareExchange(ref _failed, 1, 0) == 0) throw Error; }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Failed_registration_fences_ready_and_authority_before_waking_held_body_and_siblings(bool prologRequestedReady)
    {
        var launcher = new UnusedControlClosureFailure();
        using var owner = new BenchSafetyCoordinator(new NoOpSafetyController(), launcher: launcher); using var admission = Admit(owner);
        var woke = Signal(); var hold = Signal(); var registrationObserved = Signal();
        var target = new Target(async context =>
        {
            context.Controls[0].Start(async () =>
            { await context.Retirement.Requested.ConfigureAwait(false); woke.SetResult(); await hold.Task.ConfigureAwait(false); });
            if (prologRequestedReady) context.ReportInitialized();
            var registration = await context.InvocationReady.ConfigureAwait(false);
            Assert.False(registration.Registered); Assert.Same(launcher.Error, registration.Failure);
            _ = Assert.Throws<InvalidOperationException>(context.ReportInitialized); registrationObserved.SetResult();
            _ = await context.JoinControls().ConfigureAwait(false); context.ReportResourcesRetired();
        });
        var lifetime = owner.RegisterLifetime(admission, target, TimeSpan.FromSeconds(1));
        Assert.Equal(BenchLifetimeStartResult.Committed, lifetime.TryStart(admission));
        try
        {
            await Task.WhenAll(registrationObserved.Task, woke.Task).WaitAsync(Limit);
            var ready = await lifetime.Initialization.WaitAsync(Limit); Assert.False(ready.Succeeded); Assert.Same(launcher.Error, ready.Failure);
            Assert.False(admission.Grant.TryCommit()); Assert.True(lifetime.Current.StartupActivityPending);
            Assert.NotNull((await lifetime.Participant.Observation.Release.WaitAsync(Limit)).Failure);
            Assert.False(lifetime.Completion.IsCompleted); Assert.Equal(0, target.Releases);
            admission.Dispose(); Assert.False(owner.TryEnter(BenchOperation.Run, out _, out _));
        }
        finally { _ = hold.TrySetResult(); }
        var final = await lifetime.Completion.WaitAsync(Limit);
        Assert.Same(launcher.Error, final.BookkeepingFailure); Assert.Null(final.InvocationFailure);
        Assert.True(final.ResourceRetirementReported); Assert.Equal(0, target.Releases);
    }

    [Theory]
    [InlineData("completed")]
    [InlineData("faulted")]
    [InlineData("cancelled")]
    public async Task Registered_already_terminal_body_cannot_publish_staged_ready_or_release_the_startup_hold(string terminal)
    {
        using var owner = new BenchSafetyCoordinator(new NoOpSafetyController()); using var admission = Admit(owner);
        var hold = Signal(); var woke = Signal(); var failure = new IOException("post-ready-proposal setup failure");
        var target = new Target(context =>
        {
            context.Controls[0].Start(async () =>
            { await context.Retirement.Requested.ConfigureAwait(false); woke.SetResult(); await hold.Task.ConfigureAwait(false); });
            context.ReportInitialized();
            return terminal switch
            {
                "faulted" => Task.FromException(failure),
                "cancelled" => Task.FromCanceled(new CancellationToken(canceled: true)),
                _ => Task.CompletedTask
            };
        });
        var lifetime = owner.RegisterLifetime(admission, target, TimeSpan.FromSeconds(1));
        Assert.Equal(BenchLifetimeStartResult.Committed, lifetime.TryStart(admission));
        try
        {
            var ready = await lifetime.Initialization.WaitAsync(Limit); Assert.False(ready.Succeeded); Assert.NotNull(ready.Failure);
            if (terminal == "faulted") Assert.Same(failure, ready.Failure);
            if (terminal == "cancelled") _ = Assert.IsAssignableFrom<OperationCanceledException>(ready.Failure);
            await woke.Task.WaitAsync(Limit);
            var fact = lifetime.Current;
            Assert.True(fact.InvocationRegistered); Assert.True(fact.InitializationSuccessRequested); Assert.True(fact.StartupActivityPending);
            Assert.False(lifetime.Completion.IsCompleted); Assert.False(admission.Grant.TryCommit());
            Assert.NotNull((await lifetime.Participant.Observation.Release.WaitAsync(Limit)).Failure); Assert.Equal(0, target.Releases);
            admission.Dispose(); Assert.False(owner.TryEnter(BenchOperation.Run, out _, out _));
        }
        finally { _ = hold.TrySetResult(); }
        var final = await lifetime.Completion.WaitAsync(Limit);
        Assert.Equal(0, target.Releases); Assert.False(final.ResourceRetirementReported);
        if (terminal == "faulted") Assert.Same(failure, final.InvocationFailure);
    }
}
