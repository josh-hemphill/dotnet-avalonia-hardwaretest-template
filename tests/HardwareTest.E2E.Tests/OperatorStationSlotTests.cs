using System.Text.Json;
using Avalonia.Headless.XUnit;
using HardwareTest.Core.Hardware;
using HardwareTest.Core.Settings;
using HardwareTest.Features.Instruments;
using HardwareTest.OpenTap.Host;
using HardwareTest.OpenTap.Host.Worker;
using HardwareTest.OpenTap.Plugins.Basic;
using HardwareTest.OpenTap.Plugins.Instruments;
using HardwareTest.OpenTap.Plugins.Mixins;
using OpenTap;
using Xunit;

namespace HardwareTest.E2E.Tests;

[Collection("E2E")]
public sealed class OperatorStationSlotTests
{
    private const string Driver = "keysight.34401a";
    private const string Commissioned = "GPIB235::1::INSTR";
    private const string Incomplete = "GPIB235::2::INSTR";
    private const string Conflict = "GPIB235::3::INSTR";

    [AvaloniaFact]
    public async Task Portable_plan_uses_the_same_station_bindings_for_validation_run_and_edits_without_opening()
    {
        var root = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        var id = "portable-" + Guid.NewGuid().ToString("N");
        var path = Path.Combine(AppContext.BaseDirectory, "Programs", id + ".TapPlan");
        _ = Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        _ = Directory.CreateDirectory(root);
        var store = new SettingsStore(root);
        await store.LoadAsync();
        var settings = store.AppSettings;
        settings.UseMockVisa = false;
        settings.NativeGpibEndpoints =
        [
            new(Commissioned, DriverId: Driver, Commissioning: "GpibScpiConfirmed"),
            new(Incomplete),
            new(Conflict, DriverId: "keysight.34461a"),
        ];
        settings.PlanSlotOverrides =
        [
            new() { PlanId = "other", SlotName = "Meter A", Resource = Conflict },
            new() { PlanId = id.ToUpperInvariant(), SlotName = "METER A", Resource = Commissioned },
        ];
        var factory = new RefusingVisa();
        var previous = RegisteredDevices.Connector;
        try
        {
            RegisteredDevices.Connector = _ => { factory.Opens++; throw new InvalidOperationException("Connector opened during inspection."); };
            var plan = new TestPlan();
            foreach (var name in new[] { "Meter A", "Meter B" })
            {
                var step = new DeviceOperationStep
                {
                    Instrument = new RegisteredInstrument { Name = name, DriverId = Driver, VisaAddress = name == "Meter A" ? Incomplete : Commissioned },
                    Name = name,
                    Operation = "DmmMeasureVoltageDc",
                };
                _ = OpenTapMixinAttach.AttachPresentation(step, name, PresentationDisplayRoles.Scalar, "");
                plan.ChildTestSteps.Add(step);
            }
            plan.ChildTestSteps.Add(new SafeShutdownStep());
            plan.Save(path);
            var original = File.ReadAllBytes(path);
            var options = new PlanContractOptions { Settings = settings, ValidateNativeInventory = true };
            var report = PlanContractValidator.ValidateFile(path, options);
            Assert.False(report.HasErrors, string.Join(" / ", report.Findings.Select(f => f.Message)));

            var run = new OpenTapSession(settings, null, factory, null, false, null,
                (_, _, _) => { factory.Opens++; throw new InvalidOperationException("Unexpected native open."); });
            await run.LoadPlanAsync(path);
            var vm = new InstrumentsViewModel(store, new MockVisaResourceDiscovery(),
                new OpenTapHostCatalog(settings, Serilog.Log.Logger), factory);
            vm.FocusProgram(id, "Meter A");
            var first = Assert.IsType<SlotOverrideItemViewModel>(vm.SelectedSlot);
            var second = Assert.Single(vm.VisibleSlots, slot => slot.SlotName == "Meter B");
            Assert.Equal(Incomplete, first.PlanDefaultResource);
            Assert.Equal(Commissioned, first.OverrideResource);
            Assert.Equal(Commissioned, first.EffectiveResource);
            Assert.Empty(second.OverrideResource);
            Assert.Equal(StationSlotReadinessKind.Ready, first.Readiness.Kind);
            Assert.False(first.SupportsIdentityQuery);
            void AssertParity()
            {
                Assert.Equal(2, run.InstrumentSlots.Count);
                foreach (var slot in run.InstrumentSlots)
                {
                    var row = Assert.Single(vm.VisibleSlots, item => item.SlotName == slot.Name);
                    Assert.Equal(row.EffectiveResource, slot.ResourceName);
                    Assert.Equal(row.ConfigurationIssue, slot.ConfigurationIssue);
                    Assert.Equal(row.ConfigurationWarning, slot.ConfigurationWarning);
                    Assert.Equal(row.SupportsIdentityQuery, slot.SupportsIdentityQuery);
                }
            }
            AssertParity();
            async Task Apply(string? resource)
            {
                var map = new Dictionary<string, string>();
                if (resource is not null) map.Add("Meter A", resource);
                await run.ApplyStationAndDutAsync(new StationProfile(map), new DutIdentity("test", null, null, "demo"));
                AssertParity();
            }
            await Apply(Commissioned);
            await vm.QuerySelectedIdnCommand.ExecuteAsync();
            Assert.Contains("manually", vm.Status, StringComparison.Ordinal);
            first.LastIdnSummary = "previous asset";
            first.OverrideResource = Conflict;
            Assert.False(first.HasLastIdn);
            Assert.Contains("disagree", first.ConfigurationIssue, StringComparison.Ordinal);
            Assert.NotEqual(true, first.SupportsIdentityQuery);
            await Apply(Conflict);
            await vm.ClearOverrideCommand.ExecuteAsync();
            Assert.Equal(Incomplete, first.EffectiveResource);
            Assert.Equal(StationSlotReadinessKind.PendingStationConfiguration, first.Readiness.Kind);
            Assert.Null(first.SupportsIdentityQuery);
            await Apply(null);
            first.OverrideResource = Commissioned;
            Assert.False(first.SupportsIdentityQuery);
            Assert.False(first.HasLastIdn);
            Assert.Equal(StationSlotReadinessKind.Ready, second.Readiness.Kind);
            Assert.Equal(original, File.ReadAllBytes(path));
            Assert.Equal(0, factory.Opens);
        }
        finally
        {
            RegisteredDevices.Connector = previous;
            File.Delete(path);
            Directory.Delete(root, recursive: true);
        }
    }

