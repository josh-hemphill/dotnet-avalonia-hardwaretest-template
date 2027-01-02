using System.Text.Json;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.VisualTree;
using HardwareTest.Core.Runs;
using HardwareTest.Core.StationHealth;
using HardwareTest.Core.Time;
using HardwareTest.OpenTap.Host;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace HardwareTest.E2E.Tests;

[Collection("E2E")]
public sealed class OperatorStationHealthJourneyTests
{
    [AvaloniaFact]
    public async Task External_training_switches_replace_units_and_choices_without_carrying_over_answers()
    {
        var app = E2EHarness.RequireApp();
        Assert.True(app.SettingsStore.AppSettings.UseMockVisa);
        Assert.Null(app.SettingsStore.AppSettings.NativeGpibSimulation);
        using var health = Program(true);
        using var dut = Program(false);
        using var shown = E2EHarness.ShowMainWindow();
        shown.Main.NavigateToPageId("RunTest");
        var run = shown.Main.RunTest;
        var panel = run.SessionPanel;
        await run.ProgramSelection.RefreshProgramsAsync();
        var checkId = await ExecuteAsync(health, "REF-9", "Morgan", "100", "A");
        var sweepId = await ExecuteAsync(dut, "DUT-42", "Riley", "2", "B");
        await SelectAsync(health);

        var runs = app.Services.GetRequiredService<IRunStore>();
        var check = Assert.IsType<TestRunRecord>(await runs.LoadAsync(checkId));
        var sweep = Assert.IsType<TestRunRecord>(await runs.LoadAsync(sweepId));
        Assert.Equal(checkId, sweep.StationHealth?.RunId);
        Assert.True(sweep.StationHealth?.Training);
        Assert.Equal("0042", check.SessionFields["lot"].GetString());
        Assert.DoesNotContain("lot", sweep.SessionFields.Keys);
        AssertSaved(check, health.Id, "REF-9", "Morgan", 100, "Reference", "A");
        AssertSaved(sweep, dut.Id, "DUT-42", "Riley", 2, "Sweep", "B");

        static MockProgram Program(bool reference)
        {
            return new(reference ? ProgramKinds.StationHealth : ProgramKinds.Dut,
            "typed-training", fields:
            [
                new("stationId", "Station ID", ProgramSessionField.Text, true),
                new("fixtureId", "Fixture ID", ProgramSessionField.Text, true),
                new("delay", "Delay", ProgramSessionField.Integer, true)
                    { Minimum = reference ? 50 : 1, Maximum = reference ? 500 : 5, Unit = reference ? "ms" : "s" },
                new("mode", "Mode", ProgramSessionField.Text, true)
                    { Choices = reference ? ["Zero", "Reference"] : ["Quick", "Sweep"] },
                new("lot", "Lot", ProgramSessionField.Text),
            ]);
        }

        IEnumerable<T> Visible<T>() where T : Control
        {
            return shown.Window.GetVisualDescendants().OfType<T>().Where(control => control.IsEffectivelyVisible);
        }

        TextBox Input(string id)
        {
            return Assert.Single(Visible<TextBox>(), box => box.Name == id || Equals(box.Tag, id));
        }

        ComboBox Mode()
        {
            return Assert.Single(Visible<ComboBox>(), box => Equals(box.Tag, "mode"));
        }

        async Task SelectAsync(MockProgram program)
        {
            var selector = Assert.Single(Visible<ComboBox>(), box => ReferenceEquals(box.ItemsSource, run.ProgramSelection.Programs));
            selector.SelectedItem = Assert.Single(run.ProgramSelection.Programs, item => item.Id == program.Id);
            await E2EHarness.WaitUntilAsync(() => run.IsSelectedProgramReady && run.Session.ProgramId == program.Id);
            shown.Window.Dispatcher.RunJobs();
            Assert.True(panel.RequireSerial && panel.RequireOperator && panel.SessionBlocked);
            Assert.Empty(run.Session.SessionFields);
            Assert.All(panel.CustomSessionFields, field => Assert.Empty(field.ToResponseValue()));
            Assert.Null(Mode().SelectedItem);
            string[] choices = program == health ? ["Zero", "Reference"] : ["Quick", "Sweep"];
            Assert.Equal(choices, Mode().Items.Cast<string>());
            var units = program == health ? "50 to 500 ms" : "1 to 5 s";
            Assert.Contains(Visible<TextBlock>(), item => item.Text?.Contains(units, StringComparison.Ordinal) == true);
        }

        async Task<string> ExecuteAsync(MockProgram program, string serial, string technician, string delay, string asset)
        {
            await SelectAsync(program);
            Input("DutSerialBox").Text = serial;
            Input("TechnicianBox").Text = technician;
            Input("stationId").Text = "Station-" + asset;
            Input("fixtureId").Text = "Fixture-" + asset;
            if (program == health) Input("lot").Text = "0042";
            Mode().SelectedIndex = 1;
            if (program == dut)
            {
                Input("delay").Text = "100"; // Valid in milliseconds for the preceding health program only.
                await panel.ConfirmSessionCommand.ExecuteAsync();
                Assert.False(run.CanStartRun);
                Assert.Contains("1 to 5 s", panel.CustomSessionFields.Single(field => field.Id == "delay").ValidationError);
            }
            Input("delay").Text = delay;
            await panel.ConfirmSessionCommand.ExecuteAsync();
            Assert.True(run.CanStartRun, run.CanStartRunTip);
            var execution = run.Run.RunCommand.ExecuteAsync();
            await E2EHarness.WaitUntilAsync(() => execution.IsCompleted);
            await execution;
            return Assert.IsType<string>(run.LastRunId);
        }

        static void AssertSaved(TestRunRecord record, string id, string serial, string technician, int delay, string mode, string asset)
        {
            Assert.Equal(RunResult.Passed, record.Result);
            Assert.Equal(id, record.PlanId);
            Assert.Equal(serial, record.DutSerial);
            Assert.Equal(technician, record.OperatorName);
            Assert.Equal(delay, record.SessionFields["delay"].GetInt32());
            Assert.Equal(mode, record.SessionFields["mode"].GetString());
            Assert.Equal("Station-" + asset, record.SessionFields["stationId"].GetString());
            Assert.Equal("Fixture-" + asset, record.SessionFields["fixtureId"].GetString());
        }
    }

