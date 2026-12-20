using System.Reactive.Concurrency;
using System.Text.Json;
using HardwareTest.Core.Engine;
using HardwareTest.Core.Hardware;
using HardwareTest.Core.Runs;
using HardwareTest.Core.Spectra;
using HardwareTest.Features.RunTest;
using HardwareTest.OpenTap.Host;
using HardwareTest.OpenTap.Host.Worker;
using HardwareTest.OpenTap.Plugins.Basic;
using HardwareTest.ViewModels.Tests.Fakes;
using Xunit;

namespace HardwareTest.ViewModels.Tests;

[Collection("OpenTAP catalog fixtures")]
public sealed class DiagnosticCaptureJourneyTests(ITestOutputHelper output)
{
    [Fact]
    public async Task Five_suites_with_a_disabled_capture_parent_survive_reload_abort_retry_and_full_run()
    {
        var directory = Directory.CreateTempSubdirectory("diagnostic-captures-");
        var reports = new FakeReportService();
        try
        {
            var path = Path.Combine(directory.FullName, "inspection.TapPlan");
            var disabledId = await SaveProgram(path);
            var settings = new FakeSettingsStore(directory.FullName)
            {
                AppSettings = { UseMockVisa = true, IsEngineerDebugMode = true, CrashEnabled = false, DataDirectory = directory.FullName },
            };
            var runs = new FileRunStore(settings.RunsDirectory);
            // Queue worker notifications and delayed progress flushes on one UI thread.
            using var ui = new EventLoopScheduler();
            using var worker = new OpenTapWorkerClient(settings.AppSettings);
            var vm = new RunTestViewModel(worker, worker, worker, new OperatorSession(), new RunControl(new VisaSessionGate()),
                reports, runs, settings.AppSettings, settings)
            { IsEngineerDebugMode = true, UiScheduler = action => ui.Schedule(action) };
            vm.ProgramSelection.RequestPlanFilePath = _ => Task.FromResult<string?>(path);
            await vm.ProgramSelection.OpenPlanFileCommand.ExecuteAsync();
            Assert.True(vm.IsSelectedProgramReady, vm.ProgramDetailsText);
            vm.SessionPanel.DutSerialInput = "SIM-35";
            vm.SessionPanel.OperatorInput = "Inspector";
            await vm.SessionPanel.ConfirmSessionCommand.ExecuteAsync();
            Assert.False(vm.SessionPanel.SessionBlocked, vm.Status);

            var authored = await worker.PrepareRunAsync(null, true, default);
            const string parent = "Inspection/Suite 27/Optional";
            Assert.True(worker.TrySetStepEnabled(parent, false));
            int[] chosen = [2, 8, 17, 27, 34];
            var paths = chosen.Select(n => $"Inspection/Suite {n}").ToArray();
            foreach (var group in paths.Reverse())
            {
                var stage = vm.StepTree.Stages.Single(row => row.Path == group);
                vm.StepTree.SelectedStage = stage;
                vm.StepTree.SelectedStep = stage.Step;
                await vm.AddDiagnosticCommand.ExecuteAsync();
            }
            var before = await worker.PrepareDiagnosticAsync(paths, default);
            await vm.ProgramSelection.OpenPlanFileCommand.ExecuteAsync();
            Assert.True(vm.IsSelectedProgramReady, vm.ProgramDetailsText);
            Assert.Equal(paths, vm.DiagnosticPaths);
            var reloaded = await worker.PrepareDiagnosticAsync(paths, default);
            Assert.NotEqual(before.LoadId, reloaded.LoadId);
            Assert.Equal(before.Evidence, reloaded.Evidence);
            Assert.Equal("-" + disabledId, reloaded.Evidence.ChangedStepIds);
            Assert.Equal(paths, reloaded.Evidence.Roots!.Paths());
            Assert.Equal(RunExecutionScopes.DiagnosticSelection, reloaded.Evidence.ExecutionScope);
            output.WriteLine($"Reload {before.LoadId} -> {reloaded.LoadId}, roots={string.Join(", ", paths)}, changes={reloaded.Evidence.ChangedStepIds}");

            var stopped = await RunThroughPrompt(reloaded.Evidence, cancel: true);
            Assert.Equal(RunResult.Cancelled, stopped.Result);
            Assert.Equal(paths, vm.DiagnosticPaths);
            Assert.Equal(reloaded.Evidence, (await worker.PrepareDiagnosticAsync(paths, default)).Evidence);
            var retry = await RunThroughPrompt(reloaded.Evidence, cancel: false);
            CheckMeasurements(retry, chosen, ["active"]);

            // Removing the earlier scalar must not reuse the previous run's frequency.
            vm.SelectedDiagnosticPath = paths[0];
            await vm.RemoveDiagnosticCommand.ExecuteAsync();
            Assert.Equal(paths.Skip(1), vm.DiagnosticPaths);
            Assert.True(vm.CanStartDiagnostics, vm.DiagnosticRunTip);
            await vm.Run.RunDiagnosticsCommand.ExecuteAsync().WaitAsync(TimeSpan.FromSeconds(45));
            var missing = await Read(vm.LastRunId!);
            Assert.Equal(RunExecutionScopes.DiagnosticSelection, missing.ExecutionScope);
            Assert.Equal(paths.Skip(1), missing.Selection!.Roots!.Paths());
            Assert.Equal(RunResult.Error, missing.Result);
            Assert.Contains("earlier frequency producer", missing.ErrorMessage);
            Assert.Empty(missing.Samples);
            output.WriteLine($"{missing.RunId} {missing.ExecutionScope} {missing.Result} samples=0 {missing.ErrorMessage}");

            await vm.ClearDiagnosticsCommand.ExecuteAsync();
            Assert.True(worker.TrySetStepEnabled(parent, true));
            Assert.Equal(authored.Evidence, (await worker.PrepareRunAsync(null, true, default)).Evidence);
            Assert.Equal(RunExecutionScopes.FullSuite, authored.Evidence.ExecutionScope);
            var full = await RunThroughPrompt(authored.Evidence, cancel: false);
            CheckMeasurements(full, Enumerable.Range(0, 35), ["active", "outside", "optional"]);
            Assert.NotEmpty(full.StepAttempts);
            Assert.All(full.StepAttempts, step => Assert.Equal(1, step.AttemptCount));
            Assert.NotEqual(retry.SpectrumEnvelopeResults.Single().CaptureId,
                full.SpectrumEnvelopeResults.Single(score => score.EnvelopeId == "active").CaptureId);
            var history = await new FileRunStore(settings.RunsDirectory).ListAsync();
            Assert.Equal(4, history.Count);
            foreach (var saved in new[] { stopped, retry, missing, full })
            {
                Assert.Equal(saved.ExecutionScope, history.Single(item => item.RunId == saved.RunId).ExecutionScope);
                Assert.Equal(saved.Selection, (await Read(saved.RunId)).Selection);
            }

            async Task<TestRunRecord> Read(string id)
            {
                return Assert.IsType<TestRunRecord>(await new FileRunStore(settings.RunsDirectory).LoadAsync(id));
            }

            async Task<TestRunRecord> RunThroughPrompt(RunSelectionEvidence expected, bool cancel)
            {
                var prompt = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                void OnInteraction(object? sender, System.ComponentModel.PropertyChangedEventArgs args)
                {
                    // Let the current frame finish before the test responds to the prompt.
                    if (vm.Interaction.IsAwaitingOperator) _ = ui.Schedule(() => { _ = prompt.TrySetResult(); });
                }

                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(45));
                vm.Interaction.PropertyChanged += OnInteraction;
                try
                {
                    if (expected.Roots is null) Assert.True(vm.CanStartRun, vm.CanStartRunTip);
                    else Assert.True(vm.CanStartDiagnostics, vm.DiagnosticRunTip);
                    var command = expected.Roots is null ? vm.Run.RunCommand : vm.Run.RunDiagnosticsCommand;
                    var run = command.ExecuteAsync();
                    _ = await Task.WhenAny(run, prompt.Task).WaitAsync(timeout.Token);
                    Assert.True(prompt.Task.IsCompletedSuccessfully, vm.Status);
                    Assert.True(worker.IsAwaitingOperator);
                    var pending = await Read(vm.LastRunId!);
                    Assert.True(pending.IsInProgress);
                    Assert.Equal(RunResult.Unknown, pending.Result);
                    Assert.Equal(expected.ExecutionScope, pending.ExecutionScope);
                    Assert.Equal(expected, pending.Selection);
                    if (cancel) await vm.Run.CancelCommand.ExecuteAsync();
                    else await vm.ContinueOperatorAttentionAsync().WaitAsync(timeout.Token);
                    await run.WaitAsync(timeout.Token);
                    var saved = await Read(pending.RunId);
                    Assert.False(saved.IsInProgress, vm.Status);
                    Assert.Equal(expected.ExecutionScope, saved.ExecutionScope);
                    Assert.Equal(expected, saved.Selection);
                    output.WriteLine($"{saved.RunId} {pending.ExecutionScope} -> {saved.ExecutionScope} {saved.Result} " +
                        $"scalars={saved.Samples.Count(row => !row.IsCapture)} spectra={saved.SpectrumEnvelopeResults.Count}");
                    return saved;
                }
                finally
                {
                    vm.Interaction.PropertyChanged -= OnInteraction;
                }
            }
        }
        finally
        {
            File.Delete(reports.PdfPath);
            directory.Delete(recursive: true);
        }
    }

    private static void CheckMeasurements(TestRunRecord run, IEnumerable<int> suites, string[] spectra)
    {
        Assert.True(run.Result == RunResult.Passed, run.ErrorMessage);
        Assert.Equal(suites.Select(n => $"carrier.{n}"), run.Samples.Where(row => !row.IsCapture).Select(row => row.Channel));
        Assert.Equal(spectra, run.SpectrumEnvelopes.Select(item => item.Envelope.Id));
        Assert.Equal(spectra, run.SpectrumEnvelopeResults.Select(item => item.EnvelopeId));
        var source = run.Samples.Single(row => row.Channel == "carrier.2");
        _ = Assert.NotNull(source.StepRunId);
        Assert.Equal(spectra.Length * 2, run.Samples.Count(row => row.IsCapture));
        foreach (var score in run.SpectrumEnvelopeResults)
        {
            Assert.Equal("Pass", score.Verdict);
            Assert.NotNull(score.CaptureId);
            Assert.Equal(source.StepRunId, score.ResolvedFrequency!.SourceStepRunId);
            var envelope = run.SpectrumEnvelopes.Single(item => item.Envelope.Id == score.EnvelopeId).Envelope;
            var rows = run.Samples.Where(row => row.CaptureId == score.CaptureId).ToArray();
            Assert.Equal(2, rows.Length);
            Assert.All(rows, row =>
            {
                Assert.Equal(envelope.CaptureProducerStepId, row.ProducerStepId);
                Assert.Equal(score.StepRunId, row.StepRunId);
            });
        }
    }

    private static async Task<Guid> SaveProgram(string path)
    {
        var plan = new global::OpenTap.TestPlan();
        var root = new TestGroupStep { Name = "Inspection" };
        plan.ChildTestSteps.Add(root);
        var optional = new TestGroupStep { Name = "Optional" };
        var suites = Enumerable.Range(0, 35).Select(n => new TestGroupStep { Name = $"Suite {n}" }).ToArray();
        var readings = Enumerable.Range(0, 35).Select(n => new PublishBandScalarStep
        { Name = $"Reading {n}", MetricName = $"carrier.{n}", Unit = "Hz", Value = 100 }).ToArray();
        for (var i = 0; i < suites.Length; i++)
        {
            root.ChildTestSteps.Add(suites[i]);
            suites[i].ChildTestSteps.Add(readings[i]);
        }
        suites[27].ChildTestSteps.Add(optional);
        suites[34].ChildTestSteps.Add(new OperatorPromptStep { Name = "Review", Message = "Review the sample" });
        SpectrumEnvelope AddCapture(TestGroupStep group, string metric)
        {
            var capture = new SyntheticSpectrumStep { Name = $"Acquire {metric}", Metric = metric };
            group.ChildTestSteps.Add(capture);
            return new(metric, 1, metric, "dBV", "Tests", DateTimeOffset.UnixEpoch, "Check spectrum",
                [new(100, -5, -10, 0), new(101, -5, -10, 0)], [new("Sweep", 100, 101, 1, 1)])
            {
                CaptureProducerStepId = capture.Id,
                FrequencyBinding = new("carrier.2", "Hz", 99, 101, 100, ProducerStepId: readings[2].Id),
            };
        }
        var sidecar = new ProgramSidecar
        {
            DisplayName = "Inspection",
            RequireSerial = true,
            RequireOperator = true,
            SpectrumEnvelopes = [AddCapture(suites[8], "active"), AddCapture(suites[18], "outside"), AddCapture(optional, "optional")],
        };
        plan.Save(path);
        await File.WriteAllTextAsync(Path.ChangeExtension(path, ".program.json"),
            JsonSerializer.Serialize(sidecar, ProgramCatalogJsonContext.Default.ProgramSidecar));
        return optional.Id;
    }

    public sealed class SyntheticSpectrumStep : global::OpenTap.TestStep
    {
        public string Metric { get; set; } = "trace";

        public override void Run()
        {
            var id = Guid.NewGuid().ToString("D");
            Results.PublishTable("Capture",
                ["Channel", "Value", "Unit", "CaptureId", "Coordinate", "CoordinateUnit", "CoordinateBasis"],
                [ new[] { Metric, Metric }, new[] { -5d, -5d }, new[] { "dBV", "dBV" }, new[] { id, id },
                    new[] { 100d, 101d }, new[] { "Hz", "Hz" }, new[] { "PointSamples", "PointSamples" } ]);
            UpgradeVerdict(global::OpenTap.Verdict.Pass);
        }
    }
}
