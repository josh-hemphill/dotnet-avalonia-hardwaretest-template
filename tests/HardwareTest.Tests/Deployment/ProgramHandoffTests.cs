using System.IO.Compression;
using System.Text.Json;
using HardwareTest.Deployment;
using HardwareTest.OpenTap.Host;
using HardwareTest.Tests.Fixtures;
using Xunit;

namespace HardwareTest.Tests.Deployment;

public sealed class ProgramHandoffTests
{
    private const string Id = "test-program-06";
    private const string Plan = Id + ".TapPlan";
    private const string Settings = Id + ".program.json";
    private const string Receipt = BenchProgramHandoff.ReceiptFileName;
    private const string Asset = "tables/station/map.csv";

    private static StationRecipe Recipe => new()
    {
        SchemaVersion = 1,
        ProgramId = Id,
        ReleaseLock = "pin.json",
        ProgramDirectory = "compiled",
        ProgramAssets = [Asset],
    };

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Direct_and_packed_programs_load_by_id_with_their_assets_and_exact_receipt(bool packed)
    {
        using var temp = new TempDataDirectory();
        var app = Path.Combine(temp.Path, "app");
        if (packed)
        {
            var plugin = Package(temp.Path, app, "plugin", "Plugins/Helpers/setup.txt");
            var program = Package(temp.Path, app, "workspace", "suite/" + Plan, "suite/" + Settings,
                "suite/" + Asset, "suite/other.TapPlan", "suite/other.program.json");
            await StationDeployment.StagePackedProgramAsync(app, Id, ("workspace", "1.0.0"), [plugin, program], default);
        }
        else
        {
            _ = WriteProgram(temp.Path);
            StationDeployment.StageProgram(Recipe, temp.Path, app);
        }

        var path = await StationDeployment.PrepareProgramAsync(app, Id, default);
        var root = Path.Combine(app, "Programs");
        var entry = Assert.Single(ProgramCatalog.Enumerate([root]), entry => entry.Id == Id);
        Assert.Equal(path, entry.Path);
        Assert.Equal("Fixture", entry.DisplayName);
        Assert.Equal("slot,channel", File.ReadAllText(Path.Combine(Path.GetDirectoryName(path)!, Asset)));
        Assert.Equal([path], BenchProgramHandoff.EnumeratePlanFiles(root));
        var receipt = Assert.IsType<BenchProgramReceipt>(BenchProgramHandoff.ValidateProgram(path));
        Assert.Equal(Id, receipt.PlanId);
        Assert.NotEqual(default, receipt.ExportedAt);
        Assert.Empty(receipt.RequiredOperatorCapability);
    }

    [Fact]
    public async Task A_packed_plan_and_directory_install_together_in_one_catalog()
    {
        using var temp = new TempDataDirectory();
        var app = Path.Combine(temp.Path, "app");
        _ = WriteProgram(temp.Path);
        StationDeployment.StageProgram(Recipe, temp.Path, app);
        const string second = "packed-program";
        var archive = Package(temp.Path, app, "workspace", "suite/" + second + ".TapPlan",
            "suite/" + second + ".program.json", "suite/" + Asset, "suite/other.TapPlan", "suite/other.program.json");
        await StationDeployment.StagePackedProgramAsync(app, second, ("workspace", "1.0.0"), [archive], default, singlePair: true);
        var firstPath = await StationDeployment.PrepareProgramAsync(app, Id, default);
        var secondPath = await StationDeployment.PrepareProgramAsync(app, second, default);
        Assert.False(File.Exists(Path.Combine(Path.GetDirectoryName(secondPath)!, "other.program.json")));
        var catalog = ProgramCatalog.Enumerate([Path.Combine(app, "Programs")]);
        Assert.Equal(firstPath, Assert.Single(catalog, item => item.Id == Id).Path);
        Assert.Equal(secondPath, Assert.Single(catalog, item => item.Id == second).Path);
        Assert.Equal(second, BenchProgramHandoff.ValidateProgram(secondPath)!.PlanId);
        Assert.Equal("slot,channel", File.ReadAllText(Path.Combine(Path.GetDirectoryName(secondPath)!, Asset)));
    }

