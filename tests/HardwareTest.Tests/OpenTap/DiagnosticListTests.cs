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
public sealed class DiagnosticListTests
{
    private static string SaveProgram(string directory)
    {
        var plan = new TestPlan();
        var root = new TestGroupStep { Name = "Tests" };
        plan.ChildTestSteps.Add(root);
        foreach (var name in new[] { "First", "Other", "Last", "Off" })
        {
            var suite = new TestGroupStep { Name = name, Enabled = name != "Off" };
            root.ChildTestSteps.Add(suite);
            suite.ChildTestSteps.Add(new PublishBandScalarStep { Name = "Measure", MetricName = name, Unit = "V", Value = 1 });
        }
        var cleanup = new TestGroupStep { Name = "Cleanup" };
        cleanup.ChildTestSteps.Add(new SafeShutdownStep
        {
            Name = "Shutdown",
            Instrument = new MockDmmInstrument { Name = "DMM", ResourceName = "MOCK::INSTR0" }
        });
        cleanup.ChildTestSteps.Add(new PublishBandScalarStep { Name = "Sibling", MetricName = "Sibling", Unit = "V", Value = 2 });
        plan.ChildTestSteps.Add(cleanup);
        var path = Path.Combine(directory, "union.TapPlan");
        plan.Save(path);
        return path;
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Whole_program_admission_cannot_omit_cleanup(bool isolated)
    {
        using var directory = new TempDataDirectory();
        var settings = new AppSettings { DataDirectory = directory.Path, UseMockVisa = true };
        using var worker = isolated ? new OpenTapWorkerClient(settings) : null;
        IOpenTapSession session = isolated ? worker! : new OpenTapSession(settings);
        OpenTapPluginSearch.SearchSerialized();
        await session.LoadPlanAsync(SaveProgram(directory.Path));
        var plan = Assert.IsAssignableFrom<IOpenTapAdmissionSession>(session);
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => plan.PrepareRunAsync(null, false, default));
        Assert.Contains("cleanup", error.Message);
        Assert.False(session.IsExecuting);

        var full = await plan.PrepareRunAsync(null, true, default);
        Assert.True(full.Evidence.IncludeCleanup);
        var result = await plan.RunVerifiedAsync(full, new CountingProgress(), default, "full");
        Assert.Equal(full.Evidence, result.Selection);
        Assert.Equal(RunExecutionScopes.FullSuite, result.ExecutionScope);
        var step = await plan.PrepareRunAsync("Tests/First", false, default);
        Assert.False(step.Evidence.IncludeCleanup);
        var single = await plan.RunVerifiedAsync(step, new CountingProgress(), default, "single");
        Assert.Equal(step.Evidence, single.Selection);
        Assert.Equal(["First"], single.Samples.Select(sample => sample.Channel));

        Assert.True(session.TrySetStepEnabled("Tests/Other", false));
        var edited = await Assert.ThrowsAsync<InvalidOperationException>(() => plan.PrepareRunAsync(null, false, default));
        Assert.Contains("cleanup", edited.Message);
        Assert.False(session.IsExecuting);
    }

