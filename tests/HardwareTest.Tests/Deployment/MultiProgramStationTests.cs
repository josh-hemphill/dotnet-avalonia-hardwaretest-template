using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using HardwareTest.Deployment;
using HardwareTest.MachinePolicy;
using HardwareTest.Tests.Fixtures;
using HardwareTest.Tests.OpenTap;
using Xunit;

namespace HardwareTest.Tests.Deployment;

public sealed class MultiProgramStationTests
{
    private const int DocumentLimitBytes = 4 * 1024 * 1024;

    private const string Recipe = """
        {
          "schemaVersion": 2,
          "releaseLock": "release.json",
          "productPlugin": { "directory": "Bench", "assembly": "Bench.Tests" },
          "nativeGpibEndpoints": [ { "address": "GPIB0::3::INSTR" } ],
          "programs": [
            { "id": "health", "programDirectory": "check", "smoke": { "dutSerial": "" } },
            { "id": "dut", "workspace": "build", "smoke": { "dutSerial": "DUT-1" } }
          ]
        }
        """;

    [Fact]
    public void Programs_keep_input_order_and_share_one_station_inventory()
    {
        using var temp = new TempDataDirectory();
        var file = Path.Combine(temp.Path, "station.json");
        File.WriteAllText(file, Recipe);
        var (version, programs) = StationDeployment.ReadPrograms(file);
        Assert.Equal(2, version);
        Assert.Equal(["health", "dut"], programs.Select(p => p.ProgramId));
        Assert.Equal("check", programs[0].ProgramDirectory);
        Assert.Equal("build", programs[1].Workspace);
        Assert.Equal(string.Empty, programs[0].Smoke!.DutSerial);
        Assert.Equal("DUT-1", programs[1].Smoke!.DutSerial);
        Assert.Same(programs[0].ProductPlugin, programs[1].ProductPlugin);
        Assert.Same(programs[0].NativeGpibEndpoints, programs[1].NativeGpibEndpoints);
        _ = Assert.Single(programs[0].NativeGpibEndpoints!);
    }

    [Fact]
    public void Recipe_checks_utf8_bytes_before_opening_any_program()
    {
        using var temp = new TempDataDirectory();
        var file = Path.Combine(temp.Path, "station.json");
        var recipe = Recipe.Replace("DUT-1", "DUT-Ω", StringComparison.Ordinal);
        var padding = DocumentLimitBytes - System.Text.Encoding.UTF8.GetByteCount(recipe);
        File.WriteAllText(file, recipe + new string(' ', padding));
        Assert.Equal(2, StationDeployment.ReadPrograms(file).Programs.Length);
        File.AppendAllText(file, " ");
        _ = Assert.Throws<InvalidDataException>(() => StationDeployment.ReadPrograms(file));
    }

    [Fact]
    public void Recipe_and_receipt_enforce_the_same_program_count()
    {
        using var temp = new TempDataDirectory();
        var file = Path.Combine(temp.Path, "station.json");
        var template = Programs[0];
        foreach (var count in new[] { 4096, 4097 })
        {
            var programs = Enumerable.Range(0, count).Select(i => template with { Id = $"p{i}" }).ToArray();
            var entries = string.Join(',', programs.Select(p => $$$"""{"id":"{{{p.Id}}}","programDirectory":"check","smoke":{}}"""));
            File.WriteAllText(file, $$"""{"schemaVersion":2,"releaseLock":"release.json","programs":[{{entries}}]}""");
            var receipt = new StationReceiptV2(2, StationDeployment.CurrentRid, "test", new string('0', 64), programs, [], []);
            var json = JsonSerializer.Serialize(receipt, StationReceiptJson.Default.StationReceiptV2);
            StationReceipt Read()
            {
                return JsonSerializer.Deserialize(json, StationDeploymentJson.Default.StationReceipt)!;
            }

            if (count == 4096)
            {
                Assert.Equal(count, StationDeployment.ReadPrograms(file).Programs.Length);
                Assert.Equal(count, Read().Programs.Length);
            }
            else
            {
                _ = Assert.Throws<InvalidDataException>(() => StationDeployment.ReadPrograms(file));
                _ = Assert.Throws<InvalidDataException>(Read);
            }
        }
    }

