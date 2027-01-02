using HardwareTest.Core.Runs;
using HardwareTest.Features.Presentation;
using HardwareTest.Features.Results;
using HardwareTest.Features.RunTest;
using HardwareTest.OpenTap.Host;
using HardwareTest.ViewModels.Tests.Fakes;
using Xunit;

namespace HardwareTest.ViewModels.Tests;

public sealed class SkippedObservationUiTests
{
    [Theory]
    [InlineData("Running", RunResult.Error, "Error", false)]
    [InlineData("Awaiting operator", RunResult.Cancelled, "Cancelled", false)]
    [InlineData("Running", RunResult.Unknown, "Fail", false)]
    [InlineData("Awaiting operator", null, "Fail", false)]
    [InlineData("Running", RunResult.Error, "Fail", true)]
    public void An_interrupted_step_cannot_keep_the_program_running(
        string live, RunResult? result, string expected, bool selection)
    {
        var tree = new StepTreeViewModel(() => [new()
        {
            Name = "Group", Id = "group", Path = "Group", IsStage = true,
            Children = [new() { Name = "Rail", Id = "rail", Path = "Group/Rail" },
                new() { Name = "Erase", Id = "memory", Path = "Group/Erase" }],
        }]);
        tree.RebuildFromHost();
        tree.ApplyStepResults([], RunResult.Failed);
        if (!selection) tree.StartFullRun();
        tree.SyncFromNodes();
        _ = tree.ApplyLiveStep("rail", "Group/Rail", "Pass", "Pass", null);
        _ = tree.ApplyLiveStep("memory", "Group/Erase", live, "NotSet", "in progress");
        tree.SyncFromNodes();
        string Program() => Assert.Single(tree.Stages, stage => stage.Step is null).ChipText;
        Assert.Equal(live == "Running" ? "Running" : "Awaiting", Program());

        // A lost Worker may return a terminal summary without the step it started.
        if (result.HasValue) tree.ApplyStepResults([], result.Value, selectionOnly: selection);
        tree.EndFullRun();
        Assert.Equal(expected, Program());
        tree.SyncFromNodes();
        Assert.Equal(expected, Program());
        var group = Assert.Single(tree.FullHierarchy);
        Assert.Equal("Pending", group.ChipText);
        Assert.Equal(["Pass", "Pending"], group.Children.Select(step => step.ChipText));
        Assert.Equal(1, group.CompletedLeaves);
        Assert.True(string.IsNullOrEmpty(group.Children[1].KeyValue));
    }

    [Theory]
    [InlineData("Pass", "Pass", 2)]
    [InlineData("NA", "Skipped", 2)]
    [InlineData("Skipped", "Skipped", 2)]
    [InlineData("Pending", "Pending", 1)]
    [InlineData("NotSet", "Pending", 1)]
    [InlineData("", "Pending", 1)]
    [InlineData("invalid", "Pending", 1)]
    [InlineData("Paused", "Paused", 1)]
    [InlineData("Cancelled", "Cancelled", 2)]
    [InlineData("Error", "Error", 2)]
    [InlineData("Fail", "Fail", 2)]
    public void Tree_and_stage_count_terminal_skips_without_promoting_pending_or_negative_siblings(
        string sibling, string expected, int completed)
    {
        var group = new HierarchyStepViewModel(new OpenTapStepNode
        {
            Name = "Group",
            Path = "Group",
            Id = "group",
            Children =
            [
                new() { Id = "1", Name = "Memory", Path = "Group/1", StatusText = " n/a " },
                new() { Id = "2", Name = "Rail", Path = "Group/2", StatusText = sibling },
            ]
        });
        HierarchyRollup.Apply([group]);
        Assert.Equal(expected, group.ChipText);
        Assert.Equal(completed, group.CompletedLeaves);
        Assert.Equal(sibling == "Fail" ? 1 : 0, group.FailedLeaves);
        Assert.Equal("Skipped", group.Children[0].ChipText);
        Assert.False(StatusChip.NeedsAttention(group.Children[0].ChipText));
        Assert.Contains(group.Children[0], StepRowBuilder.FilterLeaves(group.Children, StepStatusFilter.Skipped, ""));
        var stage = new StageItemViewModel(group, group.Name);
        HierarchyRollup.ApplyToStage(stage, [group]);
        Assert.Equal(expected, stage.ChipText);
        Assert.Equal(completed * 50, stage.ProgressPercent);
        Assert.Equal("Error", StatusChip.FromStatus("Skipped", "Error"));
        Assert.Equal("Fail", StatusChip.FromStatus("Fail", "N/A"));
        Assert.Equal("Skipped", StatusChip.FromStatus("Pending", "NA"));
    }

    [Theory]
    [InlineData("Pass")]
    [InlineData("Skipped")]
    public void Loop_keeps_its_own_verdict_when_its_last_wait_was_skipped(string verdict)
    {
        OpenTapStepNode[] nodes =
        [
            new() { Name = "Soaks", Id = "loop", Path = "Soaks", IsStage = true, Children = [new() { Name = "Soak", Id = "soak", Path = "Soaks/Soak" }] },
        ];
        var tree = new StepTreeViewModel(() => nodes);
        tree.RebuildFromHost();
        static StepResultRecord Round(string outcome)
        {
            return new() { StepId = "soak", StepPath = "Soaks/Soak", Message = outcome == TimedWaitResult.Completed ? "Pass" : "Skipped", TimedWait = new(5, 2, outcome) };
        }

        tree.ApplyStepResults([Round(verdict == "Pass" ? TimedWaitResult.Completed : TimedWaitResult.Skipped), Round(TimedWaitResult.Skipped),
            new() { StepId = "loop", StepPath = "Soaks", Message = verdict }]);
        tree.SyncFromNodes();
        var loop = tree.FullHierarchy[0];
        Assert.Equal((verdict, "Skipped"), (loop.ChipText, loop.Children[0].ChipText));
        Assert.All(tree.Stages.Where(stage => stage.Step == loop), stage => Assert.Equal(verdict, stage.ChipText));

        // A new round starts from its own steps again.
        _ = tree.ApplyLiveStep("loop", null, "Running", null, null);
        tree.SyncFromNodes();
        Assert.Equal("Skipped", loop.ChipText);
    }

