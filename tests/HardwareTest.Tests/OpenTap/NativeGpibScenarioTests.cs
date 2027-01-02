using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using HardwareTest.Core.Runs;
using HardwareTest.Core.Serialization;
using HardwareTest.Core.Settings;
using HardwareTest.Deployment;
using HardwareTest.OpenTap.Host;
using HardwareTest.OpenTap.Host.Worker;
using HardwareTest.Tests.Fixtures;
using Ivi.Visa;
using Xunit;

namespace HardwareTest.Tests.OpenTap;

[Collection("OpenTapSerial")]
public sealed class NativeGpibScenarioTests
{
    private const string Address = "GPIB247::0::INSTR";
    private const string Pair = """{"kind":"open"},{"kind":"close"}""";
    private const int MiB = 1024 * 1024;

    public NativeGpibScenarioTests() => _ = PublishedLibraryMetadataFixture.Assembly;

    [Fact]
    public async Task Sample_station_switches_programs_on_one_client_and_reuses_only_matching_generations()
    {
        using var temp = new TempDataDirectory();
        var source = Path.Combine(AppContext.BaseDirectory, "native-scenarios");
        var (_, programs) = StationDeployment.ReadPrograms(Path.Combine(source, "station.json"));
        await StationDeployment.StageSettingsAsync(programs[0], source, temp.Path, default);
        var seed = Path.Combine(temp.Path, "seed");
        var settings = JsonSerializer.Deserialize(File.ReadAllBytes(Path.Combine(seed, "settings.json")), AppJsonContext.Default.AppSettings)!;
        settings.DataDirectory = seed;
        Assert.Equal(8, settings.NativeGpibEndpoints.Count);
        using var worker = new OpenTapWorkerClient(settings);
        string Plan(int index)
        {
            return Path.Combine(source, programs[index].ProgramId + ".TapPlan");
        }

        var first = WorkerStartupConfiguration.PrepareForPlan(settings, null, Plan(0), verifyFile: true);
        var second = WorkerStartupConfiguration.PrepareForPlan(settings, null, Plan(1), verifyFile: true);
        Assert.NotEqual(first.Identity, second.Identity);
        _ = Assert.Single(first.CopySettings().NativeGpibSimulation!.Scenarios!);
        Assert.True(WorkerStartupConfiguration.SameRoutes(first.CopySettings(), first.CopySettings()));
        Assert.False(WorkerStartupConfiguration.SameRoutes(first.CopySettings(), second.CopySettings()));
        var store = new SettingsStore(seed);
        await store.LoadAsync();
        Assert.Equal(Path.Combine(seed, "training-runs"), store.RunsDirectory);
        Assert.Equal(first.Selection, store.AppSettings.NativeGpibSimulation!.Select(programs[0].ProgramId));
        var health = first.Selection!;
        _ = Assert.Throws<InvalidOperationException>(() => first.RequireSimulationEvidence(new("native-gpib", health.Sha256, "wrong")));
        _ = Assert.Throws<InvalidOperationException>(() => first.RequireSimulationEvidence(new("native-gpib", second.SimulationDigest!, health.Scenario)));
        _ = Assert.Throws<InvalidOperationException>(() => first.RequireSimulationEvidence(null));
        // A mapped file load must carry the selected path and the latest saved
        // slot overrides even when the Worker is reused. Never run this idle route.
        await worker.LoadPlanAsync(Plan(0));
        Assert.Equal("GPIB247::6::INSTR", Assert.Single(worker.InstrumentSlots).ResourceName);
        settings.PlanSlotOverrides = [new() { PlanId = programs[0].ProgramId, SlotName = "Scripted meter", Resource = "GPIB247::1::INSTR" }];
        await worker.LoadPlanAsync(Plan(0));
        Assert.Equal("GPIB247::1::INSTR", Assert.Single(worker.InstrumentSlots).ResourceName);
        settings.PlanSlotOverrides.Clear();
        foreach (var index in new[] { 0, 1, 0 })
        {
            var approval = programs[index].SimulationApproval!;
            await worker.LoadPlanAsync(Plan(index));
            var admission = await worker.PrepareRunAsync(null, true, CancellationToken.None);
            Assert.Equal(RunExecutionScopes.FullSuite, admission.Evidence.ExecutionScope);
            for (var repetition = 0; repetition < 2; repetition++)
            {
                var result = await worker.RunAsync().WaitAsync(TimeSpan.FromSeconds(30));
                Assert.True(result.Result == RunResult.Passed, result.ErrorMessage);
                Assert.Equal(admission.Evidence, result.Selection);
                Assert.Equal(new RunSimulationEvidence("native-gpib", approval.Sha256, approval.Scenario), result.Simulation);
                if (index == 1) Assert.Equal(-0.1, Assert.Single(result.Samples).Value);
            }
        }
        await File.AppendAllTextAsync(health.TranscriptPath(seed), " ");
        var error = await Assert.ThrowsAsync<InvalidDataException>(() => worker.RunAsync());
        Assert.Contains("digest", error.Message);
        var production = Path.Combine(seed, "runs");
        if (Directory.Exists(production)) Assert.Empty(Directory.EnumerateFileSystemEntries(production));
    }