    [Fact]
    public async Task Install_rejects_a_receipt_one_byte_above_the_runtime_limit_without_promotion()
    {
        using var temp = new TempDataDirectory();
        var root = Path.Combine(temp.Path, "stage");
        _ = await CreatePairAsync(root);
        var file = Path.Combine(root, StationDeployment.ReceiptName);
        File.AppendAllText(file, new string(' ', DocumentLimitBytes - (int)new FileInfo(file).Length));
        var installed = await StationDeployment.InstallAsync(root, Path.Combine(temp.Path, "good"));
        Assert.Equal(2, installed.Programs.Length);
        File.AppendAllText(file, " ");
        var destination = Path.Combine(temp.Path, "too-large");
        _ = await Assert.ThrowsAsync<InvalidDataException>(() => StationDeployment.VerifyAsync(root));
        _ = await Assert.ThrowsAsync<InvalidDataException>(() => StationDeployment.InstallAsync(root, destination));
        Assert.False(Directory.Exists(destination));
    }

    [Theory]
    [InlineData("dut", "HEALTH")]
    [InlineData("dut", "../other")]
    [InlineData("dut", "com1")]
    [InlineData("dut", "nul")]
    [InlineData("dut", "")]
    [InlineData("dut", "with space")]
    [InlineData("dut", "check. ")]
    public void Invalid_programs_are_rejected_before_release_access(string before, string after)
    {
        using var temp = new TempDataDirectory();
        var file = Path.Combine(temp.Path, "station.json");
        File.WriteAllText(file, Recipe.Replace($"\"{before}\"", $"\"{after}\"", StringComparison.Ordinal));
        _ = Assert.Throws<InvalidDataException>(() => StationDeployment.ReadPrograms(file));
    }

    [Theory]
    [InlineData("\"programId\":null,")]
    [InlineData("\"workspace\":null,")]
    [InlineData("\"smoke\":{},")]
    [InlineData("\"unknown\":true,")]
    [InlineData("\"programs\":[],")]
    [InlineData("\"schemaVersion\":1,")]
    public void Mixed_or_ambiguous_recipe_is_rejected(string insertion)
    {
        using var temp = new TempDataDirectory();
        var file = Path.Combine(temp.Path, "station.json");
        File.WriteAllText(file, Recipe.Insert(1, insertion));
        _ = Assert.Throws<JsonException>(() => StationDeployment.ReadPrograms(file));
    }

    [Theory]
    [InlineData("programId")]
    [InlineData("plan")]
    [InlineData("program")]
    [InlineData("smoke")]
    [InlineData("extra")]
    public void Reject_legacy_or_unknown_fields_in_v2_receipts(string key)
    {
        var v2 = new StationReceiptV2(2, StationDeployment.CurrentRid, "test", new string('0', 64), Programs, [], []);
        var json = JsonSerializer.Serialize(v2, StationReceiptJson.Default.StationReceiptV2);
        _ = Assert.Throws<JsonException>(() => JsonSerializer.Deserialize(json.Insert(1, $"\"{key}\":null,"),
            StationDeploymentJson.Default.StationReceipt));
    }

    [Theory]
    [InlineData("console", "same")]
    [InlineData("Console", "same")]
    [InlineData("console", "different")]
    public void A_shell_app_id_belongs_to_one_workspace(string secondId, string contents)
    {
        using var temp = new TempDataDirectory();
        var seed = Path.Combine(temp.Path, "seed");
        var first = Path.Combine(temp.Path, "first");
        var second = Path.Combine(temp.Path, "second");
        File.WriteAllText(Path.Combine(Directory.CreateDirectory(Path.Combine(first, "shell-apps", "console")).FullName, "app"), "same");
        File.WriteAllText(Path.Combine(Directory.CreateDirectory(Path.Combine(second, "shell-apps", secondId)).FullName, "app"), contents);
        StationDeployment.StageShellApp(first, seed, "shell-apps/console", default);
        var error = Assert.Throws<InvalidDataException>(() =>
            StationDeployment.StageShellApp(second, seed, "shell-apps/" + secondId, default));
        Assert.Contains("unique shell app ID", error.Message, StringComparison.Ordinal);
        Assert.Equal("same", File.ReadAllText(Assert.Single(DeploymentFiles.Tree(seed))));
    }