    [Fact]
    public async Task Reloading_programs_applies_live_debug_mode_changes_to_the_worker()
    {
        using var directory = new TempDataDirectory();
        var settings = new AppSettings { DataDirectory = directory.Path, UseMockVisa = true, IsEngineerDebugMode = false };
        using var worker = new OpenTapWorkerClient(settings);
        OpenTapPluginSearch.SearchSerialized();
        var program = SaveProgram(directory.Path);
        await worker.LoadPlanAsync(program);
        var startup = WorkerStartupConfiguration.Prepare(settings);
        settings.IsEngineerDebugMode = true;
        Assert.NotEqual(startup.Identity, WorkerStartupConfiguration.Prepare(settings).Identity);
        await worker.LoadPlanAsync(program);
        var first = await worker.RunSelectionAsync(["Tests/First"]);
        Assert.Equal(["First"], first.Samples.Select(sample => sample.Channel));
        Assert.True(worker.TrySetStepEnabled("Tests/Other", false));
        Assert.Equal(RunExecutionScopes.DiagnosticSelection, (await worker.RunAsync()).ExecutionScope);
        var pending = await worker.PrepareRunAsync(null, true, default);
        settings.IsEngineerDebugMode = false;
        var progress = new CountingProgress();
        _ = await Assert.ThrowsAsync<InvalidOperationException>(() => worker.PrepareRunAsync(null, true, default));
        _ = await Assert.ThrowsAsync<InvalidOperationException>(() => worker.RunVerifiedAsync(pending, progress, default, "prior"));
        _ = await Assert.ThrowsAsync<InvalidOperationException>(() => worker.RunSelectionAsync(["Tests/First"], progress));
        Assert.Equal(0, progress.Count);
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => worker.RunAsync());
        Assert.Contains("Engineer", error.Message);
        await worker.LoadPlanAsync(program);
        Assert.Equal(RunExecutionScopes.FullSuite, (await worker.RunAsync()).ExecutionScope);
        Assert.True(worker.TrySetStepEnabled("Tests/Other", false));
        _ = await Assert.ThrowsAsync<InvalidOperationException>(() => worker.RunAsync());
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task Edited_step_runs_recheck_mode_after_start_notification(bool isolated, bool selected)
    {
        using var directory = new TempDataDirectory();
        var settings = new AppSettings { DataDirectory = directory.Path, UseMockVisa = true, IsEngineerDebugMode = true };
        using var worker = isolated ? new OpenTapWorkerClient(settings) : null;
        IOpenTapSession session = isolated ? worker! : new OpenTapSession(settings);
        OpenTapPluginSearch.SearchSerialized();
        await session.LoadPlanAsync(SaveProgram(directory.Path));
        Assert.True(session.TrySetStepEnabled("Tests/Other", false));
        var plan = Assert.IsAssignableFrom<IOpenTapAdmissionSession>(session);
        var admission = await plan.PrepareRunAsync(selected ? "Tests/First" : null, true, default);
        Assert.Equal(RunExecutionScopes.DiagnosticSelection, admission.Evidence.ExecutionScope);
        session.PropertyChanged += (_, args) =>
        {
            if (args.PropertyName == nameof(session.IsExecuting) && session.IsExecuting)
                settings.IsEngineerDebugMode = false;
        };
        var progress = new CountingProgress();
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => plan.RunVerifiedAsync(admission, progress, default, "changed"));
        Assert.Contains("Engineer", error.Message);
        Assert.False(settings.IsEngineerDebugMode);
        Assert.Equal(0, progress.Count);
        Assert.False(session.IsExecuting);
        var refusal = await Assert.ThrowsAsync<InvalidOperationException>(() => session.RunAsync(progress));
        Assert.Contains("Engineer", refusal.Message);
        Assert.Equal(0, progress.Count);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Missing_step_path_cannot_start_a_full_run(bool isolated)
    {
        using var directory = new TempDataDirectory();
        var settings = new AppSettings { DataDirectory = directory.Path, UseMockVisa = true };
        using var worker = isolated ? new OpenTapWorkerClient(settings) : null;
        IOpenTapSession session = isolated ? worker! : new OpenTapSession(settings);
        OpenTapPluginSearch.SearchSerialized();
        await session.LoadPlanAsync(SaveProgram(directory.Path));
        var progress = new CountingProgress();
        var started = false;
        session.PropertyChanged += (_, args) => started |= args.PropertyName == nameof(session.IsExecuting) && session.IsExecuting;
        _ = await Assert.ThrowsAsync<ArgumentNullException>(() => session.RunSelectionAsync(stepPath: null!, progress));
        Assert.False(started);
        Assert.Equal(0, progress.Count);
        Assert.Equal(RunExecutionScopes.FullSuite, (await session.RunAsync()).ExecutionScope);
    }

