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
using InstrumentComponents.OpenTap;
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
    private static PhysicalAdmissionFixture PreparePhysicalFixture(string root, string planPath)
    {
        var sidecar = Path.ChangeExtension(planPath, ".program.json");
        if (!File.Exists(sidecar)) File.WriteAllText(sidecar, "{}");
        return PhysicalAdmissionFixture.Create(root, planPath, sidecar);
    }
    private static Task ApplyQualificationIdentity(OpenTapWorkerClient worker)
        => worker.ApplyStationAndDutAsync(new StationProfile(new Dictionary<string, string>()),
            new DutIdentity("QUALIFIED-DUT") { OperatorName = "Qualification operator" });
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Actual_worker_executes_saved_legacy_and_owned_capture_and_calibrated_results(bool owned)
    {
        using var root = new TempDataDirectory(); using var evidence = new WorkerEvidence(root.Path, owned ? "scope-owned" : "scope-legacy"); var fixture = PrepareScript(root.Path, false); var path = SavePlan(root.Path, owned);
        using var station = PreparePhysicalFixture(root.Path, path);
        using var worker = new OpenTapWorkerClient(Settings(root.Path), safety: station.Interlock, executablePath: FixturePath()) { TestMachinePolicy = station.Policy };
        await worker.LoadPlanAsync(path); await ApplyQualificationIdentity(worker); var run = await worker.RunAsync().WaitAsync(TimeSpan.FromSeconds(45));
        evidence.Record(run); Assert.True(run.Result == RunResult.Passed, run.ErrorMessage);
        Assert.True(File.Exists(Path.Combine(root.Path, "recorded-cleanup")));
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
    public async Task Physical_worker_refusal_without_operator_and_dut_never_acquires_station_enable()
    {
        using var root = new TempDataDirectory();
        _ = PrepareScript(root.Path, false);
        var path = SavePlan(root.Path, owned: true);
        using var station = PreparePhysicalFixture(root.Path, path);
        using var worker = new OpenTapWorkerClient(Settings(root.Path), safety: station.Interlock,
            executablePath: FixturePath())
        { TestMachinePolicy = station.Policy };
        await worker.LoadPlanAsync(path);

        _ = await Assert.ThrowsAsync<InvalidOperationException>(() => worker.RunAsync());

        Assert.Equal(0, station.Interlock.Dispatches);
        Assert.False(File.Exists(Path.Combine(root.Path, "provider-entered")));
    }
    [Fact]
    public async Task Policy_replacement_after_worker_load_refuses_before_station_enable()
    {
        using var root = new TempDataDirectory();
        _ = PrepareScript(root.Path, false);
        var path = SavePlan(root.Path, owned: true);
        using var station = PreparePhysicalFixture(root.Path, path);
        using var worker = new OpenTapWorkerClient(Settings(root.Path), safety: station.Interlock,
            executablePath: FixturePath())
        { TestMachinePolicy = station.Policy };
        await worker.LoadPlanAsync(path); await ApplyQualificationIdentity(worker);
        File.AppendAllText(station.PolicyPath, " ");

        _ = await Assert.ThrowsAsync<InvalidOperationException>(() => worker.RunAsync());

        Assert.Equal(0, station.Interlock.Dispatches);
        Assert.False(File.Exists(Path.Combine(root.Path, "provider-entered")));
    }
    [Fact]
    public async Task Recovery_feedback_from_before_replacement_cannot_enable_a_fresh_worker()
    {
        using var root = new TempDataDirectory();
        _ = PrepareScript(root.Path, false);
        var path = SavePlan(root.Path, owned: true);
        using var station = PreparePhysicalFixture(root.Path, path);
        using (var first = new OpenTapWorkerClient(Settings(root.Path), safety: station.Interlock,
            executablePath: FixturePath())
        { TestMachinePolicy = station.Policy })
        {
            await first.LoadPlanAsync(path);
            await ApplyQualificationIdentity(first);
            station.Interlock.WithdrawOnAcquire = true;
            _ = await first.RunAsync().WaitAsync(TimeSpan.FromSeconds(20));
            Assert.False(station.Interlock.IsRecoveryConfirmed);
        }
        var stale = Assert.IsType<Core.Engine.PhysicalRecoveryFeedback>(station.Interlock.LastFeedback);
        station.Interlock.ReplayFeedback = true;
        station.Interlock.WithdrawOnAcquire = false;
        using var replacement = new OpenTapWorkerClient(Settings(root.Path), safety: station.Interlock,
            executablePath: FixturePath())
        { TestMachinePolicy = station.Policy };
        await replacement.LoadPlanAsync(path);
        await ApplyQualificationIdentity(replacement);
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => replacement.RunAsync());
        Assert.Contains("fresh independent", error.Message);
        Assert.Equal(1, station.Interlock.Dispatches);
        Assert.False(File.Exists(Path.Combine(root.Path, "provider-entered")));
        station.Interlock.ReplayFeedback = false;
        station.Interlock.IsRecoveryConfirmed = true;
        var run = await replacement.RunAsync().WaitAsync(TimeSpan.FromSeconds(45));
        Assert.NotEqual(stale.Challenge.SessionGeneration, station.Interlock.LastFeedback!.Challenge.SessionGeneration);
        Assert.Equal(2, station.Interlock.Dispatches);
        Assert.Equal(RunResult.Passed, run.Result);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Bounded_recovery_times_out_without_enable_even_when_latch_persistence_fails(bool failInvalidation)
    {
        using var root = new TempDataDirectory();
        _ = PrepareScript(root.Path, false);
        var path = SavePlan(root.Path, owned: true);
        using var station = PreparePhysicalFixture(root.Path, path);
        using var worker = new OpenTapWorkerClient(Settings(root.Path), safety: station.Interlock,
            executablePath: FixturePath())
        { TestMachinePolicy = station.Policy, ReadinessTimeout = TimeSpan.FromSeconds(2) };
        await worker.LoadPlanAsync(path);
        await ApplyQualificationIdentity(worker);
        station.Interlock.StallRecovery = true;
        station.Interlock.FailInvalidation = failInvalidation;
        try
        {
            var result = await worker.RunAsync().WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Equal(RunResult.Cancelled, result.Result);
        }
        catch (OperationCanceledException) { }
        station.Interlock.StallRecovery = false;
        _ = await Assert.ThrowsAsync<InvalidOperationException>(() => worker.RunAsync());
        Assert.Equal(0, station.Interlock.Dispatches);
        Assert.False(File.Exists(Path.Combine(root.Path, "provider-entered")));
    }

    [Fact]
    public async Task Failed_terminal_feedback_latches_physical_reuse_until_independent_recovery()
    {
        using var root = new TempDataDirectory();
        _ = PrepareScript(root.Path, false);
        var path = SavePlan(root.Path, owned: true);
        using var station = PreparePhysicalFixture(root.Path, path);
        station.Interlock.TerminalSafe = false;
        using var worker = new OpenTapWorkerClient(Settings(root.Path), safety: station.Interlock,
            executablePath: FixturePath())
        { TestMachinePolicy = station.Policy };
        await worker.LoadPlanAsync(path); await ApplyQualificationIdentity(worker);

        var failed = await worker.RunAsync().WaitAsync(TimeSpan.FromSeconds(45));
        Assert.Equal(RunResult.Error, failed.Result);
        Assert.False(station.Interlock.IsRecoveryConfirmed);
        Assert.NotNull(station.Interlock.RecoveryInvalidation);
        Assert.Equal(1, station.Interlock.Fallbacks);
        _ = await Assert.ThrowsAsync<InvalidOperationException>(() => worker.RunAsync());
        Assert.Equal(1, station.Interlock.Dispatches);
    }
    [Fact]
    public async Task Enable_withdrawal_before_dispatch_stops_generation_without_opening_provider()
    {
        using var root = new TempDataDirectory();
        _ = PrepareScript(root.Path, false);
        var path = SavePlan(root.Path, owned: true);
        using var station = PreparePhysicalFixture(root.Path, path);
        station.Interlock.WithdrawOnAcquire = true;
        using var worker = new OpenTapWorkerClient(Settings(root.Path), safety: station.Interlock,
            executablePath: FixturePath())
        { TestMachinePolicy = station.Policy };
        await worker.LoadPlanAsync(path); await ApplyQualificationIdentity(worker);

        var cancelled = await worker.RunAsync().WaitAsync(TimeSpan.FromSeconds(15));
        Assert.Equal(RunResult.Cancelled, cancelled.Result);
        Assert.False(File.Exists(Path.Combine(root.Path, "provider-entered")));
        Assert.False(station.Interlock.IsRecoveryConfirmed);
    }
    [Fact]
    public async Task Actual_worker_abort_keeps_provider_and_process_until_real_release_and_suppresses_late_frame()
    {
        using var root = new TempDataDirectory(); using var evidence = new WorkerEvidence(root.Path, "scope-abort"); _ = PrepareScript(root.Path, true); var path = SavePlan(root.Path, true);
        using var station = PreparePhysicalFixture(root.Path, path);
        using var worker = new OpenTapWorkerClient(Settings(root.Path), safety: station.Interlock, executablePath: FixturePath(), killTimeout: TimeSpan.FromSeconds(20)) { TestMachinePolicy = station.Policy };
        await worker.LoadPlanAsync(path); await ApplyQualificationIdentity(worker); var process = File.ReadAllText(Path.Combine(root.Path, "fixture-ready"));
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
        settings.NativeGpibEndpoints = [settings.NativeGpibEndpoints[0] with { EnableInterfaceClearOnSafetyStop = true, IoTimeoutMilliseconds = 120_000 }];
        var path = SavePlan(root.Path, owned: true);
        using var station = PreparePhysicalFixture(root.Path, path);
        using var worker = new OpenTapWorkerClient(settings, safety: station.Interlock, executablePath: FixturePath(), killTimeout: TimeSpan.FromSeconds(4)) { TestMachinePolicy = station.Policy };
        await worker.LoadPlanAsync(path); await ApplyQualificationIdentity(worker);
        var process = File.ReadAllText(Path.Combine(root.Path, "fixture-ready"));
        var run = worker.RunAsync();
        await Marker(root.Path, "provider-entered");
        worker.Abort(safetyStop: true);
        await Marker(root.Path, "provider-interface-parked");
        var summary = await run.WaitAsync(TimeSpan.FromSeconds(15));
        Assert.Equal(RunResult.Error, summary.Result);
        Assert.False(station.Interlock.IsRecoveryConfirmed);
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
        settings.NativeGpibEndpoints = [settings.NativeGpibEndpoints[0] with { EnableInterfaceClearOnSafetyStop = true, IoTimeoutMilliseconds = 120_000 }];
        var path = SavePlan(root.Path, owned: true);
        using var station = PreparePhysicalFixture(root.Path, path);
        using var worker = new OpenTapWorkerClient(settings, safety: station.Interlock, executablePath: FixturePath(), killTimeout: TimeSpan.FromSeconds(24)) { TestMachinePolicy = station.Policy };
        await worker.LoadPlanAsync(path); await ApplyQualificationIdentity(worker);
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
    [InlineData("recorded")]
    [InlineData("no-session")]
    [InlineData("unsafe-terminal")]
    [InlineData("unreadable")]
    [InlineData("unreadable-unsafe")]
    [InlineData("unreadable-unreleased")]
    [InlineData("answered-unreleased")]
    [InlineData("early-stop")]
    [InlineData("stop")]
    [InlineData("stop-unsafe")]
    [InlineData("stop-clear")]
    [InlineData("late-stop")]
    [InlineData("recording-stop")]
    [InlineData("program-changed")]
    [InlineData("unreleased")]
    [InlineData("unreleased-gpib")]
    public async Task Physical_identity_query_uses_the_station_permit_and_can_be_stopped(string scenario)
    {
        using var root = new TempDataDirectory();
        const string driver = "keysight.34461a";
        var unreadable = scenario is "unreadable" or "unreadable-unsafe" or "unreadable-unreleased";
        var query = Query("*IDN?", unreadable ? "garbled" : "Keysight,34461A,MY0000,1.0");
        if (scenario is "stop" or "stop-unsafe" or "stop-clear") query["blockUntilAbort"] = true;
        var transcript = new JsonArray { query, new JsonObject { ["kind"] = "close" } };
        await File.WriteAllTextAsync(Path.Combine(root.Path, "worker-transport-script.json"),
            new JsonObject { ["Address"] = Address, ["Script"] = transcript, ["InterfaceClear"] = scenario == "stop-clear" }.ToJsonString());
        var plan = new TestPlan();
        plan.ChildTestSteps.Add(new DeviceOperationStep
        {
            Name = "Voltage",
            Operation = "DmmRead",
            Instrument = new RegisteredInstrument { Name = "Meter", DriverId = driver, VisaAddress = Address },
        });
        var path = Path.Combine(root.Path, "meter.TapPlan");
        plan.Save(path);
        using var station = PreparePhysicalFixture(root.Path, path);
        var terminalSafe = scenario is not ("unsafe-terminal" or "stop-unsafe" or "unreadable-unsafe");
        station.Interlock.TerminalSafe = terminalSafe;
        var settings = new AppSettings
        {
            UseMockVisa = false,
            DataDirectory = root.Path,
            NativeGpibEndpoints = [new(Address, DriverId: driver) { EnableInterfaceClearOnSafetyStop = scenario == "stop-clear" }],
        };
        var bench = new BenchOperationCoordinator();
        using var worker = new OpenTapWorkerClient(settings, safety: station.Interlock, bench: bench,
            executablePath: FixturePath(), killTimeout: TimeSpan.FromSeconds(20))
        { TestMachinePolicy = station.Policy };
        var program = ProgramCatalog.FromFile(path);
        var target = new StationIdentityTarget(program.Id, program.Path, new(program.PlanSha256!, program.SidecarSha256),
            "Meter", null, "", settings.NativeGpibEndpoints[0], false, null);
        var dut = scenario == "no-session" ? new DutIdentity("") : new DutIdentity("QUALIFIED-DUT") { OperatorName = "Qualification operator" };
        var replies = new List<string>();
        Task Ask()
        {
            return worker.QueryStationIdentityAsync(target, dut, (reply, stop) =>
            {
                if (scenario == "recording-stop") worker.StopStationIdentity();
                stop.ThrowIfCancellationRequested();
                replies.Add(reply.Identity);
                return Task.CompletedTask;
            }, CancellationToken.None);
        }
        // The instrument has answered, and only the private Worker still has to close.
        if (scenario == "late-stop") worker.IdentityWorkerRetiring = worker.StopStationIdentity;
        // Release can fail during setup or after the instrument has answered.
        var unreleased = scenario switch
        {
            "unreleased" => "fail-setup-and-release.fixture",
            "unreleased-gpib" => "wrong-address-and-release.fixture",
            "unreadable-unreleased" or "answered-unreleased" => "fail-release.fixture",
            _ => null,
        };
        if (unreleased is not null) await File.WriteAllTextAsync(Path.Combine(root.Path, unreleased), "");
        if (scenario == "early-stop") await File.WriteAllTextAsync(Path.Combine(root.Path, "hold-dispatch.fixture"), "");
        if (scenario == "program-changed") await File.WriteAllTextAsync(Path.Combine(root.Path, "change-program.fixture"), path);
        var asking = Ask();
        if (scenario == "early-stop")
        {
            await Marker(root.Path, "dispatch-held");
            worker.StopRun(() => { });
        }
        if (scenario is "stop" or "stop-unsafe")
        {
            await Marker(root.Path, "provider-entered");
            Assert.False(asking.IsCompleted);
            // The shell Stop goes to the application client, which has no run of its own.
            worker.StopRun(() => { });
            await Marker(root.Path, "provider-stop-observed");
            await File.WriteAllTextAsync(Path.Combine(root.Path, "release-provider"), "");
        }
        if (scenario == "stop-clear")
        {
            // Only the interface clear ends this read.
            await Marker(root.Path, "provider-entered");
            worker.StopRun(() => { });
            await Marker(root.Path, "provider-interface-cleared");
        }

        if (scenario == "recorded")
        {
            await asking.WaitAsync(TimeSpan.FromSeconds(45));
        }
        else if (scenario is "early-stop" or "stop" or "stop-clear" or "late-stop" or "recording-stop")
        {
            _ = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => asking.WaitAsync(TimeSpan.FromSeconds(45)));
        }
        else
        {
            var error = await Assert.ThrowsAnyAsync<InvalidOperationException>(() => asking.WaitAsync(TimeSpan.FromSeconds(45)));
            // An open instrument must not read like an ordinary failure or stop, and the reason stays.
            Assert.Equal(!station.Interlock.IsRecoveryConfirmed,
                error.Message.Contains("did not confirm its safe state. Physical runs stay unavailable", StringComparison.Ordinal));
            const string reason = "Identity requires four fields";
            const string warning = "The station did not confirm its safe state. Physical runs stay unavailable until its recovery is confirmed.";
            if (unreleased == "fail-release.fixture")
            {
                Assert.Contains("Fixture failure in Dispose", error.Message, StringComparison.Ordinal);
                Assert.Equal(unreadable, error.Message.Contains(reason, StringComparison.Ordinal));
                Assert.EndsWith(Environment.NewLine + warning, error.Message, StringComparison.Ordinal);
            }
            else if (unreadable)
            {
                Assert.Equal(terminalSafe ? reason : reason + Environment.NewLine + warning, error.Message);
            }
            if (unreleased is not null) Assert.StartsWith(error.InnerException!.Message, error.Message, StringComparison.Ordinal);
        }

        Assert.Equal(scenario == "no-session" ? 0 : 1, station.Interlock.Dispatches);
        Assert.Equal(scenario == "recorded" ? 1 : 0, replies.Count);
        Assert.Equal(terminalSafe && unreleased is null, station.Interlock.IsRecoveryConfirmed);
        Assert.Null(bench.Current);
        if (scenario == "unreadable-unsafe")
        {
            _ = await Assert.ThrowsAnyAsync<InvalidOperationException>(() => Ask().WaitAsync(TimeSpan.FromSeconds(45)));
            Assert.Equal(1, station.Interlock.Dispatches);
            Assert.Empty(replies);
        }
        if (scenario == "no-session") return;
        if (unreleased is not null)
        {
            // Nothing proves that the connection closed, so the station stays unavailable.
            File.Delete(Path.Combine(root.Path, unreleased));
            _ = await Assert.ThrowsAnyAsync<InvalidOperationException>(() => Ask().WaitAsync(TimeSpan.FromSeconds(45)));
            Assert.Equal(1, station.Interlock.Dispatches);
            Assert.Empty(replies);
            return;
        }
        if (scenario == "early-stop")
        {
            // Nothing was opened, so the station stays available for the next query.
            Assert.False(File.Exists(Path.Combine(root.Path, "provider-opened")));
            File.Delete(Path.Combine(root.Path, "hold-dispatch.fixture"));
            await Ask().WaitAsync(TimeSpan.FromSeconds(45));
            _ = Assert.Single(replies);
            Assert.True(station.Interlock.IsRecoveryConfirmed);
        }
        if (scenario == "stop-unsafe")
        {
            // The station recovered meanwhile. A query stopped before it asks the station for
            // anything does not blame it for the earlier one.
            station.Interlock.IsRecoveryConfirmed = true;
            var next = Ask();
            worker.StopRun(() => { });
            _ = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => next.WaitAsync(TimeSpan.FromSeconds(45)));
            Assert.Equal((1, true), (station.Interlock.Dispatches, station.Interlock.IsRecoveryConfirmed));
        }
        CheckTerminal(root.Path);
        if (scenario is "stop" or "stop-unsafe") Assert.True(File.Exists(Path.Combine(root.Path, "provider-stop-observed")));
    }

    [Theory]
    [InlineData("tektronix.afg3022b", "AFG3022B", 1)]
    [InlineData("tektronix.afg31022", "AFG31022", 2)]
    public async Task Published_worker_uses_the_exact_commissioned_afg_channel(string driverId, string model, int channel)
    {
        using var root = new TempDataDirectory();
        var transcript = new JsonArray();
        var identity = $"TEKTRONIX,{model},A0001,1.0";
        var source = $":SOUR{channel}";
        var output = $":OUTP{channel}";
        void Identity()
        {
            transcript.Add(Query("*IDN?", identity));
            if (channel == 2) transcript.Add(Query(":SEQC:STAT?", "0"));
        }
        void Continuous()
        {
            if (channel == 2)
            {
                transcript.Add(Query(":SOUR2:RMOD?", "CONT"));
                return;
            }
            transcript.Add(Query($"{source}:FREQ:MODE?", "CW"));
            foreach (var mode in new[] { "BURS", "AM", "FM", "PM", "FSK", "PWM" })
                transcript.Add(Query($"{source}:{mode}:STAT?", "0"));
        }
        void Set(string command, string read, string reply)
        {
            transcript.Add(new JsonObject { ["kind"] = "write", ["message"] = command });
            transcript.Add(Query("*OPC?", "1"));
            transcript.Add(Query(read, reply));
        }
        void Envelope(bool readAmplitude)
        {
            transcript.Add(Query($"{source}:VOLT:UNIT?", "VPP"));
            transcript.Add(Query($"{output}:IMP?", "50"));
            if (readAmplitude) transcript.Add(Query($"{source}:VOLT:AMPL?", "1"));
            transcript.Add(Query($"{source}:VOLT:OFFS?", "0"));
            transcript.Add(Query($"{source}:VOLT:LIM:LOW?", "-5"));
            transcript.Add(Query($"{source}:VOLT:LIM:HIGH?", "5"));
        }

        Identity(); Continuous();
        transcript.Add(Query($"{source}:FREQ:FIX?", "1000"));
        Identity(); Continuous();
        transcript.Add(Query($"{output}:STAT?", "0"));
        foreach (var index in new[] { 1, 2 })
        {
            foreach (var parameter in new[] { "FREQ", "VOLT" })
                transcript.Add(Query($":SOUR{index}:{parameter}:CONC:STAT?", "0"));
        }
        transcript.Add(Query($"{source}:FUNC:SHAP?", "SIN"));
        Envelope(readAmplitude: false);
        Set($"{source}:VOLT:AMPL 1.00000000000E+00", $"{source}:VOLT:AMPL?", "1");
        Identity(); Continuous();
        transcript.Add(Query($"{source}:FUNC:SHAP?", "SIN"));
        transcript.Add(Query($"{source}:FREQ:FIX?", "1000"));
        transcript.Add(Query($"{source}:COMB:FEED?", "\"\""));
        Envelope(readAmplitude: true);
        Set($"{output}:STAT ON", $"{output}:STAT?", "1");
        Identity();
        Set($"{output}:STAT OFF", $"{output}:STAT?", "0");

        var instrument = new RegisteredInstrument { Name = "Source", DriverId = driverId, VisaAddress = Address, ExecutionPolicy = DeviceExecutionPolicy.OwnedWorkflows };
        var plan = new TestPlan();
        plan.ChildTestSteps.Add(new DeviceOperationStep { Instrument = instrument, Operation = "FunctionGeneratorReadFrequency", PublicationPolicy = CatalogPublicationPolicy.TypedV1 });
        plan.ChildTestSteps.Add(new DeviceOperationStep { Instrument = instrument, Operation = "FunctionGeneratorProgramAmplitude", Arguments = "value=1; amplitude_unit=Vpp; maximum_error=0.01" });
        plan.ChildTestSteps.Add(new DeviceOperationStep { Instrument = instrument, Operation = "FunctionGeneratorOutputEnable", Arguments = "enabled=true" });
        plan.ChildTestSteps.Add(new DeviceOperationStep { Instrument = instrument, Operation = "FunctionGeneratorOutputEnable", Arguments = "enabled=false" });
        var run = await RunPublishedDevice(root.Path, plan, driverId, $"BasicContinuousOutputProgrammingAuthorized;Ch{channel}", transcript);
        Assert.True(run.Result == RunResult.Passed, run.ErrorMessage);
        var frequency = Assert.Single(run.Samples, row => row.Unit == "Hz");
        Assert.Equal(1000, frequency.Value);
        Assert.Equal("Hz", frequency.Unit);
        Assert.Equal("Source", frequency.AuthoredLogicalSlot);
        var amplitude = Assert.Single(run.Samples, row => row.Unit == "Vpp");
        Assert.Equal(1, amplitude.Value);
        Assert.Equal("False", amplitude.InstrumentResult!.Parameters["MeasuredElectricalAccuracyClaim"]);
    }

    [Theory]
    [InlineData(false, "dBV", "dBV", RunResult.Passed, false)]
    [InlineData(false, "dBV", "", RunResult.Failed, false)]
    [InlineData(true, "dBV", "dBV", RunResult.Passed, false)]
    [InlineData(true, "dBV", "dBm", RunResult.Failed, false)]
    [InlineData(true, "dBm", "", RunResult.Passed, false)]
    [InlineData(true, "dBV", "dBV", RunResult.Error, false)]
    [InlineData(false, "dBV", "", RunResult.Passed, true)]
    public async Task Published_worker_retains_marker_amplitude_and_only_applies_matching_bounds(
        bool typed, string unit, string limitUnit, RunResult result, bool series)
    {
        using var root = new TempDataDirectory();
        var instrument = new RegisteredInstrument
        {
            Name = "Analyzer",
            DriverId = "keysight.hp3585b",
            VisaAddress = Address,
            ExecutionPolicy = series ? DeviceExecutionPolicy.OwnedWorkflows : DeviceExecutionPolicy.LegacySeparateCalls
        };
        var plan = new TestPlan();
        var transcript = new JsonArray();
        void Impedance(string command, int ohms)
        {
            transcript.Add(new JsonObject { ["kind"] = "status", ["value"] = 0 });
            transcript.Add(new JsonObject { ["kind"] = "write", ["message"] = command });
            transcript.Add(new JsonObject { ["kind"] = "status", ["value"] = 0 });
            plan.ChildTestSteps.Add(new DeviceOperationStep { Instrument = instrument, Operation = "SpectrumAnalyzerSetInputImpedance", Arguments = $"ohms={ohms}" });
        }

        // HP 3585B retained I3 calibration and uncalibrated I1 dBV cases from the public Keysight release.
        var dbm = unit == "dBm";
        if (dbm) Impedance("I3", 75);
        Impedance("I1", 1000000);
        var screen = $"REF -10.0 {unit} \r\nMARKER 1 000 000.0 Hz    \r\n5 dB/DIV \r\nRANGE {(dbm ? "28.2" : "17.0")} {unit} \r\n{(dbm ? "-31.50" : "-42.75")} {unit}    \r\nSTART 950 000.0 Hz    \r\nSTOP 1 050 000.0 Hz \r\nRBW 1 KHz  \r\nVBW 300 Hz \r\nST 1.0 SEC  \r\n";
        JsonObject Status()
        {
            return new() { ["kind"] = "status", ["value"] = 0 };
        }
        JsonObject Screen(string response)
        {
            return new() { ["kind"] = "raw", ["message"] = "D7,T4", ["response"] = response, ["maxBytes"] = 173 };
        }
        void NormalizeDisplay()
        {
            foreach (var command in new[] { "DG", "OF0", "NL0", "CN0", "CL" })
                transcript.Add(new JsonObject { ["kind"] = "write", ["message"] = command });
        }
        if (dbm)
        {
            transcript.Add(Status());
            NormalizeDisplay();
            transcript.Add(Screen(screen));
            transcript.Add(Query("D2,T6", "+  1000000.0,-  31.50E-0"));
            transcript.Add(Status());
            plan.ChildTestSteps.Add(new DeviceOperationStep { Instrument = instrument, Operation = "SpectrumAnalyzerMarkerX", Channel = "marker-x" });
        }
        transcript.Add(Status());
        transcript.Add(Screen(screen));
        NormalizeDisplay();
        transcript.Add(Screen(result == RunResult.Error ? screen.Replace("-42.75 dBV", "-42.75 dBm", StringComparison.Ordinal) : screen));
        if (result != RunResult.Error)
        {
            transcript.Add(Query("D2,T6", dbm ? "+  1000000.0,-  31.50E-0" : "+  1000000.0,-  42.75E-0"));
            transcript.Add(Status());
        }
        plan.ChildTestSteps.Add(series ? new DeviceScalarSeriesStep
        {
            Instrument = instrument,
            Operation = "SpectrumAnalyzerMarkerY",
            Unit = InstrumentComponents.Drivers.Catalog.Unit.Dbv,
            Channel = "marker-y",
            Count = 1
        } : new DeviceOperationStep
        {
            Instrument = instrument,
            Operation = "SpectrumAnalyzerMarkerY",
            Channel = "marker-y",
            PublicationPolicy = typed ? CatalogPublicationPolicy.TypedV1 : CatalogPublicationPolicy.LegacyCompatibleV1,
            LimitLow = -50,
            LimitHigh = -20,
            MarkerLimitUnit = limitUnit
        });
        var run = await RunPublishedDevice(root.Path, plan, instrument.DriverId, "QualifiedNativeTraceNormalModeConfirmed", transcript);
        Assert.Equal(result, run.Result);
        if (result == RunResult.Error)
        {
            Assert.Empty(run.Samples);
            return;
        }
        if (dbm)
        {
            var frequency = Assert.Single(run.Samples, row => row.Channel == "marker-x");
            Assert.Equal(1000000, frequency.Value);
            Assert.Equal("Hz", frequency.Unit);
        }
        var marker = Assert.Single(run.Samples, row => row.Channel == "marker-y");
        Assert.Equal(dbm ? -31.5 : -42.75, marker.Value);
        Assert.Equal(unit, marker.Unit);
        Assert.False(marker.HistoryEnabled);
        if (series)
        {
            Assert.NotNull(marker.WorkflowObservation);
            Assert.Null(marker.LimitLow);
            return;
        }
        Assert.Equal(result == RunResult.Passed ? "Pass" : "Fail", marker.RowVerdict);
        Assert.Equal(result == RunResult.Passed ? -50.0 : null, marker.LimitLow);
        Assert.Equal(result == RunResult.Passed ? -20.0 : null, marker.LimitHigh);
        if (typed)
            Assert.Equal(dbm ? "Dbm" : "Dbv", marker.InstrumentUnit);
    }

    private static JsonObject Query(string message, string response) => new()
    {
        ["kind"] = "query",
        ["message"] = message,
        ["response"] = response
    };

    private static void NameQualificationSteps(TestPlan plan)
    {
        var index = 0;
        foreach (var step in OpenTapStepTree.Flatten(plan))
            step.Name = $"Qualification {++index} {step.Name}";
    }

    private static async Task<OpenTapRunSummary> RunPublishedDevice(string root, TestPlan plan, string driver, string commissioning, JsonArray transcript)
    {
        transcript.Add(new JsonObject { ["kind"] = "close" });
        var script = new JsonObject { ["Address"] = Address, ["Script"] = transcript };
        await File.WriteAllTextAsync(Path.Combine(root, "worker-transport-script.json"), script.ToJsonString());
        NameQualificationSteps(plan);
        var path = Path.Combine(root, "device.TapPlan");
        plan.Save(path);
        var sidecar = Path.ChangeExtension(path, ".program.json");
        if (!File.Exists(sidecar)) await File.WriteAllTextAsync(sidecar, "{}");
        var settings = new AppSettings
        {
            UseMockVisa = false,
            DataDirectory = root,
            ExportOpenTapResults = true,
            NativeGpibEndpoints = [new(Address, MaxMessageBytes: 1000000, DriverId: driver, Commissioning: commissioning)]
        };
        using var station = PhysicalAdmissionFixture.Create(root, path, sidecar);
        using var worker = new OpenTapWorkerClient(settings, safety: station.Interlock, executablePath: FixturePath())
        { TestMachinePolicy = station.Policy };
        await worker.LoadPlanAsync(path);
        await worker.ApplyStationAndDutAsync(new StationProfile(new Dictionary<string, string>()),
            new DutIdentity("QUALIFIED-DUT") { OperatorName = "Qualification operator" });
        var run = await worker.RunAsync().WaitAsync(TimeSpan.FromSeconds(45));
        Assert.True(File.Exists(Path.Combine(root, "provider-released")), run.ErrorMessage);
        CheckTerminal(root);
        return run;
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
        if (scenario == "hp3585b-owned-zero-span") commissioning = commissioning.PadRight(18500);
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
        NameQualificationSteps(plan);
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
        var sidecarPath = Path.ChangeExtension(path, ".program.json");
        if (!File.Exists(sidecarPath)) await File.WriteAllTextAsync(sidecarPath, "{}");
        var settings = new AppSettings
        {
            UseMockVisa = false,
            DataDirectory = root.Path,
            ExportOpenTapResults = true,
            NativeGpibEndpoints = [new(Address, MaxMessageBytes: 1000000, DriverId: driver, Commissioning: commissioning, UngatedZeroSpanNormalModeConfirmed: dc ? null : true)]
        };
        using var station = PhysicalAdmissionFixture.Create(root.Path, path, sidecarPath);
        using var worker = new OpenTapWorkerClient(settings, safety: station.Interlock, executablePath: FixturePath())
        { TestMachinePolicy = station.Policy };
        await worker.LoadPlanAsync(path);
        await worker.ApplyStationAndDutAsync(new StationProfile(new Dictionary<string, string>()),
            new DutIdentity("QUALIFIED-DUT") { OperatorName = "Qualification operator" });
        var execution = selected ? worker.RunSelectionAsync(worker.StepTree.First().Path) : worker.RunAsync();
        var run = await execution.WaitAsync(TimeSpan.FromSeconds(45)); evidence.Record(run); Assert.True(run.Result == RunResult.Passed, run.ErrorMessage); CheckTerminal(root.Path);
        Assert.Equal(1, station.Interlock.Dispatches);
        if (scenario == "hp3585b-owned-zero-span") await CommissioningTests.VerifyCompositeAsync(root, run, commissioning);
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
