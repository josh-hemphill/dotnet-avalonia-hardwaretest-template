using System.Text.Json;
using HardwareTest.Core.Hardware;
using HardwareTest.Core.Serialization;
using HardwareTest.Core.Settings;
using HardwareTest.Deployment;
using HardwareTest.OpenTap.Host;
using HardwareTest.OpenTap.Host.Worker;
using HardwareTest.Tests.Fixtures;
using Xunit;

namespace HardwareTest.Tests.OpenTap;

[Collection("OpenTapSerial")]
public sealed class StationIdentityTests
{
    public StationIdentityTests() => _ = PublishedLibraryMetadataFixture.Assembly;

    [Theory]
    [InlineData("LegacySeparateCalls", false)]
    [InlineData("OwnedWorkflows", false)]
    [InlineData("OwnedWorkflows", true)]
    public async Task Explicit_query_is_worker_only_holds_bench_and_does_not_execute_or_replace_the_loaded_plan(string policy, bool withInputs)
    {
        using var temp = new TempDataDirectory();
        var source = Path.Combine(AppContext.BaseDirectory, "native-scenarios");
        var (_, programs) = StationDeployment.ReadPrograms(Path.Combine(source, "station.json"));
        await StationDeployment.StageSettingsAsync(programs[0], source, temp.Path, default);
        var seed = Path.Combine(temp.Path, "seed");
        var settings = JsonSerializer.Deserialize(File.ReadAllBytes(Path.Combine(seed, "settings.json")), AppJsonContext.Default.AppSettings)!;
        settings.DataDirectory = seed;
        var path = Path.Combine(temp.Path, programs[0].ProgramId + ".TapPlan");
        // No identity step is present. Running the authored step (or using its default
        // address) would immediately violate the one open/query/close transcript.
        await File.WriteAllTextAsync(path, File.ReadAllText(Path.Combine(source, Path.GetFileName(path)))
            .Replace("QueryIdentity", "DmmRead", StringComparison.Ordinal)
            .Replace("GPIB247::6", "GPIB247::1", StringComparison.Ordinal)
            .Replace("<DriverId>", $"<ExecutionPolicy>{policy}</ExecutionPolicy><DriverId>", StringComparison.Ordinal));
        File.Copy(Path.Combine(source, programs[0].ProgramId + ".program.json"), Path.ChangeExtension(path, ".program.json"));
        var dut = new DutIdentity("");
        if (withInputs)
        {
            var sidecarPath = Path.ChangeExtension(path, ".program.json");
            var program = JsonSerializer.Deserialize(File.ReadAllText(sidecarPath), ProgramCatalogJsonContext.Default.ProgramSidecar)!;
            program.SessionFields =
            [
                new("workOrder", "Work order", "integer", true) { Minimum = 1 },
                new("fixtureId", "Fixture", "string"), new("stationId", "Station", "string"),
            ];
            File.WriteAllText(sidecarPath, JsonSerializer.Serialize(program, ProgramCatalogJsonContext.Default.ProgramSidecar));
            var session = new OperatorSession();
            Assert.True(session.TryConfirm(ProgramCatalog.FromFile(path).Requirements, "TEST-DUT", null, null, "Test operator",
                "generic", new Dictionary<string, string> { ["workOrder"] = "7", ["fixtureId"] = "FX-03" }, out var error, out _), error);
            dut = session.ToDutIdentity();
        }
        var plan = ProgramCatalog.FromFile(path);
        var route = settings.NativeGpibEndpoints.Single(item => item.Address == "GPIB247::6::INSTR");
        var target = new StationIdentityTarget(plan.Id, plan.Path, new(plan.PlanSha256!, plan.SidecarSha256),
            "Scripted meter", null, route.Address, route, true, settings.NativeGpibSimulation!.Select(plan.Id).Sha256);
        var bench = new BenchOperationCoordinator();
        using var worker = new OpenTapWorkerClient(settings, bench: bench);
        var previous = Path.Combine(source, programs[1].ProgramId + ".TapPlan");
        await worker.LoadPlanAsync(previous);
        var previousPlan = worker.LoadedProgramArtifactIdentity;
        var replies = new List<StationIdentityReply>();
        Task Query(StationIdentityTarget request, CancellationToken token = default)
        {
            return worker.QueryStationIdentityAsync(request, dut, (reply, stop) =>
            {
                Assert.Equal(BenchOperation.IdQuery, bench.Current);
                Assert.False(bench.TryEnter(BenchOperation.Run, out _, out _));
                replies.Add(reply);
                return Task.CompletedTask;
            }, token);
        }

        Assert.True(bench.TryEnter(BenchOperation.Run, out var lease, out _));
        using (lease) _ = await Assert.ThrowsAsync<InvalidOperationException>(() => Query(target));
        _ = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Query(target, new CancellationToken(true)));
        foreach (var stale in new[] { target with { SlotName = "Other" }, target with { PlanId = "wrong" },
            target with { SimulationDigest = settings.NativeGpibSimulation.Select(programs[1].ProgramId).Sha256 },
            target with { UseMockVisa = false }, target with { EditedOverride = "GPIB247::1::INSTR" } })
        {
            _ = await Assert.ThrowsAsync<InvalidOperationException>(() => Query(stale));
        }
        Assert.Empty(replies);
        await Query(target).WaitAsync(TimeSpan.FromSeconds(40));
        var result = Assert.Single(replies);
        Assert.Equal(target, result.Target);
        Assert.Contains("34461A,MY0000", result.Identity, StringComparison.Ordinal);
        Assert.Null(bench.Current);
        Assert.Equal(previous, worker.LoadedPlanPath);
        Assert.Equal(previousPlan, worker.LoadedProgramArtifactIdentity);
        await File.AppendAllTextAsync(path, " ");
        _ = await Assert.ThrowsAsync<InvalidOperationException>(() => Query(target));
        _ = Assert.Single(replies);
        Assert.Null(bench.Current);
    }
}