    [Theory]
    [InlineData("Cancelled", "2/2")]
    [InlineData("Fail", "2/2 · 1F")]
    [InlineData("Error", "2/2 · 1F")]
    public void Step_count_does_not_call_a_stopped_step_a_failure(string outcome, string text)
    {
        OpenTapStepNode[] nodes =
        [
            new() { Name = "Settle", Id = "settle", Path = "Settle", StatusText = "Pass" },
            new() { Name = "Soak", Id = "soak", Path = "Soak", StatusText = outcome },
        ];
        var tree = new StepTreeViewModel(() => nodes);
        tree.RebuildFromHost();
        Assert.Equal(text, tree.BreadcrumbDetailText);
    }

    [Theory]
    [InlineData(true, true, "Pass")]
    [InlineData(true, false, "Pass")]
    [InlineData(false, true, "Skipped")]
    [InlineData(false, false, "Skipped")]
    public void A_group_of_skipped_waits_does_not_hold_up_the_program_around_it(bool wait, bool part, string program)
    {
        var tree = new StepTreeViewModel(() =>
        [
            new() { Name = "Warm up", Id = "group", Path = "Warm up", IsStage = true, Children = [new() { Name = "Oven", Id = "oven", Path = "Warm up/Oven" }] },
            new() { Name = "Confirm", Id = "confirm", Path = "Confirm", IsStage = true },
        ]);
        tree.RebuildFromHost();
        StepResultRecord[] warmUp =
        [
            new() { StepId = "oven", Message = "Skipped", OutcomeDetail = "Not run", TimedWait = wait ? new(600, 0, TimedWaitResult.Skipped) : null },
            new() { StepId = "group", Message = "Skipped" },
        ];
        // A step without a verdict leaves the whole run without one, so the steps decide for the program.
        StepResultRecord confirm = new() { StepId = "confirm", Message = "NotSet", Passed = true };
        if (part) tree.ApplyStepResults(warmUp, selectionOnly: true);
        tree.ApplyStepResults(part ? [confirm] : [.. warmUp, confirm], selectionOnly: part);
        Assert.Equal("Skipped", tree.FullHierarchy[0].ChipText);
        Assert.Equal(program, Assert.Single(tree.Stages, stage => stage.Step is null).ChipText);
    }

    // "Wait" is a wait that the operator skipped. "Skipped" is a measurement, a group, or an empty group.
    [Theory]
    [InlineData("Pass", "whole: oven=Wait confirm=Pass group=Pass")]
    [InlineData("Pass", "part: oven=Wait confirm=Pass group=Pass")]
    [InlineData("Pass", "part: oven=Pass confirm=Pass group=Pass", "part: oven=Wait group=Skipped")]
    [InlineData("Pass", "part: oven=Wait empty=Skipped group=Skipped", "part: confirm=Pass group=Pass")]
    [InlineData("Pass", "part: oven=Wait confirm=NotSet group=Pass")]
    [InlineData("Skipped", "whole: oven=Wait empty=Skipped group=Skipped")]
    [InlineData("Skipped", "part: oven=Wait empty=Skipped group=Skipped")]
    [InlineData("Skipped", "part: oven=Wait erase=Skipped confirm=Pass group=Skipped")]
    [InlineData("Skipped", "part: oven=Wait erase=Skipped group=Skipped", "part: confirm=Pass group=Pass")]
    public void Only_a_skipped_measurement_asks_for_a_reading_from_the_other_steps(string expected, params string[] runs)
    {
        string[] names = ["oven", "confirm", "empty", "erase"];
        static OpenTapStepNode Node(string name)
        {
            return new() { Name = name, Id = name, Path = "group/" + name };
        }

        var tree = new StepTreeViewModel(() => [new()
        {
            Name = "group", Id = "group", Path = "group", IsStage = true,
            Children = [.. names.Where(name => runs.Any(run => run.Contains(name, StringComparison.Ordinal))).Select(Node)],
        }]);
        tree.RebuildFromHost();
        foreach (var run in runs)
        {
            var results = run.Split(' ')[1..].Select(item => item.Split('=')).ToArray();
            foreach (var item in results) _ = tree.ApplyLiveStep(item[0], null, "Running", null, null);
            tree.ApplyStepResults([.. results.Select(item => new StepResultRecord
            {
                StepId = item[0],
                Passed = item[1] is "Pass" or "NotSet",
                Message = item[1] == "Wait" ? "Skipped" : item[1],
                TimedWait = item[1] == "Wait" ? new(600, 2.4, TimedWaitResult.Skipped) : null,
                OutcomeDetail = item[1] == "Wait" ? "Skipped after 2.4 of 600 s" : item[0] == "erase" ? "Not fitted" : null,
            })], result: expected == "Pass" ? RunResult.Passed : RunResult.Skipped, selectionOnly: run.StartsWith("part", StringComparison.Ordinal));
        }

        var group = Assert.Single(tree.FullHierarchy);
        Assert.Equal(expected, group.ChipText);
        Assert.Equal("Skipped after 2.4 of 600 s", group.Children[0].KeyValue);
        Assert.All(tree.Stages, stage => Assert.Equal(expected, stage.ChipText));
    }