    [Theory]
    [InlineData(Plan, true)]
    [InlineData(Settings, false)]
    public async Task Supplied_receipt_is_preserved_and_never_regenerated_over_stale_inputs(string file, bool explicitAsset)
    {
        using var temp = new TempDataDirectory();
        var source = WriteProgram(temp.Path);
        var original = WriteReceipt(source);
        var recipe = Recipe with { ProgramAssets = explicitAsset ? [Asset, Receipt] : [Asset] };
        var app = Path.Combine(temp.Path, "app");
        StationDeployment.StageProgram(recipe, temp.Path, app);
        var path = await StationDeployment.PrepareProgramAsync(app, Id, default);
        Assert.Equal(original, File.ReadAllText(Path.Combine(Path.GetDirectoryName(path)!, Receipt)));
        Assert.Equal(32, BenchProgramHandoff.ValidateProgram(path)!.SourceRevision);
        File.AppendAllText(Path.Combine(source, file), " ");
        var stale = Path.Combine(temp.Path, "stale");
        StationDeployment.StageProgram(recipe, temp.Path, stale);
        _ = await Assert.ThrowsAsync<InvalidDataException>(() => StationDeployment.PrepareProgramAsync(stale, Id, default));
        File.AppendAllText(Path.Combine(Path.GetDirectoryName(path)!, file), " ");
        _ = Assert.Throws<InvalidOperationException>(() => BenchProgramHandoff.ValidateProgram(path));
    }

    [Theory]
    [InlineData(false, false, "session-fields-v2")]
    [InlineData(true, false, "bench-references-v1+session-fields-v2")]
    [InlineData(false, true, "report-plots-v1+session-fields-v2")]
    [InlineData(true, true, "bench-references-v1+report-plots-v1+session-fields-v2")]
    [InlineData(false, false, "session-fields-v2+spectrum-frequency-v2", true)]
    [InlineData(true, false, "bench-references-v1+session-fields-v2+spectrum-frequency-v2", true)]
    [InlineData(false, true, "report-plots-v1+session-fields-v2+spectrum-frequency-v2", true)]
    [InlineData(true, true, "bench-references-v1+report-plots-v1+session-fields-v2+spectrum-frequency-v2", true)]
    public async Task Extended_session_declarations_require_matching_receipts_and_retain_reference_checks(bool references, bool plots, string expected,
        bool proportional = false)
    {
        using var temp = new TempDataDirectory();
        var source = WriteProgram(temp.Path);
        var fields = """
            "sessionFields":{"version":2,"fields":[{"id":"variant","label":"Variant","kind":"string","choices":["A","B"]}]}
            """;
        if (proportional)
            fields += ""","spectrumEnvelopes":[{"frequencyBinding":{"mode":"proportional"}}]""";
        File.WriteAllText(Path.Combine(source, Settings), "{" + (references ? "\"referenceRules\":[{}]," : "") + (plots ? "\"reportPlotPolicy\":{\"typedCap\":8}," : "") + fields + "}");
        var app = Path.Combine(temp.Path, "app");
        StationDeployment.StageProgram(Recipe, temp.Path, app);
        var plan = await StationDeployment.PrepareProgramAsync(app, Id, default);
        var path = Path.Combine(Path.GetDirectoryName(plan)!, Receipt);
        var receipt = JsonSerializer.Deserialize(File.ReadAllText(path), BenchHandoffJsonContext.Default.BenchProgramReceipt)!;
        Assert.Equal(expected, receipt.RequiredOperatorCapability);
        if (references)
            Assert.Contains("guard", Assert.Throws<InvalidOperationException>(() => BenchProgramHandoff.ValidateProgram(plan)).Message);
        else
            Assert.Equal(receipt, BenchProgramHandoff.ValidateProgram(plan));

        File.WriteAllText(path, JsonSerializer.Serialize(receipt with { RequiredOperatorCapability = "" },
            BenchHandoffJsonContext.Default.BenchProgramReceipt));
        _ = Assert.Throws<InvalidOperationException>(() => BenchProgramHandoff.ValidateProgram(plan));
        _ = await Assert.ThrowsAsync<InvalidDataException>(() => StationDeployment.PrepareProgramAsync(app, Id, default));
    }

