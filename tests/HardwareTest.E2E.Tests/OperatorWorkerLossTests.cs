using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Avalonia.VisualTree;
using HardwareTest.Core.Runs;
using HardwareTest.Core.Settings;
using HardwareTest.Features.Results;
using HardwareTest.OpenTap.Host.Worker;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace HardwareTest.E2E.Tests;

[Collection("E2E")]
public sealed class OperatorWorkerLossTests
{
    [AvaloniaTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Crash_after_six_captures_reopens_as_paged_diagnostics_in_Results(bool failRetirement)
    {
        var services = E2EHarness.RequireApp().Services;
        var store = services.GetRequiredService<IRunStore>();
        var path = Path.Combine(AppContext.BaseDirectory,
            "HardwareTest.OpenTap.WorkerFixture" + (OperatingSystem.IsWindows() ? ".exe" : ""));
        using var client = new OpenTapWorkerClient(services.GetRequiredService<AppSettings>(), executablePath: path, runStore: store);
        client.SetExecutableArguments("--worker-loss", "crash");
        await client.LoadSampleProgramAsync();
        using var shown = E2EHarness.ShowMainWindowWithSession(client);
        var main = shown.Main;
        main.NavigateToPageId("RunTest");
        var vm = main.RunTest;
        await vm.ProgramSelection.RefreshProgramsCommand.ExecuteAsync();
        Assert.True(vm.IsSelectedProgramReady, vm.Status);
        vm.SessionPanel.DutSerialInput = "LOSS-DUT";
        vm.SessionPanel.OperatorInput = "Fixture";
        await vm.SessionPanel.ConfirmSessionCommand.ExecuteAsync();
        if (failRetirement)
        {
            typeof(OpenTapWorkerClient).GetField("_killTask", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
                .SetValue(client, Task.FromException(new IOException("fixture retirement failure")));
        }

        await vm.Run.RunCommand.ExecuteAsync().WaitAsync(TimeSpan.FromSeconds(60));
        Assert.False(string.IsNullOrWhiteSpace(vm.LastRunId), vm.Status);
        var saved = await store.LoadAsync(vm.LastRunId!);
        Assert.True(saved is { IsInProgress: false, Result: RunResult.Cancelled }, vm.Status);
        Assert.Equal(1380, saved.WorkerLoss!.RetainedSamples);
        Assert.Contains("terminated", saved.ErrorMessage);
        if (failRetirement) Assert.Contains("fixture retirement failure", saved.ErrorMessage);
        Assert.Empty(saved.Steps);
        Assert.Empty(saved.Samples);
        Assert.Empty(saved.Reports);
        Assert.Equal(RunExecutionScopes.FullSuite, saved.Selection!.ExecutionScope);

        main.NavigateToPageId("Results");
        var results = main.Results;
        await results.OpenRunByIdAsync(saved.RunId);
        Dispatcher.UIThread.RunJobs();
        var view = Assert.Single(shown.Window.GetVisualDescendants().OfType<ResultsView>(), v => v.IsEffectivelyVisible);
        Assert.Contains(view.GetVisualDescendants().OfType<TextBlock>(), block => block.IsEffectivelyVisible
            && block.Text?.Contains("Missing terminal summary", StringComparison.Ordinal) == true);
        var text = Assert.Single(view.GetVisualDescendants().OfType<SelectableTextBlock>(), block => block.IsEffectivelyVisible
            && block.Text?.Contains("trace-5[129]", StringComparison.Ordinal) == true);
        Assert.Contains("1129 Hz", text.Text);
        Assert.Empty(results.EvaluatedRows);
        Assert.False(results.ShowReferencePromotion);
        Assert.False(results.HasReports);
        await results.EarlierProgressCommand.ExecuteAsync();
        Assert.DoesNotContain("trace-5[129]", results.RecoveryText);
        Assert.Contains("Voltage", results.RecoveryText);
        await results.LaterProgressCommand.ExecuteAsync();
        Assert.Contains("trace-5[129]", results.RecoveryText);
    }
}