    [Theory]
    [InlineData("same")]
    [InlineData("changed-source")]
    [InlineData("changed-target")]
    public async Task Workspace_install_promotes_only_the_declared_bytes(string mode)
    {
        using var temp = new TempDataDirectory();
        var app = Directory.CreateDirectory(Path.Combine(temp.Path, "app")).FullName;
        var first = Path.Combine(app, "shared.txt");
        File.WriteAllText(first, "shared");
        foreach (var name in new[] { "first", "second" })
        {
            var archiveFile = Path.Combine(temp.Path, name + ".TapPackage");
            var installed = Directory.CreateDirectory(Path.Combine(temp.Path, name)).FullName;
            var metadata = Directory.CreateDirectory(Path.Combine(installed, "Packages", name)).FullName;
            File.WriteAllText(Path.Combine(installed, "Packages", ".changeId"), name);
            File.WriteAllText(Path.Combine(installed, ".lock"), "");
            File.WriteAllText(Path.Combine(metadata, "package.xml"), $"<Package Name='{name}' Version='1.0.0'/>");
            File.WriteAllText(Path.Combine(installed, "shared.txt"), "shared");
            File.WriteAllText(Path.Combine(installed, name + ".txt"), name);
            using (var archive = ZipFile.Open(archiveFile, ZipArchiveMode.Create))
            {
                foreach (var path in new[] { $"Packages/{name}/package.xml", "shared.txt", name + ".txt" })
                    _ = archive.CreateEntryFromFile(DeploymentFiles.Under(installed, path), path);
            }

            var manifest = await StationDeployment.CheckPackedFilesAsync(app, [archiveFile], default);
            if (name == "second" && mode != "same")
            {
                File.WriteAllText(Path.Combine(mode == "changed-source" ? installed : app, "shared.txt"), "different");
                _ = await Assert.ThrowsAsync<InvalidDataException>(() =>
                    StationDeployment.PublishPackedFilesAsync(installed, app, manifest, default));
                Assert.Equal("first", File.ReadAllText(Path.Combine(app, "first.txt")));
                return;
            }

            await StationDeployment.PublishPackedFilesAsync(installed, app, manifest, default);
        }

        Assert.Equal(["Packages/first/package.xml", "Packages/second/package.xml", "first.txt", "second.txt", "shared.txt"],
            DeploymentFiles.Tree(app).Select(path => DeploymentFiles.Relative(app, path)).Order(StringComparer.Ordinal));
        Assert.Equal("shared", File.ReadAllText(first));
    }

    [Theory]
    [InlineData("same-bytes")]
    [InlineData("conflict")]
    [InlineData("case-alias")]
    [InlineData("different-package")]
    public async Task Shared_workspace_outputs_are_checked_before_installation(string scenario)
    {
        using var temp = new TempDataDirectory();
        var app = Directory.CreateDirectory(Path.Combine(temp.Path, "app")).FullName;
        var shared = Path.Combine(app, "common.txt");
        File.WriteAllText(shared, "shared");
        var archives = new List<string>();
        foreach (var name in new[] { "first", "second" })
        {
            var path = Path.Combine(temp.Path, name + ".TapPackage");
            archives.Add(path);
            using var archive = ZipFile.Open(path, ZipArchiveMode.Create);
            using (var writer = new StreamWriter(archive.CreateEntry($"Packages/{name}/package.xml").Open()))
                writer.Write($"<Package Name=\"{name}\" Version=\"1.0.0\"/>");
            using (var writer = new StreamWriter(archive.CreateEntry(scenario == "case-alias" ? "Common.txt" : "common.txt").Open()))
                writer.Write(scenario == "conflict" ? "changed" : "shared");
            using (var writer = new StreamWriter(archive.CreateEntry("helper/data.json").Open()))
                writer.Write(name == "second" && scenario == "different-package" ? "changed" : "same");
        }
        Task Check()
        {
            return StationDeployment.CheckPackedFilesAsync(app, [.. archives], default);
        }

        if (scenario == "same-bytes") await Check();
        else _ = await Assert.ThrowsAsync<InvalidDataException>(Check);
        Assert.Equal("shared", File.ReadAllText(shared));
        _ = Assert.Single(DeploymentFiles.Tree(app));
    }

