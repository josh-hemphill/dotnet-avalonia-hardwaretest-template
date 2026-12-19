using System.Text.Json;
using HardwareTest.Core.Hardware;
using HardwareTest.Core.Runs;
using HardwareTest.Core.Settings;
using HardwareTest.Core.StationHealth;
using HardwareTest.OpenTap.Host;
using HardwareTest.OpenTap.Plugins.Basic;
using HardwareTest.OpenTap.Plugins.Instruments;
using HardwareTest.Tests.Fixtures;
using InstrumentComponents.Drivers;
using InstrumentComponents.Drivers.Catalog;
using InstrumentComponents.Scpi;
using InstrumentComponents.Workflows;
using OpenTap;
using Xunit;

namespace HardwareTest.Tests.OpenTap;

[Collection("OpenTapSerial")]
public sealed partial class DeviceRecoveryTests
{
    private const string Address = "GPIB218::7::INSTR";
    private const string Grant = """[["GPIB218::7::INSTR","keysight.34401a","DmmMeasureVoltageDc"]]""";
    private static readonly DmmMeasureVoltageDcRequest Read = new(null);

    public DeviceRecoveryTests() => _ = PublishedLibraryMetadataFixture.Assembly;

    private static RegisteredInstrument Dmm(bool owned = true) => new()
    {
        Name = "Meter", VisaAddress = Address, DriverId = "keysight.34401a", Commissioning = "GpibScpiConfirmed",
        ExecutionPolicy = owned ? DeviceExecutionPolicy.OwnedWorkflows : DeviceExecutionPolicy.LegacySeparateCalls
    };

    private sealed class Wire : IScpiConnector
    {
        internal readonly List<string> Calls = [];
        internal int Opens, Closes;
        internal Action? OnClear { get; set; }
        internal Action? OnQuery { get; set; }
        internal string Response = "+1.25000000E+00";
        internal bool Timeout = true;
        internal bool OutputOn;
        internal bool Addressed = true;
        internal Exception? OpenFailure, CloseFailure;
        public IMessageIo Open(DriverOpenContext context)
        {
            if (OpenFailure is not null) throw OpenFailure;
            Opens++;
            return new Port(this);
        }
        private sealed class Port(Wire wire) : IMessageIo
        {
            public MessageCapabilities Capabilities => new(65536, EndOfMessage: true, RawMessages: true, StatusByte: true,
                AddressedClear: wire.Addressed, BoundedQueries: true, ExclusiveSession: true);
            public void Dispose()
            {
                wire.Closes++;
                if (wire.CloseFailure is not null) throw wire.CloseFailure;
            }
            public void Write(string message)
            {
                wire.Calls.Add(message);
                if (wire.Timeout) throw new DriverException(DriverErrorKind.Timeout, "scripted write timeout");
            }
            public string QueryBounded(string message, int maxBytes) => Query(message);
            public string Query(string message)
            {
                wire.Calls.Add(message);
                if (message is "*STB?" or ":SYST:ABUS:INT:SIM?") return "0";
                if (message == "*OPC?") return "1";
                if (message == ":OUTP1?") return wire.OutputOn ? "1" : "0";
                wire.OnQuery?.Invoke();
                if (wire.Timeout) throw new DriverException(DriverErrorKind.Timeout, "scripted transfer timeout");
                return wire.Response;
            }
            public void DeviceClear()
            {
                wire.Calls.Add("addressed clear");
                wire.OnClear?.Invoke();
                wire.Timeout = false;
            }
        }
    }

    public class RecoveryStep : TestStep, IRegisteredDeviceStep, IExecutionResourceCost
    {
        public RegisteredInstrument Instrument { get; set; } = null!;
        public int MaximumHardwareOperations => 256;
        public int MaximumSafetyCleanupOperations => 0;
        internal Action<RegisteredInstrument> Body = null!;
        internal Exception? Unexpected;
        internal Verdict Outcome = Verdict.Pass;
        public override void Run()
        {
            try { Body(Instrument); UpgradeVerdict(Outcome); }
            catch (Exception error) { Unexpected = error; throw; }
        }
    }

    private static async Task<OpenTapRunSummary> Run(Wire wire, RecoveryStep step, string? grant = Grant, RecoveryStep? second = null,
        CancellationToken stop = default, IScpiConnector? transport = null, Action<OpenTapRunContext>? attach = null,
        TestStep? builtIn = null)
    {
        using var root = new TempDataDirectory();
        using var context = new OpenTapRunContext(new AppSettings { UseMockVisa = true, DataDirectory = root.Path }, Serilog.Log.Logger);
        var plan = new TestPlan();
        attach?.Invoke(context);
        plan.ChildTestSteps.Add(builtIn ?? step);
        if (second is not null) plan.ChildTestSteps.Add(second);
        var previous = RegisteredDevices.Connector;
        var authority = Environment.GetEnvironmentVariable(DeviceRecoveryPolicy.Variable);
        try
        {
            Environment.SetEnvironmentVariable(DeviceRecoveryPolicy.Variable, grant);
            RegisteredDevices.Connector = _ => transport ?? wire;
            var summary = await context.ExecuteAsync(plan, "Recovery", null, null, null, stop, "test",
                (_, _, _, _, _) => { }, (_, name) => name, null, null, null);
            Assert.Null(step.Unexpected);
            Assert.Null(second?.Unexpected);
            Assert.Equal(wire.Opens, wire.Closes);
            Assert.True(wire.Opens > 0, summary.ErrorMessage);
            return summary;
        }
        finally
        {
            RegisteredDevices.Connector = previous;
            Environment.SetEnvironmentVariable(DeviceRecoveryPolicy.Variable, authority);
        }
    }

    private static Exception Fail(RegisteredInstrument meter)
    {
        var error = Assert.Throws<DriverException>(() => meter.Invoke(Read));
        Assert.Equal(DriverErrorKind.Timeout, error.Kind);
        return error;
    }

    [Theory]
    [InlineData(false, Verdict.Pass, RunResult.Passed)]
    [InlineData(true, Verdict.Pass, RunResult.Passed)]
    [InlineData(true, Verdict.Fail, RunResult.Failed)]
    [InlineData(true, Verdict.Error, RunResult.Error)]
    [InlineData(true, Verdict.Aborted, RunResult.Cancelled)]
    public async Task Direct_retry_uses_one_clear_and_preserves_the_engine_verdict(bool owned, Verdict verdict, RunResult expected)
    {
        var wire = new Wire();
        var step = new RecoveryStep
        {
            Instrument = Dmm(owned),
            Outcome = verdict,
            Body = meter =>
            {
                var error = Fail(meter);
                meter.RecoverSession(error);
                Assert.Equal(1.25, meter.Invoke(new DmmMeasureVoltageDcRequest(null)).IntoQuantity().Value);
            }
        };
        var run = await Run(wire, step);
        Assert.True(run.Result == expected, run.ErrorMessage);
        Assert.Equal(new[] { ":MEAS:VOLT:DC? DEF,DEF", "addressed clear", ":MEAS:VOLT:DC? DEF,DEF" }, wire.Calls);
        var transitions = new List<string> { "DeviceOperationFailed", "DeviceRecoveryRequested", "DeviceRecoverySucceeded", "DeviceRetryStarted", "DeviceRetrySucceeded" };
        if (expected == RunResult.Cancelled) transitions.Add("DeviceRetryAborted");
        else if (expected != RunResult.Error) transitions.Add("DeviceFaultResolved");
        Assert.Equal(transitions, run.Events.Select(mark => mark.Name));
        Assert.All(run.Events, mark => Assert.Equal(step.Id, mark.ProducerStepId));
        Assert.NotNull(Assert.Single(run.Events.Select(mark => mark.StepRunId).Distinct()));
        var audit = run.Events.Select(mark => JsonSerializer.Deserialize(mark.Label!, DeviceAuditJson.Default.DeviceAuditEvent)!).ToArray();
        Assert.Equal(Address, Assert.Single(audit.Select(item => item.Endpoint).Distinct()));
        Assert.NotEqual(Guid.Empty, Assert.Single(audit.Select(item => item.Attempt).Distinct()));
        Assert.NotEqual(Guid.Empty, Assert.Single(audit.Select(item => item.Generation).Distinct()));
        Assert.Equal(1, Assert.Single(audit.Select(item => item.FaultSequence).Distinct()));
        Assert.Equal(2, audit[3].Sequence);
        Assert.Contains("scripted transfer timeout", audit[0].Detail);
    }

