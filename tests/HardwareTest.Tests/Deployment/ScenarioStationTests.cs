using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using HardwareTest.Core.Settings;
using HardwareTest.Deployment;
using HardwareTest.Tests.Fixtures;
using Xunit;

namespace HardwareTest.Tests.Deployment;

public sealed class ScenarioStationTests
{
    private const string Recipe = """
        {
          "schemaVersion": 2, "releaseLock": "release.json",
          "nativeGpibEndpoints": [{"address":"GPIB0::1::INSTR"}],
          "nativeGpibSimulations": [
            {"programId":"health","scenario":"check","source":"health.json","sha256":"aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa"},
            {"programId":"dut","scenario":"accept","source":"dut.json","sha256":"bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb"}
          ],
          "programs": [
            {"id":"health","programDirectory":"check","smoke":{"useApprovedNativeGpibSimulation":true}},
            {"id":"dut","programDirectory":"accept","smoke":{"useApprovedNativeGpibSimulation":true}}
          ]
        }
        """;

    [Fact]
    public void Two_programs_accept_independent_approved_scenarios()
    {
        using var root = new TempDataDirectory();
        var path = Path.Combine(root.Path, "station.json");
        File.WriteAllText(path, Recipe);
        var (version, programs) = StationDeployment.ReadPrograms(path);
        Assert.Equal(2, version);
        Assert.Equal(["health", "dut"], programs.Select(program => program.ProgramId));
    }

    [Theory]
    [InlineData("legacy")]
    [InlineData("unknown")]
    [InlineData("duplicate")]
    [InlineData("duplicate-scenario")]
    [InlineData("duplicate-digest")]
    [InlineData("missing")]
    [InlineData("digest")]
    [InlineData("source")]
    [InlineData("no-smoke")]
    [InlineData("physical-clear")]
    public void Reject_incomplete_or_mixed_approvals_before_extracting_the_release(string change)
    {
        using var temp = new TempDataDirectory();
        var json = JsonNode.Parse(Recipe)!;
        var scenarios = json["nativeGpibSimulations"]!.AsArray();
        switch (change)
        {
            case "legacy": json["nativeGpibSimulation"] = null; break;
            case "unknown": scenarios[1]!["programId"] = "other"; break;
            case "duplicate": scenarios[1]!["programId"] = "HEALTH"; break;
            case "duplicate-scenario": scenarios[1]!["scenario"] = "CHECK"; break;
            case "duplicate-digest": scenarios[1]!["sha256"] = new string('A', 64); break;
            case "missing": scenarios.RemoveAt(1); break;
            case "digest": scenarios[1]!["sha256"] = "missing"; break;
            case "source": scenarios[1]!["source"] = "../elsewhere"; break;
            case "no-smoke": json["programs"]![1]!["smoke"]!["useApprovedNativeGpibSimulation"] = false; break;
            case "physical-clear": json["nativeGpibEndpoints"]![0]!["enableInterfaceClearOnSafetyStop"] = true; break;
        }
        var path = Path.Combine(temp.Path, "recipe.json");
        File.WriteAllText(path, json.ToJsonString());
        _ = Assert.Throws<InvalidDataException>(() => StationDeployment.ReadPrograms(path));
    }