    [Theory]
    [InlineData("Fail")]
    [InlineData("Error")]
    [InlineData("Cancelled")]
    public void An_engine_group_failure_wins_over_the_skipped_child(string status)
    {
        var node = new OpenTapStepNode
        {
            Name = "Group",
            Id = "root",
            Path = "Group",
            IsStage = true,
            Children = [new() { Name = "Erase", Id = "memory", Path = "Group/12.4" }]
        };
        var tree = new StepTreeViewModel(() => [node]);
        tree.RebuildFromHost();
        tree.ApplyStepResults([
            new() { StepId = "memory", StepPath = "Group/12.4", Message = "Skipped", OutcomeDetail = "12.4 — Skipped (refurbished)" },
            new() { StepId = "root", StepPath = "Group", Message = status },
        ]);
        Assert.Equal(1, tree.SuiteSkippedCount);
        Assert.Equal(0, tree.SuitePendingCount);
        Assert.Equal(status, Assert.Single(tree.FullHierarchy).ChipText);
        Assert.Contains("refurbished", node.Children[0].KeyValue);
        Assert.All(tree.Stages, stage => Assert.Equal(status, stage.ChipText));
    }

    [Fact]
    public void A_finished_step_without_a_verdict_is_complete_beside_a_skip()
    {
        OpenTapStepNode[] nodes = [new() { Name = "Settle", Id = "delay", Path = "Settle" }, new() { Name = "Erase", Id = "memory", Path = "Erase" }];
        var tree = new StepTreeViewModel(() => nodes);
        tree.RebuildFromHost();
        tree.ApplyStepResults([
            new() { StepId = "delay", StepPath = "Settle", Passed = true, Message = "NotSet" },
            new() { StepId = "memory", StepPath = "Erase", Message = "Skipped" },
        ]);
        Assert.Equal(["Pass", "Skipped"], tree.FullHierarchy.Select(step => step.ChipText));
        Assert.Equal(0, tree.SuitePendingCount);
    }

    [Theory]
    [InlineData("NotSet")]
    [InlineData("Pass")]
    public void A_prompt_or_delay_cannot_turn_a_skipped_group_or_program_into_a_pass(string other)
    {
        var node = new OpenTapStepNode
        {
            Name = "Group",
            Id = "root",
            Path = "Group",
            IsStage = true,
            Children = [new() { Name = "Confirm", Id = "other", Path = "Group/Confirm" }, new() { Name = "Erase", Id = "memory", Path = "Group/12.4" }],
        };
        var tree = new StepTreeViewModel(() => [node]);
        tree.RebuildFromHost();
        StepResultRecord[] steps =
        [
            new() { StepId = "other", StepPath = "Group/Confirm", Passed = true, Message = other },
            new() { StepId = "memory", StepPath = "Group/12.4", Message = "Skipped" },
            new() { StepId = "root", StepPath = "Group", Message = "Skipped" },
        ];
        tree.ApplyStepResults(steps, RunResult.Skipped);
        var group = Assert.Single(tree.FullHierarchy);
        Assert.Equal(["Pass", "Skipped"], group.Children.Select(step => step.ChipText));
        Assert.Equal("Skipped", group.ChipText);
        Assert.Contains(tree.Stages, stage => stage.Step is null);
        Assert.Contains(tree.Stages, stage => stage.Step is not null);
        Assert.All(tree.Stages, stage => Assert.Equal("Skipped", stage.ChipText));

        // The next run starts without the earlier result.
        tree.ClearRunState();
        steps[1].Message = steps[2].Message = "Pass";
        tree.ApplyStepResults(steps, RunResult.Passed);
        Assert.Equal("Pass", group.ChipText);
        Assert.All(tree.Stages, stage => Assert.Equal("Pass", stage.ChipText));
    }

    [Theory]
    [InlineData("Pass", RunResult.Passed)]
    [InlineData("Skipped", RunResult.Skipped)]
    public void A_group_that_judges_its_own_reading_passes_although_everything_in_it_was_skipped(string group, RunResult result)
    {
        OpenTapStepNode[] nodes =
        [
            new()
            {
                Name = "Stage",
                Id = "stage",
                Path = "Stage",
                IsStage = true,
                Children =
                [
                    new() { Name = "Group", Id = "group", Path = "Stage/Group", Children = [new() { Name = "Erase", Id = "memory", Path = "Stage/Group/Erase" }] },
                ],
            },
        ];
        var tree = new StepTreeViewModel(() => nodes);
        tree.RebuildFromHost();
        StepResultRecord[] steps =
        [
            new() { StepId = "memory", StepPath = "Stage/Group/Erase", Message = "Skipped" },
            new() { StepId = "group", StepPath = "Stage/Group", Passed = group == "Pass", Message = group },
            new() { StepId = "stage", StepPath = "Stage", Passed = group == "Pass", Message = group },
        ];
        tree.ApplyStepResults(steps, result);
        var stage = Assert.Single(tree.FullHierarchy);
        Assert.Equal("Skipped", stage.Children[0].Children[0].ChipText);
        Assert.Equal([group, group], [stage.Children[0].ChipText, stage.ChipText]);
        Assert.All(tree.Stages, item => Assert.Equal(group, item.ChipText));

        // A new result of the group replaces its earlier one.
        steps[1].Message = steps[2].Message = "Fail";
        steps[1].Passed = steps[2].Passed = false;
        tree.ApplyStepResults(steps, RunResult.Failed);
        Assert.All(tree.Stages, item => Assert.Equal("Fail", item.ChipText));
        tree.ClearRunState();
        Assert.All(tree.Stages, item => Assert.Equal("Pending", item.ChipText));
    }