    [Theory]
    [InlineData(null, "")]
    [InlineData("offset", "spectrum-frequency-v2")]
    [InlineData("proportional", "spectrum-frequency-v2")]
    public async Task Measured_references_only_need_the_new_capability_for_explicit_modes(string? mode, string expected)
    {
        using var temp = new TempDataDirectory();
        var source = WriteProgram(temp.Path);
        var settings = new ProgramSidecar
        {
            SpectrumEnvelopes = [new("harmonic", 1, "trace", "dBV", "Test", DateTimeOffset.UnixEpoch, "Track a measured reference",
                [new(100, 0, -1, 1), new(200, 0, -1, 1)], [new("Band", 100, 200, 1, 2)])
            {
                FrequencyBinding = new("ref", "Hz", 1, 500, 100, ProducerStepId: Guid.NewGuid()) { Mode = mode },
            }],
        };
        File.WriteAllText(Path.Combine(source, Settings), JsonSerializer.Serialize(settings, ProgramCatalogJsonContext.Default.ProgramSidecar));
        var app = Path.Combine(temp.Path, "app");
        StationDeployment.StageProgram(Recipe, temp.Path, app);
        var plan = await StationDeployment.PrepareProgramAsync(app, Id, default);
        Assert.Equal(expected, BenchProgramHandoff.ValidateProgram(plan)!.RequiredOperatorCapability);
    }

    [Theory]
    [InlineData("""{"referenceRules":[{}]}""", "bench-references-v1")]
    [InlineData("""{"referenceRules":[{}],"reportPlotPolicy":{"typedCap":8}}""", "bench-references-v1+report-plots-v1")]
    public async Task References_require_both_the_declared_capability_and_the_runtime_guard(string json, string capability)
    {
        using var temp = new TempDataDirectory();
        var source = WriteProgram(temp.Path);
        File.WriteAllText(Path.Combine(source, Settings), json);
        _ = WriteReceipt(source);
        var app = Path.Combine(temp.Path, "app");
        StationDeployment.StageProgram(Recipe, temp.Path, app);
        _ = await Assert.ThrowsAsync<InvalidDataException>(() => StationDeployment.PrepareProgramAsync(app, Id, default));
        File.Delete(Path.Combine(source, Receipt));
        var clean = Path.Combine(temp.Path, "clean");
        StationDeployment.StageProgram(Recipe, temp.Path, clean);
        var plan = await StationDeployment.PrepareProgramAsync(clean, Id, default);
        var receipt = JsonSerializer.Deserialize(File.ReadAllText(Path.Combine(Path.GetDirectoryName(plan)!, Receipt)),
            BenchHandoffJsonContext.Default.BenchProgramReceipt);
        Assert.Equal(capability, receipt!.RequiredOperatorCapability);
        Assert.Contains("guard", Assert.Throws<InvalidOperationException>(() => BenchProgramHandoff.ValidateProgram(plan)).Message);
    }

