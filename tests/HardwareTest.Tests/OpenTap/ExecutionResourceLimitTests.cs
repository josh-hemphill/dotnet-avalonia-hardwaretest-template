using System.Collections.Concurrent;
using HardwareTest.Core.Runs;
using HardwareTest.Core.Settings;
using HardwareTest.OpenTap.Host;
using HardwareTest.OpenTap.Plugins.Basic;
using HardwareTest.Tests.Time;
using OpenTap;
using Xunit;

namespace HardwareTest.Tests.OpenTap;

[Collection("OpenTapSerial")]
public sealed class ExecutionResourceLimitTests
{
    [Fact]
    public void Basic_limits_accept_endpoints_and_reject_one_past_each_bound()
    {
        Assert.True(BasicExecutionLimits.IsValidSampleCount(1));
        Assert.True(BasicExecutionLimits.IsValidSampleCount(BasicExecutionLimits.MaximumSampleCount));
        Assert.False(BasicExecutionLimits.IsValidSampleCount(0));
        Assert.False(BasicExecutionLimits.IsValidSampleCount(BasicExecutionLimits.MaximumSampleCount + 1));
        Assert.True(BasicExecutionLimits.IsValidInterval(0));
        Assert.True(BasicExecutionLimits.IsValidInterval(BasicExecutionLimits.MaximumIntervalMilliseconds));
        Assert.False(BasicExecutionLimits.IsValidInterval(-1));
        Assert.False(BasicExecutionLimits.IsValidInterval(BasicExecutionLimits.MaximumIntervalMilliseconds + 1));
        Assert.True(BasicExecutionLimits.IsValidRepeatCount(1));
        Assert.True(BasicExecutionLimits.IsValidRepeatCount(BasicExecutionLimits.MaximumRepeatCount));
        Assert.False(BasicExecutionLimits.IsValidRepeatCount(0));
        Assert.False(BasicExecutionLimits.IsValidRepeatCount(BasicExecutionLimits.MaximumRepeatCount + 1));
    }

    [Theory]
    [InlineData(0, 0)]
    [InlineData(BasicExecutionLimits.MaximumSampleCount + 1, 0)]
    [InlineData(2, -1)]
    [InlineData(2, BasicExecutionLimits.MaximumIntervalMilliseconds + 1)]
    public void Invalid_acquisition_is_rejected_before_hardware_access(int samples, int interval)
    {
        var instrument = new CountingDmm();
        var step = new AcquireVoltageStep
        {
            Instrument = instrument,
            SampleCount = samples,
            IntervalMs = interval,
        };

        _ = Assert.Throws<ArgumentOutOfRangeException>(step.Run);

        Assert.Equal(0, instrument.ConfigureCalls);
        Assert.Equal(0, instrument.ReadCalls);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(BasicExecutionLimits.MaximumRepeatCount + 1)]
    public void Invalid_repeat_is_rejected_before_children_run(int count)
    {
        var child = new CountingStep();
        var repeat = new RepeatLoopStep { Count = count };
        repeat.ChildTestSteps.Add(child);

        _ = Assert.Throws<ArgumentOutOfRangeException>(repeat.Run);

        Assert.Equal(0, child.RunCalls);
    }

    [Fact]
    public void Basic_producers_reserve_complete_cost_before_their_first_call()
    {
        var runtime = new CountingRuntime();
        var instrument = new ThrowingDmm();
        var identity = new IdentityCheckStep { Instrument = instrument };
        var acquisition = new AcquireVoltageStep { Instrument = instrument, SampleCount = 2, IntervalMs = 0 };
        var mean = new MeanGteStep { Instrument = instrument, SampleCount = 2 };
        var sweep = new BitSweepAcquireStep { Instrument = instrument, BitCount = 2, IntervalMs = 0 };
        identity.AttachRuntime(runtime);
        acquisition.AttachRuntime(runtime);
        mean.AttachRuntime(runtime);
        sweep.AttachRuntime(runtime);

        _ = Assert.Throws<InvalidOperationException>(identity.Run);
        Assert.Equal(1, runtime.LastReservation);
        _ = Assert.Throws<InvalidOperationException>(acquisition.Run);
        Assert.Equal(3, runtime.LastReservation);
        _ = Assert.Throws<InvalidOperationException>(mean.Run);
        Assert.Equal(2, runtime.LastReservation);
        _ = Assert.Throws<InvalidOperationException>(sweep.Run);
        Assert.Equal(3, runtime.LastReservation);
    }