    [Fact]
    public void A_failure_that_a_later_repeat_hides_still_fails_the_program()
    {
        OpenTapStepNode[] nodes = [new() { Name = "Rail", Id = "rail", Path = "Rail" }];
        var tree = new StepTreeViewModel(() => nodes);
        tree.RebuildFromHost();
        tree.ApplyStepResults([
            new() { StepId = "rail", StepPath = "Rail", Message = "Fail" },
            new() { StepId = "rail", StepPath = "Rail", Passed = true, Message = "Pass" },
        ], RunResult.Failed);
        Assert.Equal("Pass", Assert.Single(tree.FullHierarchy).ChipText);
        Assert.Equal("Fail", Assert.Single(tree.Stages, stage => stage.Step is null).ChipText);
    }

    [Fact]
    public void A_program_that_passed_only_outside_its_steps_shows_a_pass()
    {
        OpenTapStepNode[] nodes = [new() { Name = "Noise", Id = "noise", Path = "Noise" }];
        var tree = new StepTreeViewModel(() => nodes);
        tree.RebuildFromHost();
        tree.ApplyStepResults([
            new() { StepId = "noise", StepPath = "Noise", Message = "Skipped" },
            new() { StepId = "spectrum:noise", StepPath = "Spectrum acceptance/noise", Passed = true, Message = "Pass" },
        ], RunResult.Passed);
        Assert.Equal("Skipped", Assert.Single(tree.FullHierarchy).ChipText);
        Assert.Equal("Pass", Assert.Single(tree.Stages, stage => stage.Step is null).ChipText);
    }

    [Theory]
    [InlineData("Pass", "Skipped", RunResult.Passed, RunResult.Skipped, "Pass")]
    [InlineData("Skipped", "Pass", RunResult.Skipped, RunResult.Passed, "Skipped")]
    [InlineData("Pass", "Fail", RunResult.Passed, RunResult.Failed, "Fail")]
    public void A_selection_does_not_stand_for_the_whole_program(string first, string second, RunResult suite, RunResult selection, string expected)
    {
        OpenTapStepNode[] nodes = [new() { Name = "Rail", Id = "rail", Path = "Rail" }, new() { Name = "Erase", Id = "memory", Path = "Erase" }];
        var tree = new StepTreeViewModel(() => nodes);
        tree.RebuildFromHost();
        tree.ApplyStepResults([
            new() { StepId = "rail", StepPath = "Rail", Passed = true, Message = first },
            new() { StepId = "memory", StepPath = "Erase", Message = "Skipped" },
        ], suite);
        var program = Assert.Single(tree.Stages, stage => stage.Step is null);
        Assert.Equal(first, program.ChipText);
        _ = tree.ApplyLiveStep("memory", "Erase", "Running", null, null);
        tree.ApplyStepResults([new() { StepId = "memory", StepPath = "Erase", Passed = second == "Pass", Message = second }], selection, selectionOnly: true);
        Assert.Equal(expected, Assert.Single(tree.Stages, stage => stage.Step is null).ChipText);
        Assert.Equal(second, tree.FullHierarchy[1].ChipText);
    }

    [Theory]
    [InlineData(RunResult.Failed, "Fail")]
    [InlineData(RunResult.Error, "Error")]
    [InlineData(RunResult.Cancelled, "Cancelled")]
    public void A_program_that_failed_outside_its_steps_never_shows_a_pass(RunResult result, string expected)
    {
        OpenTapStepNode[] nodes = [new() { Name = "Rail", Id = "rail", Path = "Rail" }, new() { Name = "Erase", Id = "memory", Path = "Erase" }];
        var tree = new StepTreeViewModel(() => nodes);
        tree.RebuildFromHost();
        StepResultRecord[] steps = [new() { StepId = "rail", StepPath = "Rail", Passed = true, Message = "Pass" },
            new() { StepId = "memory", StepPath = "Erase", Message = "Skipped" }];
        string Program()
        {
            return Assert.Single(tree.Stages, stage => stage.Step is null).ChipText;
        }
        // The envelope of a spectrum has no step in the program.
        tree.ApplyStepResults([.. steps, new() { StepId = "spectrum:noise", StepPath = "Spectrum acceptance/noise", Message = "Fail" }], result);
        Assert.Equal(expected, Program());
        Assert.Equal(["Pass", "Skipped"], tree.FullHierarchy.Select(step => step.ChipText));
        _ = tree.ApplyLiveStep("rail", "Rail", "Running", null, null);
        tree.SyncFromNodes();
        Assert.Equal("Running", Program());
        tree.ApplyStepResults([steps[0]], RunResult.Passed, selectionOnly: true);
        Assert.Equal(expected, Program());
        tree.ClearRunState();
        Assert.Equal("Pending", Program());
        tree.ApplyStepResults(steps, RunResult.Passed);
        Assert.Equal("Pass", Program());
        // The run can also stop before its last step had a turn.
        tree.ClearRunState();
        tree.ApplyStepResults([steps[0]], result);
        Assert.Equal(["Pass", "Pending"], tree.FullHierarchy.Select(step => step.ChipText));
        Assert.Equal(expected, Program());
        _ = tree.ApplyLiveStep("memory", "Erase", "Running", null, null);
        tree.SyncFromNodes();
        Assert.Equal("Running", Program());
    }

