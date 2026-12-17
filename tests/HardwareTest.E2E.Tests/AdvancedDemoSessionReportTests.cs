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
    public async Task Advanced_worker_presents_operator_handoffs_and_saves_session_and_spectrum_reports()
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
        var diagramShown = false;
        var liveReadoutUpdated = false;
        string? firstReadout = null;
        var execute = run.Run.RunCommand.ExecuteAsync();
        await E2EHarness.WaitUntilAsync(() =>
        {
            if (run.Interaction.IsAwaitingOperator)
            {
                if (run.CurrentStepName == "Install self-test loopback")
                {
                    diagramShown = run.Interaction.Diagram is not null && run.Interaction.ContinueOnly
                        && run.Interaction.SeverityLabel == "Safety instruction";
                }
                if (run.CurrentStepName == "Connect the DUT" && !liveReadoutUpdated)
                {
                    var readout = run.Interaction.ReadoutText;
                    if (readout is null || readout.Contains("unavailable", StringComparison.OrdinalIgnoreCase)) return false;
                    firstReadout ??= readout;
                    if (firstReadout == readout) return false;
                    liveReadoutUpdated = true;
                }
                foreach (var field in run.Interaction.InteractionFields.Where(field => field.IsChoice))
                    field.SelectedChoice ??= field.Choices[0];
                if (run.Interaction.RequiresDeliberateConfirmation)
                {
                    var host = shown.Window.GetVisualDescendants().OfType<InteractionHostView>().Single(view => view.IsEffectivelyVisible);
                    OperatorWorkflowUiTests.Click(host.FindControl<Button>("ContinueButton")!);
                }
                else
                {
                    run.ContinueOperatorAttention();
                }
            }
            return execute.IsCompleted;
        }, TimeSpan.FromMinutes(2), "The Advanced Procedure did not complete.");
        await execute;
        Assert.True(diagramShown);
        Assert.True(liveReadoutUpdated);
        Assert.False(run.Interaction.IsAwaitingOperator);

        var store = app.Services.GetRequiredService<IRunStore>();
        Assert.NotNull(run.LastRunId);
        var saved = await store.LoadAsync(run.LastRunId);
        Assert.NotNull(saved);
        Assert.Equal(RunResult.Passed, saved.Result);
        Assert.Equal(order, saved.SessionFields["jobOrderNumber"].GetString());
        Assert.Contains(saved.Events, entry => entry.Name == "session.job-order" && entry.Label == order);
        var envelope = Assert.Single(saved.SpectrumEnvelopeResults);
        Assert.Equal("Pass", envelope.Verdict);
        Assert.Equal(3, envelope.Bands.Count);
        var revision = Assert.Single(saved.SpectrumEnvelopes);
        Assert.Equal("fixture-dbv", revision.Envelope.Id);
        Assert.Equal(64, revision.ContentSha256.Length);
        var runDirectory = store.GetRunDirectory(saved.RunId);
        var stationData = Path.GetDirectoryName(Path.GetDirectoryName(runDirectory))!;
        _ = Assert.Single(Directory.GetFiles(Path.Combine(stationData, "spectrum-envelopes"), "*.json", SearchOption.AllDirectories));
        var spectrum = saved.Samples.Where(sample => sample.IsCapture && sample.CaptureId == envelope.CaptureId
            && sample.StepRunId == envelope.StepRunId).ToArray();
        Assert.Equal(1_001, spectrum.Length);
        Assert.All(spectrum, point => Assert.True(point.LimitLow < point.LimitHigh));
        using var json = JsonDocument.Parse(await File.ReadAllTextAsync(Path.Combine(runDirectory, "run.json")));
        Assert.Equal(order, json.RootElement.GetProperty("sessionFields").GetProperty("jobOrderNumber").GetString());
        Assert.Equal("Pass", json.RootElement.GetProperty("spectrumEnvelopeResults")[0].GetProperty("verdict").GetString());
        var status = Assert.Single(saved.Reports, report => report.Kind == "status");
        using var statusPdf = PdfDocument.Open(await File.ReadAllBytesAsync(status.PdfPath));
        Assert.Contains("Spectrum acceptance", PdfTextExtractor.ExtractText(statusPdf), StringComparison.Ordinal);

        main.NavigateToPageId("Results");
        await main.Results.OpenRunByIdAsync(saved.RunId);
        var spectrumTile = Assert.Single(main.Results.WaveformTiles, tile => tile.MetricKey == envelope.MetricKey && tile.Unit == envelope.Unit);
        main.Results.SelectedWaveform = spectrumTile;
        // PeakBins use one measured point and a gap to avoid implying interpolation.
        Assert.Equal(spectrum.Length * 2, spectrumTile.YsLength);
        var plottedLimits = Assert.IsType<Widgets.MeasurementPlot.PlotPointLimits>(spectrumTile.PointLimits);
        Assert.Equal(spectrumTile.YsLength, plottedLimits.Lower.Length);
        Assert.Equal(spectrumTile.YsLength, plottedLimits.Upper.Length);
        for (var i = 0; i < spectrum.Length; i++)
        {
            var point = i * 2;
            Assert.Equal(spectrum[i].CaptureCoordinate, spectrumTile.Xs[point]);
            Assert.Equal(spectrum[i].Value, spectrumTile.Ys[point]);
            Assert.True(double.IsNaN(spectrumTile.Ys[point + 1]));
            Assert.Equal(spectrum[i].LimitLow, plottedLimits.Lower[point]);
            Assert.Equal(spectrum[i].LimitHigh, plottedLimits.Upper[point]);
        }
        Assert.True(main.Results.WaveformOverlay.HasLimits);

        var artifact = Assert.Single(saved.Reports, report => report.Kind == "job-order");
        Assert.Equal("program", saved.ReportTemplates["job-order"].Source);
        using var pdf = PdfDocument.Open(await File.ReadAllBytesAsync(artifact.PdfPath));
        var text = PdfTextExtractor.ExtractText(pdf);
        Assert.Contains("Job Order Report", text, StringComparison.Ordinal);
        Assert.Contains(order, text, StringComparison.Ordinal);
    }
}