    [Fact]
    public void Physical_preflight_requires_a_declared_bound_for_unclassified_producers()
    {
        var unknown = new UnclassifiedProducer();
        var plan = Plan(unknown);
        var error = Assert.Throws<InvalidDataException>(() => PlanExecutionBudget.Validate(plan, physical: true));
        Assert.Contains("explicit execution-resource bound", error.Message);
        Assert.Equal(0, unknown.Dispatches);
        PlanExecutionBudget.Validate(plan, physical: false);
        PlanExecutionBudget.Validate(Plan(new TestGroupStep(), new OperatorPromptStep()), physical: true);
    }

    private sealed class UnclassifiedProducer : TestStep
    {
        public int Dispatches { get; private set; }
        public override void Run() => Dispatches++;
    }

    [Theory]
    [InlineData(8)]
    [InlineData(7)]
    public async Task Two_repeated_basic_iterations_count_identity_configuration_and_reads(int budget)
    {
        var device = new CountingDmm();
        var repeat = new RepeatLoopStep { Name = "Measure twice", Count = 2 };
        repeat.ChildTestSteps.Add(new IdentityCheckStep { Instrument = device, Dut = new HardwareDut() });
        repeat.ChildTestSteps.Add(new AcquireVoltageStep { Instrument = device, SampleCount = 2, IntervalMs = 0 });
        var plan = Plan(repeat, new SafeShutdownStep { Instrument = device });
        var session = Session(new FakeClock(DateTimeOffset.UnixEpoch), ExecutionResourceLimits.Default with
        {
            MaximumHardwareOperations = budget,
            MaximumSafetyCleanupOperations = 2,
        });
        Bind(session, plan);
        var path = session.StepTree.Single(node => node.Id == repeat.Id.ToString()).Path;
        var result = await session.RunSelectionAsync(path);
        if (budget == 7)
        {
            Assert.Contains("more than 7 hardware operations", result.ErrorMessage, StringComparison.Ordinal);
            Assert.Equal(0, device.TotalOrdinaryCalls);
            Assert.Equal(0, device.OutputOffCalls + device.ResetCalls);
            return;
        }
        Assert.True(result.Result == HardwareTest.Core.Runs.RunResult.Passed, result.ErrorMessage);
        Assert.Equal(2, device.QueryCalls);
        Assert.Equal(2, device.ConfigureCalls);
        Assert.Equal(4, device.ReadCalls);
        Assert.Equal(1, device.OutputOffCalls);
        Assert.Equal(1, device.ResetCalls);
    }

    [Fact]
    public async Task In_process_session_eight_call_selection_fits_while_seven_refuses_before_dispatch()
    {
        var clock = new FakeClock(DateTimeOffset.Parse("2025-01-01T00:00:00Z"));
        var acceptedTrace = new OperationTrace();
        var acceptedProducer = new CountingProducerStep(acceptedTrace, dispatches: 8, declaredOperations: 8);
        var acceptedPlan = Plan(
            acceptedProducer,
            new CountingRecoveryStep(acceptedTrace));
        var accepted = Session(clock, ExecutionResourceLimits.Default with
        {
            MaximumHardwareOperations = 8,
            MaximumSafetyCleanupOperations = 1,
        });
        Bind(accepted, acceptedPlan);

        var acceptedPath = accepted.StepTree.Single(node => node.Id == acceptedProducer.Id.ToString()).Path;
        var acceptedResult = await accepted.RunSelectionAsync(acceptedPath);

        Assert.Equal(HardwareTest.Core.Runs.RunResult.Passed, acceptedResult.Result);
        Assert.Equal(8, acceptedTrace.OrdinaryDispatches);
        Assert.Equal(1, acceptedTrace.RecoveryCalls);
        Assert.Equal(
            new[] { "ordinary-1", "ordinary-2", "ordinary-3", "ordinary-4", "ordinary-5", "ordinary-6", "ordinary-7", "ordinary-8", "recovery" },
            acceptedTrace.Order);

        var refusedTrace = new OperationTrace();
        var refusedProducer = new CountingProducerStep(refusedTrace, dispatches: 8, declaredOperations: 8);
        var refusedPlan = Plan(
            refusedProducer,
            new CountingRecoveryStep(refusedTrace));
        var refused = Session(clock, ExecutionResourceLimits.Default with
        {
            MaximumHardwareOperations = 7,
            MaximumSafetyCleanupOperations = 1,
        });
        Bind(refused, refusedPlan);

        var refusedPath = refused.StepTree.Single(node => node.Id == refusedProducer.Id.ToString()).Path;
        var refusedResult = await refused.RunSelectionAsync(refusedPath);

        Assert.Equal(HardwareTest.Core.Runs.RunResult.Error, refusedResult.Result);
        Assert.Contains("more than 7 hardware operations", refusedResult.ErrorMessage, StringComparison.Ordinal);
        Assert.Equal(0, refusedTrace.OrdinaryDispatches);
        Assert.Equal(0, refusedTrace.RecoveryCalls);
        Assert.Empty(refusedTrace.Order);
    }

