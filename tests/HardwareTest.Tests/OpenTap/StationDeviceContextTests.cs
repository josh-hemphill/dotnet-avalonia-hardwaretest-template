using System.Text.Json;
using HardwareTest.Core.Settings;
using HardwareTest.OpenTap.Host;
using HardwareTest.OpenTap.Host.Worker;
using HardwareTest.OpenTap.Plugins.Instruments;
using HardwareTest.Tests.Fixtures;
using OpenTap;
using Xunit;

namespace HardwareTest.Tests.OpenTap;

[Collection("OpenTapSerial")]
public sealed class StationDeviceContextTests
{
    public StationDeviceContextTests() => _ = PublishedLibraryMetadataFixture.Assembly;
    [Fact]
    public void Deployment_timeout_only_route_inherits_the_plan_driver()
    {
        var settings = JsonSerializer.Deserialize("""
            {"nativeGpibEndpoints":[{"address":"GPIB246::7::INSTR","ioTimeoutMilliseconds":30000}]}
            """, WorkerJsonContext.Default.AppSettings)!;
        var context = StationDeviceContext.ForDeployment("plan", settings);
        var instrument = new RegisteredInstrument { DriverId = "keysight.34461a", VisaAddress = "GPIB246::7::INSTR" };
        var effective = context.Resolve("plan", "meter", instrument.Binding);
        Assert.Equal(instrument.DriverId, effective.DriverId);
        Assert.Equal(30_000, effective.TimeoutMilliseconds);
    }

    [Theory]
    [InlineData(99)]
    [InlineData(120_001)]
    public void Invalid_timeout_only_route_is_rejected_even_without_a_step(int milliseconds)
    {
        var settings = new AppSettings { NativeGpibEndpoints = [new("GPIB246::7::INSTR", IoTimeoutMilliseconds: milliseconds)] };
        Assert.Contains("I/O timeout", Assert.Throws<ArgumentException>(() => StationDeviceContext.ForDeployment("plan", settings)).Message);
        Assert.Contains("I/O timeout", Assert.Throws<InvalidDataException>(() => WorkerStartupConfiguration.Prepare(settings)).Message);
        Assert.Contains("I/O timeout", Assert.Throws<InvalidDataException>(() => new NativeGpibTransport(settings.NativeGpibEndpoints)).Message);
    }

    [Theory]
    [InlineData(null, 30_000, true)]
    [InlineData(5000, 5000, true)]
    [InlineData(5000, 30_000, false)]
    [InlineData(null, 99, false)]
    [InlineData(null, 120_001, false)]
    public void Installed_validation_composes_timeout_only_routes_with_saved_xml(int? authored, int station, bool valid)
    {
        using var root = new TempDataDirectory();
        var path = Path.Combine(root.Path, "meter.TapPlan");
        var plan = new TestPlan();
        plan.ChildTestSteps.Add(new DeviceOperationStep
        {
            Instrument = new RegisteredInstrument { Name = "Meter", DriverId = "keysight.34461a", IoTimeoutMilliseconds = authored },
            Operation = "QueryIdentity",
        });
        plan.ChildTestSteps.Add(new HardwareTest.OpenTap.Plugins.Basic.SafeShutdownStep());
        plan.Save(path);
        var settings = new AppSettings
        {
            NativeGpibEndpoints = [new("GPIB246::7::INSTR", IoTimeoutMilliseconds: station)],
            PlanSlotOverrides = [new() { PlanId = "meter", SlotName = "Meter", Resource = "GPIB246::7::INSTR" }],
        };
        var report = PlanContractValidator.ValidateFile(path, new() { Settings = settings, ValidateNativeInventory = true });
        if (valid) Assert.False(report.HasErrors, string.Join(" / ", report.Findings.Select(f => f.Message)));
        else Assert.Contains(report.Findings, f => f.Severity == PlanContractSeverity.Error && f.Message.Contains("I/O timeout", StringComparison.Ordinal));
    }