    [Theory]
    [InlineData("", RunResult.Failed, "Fail")]
    [InlineData("", RunResult.Error, "Error")] // A device failed in a step that passed all the same.
    [InlineData("spectrum:noise", RunResult.Failed, "Fail")]
    [InlineData("reference:rail", RunResult.Failed, "Fail")]
    public void A_failed_program_stays_failed_until_all_of_it_runs_again(string outside, RunResult result, string expected)
    {
        OpenTapStepNode[] nodes = [new() { Name = "Rail", Id = "rail", Path = "Rail" }, new() { Name = "Load", Id = "load", Path = "Load" }];
        var tree = new StepTreeViewModel(() => nodes);
        tree.RebuildFromHost();
        StageItemViewModel Program()
        {
            return Assert.Single(tree.Stages, stage => stage.Step is null);
        }
        var rail = outside.Length == 0 ? "Fail" : "Pass";
        List<StepResultRecord> steps = [new() { StepId = "rail", StepPath = "Rail", Passed = rail == "Pass", Message = rail },
            new() { StepId = "load", StepPath = "Load", Passed = true, Message = "Pass" }];
        if (outside.StartsWith("spectrum", StringComparison.Ordinal))
            steps.Add(new() { StepId = outside, StepPath = "Spectrum acceptance/noise", Message = "Fail" });
        if (outside.StartsWith("reference", StringComparison.Ordinal))
            steps.Add(new() { StepId = outside, StepPath = "Reference acceptance/rail", StepType = "Bench reference acceptance", Message = "Fail" });
        tree.ApplyStepResults(steps, result);
        Assert.Equal(expected, Program().ChipText);
        var again = outside.Length == 0 ? "rail" : "load";
        tree.ApplyStepResults([new() { StepId = again, StepPath = again == "rail" ? "Rail" : "Load", Passed = true, Message = "Pass" }],
            RunResult.Passed, selectionOnly: true);
        Assert.Equal(["Pass", "Pass"], tree.FullHierarchy.Select(step => step.ChipText));
        Assert.Equal((expected, "2/2 · last full run"), (Program().ChipText, Program().ProgressText));
        tree.ClearRunState();
        tree.ApplyStepResults([.. steps.Take(2).Select(step => new StepResultRecord { StepId = step.StepId, StepPath = step.StepPath, Passed = true, Message = "Pass" })],
            RunResult.Passed);
        Assert.Equal(("Pass", "2/2"), (Program().ChipText, Program().ProgressText));
    }

    [Theory]
    [InlineData("Fail", "Error", RunResult.Error, "Error")]
    [InlineData("Fail", null, RunResult.Error, "Error")]
    [InlineData("Cancelled", "Fail", RunResult.Failed, "Fail")]
    [InlineData("Cancelled", null, RunResult.Error, "Error")]
    [InlineData("Error", "Fail", RunResult.Error, "Error")]
    public void The_program_shows_the_worst_result_of_its_steps_and_its_run(string rail, string? spectrum, RunResult result, string expected)
    {
        var tree = new StepTreeViewModel(() => [new() { Name = "Rail", Id = "rail", Path = "Rail" }, new() { Name = "Load", Id = "load", Path = "Load" }]);
        tree.RebuildFromHost();
        string Program()
        {
            return Assert.Single(tree.Stages, stage => stage.Step is null).ChipText;
        }
        List<StepResultRecord> steps = [new() { StepId = "rail", StepPath = "Rail", Message = rail }, new() { StepId = "load", StepPath = "Load", Passed = true, Message = "Pass" }];
        if (spectrum is not null) steps.Add(new() { StepId = "spectrum:noise", StepPath = "Spectrum acceptance/noise", Message = spectrum });
        tree.ApplyStepResults(steps, result);
        Assert.Equal(expected, Program());
        // Only the next run of the whole program can change that.
        _ = tree.ApplyLiveStep("rail", "Rail", "Running", null, null);
        tree.SyncFromNodes();
        Assert.Equal("Running", Program());
        tree.ApplyStepResults([new() { StepId = "rail", StepPath = "Rail", Passed = true, Message = "Pass" }], RunResult.Passed, selectionOnly: true);
        Assert.Equal(expected, Program());
    }

    [Theory]
    [InlineData("prompt", "Skipped")]
    [InlineData("check", "Pass")]
    public void A_selection_clears_a_skipped_group_only_when_nothing_in_it_stays_skipped(string selected, string expected)
    {
        var root = new OpenTapStepNode
        {
            Name = "Group",
            Id = "group",
            Path = "Group",
            IsStage = true,
            Children = [new() { Name = "Prompt", Id = "prompt", Path = "Group/Prompt" }, new() { Name = "Check", Id = "check", Path = "Group/Check" }],
        };
        var tree = new StepTreeViewModel(() => [root]);
        tree.RebuildFromHost();
        static StepResultRecord Step(string id, string message)
        {
            return new() { StepId = id, StepPath = id == "group" ? "Group" : id == "prompt" ? "Group/Prompt" : "Group/Check", Passed = message == "Pass", Message = message };
        }
        tree.ApplyStepResults([Step("prompt", "Pass"), Step("check", "Skipped"), Step("group", "Skipped")], RunResult.Skipped);
        var group = Assert.Single(tree.FullHierarchy);
        Assert.Equal("Skipped", group.ChipText);
        // The group runs too, because it holds the selected step.
        _ = tree.ApplyLiveStep("group", "Group", "Running", null, null);
        tree.ApplyStepResults([Step(selected, "Pass"), Step("group", "Pass")], RunResult.Passed, selectionOnly: true);
        Assert.Equal(expected, group.ChipText);
        Assert.Equal(expected, Assert.Single(tree.Stages, stage => stage.Step == group).ChipText);
    }

