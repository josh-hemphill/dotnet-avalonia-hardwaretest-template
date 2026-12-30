using System.Reflection;
using HardwareTest.Core.BenchReferences;
using HardwareTest.Core.Crash;
using HardwareTest.Core.Credentials;
using HardwareTest.Core.Reporting;
using HardwareTest.Core.Runs;
using HardwareTest.Core.Serialization;
using HardwareTest.Core.Settings;
using HardwareTest.Core.StationHealth;
using HardwareTest.OpenTap.Host;
using HardwareTest.OpenTap.Host.Worker;
using HardwareTest.OpenTap.Plugins.Basic;
using HardwareTest.Tests.Fixtures;
using OpenTap;
using Xunit;

namespace HardwareTest.Tests.OpenTap;

[Collection("OpenTapSerial")]
public sealed class WorkerLossTests
{
    private sealed class Sink(Action<OpenTapProgress> receive) : IProgress<OpenTapProgress>
    {
        public void Report(OpenTapProgress value) => receive(value);
    }

    private static string FixturePath => Path.Combine(AppContext.BaseDirectory,
        "HardwareTest.OpenTap.WorkerFixture" + (OperatingSystem.IsWindows() ? ".exe" : ""));

    private static OpenTapWorkerClient Client(TempDataDirectory temp, string scenario, bool diagnostics = false)
    {
        var client = new OpenTapWorkerClient(new AppSettings
        {
            IsEngineerDebugMode = diagnostics,
            DataDirectory = temp.Path,
            UseMockVisa = true,
            CrashEnabled = true,
            RedactIdentifiersInDiagnostics = false,
        }, executablePath: FixturePath, killTimeout: TimeSpan.FromMilliseconds(600),
            crashWriter: new CrashDossierWriter(Path.Combine(temp.Path, "crashes"), redactIdentifiers: false));
        client.SetExecutableArguments("--worker-loss", scenario);
        return client;
    }

    [Fact]
    public async Task Lost_guarded_diagnostic_prompt_replays_as_ordered_observations_without_a_live_decision()
    {
        using var temp = new TempDataDirectory();
        using var client = Client(temp, "guarded-crash", diagnostics: true);
        await client.LoadSampleProgramAsync();
        var admission = await client.PrepareDiagnosticAsync(["Extra", "Scope"], default);
        var recorder = new OpenTapRunRecorder();
        var outcome = await client.RunVerifiedAsync(admission, recorder, default, "guarded-crash")
            .WaitAsync(TimeSpan.FromSeconds(45));
        Assert.Equal(RunResult.Cancelled, outcome.Result);
        Assert.Null(client.PendingInteraction);
        Assert.False(client.IsAwaitingOperator);
        recorder.WriteBeside(temp.Path, "guarded", outcome);
        var recording = OpenTapRunRecorder.LoadBeside(temp.Path, "guarded");
        var replay = recording.Summary.ToSummary();
        Assert.Equal(admission.Evidence, replay.Selection);
        Assert.Equal(new long?[] { null, 0, 1 }, recording.Progress.Select(frame => frame.GuardedReadoutSequence));
        Assert.All(recording.Progress.Skip(1), frame =>
        {
            var item = frame.ToProgress();
            Assert.Equal("Operator interaction", item.Message);
            Assert.False(item.AwaitingOperator);
            Assert.Null(item.InteractionRequest);
            Assert.Null(item.OperatorPromptMessage);
            Assert.Null(item.KeyValue);
        });
        var store = new FileRunStore(temp.RunsDirectory);
        await store.SaveAsync(new TestRunRecord
        {
            RunId = replay.RunId,
            Selection = replay.Selection,
            ExecutionScope = replay.ExecutionScope,
            StartedAt = replay.StartedAt,
            CompletedAt = replay.CompletedAt,
            Result = replay.Result,
            WorkerLoss = replay.WorkerLoss,
            InitialPlotPolicy = ReportPlotPolicy.Default,
        });
        var saved = Assert.IsType<TestRunRecord>(await store.LoadAsync(replay.RunId));
        Assert.Equal(admission.Evidence, saved.Selection);
        Assert.Empty(saved.Samples);
        Assert.Empty(saved.Steps);
        Assert.Empty(saved.Reports);
        var loss = Assert.IsType<WorkerLossDiagnostics>(saved.WorkerLoss);
        Assert.True(loss.MissingTerminalSummary);
        Assert.Equal(0, loss.ReceivedSamples);
        Assert.Equal(1, loss.ReadoutUpdates);
        Assert.Equal(2, loss.ReceivedFrames);
        Assert.Equal([1L, 2L], loss.Frames.Select(frame => frame.Sequence));
        Assert.All(loss.Frames.Skip(1), frame =>
        {
            Assert.Equal("Operator interaction", frame.Message);
            Assert.Null(frame.KeyValue);
        });
    }

