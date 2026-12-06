using HardwareTest.Core.Hardware;
using HardwareTest.OpenTap.Host;
using HardwareTest.OpenTap.Plugins.Basic;
using HardwareTest.Tests.Hardware;
using OpenTap;
using Xunit;

namespace HardwareTest.Tests.OpenTap;

[Collection("OpenTapSerial")]
public sealed class OpenTapStepKindsTests
{
    [Fact]
    public void Recognizes_basic_and_library_identity_and_shutdown_type_names()
    {
        Assert.True(OpenTapStepKinds.IsIdentity(new IdentityCheckStep()));
        Assert.True(OpenTapStepKinds.IsSafeShutdown(new SafeShutdownStep()));
        Assert.True(OpenTapStepKinds.RequiresHardwareDut(new IdentityCheckStep()));
        Assert.False(OpenTapStepKinds.IsIdentity(new AcquireVoltageStep()));
        Assert.True(OpenTapStepKinds.IsApplyTransferFunction(new ApplyTransferFunctionStep()));
        Assert.False(OpenTapStepKinds.IsPresentationExempt(new ApplyTransferFunctionStep()));

        var library = PublishedLibraryMetadataFixture.Assembly;
        var identity = library.GetType("InstrumentComponents.OpenTap.IdentityQueryStep", throwOnError: true)!;
        var shutdown = library.GetType("InstrumentComponents.OpenTap.SafeShutdownStep", throwOnError: true)!;
        Assert.True(identity.IsAssignableTo(typeof(ITestStep)));
        Assert.True(shutdown.IsAssignableTo(typeof(ITestStep)));
        Assert.True(OpenTapStepKinds.MatchesAuthoringStepType(
            identity,
            "IdentityQueryStep",
            "IdentityCheckStep"));
        Assert.False(OpenTapStepKinds.MatchesAuthoringStepType(
            identity,
            "IdentityCheckStep"));
        Assert.True(OpenTapStepKinds.MatchesAuthoringStepType(
            shutdown,
            "SafeShutdownStep"));
        Assert.False(identity.IsAssignableTo(typeof(HardwareDut)));
        Assert.False(OpenTapStepKinds.MatchesAuthoringStepType(
            typeof(OtherVendor.SafeShutdownStep),
            "SafeShutdownStep"));
        Assert.DoesNotContain(
            typeof(OpenTapStepKindsTests).Assembly.GetTypes(),
            t => t.IsClass && !t.IsAbstract && typeof(ITestStep).IsAssignableFrom(t)
                && t.Namespace?.StartsWith("InstrumentComponents.OpenTap", StringComparison.Ordinal) == true);
    }
}

public sealed class InstrumentComponentsScpiIoTests
{
    [Fact]
    public void CreateIo_write_query_and_timeout_go_through_the_visa_session()
    {
        var session = new RecordingVisaSession("MOCK::DMM");
        var io = (ITestScpiIo)InstrumentComponentsScpiIo.CreateIo(
            typeof(ITestScpiIo),
            session,
            TimeSpan.FromMilliseconds(2500));

        Assert.Equal(2500, session.IoTimeoutMilliseconds);
        io.Write("CONF:VOLT:DC");
        Assert.Equal("FAKE,Broker,SN-1,0", io.Query("*IDN?"));
        Assert.Equal(["CONF:VOLT:DC"], session.Writes);
        Assert.Equal(["*IDN?"], session.Queries);

        io.IoTimeout = TimeSpan.FromMilliseconds(800);
        Assert.Equal(800, session.IoTimeoutMilliseconds);
        io.Dispose();
        Assert.True(session.Disposed);
    }

    [Fact]
    public void CreateProvider_open_uses_the_visa_broker()
    {
        var broker = new RecordingVisaBroker();
        var provider = (ITestScpiIoProvider)InstrumentComponentsScpiIo.CreateProvider(
            typeof(ITestScpiIoProvider),
            broker);

        var io = provider.Open("MOCK::DMM", TimeSpan.FromMilliseconds(1500));
        Assert.Equal("MOCK::DMM", broker.LastOpened);
        Assert.Equal(1500, broker.LastSession!.IoTimeoutMilliseconds);
        Assert.Equal("FAKE,Broker,SN-1,0", io.Query("*IDN?"));
        io.Dispose();
        Assert.True(broker.LastSession.Disposed);
    }

    [Fact]
    public async Task Live_legacy_timeout_updates_remain_consistent_after_a_slow_native_setter()
    {
        var gate = new VisaSessionGate();
        var native = VisaCompleteMessageTests.SessionProxy.Create("1.25", Ivi.Visa.ReadStatus.EndReceived);
        var factory = new IviVisaSessionFactory(gate, _ => native);
        var session = await factory.OpenAsync("GPIB0::22::INSTR");
        using var io = (ITestScpiIo)InstrumentComponentsScpiIo.CreateIo(
            typeof(ITestScpiIo), session, TimeSpan.FromMilliseconds(2500));
        var proxy = (VisaCompleteMessageTests.SessionProxy)(object)native;

        // Simulate a native setter that succeeds after the timed wait budget has elapsed.
        proxy.OnTimeoutAccess = () => Thread.Sleep(TimeSpan.FromMilliseconds(500));
        var requested = TimeSpan.FromMilliseconds(100);
        io.IoTimeout = requested;
        proxy.OnTimeoutAccess = null;

        Assert.Equal(requested, io.IoTimeout);
        Assert.Equal(100, session.IoTimeoutMilliseconds);
    }
}

public interface ITestScpiIo : IDisposable
{
    TimeSpan IoTimeout { get; set; }

    void Write(string command);

    string Query(string command);
}

public interface ITestScpiIoProvider
{
    ITestScpiIo Open(string visaAddress, TimeSpan ioTimeout);
}

file sealed class RecordingVisaBroker : IVisaBroker
{
    public string? LastOpened { get; private set; }
    public RecordingVisaSession? LastSession { get; private set; }

    public Task<IVisaSession> OpenAsync(string resourceName, CancellationToken cancellationToken = default)
    {
        LastOpened = resourceName;
        LastSession = new RecordingVisaSession(resourceName);
        return Task.FromResult<IVisaSession>(LastSession);
    }
}

file sealed class RecordingVisaSession(string resourceName) : IVisaSession
{
    public string ResourceName { get; } = resourceName;
    public int IoTimeoutMilliseconds { get; set; }
    public List<string> Writes { get; } = [];
    public List<string> Queries { get; } = [];
    public bool Disposed { get; private set; }

    public Task WriteAsync(string command, CancellationToken cancellationToken = default)
    {
        Writes.Add(command);
        return Task.CompletedTask;
    }

    public Task<string> QueryAsync(string command, CancellationToken cancellationToken = default)
    {
        Queries.Add(command);
        return Task.FromResult("FAKE,Broker,SN-1,0");
    }

    public ValueTask DisposeAsync()
    {
        Disposed = true;
        return ValueTask.CompletedTask;
    }
}