    [Theory]
    [InlineData("Skipped", "Error")]
    [InlineData("Skipped", "Fail")]
    [InlineData("Skipped", "Cancelled")]
    // The whole run can fail beside the skip too, before anything was measured.
    [InlineData("Error", null)]
    // A run that is cut short has no result for the group.
    [InlineData("Skipped", "")]
    [InlineData("", null)]
    public void A_failed_attempt_does_not_hide_that_nothing_in_the_group_was_measured(string whole, string? attempt)
    {
        string meter = Guid.NewGuid().ToString(), group = Guid.NewGuid().ToString();
        var tree = new StepTreeViewModel(() => [new()
        {
            Name = "Group",
            Id = group,
            Path = "Group",
            IsStage = true,
            Children = [new() { Name = "Prompt", Id = "prompt", Path = "Group/Prompt" }, new() { Name = "Meter", Id = meter, Path = "Group/Meter" }, new() { Name = "Spare", Id = "spare", Path = "Group/Spare" }],
        }]);
        tree.RebuildFromHost();
        void Run(bool part, string outcome, StoredSample[] samples, params (string Id, string Name, string Message)[] steps)
        {
            if (part) _ = tree.ApplyLiveStep(group, "Group", "Running", null, null);
            else tree.ClearRunState();
            tree.ApplyStepResults([.. steps.Append((group, "", outcome)).Where(step => step.Item3.Length > 0).Select(step => new StepResultRecord
            {
                StepId = step.Item1,
                StepPath = step.Item2.Length == 0 ? "Group" : "Group/" + step.Item2,
                Passed = step.Item3 == "Pass",
                Message = step.Item3,
            })], selectionOnly: part, samples: samples);
        }
        void Shows(string expected)
        {
            Assert.Equal(expected, Assert.Single(tree.FullHierarchy).ChipText);
            Assert.Equal(expected, Assert.Single(tree.Stages, stage => stage.Step is not null).ChipText);
        }
        Run(false, whole, [], ("prompt", "Prompt", whole == "Error" ? whole : "Pass"), (meter, "Meter", "Skipped"), ("spare", "Spare", "Skipped"));
        Shows(whole.Length == 0 ? "Skipped" : whole);
        if (attempt is not null)
        {
            var step = attempt.Length == 0 ? "Pass" : attempt;
            var shown = attempt.Length == 0 ? "Skipped" : attempt;
            Run(true, attempt, [], ("prompt", "Prompt", step));
            Shows(shown);
            // Also when a skipped step ran again beside the failure.
            Run(true, attempt, [], ("prompt", "Prompt", step), (meter, "Meter", "Skipped"), ("spare", "Spare", "Skipped"));
            Shows(shown);
        }
        Run(true, "Pass", [], ("prompt", "Prompt", "Pass"));
        Shows("Skipped");
        // A reading in the group lets it pass beside the step that stays skipped.
        Run(true, "Pass", [new() { ProducerStepId = Guid.Parse(meter), MetricKey = "rail", Value = 5 }], (meter, "Meter", "Pass"));
        Shows("Pass");
        Run(true, "Pass", [], ("prompt", "Prompt", "Pass"));
        Shows("Pass");
    }

    // Each run is a list of its step results, "+" for one that took a reading. The group comes
    // last, and a run without it was stopped before the group began. A run of the whole program
    // starts afresh, and a selection keeps what it leaves out.
    [Theory]
    [InlineData("Skipped", "part: meter=Skipped check=Fail group=Fail", "part: check=Pass group=Pass")]
    [InlineData("Skipped", "whole: meter=Pass+ check=Pass group=Pass", "part: meter=Skipped check=Fail group=Fail", "part: check=Pass group=Pass")]
    [InlineData("Pending", "whole: meter=Pass+ check=Skipped group=Pass", "whole: other=Fail")]
    [InlineData("Pass", "whole: meter=Pass+ check=Skipped group=Pass", "part: other=Fail", "part: spare=Pass group=Pass")]
    [InlineData("Pass", "whole: meter=Pass+ check=Skipped group=Pass", "part: check=Skipped group=Skipped", "part: spare=Pass group=Pass")]
    [InlineData("Pending", "whole: meter=Skipped check=Pass group=Skipped", "whole: other=Fail")]
    [InlineData("Skipped", "whole: meter=Skipped check=Pass group=Skipped", "part: other=Fail")]
    [InlineData("Pending", "whole: meter=Pass+ check=Error group=Error", "whole: other=Pass")]
    [InlineData("Error", "whole: meter=Pass+ check=Error group=Error", "part: other=Pass")]
    // A reading needs the verdict of the step that took it, as in the engine.
    [InlineData("Skipped", "part: meter=NotSet+ check=Skipped group=Skipped")]
    [InlineData("Skipped", "whole: meter=NotSet+ check=Skipped group=Skipped", "part: spare=Pass group=Pass")]
    // An ordinary reading of the group itself does not count, because it has steps.
    [InlineData("Skipped", "whole: meter=Pass check=Skipped group=Skipped+", "part: spare=Pass group=Pass")]
    // An analysis judges readings from another group. Only the engine knows that it counts.
    [InlineData("Pass", "whole: other=Pass+ check=Pass meter=Skipped group=Pass", "part: other=Fail")]
    [InlineData("Pass", "whole: other=Pass+ check=Pass meter=Skipped group=Pass", "part: spare=Pass group=Pass")]
    [InlineData("Skipped", "whole: other=Pass+ check=Pass meter=Skipped group=Pass", "part: check=Skipped meter=Skipped group=Skipped", "part: spare=Pass group=Pass")]
    public void A_group_shows_whether_its_steps_measured_anything_across_runs(string expected, params string[] runs)
    {
        var ids = new[] { "group", "meter", "check", "spare", "other" }.ToDictionary(name => name, _ => Guid.NewGuid());
        OpenTapStepNode Node(string name, params OpenTapStepNode[] children)
        {
            return new() { Name = name, Id = ids[name].ToString(), Path = Path(name), IsStage = name == "group", Children = [.. children] };
        }
        static string Path(string name)
        {
            return name is "group" or "other" ? name : "group/" + name;
        }
        var tree = new StepTreeViewModel(() => [Node("other"), Node("group", [.. new[] { "meter", "check", "spare" }.Where(name => runs.Any(run => run.Contains(name, StringComparison.Ordinal))).Select(name => Node(name))])]);
        tree.RebuildFromHost();
        foreach (var run in runs)
        {
            var results = run.Split(' ')[1..].Select(item => item.Split('=')).Select(item => (Name: item[0], Verdict: item[1].TrimEnd('+'), Reading: item[1].EndsWith('+'))).ToArray();
            var part = run.StartsWith("part", StringComparison.Ordinal);
            if (!part)
            {
                tree.StartFullRun();
                tree.SyncFromNodes();
            }

            foreach (var (name, _, _) in results) _ = tree.ApplyLiveStep(ids[name].ToString(), Path(name), "Running", null, null);
            tree.ApplyStepResults([.. results.Select(step => new StepResultRecord
            {
                StepId = ids[step.Name].ToString(),
                StepPath = Path(step.Name),
                Passed = step.Verdict is "Pass" or "NotSet",
                Message = step.Verdict,
            })], selectionOnly: part,
                samples: [.. results.Where(step => step.Reading).Select(step => new StoredSample { ProducerStepId = ids[step.Name], MetricKey = step.Name, Value = 5 })]);
        }
        Assert.Equal(expected, Assert.Single(tree.FullHierarchy, step => step.Name == "group").ChipText);
        Assert.Equal(expected, Assert.Single(tree.Stages, stage => stage.Step?.Name == "group").ChipText);
    }

