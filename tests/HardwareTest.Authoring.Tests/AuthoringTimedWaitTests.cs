using System.Text.Json;
using HardwareTest.OpenTap.Host;
using HardwareTest.OpenTap.Plugins.Basic;
using OpenTap;
using Xunit;

namespace HardwareTest.Authoring.Tests;

[Collection("AuthoringOpenTap")]
public sealed class AuthoringTimedWaitTests
{
    [Fact]
    public void Wait_goes_into_the_selected_phase_and_loop()
    {
        var draft = Program();
        var prompt = Assert.IsType<OperatorPromptSetup>(draft.Setup[^1]);
        var acquire = draft.Measure[0];
        var looped = AuthoringSequenceOperations.Repeat(draft, Row(draft, draft.Measure[1].NodeId));
        var inLoop = AuthoringSequenceOperations.Insert(looped, AuthoringRecipeIds.Wait, Row(looped, draft.Measure[1].NodeId), before: false);
        _ = Assert.IsType<WaitNode>(Assert.IsType<RepeatNode>(inLoop.Measure[1]).Children[1]);

        var between = AuthoringSequenceOperations.Insert(inLoop, AuthoringRecipeIds.Wait, Row(inLoop, acquire.NodeId), before: false);
        _ = Assert.IsType<WaitNode>(between.Measure[1]);
        var before = AuthoringSequenceOperations.Insert(between, AuthoringRecipeIds.Wait, Row(between, prompt.NodeId), before: true);
        _ = Assert.IsType<TimedWaitSetup>(before.Setup[^2]);
        Assert.Equal(prompt.NodeId, before.Setup[^1].NodeId);
        _ = Assert.IsType<WaitNode>(AuthoringSequenceOperations.Insert(before, AuthoringRecipeIds.Wait, null, before: false).Measure[^1]);
        Assert.False(AuthoringDependencyIndex.Build(before).HasOpaqueReferences);
        Assert.False(AuthoringInstrumentUsage.HasOpaqueInstrumentRefs(before));
    }

    [Fact]
    public void Wait_can_be_renamed_moved_duplicated_and_put_in_a_section()
    {
        var draft = AuthoringSequenceOperations.Insert(Program(), AuthoringRecipeIds.Wait, null, before: false);
        var id = draft.Measure[^1].NodeId;
        draft = AuthoringSequenceOperations.Rename(draft, Row(draft, id), "Soak");
        Assert.Equal(("Soak", "Wait 30 s"), (Row(draft, id).Label, Row(draft, id).Detail));
        // A wait has no channels, so it can move past a measurement and its consumer.
        draft = AuthoringSequenceOperations.Move(draft, Row(draft, id), -1);
        Assert.Equal(id, draft.Measure[1].NodeId);
        draft = AuthoringSequenceOperations.Duplicate(draft, Row(draft, id));
        Assert.NotEqual(id, draft.Measure[2].NodeId);
        Assert.Equal(((WaitNode)draft.Measure[1]).Wait, Assert.IsType<WaitNode>(draft.Measure[2]).Wait);
        draft = AuthoringSequenceOperations.AddSection(draft, "Power");
        draft = AuthoringSequenceOperations.MoveToSection(draft, Row(draft, id), draft.Measure[^1].NodeId);
        Assert.Equal(id, Assert.Single(Assert.IsType<SectionNode>(draft.Measure[^1]).Children).NodeId);
    }

    [Fact]
    public void Calculation_added_after_a_wait_still_finds_the_measurement_before_it()
    {
        var draft = MockDmmDraftFixture.Create("sample");
        foreach (var recipe in new[] { AuthoringRecipeIds.Acquire, AuthoringRecipeIds.Wait, AuthoringRecipeIds.Formula })
            draft = AuthoringSequenceOperations.Insert(draft, recipe, draft.Measure.Count == 0 ? null : Row(draft, draft.Measure[^1].NodeId), before: false, "DMM");
        Assert.Equal("mean(VDC)", Assert.IsType<ExpressionAlgorithm>(Assert.IsType<MetricNode>(draft.Measure[2]).Metric.Source).Source);
        Assert.Equal(2, BoardPreviewBuilder.Build(draft).Count);
    }

