using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using HardwareTest.Deployment;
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