    [Fact]
    public async Task Diagnostic_and_restored_runs_charge_their_own_enabled_producers()
    {
        var trace = new OperationTrace();
        var optional = new CountingProducerStep(trace, dispatches: 1, declaredOperations: 1) { Name = "Second reading" };
        var session = Session(new FakeClock(DateTimeOffset.UnixEpoch), ExecutionResourceLimits.Default with
        {
            MaximumHardwareOperations = 1,
            MaximumSafetyCleanupOperations = 1,
        }, engineer: true);
        Bind(session, Plan(new CountingProducerStep(trace, dispatches: 1, declaredOperations: 1),
            optional, new CountingRecoveryStep(trace)));

        Assert.True(session.TrySetStepEnabled(optional.Name, false));
        var request = await session.PrepareRunAsync(null, true, default);
        var diagnostic = await session.RunVerifiedAsync(request, new Progress<OpenTapProgress>(), default, "diagnostic");
        Assert.Equal(RunExecutionScopes.DiagnosticSelection, diagnostic.ExecutionScope);
        Assert.Equal(request.Evidence, diagnostic.Selection);
        Assert.Equal(RunResult.Passed, diagnostic.Result);
        Assert.Equal(["ordinary-1", "recovery"], trace.Order);

        Assert.True(session.TrySetStepEnabled(optional.Name, true));
        var restored = await session.RunAsync();
        Assert.Equal(RunExecutionScopes.FullSuite, restored.ExecutionScope);
        Assert.Equal(RunResult.Error, restored.Result);
        Assert.Contains("more than 1 hardware operations", restored.ErrorMessage, StringComparison.Ordinal);
        Assert.Equal(["ordinary-1", "recovery"], trace.Order);
    }

    [Fact]
    public void Final_enabled_selection_excludes_disabled_oversized_work()
    {
        var plan = new TestPlan();
        plan.ChildTestSteps.Add(new IdentityCheckStep { Instrument = new CountingDmm() });
        var disabled = new RepeatLoopStep
        {
            Count = BasicExecutionLimits.MaximumRepeatCount,
            Enabled = false,
        };
        disabled.ChildTestSteps.Add(new AcquireVoltageStep
        {
            Instrument = new CountingDmm(),
            SampleCount = BasicExecutionLimits.MaximumSampleCount,
            IntervalMs = 0,
        });
        plan.ChildTestSteps.Add(disabled);

        PlanExecutionBudget.Validate(plan, ExecutionResourceLimits.Default with { MaximumHardwareOperations = 1 });
        disabled.Enabled = true;
        _ = Assert.Throws<InvalidDataException>(() =>
            PlanExecutionBudget.Validate(plan, ExecutionResourceLimits.Default with { MaximumHardwareOperations = 1 }));
    }

    [Fact]
    public void Nested_repeat_aggregation_saturates_instead_of_wrapping()
    {
        var plan = new TestPlan();
        ITestStepParent parent = plan;
        for (var i = 0; i < 7; i++)
        {
            var repeat = new RepeatLoopStep { Count = BasicExecutionLimits.MaximumRepeatCount };
            parent.ChildTestSteps.Add(repeat);
            parent = repeat;
        }
        parent.ChildTestSteps.Add(new IdentityCheckStep { Instrument = new CountingDmm() });

        var error = Assert.Throws<InvalidDataException>(() => PlanExecutionBudget.Validate(plan));

        Assert.Contains("hardware operations", error.Message, StringComparison.Ordinal);
        Assert.Equal(long.MaxValue, PlanExecutionBudget.SaturatingMultiply(long.MaxValue, 2));
    }

