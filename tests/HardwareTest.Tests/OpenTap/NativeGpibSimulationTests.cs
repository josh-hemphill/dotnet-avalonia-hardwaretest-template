using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using HardwareTest.Core.Runs;
using HardwareTest.Core.Settings;
using HardwareTest.Examples.AdvancedProcedure;
using HardwareTest.OpenTap.Host;
using HardwareTest.OpenTap.Host.Worker;
using HardwareTest.OpenTap.Plugins.Instruments;
using HardwareTest.Tests.Fixtures;
using InstrumentComponents.Drivers;
using Ivi.Visa;
using OpenTap;
using Serilog;
using Serilog.Core;
using Serilog.Events;
using Xunit;

namespace HardwareTest.Tests.OpenTap;

[Collection("OpenTapSerial")]
public sealed class NativeGpibSimulationTests
{
    public NativeGpibSimulationTests() => _ = PublishedLibraryMetadataFixture.Assembly;

    private const string Address = "GPIB247::6::INSTR";

    [Fact]
    public async Task Production_worker_publishes_the_timeout_inherited_from_a_transport_only_route()
    {
        using var root = new TempDataDirectory();
        var profile = WriteScript(root.Path, ":MEAS:VOLT:DC?", response: "1.25");
        var settings = Settings(root.Path, profile);
        settings.NativeGpibEndpoints = [new(Address, IoTimeoutMilliseconds: 30_000)];
        var plan = new TestPlan();
        plan.ChildTestSteps.Add(new DeviceOperationStep
        {
            Instrument = new RegisteredInstrument { Name = "DMM", DriverId = "keysight.34461a", VisaAddress = Address },
            Operation = "DmmMeasureVoltageDc",
            PublicationPolicy = InstrumentComponents.OpenTap.CatalogPublicationPolicy.TypedV1,
        });
        var path = Path.Combine(root.Path, "transfer.TapPlan");
        plan.Save(path);
        File.WriteAllText(Path.ChangeExtension(path, ".program.json"), """{"nativeGpibSimulationScenario":"native-idn"}""");
        using var worker = new OpenTapWorkerClient(settings);
        await worker.LoadPlanAsync(path);
        var result = await worker.RunAsync().WaitAsync(TimeSpan.FromSeconds(30));
        Assert.True(result.Result == RunResult.Passed, result.ErrorMessage);
        var sample = Assert.Single(result.Samples);
        Assert.Equal(1.25, sample.Value);
        using var claims = JsonDocument.Parse(sample.InstrumentResult!.Parameters["HostDeclaredCommissioning"]);
        Assert.Equal("30000", claims.RootElement.GetProperty("IoTimeoutMilliseconds").GetString());
        Assert.Equal("Station", claims.RootElement.GetProperty("IoTimeoutSource").GetString());
    }