    [Theory]
    [InlineData("pass")]
    [InlineData("saved-failure")]
    [InlineData("other-program")]
    [InlineData("other-scenario")]
    [InlineData("other-digest")]
    [InlineData("missing")]
    public async Task Batch_links_only_verified_child_evidence_even_after_a_failed_subset(string mode)
    {
        using var temp = new TempDataDirectory();
        var directory = Path.Combine(temp.Path, "evidence");
        var path = Path.Combine(temp.Path, "station.json");
        File.WriteAllText(path, Recipe);
        var entries = StationDeployment.ReadPrograms(path).Programs.Select(item => new StationProgramReceipt(
            item.ProgramId, "plan", item.Smoke, new(item.ProgramId, "plan", "", "", "", "", ""))
        { Simulation = item.SimulationApproval }).ToArray();
        var selected = StationDeployment.SelectPrograms(entries, ["dut"]);
        var approval = entries[1].Simulation!;
        Task<StationSmokeReceipt> Run(StationProgramReceipt entry, string folder)
        {
            Assert.Equal("dut", entry.Id);
            var simulation = mode switch
            {
                "other-program" => approval with { ProgramId = "health" },
                "other-scenario" => approval with { Scenario = "check" },
                "other-digest" => approval with { Sha256 = new string('a', 64) },
                "missing" => null,
                _ => approval,
            };
            var child = new StationSmokeReceipt("dut-run", mode == "saved-failure" ? "Failed" : "Passed", 1, 1, [])
            { Simulation = simulation };
            _ = Directory.CreateDirectory(folder);
            var file = Path.Combine(folder, "smoke-receipt.json");
            DeploymentFiles.Write(file, child, StationDeploymentJson.Default.StationSmokeReceipt);
            if (mode == "saved-failure") throw new IOException("Worker exited with 1.");
            return Task.FromResult(DeploymentFiles.Read(file, StationDeploymentJson.Default.StationSmokeReceipt));
        }

        var execution = StationDeployment.SmokeBatchAsync(entries, selected, directory, Run, default);
        if (mode == "pass") _ = await execution;
        else _ = await Assert.ThrowsAsync<InvalidDataException>(() => execution);
        var batch = DeploymentFiles.Read(Path.Combine(directory, "smoke-receipt.json"), StationDeploymentJson.Default.StationSmokeReceipt);
        Assert.False(batch.Complete);
        Assert.Equal(mode == "pass" ? "Partial" : "Failed", batch.Result);
        Assert.Equal(mode == "pass" ? 1 : 0, batch.Samples);
        Assert.Null(batch.Simulation);
        Assert.Null(batch.Programs![0].Simulation);
        var outcome = batch.Programs[1];
        var verified = mode is "pass" or "saved-failure";
        Assert.Equal(verified ? "dut-run" : null, outcome.RunId);
        Assert.Equal(verified ? approval : null, outcome.Simulation);
        if (mode == "saved-failure") Assert.Equal("Worker exited with 1.", outcome.Error);
        if (!verified) Assert.Contains("scenario and digest", outcome.Error);
        var json = JsonSerializer.Serialize(batch, StationDeploymentJson.Default.StationSmokeReceipt);
        _ = Assert.Throws<JsonException>(() => JsonSerializer.Deserialize(json.Insert(1, "\"simulation\":null,"),
            StationDeploymentJson.Default.StationSmokeReceipt));
    }

    [Theory]
    [InlineData("health", "accept")]
    [InlineData("dut", "")]
    public void Batch_rejects_wrong_program_or_missing_scenario(string id, string scenario)
    {
        var outcome = new StationSmokeOutcome("dut", "Passed", "dut-run", null)
        { Simulation = new(id, scenario, new string('a', 64)) };
        var batch = StationSmokeReceipt.Batch(Guid.NewGuid().ToString("N"), [outcome], 1, 1, []);
        var json = JsonSerializer.Serialize(batch, StationDeploymentJson.Default.StationSmokeReceipt);
        _ = Assert.Throws<JsonException>(() => JsonSerializer.Deserialize(json, StationDeploymentJson.Default.StationSmokeReceipt));
    }

    [Fact]
    public void Old_or_mismatched_operator_cannot_approve_a_mapped_station()
    {
        var selection = new StationScenario("health", "check", new string('a', 64));
        _ = Assert.Throws<InvalidDataException>(() => StationDeployment.RequireScenarioSupport("1 plan, 0 errors", selection));
        _ = Assert.Throws<InvalidDataException>(() => StationDeployment.RequireScenarioSupport("native-gpib-v2 health " + new string('b', 64), selection));
        StationDeployment.RequireScenarioSupport("native-gpib-v2 health " + selection.Sha256 + "\r\n", selection);
    }

