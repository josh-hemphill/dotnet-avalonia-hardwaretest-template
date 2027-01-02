using HardwareTest.Core.Settings;
using HardwareTest.Features.Settings;
using HardwareTest.ViewModels.Tests.Fakes;
using Xunit;

namespace HardwareTest.ViewModels.Tests;

public sealed class PlotInheritanceTests
{
    private const string Legacy = """
        {"schemaVersion":1,"embedPlotsInReport":true,"reportTypedPlotCap":4,
         "reportLogFrequency":false,"prioritizeAcceptanceReportPlots":false}
        """;

    [Fact]
    public async Task Existing_station_can_release_overrides_individually_and_restore_an_explicit_default()
    {
        var root = Directory.CreateTempSubdirectory();
        try
        {
            var store = new SettingsStore(root.FullName);
            await File.WriteAllTextAsync(store.SettingsPath, Legacy);
            await store.LoadAsync();
            var vm = new SettingsViewModel(store, new FakeOpenTapSession());
            Assert.False(vm.UseProgramEmbedding);
            Assert.False(vm.UseProgramPlotCap);
            Assert.False(vm.UseProgramLogFrequency);
            Assert.False(vm.UseProgramAcceptancePriority);
            var health = new ReportPlotDefaults(false, 0);
            var acceptance = new ReportPlotDefaults(true, 8, true, true);
            await vm.SaveCommand.ExecuteAsync();
            var reopened = new SettingsStore(root.FullName);
            await reopened.LoadAsync();
            Assert.Equal(ReportPlotPolicy.Default, ReportPlotPolicy.FromSettings(reopened.AppSettings, health));

            vm.UseProgramPlotCap = true;
            await vm.SaveCommand.ExecuteAsync();
            await reopened.LoadAsync();
            Assert.Equal(new ReportPlotDefaults(true, null, false, false), reopened.AppSettings.PlotOverrides);
            Assert.Equal(0, ReportPlotPolicy.FromSettings(reopened.AppSettings, health).TypedCap);
            Assert.Equal(8, ReportPlotPolicy.FromSettings(reopened.AppSettings, acceptance).TypedCap);

            vm.UseProgramEmbedding = vm.UseProgramLogFrequency = vm.UseProgramAcceptancePriority = true;
            await vm.SaveCommand.ExecuteAsync();
            await reopened.LoadAsync();
            Assert.Equal(new ReportPlotDefaults(), reopened.AppSettings.PlotOverrides);
            Assert.Equal(new(false, 0, false, false), ReportPlotPolicy.FromSettings(reopened.AppSettings, health));
            Assert.Equal(new(true, 8, true, true), ReportPlotPolicy.FromSettings(reopened.AppSettings, acceptance));

            var pin = new SettingsViewModel(reopened, new FakeOpenTapSession());
            Assert.True(pin.UseProgramPlotCap);
            pin.UseProgramPlotCap = false;
            await pin.SaveCommand.ExecuteAsync();
            await store.LoadAsync();
            Assert.Equal(new ReportPlotDefaults(TypedCap: 4), store.AppSettings.PlotOverrides);
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task Locked_settings_and_the_underlying_file_survive_program_default_requests()
    {
        var root = Directory.CreateTempSubdirectory();
        try
        {
            var store = new SettingsStore(root.FullName);
            await File.WriteAllTextAsync(store.SettingsPath, Legacy);
            await store.LoadAsync(new Dictionary<string, string>
            {
                ["EmbedPlotsInReport"] = "false",
                ["ReportTypedPlotCap"] = "2",
            }, new Dictionary<string, string>
            {
                ["ReportLogFrequency"] = "true",
                ["PrioritizeAcceptanceReportPlots"] = "true",
            });
            var vm = new SettingsViewModel(store, new FakeOpenTapSession());
            Assert.True(vm.EmbedPlotsInReportReadOnly);
            Assert.False(vm.CanEditReportTypedPlotCap);
            Assert.False(vm.CanEditReportLogFrequency);
            Assert.False(vm.CanEditAcceptancePlotPriority);
            vm.UseProgramPlotCap = vm.UseProgramEmbedding = vm.UseProgramLogFrequency = vm.UseProgramAcceptancePriority = true;
            await vm.SaveCommand.ExecuteAsync();
            Assert.Equal(new ReportPlotDefaults(false, 2, true, true), store.AppSettings.PlotOverrides);
            await store.LoadAsync();
            Assert.Equal(new ReportPlotDefaults(true, 4, false, false), store.AppSettings.PlotOverrides);
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task Inheriting_skips_an_invalid_station_draft_and_a_failed_save_retains_the_previous_limit()
    {
        var store = new FakeSettingsStore { IsSettingsWritable = false };
        store.AppSettings.ReportTypedPlotCap = 2;
        var vm = new SettingsViewModel(store, new FakeOpenTapSession()) { ReportTypedPlotCap = "invalid" };
        await vm.SaveCommand.ExecuteAsync();
        Assert.Equal(0, store.SaveAppCount);
        vm.UseProgramPlotCap = true;
        await vm.SaveCommand.ExecuteAsync();
        Assert.Equal(1, store.SaveAppCount);
        Assert.Equal(2, store.AppSettings.PlotOverrides.TypedCap);
        store.IsSettingsWritable = true;
        await vm.SaveCommand.ExecuteAsync();
        Assert.Null(store.AppSettings.PlotOverrides.TypedCap);
    }
}