    [Fact]
    public void Repeated_safety_cleanup_has_an_independent_preflight_ceiling()
    {
        var instrument = new CountingDmm();
        var plan = new TestPlan();
        var repeat = new RepeatLoopStep { Count = BasicExecutionLimits.MaximumRepeatCount };
        repeat.ChildTestSteps.Add(new SafeShutdownStep { Instrument = instrument });
        plan.ChildTestSteps.Add(repeat);

        var error = Assert.Throws<InvalidDataException>(() => PlanExecutionBudget.Validate(plan));

        Assert.Contains("safety-cleanup", error.Message, StringComparison.Ordinal);
        Assert.Equal(0, instrument.OutputOffCalls);
        Assert.Equal(0, instrument.ResetCalls);
    }

    [Fact]
    public void Cancellation_retains_reset_evidence_within_budget_and_never_restarts_measurements()
    {
        var events = new List<StoredEvent>();
        var samples = new List<StoredSample>();
        var failures = new List<string>();
        var allowEvidence = false;
        var listener = new ProgressResultListener(null, samples, events, [], [],
            (_, _, _, _, _) => { }, (_, _) => "fixture", new TestPlan(), HardwareTest.Core.Time.SystemClock.Instance,
            isCancellationRequested: () => true,
            resourceLimitFailure: failures.Add,
            retentionBudget: new ResultRetentionBudget(maximumRows: 1, maximumBytes: 8192),
            continueOrdinaryWork: () => false, canRetainCancellationEvidence: () => allowEvidence);
        var reset = new ResultTable("Event",
        [
            new("Name", new[] { "fixture.reset" }),
            new("ElapsedMs", new[] { 1.0 }),
        ]);
        listener.OnResultPublished(Guid.NewGuid(), reset);
        Assert.Empty(events);
        allowEvidence = true;
        listener.OnResultPublished(Guid.NewGuid(), SampleTable([1.0]));
        listener.OnResultPublished(Guid.NewGuid(), reset);
        Assert.Empty(samples);
        Assert.Equal("fixture.reset", Assert.Single(events).Name);
        Assert.Empty(failures);
        listener.OnResultPublished(Guid.NewGuid(), reset);
        _ = Assert.Single(events);
        _ = Assert.Single(failures);
    }

    [Fact]
    public void Retention_exhaustion_stops_streaming_and_bounds_output()
    {
        var stored = new List<StoredSample>();
        var failures = new List<string>();
        var budget = new ResultRetentionBudget(maximumRows: 2, maximumBytes: 8_192);
        var listener = new ProgressResultListener(
            null,
            stored,
            [],
            [],
            [],
            (_, _, _, _, _) => { },
            (_, _) => "test",
            new TestPlan(),
            HardwareTest.Core.Time.SystemClock.Instance,
            resourceLimitFailure: failures.Add,
            retentionBudget: budget);

        listener.OnResultPublished(Guid.NewGuid(), SampleTable([1.0, 2.0]));
        listener.OnResultPublished(Guid.NewGuid(), SampleTable([3.0]));
        listener.OnResultPublished(Guid.NewGuid(), SampleTable([4.0]));

        Assert.Equal(2, stored.Count);
        _ = Assert.Single(failures);
    }

