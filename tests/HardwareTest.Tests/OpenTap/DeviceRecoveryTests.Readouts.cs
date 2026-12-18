using HardwareTest.Core.Runs;
using HardwareTest.OpenTap.Host;
using HardwareTest.OpenTap.Plugins.Basic;
using HardwareTest.OpenTap.Plugins.Instruments;
using InstrumentComponents.Drivers.Catalog;
using Xunit;

namespace HardwareTest.Tests.OpenTap;

public sealed partial class DeviceRecoveryTests
{
    [Fact]
    public async Task Prepared_legacy_voltage_polling_issues_only_read_queries_during_alignment()
    {
        var wire = new Wire { Timeout = false };
        wire.OnQuery = () => wire.Response = wire.Calls[^1] switch
        {
            ":FUNC?" => "\"VOLT\"",
            ":VOLT:DC:RANG?" => "10",
            ":VOLT:DC:NPLC?" or ":SAMP:COUN?" or ":TRIG:COUN?" => "1",
            ":TRIG:SOUR?" => "IMM",
            ":SYST:ERR?" => "0,\"No error\"",
            ":CALC:STAT?" or ":VOLT:DC:RANG:AUTO?" or ":ZERO:AUTO?" or ":TRIG:DEL?" or ":TRIG:DEL:AUTO?" => "0",
            ":READ?" => "+1.25000000E+00",
            _ => throw new InvalidOperationException(wire.Calls[^1])
        };
        OpenTapRunContext host = null!;
        using var watchdog = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var readings = new List<double>();
        var run = await Run(wire, new()
        {
            Instrument = Dmm(owned: false),
            Body = meter =>
            {
                var setup = new DmmConfigureVoltageDcIntegrationRequest(10, 1);
                var begin = new DmmBeginVoltageDcPollingRequest(true, true);
                var poll = new DmmPollVoltageDcRequest();
                var end = new DmmEndVoltageDcPollingRequest();
                CatalogReply Invoke(CatalogRequest request, CancellationToken stop = default) => meter.Execute(request, stop).Reply;
                Invoke(setup);
                Invoke(begin);
                var first = wire.Calls.Count;
                var prompt = OperatorInteractionRequest.ConfirmOnly("Align") with { Readout = new("Meter", "V") };
                _ = host.RequestInteraction(prompt, stop =>
                {
                    readings.Add(Invoke(poll, stop).IntoQuantity().Value);
                    if (readings.Count == 2) host.Resume(OperatorInteractionResponse.Continue(prompt.Id));
                    return null;
                });
                Assert.Equal(new[] { ":READ?", ":READ?" }, wire.Calls.Skip(first));
                Invoke(end);
            }
        }, grant: null, stop: watchdog.Token, attach: context => host = context);
        Assert.False(watchdog.IsCancellationRequested);
        Assert.Equal(new[] { 1.25, 1.25 }, readings);
        Assert.True(run.Result == RunResult.Passed, run.ErrorMessage);
    }

    [Fact]
    public void Prepared_polling_cannot_be_reserved_as_an_atomic_operation()
    {
        Assert.Throws<ArgumentException>(() => new DeviceProcedureParticipant(Dmm(), [CatalogOperation.DmmPollVoltageDc]));
    }