    [Fact]
    public async Task Production_worker_replays_native_gpib_and_a_named_mock_serial_slot()
    {
        using var root = new TempDataDirectory();
        var profile = WriteScript(root.Path, "*IDN?");
        var settings = Settings(root.Path, profile);
        settings.SerialEndpoints = [new("dut-link", SerialDutPort.MockAddress)];
        var plugins = Directory.CreateDirectory(Path.Combine(root.Path, "plugins", "mixed-serial")).FullName;
        foreach (var assembly in new[] { typeof(MappedSerialProbeStep).Assembly, typeof(SerialDutPort).Assembly, typeof(InstrumentComponents.IO.LineSession).Assembly })
            File.Copy(assembly.Location, Path.Combine(plugins, Path.GetFileName(assembly.Location)));
        settings.OpenTapPluginDirectories = [plugins];
        var path = SavePlan(root.Path, upstream: false, serial: new SerialDutPort { Name = "DUT link", Address = "", StationSerialSlot = "dut-link" });
        using var worker = new OpenTapWorkerClient(settings);
        await worker.LoadPlanAsync(path);
        Assert.Contains(worker.InstrumentSlots, slot => slot.Name == "DUT link" && slot.ResourceName == SerialDutPort.MockAddress
            && slot.ConfigurationIssue.Length == 0 && slot.StationSerialSlot == "dut-link");

        for (var attempt = 0; attempt < 2; attempt++)
        {
            var result = await worker.RunAsync().WaitAsync(TimeSpan.FromSeconds(30));
            Assert.True(result.Result == RunResult.Passed, result.ErrorMessage);
            Assert.Equal(new RunSimulationEvidence("native-gpib", profile.Sha256, "native-idn"), result.Simulation);
        }
        Assert.False(Directory.Exists(Path.Combine(root.Path, "serial-claims")));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Production_worker_reuses_the_approved_transcript_across_attempts(bool upstream)
    {
        using var root = new TempDataDirectory();
        var profile = WriteScript(root.Path, "*IDN?");
        var path = SavePlan(root.Path, upstream);
        using var worker = new OpenTapWorkerClient(Settings(root.Path, profile));
        await worker.LoadPlanAsync(path);
        for (var attempt = 0; attempt < 2; attempt++)
        {
            var result = await worker.RunAsync().WaitAsync(TimeSpan.FromSeconds(30));
            Assert.True(result.Result == RunResult.Passed, result.ErrorMessage);
            Assert.Equal(new RunSimulationEvidence("native-gpib", profile.Sha256, "native-idn"), result.Simulation);
        }
    }

    [Fact]
    public async Task Production_worker_refuses_mismatched_bytes_and_preserves_simulation_evidence()
    {
        using var root = new TempDataDirectory();
        var profile = WriteScript(root.Path, "*IDN?");
        var path = SavePlan(root.Path, upstream: false, operation: "DmmRead");
        using var worker = new OpenTapWorkerClient(Settings(root.Path, profile));
        await worker.LoadPlanAsync(path);
        var result = await worker.RunAsync().WaitAsync(TimeSpan.FromSeconds(30));
        Assert.NotEqual(RunResult.Passed, result.Result);
        Assert.Equal(profile.Sha256, result.Simulation?.Digest);
        Assert.Contains("Native GPIB", result.ErrorMessage, StringComparison.Ordinal);
        path = SavePlan(root.Path, upstream: false);
        await worker.LoadPlanAsync(path);
        Assert.Equal(RunResult.Passed, (await worker.RunAsync().WaitAsync(TimeSpan.FromSeconds(30))).Result);

        using var changed = new OpenTapWorkerClient(Settings(root.Path, profile with { Sha256 = new string('0', 64) }));
        var error = await Record.ExceptionAsync(() => changed.LoadPlanAsync(path));
        Assert.NotNull(error);
        Assert.Contains("digest", error.ToString(), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Production_worker_cannot_pass_with_an_unconsumed_transcript_operation()
    {
        using var root = new TempDataDirectory();
        var profile = WriteScript(root.Path, "*IDN?", requireExtraQuery: true);
        using var worker = new OpenTapWorkerClient(Settings(root.Path, profile));
        await worker.LoadPlanAsync(SavePlan(root.Path, upstream: false));

        var result = await worker.RunAsync().WaitAsync(TimeSpan.FromSeconds(30));

        Assert.NotEqual(RunResult.Passed, result.Result);
        Assert.Equal(profile.Sha256, result.Simulation?.Digest);
        Assert.Contains("Native GPIB", result.ErrorMessage, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Production_worker_stops_and_reopens_the_scripted_transfer_in_the_same_process(bool upstream)
    {
        using var root = new TempDataDirectory();
        var profile = WriteScript(root.Path, "*IDN?", waitForSafetyStop: true);
        var path = SavePlan(root.Path, upstream);
        var observations = new WorkerStopObservation();
        using var logger = new LoggerConfiguration().MinimumLevel.Debug().WriteTo.Sink(observations).CreateLogger();
        using var worker = new OpenTapWorkerClient(Settings(root.Path, profile), logger, killTimeout: TimeSpan.FromSeconds(10));
        await worker.LoadPlanAsync(path);
        string? process = null;
        for (var attempt = 0; attempt < 2; attempt++)
        {
            var run = worker.RunAsync();
            var waiting = await observations.Waiting.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(10));
            process ??= waiting;
            Assert.Equal(process, waiting);
            worker.Abort(safetyStop: true);
            var result = await run.WaitAsync(TimeSpan.FromSeconds(6));
            Assert.True(result.Result == RunResult.Cancelled, $"{result.Result}: {result.ErrorMessage}");
            Assert.Empty(result.Samples);
            Assert.Equal(profile.Sha256, result.Simulation?.Digest);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Production_worker_rejects_unapproved_native_addresses_without_disabling_explicit_managed_mock(bool upstream)
    {
        using var root = new TempDataDirectory();
        var profile = WriteScript(root.Path, "*IDN?");
        using var worker = new OpenTapWorkerClient(Settings(root.Path, profile));
        await worker.LoadPlanAsync(SavePlan(root.Path, upstream, extraAddress: "GPIB246::6::INSTR"));
        var refused = await worker.RunAsync().WaitAsync(TimeSpan.FromSeconds(30));
        Assert.NotEqual(RunResult.Passed, refused.Result);
        Assert.Equal(profile.Sha256, refused.Simulation?.Digest);

        await worker.LoadPlanAsync(SavePlan(root.Path, upstream, extraAddress: "MOCK::INSTR0"));
        var mixed = await worker.RunAsync().WaitAsync(TimeSpan.FromSeconds(30));
        Assert.True(mixed.Result == RunResult.Passed, mixed.ErrorMessage);
    }

    [Fact]
    public async Task Authored_scenario_cannot_run_in_ordinary_mock_mode_without_approved_profile()
    {
        using var root = new TempDataDirectory();
        var path = SavePlan(root.Path, upstream: false, address: "MOCK::INSTR0");
        using var worker = new OpenTapWorkerClient(new AppSettings { DataDirectory = root.Path, UseMockVisa = true });
        await worker.LoadPlanAsync(path);
        var error = await Record.ExceptionAsync(() => worker.RunAsync().WaitAsync(TimeSpan.FromSeconds(30)));
        Assert.NotNull(error);
        Assert.Contains("approved transcript", error.Message, StringComparison.Ordinal);
        File.Delete(Path.ChangeExtension(path, ".program.json"));
        await worker.LoadPlanAsync(path);
        Assert.Equal(RunResult.Passed, (await worker.RunAsync().WaitAsync(TimeSpan.FromSeconds(30))).Result);
    }

    [Fact]
    public async Task Production_worker_rejects_a_scenario_that_does_not_match_the_approved_transcript()
    {
        using var root = new TempDataDirectory();
        var profile = WriteScript(root.Path, "*IDN?");
        var path = SavePlan(root.Path, upstream: false);
        await File.WriteAllTextAsync(Path.ChangeExtension(path, ".program.json"), """{"nativeGpibSimulationScenario":"another-scenario"}""");
        using var worker = new OpenTapWorkerClient(Settings(root.Path, profile));
        await worker.LoadPlanAsync(path);

        var error = await Record.ExceptionAsync(() => worker.RunAsync().WaitAsync(TimeSpan.FromSeconds(30)));

        Assert.NotNull(error);
        Assert.Contains("approved native GPIB simulation scenario", error.Message, StringComparison.Ordinal);
    }

    private sealed class WorkerStopObservation : ILogEventSink
    {
        internal Channel<string> Waiting { get; } = Channel.CreateUnbounded<string>();

        public void Emit(LogEvent logEvent)
        {
            if (logEvent.Properties.TryGetValue("Line", out var value) && value is ScalarValue { Value: string line })
            {
                var marker = line.IndexOf("Scripted native GPIB transfer awaiting safety stop", StringComparison.Ordinal);
                if (marker >= 0) _ = Waiting.Writer.TryWrite(line[marker..]);
            }
        }
    }

    private static string SavePlan(string directory, bool upstream, string operation = "QueryIdentity",
        string address = Address, string? extraAddress = null, SerialDutPort? serial = null)
    {
        var plan = new TestPlan();
        plan.ChildTestSteps.Add(CreateIdentity(upstream, address, operation));
        if (extraAddress is not null) plan.ChildTestSteps.Add(CreateIdentity(upstream, extraAddress, operation));
        if (serial is not null) plan.ChildTestSteps.Add(new MappedSerialProbeStep { Port = serial });
        var path = Path.Combine(directory, "native.TapPlan");
        plan.Save(path);
        File.WriteAllText(Path.ChangeExtension(path, ".program.json"), """{"nativeGpibSimulationScenario":"native-idn"}""");
        return path;
    }

    private static TestStep CreateIdentity(bool upstream, string address, string operation)
    {
        if (upstream)
        {
            var library = PublishedLibraryMetadataFixture.Assembly;
            var instrument = (Instrument)Activator.CreateInstance(library.GetType("InstrumentComponents.OpenTap.DmmInstrument", throwOnError: true)!)!;
            instrument.Name = address;
            Assert.True(InstrumentResourceAccess.TrySetResource(instrument, address));
            instrument.GetType().GetProperty("DriverId")!.SetValue(instrument, "keysight.34461a");
            var identity = (TestStep)Activator.CreateInstance(library.GetType("InstrumentComponents.OpenTap.IdentityQueryStep", throwOnError: true)!)!;
            identity.GetType().GetProperty("Instrument")!.SetValue(identity, instrument);
            return identity;
        }
        return new DeviceOperationStep
        {
            Instrument = new RegisteredInstrument { Name = address, DriverId = "keysight.34461a", VisaAddress = address, IoTimeoutMilliseconds = 30_000 },
            Operation = operation,
        };
    }

    [Fact]
    public async Task Only_the_active_scripted_attempt_receives_its_safety_stop()
    {
        using var root = new TempDataDirectory();
        var profile = WriteScript(root.Path, "*IDN?", waitForSafetyStop: true);
        var simulation = new NativeGpibSimulation(profile, Settings(root.Path, profile).NativeGpibEndpoints);

        simulation.RequestSafetyStop();
        for (var index = 0; index < 2; index++)
        {
            using var attempt = simulation.BeginAttempt();
            using var port = (IGpibSession)simulation.Open(Address);
            port.TimeoutMilliseconds = 10_000;
            port.RawIO.Write(Encoding.ASCII.GetBytes("*IDN?"));
            var entering = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var blocked = Task.Run(() =>
            {
                entering.SetResult();
                return port.RawIO.Read(1024, out _);
            });
            await entering.Task.WaitAsync(TimeSpan.FromSeconds(2));
            Assert.False(blocked.IsCompleted);
            simulation.RequestSafetyStop();
            var failure = await Assert.ThrowsAsync<DriverException>(() => blocked.WaitAsync(TimeSpan.FromSeconds(2)));
            Assert.Equal(DriverErrorKind.Cancelled, failure.Kind);
        }
    }

    private static NativeGpibSimulationProfile WriteScript(string directory, string request, bool waitForSafetyStop = false,
        bool requireExtraQuery = false, string response = "KEYSIGHT TECHNOLOGIES,34461A,MY0000,1.0")
    {
        var path = Path.Combine(directory, "native-transcript.json");
        var requestBytes = Convert.ToBase64String(Encoding.ASCII.GetBytes(request));
        var responseBytes = Convert.ToBase64String(Encoding.ASCII.GetBytes(response));
        var extraQuery = requireExtraQuery ? $$"""{"kind":"query","request":"{{requestBytes}}","reply":"{{responseBytes}}"},""" : string.Empty;
        File.WriteAllText(path, $$"""
            {"version":1,"scenario":"native-idn","routes":[{"address":"{{Address}}","operations":[
              {"kind":"open"},
              {"kind":"query","request":"{{requestBytes}}","reply":"{{responseBytes}}","waitForSafetyStop":{{(waitForSafetyStop ? "true" : "false")}}},
              {{extraQuery}}
              {"kind":"close"}
            ]}]}
            """);
        return new(path, Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(path))));
    }

    private static AppSettings Settings(string directory, NativeGpibSimulationProfile profile) => new()
    {
        DataDirectory = directory,
        UseMockVisa = true,
        CrashEnabled = false,
        NativeGpibSimulation = profile,
        NativeGpibEndpoints = [new(Address, DriverId: "keysight.34461a")]
    };
}

public sealed class MappedSerialProbeStep : TestStep
{
    public SerialDutPort Port { get; set; } = null!;

    public override void Run() => UpgradeVerdict(Port.ReadIdentity().Serial == "SIM-001" ? Verdict.Pass : Verdict.Fail);
}