    [Fact]
    public async Task Runtime_exhaustion_runs_bounded_recovery_once_while_concurrent_stops_drain()
    {
        var clock = new FakeClock(DateTimeOffset.Parse("2025-01-01T00:00:00Z"));
        var limits = ExecutionResourceLimits.Default with
        {
            MaximumHardwareOperations = 1,
            MaximumSafetyCleanupOperations = 1,
        };
        using var recoveryEntered = new ManualResetEventSlim();
        using var releaseRecovery = new ManualResetEventSlim();
        var trace = new OperationTrace(recoveryEntered, releaseRecovery);
        var session = Session(clock, limits);
        Bind(session, Plan(
            new CountingProducerStep(trace, dispatches: 2, declaredOperations: 1),
            new CountingRecoveryStep(trace)));

        var run = session.RunAsync();
        Assert.True(await Task.Run(() => recoveryEntered.Wait(TimeSpan.FromSeconds(5))));
        using var stopsReady = new CountdownEvent(4);
        using var releaseStops = new ManualResetEventSlim();
        var concurrentStops = Enumerable.Range(0, 4)
            .Select(index => Task.Run(() =>
            {
                _ = stopsReady.Signal();
                releaseStops.Wait();
                session.Abort();
            }))
            .ToArray();
        Assert.True(await Task.Run(() => stopsReady.Wait(TimeSpan.FromSeconds(5))));
        releaseStops.Set();
        await Task.WhenAll(concurrentStops);
        Assert.False(run.IsCompleted);
        releaseRecovery.Set();
        var result = await run.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal(HardwareTest.Core.Runs.RunResult.Error, result.Result);
        Assert.Equal("Error", result.Verdict);
        Assert.Contains("Execution resource limit exceeded", result.ErrorMessage, StringComparison.Ordinal);
        Assert.Equal(1, trace.OrdinaryDispatches);
        Assert.Equal(1, trace.RecoveryCalls);
        Assert.Equal(new[] { "ordinary-1", "recovery" }, trace.Order);
        Assert.False(session.IsExecuting);
    }

    [Fact]
    public async Task Fake_clock_deadline_stops_before_dispatch_and_runs_bounded_recovery_once()
    {
        var clock = new FakeClock(DateTimeOffset.Parse("2025-01-01T00:00:00Z"));
        var limits = ExecutionResourceLimits.Default with
        {
            MaximumRunDuration = TimeSpan.FromSeconds(1),
            MaximumSafetyCleanupOperations = 1,
        };
        var trace = new OperationTrace();
        var session = Session(clock, limits);
        Bind(session, Plan(
            new CountingProducerStep(
                trace,
                dispatches: 2,
                declaredOperations: 2,
                afterFirstDispatch: () => clock.Advance(TimeSpan.FromSeconds(2))),
            new CountingRecoveryStep(trace)));

        var result = await session.RunAsync();

        Assert.Equal(HardwareTest.Core.Runs.RunResult.Error, result.Result);
        Assert.Equal("Error", result.Verdict);
        Assert.Contains("execution-duration", result.ErrorMessage, StringComparison.Ordinal);
        Assert.Equal(1, trace.OrdinaryDispatches);
        Assert.Equal(1, trace.RecoveryCalls);
        Assert.Equal(new[] { "ordinary-1", "recovery" }, trace.Order);
    }

    [Fact]
    public void Caller_cancellation_is_not_reclassified_as_resource_exhaustion()
    {
        var clock = new FakeClock(DateTimeOffset.Parse("2025-01-01T00:00:00Z"));
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        using var context = Context(clock, ExecutionResourceLimits.Default);
        context.BeginRun(cancellation.Token);

        _ = Assert.Throws<OperationCanceledException>(() => context.ReserveHardwareOperations(1));

        Assert.Equal(0, context.ReservedHardwareOperations);
        Assert.Null(context.ResourceLimitMessage);
    }

    [Fact]
    public void Retention_budget_enforces_rows_and_bytes()
    {
        var rows = new ResultRetentionBudget(maximumRows: 2, maximumBytes: 4_096);
        Assert.True(rows.TryReserve(2, 512));
        Assert.False(rows.TryReserve(1, 512));

        var bytes = new ResultRetentionBudget(maximumRows: 10, maximumBytes: 1_024);
        Assert.True(bytes.TryReserve(1, 768));
        Assert.False(bytes.TryReserve(1, 512));
    }

    private static OpenTapRunContext Context(FakeClock clock, ExecutionResourceLimits limits)
        => new(new AppSettings(), Serilog.Log.Logger, false, clock, false, false, null, limits);

    private static OpenTapSession Session(FakeClock clock, ExecutionResourceLimits limits, bool engineer = false)
        => new(
            new AppSettings { UseMockVisa = true, IsEngineerDebugMode = engineer },
            Serilog.Log.Logger,
            visaBroker: null,
            bench: null,
            cancelExecuteWithToken: false,
            clock: clock,
            nativeOpen: null,
            resourceLimits: limits);

    private static void Bind(OpenTapSession session, TestPlan plan)
        => session.BindPlan(plan, "resource-limits.TapPlan", "Resource limits", null, null);

