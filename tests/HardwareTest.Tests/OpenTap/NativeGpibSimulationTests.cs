using System.Security.Cryptography;
using System.Text;
using HardwareTest.Core.Runs;
using HardwareTest.Core.Settings;
using HardwareTest.OpenTap.Host;
using HardwareTest.OpenTap.Host.Worker;
using HardwareTest.OpenTap.Plugins.Instruments;
using HardwareTest.Tests.Fixtures;
using InstrumentComponents.Drivers;
using Ivi.Visa;
using OpenTap;
using Xunit;

namespace HardwareTest.Tests.OpenTap;

[Collection("OpenTapSerial")]
public sealed class NativeGpibSimulationTests
{
    public NativeGpibSimulationTests() => _ = PublishedLibraryMetadataFixture.Assembly;

    private const string Address = "GPIB247::6::INSTR";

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

    private static string SavePlan(string directory, bool upstream, string operation = "QueryIdentity")
    {
        var plan = new TestPlan();
        if (upstream)
        {
            var library = PublishedLibraryMetadataFixture.Assembly;
            var instrument = (Instrument)Activator.CreateInstance(library.GetType("InstrumentComponents.OpenTap.DmmInstrument", throwOnError: true)!)!;
            Assert.True(InstrumentResourceAccess.TrySetResource(instrument, Address));
            instrument.GetType().GetProperty("DriverId")!.SetValue(instrument, "keysight.34461a");
            var identity = (TestStep)Activator.CreateInstance(library.GetType("InstrumentComponents.OpenTap.IdentityQueryStep", throwOnError: true)!)!;
            identity.GetType().GetProperty("Instrument")!.SetValue(identity, instrument);
            plan.ChildTestSteps.Add(identity);
        }
        else
        {
            plan.ChildTestSteps.Add(new DeviceOperationStep
            {
                Instrument = new RegisteredInstrument { Name = "sim-meter", DriverId = "keysight.34461a", VisaAddress = Address },
                Operation = operation,
            });
        }
        var path = Path.Combine(directory, "native.TapPlan");
        plan.Save(path);
        File.WriteAllText(Path.ChangeExtension(path, ".program.json"), """{"nativeGpibSimulationScenario":"native-idn"}""");
        return path;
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
            using var port = (IGpibSession)simulation.Open(Address, AccessModes.ExclusiveLock, 10_000);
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

    private static NativeGpibSimulationProfile WriteScript(string directory, string request, bool waitForSafetyStop = false)
    {
        var path = Path.Combine(directory, "native-transcript.json");
        var requestBytes = Convert.ToBase64String(Encoding.ASCII.GetBytes(request));
        var responseBytes = Convert.ToBase64String(Encoding.ASCII.GetBytes("KEYSIGHT TECHNOLOGIES,34461A,MY0000,1.0"));
        File.WriteAllText(path, $$"""
            {"version":1,"scenario":"native-idn","routes":[{"address":"{{Address}}","operations":[
              {"kind":"open"},
              {"kind":"query","request":"{{requestBytes}}","reply":"{{responseBytes}}","waitForSafetyStop":{{(waitForSafetyStop ? "true" : "false")}}},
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
