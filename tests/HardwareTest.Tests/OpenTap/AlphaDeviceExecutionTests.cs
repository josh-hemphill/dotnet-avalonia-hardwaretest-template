using HardwareTest.Core.Hardware;
using HardwareTest.Core.Runs;
using HardwareTest.Core.Settings;
using HardwareTest.OpenTap.Host;
using HardwareTest.OpenTap.Host.Worker;
using HardwareTest.OpenTap.Plugins.Basic;
using HardwareTest.OpenTap.Plugins.Instruments;
using HardwareTest.Tests.Fixtures;
using HardwareTest.Tests.Hardware;
using OpenTap;
using Xunit;
using static HardwareTest.Tests.OpenTap.AlphaDevicePlanFixture;

namespace HardwareTest.Tests.OpenTap;

[Collection("OpenTapSerial")]
public sealed class AlphaDeviceExecutionTests
{
    public AlphaDeviceExecutionTests() => _ = PublishedLibraryMetadataFixture.Assembly;

    [Theory]
    [InlineData(2, RunResult.Passed, "Pass")]
    [InlineData(0.5, RunResult.Failed, "Fail")]
    public async Task Registered_typed_read_preserves_configured_channel_limits_and_receipt_in_worker_and_csv(
        double upper, RunResult verdict, string rowVerdict)
    {
        using var root = new TempDataDirectory();
        var path = Path.Combine(root.Path, "typed-read.TapPlan");
        var plan = new TestPlan();
        plan.ChildTestSteps.Add(new DeviceOperationStep
        {
            Name = "DMM integration readback",
            Operation = "DmmReadNplc",
            Channel = "fixture.integration",
            LimitLow = 0.2,
            LimitHigh = upper,
            Instrument = new RegisteredInstrument
            {
                Name = "Qualified Agilent DMM",
                DriverId = "keysight.34401a",
                Commissioning = "GpibScpiConfirmed",
                VisaAddress = "MOCK::DMM"
            }
        });
        plan.Save(path);
        using var worker = new OpenTapWorkerClient(new AppSettings { UseMockVisa = true, DataDirectory = root.Path, ExportOpenTapResults = true });
        await worker.LoadPlanAsync(path);
        var run = await worker.RunAsync().WaitAsync(TimeSpan.FromSeconds(30));
        Assert.True(run.Result == verdict, run.ErrorMessage);
        var sample = Assert.Single(run.Samples);
        Assert.Equal("fixture.integration", sample.Channel);
        Assert.Equal(1, sample.Value);
        Assert.Equal("NPLC", sample.Unit);
        Assert.Equal(0.2, sample.LimitLow);
        Assert.Equal(upper, sample.LimitHigh);
        Assert.Equal(rowVerdict, sample.RowVerdict);
        Assert.True(sample.TimestampIsHostReceipt);
        var publication = Assert.IsType<InstrumentResultProvenance>(sample.InstrumentResult);
        Assert.Equal("keysight.34401a", publication.Parameters["HardwareTestDriverId"]);
        var declaration = Assert.Single(CommissioningKey.Resolve(new TestRunRecord
        {
            Samples = run.Samples,
            Steps = run.Steps,
            Commissioning = run.Commissioning,
            CommissioningUses = run.CommissioningUses,
        }));
        Assert.Equal("GpibScpiConfirmed", declaration.Value);
        Assert.Equal(CommissioningKey.Prefix + declaration.Key.Sha256, publication.Parameters["HardwareTestHostCommissioning"]);
        var results = Path.Combine(root.Path, "runs", run.RunId, "opentap-results");
        var index = File.ReadAllText(Path.Combine(results, "InstrumentComponents.Publications.csv"));
        Assert.Contains($"{sample.StepRunId:D},{publication.Table},{publication.PublicationId},{sample.Timestamp:O}", index);
        Assert.Contains("HardwareTestLimitHigh", index);
        Assert.Contains($"{sample.StepRunId:D},{publication.PublicationId},1,PowerLineCycle,NPLC,Valid",
            File.ReadAllText(Path.Combine(results, publication.Table + ".csv")));
    }

