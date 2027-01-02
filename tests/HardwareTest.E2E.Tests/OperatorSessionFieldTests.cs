using System.Text.Json;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Avalonia.VisualTree;
using HardwareTest.Core.Runs;
using HardwareTest.OpenTap.Host;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace HardwareTest.E2E.Tests;

[Collection("E2E")]
public sealed class OperatorSessionFieldTests
{
    [AvaloniaFact]
    public async Task Custom_fields_validate_in_the_form_and_freeze_separately_from_dut_history()
    {
        using var fixture = new OperatorReviewPlanFixture();
        var settings = JsonSerializer.Deserialize(File.ReadAllText(fixture.SidecarPath), ProgramCatalogJsonContext.Default.ProgramSidecar)!;
        settings.SessionFields =
        [
            new("stationId", "Station ID", "string") { Choices = ["Bench A", "Bench B"] },
            new("fixtureId", "Fixture ID", "string") { Pattern = "FX-[0-9]{3}" },
            new("dutLot", "DUT lot", "string"),
            new("f_ref", "Reference frequency", "integer", true) { Minimum = 50, Maximum = 500, Unit = "Hz", Hint = "Read the DUT label." },
        ];
        File.WriteAllText(fixture.SidecarPath, JsonSerializer.Serialize(settings, ProgramCatalogJsonContext.Default.ProgramSidecar));
        using var shown = E2EHarness.ShowMainWindow();
        shown.Main.NavigateToPageId("RunTest");
        var run = shown.Main.RunTest;
        await fixture.SelectAsync(run);
        var panel = run.SessionPanel;
        panel.DutSerialInput = "DUT-42";
        panel.DutPartInput = "Board";
        panel.DutRevisionInput = "A";
        panel.OperatorInput = "Morgan";
        Dispatcher.UIThread.RunJobs();
        T Input<T>(string id) where T : Control
        {
            return Assert.Single(shown.Window.GetVisualDescendants()
                .OfType<T>(), item => item.IsEffectivelyVisible && Equals(item.Tag, id));
        }

        var station = Input<ComboBox>("stationId");
        station.SelectedIndex = 1;
        var fixtureInput = Input<TextBox>("fixtureId");
        fixtureInput.Text = "FX-007X";
        Input<TextBox>("dutLot").Text = "0042";
        var frequency = Input<TextBox>("f_ref");
        frequency.Text = "100.5";
        var reference = panel.CustomSessionFields.Single(item => item.Id == "f_ref");
        Assert.True(reference.IsNumber);
        Assert.Contains("50 to 500 Hz", reference.ValidationHint);
        Assert.Contains("Read the DUT label.", reference.ValidationHint);
        await panel.ConfirmSessionCommand.ExecuteAsync();
        Assert.Contains("format", panel.CustomSessionFields.Single(item => item.Id == "fixtureId").ValidationError);
        fixtureInput.Text = "FX-007";
        await panel.ConfirmSessionCommand.ExecuteAsync();
        Assert.Contains("whole number", reference.ValidationError);
        Assert.True(panel.SessionBlocked);
        Assert.False(run.CanStartRun);
        Assert.Null(run.LastRunId);

        frequency.Text = "500";
        await panel.ConfirmSessionCommand.ExecuteAsync();
        Assert.True(run.CanStartRun, run.CanStartRunTip);
        reference.Value = "51";
        var execution = run.Run.RunCommand.ExecuteAsync();
        await E2EHarness.WaitUntilAsync(() =>
        {
            if (run.Interaction.IsAwaitingOperator)
            {
                foreach (var field in run.Interaction.InteractionFields) field.Value = field.IsNumber ? "1" : "FX-007";
                run.ContinueOperatorAttention();
            }
            return execution.IsCompleted;
        }, TimeSpan.FromMinutes(1));
        await execution;
        var store = E2EHarness.RequireApp().Services.GetRequiredService<IRunStore>();
        Assert.NotNull(run.LastRunId);
        var saved = Assert.IsType<TestRunRecord>(await store.LoadAsync(run.LastRunId));
        Assert.Equal("DUT-42", saved.DutSerial);
        Assert.Equal("Board", saved.DutPartNumber);
        Assert.Equal("A", saved.DutRevision);
        Assert.Equal("Morgan", saved.OperatorName);
        Assert.Equal("Bench B", saved.SessionFields["stationId"].GetString());
        Assert.Equal("FX-007", saved.SessionFields["fixtureId"].GetString());
        Assert.Equal("0042", saved.SessionFields["dutLot"].GetString());
        Assert.Equal(500, saved.SessionFields["f_ref"].GetInt32());
        var summary = Assert.Single(await store.ListAsync(), item => item.RunId == saved.RunId);
        Assert.Equal("DUT-42", summary.DutSerial);
        await panel.ChangeSessionCommand.ExecuteAsync();
        Assert.Empty(run.Session.SessionFields);
        Assert.All(panel.CustomSessionFields, field => Assert.Empty(field.ToResponseValue()));
    }
}
