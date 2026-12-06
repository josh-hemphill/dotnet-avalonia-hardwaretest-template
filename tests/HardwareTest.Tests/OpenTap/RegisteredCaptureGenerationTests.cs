using HardwareTest.OpenTap.Plugins.Instruments;
using InstrumentComponents.Drivers;
using InstrumentComponents.Scpi;
using InstrumentComponents.Workflows;
using Xunit;

namespace HardwareTest.Tests.OpenTap;

[Collection("OpenTapSerial")]
public sealed class RegisteredCaptureGenerationTests
{
    public RegisteredCaptureGenerationTests() { _ = PublishedLibraryMetadataFixture.Assembly; }
    [Fact]
    public void Capture_report_and_presentation_keep_the_same_generation_when_a_clock_reopens_the_resource()
    {
        var connector = new NoWireConnector(); var previous = RegisteredDevices.Connector;
        var resource = new RegisteredInstrument { DriverId = "tektronix.tds1002", VisaAddress = "MOCK::old-capture", Commissioning = "QualifiedGpibNormalModeConfirmed;Tds2Cm;X1;X1", ExecutionPolicy = DeviceExecutionPolicy.OwnedWorkflows };
        RegisteredDevices.Connector = _ => connector;
        try
        {
            resource.Open(); bool switched = false; int samples = 0;
            var clock = new CallbackClock(() =>
            {
                if (++samples < 3 || switched) return; switched = true;
                resource.Close(); resource.VisaAddress = "MOCK::new-capture"; resource.Open();
            });
            var captured = resource.CaptureChannelsWithPresentation(new([1], [1, 2], new(TimeSpan.FromSeconds(5), clock: clock)));
            Assert.True(switched); Assert.NotEqual(WorkflowTermination.Complete, captured.Report.Termination);
            Assert.Equal("MOCK::old-capture", captured.Report.FinalState.Binding.Endpoint.Address);
            Assert.Equal("MOCK::old-capture", captured.Presentation.HostClaims["Endpoint"]);
            Assert.Equal("MOCK::new-capture", resource.EffectiveBinding.Address);
            Assert.All(captured.Report.Dispatches, dispatch => Assert.Equal(DispatchDisposition.NeverDispatched, dispatch.Disposition)); Assert.Equal(0, connector.Wire); Assert.Equal(2, connector.Opens);
        }
        finally { resource.Close(); RegisteredDevices.Connector = previous; }
    }
    private sealed class CallbackClock(Action callback) : IWorkflowClock
    {
        public TimeSpan Now { get { callback(); return TimeSpan.Zero; } }
        public void Delay(TimeSpan duration, CancellationToken cancellationToken) => cancellationToken.ThrowIfCancellationRequested();
        public ValueTask DelayAsync(TimeSpan duration, CancellationToken cancellationToken) { cancellationToken.ThrowIfCancellationRequested(); return ValueTask.CompletedTask; }
    }
    private sealed class NoWireConnector : IScpiConnector
    {
        internal int Opens, Wire;
        public IMessageIo Open(DriverOpenContext context) { Opens++; return new Port(this); }
        private sealed class Port(NoWireConnector owner) : IMessageIo
        {
            public MessageCapabilities Capabilities => new(1000000, EndOfMessage: true, RawMessages: true, StatusByte: true, AddressedClear: true, BoundedQueries: true, ExclusiveSession: true);
            public void Write(string message) { owner.Wire++; throw new Xunit.Sdk.XunitException("Stale generation sent a command."); }
            public string Query(string message) { owner.Wire++; throw new Xunit.Sdk.XunitException("Stale generation sent a query."); }
            public void Dispose() { }
        }
    }
}