    [AvaloniaTheory]
    [InlineData(false, true)]
    [InlineData(true, true)]
    [InlineData(true, false)]
    public async Task Training_health_qualifies_only_the_matching_profile_and_freezes_evidence_for_the_gated_dut(
        bool externalHealth, bool requireDutAssetIds)
    {
        var app = E2EHarness.RequireApp();
        Assert.True(app.SettingsStore.AppSettings.UseMockVisa);
        Assert.Null(app.SettingsStore.AppSettings.NativeGpibSimulation);
        Assert.Equal(app.SettingsStore.RootDirectory, app.SettingsStore.AppSettings.DataDirectory);

        var profile = externalHealth ? "training-rack" : FileStationHealthStore.DefaultProfileId;
        using var qualification = externalHealth ? new MockProgram(ProgramKinds.StationHealth, profile) : null;
        using var sweep = new MockProgram(ProgramKinds.Dut, profile, requireDutAssetIds);
        var healthId = qualification?.Id ?? StationHealthDemoProgramFactory.CatalogId;
        using var shown = E2EHarness.ShowMainWindow();
        var services = app.Services;
        var runs = services.GetRequiredService<IRunStore>();
        var health = services.GetRequiredService<IStationHealthStore>();
        var training = Assert.IsAssignableFrom<IStationHealthStore>(health.Training);
        var now = services.GetRequiredService<IClock>().UtcNow;
        shown.Main.NavigateToPageId("RunTest");
        var run = shown.Main.RunTest;
        var panel = run.SessionPanel;
        await run.ProgramSelection.RefreshProgramsAsync();

        // Exercise both the disabled button state and the command's independent admission check.
        await SelectAsync(sweep.Id);
        await ConfirmAsync("DUT-42");
        Assert.False(panel.SessionBlocked, run.Status);
        await AssertBlockedAsync("missing");
        await training.WriteAsync(new StationHealthRecord
        {
            ProfileId = "other",
            MeasuredAt = now,
            ProgramId = healthId,
            RunId = "wrong-profile",
        });
        Assert.Equal(StationHealthVerdicts.Pass, training.ReadForAdmission("other")?.Verdict);
        await AssertBlockedAsync("missing");
        await training.WriteAsync(new StationHealthRecord { ProfileId = profile, MeasuredAt = now, Verdict = StationHealthVerdicts.Fail });
        await AssertBlockedAsync("Fail");

        // An expired, identifiable pass allows a one-run approval request. Cancel it in the real dialog.
        await training.WriteAsync(new StationHealthRecord
        {
            ProfileId = profile,
            MeasuredAt = now.AddHours(-2),
            ProgramId = healthId,
            RunId = "expired",
        });
        run.RefreshStationHealthGate();
        Assert.Contains("expired", run.CanStartRunTip);
        var attempt = run.Run.RunCommand.ExecuteAsync();
        await E2EHarness.WaitUntilAsync(() => attempt.IsCompleted || shown.Window.OwnedWindows.Any(w => w.Title == "Expired station health"));
        var dialog = Assert.Single(shown.Window.OwnedWindows, w => w.Title == "Expired station health");
        var buttons = dialog.GetVisualDescendants().OfType<Button>();
        Assert.False(Assert.Single(buttons, button => Equals(button.Content, "Use for this run")).IsEnabled);
        OperatorWorkflowUiTests.Click(Assert.Single(buttons, button => Equals(button.Content, "Cancel")));
        await attempt;
        Assert.False(run.IsRunning);
        Assert.Null(run.LastRunId);
        Assert.Empty(await runs.ListAsync());

        // Only the built-in health demo has a serial-free Operator session. External plans keep their baseline.
        await panel.ChangeSessionCommand.ExecuteAsync();
        await SelectAsync(healthId);
        Assert.Equal(externalHealth, panel.RequireSerial);
        Assert.Equal(externalHealth, panel.RequireOperator);
        if (externalHealth)
        {
            await ConfirmAsync("");
            Assert.True(panel.HasDutSerialError);
            await ConfirmAsync("CAL-REF-9", "");
            Assert.True(panel.HasOperatorError);
            panel.CustomSessionFields.Single(field => field.Id == "f_ref").Value = "50";
            panel.CustomSessionFields.Single(field => field.Id == "adapter").SelectedChoice = "false";
            await ConfirmAsync("CAL-REF-9");
        }
        else
        {
            Assert.Empty(panel.CustomSessionFields);
            await panel.ConfirmSessionCommand.ExecuteAsync();
        }
        var check = await ExecuteAsync(healthId);
        if (externalHealth)
        {
            Assert.Equal("CAL-REF-9", check.DutSerial);
            AssertAssets(check, "Morgan");
            Assert.Equal(50, check.SessionFields["f_ref"].GetInt32());
            Assert.False(check.SessionFields["adapter"].GetBoolean());
            Assert.DoesNotContain("ambientC", check.SessionFields.Keys);
        }
        else
        {
            Assert.True(string.IsNullOrEmpty(check.DutSerial));
            Assert.Empty(check.SessionFields);
        }
        var qualified = Assert.IsType<StationHealthRecord>(training.ReadForAdmission(profile));
        Assert.Equal(StationHealthVerdicts.Pass, qualified.Verdict);
        Assert.Equal(check.RunId, qualified.RunId);
        Assert.Null(health.TryRead(profile));

        await SelectAsync(sweep.Id);
        // Matching field IDs on two plans must not carry calibration answers into DUT evidence.
        Assert.Empty(run.Session.SessionFields);
        Assert.All(panel.CustomSessionFields, field => Assert.Empty(field.ToResponseValue()));
        Assert.True(panel.SessionBlocked);
        Assert.True(panel.RequireSerial);
        Assert.True(panel.RequireOperator);
        await ConfirmAsync("");
        Assert.True(panel.HasDutSerialError);
        Assert.False(run.CanStartRun);
        await run.Run.RunCommand.ExecuteAsync();
        Assert.Equal(check.RunId, Assert.Single(await runs.ListAsync()).RunId);
        await ConfirmAsync("DUT-42", "");
        Assert.True(panel.SessionBlocked);
        Assert.False(run.CanStartRun);
        Assert.Contains("Operator name is required", run.Status);
        var missingOperator = panel.HasOperatorError;
        var serialError = panel.DutSerialError;
        panel.CustomSessionFields.Single(field => field.Id == "ambientC").Value = "22.5";
        await ConfirmAsync("DUT-42", "Riley");
        var dut = await ExecuteAsync(sweep.Id);
        Assert.Equal("DUT-42", dut.DutSerial);
        if (requireDutAssetIds)
        {
            AssertAssets(dut, "Riley");
        }
        else
        {
            Assert.Equal("Riley", dut.OperatorName);
            Assert.DoesNotContain("stationId", dut.SessionFields.Keys);
            Assert.DoesNotContain("fixtureId", dut.SessionFields.Keys);
            AssertAssets(Assert.IsType<TestRunRecord>(await runs.LoadAsync(check.RunId)), "Morgan");
        }
        Assert.Equal(22.5m, dut.SessionFields["ambientC"].GetDecimal());
        Assert.DoesNotContain("f_ref", dut.SessionFields.Keys);
        Assert.DoesNotContain("adapter", dut.SessionFields.Keys);
        var evidence = Assert.IsType<StationHealthUse>(dut.StationHealth);
        Assert.True(evidence.Training);
        Assert.False(evidence.VariancePending);
        Assert.Equal(profile, evidence.ProfileId);
        Assert.Equal(check.PlanId, evidence.ProgramId);
        Assert.Equal(check.RunId, evidence.RunId);
        Assert.Equal(qualified.MeasuredAt, evidence.MeasuredAt);
        Assert.Equal(qualified.MeasuredAt.AddHours(1), evidence.ExpiresAt);
        Assert.Null(health.TryRead(profile));

        // Check the earlier feedback after verifying the corrected run and its saved evidence.
        Assert.True(missingOperator,
            $"Expected a technician error for a blank operator. Serial error was '{serialError}'.");
        Assert.Empty(serialError);

        async Task SelectAsync(string id)
        {
            run.ProgramSelection.SelectedProgram = Assert.Single(run.ProgramSelection.Programs, program => program.Id == id);
            await E2EHarness.WaitUntilAsync(() => run.IsSelectedProgramReady && run.Session.ProgramId == id);
        }

        async Task ConfirmAsync(string serial, string technician = "Morgan")
        {
            panel.DutSerialInput = serial;
            panel.OperatorInput = technician;
            if (run.Session.ProgramId == healthId || requireDutAssetIds)
            {
                panel.CustomSessionFields.Single(field => field.Id == "stationId").Value = "Station-7";
                panel.CustomSessionFields.Single(field => field.Id == "fixtureId").Value = "Fixture-3";
            }
            await panel.ConfirmSessionCommand.ExecuteAsync();
        }

        async Task AssertBlockedAsync(string reason)
        {
            run.RefreshStationHealthGate();
            Assert.False(run.CanStartRun);
            Assert.Contains(reason, run.CanStartRunTip);
            await run.Run.RunCommand.ExecuteAsync();
            Assert.Contains(reason, run.Status);
            Assert.Null(run.LastRunId);
            Assert.Empty(await runs.ListAsync());
        }

        async Task<TestRunRecord> ExecuteAsync(string id)
        {
            Assert.True(run.CanStartRun, run.CanStartRunTip);
            var execution = run.Run.RunCommand.ExecuteAsync();
            await E2EHarness.WaitUntilAsync(() => execution.IsCompleted);
            await execution;
            Assert.False(string.IsNullOrEmpty(run.LastRunId), run.Status);
            var record = Assert.IsType<TestRunRecord>(await runs.LoadAsync(run.LastRunId));
            Assert.Equal(id, record.PlanId);
            Assert.Equal(RunResult.Passed, record.Result);
            return record;
        }
    }

