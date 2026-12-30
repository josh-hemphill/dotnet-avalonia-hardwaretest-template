using HardwareTest.Core.Hardware;
using HardwareTest.Core.Settings;
using HardwareTest.Features.Instruments;
using HardwareTest.Features.Settings;
using HardwareTest.OpenTap.Host;
using HardwareTest.ViewModels.Tests.Fakes;
using Xunit;

namespace HardwareTest.ViewModels.Tests;

[Collection("OpenTAP catalog fixtures")]
public sealed class InstrumentsStationBindingsTests
{
    private const string Canonical = "GPIB234::7::INSTR";
    private const string Alias = "bench-meter-234";
    private const string UsbAlias = "USB-meter";
    private const string UsbTarget = "USB0::0x1234::0x5678::SerialAbC::INSTR";
    private const string DemoAlias = "station-demo-meter-236";
    private const string DemoTarget = "MOCK::REFERENCE-METER-236";
    private const string PxiAlias = "USB-meter-236";
    private const string PxiTarget = "PXI0::236::INSTR";

    // The first session seals aliases for this test process. Register the
    // fixture before any other test can create a Worker or open a session.
    [System.Runtime.CompilerServices.ModuleInitializer]
    internal static void RegisterFixtureAlias()
    {
        HostBusOwnership.RegisterAlias(Alias, Canonical);
        HostBusOwnership.RegisterAlias(UsbAlias, UsbTarget);
        HostBusOwnership.RegisterAlias(DemoAlias, DemoTarget);
        HostBusOwnership.RegisterAlias(PxiAlias, PxiTarget);
        HostBusOwnership.RegisterAlias("bench-usb-237", "USB0::0x0957::0x0607::MY237::INSTR");
        HostBusOwnership.RegisterAlias("bench-pxi-237", "PXI0::237::INSTR");
    }

    private static string WriteMeterPlan(string id, string driverId = "")
    {
        var path = Path.Combine(AppContext.BaseDirectory, "Programs", id + ".TapPlan");
        _ = Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        // Load actual device XML in Operator without a preloaded worker or instrument library.
        File.WriteAllText(path, $"""
            <TestPlan type="OpenTap.TestPlan">
              <Steps>
                <TestStep type="emb:HardwareTest.OpenTap.Plugins.Instruments.DeviceOperationStep" Id="b19f8595-70ab-4af8-8c20-05c6c912d10a">
                  <Instrument type="HardwareTest.OpenTap.Plugins.Instruments.RegisteredInstrument">
                    <Name>Meter</Name>
                    <VisaAddress></VisaAddress>
                    <DriverId>{driverId}</DriverId>
                  </Instrument>
                  <Operation>QueryIdentity</Operation>
                  <PublicationPolicy>LegacyCompatibleV1</PublicationPolicy>
                  <Name>Read meter identity</Name>
                </TestStep>
              </Steps>
            </TestPlan>
            """);
        return path;
    }

    [Theory]
    [InlineData("GPIB1::07::INSTR", "GPIB1::7::INSTR", true)]
    [InlineData("GPIB1::07::INSTR", "GPIB1::7::INSTR", false)]
    [InlineData(UsbAlias, UsbTarget, true)]
    [InlineData(UsbAlias, UsbTarget, false)]
    public async Task Discovery_checks_pending_registered_slots_at_the_resolved_address(
        string address, string target, bool selectSlot)
    {
        var id = "station-" + Guid.NewGuid().ToString("N");
        var path = WriteMeterPlan(id);
        try
        {
            var store = new FakeSettingsStore();
            store.AppSettings.UseMockVisa = false;
            store.AppSettings.PlanSlotOverrides = [new() { PlanId = id, SlotName = "Meter", Resource = address }];
            var sessions = new RefusingVisa();
            var vm = new InstrumentsViewModel(store, new FakeVisaDiscovery(), new FakeOpenTapSession(), sessions);
            vm.FocusProgram(id, "Meter");
            var meter = Assert.IsType<SlotOverrideItemViewModel>(vm.SelectedSlot);
            Assert.Equal(address, meter.OverrideResource);
            Assert.Equal(target, meter.EffectiveResource);
            Assert.Equal(StationSlotReadinessKind.PendingStationConfiguration, meter.Readiness.Kind);
            if (!selectSlot) vm.SelectedSlot = null;
            vm.SelectedOpenTap = new()
            {
                Address = address,
                Source = "OpenTAP",
                Kind = "VisaAddress",
                SupportsMessageQuery = VisaResourceParser.Parse(address).SupportsMessageQuery,
            };

            await vm.QuerySelectedIdnCommand.ExecuteAsync();

            Assert.Equal(0, sessions.Opens);
            Assert.Contains(id + "/Meter", vm.Status, StringComparison.Ordinal);
            Assert.False(meter.HasLastIdn);
        }
        finally { File.Delete(path); }
    }