    [Fact]
    public async Task Saved_trace_setting_applies_to_the_next_run_of_a_running_Worker()
    {
        using var root = new TempDataDirectory();
        var path = Path.Combine(root.Path, "traced.TapPlan");
        var plan = new TestPlan();
        plan.ChildTestSteps.Add(new DeviceOperationStep
        {
            Name = "Identify source",
            Operation = "QueryIdentity",
            Instrument = new RegisteredInstrument { Name = "Source", DriverId = "keysight.33220a", VisaAddress = "MOCK::33220" },
        });
        plan.Save(path);
        var settings = new AppSettings { UseMockVisa = true, DataDirectory = root.Path };
        using var worker = new OpenTapWorkerClient(settings);
        await worker.LoadPlanAsync(path);

        async Task<string> RunAsync(bool trace, bool selection = false)
        {
            settings.TraceInstrumentIo = trace;
            var run = await (selection ? worker.RunSelectionAsync("Identify source") : worker.RunAsync()).WaitAsync(TimeSpan.FromSeconds(30));
            Assert.True(run.Result == RunResult.Passed, run.ErrorMessage);
            return Path.Combine(root.Path, "runs", run.RunId, InstrumentIoTrace.FileName);
        }

        Assert.False(File.Exists(await RunAsync(trace: false)));
        foreach (var selection in new[] { false, true })
        {
            var text = InstrumentIoTraceTests.ReadFinished(Path.GetDirectoryName(await RunAsync(trace: true, selection))!);
            Assert.Contains("-- step: Identify source", text);
            Assert.Contains("MOCK::33220 > query \"*IDN?\"", text);
        }
        Assert.False(File.Exists(await RunAsync(trace: false)));
    }

    [Fact]
    public async Task Trace_file_error_leaves_the_run_alone_and_reaches_the_operator_log_as_a_warning()
    {
        using var root = new TempDataDirectory();
        // A folder in the place of the file makes the Worker's open fail on every platform.
        _ = Directory.CreateDirectory(Path.Combine(root.Path, "runs", "blocked", InstrumentIoTrace.FileName));
        var entries = new System.Collections.Concurrent.ConcurrentQueue<Serilog.Events.LogEvent>();
        using var logger = new Serilog.LoggerConfiguration().MinimumLevel.Information().WriteTo.Sink(new QueueSink(entries)).CreateLogger();
        using var worker = new OpenTapWorkerClient(new AppSettings { UseMockVisa = true, DataDirectory = root.Path, TraceInstrumentIo = true }, logger);
        var path = Path.Combine(root.Path, "blocked.TapPlan");
        var plan = new TestPlan();
        plan.ChildTestSteps.Add(new DeviceOperationStep
        {
            Name = "Identify source",
            Operation = "QueryIdentity",
            Instrument = new RegisteredInstrument { Name = "Source", DriverId = "keysight.33220a", VisaAddress = "MOCK::33220" },
        });
        plan.Save(path);
        await worker.LoadPlanAsync(path);

        var run = await worker.RunAsync(runId: "blocked").WaitAsync(TimeSpan.FromSeconds(30));

        Assert.True(run.Result == RunResult.Passed, run.ErrorMessage);
        Assert.True(SpinWait.SpinUntil(() => entries.Any(entry => entry.Level == Serilog.Events.LogEventLevel.Warning
            && entry.RenderMessage().Contains("Instrument I/O trace stopped", StringComparison.Ordinal)), TimeSpan.FromSeconds(10)));
        Assert.DoesNotContain(entries, entry => entry.RenderMessage().Contains("[INF]", StringComparison.Ordinal));
    }

    private sealed class QueueSink(System.Collections.Concurrent.ConcurrentQueue<Serilog.Events.LogEvent> entries) : Serilog.Core.ILogEventSink
    {
        public void Emit(Serilog.Events.LogEvent logEvent) => entries.Enqueue(logEvent);
    }

    [Fact]
    public async Task Uncommissioned_33220_saved_identity_and_frequency_use_legacy_read_only_profile()
    {
        using var root = new TempDataDirectory();
        var path = Path.Combine(root.Path, "legacy-source.TapPlan");
        var source = new RegisteredInstrument { Name = "Source", DriverId = "keysight.33220a", VisaAddress = "MOCK::33220" };
        var plan = new TestPlan();
        plan.ChildTestSteps.Add(new DeviceOperationStep { Name = "Identify source", Instrument = source, Operation = "QueryIdentity" });
        plan.ChildTestSteps.Add(new DeviceOperationStep { Name = "Read frequency", Instrument = source, Operation = "FunctionGeneratorReadFrequency", Channel = "source.frequency" });
        plan.Save(path);
        using var worker = new OpenTapWorkerClient(new AppSettings { UseMockVisa = true, DataDirectory = root.Path });
        await worker.LoadPlanAsync(path);
        var run = await worker.RunAsync().WaitAsync(TimeSpan.FromSeconds(30));
        Assert.True(run.Result == RunResult.Passed, run.ErrorMessage);
        var readback = Assert.Single(run.Samples);
        Assert.Equal("source.frequency", readback.Channel);
        Assert.Equal(1000, readback.Value);
        Assert.Equal("Hz", readback.Unit);
        Assert.DoesNotContain("FunctionGeneratorSetAmplitude", DeviceDriverCatalog.AvailableOperations(source.Binding));
        var commissioned = source.Binding with { Commissioning = "NormalModeOutputProgrammingAuthorized" };
        Assert.Contains("FunctionGeneratorProgramAmplitude", DeviceDriverCatalog.AvailableOperations(commissioned));
        Assert.DoesNotContain("FunctionGeneratorProgramAmplitude", Assert.IsAssignableFrom<IReadOnlyList<string>>(DeviceDriverCatalog.ManagedTextOperations(commissioned)));
        Assert.Contains("commissioned station connector", DeviceDriverCatalog.ArgumentHelp(commissioned, "FunctionGeneratorProgramAmplitude"));
    }

