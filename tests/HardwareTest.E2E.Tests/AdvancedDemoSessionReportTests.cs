using System.Text.Json;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Avalonia.VisualTree;
using HardwareTest.Core.Runs;
using HardwareTest.Features.RunTest;
using Microsoft.Extensions.DependencyInjection;
using MiPdf;
using MiPdf.Text;
using Xunit;

namespace HardwareTest.E2E.Tests;

[Collection("E2E")]
public sealed class AdvancedDemoSessionReportTests
{
    [AvaloniaFact]
    public async Task Operator_job_order_reaches_the_advanced_worker_saved_run_and_custom_pdf()
    {
        var demo = Environment.GetEnvironmentVariable("HT_ADVANCED_DEMO_REVIEW_DIRECTORY");
        Assert.SkipWhen(string.IsNullOrWhiteSpace(demo), "Stage the Advanced Procedure and set HT_ADVANCED_DEMO_REVIEW_DIRECTORY.");
        var plan = Path.Combine(demo!, "operator", "Programs", "advanced-procedure.TapPlan");
        Assert.True(File.Exists(plan), $"The Advanced Procedure is not staged at {plan}.");

        using var shown = E2EHarness.ShowMainWindow();
        var app = E2EHarness.RequireApp();
        var main = shown.Main;
        main.NavigateToPageId("RunTest");
        var run = main.RunTest;
        run.ProgramSelection.RequestPlanFilePath = _ => Task.FromResult<string?>(plan);
        await run.ProgramSelection.OpenPlanFileCommand.ExecuteAsync();
        Assert.Equal(plan, run.ProgramSelection.SelectedProgram?.Path);
        await E2EHarness.WaitUntilAsync(() => run.IsSelectedProgramReady && run.SessionPanel.NeedsDutConfirm,
            TimeSpan.FromSeconds(30), run.ProgramAvailabilityMessage);
        Dispatcher.UIThread.RunJobs();

        TextBox Input(Func<TextBox, bool> matches)
        {
            return Assert.Single(shown.Window.GetVisualDescendants()
            .OfType<TextBox>(), box => box.IsEffectivelyVisible && matches(box));
        }

        Input(box => box.Name == "DutSerialBox").Text = "ADV-SESSION-01";
        Input(box => box.Name == "TechnicianBox").Text = "Demo operator";
        var jobOrder = Input(box => Equals(box.Tag, "jobOrderNumber"));
        await run.SessionPanel.ConfirmSessionCommand.ExecuteAsync();
        Assert.True(run.SessionPanel.SessionBlocked);
        Assert.Equal("Job order number is required.", Assert.Single(run.SessionPanel.CustomSessionFields).ValidationError);

        const string order = "00042";
        jobOrder.Text = order;
        await run.SessionPanel.ConfirmSessionCommand.ExecuteAsync();
        Assert.False(run.SessionPanel.SessionBlocked);
        var execute = run.Run.RunCommand.ExecuteAsync();
        await E2EHarness.WaitUntilAsync(() =>
        {
            if (run.Interaction.IsAwaitingOperator)
            {
                foreach (var field in run.Interaction.InteractionFields.Where(field => field.IsChoice))
                    field.SelectedChoice ??= field.Choices[0];
                run.ContinueOperatorAttention();
            }
            return execute.IsCompleted;
        }, TimeSpan.FromMinutes(2), "The Advanced Procedure did not complete.");
        await execute;

        var store = app.Services.GetRequiredService<IRunStore>();
        Assert.NotNull(run.LastRunId);
        var saved = await store.LoadAsync(run.LastRunId);
        Assert.NotNull(saved);
        Assert.Equal(RunResult.Passed, saved.Result);
        Assert.Equal(order, saved.SessionFields["jobOrderNumber"].GetString());
        Assert.Contains(saved.Events, entry => entry.Name == "session.job-order" && entry.Label == order);
        var runDirectory = store.GetRunDirectory(saved.RunId);
        using var json = JsonDocument.Parse(await File.ReadAllTextAsync(Path.Combine(runDirectory, "run.json")));
        Assert.Equal(order, json.RootElement.GetProperty("sessionFields").GetProperty("jobOrderNumber").GetString());

        var artifact = Assert.Single(saved.Reports, report => report.Kind == "job-order");
        Assert.Equal("program", saved.ReportTemplates["job-order"].Source);
        using var pdf = PdfDocument.Open(await File.ReadAllBytesAsync(artifact.PdfPath));
        var text = PdfTextExtractor.ExtractText(pdf);
        Assert.Contains("Job Order Report", text, StringComparison.Ordinal);
        Assert.Contains(order, text, StringComparison.Ordinal);
    }
}
