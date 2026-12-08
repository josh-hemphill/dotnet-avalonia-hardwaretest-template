using HardwareTest.Core.Hardware;
using Xunit;

namespace HardwareTest.Tests.Hardware;

public sealed class HostBusOwnershipTests
{
    private static string Endpoint() => "MOCK::ownership-" + Guid.NewGuid().ToString("N");

    [Theory]
    [InlineData("gpib0240::02::03::instr", "GPIB240::2::3::INSTR")]
    [InlineData("GPIB240::2::INSTR", "GPIB240::2::INSTR")]
    [InlineData("USB0::CaseSensitiveSerial::INSTR", "USB0::CaseSensitiveSerial::INSTR")]
    public void Physical_keys_normalize_only_parsed_gpib_components(string input, string expected)
        => Assert.Equal(expected, HostBusOwnership.CanonicalDeclaredEndpoint(input));

    [Theory]
    [InlineData("GPIB240::31::INSTR")]
    [InlineData("GPIB240::2::31::INSTR")]
    [InlineData("GPIBbad::2::INSTR")]
    [InlineData("not-commissioned")]
    public void Malformed_gpib_and_unapproved_aliases_remain_unclassified(string input)
        => Assert.False(HostBusOwnership.IsClassifiedDeclaredAddress(input));

    [Fact]
    public void Live_and_unresolved_claims_block_reopen_until_the_actual_owner_reports_close()
    {
        var endpoint = Endpoint(); var old = HostBusOwnership.BeginManagedOpen(endpoint);
        Assert.Equal(endpoint, old.OpenAddress); old.MarkLive();
        _ = Assert.Throws<InvalidOperationException>(() => HostBusOwnership.BeginManagedOpen(endpoint)); old.MarkUnresolved();
        _ = Assert.Throws<InvalidOperationException>(() => HostBusOwnership.BeginManagedOpen(endpoint)); old.ReleaseAfterSuccessfulClose();
        var next = HostBusOwnership.BeginManagedOpen(endpoint); old.ReleaseAfterSuccessfulClose();
        _ = Assert.Throws<InvalidOperationException>(() => HostBusOwnership.BeginManagedOpen(endpoint)); next.ReleaseAfterSuccessfulClose();
    }

    [Fact]
    public void Native_declaration_refusal_leaves_the_managed_owner_intact()
    {
        // Dedicated process-local board. No native provider or OS hardware is opened.
        const string endpoint = "GPIB239::14::INSTR";
        var managed = HostBusOwnership.BeginManagedOpen(endpoint);
        try
        {
            _ = Assert.Throws<InvalidOperationException>(() => HostBusOwnership.DeclareNativeBoards([239]));
            _ = Assert.Throws<InvalidOperationException>(() => HostBusOwnership.BeginNativeOpen(endpoint));
            _ = Assert.Throws<InvalidOperationException>(() => HostBusOwnership.BeginManagedOpen(endpoint));
        }
        finally { managed.ReleaseAfterSuccessfulClose(); }
        HostBusOwnership.BeginManagedOpen(endpoint).ReleaseAfterSuccessfulClose();
        _ = Assert.Throws<ArgumentException>(() => HostBusOwnership.DeclareNativeBoards(Enumerable.Range(0, 257).Select(value => (uint)value)));
    }

    [Fact]
    public async Task Guarded_broker_never_enters_a_provider_after_cancellation_or_duplicate_admission()
    {
        var calls = 0; var endpoint = Endpoint();
        var broker = HostBusOwnership.Guard(new Broker((address, _) => { calls++; return Task.FromResult<IVisaSession>(new MockVisaSession(address)); }));
        Assert.Same(broker, HostBusOwnership.Guard(broker));
        using var canceled = new CancellationTokenSource(); canceled.Cancel();
        _ = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => broker.OpenAsync(endpoint, canceled.Token)); Assert.Equal(0, calls);
        var live = await broker.OpenAsync(endpoint); Assert.Equal(1, calls);
        _ = await Assert.ThrowsAsync<InvalidOperationException>(() => broker.OpenAsync(endpoint)); Assert.Equal(1, calls);
        await live.DisposeAsync(); await using var reopened = await broker.OpenAsync(endpoint); Assert.Equal(2, calls);
    }

    [Fact]
    public async Task Cancellation_after_a_provider_returns_joins_actual_close_before_releasing_the_claim()
    {
        var endpoint = Endpoint(); using var cancellation = new CancellationTokenSource(); var calls = 0;
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var session = new CloseProbe(endpoint, entered, finish.Task);
        var broker = HostBusOwnership.Guard(new Broker((address, stop) =>
        { calls++; cancellation.Cancel(); return Task.FromResult<IVisaSession>(session); }));
        var opening = broker.OpenAsync(endpoint, cancellation.Token);
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.False(opening.IsCompleted);
            _ = Assert.Throws<InvalidOperationException>(() => HostBusOwnership.BeginManagedOpen(endpoint));
        }
        finally { _ = finish.TrySetResult(); }
        _ = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => opening);
        Assert.Equal(1, calls); Assert.Equal(1, session.Closes);
        HostBusOwnership.BeginManagedOpen(endpoint).ReleaseAfterSuccessfulClose();
    }

    private sealed class CloseProbe(string address, TaskCompletionSource entered, Task finish) : IVisaSession
    {
        internal int Closes;
        public string ResourceName => address;
        public int IoTimeoutMilliseconds { get; set; }
        public Task WriteAsync(string command, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task<string> QueryAsync(string command, CancellationToken cancellationToken = default) => Task.FromResult("fake");
        public ValueTask DisposeAsync() { Closes++; _ = entered.TrySetResult(); return new(finish); }
    }

    private sealed class Broker(Func<string, CancellationToken, Task<IVisaSession>> open) : IVisaBroker
    { public Task<IVisaSession> OpenAsync(string resourceName, CancellationToken cancellationToken = default) => open(resourceName, cancellationToken); }
}