    [Theory]
    [InlineData("skipped")]
    [InlineData("skipped-crash")]
    public async Task Mapped_attempt_keeps_the_acknowledged_scenario_and_selection_after_skipped_progress(string scenario)
    {
        using var temp = new TempDataDirectory();
        var plan = Path.Combine(temp.Path, "meter.TapPlan");
        File.WriteAllText(plan, "fixture");
        File.WriteAllText(Path.ChangeExtension(plan, ".program.json"), """{"nativeGpibSimulationScenario":"meter-id"}""");
        var source = Path.Combine(AppContext.BaseDirectory, "native-scenarios", "meter-id.json");
        var digest = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(source)));
        var selected = new NativeGpibScenario("meter", "meter-id", digest);
        File.Copy(source, Path.Combine(temp.Path, $"native-gpib-{digest}.json"));
        var settings = new AppSettings
        {
            DataDirectory = temp.Path,
            UseMockVisa = true,
            IsEngineerDebugMode = true,
            NativeGpibEndpoints = [new("GPIB247::6::INSTR")],
            NativeGpibSimulation = new() { Version = 2, Scenarios = [selected, new("other", "other-id", new string('a', 64))] },
        };
        var path = Path.Combine(AppContext.BaseDirectory,
            "HardwareTest.OpenTap.WorkerFixture" + (OperatingSystem.IsWindows() ? ".exe" : ""));
        using var client = new OpenTapWorkerClient(settings, executablePath: path);
        client.SetExecutableArguments("--worker-loss", scenario);
        await client.LoadPlanAsync(plan);
        var admission = await client.PrepareDiagnosticAsync(["Scope", "Extra"], default);
        var outcome = await client.RunVerifiedAsync(admission, new Sink(_ => settings.NativeGpibSimulation = null),
            default, scenario).WaitAsync(TimeSpan.FromSeconds(45));
        Assert.Equal(admission.Evidence, outcome.Selection);
        Assert.Equal(new RunSimulationEvidence("native-gpib", selected.Sha256, selected.Scenario), outcome.Simulation);
        if (scenario == "skipped")
        {
            Assert.Equal(RunResult.Skipped, outcome.Result);
            Assert.True(Assert.Single(outcome.Samples).IsSkipped);
            Assert.Null(outcome.WorkerLoss);
        }
        else
        {
            Assert.Equal(RunResult.Cancelled, outcome.Result);
            Assert.Empty(outcome.Samples);
            Assert.True(Assert.Single(outcome.WorkerLoss!.Frames, item => item.Sample is not null).Sample!.Skipped);
        }
    }

    [Theory]
    [InlineData("skipped", false)]
    [InlineData("skipped-crash", false)]
    [InlineData("skipped", true)]
    [InlineData("skipped-crash", true)]
    public async Task Skipped_worker_frame_survives_replay_but_only_a_terminal_reply_can_complete_the_run(string scenario, bool list)
    {
        using var temp = new TempDataDirectory();
        using var client = Client(temp, scenario, list);
        await client.LoadSampleProgramAsync();
        var admission = list
            ? await client.PrepareDiagnosticAsync(["Extra", "Scope", "Extra"], default)
            : await client.PrepareRunAsync(null, true, default);
        if (list)
        {
            Assert.Equal(["Scope", "Extra"], admission.Evidence.Roots!.Paths());
            Assert.Empty(admission.Evidence.ChangedStepIds);
        }
        var recorder = new OpenTapRunRecorder();
        var outcome = await client.RunVerifiedAsync(admission, recorder, default, scenario).WaitAsync(TimeSpan.FromSeconds(45));
        recorder.WriteBeside(temp.Path, scenario, outcome);
        var recording = OpenTapRunRecorder.LoadBeside(temp.Path, scenario);
        var replay = recording.Summary.ToSummary();
        Assert.Equal(admission.Evidence, replay.Selection);
        var sample = Assert.Single(recording.Progress, p => p.Sample is not null).ToProgress().Sample!;
        Assert.True(sample.IsSkipped);
        Assert.Equal("Refurbished unit", sample.SkipReason);
        var store = new FileRunStore(temp.RunsDirectory);
        var run = new TestRunRecord
        {
            RunId = replay.RunId,
            Selection = replay.Selection,
            ExecutionScope = replay.ExecutionScope,
            StartedAt = replay.StartedAt,
            CompletedAt = replay.CompletedAt,
            Result = replay.Result,
            WorkerLoss = replay.WorkerLoss,
            Samples = replay.Samples,
            InitialPlotPolicy = ReportPlotPolicy.Default,
            SchemaVersion = 8
        };
        _ = await Assert.ThrowsAsync<InvalidDataException>(() => store.SaveAsync(run));
        run.SchemaVersion = SchemaVersions.TestRunRecord;
        await store.SaveAsync(run);
        var saved = Assert.IsType<TestRunRecord>(await store.LoadAsync(scenario));
        Assert.Equal(replay.Selection, saved.Selection);
        Assert.Equal(list, saved.IsDiagnosticSelection);
        Assert.Equal(saved.Result, Assert.Single(await store.ListAsync()).Result);
        Assert.Equal(saved.ExecutionScope, Assert.Single(await store.ListAsync()).ExecutionScope);
        if (scenario == "skipped")
        {
            Assert.Equal(RunResult.Skipped, saved.Result);
            Assert.Null(saved.WorkerLoss);
            Assert.Equal(sample.SkipReason, Assert.Single(saved.Samples).SkipReason);
            return;
        }
        Assert.Equal(RunResult.Cancelled, saved.Result);
        Assert.Empty(saved.Samples);
        var recovered = Assert.Single(saved.WorkerLoss!.Frames, f => f.Sample is not null).Sample!;
        Assert.True(recovered.Skipped);
        Assert.Equal(sample.SkipReason, recovered.SkipReason);
        Assert.Equal(sample.MetricDisplayName, recovered.MetricDisplayName);
        Assert.Equal(sample.StepRunId, recovered.StepRunId);
        Assert.Equal(sample.MetricKey, recovered.MetricKey);
        using var service = new TypstReportService(store, new AppSettings { DataDirectory = temp.Path });
        _ = await Assert.ThrowsAsync<InvalidOperationException>(() => service.CompileTemplateAsync(saved));
    }

    [Theory]
    [InlineData("crash", 780)]
    [InlineData("hang", 780)]
    [InlineData("mid-batch", 778)]
    [InlineData("terminal", 780)]
    [InlineData("retirement", 780)]
    public async Task Lost_worker_preserves_only_ordered_receipts_and_reopens_without_complete_evidence(string scenario, int points)
    {
        using var temp = new TempDataDirectory();
        using var client = Client(temp, scenario);
        await client.LoadSampleProgramAsync();
        var admission = await client.PrepareRunAsync(null, true, default);
        var seen = 0;
        var spooled = false;
        var run = client.RunVerifiedAsync(admission, new Sink(item =>
        {
            seen++;
            if (item.CaptureSamples is not { Length: > 0 } batch) return;
            spooled |= Directory.Exists(Path.Combine(temp.RunsDirectory, scenario))
                && Directory.EnumerateFiles(Path.Combine(temp.RunsDirectory, scenario), ".progress-*.tmp").Any();
            var last = batch[^1].CaptureId == "trace-5" && batch[^1].SampleIndex == 129;
            // A UI observer mutating the callback array must not alter earlier receipt.
            batch[0] = batch[0] with { Value = 999 };
            if (last && scenario == "hang") client.Abort();
            if (last && scenario == "retirement")
            {
                typeof(OpenTapWorkerClient).GetField("_killTask", BindingFlags.Instance | BindingFlags.NonPublic)!
                    .SetValue(client, Task.FromException(new IOException("fixture retirement failure")));
            }
        }), default, scenario).WaitAsync(TimeSpan.FromSeconds(45));

        OpenTapRunSummary outcome;
        if (scenario == "retirement")
        {
            var failure = await Assert.ThrowsAsync<OpenTapWorkerRunException>(() => run);
            Assert.Contains("fixture retirement failure", failure.Message);
            Assert.Contains("terminated", failure.Message);
            outcome = failure.Summary;
        }
        else
        {
            outcome = await run;
        }

        Assert.True(spooled);
        Assert.Equal(RunResult.Cancelled, outcome.Result);
        Assert.Equal(admission.Evidence, outcome.Selection);
        Assert.Empty(outcome.Samples);
        Assert.Empty(outcome.Steps);
        Assert.Empty(outcome.Events);
        Assert.Contains(Directory.EnumerateFiles(temp.Path, "crash.json", SearchOption.AllDirectories),
            path => File.ReadAllText(path).Contains(scenario, StringComparison.Ordinal));
        var store = new FileRunStore(temp.RunsDirectory);
        Assert.Empty(Directory.EnumerateFiles(store.GetRunDirectory(scenario), ".progress-*.tmp"));
        await store.SaveAsync(new TestRunRecord
        {
            RunId = scenario,
            Selection = outcome.Selection,
            ExecutionScope = outcome.ExecutionScope,
            StartedAt = outcome.StartedAt,
            CompletedAt = outcome.CompletedAt,
            Result = outcome.Result,
            ErrorMessage = outcome.ErrorMessage,
            WorkerLoss = outcome.WorkerLoss,
        });
        var reopened = new FileRunStore(temp.RunsDirectory);
        var summary = Assert.Single(await reopened.ListAsync());
        Assert.True(summary.HasWorkerLoss);
        Assert.Equal(SchemaVersions.TestRunRecord, summary.SchemaVersion);
        Assert.Same(summary, Assert.Single(await reopened.ListAsync()));
        var record = Assert.IsType<TestRunRecord>(await reopened.LoadAsync(scenario));
        Assert.Equal(admission.Evidence, record.Selection);
        Assert.Equal(record.ExecutionScopeText, summary.ExecutionScopeText);
        var loss = Assert.IsType<WorkerLossDiagnostics>(record.WorkerLoss);
        Assert.True(loss.MissingTerminalSummary);
        Assert.Equal(scenario == "terminal", loss.SawTerminalProgress);
        Assert.False(loss.Truncated);
        Assert.False(loss.SpoolFailed);
        Assert.Equal(seen, loss.ReceivedFrames);
        Assert.Equal(600 + points, loss.ReceivedSamples);
        Assert.Equal(Enumerable.Range(1, seen).Select(i => (long)i), loss.Frames.Select(f => f.Sequence));
        Assert.Equal("Running", loss.Frames[0].StatusText);
        Assert.Null(Assert.Single(loss.Frames, f => f.Message.Contains("Overload", StringComparison.Ordinal)).Sample);
        Assert.Equal("armed", Assert.Single(loss.Frames, f => f.Event is not null).Event!.Label);
        Assert.Equal(Enumerable.Range(0, 600).Select(i => i + 0.25),
            loss.Frames.Where(f => f.Sample is not null).Select(f => f.Sample!.Value));
        var captures = loss.Frames.SelectMany(f => f.CaptureSamples ?? []).GroupBy(p => p.CaptureId).ToList();
        Assert.Equal(6, captures.Count);
        for (var i = 0; i < captures.Count; i++)
        {
            Assert.Equal($"trace-{i}", captures[i].Key);
            Assert.Equal(i == 5 ? points - 650 : 130, captures[i].Count());
            Assert.All(captures[i], (point, index) =>
            {
                Assert.Equal(index, point.SampleIndex);
                Assert.Equal(-index, point.Value);
                Assert.Equal(1000 + index, point.CaptureCoordinate);
                Assert.Equal("Hz", point.CaptureCoordinateUnit);
                Assert.True(point.TimestampIsHostReceipt);
            });
        }
    }

    [Theory]
    [InlineData("dense-crash", 651, 1001)]
    [InlineData("dense-hang", 651, 1001)]
    [InlineData("dense-mid-batch", 644, 128)]
    public async Task Dense_worker_loss_stays_separate_from_the_next_passing_dut(string scenario, int frames, int tail)
    {
        using var temp = new TempDataDirectory();
        using var client = Client(temp, scenario);
        await client.LoadSampleProgramAsync();
        var admission = await client.PrepareRunAsync(null, true, default);
        var interrupted = await client.RunVerifiedAsync(admission, new Sink(item =>
        {
            if (scenario == "dense-hang" && item.CaptureSamples is [.., { CaptureId: "trace-5", SampleIndex: 1000 }])
                client.Abort();
        }), default, "interrupted").WaitAsync(TimeSpan.FromSeconds(45));
        Assert.Equal(RunResult.Cancelled, interrupted.Result);
        var store = new FileRunStore(temp.RunsDirectory);
        await store.SaveAsync(Record(interrupted, "SIM-A"));
        var path = Path.Combine(store.GetRunDirectory("interrupted"), "run.json");
        var original = File.ReadAllBytes(path);
        var loss = Assert.IsType<WorkerLossDiagnostics>(interrupted.WorkerLoss);

        // Reuse the same client, switching the retired test peer to the mock-only worker.
        client.SetExecutableArguments("--mock-flat");
        await client.LoadPlanShapeAsync(PlanShapeFixtures.FlatLeavesName);
        var process = (OpenTapWorkerProcess)typeof(OpenTapWorkerClient)
            .GetField("_process", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(client)!;
        Assert.NotEqual(loss.Generation, process.Generation);
        var next = await client.PrepareRunAsync(null, true, default);
        Assert.NotEqual(admission.LoadId, next.LoadId);
        List<OpenTapProgress> progress = [];
        var completed = await client.RunVerifiedAsync(next, new Sink(progress.Add), default, "fresh")
            .WaitAsync(TimeSpan.FromSeconds(45));
        Assert.Equal(RunResult.Passed, completed.Result);
        Assert.False(completed.DeliveryFailed);
        Assert.Null(completed.WorkerLoss);
        Assert.Equal(RunResult.Passed, Assert.Single(progress, p => p.IsCompleted).Result);
        Assert.DoesNotContain(progress, p => p.StepPath == "Scope" || p.CaptureSamples is { Length: > 0 } || p.Event?.Label == "armed");
        await store.SaveAsync(Record(completed, "SIM-B"));
        Assert.Empty(Directory.EnumerateFiles(temp.RunsDirectory, ".progress-*.tmp", SearchOption.AllDirectories));

        var reopened = new FileRunStore(temp.RunsDirectory);
        var both = await reopened.ListAsync();
        Assert.Equal(2, both.Count);
        Assert.True(Assert.Single(both, r => r.RunId == "interrupted" && r.DutSerial == "SIM-A").HasWorkerLoss);
        Assert.False(Assert.Single(both, r => r.RunId == "fresh" && r.DutSerial == "SIM-B").HasWorkerLoss);
        var first = Assert.IsType<TestRunRecord>(await reopened.LoadAsync("interrupted"));
        Assert.Equal(original, File.ReadAllBytes(path));
        Assert.Equal(RunResult.Cancelled, first.Result);
        var saved = Assert.IsType<WorkerLossDiagnostics>(first.WorkerLoss);
        Assert.True(saved.MissingTerminalSummary);
        Assert.False(saved.Truncated);
        Assert.Equal(frames, saved.ReceivedFrames);
        Assert.Equal(600 + (5 * 1001) + tail, saved.ReceivedSamples);
        Assert.Equal(saved.ReceivedSamples, saved.RetainedSamples);
        var traces = saved.Frames.SelectMany(f => f.CaptureSamples ?? []).GroupBy(p => p.CaptureId).ToList();
        Assert.Equal(6, traces.Count);
        Assert.All(traces, (trace, index) =>
        {
            Assert.Equal($"trace-{index}", trace.Key);
            Assert.Equal(Enumerable.Range(0, index == 5 ? tail : 1001), trace.Select(p => p.SampleIndex!.Value));
        });

        var second = Assert.IsType<TestRunRecord>(await reopened.LoadAsync("fresh"));
        Assert.Equal(RunResult.Passed, second.Result);
        Assert.Null(second.WorkerLoss);
        Assert.Equal(next.Evidence, second.Selection);
        Assert.Equal(3, second.Steps.Count);
        Assert.All(second.Steps, step => Assert.True(step.Passed));
        Assert.Equal(Enumerable.Repeat("VDC", 4).Concat(Enumerable.Repeat("VDC2", 4)), second.Samples.Select(s => s.Channel));
        Assert.All(second.Samples, sample => Assert.True(double.IsFinite(sample.Value) && sample.CaptureId == null));

        static TestRunRecord Record(OpenTapRunSummary summary, string serial)
        {
            return new()
            {
                RunId = summary.RunId,
                DutSerial = serial,
                PlanName = summary.PlanName,
                Selection = summary.Selection,
                ExecutionScope = summary.ExecutionScope,
                StartedAt = summary.StartedAt,
                CompletedAt = summary.CompletedAt,
                Result = summary.Result,
                ErrorMessage = summary.ErrorMessage,
                WorkerLoss = summary.WorkerLoss,
                Samples = summary.Samples,
                Steps = summary.Steps,
                Events = summary.Events,
            };
        }
    }

    [Fact]
    public async Task Delivery_error_keeps_valid_terminal_data_and_delayed_frames_cannot_contaminate_same_label()
    {
        using var temp = new TempDataDirectory();
        using var client = Client(temp, "delivery");
        await client.LoadSampleProgramAsync();
        var failure = await Assert.ThrowsAsync<OpenTapWorkerRunException>(
            () => client.RunAsync(runId: "same").WaitAsync(TimeSpan.FromSeconds(45)));
        Assert.Equal("authoritative", Assert.Single(failure.Summary.Samples).Channel);
        Assert.Null(failure.Summary.WorkerLoss);
        var next = await client.RunAsync(runId: "same").WaitAsync(TimeSpan.FromSeconds(15));
        Assert.Equal("fresh", Assert.Single(next.WorkerLoss!.Frames).Message);
        Assert.Equal(2, next.WorkerLoss.Attempt);
        Assert.Empty(next.Samples);
    }

    public sealed class InconclusiveStep : TestStep, IExecutionResourceCost
    {
        public int MaximumHardwareOperations => 0;
        public int MaximumSafetyCleanupOperations => 0;
        public override void Run() => UpgradeVerdict(Verdict.Inconclusive);
    }

    [Theory]
    [InlineData(0.002, RunResult.Passed, "Pass")]
    [InlineData(0.02, RunResult.Failed, "Fail")]
    [InlineData(0.002, RunResult.Unknown, "Inconclusive")]
    public async Task Physical_delivery_failure_preserves_the_terminal_outcome_and_blocks_reuse(
        double offset, RunResult expected, string verdict)
    {
        using var temp = new TempDataDirectory();
        var path = Path.Combine(temp.Path, "health.TapPlan");
        var sidecar = Path.ChangeExtension(path, ".program.json");
        var plan = StationHealthDemoProgramFactory.Create();
        OpenTapStepTree.Flatten(plan).OfType<ReportStationHealthStep>().Single().OffsetVolts = offset;
        if (expected == RunResult.Unknown) plan.ChildTestSteps.Add(new InconclusiveStep());
        plan.Save(path);
        File.WriteAllText(sidecar, "{}");
        // The scripted Worker requires a route. The mock plan must never open it.
        const string address = "GPIB247::7::INSTR";
        File.WriteAllText(Path.Combine(temp.Path, "worker-transport-script.json"),
            $$"""{"Address":"{{address}}","Script":[]}""");
        using var station = PhysicalAdmissionFixture.Create(temp.Path, path, sidecar);
        using var client = new OpenTapWorkerClient(new AppSettings
        {
            DataDirectory = temp.Path,
            UseMockVisa = false,
            NativeGpibEndpoints = [new(address)],
        }, safety: station.Interlock, executablePath: FixturePath)
        { TestMachinePolicy = station.Policy };
        await client.LoadPlanAsync(path);
        await client.ApplyStationAndDutAsync(new StationProfile(new Dictionary<string, string>()),
            new DutIdentity("SIM") { OperatorName = "Fixture" });
        var admission = await client.PrepareRunAsync(null, true, default);
        RunResult? observed = null;
        var run = client.RunVerifiedAsync(admission, new Sink(item =>
        {
            if (!item.IsCompleted) return;
            observed = item.Result;
            throw new IOException("terminal progress rejected");
        }), default, "physical-delivery");

        var failure = await Assert.ThrowsAsync<OpenTapWorkerRunException>(() => run.WaitAsync(TimeSpan.FromSeconds(45)));
        var summary = failure.Summary;
        Assert.Equal(expected, observed);
        Assert.Contains("terminal progress rejected", failure.Message);
        Assert.Contains("Terminal safety is unconfirmed", summary.ErrorMessage);
        if (expected == RunResult.Failed) Assert.Contains("One or more steps failed", summary.ErrorMessage);
        Assert.Equal(admission.Evidence, summary.Selection);
        Assert.Equal("physical-delivery", summary.RunId);
        Assert.Null(summary.WorkerLoss);
        Assert.Equal(offset, Assert.Single(summary.Samples, s => s.MetricKey == ReportStationHealthStep.OffsetMetric).Value);
        Assert.Equal(expected, summary.Result);
        Assert.Equal(verdict, summary.Verdict);
        Assert.True(summary.DeliveryFailed);

        Assert.False(client.IsExecuting);
        Assert.False(station.Interlock.IsRecoveryConfirmed);
        Assert.Equal(1, station.Interlock.Fallbacks);
        var blocked = await Assert.ThrowsAsync<InvalidOperationException>(() => client.RunAsync());
        Assert.Contains("fresh independent", blocked.Message);
        Assert.Equal(1, station.Interlock.Dispatches);
        Assert.False(File.Exists(Path.Combine(temp.Path, "provider-opened")));
    }

    [Fact]
    public async Task Death_immediately_after_terminal_response_keeps_the_result_and_next_generation_is_clean()
    {
        using var temp = new TempDataDirectory();
        using var client = new OpenTapWorkerClient(new AppSettings { DataDirectory = temp.Path, UseMockVisa = true, CrashEnabled = false });
        await client.LoadPlanShapeAsync(PlanShapeFixtures.FlatLeavesName);
        var process = (OpenTapWorkerProcess)typeof(OpenTapWorkerClient)
            .GetField("_process", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(client)!;
        var generation = process.Generation;
        var killed = false;
        var abort = false;
        client.PropertyChanged += (_, change) =>
        {
            if (change.PropertyName != nameof(client.IsExecuting)) return;
            if (!client.IsExecuting && !killed)
            {
                // The RPC delivered a complete summary and the client is unwinding its finally.
                process.KillTree();
                killed = true;
            }
            if (client.IsExecuting && abort) client.Abort();
        };
        var complete = await client.RunAsync(runId: "reused").WaitAsync(TimeSpan.FromSeconds(30));
        Assert.True(killed);
        Assert.Null(complete.WorkerLoss);
        Assert.Equal(8, complete.Samples.Count);
        await client.LoadPlanShapeAsync(PlanShapeFixtures.FlatLeavesName);
        Assert.NotEqual(generation, process.Generation);
        abort = true;
        var startup = await client.RunAsync(runId: "reused").WaitAsync(TimeSpan.FromSeconds(15));
        Assert.Equal(RunResult.Cancelled, startup.Result);
        Assert.Null(startup.WorkerLoss);
        Assert.Empty(startup.Samples);
        abort = false;
        var next = await client.RunAsync(runId: "reused").WaitAsync(TimeSpan.FromSeconds(30));
        Assert.Null(next.WorkerLoss);
        Assert.Equal(8, next.Samples.Count);
    }

    [Theory]
    [InlineData("inconclusive")]
    [InlineData("inconclusive-delivery")]
    public async Task Inconclusive_terminal_outcome_preserves_evidence_without_qualification(string scenario)
    {
        using var temp = new TempDataDirectory();
        using var client = Client(temp, scenario);
        await client.LoadSampleProgramAsync();
        var run = client.RunAsync(runId: "finished").WaitAsync(TimeSpan.FromSeconds(45));
        var outcome = scenario == "inconclusive" ? await run
            : (await Assert.ThrowsAsync<OpenTapWorkerRunException>(() => run)).Summary;
        Assert.Equal(RunResult.Unknown, outcome.Result);
        Assert.Equal("Inconclusive", outcome.Verdict);
        Assert.Equal("inconclusive", Assert.Single(outcome.Samples).Channel);
        Assert.Null(outcome.WorkerLoss);
        Assert.True(StationHealthRecorder.HasHealthMetrics(outcome.Samples));
        Assert.False(StationHealthRecorder.ShouldPersist(ProgramKinds.StationHealth, outcome.Result, outcome.Samples));
    }

    [Fact]
    public async Task Foreign_failure_payload_is_never_accepted()
    {
        using var temp = new TempDataDirectory();
        using var client = Client(temp, "mismatch");
        await client.LoadSampleProgramAsync();
        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() => client.RunAsync(runId: "ours"));
        Assert.Contains("mismatched", failure.Message);
    }

    [Fact]
    public void Long_prompt_refreshes_leave_room_for_following_rows_and_count_only_display_updates()
    {
        using var log = new WorkerProgressRecovery("id", 1, 1, () => new MemoryStream());
        var update = new OpenTapProgress { Message = "readout", IsInteractionUpdate = true, AwaitingOperator = true };
        log.Receive(new() { Message = "prompt", AwaitingOperator = true });
        for (var i = 0; i < 40_000; i++) log.Receive(update);
        log.Receive(new() { Message = "row", IsInteractionUpdate = true, Sample = new("V", 1, 12, DateTimeOffset.UnixEpoch) });
        log.Receive(new() { Message = "terminal", IsInteractionUpdate = true, IsCompleted = true });
        var loss = log.Recover();
        Assert.False(loss.Truncated);
        Assert.True(loss.SawTerminalProgress);
        Assert.Equal(40_000, loss.ReadoutUpdates);
        Assert.Equal(3, loss.ReceivedFrames);
        Assert.Equal(1, loss.ReceivedSamples);
        Assert.Equal(2, loss.Frames[1].Sequence);
        Assert.Equal(12, loss.Frames[1].Sample!.Value);
        Assert.Equal("Operator interaction", loss.Frames[1].Message);
        Assert.Contains("40000 display updates", loss.Description);
    }

    [Fact]
    public void Wait_that_ran_out_is_named_in_the_recovered_frames()
    {
        using var log = new WorkerProgressRecovery("id", 1, 1, () => new MemoryStream());
        log.Receive(new() { Message = "", ClosedInteractionId = "wait" });
        Assert.Equal("Operator interaction", Assert.Single(log.Recover().Frames).Message);
    }

    [Fact]
    public void Missing_channel_is_a_projection_error_and_stops_the_prefix()
    {
        using var log = new WorkerProgressRecovery("id", 1, 1, () => new MemoryStream());
        log.Receive(new() { Message = "invalid", Sample = new(null!, 1, 12, DateTimeOffset.UnixEpoch) });
        var loss = log.Recover();
        Assert.True(loss.ProjectionFailed);
        Assert.False(loss.SpoolFailed);
        Assert.True(loss.Truncated);
        Assert.Empty(loss.Frames);
    }

    [Fact]
    public void Disk_full_retains_the_uncommitted_chunk_and_counts_later_loss()
    {
        using var log = new WorkerProgressRecovery("id", 1, 1, () => throw new IOException("disk full"));
        var progress = new OpenTapProgress { Message = new string('x', 8192), Sample = new("V", 0, 1, DateTimeOffset.UnixEpoch) };
        for (var i = 0; i < 80; i++) log.Receive(progress);
        var loss = log.Recover();
        Assert.True(loss.SpoolFailed);
        Assert.True(loss.Truncated);
        Assert.Equal(80, loss.ReceivedSamples);
        Assert.InRange(loss.RetainedSamples, 1, 79);
        Assert.Contains("disk space", loss.Description);
    }

    [Fact]
    public void Oversize_frame_stops_retention_but_counts_delivered_progress_and_terminal_notice()
    {
        using var log = new WorkerProgressRecovery("id", 1, 1, () => throw new InvalidOperationException());
        log.Receive(new() { Message = "prompt text", AwaitingOperator = true, KeyValue = "prompt value" });
        log.Receive(new() { Message = new string('x', WorkerLossDiagnostics.MaxFrameBytes) });
        log.Receive(new() { Message = "terminal", IsCompleted = true });
        var loss = log.Recover();
        Assert.True(loss.LimitReached);
        Assert.True(loss.Truncated);
        Assert.True(loss.SawTerminalProgress);
        Assert.Equal(3, loss.ReceivedFrames);
        Assert.Equal("Operator interaction", Assert.Single(loss.Frames).Message);
        Assert.Null(loss.Frames[0].KeyValue);
    }

    [Fact]
    public void Multi_chunk_spool_read_failure_preserves_the_verified_prefix()
    {
        using var disk = new MemoryStream();
        using var log = new WorkerProgressRecovery("id", 1, 1, () => disk);
        var frame = new OpenTapProgress { Message = new string('x', 8192) };
        for (var i = 0; i < 96; i++) log.Receive(frame);
        Assert.True(disk.Length > 2 * WorkerLossDiagnostics.MaxFrameBytes);
        disk.SetLength(WorkerLossDiagnostics.MaxFrameBytes);
        var loss = log.Recover();
        Assert.True(loss.SpoolFailed);
        Assert.True(loss.Truncated);
        Assert.InRange(loss.Frames.Length, 1, 32);
        Assert.Equal(loss.Frames.Length, loss.Frames[^1].Sequence);
    }

    [Fact]
    public void Long_attempt_never_writes_past_the_byte_budget()
    {
        using var disk = new MemoryStream();
        using var log = new WorkerProgressRecovery("id", 1, 1, () => disk);
        var frame = new OpenTapProgress { Message = new string('x', 65536) };
        for (var i = 0; i < 300; i++) log.Receive(frame);
        Assert.InRange(disk.Length, 1, WorkerLossDiagnostics.MaxBytes);
        var loss = log.Recover();
        Assert.True(loss.LimitReached);
        Assert.True(loss.Truncated);
        Assert.False(loss.SpoolFailed);
        Assert.Equal(300, loss.ReceivedFrames);
        Assert.InRange(loss.Frames.Length, 1, 255);
    }

    [Theory]
    [InlineData(SchemaVersions.WorkerLossTestRunRecord)]
    [InlineData(SchemaVersions.PlotDefaultsTestRunRecord)]
    [InlineData(SchemaVersions.TestRunRecord)]
    public async Task Version_and_evidence_guards_reject_mixed_rewritten_reportable_or_promoted_loss(int version)
    {
        using var temp = new TempDataDirectory();
        var store = new FileRunStore(temp.RunsDirectory);
        using var log = new WorkerProgressRecovery("partial", 1, 1, () => new MemoryStream());
        log.Receive(new() { Message = "incomplete" });
        var loss = log.Recover();
        var selection = OpenTapRunAdmission.Capture(Guid.NewGuid(), null, [], false, null, true).Evidence;
        var run = new TestRunRecord
        {
            RunId = loss.RunId,
            Result = RunResult.Error,
            CompletedAt = DateTimeOffset.UnixEpoch,
            WorkerLoss = loss,
            ExecutionScope = selection.ExecutionScope,
            Selection = selection,
            SchemaVersion = version,
            InitialPlotPolicy = version >= SchemaVersions.PlotDefaultsTestRunRecord ? ReportPlotPolicy.Default : null,
        };
        await store.SaveAsync(run);
        var reopened = Assert.IsType<TestRunRecord>(await store.LoadAsync(run.RunId));
        Assert.True(reopened.HasWorkerLoss);
        Assert.Equal(run.InitialPlotPolicy, reopened.InitialPlotPolicy);
        Assert.Equal(version, Assert.Single(await store.ListAsync()).SchemaVersion);
        var path = Path.Combine(store.GetRunDirectory(run.RunId), "run.json");
        var bytes = await File.ReadAllBytesAsync(path);
        _ = Assert.Throws<SchemaReadOnlyException>(() => DocumentSchemaGate.RequireCurrentHeader(bytes, SchemaDocumentTypes.TestRunRecord, 6));
        foreach (var invalid in new[]
        {
            loss with { ReadoutUpdates = -1 }, loss with { Version = 2 }, loss with { RunId = "other" }, loss with { MissingTerminalSummary = false },
            loss with { Frames = [loss.Frames[0] with { Sequence = 2 }] }, loss with { ReceivedFrames = 10 },
        })
        {
            run.WorkerLoss = invalid;
            _ = await Assert.ThrowsAsync<InvalidDataException>(() => store.SaveAsync(run));
        }
        run.WorkerLoss = loss;
        run.SchemaVersion = 6;
        _ = await Assert.ThrowsAsync<InvalidDataException>(() => store.SaveAsync(run));
        run.SchemaVersion = version;
        run.Samples.Add(new StoredSample { Channel = "faked" });
        _ = await Assert.ThrowsAsync<InvalidDataException>(() => store.SaveAsync(run));
        run.Samples.Clear();
        var settings = new AppSettings { UseMockVisa = true };
        using var reports = new TypstReportService(store, settings);
        _ = await Assert.ThrowsAsync<InvalidOperationException>(() => reports.GeneratePdfAsync(run));
        _ = await Assert.ThrowsAsync<InvalidOperationException>(() => reports.CompileTemplateAsync(run));
        var service = new FixtureReportAttestationService(new MockOperatorCredentialBroker(), store, settings);
        Assert.False((await service.AttestAsync(run, ReportKinds.Certification, skipSigning: true)).Succeeded);
        run.Result = RunResult.Passed;
        _ = Assert.Throws<InvalidOperationException>(() => BenchReferenceEvaluator.Capture("ref", run, [], DateTimeOffset.UnixEpoch));
        _ = await Assert.ThrowsAsync<InvalidDataException>(() => store.SaveAsync(run));
        run.WorkerLoss = null;
        _ = await Assert.ThrowsAsync<InvalidOperationException>(() => reports.CompileTemplateAsync(run));
        _ = await Assert.ThrowsAsync<InvalidOperationException>(() => store.SaveAsync(run));
        Assert.False((await service.AttestAsync(run, ReportKinds.Certification, skipSigning: true)).Succeeded);
        Assert.Equal(bytes, await File.ReadAllBytesAsync(path));
        var legacy = new TestRunRecord { RunId = "v6", SchemaVersion = 6, ExecutionScope = selection.ExecutionScope, Selection = selection };
        await store.SaveAsync(legacy);
        Assert.Equal(6, (await store.LoadAsync("v6"))!.SchemaVersion);
    }
}