    // Without a finished run of the whole program, its steps decide what it shows.
    [Theory]
    [InlineData("Skipped", "confirm=Pass erase=Skipped group=Skipped")]
    [InlineData("Skipped", "erase=Skipped confirm=Fail group=Fail", "confirm=Pass group=Pass")]
    [InlineData("Skipped", "erase=Skipped group=Skipped", "confirm=Pass group=Pass")]
    [InlineData("Pass", "confirm=Pass erase=Skipped group=Skipped", "erase=Pass+ group=Pass")]
    [InlineData("Pass", "confirm=Pass+ erase=Skipped group=Pass")]
    [InlineData("Skipped", "confirm=NotSet+ erase=Skipped group=Skipped")]
    public void A_selection_cannot_pass_a_program_in_which_nothing_was_measured(string expected, params string[] runs)
    {
        var ids = new[] { "group", "confirm", "erase" }.ToDictionary(name => name, _ => Guid.NewGuid());
        var tree = new StepTreeViewModel(() => [new()
        {
            Name = "group",
            Id = ids["group"].ToString(),
            Path = "group",
            IsStage = true,
            Children = [new() { Name = "confirm", Id = ids["confirm"].ToString(), Path = "group/confirm" }, new() { Name = "erase", Id = ids["erase"].ToString(), Path = "group/erase" }],
        }]);
        tree.RebuildFromHost();
        foreach (var run in runs)
        {
            _ = tree.ApplyLiveStep(ids["group"].ToString(), "group", "Running", null, null);
            var results = run.Split(' ').Select(item => item.Split('=')).ToArray();
            tree.ApplyStepResults([.. results.Select(item => new StepResultRecord
            {
                StepId = ids[item[0]].ToString(),
                StepPath = item[0] == "group" ? "group" : "group/" + item[0],
                Passed = item[1].TrimEnd('+') is "Pass" or "NotSet",
                Message = item[1].TrimEnd('+'),
            })], selectionOnly: true,
                samples: [.. results.Where(item => item[1].EndsWith('+')).Select(item => new StoredSample { ProducerStepId = ids[item[0]], MetricKey = item[0], Value = 5 })]);
        }
        Assert.All(tree.Stages, stage => Assert.Equal(expected, stage.ChipText));
        Assert.Equal(2, tree.Stages.Count);
    }

    [Fact]
    public void A_skipped_program_says_nothing_about_the_next_program()
    {
        OpenTapStepNode[] nodes = [new() { Name = "Erase", Id = "memory", Path = "Erase" }];
        var tree = new StepTreeViewModel(() => nodes);
        tree.RebuildFromHost();
        tree.ApplyStepResults([new() { StepId = "memory", StepPath = "Erase", Message = "Skipped" }], RunResult.Skipped);
        Assert.Equal("Skipped", Assert.Single(tree.Stages, stage => stage.Step is null).ChipText);
        nodes = [new() { Name = "Rail", Id = "rail", Path = "Rail" }];
        tree.RebuildFromHost();
        tree.ApplyStepResults([new() { StepId = "rail", StepPath = "Rail", Passed = true, Message = "Pass" }], RunResult.Passed, selectionOnly: true);
        Assert.Equal("Pass", Assert.Single(tree.Stages, stage => stage.Step is null).ChipText);
    }

    [Theory]
    [InlineData("Fail")]
    [InlineData("Error")]
    [InlineData("Cancelled")]
    public void A_mixed_leaf_can_pass_without_overriding_its_failed_container(string status)
    {
        var node = new OpenTapStepNode
        {
            Name = "Group",
            Id = "root",
            Path = "Group",
            IsStage = true,
            Children = [new() { Name = "Memory", Id = "memory", Path = "Group/12" }],
        };
        var tree = new StepTreeViewModel(() => [node]);
        tree.RebuildFromHost();
        tree.ApplyStepResults([
            new() { StepId = "memory", StepPath = "Group/12", Passed = true, Message = "Pass", OutcomeDetail = "12.4 — Skipped (refurbished)" },
            new() { StepId = "root", StepPath = "Group", Message = status },
        ]);
        var group = Assert.Single(tree.FullHierarchy);
        Assert.Equal("Pass", Assert.Single(group.Children).ChipText);
        Assert.Equal(status, group.ChipText);
        Assert.All(tree.Stages, stage => Assert.Equal(status, stage.ChipText));
    }