    [Theory]
    [InlineData("GPIB1::07::INSTR", "GPIB1::7::INSTR", true)]
    [InlineData("GPIB1::07::INSTR", "GPIB1::7::INSTR", false)]
    [InlineData(UsbAlias, UsbTarget, true)]
    [InlineData(UsbAlias, UsbTarget, false)]
    public async Task Invalid_timeout_blocks_canonical_discovery_even_when_the_slot_keeps_its_raw_address(
        string address, string target, bool selectSlot)
    {
        var id = "invalid-timeout-" + Guid.NewGuid().ToString("N");
        var path = WriteMeterPlan(id, "keysight.34461a");
        try
        {
            File.WriteAllText(path, File.ReadAllText(path).Replace("</DriverId>",
                "</DriverId><IoTimeoutMilliseconds>99</IoTimeoutMilliseconds>", StringComparison.Ordinal));
            var store = new FakeSettingsStore();
            store.AppSettings.UseMockVisa = false;
            store.AppSettings.PlanSlotOverrides = [new() { PlanId = id, SlotName = "Meter", Resource = address }];
            var sessions = new RefusingVisa();
            var vm = new InstrumentsViewModel(store, new FakeVisaDiscovery(), new FakeOpenTapSession(), sessions);
            vm.FocusProgram(id, "Meter");
            var meter = Assert.IsType<SlotOverrideItemViewModel>(vm.SelectedSlot);
            Assert.Equal(address, meter.OverrideResource);
            Assert.Contains("timeout", meter.ConfigurationIssue, StringComparison.OrdinalIgnoreCase);
            if (!selectSlot) vm.SelectedSlot = null;
            vm.SelectedVisa = new() { Resource = target, Description = "Meter", SupportsMessageQuery = true };

            await vm.QuerySelectedIdnCommand.ExecuteAsync();

            Assert.Equal(0, sessions.Opens);
            Assert.Contains(id + "/Meter", vm.Status, StringComparison.Ordinal);
            Assert.False(meter.HasLastIdn);
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public async Task Discovery_checks_a_matching_pending_slot_even_when_the_program_filter_hides_it()
    {
        var id = "filtered-" + Guid.NewGuid().ToString("N");
        var path = WriteMeterPlan(id);
        try
        {
            var store = new FakeSettingsStore();
            store.AppSettings.UseMockVisa = false;
            store.AppSettings.PlanSlotOverrides = [new() { PlanId = id, SlotName = "Meter", Resource = UsbAlias }];
            var sessions = new RefusingVisa();
            var vm = new InstrumentsViewModel(store, new FakeVisaDiscovery(), new FakeOpenTapSession(), sessions);
            vm.FocusProgram("sample", "DMM");
            Assert.DoesNotContain(vm.VisibleSlots, row => row.PlanId == id);
            var pending = Assert.Single(vm.SlotOverrides, row => row.PlanId == id);
            Assert.Equal(StationSlotReadinessKind.PendingStationConfiguration, pending.Readiness.Kind);
            vm.SelectedSlot = null;
            vm.SelectedVisa = new() { Resource = UsbTarget, Description = "Meter", SupportsMessageQuery = true };

            await vm.QuerySelectedIdnCommand.ExecuteAsync();

            Assert.Equal(0, sessions.Opens);
            Assert.Contains(id + "/Meter", vm.Status, StringComparison.Ordinal);
            Assert.False(pending.HasLastIdn);
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public async Task Overlong_edit_preserves_saved_settings_and_can_be_corrected_without_a_refresh()
    {
        var folder = Directory.CreateTempSubdirectory();
        try
        {
            var store = new SettingsStore(folder.FullName);
            await store.LoadAsync();
            var vm = new InstrumentsViewModel(store, new FakeVisaDiscovery(), new FakeOpenTapSession(), new RefusingVisa());
            vm.FocusProgram("sample", "DMM");
            var meter = Assert.IsType<SlotOverrideItemViewModel>(vm.SelectedSlot);
            var accepted = "MOCK::" + new string('a', 1018);
            meter.OverrideResource = accepted;
            await vm.SaveCommand.ExecuteAsync();
            Assert.Equal(accepted, Assert.Single(store.AppSettings.PlanSlotOverrides).Resource);
            var disk = File.ReadAllBytes(store.SettingsPath);

            meter.OverrideResource += "x";
            await vm.SaveCommand.ExecuteAsync();

            Assert.Equal(disk, File.ReadAllBytes(store.SettingsPath));
            Assert.Equal(accepted, Assert.Single(store.AppSettings.PlanSlotOverrides).Resource);
            Assert.Contains("1024", vm.Status, StringComparison.Ordinal);
            Assert.Equal(1025, meter.OverrideResource.Length);
            meter.OverrideResource = "MOCK::corrected";
            await vm.SaveCommand.ExecuteAsync();
            await vm.RefreshSlotsCommand.ExecuteAsync();
            Assert.Equal("MOCK::corrected", vm.SelectedSlot!.OverrideResource);
        }
        finally { folder.Delete(true); }
    }

    [Theory]
    [InlineData("DMM", true)]
    [InlineData(" DMM", false)]
    [InlineData("", false)]
    public async Task Invalid_saved_entry_can_be_removed_after_restart_without_discarding_other_programs(string slot, bool oversized)
    {
        var folder = Directory.CreateTempSubdirectory();
        try
        {
            var store = new SettingsStore(folder.FullName);
            await store.LoadAsync();
            store.AppSettings.PlanSlotOverrides =
            [
                new() { PlanId = "sample", SlotName = slot, RoleHint = "dmm", Resource = oversized ? new string('x', 1025) : "MOCK::invalid" },
                new() { PlanId = "other", SlotName = "DMM", Resource = "MOCK::unrelated" },
            ];
            await store.SaveAppSettingsAsync();
            var reopened = new SettingsStore(folder.FullName);
            await reopened.LoadAsync();
            var vm = new InstrumentsViewModel(reopened, new FakeVisaDiscovery(), new FakeOpenTapSession(), new RefusingVisa());
            var invalid = Assert.Single(vm.InvalidOverrides);
            Assert.Equal(slot, invalid.SlotName);
            if (slot.Length > 0) Assert.DoesNotContain(vm.SlotOverrides, row => row.PlanId == "sample");
            var before = File.ReadAllBytes(reopened.SettingsPath);
            await vm.RemoveInvalidCommand.ExecuteAsync();
            Assert.Equal(before, File.ReadAllBytes(reopened.SettingsPath));

            vm.SelectedInvalid = invalid;
            await vm.RemoveInvalidCommand.ExecuteAsync();

            Assert.False(vm.HasInvalidOverrides);
            Assert.Null(vm.SelectedInvalid);
            Assert.Contains(vm.SlotOverrides, row => row.PlanId == "sample" && row.SlotName == "DMM" && !row.IsOverridden);
            await reopened.LoadAsync();
            Assert.Equal("MOCK::unrelated", Assert.Single(reopened.AppSettings.PlanSlotOverrides).Resource);
        }
        finally { folder.Delete(true); }
    }

    [Fact]
    public async Task Invalid_entry_removal_rechecks_drafts_snapshot_and_write_outcome()
    {
        var store = new FakeSettingsStore();
        store.AppSettings.PlanSlotOverrides = [new() { PlanId = "broken", SlotName = "bad ", Resource = "MOCK::one" }];
        var vm = new InstrumentsViewModel(store, new FakeVisaDiscovery(), new FakeOpenTapSession(), new RefusingVisa());
        vm.SelectedInvalid = Assert.Single(vm.InvalidOverrides);
        vm.SlotOverrides[0].OverrideResource = "MOCK::draft";
        await vm.RemoveInvalidCommand.ExecuteAsync();
        Assert.Equal(0, store.SaveAppCount);
        await vm.SaveCommand.ExecuteAsync();
        Assert.Contains(store.AppSettings.PlanSlotOverrides, item => item.PlanId == "broken");
        vm.SelectedInvalid = Assert.Single(vm.InvalidOverrides);
        store.AppSettings.PlanSlotOverrides[0].Resource = "MOCK::changed";
        await vm.RemoveInvalidCommand.ExecuteAsync();
        Assert.Equal(1, store.SaveAppCount);
        Assert.Contains("Refresh slots", vm.Status, StringComparison.Ordinal);
        await vm.RefreshSlotsCommand.ExecuteAsync();
        vm.SelectedInvalid = Assert.Single(vm.InvalidOverrides);
        store.LastPersistenceError = "Disk full";
        await vm.RemoveInvalidCommand.ExecuteAsync();
        Assert.Contains("Disk full", vm.Status, StringComparison.Ordinal);
        Assert.Equal("MOCK::changed", store.AppSettings.PlanSlotOverrides[0].Resource);
        store.LastPersistenceError = null;
        await vm.RemoveInvalidCommand.ExecuteAsync();
        Assert.Equal("MOCK::draft", Assert.Single(store.AppSettings.PlanSlotOverrides).Resource);
    }

    [Theory]
    [InlineData(DemoAlias, DemoTarget, "slot")]
    [InlineData(DemoTarget, DemoTarget, "slot")]
    [InlineData(DemoTarget, DemoTarget, "visa")]
    [InlineData(DemoAlias, DemoTarget, "opentap")]
    [InlineData(PxiAlias, PxiTarget, "slot")]
    [InlineData(PxiAlias, PxiTarget, "visa")]
    [InlineData(PxiAlias, PxiTarget, "opentap")]
    [InlineData(PxiTarget, PxiTarget, "visa")]
    public async Task Physical_identity_also_requires_a_supported_resolved_target(string address, string target, string source)
    {
        var store = new FakeSettingsStore();
        store.AppSettings.UseMockVisa = false;
        store.AppSettings.PlanSlotOverrides = [new() { PlanId = "sample", SlotName = "DMM", Resource = address }];
        var sessions = new RefusingVisa();
        var vm = new InstrumentsViewModel(store, new FakeVisaDiscovery(), new FakeOpenTapSession(), sessions);
        vm.FocusProgram("sample", "DMM");
        var meter = Assert.IsType<SlotOverrideItemViewModel>(vm.SelectedSlot);
        Assert.Equal(target, meter.EffectiveResource);
        if (source != "slot") vm.SelectedSlot = null;
        if (source == "visa")
        {
            vm.SelectedVisa = new() { Resource = address, Description = "Meter", SupportsMessageQuery = true };
        }
        if (source == "opentap")
        {
            vm.SelectedOpenTap = new() { Address = address, Source = "OpenTAP", Kind = "VisaAddress", SupportsMessageQuery = true };
        }

        await vm.QuerySelectedIdnCommand.ExecuteAsync();

        Assert.Equal(0, sessions.Opens);
        Assert.False(meter.HasLastIdn);
        Assert.False(vm.SelectedVisa?.HasIdn ?? false);
        Assert.False(vm.SelectedOpenTap?.HasIdn ?? false);
        Assert.Contains("manually", vm.Status, StringComparison.Ordinal);
        Assert.DoesNotContain("Query *IDN?", vm.CommissionTitle, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Demo_alias_can_still_be_queried_in_mock_mode()
    {
        var store = new FakeSettingsStore();
        store.AppSettings.UseMockVisa = true;
        store.AppSettings.PlanSlotOverrides = [new() { PlanId = "sample", SlotName = "DMM", Resource = DemoAlias }];
        var folder = Directory.CreateTempSubdirectory();
        try
        {
            var history = new FileStationIdnStore(folder.FullName);
            var vm = new InstrumentsViewModel(store, new FakeVisaDiscovery(), new FakeOpenTapSession(),
                new MockVisaSessionFactory(new VisaSessionGate()), idnStore: history);
            vm.FocusProgram("sample", "DMM");
            await vm.QuerySelectedIdnCommand.ExecuteAsync();
            Assert.True(vm.SelectedSlot!.HasLastIdn, vm.Status);
            Assert.Equal(DemoTarget, Assert.Single(history.List()).Resource);
        }
        finally { folder.Delete(recursive: true); }
    }

    [Fact]
    public async Task Managed_alias_records_only_the_selected_supported_slot_at_its_effective_address()
    {
        var id = "station-" + Guid.NewGuid().ToString("N");
        var path = WriteMeterPlan(id, "keysight.34461a");
        var folder = Directory.CreateTempSubdirectory();
        try
        {
            var store = new FakeSettingsStore();
            store.AppSettings.UseMockVisa = false;
            store.AppSettings.PlanSlotOverrides = [new() { PlanId = id, SlotName = "Meter", Resource = UsbAlias }];
            var idn = new FileStationIdnStore(folder.FullName);
            var vm = new InstrumentsViewModel(store, new FakeVisaDiscovery(), new FakeOpenTapSession(),
                new MockVisaSessionFactory(new VisaSessionGate()), idnStore: idn);
            vm.FocusProgram(id, "Meter");
            var meter = Assert.IsType<SlotOverrideItemViewModel>(vm.SelectedSlot);
            Assert.True(meter.SupportsIdentityQuery);
            vm.SelectedSlot = null;
            vm.SelectedVisa = new() { Resource = UsbAlias, Description = "Meter", SupportsMessageQuery = true };
            await vm.QuerySelectedIdnCommand.ExecuteAsync();
            Assert.True(vm.SelectedVisa.HasIdn, vm.Status);
            Assert.Empty(idn.List());

            vm.SelectedSlot = meter;
            await vm.QuerySelectedIdnCommand.ExecuteAsync();
            Assert.True(meter.HasLastIdn, vm.Status);
            Assert.Equal(UsbTarget, Assert.Single(idn.List()).Resource);
            Assert.Equal(UsbAlias, meter.OverrideResource);
        }
        finally
        {
            File.Delete(path);
            folder.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task Approved_alias_supplies_a_portable_model_but_does_not_enable_generic_native_queries()
    {
        var id = "station-" + Guid.NewGuid().ToString("N");
        var path = WriteMeterPlan(id);
        try
        {
            var store = new FakeSettingsStore();
            store.AppSettings.UseMockVisa = false;
            store.AppSettings.PlanSlotOverrides = [new() { PlanId = id, SlotName = "Meter", Resource = Alias }];
            var sessions = new RefusingVisa();
            var vm = new InstrumentsViewModel(store, new FakeVisaDiscovery(), new FakeOpenTapSession(), sessions);
            Assert.True(vm.SlotOverrides.Any(slot => slot.PlanId == id), vm.Status);
            vm.FocusProgram(id, "Meter");
            Assert.Equal(StationSlotReadinessKind.PendingStationConfiguration, vm.SelectedSlot!.Readiness.Kind);
            store.AppSettings.NativeGpibEndpoints = [new(Canonical, DriverId: "keysight.34461a")];
            await vm.RefreshSlotsCommand.ExecuteAsync();
            var meter = Assert.IsType<SlotOverrideItemViewModel>(vm.SelectedSlot);
            Assert.Equal(Alias, meter.OverrideResource);
            Assert.Equal(Canonical, meter.EffectiveResource);
            Assert.Empty(meter.PlanDefaultResource);
            Assert.Equal(StationSlotReadinessKind.Ready, meter.Readiness.Kind);
            Assert.True(meter.SupportsIdentityQuery);
            Assert.Contains("34461", meter.TypeName, StringComparison.Ordinal);
            Assert.DoesNotContain("Query *IDN?", vm.CommissionTitle, StringComparison.Ordinal);
            await vm.QuerySelectedIdnCommand.ExecuteAsync();
            Assert.Contains("manually", vm.Status, StringComparison.Ordinal);
            Assert.Equal(0, sessions.Opens);
            await vm.ClearOverrideCommand.ExecuteAsync();
            Assert.Equal(StationSlotReadinessKind.Unbound, meter.Readiness.Kind);
            Assert.Null(meter.SupportsIdentityQuery);
            meter.OverrideResource = "unapproved";
            Assert.Contains("unclassified", meter.ConfigurationIssue, StringComparison.Ordinal);
            meter.OverrideResource = Alias;
            Assert.True(meter.SupportsIdentityQuery);
            Assert.Equal(Canonical, meter.EffectiveResource);
            await vm.SaveCommand.ExecuteAsync();
            Assert.Equal(Alias, Assert.Single(store.AppSettings.PlanSlotOverrides).Resource);
            var installed = PlanContractValidator.ValidateFile(path, new() { Settings = store.AppSettings, ValidateNativeInventory = true });
            Assert.DoesNotContain(installed.Findings, finding => finding.Code is "DEVICE_CONFIGURATION" or "DEVICE_STATION_UNRESOLVED"
                or "NATIVE_INVENTORY" or "PLAN_LOAD_FAILED" or "DEVICE_STATION_BINDING");

            store.AppSettings.UseMockVisa = true;
            await vm.RefreshSlotsCommand.ExecuteAsync();
            Assert.Equal(StationSlotReadinessKind.PendingStationConfiguration, vm.SelectedSlot!.Readiness.Kind);
            store.AppSettings.NativeGpibSimulation = new("missing-transcript", new string('0', 64));
            await vm.RefreshSlotsCommand.ExecuteAsync();
            Assert.Equal(StationSlotReadinessKind.Ready, vm.SelectedSlot!.Readiness.Kind);
            Assert.True(vm.SelectedSlot.SupportsIdentityQuery);
            await vm.QuerySelectedIdnCommand.ExecuteAsync();
            Assert.Equal(0, sessions.Opens);
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public async Task Legacy_role_only_entry_requires_native_repair_without_overwriting_the_explicit_slot()
    {
        var id = "repair-" + Guid.NewGuid().ToString("N");
        var path = WriteMeterPlan(id);
        try
        {
            var store = new FakeSettingsStore();
            store.AppSettings.UseMockVisa = false;
            store.AppSettings.NativeGpibEndpoints = [new(Canonical, DriverId: "keysight.34461a")];
            store.AppSettings.PlanSlotOverrides = [new() { PlanId = id, SlotName = "Meter", Resource = Alias }];
            var sessions = new RefusingVisa();
            var vm = new InstrumentsViewModel(store, new FakeVisaDiscovery(), new FakeOpenTapSession(), sessions);
            vm.FocusProgram(id, "Meter");

            // A role alone does not identify a slot. Preserve the explicit assignment
            // in interactive mode and require repair before native deployment.
            store.AppSettings.PlanSlotOverrides.Add(new() { PlanId = id, RoleHint = "dmm", Resource = "GPIB234::8::INSTR" });
            await vm.RefreshSlotsCommand.ExecuteAsync();
            Assert.Equal(Canonical, vm.SelectedSlot!.EffectiveResource);
            var refusal = PlanContractValidator.ValidateFile(path, new() { Settings = store.AppSettings, ValidateNativeInventory = true });
            Assert.Contains(refusal.Findings, finding => finding.Code == "NATIVE_INVENTORY");
            vm.SelectedInvalid = Assert.Single(vm.InvalidOverrides);
            await vm.RemoveInvalidCommand.ExecuteAsync();
            Assert.Equal(Alias, Assert.Single(store.AppSettings.PlanSlotOverrides).Resource);
            var installed = PlanContractValidator.ValidateFile(path, new() { Settings = store.AppSettings, ValidateNativeInventory = true });
            Assert.DoesNotContain(installed.Findings, finding => finding.Code is "DEVICE_CONFIGURATION" or "DEVICE_STATION_UNRESOLVED"
                or "NATIVE_INVENTORY" or "PLAN_LOAD_FAILED" or "DEVICE_STATION_BINDING");
            Assert.Equal(0, sessions.Opens);
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public async Task Failed_plan_diagnostics_and_saved_entries_survive_an_unrelated_save()
    {
        var store = new FakeSettingsStore();
        store.AppSettings.PlanSlotOverrides =
        [
            new() { PlanId = "sample", SlotName = "DMM", Resource = "MOCK::one" },
            new() { PlanId = "SAMPLE", SlotName = "dmm", Resource = "MOCK::two" },
        ];
        var vm = new InstrumentsViewModel(store, new FakeVisaDiscovery(), new FakeOpenTapSession(), new RefusingVisa());
        Assert.Contains("Repeated station slot", vm.Status, StringComparison.Ordinal);
        Assert.DoesNotContain(vm.SlotOverrides, slot => slot.PlanId == "sample");
        vm.SelectedDuplicate = vm.DuplicateOverrides[1];
        vm.SlotOverrides[0].OverrideResource = "MOCK::edited";
        await vm.SaveCommand.ExecuteAsync();
        Assert.Equal(3, store.AppSettings.PlanSlotOverrides.Count);
        Assert.Contains("Repeated entries remain unchanged", vm.Status, StringComparison.Ordinal);
        Assert.Equal(2, vm.DuplicateOverrides.Count);
        Assert.Contains(store.AppSettings.PlanSlotOverrides, item => item.Resource == "MOCK::one");
        Assert.Contains(store.AppSettings.PlanSlotOverrides, item => item.Resource == "MOCK::two");
    }

    [Theory]
    [InlineData(Alias)]
    [InlineData("GPIB234::07::INSTR")]
    [InlineData("GPIB234::8::INSTR")]
    public async Task Discovery_never_uses_managed_visa_on_a_native_board(string address)
    {
        var store = new FakeSettingsStore();
        store.AppSettings.UseMockVisa = false;
        store.AppSettings.NativeGpibEndpoints = [new(Canonical, DriverId: "keysight.34461a")];
        var sessions = new RefusingVisa();
        var vm = new InstrumentsViewModel(store, new FakeVisaDiscovery(), new FakeOpenTapSession(), sessions)
        {
            SelectedSlot = null,
            SelectedVisa = Discovered(address),
        };
        await vm.QuerySelectedIdnCommand.ExecuteAsync();
        Assert.Equal(0, sessions.Opens);
        // The alias belongs to a configured native route, which needs a program slot to query.
        Assert.Contains(address == Alias ? "Select one registered program slot" : "unavailable", vm.Status, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Keeping_one_saved_entry_restores_the_failed_program_and_preserves_other_keys_on_disk()
    {
        var folder = Directory.CreateTempSubdirectory();
        try
        {
            var store = new SettingsStore(folder.FullName);
            await store.LoadAsync();
            store.AppSettings.ThemePreference = "Dark";
            store.AppSettings.PlanSlotOverrides =
            [
                new() { PlanId = "sample", SlotName = "DMM", Resource = "MOCK::one" },
                new() { PlanId = "other", SlotName = "DMM", Resource = "MOCK::other" },
                new() { PlanId = "SAMPLE", SlotName = "dmm", Resource = "MOCK::two", RoleHint = "bench" },
                new() { PlanId = "sample", SlotName = "DMM", Resource = "" },
                new() { PlanId = "sample", SlotName = "DMM", Resource = "MOCK::three" },
                new() { PlanId = "OTHER", SlotName = "dmm", Resource = "MOCK::another" },
                new() { PlanId = "sample", SlotName = "spare", Resource = "MOCK::spare" },
            ];
            await store.SaveAppSettingsAsync();
            await store.LoadAsync();
            var sessions = new RefusingVisa();
            var vm = new InstrumentsViewModel(store, new FakeVisaDiscovery(), new FakeOpenTapSession(), sessions);
            Assert.DoesNotContain(vm.SlotOverrides, slot => slot.PlanId == "sample");
            Assert.True(vm.HasDuplicateOverrides);
            Assert.Equal(5, vm.DuplicateOverrides.Count);
            Assert.Null(vm.SelectedDuplicate);
            var before = File.ReadAllBytes(store.SettingsPath);
            await vm.ResolveDuplicateCommand.ExecuteAsync();
            Assert.Equal(before, File.ReadAllBytes(store.SettingsPath));
            Assert.Contains("Select", vm.Status, StringComparison.Ordinal);

            var keep = Assert.Single(vm.DuplicateOverrides, item => item.Resource == "MOCK::two");
            Assert.Contains("SAMPLE / dmm", keep.Description, StringComparison.Ordinal);
            Assert.Contains("MOCK::two", keep.Description, StringComparison.Ordinal);
            Assert.Contains("bench", keep.Description, StringComparison.Ordinal);
            vm.SelectedDuplicate = keep;
            Assert.Equal(before, File.ReadAllBytes(store.SettingsPath));
            await vm.ResolveDuplicateCommand.ExecuteAsync();

            Assert.Null(vm.SelectedDuplicate);
            Assert.Equal(2, vm.DuplicateOverrides.Count);
            Assert.All(vm.DuplicateOverrides, item => Assert.Equal("other", item.PlanId, ignoreCase: true));
            vm.FocusProgram("sample", "DMM");
            Assert.Equal("MOCK::two", vm.SelectedSlot!.OverrideResource);
            var reloaded = new SettingsStore(folder.FullName);
            await reloaded.LoadAsync();
            Assert.Equal("Dark", reloaded.AppSettings.ThemePreference);
            var saved = reloaded.AppSettings.PlanSlotOverrides;
            Assert.Equal(["MOCK::other", "MOCK::two", "", "MOCK::another", "MOCK::spare"], saved.Select(item => item.Resource));
            Assert.Equal(("SAMPLE", "dmm", "bench"), (saved[1].PlanId, saved[1].SlotName, saved[1].RoleHint));
            Assert.Equal("MOCK::two", StationDeviceContext.SavedSlotAddresses("sample", saved)["DMM"]);
            _ = Assert.Throws<ArgumentException>(() => StationDeviceContext.SavedSlotAddresses("other", saved));
            Assert.Equal(0, sessions.Opens);
        }
        finally { folder.Delete(recursive: true); }
    }

    [Theory]
    [InlineData(SettingSource.Environment)]
    [InlineData(SettingSource.CommandLine)]
    public async Task Deployment_owned_duplicates_allow_review_but_refuse_repair(SettingSource source)
    {
        var store = new FakeSettingsStore
        {
            Provenance = [new SettingProvenance { Key = "PlanSlotOverrides[1].Resource", Source = source, EffectiveValue = "MOCK::two" }],
        };
        store.AppSettings.PlanSlotOverrides =
        [
            new() { PlanId = "sample", SlotName = "DMM", Resource = "MOCK::one" },
            new() { PlanId = "sample", SlotName = "DMM", Resource = "MOCK::two" },
        ];
        var vm = new InstrumentsViewModel(store, new FakeVisaDiscovery(), new FakeOpenTapSession(), new RefusingVisa());
        Assert.True(vm.BindingsReadOnly);
        Assert.False(vm.CanEditBindings);
        Assert.Equal(2, vm.DuplicateOverrides.Count);
        vm.SelectedDuplicate = vm.DuplicateOverrides[0];
        await vm.ResolveDuplicateCommand.ExecuteAsync();
        Assert.Equal(vm.BindingOwnershipHint, vm.Status);
        Assert.Equal(0, store.SaveAppCount);
        Assert.Equal(2, store.AppSettings.PlanSlotOverrides.Count);
    }

    [Fact]
    public async Task Duplicate_repair_rejects_unsaved_edits_and_stale_reviews_and_can_retry_a_failed_write()
    {
        var store = new FakeSettingsStore();
        store.AppSettings.PlanSlotOverrides =
        [
            new() { PlanId = "sample", SlotName = "DMM", Resource = "MOCK::one" },
            new() { PlanId = "sample", SlotName = "DMM", Resource = "MOCK::two" },
        ];
        var vm = new InstrumentsViewModel(store, new FakeVisaDiscovery(), new FakeOpenTapSession(), new RefusingVisa());
        vm.SelectedDuplicate = vm.DuplicateOverrides[0];
        vm.SlotOverrides[0].OverrideResource = "MOCK::draft";
        await vm.ResolveDuplicateCommand.ExecuteAsync();
        Assert.Contains("Save overrides", vm.Status, StringComparison.Ordinal);
        Assert.Equal("MOCK::draft", vm.SlotOverrides[0].OverrideResource);
        Assert.Equal(0, store.SaveAppCount);

        await vm.RefreshSlotsCommand.ExecuteAsync();
        vm.SelectedDuplicate = vm.DuplicateOverrides[0];
        store.AppSettings.PlanSlotOverrides[1].Resource = "MOCK::changed";
        await vm.ResolveDuplicateCommand.ExecuteAsync();
        Assert.Contains("Refresh slots", vm.Status, StringComparison.Ordinal);
        Assert.Equal(0, store.SaveAppCount);

        await vm.RefreshSlotsCommand.ExecuteAsync();
        var before = store.AppSettings.PlanSlotOverrides;
        var keep = vm.DuplicateOverrides[0];
        vm.SelectedDuplicate = keep;
        store.LastPersistenceError = "Disk full";
        await vm.ResolveDuplicateCommand.ExecuteAsync();
        Assert.Contains("Disk full", vm.Status, StringComparison.Ordinal);
        Assert.Same(before, store.AppSettings.PlanSlotOverrides);
        Assert.Same(keep, vm.SelectedDuplicate);
        Assert.False(vm.IsBusy);
        store.LastPersistenceError = null;
        await vm.ResolveDuplicateCommand.ExecuteAsync();
        Assert.Equal("MOCK::one", Assert.Single(store.AppSettings.PlanSlotOverrides).Resource);
        Assert.False(vm.HasDuplicateOverrides);
    }

    [Fact]
    public async Task Discovery_cannot_send_a_generic_identity_query_to_a_newly_commissioned_native_route()
    {
        const string address = "GPIB233::8::INSTR";
        var store = new FakeSettingsStore();
        store.AppSettings.UseMockVisa = false;
        var sessions = new RefusingVisa();
        var vm = new InstrumentsViewModel(store, new FakeVisaDiscovery(), new FakeOpenTapSession(), sessions)
        {
            SelectedVisa = new() { Resource = address, Description = "Meter", SupportsMessageQuery = true },
        };
        store.AppSettings.NativeGpibEndpoints = [new(address, DriverId: "keysight.34461a")];
        await vm.QuerySelectedIdnCommand.ExecuteAsync();
        Assert.Equal(0, sessions.Opens);
        Assert.Contains("manually", vm.Status, StringComparison.Ordinal);
    }

    // What the Instruments page lists for a resource that discovery returned.
    private static DiscoveredResourceItem Discovered(string address)
    {
        var info = VisaResourceInfo.FromResource(address);
        return new() { Resource = info.Resource, Description = info.Description, SupportsMessageQuery = info.SupportsMessageQuery };
    }

    [Theory]
    [InlineData("bench-usb-237", true)]
    [InlineData("bench-pxi-237", false)]
    [InlineData("unknown-meter", false)]
    public async Task A_discovered_alias_is_queried_when_its_device_answers_messages(string address, bool queried)
    {
        var store = new FakeSettingsStore();
        store.AppSettings.UseMockVisa = false;
        var sessions = new RefusingVisa();
        var vm = new InstrumentsViewModel(store, new FakeVisaDiscovery(), new FakeOpenTapSession(), sessions)
        {
            SelectedSlot = null,
            SelectedVisa = Discovered(address),
        };
        Assert.False(vm.SelectedVisa.SupportsMessageQuery);
        await vm.QuerySelectedIdnCommand.ExecuteAsync();
        Assert.Equal(queried ? 1 : 0, sessions.Opens);
        Assert.Equal(!queried, vm.Status.Contains("Skipping *IDN?", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Reopening_a_slot_requires_a_matching_query_mode_and_exact_resolved_address()
    {
        var folder = Directory.CreateTempSubdirectory();
        try
        {
            var settings = new FakeSettingsStore();
            settings.AppSettings.UseMockVisa = true;
            settings.AppSettings.PlanSlotOverrides = [new() { PlanId = "sample", SlotName = "DMM", Resource = UsbAlias }];
            var history = new FileStationIdnStore(folder.FullName);
            InstrumentsViewModel Open()
            {
                var vm = new InstrumentsViewModel(settings, new FakeVisaDiscovery(), new FakeOpenTapSession(),
                    new MockVisaSessionFactory(new VisaSessionGate()), idnStore: new FileStationIdnStore(folder.FullName));
                vm.FocusProgram("sample", "DMM");
                return vm;
            }

            var mock = Open();
            await mock.QuerySelectedIdnCommand.ExecuteAsync();
            Assert.True(mock.SelectedSlot!.HasLastIdn, mock.Status);
            Assert.True(Open().SelectedSlot!.HasLastIdn);
            settings.AppSettings.UseMockVisa = false;
            Assert.False(Open().SelectedSlot!.HasLastIdn);
            var original = Assert.Single(history.List());
            Assert.Equal(UsbTarget, original.Resource);
            Assert.True(original.UseMockVisa);

            // Simulate settings from an older version without connection mode.
            File.WriteAllText(Path.Combine(folder.FullName, FileStationIdnStore.FileName),
                $$"""{"records":[{"planId":"sample","slotName":"DMM","resource":"{{UsbTarget}}","idnRaw":"Old,Meter","idnSummary":"Legacy"}]}""");
            Assert.False(Open().SelectedSlot!.HasLastIdn);
            var legacy = Assert.Single(history.List());
            Assert.Null(legacy.UseMockVisa);
            Assert.Equal("Legacy", legacy.IdnSummary);
            settings.AppSettings.UseMockVisa = true;
            Assert.False(Open().SelectedSlot!.HasLastIdn);
            original.Resource = UsbAlias;
            history.Upsert(original);
            var other = Open();
            Assert.False(other.SelectedSlot!.HasLastIdn);
            // It names another address than the slot has, so it goes.
            await other.RefreshSlotsCommand.ExecuteAsync();
            Assert.Empty(history.List());
        }
        finally { folder.Delete(recursive: true); }
    }

    [Fact]
    public async Task Mode_change_during_an_identity_query_discards_the_reply()
    {
        var store = new FakeSettingsStore();
        store.AppSettings.UseMockVisa = true;
        var folder = Directory.CreateTempSubdirectory();
        try
        {
            var idn = new FileStationIdnStore(folder.FullName);
            var vm = new InstrumentsViewModel(store, new FakeVisaDiscovery(), new FakeOpenTapSession(),
                new ChangeModeOnOpen(store), idnStore: idn);
            vm.FocusProgram("sample", "DMM");
            await vm.QuerySelectedIdnCommand.ExecuteAsync();
            Assert.False(store.AppSettings.UseMockVisa);
            Assert.Empty(idn.List());
            Assert.False(vm.SelectedSlot!.HasLastIdn);
            Assert.Contains("Refresh", vm.Status, StringComparison.Ordinal);
        }
        finally { folder.Delete(recursive: true); }
    }

    [Theory]
    [InlineData("valid")]
    [InlineData("edit")]
    [InlineData("mode")]
    [InlineData("plan")]
    [InlineData("route")]
    [InlineData("key")]
    [InlineData("ambiguous")]
    [InlineData("physical-session-required")]
    [InlineData("physical-session-stale")]
    [InlineData("physical-session-confirmed")]
    [InlineData("physical-inputs")]
    [InlineData("scripted-inputs")]
    [InlineData("scripted-inputs-missing")]
    [InlineData("scripted-inputs-stale")]
    public async Task Native_identity_is_explicit_and_is_published_only_for_the_same_binding(string change)
    {
        var id = "identity-" + Guid.NewGuid().ToString("N");
        var path = Path.Combine(AppContext.BaseDirectory, "Programs", id + ".TapPlan");
        _ = Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var folder = Directory.CreateTempSubdirectory();
        try
        {
            File.WriteAllText(path, """
                <TestPlan type="OpenTap.TestPlan">
                  <Steps>
                    <TestStep type="emb:HardwareTest.OpenTap.Plugins.Instruments.DeviceOperationStep" Id="6335fab0-3bc2-48d2-8724-639f6f977851">
                      <Instrument type="HardwareTest.OpenTap.Plugins.Instruments.RegisteredInstrument">
                        <Name>Meter</Name>
                        <VisaAddress></VisaAddress>
                        <DriverId>keysight.34461a</DriverId>
                      </Instrument>
                      <Operation>DmmRead</Operation>
                      <Name>Voltage</Name>
                    </TestStep>
                  </Steps>
                </TestPlan>
                """);
            var store = new FakeSettingsStore();
            var settings = store.AppSettings;
            settings.UseMockVisa = !change.StartsWith("physical-", StringComparison.Ordinal);
            if (settings.UseMockVisa) settings.NativeGpibSimulation = new("script", new string('a', 64));
            settings.NativeGpibEndpoints = [new(Canonical, DriverId: "keysight.34461a")];
            var sessions = new RefusingVisa();
            var records = new FileStationIdnStore(folder.FullName);
            var worker = new IdentityWorker { Settings = settings };
            var session = new OperatorSession();
            if (change.Contains("-inputs", StringComparison.Ordinal))
            {
                File.WriteAllText(Path.ChangeExtension(path, ".program.json"), """
                    {"sessionFields":{"version":2,"fields":[
                      {"id":"workOrder","label":"Work order","kind":"integer","required":true,"minimum":1},
                      {"id":"fixtureId","label":"Fixture","kind":"string"},
                      {"id":"stationId","label":"Station","kind":"string"}
                    ]}}
                    """);
                if (change != "scripted-inputs-missing")
                {
                    var values = new Dictionary<string, string> { ["workOrder"] = "17", ["fixtureId"] = "FX-01", ["stationId"] = "ST-01" };
                    session.SelectProgram(id, path, "Meter");
                    Assert.True(session.TryConfirm(ProgramCatalog.FromFile(path).Requirements, "TEST-DUT", null, null,
                        "Test operator", "generic", values, out var error, out _), error);
                }
            }
            else if (change is "physical-session-confirmed" or "physical-session-stale")
            {
                session.SelectProgram(id, path, "Meter");
                Assert.True(session.TryConfirm(ProgramRequirements.Sample, "TEST-DUT", null, null, "Test operator", "generic", out var error), error);
            }
            var vm = new InstrumentsViewModel(store, new FakeVisaDiscovery(), worker, sessions, session, idnStore: records);
            vm.FocusProgram(id, "Meter");
            var meter = Assert.IsType<SlotOverrideItemViewModel>(vm.SelectedSlot);
            meter.OverrideResource = Alias;
            Assert.Equal(Canonical, meter.EffectiveResource);
            Assert.Equal("Query identity", vm.IdentityAction);
            Assert.Equal(0, worker.Queries);
            if (change == "ambiguous") vm.SlotOverrides.Add(meter);
            worker.BeforeReply = request =>
            {
                Assert.Equal(id, request.PlanId);
                Assert.Equal(Canonical, request.Route.Address);
                Assert.Equal(Alias, request.EditedOverride);
                switch (change)
                {
                    case "edit": meter.OverrideResource = string.Empty; meter.OverrideResource = Alias; break;
                    case "mode": settings.UseMockVisa = false; break;
                    case "scripted-inputs-stale":
                    case "physical-session-stale": session.MarkStale(); break;
                    case "route": settings.NativeGpibEndpoints = [settings.NativeGpibEndpoints[0] with { AppendLineFeed = true }]; break;
                    case "plan": File.AppendAllText(path, " "); break;
                    case "key": return request with { SlotName = "Another meter" };
                }
                return request;
            };
            await vm.QuerySelectedIdnCommand.ExecuteAsync();
            Assert.Equal(0, sessions.Opens);
            Assert.Equal(change is "ambiguous" or "physical-session-required" or "scripted-inputs-missing" ? 0 : 1, worker.Queries);
            if (change is "valid" or "physical-session-confirmed" or "scripted-inputs" or "physical-inputs")
            {
                Assert.True(meter.HasLastIdn, vm.Status);
                var record = Assert.Single(records.List());
                Assert.Equal("Meter", record.SlotName);
                Assert.Equal(Canonical, record.Resource);
                Assert.Equal(settings.NativeGpibSimulation?.Sha256, record.SimulationDigest);
                if (change is "physical-session-confirmed" or "scripted-inputs" or "physical-inputs")
                {
                    var dut = Assert.IsType<DutIdentity>(worker.Dut);
                    Assert.Equal("Test operator", dut.OperatorName);
                    Assert.Equal("TEST-DUT", dut.Serial);
                    if (change is "scripted-inputs" or "physical-inputs")
                    {
                        Assert.Equal(17, dut.SessionFields["workOrder"].GetInt32());
                        Assert.Equal("FX-01", dut.SessionFields["fixtureId"].GetString());
                        Assert.Equal("ST-01", dut.SessionFields["stationId"].GetString());
                    }
                    return;
                }
                await vm.SaveCommand.ExecuteAsync();
                await vm.RefreshSlotsCommand.ExecuteAsync();
                Assert.True(vm.SelectedSlot!.HasLastIdn);
                // The guide does not ask a scripted station for its other identities.
                Assert.DoesNotContain("Query identity", vm.CommissionTitle);
                await RebindAwayAndBack(vm, records, Alias);
                await vm.QuerySelectedIdnCommand.ExecuteAsync();
                Assert.True(vm.SelectedSlot!.HasLastIdn, vm.Status);
                settings.UseMockVisa = false;
                settings.NativeGpibSimulation = null;
                await vm.RefreshSlotsCommand.ExecuteAsync();
                Assert.False(vm.SelectedSlot!.HasLastIdn);
            }
            else
            {
                Assert.Empty(records.List());
                Assert.False(meter.HasLastIdn);
                Assert.Contains("manually", vm.Status, StringComparison.Ordinal);
            }
        }
        finally { File.Delete(path); File.Delete(Path.ChangeExtension(path, ".program.json")); folder.Delete(recursive: true); }
    }

    // Another instrument can be installed at the old address while the slot points elsewhere.
    private static async Task RebindAwayAndBack(InstrumentsViewModel vm, FileStationIdnStore records, string original)
    {
        foreach (var address in new[] { "GPIB247::9::INSTR", original })
        {
            vm.SelectedSlot!.OverrideResource = address;
            await vm.SaveCommand.ExecuteAsync();
            await vm.RefreshSlotsCommand.ExecuteAsync();
            Assert.False(vm.SelectedSlot!.HasLastIdn, address);
            Assert.Empty(records.List());
        }
    }

    [Fact]
    public async Task An_address_that_changed_outside_the_application_forgets_the_identity_for_good()
    {
        var folder = Directory.CreateTempSubdirectory();
        try
        {
            var records = new FileStationIdnStore(folder.FullName);
            // Each view model stands for one start of Operator.
            async Task<InstrumentsViewModel> Start(string address, bool mock = true, bool refresh = true)
            {
                var settings = new FakeSettingsStore();
                settings.AppSettings.UseMockVisa = mock;
                settings.AppSettings.PlanSlotOverrides = [new() { PlanId = "sample", SlotName = "DMM", Resource = address }];
                var vm = new InstrumentsViewModel(settings, new FakeVisaDiscovery(), new FakeOpenTapSession(),
                    new MockVisaSessionFactory(new VisaSessionGate()), idnStore: records)
                { UiScheduler = action => action() };
                // Opening the page forgets the identity in the background. This waits for it.
                if (refresh) await vm.RefreshSlotsCommand.ExecuteAsync();
                vm.FocusProgram("sample", "DMM");
                return vm;
            }

            var first = await Start("MOCK::DMM");
            await first.QuerySelectedIdnCommand.ExecuteAsync();
            Assert.True(first.SelectedSlot!.HasLastIdn, first.Status);
            Assert.True((await Start("MOCK::DMM")).SelectedSlot!.HasLastIdn);
            // The other mode can resolve the same binding differently.
            _ = await Start("TCPIP0::10.0.0.9::INSTR", mock: false);
            _ = Assert.Single(records.List());

            await using (File.Open(Path.Combine(folder.FullName, FileStationIdnStore.FileName), FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            {
                var held = await Start("MOCK::DMM2", refresh: false);
                for (var wait = 0; wait < 100 && !held.Status.Contains("identities could not be updated", StringComparison.Ordinal); wait++)
                    await Task.Delay(50);
                Assert.Contains("identities could not be updated", held.Status, StringComparison.Ordinal);
            }
            Assert.False((await Start("MOCK::DMM")).SelectedSlot!.HasLastIdn);

            var again = await Start("MOCK::DMM");
            await again.QuerySelectedIdnCommand.ExecuteAsync();
            Assert.True(again.SelectedSlot!.HasLastIdn, again.Status);
            Assert.False((await Start("MOCK::DMM2")).SelectedSlot!.HasLastIdn);
            Assert.False((await Start("MOCK::DMM")).SelectedSlot!.HasLastIdn);
            Assert.Empty(records.List());
        }
        finally { folder.Delete(recursive: true); }
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(true, true)]
    [InlineData(false, false)]
    public async Task A_saved_rebind_forgets_the_identity_but_a_failed_save_keeps_it(bool writable, bool locked)
    {
        var folder = Directory.CreateTempSubdirectory();
        try
        {
            var settings = new FakeSettingsStore();
            settings.AppSettings.UseMockVisa = true;
            settings.AppSettings.PlanSlotOverrides = [new() { PlanId = "sample", SlotName = "DMM", Resource = "MOCK::DMM" }];
            var history = new FileStationIdnStore(folder.FullName);
            var vm = new InstrumentsViewModel(settings, new FakeVisaDiscovery(), new FakeOpenTapSession(),
                new MockVisaSessionFactory(new VisaSessionGate()), idnStore: history);
            vm.FocusProgram("sample", "DMM");
            await vm.QuerySelectedIdnCommand.ExecuteAsync();
            Assert.True(vm.SelectedSlot!.HasLastIdn, vm.Status);
            // A reply recorded on the new binding before it is saved stays valid.
            vm.SelectedSlot.OverrideResource = "MOCK::DMM2";
            await vm.QuerySelectedIdnCommand.ExecuteAsync();
            await vm.SaveCommand.ExecuteAsync();
            Assert.Equal("MOCK::DMM2", Assert.Single(history.List()).Resource);

            settings.IsSettingsWritable = writable;
            vm.SelectedSlot.OverrideResource = "MOCK::DMM";
            await using (locked ? File.Open(Path.Combine(folder.FullName, FileStationIdnStore.FileName), FileMode.Open, FileAccess.ReadWrite, FileShare.None) : Stream.Null)
                await vm.SaveCommand.ExecuteAsync();
            Assert.Equal(locked, vm.Status.Contains("identities could not be updated", StringComparison.Ordinal));
            Assert.Equal(writable, vm.Status.StartsWith("Saved 1 slot override(s).", StringComparison.Ordinal));
            Assert.Equal(writable ? 0 : 1, history.List().Count);
        }
        finally { folder.Delete(recursive: true); }
    }

    [Theory]
    [InlineData("""{"records":[{"planId":null,"slotName":"DMM","useMockVisa":true}]}""")]
    [InlineData("""{"records":[{"planId":"sample","slotName":null,"useMockVisa":true}]}""")]
    [InlineData("""{"records":[{"planId":"sample","slotName":"DMM","resource":null,"useMockVisa":true}]}""")]
    [InlineData("""{"records":[{"planId":"sample","slotName":"DMM","resource":"MOCK::DMM","useMockVisa":true,"idnSummary":"A B"}]}""")]
    public async Task An_incomplete_identity_record_does_not_stop_the_page_from_opening(string damaged)
    {
        var folder = Directory.CreateTempSubdirectory();
        try
        {
            var path = Path.Combine(folder.FullName, FileStationIdnStore.FileName);
            await File.WriteAllTextAsync(path, damaged);
            var settings = new FakeSettingsStore();
            settings.AppSettings.UseMockVisa = true;
            settings.AppSettings.PlanSlotOverrides = [new() { PlanId = "sample", SlotName = "DMM", Resource = "MOCK::DMM" }];
            var history = new FileStationIdnStore(folder.FullName);
            var vm = new InstrumentsViewModel(settings, new FakeVisaDiscovery(), new FakeOpenTapSession(),
                new MockVisaSessionFactory(new VisaSessionGate()), idnStore: history);
            await vm.RefreshSlotsCommand.ExecuteAsync();
            vm.FocusProgram("sample", "DMM");
            Assert.False(vm.SelectedSlot!.HasLastIdn);
            await vm.QuerySelectedIdnCommand.ExecuteAsync();
            Assert.Equal("MOCK::DMM", Assert.Single(history.List()).Resource);
            Assert.Equal(damaged, await File.ReadAllTextAsync(path + ".damaged"));
        }
        finally { folder.Delete(recursive: true); }
    }

    [Fact]
    public async Task Identities_that_a_lock_hid_are_shown_when_the_file_is_free()
    {
        var folder = Directory.CreateTempSubdirectory();
        try
        {
            var path = Path.Combine(folder.FullName, FileStationIdnStore.FileName);
            var settings = new FakeSettingsStore();
            settings.AppSettings.UseMockVisa = true;
            settings.AppSettings.PlanSlotOverrides = [new() { PlanId = "sample", SlotName = "DMM", Resource = "MOCK::DMM" }];
            FileStream? held = null;
            var pauses = 0;
            // The page opens with three pauses. The fourth is in the update that follows.
            var history = new FileStationIdnStore(folder.FullName) { Pause = () => { if (++pauses == 4) held!.Dispose(); } };
            var vm = new InstrumentsViewModel(settings, new FakeVisaDiscovery(), new FakeOpenTapSession(),
                new MockVisaSessionFactory(new VisaSessionGate()), idnStore: history)
            { UiScheduler = action => action() };
            vm.FocusProgram("sample", "DMM");
            await vm.QuerySelectedIdnCommand.ExecuteAsync();
            var shown = vm.SelectedSlot!.LastIdnSummary;
            Assert.NotEmpty(shown);

            pauses = 0;
            held = File.Open(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
            await vm.RefreshSlotsCommand.ExecuteAsync();
            Assert.Equal(4, pauses);
            Assert.Equal(shown, vm.SelectedSlot!.LastIdnSummary);

            // A file that stays held is not read once more, because a query waits for all of this.
            pauses = -100;
            using (held = File.Open(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            {
                await vm.RefreshSlotsCommand.ExecuteAsync();
                Assert.True(File.Exists(path + ".outdated"));
            }
            Assert.Equal(-100 + 3 + 3, pauses);
            Assert.False(vm.SelectedSlot!.HasLastIdn);

            // Repairing the saved entries loads the page the same way.
            settings.AppSettings.PlanSlotOverrides = [.. settings.AppSettings.PlanSlotOverrides,
                new() { PlanId = "other", SlotName = "DMM", Resource = "MOCK::1" }, new() { PlanId = "other", SlotName = "DMM", Resource = "MOCK::2" }];
            await vm.RefreshSlotsCommand.ExecuteAsync();
            vm.FocusProgram("sample", "DMM");
            await vm.QuerySelectedIdnCommand.ExecuteAsync();
            vm.SelectedDuplicate = vm.DuplicateOverrides[0];
            pauses = 0;
            held = File.Open(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
            await vm.ResolveDuplicateCommand.ExecuteAsync();
            Assert.Equal(4, pauses);
            Assert.True(vm.SlotOverrides.Single(slot => slot.PlanId == "sample" && slot.SlotName == "DMM").HasLastIdn, vm.Status);
        }
        finally { folder.Delete(recursive: true); }
    }

    [Fact]
    public async Task A_cleanup_of_an_earlier_refresh_does_not_remove_an_identity_recorded_after_it()
    {
        var folder = Directory.CreateTempSubdirectory();
        try
        {
            var settings = new FakeSettingsStore();
            settings.AppSettings.UseMockVisa = true;
            settings.AppSettings.PlanSlotOverrides = [new() { PlanId = "sample", SlotName = "DMM", Resource = "MOCK::DMM" }];
            var history = new SlowCleanup(new FileStationIdnStore(folder.FullName));
            var vm = new InstrumentsViewModel(settings, new FakeVisaDiscovery(), new FakeOpenTapSession(),
                new MockVisaSessionFactory(new VisaSessionGate()), idnStore: history)
            { UiScheduler = action => action() };
            vm.FocusProgram("sample", "DMM");
            vm.SelectedSlot!.OverrideResource = "MOCK::DMM2";
            var query = vm.QuerySelectedIdnCommand.ExecuteAsync();
            _ = await Task.WhenAny(query, Task.Delay(500));
            history.Free.Set();
            await query;
            await vm.SaveCommand.ExecuteAsync();
            Assert.Equal("MOCK::DMM2", Assert.Single(history.List()).Resource);
            Assert.True(vm.SelectedSlot.HasLastIdn, vm.Status);
        }
        finally { folder.Delete(recursive: true); }
    }

    [Theory]
    [InlineData("nothing")]
    [InlineData("resource")]
    [InlineData("slot")]
    [InlineData("address")]
    [InlineData("refresh")]
    public async Task A_query_that_waits_for_a_cleanup_opens_nothing_when_another_target_is_chosen(string change)
    {
        var folder = Directory.CreateTempSubdirectory();
        try
        {
            var settings = new FakeSettingsStore();
            settings.AppSettings.UseMockVisa = true;
            settings.AppSettings.PlanSlotOverrides = [new() { PlanId = "sample", SlotName = "DMM", Resource = "MOCK::DMM" }];
            var history = new SlowCleanup(new FileStationIdnStore(folder.FullName));
            var sessions = new RefusingVisa();
            var vm = new InstrumentsViewModel(settings, new FakeVisaDiscovery(), new FakeOpenTapSession(), sessions, idnStore: history)
            { UiScheduler = action => action() };
            vm.FocusProgram("sample", "DMM");
            vm.SelectedVisa = new() { Resource = "MOCK::DMM", Description = "First", SupportsMessageQuery = true };
            var query = vm.QuerySelectedIdnCommand.ExecuteAsync();
            var busy = vm.IsBusy;
            if (change == "resource") vm.SelectedVisa = new() { Resource = "MOCK::DMM2", Description = "Second", SupportsMessageQuery = true };
            if (change == "slot") vm.SelectedSlot = null;
            if (change == "address") vm.SelectedSlot!.OverrideResource = "MOCK::DMM2";
            var refresh = change == "refresh" ? vm.RefreshSlotsCommand.ExecuteAsync() : Task.CompletedTask;
            history.Free.Set();
            await query;
            await refresh;
            Assert.Equal(change == "nothing" ? 1 : 0, sessions.Opens);
            Assert.Equal((true, false), (busy, vm.IsBusy));
            Assert.Equal(change != "nothing", vm.Status.StartsWith("The selection changed", StringComparison.Ordinal));
            Assert.Empty(history.List());
        }
        finally { folder.Delete(recursive: true); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_native_query_that_waits_for_a_cleanup_never_moves_to_another_slot(bool moved)
    {
        const string other = "GPIB247::9::INSTR";
        var id = "station-" + Guid.NewGuid().ToString("N");
        var path = WriteMeterPlan(id, "keysight.34461a");
        var folder = Directory.CreateTempSubdirectory();
        try
        {
            var plan = File.ReadAllText(path);
            var end = plan.IndexOf("</Steps>", StringComparison.Ordinal);
            var second = plan[plan.IndexOf("<TestStep ", StringComparison.Ordinal)..end]
                .Replace("<Name>Meter</Name>", "<Name>Spare</Name>", StringComparison.Ordinal).Replace("b19f8595", "b19f8596", StringComparison.Ordinal);
            File.WriteAllText(path, plan.Insert(end, second));
            var store = new FakeSettingsStore();
            store.AppSettings.UseMockVisa = true;
            store.AppSettings.NativeGpibSimulation = new("script", new string('a', 64));
            store.AppSettings.NativeGpibEndpoints = [new(Canonical, DriverId: "keysight.34461a"), new(other, DriverId: "keysight.34461a")];
            store.AppSettings.PlanSlotOverrides = [new() { PlanId = id, SlotName = "Meter", Resource = Canonical },
                new() { PlanId = id, SlotName = "Spare", Resource = other }];
            var worker = new IdentityWorker();
            var history = new SlowCleanup(new FileStationIdnStore(folder.FullName));
            var vm = new InstrumentsViewModel(store, new FakeVisaDiscovery(), worker, new RefusingVisa(), idnStore: history)
            { UiScheduler = action => action() };
            vm.FocusProgram(id, "Meter");
            var query = vm.QuerySelectedIdnCommand.ExecuteAsync();
            if (moved) vm.SelectedSlot = vm.VisibleSlots.Single(slot => slot.SlotName == "Spare");
            history.Free.Set();
            await query;
            Assert.Equal(moved ? 0 : 1, worker.Queries);
            Assert.Equal(moved ? [] : ["Meter"], history.List().Select(record => record.SlotName));
        }
        finally
        {
            File.Delete(path);
            folder.Delete(recursive: true);
        }
    }

    // Hides the records from one reading, as a held file does.
    private sealed class LateRecords(IStationIdnStore store, Action reading) : IStationIdnStore
    {
        private bool? _hide;
        public void HideOnce() => _hide = true;
        public IReadOnlyList<StationIdnRecord> List()
        {
            if (_hide == true)
            {
                _hide = false;
                return [];
            }
            var records = store.List();
            if (_hide == false) reading();
            return records;
        }
        public StationIdnRecord? Find(string planId, string slotName) => store.Find(planId, slotName);
        public void Upsert(StationIdnRecord record) => store.Upsert(record);
        public void Forget(Func<StationIdnRecord, bool> outdated) => store.Forget(outdated);
    }

    private sealed class SlowCleanup(IStationIdnStore store) : IStationIdnStore
    {
        public ManualResetEventSlim Free { get; } = new();
        public IReadOnlyList<StationIdnRecord> List() => store.List();
        public StationIdnRecord? Find(string planId, string slotName) => store.Find(planId, slotName);
        public void Upsert(StationIdnRecord record) => store.Upsert(record);
        public void Forget(Func<StationIdnRecord, bool> outdated)
        {
            Free.Wait();
            store.Forget(outdated);
        }
    }

    [Fact]
    public async Task A_station_clock_that_was_set_back_does_not_restore_an_old_identity()
    {
        var folder = Directory.CreateTempSubdirectory();
        try
        {
            var settings = new FakeSettingsStore();
            settings.AppSettings.UseMockVisa = true;
            settings.AppSettings.PlanSlotOverrides = [new() { PlanId = "sample", SlotName = "DMM", Resource = "MOCK::DMM" }];
            var history = new FileStationIdnStore(folder.FullName);
            history.Upsert(new()
            {
                PlanId = "sample",
                SlotName = "DMM",
                Resource = "MOCK::DMM",
                UseMockVisa = true,
                IdnRaw = "A,B,C,D",
                IdnSummary = "A B",
                QueriedAt = DateTimeOffset.UtcNow.AddHours(1),
            });
            var vm = new InstrumentsViewModel(settings, new FakeVisaDiscovery(), new FakeOpenTapSession(),
                new MockVisaSessionFactory(new VisaSessionGate()), idnStore: history);
            vm.FocusProgram("sample", "DMM");
            Assert.True(vm.SelectedSlot!.HasLastIdn, vm.Status);
            foreach (var address in new[] { "MOCK::DMM2", "MOCK::DMM" })
            {
                vm.SelectedSlot!.OverrideResource = address;
                await vm.SaveCommand.ExecuteAsync();
                Assert.Empty(history.List());
            }
            await vm.RefreshSlotsCommand.ExecuteAsync();
            vm.FocusProgram("sample", "DMM");
            Assert.False(vm.SelectedSlot!.HasLastIdn);
        }
        finally { folder.Delete(recursive: true); }
    }

    [Fact]
    public async Task Another_slots_discovered_address_is_not_reported_as_shared()
    {
        const string other = "GPIB247::9::INSTR";
        var id = "station-" + Guid.NewGuid().ToString("N");
        var path = WriteMeterPlan(id, "keysight.34461a");
        try
        {
            var plan = File.ReadAllText(path);
            var start = plan.IndexOf("<TestStep ", StringComparison.Ordinal);
            var end = plan.IndexOf("</Steps>", StringComparison.Ordinal);
            var second = plan[start..end].Replace("<Name>Meter</Name>", "<Name>Spare</Name>", StringComparison.Ordinal)
                .Replace("b19f8595", "b19f8596", StringComparison.Ordinal);
            File.WriteAllText(path, plan.Insert(end, second));
            var store = new FakeSettingsStore();
            store.AppSettings.UseMockVisa = true;
            store.AppSettings.NativeGpibSimulation = new("script", new string('a', 64));
            store.AppSettings.NativeGpibEndpoints = [new(Canonical, DriverId: "keysight.34461a"), new(other, DriverId: "keysight.34461a")];
            store.AppSettings.PlanSlotOverrides = [new() { PlanId = id, SlotName = "Meter", Resource = Canonical },
                new() { PlanId = id, SlotName = "Spare", Resource = other }];
            var worker = new IdentityWorker();
            var vm = new InstrumentsViewModel(store, new FakeVisaDiscovery(), worker, new RefusingVisa());
            vm.FocusProgram(id, "Spare");
            Assert.Equal(other, vm.SelectedSlot!.EffectiveResource);
            vm.SelectedOpenTap = new() { Address = Canonical, Source = "fixture", Kind = "GPIB", SupportsMessageQuery = true };
            await vm.QuerySelectedIdnCommand.ExecuteAsync();
            Assert.Equal(0, worker.Queries);
            Assert.DoesNotContain("shares", vm.Status, StringComparison.Ordinal);
            Assert.Contains("Select one registered program slot", vm.Status, StringComparison.Ordinal);
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public async Task A_mode_change_during_discovery_lists_only_the_new_modes_resources()
    {
        var discovery = new GatedDiscovery();
        var mode = new ModeSource();
        var vm = new InstrumentsViewModel(new FakeSettingsStore(), discovery, new FakeOpenTapSession(), new RefusingVisa(), visaModeController: mode)
        { UiScheduler = action => action() };
        var first = vm.RefreshVisaDiscoverCommand.ExecuteAsync();
        Assert.True(vm.IsBusy);
        // A second click changes nothing, and the mode change waits for the first search.
        await vm.RefreshVisaDiscoverCommand.ExecuteAsync();
        mode.Raise();
        Assert.True(vm.IsBusy);
        _ = Assert.Single(discovery.Searches);
        discovery.Searches[0].SetResult([VisaResourceInfo.FromResource("MOCK::OLD")]);
        await first;
        Assert.True(SpinWait.SpinUntil(() => discovery.Searches.Count == 2, TimeSpan.FromSeconds(5)));
        discovery.Searches[1].SetResult([VisaResourceInfo.FromResource("MOCK::NEW")]);
        Assert.True(SpinWait.SpinUntil(() => !vm.IsBusy, TimeSpan.FromSeconds(5)));
        Assert.Equal("MOCK::NEW", Assert.Single(vm.DiscoveredVisa).Resource);
        Assert.Equal(2, discovery.Searches.Count);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_mode_change_during_openTAP_discovery_drops_the_old_result(bool failed)
    {
        using var release = new ManualResetEventSlim();
        using var entered = new ManualResetEventSlim();
        var catalog = new GatedCatalog(() =>
        {
            entered.Set();
            Assert.True(release.Wait(TimeSpan.FromSeconds(10)));
            return failed ? throw new InvalidOperationException("old mode") : [new() { Address = "MOCK::OLD", Source = "fixture", Kind = "VisaAddress" }];
        });
        var mode = new ModeSource();
        var vm = new InstrumentsViewModel(new FakeSettingsStore(), new FakeVisaDiscovery(), catalog, new RefusingVisa(), visaModeController: mode)
        { UiScheduler = action => action() };
        var listing = vm.RefreshOpenTapDiscoverCommand.ExecuteAsync();
        Assert.True(entered.Wait(TimeSpan.FromSeconds(10)));
        mode.Raise();
        release.Set();
        await listing;
        Assert.True(SpinWait.SpinUntil(() => !vm.IsBusy && vm.HasDiscoveredVisa, TimeSpan.FromSeconds(5)));
        Assert.Empty(vm.DiscoveredOpenTap);
        Assert.False(vm.HasDiscoveredOpenTap);
        Assert.DoesNotContain("OpenTAP", vm.Status, StringComparison.Ordinal);
        vm.SelectedVisa = vm.DiscoveredVisa[0];
        mode.Raise();
        Assert.Null(vm.SelectedVisa);
    }

    private sealed class GatedCatalog(Func<IReadOnlyList<OpenTapDiscoveredAddress>> list) : IOpenTapHostCatalog
    {
        public IReadOnlyList<OpenTapPluginDirectoryInfo> ListPluginDirectories() => [];
        public IReadOnlyList<OpenTapPackageInfo> ListInstalledPackages() => [];
        public IReadOnlyList<OpenTapDiscoveredAddress> ListDiscoveredDeviceAddresses() => list();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_route_saved_while_a_hidden_identity_is_read_leaves_the_slot_without_one(bool rerouted)
    {
        var id = "station-" + Guid.NewGuid().ToString("N");
        var path = WriteMeterPlan(id, "keysight.34461a");
        var folder = Directory.CreateTempSubdirectory();
        try
        {
            var store = new FakeSettingsStore();
            store.AppSettings.UseMockVisa = false;
            store.AppSettings.NativeGpibEndpoints = [new(Canonical, DriverId: "keysight.34461a")];
            store.AppSettings.PlanSlotOverrides = [new() { PlanId = id, SlotName = "Meter", Resource = Canonical }];
            var program = ProgramCatalog.FromFile(path);
            var records = new FileStationIdnStore(folder.FullName);
            records.Upsert(new()
            {
                PlanId = id,
                SlotName = "Meter",
                Resource = Canonical,
                UseMockVisa = false,
                IdnRaw = "Keysight,34461A,1,1",
                IdnSummary = "Keysight 34461A",
                NativeRoute = store.AppSettings.NativeGpibEndpoints[0],
                NativePlanSha256 = program.PlanSha256,
                NativeSidecarSha256 = program.SidecarSha256,
            });
            var late = new LateRecords(records, () =>
            {
                if (rerouted) store.AppSettings.NativeGpibEndpoints = [store.AppSettings.NativeGpibEndpoints[0] with { IoTimeoutMilliseconds = 7000 }];
            });
            var vm = new InstrumentsViewModel(store, new FakeVisaDiscovery(), new IdentityWorker(), new RefusingVisa(), idnStore: late)
            { UiScheduler = action => action() };
            late.HideOnce();
            await vm.RefreshSlotsCommand.ExecuteAsync();
            Assert.Equal(!rerouted, vm.SlotOverrides.Single(slot => slot.PlanId == id).HasLastIdn);
        }
        finally
        {
            File.Delete(path);
            folder.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task A_route_change_saved_in_Settings_clears_the_identity_shown_for_its_slot()
    {
        var id = "station-" + Guid.NewGuid().ToString("N");
        var path = WriteMeterPlan(id, "keysight.34461a");
        var folder = Directory.CreateTempSubdirectory();
        try
        {
            var store = new FakeSettingsStore();
            store.AppSettings.UseMockVisa = false;
            store.AppSettings.NativeGpibEndpoints = [new(Canonical, DriverId: "keysight.34461a")];
            store.AppSettings.PlanSlotOverrides = [new() { PlanId = id, SlotName = "Meter", Resource = Canonical }];
            var records = new FileStationIdnStore(folder.FullName);
            var program = ProgramCatalog.FromFile(path);
            records.Upsert(new()
            {
                PlanId = id,
                SlotName = "Meter",
                Resource = Canonical,
                UseMockVisa = false,
                IdnRaw = "Keysight,34461A,1,1",
                IdnSummary = "Keysight 34461A",
                NativeRoute = store.AppSettings.NativeGpibEndpoints[0],
                NativePlanSha256 = program.PlanSha256,
                NativeSidecarSha256 = program.SidecarSha256,
            });
            var vm = new InstrumentsViewModel(store, new FakeVisaDiscovery(), new IdentityWorker(), new RefusingVisa(), idnStore: records)
            { UiScheduler = action => action() };
            var settings = new SettingsViewModel(store, new FakeOpenTapSession(), identities: records) { UiScheduler = action => action() };
            vm.FocusProgram(id, "Meter");
            var meter = vm.SelectedSlot!;
            Assert.True(meter.HasLastIdn, vm.Status);
            // Another setting says nothing about the instrument.
            await settings.SaveCommand.ExecuteAsync();
            Assert.True(meter.HasLastIdn);
            var row = Assert.Single(settings.NativeGpibEndpoints);
            foreach (var timeout in new[] { "7000", "" })
            {
                row.IoTimeoutMilliseconds = timeout;
                await settings.SaveCommand.ExecuteAsync();
                Assert.Same(meter, vm.SelectedSlot);
                Assert.False(meter.HasLastIdn, settings.Status);
                Assert.Empty(records.List());
            }
            Assert.Equal(Canonical, meter.OverrideResource);
        }
        finally { File.Delete(path); folder.Delete(recursive: true); }
    }

    private sealed class GatedDiscovery : IVisaResourceDiscovery
    {
        public List<TaskCompletionSource<IReadOnlyList<VisaResourceInfo>>> Searches { get; } = [];
        public Task<IReadOnlyList<VisaResourceInfo>> FindAsync(CancellationToken cancellationToken = default)
        {
            Searches.Add(new(TaskCreationOptions.RunContinuationsAsynchronously));
            return Searches[^1].Task;
        }
    }

    private sealed class ModeSource : IVisaModeController
    {
        public bool EffectiveUseMockVisa => true;
        public event EventHandler? ModeApplied;
        public void Raise() => ModeApplied?.Invoke(this, EventArgs.Empty);
        public bool TryApply(bool wantMock, out string statusMessage) => throw new NotSupportedException();
    }

    [Fact]
    public void Identity_action_notifies_after_switching_discovery_sources()
    {
        var store = new FakeSettingsStore();
        store.AppSettings.UseMockVisa = true;
        store.AppSettings.NativeGpibSimulation = new("script", new string('a', 64));
        store.AppSettings.NativeGpibEndpoints = [new(Canonical, DriverId: "keysight.34461a")];
        var vm = new InstrumentsViewModel(store, new FakeVisaDiscovery(), new IdentityWorker(), new RefusingVisa());
        string? label = null;
        vm.PropertyChanged += (_, args) =>
        {
            if (args.PropertyName == nameof(vm.IdentityAction)) label = vm.IdentityAction;
        };

        vm.SelectedVisa = new() { Resource = "MOCK::DMM", Description = "Bench meter" };
        Assert.Equal("Query *IDN?", label);
        vm.SelectedOpenTap = new() { Address = Canonical, Source = "fixture", Kind = "GPIB" };
        Assert.Null(vm.SelectedVisa);
        Assert.Equal("Query identity", label);
        vm.SelectedVisa = new() { Resource = "MOCK::DMM", Description = "Bench meter" };
        Assert.Null(vm.SelectedOpenTap);
        Assert.Equal("Query *IDN?", label);
        // An alias found by discovery leads to the same native route.
        vm.SelectedVisa = new() { Resource = Alias, Description = "Bench meter" };
        Assert.Equal("Query identity", label);
    }

    private sealed class IdentityWorker : IOpenTapHostCatalog, IOpenTapStationIdentity
    {
        public int Queries { get; private set; }
        public DutIdentity? Dut { get; private set; }
        public Action? Stopping { get; set; }
        public Task? Gate { get; set; }
        public AppSettings? Settings { get; init; }
        public void StopStationIdentity() => Stopping?.Invoke();
        public Func<StationIdentityTarget, StationIdentityTarget> BeforeReply { get; set; } = request => request;
        public Task QueryStationIdentityAsync(StationIdentityTarget target, DutIdentity dut,
            Func<StationIdentityReply, CancellationToken, Task> publish, CancellationToken cancellationToken)
        {
            Dut = dut;
            Queries++;
            return Gate is null ? Reply() : Gate.ContinueWith(_ => Reply(), TaskScheduler.Default).Unwrap();
            Task Reply()
            {
                var reply = new StationIdentityReply(BeforeReply(target), "Keysight,34461A,TEST,1.0");
                // The real client checks the program and its files here, as the interface promises.
                if (Settings is not null) target.RequireCurrent(Settings);
                return publish(reply, cancellationToken);
            }
        }

        public IReadOnlyList<OpenTapPluginDirectoryInfo> ListPluginDirectories() => [];
        public IReadOnlyList<OpenTapPackageInfo> ListInstalledPackages() => [];
        public IReadOnlyList<OpenTapDiscoveredAddress> ListDiscoveredDeviceAddresses() => [];
    }

    private sealed class ChangeModeOnOpen(FakeSettingsStore store) : IVisaSessionFactory
    {
        public Task<IVisaSession> OpenAsync(string resourceName, CancellationToken cancellationToken = default)
        {
            store.AppSettings.UseMockVisa = false;
            return Task.FromResult<IVisaSession>(new MockVisaSession(resourceName));
        }
    }

    private sealed class RefusingVisa : IVisaSessionFactory
    {
        public int Opens;
        public Task<IVisaSession> OpenAsync(string resourceName, CancellationToken cancellationToken = default)
        {
            Opens++;
            throw new InvalidOperationException("Unexpected managed open.");
        }
    }
}