    [Fact]
    public async Task Single_selection_uses_its_admitted_step_even_if_the_display_rows_are_replaced()
    {
        using var directory = new TempDataDirectory();
        var session = new OpenTapSession(new AppSettings { DataDirectory = directory.Path, UseMockVisa = true });
        OpenTapPluginSearch.SearchSerialized();
        await session.LoadPlanAsync(SaveProgram(directory.Path));
        var admitted = await session.PrepareRunAsync("Tests/First", false, default);
        var rows = session.StepTree[0].Children;
        var original = rows[0];
        Assert.Equal(admitted.Evidence.StepId, original.Id);
        rows[0] = new OpenTapStepNode { Name = original.Name, Path = original.Path, Id = rows[1].Id };
        var result = await session.RunVerifiedAsync(admitted, new CountingProgress(), default, "row");
        Assert.Equal(["First"], result.Samples.Select(sample => sample.Channel));
        Assert.Equal(admitted.Evidence, result.Selection);
    }

    [Theory]
    [InlineData("single")]
    [InlineData("list")]
    [InlineData("whole")]
    public async Task Recorded_producer_paths_come_from_the_run_plan_when_display_rows_change(string kind)
    {
        using var directory = new TempDataDirectory();
        var session = new OpenTapSession(new AppSettings { DataDirectory = directory.Path, UseMockVisa = true, IsEngineerDebugMode = true });
        OpenTapPluginSearch.SearchSerialized();
        await session.LoadPlanAsync(SaveProgram(directory.Path));
        var admitted = kind switch
        {
            "single" => await session.PrepareRunAsync("Tests/First", false, default),
            "list" => await session.PrepareDiagnosticAsync(["Tests/First", "Tests/Last"], default),
            _ => await session.PrepareRunAsync(null, true, default),
        };
        var rows = session.StepTree[0].Children;
        var original = rows[0];
        var producer = Assert.Single(original.Children);
        rows[0] = new OpenTapStepNode { Name = original.Name, Path = original.Path, Id = rows[1].Id };
        var result = await session.RunVerifiedAsync(admitted, new CountingProgress(), default, "row");
        Assert.Equal(admitted.Evidence, result.Selection);
        OpenTapRunRecordingStore.WriteBeside(directory.Path, "row", [], result);
        var saved = OpenTapRunRecordingStore.LoadBeside(directory.Path, "row").Summary.ToSummary();
        foreach (var summary in new[] { result, saved })
        {
            var sample = Assert.Single(summary.Samples, item => item.Channel == "First");
            Assert.Equal(Guid.Parse(producer.Id), sample.ProducerStepId);
            Assert.Equal("Tests/First/Measure", sample.StepPath);
            Assert.Equal(sample.StepPath, Assert.Single(summary.Steps, item => item.StepId == producer.Id).StepPath);
        }
    }

