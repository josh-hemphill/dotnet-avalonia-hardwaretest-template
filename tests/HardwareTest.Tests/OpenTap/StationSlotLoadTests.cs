using HardwareTest.Core.Settings;
using HardwareTest.Examples.AdvancedProcedure;
using HardwareTest.OpenTap.Host;
using HardwareTest.OpenTap.Host.Worker;
using HardwareTest.Tests.Fixtures;
using Xunit;

namespace HardwareTest.Tests.OpenTap;

[Collection("OpenTapSerial")]
public sealed class StationSlotLoadTests
{
    [Fact]
    public async Task Worker_uses_fresh_per_plan_overrides_only_at_explicit_load()
    {
        using var temp = new TempDataDirectory();
        var path = Path.Combine(temp.Path, "other.TapPlan");
        File.Copy(Path.Combine(AppContext.BaseDirectory, "Programs", SampleProgramFactory.EmbeddedName), path);
        var settings = new AppSettings
        {
            DataDirectory = temp.Path,
            PlanSlotOverrides =
            [
                new() { PlanId = "Sample", SlotName = "DMM", Resource = "MOCK::saved" },
                new() { PlanId = "OTHER", SlotName = "dmm", Resource = "MOCK::other" },
            ],
        };
        using var client = new OpenTapWorkerClient(settings);
        await client.LoadSampleProgramAsync();
        string Address()
        {
            return Assert.Single(client.InstrumentSlots).ResourceName;
        }
        Assert.Equal("MOCK::saved", Address());
        Assert.Equal("MOCK::saved", Assert.Single(client.InstrumentSlots).ProjectedOverride);
        Assert.True(client.TryBindSlotResource("DMM", "MOCK::temporary"));
        Assert.Equal("MOCK::temporary", Assert.Single(client.InstrumentSlots).ProjectedOverride);
        settings.PlanSlotOverrides[0].Resource = "MOCK::changed";
        var step = OpenTapStepTree.FindNode(client.StepTree, SampleProgramFactory.AcquireStepId.ToString())!;
        Assert.True(client.TrySetAcquireSettings(step.Path, 11, null));
        Assert.Equal("MOCK::temporary", Address());
        settings.PlanSlotOverrides.Add(new() { PlanId = "Other", SlotName = "DMM", Resource = "MOCK::duplicate" });
        var rejected = await Record.ExceptionAsync(() => client.LoadPlanAsync(path));
        Assert.Contains("Repeated station slot", rejected?.Message ?? "", StringComparison.Ordinal);
        Assert.Equal("MOCK::temporary", Address());
        Assert.True(client.TrySetAcquireSettings(step.Path, 12, null));
        settings.PlanSlotOverrides.RemoveAt(2);
        await client.LoadPlanAsync(path);
        Assert.Equal("MOCK::other", Address());
        await client.LoadSampleProgramAsync();
        Assert.Equal("MOCK::changed", Address());
        Assert.Equal("MOCK::changed", Assert.Single(client.InstrumentSlots).ProjectedOverride);
        settings.PlanSlotOverrides.Clear();
        await client.LoadSampleProgramAsync();
        Assert.Equal("MOCK::INSTR0", Address());
        Assert.Null(Assert.Single(client.InstrumentSlots).ProjectedOverride);
    }

    [Fact]
    public async Task Serial_only_plan_excludes_disabled_ports_and_rechecks_a_stale_override_without_opening()
    {
        using var temp = new TempDataDirectory();
        var path = Path.Combine(temp.Path, "ports.TapPlan");
        var port = new SerialDutPort { Name = "Serial fixture", StationSerialSlot = "control", Address = "COM147" };
        var plan = new global::OpenTap.TestPlan();
        plan.ChildTestSteps.Add(new MappedSerialProbeStep { Port = port });
        plan.ChildTestSteps.Add(new MappedSerialProbeStep
        {
            Enabled = false,
            Name = "Disabled probe",
            Port = new SerialDutPort { Name = "Unmapped", StationSerialSlot = "unused" },
        });
        plan.Save(path);
        var settings = new AppSettings
        {
            DataDirectory = temp.Path,
            SerialEndpoints = [new("CONTROL", "COM148")],
            PlanSlotOverrides = [new() { PlanId = "ports", SlotName = port.Name, Resource = "COM149" }],
        };
        var run = new OpenTapSession(settings);
        await run.LoadPlanAsync(path);
        var inventory = new StationSlotInventory(settings, useMockVisa: true);
        var entry = Assert.Single(inventory.Describe(plan, "ports", settings.PlanSlotOverrides));
        Assert.Equal("COM147", entry.PlanDefaultResource);
        Assert.Equal("COM148", entry.Effective.ResourceName);
        Assert.Equal("COM149", entry.OverrideResource);
        Assert.Contains("conflicts", entry.Effective.ConfigurationIssue, StringComparison.Ordinal);
        Assert.Equal(entry.Effective.ConfigurationIssue, Assert.Single(run.InstrumentSlots).ConfigurationIssue);
        var cleared = entry.Preview("");
        Assert.Equal("COM148", cleared.ResourceName);
        Assert.Empty(cleared.ConfigurationIssue);
        Assert.False(cleared.SupportsIdentityQuery);
        await run.ApplyStationAndDutAsync(new StationProfile(new Dictionary<string, string>()), new("test"));
        Assert.Empty(Assert.Single(run.InstrumentSlots).ConfigurationIssue);
        Assert.Equal("COM147", port.Address);
        Assert.False(port.IsConnected);
        Assert.False(Directory.Exists(Path.Combine(temp.Path, "serial-claims")));
    }
}
