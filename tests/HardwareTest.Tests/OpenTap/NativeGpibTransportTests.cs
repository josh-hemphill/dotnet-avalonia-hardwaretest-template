using System.Globalization;
using System.Reflection;
using HardwareTest.Core.Hardware;
using HardwareTest.OpenTap.Host;
using HardwareTest.OpenTap.Plugins.Instruments;
using InstrumentComponents.Drivers;
using InstrumentComponents.Drivers.Catalog;
using InstrumentComponents.Runtime;
using Ivi.Visa;
using Xunit;

namespace HardwareTest.Tests.OpenTap;

[Collection("OpenTapSerial")]
public sealed class NativeGpibTransportTests
{
    private static int _nextBoard = 90;
    private readonly int _board = Interlocked.Increment(ref _nextBoard);
    private string Address => FormattableString.Invariant($"GPIB{_board}::7::INSTR");
    private const string HpDriver = "keysight.hp3585b";
    private const string Commissioning = "QualifiedNativeTraceNormalModeConfirmed";
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(1);

    public NativeGpibTransportTests() => _ = PublishedLibraryMetadataFixture.Assembly;

    [Fact]
    public void Catalog_exposes_both_hp3585_modes_with_their_bound_capabilities()
    {
        const string capture = "SpectrumAnalyzerFetchSpectrum";
        var descriptor = DeviceDriverCatalog.Find(HpDriver);
        Assert.Equal("hpib", descriptor.EndpointScheme);
        var sweep = Assert.IsType<DeviceSweepBindingOptions>(descriptor.SweepBindingOptions);
        Assert.Equal(1, sweep.MinimumTimeoutMilliseconds);
        Assert.Equal(600_000, sweep.MaximumTimeoutMilliseconds);
        Assert.Equal(60_000, sweep.DefaultTimeoutMilliseconds);
        Assert.Contains("SpectrumAnalyzerCaptureTimeTrace", sweep.UngatedZeroSpanOperations);
        Assert.All(sweep.UngatedZeroSpanOperations, operation => Assert.DoesNotContain(operation,
            DeviceDriverCatalog.AvailableOperations(new(HpDriver, Address, Commissioning: Commissioning))));
        var qualified = DeviceDriverCatalog.AvailableOperations(new(HpDriver, Address, Commissioning: Commissioning,
            SweepTimeoutMilliseconds: 75_000, UngatedZeroSpanNormalModeConfirmed: true));
        Assert.All(sweep.UngatedZeroSpanOperations, operation => Assert.Contains(operation, qualified));
        Assert.Collection(descriptor.CommissioningOptions,
            scalar =>
            {
                Assert.Equal("QualifiedNativeScalarConfirmed", scalar.Value);
                Assert.DoesNotContain(capture, scalar.Operations);
            },
            trace =>
            {
                Assert.Equal(Commissioning, trace.Value);
                Assert.Contains(capture, trace.Operations);
            });
        foreach (var mode in descriptor.CommissioningOptions)
        {
            Assert.Equal(mode.Operations, DeviceDriverCatalog.AvailableOperations(new(HpDriver, Address, Commissioning: mode.Value)));
        }
    }

    [Fact]
    public void Commissioned_endpoint_opens_exclusively_and_preserves_line_feed_inside_a_raw_message()
    {
        var visa = MakeVisa();
        var native = new NativeGpibTransport([new(Address)], (address, access, timeout) =>
        {
            Assert.Equal(Address, address);
            Assert.Equal(AccessModes.ExclusiveLock, access);
            Assert.Equal(1000, timeout);
            return visa.Session;
        });

        var capabilities = native.Capabilities(Address);
        Assert.True(capabilities is { RawMessages: true, EndOfMessage: true, StatusByte: true, AddressedClear: true, ExclusiveSession: true });
        Assert.Null(native.Capabilities(FormattableString.Invariant($"GPIB{_board}::9::INSTR")));
        Assert.Null(native.Capabilities(Address.ToLowerInvariant()));
        Assert.Null(native.Capabilities(FormattableString.Invariant($"GPIB0{_board}::07::INSTR")));
        using (var io = native.RouteConnector(UnusedBroker(), Timeout).Open(Context(Address)))
        {
            Assert.Empty(visa.Writes);
            Assert.False(visa.TerminationEnabled);
            Assert.True(visa.SendEndEnabled);
            using var transaction = io.BeginTransaction()!;
            using var scope = transaction.Enter();
            Assert.Equal(new byte[] { 0x0a, 0xab }, io.QueryBytes("Q?", 2));
            Assert.Equal("Q?"u8.ToArray(), Assert.Single(visa.Writes));
            Assert.Equal(0x84, io.ReadStatusByte(Timeout));
            io.DeviceClear();
            transaction.Complete();
        }
        Assert.Equal(1, visa.Clears);
        Assert.True(visa.Disposed);
    }

    [Fact]
    public void Session_identity_must_match_and_aliases_and_board_addresses_are_rejected()
    {
        var visa = MakeVisa(primary: 8);
        var native = new NativeGpibTransport([new(Address)], (_, _, _) => visa.Session);
        _ = Assert.Throws<DriverException>(() => native.RouteConnector(UnusedBroker(), Timeout).Open(Context(Address)));
        Assert.True(visa.Disposed);
        _ = Assert.Throws<InvalidDataException>(() => new NativeGpibTransport([new("GPIB42::INTFC")]));
        _ = Assert.Throws<InvalidDataException>(() => new NativeGpibTransport([new("GPIB42::07::INSTR")]));
        _ = Assert.Throws<InvalidDataException>(() => new NativeGpibTransport([new(Address), new(Address)]));
    }

