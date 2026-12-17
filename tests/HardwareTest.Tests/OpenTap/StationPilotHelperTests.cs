using System.Globalization;
using HardwareTest.Core.Reporting;
using HardwareTest.Core.Runs;
using HardwareTest.Core.Settings;
using HardwareTest.Examples.AdvancedProcedure;
using HardwareTest.OpenTap.Host;
using HardwareTest.OpenTap.Plugins.Instruments;
using HardwareTest.Tests.Fixtures;
using InstrumentComponents.Drivers;
using InstrumentComponents.Drivers.Catalog;
using InstrumentComponents.Scpi;
using InstrumentComponents.Workflows;
using Xunit;

namespace HardwareTest.Tests.OpenTap;

[Collection("OpenTapSerial")]
public sealed class StationPilotHelperTests
{
    public StationPilotHelperTests() => _ = PublishedLibraryMetadataFixture.Assembly;

    internal static string LargeInventory()
    {
        var rows = string.Join(",", Enumerable.Range(1, 300).Select(i =>
            $$"""{"channel":{{i}},"slot":{{1 + ((i - 1) / 60)}},"local":{{1 + ((i - 1) % 60)}},"module":"Hp34922A"}"""));
        return $$"""{"commissioning":"NoAutonomousActionsConfirmed","switches":[{{rows}}],"ports":[{"port":1,"slot":6,"local":101,"direction":"Input"}],"clocks":[],"counters":[],"chassisOpenAllAuthorized":false}""";
    }

    [Theory]
    [InlineData(4096)]
    [InlineData(4097)]
    [InlineData(0)]
    public void Large_commissioning_is_bounded_on_both_publication_paths_and_executes_the_switch(int length)
    {
        using var bench = new Bench();
        bench.Router.Close();
        var json = length == 0 ? LargeInventory() : bench.Router.Commissioning.PadRight(length);
        if (length == 0) Assert.InRange(json.Length, 15000, 20000);
        bench.Router.Commissioning = json;
        bench.Router.Open();
        var before = bench.Wire.Count;
        var result = bench.Router.Execute(new SwitchChannelIsClosedRequest(1));
        Assert.True(bench.Wire.Count > before);
        var step = new DeviceOperationStep { Instrument = bench.Router };
        var claims = result.Context.Presentation!.HostClaims;
        Assert.All(claims.Values, value => Assert.InRange(value.Length, 0, 4096));
        Assert.DoesNotContain("Commissioning", claims.Keys);
        Assert.Equal(CommissioningKey.Digest(json), claims[CommissioningKey.DigestClaim]);
        Assert.Equal(CommissioningKey.Reference(json), step.HardwareTestHostCommissioning);
        if (length != 0) return;
        DeviceDriverCatalog.ValidateRequest(bench.Router.Binding, new SwitchCloseChannelRequest(300));
        _ = Assert.Throws<ArgumentException>(() => DeviceDriverCatalog.ValidateRequest(bench.Router.Binding,
            new SwitchOpenChannelsRequest(new ChannelSelection([1, 301]))));
        _ = Assert.Throws<ArgumentException>(() => DeviceDriverCatalog.ValidateRequest(bench.Router.Binding, new DigitalIoReadByteRequest(2)));
    }