    [Theory]
    [InlineData("MOCK::SERIAL", true)]
    [InlineData("COM3", false)]
    [InlineData("MOCK::SERIAL", false, "NativeGpibSimulation")]
    [InlineData("MOCK::SERIAL", true, "nativeGpibSimulation")]
    public async Task A_first_format_script_is_staged_only_with_settings_that_Operator_accepts(string address, bool accepted, string? emptyEntry = null)
    {
        using var temp = new TempDataDirectory();
        var script = Path.Combine(temp.Path, "script.json");
        File.WriteAllText(script, "{}");
        var recipe = Path.Combine(temp.Path, "station-deployment.json");
        File.WriteAllText(recipe, $$"""
            {"schemaVersion":1,"releaseLock":"pin.json","programId":"bench","programDirectory":"bench",
             "nativeGpibEndpoints":[{"address":"GPIB0::7::INSTR","driverId":"keysight.34461a"}],
             "nativeGpibSimulation":{"source":"script.json","sha256":"{{await DeploymentFiles.HashAsync(script, default)}}"},
             "serialEndpoints":[{"slot":"DUT","address":"{{address}}"}]{{(emptyEntry is null ? "" : ",\"stationSettings\":\"seed.json\"")}}}
            """);
        File.WriteAllText(Path.Combine(temp.Path, "seed.json"), $$"""{"schemaVersion":1,"useMockVisa":true,"{{emptyEntry}}":null}""");
        var program = Assert.Single(StationDeployment.ReadPrograms(recipe).Programs);
        Task Stage()
        {
            return StationDeployment.StageSettingsAsync(program, temp.Path, Path.Combine(temp.Path, "stage"), default);
        }
        if (!accepted)
        {
            _ = await Assert.ThrowsAsync<InvalidDataException>(Stage);
            Assert.False(File.Exists(Path.Combine(temp.Path, "stage", "seed", "settings.json")));
            return;
        }
        await Stage();
        var store = new SettingsStore(Path.Combine(temp.Path, "stage", "seed"));
        await store.LoadAsync();
        Assert.Equal(address, Assert.Single(store.AppSettings.SerialEndpoints).Address);
    }