    [Fact]
    public async Task Procedure_retires_its_owner_and_uses_a_new_reservation_on_the_same_open_device()
    {
        var wire = new Wire();
        var run = await Run(wire, new()
        {
            Instrument = Dmm(),
            Body = meter =>
            {
                using var procedure = DeviceProcedure.Reserve([new(meter, [Read.Operation])], new(TimeSpan.FromSeconds(5)));
                var error = Assert.Throws<DriverException>(() => procedure.Invoke(meter, Read));
                Assert.Throws<InvalidOperationException>(() => meter.RecoverSession(error));
                procedure.RecoverSession(meter, error);
                Assert.Equal(1.25, procedure.Invoke(meter, Read).IntoQuantity().Value);
                Assert.Equal(new[] { Read.Operation, CatalogOperation.DeviceClear, Read.Operation },
                    procedure.Dispatches(meter).Select(d => d.Operation));
                procedure.Complete();
            }
        });
        Assert.True(run.Result == RunResult.Passed, run.ErrorMessage);
        var item = Assert.Single(run.Events, e => e.Name == "DeviceFaultResolved");
        var audit = JsonSerializer.Deserialize(item.Label!, DeviceAuditJson.Default.DeviceAuditEvent)!;
        Assert.NotNull(audit.Reservation);
        Assert.NotNull(audit.Replacement);
        Assert.NotEqual(audit.Reservation, audit.Replacement);
        Assert.Equal(1, wire.Opens);
        Assert.Equal(3, wire.Calls.Count);
    }
    [Theory]
    [InlineData("caught")]
    [InlineData("raw clear")]
    [InlineData("no retry")]
    [InlineData("wrong slot")]
    [InlineData("manual")]
    [InlineData("overload")]
    [InlineData("retry failed")]
    [InlineData("second fault")]
    public async Task A_clear_or_different_success_is_not_proof_of_recovery(string mode)
    {
        var wire = new Wire();
        var run = await Run(wire, new()
        {
            Instrument = Dmm(mode != "raw clear"),
            Body = meter =>
            {
                var error = Fail(meter);
                if (mode == "caught") return;
                if (mode == "raw clear") meter.Invoke(new DeviceClearRequest());
                else meter.RecoverSession(error);
                if (mode == "no retry") return;
                if (mode == "wrong slot") meter.Execute(Read, authoredLogicalSlot: "Different");
                if (mode == "manual")
                {
                    using var lease = meter.ReserveManual([Read.Operation], new(TimeSpan.FromSeconds(1)));
                    lease.Complete();
                }
                if (mode == "overload") wire.Response = "+9.90000000E+37";
                if (mode == "retry failed") { wire.Timeout = true; Fail(meter); return; }
                meter.Invoke(Read);
                if (mode == "second fault") { wire.Timeout = true; Fail(meter); }
            }
        });
        Assert.Equal(RunResult.Error, run.Result);
        Assert.Contains("scripted transfer timeout", run.ErrorMessage);
        Assert.Equal(mode == "second fault" ? 1 : 0, run.Events.Count(e => e.Name == "DeviceFaultResolved"));
        if (mode == "retry failed") Assert.Contains(run.Events, e => e.Name == "DeviceRetryFailed");
        if (mode == "overload") Assert.Contains(run.Events, e => e.Name == "DeviceRetryRejected");
    }

    [Theory]
    [InlineData(null, 10d)]
    [InlineData(10d, null)]
    public async Task A_changed_range_cannot_resolve_a_fault_and_the_audit_retains_the_original(double? original, double? changed)
    {
        var run = await Run(new(), new()
        {
            Instrument = Dmm(),
            Body = meter =>
            {
                var read = new DmmMeasureVoltageDcRequest(original);
                var error = Assert.Throws<DriverException>(() => meter.Invoke(read));
                Assert.Equal(DriverErrorKind.Timeout, error.Kind);
                meter.RecoverSession(error);
                meter.Invoke(new DmmMeasureVoltageDcRequest(changed));
                meter.Invoke(read);
            }
        });
        Assert.Equal(RunResult.Error, run.Result);
        Assert.Single(run.Events, mark => mark.Name == "DeviceRetryRejected");
        Assert.DoesNotContain(run.Events, mark => mark.Name == "DeviceFaultResolved");
        Assert.All(run.Events, mark =>
            Assert.Equal(original, JsonSerializer.Deserialize(mark.Label!, DeviceAuditJson.Default.DeviceAuditEvent)!.Range));
    }

    [Fact]
    public async Task Invalid_range_cannot_break_fault_recording()
    {
        var run = await Run(new(), new()
        {
            Instrument = Dmm(),
            Body = meter => Assert.Throws<DriverException>(() => meter.Invoke(new DmmMeasureVoltageDcRequest(double.NaN)))
        });
        Assert.Equal(RunResult.Error, run.Result);
        var failed = Assert.Single(run.Events, mark => mark.Name == "DeviceOperationFailed");
        Assert.Equal(double.NaN, JsonSerializer.Deserialize(failed.Label!, DeviceAuditJson.Default.DeviceAuditEvent)!.Range);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("malformed")]
    [InlineData("""[["GPIB218::07::INSTR","keysight.34401a","DmmMeasureVoltageDc"]]""")]
    [InlineData("""[["GPIB218::8::INSTR","keysight.34401a","DmmMeasureVoltageDc"]]""")]
    [InlineData("""[["GPIB218::7::INSTR","keysight.34410a","DmmMeasureVoltageDc"]]""")]
    [InlineData("""[["GPIB218::7::INSTR","keysight.34401a","DmmMeasureVoltageAc"]]""")]
    [InlineData("""[["GPIB218::7::INSTR","keysight.34401a","DmmMeasureVoltageDc"],["GPIB218::7::INSTR","keysight.34401a","DmmRead"]]""")]
    public async Task Recovery_requires_an_explicit_well_formed_grant(string? grant)
    {
        var wire = new Wire();
        var run = await Run(wire, new()
        {
            Instrument = Dmm(),
            Body = meter => { var error = Fail(meter); Assert.Throws<UnauthorizedAccessException>(() => meter.RecoverSession(error)); }
        }, grant);
        Assert.Equal(RunResult.Error, run.Result);
        Assert.Single(wire.Calls);
        Assert.Equal("DeviceRecoveryFailed", run.Events.Last().Name);
    }