    [Fact]
    public async Task Default_commissioning_follows_command_and_legacy_scalar_through_real_plan_and_exports()
    {
        using var temp = new TempDataDirectory();
        using var bench = new Bench();
        bench.Router.Close();
        var json = LargeInventory();
        bench.Router.Commissioning = json;
        var plan = new global::OpenTap.TestPlan();
        foreach (var command in new[] { "SwitchOpenChannel", "SwitchChannelIsClosed" })
        {
            plan.ChildTestSteps.Add(new DeviceOperationStep
            {
                Name = command,
                Instrument = bench.Router,
                Operation = command,
                Arguments = "channel=1",
            });
        }
        var settings = new AppSettings { UseMockVisa = true, DataDirectory = temp.Path, ExportOpenTapResults = true };
        using var context = new OpenTapRunContext(settings, Serilog.Log.Logger);
        var summary = await context.ExecuteAsync(plan, "router", null, null, null, CancellationToken.None, "switch-run",
            (_, _, _, _, _) => { }, (_, name) => name, null, null, null);
        Assert.True(summary.Result == RunResult.Passed, summary.ErrorMessage);
        Assert.Contains("router::ROUT:OPEN (@1001)", bench.Wire);
        Assert.Contains("router::ROUT:CLOS? (@1001)", bench.Wire);
        var sample = Assert.Single(summary.Samples);
        Assert.Null(sample.InstrumentResult);
        Assert.Equal(0, sample.Value);
        Assert.Equal(json, Assert.Single(summary.Commissioning).Definition);
        Assert.Equal(2, summary.CommissioningUses.Count);
        Assert.Contains(summary.CommissioningUses, use => use.StepRunId == sample.StepRunId);
        Assert.All(summary.Steps, step => Assert.NotNull(step.Commissioning));
        var record = new TestRunRecord
        {
            RunId = summary.RunId,
            PlanName = summary.PlanName,
            Result = summary.Result,
            Steps = summary.Steps,
            Samples = summary.Samples,
            StartedAt = summary.StartedAt,
            CompletedAt = summary.CompletedAt,
            Commissioning = summary.Commissioning,
            CommissioningUses = summary.CommissioningUses,
        };
        var store = new FileRunStore(temp.RunsDirectory);
        await store.SaveAsync(record);
        var saved = (await store.LoadAsync(record.RunId))!;
        var directory = Path.Combine(store.GetRunDirectory(record.RunId), "opentap-results");
        Assert.Equal(2, File.ReadAllLines(Path.Combine(directory, "InstrumentComponents.Commissioning.csv")).Length);
        Assert.Equal(3, File.ReadAllLines(Path.Combine(directory, "InstrumentComponents.CommissioningUses.csv")).Length);
        using var reports = new TypstReportService(store, settings);
        Assert.NotEmpty(await reports.CompileReportAsync(saved, ReportKinds.Status));
        saved.Commissioning.Clear();
        _ = await Assert.ThrowsAsync<InvalidDataException>(() => reports.CompileReportAsync(saved, ReportKinds.Certification));
    }