    private sealed class CountingProgress : IProgress<OpenTapProgress>
    {
        public int Count => _count;
        private int _count;
        public void Report(OpenTapProgress value) => _ = Interlocked.Increment(ref _count);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Authored_order_overlap_guards_and_evidence_survive_execution_and_replay(bool isolated)
    {
        using var directory = new TempDataDirectory();
        var settings = new AppSettings { DataDirectory = directory.Path, UseMockVisa = true, IsEngineerDebugMode = true, CrashEnabled = false };
        using var worker = isolated ? new OpenTapWorkerClient(settings) : null;
        IOpenTapSession session = isolated ? worker! : new OpenTapSession(settings);
        OpenTapPluginSearch.SearchSerialized();
        await session.LoadPlanAsync(SaveProgram(directory.Path));
        var admission = Assert.IsAssignableFrom<IOpenTapAdmissionSession>(session);
        var full = await admission.PrepareRunAsync(null, true, default);
        string[] paths = ["Tests/Last/Measure", "Tests/First/Measure", "Tests/First", "Tests/First"];
        var request = await admission.PrepareDiagnosticAsync(paths, default);
        paths[0] = "Tests/Other";
        Assert.Equal(request, await admission.PrepareDiagnosticAsync(["Tests/First", "tests/last/measure"], default));
        var evidence = request.Evidence;
        Assert.Equal(RunExecutionScopes.DiagnosticSelection, evidence.ExecutionScope);
        Assert.True(evidence.IncludeCleanup);
        Assert.Null(evidence.StepId);
        Assert.Null(evidence.StepPath);
        Assert.Empty(evidence.ChangedStepIds);
        Assert.Equal(["Tests/First", "Tests/Last/Measure"], evidence.Roots!.Paths());
        Assert.NotEqual(full.Evidence.EffectiveMaskSha256, evidence.EffectiveMaskSha256);

        var result = await admission.RunVerifiedAsync(request, new Progress<OpenTapProgress>(), default, "diagnostic");
        Assert.True(result.Result == RunResult.Passed, $"{result.Result} {result.ErrorMessage} {result.Verdict}");
        Assert.Equal(evidence, result.Selection);
        Assert.Equal(["First", "Last"], result.Samples.Select(sample => sample.Channel));
        _ = Assert.Single(result.Steps, step => step.StepPath == "Cleanup/Shutdown");
        Assert.Contains(result.Steps, step => step.StepPath == "Tests/Last");
        Assert.DoesNotContain(result.Steps, step => step.StepPath.Contains("Other") || step.StepPath.Contains("Off"));
        OpenTapRunRecordingStore.WriteBeside(directory.Path, "union", [], result);
        Assert.Equal(evidence, OpenTapRunRecordingStore.LoadBeside(directory.Path, "union").Summary.ToSummary().Selection);
        Assert.Equal(full, await admission.PrepareRunAsync(null, true, default));

        var one = await session.RunSelectionAsync(["Tests/First", "Tests/First/Measure"]);
        Assert.Equal(RunExecutionScopes.DiagnosticSelection, one.ExecutionScope);
        _ = Assert.Single(one.Selection!.Roots!.Items);
        var single = await session.RunSelectionAsync("Tests/First", includeCleanup: false);
        Assert.Equal(RunExecutionScopes.SelectedStep, single.ExecutionScope);
        Assert.Null(single.Selection!.Roots);
        Assert.DoesNotContain(single.Steps, step => step.StepPath.StartsWith("Cleanup", StringComparison.Ordinal));
        var rerun = await session.RunAsync();
        Assert.Equal(full.Evidence, rerun.Selection);
        Assert.Equal(["First", "Other", "Last", "Sibling"], rerun.Samples.Select(sample => sample.Channel));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Invalid_or_stale_list_never_starts_a_partial_or_full_run(bool isolated)
    {
        using var directory = new TempDataDirectory();
        var settings = new AppSettings { DataDirectory = directory.Path, UseMockVisa = true, IsEngineerDebugMode = true, CrashEnabled = false };
        using var worker = isolated ? new OpenTapWorkerClient(settings) : null;
        IOpenTapSession session = isolated ? worker! : new OpenTapSession(settings);
        OpenTapPluginSearch.SearchSerialized();
        var path = SaveProgram(directory.Path);
        await session.LoadPlanAsync(path);
        var admission = Assert.IsAssignableFrom<IOpenTapAdmissionSession>(session);
        foreach (var invalid in new string[][]
        {
            [], [" "], ["Tests/First", "Absent"], ["Tests", "Tests/Off/Measure"], ["Measure"], ["First"],
            [new string('x', DiagnosticRoots.MaxPathLength + 1)],
            [.. Enumerable.Repeat("Tests/First", DiagnosticRoots.MaxCount + 1)],
        })
        {
            _ = await Assert.ThrowsAsync<InvalidOperationException>(() => session.RunSelectionAsync(invalid));
        }

        var request = await admission.PrepareDiagnosticAsync(["Tests/First", "Tests/Other"], default);
        Task Run()
        {
            return admission.RunVerifiedAsync(request, new Progress<OpenTapProgress>(), default, "stale");
        }

        Assert.True(session.TrySetStepEnabled("Tests/Last", false));
        _ = await Assert.ThrowsAsync<InvalidOperationException>(Run);
        Assert.True(session.TrySetStepEnabled("Tests/Last", true));
        await session.LoadPlanAsync(path);
        _ = await Assert.ThrowsAsync<InvalidOperationException>(Run);
        settings.IsEngineerDebugMode = false;
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => session.RunSelectionAsync(["Tests/First"]));
        Assert.Contains("Engineer", error.Message);
        Assert.False(session.IsExecuting);
        Assert.All(session.StepTree, item => Assert.Equal("Pending", item.StatusText));
    }