    [Theory]
    [InlineData("good")]
    [InlineData("wrong-path")]
    [InlineData("stale-sidecar")]
    [InlineData("missing-handoff")]
    [InlineData("extra-plan")]
    [InlineData("changed-bytes")]
    [InlineData("wrong-approval")]
    [InlineData("duplicate")]
    [InlineData("omitted-program")]
    [InlineData("omitted-pair")]
    [InlineData("extra-sidecar")]
    [InlineData("missing-capability")]
    [InlineData("nested-handoff")]
    [InlineData("swapped-sidecars")]
    public async Task Verify_every_program_before_promotion(string scenario)
    {
        using var temp = new TempDataDirectory();
        var root = Path.Combine(temp.Path, "stage");
        var app = Path.Combine(root, "app");
        var entries = new List<StationProgramReceipt>();
        foreach (var id in new[] { "health", "dut" })
        {
            var directory = Directory.CreateDirectory(Path.Combine(app, "Programs", id)).FullName;
            File.WriteAllText(Path.Combine(directory, id + ".TapPlan"), id);
            File.WriteAllText(Path.Combine(directory, id + ".program.json"), id == "dut" ? "{\"referenceRules\":[{}]}" : "{}");
            var plan = await StationDeployment.PrepareProgramAsync(app, id, default);
            entries.Add(StationDeployment.PinProgram(id, new StationSmoke(), DeploymentFiles.Relative(root, plan), Inventory(root)));
        }

        var dut = Path.Combine(app, "Programs", "dut");
        switch (scenario)
        {
            case "omitted-program": entries.RemoveAt(1); break;
            case "omitted-pair":
                entries.RemoveAt(1);
                File.Delete(Path.Combine(dut, "bench-program.json"));
                break;
            case "extra-sidecar": File.WriteAllText(Path.Combine(dut, "other.program.json"), "{}"); break;
            case "missing-capability":
                var handoff = Path.Combine(dut, "bench-program.json");
                var document = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(handoff))!.AsObject();
                Assert.True(document.Remove("requiredOperatorCapability"));
                File.WriteAllText(handoff, document.ToJsonString());
                break;
            case "nested-handoff":
                var extra = Directory.CreateDirectory(Path.Combine(dut, "extras")).FullName;
                File.Copy(Path.Combine(dut, "bench-program.json"), Path.Combine(extra, "bench-program.json"));
                break;
            case "swapped-sidecars":
                var health = Path.Combine(app, "Programs", "health", "health.program.json");
                var settings = Path.Combine(dut, "dut.program.json");
                var original = File.ReadAllBytes(health);
                File.Copy(settings, health, overwrite: true);
                File.WriteAllBytes(settings, original);
                break;
            case "wrong-path": entries[1] = entries[1] with { Plan = entries[0].Plan }; break;
            case "stale-sidecar": File.WriteAllText(Path.Combine(dut, "dut.program.json"), "{}"); break;
            case "missing-handoff": File.Delete(Path.Combine(dut, "bench-program.json")); break;
            case "extra-plan": File.WriteAllText(Path.Combine(dut, "rogue.TapPlan"), "extra"); break;
            case "wrong-approval": entries[1] = entries[1] with { Program = entries[0].Program }; break;
            case "duplicate": entries[1] = entries[0] with { Id = "HEALTH" }; break;
        }
        var files = Inventory(root);
        // Keep the independent inventory consistent to exercise handoff validation itself.
        if (scenario is "stale-sidecar" or "swapped-sidecars" or "missing-capability")
            entries = [.. entries.Select(item => StationDeployment.PinProgram(item.Id, item.Smoke, item.Plan, files))];
        var receipt = new StationReceiptV2(2, StationDeployment.CurrentRid, "test", new string('0', 64), [.. entries], [], files);
        DeploymentFiles.Write(Path.Combine(root, StationDeployment.ReceiptName), receipt, StationReceiptJson.Default.StationReceiptV2);
        if (scenario == "changed-bytes") File.AppendAllText(Path.Combine(dut, "dut.TapPlan"), "modified");
        var destination = Path.Combine(temp.Path, "station");
        if (scenario != "good")
        {
            _ = await Assert.ThrowsAsync<InvalidDataException>(() => StationDeployment.InstallAsync(root, destination));
            Assert.False(Directory.Exists(destination));
            return;
        }
        var installation = await StationDeployment.InstallAsync(root, destination);
        Assert.Equal(["health", "dut"], installation.Programs.Select(p => p.Id));
        var verified = await StationDeployment.VerifyAsync(destination);
        Assert.Equal(entries.Select(p => p.Plan), verified.Programs.Select(p => p.Plan));
        var actual = JsonSerializer.Serialize(verified, StationDeploymentJson.Default.StationReceipt);
        Assert.Equal(File.ReadAllText(Path.Combine(destination, StationDeployment.ReceiptName)), actual);
        var reopened = JsonSerializer.Deserialize(actual, StationDeploymentJson.Default.StationReceipt)!;
        Assert.Equal(entries.Select(p => p.Plan), reopened.Programs.Select(p => p.Plan));
    }

    [Theory]
    [InlineData("all")]
    [InlineData("omission")]
    [InlineData("different-hash")]
    [InlineData("duplicate-id")]
    [InlineData("mixed")]
    public async Task Policy_matches_each_installed_program_independently_of_order(string variant)
    {
        using var temp = new TempDataDirectory();
        var root = temp.Path;
        var app = Path.Combine(root, "app");
        var entries = await CreatePairAsync(root);
        var file = Path.Combine(root, StationDeployment.ReceiptName);
        if (variant == "mixed")
        {
            var mixed = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(file))!.AsObject();
            mixed["plan"] = entries[0].Plan;
            File.WriteAllText(file, mixed.ToJsonString());
        }
        using var fixture = PhysicalAdmissionFixture.Create(app, Path.Combine(root, entries[0].Plan),
            Path.Combine(root, entries[0].Program.SidecarPath));
        var context = PhysicalPolicyJsonContext.Default.MachinePolicyDocument;
        var policy = JsonSerializer.Deserialize(File.ReadAllBytes(fixture.PolicyPath), context)!;
        var approvals = entries.Select(item => new MachineProgramApproval
        {
            ProgramId = item.Id,
            PlanPath = item.Plan["app/".Length..],
            PlanSha256 = item.Program.PlanSha256,
            SidecarSha256 = item.Program.SidecarSha256,
        }).Reverse().ToList();
        if (variant == "omission") approvals.RemoveAt(0);
        if (variant == "duplicate-id") approvals[0] = approvals[1];
        if (variant == "different-hash") approvals[0] = approvals[0] with { PlanSha256 = new string('0', 64) };
        policy = policy with
        {
            OfflineLockSha256 = null,
            StationReceiptSha256 = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(file))),
            Programs = approvals,
        };
        File.WriteAllBytes(fixture.PolicyPath, JsonSerializer.SerializeToUtf8Bytes(policy, context));
        if (variant == "all")
            Assert.Equal(2, PhysicalAdmissionPolicy.LoadForTests(fixture.PolicyPath, app).Policy.Programs.Count);
        else
            _ = Assert.Throws<InvalidDataException>(() => PhysicalAdmissionPolicy.LoadForTests(fixture.PolicyPath, app));
    }

    internal static async Task<StationProgramReceipt[]> CreatePairAsync(string root)
    {
        var app = Path.Combine(root, "app");
        var entries = new List<StationProgramReceipt>();
        foreach (var id in new[] { "health", "dut" })
        {
            var directory = Directory.CreateDirectory(Path.Combine(app, "Programs", id)).FullName;
            File.WriteAllText(Path.Combine(directory, id + ".TapPlan"), id);
            File.WriteAllText(Path.Combine(directory, id + ".program.json"), "{}");
            var plan = await StationDeployment.PrepareProgramAsync(app, id, default);
            entries.Add(StationDeployment.PinProgram(id, new StationSmoke(), DeploymentFiles.Relative(root, plan), Inventory(root)));
        }
        var receipt = new StationReceiptV2(2, StationDeployment.CurrentRid, "test", new string('0', 64), [.. entries], [], Inventory(root));
        var file = Path.Combine(root, StationDeployment.ReceiptName);
        DeploymentFiles.Write(file, receipt, StationReceiptJson.Default.StationReceiptV2);
        return receipt.Programs;
    }

    private static StationFile[] Inventory(string root)
        => [.. DeploymentFiles.Tree(Path.Combine(root, "app")).Select(path => new StationFile(DeploymentFiles.Relative(root, path),
            Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(path))),
            OperatingSystem.IsWindows() ? null : (int)File.GetUnixFileMode(path) & 0x1FF)).OrderBy(f => f.Path, StringComparer.Ordinal)];

    private static StationProgramReceipt[] Programs =>
    [
        new("health", "app/Programs/health/health.TapPlan", new StationSmoke { DutSerial = string.Empty },
            new("health", "app/Programs/health/health.TapPlan", "", "", "", "", "")),
        new("dut", "app/Programs/dut/dut.TapPlan", new StationSmoke { DutSerial = "DUT-1" },
            new("dut", "app/Programs/dut/dut.TapPlan", "", "", "", "", "")),
    ];

    [Theory]
    [InlineData("app/Programs/dut/Assets/image.png", "app/Programs/dut/assets/other.png")]
    [InlineData("seed/plugins/Foo/a", "seed/plugins/foo/b")]
    [InlineData("seed/data", "seed/DATA/a.txt")]
    [InlineData("app/Programs/dut/meter", "app/Programs/dut/METER")]
    public void Reject_directory_aliases_in_either_order(string first, string second)
    {
        _ = Assert.Throws<InvalidDataException>(() => StationDeployment.CheckProgramInventory([], [first, second]));
        _ = Assert.Throws<InvalidDataException>(() => StationDeployment.CheckProgramInventory([], [second, first]));
    }

    [Fact]
    public void Version_one_keeps_its_exact_wire_shape()
    {
        const string legacy = """
            {
              "schemaVersion": 1,
              "rid": "win-x64",
              "release": "local",
              "releaseSha256": "abc",
              "plan": "app/Programs/check/check.TapPlan",
              "pluginDirectories": [],
              "smoke": null,
              "program": {
                "programId": "check",
                "planPath": "app/Programs/check/check.TapPlan",
                "planSha256": "abc",
                "sidecarPath": "app/Programs/check/check.program.json",
                "sidecarSha256": "def",
                "handoffPath": "app/Programs/check/bench-program.json",
                "handoffSha256": "ghi"
              },
              "files": []
            }
            """;
        var receipt = JsonSerializer.Deserialize(legacy, StationDeploymentJson.Default.StationReceipt)!;
        Assert.Equal("check", Assert.Single(receipt.Programs).Id);
        Assert.Equal(legacy.ReplaceLineEndings(), JsonSerializer.Serialize(receipt, StationDeploymentJson.Default.StationReceipt));
        Assert.Null(receipt.Smoke);
    }

    [Fact]
    public void Explicit_smoke_selection_must_resolve_completely_without_repetition()
    {
        _ = Assert.Throws<InvalidDataException>(() => StationDeployment.SelectPrograms(Programs, []));
        _ = Assert.Throws<InvalidDataException>(() => StationDeployment.SelectPrograms(Programs, ["health", "other"]));
        _ = Assert.Throws<InvalidDataException>(() => StationDeployment.SelectPrograms(Programs, ["HEALTH", "health"]));
    }

    [Theory]
    [InlineData("all")]
    [InlineData("subset")]
    [InlineData("failure")]
    [InlineData("timeout")]
    public async Task Smoke_uses_isolated_directories_and_records_failures_or_omissions(string mode)
    {
        using var temp = new TempDataDirectory();
        var root = Path.Combine(temp.Path, "evidence");
        var selected = StationDeployment.SelectPrograms(Programs, mode == "subset" ? ["DUT"] : null);
        var visited = new List<string>();
        Task<StationSmokeReceipt> Run(StationProgramReceipt entry, string folder)
        {
            Assert.Equal(Path.Combine(root, entry.Id), folder);
            Assert.False(Directory.Exists(folder));
            visited.Add(entry.Id);
            if (entry.Id == "dut" && mode == "failure") throw new IOException("DUT failed");
            if (entry.Id == "health" && mode == "timeout") throw new OperationCanceledException();
            _ = Directory.CreateDirectory(folder);
            File.WriteAllText(Path.Combine(folder, "status.pdf"), "report");
            return Task.FromResult(new StationSmokeReceipt(entry.Id + "-run", "Passed", 3, 2, ["status.pdf"]));
        }
        Task<StationSmokeReceipt> Execute()
        {
            return StationDeployment.SmokeBatchAsync(Programs, selected, root, Run, default);
        }

        var failed = mode is "failure" or "timeout";
        if (failed) _ = await Assert.ThrowsAsync<InvalidDataException>(Execute);
        else _ = await Execute();
        Assert.Equal(mode == "subset" ? ["dut"] : new[] { "health", "dut" }, visited);
        var path = Path.Combine(root, "smoke-receipt.json");
        var result = DeploymentFiles.Read(path, StationDeploymentJson.Default.StationSmokeReceipt);
        Assert.Equal(2, result.SchemaVersion);
        Assert.True(Guid.TryParseExact(result.BatchId, "N", out _));
        Assert.Empty(result.RunId);
        Assert.Equal(mode != "subset", result.Complete);
        Assert.Equal(failed ? "Failed" : mode == "subset" ? "Partial" : "Passed", result.Result);
        var json = File.ReadAllText(path);
        using var wire = JsonDocument.Parse(json);
        Assert.False(wire.RootElement.TryGetProperty("runId", out _));
        Assert.Equal(json, JsonSerializer.Serialize(result, StationDeploymentJson.Default.StationSmokeReceipt));
        _ = Assert.Throws<JsonException>(() => JsonSerializer.Deserialize(json, StationReceiptJson.Default.StationSmokeReceiptV1));
        Assert.Equal(["health", "dut"], result.Programs!.Select(item => item.Id));
        Assert.Equal(mode switch { "timeout" => "Failed", "subset" => "Omitted", _ => "Passed" }, result.Programs![0].Result);
        Assert.Equal(mode == "failure" ? "Failed" : "Passed", result.Programs[1].Result);
        Assert.Equal(mode is "subset" or "timeout" ? null : "health-run", result.Programs[0].RunId);
        Assert.Equal(mode == "failure" ? null : "dut-run", result.Programs[1].RunId);
        if (mode == "timeout") Assert.Equal("Smoke timed out.", result.Programs[0].Error);
        if (mode == "subset")
        {
            Assert.False(Directory.Exists(Path.Combine(root, "health")));
            _ = Assert.Throws<JsonException>(() => JsonSerializer.Deserialize(json.Replace("Partial", "Passed", StringComparison.Ordinal),
                StationDeploymentJson.Default.StationSmokeReceipt));
        }
        Assert.Equal(mode == "all" ? 6 : 3, result.Samples);
        Assert.Equal(mode == "all" ? 4 : 2, result.EvaluatedRows);
        Assert.All(result.Reports, report => Assert.True(File.Exists(DeploymentFiles.Under(root, report))));
        _ = await Assert.ThrowsAsync<IOException>(Execute);
    }

    [Theory]
    [InlineData("dut", -1, 0)]
    [InlineData("dut", 0, -1)]
    [InlineData("HEALTH", 0, 0)]
    [InlineData("", 0, 0)]
    [InlineData("../other", 0, 0)]
    [InlineData(null, 0, 0)]
    public void Smoke_batch_rejects_invalid_counts_or_program_ids(string? secondId, int samples, int rows)
    {
        var batch = new StationSmokeReceiptV2(2, Guid.NewGuid().ToString("N"), true, "Passed", samples, rows, [],
            [new("health", "Passed", "health-run", null), new(secondId!, "Passed", "dut-run", null)]);
        var json = JsonSerializer.Serialize(batch, StationReceiptJson.Default.StationSmokeReceiptV2);
        _ = Assert.Throws<JsonException>(() => JsonSerializer.Deserialize(json, StationDeploymentJson.Default.StationSmokeReceipt));
    }

    [Theory]
    [InlineData("Passed", null, null)]
    [InlineData("Passed", "../other", null)]
    [InlineData("Passed", "dut-run", "failure")]
    [InlineData("Omitted", "dut-run", null)]
    [InlineData("Omitted", null, "failure")]
    [InlineData("Failed", "../other", "failure")]
    public void Batch_outcomes_must_match_their_child_evidence(string result, string? runId, string? error)
    {
        var batch = StationSmokeReceipt.Batch(Guid.NewGuid().ToString("N"),
            [new("health", "Passed", "health-run", null), new("dut", result, runId, error)], 2, 1, []);
        var json = JsonSerializer.Serialize(batch, StationDeploymentJson.Default.StationSmokeReceipt);
        _ = Assert.Throws<JsonException>(() => JsonSerializer.Deserialize(json, StationDeploymentJson.Default.StationSmokeReceipt));
    }

    [Theory]
    [InlineData(int.MaxValue, 1, false)]
    [InlineData(1, int.MaxValue, false)]
    [InlineData(1, 1, true)]
    [InlineData(int.MaxValue - 2, int.MaxValue - 4, false)]
    public async Task Batch_totals_include_only_fully_accepted_programs(int samples, int rows, bool missingReport)
    {
        using var temp = new TempDataDirectory();
        var root = Path.Combine(temp.Path, "evidence");
        StationProgramReceipt[] entries = [.. Programs, Programs[0] with { Id = "last" }];
        var selected = StationDeployment.SelectPrograms(entries, null);
        Task<StationSmokeReceipt> Run(StationProgramReceipt entry, string folder)
        {
            _ = Directory.CreateDirectory(folder);
            File.WriteAllText(Path.Combine(folder, "status.pdf"), "report");
            var middle = entry.Id == "dut";
            return Task.FromResult(new StationSmokeReceipt(entry.Id + "-run", "Passed",
                middle ? samples : 1, middle ? rows : 2, [middle && missingReport ? null! : "status.pdf"]));
        }

        var execution = StationDeployment.SmokeBatchAsync(entries, selected, root, Run, default);
        var valid = samples == int.MaxValue - 2;
        if (valid) _ = await execution;
        else _ = await Assert.ThrowsAsync<InvalidDataException>(() => execution);
        var batch = DeploymentFiles.Read(Path.Combine(root, "smoke-receipt.json"), StationDeploymentJson.Default.StationSmokeReceipt);
        Assert.Equal(valid ? "Passed" : "Failed", batch.Result);
        Assert.True(batch.Complete);
        Assert.Equal(valid ? int.MaxValue : 2, batch.Samples);
        Assert.Equal(valid ? int.MaxValue : 4, batch.EvaluatedRows);
        Assert.Equal(["Passed", batch.Result, "Passed"], batch.Programs!.Select(item => item.Result));
        Assert.Equal("dut-run", batch.Programs![1].RunId);
        Assert.Equal(entries.Where(item => valid || item.Id != "dut").Select(item => item.Id + "/status.pdf"), batch.Reports);
    }

    [Fact]
    public void Single_smoke_receipts_keep_the_original_wire_shape()
    {
        const string legacy = """
            {
              "runId": "dut-run",
              "result": "Passed",
              "samples": 3,
              "evaluatedRows": 2,
              "reports": []
            }
            """;
        var receipt = JsonSerializer.Deserialize(legacy, StationDeploymentJson.Default.StationSmokeReceipt)!;
        Assert.Equal(1, receipt.SchemaVersion);
        Assert.Null(receipt.BatchId);
        Assert.Null(receipt.Programs);
        Assert.Equal("dut-run", receipt.RunId);
        Assert.Equal(legacy.ReplaceLineEndings(), JsonSerializer.Serialize(receipt, StationDeploymentJson.Default.StationSmokeReceipt));
    }

    [Theory]
    [InlineData("return", "dut-run")]
    [InlineData("nonzero", "dut-run")]
    [InlineData("invalid", null)]
    [InlineData("truncated", null)]
    [InlineData("oversized", null)]
    public async Task Failed_subset_retains_an_available_child_run_and_bounds_the_error(string mode, string? expectedId)
    {
        using var temp = new TempDataDirectory();
        var root = Path.Combine(temp.Path, "evidence");
        var selected = StationDeployment.SelectPrograms(Programs, ["dut"]);
        Task<StationSmokeReceipt> Run(StationProgramReceipt entry, string folder)
        {
            var child = new StationSmokeReceipt(mode == "invalid" ? "../other" : entry.Id + "-run", "Failed", 4, 3, []);
            if (mode == "return") return Task.FromResult(child);
            _ = Directory.CreateDirectory(folder);
            var path = Path.Combine(folder, "smoke-receipt.json");
            if (mode == "truncated")
            {
                File.WriteAllText(path, "{");
            }
            else if (mode == "oversized")
            {
                DeploymentFiles.Write(path, child, StationDeploymentJson.Default.StationSmokeReceipt);
                File.AppendAllText(path, new string(' ', DocumentLimitBytes));
            }
            else
            {
                DeploymentFiles.Write(path, child, StationDeploymentJson.Default.StationSmokeReceipt);
            }
            throw new IOException("HardwareTest exited with 1." + new string('x', 4096));
        }

        _ = await Assert.ThrowsAsync<InvalidDataException>(() => StationDeployment.SmokeBatchAsync(Programs, selected, root, Run, default));
        var batch = DeploymentFiles.Read(Path.Combine(root, "smoke-receipt.json"), StationDeploymentJson.Default.StationSmokeReceipt);
        Assert.False(batch.Complete);
        Assert.Equal("Failed", batch.Result);
        Assert.Equal(0, batch.Samples);
        Assert.Equal(0, batch.EvaluatedRows);
        Assert.Equal("Omitted", batch.Programs![0].Result);
        var failed = batch.Programs[1];
        Assert.Equal("Failed", failed.Result);
        Assert.Equal(expectedId, failed.RunId);
        Assert.InRange(failed.Error!.Length, 1, 1024);
        if (mode != "return") Assert.StartsWith("HardwareTest exited with 1.", failed.Error, StringComparison.Ordinal);
    }
}