    [Fact]
    public async Task Rejects_a_split_pair_duplicate_selection_and_mismatched_unpacked_bytes()
    {
        using var temp = new TempDataDirectory();
        var app = Path.Combine(temp.Path, "app");
        var plan = Package(temp.Path, app, "plan", Plan);
        var settings = Package(temp.Path, app, "settings", Settings);
        var pair = Package(temp.Path, app, "both", "dir/" + Plan, "dir/" + Settings);
        _ = await Assert.ThrowsAsync<InvalidDataException>(() => StationDeployment.StagePackedProgramAsync(app, Id, ("plan", "1.0.0"), [plan, settings], default));
        _ = await Assert.ThrowsAsync<InvalidDataException>(() => StationDeployment.StagePackedProgramAsync(app, Id, ("settings", "1.0.0"), [settings], default));
        _ = await Assert.ThrowsAsync<InvalidDataException>(() => StationDeployment.StagePackedProgramAsync(app, Id, ("both", "1.0.0"), [plan, pair], default));
        File.AppendAllText(Path.Combine(app, "dir", Settings), " ");
        _ = await Assert.ThrowsAsync<InvalidDataException>(() => StationDeployment.StagePackedProgramAsync(app, Id, ("both", "1.0.0"), [pair], default));
    }

    [Fact]
    public async Task A_plugin_cannot_substitute_for_the_authored_program_package()
    {
        using var temp = new TempDataDirectory();
        var app = Path.Combine(temp.Path, "app");
        var omitted = Package(temp.Path, app, "workspace", "excluded.txt");
        var plugin = Package(temp.Path, app, "plugin", Plan, Settings);
        _ = await Assert.ThrowsAsync<InvalidDataException>(() => StationDeployment.StagePackedProgramAsync(app, Id, ("workspace", "1.0.0"), [omitted, plugin], default));
        Assert.False(Directory.Exists(Path.Combine(app, "Programs")));
    }

    [Fact]
    public async Task The_manifest_must_identify_a_unique_program_archive_by_name_and_version()
    {
        using var temp = new TempDataDirectory();
        var app = Path.Combine(temp.Path, "app");
        var archive = Package(temp.Path, app, "Authored", Plan, Settings);
        var duplicate = Path.Combine(temp.Path, "copy.TapPackage");
        File.Copy(archive, duplicate);
        var expected = ("Authored", "1.0.0");
        _ = await Assert.ThrowsAsync<InvalidDataException>(() =>
            StationDeployment.StagePackedProgramAsync(app, Id, ("Different", "1.0.0"), [archive], default));
        _ = await Assert.ThrowsAsync<InvalidDataException>(() =>
            StationDeployment.StagePackedProgramAsync(app, Id, ("Authored", "2.0.0"), [archive], default));
        _ = await Assert.ThrowsAsync<InvalidDataException>(() =>
            StationDeployment.StagePackedProgramAsync(app, Id, expected, [archive, duplicate], default));
        using (var zip = ZipFile.Open(archive, ZipArchiveMode.Update))
            zip.GetEntry("Packages/Authored/package.xml")!.Delete();
        _ = await Assert.ThrowsAsync<InvalidDataException>(() =>
            StationDeployment.StagePackedProgramAsync(app, Id, expected, [archive], default));
        Assert.False(Directory.Exists(Path.Combine(app, "Programs")));
    }

    [Fact]
    public async Task A_loose_program_cannot_substitute_for_or_shadow_a_deployed_program()
    {
        using var temp = new TempDataDirectory();
        var root = Directory.CreateDirectory(Path.Combine(temp.Path, "Programs")).FullName;
        File.WriteAllText(Path.Combine(root, Plan), "<TestPlan/>");
        _ = await Assert.ThrowsAsync<InvalidDataException>(() => StationDeployment.PrepareProgramAsync(temp.Path, Id, default));
        _ = WriteProgram(temp.Path);
        StationDeployment.StageProgram(Recipe, temp.Path, temp.Path);
        _ = await Assert.ThrowsAsync<InvalidDataException>(() => StationDeployment.PrepareProgramAsync(temp.Path, Id, default));
    }

