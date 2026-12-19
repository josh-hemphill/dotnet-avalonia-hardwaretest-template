using System.Reflection;
using HardwareTest.Core.Settings;
using HardwareTest.OpenTap.Host;
using HardwareTest.OpenTap.Plugins.Basic;
using HardwareTest.OpenTap.Plugins.Instruments;
using HardwareTest.Tests.Fixtures;
using InstrumentComponents.Drivers;
using InstrumentComponents.Scpi;
using OpenTap;
using Xunit;

namespace HardwareTest.Tests.OpenTap;

[Collection("OpenTapSerial")]
public sealed class PlanDeviceAdmissionTests
{
    public PlanDeviceAdmissionTests() => _ = PublishedLibraryMetadataFixture.Assembly;
    private static void Bind(OpenTapSession session, TestPlan plan) => typeof(OpenTapSession).GetMethod("BindPlan", BindingFlags.Instance | BindingFlags.NonPublic)!
        .Invoke(session, [plan, "admission.TapPlan", "admission", PlanExecutionAdmission.ForBuiltIn("admission", ProgramRequirements.Sample), null, null]);
    private static TestPlan Plan(params ITestStep[] steps) { var plan = new TestPlan(); foreach (var step in steps) plan.ChildTestSteps.Add(step); return plan; }
    [Fact]
    public async Task Worker_snapshot_keeps_hashes_of_the_loaded_buffers_after_sources_change()
    {
        using var root = new TempDataDirectory();
        var path = Path.Combine(root.Path, "provenance.TapPlan");
        var sidecarPath = Path.ChangeExtension(path, ".program.json");
        Plan(new ReentrantStep()).Save(path);
        await File.WriteAllTextAsync(sidecarPath, "{}");
        var expected = new OpenTapProgramArtifactIdentity(
            BenchProgramHandoff.Hash(await File.ReadAllBytesAsync(path)),
            BenchProgramHandoff.Hash(await File.ReadAllBytesAsync(sidecarPath)));
        var session = new OpenTapSession(new AppSettings { UseMockVisa = true });

        await session.LoadPlanAsync(path);
        await File.WriteAllTextAsync(path, "replacement plan bytes");
        await File.WriteAllTextAsync(sidecarPath, "{\"displayName\":\"replacement\"}");
        var snapshot = HardwareTest.OpenTap.Host.Worker.WorkerSnapshot.Capture(session);
        var payload = HardwareTest.OpenTap.Host.Worker.WorkerProtocol.SerializePayload(snapshot,
            HardwareTest.OpenTap.Host.Worker.WorkerJsonContext.Default.WorkerSnapshot);
        var roundTrip = HardwareTest.OpenTap.Host.Worker.WorkerProtocol.ReadPayload(
            new HardwareTest.OpenTap.Host.Worker.WorkerEnvelope { Payload = payload },
            HardwareTest.OpenTap.Host.Worker.WorkerJsonContext.Default.WorkerSnapshot)!;

        Assert.Equal(expected, session.LoadedProgramArtifactIdentity);
        Assert.Equal(expected, roundTrip.LoadedProgramArtifactIdentity);
    }