    [Theory]
    [InlineData(""" "serialEndpoints":[{"slot":"DUT","address":"MOCK::SERIAL"}] """, null, true)]
    [InlineData(""" "serialEndpoints":[{"slot":"DUT","address":"COM3"}] """, null, false)]
    [InlineData(""" "serialEndpoints":[] """, "MOCK::SERIAL", true)]
    [InlineData(""" "serialEndpoints":[] """, "COM3", false)]
    [InlineData(""" "serialEndpoints":[{"slot":"DUT","address":"COM3"}] """, "MOCK::SERIAL", true)]
    [InlineData(""" "nativeGpibEndpoints":[{"address":"GPIB0::7::INSTR","enableInterfaceClearOnSafetyStop":true}] """, null, false)]
    [InlineData(""" "serialEndpoints":[{"slot":"DUT","address":"MOCK::SERIAL"}] """, null, true, true)]
    [InlineData(""" "serialEndpoints":[{"slot":"DUT","address":"COM3"}] """, null, false, true)]
    [InlineData(""" "useMockVisa":false """, null, false)]
    [InlineData(""" "useMockVisa":null """, null, false)]
    [InlineData(""" "nativeGpibSimulation":{"path":"b.json"} """, null, false)]
    [InlineData(""" "nativeGpibSimulaton":{"path":"a.json"} """, null, false)]
    [InlineData(""" "nativeGpibSimulations":[{"programId":"a"}] """, null, false)]
    [InlineData(""" "serialEndpoints":[] """, null, false, false, ""","nativeGpibSimulations":[{"programId":"a"}]""")]
    [InlineData(""" "serialEndpoints":[] """, null, false, false, ""","old":{"nativeGpibSimulation":null}""")]
    [InlineData(""" "NativeGpibSimulation":null """, null, false)]
    [InlineData(""" "station":{"nativeGpibSimulation":{"path":"a.json"}} """, null, false)]
    [InlineData(""" "station":[{"nativeGpibSimulation":null}] """, null, false)]
    [InlineData(""" "serialEndpoints":[{"slot":"DUT","address":"MOCK::SERIAL"}],"planSlotOverrides":[{"planId":"nativeGpibSimulationDemo","slotName":"DMM","resource":"MOCK::DMM"}] """, null, true)]
    public async Task A_script_inherited_from_station_settings_is_staged_only_when_Operator_accepts_it(string extra, string? serial, bool accepted, bool omitMode = false, string inside = "")
    {
        using var temp = new TempDataDirectory();
        var mode = omitMode || extra.Contains("useMockVisa", StringComparison.Ordinal) ? "" : "\"useMockVisa\":true,";
        File.WriteAllText(Path.Combine(temp.Path, "seed.json"), $$"""
            {"schemaVersion":1,{{mode}}"nativeGpibSimulation":{"path":"native-gpib-simulation.json","sha256":"{{new string('a', 64)}}"{{inside}}},{{extra}}}
            """);
        var recipe = Path.Combine(temp.Path, "station-deployment.json");
        var mapping = serial is null ? "" : $$""","serialEndpoints":[{"slot":"DUT","address":"{{serial}}"}]""";
        File.WriteAllText(recipe, $$"""{"schemaVersion":1,"releaseLock":"pin.json","programId":"bench","programDirectory":"bench","stationSettings":"seed.json"{{mapping}}}""");
        var program = Assert.Single(StationDeployment.ReadPrograms(recipe).Programs);
        var stage = Path.Combine(temp.Path, "stage");
        if (!accepted)
        {
            var error = await Assert.ThrowsAnyAsync<Exception>(() => StationDeployment.StageSettingsAsync(program, temp.Path, stage, default));
            Assert.True(error is InvalidDataException or System.Text.Json.JsonException, error.ToString());
            Assert.False(File.Exists(Path.Combine(stage, "seed", "settings.json")));
            return;
        }
        await StationDeployment.StageSettingsAsync(program, temp.Path, stage, default);
        var store = new SettingsStore(Path.Combine(stage, "seed"));
        await store.LoadAsync();
        Assert.NotNull(store.AppSettings.NativeGpibSimulation);
        Assert.Equal("MOCK::SERIAL", Assert.Single(store.AppSettings.SerialEndpoints).Address);
    }

    [Theory]
    [InlineData("tamper")]
    [InlineData("physical")]
    [InlineData("serial")]
    [InlineData("legacy")]
    [InlineData("map")]
    [InlineData("empty")]
    [InlineData("misspelled")]
    public async Task Scenario_staging_rejects_changed_bytes_and_conflicting_seeds(string change)
    {
        using var temp = new TempDataDirectory();
        var input = Path.Combine(AppContext.BaseDirectory, "native-scenarios");
        foreach (var item in Directory.GetFiles(input, "*.json"))
            File.Copy(item, Path.Combine(temp.Path, Path.GetFileName(item)));
        var (_, programs) = StationDeployment.ReadPrograms(Path.Combine(temp.Path, "station.json"));
        var settings = new JsonObject { ["schemaVersion"] = 1 };
        switch (change)
        {
            case "tamper": File.AppendAllText(Path.Combine(temp.Path, "measure-voltage.json"), " "); break;
            case "physical": settings["useMockVisa"] = false; break;
            case "serial": settings["serialEndpoints"] = JsonNode.Parse("""[{"slot":"a","address":"COM4"}]"""); break;
            case "legacy": settings["nativeGpibSimulation"] = new JsonObject(); break;
            case "map": settings["nativeGpibSimulations"] = new JsonArray(); break;
            case "empty": settings["NativeGpibSimulation"] = null; break;
            case "misspelled":
                settings["nativeGpibSimulations"] = new JsonObject { ["path"] = "a.json" };
                settings["nativeGpibSimulation"] = null;
                break;
        }
        File.WriteAllText(Path.Combine(temp.Path, "seed.json"), settings.ToJsonString());
        var output = Path.Combine(temp.Path, "output");
        _ = await Assert.ThrowsAsync<InvalidDataException>(() => DeploymentFiles.PublishAsync(output, async stage =>
        {
            await StationDeployment.StageSettingsAsync(programs[0] with { StationSettings = "seed.json" }, temp.Path, stage, default);
            return true;
        }, default));
        Assert.False(Directory.Exists(output));
    }