    [Fact]
    public async Task Managed_station_refuses_commissioned_programming_before_opening_the_source()
    {
        using var root = new TempDataDirectory();
        var path = Path.Combine(root.Path, "guarded-source.TapPlan");
        var source = new RegisteredInstrument
        {
            Name = "Source",
            DriverId = "keysight.33220a",
            VisaAddress = "MOCK::33220",
            Commissioning = "NormalModeOutputProgrammingAuthorized"
        };
        var plan = new TestPlan();
        plan.ChildTestSteps.Add(new DeviceOperationStep
        {
            Instrument = source,
            Operation = "FunctionGeneratorProgramAmplitude",
            Arguments = "value=0.5; amplitude_unit=Vrms; maximum_error=0.01"
        });
        plan.Save(path);
        var broker = new StrictBroker();
        var session = new OpenTapSession(new AppSettings { UseMockVisa = true, DataDirectory = root.Path }, visaBroker: broker);
        await session.LoadPlanAsync(path);
        Assert.False(Assert.Single(session.InstrumentSlots).SupportsIdentityQuery);
        var run = await session.RunAsync().WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(RunResult.Error, run.Result);
        Assert.Contains("commissioned station connector", run.ErrorMessage);
        Assert.Equal(0, broker.Opens);
    }

    [Theory]
    [InlineData("NAN")]
    [InlineData("+9.91000000E+37")]
    public async Task A_reply_that_is_not_a_number_never_passes_an_upper_limit(string reply)
    {
        using var root = new TempDataDirectory();
        var broker = new QualifiedDmmBroker(reply);
        var host = new OpenTapSession(new AppSettings { UseMockVisa = true, CrashEnabled = false, DataDirectory = root.Path }, visaBroker: broker);
        await host.LoadPlanAsync(SaveOverloadPlan(root.Path, overload: false));
        var result = await host.RunAsync().WaitAsync(TimeSpan.FromSeconds(20));
        Assert.Equal(1, broker.Queries);
        Assert.Contains(result.Result, new[] { RunResult.Failed, RunResult.Error });
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Commissioned_DMM_overload_is_not_a_zero_sample_and_true_zero_remains_valid_in_host_worker_records_and_reports(bool overload)
    {
        using var root = new TempDataDirectory();
        var path = SaveOverloadPlan(root.Path, overload);
        var broker = new QualifiedDmmBroker(overload);
        var settings = new AppSettings { UseMockVisa = true, CrashEnabled = false, DataDirectory = root.Path, ExportOpenTapResults = true, EmbedPlotsInReport = true };
        var host = new OpenTapSession(settings, visaBroker: broker);
        await host.LoadPlanAsync(path);
        var result = await host.RunAsync().WaitAsync(TimeSpan.FromSeconds(20));
        Assert.Equal(overload ? RunResult.Failed : RunResult.Passed, result.Result);
        Assert.Equal(1, broker.Opens); Assert.Equal(1, broker.Queries); Assert.Equal(1, broker.Closes);
        var step = Assert.Single(result.Steps);
        if (overload)
        {
            Assert.Empty(result.Samples);
            Assert.Contains("Overload: no valid measurement (V)", step.OutcomeDetail);
            Assert.Contains("keysight.34401a [MOCK::AGILENT-OVERLOAD]", step.OutcomeDetail);
            Assert.Contains("Overload", Assert.Single(host.StepTree).KeyValue);
            var csv = Assert.Single(Directory.GetFiles(Path.Combine(root.Path, "runs", result.RunId, "opentap-results"), "MeasurementOutcome.csv"));
            Assert.True(File.Exists(Path.Combine(root.Path, "runs", result.RunId, "opentap-results", "HardwareTest.AuthoredSlots.csv")));
            Assert.Contains("MeasurementOutcome", Path.GetFileName(csv));
            Assert.Contains("Overload,V,MOCK::AGILENT-OVERLOAD", File.ReadAllText(csv));
        }
        else
        {
            var sample = Assert.Single(result.Samples); Assert.Equal(0, sample.Value); Assert.Equal("V", sample.Unit);
            Assert.Null(step.OutcomeDetail);
        }
        var store = new FileRunStore(root.RunsDirectory);
        var record = new TestRunRecord { RunId = result.RunId, PlanId = "qualified-dmm", PlanName = "Qualified DMM (simulated)", StartedAt = result.StartedAt, CompletedAt = result.CompletedAt, Result = result.Result, Samples = [.. result.Samples], Steps = [.. result.Steps], Commissioning = result.Commissioning, CommissioningUses = result.CommissioningUses };
        await store.SaveAsync(record);
        var saved = (await store.LoadAsync(record.RunId))!;
        Assert.Equal(overload ? 0 : 1, saved.Samples.Count);
        Assert.Equal(step.OutcomeDetail, Assert.Single(saved.Steps).OutcomeDetail);
        using var reports = new Core.Reporting.TypstReportService(store, settings);
        var reportFiles = await reports.GenerateReportsAsync(saved, [ReportKinds.Status, ReportKinds.Certification]);
        Assert.Equal(2, reportFiles.Count);
        foreach (var report in reportFiles)
        {
            var text = ReadPdfText(report.PdfPath);
            if (overload) Assert.Contains("Overload: no valid measurement", text);
            else Assert.DoesNotContain("Overload", text);
        }
        using var worker = new OpenTapWorkerClient(settings);
        await worker.LoadPlanAsync(path);
        var remote = await worker.RunAsync().WaitAsync(TimeSpan.FromSeconds(30));
        Assert.Equal(result.Result, remote.Result);
        Assert.Equal(overload ? 0 : 1, remote.Samples.Count);
        Assert.Equal(step.OutcomeDetail, Assert.Single(remote.Steps).OutcomeDetail);
        if (overload)
        {
            await worker.LoadPlanAsync(SaveOverloadPlan(root.Path, false));
            var next = await worker.RunAsync().WaitAsync(TimeSpan.FromSeconds(30));
            Assert.Equal(RunResult.Passed, next.Result);
            Assert.Equal(0, Assert.Single(next.Samples).Value);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Pause_finishes_current_reply_gates_next_device_operation_and_resume_or_stop_releases_owned_resource(bool stop)
    {
        using var root = new TempDataDirectory();
        var broker = new HeldReplyBroker();
        var session = new OpenTapSession(new() { UseMockVisa = true, DataDirectory = root.Path }, visaBroker: broker);
        var path = SavePausePlan(root.Path);
        await session.LoadPlanAsync(path);
        var run = session.RunAsync();
        await broker.Entered.Task.WaitAsync(TimeSpan.FromSeconds(15));
        session.Pause();
        _ = broker.Release.TrySetResult();
        await broker.Returned.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await Task.Delay(300);
        Assert.False(broker.Following.Task.IsCompleted);
        Assert.False(run.IsCompleted);
        if (stop) session.Abort(); else session.Resume();
        var result = await run.WaitAsync(TimeSpan.FromSeconds(15));
        Assert.Equal(stop ? RunResult.Cancelled : RunResult.Passed, result.Result);
        Assert.Equal(stop ? 1 : 2, broker.Queries);
        Assert.Equal(stop ? "Cancelled" : "Pass", result.Steps.Single(step => step.StepType.StartsWith("Following current", StringComparison.Ordinal)).OutcomeLabel);
        Assert.Equal(stop ? "Cancelled" : "Pass", session.StepTree.Single(step => step.Name == "Following current").Verdict);
        if (!stop)
        {
            Assert.Equal(new[] { 1.25, 0.005 }, result.Samples.Select(sample => sample.Value));
            Assert.Equal(new[] { "V", "A" }, result.Samples.Select(sample => sample.Unit));
        }
        Assert.Equal(1, broker.Opens); Assert.Equal(1, broker.Closes);
        broker.Arm(); _ = broker.Release.TrySetResult();
        var next = await session.RunAsync().WaitAsync(TimeSpan.FromSeconds(15));
        Assert.Equal(RunResult.Passed, next.Result);
        Assert.Equal(2, next.Samples.Count);
        Assert.Equal(2, broker.Opens); Assert.Equal(2, broker.Closes);
    }

    [Fact]
    public async Task Saved_mixed_vendor_plan_executes_through_broker_and_preserves_five_values_units_and_resource_ownership()
    {
        using var root = new TempDataDirectory();
        var broker = new StrictBroker();
        var session = new OpenTapSession(new() { UseMockVisa = true, DataDirectory = root.Path }, visaBroker: broker);
        var path = SavePlan(root.Path);
        await session.LoadPlanAsync(path);
        Assert.Equal(5, session.InstrumentSlots.Count);
        Assert.All(session.InstrumentSlots, slot => Assert.True(slot.SupportsIdentityQuery));
        Assert.Contains(session.InstrumentSlots, slot => slot.TypeName.Contains("Keithley", StringComparison.Ordinal));
        Assert.Equal(0, broker.Opens);
        var summary = await session.RunAsync().WaitAsync(TimeSpan.FromSeconds(30));
        Assert.True(summary.Result == RunResult.Passed, summary.ErrorMessage);
        Assert.Equal(5, summary.Samples.Count);
        foreach (var (Driver, Operation, Arguments, Query, Reply, Unit) in Cases)
        {
            var value = Assert.Single(summary.Samples, sample => sample.Channel == Driver);
            Assert.Equal(double.Parse(Reply, System.Globalization.CultureInfo.InvariantCulture), value.Value);
            Assert.Equal(Unit, value.Unit);
            var leaf = session.StepTree.SelectMany(node => node.Children).Single(node => node.Name == Driver + " measurement");
            Assert.Equal(leaf.Path, value.StepPath);
            Assert.Contains(Driver + " [scalar]", leaf.KeyValue);
            Assert.Equal("Pass", leaf.Verdict);
        }
        Assert.Equal(5, broker.Opens);
        Assert.Equal(5, broker.Closes);
        Assert.Equal(5, broker.Queries);
    }

    [Fact]
    public async Task Production_worker_runs_all_five_vendors_and_can_run_again_after_completion()
    {
        using var root = new TempDataDirectory();
        var path = SavePlan(root.Path);
        using var worker = new OpenTapWorkerClient(new AppSettings { UseMockVisa = true, CrashEnabled = false, DataDirectory = root.Path });
        await worker.LoadPlanAsync(path);
        Assert.All(worker.InstrumentSlots, slot => Assert.True(slot.SupportsIdentityQuery));
        var first = await worker.RunAsync().WaitAsync(TimeSpan.FromSeconds(60));
        Assert.True(first.Result == RunResult.Passed, first.ErrorMessage);
        Assert.Equal(5, first.Samples.Count);
        Assert.Equal(3, first.Samples.Count(sample => sample.Unit == "V"));
        Assert.Equal(2, first.Samples.Count(sample => sample.Unit == "Hz"));
        var second = await worker.RunAsync().WaitAsync(TimeSpan.FromSeconds(60));
        Assert.True(second.Result == RunResult.Passed, second.ErrorMessage);
        Assert.Equal(5, second.Samples.Count);
    }

    [Fact]
    public async Task Unsupported_operation_is_reported_before_broker_allocation_and_next_valid_run_recovers()
    {
        using var root = new TempDataDirectory();
        var broker = new StrictBroker();
        var session = new OpenTapSession(new() { UseMockVisa = true, DataDirectory = root.Path }, visaBroker: broker);
        var path = SavePlan(root.Path);
        var text = File.ReadAllText(path).Replace("<Operation>DmmMeasureVoltageDc</Operation>", "<Operation>RfReceiverMeasurePower</Operation>", StringComparison.Ordinal);
        File.WriteAllText(path, text);
        await session.LoadPlanAsync(path);
        var failed = await session.RunAsync();
        Assert.Equal(RunResult.Error, failed.Result);
        Assert.Contains("does not advertise", failed.ErrorMessage);
        Assert.Equal(0, broker.Opens);
        await session.LoadPlanAsync(SavePlan(root.Path));
        Assert.Equal(RunResult.Passed, (await session.RunAsync()).Result);
        Assert.Equal(5, broker.Closes);
    }

    [Fact]
    public async Task Saved_multifunction_steps_share_one_device_in_host_and_production_worker()
    {
        using var root = new TempDataDirectory();
        var device = new RegisteredInstrument { Name = "Shared Keithley SMU", DriverId = "keithley.2602b", VisaAddress = "MOCK::SMU" };
        var plan = new TestPlan();
        plan.ChildTestSteps.Add(new DeviceOperationStep { Name = "SMU DMM view", Instrument = device, Operation = "DmmMeasureVoltageDc", Channel = "smu.dmm" });
        plan.ChildTestSteps.Add(new DeviceOperationStep { Name = "SMU supply view", Instrument = device, Operation = "DcPowerSupplyReadVoltage", Arguments = "channel=1", Channel = "smu.psu" });
        var path = Path.Combine(root.Path, "multifunction.TapPlan"); plan.Save(path);
        _ = Assert.Single(InstrumentSlotCollector.FromPlan(TestPlan.Load(path)));
        var broker = new TranscriptBroker();
        var host = new OpenTapSession(new() { UseMockVisa = true, DataDirectory = root.Path }, visaBroker: broker);
        await host.LoadPlanAsync(path);
        _ = Assert.Single(host.InstrumentSlots);
        var result = await host.RunAsync();
        Assert.Equal(RunResult.Passed, result.Result);
        Assert.Equal(new[] { 1.25, 2.5 }, result.Samples.Select(sample => sample.Value));
        Assert.Equal(1, broker.Closes);
        using var worker = new OpenTapWorkerClient(new AppSettings { UseMockVisa = true, CrashEnabled = false, DataDirectory = root.Path });
        await worker.LoadPlanAsync(path);
        _ = Assert.Single(worker.InstrumentSlots);
        var remote = await worker.RunAsync().WaitAsync(TimeSpan.FromSeconds(30));
        Assert.Equal(RunResult.Passed, remote.Result);
        Assert.Equal(new[] { "smu.dmm", "smu.psu" }, remote.Samples.Select(sample => sample.Channel));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Identity_trace_and_configured_output_shutdown_reach_the_normal_result_and_broker_contracts(bool failShutdown)
    {
        using var root = new TempDataDirectory();
        var broker = new TranscriptBroker { FailShutdown = failShutdown };
        var session = new OpenTapSession(new() { UseMockVisa = true, DataDirectory = root.Path }, visaBroker: broker);
        var scope = new RegisteredInstrument { Name = "Rigol scope", DriverId = "rigol.ds1054z", VisaAddress = "MOCK::SCOPE" };
        var generator = new RegisteredInstrument { Name = "Siglent generator", DriverId = "siglent.sdg2042x", VisaAddress = "MOCK::GEN", Outputs = "fgen" };
        var plan = new TestPlan();
        plan.ChildTestSteps.Add(new DeviceOperationStep { Name = "Explicit identity", Instrument = scope, Operation = "QueryIdentity" });
        plan.ChildTestSteps.Add(new DeviceOperationStep { Name = "Voltage trace", Instrument = scope, Operation = "OscilloscopeCaptureVoltageTrace", Arguments = "channel=1", Channel = "rigol.trace" });
        plan.ChildTestSteps.Add(new DeviceOperationStep { Name = "Configured output shutdown", Instrument = generator, Operation = "Shutdown" });
        var path = Path.Combine(root.Path, "trace.TapPlan"); plan.Save(path);
        await session.LoadPlanAsync(path);
        var result = await session.RunAsync().WaitAsync(TimeSpan.FromSeconds(20));
        Assert.True(result.Result == (failShutdown ? RunResult.Error : RunResult.Passed), result.ErrorMessage);
        Assert.Equal(3, result.Samples.Count);
        Assert.Equal(new[] { 1.25, 2.5, 3.75 }, result.Samples.Select(sample => sample.Value));
        Assert.Equal(new double?[] { 0, 1, 2 }, result.Samples.Select(sample => sample.ElapsedMs));
        Assert.All(result.Samples, sample => { Assert.Equal("V", sample.Unit); Assert.Equal("rigol.trace", sample.Channel); Assert.Equal("Voltage trace", sample.StepPath); });
        Assert.Contains("RIGOL,DS1054Z,TRACE-001,00.04", session.StepTree.Single(step => step.Name == "Explicit identity").KeyValue);
        Assert.Equal(2, broker.Closes);
        Assert.Equal(new[] { ":WAVeform:SOURce CHAN1", ":WAVeform:FORMat ASCii", ":OUTP OFF" }, broker.Writes);
    }

    [Fact]
    public async Task Limits_on_an_operation_without_one_value_never_pass()
    {
        using var root = new TempDataDirectory();
        var session = new OpenTapSession(new() { UseMockVisa = true, DataDirectory = root.Path }, visaBroker: new TranscriptBroker());
        var scope = new RegisteredInstrument { Name = "Rigol scope", DriverId = "rigol.ds1054z", VisaAddress = "MOCK::SCOPE" };
        var plan = new TestPlan();
        plan.ChildTestSteps.Add(new DeviceOperationStep { Name = "Explicit identity", Instrument = scope, Operation = "QueryIdentity", LimitHigh = 1 });
        var path = Path.Combine(root.Path, "identity.TapPlan"); plan.Save(path);
        await session.LoadPlanAsync(path);
        var result = await session.RunAsync().WaitAsync(TimeSpan.FromSeconds(20));
        Assert.True(result.Result == RunResult.Failed, result.ErrorMessage);
        Assert.Contains("RIGOL,DS1054Z,TRACE-001,00.04", Assert.Single(session.StepTree).KeyValue);
    }

    private sealed class TranscriptBroker : IVisaBroker
    {
        public int Closes;
        public bool FailShutdown;
        public List<string> Writes = [];
        public Task<IVisaSession> OpenAsync(string resourceName, CancellationToken cancellationToken = default)
            => Task.FromResult<IVisaSession>(new Lease(this, resourceName));
        private sealed class Lease(TranscriptBroker owner, string resource) : IVisaSession
        {
            public string ResourceName => resource;
            public int IoTimeoutMilliseconds { get; set; }
            public Task WriteAsync(string command, CancellationToken cancellationToken = default) { owner.Writes.Add(command); if (owner.FailShutdown && command == ":OUTP OFF") throw new IOException("Simulated output shutdown failure"); return Task.CompletedTask; }
            public Task<string> QueryAsync(string command, CancellationToken cancellationToken = default) => Task.FromResult(command switch
            {
                ":MEAS:VOLT:DC?" => "1.25",
                ":MEAS:VOLT? 1" => "2.5",
                "*IDN?" => "RIGOL,DS1054Z,TRACE-001,00.04",
                ":WAVeform:PREamble?" => "0,0,3,1,0.001,0,0,1,0,0",
                ":WAVeform:DATA?" => "1.25,2.5,3.75",
                _ => throw new InvalidOperationException("Unexpected query " + command)
            });
            public ValueTask DisposeAsync()
            {
                // OpenTAP may release independent resources concurrently.
                _ = Interlocked.Increment(ref owner.Closes);
                return ValueTask.CompletedTask;
            }
        }
    }

    [Theory]
    [InlineData("open")]
    [InlineData("query")]
    [InlineData("parse")]
    [InlineData("timeout")]
    [InlineData("cancel")]
    [InlineData("cancel-close")]
    [InlineData("close")]
    public async Task Device_faults_preserve_release_evidence_and_quarantine_uncertain_endpoints(string fault)
    {
        using var root = new TempDataDirectory();
        var broker = new FaultBroker { Fault = fault };
        var session = new OpenTapSession(new() { UseMockVisa = true, DataDirectory = root.Path }, visaBroker: broker);
        var prefix = Guid.NewGuid().ToString("N");
        var path = SaveFaultPlan(root.Path, prefix, fault == "timeout" ? 100 : null);
        await session.LoadPlanAsync(path);
        var running = session.RunAsync();
        if (fault.StartsWith("cancel", StringComparison.Ordinal))
        {
            await broker.QueryEntered.Task.WaitAsync(TimeSpan.FromSeconds(15));
            session.Abort();
        }
        var uncertainClose = fault is "close" or "cancel-close";
        if (uncertainClose)
        {
            var error = await Assert.ThrowsAsync<PlanBindingRestoreException>(() => running.WaitAsync(TimeSpan.FromSeconds(20)));
            Assert.Contains("Simulated transport close failure", error.ToString());
            Assert.Equal(broker.Opens, broker.Closes); Assert.Equal(0, broker.SuccessfulCloses);
            _ = await Assert.ThrowsAsync<InvalidOperationException>(() => session.RunAsync());
        }
        else
        {
            var failed = await running.WaitAsync(TimeSpan.FromSeconds(20)); Assert.NotEqual(RunResult.Passed, failed.Result);
            if (fault != "cancel")
            {
                Assert.Contains("Device I/O failed", failed.ErrorMessage); Assert.Contains("MOCK::", failed.ErrorMessage); Assert.Contains("before retrying", failed.ErrorMessage);
            }
            if (fault == "query") Assert.Contains("Simulated command failure", failed.ErrorMessage);
            if (fault is "query" or "parse") Assert.Contains(failed.Steps, step => step.OutcomeLabel == "Error");
            if (fault == "timeout") Assert.Contains("timed out", failed.ErrorMessage);
            if (fault == "cancel") Assert.Equal(RunResult.Cancelled, failed.Result);
            Assert.Equal(broker.Opens, broker.SuccessfulCloses);
        }
        broker.Fault = "";
        if (uncertainClose || fault == "open")
        {
            await session.LoadPlanAsync(path);
            var refused = await session.RunAsync().WaitAsync(TimeSpan.FromSeconds(20));
            Assert.Equal(RunResult.Error, refused.Result); Assert.Contains("pending, live or unresolved owner", refused.ErrorMessage);
            // A different station endpoint can be tested; the uncertain physical
            // addresses remain fenced even after reloading the authored plan.
            path = SaveFaultPlan(root.Path, Guid.NewGuid().ToString("N"));
        }
        var releasedBefore = broker.SuccessfulCloses;
        await session.LoadPlanAsync(path);
        var recovered = await session.RunAsync().WaitAsync(TimeSpan.FromSeconds(20));
        Assert.True(recovered.Result == RunResult.Passed, recovered.ErrorMessage); Assert.Equal(5, recovered.Samples.Count);
        Assert.Equal(releasedBefore + 5, broker.SuccessfulCloses);
    }

    private static string SaveFaultPlan(string root, string prefix, int? ioTimeout = null)
    {
        var path = SavePlan(root, ioTimeout); File.WriteAllText(path, File.ReadAllText(path).Replace("MOCK::", "MOCK::" + prefix + "::", StringComparison.Ordinal)); return path;
    }

    [Fact]
    public async Task One_uncertain_close_does_not_prevent_actual_peer_release_or_peer_reuse()
    {
        using var root = new TempDataDirectory(); var broker = new FaultBroker { Fault = "close-one" };
        var session = new OpenTapSession(new() { UseMockVisa = true, DataDirectory = root.Path }, visaBroker: broker);
        var path = SaveFaultPlan(root.Path, Guid.NewGuid().ToString("N")); await session.LoadPlanAsync(path);
        _ = await Assert.ThrowsAsync<PlanBindingRestoreException>(() => session.RunAsync().WaitAsync(TimeSpan.FromSeconds(20)));
        Assert.Equal(5, broker.Opens); Assert.Equal(5, broker.Closes); Assert.Equal(4, broker.SuccessfulCloses);
        var peers = TestPlan.Load(path); var excluded = OpenTapStepTree.Flatten(peers).OfType<DeviceOperationStep>().Where(step => step.Instrument.DriverId == "rigol.ds1054z").ToArray(); _ = Assert.Single(excluded);
        foreach (var step in excluded) _ = Assert.IsAssignableFrom<ITestStepParent>(step.Parent).ChildTestSteps.Remove(step);
        var peersPath = Path.Combine(root.Path, "peers.TapPlan"); peers.Save(peersPath); broker.Fault = ""; await session.LoadPlanAsync(peersPath);
        var result = await session.RunAsync().WaitAsync(TimeSpan.FromSeconds(20)); Assert.True(result.Result == RunResult.Passed, result.ErrorMessage); Assert.Equal(4, result.Samples.Count);
        Assert.Equal(9, broker.Opens); Assert.Equal(9, broker.Closes); Assert.Equal(8, broker.SuccessfulCloses);
    }

    private sealed class FaultBroker : IVisaBroker
    {
        public string Fault = "";
        public int Opens;
        public int Closes;
        public int SuccessfulCloses;
        public TaskCompletionSource QueryEntered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task<IVisaSession> OpenAsync(string resourceName, CancellationToken cancellationToken = default)
        {
            if (Fault == "open" && resourceName.Contains("rigol", StringComparison.Ordinal)) throw new IOException("Simulated missing Rigol device");
            _ = Interlocked.Increment(ref Opens);
            return Task.FromResult<IVisaSession>(new Lease(this, resourceName));
        }
        private sealed class Lease(FaultBroker owner, string resource) : IVisaSession
        {
            private int _disposed;
            public string ResourceName => resource;
            public int IoTimeoutMilliseconds { get; set; }
            public Task WriteAsync(string command, CancellationToken cancellationToken = default) => throw new IOException("Simulated write failure");
            public async Task<string> QueryAsync(string command, CancellationToken cancellationToken = default)
            {
                _ = owner.QueryEntered.TrySetResult();
                if (owner.Fault is "cancel" or "cancel-close" or "timeout") await Task.Delay(Timeout.Infinite, cancellationToken);
                if (owner.Fault == "query") throw new IOException("Simulated command failure");
                if (owner.Fault == "parse") return "not-a-number";
                var (Driver, Operation, Arguments, Query, Reply, Unit) = Cases.Single(item => resource.EndsWith("::" + item.Driver, StringComparison.Ordinal));
                Assert.Equal(Query, command);
                return Reply;
            }
            public ValueTask DisposeAsync()
            {
                Assert.Equal(0, Interlocked.Exchange(ref _disposed, 1));
                _ = Interlocked.Increment(ref owner.Closes);
                if (owner.Fault is "close" or "cancel-close" || (owner.Fault == "close-one" && resource.Contains("rigol", StringComparison.Ordinal))) throw new IOException("Simulated transport close failure");
                _ = Interlocked.Increment(ref owner.SuccessfulCloses);
                return ValueTask.CompletedTask;
            }
        }
    }

    private sealed class StrictBroker : IVisaBroker
    {
        public int Opens;
        public int Closes;
        public int Queries;
        public Task<IVisaSession> OpenAsync(string resourceName, CancellationToken cancellationToken = default)
        {
            _ = Interlocked.Increment(ref Opens);
            var (Driver, Operation, Arguments, Query, Reply, Unit) = Cases.Single(item => resourceName == "MOCK::" + item.Driver);
            return Task.FromResult<IVisaSession>(new Lease(this, resourceName, Query, Reply));
        }
        private sealed class Lease(StrictBroker owner, string resource, string query, string reply) : IVisaSession
        {
            private int _disposed;
            public string ResourceName => resource;
            public int IoTimeoutMilliseconds { get; set; }
            public Task WriteAsync(string command, CancellationToken cancellationToken = default) => throw new InvalidOperationException("Unexpected write: " + command);
            public Task<string> QueryAsync(string command, CancellationToken cancellationToken = default)
            {
                Assert.Equal(query, command);
                _ = Interlocked.Increment(ref owner.Queries);
                return Task.FromResult(reply);
            }
            public ValueTask DisposeAsync()
            {
                Assert.Equal(0, Interlocked.Exchange(ref _disposed, 1));
                _ = Interlocked.Increment(ref owner.Closes);
                return ValueTask.CompletedTask;
            }
        }
    }
}