    [Fact]
    public void Portable_warning_survives_worker_snapshot_and_pure_station_composition_can_resolve_it()
    {
        var resource = new RegisteredInstrument { Name = "DMM", DriverId = "keysight.34401a", VisaAddress = "MOCK::RAW" };
        var plan = Plan(new DeviceOperationStep { Instrument = resource });
        var session = new OpenTapSession(new AppSettings { UseMockVisa = true });
        Bind(session, plan);
        var snapshot = HardwareTest.OpenTap.Host.Worker.WorkerSnapshot.Capture(session);
        var payload = HardwareTest.OpenTap.Host.Worker.WorkerProtocol.SerializePayload(snapshot,
            HardwareTest.OpenTap.Host.Worker.WorkerJsonContext.Default.WorkerSnapshot);
        var roundTrip = HardwareTest.OpenTap.Host.Worker.WorkerProtocol.ReadPayload(
            new HardwareTest.OpenTap.Host.Worker.WorkerEnvelope { Payload = payload },
            HardwareTest.OpenTap.Host.Worker.WorkerJsonContext.Default.WorkerSnapshot)!;
        var unresolved = Assert.Single(roundTrip.InstrumentSlots);
        Assert.Equal("Station inventory or commissioning remains unresolved.", unresolved.ConfigurationWarning);
        Assert.Empty(unresolved.ConfigurationIssue);
        var context = new StationDeviceContext("admission",
            [new("GPIB246::7::INSTR", DriverId: resource.DriverId, Commissioning: "GpibScpiConfirmed")],
            new Dictionary<string, string> { { "DMM", "GPIB246::7::INSTR" } });
        var composed = Assert.Single(InstrumentSlotCollector.FromPlan(plan, context, "admission"));
        Assert.Empty(composed.ConfigurationWarning);
        Assert.Empty(composed.ConfigurationIssue);
        Assert.Equal("GPIB246::7::INSTR", composed.ResourceName);
        Assert.Equal("MOCK::RAW", resource.VisaAddress);
        Assert.Empty(resource.Commissioning);
    }
    [Fact]
    public async Task Early_abort_from_admission_observer_never_enters_the_engine()
    {
        var session = new OpenTapSession(new AppSettings { UseMockVisa = true }); var step = new ReentrantStep(); Bind(session, Plan(step));
        session.PropertyChanged += (_, change) => { if (change.PropertyName == nameof(OpenTapSession.IsExecuting) && session.IsExecuting) session.Abort(); };
        var summary = await session.RunAsync(); Assert.Equal(HardwareTest.Core.Runs.RunResult.Cancelled, summary.Result); Assert.Equal(0, step.Entrances); Assert.False(session.IsExecuting);
    }
    [Fact]
    public async Task Parameter_setter_cannot_admit_a_run_until_the_edit_returns()
    {
        var session = new OpenTapSession(new AppSettings { UseMockVisa = true }); var step = new ReentrantStep(); Bind(session, Plan(step));
        Task<OpenTapRunSummary>? nested = null; step.OnSet = () => nested = session.RunAsync();
        Assert.True(session.TrySetParameter(OpenTapParameterInfo.FormatStepMemberKey(step.Id.ToString(), nameof(ReentrantStep.Value)), "3"));
        Assert.NotNull(nested); _ = await Assert.ThrowsAsync<InvalidOperationException>(() => nested); Assert.Equal(0, step.Entrances); Assert.False(session.IsExecuting);
        step.OnSet = null; Assert.Equal(HardwareTest.Core.Runs.RunResult.Passed, (await session.RunAsync()).Result); Assert.Equal(1, step.Entrances);
    }
    [Fact]
    public async Task Failed_apply_and_failed_rollback_poison_the_plan_until_fresh_load()
    {
        var session = new OpenTapSession(new AppSettings { UseMockVisa = true }); var first = new FragileStep("A") { RefuseOriginal = true }; var second = new FragileStep("B") { RefuseClone = true }; Bind(session, Plan(first, second));
        _ = await Assert.ThrowsAsync<PlanBindingRestoreException>(() => session.RunAsync()); Assert.False(session.IsExecuting);
        var attempts = first.SetAttempts; var failure = await Assert.ThrowsAsync<InvalidOperationException>(() => session.RunAsync()); Assert.Contains("Reload", failure.Message); Assert.Equal(attempts, first.SetAttempts);
        var fresh = new ReentrantStep(); Bind(session, Plan(fresh)); Assert.Equal(HardwareTest.Core.Runs.RunResult.Passed, (await session.RunAsync()).Result);
    }
    [Fact]
    public async Task Readonly_step_reference_uses_station_override_then_restores_raw_address()
    {
        var session = new OpenTapSession(new AppSettings { UseMockVisa = true }); var step = new ReadOnlyResourceStep(); Bind(session, Plan(step));
        await session.ApplyStationAndDutAsync(new(new Dictionary<string, string> { { "read-only", "MOCK::OVERRIDE" } }), new("fixture"));
        var result = await session.RunAsync(); Assert.Equal(HardwareTest.Core.Runs.RunResult.Passed, result.Result);
        Assert.Equal(["MOCK::OVERRIDE"], step.Resource.OpenedAddresses); Assert.Equal("MOCK::RAW", step.Resource.VisaAddress);
    }
    [Fact]
    public void Unrelated_address_resources_are_not_classified_as_native_Gpib_routes()
    {
        var port = new OpaquePort { Name = "DUT", Address = "COM123" }; var step = new OpaquePortStep { Port = port }; var plan = Plan(step);
        using (PlanDeviceOverlay.Apply(plan, new("plan", [new("GPIB246::7::INSTR")]))) Assert.Equal("COM123", port.Address);
        Assert.Equal("COM123", port.Address);
    }
    [Fact]
    public void A_readonly_registered_resource_has_one_composition_owner_until_actual_release()
    {
        var resource = new RegisteredInstrument { Name = "shared", DriverId = "keysight.34461a", VisaAddress = "MOCK::RAW" };
        var a = Plan(new ReadOnlyRegisteredStep(resource)); var b = Plan(new ReadOnlyRegisteredStep(resource));
        var first = PlanDeviceOverlay.Apply(a, new("a", [], new Dictionary<string, string> { { "shared", "MOCK::A" } }));
        try
        {
            Assert.Equal("MOCK::A", resource.EffectiveBinding.Address);
            _ = Assert.Throws<InvalidOperationException>(() => PlanDeviceOverlay.Apply(b, new("b", [], new Dictionary<string, string> { { "shared", "MOCK::B" } })));
            Assert.Equal("MOCK::A", resource.EffectiveBinding.Address);
        }
        finally { first.Dispose(); }
        Assert.Equal("MOCK::RAW", resource.EffectiveBinding.Address);
        using (PlanDeviceOverlay.Apply(b, new("b", [], new Dictionary<string, string> { { "shared", "MOCK::B" } }))) Assert.Equal("MOCK::B", resource.EffectiveBinding.Address);
        Assert.Equal("MOCK::RAW", resource.EffectiveBinding.Address);
    }
    [Fact]
    public void Rebinding_rejects_a_blocking_address_issue_without_publishing_the_candidate()
    {
        var session = new OpenTapSession(new AppSettings { UseMockVisa = true });
        var resource = new SplitAddressResource { Name = "split" };
        Bind(session, Plan(new SplitAddressStep { Resource = resource }));
        var original = Assert.Single(session.InstrumentSlots);
        Assert.False(session.TryBindSlotResource("split", "MOCK::DIFFERENT"));
        Assert.Same(original, Assert.Single(session.InstrumentSlots));
        Assert.Equal("MOCK::RAW", original.ResourceName);
        Assert.Empty(original.ConfigurationIssue);
        Assert.Equal("MOCK::SECONDARY", resource.ResourceName);
        Assert.Equal(0, resource.Opens);
    }