    private static void AssertAssets(TestRunRecord record, string technician)
    {
        Assert.Equal(technician, record.OperatorName);
        Assert.Equal("Station-7", record.SessionFields["stationId"].GetString());
        Assert.Equal("Fixture-3", record.SessionFields["fixtureId"].GetString());
    }

    private sealed class MockProgram : IDisposable
    {
        private readonly string _plan;
        private readonly string _sidecar;
        public string Id { get; }

        public MockProgram(string kind, string profile, bool requireAssetIds = true, ProgramSessionField[]? fields = null)
        {
            Id = kind + "-" + Guid.NewGuid().ToString("N");
            var directory = Directory.CreateDirectory(Path.Combine(AppContext.BaseDirectory, "Programs"));
            _plan = Path.Combine(directory.FullName, Id + ".TapPlan");
            _sidecar = Path.ChangeExtension(_plan, ".program.json");
            var health = kind == ProgramKinds.StationHealth;
            try
            {
                var plan = health ? StationHealthDemoProgramFactory.Create() : SweepDemoProgramFactory.Create();
                plan.Save(_plan);
                File.WriteAllText(_sidecar, JsonSerializer.Serialize(new ProgramSidecar
                {
                    ProgramKind = kind,
                    StationHealthProfileId = profile,
                    RequireStationHealth = !health,
                    StationHealthGate = health ? null : StationHealthGates.Block,
                    StationHealthMaxAgeHours = health ? null : 1,
                    SessionFields = fields ??
                    [
                        new("stationId", "Station ID", ProgramSessionField.Text, requireAssetIds),
                        new("fixtureId", "Fixture ID", ProgramSessionField.Text, requireAssetIds),
                        new("f_ref", "Reference frequency", ProgramSessionField.Integer) { Minimum = 50, Maximum = 500, Unit = "Hz" },
                        new("adapter", "Adapter fitted", ProgramSessionField.Boolean),
                        new("ambientC", "Ambient temperature", ProgramSessionField.Number) { Minimum = 15, Maximum = 30, Unit = "°C" },
                    ],
                }, ProgramCatalogJsonContext.Default.ProgramSidecar));
            }
            catch
            {
                Dispose();
                throw;
            }
        }

        public void Dispose()
        {
            File.Delete(_plan);
            File.Delete(_sidecar);
        }
    }
}