    private sealed class PolicySink : Serilog.Core.ILogEventSink
    {
        public List<Serilog.Events.LogEvent> Events { get; } = [];
        public void Emit(Serilog.Events.LogEvent logEvent) => Events.Add(logEvent);
    }

    [Fact]
    public void Malformed_station_policy_warns_once_and_denies_the_whole_list_without_disclosing_it()
    {
        var sink = new PolicySink();
        using var log = new Serilog.LoggerConfiguration().WriteTo.Sink(sink).CreateLogger();
        foreach (var ignored in new string?[] { null, "", "  ", "[]" })
            Assert.False(DeviceRecoveryPolicy.Read(ignored, log).Allows(Address, "keysight.34401a", Read.Operation));
        Assert.True(DeviceRecoveryPolicy.Read(Grant, log).Allows(Address, "keysight.34401a", Read.Operation));
        Assert.Empty(sink.Events);
        var rule = Grant[1..^1];
        foreach (var invalid in new[] { "malformed", "{}", new string('x', 32769), $"[{rule},{rule}]", $"[{rule},[]]" })
        {
            var policy = DeviceRecoveryPolicy.Read(invalid, log);
            Assert.False(policy.Allows(Address, "keysight.34401a", Read.Operation));
            var warning = Assert.Single(sink.Events);
            Assert.Equal(Serilog.Events.LogEventLevel.Warning, warning.Level);
            Assert.Contains(DeviceRecoveryPolicy.Variable, warning.RenderMessage());
            Assert.DoesNotContain(Address, warning.RenderMessage());
            Assert.DoesNotContain(invalid, warning.RenderMessage());
            sink.Events.Clear();
        }
    }

    [Theory]
    [InlineData("unsupported")]
    [InlineData("failed")]
    [InlineData("caller stop")]
    [InlineData("run stop")]
    public async Task No_recovery_credit_on_missing_support_clear_failure_or_stop(string mode)
    {
        using var stop = new CancellationTokenSource();
        var wire = new Wire { Addressed = mode != "unsupported" };
        wire.OnClear = () =>
        {
            if (mode == "failed") throw new DriverException(DriverErrorKind.Transport, "clear rejected");
            stop.Cancel();
        };
        var run = await Run(wire, new()
        {
            Instrument = Dmm(),
            Body = meter =>
            {
                var error = Fail(meter);
                Assert.NotNull(Record.Exception(() => meter.RecoverSession(error, mode == "caller stop" ? stop.Token : default)));
            }
        }, stop: mode == "run stop" ? stop.Token : default);
        Assert.Equal(RunResult.Error, run.Result);
        Assert.Equal(mode == "unsupported" ? 1 : 2, wire.Calls.Count);
        Assert.Equal("DeviceRecoveryFailed", run.Events.Last().Name);
    }

    [Fact]
    public async Task A_subsequent_step_cannot_finish_the_retry()
    {
        var resource = Dmm();
        var run = await Run(new(), new() { Instrument = resource, Body = meter => meter.RecoverSession(Fail(meter)) },
            second: new() { Instrument = resource, Body = meter => meter.Invoke(Read) });
        Assert.Equal(RunResult.Error, run.Result);
        Assert.DoesNotContain(run.Events, e => e.Name == "DeviceRetryStarted");
    }

    [Fact]
    public async Task Wrong_exception_other_endpoint_and_reentry_cannot_appropriate_a_fault()
    {
        var wire = new Wire();
        var run = await Run(wire, new()
        {
            Instrument = Dmm(),
            Body = meter =>
            {
                var first = Fail(meter);
                var other = Dmm();
                other.Name = "Other";
                other.VisaAddress = "GPIB218::8::INSTR";
                other.Open();
                try
                {
                    var second = Fail(other);
                    Assert.Throws<InvalidOperationException>(() => meter.RecoverSession(second));
                    Assert.Throws<InvalidOperationException>(() => other.RecoverSession(first));
                    Assert.Throws<InvalidOperationException>(() => meter.RecoverSession(new DriverException(DriverErrorKind.Timeout, first.Message)));
                    wire.OnClear = () =>
                    {
                        Assert.Throws<InvalidOperationException>(() => meter.RecoverSession(first));
                        Assert.Throws<InvalidOperationException>(meter.Close);
                    };
                    meter.RecoverSession(first);
                    meter.Invoke(Read);
                }
                finally { other.Close(); }
            }
        });
        Assert.Equal(RunResult.Error, run.Result);
        Assert.Contains("GPIB218::8::INSTR", run.ErrorMessage);
        Assert.DoesNotContain(Address, run.ErrorMessage);
        Assert.Single(run.Events, e => e.Name == "DeviceFaultResolved");
        Assert.Equal(1, wire.Calls.Count(c => c == "addressed clear"));
    }

    [Fact]
    public async Task Reopen_at_identical_endpoint_is_a_new_generation()
    {
        var wire = new Wire();
        var run = await Run(wire, new()
        {
            Instrument = Dmm(),
            Body = meter =>
            {
                var stale = Fail(meter);
                meter.Close();
                meter.Open();
                var current = Fail(meter);
                Assert.Throws<InvalidOperationException>(() => meter.RecoverSession(stale));
                meter.RecoverSession(current);
                wire.OnQuery = () => Assert.Throws<InvalidOperationException>(() => meter.RecoverSession(current));
                meter.Invoke(Read);
            }
        });
        Assert.Equal(RunResult.Error, run.Result);
        Assert.Equal(2, wire.Opens);
        Assert.Equal(2, run.Events.Select(e => JsonSerializer.Deserialize(e.Label!, DeviceAuditJson.Default.DeviceAuditEvent)!.Generation).Distinct().Count());
        Assert.Single(run.Events, e => e.Name == "DeviceFaultResolved");
    }

    public sealed class ShutdownStep : RecoveryStep, ISafeShutdownStep;

    [Fact]
    public async Task A_shutdown_step_cannot_rehabilitate_a_run()
    {
        var wire = new Wire();
        var run = await Run(wire, new ShutdownStep
        {
            Instrument = Dmm(),
            Body = meter => { var error = Fail(meter); Assert.Throws<UnauthorizedAccessException>(() => meter.RecoverSession(error)); }
        });
        Assert.Single(wire.Calls);
        Assert.Equal(RunResult.Error, run.Result);
    }

    [Fact]
    public async Task Composite_failure_cannot_be_hidden_by_a_caught_incomplete_report()
    {
        var run = await Run(new(), new()
        {
            Instrument = Dmm(),
            Body = meter =>
            {
                var report = meter.Sample(new(Read, Unit.Volt, 1, TimeSpan.Zero, new(TimeSpan.FromSeconds(5))));
                Assert.NotEqual(WorkflowTermination.Complete, report.Termination);
                Assert.Throws<InvalidOperationException>(() => meter.RecoverSession(report.PrimaryFailure!));
            }
        });
        Assert.Equal(RunResult.Error, run.Result);
        AssertWorkflowFailure(run);
    }

    private static void AssertWorkflowFailure(OpenTapRunSummary run)
    {
        Assert.Equal(RunResult.Error, run.Result);
        Assert.Contains("scripted transfer timeout", run.ErrorMessage);
        Assert.Equal(1, run.ErrorMessage!.Split("Device workflow ended").Length - 1);
    }

