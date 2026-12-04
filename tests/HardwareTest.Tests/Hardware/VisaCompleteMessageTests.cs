using System.Reflection;
using System.Text;
using HardwareTest.Core.Hardware;
using Ivi.Visa;
using Xunit;

namespace HardwareTest.Tests.Hardware;

public sealed class VisaCompleteMessageTests
{
    [Fact]
    public async Task Query_preserves_complete_identity_with_spaces_and_uses_bounded_raw_IO()
    {
        var fake = SessionProxy.Create("Keysight Technologies,34461A,SN-1,1.0\r\n", ReadStatus.EndReceived);
        await using var session = new IviMessageVisaSession(fake);
        Assert.Equal("Keysight Technologies,34461A,SN-1,1.0", await session.QueryAsync("*IDN?"));
        var proxy = (SessionProxy)(object)fake;
        Assert.Equal("*IDN?\n", proxy.Command);
        Assert.Equal(1_048_577L, proxy.MaximumRead);
    }

    [Theory]
    [InlineData(ReadStatus.MaximumCountReached)]
    [InlineData(ReadStatus.Unknown)]
    public async Task Incomplete_message_is_rejected_instead_of_exposing_truncated_values(ReadStatus status)
    {
        var fake = SessionProxy.Create("1.25", status);
        await using var session = new IviMessageVisaSession(fake);
        _ = await Assert.ThrowsAsync<IOException>(() => session.QueryAsync(":MEAS:VOLT:DC?"));
    }

    [Fact]
    public async Task Response_over_limit_is_rejected_before_parsing()
    {
        var fake = SessionProxy.Create(new string('1', 1_048_577), ReadStatus.EndReceived);
        await using var session = new IviMessageVisaSession(fake);
        _ = await Assert.ThrowsAsync<IOException>(() => session.QueryAsync(":READ?"));
    }

    [Fact]
    public async Task Bounded_query_allows_terminators_outside_the_body_limit()
    {
        var fake = SessionProxy.Create("1.25\r\n", ReadStatus.TerminationCharacterEncountered);
        await using var session = new IviMessageVisaSession(fake);
        Assert.Equal("1.25", await session.QueryBoundedAsync(":READ?", 4, CancellationToken.None));
        Assert.Equal(7L, ((SessionProxy)(object)fake).MaximumRead);
    }

    [Fact]
    public async Task Bounded_query_rejects_an_oversized_body_even_when_the_message_fits()
    {
        var fake = SessionProxy.Create("1.250\n", ReadStatus.EndReceived);
        await using var session = new IviMessageVisaSession(fake);
        _ = await Assert.ThrowsAsync<IOException>(() => session.QueryBoundedAsync(":READ?", 4, CancellationToken.None));
    }

    [Fact]
    public async Task Physical_Gpib_open_waits_for_the_shared_gate_and_cancels_without_calling_Visa()
    {
        var gate = new VisaSessionGate();
        var fake = SessionProxy.Create("1.25", ReadStatus.EndReceived);
        var timeoutAccess = new List<bool>();
        ((SessionProxy)(object)fake).OnTimeoutAccess = () => timeoutAccess.Add(gate.IsBusy);
        var opens = 0;
        var factory = new IviVisaSessionFactory(gate, _ =>
        {
            opens++;
            return fake;
        });
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var held = gate.RunAsync(_ => release.Task, CancellationToken.None);
        using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        try
        {
            var pending = factory.OpenAsync("GPIB0::22::INSTR", cancellation.Token);
            Assert.False(pending.IsCompleted);
            cancellation.Cancel();
            _ = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);
            Assert.Equal(0, opens);
        }
        finally
        {
            release.SetResult();
            await held;
        }

