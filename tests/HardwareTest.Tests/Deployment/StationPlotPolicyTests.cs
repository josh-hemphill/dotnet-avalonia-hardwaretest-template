using System.Text.Json;
using HardwareTest.Core.Settings;
using HardwareTest.Deployment;
using HardwareTest.Tests.Fixtures;
using Xunit;

namespace HardwareTest.Tests.Deployment;

public sealed class StationPlotPolicyTests
{
    [Theory]
    [InlineData(1, false)]
    [InlineData(1, true)]
    [InlineData(2, false)]
    [InlineData(2, true)]
    public async Task Seed_cap_preserves_program_defaults_with_or_without_a_serial_override(int version, bool overrideSerial)
    {
        using var temp = new TempDataDirectory();
        var recipe = ReadRecipe(temp.Path, version);
        if (overrideSerial) recipe.SerialEndpoints = [new("DUT", "COM3")];

        var settings = await StageAndLoadAsync(temp.Path, recipe, """{"schemaVersion":1,"reportTypedPlotCap":2}""");

        if (overrideSerial) Assert.Equal("COM3", Assert.Single(settings.SerialEndpoints).Address);
        Assert.Equal(new ReportPlotDefaults(TypedCap: 2), settings.PlotOverrides);
        Assert.Equal(new(false, 2, true, true), ReportPlotPolicy.FromSettings(settings, new(false, 8, true, true)));
    }

    [Theory]
    [InlineData(1, """{"typedCap":2}""", 2)]
    [InlineData(2, """{"typedCap":2}""", 2)]
    [InlineData(1, "{}", 4)]
    [InlineData(2, "{}", 4)]
    public async Task Recipe_policy_replaces_all_four_seed_values(int version, string policy, int expectedCap)
    {
        using var temp = new TempDataDirectory();
        var recipe = ReadRecipe(temp.Path, version, policy);
        var settings = await StageAndLoadAsync(temp.Path, recipe, """
            {"schemaVersion":1,"embedPlotsInReport":false,"reportTypedPlotCap":8,
             "reportLogFrequency":true,"prioritizeAcceptanceReportPlots":true}
            """);

        Assert.Equal(new ReportPlotDefaults(true, expectedCap, false, false), settings.PlotOverrides);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public void Null_recipe_fields_are_invalid(int version)
    {
        using var temp = new TempDataDirectory();
        _ = Assert.Throws<JsonException>(() => ReadRecipe(temp.Path, version, """{"typedCap":null}"""));
    }

    private static StationRecipe ReadRecipe(string root, int version, string? policy = null)
    {
        var json = version == 1
            ? """
              {"schemaVersion":1,"releaseLock":"pin.json","stationSettings":"station-settings.json",
               "programId":"bench","programDirectory":"bench"}
              """
            : """
              {"schemaVersion":2,"releaseLock":"pin.json","stationSettings":"station-settings.json",
               "programs":[{"id":"bench","programDirectory":"bench","smoke":{}}]}
              """;
        if (policy is not null) json = json.Insert(1, $"\"reportPlotPolicy\":{policy},");
        var path = Path.Combine(root, "station-deployment.json");
        File.WriteAllText(path, json);
        return Assert.Single(StationDeployment.ReadPrograms(path).Programs);
    }

    private static async Task<AppSettings> StageAndLoadAsync(string root, StationRecipe recipe, string seed)
    {
        await File.WriteAllTextAsync(Path.Combine(root, "station-settings.json"), seed);
        var stage = Path.Combine(root, "stage");
        await StationDeployment.StageSettingsAsync(recipe, root, stage, CancellationToken.None);
        var store = new SettingsStore(Path.Combine(stage, "seed"));
        await store.LoadAsync();
        return store.AppSettings;
    }
}
