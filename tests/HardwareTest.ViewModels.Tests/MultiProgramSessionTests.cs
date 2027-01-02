using HardwareTest.Core.Runs;
using HardwareTest.Core.StationHealth;
using HardwareTest.Features.RunTest;
using HardwareTest.OpenTap.Host;
using HardwareTest.OpenTap.Host.Worker;
using HardwareTest.OpenTap.Plugins.Basic;
using HardwareTest.ViewModels.Tests.Fakes;
using HardwareTest.ViewModels.Tests.Time;
using Xunit;

namespace HardwareTest.ViewModels.Tests;

[Collection("OpenTAP catalog fixtures")]
public sealed class MultiProgramSessionTests
{
    [Fact]
    public async Task One_worker_enforces_profile_freshness_and_dut_identity_across_program_switches()
    {
        var directory = Directory.CreateTempSubdirectory("station-session-");
        try
        {
            var root = directory.FullName;
            var settings = new FakeSettingsStore(root)
            {
                AppSettings = { UseMockVisa = true, IsEngineerDebugMode = true, CrashEnabled = false, DataDirectory = root },
            };
            var clock = new FakeClock(DateTimeOffset.UtcNow);
            var store = new FileRunStore(Path.Combine(root, "runs"));
            var checks = new FileStationHealthStore(root);
            var gate = new StationHealthGate(checks, settings.AppSettings);
            const string profile = FileStationHealthStore.DefaultProfileId;
            using var worker = new OpenTapWorkerClient(settings.AppSettings);
            var vm = new RunTestViewModel(worker, worker, worker, new OperatorSession(), new FakeRunControl(),
                new FakeReportService(), store, settings.AppSettings, settings, clock: clock, stationHealthStore: checks,
                stationHealthGate: gate)
            { IsEngineerDebugMode = true, UiScheduler = action => action() };

            async Task Open(string name)
            {
                vm.ProgramSelection.RequestPlanFilePath = _ => Task.FromResult<string?>(Path.Combine(root, name + ".TapPlan"));
                await vm.ProgramSelection.OpenPlanFileCommand.ExecuteAsync();
                Assert.True(vm.IsSelectedProgramReady, vm.Status);
                Assert.Equal(name, vm.ProgramSelection.SelectedProgram?.Id);
            }

            async Task Confirm(string serial)
            {
                vm.SessionPanel.DutSerialInput = serial;
                vm.SessionPanel.OperatorInput = "Bench technician";
                await vm.SessionPanel.ConfirmSessionCommand.ExecuteAsync();
            }

            async Task<TestRunRecord> RunAndRead()
            {
                var previous = vm.LastRunId;
                await vm.Run.RunCommand.ExecuteAsync();
                Assert.True(vm.LastRunId is not null && vm.LastRunId != previous, vm.Status);
                return Assert.IsType<TestRunRecord>(await store.LoadAsync(vm.LastRunId!));
            }

            async Task RefuseDut(string name)
            {
                var before = await store.ListAsync();
                await Open(name);
                await Confirm("UNIT-42");
                Assert.False(vm.SessionPanel.SessionBlocked, vm.Status);
                await vm.Run.RunCommand.ExecuteAsync();
                Assert.Contains("station", vm.Status, StringComparison.OrdinalIgnoreCase);
                Assert.Equal(before.Count, (await store.ListAsync()).Count);
            }

            async Task<TestRunRecord> RunHealth(string name, RunResult expected)
            {
                var builtIn = name == StationHealthDemoProgramFactory.CatalogId;
                if (builtIn)
                {
                    await vm.ProgramSelection.RefreshProgramsAsync();
                    vm.ProgramSelection.SelectedProgram = vm.ProgramSelection.Programs.Single(item => item.Id == name);
                    await ((IRunBoardHost)vm).LoadSelectedProgramAsync();
                    Assert.True(vm.IsSelectedProgramReady, vm.Status);
                }
                else
                {
                    await Open(name);
                }
                // Only the built-in demo has a serial-free interactive session.
                // File-backed checks retain the mandatory external program baseline.
                Assert.Equal(!builtIn, vm.SessionPanel.RequireSerial);
                await vm.SessionPanel.ChangeSessionCommand.ExecuteAsync();
                if (!builtIn)
                {
                    var fixture = Assert.Single(vm.SessionPanel.CustomSessionFields);
                    Assert.Equal("fixtureId", fixture.Id);
                    Assert.False(fixture.Required);
                    fixture.Value = "FIX-004";
                }
                await Confirm(builtIn ? "" : "TRAINING-REF-DUT-01");
                Assert.False(vm.SessionPanel.SessionBlocked, vm.Status);
                var run = await RunAndRead();
                Assert.Equal(expected, run.Result);
                Assert.Equal(name, run.PlanId);
                if (builtIn)
                {
                    Assert.True(string.IsNullOrEmpty(run.DutSerial));
                }
                else
                {
                    Assert.Equal("TRAINING-REF-DUT-01", run.DutSerial);
                    Assert.Equal("FIX-004", run.SessionFields["fixtureId"].GetString());
                }
                Assert.Equal(run.RunId, checks.Training.ReadForAdmission(profile)?.RunId);
                Assert.Null(checks.ReadForAdmission(profile));
                return run;
            }

            void Save(string name, bool health, string target = profile, bool fail = false)
            {
                var plan = health ? StationHealthDemoProgramFactory.Create() : SampleProgramFactory.Create();
                var steps = plan.ChildTestSteps[0].ChildTestSteps;
                if (fail) ((ReportStationHealthStep)steps[0].ChildTestSteps[0]).OffsetVolts = 1;
                if (!health)
                {
                    foreach (var prompt in steps.Where(step => step is OperatorPromptStep or OperatorInputStep).ToList())
                        _ = steps.Remove(prompt);
                }

                var fields = health ? """[{"id":"fixtureId","label":"Fixture ID","kind":"string"}]""" : "[]";
                plan.Save(Path.Combine(root, name + ".TapPlan"));
                File.WriteAllText(Path.Combine(root, name + ".program.json"), $$"""
                    {
                      "displayName":"{{name}}", "programKind":"{{(health ? "stationHealth" : "dut")}}",
                      "requireSerial":{{(health ? "false" : "true")}}, "requireOperator":true,
                      "stationHealthProfileId":"{{target}}", "stationHealthGate":"block",
                      "requireStationHealth":{{(health ? "false" : "true")}}, "stationHealthMaxAgeHours":4,
                      "sessionFields":{{fields}},
                      "reportKinds":["status"], "defaultReportKind":"status"
                    }
                    """);
            }

            Save("bench-ok", true);
            Save("bench-fail", true, fail: true);
            Save("assembly", false);
            Save("other-bench", false, target: "other");
            await RefuseDut("assembly");
            var valid = await RunHealth(StationHealthDemoProgramFactory.CatalogId, RunResult.Passed);
            await RefuseDut("other-bench");
            await Open("assembly");
            Assert.True(vm.SessionPanel.RequireSerial);
            await vm.SessionPanel.ChangeSessionCommand.ExecuteAsync();
            await Confirm("");
            Assert.True(vm.SessionPanel.HasDutSerialError);
            await vm.Run.RunCommand.ExecuteAsync();
            _ = Assert.Single(await store.ListAsync());
            await Confirm("UNIT-42");
            var dut = await RunAndRead();
            Assert.Equal(RunResult.Passed, dut.Result);
            Assert.Equal("UNIT-42", dut.DutSerial);
            Assert.Equal("assembly", dut.PlanId);
            var use = Assert.IsType<StationHealthUse>(dut.StationHealth);
            Assert.True(use.Training);
            Assert.Equal(valid.RunId, use.RunId);
            Assert.Equal(profile, use.ProfileId);
            clock.Advance(TimeSpan.FromHours(5));
            await RefuseDut("assembly");
            var reference = await RunHealth("bench-ok", RunResult.Passed);
            var referenceSession = vm.Session.SessionId;
            await Open("assembly");
            Assert.Empty(vm.SessionPanel.CustomSessionFields);
            Assert.True(vm.SessionPanel.SessionBlocked);
            Assert.NotEqual(referenceSession, vm.Session.SessionId);
            Assert.Empty(vm.Session.DutSerial);
            Assert.Empty(vm.SessionPanel.DutSerialInput);
            Assert.False(vm.CanStartRun);
            await vm.Run.RunCommand.ExecuteAsync();
            Assert.Equal(reference.RunId, vm.LastRunId);
            Assert.Equal(3, (await store.ListAsync()).Count);
            await Confirm("UNIT-43");
            var secondDut = await RunAndRead();
            Assert.Equal(RunResult.Passed, secondDut.Result);
            Assert.Equal("UNIT-43", secondDut.DutSerial);
            Assert.Empty(secondDut.SessionFields);
            Assert.Equal("bench-ok", secondDut.StationHealth?.ProgramId);
            _ = await RunHealth("bench-fail", RunResult.Failed);
            await RefuseDut("assembly");
            Assert.Equal(5, (await store.ListAsync()).Count);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }
}