    [Theory]
    [InlineData(false, false, true)]
    [InlineData(true, false, true)]
    [InlineData(true, true, true)]
    [InlineData(true, true, false)]
    public async Task Prompt_refreshes_preserve_one_original_timeout_until_the_step_handles_it(bool owned, bool procedure, bool recover)
    {
        var wire = new Wire();
        OpenTapRunContext host = null!;
        using var watchdog = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var run = await Run(wire, new()
        {
            Instrument = Dmm(owned),
            Body = meter =>
            {
                using var owner = procedure ? DeviceProcedure.Reserve([new(meter, [Read.Operation])], new(TimeSpan.FromSeconds(10))) : null;
                CatalogReply Measure(CancellationToken stop) => owner is null ? meter.Execute(Read, stop).Reply : owner.Invoke(meter, Read, stop);
                var prompt = OperatorInteractionRequest.ConfirmOnly("Align") with { Readout = new("Meter", "V") };
                Exception? cause = null;
                _ = host.RequestInteraction(prompt, stop =>
                {
                    if (cause is null)
                    {
                        cause = Assert.Throws<InstrumentComponents.Drivers.DriverException>(() => Measure(stop));
                        return null;
                    }
                    // Accelerate the same synchronous refresh loop without sleeping for a minute.
                    for (var tick = 0; tick < 240; tick++)
                        Assert.Throws<InvalidOperationException>(() => Measure(stop));
                    host.Resume(OperatorInteractionResponse.Continue(prompt.Id));
                    return null;
                });
                if (recover)
                {
                    if (owner is null) meter.RecoverSession(cause!);
                    else owner.RecoverSession(meter, cause!);
                    Assert.Equal(1.25, Measure(default).IntoQuantity().Value);
                }
                if (recover) owner?.Complete();
            }
        }, stop: watchdog.Token, attach: context => host = context);
        Assert.False(watchdog.IsCancellationRequested);
        Assert.Equal(recover ? 3 : 1, wire.Calls.Count);
        Assert.Equal(1, run.Events.Count(mark => mark.Name == "DeviceOperationFailed"));
        Assert.Equal(recover ? 1 : 0, run.Events.Count(mark => mark.Name == "DeviceFaultResolved"));
        Assert.Equal(recover ? RunResult.Passed : RunResult.Error, run.Result);
    }

    [Theory]
    [InlineData("keysight.hp8920a", false)]
    [InlineData("keysight.hp8920a", true)]
    [InlineData("tektronix.tds1002", false)]
    [InlineData("tektronix.tds1002", true)]
    [InlineData("keysight.53132a", false)]
    [InlineData("keysight.53132a", true)]
    public async Task Prompt_refreshes_refuse_implicit_source_counter_and_acquisition_setup(string driver, bool procedure)
    {
        var device = Dmm();
        device.DriverId = driver;
        CatalogRequest[] recipes;
        switch (driver)
        {
            case "keysight.hp8920a":
                device.Commissioning = """
                    {"model":"Hp8920A","firmware":"A.18.00","attenuator":"Electronic","inputPower":"Standard",
                     "sourcePort":"RfInOut","receiverInput":"RfInOut","commissioning":"Confirmed"}
                    """;
                recipes = [new RfReceiverMeasureFrequencyRequest(), new RfReceiverMeasurePowerRequest()];
                break;
            case "tektronix.tds1002":
                device.Commissioning = "QualifiedGpibNormalModeConfirmed;Tds2Cm;X1;X1";
                recipes = [new OscilloscopeMeasureVppRequest(1), new OscilloscopeMeasureFrequencyRequest(1)];
                break;
            default:
                recipes = [new CounterMeasureFrequencyRequest(), new CounterMeasurePeriodRequest(), new CounterMeasureTimeIntervalRequest(1, 2)];
                break;
        }
        var wire = new Wire { Timeout = false };
        OpenTapRunContext host = null!;
        var refusals = new List<Exception?>();
        using var watchdog = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var run = await Run(wire, new()
        {
            Instrument = device,
            Body = instrument =>
            {
                using var owner = procedure ? DeviceProcedure.Reserve([new(instrument, recipes.Select(request => request.Operation).ToArray())],
                    new(TimeSpan.FromSeconds(10))) : null;
                var prompt = OperatorInteractionRequest.ConfirmOnly("Align") with { Readout = new("Value", "") };
                _ = host.RequestInteraction(prompt, stop =>
                {
                    foreach (var request in recipes)
                        refusals.Add(Record.Exception(() =>
                        {
                            if (owner is null) instrument.Execute(request, stop);
                            else owner.Invoke(instrument, request, stop);
                        }));
                    if (refusals.Count == 2 * recipes.Length) host.Resume(OperatorInteractionResponse.Continue(prompt.Id));
                    return null;
                });
                Assert.Empty(wire.Calls);
                owner?.Complete();
            }
        }, grant: null, stop: watchdog.Token, attach: context => host = context);
        Assert.False(watchdog.IsCancellationRequested);
        Assert.Equal(2 * recipes.Length, refusals.Count);
        Assert.Equal(recipes.Length, run.Events.Count(mark => mark.Name == "DeviceOperationFailed"));
        Assert.Empty(wire.Calls);
        Assert.All(refusals, error => Assert.IsType<InvalidOperationException>(error));
        Assert.Equal(RunResult.Error, run.Result);
    }