    [Fact]
    public void Context_owns_declarations_resolves_slot_then_alias_and_preserves_nullable_provenance()
    {
        var routes = new List<NativeGpibEndpoint> { new("GPIB246::7::INSTR", DriverId: "keysight.hp3585b", Commissioning: "QualifiedNativeTraceNormalModeConfirmed", SweepTimeoutMilliseconds: 600000, UngatedZeroSpanNormalModeConfirmed: true) };
        var slots = new Dictionary<string, string> { { "B", "analyzer" } };
        var aliases = new Dictionary<string, string> { { "analyzer", "GPIB246::7::INSTR" } };
        var context = new StationDeviceContext("plan", routes, slots, aliases);
        slots["B"] = "wrong"; aliases["analyzer"] = "wrong"; routes.Clear();
        var raw = new DeviceBinding("", "");
        var effective = context.Resolve("plan", "B", raw);
        Assert.Equal("GPIB246::7::INSTR", effective.Address); Assert.Equal("keysight.hp3585b", effective.DriverId);
        Assert.Equal(600000, effective.SweepTimeoutMilliseconds); Assert.Equal(BindingSettingSource.Station, effective.SweepTimeoutSource);
        Assert.True(effective.UngatedZeroSpanNormalModeConfirmed); Assert.Equal(BindingSettingSource.Station, effective.UngatedZeroSpanSource);
        Assert.Null(raw.UngatedZeroSpanNormalModeConfirmed); Assert.Equal("", raw.Address);
        _ = Assert.Throws<ArgumentException>(() => context.Resolve("other-plan", "B", raw));
        _ = Assert.Throws<ArgumentException>(() => context.Resolve("plan", "B", raw with { UngatedZeroSpanNormalModeConfirmed = false }));
    }
    [Theory]
    [InlineData("gpib246::7::INSTR")]
    [InlineData("GPIB0246::7::INSTR")]
    [InlineData("GPIB246::07::INSTR")]
    [InlineData("GPIB246::8::INSTR")]
    public void Each_native_slot_requires_an_exact_route_before_sharing(string bad)
    {
        var context = new StationDeviceContext("plan", [new("GPIB246::7::INSTR")]);
        _ = Assert.Throws<ArgumentException>(() => context.Resolve("plan", "B", new("", bad)));
    }
    [Fact]
    public void Load_preserves_distinct_portable_slots_and_overlay_restores_them_after_one_shared_owner()
    {
        var a = new RegisteredInstrument { Name = "A", DriverId = "keysight.34401a", Commissioning = "GpibScpiConfirmed" };
        var b = new RegisteredInstrument { Name = "B", DriverId = a.DriverId, Commissioning = a.Commissioning };
        var first = new DeviceOperationStep { Instrument = a }; var second = new DeviceOperationStep { Instrument = b };
        var plan = new TestPlan(); plan.ChildTestSteps.Add(first); plan.ChildTestSteps.Add(second);
        RegisteredDevices.SharePlanResources(plan);
        Assert.Same(a, first.Instrument); Assert.Same(b, second.Instrument);
        var context = new StationDeviceContext("plan", [], new Dictionary<string, string> { { "A", "MOCK::same" }, { "B", "MOCK::same" } });
        using (var overlay = PlanDeviceOverlay.Apply(plan, context))
        {
            Assert.Same(first.Instrument, second.Instrument); Assert.NotSame(a, first.Instrument);
            Assert.Equal("B", overlay.AuthoredSlots[second.Id]); Assert.Equal("A", first.Instrument.Name);
            Assert.Equal("MOCK::same", first.Instrument.EffectiveBinding.Address); Assert.Equal("", a.VisaAddress); Assert.Equal("", b.VisaAddress);
        }
        Assert.Same(a, first.Instrument); Assert.Same(b, second.Instrument);
        using (PlanDeviceOverlay.Apply(plan, new("plan", [], new Dictionary<string, string> { { "A", "MOCK::one" }, { "B", "MOCK::two" } })))
            Assert.NotSame(first.Instrument, second.Instrument);
        Assert.Same(a, first.Instrument); Assert.Same(b, second.Instrument);
    }
    [Fact]
    public void Shared_device_warning_preserves_commissioning_advice_and_allows_a_single_meter_selection()
    {
        var a = new RegisteredInstrument { Name = "A", DriverId = "keysight.34401a", VisaAddress = "MOCK::same", Commissioning = "GpibScpiConfirmed" };
        var b = new RegisteredInstrument { Name = "B", DriverId = a.DriverId, VisaAddress = a.VisaAddress };
        var second = new DeviceOperationStep { Instrument = b };
        var plan = new TestPlan();
        plan.ChildTestSteps.Add(new DeviceOperationStep { Instrument = a });
        plan.ChildTestSteps.Add(second);
        var inventory = new StationSlotInventory(new AppSettings(), useMockVisa: true);
        var slots = inventory.Describe(plan, "plan", []);
        Assert.All(slots, slot => Assert.Contains("incompatible device declarations", slot.Effective.ConfigurationWarning, StringComparison.Ordinal));
        var pending = Assert.Single(slots, slot => slot.Effective.Name == "B");
        Assert.Contains("commissioning remains unresolved", pending.Effective.ConfigurationWarning, StringComparison.Ordinal);
        Assert.Equal("Station inventory or commissioning remains unresolved.", pending.Preview("MOCK::other").ConfigurationWarning);
        Assert.Equal(pending.Effective.ConfigurationWarning, pending.Preview(a.VisaAddress).ConfigurationWarning);

        var context = new StationDeviceContext("plan", []);
        _ = Assert.Throws<InvalidOperationException>(() => PlanDeviceOverlay.Apply(plan, context));
        second.Enabled = false;
        var selected = InstrumentSlotCollector.FromPlan(plan, context, "plan");
        Assert.Empty(Assert.Single(selected, slot => slot.Name == "A").ConfigurationWarning);
        using var overlay = PlanDeviceOverlay.Apply(plan, context);
        _ = Assert.Single(overlay.RegisteredOwners);
        Assert.False(a.IsConnected);
        Assert.False(b.IsConnected);
    }

