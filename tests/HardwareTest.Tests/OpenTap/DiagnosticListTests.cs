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
