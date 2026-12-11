using System.Diagnostics;
using System.Globalization;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using HardwareTest.Core.Hardware;
using HardwareTest.Core.Runs;
using HardwareTest.Core.Settings;
using HardwareTest.Core.Spectra;
using HardwareTest.OpenTap.Host;
using HardwareTest.OpenTap.Host.Worker;
using HardwareTest.OpenTap.Plugins.Basic;
using HardwareTest.OpenTap.Plugins.Instruments;
using HardwareTest.Tests.Fixtures;
using OpenTap;
using Xunit;

namespace HardwareTest.Tests.OpenTap;

[Collection("OpenTapSerial")]
public sealed class HelperWorkerQualificationTests
{
    public HelperWorkerQualificationTests() => _ = PublishedLibraryMetadataFixture.Assembly;
    private const string Address = "GPIB247::7::INSTR";
    private static string FixturePath()
    {
        var supplied = Environment.GetEnvironmentVariable("HARDWARETEST_WORKER_FIXTURE");
        if (!string.IsNullOrWhiteSpace(supplied)) { Assert.True(File.Exists(supplied), "Missing explicit Worker fixture."); return Path.GetFullPath(supplied); }
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "Directory.Build.props"))) directory = directory.Parent;
        Assert.NotNull(directory);
        var configuration = typeof(HelperWorkerQualificationTests).Assembly.GetCustomAttribute<AssemblyConfigurationAttribute>()!.Configuration;
        var path = Path.Combine(directory.FullName, "tests", "HardwareTest.OpenTap.WorkerFixture", "bin", configuration, "net10.0", RuntimeInformation.RuntimeIdentifier,
            OperatingSystem.IsWindows() ? "HardwareTest.OpenTap.WorkerFixture.exe" : "HardwareTest.OpenTap.WorkerFixture");
        Assert.True(File.Exists(path), "Build the actual Worker fixture: " + path); return path;
    }
    private static JsonObject PrepareScript(string directory, bool abort, bool interfaceClear = false)
    {
        var fixture = JsonNode.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "fixtures", "opentap", "helper-worker", "tds1002-window-samples.json")))!.AsObject();
        var script = fixture["script"]!.DeepClone().AsArray();
        if (abort)
        {
            var curve = script.Select((item, index) => (item, index)).Single(pair => pair.item?["message"]?.GetValue<string>() == ":CURVE?");
            curve.item!["blockUntilAbort"] = true;
            while (script.Count > curve.index + 1) script.RemoveAt(script.Count - 1);
            script.Add(new JsonObject { ["kind"] = "close" });
        }
        File.WriteAllText(Path.Combine(directory, "worker-transport-script.json"), new JsonObject
        { ["Address"] = Address, ["Script"] = script, ["InterfaceClear"] = interfaceClear }.ToJsonString());
        return fixture;
    }
    private static string SavePlan(string root, bool owned)
    {
        var resource = new RegisteredInstrument
        {
            Name = "logical-scope",
            DriverId = "tektronix.tds1002",
            VisaAddress = Address,
            Commissioning = "QualifiedGpibNormalModeConfirmed;Tds2Cm;X10;X1",
            ExecutionPolicy = owned ? DeviceExecutionPolicy.OwnedWorkflows : DeviceExecutionPolicy.LegacySeparateCalls
        };
        var plan = new TestPlan();
        if (owned)
        {
            plan.ChildTestSteps.Add(new DeviceScopeCaptureStep { Name = "Owned capture", Instrument = resource, CaptureChannels = "1", HostDeclaredAvailableChannels = "1,2", TimeoutMilliseconds = 30000 });
        }
        else
        {
            plan.ChildTestSteps.Add(new DeviceOperationStep { Name = "Arm", Instrument = resource, Operation = "OscilloscopeSingle" });
            plan.ChildTestSteps.Add(new DeviceOperationStep { Name = "Wait", Instrument = resource, Operation = "OscilloscopeWaitSingle" });
            plan.ChildTestSteps.Add(new DeviceOperationStep { Name = "Capture", Instrument = resource, Operation = "OscilloscopeCaptureWaveform", Arguments = "channel=1" });
        }
        var path = Path.Combine(root, "scope.TapPlan"); plan.Save(path); return path;
    }
    private static AppSettings Settings(string root) => new()
    {
        UseMockVisa = false,
        DataDirectory = root,
        ExportOpenTapResults = true,
        NativeGpibEndpoints = [new(Address, MaxMessageBytes: 1000000, DriverId: "tektronix.tds1002", Commissioning: "QualifiedGpibNormalModeConfirmed;Tds2Cm;X10;X1")]
    };
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Actual_worker_executes_saved_legacy_and_owned_capture_and_calibrated_results(bool owned)
    {
        using var root = new TempDataDirectory(); using var evidence = new WorkerEvidence(root.Path, owned ? "scope-owned" : "scope-legacy"); var fixture = PrepareScript(root.Path, false); var path = SavePlan(root.Path, owned);
        using var worker = new OpenTapWorkerClient(Settings(root.Path), executablePath: FixturePath());
        await worker.LoadPlanAsync(path); var run = await worker.RunAsync().WaitAsync(TimeSpan.FromSeconds(45));
        evidence.Record(run); Assert.True(run.Result == RunResult.Passed, run.ErrorMessage);
        Assert.True(File.Exists(Path.Combine(root.Path, "provider-released")), "Actual provider Close must complete.");
        var samples = run.Samples.Where(sample => sample.IsCapture).ToArray(); Assert.Equal(2500, samples.Length);
        var expected = fixture["expected"]!;
        for (int index = 0; index < samples.Length; index++)
        {
            Assert.Equal(expected["times"]![index]!.GetValue<double>(), samples[index].CaptureCoordinate!.Value, 10);
            Assert.Equal(expected["volts"]![index]!.GetValue<double>(), samples[index].Value, 10);
            Assert.Equal("logical-scope", samples[index].AuthoredLogicalSlot); Assert.Equal("logical-scope", samples[index].ActualOwnerSlot);
        }
        var csv = Path.Combine(root.Path, "runs", run.RunId, "opentap-results"); Assert.True(File.Exists(Path.Combine(csv, "HardwareTest.AuthoredSlots.csv")));
        CheckTerminal(root.Path);
        await worker.LoadPlanAsync(path);
    }
    [Fact]
    public async Task Actual_worker_abort_keeps_provider_and_process_until_real_release_and_suppresses_late_frame()
    {
        using var root = new TempDataDirectory(); using var evidence = new WorkerEvidence(root.Path, "scope-abort"); _ = PrepareScript(root.Path, true); var path = SavePlan(root.Path, true);
        using var worker = new OpenTapWorkerClient(Settings(root.Path), executablePath: FixturePath(), killTimeout: TimeSpan.FromSeconds(20));
        await worker.LoadPlanAsync(path); var process = File.ReadAllText(Path.Combine(root.Path, "fixture-ready"));
        var progress = new ImmediateProgress();
        var run = worker.RunAsync(progress); await Marker(root.Path, "provider-entered"); worker.Abort(); await Marker(root.Path, "provider-stop-observed");
        Assert.False(run.IsCompleted); Assert.Equal(0, progress.DataFrames); Assert.False(File.Exists(Path.Combine(root.Path, "provider-released")));
        File.WriteAllText(Path.Combine(root.Path, "release-provider"), "release"); var summary = await run.WaitAsync(TimeSpan.FromSeconds(20));
        evidence.Record(summary); Assert.Equal(RunResult.Cancelled, summary.Result); Assert.Equal(0, progress.DataFrames); Assert.Empty(summary.Samples);
        Assert.True(File.Exists(Path.Combine(root.Path, "provider-released"))); await worker.LoadPlanAsync(path);
        Assert.Equal(process, File.ReadAllText(Path.Combine(root.Path, "provider-released")));
        Assert.Equal(process, File.ReadAllText(Path.Combine(root.Path, "fixture-ready")));
        CheckTerminal(root.Path); Assert.Equal(0, progress.DataFrames);
    }

    [Fact]
    public async Task Crashed_worker_leaves_a_serial_fence_with_a_released_os_lease()
    {
        using var root = new TempDataDirectory();
        const string endpoint = "COM127";
        var start = new ProcessStartInfo(FixturePath()) { UseShellExecute = false, RedirectStandardInput = true };
        start.ArgumentList.Add("--serial-crash-fixture");
        start.ArgumentList.Add(root.Path);
        start.ArgumentList.Add(endpoint);
        using var process = Process.Start(start)!;
        try
        {
            await Marker(root.Path, "serial-owner-ready");
            var active = Assert.Single(StationSerialClaim.Inspect(root.Path));
            Assert.Equal(StationSerialFenceState.ActiveOrUnavailable, active.State);
            _ = Assert.Throws<IOException>(() => StationSerialClaim.ClearReleased(root.Path,
                active with { State = StationSerialFenceState.Released }, () => throw new Exception("The owner process is still active.")));
        }
        finally { process.StandardInput.Close(); }
        await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(15));

        Assert.Equal(42, process.ExitCode);
        var deadline = Stopwatch.StartNew();
        var fence = Assert.Single(StationSerialClaim.Inspect(root.Path));
        while (fence.State == StationSerialFenceState.ActiveOrUnavailable && deadline.Elapsed < TimeSpan.FromSeconds(2))
        {
            await Task.Delay(10);
            fence = Assert.Single(StationSerialClaim.Inspect(root.Path));
        }
        Assert.Equal(endpoint, fence.Address);
        Assert.Equal(StationSerialFenceState.Released, fence.State);
        _ = Assert.Throws<InvalidOperationException>(() => StationSerialClaim.Begin(root.Path, endpoint, Guid.NewGuid()));
        StationSerialClaim.ClearReleased(root.Path, fence, () => { });
        StationSerialClaim.Begin(root.Path, endpoint, Guid.NewGuid()).CloseCleanly();
        Assert.Empty(StationSerialClaim.Inspect(root.Path));
    }

    [Fact]
    public async Task Committed_interface_clear_retains_the_board_until_the_vendor_call_returns()
    {
        using var releaseClear = new ManualResetEventSlim();
        var entered = new TaskCompletionSource<uint>(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var attempt = new NativeGpibStopAttempt(board =>
        {
            _ = entered.TrySetResult(board);
            if (!releaseClear.Wait(TimeSpan.FromSeconds(15))) throw new TimeoutException("Fixture did not release interface clear.");
        }, () => { });
        var releasedBeforeStop = attempt.Track(246)!;
        releasedBeforeStop();
        var close = attempt.Track(247)!;
        attempt.RequestStop();
        Assert.Equal(247u, await entered.Task.WaitAsync(TimeSpan.FromSeconds(10)));
        var closingStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var closing = Task.Run(() => { _ = closingStarted.TrySetResult(); close(); });
        await closingStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));
        try
        {
            _ = await Assert.ThrowsAsync<TimeoutException>(() => closing.WaitAsync(TimeSpan.FromMilliseconds(300)));
            Assert.Null(attempt.Track(247));
        }
        finally { releaseClear.Set(); }
        await closing.WaitAsync(TimeSpan.FromSeconds(10));
    }

    [Fact]
    public async Task Parked_native_interface_clear_escalates_to_the_worker_watchdog()
    {
        using var root = new TempDataDirectory();
        _ = PrepareScript(root.Path, abort: true, interfaceClear: true);
        File.WriteAllText(Path.Combine(root.Path, "hang-interface-clear.fixture"), "park");
        var settings = Settings(root.Path);
        settings.NativeGpibEndpoints = [settings.NativeGpibEndpoints[0] with { EnableInterfaceClearOnSafetyStop = true }];
        using var worker = new OpenTapWorkerClient(settings, executablePath: FixturePath(), killTimeout: TimeSpan.FromSeconds(4));
        var path = SavePlan(root.Path, owned: true);
        await worker.LoadPlanAsync(path);
        var process = File.ReadAllText(Path.Combine(root.Path, "fixture-ready"));
        var run = worker.RunAsync();
        await Marker(root.Path, "provider-entered");
        worker.Abort(safetyStop: true);
        await Marker(root.Path, "provider-interface-parked");
        var summary = await run.WaitAsync(TimeSpan.FromSeconds(15));
        Assert.Equal(RunResult.Cancelled, summary.Result);
        Assert.Empty(summary.Samples);
        Assert.False(File.Exists(Path.Combine(root.Path, "provider-released")));
        await worker.LoadPlanAsync(path);
        Assert.NotEqual(process, File.ReadAllText(Path.Combine(root.Path, "fixture-ready")));
    }

    [Fact]
    public async Task Safety_stop_reaches_the_commissioned_interface_while_the_vendor_read_is_parked()
    {
        using var root = new TempDataDirectory();
        using var evidence = new WorkerEvidence(root.Path, "scope-interface-clear");
        _ = PrepareScript(root.Path, abort: true, interfaceClear: true);
        var settings = Settings(root.Path);
        settings.NativeGpibEndpoints = [settings.NativeGpibEndpoints[0] with { EnableInterfaceClearOnSafetyStop = true }];
        using var worker = new OpenTapWorkerClient(settings, executablePath: FixturePath(), killTimeout: TimeSpan.FromSeconds(24));
        var path = SavePlan(root.Path, owned: true);
        await worker.LoadPlanAsync(path);
        var process = File.ReadAllText(Path.Combine(root.Path, "fixture-ready"));
        using var operatorStop = new CancellationTokenSource();
        var run = worker.RunAsync(cancellationToken: operatorStop.Token);
        await Marker(root.Path, "provider-entered");

        operatorStop.Cancel();
        worker.Abort(safetyStop: true);
        var summary = await run.WaitAsync(TimeSpan.FromSeconds(30));
        evidence.Record(summary);

        Assert.Equal(RunResult.Cancelled, summary.Result);
        Assert.Empty(summary.Samples);
        Assert.True(File.Exists(Path.Combine(root.Path, "provider-interface-cleared")), summary.ErrorMessage);
        Assert.Equal(process, File.ReadAllText(Path.Combine(root.Path, "provider-interface-cleared")));
        Assert.Equal(process, File.ReadAllText(Path.Combine(root.Path, "provider-released")));
        CheckTerminal(root.Path);
        await worker.LoadPlanAsync(path);
        Assert.Equal(process, File.ReadAllText(Path.Combine(root.Path, "fixture-ready")));
    }
    [Theory]
    [InlineData("hp3585b-owned-zero-span", false)]
    [InlineData("hp3585b-legacy-single-wait-fresh-spectrum", false)]
    [InlineData("hp3585b-legacy-single-wait-fresh-spectrum", true)]
    [InlineData("34401a-fixed-dc-owned", false)]
    [InlineData("34401a-fixed-dc-legacy", false)]
    public async Task Actual_worker_executes_HP_retained_or_legacy_sweeps_and_qualified_DC_polling(string scenario, bool selected)
    {
        using var root = new TempDataDirectory(); using var evidence = new WorkerEvidence(root.Path, selected ? scenario + "-selected" : scenario); var dc = scenario.StartsWith("34401a", StringComparison.Ordinal); var owned = scenario.EndsWith("owned", StringComparison.Ordinal) || scenario == "hp3585b-owned-zero-span";
        var file = dc ? "34401a-fixed-dc" : scenario;
        var fixture = JsonNode.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "fixtures", "opentap", "helper-worker", file + ".json")))!.AsObject();
        File.WriteAllText(Path.Combine(root.Path, "worker-transport-script.json"), new JsonObject { ["Address"] = Address, ["Script"] = fixture["script"]!.DeepClone() }.ToJsonString());
        var driver = dc ? "keysight.34401a" : "keysight.hp3585b"; var commissioning = dc ? "GpibScpiRevision2Confirmed" : "QualifiedNativeTraceNormalModeConfirmed";
        var resource = new RegisteredInstrument
        {
            Name = "logical-device",
            DriverId = driver,
            VisaAddress = Address,
            Commissioning = commissioning,
            ExecutionPolicy = owned ? DeviceExecutionPolicy.OwnedWorkflows : DeviceExecutionPolicy.LegacySeparateCalls,
            UngatedZeroSpanNormalModeConfirmed = dc ? null : true
        };
        var plan = new TestPlan();
        var suite = new TestGroupStep { Name = "Frequency sweep" };
        if (!dc && !owned) plan.ChildTestSteps.Add(suite);
        var steps = dc || owned ? plan.ChildTestSteps : suite.ChildTestSteps;
        void Operation(string operation, string arguments = "", string channel = "setup")
        {
            steps.Add(new DeviceOperationStep { Name = operation, Instrument = resource, Operation = operation, Arguments = arguments, Channel = channel });
        }

        if (dc)
        {
            Operation("DmmConfigureVoltageDcIntegration", "range=10\nnplc=0.02");
            if (owned)
            {
                plan.ChildTestSteps.Add(new DeviceDcPollingStep { Name = "Owned DC polling", Instrument = resource, Channel = "dc-series", Count = 2, DelayAfterCompletionMilliseconds = 0, ExclusiveControlConfirmed = true, ZeroTriggerDelayAuthorized = true });
            }
            else
            {
                Operation("DmmBeginVoltageDcPolling", "exclusive_control=True\nzero_trigger_delay=True");
                Operation("DmmPollVoltageDc", channel: "dc-series"); Operation("DmmPollVoltageDc", channel: "dc-series"); Operation("DmmEndVoltageDcPolling");
            }
            Operation("DmmRead", channel: "dc-after");
        }
        else if (owned)
        {
            plan.ChildTestSteps.Add(new DeviceZeroSpanStep
            {
                Name = "Owned zero span",
                Instrument = resource,
                Channel = "zero-span",
                CarrierHz = 1000000,
                InputOhms = 1000000,
                AmplitudeUnit = InstrumentComponents.Drivers.Catalog.SpectrumAmplitudeUnit.Dbv,
                ReferenceLevel = -10,
                SweepSeconds = 2,
                ReadinessPollIntervalMilliseconds = 20,
                MaximumReadinessQueries = 2,
                UngatedNormalModeConfirmed = true
            });
        }
        else
        {
            Operation("SpectrumAnalyzerSetInputImpedance", "ohms=1000000"); Operation("SpectrumAnalyzerSingleSweep"); Operation("SpectrumAnalyzerWaitOpc"); Operation("SpectrumAnalyzerFetchSpectrum", channel: "spectrum");
        }
        var path = Path.Combine(root.Path, "device.TapPlan"); plan.Save(path);
        if (!dc && !owned)
        {
            var profile = new SpectrumEnvelope("hp-peaks", 1, "spectrum", "dBV", "Fixture",
                DateTimeOffset.UnixEpoch, "Verify the pinned HP peak result",
                [new(950000, -42, -100, 20), new(1050000, -42, -100, 20)],
                [new SpectrumBand("Sweep", 950000, 1050000, null, 100) { MaximumMeanExcursionDb = 0 }])
            {
                ScoringBasis = SpectrumEnvelope.PublishedPeakBins,
                CaptureProducerStepId = suite.ChildTestSteps[^1].Id
            };
            await File.WriteAllTextAsync(Path.ChangeExtension(path, ".program.json"),
                JsonSerializer.Serialize(new ProgramSidecar { SpectrumEnvelopes = [profile] }, ProgramCatalogJsonContext.Default.ProgramSidecar));
        }
        var settings = new AppSettings
        {
            UseMockVisa = false,
            DataDirectory = root.Path,
            ExportOpenTapResults = true,
            NativeGpibEndpoints = [new(Address, MaxMessageBytes: 1000000, DriverId: driver, Commissioning: commissioning, UngatedZeroSpanNormalModeConfirmed: dc ? null : true)]
        };
        using var worker = new OpenTapWorkerClient(settings, executablePath: FixturePath()); await worker.LoadPlanAsync(path);
        var execution = selected ? worker.RunSelectionAsync(Assert.Single(worker.StepTree).Path) : worker.RunAsync();
        var run = await execution.WaitAsync(TimeSpan.FromSeconds(45)); evidence.Record(run); Assert.True(run.Result == RunResult.Passed, run.ErrorMessage); CheckTerminal(root.Path);
        if (dc)
        {
            var series = run.Samples.Where(sample => sample.Channel == "dc-series").ToArray(); Assert.Equal(2, series.Length);
            Assert.Equal(0.0123, series[0].Value, 10); Assert.Equal(0.0456, series[1].Value, 10);
            Assert.Equal(-0.1, Assert.Single(run.Samples, sample => sample.Channel == "dc-after").Value, 10);
            Assert.All(series, sample => Assert.Equal(owned, sample.WorkflowObservation is not null));
        }
        else
        {
            var samples = run.Samples.Where(sample => sample.IsCapture).ToArray(); Assert.Equal(1001, samples.Length);
            Assert.All(samples, sample => { Assert.Equal("dBV", sample.Unit); Assert.Equal("logical-device", sample.AuthoredLogicalSlot); });
            Assert.Equal(owned ? "s" : "Hz", samples[0].CaptureCoordinateUnit);
            if (!owned)
            {
                var result = Assert.Single(run.SpectrumEnvelopeResults);
                Assert.Equal("Pass", result.Verdict);
                Assert.Equal(1001, Assert.Single(result.Bands).Points);
                Assert.Equal(samples[0].CaptureId, result.CaptureId);
                Assert.Equal(samples[0].StepRunId, result.StepRunId);
                Assert.All(samples, sample => Assert.Null(sample.CaptureCoordinateEnd));
            }
            var expected = fixture["expected"]!;
            for (int index = 0; index < samples.Length; index++)
            {
                Assert.Equal(expected[owned ? "times" : "frequencies"]![index]!.GetValue<double>(), samples[index].CaptureCoordinate!.Value, 10);
                Assert.Equal(expected["amplitudes"]![index]!.GetValue<double>(), samples[index].Value, 10);
            }
        }
        await worker.LoadPlanAsync(path);
    }

    private sealed class ImmediateProgress : IProgress<OpenTapProgress>
    {
        private int _data; public int DataFrames => Volatile.Read(ref _data);
        public void Report(OpenTapProgress value) { if (value.Sample is not null || value.CaptureSamples is { Length: > 0 }) _ = Interlocked.Increment(ref _data); }
    }
    private sealed class WorkerEvidence(string root, string scenario) : IDisposable
    {
        private OpenTapRunSummary? _summary;
        private static string FileDigest(string path) => Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(path)));
        public void Record(OpenTapRunSummary summary) => _summary = summary;
        public void Dispose()
        {
            var destination = Environment.GetEnvironmentVariable("HARDWARETEST_HELPER_EVIDENCE"); if (string.IsNullOrWhiteSpace(destination)) return;
            var directory = Path.Combine(Path.GetFullPath(destination), scenario); Assert.False(Directory.Exists(directory), "Evidence attempt must be fresh."); _ = Directory.CreateDirectory(directory);
            foreach (var name in new[] { "worker-transport-script.json", "wire.log", "provider-terminal.json", "provider-violations.log", "fixture-ready", "provider-opened", "provider-entered", "provider-stop-observed", "provider-returning", "provider-interface-cleared", "provider-released" })
                if (File.Exists(Path.Combine(root, name))) File.Copy(Path.Combine(root, name), Path.Combine(directory, name));
            File.WriteAllText(Path.Combine(directory, "summary.json"), JsonSerializer.Serialize(_summary));
            File.WriteAllText(Path.Combine(directory, "consumer.json"), JsonSerializer.Serialize(new
            {
                Framework = RuntimeInformation.FrameworkDescription,
                Rid = RuntimeInformation.RuntimeIdentifier,
                HardwareValidated = false,
                SourceReferences = false,
                TapVersion = PublishedInstrumentComponents.BundledVersion,
                TapSha256 = PublishedInstrumentComponents.BundledSha256,
                WorkerFixtureSha256 = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(FixturePath())))
            }));
            var manifest = Directory.GetFiles(directory).ToDictionary(path => Path.GetFileName(path)!, FileDigest);
            File.WriteAllText(Path.Combine(directory, "files.json"), JsonSerializer.Serialize(manifest));
        }
    }

    private static void CheckTerminal(string root)
    {
        Assert.False(File.Exists(Path.Combine(root, "provider-violations.log")), "Any unexpected provider call is a permanent failure.");
        using var receipt = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(root, "provider-terminal.json")));
        var value = receipt.RootElement;
        Assert.Equal(1, value.GetProperty("Opens").GetInt32()); Assert.Equal(1, value.GetProperty("Closes").GetInt32());
        Assert.Equal(value.GetProperty("Expected").GetInt32(), value.GetProperty("Consumed").GetInt32());
        Assert.Equal(Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(Path.Combine(root, "worker-transport-script.json")))), value.GetProperty("ScriptSha256").GetString());
    }
    private static async Task Marker(string root, string name)
    {
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        while (!File.Exists(Path.Combine(root, name))) await Task.Delay(10, stop.Token);
    }
}