    [Fact]
    public void Existing_program_and_single_step_requests_keep_their_original_scope_and_v1_mask()
    {
        OpenTapStepNode[] tree = [new() { Id = "first", Path = "First", Name = "First" }];
        var full = OpenTapRunAdmission.Capture(Guid.Empty, null, tree, false, null, true).Evidence;
        var single = OpenTapRunAdmission.Capture(Guid.Empty, null, tree, false, "First", true).Evidence;
        Assert.Equal(RunExecutionScopes.FullSuite, full.ExecutionScope);
        Assert.Equal("e29c107265592e34e510ec465f65adbdbbe5d551c4b0f61f1c36ba96e8c8a357", full.EffectiveMaskSha256);
        Assert.Equal(RunExecutionScopes.SelectedStep, single.ExecutionScope);
        Assert.Equal("ea61e61816b6794fb2eed41867a516d800cf14eb3d832e54c7a59d9267ff2b8b", single.EffectiveMaskSha256);
        var list = OpenTapRunAdmission.CaptureDiagnostic(Guid.Empty, null, tree, false, ["First"]).Evidence;
        Assert.Equal(RunExecutionScopes.DiagnosticSelection, list.ExecutionScope);
        Assert.NotEqual(single.EffectiveMaskSha256, list.EffectiveMaskSha256);
    }

    [Fact]
    public void Mask_retains_enabled_guards_and_ancestors_without_activating_disabled_physical_cleanup()
    {
        var plan = new TestPlan();
        var setup = new TestGroupStep { Name = "Setup" };
        var identity = new IdentityCheckStep { Name = "Check" };
        setup.ChildTestSteps.Add(identity);
        var intervention = new PhysicalInterventionStep { Name = "Intervention" };
        setup.ChildTestSteps.Add(intervention);
        var measure = new TestGroupStep { Name = "Measure" };
        var cleanup = new TestGroupStep { Name = "Cleanup", Enabled = false };
        cleanup.ChildTestSteps.Add(new SafeShutdownStep { Name = "Off" });
        plan.ChildTestSteps.Add(setup);
        plan.ChildTestSteps.Add(measure);
        plan.ChildTestSteps.Add(cleanup);
        var tree = OpenTapStepTree.Build(plan, physical: true);
        var mask = OpenTapDiagnosticSelection.Resolve(tree, ["Measure"]);
        Assert.True(mask.EnabledIds.SetEquals(new[] { setup, measure }.Select(step => step.Id.ToString())
            .Append(identity.Id.ToString()).Append(intervention.Id.ToString())));
    }

    [Fact]
    public void List_bounds_apply_before_deduplication_and_ambiguous_paths_are_refused()
    {
        var node = new OpenTapStepNode { Id = "1", Name = "Step", Path = "Step" };
        var samePath = new OpenTapStepNode { Id = "2", Name = "Step", Path = "Step" };
        _ = Assert.Throws<InvalidOperationException>(() => OpenTapDiagnosticSelection.Resolve([node, samePath], ["Step"]));
        var total = Enumerable.Repeat(new string('x', DiagnosticRoots.MaxPathLength), 9).ToArray();
        var error = Assert.Throws<InvalidOperationException>(() => OpenTapDiagnosticSelection.Resolve([node], total));
        Assert.Contains("totaling", error.Message);
        var repeated = Enumerable.Repeat("Step", DiagnosticRoots.MaxCount).ToArray();
        _ = Assert.Single(OpenTapDiagnosticSelection.Resolve([node], repeated).Roots.Items);
    }
}