    [AvaloniaTheory]
    [InlineData(null, 5000, true, false)]
    [InlineData(30_000, 30_000, true, false)]
    [InlineData(null, 30_000, false, false)]
    [InlineData(30_000, 5000, false, false)]
    [InlineData(30_000, 5000, false, true)]
    public Task Shared_meter_timeout_agrees_across_saved_preview_validation_and_apply(
        int? station, int explicitValue, bool compatible, bool disableSecond)
        => CheckSharedMeters(station, explicitValue, compatible, disableSecond);

    [AvaloniaTheory]
    [InlineData("model", false)]
    [InlineData("model", true)]
    [InlineData("channels", false)]
    [InlineData("channels", true)]
    [InlineData("policy", false)]
    [InlineData("policy", true)]
    [InlineData("matching", false)]
    [InlineData("matching", true)]
    public Task Shared_meter_declarations_agree_across_saved_preview_validation_and_apply(string declarations, bool reverse)
        => CheckSharedMeters(null, null, declarations == "matching", false, declarations, reverse);

    private static async Task CheckSharedMeters(int? station, int? explicitValue, bool compatible, bool disableSecond,
        string? declarations = null, bool reverse = false)
    {
        var root = Directory.CreateTempSubdirectory();
        var id = "shared-" + Guid.NewGuid().ToString("N");
        var path = Path.Combine(AppContext.BaseDirectory, "Programs", id + ".TapPlan");
        _ = Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        try
        {
            var store = new SettingsStore(root.FullName);
            await store.LoadAsync();
            var settings = store.AppSettings;
            settings.UseMockVisa = false;
            settings.NativeGpibEndpoints = [new(Commissioned, IoTimeoutMilliseconds: station), new(Incomplete)];
            var plan = new TestPlan();
            string[] names = reverse ? ["Meter B", "Meter A"] : ["Meter A", "Meter B"];
            foreach (var name in names)
            {
                settings.PlanSlotOverrides.Add(new() { PlanId = id, SlotName = name, Resource = Commissioned });
                var meter = new RegisteredInstrument
                {
                    Name = name,
                    DriverId = "keysight.34461a",
                    VisaAddress = Incomplete,
                    IoTimeoutMilliseconds = name == "Meter A" ? null : explicitValue,
                };
                if (declarations == "channels") meter.Channels = name == "Meter A" ? "1" : "2";
                if (name == "Meter B" && declarations == "model")
                {
                    meter.DriverId = Driver;
                    meter.Commissioning = "GpibScpiConfirmed";
                }
                if (name == "Meter B" && declarations == "policy") meter.ExecutionPolicy = DeviceExecutionPolicy.OwnedWorkflows;
                plan.ChildTestSteps.Add(new DeviceOperationStep
                {
                    Name = name,
                    Instrument = meter,
                    Operation = "QueryIdentity",
                    Enabled = name == "Meter A" || !disableSecond,
                });
            }
            plan.ChildTestSteps.Add(new SafeShutdownStep());
            plan.Save(path);
            var report = PlanContractValidator.ValidateFile(path, new() { Settings = settings, ValidateNativeInventory = true });
            if (compatible || disableSecond)
            {
                Assert.False(report.HasErrors, string.Join(" / ", report.Findings.Select(f => f.Message)));
            }
            else
            {
                Assert.Contains(report.Findings, item => item.Code == "DEVICE_STATION_BINDING"
                    && (station is not null || item.Message.Contains("incompatible per-slot device declarations", StringComparison.Ordinal)));
            }

            var factory = new RefusingVisa();
            var run = new OpenTapSession(settings, null, factory, null, false, null,
                (_, _, _) => { factory.Opens++; throw new InvalidOperationException("Unexpected native open."); });
            await run.LoadPlanAsync(path);
            var vm = new InstrumentsViewModel(store, new MockVisaResourceDiscovery(),
                new OpenTapHostCatalog(settings, Serilog.Log.Logger), factory);
            vm.FocusProgram(id, "Meter A");
            void Check(bool shared)
            {
                Assert.Equal(2, run.InstrumentSlots.Count);
                foreach (var slot in run.InstrumentSlots)
                {
                    var row = Assert.Single(vm.VisibleSlots, item => item.SlotName == slot.Name);
                    Assert.Equal(shared || slot.Name == "Meter B" ? Commissioned : Incomplete, slot.ResourceName);
                    Assert.Equal(slot.ResourceName, row.EffectiveResource);
                    Assert.Equal(slot.ConfigurationIssue, row.ConfigurationIssue);
                    Assert.Equal(slot.ConfigurationWarning, row.ConfigurationWarning);
                    if (!shared || compatible)
                    {
                        Assert.Equal(StationSlotReadinessKind.Ready, row.Readiness.Kind);
                    }
                    else if (station is null)
                    {
                        Assert.Empty(row.ConfigurationIssue);
                        Assert.Equal(StationSlotReadinessKind.PendingStationConfiguration, row.Readiness.Kind);
                        Assert.Contains(declarations is null ? "I/O timeout" : "incompatible device declarations",
                            row.ConfigurationWarning, StringComparison.Ordinal);
                    }
                    else if (slot.Name == "Meter B")
                    {
                        Assert.Contains("I/O timeout", row.ConfigurationIssue, StringComparison.Ordinal);
                    }
                }
                Assert.Equal(0, factory.Opens);
            }
            Check(shared: true);
            if (station is not null && !compatible)
            {
                var json = WorkerJsonContext.Default.WorkerSnapshot;
                var wire = JsonSerializer.Serialize(WorkerSnapshot.Capture(run), json);
                foreach (var member in new[] { "SharingKey", "SharedDeviceWarning", "RegisteredIoTimeoutMilliseconds", "SharedTimeoutConflict" })
                    Assert.DoesNotContain(member, wire, StringComparison.OrdinalIgnoreCase);
                var snapshot = JsonSerializer.Deserialize(wire, json)!;
                var second = Assert.Single(snapshot.StepTree, step => step.Name == "Meter B");
                Assert.Equal(!disableSecond, second.Enabled);
                var issue = Assert.Single(snapshot.InstrumentSlots, slot => slot.Name == "Meter B");
                Assert.Contains("I/O timeout", issue.ConfigurationIssue, StringComparison.Ordinal);
                Assert.Equal(second.Id, Assert.Single(issue.StationIssueStepIds!));
                _ = Assert.Single(snapshot.StepTree, step => step.IsSafeShutdown);
            }
            var saved = new StationProfile(StationDeviceContext.SavedSlotAddresses(id, settings.PlanSlotOverrides));
            await run.ApplyStationAndDutAsync(saved, new("test"));
            Check(shared: true);
            if (station is null)
            {
                await vm.ClearOverrideCommand.ExecuteAsync();
                await run.ApplyStationAndDutAsync(new StationProfile(new Dictionary<string, string> { ["Meter B"] = Commissioned }), new("test"));
                Check(shared: false);
                vm.SelectedSlot!.OverrideResource = Commissioned;
                await run.ApplyStationAndDutAsync(saved, new("test"));
                Check(shared: true);
            }
        }
        finally
        {
            File.Delete(path);
            root.Delete(recursive: true);
        }
    }

    private sealed class RefusingVisa : IVisaSessionFactory, IVisaBroker
    {
        public int Opens;
        public Task<IVisaSession> OpenAsync(string resourceName, CancellationToken cancellationToken = default)
        {
            Opens++;
            throw new InvalidOperationException("Unexpected managed open.");
        }
    }
}