    [Fact]
    public void Waits_in_both_phases_survive_source_and_plan_round_trips()
    {
        var setup = new TimedWaitSetup(new("Warm up", "Oven warming", 900, WaitSkipPolicy.BeforeStart));
        var measure = new WaitNode(new("Settle", "Supply settling", 2.5, WaitSkipPolicy.WhileWaiting, WaitPausePolicy.FreezeCountdown));
        var draft = Program();
        draft = draft with { Setup = [draft.Setup[0], setup, .. draft.Setup.Skip(1)], Measure = [draft.Measure[0], measure, .. draft.Measure.Skip(1)] };

        var json = JsonSerializer.Serialize(AuthoringDocumentDto.FromDraft(draft), AuthoringDocumentJsonContext.Default.AuthoringDocumentDto);
        Assert.Contains("\"pause\": \"FreezeCountdown\"", json, StringComparison.Ordinal);
        var source = JsonSerializer.Deserialize(json, AuthoringDocumentJsonContext.Default.AuthoringDocumentDto)!.ToDraft();
        Assert.True(AuthoringDocumentSnapshot.Capture(draft).ContentEquals(AuthoringDocumentSnapshot.Capture(source)));

        var path = Path.Combine(Directory.CreateTempSubdirectory("wait-authoring-").FullName, "sample.TapPlan");
        var compiler = new PlanCompiler();
        compiler.Save(source, path);
        var loaded = compiler.Load(path);
        Assert.Equal(setup, loaded.Setup[1]);
        Assert.Equal(measure, AuthoringSequence.ResolveMeasure(loaded, Row(loaded, measure.NodeId).IndexPath));
        Assert.DoesNotContain(PlanContractValidator.ValidateFile(path).Findings, finding => finding.Severity == PlanContractSeverity.Error
            && finding.Message.Contains("ettle", StringComparison.Ordinal));
        Assert.Contains(PlanCompiler.FlattenSteps(TestPlan.Load(path)).OfType<TimedWaitStep>(), step => step.Id == setup.NodeId);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1801)]
    public void Unusable_duration_is_reported_and_blocks_compilation(double seconds)
    {
        var node = new WaitNode(new("Soak", "Soaking", seconds));
        var draft = Program();
        draft = draft with { Measure = [.. draft.Measure, node] };
        var issue = Assert.Single(AuthoringIssueService.GetIssues(draft), issue => issue.Code == AuthoringCompileCodes.WaitDuration);
        Assert.Equal(node.NodeId, issue.NodeId);
        var path = Path.Combine(Directory.CreateTempSubdirectory("wait-invalid-").FullName, "sample.TapPlan");
        Assert.Contains(AuthoringCompileCodes.WaitDuration, Assert.Throws<AuthoringWorkspaceException>(() => new PlanCompiler().Save(draft, path)).Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Waits_alone_are_not_a_measurement()
        => Assert.False(AuthoringSequence.HasMeasurement([new WaitNode(new("Soak", "Soaking", 5))]));

    [Theory]
    [InlineData(SequenceSection.Setup)]
    [InlineData(SequenceSection.Measure)]
    public void Inspector_edits_settings_and_keeps_an_incomplete_duration(SequenceSection section)
    {
        var root = Directory.CreateTempSubdirectory("wait-editor-").FullName;
        File.WriteAllText(Path.Combine(root, "authoring.json"), """{"schemaVersion":2,"displayName":"Wait","plansDirectory":"."}""");
        var vm = new AuthoringWorkspaceViewModel();
        vm.Open(root);
        _ = vm.InitializePlan(new("wait"));
        vm.SelectedRecipeId = AuthoringRecipeIds.Prompt;
        vm.InsertSelectedRecipe();
        vm.SelectedRecipeId = AuthoringRecipeIds.Wait;
        vm.InsertionPosition = section == SequenceSection.Setup ? "After selected" : "End of test steps";
        Assert.True(vm.CanInsertRecipe, vm.SelectedRecipePrerequisites);
        vm.InsertSelectedRecipe();
        Assert.Equal(section, vm.SelectedSequence!.Section);
        Assert.True(vm.HasWaitEditor);
        Assert.False(vm.HasMetricPresentation);
        Assert.Equal(["Not allowed", "Before it starts", "While waiting", "Before it starts or while waiting"], vm.WaitSkipOptions);
        Assert.Equal(["Not allowed", "Finish the wait, then pause", "Freeze the countdown"], vm.WaitPauseOptions);

        vm.WaitMessage = "Chamber settling";
        vm.WaitSkip = "While waiting";
        vm.WaitPause = "Finish the wait, then pause";
        vm.WaitDurationSeconds = "2000";
        Assert.Equal("2000", vm.WaitDurationSeconds);
        Assert.NotEmpty(vm.WaitDurationError);
        Assert.Equal(30, Selected(vm).DurationSeconds);
        vm.WaitDurationSeconds = "45.5";
        Assert.Empty(vm.WaitDurationError);
        Assert.Equal(new TimedWaitDraft("Timed Wait", "Chamber settling", 45.5, WaitSkipPolicy.WhileWaiting, WaitPausePolicy.AfterWait), Selected(vm));
        Assert.Equal("Wait 45.5 s · can skip · can pause", vm.SelectedSequence.Detail);
        // Clearing a selection list must not reset the stored choice.
        vm.WaitPause = null;
        Assert.Equal(WaitPausePolicy.AfterWait, Selected(vm).Pause);

        vm.SequenceRename = "Soak";
        Assert.True(vm.CanRenameSequence && vm.CanDuplicateSequence);
        vm.RenameSelectedSequence();
        Assert.Equal("Soak", vm.SelectedSequence.Label);
        vm.Undo();
        Assert.Equal("Timed Wait", vm.SelectedSequence!.Label);
        vm.RemoveSelectedSequence();
        Assert.False(vm.HasWaitEditor);
        Assert.DoesNotContain(AuthoringWaits.In(vm.SelectedProgram!), _ => true);
    }

    private static TimedWaitDraft Selected(AuthoringWorkspaceViewModel vm)
        => vm.SelectedSetup is TimedWaitSetup setup ? setup.Wait : Assert.IsType<WaitNode>(vm.SelectedMeasure).Wait;

    private static ProgramDraft Program()
        => new[] { AuthoringRecipeIds.Prompt, AuthoringRecipeIds.Acquire, AuthoringRecipeIds.BandScalar }
            .Aggregate(MockDmmDraftFixture.Create("sample"), (draft, recipe) => AuthoringRecipeCatalog.Apply(draft, recipe));

    private static SequenceRow Row(ProgramDraft draft, Guid id)
        => AuthoringSequence.Flatten(draft).Single(row => row.NodeId == id);
}