    [Fact]
    public void A_commissioning_warning_alone_does_not_reject_a_valid_binding()
    {
        var session = new OpenTapSession(new AppSettings { UseMockVisa = true });
        var resource = new RegisteredInstrument { Name = "DMM", DriverId = "keysight.34401a", VisaAddress = "MOCK::RAW" };
        Bind(session, Plan(new DeviceOperationStep { Instrument = resource }));
        Assert.True(session.TryBindSlotResource("dmm", "MOCK::CHANGED"));
        var slot = Assert.Single(session.InstrumentSlots);
        Assert.Equal("MOCK::CHANGED", slot.ResourceName);
        Assert.Empty(slot.ConfigurationIssue);
        Assert.NotEmpty(slot.ConfigurationWarning);
        Assert.Equal("MOCK::RAW", resource.VisaAddress);
    }

    [Fact]
    public void A_readonly_selected_address_never_falls_through_to_an_unrelated_writable_field()
    {
        var resource = new SplitAddressResource { Name = "split" }; var plan = Plan(new SplitAddressStep { Resource = resource });
        Assert.False(InstrumentResourceAccess.HasWritableResourceProperty(resource));
        _ = Assert.Throws<InvalidOperationException>(() => PlanDeviceOverlay.Apply(plan, new("plan", [], new Dictionary<string, string> { { "split", "MOCK::OVERRIDE" } })));
        Assert.Equal("MOCK::RAW", resource.VisaAddress); Assert.Equal("MOCK::SECONDARY", resource.ResourceName); Assert.Equal(0, resource.Opens);
    }
    [Fact]
    public async Task Failed_plan_metadata_does_not_publish_a_new_plan_under_the_old_identity()
    {
        var session = new OpenTapSession(new AppSettings { UseMockVisa = true }); var old = new ReentrantStep(); var candidate = new ReentrantStep(); Bind(session, Plan(old));
        _ = Assert.Throws<TargetInvocationException>(() => Bind(session, Plan(new ThrowingResourceStep(), candidate)));
        Assert.Equal(HardwareTest.Core.Runs.RunResult.Passed, (await session.RunAsync()).Result); Assert.Equal(1, old.Entrances); Assert.Equal(0, candidate.Entrances);
    }
    [Fact]
    public void An_outsider_cannot_open_an_original_resource_reserved_by_an_active_composition()
    {
        var resource = new RegisteredInstrument { Name = "slot", DriverId = "keysight.34461a", VisaAddress = "MOCK::RAW" };
        var previous = RegisteredDevices.Connector; var calls = 0;
        RegisteredDevices.Connector = _ => { calls++; throw new InvalidOperationException("Transport must stay untouched."); };
        try
        {
            using (var overlay = PlanDeviceOverlay.Apply(Plan(new ReadOnlyRegisteredStep(resource)), new("plan", [], new Dictionary<string, string> { { "slot", "MOCK::OVERRIDE" } })))
            {
                _ = Assert.Throws<InvalidOperationException>(resource.Open); Assert.Equal(0, calls);
                _ = Assert.Throws<InvalidOperationException>(resource.Close); Assert.Equal(0, calls);
            }
            Assert.Equal("MOCK::RAW", resource.EffectiveBinding.Address);
        }
        finally { RegisteredDevices.Connector = previous; }
    }
    [Fact]
    public async Task Station_edit_validates_and_refreshes_metadata_without_rewriting_raw_resources()
    {
        var session = new OpenTapSession(new() { UseMockVisa = true }); var resource = new RegisteredInstrument { Name = "slot", DriverId = "keysight.34461a" };
        Bind(session, Plan(new DeviceOperationStep { Instrument = resource, Operation = "QueryIdentity" }));
        await session.ApplyStationAndDutAsync(new(new Dictionary<string, string> { { "slot", "MOCK::FIRST" } }), new("first"));
        Assert.Equal("MOCK::FIRST", session.InstrumentSlots.Single().ResourceName); Assert.True(session.InstrumentSlots.Single().SupportsIdentityQuery);
        _ = await Assert.ThrowsAsync<ArgumentException>(() => session.ApplyStationAndDutAsync(new(new Dictionary<string, string> { { "slot", new string('x', 1025) } }), new("bad")));
        Assert.Equal("MOCK::FIRST", session.InstrumentSlots.Single().ResourceName); Assert.Equal("", resource.VisaAddress);
        Assert.False(session.TryBindSlotResource("slot", new string('x', 1025))); Assert.Equal("MOCK::FIRST", session.InstrumentSlots.Single().ResourceName);
        Assert.True(session.TryBindSlotResource("slot", "MOCK::SECOND")); Assert.Equal("MOCK::SECOND", session.InstrumentSlots.Single().ResourceName);
        Assert.Equal("", resource.VisaAddress);
    }