    [Theory]
    [InlineData(false, false, false)]
    [InlineData(true, false, false)]
    [InlineData(true, true, false)]
    [InlineData(false, false, true)]
    [InlineData(true, false, true)]
    [InlineData(true, true, true)]
    public async Task Repeated_prompt_ticks_never_consume_a_pending_retry(bool owned, bool procedure, bool expired)
    {
        var wire = new Wire();
        OpenTapRunContext host = null!;
        var refusals = new List<Exception?>();
        using var watchdog = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var run = await Run(wire, new()
        {
            Instrument = Dmm(owned),
            Body = meter =>
            {
                using var owner = procedure ? DeviceProcedure.Reserve([new(meter, [Read.Operation])], new(TimeSpan.FromSeconds(10))) : null;
                CatalogReply Measure(CancellationToken stop) => owner is null ? meter.Execute(Read, stop).Reply : owner.Invoke(meter, Read, stop);
                var cause = Assert.Throws<InstrumentComponents.Drivers.DriverException>(() => Measure(default));
                if (owner is null) meter.RecoverSession(cause);
                else owner.RecoverSession(meter, cause);
                var prompt = OperatorInteractionRequest.ConfirmOnly("Align") with { Readout = new("Meter", "V") };
                _ = host.RequestInteraction(prompt, stop =>
                {
                    if (expired) host.Resume(OperatorInteractionResponse.Continue(prompt.Id));
                    refusals.Add(Record.Exception(() => Measure(stop)));
                    if (refusals.Count == 3) host.Resume(OperatorInteractionResponse.Continue(prompt.Id));
                    return null;
                });
                Assert.Equal(1.25, Measure(default).IntoQuantity().Value);
                owner?.Complete();
            }
        }, stop: watchdog.Token, attach: context => host = context);
        Assert.False(watchdog.IsCancellationRequested);
        Assert.Equal(expired ? 1 : 3, refusals.Count);
        Assert.Equal(3, wire.Calls.Count);
        Assert.Equal("addressed clear", wire.Calls[1]);
        if (expired) Assert.IsAssignableFrom<OperationCanceledException>(Assert.Single(refusals));
        else Assert.All(refusals, error => Assert.IsType<InvalidOperationException>(error));
        Assert.Equal(1, run.Events.Count(mark => mark.Name == "DeviceRetryStarted"));
        Assert.Contains(run.Events, mark => mark.Name == "DeviceFaultResolved");
        Assert.Equal(RunResult.Passed, run.Result);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Repeated_prompt_ticks_do_not_reconfigure_or_reset_commissioned_totalizers(bool resetAfter)
    {
        var wire = new Wire { Timeout = false };
        var counter = Router();
        counter.Commissioning = """
            {"commissioning":"NoAutonomousActionsConfirmed","switches":[],"ports":[],"clocks":[],
             "counters":[{"channel":3301,"slot":3,"local":301}],"chassisOpenAllAuthorized":false}
            """;
        OpenTapRunContext host = null!;
        var refusals = new List<Exception?>();
        using var watchdog = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var run = await Run(wire, new()
        {
            Instrument = counter,
            Body = instrument =>
            {
                var prompt = OperatorInteractionRequest.ConfirmOnly("Align") with { Readout = new("Pulses", "count") };
                _ = host.RequestInteraction(prompt, stop =>
                {
                    refusals.Add(Record.Exception(() => instrument.Execute(new CounterReadTotalizeChannelRequest(3301, resetAfter), stop)));
                    if (refusals.Count == 2) host.Resume(OperatorInteractionResponse.Continue(prompt.Id));
                    return null;
                });
            }
        }, grant: null, stop: watchdog.Token, attach: context => host = context);
        Assert.False(watchdog.IsCancellationRequested);
        Assert.Equal(2, refusals.Count);
        Assert.Empty(wire.Calls);
        Assert.All(refusals, error => Assert.IsType<InvalidOperationException>(error));
        Assert.Equal(RunResult.Error, run.Result);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task Live_prompt_displays_two_registered_readings_before_confirmation(bool owned, bool procedure)
    {
        var wire = new Wire { Timeout = false };
        OpenTapRunContext host = null!;
        var seen = new List<double?>();
        using var watchdog = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var run = await Run(wire, new()
        {
            Instrument = Dmm(owned),
            Body = meter =>
            {
                using var owner = procedure ? DeviceProcedure.Reserve([new(meter, [Read.Operation])], new(TimeSpan.FromSeconds(10))) : null;
                var prompt = OperatorInteractionRequest.ConfirmOnly("Align") with { Readout = new("Meter", "V") };
                var response = host.RequestInteraction(prompt, stop =>
                {
                    var pending = host.Control.PendingInteraction!;
                    if (pending.ReadoutSequence > 0 && host.Control.IsPaused && pending.Id == prompt.Id)
                        seen.Add(pending.Readout?.Value);
                    if (pending.ReadoutSequence == 2)
                    {
                        host.Resume(OperatorInteractionResponse.Continue(prompt.Id));
                        return null;
                    }
                    if (pending.ReadoutSequence == 1) wire.Response = "+2.50000000E+00";
                    using var deadline = CancellationTokenSource.CreateLinkedTokenSource(stop);
                    deadline.CancelAfter(TimeSpan.FromSeconds(1));
                    var reply = owner is null ? meter.Execute(Read, deadline.Token).Reply : owner.Invoke(meter, Read, deadline.Token);
                    return reply.IntoQuantity().Value;
                });
                Assert.False(response.Cancelled);
                owner?.Complete();
            }
        }, grant: null, stop: watchdog.Token, attach: context => host = context);
        Assert.False(watchdog.IsCancellationRequested);
        Assert.Equal(new double?[] { 1.25, 2.5 }, seen);
        Assert.Equal(new[] { ":MEAS:VOLT:DC? DEF,DEF", ":MEAS:VOLT:DC? DEF,DEF" }, wire.Calls);
        Assert.True(run.Result == RunResult.Passed, run.ErrorMessage);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Live_prompt_expiring_before_dispatch_cannot_send_a_late_query(bool stop)
    {
        var wire = new Wire { Timeout = false };
        OpenTapRunContext host = null!;
        using var watchdog = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var attempted = false;
        var run = await Run(wire, new()
        {
            Instrument = Dmm(),
            Body = meter =>
            {
                var prompt = OperatorInteractionRequest.ConfirmOnly("Align") with { Readout = new("Meter", "V") };
                _ = host.RequestInteraction(prompt, token =>
                {
                    if (stop) host.Abort();
                    else host.Resume(OperatorInteractionResponse.Continue(prompt.Id));
                    attempted = true;
                    return meter.Execute(Read, token).Reply.IntoQuantity().Value;
                });
            }
        }, grant: null, stop: watchdog.Token, attach: context => host = context);
        Assert.True(attempted);
        Assert.Empty(wire.Calls);
        Assert.Equal(stop ? RunResult.Cancelled : RunResult.Passed, run.Result);
    }

    [Theory]
    [InlineData("clear")]
    [InlineData("retry")]
    [InlineData("write")]
    [InlineData("pause")]
    public async Task Live_prompt_never_authorizes_clear_retry_programming_or_a_manually_paused_measurement(string operation)
    {
        var wire = new Wire { Timeout = operation is "clear" or "retry" };
        OpenTapRunContext host = null!;
        using var watchdog = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        Exception? refusal = null;
        var run = await Run(wire, new()
        {
            Instrument = Dmm(),
            Body = meter =>
            {
                var failure = wire.Timeout ? Fail(meter) : null;
                if (operation == "retry") meter.RecoverSession(failure!);
                var prompt = OperatorInteractionRequest.ConfirmOnly("Align") with { Readout = new("Meter", "V") };
                _ = host.RequestInteraction(prompt, stop =>
                {
                    using var deadline = CancellationTokenSource.CreateLinkedTokenSource(stop);
                    deadline.CancelAfter(TimeSpan.FromSeconds(1));
                    refusal = Record.Exception(() =>
                    {
                        if (operation == "pause") host.Pause();
                        if (operation == "clear") meter.RecoverSession(failure!, deadline.Token);
                        else meter.Execute(operation == "write" ? new ResetRequest() : Read, deadline.Token);
                    });
                    host.Resume(OperatorInteractionResponse.Continue(prompt.Id));
                    return null;
                });
            }
        }, stop: watchdog.Token, attach: context => host = context);
        Assert.False(watchdog.IsCancellationRequested);
        if (operation == "pause") Assert.IsAssignableFrom<OperationCanceledException>(refusal);
        else Assert.IsType<InvalidOperationException>(refusal);
        var expected = operation switch
        {
            "retry" => new[] { ":MEAS:VOLT:DC? DEF,DEF", "addressed clear" },
            "clear" => [":MEAS:VOLT:DC? DEF,DEF"],
            _ => []
        };
        Assert.Equal(expected, wire.Calls);
        Assert.Equal(operation == "pause" ? RunResult.Passed : RunResult.Error, run.Result);
        Assert.DoesNotContain(run.Events, mark => mark.Name == "DeviceFaultResolved");
    }

    [Fact]
    public async Task Live_prompt_measurement_admission_does_not_flow_to_sibling_work()
    {
        using var control = new OpenTapRunControlState();
        control.BeginRun(default);
        var prompt = OperatorInteractionRequest.ConfirmOnly("Align") with { Readout = new("Meter", "V") };
        control.BeginPendingInteraction(prompt);
        Task? sibling = null;
        using var done = new ManualResetEventSlim();
        _ = control.ReadPending(prompt.Id, stop =>
        {
            control.WaitForDevice(stop, true);
            sibling = Task.Run(() =>
            {
                try
                {
                    using var deadline = new CancellationTokenSource(TimeSpan.FromMilliseconds(100));
                    Assert.ThrowsAny<OperationCanceledException>(() => control.WaitForDevice(deadline.Token, true));
                }
                finally { done.Set(); }
            });
            Assert.True(done.Wait(TimeSpan.FromSeconds(10)));
            return 1.25;
        });
        await sibling!;
        Assert.True(control.IsPaused);
        control.Resume(OperatorInteractionResponse.Continue(prompt.Id));
        Assert.False(control.WaitForInteractionResponse(prompt.Id).Cancelled);
    }

    [Fact]
    public void Live_prompt_rejects_programming_even_when_the_reply_is_numeric()
    {
        const string meter = "keysight.34401a";
        Assert.True(DeviceOperationJournal.IsReadout(meter, Read));
        Assert.True(DeviceOperationJournal.IsReadout(meter, new DmmPollVoltageDcRequest()));
        Assert.False(DeviceOperationJournal.IsReadout("other.device", Read));
        Assert.False(DeviceOperationJournal.IsReadout(meter, new DmmMeasureVoltageDcRequest(10)));
        Assert.False(DeviceOperationJournal.IsReadout(meter, new DmmReadRequest()));
        Assert.False(DeviceOperationJournal.IsReadout(meter, new ResetRequest()));
        Assert.False(DeviceOperationJournal.IsReadout("keysight.34980a", new CounterReadTotalizeChannelRequest(3301, false)));
        Assert.False(DeviceOperationJournal.IsReadout("keysight.53132a", new CounterMeasureFrequencyRequest()));
        Assert.False(DeviceOperationJournal.IsReadout("tektronix.tds1002", new OscilloscopeMeasureFrequencyRequest(1)));
        Assert.False(DeviceOperationJournal.IsReadout("keysight.hp8920a", new RfReceiverMeasureFrequencyRequest()));
    }
}