    private static WorkflowOptions Options() => new(TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(2));
    private static StationPilotPlan Plan() => new(1, [1], [2], 1, 0.01, 2, 0.02, 3, TimeSpan.Zero, TimeSpan.Zero, Options(), hostAuthorized: true);
    [Fact]
    public void Actual_registered_vendor_factories_obey_typed_forward_and_cleanup_order_without_raw_procedure_calls()
    {
        using var bench = new Bench(); var report = OwnedStationPilot.Run(bench.Source, bench.Router, bench.Dmm, Plan());
        Assert.True(report.Succeeded, report.PrimaryFailure?.ToString() ?? report.CleanupFailure?.ToString());
        Assert.Equal("MockAddressDeclaredCommandState", report.EvidenceBasis); Assert.Equal(3, report.Observations.Count);
        Assert.Equal(1.25, report.Statistics!.Mean); Assert.Equal(1.25, report.Statistics.Rms);
        Assert.All(report.Transitions, item => { Assert.True(item.Accepted); Assert.True(item.HostEnd >= item.HostStart); });
        Assert.True(report.Transitions.FindIndex(item => item.Phase == "verify-source-off") < report.Transitions.FindIndex(item => item.Phase == "open-old"));
        Assert.True(report.Transitions.FindIndex(item => item.Phase == "verify-new-closed") < report.Transitions.FindIndex(item => item.Phase == "source-enable"));
        Assert.All(report.Cleanup, item => Assert.True(item.Succeeded));
        Assert.False(bench.OutputOn); Assert.Empty(bench.Closed);
        Assert.DoesNotContain(bench.Wire, item => item.Contains("*RST", StringComparison.Ordinal) || item.Contains("ABUS ALL", StringComparison.Ordinal));
    }
    [Fact]
    public void Every_actual_message_fault_preserves_primary_or_cleanup_and_never_enables_before_verified_gates()
    {
        int length; int enableIndex; int cleanupStart;
        using (var baseline = new Bench())
        {
            Assert.True(OwnedStationPilot.Run(baseline.Source, baseline.Router, baseline.Dmm, Plan()).Succeeded);
            length = baseline.Wire.Count; enableIndex = baseline.Wire.FindIndex(value => value == "source::OUTP1 ON");
            cleanupStart = baseline.Wire.FindLastIndex(value => value == "source::OUTP1 OFF");
        }
        Assert.True(enableIndex > 0 && cleanupStart > enableIndex);
        for (int failAt = 0; failAt < length; failAt++)
        {
            using var bench = new Bench { FailAt = failAt };
            var report = OwnedStationPilot.Run(bench.Source, bench.Router, bench.Dmm, Plan());
            Assert.False(report.Succeeded);
            if (failAt < cleanupStart) Assert.NotNull(report.PrimaryFailure);
            else Assert.True(report.CleanupFailure is not null || report.Cleanup.Any(item => !item.Succeeded));
            if (failAt <= enableIndex) Assert.DoesNotContain("source::OUTP1 ON", bench.Wire.Skip(failAt + 1));
            if (report.Cleanup.FirstOrDefault(item => item.Step == "source-off-confirmed") is { Succeeded: false })
                Assert.False(report.Cleanup.Single(item => item.Step == "routes-open").Attempted);
            Assert.DoesNotContain(bench.Wire, item => item.Contains("*RST", StringComparison.Ordinal));
        }
    }
    [Fact]
    public void Competing_contact_change_and_host_close_are_refused_between_readback_and_enable()
    {
        using var bench = new Bench(); bool tested = false;
        bench.OnWire = (kind, message) =>
        {
            if (kind == "router" && message == ":ROUT:CLOS? (@1002)")
            {
                tested = true;
                _ = Assert.Throws<WorkflowException>(() => bench.Router.Invoke(new SwitchOpenChannelsRequest(new ChannelSelection([2]))));
                _ = Assert.Throws<InvalidOperationException>(bench.Source.Close);
            }
        };
        Assert.True(OwnedStationPilot.Run(bench.Source, bench.Router, bench.Dmm, Plan()).Succeeded); Assert.True(tested);
    }
    [Fact]
    public void Procedure_cross_participant_reentry_dispose_and_close_are_refused_until_actual_terminal()
    {
        using var bench = new Bench();
        using var procedure = DeviceProcedure.Reserve([new(bench.Source, [CatalogOperation.DcPowerSupplyOutputStateQuery]), new(bench.Dmm, [CatalogOperation.DmmMeasureVoltageDc])], Options());
        bool checkedReentry = false;
        bench.OnWire = (kind, ignored) =>
        {
            if (kind != "source") return;
            checkedReentry = true;
            _ = Assert.Throws<InvalidOperationException>(() => procedure.Invoke(bench.Dmm, new DmmMeasureVoltageDcRequest(null)));
            _ = Assert.Throws<InvalidOperationException>(procedure.Dispose); _ = Assert.Throws<InvalidOperationException>(bench.Dmm.Close);
        };
        Assert.False(procedure.Invoke(bench.Source, new DcPowerSupplyOutputStateQueryRequest(1)).IntoBoolean()); Assert.True(checkedReentry);
        bench.OnWire = null; Assert.Equal(1.25, procedure.Invoke(bench.Dmm, new DmmMeasureVoltageDcRequest(null)).IntoQuantity().Value);
        procedure.Complete();
    }
    [Fact]
    public void Contention_rolls_back_every_host_pin_without_any_command()
    {
        using var bench = new Bench(); using var occupied = bench.Dmm.ReserveManual([CatalogOperation.DmmMeasureVoltageDc], Options());
        _ = Assert.Throws<InvalidOperationException>(() => DeviceProcedure.Reserve([
            new(bench.Source, [CatalogOperation.DcPowerSupplyOutputStateQuery]), new(bench.Router, [CatalogOperation.SwitchOpenChannels]), new(bench.Dmm, [CatalogOperation.DmmMeasureVoltageDc])], Options()));
        Assert.Empty(bench.Wire); bench.Source.Close(); bench.Router.Close();
    }
    [Fact]
    public void Contradicted_source_off_prevents_all_forward_contact_and_enable_operations()
    {
        using var bench = new Bench { RefuseSourceOff = true };
        var report = OwnedStationPilot.Run(bench.Source, bench.Router, bench.Dmm, Plan());
        Assert.NotNull(report.PrimaryFailure); Assert.Contains(report.Transitions, item => item.Phase == "verify-source-off" && !item.Accepted);
        Assert.DoesNotContain(bench.Wire, item => item.StartsWith("router:", StringComparison.Ordinal) || item == "source::OUTP1 ON");
        Assert.False(report.Cleanup.Single(item => item.Step == "routes-open").Attempted);
    }
    [Fact]
    public void Overload_is_retained_as_diagnostic_and_never_summarized_as_a_valid_reading()
    {
        using var bench = new Bench { DmmReply = "+9.90000000E+37" };
        var report = OwnedStationPilot.Run(bench.Source, bench.Router, bench.Dmm, Plan());
        Assert.False(report.Succeeded); Assert.Null(report.Statistics); Assert.NotNull(report.PrimaryFailure);
        Assert.NotEmpty(report.Observations); Assert.All(report.Observations, observation => Assert.Equal(MeasurementStatus.Overload, observation.Value.Status));
        Assert.False(bench.OutputOn); Assert.Empty(bench.Closed);
    }
    [Fact]
    public void Unknown_route_is_rejected_while_all_resources_are_untouched()
    {
        using var bench = new Bench();
        var invalid = new StationPilotPlan(1, [1], [3], 1, .01, 2, .02, 1, TimeSpan.Zero, TimeSpan.Zero, Options(), hostAuthorized: true);
        _ = Assert.Throws<InvalidOperationException>(() => OwnedStationPilot.Run(bench.Source, bench.Router, bench.Dmm, invalid));
        Assert.Empty(bench.Wire); bench.Source.Close(); bench.Router.Close();
    }
    [Fact]
    public void Withdrawn_route_after_programming_is_rechecked_and_source_enable_is_refused()
    {
        using var bench = new Bench();
        bench.OnWire = (kind, message) => { if (kind == "source" && message.StartsWith(":SOUR1:CURR ", StringComparison.Ordinal)) _ = bench.Closed.Remove(1002); };
        var report = OwnedStationPilot.Run(bench.Source, bench.Router, bench.Dmm, Plan());
        Assert.False(report.Succeeded); Assert.NotNull(report.PrimaryFailure); Assert.DoesNotContain("source::OUTP1 ON", bench.Wire);
        Assert.Contains(report.Transitions, item => item.Phase == "verify-new-closed-before-enable" && !item.Accepted);
    }
    [Fact]
    public void Stop_during_independent_cleanup_suppresses_late_success_and_statistics()
    {
        using var bench = new Bench(); using var stop = new CancellationTokenSource(); int offs = 0;
        bench.OnWire = (kind, message) => { if (kind == "source" && message == ":OUTP1 OFF" && ++offs == 2) stop.Cancel(); };
        var report = OwnedStationPilot.Run(bench.Source, bench.Router, bench.Dmm, Plan(), stop.Token);
        Assert.False(report.Succeeded); Assert.Null(report.Statistics); _ = Assert.IsType<OperationCanceledException>(report.PrimaryFailure);
        _ = Assert.Throws<InvalidOperationException>(report.RequireSuccess); Assert.False(bench.OutputOn); Assert.Empty(bench.Closed);
    }
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Absolute_station_deadline_refuses_first_forward_dispatch_even_when_outer_check_precedes_expiry(bool inherited)
    {
        using var bench = new Bench(); var clock = new AdmissionCrossingClock(inherited);
        var options = new WorkflowOptions(TimeSpan.FromSeconds(inherited ? 3 : 1), TimeSpan.FromSeconds(2), clock);
        if (inherited) options = options.WithForwardOrigin(TimeSpan.Zero);
        var plan = new StationPilotPlan(1, [1], [2], 1, 0.01, 2, 0.02, 3, TimeSpan.Zero, TimeSpan.Zero, options, hostAuthorized: true);
        var report = OwnedStationPilot.Run(bench.Source, bench.Router, bench.Dmm, plan);
        Assert.False(report.Succeeded); Assert.Null(report.Statistics);
        Assert.Equal(WorkflowErrorCode.Deadline, Assert.IsType<WorkflowException>(report.PrimaryFailure).Code);
        Assert.Equal(DispatchDisposition.NeverDispatched, Assert.Single(report.Transitions).Dispatch!.Disposition);
        Assert.DoesNotContain(bench.Wire, wire => wire.Contains(":SOUR1:VOLT", StringComparison.Ordinal) || wire == "source::OUTP1 ON");
        Assert.Contains(report.Cleanup, outcome => outcome.Step == "source-off" && outcome.Succeeded);
    }
    [Fact]
    public void An_inherited_expired_or_future_entry_origin_refuses_before_pins_and_preserves_raw_ownership()
    {
        foreach (var origin in new[] { TimeSpan.Zero, TimeSpan.FromSeconds(3) })
        {
            using var bench = new Bench(); var clock = new FixedClock(TimeSpan.FromSeconds(2));
            var options = new WorkflowOptions(TimeSpan.FromSeconds(1), clock: clock).WithForwardOrigin(origin);
            var plan = new StationPilotPlan(1, [1], [2], 1, 0.01, 2, 0.02, 3, TimeSpan.Zero, TimeSpan.Zero, options, hostAuthorized: true);
            _ = Assert.ThrowsAny<Exception>(() => OwnedStationPilot.Run(bench.Source, bench.Router, bench.Dmm, plan));
            _ = Assert.Throws<WorkflowException>(() => DeviceProcedure.Reserve([new(bench.Dmm, [CatalogOperation.DmmMeasureVoltageDc])], options));
            Assert.Empty(bench.Wire);
            using var owner = bench.Dmm.ReserveManual([CatalogOperation.DmmMeasureVoltageDc], Options()); owner.Complete();
        }
    }
    [Fact]
    public void Route_revoked_while_selected_route_closes_refuses_programming_and_enable()
    {
        using var bench = new Bench();
        bench.OnWire = (kind, message) => { if (kind == "router" && message == ":ROUT:CLOS? (@1002)") _ = bench.Closed.Add(1001); };
        var report = OwnedStationPilot.Run(bench.Source, bench.Router, bench.Dmm, Plan());
        Assert.False(report.Succeeded);
        Assert.Contains(report.Transitions, transition => transition.Phase == "verify-old-open-before-program" && !transition.Accepted);
        Assert.DoesNotContain(bench.Wire, wire => wire.StartsWith("source::SOUR1:", StringComparison.Ordinal) || wire == "source::OUTP1 ON");
    }
    private sealed class AdmissionCrossingClock(bool inherited) : IWorkflowClock
    {
        private int _reads;
        public TimeSpan Now => TimeSpan.FromMilliseconds(++_reads switch { 1 => inherited ? 2000 : 0, <= 8 => inherited ? 2100 : 100, 9 => inherited ? 2900 : 900, _ => inherited ? 3020 : 1020 });
        public void Delay(TimeSpan delay, CancellationToken token) => token.ThrowIfCancellationRequested();
        public ValueTask DelayAsync(TimeSpan delay, CancellationToken token) { token.ThrowIfCancellationRequested(); return ValueTask.CompletedTask; }
    }
    private sealed class FixedClock(TimeSpan now) : IWorkflowClock
    {
        public TimeSpan Now => now;
        public void Delay(TimeSpan delay, CancellationToken token) => token.ThrowIfCancellationRequested();
        public ValueTask DelayAsync(TimeSpan delay, CancellationToken token) { token.ThrowIfCancellationRequested(); return ValueTask.CompletedTask; }
    }
    private sealed class Bench : IScpiConnector, IDisposable
    {
        private readonly Func<TimeSpan, IScpiConnector>? _previous = RegisteredDevices.Connector;
        private readonly Func<DeviceBinding, DeviceBinding>? _resolver = RegisteredDevices.BindingResolver;
        internal RegisteredInstrument Source { get; } = new() { DriverId = "keysight.e3631a", Outputs = "psu:1", VisaAddress = "MOCK::SOURCE", ExecutionPolicy = DeviceExecutionPolicy.OwnedWorkflows };
        internal RegisteredInstrument Router { get; } = new()
        {
            DriverId = "keysight.34980a",
            VisaAddress = "MOCK::ROUTER",
            ExecutionPolicy = DeviceExecutionPolicy.OwnedWorkflows,
            Commissioning = "{\"commissioning\":\"NoAutonomousActionsConfirmed\",\"switches\":[{\"channel\":1,\"slot\":1,\"local\":1,\"module\":\"Hp34937A\"},{\"channel\":2,\"slot\":1,\"local\":2,\"module\":\"Hp34937A\"}],\"ports\":[],\"clocks\":[],\"counters\":[],\"chassisOpenAllAuthorized\":false}"
        };
        internal RegisteredInstrument Dmm { get; } = new() { DriverId = "keysight.34401a", Commissioning = "GpibScpiConfirmed", VisaAddress = "MOCK::DMM", ExecutionPolicy = DeviceExecutionPolicy.OwnedWorkflows };
        internal readonly List<string> Wire = []; internal readonly HashSet<int> Closed = [1001];
        internal int FailAt = -1; internal bool OutputOn, RefuseSourceOff; internal string DmmReply = "+1.25000000E+00";
        internal Action<string, string>? OnWire;
        internal Bench()
        {
            RegisteredDevices.BindingResolver = null; RegisteredDevices.Connector = _ => this;
            try { Source.Open(); Router.Open(); Dmm.Open(); }
            catch { Dispose(); throw; }
        }
        public IMessageIo Open(DriverOpenContext context) => new Io(this, context.Candidate.Endpoint.Address switch { "MOCK::SOURCE" => "source", "MOCK::ROUTER" => "router", "MOCK::DMM" => "dmm", _ => throw new InvalidOperationException("Unexpected endpoint") });
        private void Record(string kind, string message)
        {
            Wire.Add(kind + ":" + message); OnWire?.Invoke(kind, message);
            if (Wire.Count - 1 == FailAt) throw new DriverException(DriverErrorKind.Transport, "Injected finite wire fault " + FailAt.ToString(CultureInfo.InvariantCulture));
        }
        public void Dispose()
        {
            try { Source.Close(); Router.Close(); Dmm.Close(); }
            finally { RegisteredDevices.Connector = _previous; RegisteredDevices.BindingResolver = _resolver; }
        }
        private sealed class Io(Bench bench, string kind) : IMessageIo
        {
            public MessageCapabilities Capabilities => new(BoundedQueries: true, AddressedClear: true, ExclusiveSession: true);
            public void Write(string message)
            {
                bench.Record(kind, message);
                if (kind == "source")
                {
                    if (message == ":OUTP1 ON")
                    {
                        bench.OutputOn = true;
                    }
                    else if (message == ":OUTP1 OFF") { if (!bench.RefuseSourceOff) bench.OutputOn = false; }
                    else if (!message.StartsWith(":SOUR1:VOLT ", StringComparison.Ordinal) && !message.StartsWith(":SOUR1:CURR ", StringComparison.Ordinal))
                    {
                        throw new InvalidOperationException("Unexpected source command " + message);
                    }
                }
                else if (kind == "router" && (message.StartsWith(":ROUT:OPEN (@", StringComparison.Ordinal) || message.StartsWith(":ROUT:CLOS (@", StringComparison.Ordinal)))
                {
                    var channels = message[(message.IndexOf('@') + 1)..^1].Split(',').Select(value => int.Parse(value, CultureInfo.InvariantCulture));
                    foreach (var channel in channels) { if (message.StartsWith(":ROUT:OPEN", StringComparison.Ordinal)) _ = bench.Closed.Remove(channel); else _ = bench.Closed.Add(channel); }
                }
                else
                {
                    throw new InvalidOperationException("Unexpected mock command " + message);
                }
            }
            public string Query(string message)
            {
                bench.Record(kind, message);
                if (kind == "source" && message == ":OUTP1?") return bench.OutputOn || bench.RefuseSourceOff ? "1" : "0";
                if (kind == "dmm" && message == ":MEAS:VOLT:DC? DEF,DEF") return bench.DmmReply;
                if (kind == "router")
                {
                    if (message is "*STB?" or ":SYST:ABUS:INT:SIM?") return "0";
                    if (message == "*OPC?") return "1";
                    if (message.StartsWith(":ROUT:CLOS? (@", StringComparison.Ordinal)) return bench.Closed.Contains(int.Parse(message[(message.IndexOf('@') + 1)..^1], CultureInfo.InvariantCulture)) ? "1" : "0";
                }
                throw new InvalidOperationException("Unexpected mock query " + message);
            }
            public void Dispose() { }
        }
    }
}

file static class TransitionIndex
{
    public static int FindIndex(this IReadOnlyList<StationTransition> entries, Func<StationTransition, bool> predicate)
    { for (int i = 0; i < entries.Count; i++) if (predicate(entries[i])) return i; return -1; }
}