    [Fact]
    public void Native_preflight_and_published_OpenTAP_provider_use_the_commissioned_connector()
    {
        var visa = MakeVisa();
        var opened = 0;
        var native = new NativeGpibTransport([new(Address, DriverId: HpDriver, Commissioning: Commissioning)], (_, _, _) =>
        {
            opened++;
            return visa.Session;
        });
        var instrument = new RegisteredInstrument { DriverId = HpDriver, VisaAddress = Address, Commissioning = Commissioning };
        foreach (var operation in new[] { "SpectrumAnalyzerFetchSpectrum", "DeviceClear" })
        {
            var step = new DeviceOperationStep { Instrument = instrument, Operation = operation };
            Assert.NotNull(step.ManagedTransportIssue());
            Assert.Null(step.ConfiguredTransportIssue(native.Capabilities(Address)));
        }
        Assert.Equal(0, opened);

        var library = PublishedLibraryMetadataFixture.Assembly;
        var broker = UnusedBroker();
        Assert.True(InstrumentComponentsScpiIo.TryRegisterTransport(broker, native));
        try
        {
            foreach (var name in new[] { "InstrumentComponents.Visa", "InstrumentComponents.OpenTap.Visa" })
            {
                var assembly = Assert.Single(AppDomain.CurrentDomain.GetAssemblies(), item => item.GetName().Name == name);
                Assert.Empty(assembly.Location);
                Assert.Equal(32, OwnedInstrumentLibrary.Fingerprint(assembly).Length);
            }
            var providerType = library.GetType(InstrumentComponentsScpiIo.OpenTapScpiIoTypeName, throwOnError: true)!;
            var property = providerType.GetProperty("Provider")!;
            var open = property.PropertyType.GetMethod("Open")!;
            using var device = Assert.IsType<DeviceHandle>(open.Invoke(property.GetValue(null),
                [Address, Timeout, new DriverSelection()]));
            Assert.Contains(CatalogOperation.DeviceClear.Runtime(), device.Operations);
            Assert.Equal(1, opened);
            Assert.Empty(visa.Writes);
            Assert.False(visa.TerminationEnabled);
        }
        finally
        {
            _ = InstrumentComponentsScpiIo.TryRegisterProvider(broker);
        }
    }

    private static IVisaBroker UnusedBroker()
    {
        var broker = DispatchProxy.Create<IVisaBroker, MethodProxy>();
        ((MethodProxy)(object)broker).Handle = (method, _) => throw new InvalidOperationException(method.Name);
        return broker;
    }

    private static DriverOpenContext Context(string address)
        => new(new(new("hpib", address), new()), ConnectionOwnership.Owned);

    private VisaScript MakeVisa(int primary = 7)
    {
        var visa = new VisaScript();
        var raw = DispatchProxy.Create<IMessageBasedRawIO, MethodProxy>();
        ((MethodProxy)(object)raw).Handle = (method, args) =>
        {
            if (method.Name == "Write")
            {
                visa.Writes.Add((byte[])args[0]!);
                return null;
            }
            Assert.Equal("Read", method.Name);
            args[1] = ReadStatus.EndReceived;
            return new byte[] { 0x0a, 0xab };
        };
        visa.Session = DispatchProxy.Create<IGpibSession, MethodProxy>();
        ((MethodProxy)(object)visa.Session).Handle = (method, args) =>
        {
            object? Numeric(int value)
            {
                return Convert.ChangeType(value, method.ReturnType, CultureInfo.InvariantCulture);
            }

            switch (method.Name)
            {
                case "get_ResourceClass": return "INSTR";
                case "get_HardwareInterfaceType": return HardwareInterfaceType.Gpib;
                case "get_HardwareInterfaceNumber": return Numeric(_board);
                case "get_PrimaryAddress": return Numeric(primary);
                case "get_SecondaryAddress": return Numeric(-1);
                case "set_TerminationCharacterEnabled": visa.TerminationEnabled = (bool)args[0]!; break;
                case "set_SendEndEnabled": visa.SendEndEnabled = (bool)args[0]!; break;
                case "set_TimeoutMilliseconds": break;
                case "get_RawIO": return raw;
                case "ReadStatusByte": return (StatusByteFlags)0x84;
                case "Clear": visa.Clears++; break;
                case "Dispose": visa.Disposed = true; break;
                default: throw new InvalidOperationException(method.Name);
            }
            return null;
        };
        return visa;
    }

    public class MethodProxy : DispatchProxy
    {
        public Func<MethodInfo, object?[], object?> Handle { get; set; } = null!;
        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args) => Handle(targetMethod!, args ?? []);
    }

    private sealed class VisaScript
    {
        public IGpibSession Session { get; set; } = null!;
        public List<byte[]> Writes { get; } = [];
        public bool TerminationEnabled { get; set; } = true;
        public bool SendEndEnabled { get; set; }
        public int Clears { get; set; }
        public bool Disposed { get; set; }
    }
}
