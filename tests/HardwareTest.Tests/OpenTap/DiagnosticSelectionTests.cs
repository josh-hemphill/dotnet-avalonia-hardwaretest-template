using HardwareTest.Core.Runs;
using HardwareTest.Core.Settings;
using HardwareTest.OpenTap.Host;
using HardwareTest.OpenTap.Host.Worker;
using HardwareTest.OpenTap.Plugins.Basic;
using HardwareTest.Tests.Fixtures;
using OpenTap;
using Xunit;

namespace HardwareTest.Tests.OpenTap;

[Collection("OpenTapSerial")]
public sealed class DiagnosticSelectionTests
{
    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task Aborted_selected_run_restores_the_engineer_mask_before_a_full_rerun(bool isolated, bool list)
    {
        using var temp = new TempDataDirectory();
        var settings = new AppSettings { DataDirectory = temp.Path, UseMockVisa = true, IsEngineerDebugMode = true, CrashEnabled = false };
        using var worker = isolated ? new OpenTapWorkerClient(settings) : null;
        IOpenTapSession session = isolated ? worker! : new OpenTapSession(settings);
        OpenTapPluginSearch.SearchSerialized();
        var plan = new TestPlan();
        plan.ChildTestSteps.Add(new OperatorPromptStep { Name = "Inspect", Message = "Inspect sample" });
        plan.ChildTestSteps.Add(new TestGroupStep { Name = "Temporarily disabled" });
        plan.ChildTestSteps.Add(new TestGroupStep { Name = "Untouched" });
        plan.ChildTestSteps.Add(new TestGroupStep { Name = "Excluded" });
        var path = Path.Combine(temp.Path, "abort.TapPlan");
        plan.Save(path);
        await session.LoadPlanAsync(path);
        var host = Assert.IsAssignableFrom<IOpenTapAdmissionSession>(session);
        var full = await host.PrepareRunAsync(null, true, default);
        var sibling = session.StepTree[1];
        Assert.True(session.TrySetStepEnabled(sibling.Path, false));
        Task<OpenTapRunAdmission> Prepare()
        {
            return list
            ? host.PrepareDiagnosticAsync(["Inspect", "Untouched"], default)
            : host.PrepareRunAsync("Inspect", true, default);
        }

        var selected = await Prepare();
        Assert.Equal(RunExecutionScopes.DiagnosticSelection, selected.Evidence.ExecutionScope);
        Assert.Equal("-" + sibling.Id, selected.Evidence.ChangedStepIds);

        async Task<OpenTapRunSummary> AtPrompt(OpenTapRunAdmission request, bool abort)
        {
            var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var progress = new Progress<OpenTapProgress>(message =>
            {
                if (message.AwaitingOperator) _ = entered.TrySetResult();
            });
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(45));
            var run = host.RunVerifiedAsync(request, progress, timeout.Token, abort ? "stopped" : "complete");
            _ = await Task.WhenAny(entered.Task, run).WaitAsync(timeout.Token);
            if (!run.IsCompleted)
            {
                if (abort) session.Abort();
                else session.Resume();
            }
            var result = await run.WaitAsync(timeout.Token);
            Assert.True(entered.Task.IsCompletedSuccessfully);
            Assert.Equal(request.Evidence, result.Selection);
            return result;
        }

