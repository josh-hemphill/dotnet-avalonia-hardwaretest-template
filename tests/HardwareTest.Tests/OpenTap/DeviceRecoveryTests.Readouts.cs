using HardwareTest.Core.Runs;
using HardwareTest.OpenTap.Host;
using HardwareTest.OpenTap.Plugins.Basic;
using HardwareTest.OpenTap.Plugins.Instruments;
using InstrumentComponents.Drivers.Catalog;
using Xunit;

namespace HardwareTest.Tests.OpenTap;

public sealed partial class DeviceRecoveryTests
{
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
                if (expired) Assert.Equal(1.25, Measure(default).IntoQuantity().Value);
                owner?.Complete();
            }
        }, stop: watchdog.Token, attach: context => host = context);
        Assert.False(watchdog.IsCancellationRequested);
        Assert.Equal(expired ? 1 : 3, refusals.Count);
        Assert.Equal(expired ? 3 : 2, wire.Calls.Count);
        Assert.Equal("addressed clear", wire.Calls[1]);
        if (expired) Assert.IsAssignableFrom<OperationCanceledException>(Assert.Single(refusals));
        else Assert.All(refusals, error => Assert.IsType<InvalidOperationException>(error));
        Assert.Equal(expired ? 1 : 0, run.Events.Count(mark => mark.Name == "DeviceRetryStarted"));
        Assert.Equal(expired, run.Events.Any(mark => mark.Name == "DeviceFaultResolved"));
        Assert.Equal(expired ? RunResult.Passed : RunResult.Error, run.Result);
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
        Assert.True(DeviceOperationJournal.IsReadout(CatalogOperation.DmmPollVoltageDc));
        Assert.True(DeviceOperationJournal.IsReadout(CatalogOperation.CounterMeasureFrequency));
        Assert.False(DeviceOperationJournal.IsReadout(CatalogOperation.FunctionGeneratorProgramAmplitude));
        Assert.False(DeviceOperationJournal.IsReadout(CatalogOperation.OscilloscopeSetHorizontalPosition));
        Assert.False(DeviceOperationJournal.IsReadout(CatalogOperation.DigitalIoProgramClockFrequency));
        Assert.False(DeviceOperationJournal.IsReadout(CatalogOperation.SwitchCloseChannel));
        Assert.False(DeviceOperationJournal.IsReadout(CatalogOperation.DeviceClear));
        Assert.False(DeviceOperationJournal.IsReadout(CatalogOperation.CounterReadTotalize));
        Assert.False(DeviceOperationJournal.IsReadout(CatalogOperation.CounterReadTotalizeChannel));
        Assert.False(DeviceOperationJournal.IsReadout(CatalogOperation.CounterMeasureFrequencyChannel));
        Assert.False(DeviceOperationJournal.IsReadout((CatalogOperation)int.MaxValue));
    }
}