    [Fact]
    public void Selection_is_required_before_startup_and_cannot_authorize_physical_routes()
    {
        using var temp = new TempDataDirectory();
        var plan = Path.Combine(temp.Path, "example.TapPlan");
        var selected = new NativeGpibScenario("example", "test", new string('a', 64));
        var map = new NativeGpibSimulationProfile { Version = 2, Scenarios = [selected] };
        var settings = new AppSettings
        {
            NativeGpibSimulation = map,
            DataDirectory = temp.Path,
            NativeGpibEndpoints = [new(Address)]
        };
        File.WriteAllText(Path.ChangeExtension(plan, ".program.json"), """{"nativeGpibSimulationScenario":"wrong"}""");
        _ = Assert.Throws<InvalidDataException>(() => WorkerStartupConfiguration.PrepareForPlan(settings, null, plan, verifyFile: true));
        _ = Assert.Throws<InvalidDataException>(() => WorkerStartupConfiguration.PrepareForPlan(settings, null, null, verifyFile: false));
        _ = Assert.Throws<InvalidDataException>(() => map.Select("unknown"));
        _ = Assert.Throws<InvalidDataException>(() => (map with { Version = 3 }).Select("example"));
        _ = Assert.Throws<InvalidDataException>(() => (map with { Scenarios = [selected, selected] }).Select("example"));
        _ = Assert.Throws<InvalidDataException>(() => (map with { Path = "file.json" }).Select("example"));
        settings.UseMockVisa = false;
        _ = Assert.Throws<InvalidDataException>(() => WorkerStartupConfiguration.Prepare(settings));
        settings.UseMockVisa = true;
        settings.SerialEndpoints = [new("meter", "COM7")];
        _ = Assert.Throws<InvalidDataException>(() => WorkerStartupConfiguration.Prepare(settings));
        settings.SerialEndpoints = [];
        settings.NativeGpibEndpoints = [new(Address) { EnableInterfaceClearOnSafetyStop = true }];
        _ = Assert.Throws<InvalidDataException>(() => WorkerStartupConfiguration.Prepare(settings));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public void All_256_routes_are_supported_and_the_next_is_rejected(int version)
    {
        using var temp = new TempDataDirectory();
        var routes = Enumerable.Range(0, 257).Select(i => new NativeGpibEndpoint($"GPIB{i}::1::INSTR")).ToArray();
        string Script(int length)
        {
            return Document(version, string.Join(',', routes.Take(length).Select(route => Route(route.Address, Pair))));
        }

        _ = Load(temp.Path, Script(256), version, routes[..256]);
        _ = Assert.Throws<InvalidDataException>(() => Load(temp.Path, Script(257), version, routes));
    }

    [Fact]
    public void Compact_100002_operations_are_legal_only_under_v1_per_route_limits()
    {
        using var temp = new TempDataDirectory();
        var routes = Enumerable.Range(0, 11).Select(i => new NativeGpibEndpoint($"GPIB247::{i}::INSTR")).ToArray();
        var tenThousand = string.Join(',', Enumerable.Repeat(Pair, 5000));
        var scripts = string.Join(',', routes.Select((route, i) => Route(route.Address, i == 10 ? Pair : tenThousand)));
        var document = Document(1, scripts);
        Assert.True(Encoding.UTF8.GetByteCount(document) < 2_000_000);
        _ = Load(temp.Path, document, 1, routes);
        var error = Assert.Throws<InvalidDataException>(() => Load(temp.Path, Document(2, scripts), 2, routes));
        Assert.Contains("100000", error.Message);
        _ = Assert.Throws<InvalidDataException>(() => Load(temp.Path, Document(1, Route(Address, tenThousand + "," + Pair)), 1));
    }

    [Fact]
    public void V2_preflights_100000_operations_on_one_route_and_rejects_the_next_before_allocating_operations()
    {
        using var temp = new TempDataDirectory();
        var operations = string.Join(',', Enumerable.Repeat(Pair, 50_000));
        var complete = Load(temp.Path, Document(2, Route(Address, operations)), 2);
        Assert.Equal("test", complete.Scenario);
        var tooMany = Document(2, Route(Address, operations + """,{"kind":"open"}"""));
        var profile = Write(temp.Path, tooMany);
        var before = GC.GetAllocatedBytesForCurrentThread();
        var error = Assert.Throws<InvalidDataException>(() => Parse(profile, 2));
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.Contains("100000", error.Message);
        Assert.True(allocated < 2 * tooMany.Length, $"Allocated {allocated} bytes for over-limit script.");
    }

    [Theory]
    [InlineData(1, 2_000_000)]
    [InlineData(2, 32 * MiB)]
    public void Byte_budget_includes_exact_limit(int version, int limit)
    {
        using var temp = new TempDataDirectory();
        var text = Document(version, Route(Address, Pair));
        _ = Load(temp.Path, text.PadRight(limit), version);
        _ = Assert.Throws<InvalidDataException>(() => Load(temp.Path, text.PadRight(limit + 1), version));
    }

    [Fact]
    public void Fifteen_MiB_script_consumes_every_query_reply_and_close()
    {
        using var temp = new TempDataDirectory();
        var reply = Convert.ToBase64String(new byte[1024]);
        var query = $$"""{"kind":"query","request":"Pw==","reply":"{{reply}}"}""";
        var operations = """{"kind":"open"},""" + string.Join(',', Enumerable.Repeat(query, 11_000)) + """,{"kind":"close"}""";
        var text = Document(2, Route(Address, operations));
        Assert.True(text.Length <= 15 * MiB);
        var simulation = Load(temp.Path, text.PadRight(15 * MiB), 2);
        using var attempt = simulation.BeginAttempt();
        using (var port = (IGpibSession)simulation.Open(Address))
        {
            for (var i = 0; i < 11_000; i++)
            {
                port.RawIO.Write("?"u8.ToArray());
                Assert.Equal(1024, port.RawIO.Read(1024, out var status).Length);
                Assert.Equal(ReadStatus.EndReceived, status);
            }
        }
        Assert.Null(simulation.CompletionError());
    }

    [Fact]
    public void Unused_route_is_explicit_and_cannot_be_touched_even_if_caller_catches_the_error()
    {
        using var temp = new TempDataDirectory();
        var empty = Route(Address, "", unused: true);
        var simulation = Load(temp.Path, Document(2, empty), 2);
        using var attempt = simulation.BeginAttempt();
        Assert.Null(simulation.CompletionError());
        var failure = Assert.Throws<InvalidDataException>(() => simulation.Open(Address));
        Assert.Contains($"'{Address}', operation 1", failure.Message);
        Assert.Equal(failure.Message, simulation.CompletionError());
        _ = Assert.Throws<InvalidDataException>(() => Load(temp.Path, Document(2, Route(Address, "")), 2));
        _ = Assert.Throws<InvalidDataException>(() => Load(temp.Path, Document(2, Route(Address, Pair, unused: true)), 2));
        _ = Assert.Throws<InvalidDataException>(() => Load(temp.Path, Document(1, empty), 1));
        _ = Assert.Throws<InvalidDataException>(() => Load(temp.Path, Document(2, empty + "," + empty), 2));
        _ = Assert.Throws<InvalidDataException>(() => Load(temp.Path, Document(2, empty), 2, [new(Address), new("GPIB247::1::INSTR")]));
    }

    [Fact]
    public void Scenario_version_shape_sequence_and_operation_index_are_enforced()
    {
        using var temp = new TempDataDirectory();
        var normal = Document(2, Route(Address, Pair));
        _ = Assert.Throws<InvalidDataException>(() => Load(temp.Path, normal, 1));
        _ = Assert.Throws<InvalidDataException>(() => Load(temp.Path, Document(1, Route(Address, Pair)), 2));
        _ = Assert.Throws<InvalidDataException>(() => Load(temp.Path, normal.Replace("test", "other", StringComparison.Ordinal), 2));
        _ = Assert.Throws<JsonException>(() => Load(temp.Path, normal.Insert(1, "\"scenario\":\"test\","), 2));
        var query = """{"kind":"query","request":"QQ==","reply":"Qg=="}""";
        var bad = """{"kind":"query","request":"QQ==","reply":""}""";
        var error = Assert.Throws<InvalidDataException>(() => Load(temp.Path, Document(2, Route(Address, Pair + "," + bad)), 2));
        Assert.Contains($"'{Address}', operation 3", error.Message);
        var simulation = Load(temp.Path, Document(2, Route(Address, """{"kind":"open"},""" + query + """,{"kind":"close"}""")), 2);
        using (simulation.BeginAttempt()) Assert.Contains("operation 1", simulation.CompletionError());
        using (simulation.BeginAttempt())
        {
            using var port = (IGpibSession)simulation.Open(Address);
            var mismatch = Assert.Throws<InvalidDataException>(() => port.RawIO.Write("X"u8.ToArray()));
            Assert.Contains($"'{Address}', operation 2: request byte mismatch", mismatch.Message);
        }
        using (simulation.BeginAttempt())
        {
            using (var port = (IGpibSession)simulation.Open(Address)) port.RawIO.Write("A"u8.ToArray());
            Assert.Contains("operation 2: close with unread response", simulation.CompletionError());
        }
    }

    private static string Route(string address, string operations, bool unused = false)
        => $$"""{"address":"{{address}}",{{(unused ? "\"unused\":true," : "")}}"operations":[{{operations}}]}""";

    private static string Document(int version, string routes)
        => $$"""{"version":{{version}},"scenario":"test","routes":[{{routes}}]}""";

    private static NativeGpibSimulationProfile Write(string directory, string text)
    {
        var path = Path.Combine(directory, "script.json");
        var bytes = Encoding.UTF8.GetBytes(text);
        File.WriteAllBytes(path, bytes);
        return new(path, Convert.ToHexStringLower(SHA256.HashData(bytes)));
    }

    private static NativeGpibSimulation Load(string directory, string text, int version, NativeGpibEndpoint[]? routes = null)
        => Parse(Write(directory, text), version, routes);

    private static NativeGpibSimulation Parse(NativeGpibSimulationProfile profile, int version, NativeGpibEndpoint[]? routes = null)
        => new(profile, routes ?? [new(Address)], selection: version == 2 ? new("example", "test", profile.Sha256) : null);
}