        var stopped = await AtPrompt(selected, abort: true);
        Assert.Equal(RunResult.Cancelled, stopped.Result);
        Assert.Equal(selected, await Prepare());
        Assert.False(session.StepTree[1].Enabled);
        Assert.True(session.StepTree[2].Enabled);
        Assert.True(session.StepTree[3].Enabled);
        Assert.True(session.TrySetStepEnabled(sibling.Path, true));
        Assert.Equal(full, await host.PrepareRunAsync(null, true, default));
        var rerun = await AtPrompt(full, abort: false);
        Assert.Equal(RunResult.Passed, rerun.Result);
        Assert.All(session.StepTree, node => Assert.Contains(rerun.Steps, step => step.StepId == node.Id));
    }

    [Theory]
    [InlineData(false, true)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    [InlineData(true, false)]
    public async Task Changed_plan_or_sidecar_blocks_preflight_and_verified_run(bool isolated, bool sidecar)
    {
        using var temp = new TempDataDirectory();
        var plan = new TestPlan();
        plan.ChildTestSteps.Add(new TestGroupStep { Name = "First" });
        plan.ChildTestSteps.Add(new TestGroupStep { Name = "Second" });
        var path = Path.Combine(temp.Path, "checks.TapPlan");
        var declaration = Path.ChangeExtension(path, ".program.json");
        plan.Save(path);
        await File.WriteAllTextAsync(declaration, "{}", new System.Text.UTF8Encoding(true));
        var settings = new AppSettings { DataDirectory = temp.Path, UseMockVisa = true, IsEngineerDebugMode = true, CrashEnabled = false };
        using var worker = isolated ? new OpenTapWorkerClient(settings) : null;
        IOpenTapSession session = isolated ? worker! : new OpenTapSession(settings);
        await session.LoadPlanAsync(path);
        var verified = Assert.IsAssignableFrom<IOpenTapAdmissionSession>(session);
        Assert.True(session.TrySetStepEnabled(session.StepTree.First().Path, false));
        var expected = await verified.PrepareRunAsync(null, true, default);
        Assert.Equal(RunExecutionScopes.DiagnosticSelection, expected.Evidence.ExecutionScope);
        await File.AppendAllTextAsync(sidecar ? declaration : path, " ");
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => verified.PrepareRunAsync(null, true, default));
        Assert.Contains("plan or sidecar changed", error.Message);
        var run = await Assert.ThrowsAsync<InvalidOperationException>(() => verified.RunVerifiedAsync(expected,
            new Progress<OpenTapProgress>(), default, "stale"));
        Assert.Contains("plan or sidecar changed", run.Message);
        Assert.False(session.IsExecuting);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Effective_mask_is_bound_to_one_load_and_preserved_in_evidence(bool isolated)
    {
        using var directory = new TempDataDirectory();
        var settings = new AppSettings { DataDirectory = directory.Path, UseMockVisa = true, IsEngineerDebugMode = true, CrashEnabled = false };
        using var worker = isolated ? new OpenTapWorkerClient(settings) : null;
        var local = isolated ? null : new OpenTapSession(settings);
        IOpenTapSession session = isolated ? worker! : local!;
        Task Load()
        {
            return isolated ? worker!.LoadPlanShapeAsync(PlanShapeFixtures.FlatLeavesName)
            : local!.LoadPlanShapeAsync(PlanShapeFixtures.FlatLeavesName);
        }

        var verified = Assert.IsAssignableFrom<IOpenTapAdmissionSession>(session);
        await Load();
        var full = await verified.PrepareRunAsync(null, true, default);
        Assert.Equal(RunExecutionScopes.FullSuite, full.Evidence.ExecutionScope);
        var leaf = session.StepTree.First();
        Assert.True(session.TrySetStepEnabled(leaf.Path, false));
        var expected = await verified.PrepareRunAsync(null, true, default);
        Assert.Equal(RunExecutionScopes.DiagnosticSelection, expected.Evidence.ExecutionScope);
        Assert.NotEqual(full.Evidence.EffectiveMaskSha256, expected.Evidence.EffectiveMaskSha256);
        Assert.Equal("-" + leaf.Id, expected.Evidence.ChangedStepIds);
        var progress = new Progress<OpenTapProgress>();
        _ = await Assert.ThrowsAsync<InvalidOperationException>(() => verified.RunVerifiedAsync(full, progress, default, "stale"));
        _ = await Assert.ThrowsAsync<InvalidOperationException>(() => verified.RunVerifiedAsync(
            expected with { Evidence = expected.Evidence with { ExecutionScope = RunExecutionScopes.FullSuite } },
            progress, default, "forged"));
        var run = await session.RunAsync();
        Assert.Equal(RunResult.Passed, run.Result);
        Assert.Equal(expected.Evidence, run.Selection);
        Assert.DoesNotContain(run.Steps, step => step.StepId == leaf.Id);
        OpenTapRunRecordingStore.WriteBeside(directory.Path, "masked", [], run);
        var replay = OpenTapRunRecordingStore.LoadBeside(directory.Path, "masked").Summary.ToSummary();
        Assert.Equal(expected.Evidence, replay.Selection);

        Assert.True(session.TrySetStepEnabled(leaf.Path, true));
        var restored = await session.RunAsync();
        Assert.Equal(full.Evidence, restored.Selection);
        Assert.Contains(restored.Steps, step => step.StepId == leaf.Id);
        await Load();
        _ = await Assert.ThrowsAsync<InvalidOperationException>(() => verified.RunVerifiedAsync(full, progress, default, "obsolete"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Operator_cannot_run_a_modified_mask_even_through_the_ordinary_run_entry_point(bool isolated)
    {
        using var directory = new TempDataDirectory();
        var settings = new AppSettings { DataDirectory = directory.Path, UseMockVisa = true, IsEngineerDebugMode = false };
        using var worker = isolated ? new OpenTapWorkerClient(settings) : null;
        IOpenTapSession session = isolated ? worker! : new OpenTapSession(settings);
        if (isolated) await worker!.LoadPlanShapeAsync(PlanShapeFixtures.FlatLeavesName);
        else await ((OpenTapSession)session).LoadPlanShapeAsync(PlanShapeFixtures.FlatLeavesName);
        var measurement = session.StepTree.First();
        Assert.True(session.TrySetStepEnabled(measurement.Path, false));
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => session.RunAsync());
        Assert.Contains("Engineer", error.Message);
        Assert.False(session.IsExecuting);
    }
}
