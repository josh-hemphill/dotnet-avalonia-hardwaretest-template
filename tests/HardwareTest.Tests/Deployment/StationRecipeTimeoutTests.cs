using System.Text.Json;
using HardwareTest.Core.Settings;
using HardwareTest.Deployment;
using HardwareTest.Tests.Fixtures;
using Xunit;

namespace HardwareTest.Tests.Deployment;

public sealed class StationRecipeTimeoutTests
{
    private static void DeclareTimeoutSupport(string stage)
    {
        var app = Directory.CreateDirectory(Path.Combine(stage, "app")).FullName;
        File.WriteAllText(Path.Combine(app, "station-capabilities.json"), """["native-gpib-io-timeout-v1"]""");
    }

    [Fact]
    public async Task Station_recipe_stages_explicit_and_inherited_io_timeouts_without_materializing_defaults()
    {
        using var temp = new TempDataDirectory();
        var recipe = JsonSerializer.Deserialize("""
            {"schemaVersion":1,"releaseLock":"pin.json","programId":"bench","programDirectory":"program",
             "nativeGpibEndpoints":[{"address":"GPIB0::1::INSTR","ioTimeoutMilliseconds":30000},
                                    {"address":"GPIB0::2::INSTR","ioTimeoutMilliseconds":5000},
                                    {"address":"GPIB0::3::INSTR"},{"address":"GPIB0::4::INSTR","ioTimeoutMilliseconds":null}]}
            """, StationDeploymentJson.Default.StationRecipe)!;
        var failure = await Assert.ThrowsAsync<InvalidDataException>(() =>
            StationDeployment.StageSettingsAsync(recipe, temp.Path, temp.Path, CancellationToken.None));
        Assert.Contains("native-gpib-io-timeout-v1", failure.Message);
        Assert.False(Directory.Exists(Path.Combine(temp.Path, "seed")));

        DeclareTimeoutSupport(temp.Path);
        await StationDeployment.StageSettingsAsync(recipe, temp.Path, temp.Path, CancellationToken.None);
        var store = new SettingsStore(Path.Combine(temp.Path, "seed"));
        await store.LoadAsync();
        Assert.Equal(new int?[] { 30_000, 5000, null, null }, store.AppSettings.NativeGpibEndpoints.Select(route => route.IoTimeoutMilliseconds));
        using var json = JsonDocument.Parse(File.ReadAllText(Path.Combine(temp.Path, "seed", "settings.json")));
        var routes = json.RootElement.GetProperty("nativeGpibEndpoints");
        Assert.False(routes[2].TryGetProperty("ioTimeoutMilliseconds", out _));
        Assert.False(routes[3].TryGetProperty("ioTimeoutMilliseconds", out _));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Saved_station_timeout_requires_release_support_even_when_only_the_report_policy_changes(bool overrideReports)
    {
        using var temp = new TempDataDirectory();
        var store = new SettingsStore(temp.Path);
        store.AppSettings.NativeGpibEndpoints = [new("GPIB0::1::INSTR"), new("GPIB0::2::INSTR", IoTimeoutMilliseconds: 5000)];
        await store.SaveAppSettingsAsync();
        var recipe = new StationRecipe
        {
            SchemaVersion = 1,
            ReleaseLock = "pin.json",
            ProgramId = "bench",
            StationSettings = "settings.json",
            ReportPlotPolicy = overrideReports ? new() : null,
        };
        var stage = Path.Combine(temp.Path, "stage");
        var app = Directory.CreateDirectory(Path.Combine(stage, "app")).FullName;
        File.WriteAllText(Path.Combine(app, "station-capabilities.json"), """["other-feature-v1"]""");
        var failure = await Assert.ThrowsAsync<InvalidDataException>(() =>
            StationDeployment.StageSettingsAsync(recipe, temp.Path, stage, CancellationToken.None));
        Assert.Contains("ioTimeoutMilliseconds", failure.Message);
        Assert.False(Directory.Exists(Path.Combine(stage, "seed")));

        DeclareTimeoutSupport(stage);
        await StationDeployment.StageSettingsAsync(recipe, temp.Path, stage, CancellationToken.None);
        var staged = new SettingsStore(Path.Combine(stage, "seed"));
        await staged.LoadAsync();
        Assert.Equal(5000, staged.AppSettings.NativeGpibEndpoints[1].IoTimeoutMilliseconds);
        if (!overrideReports) Assert.Equal(File.ReadAllBytes(store.SettingsPath), File.ReadAllBytes(staged.SettingsPath));
    }

    [Theory]
    [InlineData("null", false)]
    [InlineData("30000", true)]
    public async Task Legacy_release_accepts_null_or_replaced_station_timeouts(string timeout, bool replace)
    {
        using var temp = new TempDataDirectory();
        File.WriteAllText(Path.Combine(temp.Path, "settings.json"), $$"""
            {"schemaVersion":1,"nativeGpibEndpoints":[{"address":"GPIB0::2::INSTR","ioTimeoutMilliseconds":{{timeout}}}]}
            """);
        var recipe = new StationRecipe
        {
            SchemaVersion = 1,
            ReleaseLock = "pin.json",
            ProgramId = "bench",
            StationSettings = "settings.json",
            NativeGpibEndpoints = replace ? [new("GPIB0::3::INSTR")] : null,
        };
        await StationDeployment.StageSettingsAsync(recipe, temp.Path, temp.Path, CancellationToken.None);
        var staged = new SettingsStore(Path.Combine(temp.Path, "seed"));
        await staged.LoadAsync();
        Assert.Null(Assert.Single(staged.AppSettings.NativeGpibEndpoints).IoTimeoutMilliseconds);
    }

    [Theory]
    [InlineData(99)]
    [InlineData(120_001)]
    public async Task Station_recipe_rejects_invalid_io_timeout_before_extraction(int milliseconds)
    {
        using var temp = new TempDataDirectory();
        var path = Path.Combine(temp.Path, "recipe.json");
        File.WriteAllText(path, $$"""
            {"schemaVersion":1,"releaseLock":"missing.json","programId":"bench","programDirectory":"program",
             "nativeGpibEndpoints":[{"address":"GPIB0::7::INSTR","ioTimeoutMilliseconds":{{milliseconds}}}]}
            """);
        var failure = await Assert.ThrowsAsync<InvalidDataException>(() => new StationDeployment(path).AssembleAsync(Path.Combine(temp.Path, "payload")));
        Assert.Contains("I/O timeout", failure.Message);
    }
}