    [Fact]
    public async Task Outcome_only_legacy_rows_keep_the_authored_slot_with_one_shared_open()
    {
        using var root = new TempDataDirectory(); var session = new OpenTapSession(new() { UseMockVisa = true, ExportOpenTapResults = true, DataDirectory = root.Path });
        var first = new OutcomeStep("A", false); var second = new OutcomeStep("B", true); Bind(session, Plan(first, second));
        var previous = RegisteredDevices.Connector; var connector = new NoIoConnector(); RegisteredDevices.Connector = _ => connector;
        try
        {
            var result = await session.RunAsync(runId: "slot-outcome"); Assert.Equal(HardwareTest.Core.Runs.RunResult.Failed, result.Result); Assert.Equal(1, connector.Opens);
            Assert.Empty(result.Samples); var index = Directory.GetFiles(root.Path, "HardwareTest.AuthoredSlots.csv", SearchOption.AllDirectories);
            var lines = File.ReadAllLines(Assert.Single(index)); Assert.Equal(2, lines.Length); Assert.EndsWith(",B,A", lines[1]);
            Assert.Same(first.Raw, first.Instrument); Assert.Same(second.Raw, second.Instrument);
        }
        finally { RegisteredDevices.Connector = previous; }
    }
    [Fact]
    public async Task The_engine_can_open_the_reserved_readonly_registered_resource_in_its_own_context()
    {
        var session = new OpenTapSession(new() { UseMockVisa = true }); var resource = new RegisteredInstrument { Name = "readonly", DriverId = "keysight.34401a", VisaAddress = "MOCK::RAW", Commissioning = "GpibScpiConfirmed" };
        Bind(session, Plan(new ReadOnlyRegisteredStep(resource)));
        await session.ApplyStationAndDutAsync(new(new Dictionary<string, string> { { "readonly", "MOCK::OVERRIDE" } }), new("fixture"));
        var previous = RegisteredDevices.Connector; var connector = new NoIoConnector(); RegisteredDevices.Connector = _ => connector;
        try { var result = await session.RunAsync(); Assert.Equal(HardwareTest.Core.Runs.RunResult.Passed, result.Result); Assert.Equal(1, connector.Opens); Assert.Equal("MOCK::RAW", resource.VisaAddress); }
        finally { RegisteredDevices.Connector = previous; }
    }
    [Fact]
    public async Task Initiating_caller_cannot_close_or_reopen_the_live_composed_engine_owner()
    {
        var session = new OpenTapSession(new() { UseMockVisa = true }); var resource = new RegisteredInstrument { Name = "fixed", DriverId = "keysight.34401a", VisaAddress = "MOCK::RAW", Commissioning = "GpibScpiConfirmed" };
        using var release = new ManualResetEventSlim(); var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Bind(session, Plan(new GatedResourceStep(resource, entered, release)));
        await session.ApplyStationAndDutAsync(new(new Dictionary<string, string> { { "fixed", "MOCK::OVERRIDE" } }), new("fixture"));
        var previous = RegisteredDevices.Connector; var connector = new NoIoConnector(); RegisteredDevices.Connector = _ => connector;
        try
        {
            var run = session.RunAsync();
            try
            {
                await entered.Task.WaitAsync(TimeSpan.FromSeconds(5)); Assert.True(resource.IsConnected);
                _ = Assert.Throws<InvalidOperationException>(resource.Close); _ = Assert.Throws<InvalidOperationException>(resource.Open);
                Assert.Equal(1, connector.Opens); Assert.Equal(0, connector.Closes); Assert.True(resource.IsConnected);
            }
            finally { release.Set(); }
            Assert.Equal(HardwareTest.Core.Runs.RunResult.Passed, (await run.WaitAsync(TimeSpan.FromSeconds(10))).Result);
            Assert.Equal(1, connector.Opens); Assert.Equal(1, connector.Closes); Assert.False(resource.IsConnected); Assert.Equal("MOCK::RAW", resource.VisaAddress);
        }
        finally { RegisteredDevices.Connector = previous; }
    }
    [Fact]
    public async Task Progress_and_property_observers_are_outside_the_live_resource_composition()
    {
        var session = new OpenTapSession(new() { UseMockVisa = true }); var resource = new RegisteredInstrument { Name = "observed", DriverId = "keysight.34401a", VisaAddress = "MOCK::RAW", Commissioning = "GpibScpiConfirmed" };
        using var release = new ManualResetEventSlim(true); var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Bind(session, Plan(new GatedResourceStep(resource, entered, release)));
        var previous = RegisteredDevices.Connector; var connector = new NoIoConnector(); RegisteredDevices.Connector = _ => connector;
        var progressAttempts = 0; var propertyAttempts = 0; var observerFailures = new System.Collections.Concurrent.ConcurrentQueue<Exception>();
        void Attempt(ref int count)
        {
            if (!resource.IsConnected || Interlocked.CompareExchange(ref count, 1, 0) != 0) return;
            try
            {
                _ = Assert.Throws<InvalidOperationException>(resource.Close); _ = Assert.Throws<InvalidOperationException>(resource.Open);
                _ = Task.Run(() => Assert.Throws<InvalidOperationException>(resource.Close)).GetAwaiter().GetResult();
            }
            catch (Exception error) { observerFailures.Enqueue(error); }
        }
        session.PropertyChanged += (_, _) => Attempt(ref propertyAttempts);
        try
        {
            var result = await session.RunAsync(new ImmediateProgress(_ => Attempt(ref progressAttempts))).WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Equal(HardwareTest.Core.Runs.RunResult.Passed, result.Result); Assert.Equal(1, progressAttempts); Assert.Equal(1, propertyAttempts); Assert.Empty(observerFailures);
            Assert.Equal(1, connector.Opens); Assert.Equal(1, connector.Closes); Assert.False(resource.IsConnected);
        }
        finally { RegisteredDevices.Connector = previous; }
    }
    private sealed class ImmediateProgress(Action<OpenTapProgress> report) : IProgress<OpenTapProgress>
    { public void Report(OpenTapProgress value) => report(value); }

