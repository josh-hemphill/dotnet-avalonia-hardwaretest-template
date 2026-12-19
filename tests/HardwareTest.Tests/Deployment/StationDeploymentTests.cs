using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using HardwareTest.Core.Settings;
using HardwareTest.Deployment;
using HardwareTest.Examples.AdvancedProcedure;
using HardwareTest.Tests.Fixtures;
using Xunit;

namespace HardwareTest.Tests.Deployment;

public sealed class StationDeploymentTests
{
    [Fact]
    public void Minimal_recipe_keeps_defaults_when_optional_fields_are_omitted()
    {
        var recipe = JsonSerializer.Deserialize("""
            {"schemaVersion":1,"releaseLock":"pin.json","programId":"bench","workspace":"workspace","smoke":{}}
            """, StationDeploymentJson.Default.StationRecipe)!;
        Assert.Equal(".", recipe.ArchiveDirectory);
        Assert.Empty(recipe.PluginFiles);
        Assert.Empty(recipe.WorkspacePackages);
        Assert.Empty(recipe.WorkspacePackageLocks);
        Assert.Empty(recipe.Artifacts);
        Assert.Empty(recipe.Smoke!.Slots);
        Assert.Equal(90, recipe.Smoke.TimeoutSeconds);
        Assert.Equal(["status"], recipe.Smoke.Reports);
    }

    [Fact]
    public void Product_inventory_preserves_nested_files_and_rejects_host_aliases_and_metadata_collisions()
    {
        using var temp = new TempDataDirectory();
        var plugin = typeof(SerialDutPort).Assembly;
        var identity = new StationProductPlugin("Device", plugin.GetName().Name!);
        File.Copy(plugin.Location, Path.Combine(temp.Path, "product.dll"));
        File.Copy(typeof(AppSettings).Assembly.Location, Path.Combine(temp.Path, "alias.dll"));
        File.WriteAllText(Path.Combine(temp.Path, "calibration.json"), "{}");
        var recipe = new StationRecipe
        {
            SchemaVersion = 1, ReleaseLock = "pin.json", ProgramId = "device", ProductPlugin = identity,
            PluginFiles = [new("product.dll", $"Device/{identity.Assembly}.dll"), new("calibration.json", "Device/data/calibration.json")],
        };
        var captured = StationProductPluginFiles.Capture(temp.Path, recipe, identity, StationDeployment.CurrentRid);
        Assert.Contains(captured, file => file.Destination == "Device/data/calibration.json" && file.Bytes.AsSpan().SequenceEqual("{}"u8));

        var alias = recipe with { PluginFiles = [.. recipe.PluginFiles, new("alias.dll", "Device/helper.dll")] };
        Assert.Contains("assembly identity", Assert.Throws<InvalidDataException>(() =>
            StationProductPluginFiles.Capture(temp.Path, alias, identity, StationDeployment.CurrentRid)).Message);
        Assert.Contains("owned by the application", Assert.Throws<InvalidDataException>(() =>
            StationProductPluginFiles.Capture(temp.Path, recipe, identity with { Assembly = "HardwareTest.Core" }, StationDeployment.CurrentRid)).Message);
        var reserved = recipe with { PluginFiles = [.. recipe.PluginFiles, new("calibration.json", "Device/package.XML")] };
        Assert.Contains("portable product plugin destination", Assert.Throws<InvalidDataException>(() =>
            StationProductPluginFiles.Capture(temp.Path, reserved, identity, StationDeployment.CurrentRid)).Message);
    }

