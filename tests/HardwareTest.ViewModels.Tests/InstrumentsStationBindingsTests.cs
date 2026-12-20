using HardwareTest.Core.Hardware;
using HardwareTest.Core.Settings;
using HardwareTest.Features.Instruments;
using HardwareTest.OpenTap.Host;
using HardwareTest.ViewModels.Tests.Fakes;
using Xunit;

namespace HardwareTest.ViewModels.Tests;

[Collection("OpenTAP catalog fixtures")]
public sealed class InstrumentsStationBindingsTests
{
    private const string Canonical = "GPIB234::7::INSTR";
    private const string Alias = "bench-meter-234";

    // The first session seals aliases for this test process. Register the
    // fixture before any other test can create a Worker or open a session.
    [System.Runtime.CompilerServices.ModuleInitializer]
    internal static void RegisterFixtureAlias() => HostBusOwnership.RegisterAlias(Alias, Canonical);

    [Fact]
    public async Task Approved_alias_supplies_a_portable_model_but_does_not_enable_generic_native_queries()
    {
        var id = "station-" + Guid.NewGuid().ToString("N");
        var path = Path.Combine(AppContext.BaseDirectory, "Programs", id + ".TapPlan");
        _ = Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        // Load actual device XML in Operator without a preloaded worker or instrument library.
        File.WriteAllText(path, """
            <TestPlan type="OpenTap.TestPlan">
              <Steps>
                <TestStep type="emb:HardwareTest.OpenTap.Plugins.Instruments.DeviceOperationStep" Id="b19f8595-70ab-4af8-8c20-05c6c912d10a">
                  <Instrument type="HardwareTest.OpenTap.Plugins.Instruments.RegisteredInstrument">
                    <Name>Meter</Name>
                    <VisaAddress></VisaAddress>
                    <DriverId></DriverId>
                  </Instrument>
                  <Operation>QueryIdentity</Operation>
                  <PublicationPolicy>LegacyCompatibleV1</PublicationPolicy>
                  <Name>Read meter identity</Name>
                </TestStep>
              </Steps>
            </TestPlan>
            """);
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
        vm.SlotOverrides[0].OverrideResource = "MOCK::edited";
        await vm.SaveCommand.ExecuteAsync();
        Assert.Equal(3, store.AppSettings.PlanSlotOverrides.Count);
        Assert.Contains(store.AppSettings.PlanSlotOverrides, item => item.Resource == "MOCK::one");
        Assert.Contains(store.AppSettings.PlanSlotOverrides, item => item.Resource == "MOCK::two");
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