    [Theory]
    [InlineData(8)]
    [InlineData(65)]
    public async Task Deployment_validates_plot_defaults_before_writing_a_receipt(int cap)
    {
        using var temp = new TempDataDirectory();
        var source = WriteProgram(temp.Path);
        File.WriteAllText(Path.Combine(source, Settings), "{\"reportPlotPolicy\":{\"typedCap\":" + cap + "}}");
        var app = Path.Combine(temp.Path, "app");
        StationDeployment.StageProgram(Recipe, temp.Path, app);
        if (cap == 65)
        {
            _ = await Assert.ThrowsAsync<InvalidDataException>(() => StationDeployment.PrepareProgramAsync(app, Id, default));
            Assert.Empty(Directory.GetFiles(app, Receipt, SearchOption.AllDirectories));
            return;
        }
        var path = await StationDeployment.PrepareProgramAsync(app, Id, default);
        var receipt = BenchProgramHandoff.ValidateProgram(path)!;
        Assert.Equal("report-plots-v1", receipt.RequiredOperatorCapability);
        Assert.Equal(8, ProgramCatalog.FromFile(path).ReportPlotPolicy?.TypedCap);
        var legacy = receipt with { RequiredOperatorCapability = "" };
        File.WriteAllText(Path.Combine(Path.GetDirectoryName(path)!, Receipt),
            JsonSerializer.Serialize(legacy, BenchHandoffJsonContext.Default.BenchProgramReceipt));
        _ = Assert.Throws<InvalidOperationException>(() => BenchProgramHandoff.ValidateProgram(path));
        Assert.NotNull(ProgramCatalog.FromFile(path).ReferenceDeclarationError);
        _ = await Assert.ThrowsAsync<InvalidDataException>(() => StationDeployment.PrepareProgramAsync(app, Id, default));
    }

    private static string WriteProgram(string root)
    {
        var source = Path.Combine(root, "compiled");
        _ = Directory.CreateDirectory(Path.Combine(source, "tables", "station"));
        File.WriteAllText(Path.Combine(source, Plan), "<TestPlan/>");
        File.WriteAllText(Path.Combine(source, Settings), """{"displayName":"Fixture"}""");
        File.WriteAllText(Path.Combine(source, Asset), "slot,channel");
        return source;
    }

    private static string WriteReceipt(string source)
    {
        var receipt = new BenchProgramReceipt
        {
            PlanId = Id,
            ExportId = "test-export",
            ExportedAt = DateTimeOffset.UtcNow,
            SourceRevision = 32,
            PlanSha256 = BenchProgramHandoff.Hash(File.ReadAllBytes(Path.Combine(source, Plan))),
            SidecarSha256 = BenchProgramHandoff.Hash(File.ReadAllBytes(Path.Combine(source, Settings))),
        };
        var json = JsonSerializer.Serialize(receipt, BenchHandoffJsonContext.Default.BenchProgramReceipt);
        File.WriteAllText(Path.Combine(source, Receipt), json);
        return json;
    }

    private static string Package(string root, string app, string name, params string[] files)
    {
        var path = Path.Combine(root, name + ".TapPackage");
        using var archive = ZipFile.Open(path, ZipArchiveMode.Create);
        using (var writer = new StreamWriter(archive.CreateEntry($"Packages/{name}/package.xml").Open()))
            writer.Write($"<Package Name=\"{name}\" Version=\"1.0.0\" />");
        foreach (var file in files)
        {
            var installed = Path.Combine(app, file);
            _ = Directory.CreateDirectory(Path.GetDirectoryName(installed)!);
            var text = file.EndsWith(".TapPlan", StringComparison.Ordinal) ? "<TestPlan/>"
                : file.EndsWith(".program.json", StringComparison.Ordinal) ? """{"displayName":"Fixture"}""" : "slot,channel";
            File.WriteAllText(installed, text);
            _ = archive.CreateEntryFromFile(installed, file);
        }
        return path;
    }
}
