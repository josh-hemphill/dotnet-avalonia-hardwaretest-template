using System.Globalization;
using System.Reflection;
using System.Text.Json;
using HardwareTest.Core.Hardware;
using HardwareTest.Core.Settings;
using HardwareTest.OpenTap.Host;
using HardwareTest.OpenTap.Plugins.Instruments;
using HardwareTest.Tests.Fixtures;
using HardwareTest.Tests.Hardware;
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
    public void Instrument_trace_covers_native_messages_that_bypass_the_broker()
    {
        using var root = new TempDataDirectory();
        var visa = MakeVisa();
        var native = new NativeGpibTransport([new(Address)], (_, _, _) => visa.Session);
        using (InstrumentIoTrace.TryStart(root.Path, "native", DateTimeOffset.UnixEpoch))
        {
            using var io = native.RouteConnector(UnusedBroker(), Timeout).Open(Context(Address));
            using var transaction = io.BeginTransaction()!;
            using var scope = transaction.Enter();
            _ = io.QueryBytes("Q?", 2);
            io.DeviceClear();
            transaction.Complete();
        }
        var text = InstrumentIoTraceTests.ReadFinished(root.Path);
        Assert.Contains($"{Address} > open", text);
        Assert.Contains($"{Address} > query \"Q?\"", text);
        Assert.Contains("2 bytes: 0AAB", text);
        Assert.Contains($"{Address} > device clear", text);
        Assert.Contains($"{Address} > close", text);
    }

    [Theory]
    [InlineData(null, null, 5000, BindingSettingSource.Unspecified)]
    [InlineData(5000, null, 5000, BindingSettingSource.Plan)]
    [InlineData(30_000, null, 30_000, BindingSettingSource.Plan)]
    [InlineData(null, 100, 100, BindingSettingSource.Station)]
    [InlineData(null, 30_000, 30_000, BindingSettingSource.Station)]
    [InlineData(null, 120_000, 120_000, BindingSettingSource.Station)]
    [InlineData(5000, 5000, 5000, BindingSettingSource.PlanAndStation)]
    [InlineData(30_000, 30_000, 30_000, BindingSettingSource.PlanAndStation)]
    public void Registered_transfer_uses_composed_io_timeout_and_reports_its_source(
        int? plan, int? station, int expected, BindingSettingSource source)
    {
        var visa = MakeVisa();
        visa.Reply = "1.25"u8.ToArray();
        var opened = 0;
        var native = new NativeGpibTransport([new(Address, IoTimeoutMilliseconds: station)], (_, _, milliseconds) =>
        {
            opened++;
            Assert.Equal(expected, milliseconds);
            return visa.Session;
        });
        var device = new RegisteredInstrument
        {
            DriverId = "keysight.34461a",
            VisaAddress = Address,
            IoTimeoutMilliseconds = plan,
            SweepTimeoutMilliseconds = 75_000,
            ExecutionPolicy = DeviceExecutionPolicy.OwnedWorkflows,
        };
        var broker = UnusedBroker();
        Assert.True(InstrumentComponentsScpiIo.TryRegisterTransport(broker, native));
        try
        {
            Assert.Equal(source, device.EffectiveBinding.IoTimeoutSource);
            Assert.Equal(0, opened);
            device.Open();
            try
            {
                var elapsed = System.Diagnostics.Stopwatch.StartNew();
                var result = device.Execute(new DmmMeasureVoltageDcRequest(null));
                Assert.Equal(1.25, result.Reply.IntoQuantity().Value);
                var claims = result.Context.Presentation!.HostClaims;
                Assert.Equal(expected.ToString(CultureInfo.InvariantCulture), claims["IoTimeoutMilliseconds"]);
                Assert.Equal(source.ToString(), claims["IoTimeoutSource"]);
                Assert.Equal("75000", claims["SweepTimeoutMilliseconds"]);
                // The native connector deducts elapsed time from the transaction budget.
                var remaining = Math.Max(1, expected - (int)Math.Ceiling(elapsed.Elapsed.TotalMilliseconds));
                Assert.InRange(visa.WriteTimeout, remaining, expected);
                Assert.InRange(visa.ReadTimeout, remaining, expected);
                Assert.Equal(1, opened);
            }
            finally { device.Close(); }
            Assert.True(visa.Disposed);
            Assert.Equal(plan, device.IoTimeoutMilliseconds);
        }
        finally { _ = InstrumentComponentsScpiIo.TryRegisterProvider(broker); }
    }

    [Theory]
    [InlineData(null, 5000, false)]
    [InlineData(null, 5000, true)]
    [InlineData(30_000, 30_000, false)]
    [InlineData(30_000, 30_000, true)]
    [InlineData(null, 30_000, false)]
    [InlineData(null, 30_000, true)]
    public async Task Shared_owner_compares_effective_io_timeout_and_preserves_each_slot_source(int? station, int explicitValue, bool reversed)
    {
        var route = new NativeGpibEndpoint(Address, IoTimeoutMilliseconds: station);
        var context = new StationDeviceContext("program", [route], new Dictionary<string, string> { ["A"] = Address, ["B"] = Address });
        var inherited = new RegisteredInstrument { Name = "A", DriverId = "keysight.34461a" };
        var authored = new RegisteredInstrument { Name = "B", DriverId = inherited.DriverId, IoTimeoutMilliseconds = explicitValue };
        var a = new DeviceOperationStep { Name = "A reading", Instrument = inherited, PublicationPolicy = InstrumentComponents.OpenTap.CatalogPublicationPolicy.TypedV1 };
        var b = new DeviceOperationStep { Name = "B reading", Instrument = authored, PublicationPolicy = InstrumentComponents.OpenTap.CatalogPublicationPolicy.TypedV1 };
        var plan = new global::OpenTap.TestPlan();
        plan.ChildTestSteps.Add(reversed ? b : a);
        plan.ChildTestSteps.Add(reversed ? a : b);
        RegisteredDevices.SharePlanResources(plan);
        var opens = 0;
        var visa = MakeVisa();
        visa.Reply = "1.25"u8.ToArray();
        var native = new NativeGpibTransport([route], (_, _, milliseconds) =>
        {
            opens++;
            Assert.Equal(explicitValue, milliseconds);
            return visa.Session;
        });
        var broker = UnusedBroker();
        Assert.True(InstrumentComponentsScpiIo.TryRegisterTransport(broker, native));
        try
        {
            if ((station ?? 5000) != explicitValue)
            {
                _ = Assert.Throws<InvalidOperationException>(() => PlanDeviceOverlay.ValidateVisaBindings(plan, context));
                _ = Assert.Throws<InvalidOperationException>(() => PlanDeviceOverlay.Apply(plan, context));
                Assert.Equal(0, opens);
            }
            else
            {
                PlanDeviceOverlay.ValidateVisaBindings(plan, context);
                using var overlay = PlanDeviceOverlay.Apply(plan, context);
                var owner = Assert.Single(overlay.RegisteredOwners);
                Assert.Same(owner, a.Instrument);
                Assert.Same(owner, b.Instrument);
                Assert.Equal(0, opens);
                using var root = new TempDataDirectory();
                using var run = new OpenTapRunContext(new AppSettings { UseMockVisa = true, DataDirectory = root.Path }, Serilog.Log.Logger);
                var summary = await run.ExecuteAsync(plan, "Shared meter", null, null, null, default, "test",
                    (_, _, _, _, _) => { }, (_, name) => name, null, null, null,
                    authoredSlots: overlay.AuthoredSlots, compositionOwner: overlay.Owner);
                Assert.Equal(1, opens);
                Assert.Equal(2, summary.Samples.Count);
                foreach (var step in new[] { a, b })
                {
                    var slot = overlay.AuthoredSlots[step.Id];
                    var sample = Assert.Single(summary.Samples, value => value.AuthoredLogicalSlot == slot);
                    Assert.Equal(reversed ? "B" : "A", sample.ActualOwnerSlot);
                    using var claims = JsonDocument.Parse(sample.InstrumentResult!.Parameters["HostDeclaredCommissioning"]);
                    Assert.Equal(explicitValue.ToString(CultureInfo.InvariantCulture), claims.RootElement.GetProperty("IoTimeoutMilliseconds").GetString());
                    var expected = step == a ? (station.HasValue ? "Station" : "Unspecified") : (station.HasValue ? "PlanAndStation" : "Plan");
                    Assert.Equal(expected, claims.RootElement.GetProperty("IoTimeoutSource").GetString());
                }
                Assert.True(visa.Disposed);
            }
            Assert.Same(inherited, a.Instrument);
            Assert.Same(authored, b.Instrument);
            Assert.Null(inherited.IoTimeoutMilliseconds);
            Assert.Equal(explicitValue, authored.IoTimeoutMilliseconds);
        }
        finally { _ = InstrumentComponentsScpiIo.TryRegisterProvider(broker); }
    }

    [Theory]
    [InlineData(5000, 30_000)]
    [InlineData(30_000, 5000)]
    [InlineData(99, null)]
    [InlineData(120_001, null)]
    public void Invalid_or_conflicting_registered_timeouts_never_open(int plan, int? station)
    {
        var opens = 0;
        var native = new NativeGpibTransport([new(Address, IoTimeoutMilliseconds: station)], (_, _, _) =>
        {
            opens++;
            throw new InvalidOperationException();
        });
        var broker = UnusedBroker();
        Assert.True(InstrumentComponentsScpiIo.TryRegisterTransport(broker, native));
        try
        {
            var device = new RegisteredInstrument { DriverId = "keysight.34461a", VisaAddress = Address, IoTimeoutMilliseconds = plan };
            var failure = Assert.Throws<ArgumentException>(device.Open);
            Assert.Contains("I/O timeout", failure.Message);
            if (station is not null) Assert.Contains("explicitly disagree", failure.Message);
            Assert.Equal(0, opens);
        }
        finally { _ = InstrumentComponentsScpiIo.TryRegisterProvider(broker); }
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
        var native = new NativeGpibTransport([new(Address, DriverId: HpDriver, Commissioning: Commissioning, IoTimeoutMilliseconds: 1000)], (_, _, _) =>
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
            // OpenUpstreamDevice requires the published VISA adapter even for a conflicting timeout.
            var conflict = Assert.Throws<ArgumentException>(() => native.OpenUpstreamDevice(Address, TimeSpan.FromMilliseconds(5000), new DriverSelection()));
            Assert.Contains("I/O timeout", conflict.Message);
            Assert.Equal(0, opened);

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
                visa.WriteTimeout = visa.Timeout;
                visa.Writes.Add((byte[])args[0]!);
                return null;
            }
            Assert.Equal("Read", method.Name);
            args[1] = ReadStatus.EndReceived;
            visa.ReadTimeout = visa.Timeout;
            return visa.Reply;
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
                case "set_TimeoutMilliseconds": visa.Timeout = (int)args[0]!; break;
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
        public byte[] Reply { get; set; } = [0x0a, 0xab];
        public int Timeout { get; set; }
        public int WriteTimeout { get; set; }
        public int ReadTimeout { get; set; }
        public int Clears { get; set; }
        public bool Disposed { get; set; }
    }
}