    public sealed class GatedResourceStep(RegisteredInstrument resource, TaskCompletionSource entered, ManualResetEventSlim release) : TestStep
    {
        public RegisteredInstrument Resource { get; } = resource;
        public override void Run() { if (!Resource.IsConnected) throw new InvalidOperationException("Engine resource closed before step."); _ = entered.TrySetResult(); if (!release.Wait(TimeSpan.FromSeconds(10))) throw new TimeoutException("Fixture did not release engine."); UpgradeVerdict(Verdict.Pass); }
    }

    public sealed class OutcomeStep : TestStep, IRegisteredDeviceStep, IExecutionResourceCost
    {
        private readonly bool _emit; internal RegisteredInstrument Raw { get; }
        public RegisteredInstrument Instrument { get; set; }
        public int MaximumHardwareOperations => 0;
        public int MaximumSafetyCleanupOperations => 0;
        public OutcomeStep(string name, bool emit)
        { Name = "Outcome_" + name; _emit = emit; Raw = new() { Name = name, VisaAddress = "MOCK::SHARE", DriverId = "keysight.34401a", Commissioning = "GpibScpiConfirmed" }; Instrument = Raw; }
        public override void Run()
        {
            if (_emit) Results.Publish("MeasurementOutcome", ["Channel", "Status", "Unit", "Resource", "Driver", "Operation"], "dc", "Overload", "V", "MOCK::SHARE", "keysight.34401a", "DmmMeasureVoltageDc");
            UpgradeVerdict(_emit ? Verdict.Fail : Verdict.Pass);
        }
    }
    private sealed class NoIoConnector : IScpiConnector
    {
        internal int Opens, Closes;
        public IMessageIo Open(DriverOpenContext context) { Opens++; return new Port(this); }
        private sealed class Port(NoIoConnector owner) : IMessageIo
        {
            public MessageCapabilities Capabilities => new(1000000, EndOfMessage: true, RawMessages: true, BoundedQueries: true, ExclusiveSession: true);
            public void Write(string message) => throw new InvalidOperationException("Unexpected test write.");
            public string Query(string message) => throw new InvalidOperationException("Unexpected test query.");
            public void Dispose() => owner.Closes++;
        }
    }

