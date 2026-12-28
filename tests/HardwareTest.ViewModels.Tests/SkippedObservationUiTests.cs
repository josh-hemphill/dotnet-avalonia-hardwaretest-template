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
    [InlineData(true, "Pass")]
    [InlineData(false, "Pending")]
    public void A_skipped_wait_leaves_an_older_step_without_a_verdict_as_it_was(bool wait, string older)
    {
        OpenTapStepNode[] nodes =
        [
            new() { Name = "Warm up", Id = "group", Path = "Warm up", IsStage = true, Children = [new() { Name = "Oven", Id = "oven", Path = "Warm up/Oven" }] },
            new() { Name = "Legacy", Id = "legacy", Path = "Legacy" },
        ];
        var tree = new StepTreeViewModel(() => nodes);
        tree.RebuildFromHost();
        tree.ApplyStepResults([
            new() { StepId = "oven", StepPath = "Warm up/Oven", Message = "Skipped", OutcomeDetail = "Skipped after 2.4 of 600 s",
                TimedWait = wait ? new(600, 2.4, TimedWaitResult.Skipped) : null },
            new() { StepId = "group", StepPath = "Warm up", Message = "Skipped" },
            new() { StepId = "legacy", StepPath = "Legacy", Message = "NotSet", Passed = true },
        ]);
        var group = tree.FullHierarchy[0];
        Assert.Equal(("Skipped", "Skipped"), (group.ChipText, group.Children[0].ChipText));
        Assert.Equal("Skipped after 2.4 of 600 s", group.Children[0].KeyValue);
        Assert.Equal(older, tree.FullHierarchy[1].ChipText);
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
}