    [Fact]
    public async Task Built_in_series_and_registered_owner_report_one_composite_failure()
    {
        var run = await Run(new(), new(), builtIn: new DeviceScalarSeriesStep { Instrument = Dmm(), Count = 1 });
        AssertWorkflowFailure(run);
    }

    [Fact]
    public async Task Retired_SDK_reservation_rejects_matching_operation_after_reacquisition()
    {
        var wire = new Wire();
        var run = await Run(wire, new()
        {
            Instrument = Dmm(),
            Body = meter =>
            {
                using var old = meter.ReserveManual([Read.Operation], new(TimeSpan.FromSeconds(5)));
                Assert.Throws<DriverException>(() => old.Invoke(Read));
                old.RetireOwnedState(addressedDeviceClearAuthorized: true);
                using var replacement = meter.ReserveManual([Read.Operation], new(TimeSpan.FromSeconds(5)));
                Assert.Equal(WorkflowErrorCode.InvalidOwner, Assert.Throws<WorkflowException>(() => old.Invoke(Read)).Code);
                Assert.Equal(1.25, replacement.Invoke(Read).IntoQuantity().Value);
                replacement.Complete();
            }
        });
        Assert.Equal(3, wire.Calls.Count);
        Assert.Equal(RunResult.Error, run.Result);
        Assert.Contains("manual DmmMeasureVoltageDc", run.ErrorMessage);
        Assert.DoesNotContain(run.Events, e => e.Name == "DeviceFaultResolved");
    }
    private sealed class FaultBroker(Wire wire) : IVisaBroker
    {
        public Task<IVisaSession> OpenAsync(string resourceName, CancellationToken cancellationToken = default)
        {
            if (wire.OpenFailure is not null) throw wire.OpenFailure;
            wire.Opens++;
            return Task.FromResult<IVisaSession>(new Lease(resourceName, wire));
        }

        private sealed class Lease(string name, Wire wire) : IVisaSession, IBoundedVisaQuery
        {
            public string ResourceName => name;
            public int IoTimeoutMilliseconds { get; set; }
            public bool SupportsBoundedQuery => true;
            public Task WriteAsync(string command, CancellationToken cancellationToken = default) => throw new InvalidOperationException(command);
            public Task<string> QueryBoundedAsync(string command, int maxBytes, CancellationToken cancellationToken)
                => QueryAsync(command, cancellationToken);
            public Task<string> QueryAsync(string command, CancellationToken cancellationToken = default)
                => throw new DriverException(DriverErrorKind.Timeout, "scripted transfer timeout");
            public ValueTask DisposeAsync()
            {
                wire.Closes++;
                if (wire.CloseFailure is not null) throw wire.CloseFailure;
                return ValueTask.CompletedTask;
            }
        }
    }

    [Fact]
    public async Task The_same_broker_and_wrapper_failure_is_one_fault_with_both_diagnostics()
    {
        var wire = new Wire();
        var run = await Run(wire, new() { Instrument = Dmm(), Body = meter => Fail(meter) },
            transport: new BrokerDeviceConnector(new FaultBroker(wire), TimeSpan.FromSeconds(5)));
        Assert.Equal(RunResult.Error, run.Result);
        var diagnostic = Assert.Single(run.Events, item => item.Name == "DeviceOperationFailed").Label;
        Assert.Contains("DmmMeasureVoltageDc", diagnostic);
        Assert.Contains("query)", diagnostic);
        Assert.Equal(1, run.ErrorMessage!.Split("query)").Length - 1);
    }