    public sealed class ReadOnlyRegisteredStep(RegisteredInstrument resource) : TestStep
    { public RegisteredInstrument Resource { get; } = resource; public override void Run() => UpgradeVerdict(Verdict.Pass); }
    public sealed class SplitAddressResource : Instrument
    { public string VisaAddress => "MOCK::RAW"; public string ResourceName { get; set; } = "MOCK::SECONDARY"; public int Opens; public override void Open() { Opens++; base.Open(); } }
    public sealed class SplitAddressStep : TestStep
    { public SplitAddressResource Resource { get; set; } = null!; public override void Run() => UpgradeVerdict(Verdict.Pass); }
    public sealed class ThrowingResourceStep : TestStep
    { public TrackedResource Resource => throw new InvalidOperationException("Metadata getter failed."); public override void Run() => UpgradeVerdict(Verdict.Pass); }

    public sealed class ReentrantStep : TestStep
    {
        public Action? OnSet; public int Entrances;
        public int Value { get; set { OnSet?.Invoke(); field = value; } }
        public override void Run() { Entrances++; UpgradeVerdict(Verdict.Pass); }
    }
    public sealed class FragileStep : TestStep, IRegisteredDeviceStep
    {
        public bool RefuseOriginal, RefuseClone; public int SetAttempts; public readonly RegisteredInstrument Original; private RegisteredInstrument _resource;
        public FragileStep(string name) { Original = new() { Name = name, VisaAddress = "MOCK::" + name, DriverId = "keysight.34401a", Commissioning = "GpibScpiConfirmed" }; _resource = Original; }
        public RegisteredInstrument Instrument { get => _resource; set { SetAttempts++; if (RefuseOriginal && ReferenceEquals(value, Original)) throw new InvalidOperationException("Refused original"); if (RefuseClone && !ReferenceEquals(value, Original)) throw new InvalidOperationException("Refused clone"); _resource = value; } }
        public override void Run() => UpgradeVerdict(Verdict.Pass);
    }
    public sealed class TrackedResource : Instrument
    {
        public string VisaAddress { get; set; } = "MOCK::RAW"; public List<string> OpenedAddresses { get; } = [];
        public override void Open() { OpenedAddresses.Add(VisaAddress); base.Open(); }
    }
    public sealed class ReadOnlyResourceStep : TestStep
    { public TrackedResource Resource { get; } = new() { Name = "read-only" }; public override void Run() => UpgradeVerdict(Verdict.Pass); }
    public sealed class OpaquePort : Instrument { public string Address { get; set; } = string.Empty; }
    public sealed class OpaquePortStep : TestStep { public OpaquePort Port { get; set; } = null!; public override void Run() => UpgradeVerdict(Verdict.Pass); }
}