        await using var session = await factory.OpenAsync("GPIB0::22::INSTR");
        Assert.Equal(1, opens);
        Assert.Equal(IviVisaSessionFactory.DefaultIoTimeoutMilliseconds, session.IoTimeoutMilliseconds);
        session.IoTimeoutMilliseconds = 2000;
        Assert.Equal(2000, session.IoTimeoutMilliseconds);
        Assert.Equal([true, true, true, true], timeoutAccess);
    }

    [Fact]
    public async Task A_native_open_that_finishes_after_cancellation_closes_before_releasing_the_gate()
    {
        var gate = new VisaSessionGate();
        using var cancellation = new CancellationTokenSource();
        var fake = SessionProxy.Create("1.25", ReadStatus.EndReceived);
        var proxy = (SessionProxy)(object)fake;
        var closedUnderGate = false;
        proxy.OnClose = () => closedUnderGate = gate.IsBusy;
        var factory = new IviVisaSessionFactory(gate, _ =>
        {
            cancellation.Cancel();
            return fake;
        });

        _ = await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => factory.OpenAsync("GPIB0::22::INSTR", cancellation.Token));

        Assert.True(proxy.Closed);
        Assert.True(closedUnderGate);
        Assert.False(gate.IsBusy);
    }

    [Fact]
    public async Task Gpib_close_waits_for_traffic_and_survives_safety_stop_preemption()
    {
        var gate = new VisaSessionGate();
        var fake = SessionProxy.Create("1.25", ReadStatus.EndReceived);
        var proxy = (SessionProxy)(object)fake;
        var factory = new IviVisaSessionFactory(gate, _ => fake);
        var session = await factory.OpenAsync("GPIB0::22::INSTR");
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var held = gate.RunAsync(_ => release.Task, CancellationToken.None);
        var close = session.DisposeAsync().AsTask();
        try
        {
            Assert.False(close.IsCompleted);
            gate.PreemptWaiters();
            Assert.False(proxy.Closed);
        }
        finally
        {
            release.SetResult();
            await held;
            await close.WaitAsync(TimeSpan.FromSeconds(5));
        }

        Assert.True(proxy.Closed);
        Assert.False(gate.IsBusy);
    }

    public class SessionProxy : DispatchProxy
    {
        private IMessageBasedRawIO _raw = null!;
        private int _timeout;
        public string? Command;
        public long MaximumRead;
        public bool Closed { get; private set; }
        public Action? OnClose { get; set; }
        public Action? OnTimeoutAccess { get; set; }

        public static IMessageBasedSession Create(string response, ReadStatus status)
        {
            var session = DispatchProxy.Create<IMessageBasedSession, SessionProxy>();
            var owner = (SessionProxy)(object)session;
            var raw = DispatchProxy.Create<IMessageBasedRawIO, RawProxy>();
            var proxy = (RawProxy)(object)raw;
            proxy.Owner = owner; proxy.Response = Encoding.UTF8.GetBytes(response); proxy.Status = status;
            owner._raw = raw;
            return session;
        }
        protected override object? Invoke(MethodInfo? method, object?[]? args)
        {
            switch (method?.Name)
            {
                case "get_ResourceName": return "MOCK::MESSAGE";
                case "get_RawIO": return _raw;
                case "get_TimeoutMilliseconds":
                    OnTimeoutAccess?.Invoke();
                    return _timeout;
                case "set_TimeoutMilliseconds":
                    OnTimeoutAccess?.Invoke();
                    _timeout = (int)args![0]!;
                    return null;
                case "set_SendEndEnabled" or "set_TerminationCharacter" or "set_TerminationCharacterEnabled": return null;
                case "Dispose":
                    OnClose?.Invoke();
                    Closed = true;
                    return null;
                default: throw new InvalidOperationException("Unexpected VISA operation: " + method?.Name);
            }
        }
    }
    public class RawProxy : DispatchProxy
    {
        public SessionProxy Owner = null!;
        public byte[] Response = [];
        public ReadStatus Status;
        protected override object? Invoke(MethodInfo? method, object?[]? args)
        {
            if (method?.Name == "Write") { Owner.Command = Encoding.UTF8.GetString((byte[])args![0]!); return null; }
            if (method?.Name == "Read" && args?.Length == 2)
            {
                Owner.MaximumRead = (long)args[0]!; args[1] = Status; return Response;
            }
            throw new InvalidOperationException("Unexpected raw VISA operation: " + method?.Name);
        }
    }
}