    [Fact]
    public async Task Effective_serial_seed_is_validated_and_recipe_can_replace_or_clear_it()
    {
        using var temp = new TempDataDirectory();
        var seed = Path.Combine(temp.Path, "settings.json");
        var recipe = new StationRecipe { SchemaVersion = 1, ReleaseLock = "pin.json", ProgramId = "bench", StationSettings = "settings.json" };
        const string original = """
            {"schemaVersion":1,"useMockVisa":false,"serialEndpoints":[{"slot":"DUT","address":"COM3"}]}
            """;
        await File.WriteAllTextAsync(seed, original);
        var inherited = Path.Combine(temp.Path, "inherited");
        await StationDeployment.StageSettingsAsync(recipe, temp.Path, inherited, CancellationToken.None);
        Assert.Equal(original, await File.ReadAllTextAsync(Path.Combine(inherited, "seed", "settings.json")));

        var overridden = Path.Combine(temp.Path, "overridden");
        await StationDeployment.StageSettingsAsync(recipe with { SerialEndpoints = [new("Fixture", "com7", 9600, 500)] },
            temp.Path, overridden, CancellationToken.None);
        using var configured = JsonDocument.Parse(await File.ReadAllTextAsync(Path.Combine(overridden, "seed", "settings.json")));
        Assert.False(configured.RootElement.GetProperty("useMockVisa").GetBoolean());
        var endpoint = Assert.Single(configured.RootElement.GetProperty("serialEndpoints").EnumerateArray());
        Assert.Equal("COM7", endpoint.GetProperty("address").GetString());

        var cleared = Path.Combine(temp.Path, "cleared");
        await StationDeployment.StageSettingsAsync(recipe with { SerialEndpoints = [] }, temp.Path, cleared, CancellationToken.None);
        using var clearedSeed = JsonDocument.Parse(await File.ReadAllTextAsync(Path.Combine(cleared, "seed", "settings.json")));
        Assert.Equal(0, clearedSeed.RootElement.GetProperty("serialEndpoints").GetArrayLength());

        await File.WriteAllTextAsync(seed, original.Replace("\"DUT\"", "\" \"", StringComparison.Ordinal));
        var invalid = Path.Combine(temp.Path, "invalid");
        _ = await Assert.ThrowsAsync<InvalidDataException>(() => StationDeployment.StageSettingsAsync(recipe with { ReportPlotPolicy = new() },
            temp.Path, invalid, CancellationToken.None));
        Assert.False(Directory.Exists(invalid));
    }

