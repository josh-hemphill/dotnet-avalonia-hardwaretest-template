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
            Assert.Equal(50m, check.SessionFields["f_ref"].GetDecimal());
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

        public MockProgram(string kind, string profile, bool requireAssetIds = true)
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
                    SessionFields =
                    [
                        new("stationId", "Station ID", ProgramSessionField.Text, requireAssetIds),
                        new("fixtureId", "Fixture ID", ProgramSessionField.Text, requireAssetIds),
                        new("f_ref", "Reference frequency", ProgramSessionField.Number),
                        new("adapter", "Adapter fitted", ProgramSessionField.Boolean),
                        new("ambientC", "Ambient temperature", ProgramSessionField.Number),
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