    [Fact]
    public void Invalid_later_slot_leaves_every_association_untouched()
    {
        var a = new RegisteredInstrument { Name = "A", DriverId = "keysight.34401a", VisaAddress = "GPIB246::7::INSTR", Commissioning = "GpibScpiConfirmed" };
        var b = new RegisteredInstrument { Name = "B", DriverId = a.DriverId, VisaAddress = "gpib246::7::INSTR", Commissioning = a.Commissioning };
        var first = new DeviceOperationStep { Instrument = a }; var second = new DeviceOperationStep { Instrument = b };
        var plan = new TestPlan(); plan.ChildTestSteps.Add(first); plan.ChildTestSteps.Add(second);
        _ = Assert.Throws<ArgumentException>(() => PlanDeviceOverlay.Apply(plan, new("plan", [new("GPIB246::7::INSTR")])));
        Assert.Same(a, first.Instrument); Assert.Same(b, second.Instrument);
    }
    [Fact]
    public void Case_colliding_alias_and_slot_names_and_physical_alias_shadow_are_rejected()
    {
        var duplicate = new Dictionary<string, string>(StringComparer.Ordinal) { { "A", "TCPIP0::one::INSTR" }, { "a", "TCPIP0::two::INSTR" } };
        _ = Assert.Throws<ArgumentException>(() => new StationDeviceContext("plan", [], duplicate));
        _ = Assert.Throws<ArgumentException>(() => new StationDeviceContext("plan", [], approvedAliases: duplicate));
        _ = Assert.Throws<ArgumentException>(() => new StationDeviceContext("plan", [], approvedAliases: new Dictionary<string, string> { { "TCPIP0::one::INSTR", "TCPIP0::two::INSTR" } }));
    }
    [Fact]
    public void Managed_Gpib_spelling_shares_a_physical_owner_after_pure_normalization()
    {
        var a = new RegisteredInstrument { Name = "A", DriverId = "keysight.34461a", VisaAddress = "GPIB0::1::INSTR" };
        var b = new RegisteredInstrument { Name = "B", DriverId = a.DriverId, VisaAddress = "gpib00::01::instr" };
        var x = new DeviceOperationStep { Instrument = a }; var y = new DeviceOperationStep { Instrument = b }; var plan = new TestPlan(); plan.ChildTestSteps.Add(x); plan.ChildTestSteps.Add(y);
        using (var overlay = PlanDeviceOverlay.Apply(plan, new("plan", []))) { Assert.Same(x.Instrument, y.Instrument); Assert.Equal("B", overlay.AuthoredSlots[y.Id]); }
        Assert.Same(a, x.Instrument); Assert.Same(b, y.Instrument);
    }
    [Fact]
    public void Partial_station_draft_keeps_omitted_authority_unknown_and_blank_address_portable()
    {
        var context = new StationDeviceContext("plan", []);
        Assert.Null(context.ResolvePortable("plan", "analyzer", new("keysight.hp3585b", "")));
        var raw = new DeviceBinding("keysight.hp3585b", "TCPIP0::analyzer::INSTR", Commissioning: "QualifiedNativeTraceNormalModeConfirmed");
        Assert.Null(context.ResolvePortable("plan", "analyzer", raw)!.UngatedZeroSpanNormalModeConfirmed);
        Assert.False(context.Resolve("plan", "analyzer", raw).UngatedZeroSpanNormalModeConfirmed);
        _ = Assert.Throws<ArgumentException>(() => context.Resolve("plan", "analyzer", raw with { Address = "" }));
    }

}
