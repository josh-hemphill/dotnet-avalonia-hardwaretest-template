using System.Text.Json;
using HardwareTest.Core.Settings;
using HardwareTest.Deployment;
using HardwareTest.Tests.Fixtures;
using Xunit;

namespace HardwareTest.Tests.Deployment;

public sealed class StationRecipeTimeoutTests
{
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