    private static TestPlan Plan(params ITestStep[] steps)
    {
        var plan = new TestPlan();
        foreach (var step in steps)
        {
            plan.ChildTestSteps.Add(step);
        }

        return plan;
    }

    private static ResultTable SampleTable(double[] values)
        => new("Sample",
        [
            new("Channel", values.Select(_ => "rail").ToArray()),
            new("Value", values),
        ]);

    private sealed class CountingRuntime : IStepRuntime, IExecutionResourceBudget
    {
        public int LastReservation { get; private set; }
        public void ReserveHardwareOperations(int count) => LastReservation = count;
        public void WaitIfPaused() { }
        public OperatorInteractionResponse RequestInteraction(OperatorInteractionRequest request)
            => OperatorInteractionResponse.Cancel(request.Id);
    }

    private sealed class OperationTrace(
        ManualResetEventSlim? recoveryEntered = null,
        ManualResetEventSlim? releaseRecovery = null)
    {
        private readonly ConcurrentQueue<string> _order = new();
        private int _ordinaryDispatches;
        private int _recoveryCalls;

        public int OrdinaryDispatches => Volatile.Read(ref _ordinaryDispatches);
        public int RecoveryCalls => Volatile.Read(ref _recoveryCalls);
        public IReadOnlyList<string> Order => _order.ToArray();

        public void Dispatch()
        {
            var dispatch = Interlocked.Increment(ref _ordinaryDispatches);
            _order.Enqueue($"ordinary-{dispatch}");
        }

        public void Recover()
        {
            _ = Interlocked.Increment(ref _recoveryCalls);
            _order.Enqueue("recovery");
            recoveryEntered?.Set();
            if (releaseRecovery is not null && !releaseRecovery.Wait(TimeSpan.FromSeconds(5)))
            {
                throw new TimeoutException("Fixture did not release independent recovery.");
            }
        }
    }

    private sealed class CountingProducerStep(
        OperationTrace trace,
        int dispatches,
        int declaredOperations,
        Action? afterFirstDispatch = null) : RuntimeAwareTestStep, IExecutionResourceCost
    {
        public int MaximumHardwareOperations => declaredOperations;
        public int MaximumSafetyCleanupOperations => 0;

        public override void Run()
        {
            for (var i = 0; i < dispatches; i++)
            {
                ReserveHardwareOperations(1);
                trace.Dispatch();
                if (i == 0)
                {
                    afterFirstDispatch?.Invoke();
                }
            }

            UpgradeVerdict(Verdict.Pass);
        }
    }

    private sealed class CountingRecoveryStep(OperationTrace trace)
        : RuntimeAwareTestStep, ISafeShutdownStep, IExecutionResourceCost
    {
        public int MaximumHardwareOperations => 0;
        public int MaximumSafetyCleanupOperations => 1;

        public override void Run()
        {
            ReserveSafetyCleanupOperations(1);
            trace.Recover();
            UpgradeVerdict(Verdict.Pass);
        }
    }

    private sealed class ThrowingDmm : HardwareDmm
    {
        public override string QueryIdn() => throw new InvalidOperationException("query");
        public override void ConfigureDcVolts() => throw new InvalidOperationException("configure");
        public override double ReadVoltage() => throw new InvalidOperationException("read");
        public override void OutputOff() { }
        public override void Reset() { }
    }

    private sealed class CountingDmm : HardwareDmm
    {
        public int QueryCalls { get; private set; }
        public int ConfigureCalls { get; private set; }
        public int ReadCalls { get; private set; }
        public int OutputOffCalls { get; private set; }
        public int ResetCalls { get; private set; }
        public int TotalOrdinaryCalls => QueryCalls + ConfigureCalls + ReadCalls;

        public override string QueryIdn()
        {
            QueryCalls++;
            return "COUNTING";
        }

        public override void ConfigureDcVolts() => ConfigureCalls++;
        public override double ReadVoltage()
        {
            ReadCalls++;
            return 1;
        }

        public override void OutputOff() => OutputOffCalls++;
        public override void Reset() => ResetCalls++;
    }

    private sealed class CountingStep : TestStep
    {
        public int RunCalls { get; private set; }
        public override void Run() => RunCalls++;
    }
}