    [Fact]
    public async Task Search_finds_a_skipped_row_beyond_the_preview_and_excludes_it_from_measurements()
    {
        using var store = new FakeRunStore();
        var run = new TestRunRecord { RunId = "skips", Result = RunResult.Passed };
        for (var i = 0; i < 50; ++i)
        {
            run.Samples.Add(new() { MetricKey = $"voltage-{i}", Value = i, RowVerdict = "Pass" });
        }
        run.Samples.Add(new() { MetricKey = "spare", RowVerdict = "Skipped", SkipReason = "No connector" });
        store.Seed(run);
        var vm = new ResultsViewModel(store, new FakeReportService());
        await vm.OpenRunByIdAsync(run.RunId);
        Assert.Contains("0 failed of 50 evaluated. 1 skipped.", vm.EvaluatedSummary);
        Assert.DoesNotContain(vm.EvaluatedRows, row => row.IsSkipped);
        vm.EvaluatedSearch = "connector";
        var skipped = Assert.Single(vm.EvaluatedRows);
        Assert.Equal("No connector", skipped.Reason);
        Assert.Equal("—", skipped.Value);
        Assert.False(skipped.HasLimits);
        vm.EvaluatedSearch = "skipped";
        Assert.True(Assert.Single(vm.EvaluatedRows).IsSkipped);
    }

    [Fact]
    public async Task Results_exclude_skips_from_failure_filters_and_limits_and_keep_the_number_and_reason_searchable()
    {
        var store = new FakeRunStore();
        var skipped = new StoredSample
        {
            MetricKey = "12.4",
            MetricDisplayName = "Erase",
            Value = 99,
            Unit = "V",
            LimitLow = 0,
            LimitHigh = 1,
            RowVerdict = "Skipped",
            SkipReason = "Refurbished unit",
            StepRunId = Guid.NewGuid(),
            DisplayRole = "passband"
        };
        var attempt = new StepResultRecord
        {
            StepId = "12.4",
            StepPath = "Memory/12.4",
            Message = "Skipped",
            OutcomeDetail = skipped.SkipDescription
        };
        var ledger = new StepAttemptSummary
        {
            StepPath = attempt.StepPath,
            LatestMessage = attempt.Message,
            Attempts = [attempt],
            AttemptCount = 1
        };
        Assert.Equal("Skipped", ledger.LatestOutcome);
        Assert.Equal("1 (0F/0P/1S)", ledger.Display);
        Assert.Empty(PresentationRoleMap.BuildFromStoredSamples([skipped]));
        var live = MeasurementSampleEvent.FromStored(skipped);
        Assert.False(PresentationRoleMap.IsRunGaugeSample(live));
        Assert.False(PresentationRoleMap.IsTimeseriesPlotSample(live));
        store.Seed(new TestRunRecord
        {
            RunId = "mixed",
            Result = RunResult.Failed,
            StepAttempts =
            [
                ledger, new() { StepPath = "Rail", Attempts = [new() { StepId = "13", StepPath = "Rail", Message = "Fail" }] }
            ],
            Samples = [skipped, new() { MetricKey = "13", Value = 3.1, RowVerdict = "Fail" }]
        });
        var vm = new ResultsViewModel(store, new FakeReportService());
        await vm.OpenRunByIdAsync("mixed");
        Assert.Contains("Rail", vm.FirstFailSummary);
        Assert.DoesNotContain(vm.StepDetails, text => text.Contains("12.4", StringComparison.Ordinal));
        Assert.Equal("Fail", Assert.Single(vm.EvaluatedRows).Verdict);
        Assert.Contains("1 failed of 1 evaluated. 1 skipped.", vm.EvaluatedSummary);
        vm.ShowFailedStepsOnly = false;
        Assert.Contains(vm.StepDetails, text => text.Contains("Refurbished unit", StringComparison.Ordinal));
        vm.ShowFailedMetricsOnly = false;
        vm.EvaluatedSearch = "refurbished";
        var row = Assert.Single(vm.EvaluatedRows);
        Assert.Equal("12.4 · Erase", row.Name);
        Assert.Equal("Skipped", row.Verdict);
        Assert.Equal("Refurbished unit", row.Reason);
        Assert.Equal("—", row.Value);
        Assert.False(row.HasLimits);
        Assert.Contains(skipped.StepRunId.Value.ToString("D"), row.Trace);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void A_spectrum_result_never_replaces_the_result_of_a_step_with_its_name(bool stepPasses)
    {
        const string name = "Spectrum envelope acceptance";
        var tree = new StepTreeViewModel(() => [new() { Id = "authored", Name = name, Path = name }]);
        tree.RebuildFromHost();
        tree.ApplyStepResults(
        [
            new() { StepId = "authored", StepPath = name, StepType = "Check", Passed = stepPasses, Message = stepPasses ? "Pass" : "Fail" },
            new() { StepId = "spectrum:band", StepPath = "Spectrum acceptance/psd [band]", StepType = name, Passed = !stepPasses, Message = stepPasses ? "Fail" : "Pass" },
        ], RunResult.Failed);
        Assert.Equal(stepPasses ? "Pass" : "Fail", Assert.Single(tree.FullHierarchy).ChipText);
        Assert.Equal("Fail", Assert.Single(tree.Stages, stage => stage.Step is null).ChipText);
    }
}