    [Theory]
    [InlineData("Other Device", "1.0.0")]
    [InlineData("Device", "1.1.0")]
    public async Task Workspace_lock_rejects_an_archive_with_a_valid_checksum_and_a_different_identity(string name, string version)
    {
        using var temp = new TempDataDirectory();
        const string source = "device.TapPackage";
        var archivePath = Path.Combine(temp.Path, source);
        using (var archive = ZipFile.Open(archivePath, ZipArchiveMode.Create))
        using (var metadata = new StreamWriter(archive.CreateEntry("package.xml").Open()))
            metadata.Write("<Package Name=\"Device\" Version=\"1.0.0\" />");

        var digest = Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(archivePath)));
        var pin = new StationWorkspacePackageLock(1, StationDeployment.CurrentRid, [new(name, version, source, digest)]);
        var lockPath = Path.Combine(temp.Path, StationWorkspacePackages.LockFileName);
        File.WriteAllText(lockPath, JsonSerializer.Serialize(pin, StationDeploymentJson.Default.StationWorkspacePackageLock));

        var failure = await Assert.ThrowsAsync<InvalidDataException>(() => StationWorkspacePackages.StageLockedAsync(
            lockPath, Path.Combine(temp.Path, "stage"), StationDeployment.CurrentRid));
        Assert.Contains("identity differs from its pin", failure.Message);
    }

    [Fact]
    public async Task Recipe_parses_typed_native_GPIB_and_rejects_duplicate_routes_before_extraction()
    {
        using var temp = new TempDataDirectory();
        var path = Path.Combine(temp.Path, "recipe.json");
        const string json = """
            {
              "schemaVersion":1,"releaseLock":"missing.json","programId":"bench","programDirectory":"program",
              "nativeGpibEndpoints":[
                {"address":"GPIB0::7::2::INSTR","requireTrailingLineFeed":true,"driverId":"keysight.hp3585b","commissioning":"QualifiedNativeTraceNormalModeConfirmed","sweepTimeoutMilliseconds":75000,"ungatedZeroSpanNormalModeConfirmed":false},
                {"address":"GPIB0::7::2::INSTR"}
              ]
            }
            """;
        File.WriteAllText(path, json);
        var recipe = JsonSerializer.Deserialize(json, StationDeploymentJson.Default.StationRecipe)!;
        Assert.Equal(new StationNativeGpibEndpoint("GPIB0::7::2::INSTR", RequireTrailingLineFeed: true,
            DriverId: "keysight.hp3585b", Commissioning: "QualifiedNativeTraceNormalModeConfirmed",
            SweepTimeoutMilliseconds: 75_000, UngatedZeroSpanNormalModeConfirmed: false), recipe.NativeGpibEndpoints![0]);
        var output = Path.Combine(temp.Path, "payload");
        var failure = await Assert.ThrowsAsync<InvalidDataException>(() => new StationDeployment(path).AssembleAsync(output));
        Assert.Contains("configured more than once", failure.Message);
        Assert.False(Directory.Exists(output));
    }

    [Fact]
    public async Task Installation_copies_locked_payload_and_seed_without_inheriting_station_data()
    {
        using var temp = new TempDataDirectory();
        var payload = Path.Combine(temp.Path, "payload");
        var station = Path.Combine(temp.Path, "station");
        var next = Path.Combine(temp.Path, "next");
        CreatePayload(payload);
        _ = await StationDeployment.InstallAsync(payload, station);
        Assert.True(File.Exists(Path.Combine(station, "data", "settings.json")));
        Assert.True(File.Exists(Path.Combine(station, "data", "plugins", "example", "example.dll")));
        File.WriteAllText(Path.Combine(station, "data", "prior-run.json"), "{}");
        File.WriteAllText(Path.Combine(station, "app", ".opentap_recent_logs"), "session log index");
        var logs = Directory.CreateDirectory(Path.Combine(station, "app", "SessionLogs")).FullName;
        File.WriteAllText(Path.Combine(logs, "Latest.txt"), "runtime session logs");
        _ = await StationDeployment.InstallAsync(station, next);
        Assert.False(File.Exists(Path.Combine(next, "data", "prior-run.json")));
        Assert.False(Directory.Exists(Path.Combine(next, "app", "SessionLogs")));
        _ = await Assert.ThrowsAsync<IOException>(() => StationDeployment.InstallAsync(payload, station));
        Assert.True(File.Exists(Path.Combine(station, "data", "prior-run.json")));
    }

    [Fact]
    public async Task Verification_detects_nonlog_files_in_the_OpenTap_log_directory()
    {
        using var temp = new TempDataDirectory();
        var payload = Path.Combine(temp.Path, "payload");
        CreatePayload(payload);
        File.WriteAllText(Path.Combine(Directory.CreateDirectory(Path.Combine(payload, "app", "SessionLogs")).FullName, "code.dll"), "unexpected");
        _ = await Assert.ThrowsAsync<InvalidDataException>(() => StationDeployment.VerifyAsync(payload));
    }

    [Fact]
    public async Task Verification_rejects_changes_to_the_installed_plugin()
    {
        using var temp = new TempDataDirectory();
        var payload = Path.Combine(temp.Path, "payload");
        var station = Path.Combine(temp.Path, "station");
        CreatePayload(payload);
        _ = await StationDeployment.InstallAsync(payload, station);
        File.AppendAllText(Path.Combine(station, "data", "plugins", "example", "example.dll"), "tampered");
        var failure = await Assert.ThrowsAsync<InvalidDataException>(() => StationDeployment.VerifyAsync(station));
        Assert.Contains("Installed plugin differs", failure.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Verification_and_verified_launch_reject_installed_plugin_mode_drift()
    {
        if (OperatingSystem.IsWindows()) return;
        using var temp = new TempDataDirectory();
        var payload = Path.Combine(temp.Path, "payload");
        var station = Path.Combine(temp.Path, "station");
        CreatePayload(payload);
        _ = await StationDeployment.InstallAsync(payload, station);
        var helper = Path.Combine(station, "data", "plugins", "example", "example.dll");
        File.SetUnixFileMode(helper, File.GetUnixFileMode(helper) ^ UnixFileMode.UserExecute);

        var failure = await Assert.ThrowsAsync<InvalidDataException>(() => StationDeployment.VerifyAsync(station));
        Assert.Contains("Installed plugin permissions differ", failure.Message, StringComparison.Ordinal);
        _ = await Assert.ThrowsAsync<InvalidDataException>(() => StationDeployment.LaunchAsync(station));
    }

    [Fact]
    public async Task Assembly_with_the_wrong_archive_digest_does_not_publish_a_payload()
    {
        using var temp = new TempDataDirectory();
        var recipe = Path.Combine(temp.Path, "recipe.json");
        var output = Path.Combine(temp.Path, "payload");
        File.WriteAllText(recipe, """
            {"schemaVersion":1,"releaseLock":"pin.json","programId":"bench","programDirectory":"program"}
            """);
        File.WriteAllText(Path.Combine(temp.Path, "pin.json"), $$"""
            {"assets":[{"rid":"{{StationDeployment.CurrentRid}}","file":"archive","sha256":"{{new string('0', 64)}}"}]}
            """);
        File.WriteAllText(Path.Combine(temp.Path, "archive"), "not a release archive");
        var failure = await Assert.ThrowsAsync<InvalidDataException>(() => new StationDeployment(recipe).AssembleAsync(output));
        Assert.Contains("SHA-256", failure.Message, StringComparison.Ordinal);
        Assert.False(Directory.Exists(output));
    }

    [Fact]
    public async Task Assembly_with_a_local_lock_reads_the_archive_beside_the_lock()
    {
        using var temp = new TempDataDirectory();
        var recipe = Path.Combine(temp.Path, "recipe.json");
        File.WriteAllText(recipe, """
            {"schemaVersion":1,"releaseLock":"unused.json","archiveDirectory":"unused","programId":"bench","programDirectory":"program"}
            """);
        var kit = Directory.CreateDirectory(Path.Combine(temp.Path, "kit")).FullName;
        var pin = Path.Combine(kit, "hardwaretest-release.json");
        File.WriteAllText(pin, $$"""
            {"assets":[{"rid":"{{StationDeployment.CurrentRid}}","file":"archive","sha256":"{{new string('0', 64)}}"}]}
            """);
        File.WriteAllText(Path.Combine(kit, "archive"), "tampered");
        var payload = Path.Combine(temp.Path, "payload");
        var failure = await Assert.ThrowsAsync<InvalidDataException>(() => new StationDeployment(recipe).AssembleFromLocalReleaseAsync(payload, pin));
        Assert.Contains("SHA-256", failure.Message, StringComparison.Ordinal);
        Assert.False(Directory.Exists(payload));
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("malformed")]
    [InlineData("mismatched")]
    public async Task Artifact_verification_rejects_unapproved_inputs_before_starting_the_adapter(string approvalCase)
    {
        using var temp = new TempDataDirectory();
        var calls = Path.Combine(temp.Path, "adapter-calls.txt");
        var fixture = CreateArtifactFixture(temp.Path, CountingAdapter(calls));
        var approvedSha256 = approvalCase switch
        {
            "missing" => null,
            "malformed" => "not-a-sha256",
            _ => new string('0', 64),
        };

        var failure = await Assert.ThrowsAsync<InvalidDataException>(() => new StationDeployment(fixture.Recipe).VerifyArtifactAsync(
            "kit", fixture.Payload, fixture.ArtifactDirectory, approvedSha256!));

        Assert.Contains("approved", failure.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(0, AdapterCalls(calls));
    }

    [Fact]
    public async Task Artifact_verification_cli_rejects_the_old_command_without_an_approved_digest()
    {
        using var output = new StringWriter();
        using var error = new StringWriter();

        var code = await global::DeploymentCli.RunAsync(
            ["verify-artifact", "recipe.json", "kit", "payload", "artifacts"], output, error);

        Assert.Equal(2, code);
        Assert.Contains("<approved-sha256>", output.ToString(), StringComparison.Ordinal);
        Assert.Equal(string.Empty, error.ToString());
    }

    [Fact]
    public async Task Artifact_verification_starts_the_adapter_once_for_an_approved_digest()
    {
        using var temp = new TempDataDirectory();
        var calls = Path.Combine(temp.Path, "adapter-calls.txt");
        var fixture = CreateArtifactFixture(temp.Path, CountingAdapter(calls));

        var receipt = await new StationDeployment(fixture.Recipe).VerifyArtifactAsync(
            "kit", fixture.Payload, fixture.ArtifactDirectory, fixture.ArtifactSha256);

        Assert.Equal(fixture.ArtifactSha256, receipt.Sha256);
        Assert.True(receipt.VerifiedAt > DateTimeOffset.UnixEpoch);
        Assert.Equal(1, AdapterCalls(calls));
    }

    [Fact]
    public async Task Artifact_verification_rejects_a_changed_payload_receipt_before_starting_the_adapter()
    {
        using var temp = new TempDataDirectory();
        var calls = Path.Combine(temp.Path, "adapter-calls.txt");
        var fixture = CreateArtifactFixture(temp.Path, CountingAdapter(calls));
        File.AppendAllText(Path.Combine(fixture.Payload, StationDeployment.ReceiptName), "\n");

        var failure = await Assert.ThrowsAsync<InvalidDataException>(() => new StationDeployment(fixture.Recipe).VerifyArtifactAsync(
            "kit", fixture.Payload, fixture.ArtifactDirectory, fixture.ArtifactSha256));

        Assert.Contains("station receipt differs", failure.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(0, AdapterCalls(calls));
    }

    [Fact]
    public async Task Artifact_verification_rechecks_the_payload_receipt_after_the_adapter()
    {
        using var temp = new TempDataDirectory();
        var calls = Path.Combine(temp.Path, "adapter-calls.txt");
        var receiptPath = Path.Combine(temp.Path, "payload", StationDeployment.ReceiptName);
        var fixture = CreateArtifactFixture(temp.Path, PayloadReceiptMutatingAdapter(calls, receiptPath));

        var failure = await Assert.ThrowsAsync<InvalidDataException>(() => new StationDeployment(fixture.Recipe).VerifyArtifactAsync(
            "kit", fixture.Payload, fixture.ArtifactDirectory, fixture.ArtifactSha256));

        Assert.Contains("station receipt differs", failure.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(1, AdapterCalls(calls));
    }

    [Fact]
    public async Task Artifact_verification_uses_the_approved_snapshot_when_the_supplied_source_changes()
    {
        using var temp = new TempDataDirectory();
        var calls = Path.Combine(temp.Path, "adapter-calls.txt");
        var supplied = Path.Combine(temp.Path, "artifacts", "kit.zip");
        var captured = Path.Combine(temp.Path, "adapter-input.zip");
        var fixture = CreateArtifactFixture(temp.Path, SnapshotAdapter(calls, supplied, captured));
        var approvedBytes = File.ReadAllBytes(supplied);

        var receipt = await new StationDeployment(fixture.Recipe).VerifyArtifactAsync(
            "kit", fixture.Payload, fixture.ArtifactDirectory, fixture.ArtifactSha256);

        Assert.Equal(fixture.ArtifactSha256, receipt.Sha256);
        Assert.StartsWith("tampered", File.ReadAllText(supplied), StringComparison.Ordinal);
        Assert.True(approvedBytes.AsSpan().SequenceEqual(File.ReadAllBytes(captured)));
        Assert.Equal(1, AdapterCalls(calls));
    }

    [Fact]
    public async Task Trusted_artifact_build_round_trips_through_independent_verification()
    {
        using var temp = new TempDataDirectory();
        var source = Path.Combine(temp.Path, "trusted-kit.zip");
        var buildCalls = Path.Combine(temp.Path, "build-calls.txt");
        var verifyCalls = Path.Combine(temp.Path, "verify-calls.txt");
        File.WriteAllText(source, "trusted artifact bytes");
        var recipe = WriteArtifactRecipe(temp.Path, CopyingAdapter(source, buildCalls), CountingAdapter(verifyCalls));
        var payload = Path.Combine(temp.Path, "payload");
        var output = Path.Combine(temp.Path, "artifacts");
        CreatePayload(payload);

        var deployment = new StationDeployment(recipe);
        var built = await deployment.BuildArtifactAsync("kit", payload, output);
        var verified = await deployment.VerifyArtifactAsync("kit", payload, output, built.Sha256);

        Assert.Equal(built.Sha256, verified.Sha256);
        Assert.Equal(Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(Path.Combine(output, "kit.zip")))), built.Sha256);
        Assert.Equal(1, AdapterCalls(buildCalls));
        Assert.Equal(2, AdapterCalls(verifyCalls));
    }

    private static (string Recipe, string Payload, string ArtifactDirectory, string ArtifactSha256) CreateArtifactFixture(
        string root, StationCommand verifier)
    {
        var payload = Path.Combine(root, "payload");
        CreatePayload(payload);
        var artifactDirectory = Directory.CreateDirectory(Path.Combine(root, "artifacts")).FullName;
        var artifactPath = Path.Combine(artifactDirectory, "kit.zip");
        File.WriteAllText(artifactPath, "artifact bytes");
        var artifactSha256 = Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(artifactPath)));
        var stationReceiptSha256 = Convert.ToHexStringLower(SHA256.HashData(
            File.ReadAllBytes(Path.Combine(payload, StationDeployment.ReceiptName))));
        var artifactReceipt = new StationArtifactReceipt("kit", StationArtifactKind.Installer, "kit.zip", artifactSha256,
            stationReceiptSha256, DateTimeOffset.UnixEpoch);
        File.WriteAllText(Path.Combine(artifactDirectory, "artifact-receipt.json"),
            JsonSerializer.Serialize(artifactReceipt, StationDeploymentJson.Default.StationArtifactReceipt));
        var recipe = WriteArtifactRecipe(root, verifier, verifier);
        return (recipe, payload, artifactDirectory, artifactSha256);
    }

    private static string WriteArtifactRecipe(string root, StationCommand builder, StationCommand verifier)
    {
        var recipe = Path.Combine(root, "recipe.json");
        var recipeDocument = new StationRecipe
        {
            SchemaVersion = 1,
            ReleaseLock = "unused.json",
            ProgramId = "bench",
            ProgramDirectory = "program",
            Artifacts = [new("kit", StationArtifactKind.Installer, "kit.zip", builder, verifier)],
        };
        File.WriteAllText(recipe, JsonSerializer.Serialize(recipeDocument, StationDeploymentJson.Default.StationRecipe));
        return recipe;
    }

    private static StationCommand WindowsTestAdapter(string calls, string script, params string[] arguments)
    {
        // A script file keeps each fixture path a separate argument even when it contains spaces.
        var path = calls + ".ps1";
        File.WriteAllText(path, "$ErrorActionPreference = 'Stop'\r\n" + script);
        return new StationCommand("pwsh.exe", ["-NoProfile", "-NonInteractive", "-File", path, calls, .. arguments]);
    }

    private static StationCommand CountingAdapter(string calls) => OperatingSystem.IsWindows()
        ? WindowsTestAdapter(calls, "[IO.File]::AppendAllText($args[0], 'call' + [Environment]::NewLine); ")
        : new("/bin/sh", ["-c", "printf 'call\\n' >> \"$1\"", "adapter", calls]);

    private static StationCommand CopyingAdapter(string source, string calls) => OperatingSystem.IsWindows()
        ? WindowsTestAdapter(calls, "[IO.File]::AppendAllText($args[0], 'call' + [Environment]::NewLine); [IO.File]::Copy($args[1],$args[2],$true)", source, "{artifact}")
        : new("/bin/sh", ["-c", "cp \"$1\" \"$2\" && printf 'call\\n' >> \"$3\"", "adapter", source, "{artifact}", calls]);

    private static StationCommand PayloadReceiptMutatingAdapter(string calls, string receipt) => OperatingSystem.IsWindows()
        ? WindowsTestAdapter(calls, "[IO.File]::AppendAllText($args[0], 'call' + [Environment]::NewLine); [IO.File]::WriteAllText($args[1],'tampered')", receipt)
        : new("/bin/sh", ["-c", "printf 'call\\n' >> \"$1\" && printf tampered > \"$2\"", "adapter", calls, receipt]);

    private static StationCommand SnapshotAdapter(string calls, string supplied, string captured) => OperatingSystem.IsWindows()
        ? WindowsTestAdapter(calls, "[IO.File]::AppendAllText($args[0], 'call' + [Environment]::NewLine); [IO.File]::WriteAllText($args[1],'tampered'); [IO.File]::Copy($args[2],$args[3],$true)", supplied, "{artifact}", captured)
        : new("/bin/sh", ["-c", "printf 'call\\n' >> \"$1\" && printf tampered > \"$2\" && cp \"$3\" \"$4\"",
            "adapter", calls, supplied, "{artifact}", captured]);

    private static int AdapterCalls(string path)
    {
        return File.Exists(path) ? File.ReadLines(path).Count() : 0;
    }

    private static void CreatePayload(string root)
    {
        const string plan = "app/Programs/example.TapPlan";
        var inventory = new[] { plan, "seed/plugins/example/example.dll", "seed/settings.json" }.Select(name =>
        {
            var path = Path.Combine(root, name);
            _ = Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, "{}");
            var mode = OperatingSystem.IsWindows() ? (int?)null : (int)File.GetUnixFileMode(path) & 0x1FF;
            return new StationFile(name, Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(path))), mode);
        }).ToArray();
        var receipt = new StationReceipt(1, StationDeployment.CurrentRid, "fixture", new string('0', 64), plan, ["plugins/example"], null, inventory);
        File.WriteAllText(Path.Combine(root, StationDeployment.ReceiptName), JsonSerializer.Serialize(receipt, StationDeploymentJson.Default.StationReceipt));
    }
}
