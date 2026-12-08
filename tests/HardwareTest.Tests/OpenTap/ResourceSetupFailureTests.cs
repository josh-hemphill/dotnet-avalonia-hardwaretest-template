using System.Reflection;
using HardwareTest.Core.Hardware;
using HardwareTest.OpenTap.Host;
using InstrumentComponents.Drivers;
using Xunit;

namespace HardwareTest.Tests.OpenTap;

[Collection("OpenTapSerial")]
public sealed class ResourceSetupFailureTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Setup_and_release_failures_remain_separate_and_claim_is_retained(bool historicalProxy)
    {
        var session = new FailingSession("MOCK::setup-" + Guid.NewGuid().ToString("N"));
        var broker = new Broker(session);
        ResourceSetupException failure;
        if (historicalProxy)
        {
            var provider = (ILegacyProvider)InstrumentComponentsScpiIo.CreateProvider(typeof(ILegacyProvider), broker);
            failure = Assert.Throws<ResourceSetupException>(() => provider.Open(session.ResourceName, TimeSpan.FromSeconds(1)));
        }
        else
        {
            var connector = new BrokerDeviceConnector(broker, TimeSpan.FromSeconds(1));
            failure = Assert.Throws<ResourceSetupException>(() => connector.Open(new(new(new("scpi", session.ResourceName), new()), ConnectionOwnership.Owned)));
        }
        Assert.Same(session.SetupFailure, failure.SetupFailure);
        Assert.Same(session.ReleaseFailure, failure.ReleaseFailure);
        Assert.Collection(Assert.IsType<AggregateException>(failure.InnerException).InnerExceptions,
            error => Assert.Same(session.SetupFailure, error), error => Assert.Same(session.ReleaseFailure, error));
        Assert.Equal(1, session.CloseCount); Assert.Equal(1, broker.OpenCount);
        _ = Assert.Throws<InvalidOperationException>(() => HostBusOwnership.BeginManagedOpen(session.ResourceName));
        Assert.Equal(1, broker.OpenCount);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Native_open_setup_keeps_both_cast_or_cancellation_failure_and_actual_release_failure(bool cancelled)
    {
        using var cancellation = new CancellationTokenSource();
        var releaseFailure = new IOException("injected native resource release failure");
        int opens = 0, closes = 0;
        var session = DispatchProxy.Create<Ivi.Visa.IVisaSession, NativeSessionProxy>();
        ((NativeSessionProxy)(object)session).Call = method =>
        {
            Assert.Equal("Dispose", method.Name); closes++; throw releaseFailure;
        };
        // An empty native route set opens no SDK adapter and declares no board.
        // This focused private-method probe exercises setup and actual release only.
        var native = new NativeGpibTransport([], (_, _, _) => { opens++; if (cancelled) cancellation.Cancel(); return session; });
        var previous = BrokerDeviceConnector.RunCancellation;
        try
        {
            BrokerDeviceConnector.RunCancellation = cancellation.Token;
            var invoke = typeof(NativeGpibTransport).GetMethod("OpenVisa", BindingFlags.Instance | BindingFlags.NonPublic)!;
            var wrapper = Assert.Throws<TargetInvocationException>(() => invoke.Invoke(native, ["GPIB234::20::INSTR", TimeSpan.FromSeconds(1)]));
            var failure = Assert.IsType<ResourceSetupException>(wrapper.InnerException);
            Assert.Same(releaseFailure, failure.ReleaseFailure);
            if (cancelled) _ = Assert.IsAssignableFrom<OperationCanceledException>(failure.SetupFailure);
            else _ = Assert.IsType<InvalidOperationException>(failure.SetupFailure);
            Assert.Equal(1, opens); Assert.Equal(1, closes);
        }
        finally { BrokerDeviceConnector.RunCancellation = previous; }
    }
    public class NativeSessionProxy : DispatchProxy
    {
        public Func<MethodInfo, object?> Call { get; set; } = null!;
        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args) => Call(targetMethod!);
    }

    public interface ILegacyProvider { ILegacyIo Open(string address, TimeSpan timeout); }
    public interface ILegacyIo : IDisposable { }
    private sealed class Broker(FailingSession session) : IVisaBroker
    {
        public int OpenCount { get; private set; }
        public Task<IVisaSession> OpenAsync(string resourceName, CancellationToken cancellationToken = default)
        { OpenCount++; return Task.FromResult<IVisaSession>(session); }
    }
    private sealed class FailingSession(string name) : IVisaSession
    {
        public readonly IOException SetupFailure = new("injected timeout setup failure");
        public readonly IOException ReleaseFailure = new("injected actual release failure");
        public int CloseCount { get; private set; }
        public string ResourceName => name;
        public int IoTimeoutMilliseconds { get => 1000; set => throw SetupFailure; }
        public Task WriteAsync(string command, CancellationToken cancellationToken = default) => throw new Xunit.Sdk.XunitException("Unexpected provider write");
        public Task<string> QueryAsync(string command, CancellationToken cancellationToken = default) => throw new Xunit.Sdk.XunitException("Unexpected provider query");
        public ValueTask DisposeAsync() { CloseCount++; throw ReleaseFailure; }
    }
}
