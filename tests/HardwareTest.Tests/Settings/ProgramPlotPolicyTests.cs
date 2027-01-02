using System.Text.Json;
using HardwareTest.Core.Runs;
using HardwareTest.Core.Serialization;
using HardwareTest.Core.Settings;
using HardwareTest.OpenTap.Host;
using HardwareTest.Tests.Fixtures;
using Xunit;

namespace HardwareTest.Tests.Settings;

public sealed class ProgramPlotPolicyTests
{
    [Theory]
    [InlineData("""{"ReportPlotPolicy":{"typedCap":8}}""")]
    [InlineData("""{"reportPlotPolicy":null}""")]
    [InlineData("""{"reportPlotPolicy":{}}""")]
    [InlineData("""{"reportPlotPolicy":{"typedCap":8},"reportPlotPolicy":{"typedCap":1}}""")]
    [InlineData("""{"reportPlotPolicy":{"typedCap":1,"typedCap":2}}""")]
    [InlineData("""{"reportPlotPolicy":{"TypedCap":4}}""")]
    [InlineData("""{"reportPlotPolicy":{"typedCap":-1}}""")]
    [InlineData("""{"reportPlotPolicy":{"typedCap":65}}""")]
    [InlineData("""{"reportPlotPolicy":{"typedCap":1.5}}""")]
    [InlineData("""{"reportPlotPolicy":{"typedCap":"4"}}""")]
    [InlineData("""{"reportPlotPolicy":{"embedPlots":null}}""")]
    [InlineData("""{"reportPlotPolicy":{"logFrequency":"false"}}""")]
    [InlineData("""{"reportPlotPolicy":{"prioritizeAcceptance":1}}""")]
    [InlineData("""{"reportPlotPolicy":{"unknown":true}}""")]
    public void Invalid_declarations_block_catalog_and_contract(string json)
    {
        using var temp = new TempDataDirectory();
        var path = Path.Combine(temp.Path, "plot.TapPlan");
        File.WriteAllText(path, "<TestPlan/>");
        var sidecar = Path.ChangeExtension(path, ".program.json");
        File.WriteAllText(sidecar, json);
        Assert.Contains("reportPlotPolicy", ProgramCatalog.FromFile(path).ReferenceDeclarationError);
        var findings = new List<PlanContractFinding>();
        Assert.Null(PlanContractSidecar.Analyze(sidecar, "plot", findings));
        Assert.Contains(findings, finding => finding.Severity == PlanContractSeverity.Error);
    }

    [Fact]
    public async Task Inherited_settings_stay_absent_and_explicit_defaults_survive_overlays_and_saves()
    {
        using var temp = new TempDataDirectory();
        var settings = new SettingsStore(temp.Path);
        var program = new ReportPlotDefaults(false, 8, true, true);
        await settings.LoadAsync();
        await settings.SaveAppSettingsAsync();
        await settings.LoadAsync();
        Assert.Equal(ReportPlotPolicy.Default, ReportPlotPolicy.FromSettings(settings.AppSettings));
        Assert.Equal(new(false, 8, true, true), ReportPlotPolicy.FromSettings(settings.AppSettings, program));
        Assert.Equal(64, ReportPlotPolicy.FromSettings(settings.AppSettings, new(TypedCap: 64)).TypedCap);
        await File.WriteAllTextAsync(settings.SettingsPath, """
            {"schemaVersion":1,"reportTypedPlotCap":4,"reportLogFrequency":false}
            """);
        await settings.LoadAsync(new Dictionary<string, string>
        {
            ["ReportTypedPlotCap"] = "2",
            ["EmbedPlotsInReport"] = "true",
        }, new Dictionary<string, string>
        {
            ["ReportTypedPlotCap"] = "0",
            ["PrioritizeAcceptanceReportPlots"] = "false",
        });
        var effective = new ReportPlotPolicy(true, 0, false, false);
        Assert.Equal(effective, ReportPlotPolicy.FromSettings(settings.AppSettings, program));
        Assert.Equal(SettingSource.SettingsFile, settings.Provenance.Single(p => p.Key == "ReportLogFrequency").Source);
        await settings.SaveAppSettingsAsync();
        Assert.Equal(effective, ReportPlotPolicy.FromSettings(settings.AppSettings, program));
        await settings.LoadAsync();
        Assert.Equal(new(false, 4, false, true), ReportPlotPolicy.FromSettings(settings.AppSettings, program));
        Assert.Equal(new ReportPlotDefaults(TypedCap: 4, LogFrequency: false), settings.AppSettings.PlotOverrides);
        settings.AppSettings.EmbedPlotsInReport = false;
        settings.AppSettings.ReportTypedPlotCap = 200;
        Assert.Equal(new(false, 64, false, false), ReportPlotPolicy.FromSettings(settings.AppSettings, new(true, 8)));
        _ = Assert.Throws<InvalidDataException>(() => ReportPlotPolicy.FromSettings(settings.AppSettings, new(TypedCap: 65)));
        settings.AppSettings.PlotOverrides = new();
        await settings.SaveAppSettingsAsync();
        await settings.LoadAsync();
        Assert.Equal(new(false, 8, true, true), ReportPlotPolicy.FromSettings(settings.AppSettings, program));
        // Null is malformed, so the existing recovery path restores the last valid seed.
        var backup = await File.ReadAllBytesAsync(settings.SettingsPath + ".bak");
        await File.WriteAllTextAsync(settings.SettingsPath, """{"schemaVersion":1,"reportTypedPlotCap":null}""");
        await settings.LoadAsync();
        Assert.Equal(backup, await File.ReadAllBytesAsync(settings.SettingsPath));
        Assert.Equal(new ReportPlotDefaults(TypedCap: 4, LogFrequency: false), settings.AppSettings.PlotOverrides);
    }

    [Theory]
    [InlineData(5)]
    [InlineData(6)]
    [InlineData(7)]
    public async Task Captured_policy_requires_current_run_evidence_and_cannot_be_replaced_after_admission(int legacyVersion)
    {
        using var temp = new TempDataDirectory();
        var store = new FileRunStore(temp.RunsDirectory);
        var run = new TestRunRecord { RunId = "frozen", InitialPlotPolicy = new(true, 8, true, true) };
        await store.SaveAsync(run);
        var bytes = File.ReadAllBytes(Path.Combine(store.GetRunDirectory(run.RunId), "run.json"));
        Assert.True(DocumentSchemaGate.ReadHeader(bytes, SchemaDocumentTypes.TestRunRecord, legacyVersion).IsReadOnly);
        run.InitialPlotPolicy = ReportPlotPolicy.Default;
        _ = await Assert.ThrowsAsync<InvalidOperationException>(() => store.SaveAsync(run));
        run.SchemaVersion = legacyVersion;
        run.RunId = "older";
        _ = await Assert.ThrowsAsync<InvalidDataException>(() => store.SaveAsync(run));
        run.InitialPlotPolicy = null;
        await store.SaveAsync(run);
        Assert.Equal(legacyVersion, (await store.LoadAsync(run.RunId))!.StoredSchemaVersion);
        Assert.DoesNotContain("initialPlotPolicy", JsonSerializer.Serialize(run, AppJsonContext.Default.TestRunRecord));
    }
}
