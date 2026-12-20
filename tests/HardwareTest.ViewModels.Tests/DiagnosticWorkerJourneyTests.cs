using HardwareTest.Core.BenchReferences;
using HardwareTest.Core.Credentials;
using HardwareTest.Core.Reporting;
using HardwareTest.Core.Runs;
using HardwareTest.Core.Settings;
using HardwareTest.Features.Results;
using HardwareTest.Features.RunTest;
using HardwareTest.OpenTap.Host;
using HardwareTest.OpenTap.Host.Worker;
using HardwareTest.OpenTap.Plugins.Basic;
using HardwareTest.ViewModels.Tests.Fakes;
using Xunit;

namespace HardwareTest.ViewModels.Tests;

[Collection("OpenTAP catalog fixtures")]
public sealed class DiagnosticWorkerJourneyTests
{
    [Fact]
    public async Task Saved_disabled_guard_group_replays_only_an_unchanged_setting_in_the_worker()
    {
        var directory = Directory.CreateTempSubdirectory("saved-guard-");
        try
        {
            var plan = StationHealthDemoProgramFactory.Create();
            var group = plan.ChildTestSteps[0].ChildTestSteps[1];
            group.Enabled = false;
            var path = Path.Combine(directory.FullName, "guarded.TapPlan");
            plan.Save(path);
            var settings = new AppSettings { UseMockVisa = true, DataDirectory = directory.FullName, CrashEnabled = false };
            var key = OpenTapParameterInfo.FormatStepMemberKey(group.Id.ToString(), "Enabled");
            var setting = new PlanParameterOverride { PlanId = "guarded", MemberKey = key, Value = "False" };
            settings.PlanParameterOverrides.Add(setting);
            using var worker = new OpenTap.Host.Worker.OpenTapWorkerClient(settings);
            var overrides = new StationOverridesViewModel(worker, worker, settings, null, _ => { });
            for (var load = 0; load < 2; load++)
            {
                await worker.LoadPlanAsync(path);
                await overrides.ApplySavedParameterOverridesAsync("guarded", CancellationToken.None);
                Assert.False(Assert.Single(worker.StepTree).Children[1].Enabled);
            }
            setting.Value = "true";
            var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
                overrides.ApplySavedParameterOverridesAsync("guarded", CancellationToken.None));
            Assert.Contains(key, error.Message);
            Assert.False(Assert.Single(worker.StepTree).Children[1].Enabled);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Five_of_thirty_five_file_suites_stay_diagnostic_across_worker_reload_and_reopen(bool list)
    {
        var directory = Directory.CreateTempSubdirectory("selection-");
        try
        {
            var root = directory.FullName;
            var path = Path.Combine(root, "inspection.TapPlan");
            var plan = new global::OpenTap.TestPlan();
            var order = new TestGroupStep { Name = "Inspection" };
            plan.ChildTestSteps.Add(order);
            for (var n = 0; n < 35; n++)
            {
                var group = new TestGroupStep { Name = $"Suite {n}" };
                group.ChildTestSteps.Add(new PublishBandScalarStep
                {
                    Name = $"Reading {n}",
                    MetricName = $"volts.{n}",
                    Unit = "V",
                    Value = n,
                });
                order.ChildTestSteps.Add(group);
            }
            plan.Save(path);
            await File.WriteAllTextAsync(Path.ChangeExtension(path, ".program.json"),
                """{"displayName":"Inspection","requireSerial":true,"requireOperator":true}""");
            var settings = new FakeSettingsStore
            {
                AppSettings = { UseMockVisa = true, IsEngineerDebugMode = true, CrashEnabled = false, DataDirectory = root },
            };
            var runs = new FileRunStore(Path.Combine(root, "runs"));
            using var reports = new TypstReportService(runs, settings.AppSettings);
            using var worker = new OpenTapWorkerClient(settings.AppSettings);
            var vm = new RunTestViewModel(worker, worker, worker, new OperatorSession(), new FakeRunControl(),
                reports, runs, settings.AppSettings, settings)
            { IsEngineerDebugMode = true, UiScheduler = action => action() };
            vm.ProgramSelection.RequestPlanFilePath = _ => Task.FromResult<string?>(path);
            await vm.ProgramSelection.OpenPlanFileCommand.ExecuteAsync();
            Assert.True(vm.IsSelectedProgramReady, vm.Status);
            vm.SessionPanel.DutSerialInput = "SN-35";
            vm.SessionPanel.OperatorInput = "Inspector";
            await vm.SessionPanel.ConfirmSessionCommand.ExecuteAsync();
            Assert.False(vm.SessionPanel.SessionBlocked, vm.Status);
            var requested = Enumerable.Range(0, 5).Select(n => $"Inspection/Suite {n}").ToArray();
            if (list)
            {
                foreach (var group in requested.Reverse())
                {
                    var stage = vm.StepTree.Stages.Single(row => row.Path == group);
                    vm.StepTree.SelectedStage = stage;
                    vm.StepTree.SelectedStep = stage.Step;
                    await vm.AddDiagnosticCommand.ExecuteAsync();
                }
                Assert.Equal(requested, vm.DiagnosticPaths);
            }
            else
            {
                foreach (var group in Assert.Single(worker.StepTree).Children.Skip(5))
                    Assert.True(worker.TrySetStepEnabled(group.Path, false));
            }
            Task<OpenTapRunAdmission> Prepare()
            {
                return list
                ? worker.PrepareDiagnosticAsync(requested, default)
                : worker.PrepareRunAsync(null, true, default);
            }

            var expected = await Prepare();
            await vm.ProgramSelection.OpenPlanFileCommand.ExecuteAsync();
            Assert.True(vm.IsSelectedProgramReady, vm.ProgramAvailabilityMessage);
            Assert.Equal(list ? 35 : 5, Assert.Single(worker.StepTree).Children.Count(item => item.Enabled));
            if (list) Assert.Equal(requested, vm.DiagnosticPaths);
            var reloaded = await Prepare();
            Assert.NotEqual(expected.LoadId, reloaded.LoadId);
            Assert.Equal(expected.Evidence, reloaded.Evidence);
            if (list) await vm.Run.RunDiagnosticsCommand.ExecuteAsync();
            else await vm.Run.RunCommand.ExecuteAsync();
            Assert.False(string.IsNullOrEmpty(vm.LastRunId), vm.Status);
            var run = Assert.IsType<TestRunRecord>(await runs.LoadAsync(vm.LastRunId!));
            Assert.Equal(RunResult.Passed, run.Result);
            Assert.Equal(RunExecutionScopes.DiagnosticSelection, run.ExecutionScope);
            Assert.Equal(expected.Evidence, run.Selection);
            Assert.Equal(BenchProgramHandoff.Hash(await File.ReadAllBytesAsync(path)), run.PlanSha256);
            Assert.Equal(BenchProgramHandoff.Hash(await File.ReadAllBytesAsync(Path.ChangeExtension(path, ".program.json"))),
                run.ProgramSidecarSha256);
            Assert.Equal(run.PlanSha256, run.Selection!.PlanSha256);
            Assert.Equal(run.ProgramSidecarSha256, run.Selection.SidecarSha256);
            Assert.Equal(Enumerable.Range(0, 5).Select(n => $"volts.{n}"), run.Samples.Select(s => s.Channel));
            Assert.Equal(ReportKinds.Status, Assert.Single(run.Reports).Kind);
            Assert.True(File.Exists(run.Reports.Single().PdfPath));
            var service = new FixtureReportAttestationService(new MockOperatorCredentialBroker(), runs, settings.AppSettings,
                reports: new(() => reports));
            Assert.False((await service.AttestAsync(run, ReportKinds.Certification, skipSigning: true)).Succeeded);

            if (list)
            {
                Assert.Equal(requested, run.Selection.Roots!.Paths());
                Assert.Null(run.SelectedStepPath);
                Assert.Empty(run.Selection.ChangedStepIds);
                var results = new ResultsViewModel(runs, reports, settings: settings.AppSettings);
                await results.OpenRunByIdAsync(run.RunId);
                Assert.Equal(run.Selection, results.OpenedRun!.Selection);
                foreach (var group in requested) Assert.Contains(group, results.RunIdentityText);
                var rule = new BenchReferenceRule
                {
                    RuleId = "voltage",
                    MetricKey = "volts.0",
                    ProducerStepId = run.Samples[0].ProducerStepId!.Value,
                    ReferenceKey = "golden.voltage",
                    Unit = "V",
                    Tolerance = 0.01
                };
                var rejected = Assert.Throws<InvalidOperationException>(() => BenchReferenceEvaluator.Capture(
                    "Reference", results.OpenedRun, [rule], DateTimeOffset.UtcNow));
                Assert.Contains("cannot qualify", rejected.Message);
            }
            else
            {
                foreach (var group in Assert.Single(worker.StepTree).Children.Skip(5))
                    Assert.True(worker.TrySetStepEnabled(group.Path, true));
            }
            await vm.Run.RunCommand.ExecuteAsync();
            var full = Assert.IsType<TestRunRecord>(await runs.LoadAsync(vm.LastRunId!));
            Assert.NotEqual(run.RunId, full.RunId);
            Assert.Equal(RunExecutionScopes.FullSuite, full.ExecutionScope);
            Assert.Equal(35, full.Samples.Count);
            Assert.Equal(run.PlanSha256, full.PlanSha256);
            Assert.Equal(run.ProgramSidecarSha256, full.ProgramSidecarSha256);
            Assert.Equal(expected.Evidence, (await runs.LoadAsync(run.RunId))!.Selection);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }
}