    [Theory]
    [InlineData(1, RunResult.Passed)]
    [InlineData(2, RunResult.Error)]
    public async Task Commissioned_single_relay_open_resolves_only_the_same_channel(int retryChannel, RunResult expected)
    {
        var router = Router();
        var wire = new Wire();
        var run = await Run(wire, new()
        {
            Instrument = router,
            Body = instrument =>
            {
                var open = new SwitchOpenChannelRequest(1);
                var error = Assert.Throws<DriverException>(() => instrument.Invoke(open));
                instrument.RecoverSession(error);
                instrument.Invoke(new SwitchOpenChannelRequest((uint)retryChannel));
            }
        }, """[["GPIB218::7::INSTR","keysight.34980a","SwitchOpenChannel"]]""");
        Assert.Equal(expected, run.Result);
        Assert.Equal(retryChannel == 1, run.Events.Any(mark => mark.Name == "DeviceFaultResolved"));
        Assert.All(run.Events.Where(mark => mark.Name.StartsWith("Device", StringComparison.Ordinal)),
            mark => Assert.Equal(1u, JsonSerializer.Deserialize(mark.Label!, DeviceAuditJson.Default.DeviceAuditEvent)!.Channel));
        Assert.Equal(new[]
        {
            "*STB?", ":SYST:ABUS:INT:SIM?", ":ROUT:OPEN (@1001)", "addressed clear",
            "*STB?", ":SYST:ABUS:INT:SIM?", $":ROUT:OPEN (@100{retryChannel})", "*OPC?", "*STB?", "*STB?"
        }, wire.Calls);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task Changed_retry_cannot_dispatch_while_paused(bool procedure, bool changedSlot)
    {
        var wire = new Wire();
        using var cancel = new CancellationTokenSource();
        using var watchdog = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        OpenTapRunContext host = null!;
        var run = await Run(wire, new()
        {
            Instrument = Router(),
            Body = router =>
            {
                using var owner = procedure ? DeviceProcedure.Reserve([new(router, [CatalogOperation.SwitchOpenChannel], [1, 2])],
                    new(TimeSpan.FromSeconds(30))) : null;
                void Open(uint channel, CancellationToken token = default)
                {
                    var request = new SwitchOpenChannelRequest(channel);
                    if (owner is null) router.Execute(request, token);
                    else owner.Invoke(router, request, token);
                }
                var original = Assert.Throws<DriverException>(() => Open(1));
                if (owner is null) router.RecoverSession(original);
                else owner.RecoverSession(router, original);
                var name = router.Name;
                host.Pause();
                try
                {
                    if (changedSlot) router.Name = "Another slot";
                    cancel.CancelAfter(TimeSpan.FromMilliseconds(50));
                    Assert.ThrowsAny<OperationCanceledException>(() => Open(changedSlot ? 1u : 2u, cancel.Token));
                    Assert.True(host.Control.IsPaused);
                    Assert.False(watchdog.IsCancellationRequested);
                }
                finally { router.Name = name; host.Resume(); }
            }
        }, """[["GPIB218::7::INSTR","keysight.34980a","SwitchOpenChannel"]]""", stop: watchdog.Token, attach: context => host = context);
        Assert.Equal(new[] { "*STB?", ":SYST:ABUS:INT:SIM?", ":ROUT:OPEN (@1001)", "addressed clear" }, wire.Calls);
        Assert.Equal(RunResult.Error, run.Result);
        Assert.Contains(run.Events, item => item.Name == "DeviceRetryRejected");
        Assert.DoesNotContain(run.Events, item => item.Name == "DeviceFaultResolved");
        Assert.False(StationHealthRecorder.ShouldPersist(ProgramKinds.StationHealth, run.Result,
            [new() { MetricKey = StationHealthRecorder.OffsetMetric, RowVerdict = "Pass" }]));
    }

    [Theory]
    [InlineData(false, false, true)]
    [InlineData(false, true, true)]
    [InlineData(false, false, false)]
    [InlineData(false, true, false)]
    [InlineData(true, false, true)]
    [InlineData(true, true, true)]
    public async Task Recovered_meter_cannot_hide_another_resource_lifecycle_failure(bool broker, bool close, bool owned)
    {
        var other = new Wire();
        var failure = new IOException(close ? "injected release failure" : "injected setup failure");
        if (close) other.CloseFailure = failure;
        else other.OpenFailure = failure;
        var run = await Run(new(), new()
        {
            Instrument = Dmm(),
            Body = meter =>
            {
                meter.RecoverSession(Fail(meter));
                meter.Invoke(Read);
                var second = Dmm(owned);
                second.Name = "Other";
                second.VisaAddress = broker ? (close ? "GPIB219::9::INSTR" : "GPIB220::9::INSTR") : "GPIB218::9::INSTR";
                var previous = RegisteredDevices.Connector;
                try
                {
                    RegisteredDevices.Connector = timeout => broker ? new BrokerDeviceConnector(new FaultBroker(other), timeout) : other;
                    if (close) second.Open();
                    var observed = close ? Record.Exception(second.Close) : Record.Exception(second.Open);
                    Assert.NotNull(observed);
                    Assert.Contains(failure.Message, observed.ToString());
                }
                finally { RegisteredDevices.Connector = previous; }
            }
        });
        Assert.Equal(RunResult.Error, run.Result);
        Assert.Single(run.Events, item => item.Name == "DeviceFaultResolved");
        Assert.Equal(1, run.ErrorMessage!.Split(failure.Message).Length - 1);
        Assert.Contains("::9::INSTR", run.ErrorMessage);
        Assert.False(StationHealthRecorder.ShouldPersist(ProgramKinds.StationHealth, run.Result,
            [new() { MetricKey = StationHealthRecorder.OffsetMetric, RowVerdict = "Pass" }]));
    }

    [Theory]
    [InlineData("direct")]
    [InlineData("composite")]
    [InlineData("manual")]
    public async Task Stop_after_clear_blocks_forward_admission_even_without_a_caller_token(string mode)
    {
        OpenTapRunContext host = null!;
        var wire = new Wire();
        var run = await Run(wire, new()
        {
            Instrument = Dmm(),
            Body = meter =>
            {
                meter.RecoverSession(Fail(meter));
                host.Abort();
                var options = new WorkflowOptions(TimeSpan.FromSeconds(5));
                Assert.ThrowsAny<OperationCanceledException>(() =>
                {
                    if (mode == "direct") meter.Invoke(new DmmMeasureVoltageDcRequest(10));
                    else if (mode == "composite") meter.Sample(new(Read, Unit.Volt, 1, TimeSpan.Zero, options));
                    else meter.ReserveManual([Read.Operation], options).Dispose();
                });
            }
        }, attach: context => host = context);
        Assert.Equal(2, wire.Calls.Count);
        Assert.NotEqual(RunResult.Passed, run.Result);
        Assert.DoesNotContain(run.Events, mark => mark.Name == "DeviceFaultResolved");
    }

    private sealed class ForwardClock : IWorkflowClock
    {
        internal Action? OnSample { get; set; }
        public TimeSpan Now
        {
            get { OnSample?.Invoke(); return field; }
            set;
        }
        public void Delay(TimeSpan delay, CancellationToken token) => throw new InvalidOperationException();
        public ValueTask DelayAsync(TimeSpan delay, CancellationToken token) => throw new InvalidOperationException();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Procedure_recovery_cannot_restart_the_forward_deadline(bool expireBeforeClear)
    {
        var clock = new ForwardClock();
        var wire = new Wire { OnClear = () => clock.Now = TimeSpan.FromSeconds(6) };
        var run = await Run(wire, new()
        {
            Instrument = Dmm(),
            Body = meter =>
            {
                using var procedure = DeviceProcedure.Reserve([new(meter, [Read.Operation])], new(TimeSpan.FromSeconds(5), clock: clock));
                var error = Assert.Throws<DriverException>(() => procedure.Invoke(meter, Read));
                if (expireBeforeClear) clock.Now = TimeSpan.FromSeconds(6);
                var expired = Assert.Throws<WorkflowException>(() => procedure.RecoverSession(meter, error));
                Assert.Equal(WorkflowErrorCode.Deadline, expired.Code);
                Assert.Equal(expireBeforeClear ? 1 : 2, procedure.Dispatches(meter).Count);
                var options = new WorkflowOptions(TimeSpan.FromSeconds(1));
                Assert.Equal(WorkflowErrorCode.Reserved, Assert.Throws<WorkflowException>(() => meter.Invoke(Read)).Code);
                Assert.Equal(WorkflowErrorCode.Reserved, Assert.Throws<WorkflowException>(() => meter.ReserveManual([Read.Operation], options)).Code);
                Assert.Equal(WorkflowErrorCode.Reserved, Assert.Throws<WorkflowException>(() => meter.Sample(new(Read, Unit.Volt, 1, TimeSpan.Zero, options))).Code);
            }
        });
        Assert.Equal(RunResult.Error, run.Result);
        Assert.Equal(expireBeforeClear ? 1 : 2, wire.Calls.Count);
        Assert.Equal(!expireBeforeClear, run.Events.Any(e => e.Name == "DeviceReservationRetired"));
        Assert.Equal("DeviceRecoveryFailed", run.Events.Last().Name);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task Paused_workflow_admission_honors_shared_origins_and_detects_clock_regression(bool manual, bool regressed)
    {
        var wire = new Wire { Timeout = false };
        OpenTapRunContext host = null!;
        var run = await Run(wire, new()
        {
            Instrument = Dmm(),
            Body = meter =>
            {
                using var watchdog = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                var clock = new ForwardClock { Now = TimeSpan.FromSeconds(4) };
                var options = new WorkflowOptions(TimeSpan.FromSeconds(5), clock: clock).WithForwardOrigin(TimeSpan.Zero);
                var samples = 0;
                clock.OnSample = () =>
                {
                    if (++samples == 2) clock.Now = TimeSpan.FromSeconds(regressed ? 3 : 5);
                };
                host.Pause();
                try
                {
                    var error = Assert.Throws<WorkflowException>(() =>
                    {
                        if (manual) meter.ReserveManual([Read.Operation], options, watchdog.Token).Dispose();
                        else meter.Sample(new(Read, Unit.Volt, 1, TimeSpan.Zero, options), watchdog.Token);
                    });
                    Assert.Equal(regressed ? WorkflowErrorCode.InvalidPlan : WorkflowErrorCode.Deadline, error.Code);
                    Assert.True(host.Control.IsPaused);
                    Assert.False(watchdog.IsCancellationRequested);
                }
                finally { host.Resume(); }
            }
        }, grant: null, attach: context => host = context);
        Assert.Empty(wire.Calls);
        Assert.Equal(RunResult.Error, run.Result);
    }

    [Theory]
    [InlineData("first")]
    [InlineData("clear")]
    [InlineData("retry")]
    public async Task Procedure_pause_expires_before_resume_and_leaves_source_cleanup_available(string phase)
    {
        var clock = new ForwardClock();
        var wire = new Wire { Timeout = false };
        OpenTapRunContext host = null!;
        var run = await Run(wire, new()
        {
            Instrument = Dmm(),
            Body = meter =>
            {
                var source = new RegisteredInstrument
                {
                    Name = "Source", DriverId = "keysight.e3631a", Outputs = "psu:1",
                    VisaAddress = "GPIB218::8::INSTR", ExecutionPolicy = DeviceExecutionPolicy.OwnedWorkflows
                };
                source.Open();
                try
                {
                    using var procedure = DeviceProcedure.Reserve([
                        new(meter, [Read.Operation]),
                        new(source, [CatalogOperation.DcPowerSupplyOutputEnable, CatalogOperation.DcPowerSupplyOutputStateQuery])
                    ], new(TimeSpan.FromSeconds(5), clock: clock));
                    procedure.Invoke(source, new DcPowerSupplyOutputEnableRequest(1, true));
                    Exception? error = null;
                    if (phase != "first")
                    {
                        wire.Timeout = true;
                        error = Assert.Throws<DriverException>(() => procedure.Invoke(meter, Read));
                        if (phase == "retry") procedure.RecoverSession(meter, error);
                        wire.Timeout = false;
                    }
                    var before = wire.Calls.Count;
                    host.Pause();
                    try
                    {
                        using var watchdog = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                        var samples = 0;
                        clock.OnSample = () =>
                        {
                            if (++samples == 2) clock.Now = TimeSpan.FromSeconds(5);
                        };
                        Exception? failure;
                        try
                        {
                            failure = Record.Exception(() =>
                            {
                                if (phase == "clear") procedure.RecoverSession(meter, error!, watchdog.Token);
                                else procedure.Invoke(meter, Read, watchdog.Token);
                            });
                        }
                        finally
                        {
                            clock.OnSample = null;
                            var supply = procedure.Binding(source).ClientId;
                            var results = procedure.Cleanup(new CleanupPlan([
                                new("off", supply, new CleanupAction.DisableDcOutput(1), true),
                                new("verify", supply, new CleanupAction.VerifyDcOutputOff(1), true, ["off"])
                            ]));
                            Assert.All(results, result => Assert.True(result.Succeeded));
                        }
                        Assert.True(host.Control.IsPaused);
                        Assert.Equal(new[] { ":OUTP1 OFF", ":OUTP1?" }, wire.Calls.Skip(before));
                        Assert.Equal(WorkflowErrorCode.Deadline, Assert.IsType<WorkflowException>(failure).Code);
                        Assert.False(watchdog.IsCancellationRequested);
                    }
                    finally { host.Resume(); }
                }
                finally { source.Close(); }
            }
        }, grant: phase == "first" ? null : Grant, attach: context => host = context);
        Assert.Equal(":OUTP1 ON", wire.Calls.First());
        Assert.Equal(RunResult.Error, run.Result);
        Assert.DoesNotContain(run.Events, mark => mark.Name == "DeviceFaultResolved");
        Assert.False(StationHealthRecorder.ShouldPersist(ProgramKinds.StationHealth, run.Result,
            [new() { MetricKey = StationHealthRecorder.OffsetMetric, RowVerdict = "Pass" }]));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task Paused_clear_and_retry_observe_independent_cancellation_without_resume(bool cancelReservation, bool retry)
    {
        var wire = new Wire();
        using var cancel = new CancellationTokenSource();
        using var watchdog = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        OpenTapRunContext context = null!;
        var run = await Run(wire, new()
        {
            Instrument = Dmm(),
            Body = meter =>
            {
                var caller = cancelReservation ? CancellationToken.None : cancel.Token;
                using var procedure = DeviceProcedure.Reserve([new(meter, [Read.Operation])], new(TimeSpan.FromSeconds(30)),
                    cancelReservation ? cancel.Token : CancellationToken.None);
                var error = Assert.Throws<DriverException>(() => procedure.Invoke(meter, Read));
                if (retry) procedure.RecoverSession(meter, error, caller);
                context.Pause();
                try
                {
                    cancel.CancelAfter(TimeSpan.FromMilliseconds(50));
                    Assert.ThrowsAny<OperationCanceledException>(() =>
                    {
                        if (retry) procedure.Invoke(meter, Read, caller);
                        else procedure.RecoverSession(meter, error, caller);
                    });
                    Assert.False(watchdog.IsCancellationRequested);
                    Assert.True(context.Control.IsPaused);
                }
                finally { context.Resume(); }
            }
        }, stop: watchdog.Token, attach: host => context = host);
        Assert.Equal(retry ? 2 : 1, wire.Calls.Count);
        Assert.Equal(RunResult.Error, run.Result);
        Assert.Contains(run.Events, e => e.Name == (retry ? "DeviceRetryFailed" : "DeviceRecoveryFailed"));
        Assert.DoesNotContain(run.Events, e => e.Name == "DeviceFaultResolved");
    }

    [AllowAnyChild]
    public sealed class ParentStep : RecoveryStep
    {
        public override void Run()
        {
            _ = RunChildSteps();
            base.Run();
        }
    }

    public sealed class PassiveStep : TestStep
    {
        public override void Run() => UpgradeVerdict(Verdict.Pass);
    }

    [AllowAnyChild]
    public sealed class AggregatingStep : RecoveryStep
    {
        internal Verdict ChildVerdict;
        public override void Run()
        {
            ChildVerdict = RunChildStep(ChildTestSteps.Single(), false).Verdict;
            Verdict = Outcome;
        }
    }

    [Theory]
    [InlineData(Verdict.Pass, Verdict.Pass, RunResult.Passed, "Pass")]
    [InlineData(Verdict.Pass, Verdict.Fail, RunResult.Failed, "Fail")]
    [InlineData(Verdict.Fail, Verdict.Pass, RunResult.Failed, "Fail")]
    [InlineData(Verdict.Fail, Verdict.Fail, RunResult.Failed, "Fail")]
    [InlineData(Verdict.Fail, Verdict.Error, RunResult.Error, "Error")]
    [InlineData(Verdict.Fail, Verdict.Aborted, RunResult.Cancelled, "Aborted")]
    [InlineData(Verdict.Error, Verdict.Pass, RunResult.Error, "Error")]
    [InlineData(Verdict.Aborted, Verdict.Pass, RunResult.Error, "Error")]
    [InlineData(Verdict.Aborted, Verdict.Fail, RunResult.Error, "Error")]
    [InlineData(Verdict.Aborted, Verdict.Aborted, RunResult.Cancelled, "Aborted")]
    public async Task A_parent_cannot_upgrade_a_retried_child_verdict(Verdict childVerdict, Verdict aggregate, RunResult expected, string verdict)
    {
        var parent = new AggregatingStep { Instrument = Dmm(), Outcome = aggregate };
        var child = new RecoveryStep
        {
            Instrument = parent.Instrument,
            Outcome = childVerdict,
            Body = meter =>
            {
                meter.RecoverSession(Fail(meter));
                meter.Invoke(Read);
            }
        };
        parent.ChildTestSteps.Add(child);
        var run = await Run(new(), parent);
        Assert.Null(child.Unexpected);
        Assert.Equal(childVerdict, parent.ChildVerdict);
        Assert.Equal(expected, run.Result);
        Assert.Equal(verdict, run.Verdict);
        if (childVerdict is Verdict.Pass or Verdict.Fail)
        {
            var resolved = Assert.Single(run.Events, mark => mark.Name == "DeviceFaultResolved");
            Assert.Equal(child.Id, resolved.ProducerStepId);
            Assert.Equal(childVerdict.ToString(), JsonSerializer.Deserialize(resolved.Label!, DeviceAuditJson.Default.DeviceAuditEvent)!.Detail);
        }
        else
        {
            Assert.DoesNotContain(run.Events, mark => mark.Name == "DeviceFaultResolved");
            if (childVerdict == Verdict.Aborted)
                Assert.Equal(child.Id, Assert.Single(run.Events, mark => mark.Name == "DeviceRetryAborted").ProducerStepId);
            if (expected == RunResult.Error) Assert.Contains("scripted transfer timeout", run.ErrorMessage);
        }

        // An independent passing metric must never qualify a failed or aborted child.
        StoredSample[] samples = [new() { MetricKey = StationHealthRecorder.OffsetMetric, RowVerdict = "Pass" }];
        Assert.Equal(expected is RunResult.Passed or RunResult.Failed,
            StationHealthRecorder.ShouldPersist(ProgramKinds.StationHealth, run.Result, samples));
        var health = StationHealthRecorder.Create("station", "health", "run", run.Result, samples, HardwareTest.Core.Time.SystemClock.Instance);
        Assert.Equal(expected switch
        {
            RunResult.Passed => StationHealthVerdicts.Pass,
            RunResult.Failed => StationHealthVerdicts.Fail,
            _ => StationHealthVerdicts.Error
        }, health.Verdict);
    }

    [Fact]
    public async Task Parent_owns_recovery_after_a_child_has_completed()
    {
        var parent = new ParentStep
        {
            Instrument = Dmm(),
            Body = meter =>
            {
                meter.RecoverSession(Fail(meter));
                meter.Invoke(Read);
            }
        };
        parent.ChildTestSteps.Add(new PassiveStep());
        var run = await Run(new(), parent);
        Assert.Equal(RunResult.Passed, run.Result);
        Assert.Single(run.Events, mark => mark.Name == "DeviceFaultResolved");
        Assert.All(run.Events, mark => Assert.Equal(parent.Id, mark.ProducerStepId));
    }

    [Theory]
    [InlineData("Setup")]
    [InlineData("Cleanup")]
    public async Task No_recovery_from_inside_an_excluded_ancestor(string name)
    {
        var wire = new Wire();
        var child = new RecoveryStep
        {
            Instrument = Dmm(),
            Body = meter =>
            {
                var error = Fail(meter);
                Assert.Throws<UnauthorizedAccessException>(() => meter.RecoverSession(error));
            }
        };
        var group = new TestGroupStep { Name = name };
        group.ChildTestSteps.Add(child);
        var run = await Run(wire, child, builtIn: group);
        Assert.Single(wire.Calls);
        Assert.Equal("DeviceRecoveryFailed", run.Events.Last().Name);
        Assert.Equal(RunResult.Error, run.Result);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Parent_cannot_adopt_its_childs_failure_or_pending_retry(bool childClears)
    {
        var wire = new Wire();
        var instrument = Dmm();
        Exception? fault = null;
        var child = new RecoveryStep
        {
            Instrument = instrument,
            Body = meter =>
            {
                fault = Fail(meter);
                if (childClears) meter.RecoverSession(fault);
            }
        };
        var parent = new ParentStep
        {
            Instrument = instrument,
            Body = meter =>
            {
                Assert.NotNull(fault);
                if (childClears) meter.Invoke(Read);
                else Assert.Throws<InvalidOperationException>(() => meter.RecoverSession(fault));
            }
        };
        parent.ChildTestSteps.Add(child);
        var run = await Run(wire, parent);
        Assert.Null(child.Unexpected);
        Assert.Equal(RunResult.Error, run.Result);
        Assert.Equal(childClears ? 3 : 1, wire.Calls.Count);
        Assert.DoesNotContain(run.Events, mark => mark.Name == "DeviceFaultResolved");
        Assert.All(run.Events, mark => Assert.Equal(child.Id, mark.ProducerStepId));
    }

    private static RegisteredInstrument Router()
    {
        var router = Dmm();
        router.DriverId = "keysight.34980a";
        router.Commissioning = """
            {"commissioning":"NoAutonomousActionsConfirmed","switches":[{"channel":1,"slot":1,"local":1,"module":"Hp34937A"},
             {"channel":2,"slot":1,"local":2,"module":"Hp34937A"}],
             "ports":[],"clocks":[],"counters":[],"chassisOpenAllAuthorized":false}
            """;
        return router;
    }

    [Theory]
    [InlineData("clear")]
    [InlineData("deadline")]
    [InlineData("replacement")]
    public async Task A_retired_router_cannot_suppress_independent_source_cleanup(string interruption)
    {
        var clock = new ForwardClock();
        using var stop = new CancellationTokenSource();
        var wire = new Wire
        {
            OnClear = () =>
            {
                if (interruption == "clear") stop.Cancel();
                else if (interruption == "deadline") clock.Now = TimeSpan.FromSeconds(6);
                // The replacement SDK reservation samples the forward clock.
                // Cancel the recovery caller only, leaving cleanup available.
                else clock.OnSample = stop.Cancel;
            }
        };
        var run = await Run(wire, new()
        {
            Instrument = Router(),
            Body = router =>
            {
                var source = new RegisteredInstrument
                {
                    Name = "Source", DriverId = "keysight.e3631a", Outputs = "psu:1",
                    VisaAddress = "GPIB218::8::INSTR", ExecutionPolicy = DeviceExecutionPolicy.OwnedWorkflows
                };
                source.Open();
                try
                {
                    using var procedure = DeviceProcedure.Reserve([
                        new(router, [CatalogOperation.SwitchOpenChannel, CatalogOperation.SwitchOpenChannels], [1]),
                        new(source, [CatalogOperation.DcPowerSupplyOutputEnable, CatalogOperation.DcPowerSupplyOutputStateQuery])
                    ], new(TimeSpan.FromSeconds(5), clock: clock));
                    var error = Assert.Throws<DriverException>(() => procedure.Invoke(router, new SwitchOpenChannelRequest(1)));
                    var failure = Record.Exception(() => procedure.RecoverSession(router, error, stop.Token));
                    Assert.NotNull(failure);
                    if (interruption == "replacement")
                    {
                        clock.OnSample = null;
                        Assert.IsAssignableFrom<OperationCanceledException>(failure);
                        Assert.True(stop.IsCancellationRequested);
                        Assert.Throws<InvalidOperationException>(() => procedure.Invoke(source, new DcPowerSupplyOutputStateQueryRequest(1)));
                        Assert.Throws<InvalidOperationException>(() => procedure.Invoke(router, new SwitchOpenChannelRequest(1)));
                    }
                    var supplyId = procedure.Binding(source).ClientId;
                    var routeId = procedure.Binding(router).ClientId;
                    var off = new CleanupStep("off", supplyId, new CleanupAction.DisableDcOutput(1), true);
                    Assert.Throws<ArgumentNullException>("plan", () => procedure.Cleanup(null!));
                    // Even a blocked action must be validated before the first live dispatch.
                    var invalid = new CleanupPlan([off, new("undeclared", routeId, new CleanupAction.VerifyChannelOpen(1), true)]);
                    Assert.Equal(WorkflowErrorCode.InvalidPlan, Assert.Throws<WorkflowException>(() => procedure.Cleanup(invalid)).Code);
                    Assert.DoesNotContain(":OUTP1 OFF", wire.Calls);
                    var results = procedure.Cleanup(new CleanupPlan([
                        off,
                        new("verify", supplyId, new CleanupAction.VerifyDcOutputOff(1), true, ["off"]),
                        new("open", routeId, new CleanupAction.OpenChannels(new ChannelSelection([1])), true, ["verify"]),
                        new("dependent", supplyId, new CleanupAction.VerifyDcOutputOff(1), true, ["open"]),
                        new("transitive", supplyId, new CleanupAction.VerifyDcOutputOff(1), true, ["dependent"]),
                        new("independent", supplyId, new CleanupAction.VerifyDcOutputOff(1), true, ["verify"])
                    ]));
                    Assert.Equal(new[] { "off", "verify", "open", "dependent", "transitive", "independent" }, results.Select(item => item.Step));
                    Assert.Equal(new[] { CleanupDisposition.Succeeded, CleanupDisposition.Succeeded, CleanupDisposition.Unknown,
                        CleanupDisposition.SkippedUnsafe, CleanupDisposition.SkippedUnsafe, CleanupDisposition.Succeeded }, results.Select(item => item.Disposition));
                    Assert.Equal(routeId, results[2].TargetBinding?.ClientId);
                    Assert.All(results.Skip(2).Take(3), item => Assert.False(item.Attempted));
                }
                finally { source.Close(); }
            }
        }, """[["GPIB218::7::INSTR","keysight.34980a","SwitchOpenChannel"]]""");
        Assert.Equal(RunResult.Error, run.Result);
        Assert.Contains("Procedure cleanup / open", run.ErrorMessage);
        Assert.Equal(new[] { "*STB?", ":SYST:ABUS:INT:SIM?", ":ROUT:OPEN (@1001)", "addressed clear", ":OUTP1 OFF", ":OUTP1?", ":OUTP1?" }, wire.Calls);
        Assert.DoesNotContain(run.Events, e => e.Name == "DeviceFaultResolved");
    }

    [Theory]
    [InlineData("contradiction", RunResult.Error)]
    [InlineData("denied", RunResult.Error)]
    [InlineData("manual first", RunResult.Error)]
    [InlineData("manual only", RunResult.Passed)]
    [InlineData("procedure", RunResult.Passed)]
    public async Task Raw_cleanup_receipts_cannot_prove_a_mixed_recovery(string mode, RunResult expected)
    {
        var wire = new Wire { OutputOn = mode == "contradiction" };
        var run = await Run(wire, new()
        {
            Instrument = Dmm(),
            Body = meter =>
            {
                void Recover()
                {
                    meter.RecoverSession(Fail(meter));
                    meter.Invoke(Read);
                }
                if (mode is not ("manual first" or "manual only")) Recover();
                var supply = new RegisteredInstrument
                {
                    Name = "Source", DriverId = "keysight.e3631a", Outputs = "psu:1",
                    VisaAddress = "GPIB218::8::INSTR", ExecutionPolicy = DeviceExecutionPolicy.OwnedWorkflows
                };
                var options = new WorkflowOptions(TimeSpan.FromSeconds(5));
                var operation = CatalogOperation.DcPowerSupplyOutputStateQuery;
                CleanupPlan Plan(Guid id) => new([new("off", id, new CleanupAction.VerifyDcOutputOff(1), mode != "denied")]);
                supply.Open();
                try
                {
                    if (mode == "procedure")
                    {
                        using var procedure = DeviceProcedure.Reserve([new(supply, [operation])], options);
                        Assert.True(Assert.Single(procedure.Cleanup(Plan(procedure.Binding(supply).ClientId))).Succeeded);
                        procedure.Complete();
                    }
                    else
                    {
                        using var raw = supply.ReserveManual([operation], options);
                        var outcomes = CleanupRunner.Run(Plan(raw.Snapshot.Binding.ClientId), [CleanupParticipant.From(raw)], options);
                        Assert.Equal(mode is "manual first" or "manual only", Assert.Single(outcomes).Succeeded);
                        if (mode == "denied") Assert.Empty(raw.Dispatches);
                        else Assert.True(Assert.Single(raw.Dispatches).ValueValidated);
                        raw.Complete();
                    }
                }
                finally { supply.Close(); }
                if (mode == "manual first") Recover();
            }
        });
        Assert.Equal(expected, run.Result);
        Assert.Equal(expected == RunResult.Passed, StationHealthRecorder.ShouldPersist(ProgramKinds.StationHealth, run.Result,
            [new() { MetricKey = StationHealthRecorder.OffsetMetric, RowVerdict = "Pass" }]));
        if (expected == RunResult.Error)
        {
            Assert.Contains("ReserveManual", run.ErrorMessage);
            Assert.Contains("DeviceProcedure", run.ErrorMessage);
            Assert.Single(run.Events, mark => mark.Name == "DeviceRecoveryUnverified");
            Assert.DoesNotContain(run.Events, mark => mark.Name == "DeviceFaultResolved");
        }
    }

    [Theory]
    [InlineData("workflow")]
    [InlineData("cleanup")]
    [InlineData("observer only")]
    [InlineData("multicast")]
    public async Task Diagnostic_observer_cannot_rewrite_fault_accounting(string mode)
    {
        var wire = new Wire();
        var notifications = new List<string>();
        var run = await Run(wire, new()
        {
            Instrument = Dmm(),
            Body = meter =>
            {
                var original = RegisteredDevices.OperationFailure;
                void Observe(string action, Exception error)
                {
                    notifications.Add(action);
                    throw new IOException("Observer unavailable", error);
                }
                try
                {
                    RegisteredDevices.OperationFailure = mode == "multicast" ? original + Observe : Observe;
                    meter.RecoverSession(Fail(meter));
                    meter.Invoke(Read);
                    if (mode == "workflow")
                    {
                        wire.Timeout = true;
                        var report = meter.Sample(new(Read, Unit.Volt, 1, TimeSpan.Zero, new(TimeSpan.FromSeconds(5))));
                        Assert.NotEqual(WorkflowTermination.Complete, report.Termination);
                    }
                    if (mode == "cleanup")
                    {
                        var router = Router();
                        router.Name = "Other";
                        router.VisaAddress = "GPIB218::8::INSTR";
                        router.Open();
                        try
                        {
                            using var procedure = DeviceProcedure.Reserve([new(router, [CatalogOperation.SwitchOpenChannels], [1])],
                                new(TimeSpan.FromSeconds(5)));
                            var results = procedure.Cleanup(new CleanupPlan([
                                new("routes", procedure.Binding(router).ClientId, new CleanupAction.OpenChannels(new ChannelSelection([1])), false)
                            ]));
                            Assert.Equal(CleanupDisposition.SkippedUnsafe, Assert.Single(results).Disposition);
                        }
                        finally { router.Close(); }
                    }
                }
                finally { RegisteredDevices.OperationFailure = original; }
            }
        });
        Assert.Single(run.Events, mark => mark.Name == "DeviceFaultResolved");
        if (mode is "workflow" or "cleanup")
        {
            Assert.Equal(RunResult.Error, run.Result);
            var diagnostic = mode == "workflow" ? "Device workflow ended" : "Procedure cleanup / routes";
            Assert.Equal(1, run.ErrorMessage!.Split(diagnostic).Length - 1);
            Assert.Equal(2, notifications.Count);
        }
        else
        {
            Assert.Equal(RunResult.Passed, run.Result);
            Assert.Single(notifications);
        }
        Assert.Contains("DmmMeasureVoltageDc", notifications[0]);
    }
}