    [Theory]
    [InlineData("installed-bytes")]
    [InlineData("installed-mode")]
    [InlineData("installed-map")]
    [InlineData("receipt")]
    [InlineData("sidecar")]
    public async Task Installed_station_verifies_both_scripts_and_their_program_bindings(string change)
    {
        using var temp = new TempDataDirectory();
        var input = Path.Combine(AppContext.BaseDirectory, "native-scenarios");
        var (_, programs) = StationDeployment.ReadPrograms(Path.Combine(input, "station.json"));
        var root = Path.Combine(temp.Path, "payload");
        var app = Path.Combine(root, "app");
        await StationDeployment.StageSettingsAsync(programs[0], input, root, default);
        foreach (var entry in programs)
        {
            StationDeployment.StageProgram(entry, input, app);
            _ = await StationDeployment.PrepareProgramAsync(app, entry.ProgramId, default);
        }
        var files = DeploymentFiles.Tree(root).Select(path => new StationFile(DeploymentFiles.Relative(root, path),
            Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(path))),
            OperatingSystem.IsWindows() ? null : (int)File.GetUnixFileMode(path) & 0x1FF)).OrderBy(file => file.Path, StringComparer.Ordinal).ToArray();
        var entries = programs.Select(item => StationDeployment.PinProgram(item.ProgramId, item.Smoke,
            $"app/Programs/{item.ProgramId}/{item.ProgramId}.TapPlan", files) with
        { Simulation = item.SimulationApproval }).ToArray();
        DeploymentFiles.Write(Path.Combine(root, StationDeployment.ReceiptName),
            new StationReceiptV2(2, StationDeployment.CurrentRid, "test", new string('0', 64), entries, [], files),
            StationReceiptJson.Default.StationReceiptV2);
        var folder = Path.Combine(temp.Path, "installed");
        var receipt = await StationDeployment.InstallAsync(root, folder);
        var settings = Path.Combine(folder, "data", "settings.json");
        var json = JsonNode.Parse(File.ReadAllText(settings))!;
        switch (change)
        {
            case "installed-bytes":
                File.AppendAllText(Path.Combine(folder, "data", entries[1].Simulation!.FileName), " ");
                break;
            case "installed-mode":
                json["useMockVisa"] = false;
                File.WriteAllText(settings, json.ToJsonString());
                break;
            case "installed-map":
                json["nativeGpibSimulation"]!["scenarios"]![1]!["scenario"] = "other";
                File.WriteAllText(settings, json.ToJsonString());
                break;
            case "receipt":
                receipt.Programs[1] = receipt.Programs[1] with { Simulation = entries[0].Simulation };
                break;
            case "sidecar":
                File.WriteAllText(DeploymentFiles.Under(folder, entries[1].Program.SidecarPath), "{}");
                break;
        }
        _ = await Assert.ThrowsAsync<InvalidDataException>(() => StationDeployment.VerifyScenariosAsync(folder, receipt, default));
    }
}
