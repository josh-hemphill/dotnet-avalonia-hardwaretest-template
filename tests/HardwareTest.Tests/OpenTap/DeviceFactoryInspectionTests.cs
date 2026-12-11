using HardwareTest.OpenTap.Plugins.Instruments;
using InstrumentComponents.Drivers;
using InstrumentComponents.Drivers.Catalog;
using InstrumentComponents.Scpi;
using Xunit;

namespace HardwareTest.Tests.OpenTap;

public sealed class DeviceFactoryInspectionTests
{
    public DeviceFactoryInspectionTests() => _ = PublishedLibraryMetadataFixture.Assembly;

    [Theory]
    [InlineData("tektronix.afg3022b", "Ch1", 1u)]
    [InlineData("tektronix.afg31022", "Ch2", 2u)]
    public void Commissioned_afg_requires_an_exclusive_bounded_transport_and_one_channel(string driverId, string channel, uint channelNumber)
    {
        var binding = new DeviceBinding(driverId, "GPIB234::6::INSTR");
        Assert.Null(DeviceDriverCatalog.InspectConfiguredOperations(binding));
        binding = binding with { Commissioning = $"BasicContinuousOutputProgrammingAuthorized;{channel}" };
        var operations = DeviceDriverCatalog.AvailableOperations(binding);
        Assert.Equal(15, operations.Count);
        Assert.DoesNotContain("Shutdown", operations);
        Assert.Equal(channelNumber, Assert.Single(DeviceDriverCatalog.ConfirmedChannelInventory(binding)!));
        Assert.Empty(DeviceDriverCatalog.ManagedTextOperations(binding)!);
        Assert.Empty(DeviceDriverCatalog.TransportOperations(binding, new(255, BoundedQueries: true, ExclusiveSession: true))!);
        Assert.Equal(operations, DeviceDriverCatalog.TransportOperations(binding, new(256, BoundedQueries: true, ExclusiveSession: true)));
        var connector = new CountedConnector(new(256, BoundedQueries: true, ExclusiveSession: true));
        _ = Assert.Throws<ArgumentException>(() => DeviceDriverCatalog.CreateFactory(binding with { Commissioning = "BasicContinuousOutputProgrammingAuthorized;Ch3" }, connector));
        _ = Assert.Throws<ArgumentException>(() => DeviceDriverCatalog.CreateFactory(binding with { Channels = "1,2" }, connector));
        Assert.Equal(0, connector.Opens);
        _ = Assert.Throws<ArgumentException>(() => DeviceDriverCatalog.ValidateRequest(binding, new FunctionGeneratorSetLoadRequest(75)));
        _ = Assert.Throws<ArgumentException>(() => DeviceDriverCatalog.ValidateRequest(binding, new FunctionGeneratorSetWaveformRequest(Waveform.Pulse)));
        DeviceDriverCatalog.ValidateRequest(binding, new FunctionGeneratorSetLoadRequest(9.9e37));
    }
    [Theory]
    [InlineData(false, 12013, false)]
    [InlineData(true, 12012, false)]
    [InlineData(true, 12013, true)]
    public void Hp_trace_declared_candidates_match_actual_initial_backend_without_probe_open(bool ungated, int bodyBytes, bool expected)
    {
        var binding = new DeviceBinding("keysight.hp3585b", "GPIB234::7::INSTR", Commissioning: "QualifiedNativeTraceNormalModeConfirmed", UngatedZeroSpanNormalModeConfirmed: ungated);
        var caps = new MessageCapabilities(bodyBytes, EndOfMessage: true, RawMessages: true, StatusByte: true, AddressedClear: true, BoundedQueries: true, ExclusiveSession: true);
        var connector = new CountedConnector(caps);
        var factory = DeviceDriverCatalog.CreateFactory(binding, connector);
        var inspector = Assert.IsAssignableFrom<IScpiFactoryInspection>(factory);
        var context = new DriverOpenContext(new(new("hpib", binding.Address), new()), ConnectionOwnership.Owned);
        var candidate = inspector.InspectOperations(context, caps);
        Assert.Equal(expected, candidate.Contains(Operation.CatalogSpectrumAnalyzerFetchCompletedTimeTrace));
        Assert.Equal(0, connector.Opens); Assert.Equal(0, connector.Wire);
        using (var actual = factory.Open(context)) Assert.True(candidate.SetEquals(actual.Operations));
        Assert.Equal(1, connector.Opens); Assert.Equal(1, connector.Closes); Assert.Equal(0, connector.Wire);
    }
    [Fact]
    public void Hp_scalar_commissioning_disallows_dbv_marker_bounds_even_in_a_legacy_numeric_declaration()
    {
        var instrument = new RegisteredInstrument { DriverId = "keysight.hp3585b", VisaAddress = "GPIB234::7::INSTR", Commissioning = "1" };
        var step = new DeviceOperationStep { Instrument = instrument, Operation = "SpectrumAnalyzerMarkerY", MarkerLimitUnit = "dBV", LimitHigh = 0 };
        Assert.Contains("scalar commissioning reports Marker Y in dBm", step.ValidationIssue(), StringComparison.Ordinal);
    }
    [Fact]
    public void Unknown_transport_is_not_an_explicit_managed_declaration()
    {
        var instrument = new RegisteredInstrument { DriverId = "keysight.hp3585b", VisaAddress = "GPIB234::8::INSTR", Commissioning = "QualifiedNativeTraceNormalModeConfirmed" };
        var step = new DeviceOperationStep { Instrument = instrument, Operation = "SpectrumAnalyzerFetchSpectrum" };
        Assert.Null(step.ConfiguredTransportIssue(null));
        Assert.NotNull(step.ManagedTransportIssue());
    }
    [Fact]
    public void Model_envelope_is_illustrative_and_does_not_promote_omitted_bound_authority()
    {
        Assert.Contains("SpectrumAnalyzerFetchCompletedTimeTrace", DeviceDriverCatalog.Find("keysight.hp3585b").Operations);
        var bound = new DeviceBinding("keysight.hp3585b", "GPIB234::9::INSTR", Commissioning: "QualifiedNativeTraceNormalModeConfirmed");
        Assert.DoesNotContain("SpectrumAnalyzerFetchCompletedTimeTrace", DeviceDriverCatalog.AvailableOperations(bound));
        Assert.Null(bound.UngatedZeroSpanNormalModeConfirmed);
    }
    private sealed class CountedConnector(MessageCapabilities caps) : IScpiConnector
    {
        public int Opens, Closes, Wire;
        public IMessageIo Open(DriverOpenContext context) { Opens++; return new Port(this, caps); }
        private sealed class Port(CountedConnector owner, MessageCapabilities caps) : IMessageIo
        {
            public MessageCapabilities Capabilities => caps;
            public void Write(string message) { owner.Wire++; throw new Xunit.Sdk.XunitException("Inspection must not write."); }
            public string Query(string message) { owner.Wire++; throw new Xunit.Sdk.XunitException("Inspection must not query."); }
            public void Dispose() => owner.Closes++;
        }
    }
}
