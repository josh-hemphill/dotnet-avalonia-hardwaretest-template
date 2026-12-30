using HardwareTest.Core.Reporting;
using HardwareTest.Core.Runs;
using HardwareTest.Core.Settings;
using HardwareTest.Core.StationHealth;
using HardwareTest.Core.Time;
using HardwareTest.Features.Presentation;
using HardwareTest.Features.RunTest;
using HardwareTest.Features.Shell;
using HardwareTest.OpenTap.Host;
using HardwareTest.OpenTap.Plugins.Basic;
using HardwareTest.ViewModels.Tests.Fakes;
using HardwareTest.ViewModels.Tests.Time;
using Xunit;

namespace HardwareTest.ViewModels.Tests;

public sealed class RunTestViewModelTests
{
    private static RunTestViewModel CreateVm(
        FakeOpenTapSession? openTap = null,
        IReportService? reports = null,
        AppSettings? settings = null,
        OperatorSession? session = null,
        FakeRunStore? store = null,
        FakeSettingsStore? settingsStore = null,
        IDutHistoryService? dutHistory = null,
        ShellNotificationViewModel? shellNotification = null,
        IClock? clock = null,
        IStationHealthStore? stationHealthStore = null,
        IStationHealthGate? stationHealthGate = null,
        FakeRunControl? runControl = null)
    {
        settings ??= settingsStore?.AppSettings ?? new AppSettings();
        var openTapSession = openTap ?? new FakeOpenTapSession();
        return new RunTestViewModel(
            openTapSession,
            openTapSession,
            openTapSession,
            session ?? new OperatorSession(),
            runControl ?? new FakeRunControl(),
            reports ?? new FakeReportService(),
            store ?? new FakeRunStore(),
            settings,
            settingsStore,
            dutHistory,
            shellNotification: shellNotification,
            clock: clock,
            stationHealthStore: stationHealthStore,
            stationHealthGate: stationHealthGate);
    }

    private static async Task ConfirmReadyAsync(RunTestViewModel vm, string serial = "SN-1", string tech = "Tech")
    {
        vm.SessionPanel.DutSerialInput = serial;
        vm.SessionPanel.OperatorInput = tech;
        await vm.SessionPanel.ConfirmSessionCommand.ExecuteAsync();
    }

    private static OpenTapStepNode DiagnosticTree() => new()
    {
        Id = "root",
        Name = "Sample Hardware Suite",
        Path = "Sample Hardware Suite",
        IsStage = true,
        Children = [.. Enumerable.Range(0, 35).Select(n => new OpenTapStepNode
        {
            Id = $"suite-{n}",
            Name = $"Suite {n}",
            Path = $"Sample Hardware Suite/Suite {n}",
            IsStage = true,
            Children = [new() { Id = $"leaf-{n}", Name = $"Acquire {n}", Path = $"Sample Hardware Suite/Suite {n}/Acquire {n}" }]
        })]
    };

    [Theory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(false, false)]
    public async Task Preserve_the_diagnostic_mask_on_preparation_and_scope_every_save(bool modified, bool reload)
    {
        var tap = new FakeOpenTapSession(preloadSample: false) { SampleTreeFactory = DiagnosticTree };
        using var store = new FakeRunStore();
        var vm = CreateVm(tap, settings: new AppSettings { IsEngineerDebugMode = true, UseMockVisa = true }, store: store);
        vm.IsEngineerDebugMode = true;
        vm.UiScheduler = action => action();
        await vm.ProgramSelection.RefreshProgramsCommand.ExecuteAsync();
        await ConfirmReadyAsync(vm, "SN-MASK");
        Assert.Equal(35, Assert.Single(tap.Tree).Children.Count);
        if (modified)
        {
            foreach (var suite in tap.Tree[0].Children.Skip(5))
                Assert.True(tap.TrySetStepEnabled(suite.Path, false));
        }

        int CountEnabled()
        {
            return tap.Tree.Single().Children.Count(item => item.Enabled);
        }

        int before = CountEnabled();
        if (reload)
        {
            tap.LoadedPlanPath = null;
            await ((IRunBoardHost)vm).LoadSelectedProgramAsync();
        }
        Assert.Equal(modified ? 5 : 35, before);
        var dispatched = -1;
        string? provisional = null;
        store.AfterProvisionalSave = () =>
        {
            dispatched = CountEnabled();
            provisional = store.ListAsync().GetAwaiter().GetResult().Single().ExecutionScope;
        };
        await vm.Run.RunCommand.ExecuteAsync();
        Assert.Equal(1, tap.RunCount);
        var final = Assert.IsType<TestRunRecord>(await store.LoadAsync(vm.LastRunId!));
        Assert.Equal(modified ? RunExecutionScopes.DiagnosticSelection : RunExecutionScopes.FullSuite, final.ExecutionScope);
        Assert.NotNull(final.Selection);
        if (modified)
        {
            Assert.Equal(30, final.Selection.ChangedStepIds.Split(',').Length);
            Assert.Equal([ReportKinds.Status], final.RequestedReportKinds);
            Assert.Contains("Diagnostic", vm.Status);
        }
        Assert.True(dispatched == before && provisional == final.ExecutionScope
            && modified != (final.ExecutionScope == RunExecutionScopes.FullSuite),
            $"reload={reload}, enabled before={before}, at admission={dispatched}, initial={provisional}, terminal={final.ExecutionScope}");
    }

    [Theory]
    [InlineData(RunResult.Failed, RunResult.Passed, false)]
    [InlineData(RunResult.Passed, RunResult.Failed, false)]
    [InlineData(RunResult.Failed, RunResult.Skipped, false)]
    [InlineData(RunResult.Failed, RunResult.Unknown, true)]
    [InlineData(RunResult.Failed, RunResult.Passed, true)]
    public async Task Only_a_run_of_every_step_replaces_the_result_of_the_program(RunResult first, RunResult second, bool every)
    {
        OpenTapStepNode Tree()
        {
            return new()
            {
                Id = "root",
                Name = "Sample Hardware Suite",
                Path = "Sample Hardware Suite",
                IsStage = true,
                Children = [new() { Id = "rail", Name = "Rail", Path = "Sample Hardware Suite/Rail" }, new() { Id = "sweep", Name = "Sweep", Path = "Sample Hardware Suite/Sweep" }],
            };
        }
        var result = first;
        var tap = new FakeOpenTapSession(preloadSample: false)
        {
            SampleTreeFactory = Tree,
            RunResponse = id => new OpenTapRunSummary
            {
                RunId = id,
                PlanName = "Suite",
                Result = result,
                // No step shows why the run failed, as with a spectrum envelope.
                Steps = result == RunResult.Skipped ? [] : [new() { StepId = "rail", StepPath = "Sample Hardware Suite/Rail", Passed = true, Message = "Pass" },
                    new() { StepId = "sweep", StepPath = "Sample Hardware Suite/Sweep", Passed = true, Message = "Pass" }],
            },
        };
        using var store = new FakeRunStore();
        var vm = CreateVm(tap, settings: new AppSettings { IsEngineerDebugMode = true, UseMockVisa = true }, store: store);
        vm.IsEngineerDebugMode = true;
        vm.UiScheduler = action => action();
        await vm.ProgramSelection.RefreshProgramsCommand.ExecuteAsync();
        await ConfirmReadyAsync(vm);
        (string, bool) Program()
        {
            var program = Assert.Single(vm.StepTree.Stages, stage => stage.Step is null);
            return (program.ChipText, program.ProgressText.EndsWith("last full run", StringComparison.Ordinal));
        }
        await vm.Run.RunCommand.ExecuteAsync();
        var kept = first == RunResult.Failed ? ("Fail", true) : ("Pass", false);
        Assert.Equal(kept, Program());

        result = second;
        if (!every) Assert.True(tap.TrySetStepEnabled("Sample Hardware Suite/Sweep", false));
        await vm.Run.RunCommand.ExecuteAsync();
        Assert.Equal(every ? RunExecutionScopes.FullSuite : RunExecutionScopes.DiagnosticSelection, (await store.LoadAsync(vm.LastRunId!))!.ExecutionScope);
        Assert.Equal(every && second == RunResult.Passed ? ("Pass", false) : kept, Program());
    }

    [Theory]
    [InlineData("Error", RunResult.Error, "Cancelled", RunResult.Cancelled)]
    [InlineData("Fail", RunResult.Failed, "Error", RunResult.Error)]
    [InlineData("Pass", RunResult.Passed, "Fail", RunResult.Failed)]
    public async Task A_run_that_stops_early_shows_nothing_of_the_run_before_it(string before, RunResult first, string stopped, RunResult second)
    {
        const string suite = "Sample Hardware Suite";
        static OpenTapStepNode Group(string name)
        {
            return new() { Id = name, Name = name, Path = $"{suite}/{name}", IsStage = true, Children = [new() { Id = name + "-step", Name = "Step", Path = $"{suite}/{name}/Step" }] };
        }
        static StepResultRecord[] Results(string name, string verdict)
        {
            return [new() { StepId = name + "-step", StepPath = $"{suite}/{name}/Step", Passed = verdict == "Pass", Message = verdict },
                new() { StepId = name, StepPath = $"{suite}/{name}", Passed = verdict == "Pass", Message = verdict }];
        }
        RunTestViewModel? board = null;
        // The program and its two groups.
        string[] Shown()
        {
            var program = Assert.Single(board!.StepTree.Stages, stage => stage.Step is null);
            return [program.ChipText, .. board.StepTree.FullHierarchy[0].Children.Select(group => group.ChipText)];
        }
        var runs = 0;
        string[] starting = [], running = [];
        var listed = 0;
        var tap = new FakeOpenTapSession(preloadSample: false)
        {
            SampleTreeFactory = () => new() { Id = "root", Name = suite, Path = suite, IsStage = true, Children = [Group("First"), Group("Second")] },
            RunResponse = id =>
            {
                starting = Shown();
                listed = board!.StepTree.StepListItems.Count;
                _ = board.StepTree.ApplyLiveStep("First-step", null, "Running", null, null);
                board.StepTree.RollupParentStatuses();
                running = Shown();
                return new OpenTapRunSummary
                {
                    RunId = id,
                    PlanName = "Suite",
                    Result = ++runs == 1 ? first : second,
                    Steps = runs == 1 ? [.. Results("First", "Pass"), .. Results("Second", before)] : [.. Results("First", stopped)],
                };
            },
        };
        using var store = new FakeRunStore();
        board = CreateVm(tap, settings: new AppSettings { UseMockVisa = true }, store: store);
        board.UiScheduler = action => action();
        await board.ProgramSelection.RefreshProgramsCommand.ExecuteAsync();
        await ConfirmReadyAsync(board);
        await board.Run.RunCommand.ExecuteAsync();
        Assert.Equal([before, "Pass", before], Shown());
        await ConfirmReadyAsync(board);
        await board.Run.RunCommand.ExecuteAsync();
        // No step runs yet, and the list shows them all, also after a failure.
        Assert.Equal(["Running", "Pending", "Pending"], starting);
        Assert.NotEqual(0, listed);
        Assert.Equal(["Running", "Running", "Pending"], running);
        Assert.Equal((2, stopped, stopped, "Pending"), (runs, Shown()[0], Shown()[1], Shown()[2]));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Diagnostic_list_keeps_skip_reasons_across_metadata_edit_report_and_reopen(bool scripted)
    {
        var root = Directory.CreateTempSubdirectory("skipped-list-");
        try
        {
            var settings = new AppSettings
            {
                DataDirectory = root.FullName,
                UseMockVisa = true,
                IsEngineerDebugMode = true,
                ReportTypedPlotCap = 2,
                NativeGpibSimulation = scripted ? new("scenario.json", new string('c', 64)) : null,
            };
            var path = RunSimulationEvidence.RunsDirectory(root.FullName, scripted);
            var store = new FileRunStore(path, scriptedRuns: scripted);
            using var reports = new TypstReportService(store, settings);
            var tap = new FakeOpenTapSession(preloadSample: false) { SampleTreeFactory = DiagnosticTree };
            var vm = new RunTestViewModel(tap, tap, tap, new OperatorSession(), new FakeRunControl(),
                reports, store, settings)
            { IsEngineerDebugMode = true, UiScheduler = action => action() };
            await vm.ProgramSelection.RefreshProgramsCommand.ExecuteAsync();
            await ConfirmReadyAsync(vm);
            var leaves = tap.Tree[0].Children.Take(2).Select(group => group.Children.Single()).ToArray();
            foreach (var leaf in leaves.Reverse())
            {
                vm.ApplySelectionFromInspect(leaf.Path);
                await vm.AddDiagnosticCommand.ExecuteAsync();
            }
            Assert.True(vm.CanStartDiagnostics, vm.DiagnosticRunTip);
            var selection = (await tap.PrepareDiagnosticAsync(vm.DiagnosticPaths, default)).Evidence;
            Assert.Equal(leaves.Select(leaf => leaf.Path), selection.Roots!.Paths());
            Assert.Empty(selection.ChangedStepIds);
            var executionId = Guid.NewGuid();
            TestRunRecord? provisional = null;
            tap.RunResponse = id =>
            {
                provisional = store.LoadAsync(id).GetAwaiter().GetResult()!;
                var skipped = new StoredSample
                {
                    StepPath = leaves[1].Path,
                    StepRunId = executionId,
                    MetricKey = "12.4",
                    MetricDisplayName = "Erase",
                    RowVerdict = "Skipped",
                    SkipReason = "Refurbished unit",
                    Value = double.NaN,
                };
                return new OpenTapRunSummary
                {
                    RunId = id,
                    PlanName = "Diagnostic list",
                    Result = RunResult.Passed,
                    Verdict = "Pass",
                    StartedAt = provisional.StartedAt,
                    CompletedAt = provisional.StartedAt.AddSeconds(1),
                    Simulation = provisional.Simulation is { } mode ? mode with { Scenario = "training" } : null,
                    Steps =
                    [
                        new() { StepId = leaves[0].Id, StepPath = leaves[0].Path, Passed = true, Message = "Pass" },
                        new() { StepId = leaves[1].Id, StepPath = leaves[1].Path, Message = "Skipped", OutcomeDetail = skipped.SkipDescription },
                    ],
                    Samples = [new() { StepPath = leaves[0].Path, MetricKey = "12.3", RowVerdict = "Pass", Value = 4 }, skipped],
                };
            };
            await vm.Run.RunDiagnosticsCommand.ExecuteAsync();
            Assert.Equal(1, tap.RunCount);
            Assert.Equal(selection, provisional?.Selection);
            var saved = Assert.IsType<TestRunRecord>(await store.LoadAsync(vm.LastRunId!));
            Assert.Equal(RunResult.Passed, saved.Result);
            Assert.Equal(selection, saved.Selection);
            Assert.Equal(scripted, saved.Simulation is not null);
            Assert.Equal(ReportKinds.Status, Assert.Single(saved.Reports).Kind);
            Assert.Equal(1, Assert.Single(saved.StepAttempts, item => item.StepPath == leaves[1].Path).SkippedCount);
            saved.OperatorName = "Second review";
            await store.SaveAsync(saved);
            _ = await reports.GenerateReportsAsync(saved, [ReportKinds.Status]);

            var fresh = new FileRunStore(path, scriptedRuns: scripted);
            var summary = Assert.Single(await fresh.ListAsync());
            Assert.Same(summary, Assert.Single(await fresh.ListAsync()));
            Assert.Equal(RunExecutionScopes.DiagnosticSelection, summary.ExecutionScope);
            var results = new Features.Results.ResultsViewModel(fresh, reports, settings: settings) { UiScheduler = action => action() };
            await results.OpenRunByIdAsync(summary.RunId);
            var reopened = Assert.IsType<TestRunRecord>(results.OpenedRun);
            Assert.Equal("Second review", reopened.OperatorName);
            Assert.Equal(selection, reopened.Selection);
            Assert.Null(reopened.SelectedStepPath);
            Assert.Equal(provisional!.InitialPlotPolicy, Assert.Single(reopened.Reports).PlotPolicy);
            Assert.Equal(executionId, Assert.Single(reopened.Samples, sample => sample.IsSkipped).StepRunId);
            foreach (var leaf in leaves) Assert.Contains(leaf.Path, results.RunIdentityText);
            results.EvaluatedSearch = "refurbished";
            var row = Assert.Single(results.EvaluatedRows);
            Assert.Equal("12.4 · Erase", row.Name);
            Assert.Equal("Refurbished unit", row.Reason);
            Assert.Equal("—", row.Value);
            Assert.False(row.HasLimits);
        }
        finally { root.Delete(recursive: true); }
    }

    [Fact]
    public async Task Diagnostic_list_edits_are_independent_of_focus_and_cleared_when_mode_or_program_changes()
    {
        var tap = new FakeOpenTapSession(preloadSample: false) { SampleTreeFactory = DiagnosticTree };
        var vm = CreateVm(tap, settings: new AppSettings { IsEngineerDebugMode = true, UseMockVisa = true });
        vm.UiScheduler = action => action();
        await vm.ProgramSelection.RefreshProgramsCommand.ExecuteAsync();
        await ConfirmReadyAsync(vm);
        var suite = tap.Tree[0].Children[0];
        var leaf = suite.Children[0];
        vm.ApplySelectionFromInspect(leaf.Path);
        await vm.AddDiagnosticCommand.ExecuteAsync();
        Assert.Equal(leaf.Path, Assert.Single(vm.DiagnosticPaths));
        var stage = vm.StepTree.Stages.Single(stage => stage.Path == suite.Path);
        vm.StepTree.SelectedStage = stage;
        vm.StepTree.SelectedStep = stage.Step;
        await vm.AddDiagnosticCommand.ExecuteAsync();
        Assert.Equal(suite.Path, Assert.Single(vm.DiagnosticPaths));
        vm.ApplySelectionFromInspect(tap.Tree[0].Children[1].Children[0].Path);
        await vm.AddDiagnosticCommand.ExecuteAsync();
        await vm.AddDiagnosticCommand.ExecuteAsync();
        Assert.Equal(2, vm.DiagnosticPaths.Count);
        vm.SelectedDiagnosticPath = suite.Path;
        await vm.RemoveDiagnosticCommand.ExecuteAsync();
        Assert.Equal(vm.StepTree.SelectedStep!.Path, Assert.Single(vm.DiagnosticPaths));
        await vm.ClearDiagnosticsCommand.ExecuteAsync();
        Assert.Empty(vm.DiagnosticPaths);
        Assert.False(vm.CanStartDiagnostics);
        await vm.Run.RunDiagnosticsCommand.ExecuteAsync();
        Assert.Equal(0, tap.RunCount);
        await vm.AddDiagnosticCommand.ExecuteAsync();
        vm.IsEngineerDebugMode = false;
        Assert.Empty(vm.DiagnosticPaths);
        await vm.AddDiagnosticCommand.ExecuteAsync();
        await vm.Run.RunDiagnosticsCommand.ExecuteAsync();
        Assert.Empty(vm.DiagnosticPaths);
        Assert.Equal(0, tap.RunCount);
        vm.IsEngineerDebugMode = true;
        await vm.AddDiagnosticCommand.ExecuteAsync();
        _ = Assert.Single(vm.DiagnosticPaths);
        vm.ProgramSelection.SelectedProgram = vm.ProgramSelection.Programs.First(p => p.Path == BoardDemoProgramFactory.EmbeddedName);
        Assert.Empty(vm.DiagnosticPaths);
    }

    [Fact]
    public async Task Diagnostic_list_refuses_replacement_ids_on_catalog_refresh()
    {
        var replacement = false;
        var tap = new FakeOpenTapSession(preloadSample: false)
        {
            SampleTreeFactory = () =>
            {
                var tree = DiagnosticTree();
                if (replacement)
                {
                    var group = tree.Children[0];
                    var leaf = group.Children[0];
                    group.Children[0] = new() { Name = leaf.Name, Path = leaf.Path, Id = "replacement" };
                }
                return tree;
            }
        };
        var vm = CreateVm(tap, settings: new AppSettings { IsEngineerDebugMode = true, UseMockVisa = true });
        vm.UiScheduler = action => action();
        await vm.ProgramSelection.RefreshProgramsCommand.ExecuteAsync();
        vm.ApplySelectionFromInspect(tap.Tree[0].Children[0].Children[0].Path);
        await vm.AddDiagnosticCommand.ExecuteAsync();
        _ = Assert.Single(vm.DiagnosticPaths);
        replacement = true;
        await vm.ProgramSelection.RefreshProgramsCommand.ExecuteAsync();
        Assert.False(vm.IsSelectedProgramReady);
        Assert.Empty(vm.DiagnosticPaths);
        Assert.Contains("reselect", vm.ProgramDetailsText);
        Assert.Equal(0, tap.RunCount);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Diagnostic_list_never_dispatches_after_mask_or_mode_change(bool afterSave)
    {
        var tap = new FakeOpenTapSession(preloadSample: false) { SampleTreeFactory = DiagnosticTree };
        using var store = new FakeRunStore();
        var vm = CreateVm(tap, settings: new AppSettings { IsEngineerDebugMode = true, UseMockVisa = true }, store: store);
        vm.UiScheduler = action => action();
        await vm.ProgramSelection.RefreshProgramsCommand.ExecuteAsync();
        await ConfirmReadyAsync(vm);
        var leaf = tap.Tree[0].Children[0].Children[0];
        vm.ApplySelectionFromInspect(leaf.Path);
        await vm.AddDiagnosticCommand.ExecuteAsync();
        Assert.True(vm.CanStartDiagnostics);
        RunSelectionEvidence? initial = null;
        if (afterSave)
        {
            store.AfterProvisionalSave = () =>
            {
                initial = store.LoadAsync(vm.LastRunId!).GetAwaiter().GetResult()!.Selection;
                vm.IsEngineerDebugMode = false;
            };
        }
        else
        {
            tap.BeforeStationApply = _ =>
            {
                Assert.True(tap.TrySetStepEnabled(tap.Tree[0].Children[1].Path, false));
                return Task.CompletedTask;
            };
        }

        await vm.Run.RunDiagnosticsCommand.ExecuteAsync();
        Assert.Equal(0, tap.RunCount);
        if (afterSave)
        {
            var run = Assert.IsType<TestRunRecord>(await store.LoadAsync(vm.LastRunId!));
            Assert.True(run.IsDiagnosticSelection);
            Assert.Equal(RunResult.Error, run.Result);
            Assert.Equal(leaf.Path, Assert.Single(initial!.Roots!.Items).StepPath);
            Assert.Equal(initial, run.Selection);
        }
        else
        {
            Assert.Empty(await store.ListAsync());
        }
    }

    [Fact]
    public async Task Temporary_resource_does_not_transfer_to_another_program_with_the_same_slot()
    {
        var tap = new FakeOpenTapSession();
        var vm = CreateVm(tap, settings: new AppSettings { IsEngineerDebugMode = true, UseMockVisa = true });
        vm.IsEngineerDebugMode = true;
        vm.UiScheduler = action => action();
        await vm.ProgramSelection.RefreshProgramsCommand.ExecuteAsync();
        var panel = vm.StationOverrides;
        panel.DebugSlotName = "DMM";
        panel.DebugResource = "MOCK::FIRST";
        await ((IRunBoardHost)vm).LoadSelectedProgramAsync();
        Assert.Equal("MOCK::FIRST", panel.DebugResource);
        Assert.Equal("DMM", panel.DebugSlotName);
        vm.ProgramSelection.SelectedProgram = vm.ProgramSelection.Programs.First(p => p.Path == BoardDemoProgramFactory.EmbeddedName);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        while (!vm.IsSelectedProgramReady) await Task.Delay(10, timeout.Token);
        Assert.Contains("DMM", panel.DebugSlotNames);
        Assert.Null(panel.DebugSlotName);
        Assert.Empty(panel.DebugResource);
    }

    [Fact]
    public async Task Diagnostic_mask_survives_catalog_refresh_for_the_same_program()
    {
        var tap = new FakeOpenTapSession(preloadSample: false) { SampleTreeFactory = DiagnosticTree };
        var vm = CreateVm(tap, settings: new AppSettings { IsEngineerDebugMode = true, UseMockVisa = true });
        vm.IsEngineerDebugMode = true;
        vm.UiScheduler = action => action();
        await vm.ProgramSelection.RefreshProgramsCommand.ExecuteAsync();
        var previous = vm.ProgramSelection.SelectedProgram;
        foreach (var suite in tap.Tree.Single().Children.Skip(5))
            Assert.True(tap.TrySetStepEnabled(suite.Path, false));
        await vm.ProgramSelection.RefreshProgramsCommand.ExecuteAsync();
        Assert.True(vm.IsSelectedProgramReady, vm.ProgramAvailabilityMessage);
        Assert.NotSame(previous, vm.ProgramSelection.SelectedProgram);
        Assert.Equal(previous!.Id, vm.ProgramSelection.SelectedProgram!.Id);
        Assert.Equal(5, tap.Tree.Single().Children.Count(item => item.Enabled));
    }

    [Fact]
    public async Task Engineer_disabled_root_refuses_a_selected_run_before_dispatch()
    {
        var tap = new FakeOpenTapSession();
        var vm = CreateVm(tap, settings: new AppSettings { IsEngineerDebugMode = true, UseMockVisa = true });
        vm.IsEngineerDebugMode = true;
        await vm.ProgramSelection.RefreshProgramsCommand.ExecuteAsync();
        await ConfirmReadyAsync(vm, "SN-SELECT");
        var leaf = Flatten(vm.StepTree.Hierarchy).First(node => node.Name.Contains("Acquire", StringComparison.OrdinalIgnoreCase));
        vm.StepTree.SelectedStep = leaf;
        vm.StationOverrides.DebugSlotName = "DMM";
        vm.StationOverrides.DebugResource = "MOCK::Engineer";
        vm.StationOverrides.DebugStepEnabled = false;
        await vm.Run.RunSelectedCommand.ExecuteAsync();
        Assert.Equal(0, tap.SelectionRunCount);
        Assert.Null(vm.LastRunId);
        Assert.Contains("Enabled step", vm.Status);
    }

    [Fact]
    public async Task A_mask_replaced_during_station_preparation_cannot_be_upgraded_to_full_suite()
    {
        var tap = new FakeOpenTapSession(preloadSample: false) { SampleTreeFactory = DiagnosticTree };
        using var store = new FakeRunStore();
        var vm = CreateVm(tap, settings: new AppSettings { IsEngineerDebugMode = true, UseMockVisa = true }, store: store);
        vm.IsEngineerDebugMode = true;
        await vm.ProgramSelection.RefreshProgramsCommand.ExecuteAsync();
        await ConfirmReadyAsync(vm, "SN-CHANGED");
        var suite = tap.Tree[0].Children.First();
        Assert.True(tap.TrySetStepEnabled(suite.Path, false));
        tap.BeforeStationApply = _ =>
        {
            Assert.True(tap.TrySetStepEnabled(suite.Path, true));
            return Task.CompletedTask;
        };
        await vm.Run.RunCommand.ExecuteAsync();
        Assert.Equal(0, tap.RunCount);
        Assert.Null(vm.LastRunId);
        Assert.Empty(await store.ListAsync());
    }

    [Fact]
    public async Task Lost_mode_after_initial_save_never_dispatches_or_reclassifies_a_diagnostic_run()
    {
        var tap = new FakeOpenTapSession(preloadSample: false) { SampleTreeFactory = DiagnosticTree };
        using var store = new FakeRunStore();
        var vm = CreateVm(tap, settings: new AppSettings { IsEngineerDebugMode = true, UseMockVisa = true }, store: store);
        vm.IsEngineerDebugMode = true;
        await vm.ProgramSelection.RefreshProgramsCommand.ExecuteAsync();
        await ConfirmReadyAsync(vm, "SN-REVOKED");
        Assert.True(tap.TrySetStepEnabled(tap.Tree.Single().Children.First().Path, false));
        store.AfterProvisionalSave = () => vm.IsEngineerDebugMode = false;
        await vm.Run.RunCommand.ExecuteAsync();
        Assert.Equal(0, tap.RunCount);
        var record = Assert.IsType<TestRunRecord>(await store.LoadAsync(vm.LastRunId!));
        Assert.Equal(RunResult.Error, record.Result);
        Assert.True(record.IsDiagnosticSelection);
        Assert.Equal(record.ExecutionScope, record.Selection?.ExecutionScope);
        Assert.False(vm.IsSelectedProgramReady);
        Assert.Empty(record.Attestations);
    }

    [Fact]
    public async Task When_operator_loses_debug_mode_require_an_authored_reload()
    {
        var tap = new FakeOpenTapSession(preloadSample: false) { SampleTreeFactory = DiagnosticTree };
        var vm = CreateVm(tap, settings: new AppSettings { IsEngineerDebugMode = true, UseMockVisa = true });
        vm.IsEngineerDebugMode = true;
        await vm.ProgramSelection.RefreshProgramsCommand.ExecuteAsync();
        Assert.True(tap.TrySetStepEnabled(tap.Tree.Single().Children.First().Path, false));
        vm.IsEngineerDebugMode = false;
        Assert.False(vm.IsSelectedProgramReady);
        await vm.ProgramSelection.RefreshProgramsCommand.ExecuteAsync();
        Assert.True(vm.IsSelectedProgramReady, vm.ProgramDetailsText);
        Assert.All(tap.Tree.Single().Children, step => Assert.True(step.Enabled));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Worker_notifications_publish_stop_and_clear_only_on_the_ui_scheduler(bool safety)
    {
        var session = new FakeOpenTapSession();
        var control = new FakeRunControl();
        var vm = CreateVm(session, runControl: control);
        var pending = new Queue<Action>();
        vm.UiScheduler = pending.Enqueue;
        var changed = new List<string?>();
        vm.PropertyChanged += (_, args) => changed.Add(args.PropertyName);

        if (safety) control.RequestSafetyStop();
        else session.IsAwaitingOperator = true;
        Assert.DoesNotContain(nameof(vm.HeaderStopLabel), changed);
        Assert.DoesNotContain(nameof(vm.CanClearRun), changed);
        Assert.False(vm.CanClearRun);
        while (pending.TryDequeue(out var publish)) publish();
        Assert.Contains(nameof(vm.HeaderStopLabel), changed);
        Assert.Contains(nameof(vm.HeaderStopTip), changed);
        Assert.Contains(nameof(vm.CanSafetyStop), changed);
        Assert.Contains(nameof(vm.ShowHeaderStop), changed);
        Assert.Contains(nameof(vm.ShowHeaderRun), changed);
        Assert.Contains(nameof(vm.CanClearRun), changed);
    }

    [Fact]
    public async Task Run_selected_uses_selection_path()
    {
        var openTap = new FakeOpenTapSession();
        var vm = CreateVm(openTap);
        await vm.ProgramSelection.RefreshProgramsCommand.ExecuteAsync();
        await ConfirmReadyAsync(vm, "SN-SEL");
        var leaf = Flatten(vm.StepTree.Hierarchy).First(s => s.Children.Count == 0);
        vm.StepTree.SelectedStep = leaf;
        await vm.Run.RunSelectedCommand.ExecuteAsync();
        Assert.Equal(1, openTap.SelectionRunCount);
        Assert.Equal(leaf.Path, openTap.LastSelectionPath);
        Assert.Contains("Attempt #", vm.Status, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("Results", vm.Status, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Worker_failure_updates_each_admitted_record_and_Results_can_reopen_it(bool throws)
    {
        using var store = new FakeRunStore();
        var ids = new List<string>();
        var tap = new FakeOpenTapSession
        {
            RunResponse = id =>
            {
                ids.Add(id);
                if (throws) throw new IOException("Worker could not start");
                return new OpenTapRunSummary
                {
                    RunId = string.Empty,
                    PlanName = string.Empty,
                    Result = RunResult.Cancelled,
                    StartedAt = DateTimeOffset.UtcNow,
                    CompletedAt = DateTimeOffset.UtcNow,
                };
            },
        };
        var vm = CreateVm(tap, store: store);
        vm.UiScheduler = action => action();
        await vm.ProgramSelection.RefreshProgramsCommand.ExecuteAsync();
        await ConfirmReadyAsync(vm, "SN-WORKER-FAILURE");

        for (var attempt = 0; attempt < 2; attempt++)
        {
            await vm.Run.RunCommand.ExecuteAsync();
            Assert.Equal(ids[attempt], vm.LastRunId);
        }

        Assert.Equal(2, ids.Distinct().Count());
        Assert.Equal(2, (await store.ListAsync()).Count);
        var results = new Features.Results.ResultsViewModel(store, new FakeReportService())
        {
            UiScheduler = action => action(),
        };
        foreach (var id in ids)
        {
            var saved = Assert.IsType<TestRunRecord>(await store.LoadAsync(id));
            Assert.Equal(throws ? RunResult.Error : RunResult.Cancelled, saved.Result);
            Assert.False(string.IsNullOrWhiteSpace(saved.PlanName));
            _ = Assert.NotNull(saved.CompletedAt);
            await results.OpenRunByIdAsync(id);
            Assert.Equal(id, results.OpenedRun?.RunId);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Operator_is_told_which_saved_overrides_to_fix_before_running(bool selected)
    {
        using var store = new FakeRunStore();
        var tap = new FakeOpenTapSession(preloadSample: false) { SampleTreeFactory = DiagnosticTree };
        var settings = new FakeSettingsStore();
        settings.AppSettings.IsEngineerDebugMode = false;
        var vm = CreateVm(tap, settingsStore: settings, store: store);
        vm.UiScheduler = action => action();
        await vm.ProgramSelection.RefreshProgramsCommand.ExecuteAsync();
        await ConfirmReadyAsync(vm);
        var planId = vm.ProgramSelection.SelectedProgram!.Id;
        var suites = tap.Tree.Single().Children;
        vm.ApplySelectionFromInspect(suites[1].Children.Single().Path);
        var step = suites[0].Children.Single();
        var key = OpenTapParameterInfo.FormatStepMemberKey(step.Id, "Enabled");
        settings.AppSettings.PlanParameterOverrides.Add(new PlanParameterOverride
        {
            PlanId = planId,
            MemberKey = key,
            Value = "False",
        });

        if (selected) await vm.Run.RunSelectedCommand.ExecuteAsync();
        else await vm.Run.RunCommand.ExecuteAsync();

        Assert.False(step.Enabled);
        Assert.False(vm.IsSelectedProgramReady);
        Assert.Contains("planParameterOverrides", vm.ProgramDetailsText);
        Assert.Contains("Enabled", vm.ProgramDetailsText);
        Assert.Contains(planId, vm.ProgramDetailsText);
        Assert.Contains(settings.SettingsPath, vm.ProgramDetailsText);
        Assert.Equal(0, tap.RunCount);
        Assert.Equal(0, tap.SelectionRunCount);
        Assert.Empty(await store.ListAsync());

        // Keeping the saved value at the authored state is compatible.
        settings.AppSettings.PlanParameterOverrides.Single().Value = "True";
        await vm.ProgramSelection.RefreshProgramsCommand.ExecuteAsync();
        Assert.True(vm.IsSelectedProgramReady, vm.ProgramDetailsText);
        Assert.True(tap.Tree.Single().Children[0].Children.Single().Enabled);
    }

    [Fact]
    public async Task Operator_gets_replay_guidance_when_the_loaded_plan_was_already_edited()
    {
        using var store = new FakeRunStore();
        var tap = new FakeOpenTapSession(preloadSample: false) { SampleTreeFactory = DiagnosticTree };
        var settings = new FakeSettingsStore();
        settings.AppSettings.IsEngineerDebugMode = false;
        var vm = CreateVm(tap, settingsStore: settings, store: store);
        vm.UiScheduler = action => action();
        await vm.ProgramSelection.RefreshProgramsCommand.ExecuteAsync();
        await ConfirmReadyAsync(vm);
        var planId = vm.ProgramSelection.SelectedProgram!.Id;
        var suites = tap.Tree.Single().Children;
        suites[0].Children.Single().Enabled = false;
        settings.AppSettings.PlanParameterOverrides.Add(new PlanParameterOverride
        {
            PlanId = planId,
            MemberKey = OpenTapParameterInfo.FormatStepMemberKey(suites[1].Children.Single().Id, "Enabled"),
            Value = "False",
        });
        var refused = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            vm.StationOverrides.ApplySavedParameterOverridesAsync(planId, default));
        Assert.Contains("planParameterOverrides", refused.Message);
        Assert.Contains("Enabled", refused.Message);
        Assert.Contains(planId, refused.Message);
        Assert.Contains(settings.SettingsPath, refused.Message);
        Assert.Equal(0, tap.RunCount);
    }

    [Fact]
    public async Task A_rejected_saved_parameter_disables_the_program_instead_of_using_defaults()
    {
        using var store = new FakeRunStore();
        var tap = new FakeOpenTapSession();
        var settings = new FakeSettingsStore();
        var vm = CreateVm(tap, settingsStore: settings, store: store);
        vm.UiScheduler = action => action();
        await vm.ProgramSelection.RefreshProgramsCommand.ExecuteAsync();
        await ConfirmReadyAsync(vm);
        settings.AppSettings.PlanParameterOverrides.Add(new PlanParameterOverride
        {
            PlanId = vm.ProgramSelection.SelectedProgram!.Id,
            MemberKey = "obsolete.saved.parameter",
            Value = "1",
        });

        await vm.Run.RunCommand.ExecuteAsync();

        Assert.False(vm.IsSelectedProgramReady);
        Assert.Contains("could not be applied", vm.ProgramDetailsText, StringComparison.Ordinal);
        Assert.Contains(settings.SettingsPath, vm.ProgramDetailsText, StringComparison.Ordinal);
        Assert.Contains("obsolete.saved.parameter", vm.ProgramDetailsText, StringComparison.Ordinal);
        Assert.Equal(0, tap.RunCount);
        Assert.Empty(await store.ListAsync());

        settings.AppSettings.PlanParameterOverrides.Clear();
        var reopened = CreateVm(tap, settingsStore: settings, store: store);
        reopened.UiScheduler = action => action();
        await reopened.ProgramSelection.RefreshProgramsCommand.ExecuteAsync();
        await ConfirmReadyAsync(reopened);
        await reopened.Run.RunCommand.ExecuteAsync();
        Assert.True(reopened.IsSelectedProgramReady);
        Assert.Equal(1, tap.RunCount);
    }

    [Fact]
    public async Task Scripted_run_persists_opening_mode_and_terminal_worker_evidence()
    {
        using var store = new FakeRunStore();
        var reached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        store.BeforeTerminalSave = () =>
        {
            _ = reached.TrySetResult();
            return release.Task;
        };
        var digest = new string('a', 64);
        var evidence = new RunSimulationEvidence("native-gpib", digest, "training-scenario");
        var tap = new FakeOpenTapSession
        {
            RunResponse = id => new OpenTapRunSummary
            {
                RunId = id,
                PlanName = "Training",
                Result = RunResult.Cancelled,
                Simulation = evidence,
            },
        };
        var vm = CreateVm(tap, store: store, settings: new AppSettings
        {
            UseMockVisa = true,
            NativeGpibSimulation = new("configured-script", digest),
        });
        vm.UiScheduler = action => action();
        await vm.ProgramSelection.RefreshProgramsCommand.ExecuteAsync();
        await ConfirmReadyAsync(vm);

        var run = vm.Run.RunCommand.ExecuteAsync();
        string? runId = null;
        try
        {
            await reached.Task.WaitAsync(TimeSpan.FromSeconds(5));
            runId = Assert.Single(await store.ListAsync()).RunId;
            var opening = Assert.IsType<TestRunRecord>(await store.LoadAsync(runId));
            Assert.True(opening.IsInProgress);
            Assert.Equal(new RunSimulationEvidence("native-gpib", digest), opening.Simulation);
            Assert.Equal([ReportKinds.Status], opening.RequestedReportKinds);
        }
        finally { _ = release.TrySetResult(); }

        await run.WaitAsync(TimeSpan.FromSeconds(5));
        var final = Assert.IsType<TestRunRecord>(await store.LoadAsync(runId!));
        Assert.False(final.IsInProgress);
        Assert.Equal(RunResult.Cancelled, final.Result);
        Assert.Equal(evidence, final.Simulation);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task Diagnostic_run_cannot_invalidate_or_renew_the_health_marker_or_contaminate_full_evidence(bool training, bool list)
    {
        using var store = new FakeRunStore();
        var root = Directory.CreateTempSubdirectory("admission-health-");
        try
        {
            var files = new FileStationHealthStore(root.FullName);
            IStationHealthStore health = training ? files.Training : files;
            const string profile = "calibration";
            var measurement = new StoredSample { MetricKey = StationHealthRecorder.OffsetMetric, CalibrationScalar = StationHealthRecorder.OffsetMetric, Unit = "V", Value = .05 };
            using (var prior = StationHealthRecorder.Begin(health, profile))
                await prior.CompleteAsync(SystemClock.Instance, "fixture", "prior", RunResult.Passed, [measurement]);
            Assert.Equal("prior", health.ReadForAdmission(profile)?.RunId);
            var tap = new FakeOpenTapSession(preloadSample: false) { SampleTreeFactory = DiagnosticTree };
            var settings = new AppSettings { IsEngineerDebugMode = true, UseMockVisa = training };
            var reports = new FakeReportService();
            var vm = CreateVm(tap, reports, settings: settings, store: store, stationHealthStore: files);
            vm.UiScheduler = action => action();
            vm.IsEngineerDebugMode = true;
            await vm.ProgramSelection.RefreshProgramsCommand.ExecuteAsync();
            var program = new ProgramItemViewModel
            {
                Id = "qualification",
                DisplayName = "Check",
                Path = SampleProgramFactory.EmbeddedName,
                ProgramKind = ProgramKinds.StationHealth,
                StationHealthProfileId = profile,
                LoadKind = ProgramLoadKind.FactorySample,
                ReportKinds = [ReportKinds.Certification, ReportKinds.Status],
                DefaultReportKind = ReportKinds.Certification,
            };
            vm.ProgramSelection.Programs.Add(program);
            vm.ProgramSelection.SelectedProgram = program;
            await ConfirmReadyAsync(vm, "SN-CAL");
            tap.Slots.Clear(); // The test response uses no instrument, even on the production-store path.
            var suite = tap.Tree.Single().Children[0];
            if (list)
            {
                vm.ApplySelectionFromInspect(suite.Children[0].Path);
                await vm.AddDiagnosticCommand.ExecuteAsync();
            }
            else
            {
                Assert.True(tap.TrySetStepEnabled(suite.Path, false));
            }

            string? markerDuringPreparation = null;
            store.AfterProvisionalSave = () => markerDuringPreparation = health.ReadForAdmission(profile)?.RunId;
            OpenTapRunSummary Response(string id, string name)
            {
                return new()
                {
                    RunId = id,
                    PlanName = "fixture",
                    StartedAt = DateTimeOffset.UtcNow,
                    CompletedAt = DateTimeOffset.UtcNow,
                    Result = RunResult.Passed,
                    Samples = [measurement],
                    Steps = [new StepResultRecord { StepId = name, StepType = "Fixture", StepPath = name, Passed = true }]
                };
            }

            tap.RunResponse = id => Response(id, "diagnostic");
            if (list) await vm.Run.RunDiagnosticsCommand.ExecuteAsync();
            else await vm.Run.RunCommand.ExecuteAsync();
            Assert.True(tap.RunCount == 1, vm.Status);
            Assert.Equal("prior", markerDuringPreparation);
            Assert.Equal("prior", health.ReadForAdmission(profile)?.RunId);
            var record = Assert.IsType<TestRunRecord>(await store.LoadAsync(vm.LastRunId!));
            Assert.True(record.IsDiagnosticSelection);
            Assert.Equal(ReportKinds.Status, Assert.Single(record.RequestedReportKinds));
            Assert.Equal("diagnostic", Assert.Single(record.Steps).StepPath);
            if (list) Assert.NotNull(record.Selection?.Roots);
            else Assert.True(tap.TrySetStepEnabled(suite.Path, true));
            store.AfterProvisionalSave = null;
            tap.RunResponse = id => Response(id, "production");
            await vm.Run.RunCommand.ExecuteAsync();
            var full = Assert.IsType<TestRunRecord>(await store.LoadAsync(vm.LastRunId!));
            Assert.Equal(RunExecutionScopes.FullSuite, full.ExecutionScope);
            Assert.Equal(full.RunId, health.ReadForAdmission(profile)?.RunId);
            Assert.Equal("production", Assert.Single(full.Steps).StepPath);
            Assert.Equal("production", Assert.Single(full.StepAttempts).StepPath);

            // A completed measurement can be followed by failure while retiring
            // the worker. Keep its own terminal evidence, never the prior ledger.
            var generated = reports.GenerateCount;
            tap.TerminalDeliveryFailure = new IOException("retirement failed");
            tap.RunResponse = id => Response(id, "interrupted");
            await vm.Run.RunCommand.ExecuteAsync();
            var interrupted = Assert.IsType<TestRunRecord>(await store.LoadAsync(vm.LastRunId!));
            Assert.Equal(RunResult.Error, interrupted.Result);
            Assert.Equal(RunResult.Passed, interrupted.WorkerDeliveryResult);
            Assert.Equal("interrupted", Assert.Single(interrupted.Steps).StepPath);
            Assert.Empty(interrupted.StepAttempts);
            Assert.Equal(.05, Assert.Single(interrupted.Samples).Value);
            Assert.Contains("retirement failed", interrupted.ErrorMessage);
            Assert.Null(health.ReadForAdmission(profile));
            Assert.Equal(generated, reports.GenerateCount);
            Assert.Empty(interrupted.Reports);
            Assert.Empty(interrupted.Attestations);
            Assert.Contains("Health qualification was not updated", vm.Status);
        }
        finally { root.Delete(recursive: true); }
    }

    [Theory]
    [InlineData(false, false, RunResult.Passed)]
    [InlineData(true, false, RunResult.Cancelled)]
    [InlineData(false, true, RunResult.Error)]
    public async Task Admitted_program_hashes_survive_source_changes_and_every_run_record(
        bool selected, bool throwDuringRun, RunResult expectedResult)
    {
        var directory = Directory.CreateTempSubdirectory("run-provenance-");
        try
        {
            var planPath = Path.Combine(directory.FullName, "program-identity.TapPlan");
            var sidecarPath = Path.ChangeExtension(planPath, ".program.json");
            await File.WriteAllTextAsync(planPath, "plan revision one");
            await File.WriteAllTextAsync(sidecarPath, """{"reportPlotPolicy":{"typedCap":8,"logFrequency":true}}""");
            var planSha256 = BenchProgramHandoff.Hash(await File.ReadAllBytesAsync(planPath));
            var sidecarSha256 = BenchProgramHandoff.Hash(await File.ReadAllBytesAsync(sidecarPath));
            using var store = new FakeRunStore();
            var reachedTerminalSave = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var releaseTerminalSave = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            store.BeforeTerminalSave = () =>
            {
                _ = reachedTerminalSave.TrySetResult();
                return releaseTerminalSave.Task;
            };
            var settings = new AppSettings { IsEngineerDebugMode = true, UseMockVisa = true, ReportLogFrequency = false };
            var expectedPolicy = new ReportPlotPolicy(true, 8, false, false);
            var sourcesChanged = false;
            void ChangeSources()
            {
                if (sourcesChanged) return;
                sourcesChanged = true;
                settings.ReportTypedPlotCap = 1;
                File.WriteAllText(planPath, "plan revision two");
                File.WriteAllText(sidecarPath, "{\"displayName\":\"revision two\"}");
            }
            var tap = new FakeOpenTapSession
            {
                CompletionResult = expectedResult,
                SummarySamplesFactory = (_, _) =>
                {
                    ChangeSources();
                    return [];
                }
            };
            if (throwDuringRun)
            {
                tap.RunResponse = _ =>
                {
                    ChangeSources();
                    throw new IOException("Worker failed after admission.");
                };
            }
            var vm = CreateVm(tap, settings: settings, store: store);
            vm.IsEngineerDebugMode = true;
            vm.UiScheduler = action => action();
            await vm.ProgramSelection.RefreshProgramsCommand.ExecuteAsync();
            vm.ProgramSelection.RequestPlanFilePath = _ => Task.FromResult<string?>(planPath);
            await vm.ProgramSelection.OpenPlanFileCommand.ExecuteAsync();
            await ConfirmReadyAsync(vm, "SN-PROVENANCE");
            var leaf = Flatten(vm.StepTree.Hierarchy).First(step => step.Children.Count == 0);
            vm.StepTree.SelectedStep = leaf;

            var run = selected
                ? vm.Run.RunSelectedCommand.ExecuteAsync()
                : vm.Run.RunCommand.ExecuteAsync();
            string? runId = null;
            try
            {
                await reachedTerminalSave.Task.WaitAsync(TimeSpan.FromSeconds(5));
                runId = Assert.Single(await store.ListAsync()).RunId;
                var provisional = Assert.IsType<TestRunRecord>(await store.LoadAsync(runId));
                Assert.True(provisional.IsInProgress);
                Assert.Equal(planSha256, provisional.PlanSha256);
                Assert.Equal(sidecarSha256, provisional.ProgramSidecarSha256);
                Assert.Equal(expectedPolicy, provisional.InitialPlotPolicy);
                Assert.Equal(selected ? RunExecutionScopes.SelectedStep : RunExecutionScopes.FullSuite,
                    provisional.ExecutionScope);
            }
            finally
            {
                _ = releaseTerminalSave.TrySetResult();
            }

            await run.WaitAsync(TimeSpan.FromSeconds(5));
            var terminal = Assert.IsType<TestRunRecord>(await store.LoadAsync(runId!));
            Assert.False(terminal.IsInProgress);
            Assert.Equal(expectedResult, terminal.Result);
            Assert.Equal(planSha256, terminal.PlanSha256);
            Assert.Equal(sidecarSha256, terminal.ProgramSidecarSha256);
            Assert.Equal(expectedPolicy, terminal.InitialPlotPolicy);
            Assert.Equal(selected ? RunExecutionScopes.SelectedStep : RunExecutionScopes.FullSuite,
                terminal.ExecutionScope);
            Assert.True(sourcesChanged);
            Assert.NotEqual(planSha256, BenchProgramHandoff.Hash(await File.ReadAllBytesAsync(planPath)));
            Assert.NotEqual(sidecarSha256, BenchProgramHandoff.Hash(await File.ReadAllBytesAsync(sidecarPath)));
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Scripted_run_automatically_renders_diagnostics_and_preserves_production_station_health(bool mapped)
    {
        using var store = new FakeRunStore();
        var health = new FakeStationHealthStore();
        var digest = new string('c', 64);
        var settings = new AppSettings
        {
            UseMockVisa = true,
            NativeGpibSimulation = mapped
                ? new() { Version = 2, Scenarios = [new("other", "other", new string('d', 64)), new("training", "training", digest)] }
                : new("script.json", digest)
        };
        using var reports = new TypstReportService(store, settings);
        var tap = new FakeOpenTapSession
        {
            RunResponse = id => new OpenTapRunSummary
            {
                RunId = id,
                PlanName = "Training bench",
                Result = RunResult.Passed,
                Simulation = new("native-gpib", digest, "training"),
                Samples =
                [
                    new() { MetricKey = StationHealthRecorder.OffsetMetric, Unit = "V", Value = 0.025 },
                    new() { MetricKey = StationHealthRecorder.AgeMetric, Unit = "h", Value = 1 },
                ],
            },
        };
        var vm = CreateVm(tap, reports, settings, store: store, stationHealthStore: health);
        vm.UiScheduler = action => action();
        await vm.ProgramSelection.RefreshProgramsCommand.ExecuteAsync();
        var program = new ProgramItemViewModel
        {
            Id = "training",
            DisplayName = "Training bench",
            Path = SampleProgramFactory.EmbeddedName,
            LoadKind = ProgramLoadKind.FactorySample,
            ProgramKind = ProgramKinds.StationHealth,
            ReportKinds = [ReportKinds.Status, ReportKinds.Certification],
            DefaultReportKind = ReportKinds.Certification,
        };
        vm.ProgramSelection.Programs.Add(program);
        vm.ProgramSelection.SelectedProgram = program;
        await ConfirmReadyAsync(vm);
        await vm.Run.RunCommand.ExecuteAsync();

        var runId = Assert.Single(await store.ListAsync()).RunId;
        var record = Assert.IsType<TestRunRecord>(await store.LoadAsync(runId));
        Assert.Equal("training", record.Simulation?.Scenario);
        Assert.Equal(ReportKinds.Status, record.DefaultReportKind);
        Assert.Equal(ReportKinds.Status, Assert.Single(record.Reports).Kind);
        Assert.True(File.Exists(record.Reports[0].PdfPath), vm.Status);
        Assert.Contains("Simulation", vm.Status, StringComparison.Ordinal);
        Assert.Empty(health.Written);
    }

    [Fact]
    public async Task Pause_is_available_during_execution_and_clears_before_terminal_evidence_is_saved()
    {
        using var store = new FakeRunStore();
        var terminalSave = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        store.BeforeTerminalSave = () =>
        {
            _ = terminalSave.TrySetResult();
            return release.Task;
        };
        var tap = new FakeOpenTapSession();
        var vm = CreateVm(tap, store: store);
        vm.UiScheduler = action => action();
        var pauseWasAvailable = false;
        tap.RunResponse = id =>
        {
            pauseWasAvailable = vm.Run.AllowsTransportPause;
            return new OpenTapRunSummary { RunId = id, PlanName = "Plan", Result = RunResult.Passed };
        };
        await vm.ProgramSelection.RefreshProgramsCommand.ExecuteAsync();
        await ConfirmReadyAsync(vm);

        var run = vm.Run.RunCommand.ExecuteAsync();
        try
        {
            await terminalSave.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.True(pauseWasAvailable);
            Assert.False(vm.Run.AllowsTransportPause);
        }
        finally { _ = release.TrySetResult(); }
        await run.WaitAsync(TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task Safety_stop_during_saved_parameter_replay_cancels_before_worker_execution()
    {
        using var store = new FakeRunStore();
        var tap = new FakeOpenTapSession();
        var settings = new AppSettings();
        var vm = CreateVm(tap, settings: settings, store: store);
        vm.UiScheduler = action => action();
        await vm.ProgramSelection.RefreshProgramsCommand.ExecuteAsync();
        await ConfirmReadyAsync(vm);
        settings.PlanParameterOverrides.Add(new PlanParameterOverride
        {
            PlanId = vm.ProgramSelection.SelectedProgram!.Id,
            MemberKey = "fixture:parameter",
            Value = "saved",
        });

        var overrideStarted = new TaskCompletionSource<CancellationToken>(TaskCreationOptions.RunContinuationsAsynchronously);
        tap.BeforeParameterOverride = token =>
        {
            _ = overrideStarted.TrySetResult(token);
            return Task.Delay(Timeout.InfiniteTimeSpan, token);
        };
        var run = vm.Run.RunCommand.ExecuteAsync();
        var token = await overrideStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(token.CanBeCanceled);
        vm.Run.Cancel();
        await run.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.True(token.IsCancellationRequested);
        Assert.Equal("Run cancelled.", vm.Status);
        Assert.Equal(0, tap.RunCount);
        Assert.Empty(await store.ListAsync());
    }

    [Fact]
    public async Task Safety_stop_during_station_preparation_cancels_before_creating_a_run_record()
    {
        using var store = new FakeRunStore();
        var stationStarted = new TaskCompletionSource<CancellationToken>(TaskCreationOptions.RunContinuationsAsynchronously);
        var tap = new FakeOpenTapSession
        {
            BeforeStationApply = token =>
            {
                _ = stationStarted.TrySetResult(token);
                return Task.Delay(Timeout.InfiniteTimeSpan, token);
            },
        };
        var vm = CreateVm(tap, store: store);
        vm.UiScheduler = action => action();
        await vm.ProgramSelection.RefreshProgramsCommand.ExecuteAsync();
        await ConfirmReadyAsync(vm);
        var run = vm.Run.RunCommand.ExecuteAsync();
        var token = await stationStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(token.CanBeCanceled);

        vm.Run.Cancel();
        await run.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(token.IsCancellationRequested);
        Assert.Equal("Run cancelled.", vm.Status);
        Assert.Equal(0, tap.RunCount);
        Assert.Empty(await store.ListAsync());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Saved_run_scope_matches_actual_full_or_selected_execution(bool selected)
    {
        using var store = new FakeRunStore();
        var vm = CreateVm(store: store);
        vm.UiScheduler = action => action();
        await vm.ProgramSelection.RefreshProgramsCommand.ExecuteAsync();
        await ConfirmReadyAsync(vm, "SN-SCOPE");
        var leaf = Flatten(vm.StepTree.Hierarchy).First(step => step.Children.Count == 0);
        vm.StepTree.SelectedStep = leaf;

        if (selected) await vm.Run.RunSelectedCommand.ExecuteAsync();
        else await vm.Run.RunCommand.ExecuteAsync();

        var record = Assert.IsType<TestRunRecord>(await store.LoadAsync(vm.LastRunId!));
        Assert.Equal(selected ? RunExecutionScopes.SelectedStep : RunExecutionScopes.FullSuite, record.ExecutionScope);
        Assert.Equal(selected ? leaf.Path : null, record.SelectedStepPath);
        var listed = Assert.Single(await store.ListAsync());
        Assert.Equal(record.ExecutionScopeText, listed.ExecutionScopeText);
    }

    [Theory]
    [InlineData("full", false, false, true)]
    [InlineData("full", true, false, false)]
    [InlineData("selected", true, false, true)]
    [InlineData("selected", true, true, false)]
    [InlineData("diagnostic", true, false, false)]
    public async Task Station_timeout_issue_blocks_only_runs_using_the_second_meter(
        string scope, bool enabled, bool shutdown, bool canRun)
    {
        var tap = new FakeOpenTapSession(preloadSample: false)
        {
            SampleTreeFactory = () =>
            {
                var tree = DiagnosticTree();
                var second = tree.Children[1];
                second.Enabled = enabled;
                second.Children[0] = new OpenTapStepNode
                {
                    Id = "meter-b",
                    Name = "Identity",
                    Path = second.Path + "/Identity",
                    Guard = DiagnosticGuard.IfEnabled,
                    IsSafeShutdown = shutdown,
                };
                return tree;
            },
        };
        const string conflict = "Station and plan explicitly disagree about I/O timeout.";
        tap.Slots.Add(new()
        {
            Name = "Meter B",
            TypeName = "DMM",
            RoleHint = "dmm",
            ResourceName = "GPIB235::1::INSTR",
            ConfigurationIssue = conflict,
            StationIssueStepIds = ["meter-b"],
        });
        using var store = new FakeRunStore();
        var vm = CreateVm(tap, settings: new AppSettings { IsEngineerDebugMode = true, UseMockVisa = true }, store: store);
        vm.UiScheduler = action => action();
        await vm.ProgramSelection.RefreshProgramsCommand.ExecuteAsync();
        await ConfirmReadyAsync(vm);
        vm.ApplySelectionFromInspect(tap.Tree[0].Children[0].Children[0].Path);
        if (scope == "diagnostic")
        {
            await vm.AddDiagnosticCommand.ExecuteAsync();
            await vm.Run.RunDiagnosticsCommand.ExecuteAsync();
        }
        else if (scope == "selected")
        {
            await vm.Run.RunSelectedCommand.ExecuteAsync();
        }
        else
        {
            await vm.Run.RunCommand.ExecuteAsync();
        }

        Assert.Equal(canRun ? 1 : 0, tap.RunCount + tap.SelectionRunCount);
        Assert.Equal(conflict, Assert.Single(tap.Slots).ConfigurationIssue);
        if (!canRun)
        {
            Assert.Contains(conflict, vm.Status, StringComparison.Ordinal);
            Assert.Null(tap.LastStation);
            Assert.Empty(await store.ListAsync());
        }
    }

    public sealed class ReadOnlyAddress : global::OpenTap.Instrument
    {
        public string VisaAddress => "MOCK::RAW";
        public string ResourceName { get; set; } = "MOCK::SECONDARY";
        public override void Open() => throw new InvalidOperationException("No I/O expected.");
    }

    public sealed class ReadOnlyAddressStep : global::OpenTap.TestStep
    {
        public ReadOnlyAddress Resource { get; set; } = null!;
        public override void Run() => throw new InvalidOperationException("No dispatch expected.");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Read_only_resource_refuses_overlay_without_changing_mask_or_acquisition(bool runSelected)
    {
        var settings = new AppSettings { UseMockVisa = true, IsEngineerDebugMode = true };
        var host = new OpenTapSession(settings);
        var plan = SampleProgramFactory.Create();
        var instrument = new ReadOnlyAddress { Name = "split" };
        plan.ChildTestSteps[0].ChildTestSteps.Add(new ReadOnlyAddressStep { Name = "Read only", Resource = instrument });
        _ = typeof(OpenTapSession).GetMethod("BindPlan", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
            .Invoke(host, [plan, SampleProgramFactory.EmbeddedName, "Sample Hardware Suite", null, null]);
        var runs = new FakeOpenTapSession();
        using var store = new FakeRunStore();
        var vm = new RunTestViewModel(host, runs, host, new OperatorSession(), new FakeRunControl(),
            new FakeReportService(), store, settings)
        { IsEngineerDebugMode = true, UiScheduler = action => action() };
        await vm.ProgramSelection.RefreshProgramsCommand.ExecuteAsync();
        await ConfirmReadyAsync(vm);
        var slot = host.InstrumentSlots.Single(item => item.Name == "split");
        var leaf = Flatten(vm.StepTree.Hierarchy).Single(step => step.Id == SampleProgramFactory.AcquireStepId.ToString());
        vm.StepTree.SelectedStep = leaf;
        vm.StationOverrides.DebugSlotName = slot.Name;
        vm.StationOverrides.DebugResource = "MOCK::OVERRIDE";
        vm.StationOverrides.DebugStepEnabled = false;
        vm.StationOverrides.DebugSampleCount = 617;
        var key = OpenTapParameterInfo.FormatStepMemberKey(leaf.Id, "SampleCount");
        Assert.True(host.TryGetParameter(key, out var before));
        if (runSelected) await vm.Run.RunSelectedCommand.ExecuteAsync();
        else vm.StationOverrides.ApplyDebugPatch();

        Assert.Equal("MOCK::RAW", host.InstrumentSlots.Single(item => item.Name == "split").ResourceName);
        Assert.Contains("resource", vm.Status, StringComparison.OrdinalIgnoreCase);
        Assert.Equal("MOCK::SECONDARY", instrument.ResourceName);
        Assert.True(leaf.Enabled && leaf.Node.Enabled);
        Assert.True(host.TryGetParameter(key, out var after));
        Assert.Equal(before, after);
        Assert.Equal(0, runs.SelectionRunCount);
        Assert.Empty(await store.ListAsync());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task Failed_overlay_restore_requires_a_fresh_load_before_either_run(bool runSelected)
        => CheckOverlayRecoveryAsync(runSelected, restoreFailed: true);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task Even_a_restored_mask_needs_reload_after_an_unconfirmed_slot_write(bool runSelected)
        => CheckOverlayRecoveryAsync(runSelected, restoreFailed: false);

    private static async Task CheckOverlayRecoveryAsync(bool runSelected, bool restoreFailed)
    {
        var openTap = new FakeOpenTapSession { RejectSlotEdit = true, RejectStepRestore = restoreFailed };
        var settings = new AppSettings { IsEngineerDebugMode = true, UseMockVisa = true };
        var vm = CreateVm(openTap, settings: settings);
        vm.IsEngineerDebugMode = true;
        await vm.ProgramSelection.RefreshProgramsCommand.ExecuteAsync();
        await ConfirmReadyAsync(vm, "SN-DEBUG-RESTORE");
        var leaf = Flatten(vm.StepTree.Hierarchy).First(node => node.Name.Contains("Acquire", StringComparison.OrdinalIgnoreCase));
        vm.StepTree.SelectedStep = leaf;
        vm.StationOverrides.DebugSlotName = openTap.InstrumentSlots[0].Name;
        vm.StationOverrides.DebugResource = "MOCK::REFUSED";
        vm.StationOverrides.DebugStepEnabled = false;
        if (runSelected) await vm.Run.RunSelectedCommand.ExecuteAsync();
        else vm.StationOverrides.ApplyDebugPatch();

        Assert.Equal(!restoreFailed, OpenTapStepNode.Resolve(openTap.StepTree, leaf.Path)!.Enabled);
        openTap.RejectSlotEdit = openTap.RejectStepRestore = false;
        vm.StationOverrides.DebugSlotName = null;
        await vm.Run.RunCommand.ExecuteAsync();
        await vm.Run.RunSelectedCommand.ExecuteAsync();
        Assert.Equal(0, openTap.RunCount);
        Assert.Equal(0, openTap.SelectionRunCount);
        Assert.Null(openTap.LastStation);
        Assert.False(vm.IsSelectedProgramReady);
        Assert.Contains("Reload the plan", vm.ProgramAvailabilityMessage);

        openTap.ThrowOnLoad = true;
        await vm.ProgramSelection.RefreshProgramsCommand.ExecuteAsync();
        Assert.False(vm.IsSelectedProgramReady);
        Assert.Equal(!restoreFailed, OpenTapStepNode.Resolve(openTap.StepTree, leaf.Path)!.Enabled);
        openTap.ThrowOnLoad = false;
        await vm.ProgramSelection.RefreshProgramsCommand.ExecuteAsync();
        Assert.True(vm.IsSelectedProgramReady);
        Assert.True(OpenTapStepNode.Resolve(openTap.StepTree, leaf.Path)!.Enabled);
        await ConfirmReadyAsync(vm, "SN-DEBUG-RESTORED");
        await vm.Run.RunCommand.ExecuteAsync();
        Assert.Equal(1, openTap.RunCount);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Reused_step_path_cannot_retarget_run_selected_with_or_without_a_slot(bool explicitSlot)
    {
        var openTap = new FakeOpenTapSession();
        var settings = new AppSettings { IsEngineerDebugMode = true, UseMockVisa = true };
        var vm = CreateVm(openTap, settings: settings);
        vm.IsEngineerDebugMode = true;
        await vm.ProgramSelection.RefreshProgramsCommand.ExecuteAsync();
        await ConfirmReadyAsync(vm, "SN-DEBUG-RENAME");
        var leaf = Flatten(vm.StepTree.Hierarchy).First(node => node.Name.Contains("Acquire", StringComparison.OrdinalIgnoreCase));
        vm.StepTree.SelectedStep = leaf;
        vm.StationOverrides.DebugSlotName = explicitSlot ? openTap.InstrumentSlots[0].Name : null;
        openTap.Tree.Clear();
        openTap.Tree.Add(new OpenTapStepNode { Id = "new-owner", Name = leaf.Name, Path = leaf.Path });

        await vm.Run.RunSelectedCommand.ExecuteAsync();

        Assert.Equal(0, openTap.SelectionRunCount);
        Assert.Null(openTap.LastStepEnabledPatch);
        Assert.Null(openTap.LastStation);
        Assert.Contains("changed", vm.Status, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData("step")]
    [InlineData("resource")]
    [InlineData("restore")]
    [InlineData("missing")]
    public async Task Rejected_debug_overlay_blocks_run_before_station_preparation(string denial)
    {
        var openTap = new FakeOpenTapSession();
        var settings = new AppSettings { IsEngineerDebugMode = true, UseMockVisa = true };
        var vm = CreateVm(openTap, settings: settings);
        vm.IsEngineerDebugMode = true;
        await vm.ProgramSelection.RefreshProgramsCommand.ExecuteAsync();
        await ConfirmReadyAsync(vm, "SN-DEBUG-REFUSED");
        var leaf = Flatten(vm.StepTree.Hierarchy).First(node => node.Name.Contains("Acquire", StringComparison.OrdinalIgnoreCase));
        vm.StepTree.SelectedStep = leaf;
        var slot = openTap.InstrumentSlots[0];
        var original = slot.ResourceName;
        vm.StationOverrides.DebugSlotName = denial == "missing" ? "NO SUCH SLOT" : slot.Name;
        vm.StationOverrides.DebugResource = "MOCK::REFUSED";
        vm.StationOverrides.DebugStepEnabled = false;
        openTap.RejectStepEdit = denial == "step";
        openTap.RejectSlotEdit = denial is "resource" or "restore";
        openTap.RejectStepRestore = denial == "restore";

        await vm.Run.RunSelectedCommand.ExecuteAsync();

        Assert.Equal(0, openTap.SelectionRunCount);
        Assert.Equal(0, openTap.RunCount);
        Assert.Null(openTap.LastStation);
        Assert.Null(openTap.LastAcquirePatch);
        Assert.Null(openTap.LastThresholdPatch);
        Assert.True(leaf.Enabled);
        Assert.Equal(original, openTap.InstrumentSlots[0].ResourceName);
        if (denial == "resource") Assert.Equal((leaf.Path, true), openTap.LastStepEnabledPatch);
        if (denial == "restore") Assert.Contains("Reload the plan", vm.BannerMessage);
        Assert.True(vm.HasBanner);
        Assert.Contains("overlay", vm.BannerMessage, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData(true, "MockDmmInstrument", "TCPIP0::192.0.2.2::INSTR", "MOCK::selected-debug", "MOCK::saved-A")]
    [InlineData(false, "ScpiInstrument", "MOCK::saved-conflict", "TCPIP0::192.0.2.2::INSTR", "TCPIP0::192.0.2.1::INSTR")]
    public async Task Engineer_debug_selected_run_prepares_all_overlay_controls_and_only_explicit_slot(
        bool useMockVisa, string typeName, string savedSelectedResource, string debugResource, string savedOtherResource)
    {
        var openTap = new FakeOpenTapSession();
        var settings = new AppSettings { IsEngineerDebugMode = true, UseMockVisa = useMockVisa };
        var vm = CreateVm(openTap, settings: settings);
        vm.IsEngineerDebugMode = true;
        await vm.ProgramSelection.RefreshProgramsCommand.ExecuteAsync();
        await ConfirmReadyAsync(vm, "SN-DEBUG-SELECTED");
        openTap.Slots.Clear();
        openTap.Slots.Add(new OpenTapInstrumentSlot { Name = "DMM-A", TypeName = typeName, RoleHint = "dmm", ResourceName = "MOCK::A" });
        openTap.Slots.Add(new OpenTapInstrumentSlot { Name = "DMM-B", TypeName = typeName, RoleHint = "dmm", ResourceName = "MOCK::B" });
        var leaf = Flatten(vm.StepTree.Hierarchy).First(node => node.Name.Contains("Acquire", StringComparison.OrdinalIgnoreCase));
        vm.StepTree.SelectedStep = leaf;
        vm.StationOverrides.DebugSlotName = "DMM-B";
        vm.StationOverrides.DebugResource = debugResource;
        var planId = vm.ProgramSelection.SelectedProgram!.Id;
        settings.PlanSlotOverrides.Add(new PlanSlotOverride { PlanId = planId, SlotName = "DMM-B", Resource = savedSelectedResource });
        settings.PlanSlotOverrides.Add(new PlanSlotOverride { PlanId = planId, SlotName = "DMM-A", Resource = savedOtherResource });
        vm.StationOverrides.DebugStepEnabled = true;
        vm.StationOverrides.DebugSampleCount = 7;
        vm.StationOverrides.DebugIntervalMs = 3;
        vm.StationOverrides.DebugThreshold = 1.5;

        await vm.Run.RunSelectedCommand.ExecuteAsync();

        Assert.Equal(1, openTap.SelectionRunCount);
        Assert.Equal((leaf.Path, true), openTap.LastStepEnabledPatch);
        Assert.Equal((leaf.Path, 7, 3), openTap.LastAcquirePatch);
        Assert.Null(openTap.LastThresholdPatch); // The acquisition step does not own a mean threshold.
        Assert.Equal(savedOtherResource, openTap.Slots.Single(slot => slot.Name == "DMM-A").ResourceName);
        Assert.Equal(debugResource, openTap.Slots.Single(slot => slot.Name == "DMM-B").ResourceName);
        Assert.Equal(savedOtherResource, openTap.LastStation!.SlotToResource["DMM-A"]);
        Assert.Equal(debugResource, openTap.LastStation.SlotToResource["DMM-B"]);
        Assert.Equal(savedSelectedResource, settings.PlanSlotOverrides.Single(slot => slot.SlotName == "DMM-B").Resource);
    }

    [Fact]
    public async Task Run_selected_refuses_entire_program_root()
    {
        var openTap = new FakeOpenTapSession();
        var vm = CreateVm(openTap);
        await vm.ProgramSelection.RefreshProgramsCommand.ExecuteAsync();
        await ConfirmReadyAsync(vm, "SN-ROOT");
        vm.StepTree.SelectedStep = vm.StepTree.Hierarchy[0];
        Assert.False(vm.CanStartRunSelected);
        Assert.Contains("entire program", vm.CanStartRunSelectedTip, StringComparison.OrdinalIgnoreCase);
        await vm.Run.RunSelectedCommand.ExecuteAsync();
        Assert.Equal(0, openTap.SelectionRunCount);
        Assert.Contains("entire program", vm.Status, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Run_selected_refuses_a_step_hidden_by_search()
    {
        var openTap = new FakeOpenTapSession();
        var vm = CreateVm(openTap);
        await vm.ProgramSelection.RefreshProgramsCommand.ExecuteAsync();
        await ConfirmReadyAsync(vm, "SN-HIDDEN");
        var leaf = Flatten(vm.StepTree.Hierarchy).First(s => s.Children.Count == 0);
        vm.StepTree.SelectedStep = leaf;
        vm.StepTree.StepSearchText = "zzz-no-match";
        Assert.False(vm.StepTree.IsSelectedStepVisible());
        Assert.False(vm.CanStartRunSelected);
        Assert.Contains("visible", vm.CanStartRunSelectedTip, StringComparison.OrdinalIgnoreCase);

        await vm.Run.RunSelectedCommand.ExecuteAsync();

        Assert.Equal(0, openTap.SelectionRunCount);
        Assert.Contains("visible", vm.Status, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Run_selected_refuses_a_step_hidden_by_status_filter()
    {
        var openTap = new FakeOpenTapSession();
        var vm = CreateVm(openTap);
        await vm.ProgramSelection.RefreshProgramsCommand.ExecuteAsync();
        await ConfirmReadyAsync(vm, "SN-FILTER-HIDE");
        var leaf = Flatten(vm.StepTree.Hierarchy).First(s => s.Children.Count == 0);
        vm.StepTree.SelectedStep = leaf;
        vm.StepTree.StepStatusFilter = StepStatusFilter.Fail;
        Assert.False(vm.StepTree.IsSelectedStepVisible());

        await vm.Run.RunSelectedCommand.ExecuteAsync();

        Assert.Equal(0, openTap.SelectionRunCount);
        Assert.Contains("visible", vm.Status, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Run_selected_refuses_an_empty_selection()
    {
        var openTap = new FakeOpenTapSession();
        var vm = CreateVm(openTap);
        await vm.ProgramSelection.RefreshProgramsCommand.ExecuteAsync();
        await ConfirmReadyAsync(vm, "SN-EMPTY");
        vm.StepTree.SelectedStep = null;

        await vm.Run.RunSelectedCommand.ExecuteAsync();

        Assert.Equal(0, openTap.SelectionRunCount);
        Assert.Contains("visible", vm.Status, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Run_selected_refuses_a_step_hidden_by_another_stage()
    {
        var openTap = new FakeOpenTapSession();
        var vm = CreateVm(openTap);
        await vm.ProgramSelection.RefreshProgramsCommand.ExecuteAsync();
        await ConfirmReadyAsync(vm, "SN-STAGE-HIDE");
        var identity = vm.StepTree.Stages.First(s => s.DisplayName == "Identity");
        vm.StepTree.SelectedStage = identity;
        var identityLeaf = vm.StepTree.StepRows[0];
        var other = vm.StepTree.Stages.First(s => s.Step is not null && s.DisplayName != "Identity");
        vm.StepTree.SelectedStage = other;
        vm.StepTree.SelectedStep = identityLeaf;
        Assert.False(vm.StepTree.IsSelectedStepVisible());

        var header = vm.StepTree.StepListItems.First(i => i.IsHeader && i.Step is not null);
        vm.StepTree.SelectedStepListItem = header;
        Assert.Equal(identityLeaf.Path, vm.StepTree.SelectedStep?.Path);
        Assert.False(vm.CanStartRunSelected);

        await vm.Run.RunSelectedCommand.ExecuteAsync();

        Assert.Equal(0, openTap.SelectionRunCount);
        Assert.Contains("visible", vm.Status, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Failed_run_selected_keeps_the_step_that_ran()
    {
        var openTap = new FakeOpenTapSession { CompletionResult = RunResult.Failed };
        var vm = CreateVm(openTap);
        vm.UiScheduler = action => action();
        await vm.ProgramSelection.RefreshProgramsCommand.ExecuteAsync();
        await ConfirmReadyAsync(vm, "SN-SEL-FAIL");
        var leaf = Flatten(vm.StepTree.Hierarchy).Last(s => s.Children.Count == 0);
        vm.StepTree.SelectedStep = leaf;

        await vm.Run.RunSelectedCommand.ExecuteAsync();

        Assert.Equal(1, openTap.SelectionRunCount);
        Assert.Equal(leaf.Path, vm.StepTree.SelectedStep?.Path);
        Assert.False(vm.StepTree.IsFilteredToFail);
    }

    [Fact]
    public async Task Full_run_updates_hierarchy_status_from_summary()
    {
        var openTap = new FakeOpenTapSession();
        var vm = CreateVm(openTap);
        vm.UiScheduler = action => action();
        await vm.ProgramSelection.RefreshProgramsCommand.ExecuteAsync();
        await ConfirmReadyAsync(vm, "SN-STATUS");
        await vm.Run.RunCommand.ExecuteAsync();

        var leaf = Flatten(vm.StepTree.Hierarchy).First(s => s.Children.Count == 0);
        Assert.NotEqual("Pending", leaf.StatusText);
        Assert.Equal("Pass", leaf.StatusText);
        Assert.Contains(vm.StepDetail.DetailKeyValues, line => line.Contains("Status:", StringComparison.Ordinal)
            && !line.Contains("Pending", StringComparison.Ordinal));
        var stageWithStep = vm.StepTree.Stages.FirstOrDefault(s => s.Step is not null);
        Assert.NotNull(stageWithStep);
        Assert.NotEqual("Pending", stageWithStep.StatusText);
    }

    [Fact]
    public async Task Run_selected_twice_keeps_hierarchy_instances_and_count()
    {
        var openTap = new FakeOpenTapSession();
        var vm = CreateVm(openTap);
        vm.UiScheduler = action => action();
        await vm.ProgramSelection.RefreshProgramsCommand.ExecuteAsync();
        await ConfirmReadyAsync(vm, "SN-STABLE");
        var leaf = Flatten(vm.StepTree.Hierarchy).First(s => s.Children.Count == 0);
        vm.StepTree.SelectedStep = leaf;
        var rootBefore = vm.StepTree.Hierarchy[0];
        var hierarchyCount = vm.StepTree.Hierarchy.Count;
        var fullCount = Flatten(vm.StepTree.Hierarchy).Count();

        await vm.Run.RunSelectedCommand.ExecuteAsync();
        await vm.Run.RunSelectedCommand.ExecuteAsync();

        Assert.Equal(2, openTap.SelectionRunCount);
        Assert.Equal(leaf.Path, openTap.LastSelectionPath);
        Assert.Equal(hierarchyCount, vm.StepTree.Hierarchy.Count);
        Assert.Equal(fullCount, Flatten(vm.StepTree.Hierarchy).Count());
        Assert.Same(rootBefore, vm.StepTree.Hierarchy[0]);
        Assert.Equal(leaf.Path, vm.StepTree.SelectedStep?.Path);
    }

    [Theory]
    [InlineData("Analyze", "mean=1.0000")]
    [InlineData("Identity", "Keysight,34461A,MY0000,1.0")]
    [InlineData("Operator prompt noted", "Adjust the fixture")]
    public async Task Table_details_do_not_replace_a_steps_execution_state(string label, string detail)
    {
        var vm = CreateVm();
        vm.UiScheduler = action => action();
        await vm.ProgramSelection.RefreshProgramsCommand.ExecuteAsync();
        await ConfirmReadyAsync(vm);
        var tree = vm.StepTree;
        tree.StartFullRun();
        tree.SyncFromNodes();
        var leaves = Flatten(tree.Hierarchy).Where(step => step.Children.Count == 0).Take(2).ToArray();
        var queued = new Queue<Action>();
        vm.UiScheduler = queued.Enqueue;
        foreach (var step in leaves)
        {
            var live = step == leaves[0];
            vm.IngestProgress(new() { StepId = step.Id, StepName = step.Name, Message = "Step",
                StatusText = live ? "Running" : "Pass", Verdict = live ? "NotSet" : "Pass" });
            vm.IngestProgress(new() { StepId = step.Id, StepName = step.Name, Message = detail,
                StatusText = label, KeyValue = detail });
        }
        queued.Dequeue()();
        Assert.All(leaves, step => Assert.Equal(detail, step.KeyValue));
        Assert.Equal(["Running", "Pass"], leaves.Select(step => step.ChipText));

        tree.ApplyStepResults([], RunResult.Error);
        tree.SyncFromNodes();
        Assert.Equal(["Pending", "Pass"], leaves.Select(step => step.ChipText));
        Assert.True(string.IsNullOrEmpty(leaves[0].KeyValue));
        Assert.Equal(detail, leaves[1].KeyValue);
        Assert.Equal("Error", Assert.Single(tree.Stages, stage => stage.Step is null).ChipText);
    }

    [Fact]
    public async Task Throttled_progress_keeps_each_steps_value_and_verdict_with_its_producer()
    {
        var vm = CreateVm();
        vm.UiScheduler = action => action();
        await vm.ProgramSelection.RefreshProgramsCommand.ExecuteAsync();
        await ConfirmReadyAsync(vm);
        var leaves = Flatten(vm.StepTree.Hierarchy).Where(step => step.Children.Count == 0).Take(3).ToArray();
        Assert.Equal(3, leaves.Length);
        var scheduled = new Queue<Action>();
        vm.UiScheduler = scheduled.Enqueue;
        vm.IngestProgress(new OpenTapProgress { Message = "Progress", StepPath = leaves[0].Path, KeyValue = "Keysight 1.25 V", Verdict = "Pass", StatusText = "Completed" });
        vm.IngestProgress(new OpenTapProgress { Message = "Progress", StepPath = leaves[1].Path, StatusText = "Running" });
        vm.IngestProgress(new OpenTapProgress { Message = "Progress", StepPath = leaves[1].Path, KeyValue = "Tektronix 1000000 Hz", Verdict = "Fail", StatusText = "Completed" });
        vm.IngestProgress(new OpenTapProgress { Message = "Progress", StepPath = leaves[2].Path, StatusText = "Running" });
        _ = Assert.Single(scheduled);
        scheduled.Dequeue()();
        Assert.Equal("Keysight 1.25 V", leaves[0].KeyValue);
        Assert.Equal("Pass", leaves[0].Verdict);
        Assert.Equal("Tektronix 1000000 Hz", leaves[1].KeyValue);
        Assert.Equal("Fail", leaves[1].Verdict);
        Assert.True(string.IsNullOrEmpty(leaves[2].KeyValue));
        Assert.NotEqual("Fail", leaves[2].Verdict);
        Assert.Equal("Running", leaves[2].StatusText);
    }

    [Fact]
    public void A_live_reading_updates_the_prompt_without_redrawing_the_run()
    {
        var session = new FakeOpenTapSession();
        var vm = CreateVm(session);
        vm.UiScheduler = action => action();
        var request = OperatorInteractionRequest.ConfirmOnly("Adjust") with
        {
            Readout = new("Meter", "V") { LimitLow = 0, LimitHigh = 9, Format = "F1", RequireInRange = true },
        };
        session.BeginInteraction(request);
        vm.IngestProgress(new() { Message = "Adjust", AwaitingOperator = true, InteractionRequest = request, OverallPercent = 40 });
        var drawn = vm.PlotUiFlushCount;
        vm.Status = "Review the latest in-range reading before continuing.";
        for (var i = 1; i <= 8; i++)
        {
            var update = request with { ReadoutSequence = i, Readout = request.Readout with { Value = i } };
            Assert.True(session.UpdateReadout(update));
            vm.IngestProgress(new() { Message = "readout", IsInteractionUpdate = true, AwaitingOperator = true, InteractionRequest = update });
            Assert.Equal($"{i}.0 V", vm.Interaction.ReadoutGauge!.Value);
        }
        Assert.Equal(drawn, vm.PlotUiFlushCount);
        // The refusal stays readable, and a reading says nothing about progress.
        Assert.StartsWith("Review", vm.Status, StringComparison.Ordinal);
        Assert.Equal(40, vm.OverallPercent);

        // Anything else in the same frame still draws.
        vm.IngestProgress(new() { Message = "Step", StepName = "Rail", StatusText = "Running", OverallPercent = 60 });
        Assert.True(vm.PlotUiFlushCount > drawn);
        Assert.Equal(60, vm.OverallPercent);
    }

    [Fact]
    public async Task Guarded_readout_rejects_unseen_and_racing_samples_without_losing_entries()
    {
        var session = new FakeOpenTapSession();
        var vm = CreateVm(session);
        vm.UiScheduler = action => action();
        var request = OperatorInteractionRequest.ConfirmOnly("Adjust") with
        {
            Readout = new("Meter", "V") { Target = 1, LimitLow = 0.995, LimitHigh = 1.005, Format = "F3", RequireInRange = true },
            Fields = [new() { Id = "jumper", Label = "Jumper", Choices = ["In", "Out"], Required = true }],
        };
        void Publish(long sequence, double value)
        {
            Assert.True(session.UpdateReadout(request with { ReadoutSequence = sequence, Readout = request.Readout with { Value = value } }));
        }

        session.BeginInteraction(request);
        vm.RevealWaitingOperatorRequest();
        Assert.False(vm.Interaction.ReadoutReady);
        Assert.Contains("unavailable", vm.Interaction.ReadoutText, StringComparison.Ordinal);
        var field = Assert.Single(vm.Interaction.InteractionFields);
        field.RadioChoices[1].Selected = true;
        Publish(1, 1.005);
        await vm.ContinueOperatorAttentionAsync();
        Assert.Null(session.LastInteractionResponse);
        Assert.Contains("Review", vm.Interaction.InteractionValidationError, StringComparison.Ordinal);
        Assert.True(vm.Interaction.ReadoutReady);
        Assert.Contains("Target 1.000 V", vm.Interaction.ReadoutText, StringComparison.Ordinal);
        Assert.Equal("1.005 V", vm.Interaction.ReadoutGauge!.Value);
        Assert.Equal("0.995 V", vm.Interaction.ReadoutGauge.Lower);

        session.AcknowledgeOperatorResponse = submitted =>
        {
            Assert.Equal(1, submitted.ReadoutSequence);
            Publish(2, 1.0050001);
            return Task.FromResult(true);
        };
        await vm.ContinueOperatorAttentionAsync();
        Assert.True(vm.Interaction.IsAwaitingOperator);
        Assert.False(vm.Interaction.ReadoutReady);
        Assert.NotEqual(vm.Interaction.ReadoutGauge!.Upper, vm.Interaction.ReadoutGauge.Value);
        Assert.Contains("Out of range", vm.Interaction.ReadoutText, StringComparison.Ordinal);
        Assert.Same(field, Assert.Single(vm.Interaction.InteractionFields));
        Assert.True(field.RadioChoices[1].Selected);
        Assert.Null(session.LastInteractionResponse);
        Publish(3, 0.995);
        vm.RevealWaitingOperatorRequest();
        session.AcknowledgeOperatorResponse = _ => Task.FromResult(false);
        await vm.ContinueOperatorAttentionAsync();
        Assert.False(vm.Interaction.ReadoutReady);
        Assert.Null(vm.Interaction.ReadoutGauge);
        session.AcknowledgeOperatorResponse = null;
        Publish(4, 0.995);
        vm.RevealWaitingOperatorRequest();
        await vm.ContinueOperatorAttentionAsync();
        Assert.Equal(4, session.LastInteractionResponse!.ReadoutSequence);
        Assert.Equal("Out", session.LastInteractionResponse.Values["jumper"]);
        Assert.False(vm.Interaction.IsAwaitingOperator);
        Assert.Null(vm.Interaction.ReadoutGauge);
    }

    [Fact]
    public async Task Footer_and_automation_reveal_safety_but_only_the_card_acknowledges_it()
    {
        var session = new FakeOpenTapSession();
        var vm = CreateVm(session);
        vm.UiScheduler = action => action();
        var request = OperatorInteractionRequest.ConfirmOnly("Connect leads") with { Severity = OperatorPromptSeverity.Safety };
        session.BeginInteraction(request);
        vm.ContinueOperatorAttention();
        await vm.ContinueOperatorAttentionAsync();
        Assert.True(vm.Interaction.RequiresDeliberateConfirmation);
        Assert.Null(session.LastInteractionResponse);
        Assert.True(vm.Interaction.IsAwaitingOperator);
        await vm.ContinueOperatorCommand.ExecuteAsync();
        Assert.Equal(request.Id, session.LastInteractionResponse?.RequestId);
        Assert.False(vm.Interaction.IsAwaitingOperator);
        Assert.False(vm.Interaction.RequiresDeliberateConfirmation);
    }

    [Fact]
    public async Task Running_wait_offers_only_a_deliberate_skip_and_closes_when_the_host_reports_it_elapsed()
    {
        var session = new FakeOpenTapSession();
        var vm = CreateVm(session);
        vm.UiScheduler = action => action();
        var wait = OperatorInteractionRequest.ForWait("Settle", "Settle", 90, canSkip: false, running: true);
        session.BeginInteraction(wait);
        vm.RevealWaitingOperatorRequest();
        Assert.True(vm.Interaction.IsWaitRunning);
        Assert.False(vm.Interaction.CanSkipWait);
        Assert.Equal("1:30 remaining", vm.Interaction.WaitRemainingText);
        vm.Interaction.Apply(wait with { Readout = new("Time remaining", "s", 45), ReadoutSequence = 1 }, null);
        Assert.Equal("0:45 remaining", vm.Interaction.WaitRemainingText);
        Assert.Equal(50, vm.Interaction.WaitPercent);

        await vm.ContinueOperatorCommand.ExecuteAsync();
        await vm.SkipWaitCommand.ExecuteAsync();
        await vm.ContinueOperatorAttentionAsync();
        Assert.Null(session.LastInteractionResponse);
        Assert.True(vm.Interaction.IsAwaitingOperator);

        vm.IngestProgress(new OpenTapProgress { Message = string.Empty, ClosedInteractionId = "earlier-wait" });
        Assert.True(vm.Interaction.IsAwaitingOperator);
        vm.IngestProgress(session.CloseWait(wait));
        Assert.False(vm.Interaction.IsAwaitingOperator);
        Assert.Null(vm.Interaction.WaitRemainingText);
        session.Abort();
    }

    [Fact]
    public void Close_of_a_covered_wait_keeps_the_status_of_the_open_one()
    {
        var session = new FakeOpenTapSession();
        var control = new FakeRunControl();
        using var cancellation = new CancellationTokenSource();
        control.AttachRun(cancellation);
        var vm = CreateVm(session, runControl: control);
        vm.UiScheduler = action => action();
        vm.IsRunning = true;
        var open = OperatorInteractionRequest.ForWait("Soak", "Soak", 90, canSkip: false, running: true, WaitPausePolicy.AfterWait) with { ProducerStepName = "Soak" };
        session.BeginInteraction(open);
        vm.RevealWaitingOperatorRequest();
        control.Pause();
        vm.Status = "Waiting — Soak";

        vm.IngestProgress(new OpenTapProgress { Message = string.Empty, ClosedInteractionId = "covered-wait" });
        Assert.Equal((true, "Waiting — Soak"), (vm.Interaction.IsAwaitingOperator, vm.Status));

        vm.IngestProgress(session.CloseWait(open));
        Assert.Equal((false, "Paused. Select Resume to continue."), (vm.Interaction.IsAwaitingOperator, vm.Status));
        session.Abort();
    }

    [Theory]
    [InlineData(WaitPausePolicy.AfterWait, "Pause after wait", "Don't pause", "The program will pause when this wait ends.")]
    [InlineData(WaitPausePolicy.FreezeCountdown, "Pause countdown", "Resume countdown", "Countdown paused. Skipping the wait does not resume the program.")]
    public async Task Pausable_wait_toggles_pause_and_a_skip_keeps_it(WaitPausePolicy policy, string pause, string resume, string note)
    {
        var session = new FakeOpenTapSession();
        var control = new FakeRunControl();
        using var cancellation = new CancellationTokenSource();
        control.AttachRun(cancellation);
        var vm = CreateVm(session, runControl: control);
        vm.UiScheduler = action => action();
        vm.Interaction.SettleDelay = _ => Task.CompletedTask;
        vm.IsRunning = true;
        var id = Guid.NewGuid();
        session.Tree.Clear();
        var soak = new OpenTapStepNode { Id = id.ToString(), Name = "Soak", Path = "Setup/Soak", StatusText = "Running" };
        session.Tree.Add(new() { Id = "setup", Name = "Setup", Path = "Setup", StatusText = "Running", Children = { soak } });
        vm.StepTree.RebuildFromHost();
        var group = vm.StepTree.FullHierarchy[0];
        session.BeginInteraction(OperatorInteractionRequest.ForWait("Soak", "Soak", 90, canSkip: true, running: true, policy) with { ProducerStepId = id, ProducerStepName = "Soak" });
        vm.RevealWaitingOperatorRequest();
        Assert.True(vm.Interaction.CanPauseWait);
        const string automatic = "The program continues by itself when the time is up.";
        Assert.Equal((pause, automatic), (vm.Interaction.PauseWaitLabel, vm.Interaction.WaitNote));
        Assert.Equal("Running", vm.HeroChipText);
        vm.StepTree.SelectedStep = group.Children[0];
        vm.OpenSelectedStepDetail();

        await vm.PauseWaitCommand.ExecuteAsync();
        Assert.True(control.IsPaused);
        Assert.Equal((resume, note), (vm.Interaction.PauseWaitLabel, vm.Interaction.WaitNote));
        // A pause that begins after the wait has not stopped anything yet.
        var frozen = policy == WaitPausePolicy.FreezeCountdown;
        Assert.Equal((frozen ? "Paused" : "Running", frozen ? "Paused — Soak" : "Waiting — Soak"), (vm.HeroChipText, vm.Status));
        Assert.Equal((vm.HeroChipText, vm.HeroChipText), (group.Children[0].ChipText, group.ChipText));
        Assert.Equal((vm.HeroChipText, vm.HeroChipText), (vm.StepDetail.DetailChipText, vm.StepDetail.DetailPrimaryLine));
        await vm.PauseWaitCommand.ExecuteAsync();
        Assert.False(control.IsPaused);
        Assert.Equal(("Running", "Running"), (vm.StepDetail.DetailChipText, vm.StepDetail.DetailPrimaryLine));
        Assert.Equal(pause, vm.Interaction.PauseWaitLabel);
        Assert.Equal(("Running", "Running"), (group.Children[0].ChipText, group.ChipText));
        Assert.True(vm.Interaction.IsAwaitingOperator);

        await vm.PauseWaitCommand.ExecuteAsync();
        await vm.SkipWaitCommand.ExecuteAsync();
        Assert.False(vm.Interaction.IsAwaitingOperator);
        Assert.False(vm.Interaction.CanPauseWait);
        Assert.True(control.IsPaused);
        Assert.Equal("Paused. Select Resume to continue.", vm.Status);
        vm.IngestProgress(new OpenTapProgress { Message = "Skipped after 3 of 90 s", StatusText = "Skipped", Verdict = "Skipped", StepName = "Soak" });
        await WaitUntilAsync(() => vm.Status == "Paused — Skipped after 3 of 90 s");
        Assert.Equal("Paused", vm.HeroChipText);
        session.Abort();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Offered_wait_can_be_started_or_skipped(bool skip)
    {
        var session = new FakeOpenTapSession();
        var vm = CreateVm(session);
        vm.UiScheduler = action => action();
        vm.Interaction.SettleDelay = _ => Task.CompletedTask;
        session.BeginInteraction(OperatorInteractionRequest.ForWait("Warm up", "Warm up", 600, canSkip: true, running: false));
        vm.RevealWaitingOperatorRequest();
        Assert.Equal(("Start wait", "Start wait"), (vm.Interaction.ContinueLabel, vm.Interaction.ContinueAutomationName));
        Assert.Equal("The program stops here until you start or skip this wait. Once started, it cannot be skipped.", vm.Interaction.WaitNote);
        Assert.True(vm.Interaction.CanSkipWait);
        Assert.Equal("Wait time: 10:00", vm.Interaction.WaitRemainingText);
        await (skip ? vm.SkipWaitCommand : vm.ContinueOperatorCommand).ExecuteAsync();
        Assert.Equal(skip, session.LastInteractionResponse!.Skipped);
        Assert.False(vm.Interaction.IsAwaitingOperator);
        Assert.Equal("Continue operator prompt", vm.Interaction.ContinueAutomationName);
    }

    [Fact]
    public void Actions_turn_on_when_the_settle_time_ends_while_they_are_being_turned_off()
    {
        var card = new InteractionHostViewModel();
        var settle = new TaskCompletionSource();
        card.SettleDelay = _ => settle.Task;
        // The delay ends on the clock's thread, at the worst moment: between the reads of the card.
        card.PropertyChanged += (_, change) =>
        {
            if (change.PropertyName == nameof(card.ActionsReady) && !card.ActionsReady) settle.SetResult();
        };
        card.Apply(OperatorInteractionRequest.ForWait("Warm up", "Warm up", 60, canSkip: true, running: false), null);
        Assert.True(SpinWait.SpinUntil(() => card.ActionsReady, TimeSpan.FromSeconds(10)));
    }

    [Theory]
    [InlineData(false, WaitPausePolicy.Never, "The pause you asked for follows.")]
    [InlineData(true, WaitPausePolicy.AfterWait, "The pause you asked for follows.")]
    [InlineData(false, WaitPausePolicy.FreezeCountdown, "You asked for a pause, so the countdown starts paused.")]
    [InlineData(true, WaitPausePolicy.FreezeCountdown, "You asked for a pause, so the countdown starts paused.")]
    public async Task Answering_an_offered_wait_keeps_a_pause_that_was_on_its_way(bool skip, WaitPausePolicy policy, string note)
    {
        var session = new FakeOpenTapSession();
        var control = new FakeRunControl();
        using var cancellation = new CancellationTokenSource();
        control.AttachRun(cancellation);
        var vm = CreateVm(session, runControl: control);
        vm.UiScheduler = action => action();
        vm.Interaction.SettleDelay = _ => Task.CompletedTask;
        control.Pause();
        session.BeginInteraction(OperatorInteractionRequest.ForWait("Warm up", "Warm up", 600, canSkip: true, running: false, policy, canSkipLater: true));
        vm.RevealWaitingOperatorRequest();
        Assert.Equal("The program stops here until you start or skip this wait. You can still skip it after it starts. " + note, vm.Interaction.WaitNote);
        await (skip ? vm.SkipWaitCommand : vm.ContinueOperatorCommand).ExecuteAsync();
        Assert.Equal(skip, session.LastInteractionResponse!.Skipped);
        Assert.True(control.IsPaused);
    }

    [Theory]
    [InlineData(0.04, "Wait time: 0.04 s")]
    [InlineData(1.2, "Wait time: 1.2 s")]
    [InlineData(5, "Wait time: 0:05")]
    [InlineData(90, "Wait time: 1:30")]
    [InlineData(90.5, "Wait time: 90.5 s")]
    [InlineData(0.0004, "Wait time: 0.0004 s")]
    [InlineData(3600, "Wait time: 1:00:00")]
    public void Offer_shows_the_authored_time(double seconds, string text)
    {
        var card = new InteractionHostViewModel();
        card.Apply(OperatorInteractionRequest.ForWait("Settle", "Settle", seconds, canSkip: true, running: false), null);
        Assert.Equal(text, card.WaitRemainingText);
    }

    [Fact]
    public async Task Pause_can_be_withdrawn_on_the_card_of_an_offered_wait()
    {
        var session = new FakeOpenTapSession();
        var control = new FakeRunControl();
        using var cancellation = new CancellationTokenSource();
        control.AttachRun(cancellation);
        var vm = CreateVm(session, runControl: control);
        vm.UiScheduler = action => action();
        vm.Interaction.SettleDelay = _ => Task.CompletedTask;
        control.Pause();
        var offer = OperatorInteractionRequest.ForWait("Warm up", "Warm up", 600, canSkip: true, running: false);
        session.BeginInteraction(offer);
        session.Pause();
        vm.RevealWaitingOperatorRequest();
        Assert.Equal((true, "Don't pause"), (vm.Interaction.CanPauseWait, vm.Interaction.PauseWaitLabel));
        await vm.PauseWaitCommand.ExecuteAsync();
        Assert.False(control.IsPaused);
        Assert.False(vm.Interaction.CanPauseWait);
        Assert.Equal("The program stops here until you start or skip this wait. Once started, it cannot be skipped.", vm.Interaction.WaitNote);
        Assert.Equal(offer.Id, session.PendingInteraction?.Id);
        await vm.ContinueOperatorCommand.ExecuteAsync();
        Assert.False(control.IsPaused);
        Assert.Null(session.PendingInteraction);
    }

    [Theory]
    [InlineData(999, true)]
    [InlineData(1000, false)]
    public async Task Wait_card_ignores_answers_until_it_settles_and_so_does_the_card_after_it(long gap, bool settles)
    {
        var session = new FakeOpenTapSession();
        var control = new FakeRunControl();
        using var cancellation = new CancellationTokenSource();
        control.AttachRun(cancellation);
        var vm = CreateVm(session, runControl: control);
        vm.UiScheduler = action => action();
        var settled = new Queue<TaskCompletionSource>();
        vm.Interaction.SettleDelay = _ => { var next = new TaskCompletionSource(); settled.Enqueue(next); return next.Task; };
        long now = 5_000;
        vm.Interaction.Milliseconds = () => now;
        async Task SettleAsync()
        {
            settled.Dequeue().SetResult();
            await WaitUntilAsync(() => vm.Interaction.ActionsReady);
        }

        session.BeginInteraction(OperatorInteractionRequest.ForWait("Soak", "Soak", 90, canSkip: true, running: true, WaitPausePolicy.AfterWait));
        vm.RevealWaitingOperatorRequest();
        Assert.False(vm.Interaction.ActionsReady);
        await vm.SkipWaitCommand.ExecuteAsync();
        await vm.PauseWaitCommand.ExecuteAsync();
        Assert.Null(session.LastInteractionResponse);
        Assert.False(control.IsPaused);

        await SettleAsync();
        await vm.SkipWaitCommand.ExecuteAsync();
        Assert.True(session.LastInteractionResponse!.Skipped);

        // The second click of a double-click on Skip must not acknowledge the next instruction either.
        var prompt = OperatorInteractionRequest.ConfirmOnly("Remove the shorting bar") with { Severity = OperatorPromptSeverity.Safety };
        session.BeginInteraction(prompt);
        now += gap;
        vm.RevealWaitingOperatorRequest();
        Assert.Equal(!settles, vm.Interaction.ActionsReady);
        if (settles)
        {
            await vm.ContinueOperatorCommand.ExecuteAsync();
            Assert.Equal(prompt.Id, session.PendingInteraction?.Id);
            await SettleAsync();
        }

        await vm.ContinueOperatorCommand.ExecuteAsync();
        Assert.Null(session.PendingInteraction);
        Assert.Empty(settled);
    }

    [Theory]
    [InlineData(true, 90, 1)]
    [InlineData(true, 2, 1)]
    [InlineData(true, 0.6, 0.3)]
    [InlineData(false, 0.6, 1)]
    public void Short_countdown_offers_its_actions_after_half_its_time(bool running, double seconds, double settles)
    {
        var delays = new List<TimeSpan>();
        var card = new InteractionHostViewModel { SettleDelay = time => { delays.Add(time); return Task.CompletedTask; } };
        card.Apply(OperatorInteractionRequest.ForWait("Soak", "Soak", seconds, canSkip: true, running), null);
        Assert.Equal([TimeSpan.FromSeconds(settles)], delays);
    }

    [Fact]
    public async Task Prompt_without_a_wait_before_it_takes_an_answer_at_once()
    {
        var session = new FakeOpenTapSession();
        var vm = CreateVm(session);
        vm.UiScheduler = action => action();
        vm.Interaction.SettleDelay = _ => throw new InvalidOperationException("Only a wait delays its actions.");
        foreach (var message in new[] { "Close the door", "Open the valve" })
        {
            session.BeginInteraction(OperatorInteractionRequest.ConfirmOnly(message));
            vm.RevealWaitingOperatorRequest();
            Assert.True(vm.Interaction.ActionsReady);
            await vm.ContinueOperatorCommand.ExecuteAsync();
            Assert.Null(session.PendingInteraction);
        }
    }

    [Theory]
    [InlineData(false, "Awaiting — Warm up", "Awaiting")]
    [InlineData(true, "Waiting — Warm up", "Running")]
    public async Task Step_start_that_arrives_after_its_wait_does_not_hide_it(bool running, string status, string chip)
    {
        var session = new FakeOpenTapSession();
        var control = new FakeRunControl();
        using var cancellation = new CancellationTokenSource();
        control.AttachRun(cancellation);
        var vm = CreateVm(session, runControl: control);
        vm.UiScheduler = action => action();
        vm.IsRunning = true;
        var id = Guid.NewGuid();
        session.Tree.Clear();
        session.Tree.Add(new() { Id = id.ToString(), Name = "Warm up", Path = "Warm up" });
        vm.StepTree.RebuildFromHost();
        var wait = OperatorInteractionRequest.ForWait("Oven", "Warm up", 90, canSkip: true, running, WaitPausePolicy.AfterWait);
        session.BeginInteraction(wait with { ProducerStepId = id, ProducerStepName = "Warm up" });
        vm.RevealWaitingOperatorRequest();
        vm.IngestProgress(new OpenTapProgress { Message = "Running Warm up", StepId = id.ToString(), StepName = "Warm up", StatusText = "Running", Verdict = "NotSet" });
        await WaitUntilAsync(() => vm.StepTree.FullHierarchy[0].ChipText == chip && vm.Status == status);

        // Stopping the run releases its pause before the card closes. The run's own last word stays.
        session.Abort();
        Assert.True(vm.Interaction.IsAwaitingOperator);
        vm.Status = "Suite finished: Cancelled.";
        control.Pause();
        control.Resume();
        Assert.Equal("Suite finished: Cancelled.", vm.Status);
    }

    [Fact]
    public async Task Pause_already_requested_when_a_required_wait_opens_is_shown_and_can_be_withdrawn()
    {
        var session = new FakeOpenTapSession();
        var control = new FakeRunControl();
        using var cancellation = new CancellationTokenSource();
        control.AttachRun(cancellation);
        var vm = CreateVm(session, runControl: control);
        vm.UiScheduler = action => action();
        vm.Interaction.SettleDelay = _ => Task.CompletedTask;
        vm.IsRunning = true;
        control.Pause();
        session.BeginInteraction(OperatorInteractionRequest.ForWait("Soak", "Soak", 90, canSkip: false, running: true));
        vm.RevealWaitingOperatorRequest();
        Assert.Equal((true, "Don't pause", "The program will pause when this wait ends."),
            (vm.Interaction.CanPauseWait, vm.Interaction.PauseWaitLabel, vm.Interaction.WaitNote));
        await vm.PauseWaitCommand.ExecuteAsync();
        Assert.False(control.IsPaused);
        Assert.Equal((false, "The program continues by itself when the time is up."), (vm.Interaction.CanPauseWait, vm.Interaction.WaitNote));
        session.Abort();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Pause_on_the_card_of_a_wait_that_just_ended_counts_only_while_the_program_runs(bool runs)
    {
        var session = new FakeOpenTapSession { SimulateExecuting = true };
        var control = new FakeRunControl();
        using var cancellation = new CancellationTokenSource();
        control.AttachRun(cancellation);
        var vm = CreateVm(session, runControl: control);
        vm.UiScheduler = action => action();
        vm.Interaction.SettleDelay = _ => Task.CompletedTask;
        vm.IsRunning = true;
        session.BeginInteraction(OperatorInteractionRequest.ForWait("Soak", "Soak", 90, canSkip: false, running: true, WaitPausePolicy.AfterWait));
        vm.RevealWaitingOperatorRequest();
        // The session drops its wait before the card closes, both at the end of the wait and at the end of the run.
        session.Abort();
        session.SimulateExecuting = runs;
        Assert.Null(session.PendingInteraction);
        await vm.PauseWaitCommand.ExecuteAsync();
        Assert.Equal(runs, control.IsPaused);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Next_round_of_a_wait_starts_without_the_last_outcome(bool together)
    {
        var session = new FakeOpenTapSession();
        var vm = CreateVm(session);
        vm.UiScheduler = action => action();
        vm.IsRunning = true;
        session.Tree.Clear();
        session.Tree.Add(new() { Id = "soak", Name = "Soak", Path = "Soak" });
        vm.StepTree.RebuildFromHost();
        var row = vm.StepTree.FullHierarchy[0];
        vm.IngestProgress(new OpenTapProgress { Message = "Skipped after 2 of 60 s", StepId = "soak", StepName = "Soak", StatusText = "Skipped", Verdict = "Skipped", KeyValue = "Skipped after 2 of 60 s" });
        if (!together) await WaitUntilAsync(() => row.KeyValue == "Skipped after 2 of 60 s");
        vm.IngestProgress(new OpenTapProgress { Message = "Running Soak", StepId = "soak", StepName = "Soak", StatusText = "Running", Verdict = "NotSet", KeyValue = string.Empty });
        vm.IngestProgress(new OpenTapProgress { Message = "Soak", StepId = "soak", StepName = "Soak", StatusText = "Running" });
        await WaitUntilAsync(() => row.ChipText == "Running");
        Assert.Equal(string.Empty, row.KeyValue);
    }

    [Fact]
    public async Task Outcome_that_arrives_before_its_card_closes_stays_in_the_paused_status()
    {
        var session = new FakeOpenTapSession { SimulateExecuting = true };
        var control = new FakeRunControl();
        using var cancellation = new CancellationTokenSource();
        control.AttachRun(cancellation);
        var vm = CreateVm(session, runControl: control);
        vm.UiScheduler = action => action();
        vm.IsRunning = true;
        var wait = OperatorInteractionRequest.ForWait("Soak", "Soak", 90, canSkip: false, running: true, WaitPausePolicy.AfterWait);
        session.BeginInteraction(wait);
        vm.RevealWaitingOperatorRequest();
        control.Pause();
        session.Abort();
        vm.IngestProgress(new OpenTapProgress { Message = "Waited 90 of 90 s", StatusText = "Pass", Verdict = "Pass", StepName = "Soak" });
        await WaitUntilAsync(() => vm.Status == "Paused — Waited 90 of 90 s");
        vm.IngestProgress(new OpenTapProgress { Message = string.Empty, ClosedInteractionId = wait.Id });
        await WaitUntilAsync(() => !vm.Interaction.IsAwaitingOperator);
        Assert.Equal("Paused — Waited 90 of 90 s", vm.Status);
    }

    [Fact]
    public async Task Open_wait_keeps_the_program_progress()
    {
        var session = new FakeOpenTapSession();
        var vm = CreateVm(session);
        vm.UiScheduler = action => action();
        vm.IsRunning = true;
        vm.IngestProgress(new OpenTapProgress { Message = "Measured", OverallPercent = 40 });
        await WaitUntilAsync(() => vm.OverallPercent == 40);
        var wait = OperatorInteractionRequest.ForWait("Soak", "Soak", 90, canSkip: false, running: true);
        session.BeginInteraction(wait);
        // The host does not repeat its completion estimate with a prompt.
        vm.IngestProgress(new OpenTapProgress { Message = "Soak", AwaitingOperator = true, InteractionRequest = wait });
        await WaitUntilAsync(() => vm.Interaction.IsWaitRunning && vm.Status.StartsWith("Waiting", StringComparison.Ordinal));
        Assert.Equal(40, vm.OverallPercent);
        session.Abort();
    }

    [Fact]
    public void Countdown_seconds_update_the_card_without_rebuilding_the_board()
    {
        var session = new FakeOpenTapSession();
        var vm = CreateVm(session);
        vm.UiScheduler = action => action();
        var wait = OperatorInteractionRequest.ForWait("Soak", "Soak", 90, canSkip: false, running: true);
        session.BeginInteraction(wait);
        vm.RevealWaitingOperatorRequest();
        var before = vm.PlotUiFlushCount;
        for (var second = 1; second <= 5; second++)
        {
            var update = wait with { Readout = new("Time remaining", "s", 90 - second), ReadoutSequence = second };
            vm.IngestProgress(new OpenTapProgress { Message = "", AwaitingOperator = true, IsInteractionUpdate = true, InteractionRequest = update });
        }

        // An older second arriving late is ignored, and so is one for another wait.
        vm.IngestProgress(new OpenTapProgress { Message = "", AwaitingOperator = true, IsInteractionUpdate = true, InteractionRequest = wait });
        vm.IngestProgress(new OpenTapProgress
        {
            Message = "",
            AwaitingOperator = true,
            IsInteractionUpdate = true,
            InteractionRequest = OperatorInteractionRequest.ForWait("Other", "Other", 10, canSkip: false, running: true),
        });
        Assert.Equal("1:25 remaining", vm.Interaction.WaitRemainingText);
        Assert.Equal(before, vm.PlotUiFlushCount);
        session.Abort();
    }

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        for (var attempt = 0; attempt < 250 && !condition(); attempt++) await Task.Delay(20);
        Assert.True(condition());
    }

    [Fact]
    public async Task Continue_clears_pending_await_so_flush_does_not_revive()
    {
        var vm = CreateVm();
        vm.UiScheduler = action => action();
        vm.IngestProgress(new OpenTapProgress
        {
            Message = "Install fixture",
            AwaitingOperator = true,
            OperatorPromptMessage = "Install fixture",
            OverallPercent = 10,
        });
        await Task.Delay(50);
        Assert.True(vm.Interaction.IsAwaitingOperator);

        await vm.ContinueOperatorCommand.ExecuteAsync();
        Assert.False(vm.Interaction.IsAwaitingOperator);

        vm.IngestProgress(new OpenTapProgress
        {
            Message = "Still running",
            OverallPercent = 20,
        });
        await Task.Delay(50);
        Assert.False(vm.Interaction.IsAwaitingOperator);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Continue_preserves_a_second_prompt_queued_while_acknowledging_the_first(bool publishImmediately)
    {
        var openTap = new FakeOpenTapSession();
        var runControl = new FakeRunControl();
        var vm = CreateVm(openTap, runControl: runControl);
        var queued = new Queue<Action>();
        vm.UiScheduler = publishImmediately ? action => action() : queued.Enqueue;
        var first = OperatorInteractionRequest.ConfirmOnly("Clear the sweep area");
        var second = OperatorInteractionRequest.ConfirmOnly("Install the fixture");
        openTap.BeginInteraction(first);
        vm.RevealWaitingOperatorRequest();
        Assert.Equal(first.Message, vm.Interaction.OperatorPromptMessage);
        string? acknowledged = null;
        runControl.PropertyChanged += (_, args) =>
        {
            if (args.PropertyName != nameof(runControl.IsPaused) || acknowledged is not null) return;
            acknowledged = openTap.LastInteractionResponse?.RequestId;
            openTap.BeginInteraction(second);
            vm.IngestProgress(new OpenTapProgress
            {
                Message = second.Message,
                StepName = "Follow-up",
                AwaitingOperator = true,
                InteractionRequest = second,
            });
        };

        void DispatchCurrentBatch()
        {
            if (publishImmediately) return;
            // The worker posts Stop and Clear state as well as the acknowledgement.
            // Run only the callbacks already queued. The next prompt must wait.
            var count = queued.Count;
            Assert.NotEmpty(queued);
            for (var index = 0; index < count; index++) queued.Dequeue()();
        }

        var continuing = vm.ContinueOperatorAttentionAsync();
        DispatchCurrentBatch();
        await continuing.WaitAsync(TimeSpan.FromSeconds(5));
        if (!publishImmediately) Assert.NotEmpty(queued);
        while (queued.TryDequeue(out var update)) update();

        Assert.Equal(first.Id, acknowledged);
        Assert.Equal(second.Id, openTap.PendingInteraction?.Id);
        Assert.True(vm.Interaction.IsAwaitingOperator);
        Assert.Equal(second.Message, vm.Interaction.OperatorPromptMessage);

        var finishing = vm.ContinueOperatorAttentionAsync();
        DispatchCurrentBatch();
        await finishing.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(second.Id, openTap.LastInteractionResponse?.RequestId);
        Assert.False(vm.Interaction.IsAwaitingOperator);
    }

    [Fact]
    public async Task Prompt_stops_promising_a_countdown_that_ended_behind_it()
    {
        var session = new FakeOpenTapSession();
        var control = new FakeRunControl();
        using var cancellation = new CancellationTokenSource();
        control.AttachRun(cancellation);
        var vm = CreateVm(session, runControl: control);
        vm.UiScheduler = action => action();
        vm.Interaction.SettleDelay = _ => Task.CompletedTask;
        vm.IsRunning = true;
        var soak = OperatorInteractionRequest.ForWait("Soak", "Soak", 90, canSkip: true, running: true, WaitPausePolicy.FreezeCountdown) with { ProducerStepId = Guid.NewGuid() };
        var door = OperatorInteractionRequest.ConfirmOnly("Close the door");
        session.BeginInteraction(soak);
        vm.RevealWaitingOperatorRequest();
        await vm.PauseWaitCommand.ExecuteAsync();
        session.BeginInteraction(door);
        vm.IngestProgress(new OpenTapProgress { Message = door.Message, AwaitingOperator = true, InteractionRequest = door });
        Assert.Equal("A countdown is paused. Your answer also resumes it.", vm.Interaction.PauseNote);

        // A Time Guard around the frozen wait runs out while the operator still reads the prompt. The run stays paused.
        vm.IngestProgress(session.CloseWait(soak));
        Assert.Equal((door.Id, true), (vm.Interaction.RequestId, control.IsPaused));
        Assert.Equal("The run is paused. Your answer also resumes it.", vm.Interaction.PauseNote);
        session.Abort();
    }

    [Fact]
    public async Task Answering_a_prompt_brings_back_the_countdown_that_it_covered()
    {
        var session = new FakeOpenTapSession();
        var control = new FakeRunControl();
        using var cancellation = new CancellationTokenSource();
        control.AttachRun(cancellation);
        var vm = CreateVm(session, runControl: control);
        vm.UiScheduler = action => action();
        vm.Interaction.SettleDelay = _ => Task.CompletedTask;
        vm.IsRunning = true;
        var soak = OperatorInteractionRequest.ForWait("Soak", "Soak", 90, canSkip: true, running: true, WaitPausePolicy.FreezeCountdown) with { ProducerStepId = Guid.NewGuid() };
        var door = OperatorInteractionRequest.ConfirmOnly("Close the door");
        session.BeginInteraction(soak);
        vm.RevealWaitingOperatorRequest();
        await vm.PauseWaitCommand.ExecuteAsync();
        Assert.True(vm.Interaction.IsWaitFrozen);

        session.BeginInteraction(door);
        vm.IngestProgress(new OpenTapProgress { Message = door.Message, AwaitingOperator = true, InteractionRequest = door });
        Assert.Equal((door.Id, false), (vm.Interaction.RequestId, vm.Interaction.IsWaitRunning));
        // The operator has to know this before answering.
        Assert.Equal("A countdown is paused. Your answer also resumes it.", vm.Interaction.PauseNote);
        await vm.ContinueOperatorCommand.ExecuteAsync();
        Assert.Null(vm.Interaction.PauseNote);

        // Continue ends the pause in the host, so the returned card must not claim that its countdown is frozen.
        Assert.Equal((soak.Id, true, true), (vm.Interaction.RequestId, vm.Interaction.IsAwaitingOperator, vm.Interaction.IsWaitRunning));
        Assert.False(control.IsPaused || vm.Interaction.IsWaitFrozen);
        vm.IngestProgress(session.CloseWait(soak));
        Assert.False(vm.Interaction.IsAwaitingOperator);
        session.Abort();
    }

    [Fact]
    public void Prompt_says_that_its_answer_ends_a_pause()
    {
        var session = new FakeOpenTapSession();
        var control = new FakeRunControl();
        using var cancellation = new CancellationTokenSource();
        control.AttachRun(cancellation);
        var vm = CreateVm(session, runControl: control);
        vm.UiScheduler = action => action();
        vm.IsRunning = true;
        session.BeginInteraction(OperatorInteractionRequest.ConfirmOnly("Close the door"));
        vm.RevealWaitingOperatorRequest();
        Assert.Null(vm.Interaction.PauseNote);
        control.Pause();
        session.Pause();
        Assert.Equal("The run is paused. Your answer also resumes it.", vm.Interaction.PauseNote);
        session.Abort();
    }

    [Theory]
    [InlineData(false, false, true)]
    [InlineData(false, true, true)]
    [InlineData(true, false, true)]
    [InlineData(true, false, false)]
    [InlineData(true, true, true)]
    [InlineData(true, true, false)]
    public async Task Countdown_that_returns_before_the_reply_shows_the_pause_that_the_host_has(bool announced, bool pausedAgain, bool replied)
    {
        var session = new FakeOpenTapSession();
        var control = new FakeRunControl();
        using var cancellation = new CancellationTokenSource();
        control.AttachRun(cancellation);
        var vm = CreateVm(session, runControl: control);
        vm.UiScheduler = action => action();
        vm.Interaction.SettleDelay = _ => Task.CompletedTask;
        vm.IsRunning = true;
        var soak = OperatorInteractionRequest.ForWait("Soak", "Soak", 90, canSkip: true, running: true, WaitPausePolicy.FreezeCountdown);
        var door = OperatorInteractionRequest.ConfirmOnly("Close the door");
        session.BeginInteraction(soak);
        vm.RevealWaitingOperatorRequest();
        await vm.PauseWaitCommand.ExecuteAsync();
        session.BeginInteraction(door);
        vm.RevealWaitingOperatorRequest();
        session.AcknowledgeOperatorResponse = async response =>
        {
            session.Resume(response);
            if (announced) vm.IngestProgress(new OpenTapProgress { Message = string.Empty, ClosedInteractionId = door.Id });
            vm.IngestProgress(new OpenTapProgress { Message = soak.Message, AwaitingOperator = true, InteractionRequest = soak });
            for (var tries = 0; vm.Interaction.RequestId != soak.Id && tries < 200; tries++) await Task.Delay(10);
            Assert.Equal(soak.Id, vm.Interaction.RequestId);
            // The countdown runs again, so the card must not wait for the reply to say so.
            Assert.Equal((!announced, !announced), (control.IsPaused, vm.Interaction.IsWaitFrozen));
            if (!pausedAgain) return replied;
            // Without the host's word the card still shows the old pause, so the operator resumes first.
            if (!announced) await vm.PauseWaitCommand.ExecuteAsync();
            await vm.PauseWaitCommand.ExecuteAsync();
            return replied;
        };
        await vm.ContinueOperatorCommand.ExecuteAsync();

        Assert.Equal((soak.Id, pausedAgain), (vm.Interaction.RequestId, control.IsPaused));
        Assert.Equal(pausedAgain, vm.Interaction.IsWaitFrozen);
        Assert.True(vm.Interaction.IsWaitRunning);
        session.Abort();
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(true, true)]
    [InlineData(false, false)]
    [InlineData(false, true)]
    public async Task Card_closes_when_the_host_ends_its_request_and_the_reply_is_lost(bool wait, bool replyFirst)
    {
        var session = new FakeOpenTapSession();
        var control = new FakeRunControl();
        using var cancellation = new CancellationTokenSource();
        control.AttachRun(cancellation);
        var vm = CreateVm(session, runControl: control);
        vm.UiScheduler = action => action();
        vm.Interaction.SettleDelay = _ => Task.CompletedTask;
        vm.IsRunning = true;
        var request = wait ? OperatorInteractionRequest.ForWait("Soak", "Soak", 90, canSkip: true, running: true, WaitPausePolicy.FreezeCountdown)
            : OperatorInteractionRequest.ConfirmOnly("Close the door");
        session.BeginInteraction(request);
        vm.RevealWaitingOperatorRequest();
        control.Pause();
        void Close()
        {
            session.Resume(wait ? OperatorInteractionResponse.Skip(request.Id) : OperatorInteractionResponse.Continue(request.Id));
            vm.IngestProgress(new OpenTapProgress { Message = string.Empty, ClosedInteractionId = request.Id });
        }

        session.AcknowledgeOperatorResponse = _ =>
        {
            if (!replyFirst) Close();
            return Task.FromResult(false);
        };
        await (wait ? vm.SkipWaitCommand : vm.ContinueOperatorCommand).ExecuteAsync();
        if (replyFirst)
        {
            // Nothing tells yet whether the answer counted.
            Assert.EndsWith(" was not confirmed. " + (wait ? "Select it again to retry." : "Your entries are retained. Select Continue to retry."), vm.Status);
            Assert.True(vm.Interaction.IsAwaitingOperator);
            Close();
        }

        Assert.Equal((false, false, null), (vm.Interaction.IsAwaitingOperator, vm.Interaction.IsWaitRunning, vm.Interaction.InteractionValidationError));
        // A skip keeps the pause for the program. An answered prompt has ended it.
        Assert.Equal(wait, control.IsPaused);
        if (wait) Assert.Equal("Paused. Select Resume to continue.", vm.Status);
        session.Abort();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Prompt_that_asks_again_with_the_same_ID_keeps_its_card(bool late)
    {
        var session = new FakeOpenTapSession();
        var control = new FakeRunControl();
        using var cancellation = new CancellationTokenSource();
        control.AttachRun(cancellation);
        var vm = CreateVm(session, runControl: control);
        List<Action>? held = null;
        vm.UiScheduler = action => { if (held is null) action(); else held.Add(action); };
        vm.IsRunning = true;
        OperatorInteractionRequest first = OperatorInteractionRequest.ConfirmOnly("Open the valve") with { Id = "confirm" },
            second = OperatorInteractionRequest.ConfirmOnly("Close the door") with { Id = "confirm" };
        session.BeginInteraction(first);
        vm.RevealWaitingOperatorRequest();
        session.AcknowledgeOperatorResponse = async response =>
        {
            session.Resume(response);
            if (late)
            {
                // The user interface was busy until the second request had arrived.
                held = [() => vm.Interaction.Apply(second, null)];
            }

            vm.IngestProgress(new OpenTapProgress { Message = string.Empty, ClosedInteractionId = first.Id });
            if (!late) Assert.False(vm.Interaction.IsAwaitingOperator);
            session.BeginInteraction(second);
            vm.IngestProgress(new OpenTapProgress { Message = second.Message, StatusText = "Awaiting operator", AwaitingOperator = true, InteractionRequest = second });
            var waiting = held ?? [];
            held = null;
            foreach (var action in waiting) action();
            for (var tries = 0; !vm.Interaction.IsAwaitingOperator && tries < 200; tries++) await Task.Delay(10);
            Assert.Equal((true, second.Message), (vm.Interaction.IsAwaitingOperator, vm.Interaction.OperatorPromptMessage));
            return false;
        };
        await vm.ContinueOperatorCommand.ExecuteAsync();

        // The reply belongs to the first request, whose answer counted.
        Assert.Equal((true, second.Message, null), (vm.Interaction.IsAwaitingOperator, vm.Interaction.OperatorPromptMessage, vm.Interaction.InteractionValidationError));
        Assert.Equal(second.Id, session.PendingInteraction?.Id);
        session.Abort();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Prompt_with_a_reused_ID_starts_empty_after_the_countdown_that_the_first_one_covered(bool late)
    {
        var session = new FakeOpenTapSession();
        var vm = CreateVm(session);
        List<Action>? held = null;
        vm.UiScheduler = action => { if (held is null) action(); else held.Add(action); };
        vm.Interaction.SettleDelay = _ => Task.CompletedTask;
        vm.IsRunning = true;
        static OperatorInteractionRequest Ask(string field)
        {
            return OperatorInteractionRequest.ConfirmOnly($"Scan the {field}") with { Id = "scan", Fields = [new() { Id = field, Label = field }] };
        }

        OperatorInteractionRequest soak = OperatorInteractionRequest.ForWait("Soak", "Soak", 90, canSkip: true, running: true),
            cable = Ask("cable"), fixture = Ask("fixture");
        void Show(OperatorInteractionRequest request)
        {
            vm.IngestProgress(new OpenTapProgress { Message = request.Message, StatusText = "Running", AwaitingOperator = true, InteractionRequest = request });
        }

        session.BeginInteraction(soak);
        vm.RevealWaitingOperatorRequest();
        session.BeginInteraction(cable);
        vm.RevealWaitingOperatorRequest();
        vm.Interaction.InteractionFields[0].Value = "CABLE-7";
        session.AcknowledgeOperatorResponse = async response =>
        {
            session.Resume(response);
            if (late) held = []; // The user interface is busy until the last frame has arrived.
            var focused = 0;
            vm.Interaction.RequestFocusFirstField += (_, _) => focused++;
            vm.IngestProgress(new OpenTapProgress { Message = string.Empty, ClosedInteractionId = cable.Id });
            // The countdown returns in the same step, so the card never shows as closed in between.
            // It asks once for the keyboard, which leaves a control in use alone. A second request would not.
            if (!late) Assert.Equal((soak.Id, true, 1), (vm.Interaction.RequestId, vm.Interaction.IsAwaitingOperator, focused));
            Show(soak);
            session.BeginInteraction(fixture);
            Show(fixture);
            var waiting = held ?? [];
            held = null;
            foreach (var action in waiting) action();
            for (var tries = 0; vm.Interaction.RequestId != fixture.Id && tries < 200; tries++) await Task.Delay(10);
            return false;
        };
        await vm.ContinueOperatorCommand.ExecuteAsync();

        var field = Assert.Single(vm.Interaction.InteractionFields);
        Assert.Equal((fixture.Message, "fixture", "", null), (vm.Interaction.OperatorPromptMessage, field.Id, field.Value, vm.Interaction.InteractionValidationError));
        session.Abort();
    }

    [Fact]
    public async Task Prompt_with_a_reused_ID_opens_when_the_end_of_the_first_one_is_handled_late()
    {
        var session = new FakeOpenTapSession();
        var vm = CreateVm(session);
        List<Action>? held = null;
        vm.UiScheduler = action => { if (held is null) action(); else held.Add(action); };
        vm.IsRunning = true;
        OperatorInteractionRequest door = OperatorInteractionRequest.ConfirmOnly("Close the door"),
            again = OperatorInteractionRequest.ConfirmOnly("Scan the fixture") with { Id = "scan" };
        // The reply has already brought back the door prompt.
        session.BeginInteraction(door);
        vm.RevealWaitingOperatorRequest();
        held = [];
        vm.IngestProgress(new OpenTapProgress { Message = string.Empty, ClosedInteractionId = again.Id });
        session.BeginInteraction(again);
        vm.IngestProgress(new OpenTapProgress { Message = again.Message, StatusText = "Awaiting operator", AwaitingOperator = true, InteractionRequest = again });
        var waiting = held;
        held = null;
        foreach (var action in waiting) action();
        for (var tries = 0; vm.Interaction.RequestId != again.Id && tries < 200; tries++) await Task.Delay(10);
        Assert.Equal((again.Id, again.Message), (vm.Interaction.RequestId, vm.Interaction.OperatorPromptMessage));
        session.Abort();
    }

    [Fact]
    public void Row_of_a_covered_countdown_follows_the_pause()
    {
        var session = new FakeOpenTapSession();
        var control = new FakeRunControl();
        using var cancellation = new CancellationTokenSource();
        control.AttachRun(cancellation);
        var vm = CreateVm(session, runControl: control);
        vm.UiScheduler = action => action();
        vm.IsRunning = true;
        session.Tree.Clear();
        var ids = new Dictionary<string, Guid>();
        var branches = new OpenTapStepNode { Id = Guid.NewGuid().ToString(), Name = "Branches", Path = "Branches" };
        session.Tree.Add(branches);
        foreach (var name in new[] { "Oven", "Soak", "Settle", "Door" })
        {
            ids[name] = Guid.NewGuid();
            branches.Children.Add(new() { Id = ids[name].ToString(), Name = name, Path = "Branches/" + name });
        }

        vm.StepTree.RebuildFromHost();
        string Row(string name)
        {
            return vm.StepTree.FindStepById(ids[name].ToString())!.ChipText;
        }

        string Open(OperatorInteractionRequest request, string name)
        {
            _ = vm.StepTree.ApplyLiveStep(ids[name].ToString(), null, request.Wait is { Running: true } ? "Running" : "Awaiting operator", null, null);
            session.BeginInteraction(request with { ProducerStepId = ids[name], ProducerStepName = name });
            vm.RevealWaitingOperatorRequest();
            return request.Id;
        }

        _ = Open(OperatorInteractionRequest.ForWait("Oven", "Oven", 90, canSkip: false, running: true, WaitPausePolicy.FreezeCountdown), "Oven");
        _ = Open(OperatorInteractionRequest.ForWait("Settle", "Settle", 90, canSkip: false, running: true, WaitPausePolicy.AfterWait), "Settle");
        // A countdown that ends on the card leaves the ones that it covered alone.
        var brief = Open(OperatorInteractionRequest.ForWait("Soak", "Soak", 1, canSkip: true, running: true), "Soak");
        session.Resume(OperatorInteractionResponse.Skip(brief));
        vm.IngestProgress(new OpenTapProgress { Message = string.Empty, ClosedInteractionId = brief });
        control.Pause();
        Assert.Equal("Paused", Row("Oven"));
        control.Resume();
        var soak = Open(OperatorInteractionRequest.ForWait("Soak", "Soak", 90, canSkip: false, running: true, WaitPausePolicy.FreezeCountdown), "Soak");
        control.Pause();
        // The host freezes every countdown that allows it, also the one that is out of sight.
        Assert.Equal(("Paused", "Running", "Paused"), (Row("Oven"), Row("Settle"), Row("Soak")));

        _ = Open(OperatorInteractionRequest.ConfirmOnly("Close the door"), "Door");
        control.Resume();
        Assert.Equal(("Running", "Running", "Running", "Awaiting"), (Row("Oven"), Row("Settle"), Row("Soak"), Row("Door")));

        // One that has finished behind the prompt keeps its outcome, and an offer that repeats a step is not a countdown.
        _ = vm.StepTree.ApplyLiveStep(ids["Oven"].ToString(), null, "Pass", "Pass", null);
        vm.IngestProgress(new OpenTapProgress { Message = string.Empty, ClosedInteractionId = soak });
        _ = Open(OperatorInteractionRequest.ForWait("Soak", "Soak", 90, canSkip: true, running: false, WaitPausePolicy.FreezeCountdown), "Soak");
        control.Pause();
        Assert.Equal(("Pass", "Awaiting"), (Row("Oven"), Row("Soak")));

        // A stopped run has the last word.
        session.Abort();
        control.Resume();
        Assert.Equal("Pass", Row("Oven"));
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(true, true)]
    [InlineData(false, false)]
    [InlineData(false, true)]
    public void Row_of_a_covered_countdown_that_never_had_a_card_follows_the_pause(bool coveredFromTheStart, bool pausedFirst)
    {
        var session = new FakeOpenTapSession();
        var control = new FakeRunControl();
        using var cancellation = new CancellationTokenSource();
        control.AttachRun(cancellation);
        var vm = CreateVm(session, runControl: control);
        // The window draws only after both frames have arrived.
        var drawing = new Queue<Action>();
        vm.UiScheduler = drawing.Enqueue;
        void Draw()
        {
            while (drawing.TryDequeue(out var action)) action();
        }

        vm.IsRunning = true;
        session.Tree.Clear();
        Guid soak = Guid.NewGuid(), door = Guid.NewGuid();
        session.Tree.Add(new() { Id = soak.ToString(), Name = "Soak", Path = "Soak" });
        session.Tree.Add(new() { Id = door.ToString(), Name = "Door", Path = "Door" });
        vm.StepTree.RebuildFromHost();
        var countdown = OperatorInteractionRequest.ForWait("Soak", "Soak", 90, canSkip: false, running: true, WaitPausePolicy.FreezeCountdown) with { ProducerStepId = soak };
        var question = OperatorInteractionRequest.ConfirmOnly("Close the door") with { ProducerStepId = door };
        OpenTapProgress Frame(OperatorInteractionRequest request, string status, bool covered)
        {
            return new() { Message = covered ? "" : request.Message, StepId = request.ProducerStepId.ToString(), AwaitingOperator = true, InteractionRequest = request, IsInteractionUpdate = covered, StatusText = status };
        }

        OpenTapProgress asked = Frame(question, "Awaiting operator", false), counting = Frame(countdown, "Running", coveredFromTheStart);
        session.BeginInteraction(question);
        if (pausedFirst) control.Pause();
        foreach (var frame in coveredFromTheStart ? new[] { asked, counting } : [counting, asked]) vm.IngestProgress(frame);
        (string, string) Rows()
        {
            return (vm.StepTree.FindStepById(soak.ToString())!.ChipText, vm.StepTree.FindStepById(door.ToString())!.ChipText);
        }

        Draw();
        Assert.Equal((pausedFirst ? "Paused" : "Running", "Awaiting"), Rows());
        if (!pausedFirst) control.Pause();
        Draw();
        Assert.Equal(question.Id, vm.Interaction.RequestId);
        Assert.Equal(("Paused", "Awaiting"), Rows());
        control.Resume();
        Draw();
        Assert.Equal(("Running", "Awaiting"), Rows());
        session.Abort();
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(false, false)]
    public void Row_of_a_covered_request_that_needs_an_answer_ignores_a_late_step_start(bool offer, bool drawnBetween)
    {
        var session = new FakeOpenTapSession();
        var vm = CreateVm(session);
        var drawing = new Queue<Action>();
        vm.UiScheduler = drawing.Enqueue;
        void Draw()
        {
            while (drawing.TryDequeue(out var action)) action();
        }

        vm.IsRunning = true;
        session.Tree.Clear();
        Guid soak = Guid.NewGuid(), door = Guid.NewGuid();
        session.Tree.Add(new() { Id = soak.ToString(), Name = "Soak", Path = "Soak" });
        session.Tree.Add(new() { Id = door.ToString(), Name = "Door", Path = "Door" });
        vm.StepTree.RebuildFromHost();
        var covered = (offer ? OperatorInteractionRequest.ForWait("Soak", "Soak", 90, canSkip: true, running: false)
            : OperatorInteractionRequest.ConfirmOnly("Open the valve")) with
        { ProducerStepId = soak };
        var question = OperatorInteractionRequest.ConfirmOnly("Close the door") with { ProducerStepId = door };
        string Row()
        {
            return vm.StepTree.FindStepById(soak.ToString())!.ChipText;
        }

        session.BeginInteraction(question);
        vm.IngestProgress(new() { Message = question.Message, StepId = door.ToString(), AwaitingOperator = true, InteractionRequest = question, StatusText = "Awaiting operator" });
        if (drawnBetween)
        {
            Draw();
            vm.StepTree.SelectedStep = vm.StepTree.FindStepById(soak.ToString());
            vm.OpenSelectedStepDetail();
            Draw();
        }

        vm.IngestProgress(new() { Message = "", StepId = soak.ToString(), AwaitingOperator = true, InteractionRequest = covered, IsInteractionUpdate = true, StatusText = "Awaiting operator" });
        if (drawnBetween)
        {
            Draw();
            Assert.Equal("Soak", vm.StepDetail.DetailStep?.Name);
            Assert.Equal(("Awaiting", "Awaiting", "Awaiting operator"), (vm.StepDetail.DetailStep!.ChipText, vm.StepDetail.DetailChipText, vm.StepDetail.DetailPrimaryLine));
        }

        var start = new OpenTapProgress { Message = "Running Soak", StepId = soak.ToString(), StepName = "Soak", StepPath = "Soak", StatusText = "Running", Verdict = "NotSet" };
        vm.IngestProgress(start);
        Draw();
        Assert.Equal((question.Id, "Awaiting"), (vm.Interaction.RequestId, Row()));

        // Once the host has its answer, the step runs, also while the other question stays open.
        vm.IngestProgress(new() { Message = "", ClosedInteractionId = covered.Id });
        vm.IngestProgress(start);
        Draw();
        Assert.Equal("Running", Row());
        session.Abort();
    }

    [Theory]
    [InlineData(OperatorPromptSeverity.Normal)]
    [InlineData(OperatorPromptSeverity.Safety)]
    public async Task Prompt_that_covers_an_open_one_waits_before_it_takes_an_answer(OperatorPromptSeverity severity)
    {
        var session = new FakeOpenTapSession();
        var vm = CreateVm(session);
        vm.UiScheduler = action => action();
        TaskCompletionSource settle = new();
        vm.Interaction.SettleDelay = _ => settle.Task;
        var valve = OperatorInteractionRequest.ConfirmOnly("Open the valve") with { Severity = severity };
        var door = OperatorInteractionRequest.ConfirmOnly("Close the door");
        session.BeginInteraction(valve);
        vm.RevealWaitingOperatorRequest();
        Assert.True(vm.Interaction.ActionsReady);

        // A parallel branch asks just before the operator selects Continue, so the click reaches the wrong card.
        session.BeginInteraction(door);
        vm.RevealWaitingOperatorRequest();
        await vm.ContinueOperatorCommand.ExecuteAsync();
        Assert.Null(session.LastInteractionResponse);
        settle.SetResult();
        await WaitUntilAsync(() => vm.Interaction.ActionsReady);

        // A refused answer leaves the prompt open, so the next one covers it again.
        session.AcknowledgeOperatorResponse = _ => Task.FromResult(false);
        settle = new();
        await vm.ContinueOperatorCommand.ExecuteAsync();
        Assert.True(vm.Interaction.ActionsReady);
        var cover = OperatorInteractionRequest.ConfirmOnly("Fit the cover");
        session.BeginInteraction(cover);
        vm.RevealWaitingOperatorRequest();
        Assert.False(vm.Interaction.ActionsReady);
        settle.SetResult();
        await WaitUntilAsync(() => vm.Interaction.ActionsReady);

        // A prompt that arrives while an answer is on its way covers that request if the host then refuses the answer.
        settle = new();
        var reply = new TaskCompletionSource<bool>();
        session.AcknowledgeOperatorResponse = _ => reply.Task;
        var refused = vm.ContinueOperatorCommand.ExecuteAsync();
        var lid = OperatorInteractionRequest.ConfirmOnly("Close the lid");
        session.BeginInteraction(lid);
        vm.RevealWaitingOperatorRequest();
        reply.SetResult(false);
        await refused;
        session.AcknowledgeOperatorResponse = null;
        await vm.ContinueOperatorCommand.ExecuteAsync();
        Assert.Equal((lid.Id, false), (session.PendingInteraction?.Id, vm.Interaction.ActionsReady));
        Assert.NotEqual(lid.Id, session.LastInteractionResponse?.RequestId);
        settle.SetResult();
        await WaitUntilAsync(() => vm.Interaction.ActionsReady);
        settle = new();
        session.AcknowledgeOperatorResponse = _ => Task.FromResult(false);
        await vm.ContinueOperatorCommand.ExecuteAsync();
        Assert.Equal((lid.Id, true), (vm.Interaction.RequestId, vm.Interaction.ActionsReady));
        session.AcknowledgeOperatorResponse = null;

        // What comes back after an answer is ready at once, like any prompt that follows another.
        foreach (var next in new[] { cover, door, valve })
        {
            await vm.ContinueOperatorCommand.ExecuteAsync();
            Assert.Equal((next.Id, true), (vm.Interaction.RequestId, vm.Interaction.ActionsReady));
        }

        Assert.Equal((door.Id, valve.Id), (session.LastInteractionResponse!.RequestId, session.PendingInteraction!.Id));
    }

    [Fact]
    public async Task Paused_reading_says_so_and_the_card_can_resume_it()
    {
        var session = new FakeOpenTapSession();
        var control = new FakeRunControl();
        using var cancellation = new CancellationTokenSource();
        control.AttachRun(cancellation);
        var vm = CreateVm(session, runControl: control);
        vm.UiScheduler = action => action();
        vm.Interaction.SettleDelay = _ => Task.CompletedTask;
        vm.IsRunning = true;
        var request = OperatorInteractionRequest.ConfirmOnly("Adjust") with
        {
            Readout = new("Meter", "V") { Target = 1, LimitLow = 0.995, LimitHigh = 1.005, Format = "F3", RequireInRange = true },
        };
        void Publish(long sequence)
        {
            Assert.True(session.UpdateReadout(request with { ReadoutSequence = sequence, Readout = request.Readout with { Value = 1 } }));
            vm.RevealWaitingOperatorRequest();
        }

        session.BeginInteraction(request);
        Publish(1);
        Assert.True(vm.Interaction.ReadoutReady);
        Assert.Equal((false, null), (vm.Interaction.CanPauseWait, vm.Interaction.ReadoutNote));
        control.Pause();
        session.Pause();
        Assert.Equal((true, "Resume"), (vm.Interaction.CanPauseWait, vm.Interaction.PauseWaitLabel));
        Assert.Contains("Select Resume", vm.Interaction.ReadoutNote, StringComparison.Ordinal);
        Assert.Equal((false, "Meter · Readings paused"), (vm.Interaction.ReadoutReady, vm.Interaction.ReadoutText));
        Publish(2); // A reading that was already on its way does not count.
        Assert.Equal((false, "Meter · Readings paused"), (vm.Interaction.ReadoutReady, vm.Interaction.ReadoutText));
        await vm.ContinueOperatorAttentionAsync();
        Assert.Null(session.LastInteractionResponse);
        Assert.Equal(vm.Interaction.ReadoutNote, vm.Interaction.InteractionValidationError);

        Assert.True(((System.Windows.Input.ICommand)vm.PauseWaitCommand).CanExecute(null));
        await vm.PauseWaitCommand.ExecuteAsync();
        Assert.False(control.IsPaused);
        Assert.Equal((false, null), (vm.Interaction.CanPauseWait, vm.Interaction.ReadoutNote));
        Assert.Equal((false, "Meter · Waiting for a new reading"), (vm.Interaction.ReadoutReady, vm.Interaction.ReadoutText));
        Publish(3);
        Assert.True(vm.Interaction.ReadoutReady);
        await vm.ContinueOperatorAttentionAsync();
        Assert.Equal(3, session.LastInteractionResponse!.ReadoutSequence);
    }

    [Theory]
    [InlineData(OperatorPromptSeverity.Normal, "FIX-42", "B", true)]
    [InlineData(OperatorPromptSeverity.Normal, "FIX-42", "B", false)]
    [InlineData(OperatorPromptSeverity.Safety, "", null, true)]
    public void Offer_that_ends_unanswered_leaves_the_entries_of_the_prompt_behind_it_alone(OperatorPromptSeverity severity, string text, string? choice, bool closedFirst)
    {
        var session = new FakeOpenTapSession();
        var vm = CreateVm(session);
        vm.UiScheduler = action => action();
        vm.Interaction.SettleDelay = _ => Task.CompletedTask;
        var ask = OperatorInteractionRequest.ConfirmOnly("Fit the fixture") with
        {
            Severity = severity,
            Fields = [new() { Id = "fixture", Label = "Fixture" }, new() { Id = "slot", Label = "Slot", Choices = ["A", "B"] }],
        };
        session.BeginInteraction(ask);
        vm.RevealWaitingOperatorRequest();
        vm.Interaction.InteractionFields[0].Value = "FIX-42";
        vm.Interaction.InteractionFields[1].SelectedChoice = "B";
        var offer = OperatorInteractionRequest.ForWait("Soak", "Soak", 90, canSkip: true, running: false);
        session.BeginInteraction(offer);
        vm.RevealWaitingOperatorRequest();
        Assert.Equal(offer.Id, vm.Interaction.RequestId);

        // A Time Guard ends the offer. The operator has not answered anything.
        session.Resume(OperatorInteractionResponse.Skip(offer.Id));
        if (!closedFirst) vm.RevealWaitingOperatorRequest();
        vm.IngestProgress(new OpenTapProgress { Message = string.Empty, ClosedInteractionId = offer.Id });
        if (closedFirst) vm.RevealWaitingOperatorRequest();
        Assert.Equal((ask.Id, true), (vm.Interaction.RequestId, vm.Interaction.IsAwaitingOperator));
        Assert.Equal((text, choice), (vm.Interaction.InteractionFields[0].Value, vm.Interaction.InteractionFields[1].SelectedChoice));
    }

    [Fact]
    public async Task Prompt_that_covers_a_repeated_request_ID_waits_before_it_takes_an_answer()
    {
        var session = new FakeOpenTapSession();
        var vm = CreateVm(session);
        vm.UiScheduler = action => action();
        TaskCompletionSource settle = new();
        vm.Interaction.SettleDelay = _ => settle.Task;
        var valve = OperatorInteractionRequest.ConfirmOnly("Open the valve");
        session.BeginInteraction(valve);
        vm.RevealWaitingOperatorRequest();
        await vm.ContinueOperatorCommand.ExecuteAsync();
        Assert.Null(session.PendingInteraction);

        // The first answer to this ID says nothing about the request that is open now.
        session.BeginInteraction(valve);
        vm.RevealWaitingOperatorRequest();
        Assert.True(vm.Interaction.ActionsReady);
        var door = OperatorInteractionRequest.ConfirmOnly("Close the door") with { Severity = OperatorPromptSeverity.Safety };
        session.BeginInteraction(door);
        vm.RevealWaitingOperatorRequest();
        Assert.False(vm.Interaction.ActionsReady);
        await vm.ContinueOperatorCommand.ExecuteAsync();
        Assert.Null(session.LastInteractionResponse);
        settle.SetResult();
        await WaitUntilAsync(() => vm.Interaction.ActionsReady);
        await vm.ContinueOperatorCommand.ExecuteAsync();
        Assert.Equal(door.Id, session.LastInteractionResponse!.RequestId);
    }

    [Theory]
    [InlineData(OperatorPromptSeverity.Normal, "FIX-42")]
    [InlineData(OperatorPromptSeverity.Safety, "")]
    public async Task Prompt_that_returns_keeps_its_entries_unless_it_is_a_Safety_instruction(OperatorPromptSeverity severity, string kept)
    {
        var session = new FakeOpenTapSession();
        var vm = CreateVm(session);
        vm.UiScheduler = action => action();
        vm.Interaction.SettleDelay = _ => Task.CompletedTask;
        static OperatorInteractionRequest Ask(string message)
        {
            return OperatorInteractionRequest.ConfirmOnly(message) with { Fields = [new() { Id = "fixture", Label = "Fixture" }] };
        }

        OperatorInteractionRequest first = Ask("Fit the fixture") with { Severity = severity }, second = Ask("Scan the cable");
        session.BeginInteraction(first);
        vm.RevealWaitingOperatorRequest();
        vm.Interaction.InteractionFields[0].Value = "FIX-42";
        session.BeginInteraction(second);
        vm.RevealWaitingOperatorRequest();
        Assert.Equal((second.Id, ""), (vm.Interaction.RequestId, vm.Interaction.InteractionFields[0].Value));
        vm.Interaction.InteractionFields[0].Value = "CABLE-7";
        await vm.ContinueOperatorCommand.ExecuteAsync();
        Assert.Equal("CABLE-7", session.LastInteractionResponse!.Values["fixture"]);
        Assert.Equal((first.Id, kept), (vm.Interaction.RequestId, vm.Interaction.InteractionFields[0].Value));

        // The answered prompt is gone. A later one with the same ID starts empty.
        session.BeginInteraction(second);
        vm.RevealWaitingOperatorRequest();
        Assert.Equal((second.Id, ""), (vm.Interaction.RequestId, vm.Interaction.InteractionFields[0].Value));
        session.Abort();
    }

    [Fact]
    public async Task Guarded_prompt_that_returns_waits_for_a_new_reading()
    {
        var session = new FakeOpenTapSession();
        var vm = CreateVm(session);
        vm.UiScheduler = action => action();
        vm.Interaction.SettleDelay = _ => Task.CompletedTask;
        var guarded = OperatorInteractionRequest.ConfirmOnly("Adjust") with
        {
            Readout = new("Meter", "V") { LimitLow = 0.995, LimitHigh = 1.005, Format = "F3", RequireInRange = true },
        };
        var door = OperatorInteractionRequest.ConfirmOnly("Close the door");
        void Publish(long sequence)
        {
            Assert.True(session.UpdateReadout(guarded with { ReadoutSequence = sequence, Readout = guarded.Readout with { Value = 1 } }));
            vm.RevealWaitingOperatorRequest();
        }

        session.BeginInteraction(guarded);
        Publish(1);
        Assert.True(vm.Interaction.ReadoutReady);
        session.BeginInteraction(door);
        vm.RevealWaitingOperatorRequest();
        await vm.ContinueOperatorCommand.ExecuteAsync();

        // The host refuses the reading from before, so the card must not offer it.
        Assert.Equal((guarded.Id, false), (vm.Interaction.RequestId, vm.Interaction.ReadoutReady));
        Assert.EndsWith("unavailable · Waiting for an in-range reading", vm.Interaction.ReadoutText, StringComparison.Ordinal);
        await vm.ContinueOperatorCommand.ExecuteAsync();
        Assert.Equal(door.Id, session.LastInteractionResponse!.RequestId);
        Publish(2);
        Assert.True(vm.Interaction.ReadoutReady);
        await vm.ContinueOperatorCommand.ExecuteAsync();
        Assert.Equal(guarded.Id, session.LastInteractionResponse!.RequestId);
    }

    [Fact]
    public async Task Continue_requests_scroll_to_current_step_after_prompt()
    {
        var openTap = new FakeOpenTapSession
        {
            IsAwaitingOperator = true,
            OperatorPromptMessage = "Install fixture",
        };
        var vm = CreateVm(openTap);
        vm.UiScheduler = action => action();
        await ConfirmReadyAsync(vm);
        await vm.ProgramSelection.RefreshProgramsCommand.ExecuteAsync();
        var leaf = Flatten(vm.StepTree.Hierarchy).First(n => n.Children.Count == 0);
        vm.CurrentStepPath = leaf.Path;
        vm.CurrentStepName = leaf.Name;
        vm.StepTree.SelectedStep = leaf;
        vm.Interaction.IsAwaitingOperator = true;

        var scrollRequests = 0;
        vm.StepTree.RequestScrollToSelectedStep += (_, _) => scrollRequests++;

        await vm.ContinueOperatorCommand.ExecuteAsync();

        Assert.False(vm.Interaction.IsAwaitingOperator);
        Assert.True(scrollRequests >= 1, "Continue should re-anchor the step list after the prompt card collapses.");
        Assert.Equal(leaf.Path, vm.StepTree.SelectedStep?.Path);
    }

    [Fact]
    public async Task Show_this_step_opens_steps_and_jumps_to_the_waiting_row()
    {
        var vm = CreateVm();
        vm.UiScheduler = action => action();
        await ConfirmReadyAsync(vm, "SN-SHOWSTEP");
        await vm.ProgramSelection.RefreshProgramsCommand.ExecuteAsync();
        var leaves = Flatten(vm.StepTree.Hierarchy).Where(n => n.Children.Count == 0).ToList();
        Assert.True(leaves.Count >= 2, "Need a waiting leaf distinct from the selected row.");
        var waiting = leaves[0];
        var other = leaves[^1];
        vm.CurrentStepPath = waiting.Path;
        vm.CurrentStepName = waiting.Name;
        vm.StepTree.SelectedStep = other;
        vm.Workspace.OpenDetails();
        vm.Interaction.IsAwaitingOperator = true;
        vm.Workspace.Refresh();

        Assert.True(vm.Workspace.ShowInteraction);
        Assert.True(vm.Workspace.ShowDetails);

        var scrollRequests = 0;
        vm.StepTree.RequestScrollToSelectedStep += (_, _) => scrollRequests++;
        await vm.ShowCurrentStepCommand.ExecuteAsync();

        Assert.True(vm.Workspace.ShowSteps);
        Assert.Equal(waiting.Path, vm.StepTree.SelectedStep?.Path);
        Assert.True(scrollRequests >= 1, "Show this step should scroll the waiting row into view.");
        Assert.True(vm.Workspace.ShowInteraction);
    }

    [Fact]
    public async Task Awaiting_operator_does_not_change_stage_scope()
    {
        var openTap = new FakeOpenTapSession();
        var vm = CreateVm(openTap);
        vm.UiScheduler = action => action();
        await vm.ProgramSelection.RefreshProgramsCommand.ExecuteAsync();
        vm.ProgramSelection.SelectedProgram =
            vm.ProgramSelection.Programs.First(p => p.Id == "board-demo");
        for (var i = 0; i < 40 && vm.StepTree.Stages.All(s => s.DisplayName != "Power Rails"); i++)
        {
            await Task.Delay(25);
        }

        var powerRails = vm.StepTree.Stages.First(s => s.DisplayName == "Power Rails");
        vm.StepTree.SelectedStage = powerRails;
        var beforeItems = vm.StepTree.StepListItems.Select(i => i.DisplayName).ToList();
        Assert.Contains(beforeItems, n => n.Contains("3V3", StringComparison.OrdinalIgnoreCase));

        var seat = Flatten(vm.StepTree.Hierarchy)
            .First(n => n.Name.Contains("Seat Board", StringComparison.OrdinalIgnoreCase));
        vm.IsRunning = true;
        vm.CurrentStepPath = seat.Path;
        vm.CurrentStepName = seat.Name;
        vm.IngestProgress(new OpenTapProgress
        {
            Message = "Seat the board",
            StepName = seat.Name,
            StepPath = seat.Path,
            AwaitingOperator = true,
            OperatorPromptMessage = "Seat the board in the demo fixture, then Continue.",
            StatusText = "Awaiting operator",
            OverallPercent = 40,
        });

        Assert.True(vm.Interaction.IsAwaitingOperator);
        Assert.Same(powerRails, vm.StepTree.SelectedStage);
        Assert.Equal(beforeItems, [.. vm.StepTree.StepListItems.Select(i => i.DisplayName)]);
        Assert.Equal("Awaiting", vm.HeroChipText);
        Assert.Equal(seat.Name, vm.HeroStepName);
    }

    [Fact]
    public async Task Iteration_progress_appears_on_hero_status_line()
    {
        var vm = CreateVm();
        vm.UiScheduler = action => action();
        vm.IngestProgress(new OpenTapProgress
        {
            Message = "Running Acquire VDC",
            StepName = "Acquire VDC",
            StatusText = "Running",
            OverallPercent = 20,
            IterationIndex = 2,
            IterationTotal = 3,
            IterationText = "2/3",
        });
        await Task.Delay(50);
        Assert.Equal("2/3", vm.IterationText);
        Assert.Contains("iter 2/3", vm.HeroStatusLine, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Fake_EmitLoopProgress_drives_iteration_text()
    {
        var openTap = new FakeOpenTapSession { EmitLoopProgress = true, Delay = TimeSpan.FromMilliseconds(10) };
        var vm = CreateVm(openTap);
        vm.UiScheduler = action => action();
        await vm.ProgramSelection.RefreshProgramsCommand.ExecuteAsync();
        await ConfirmReadyAsync(vm);
        await vm.Run.RunCommand.ExecuteAsync();
        await Task.Delay(80);
        Assert.Equal("3/3", vm.IterationText);
        Assert.Contains("3/3", vm.HeroStatusLine, StringComparison.Ordinal);
    }

    [Fact]
    public void AppendDetailLines_respects_max_per_flush()
    {
        var vm = CreateVm();
        var lines = Enumerable.Range(0, 80).Select(i => $"line {i}").ToList();
        var added = vm.StepDetail.AppendDetailLines(lines, 16);
        Assert.Equal(16, added);
        Assert.Equal(16, vm.StepDetail.DetailLines.Count);
        Assert.Equal("line 0", vm.StepDetail.DetailLines[0]);
        Assert.Equal("line 15", vm.StepDetail.DetailLines[^1]);
    }

    [Fact]
    public async Task Presentation_gauge_tile_appears_for_selected_mean_step()
    {
        var openTap = new FakeOpenTapSession { Delay = TimeSpan.FromMilliseconds(5) };
        var vm = CreateVm(openTap, settings: new AppSettings { PlotRefreshHz = 60 });
        vm.UiScheduler = action => action();
        await vm.ProgramSelection.RefreshProgramsCommand.ExecuteAsync();
        await ConfirmReadyAsync(vm, "SN-GAUGE");
        await vm.Run.RunCommand.ExecuteAsync();
        var mean = Flatten(vm.StepTree.Hierarchy).First(s =>
            s.Children.Count == 0 && s.Name.Contains("Mean", StringComparison.OrdinalIgnoreCase));
        vm.StepTree.SelectedStep = mean;
        var readiness = System.Diagnostics.Stopwatch.StartNew();
        while (!vm.Live.PresentationTiles.Any(tile => tile.Kind == PresentationTileKind.Scalar
            && tile.MetricKey.Contains("mean", StringComparison.OrdinalIgnoreCase) && tile.Value == 1.25))
        {
            Assert.True(readiness.Elapsed < TimeSpan.FromSeconds(5), "Selected mean gauge did not become ready.");
            await Task.Delay(10);
        }

        Assert.True(vm.Live.HasPresentationTiles);
        Assert.Contains(vm.Live.PresentationTiles, t =>
            t.Kind == PresentationTileKind.Scalar
            && t.MetricKey.Contains("mean", StringComparison.OrdinalIgnoreCase));
        Assert.Equal(RunWorkspace.Steps, vm.Workspace.Selected);
        Assert.Equal(1.25, Assert.Single(vm.Live.PresentationTiles, tile => tile.MetricKey == "VDC.mean").Value);
    }

    [Fact]
    public async Task One_ui_flush_keeps_distinct_passbands_from_the_same_step()
    {
        var vm = CreateVm();
        await vm.ProgramSelection.RefreshProgramsCommand.ExecuteAsync();
        var step = Flatten(vm.StepTree.Hierarchy).First(item => item.Children.Count == 0);
        vm.StepTree.SelectedStep = step;
        var queue = new Queue<Action>();
        vm.UiScheduler = queue.Enqueue;
        var now = DateTimeOffset.UtcNow;

        vm.IngestProgress(new OpenTapProgress
        {
            Message = "Curve score",
            StepPath = step.Path,
            Sample = new MeasurementSampleEvent("curve", 0, 97, now, "curve", "passband", "pts", 93, 99.9),
        });
        vm.IngestProgress(new OpenTapProgress
        {
            Message = "Span difference",
            StepPath = step.Path,
            Sample = new MeasurementSampleEvent("span", 0, 0.01, now, "span", "passband", "V", -0.12, 0.12),
        });

        Assert.Single(queue)();
        Assert.Contains(vm.Live.PresentationTiles, tile => tile.MetricKey == "curve" && tile.Value == 97);
        Assert.Contains(vm.Live.PresentationTiles, tile => tile.MetricKey == "span" && tile.Value == 0.01);
    }

    [Fact]
    public async Task Fast_completed_steps_keep_distinct_verdicts_before_the_next_prompt()
    {
        var vm = CreateVm();
        await vm.ProgramSelection.RefreshProgramsCommand.ExecuteAsync();
        var leaves = Flatten(vm.StepTree.Hierarchy).Where(step => step.Children.Count == 0).Take(3).ToArray();
        var queue = new Queue<Action>();
        vm.UiScheduler = queue.Enqueue;

        vm.IngestProgress(new OpenTapProgress
        {
            Message = "First step passed",
            StepPath = leaves[0].Path,
            StepId = leaves[0].Id,
            StepName = leaves[0].Name,
            StatusText = "Pass",
            Verdict = "Pass",
        });
        vm.IngestProgress(new OpenTapProgress
        {
            Message = "Second step passed",
            StepPath = leaves[1].Path,
            StepId = leaves[1].Id,
            StepName = leaves[1].Name,
            StatusText = "Pass",
            Verdict = "Pass",
        });
        vm.IngestProgress(new OpenTapProgress
        {
            Message = "Route evidence",
            StepPath = leaves[0].Path,
            StepId = leaves[0].Id,
            StatusText = "Event",
            KeyValue = "Route evidence",
            Event = new MeasurementEventMark("case.route", 0, "Route evidence", null, leaves[0].Path),
        });
        vm.IngestProgress(new OpenTapProgress
        {
            Message = "Confirm fixture",
            StepPath = leaves[2].Path,
            StepId = leaves[2].Id,
            StepName = leaves[2].Name,
            StatusText = "Awaiting operator",
            AwaitingOperator = true,
        });

        while (queue.TryDequeue(out var action))
        {
            action();
        }

        Assert.Equal("Pass", leaves[0].ChipText);
        Assert.Equal("Pass", leaves[1].ChipText);
        Assert.Equal("NotSet", leaves[2].Verdict);
        Assert.Equal(leaves[2].Path, vm.CurrentStepPath);
        Assert.True(vm.Interaction.IsAwaitingOperator);
    }

    [Fact]
    public async Task Run_without_presentation_metrics_stays_usable_without_tiles()
    {
        var openTap = new FakeOpenTapSession
        {
            Delay = TimeSpan.FromMilliseconds(5),
            ReportPresentationMetrics = false,
            ReportSamples = true,
        };
        var vm = CreateVm(openTap, settings: new AppSettings { PlotRefreshHz = 60 });
        vm.UiScheduler = action => action();
        await vm.ProgramSelection.RefreshProgramsCommand.ExecuteAsync();
        await ConfirmReadyAsync(vm, "SN-NOPRES");
        vm.StepTree.SelectedStep = Flatten(vm.StepTree.Hierarchy).First(step => step.Name == "Acquire VDC");
        await vm.Run.RunCommand.ExecuteAsync();
        await Task.Delay(80);

        Assert.True(vm.Live.HasPlotData);
        Assert.False(vm.Live.HasPresentationTiles);
        Assert.Empty(vm.Live.PresentationTiles);
    }

    [Fact]
    public async Task Only_the_step_with_waveform_data_offers_its_chart()
    {
        var vm = CreateVm(settings: new AppSettings { PlotRefreshHz = 60 });
        vm.UiScheduler = action => action();
        await vm.ProgramSelection.RefreshProgramsCommand.ExecuteAsync();
        await ConfirmReadyAsync(vm, "SN-PLOT");
        const string acquirePath = "Sample Hardware Suite/Voltage Sweep/Acquire VDC";
        for (var i = 0; i < 5; i++)
        {
            vm.IngestProgress(new OpenTapProgress
            {
                Message = $"Sample {i}",
                StepName = "Acquire VDC",
                StepPath = acquirePath,
                Sample = new MeasurementSampleEvent("VDC", i, i * 0.01, DateTimeOffset.UtcNow),
                OverallPercent = i * 10,
            });
        }

        await Task.Delay(50);
        Assert.Equal(RunWorkspace.Steps, vm.Workspace.Selected);

        vm.StepTree.SelectedStep = vm.StepTree.Hierarchy[0];
        Assert.Equal(RunWorkspace.Steps, vm.Workspace.Selected);

        var identity = Flatten(vm.StepTree.Hierarchy).First(s =>
            s.Children.Count == 0 && s.Path.Contains("Identity", StringComparison.OrdinalIgnoreCase));
        vm.StepTree.SelectedStep = identity;
        Assert.Equal(RunWorkspace.Steps, vm.Workspace.Selected);
        Assert.False(vm.Workspace.CanOpenChart);

        var acquire = Flatten(vm.StepTree.Hierarchy).First(s =>
            string.Equals(s.Path, acquirePath, StringComparison.OrdinalIgnoreCase));
        vm.StepTree.SelectedStep = acquire;
        Assert.Equal(RunWorkspace.Steps, vm.Workspace.Selected);
        Assert.True(vm.Live.HasChartData);
        vm.Workspace.OpenChart();
        Assert.True(vm.Workspace.ShowChart);
        vm.StepTree.SelectedStep = identity;
        Assert.False(vm.Workspace.CanOpenChart);
        Assert.True(vm.Workspace.ShowDetails);
    }

    [Fact]
    public async Task Continue_operator_resumes_host()
    {
        var openTap = new FakeOpenTapSession { IsAwaitingOperator = true, OperatorPromptMessage = "Install fixture" };
        var vm = CreateVm(openTap);
        vm.Interaction.IsAwaitingOperator = true;
        vm.Interaction.OperatorPromptMessage = "Install fixture";
        await vm.ContinueOperatorCommand.ExecuteAsync();
        Assert.False(openTap.IsAwaitingOperator);
        Assert.False(vm.Interaction.IsAwaitingOperator);
    }

    [Fact]
    public void Continue_command_requires_awaiting_operator()
    {
        var vm = CreateVm();
        Assert.False(((System.Windows.Input.ICommand)vm.ContinueOperatorCommand).CanExecute(null));
        vm.Interaction.IsAwaitingOperator = true;
        Assert.True(((System.Windows.Input.ICommand)vm.ContinueOperatorCommand).CanExecute(null));
    }

    [Fact]
    public async Task Continue_operator_returns_typed_interaction_values()
    {
        var openTap = new FakeOpenTapSession();
        var request = new OperatorInteractionRequest
        {
            Id = "req-input-1",
            Title = "Install Sweep Fixture",
            Message = "Enter fixture id",
            Fields =
            [
                new OperatorInteractionField
                {
                    Id = "fixtureId",
                    Label = "Fixture id",
                    Kind = OperatorInteractionFieldKind.String,
                    Required = false,
                },
            ],
        };
        openTap.BeginInteraction(request);

        var vm = CreateVm(openTap);
        vm.UiScheduler = action => action();
        vm.IngestProgress(new OpenTapProgress
        {
            Message = request.Message,
            AwaitingOperator = true,
            OperatorPromptMessage = request.Message,
            InteractionRequest = request,
            OverallPercent = 15,
        });
        await Task.Delay(50);

        Assert.True(vm.Interaction.IsAwaitingOperator);
        Assert.True(vm.Interaction.HasInteractionFields);
        Assert.Equal("Install Sweep Fixture", vm.Interaction.InteractionTitle);
        _ = Assert.Single(vm.Interaction.InteractionFields);
        vm.Interaction.InteractionFields[0].Value = "FIXTURE-9";

        await vm.ContinueOperatorCommand.ExecuteAsync();

        Assert.False(vm.Interaction.IsAwaitingOperator);
        Assert.False(vm.Interaction.HasInteractionFields);
        Assert.False(openTap.IsAwaitingOperator);
        Assert.NotNull(openTap.LastInteractionResponse);
        Assert.False(openTap.LastInteractionResponse.Cancelled);
        Assert.Equal("FIXTURE-9", openTap.LastInteractionResponse.Values["fixtureId"]);
    }

    [Fact]
    public async Task Continue_keeps_typed_input_visible_when_the_transport_does_not_acknowledge()
    {
        var openTap = new FakeOpenTapSession();
        var firstReply = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var submitted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        openTap.AcknowledgeOperatorResponse = response =>
        {
            _ = submitted.TrySetResult();
            return firstReply.Task;
        };
        var request = new OperatorInteractionRequest
        {
            Id = "required-retry",
            Title = "Fixture",
            Message = "Enter the fixture ID",
            Fields = [new OperatorInteractionField
            {
                Id = "fixture",
                Label = "Fixture ID",
                Kind = OperatorInteractionFieldKind.String,
                Required = true,
            }],
        };
        var vm = CreateVm(openTap);
        vm.UiScheduler = action => action();
        openTap.BeginInteraction(request);
        vm.RevealWaitingOperatorRequest();
        var input = Assert.Single(vm.Interaction.InteractionFields);
        input.Value = "FIXTURE-0042";

        var first = vm.ContinueOperatorCommand.ExecuteAsync();
        await submitted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(vm.Interaction.IsAwaitingOperator);
        Assert.Same(input, Assert.Single(vm.Interaction.InteractionFields));
        firstReply.SetResult(false);
        await first;

        Assert.True(openTap.IsAwaitingOperator);
        Assert.True(vm.Interaction.IsAwaitingOperator);
        Assert.Equal("FIXTURE-0042", input.Value);
        Assert.Contains("retry", vm.Interaction.InteractionValidationError, StringComparison.Ordinal);

        openTap.AcknowledgeOperatorResponse = null;
        await vm.ContinueOperatorCommand.ExecuteAsync();

        Assert.False(vm.Interaction.IsAwaitingOperator);
        Assert.False(openTap.IsAwaitingOperator);
        Assert.Equal("FIXTURE-0042", openTap.LastInteractionResponse!.Values["fixture"]);
    }

    [Fact]
    public async Task Continue_operator_blocks_when_required_field_empty()
    {
        var openTap = new FakeOpenTapSession();
        var request = new OperatorInteractionRequest
        {
            Id = "req-required",
            Title = "Need serial",
            Message = "Enter serial",
            Fields =
            [
                new OperatorInteractionField
                {
                    Id = "serial",
                    Label = "Serial",
                    Kind = OperatorInteractionFieldKind.String,
                    Required = true,
                },
            ],
        };
        openTap.BeginInteraction(request);

        var vm = CreateVm(openTap);
        vm.UiScheduler = action => action();
        vm.IngestProgress(new OpenTapProgress
        {
            Message = request.Message,
            AwaitingOperator = true,
            OperatorPromptMessage = request.Message,
            InteractionRequest = request,
            OverallPercent = 15,
        });
        await Task.Delay(50);

        await vm.ContinueOperatorCommand.ExecuteAsync();

        Assert.True(vm.Interaction.IsAwaitingOperator);
        Assert.True(openTap.IsAwaitingOperator);
        Assert.Contains("required", vm.Interaction.InteractionValidationError, StringComparison.OrdinalIgnoreCase);
        Assert.Null(openTap.LastInteractionResponse);
    }

    [Fact]
    public async Task Rebuilt_selection_during_program_preparation_cannot_change_the_original_step_id()
    {
        var host = new FakeOpenTapSession();
        var settings = new AppSettings { UseMockVisa = true };
        var vm = CreateVm(host, settings: settings);
        await vm.ProgramSelection.RefreshProgramsCommand.ExecuteAsync();
        await ConfirmReadyAsync(vm, "SN-REBUILT");
        var acquire = Flatten(vm.StepTree.Hierarchy).Single(node => node.Id == SampleProgramFactory.AcquireStepId.ToString());
        vm.StepTree.SelectedStep = acquire;
        var group = host.Tree[0].Children.Single(node => node.Id == "sweep");
        settings.PlanParameterOverrides.Add(new PlanParameterOverride
        {
            PlanId = vm.ProgramSelection.SelectedProgram!.Id,
            MemberKey = OpenTapParameterInfo.FormatStepMemberKey(group.Id, "Enabled"),
            Value = "true",
        });
        host.BeforeParameterOverride = _ =>
        {
            group.Children[0] = new OpenTapStepNode { Id = "replacement", Name = acquire.Name, Path = acquire.Path };
            vm.StepTree.RebuildFromHost(preserveStepPath: acquire.Path);
            return Task.CompletedTask;
        };
        await vm.Run.RunSelectedCommand.ExecuteAsync();
        Assert.Equal("replacement", vm.StepTree.SelectedStep?.Id);
        Assert.Contains("changed", vm.Status, StringComparison.OrdinalIgnoreCase);
        Assert.Null(host.LastStation);
        Assert.Equal(0, host.SelectionRunCount);
    }

    [Fact]
    public async Task Previously_ambiguous_path_cannot_switch_selection_to_the_remaining_sibling()
    {
        var host = new FakeOpenTapSession();
        var siblings = host.Tree[0].Children.Single(group => group.Id == "sweep").Children;
        var original = siblings[0];
        siblings.Add(new OpenTapStepNode { Id = "renamed", Path = original.Path, Name = original.Name });
        var vm = CreateVm(host, settings: new AppSettings { UseMockVisa = true });
        await vm.ProgramSelection.RefreshProgramsCommand.ExecuteAsync();
        await ConfirmReadyAsync(vm, "SN-AMBIGUOUS");
        var second = Flatten(vm.StepTree.Hierarchy).Single(step => step.Id == "renamed");
        siblings[^1] = new OpenTapStepNode { Id = "renamed", Path = original.Path + " B", Name = original.Name + " B" };
        vm.StepTree.SelectedStep = second;
        Assert.True(vm.StepTree.IsSelectedStepVisible());
        Assert.Equal(original.Id, OpenTapStepNode.Resolve(host.StepTree, second.Path)!.Id);
        await vm.Run.RunSelectedCommand.ExecuteAsync();
        Assert.Equal(0, host.SelectionRunCount);
        Assert.Null(host.LastStation);
        Assert.Contains("changed", vm.Status, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData("before-display")]
    [InlineData("before-save")]
    [InlineData("wrong-member")]
    [InlineData("wrong-step")]
    public async Task Station_fields_must_match_the_displayed_owner_before_read_and_save(string change)
    {
        var host = new FakeOpenTapSession();
        var store = new FakeSettingsStore { AppSettings = { IsEngineerDebugMode = true, UseMockVisa = true } };
        var vm = CreateVm(host, settings: store.AppSettings, settingsStore: store);
        vm.IsEngineerDebugMode = true;
        await vm.ProgramSelection.RefreshProgramsCommand.ExecuteAsync();
        await ConfirmReadyAsync(vm, "SN-STALE-FIELDS");
        var acquire = Flatten(vm.StepTree.Hierarchy).Single(node => node.Id == SampleProgramFactory.AcquireStepId.ToString());
        var siblings = host.Tree[0].Children.Single(group => group.Id == "sweep").Children;
        var other = siblings[1];
        void Exchange()
        {
            siblings[0] = new OpenTapStepNode { Id = acquire.Id, Name = other.Name, Path = other.Path };
            siblings[1] = new OpenTapStepNode { Id = other.Id, Name = acquire.Name, Path = acquire.Path };
        }

        if (change == "before-display") Exchange();
        if (change is "wrong-step" or "wrong-member")
        {
            host.ParameterCatalog.Add(new OpenTapParameterInfo
            {
                MemberKey = OpenTapParameterInfo.FormatStepMemberKey(change == "wrong-member" ? other.Id : acquire.Id, "Enabled"),
                StepId = change == "wrong-step" ? other.Id : acquire.Id,
                StepPath = acquire.Path,
                DisplayName = "Enabled",
                Value = "false",
            });
        }

        vm.StepTree.SelectedStep = acquire;
        vm.StationOverrides.RefreshParameterFields();
        if (change == "before-save")
        {
            Assert.True(vm.StationOverrides.HasParameterFields);
            Exchange();
        }
        else
        {
            Assert.Empty(vm.StationOverrides.ParameterFields);
        }

        await vm.StationOverrides.ApplyParametersCommand.ExecuteAsync();
        Assert.Empty(host.ParameterValues);
        Assert.Empty(store.AppSettings.PlanParameterOverrides);
        Assert.Equal(0, store.SaveAppCount);
        Assert.All(siblings, node => Assert.True(node.Enabled));
    }

    [Theory]
    [InlineData("display")]
    [InlineData("parameters")]
    [InlineData("overlay")]
    public async Task Unavailable_program_cannot_borrow_the_previous_programs_step_settings(string action)
    {
        var host = new FakeOpenTapSession();
        var store = new FakeSettingsStore { AppSettings = { IsEngineerDebugMode = true, UseMockVisa = true } };
        var vm = CreateVm(host, settings: store.AppSettings, settingsStore: store);
        vm.IsEngineerDebugMode = true;
        await vm.ProgramSelection.RefreshProgramsCommand.ExecuteAsync();
        await ConfirmReadyAsync(vm, "SN-UNAVAILABLE");
        var original = vm.ProgramSelection.SelectedProgram!;
        var step = Flatten(vm.StepTree.Hierarchy).Single(node => node.Id == SampleProgramFactory.AcquireStepId.ToString());
        vm.StepTree.SelectedStep = step;
        Assert.True(vm.StationOverrides.HasParameterFields);
        var slot = Assert.Single(host.Slots);
        var resource = slot.ResourceName;
        vm.ProgramSelection.SelectedProgram = new ProgramItemViewModel
        {
            Id = "invalid-sidecar",
            DisplayName = "Invalid sidecar",
            Path = original.Path,
            LoadKind = original.LoadKind,
            ReportDeclarationError = "Invalid report declaration.",
        };
        await ((IRunBoardHost)vm).LoadSelectedProgramAsync();
        await vm.SessionPanel.ConfirmSessionCommand.ExecuteAsync();
        Assert.False(vm.IsSelectedProgramReady);
        Assert.False(vm.SessionPanel.SessionBlocked);
        Assert.Contains("Invalid report declaration", vm.ProgramDetailsText);
        vm.StepTree.SelectedStep = null;
        vm.StepTree.SelectedStep = step;
        vm.OpenSelectedStepDetail();
        if (action == "parameters")
            await vm.StationOverrides.ApplyParametersCommand.ExecuteAsync();
        if (action == "overlay")
        {
            vm.StationOverrides.DebugStepEnabled = false;
            vm.StationOverrides.DebugSlotName = slot.Name;
            vm.StationOverrides.DebugResource = "MOCK::WRONG";
            vm.StationOverrides.ApplyDebugPatch();
        }

        Assert.Empty(host.ParameterValues);
        Assert.Empty(store.AppSettings.PlanParameterOverrides);
        Assert.Equal(0, store.SaveAppCount);
        Assert.True(OpenTapStepNode.Resolve(host.StepTree, step.Path)!.Enabled);
        Assert.Equal(resource, slot.ResourceName);
        Assert.Empty(vm.StationOverrides.ParameterFields);
        Assert.False(vm.StationOverrides.HasParameterFields);
        Assert.Empty(vm.StepDetail.ConditionSummary);

        vm.ProgramSelection.SelectedProgram = original;
        await ((IRunBoardHost)vm).LoadSelectedProgramAsync();
        Assert.True(vm.IsSelectedProgramReady);
        vm.StepTree.SelectedStep = Flatten(vm.StepTree.Hierarchy).Single(node => node.Id == step.Id);
        Assert.True(vm.StationOverrides.HasParameterFields);
        Assert.Contains("Samples=", vm.StepDetail.ConditionSummary);
        await vm.StationOverrides.ApplyParametersCommand.ExecuteAsync();
        Assert.Equal(1, store.SaveAppCount);
        Assert.NotEmpty(store.AppSettings.PlanParameterOverrides);
        Assert.All(store.AppSettings.PlanParameterOverrides, item => Assert.Equal(original.Id, item.PlanId));
    }

    [Fact]
    public async Task Exchanged_step_names_cannot_display_another_steps_setup_conditions()
    {
        var host = new FakeOpenTapSession();
        var vm = CreateVm(host, settings: new AppSettings { IsEngineerDebugMode = true, UseMockVisa = true });
        vm.IsEngineerDebugMode = true;
        await vm.ProgramSelection.RefreshProgramsCommand.ExecuteAsync();
        var step = Flatten(vm.StepTree.Hierarchy).Single(node => node.Id == SampleProgramFactory.AcquireStepId.ToString());
        vm.StepTree.SelectedStep = step;
        Assert.Contains("Samples=", vm.StepDetail.ConditionSummary);
        var siblings = host.Tree[0].Children.Single(group => group.Id == "sweep").Children;
        var other = siblings[1];
        siblings[0] = new OpenTapStepNode { Id = step.Id, Name = other.Name, Path = other.Path };
        siblings[1] = new OpenTapStepNode { Id = other.Id, Name = step.Name, Path = step.Path };
        vm.OpenSelectedStepDetail();
        Assert.Empty(vm.StepDetail.ConditionSummary);
        vm.StepTree.SelectedStep = null;
        vm.StepTree.SelectedStep = step;
        Assert.Empty(vm.StepDetail.ConditionSummary);
        Assert.Empty(vm.StationOverrides.ParameterFields);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Saving_sample_count_keeps_optional_numbers_blank_on_the_actual_plan(bool isolated)
    {
        var directory = Directory.CreateTempSubdirectory("optional-limit-");
        try
        {
            var settings = new FakeSettingsStore
            {
                AppSettings = { IsEngineerDebugMode = true, UseMockVisa = true, CrashEnabled = false, DataDirectory = directory.FullName },
            };
            using var worker = isolated ? new OpenTap.Host.Worker.OpenTapWorkerClient(settings.AppSettings) : null;
            IOpenTapSession host = isolated ? worker! : new OpenTapSession(settings.AppSettings);
            using var store = new FakeRunStore();
            var vm = new RunTestViewModel(host, host, host, new OperatorSession(), new FakeRunControl(),
                new FakeReportService(), store, settings.AppSettings, settings)
            { IsEngineerDebugMode = true, UiScheduler = action => action() };
            var panel = vm.StationOverrides;
            await vm.ProgramSelection.RefreshProgramsCommand.ExecuteAsync();
            var step = Flatten(vm.StepTree.Hierarchy).Single(node => node.Id == SampleProgramFactory.AcquireStepId.ToString());
            vm.StepTree.SelectedStep = step;
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            while (!panel.HasParameterFields) await Task.Delay(10, timeout.Token);
            InteractionFieldViewModel Field(string member)
            {
                return panel.ParameterFields.Single(f => f.Id == OpenTapParameterInfo.FormatStepMemberKey(step.Id, member));
            }

            Assert.Empty(Field("LimitLow").Value);
            Assert.Empty(Field("LimitHigh").Value);
            Assert.Empty(Field("DwellLimitMs").Value);
            Field("SampleCount").Value = "24";
            await panel.ApplyParametersCommand.ExecuteAsync();
            Assert.True(vm.IsSelectedProgramReady, vm.Status);
            Assert.Equal(1, settings.SaveAppCount);
            Assert.DoesNotContain(settings.AppSettings.PlanParameterOverrides, ov => ov.MemberKey == Field("LimitHigh").Id);
            Field("LimitLow").Value = "1.25";
            await panel.ApplyParametersCommand.ExecuteAsync();
            Assert.True(vm.IsSelectedProgramReady, vm.Status);
            Assert.Equal(2, settings.SaveAppCount);
            await vm.ProgramSelection.RefreshProgramsCommand.ExecuteAsync();
            Assert.True(vm.IsSelectedProgramReady, vm.ProgramDetailsText);
            vm.StepTree.SelectedStep = Flatten(vm.StepTree.Hierarchy).Single(node => node.Id == step.Id);
            while (!panel.HasParameterFields) await Task.Delay(10, timeout.Token);
            Assert.Equal("24", Field("SampleCount").Value);
            Assert.Equal("1.25", Field("LimitLow").Value);
            Assert.Empty(Field("LimitHigh").Value);
            Assert.Empty(Field("DwellLimitMs").Value);

            Field("LimitLow").Value = "invalid";
            await panel.ApplyParametersCommand.ExecuteAsync();
            Assert.False(vm.IsSelectedProgramReady);
            Assert.Equal(2, settings.SaveAppCount);
            Assert.Equal("1.25", settings.AppSettings.PlanParameterOverrides.Single(ov => ov.MemberKey.EndsWith("/LimitLow", StringComparison.Ordinal)).Value);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public Task Preserve_live_measurements_on_resource_change_despite_saved_parameter_replay(bool isolated, bool acquire) =>
        CheckResourceReplayAsync(isolated, acquire, refusal: null);

    [Theory]
    [InlineData(false, false, "resource")]
    [InlineData(false, false, "number")]
    [InlineData(false, true, "resource")]
    [InlineData(false, true, "number")]
    [InlineData(true, false, "resource")]
    [InlineData(true, false, "number")]
    [InlineData(true, true, "resource")]
    [InlineData(true, true, "number")]
    [InlineData(false, false, "approval")]
    [InlineData(false, true, "approval")]
    [InlineData(true, false, "approval")]
    [InlineData(true, true, "approval")]
    public Task Refused_overlay_keeps_the_live_measurement_for_a_corrected_retry(bool isolated, bool acquire, string refusal) =>
        CheckResourceReplayAsync(isolated, acquire, refusal);

    private sealed class ExpiredCheck : IStationHealthGate
    {
        private readonly DateTimeOffset _now = DateTimeOffset.UtcNow;
        public StationHealthGateResult Evaluate(StationHealthGateRequest program, IClock clock) => new()
        {
            Verdict = StationHealthVerdicts.Pass,
            Level = StationHealthGateLevels.Block,
            Evidence = new(FileStationHealthStore.DefaultProfileId, "health", "prior", StationHealthSources.Recalled,
                _now.AddDays(-2), _now.AddDays(-1), Training: true)
        };
    }

    private static async Task CheckResourceReplayAsync(bool isolated, bool acquire, string? refusal)
    {
        var directory = Directory.CreateTempSubdirectory("live-measurements-");
        try
        {
            var settings = new FakeSettingsStore
            {
                AppSettings = { IsEngineerDebugMode = true, UseMockVisa = true, CrashEnabled = false, DataDirectory = directory.FullName },
            };
            using var worker = isolated ? new OpenTap.Host.Worker.OpenTapWorkerClient(settings.AppSettings) : null;
            IOpenTapSession host = isolated ? worker! : new OpenTapSession(settings.AppSettings);
            using var store = new FakeRunStore();
            var vm = new RunTestViewModel(host, host, host, new OperatorSession(), new FakeRunControl(),
                new FakeReportService(), store, settings.AppSettings, settings,
                stationHealthGate: refusal == "approval" ? new ExpiredCheck() : null)
            { IsEngineerDebugMode = true, UiScheduler = action => action() };
            await vm.ProgramSelection.RefreshProgramsCommand.ExecuteAsync();
            await ConfirmReadyAsync(vm, "SN-LIVE");
            var id = (acquire ? SampleProgramFactory.AcquireStepId : SampleProgramFactory.MeanGteStepId).ToString();
            var key = OpenTapParameterInfo.FormatStepMemberKey(id, acquire ? "SampleCount" : "Threshold");
            var saved = acquire ? "24" : "100";
            var entry = new PlanParameterOverride { PlanId = vm.ProgramSelection.SelectedProgram!.Id, MemberKey = key, Value = saved };
            settings.AppSettings.PlanParameterOverrides.Add(entry);
            Assert.True(host.TrySetParameter(key, saved));
            var step = Flatten(vm.StepTree.Hierarchy).Single(node => node.Id == id);
            vm.StepTree.SelectedStep = step;
            var panel = vm.StationOverrides;
            panel.DebugSlotName = "DMM";
            panel.DebugResource = "MOCK::FIRST";
            if (acquire) panel.DebugSampleCount = 7;
            else panel.DebugThreshold = -100;
            panel.ApplyDebugPatch();
            var temporary = acquire ? "7" : "-100";
            Assert.True(host.TryGetParameter(key, out var live));
            Assert.Equal(temporary, live);
            panel.DebugSampleCountText = panel.DebugThresholdText = string.Empty;
            if (refusal is not null)
            {
                var setup = vm.StepDetail.ConditionSummary;
                var approvals = 0;
                if (refusal == "approval")
                {
                    vm.Run.RequestHealthApproval = (_, identity) =>
                    {
                        if (++approvals == 1) panel.DebugResource = string.Empty;
                        return Task.FromResult<StationHealthApproval?>(new(identity!, "QA-132"));
                    };
                }
                else if (refusal == "resource")
                {
                    panel.DebugResource = "  ";
                }
                else if (acquire)
                {
                    panel.DebugSampleCountText = "bad";
                }
                else
                {
                    panel.DebugThresholdText = "bad";
                }

                await vm.Run.RunSelectedCommand.ExecuteAsync();
                if (refusal == "approval") Assert.Equal(1, approvals);
                Assert.True(string.IsNullOrWhiteSpace(vm.LastRunId), vm.Status);
                Assert.True(vm.IsSelectedProgramReady, vm.Status);
                Assert.True(host.TryGetParameter(key, out var untouched));
                Assert.Equal(temporary, untouched);
                Assert.Equal(setup, vm.StepDetail.ConditionSummary);
                Assert.Equal("MOCK::FIRST", host.InstrumentSlots.Single(slot => slot.Name == "DMM").ResourceName);
                panel.DebugSampleCountText = panel.DebugThresholdText = string.Empty;
            }
            panel.DebugResource = "MOCK::SECOND";
            await vm.Run.RunSelectedCommand.ExecuteAsync();
            Assert.False(string.IsNullOrWhiteSpace(vm.LastRunId), vm.Status);
            var record = Assert.IsType<TestRunRecord>(await store.LoadAsync(vm.LastRunId!));
            var readings = record.Samples.Count(sample => sample.MetricKey == "VDC");
            Assert.True(host.TryGetParameter(key, out var current));
            Assert.True(current == temporary && record.Result == RunResult.Passed && (!acquire || readings == 7),
                $"Saved={saved}, requested={temporary}, actual={current}, readings={readings}, verdict={record.Result}. {vm.Status}");
            Assert.Equal("MOCK::SECOND", host.InstrumentSlots.Single(slot => slot.Name == "DMM").ResourceName);
            Assert.True(host.TryGetStepConditionSummary(step.Path, out var summary));
            Assert.Equal(summary, vm.StepDetail.ConditionSummary);
            Assert.Equal(saved, entry.Value);
            using var ready = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            while (!panel.HasParameterFields) await Task.Delay(10, ready.Token);
            Assert.False(panel.ParameterFields.Single(field => field.Id == key).IsReadOnly);
            await vm.ProgramSelection.RefreshProgramsCommand.ExecuteAsync();
            Assert.True(host.TryGetParameter(key, out var reloaded));
            Assert.Equal(saved, reloaded);
        }
        finally { directory.Delete(recursive: true); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Invalid_saved_acquisition_count_blocks_replay_until_corrected(bool isolated)
    {
        var directory = Directory.CreateTempSubdirectory("saved-count-");
        try
        {
            var settings = new FakeSettingsStore
            {
                AppSettings = { IsEngineerDebugMode = true, UseMockVisa = true, CrashEnabled = false, DataDirectory = directory.FullName },
            };
            using var worker = isolated ? new OpenTap.Host.Worker.OpenTapWorkerClient(settings.AppSettings) : null;
            IOpenTapSession host = isolated ? worker! : new OpenTapSession(settings.AppSettings);
            using var store = new FakeRunStore();
            var vm = new RunTestViewModel(host, host, host, new OperatorSession(), new FakeRunControl(),
                new FakeReportService(), store, settings.AppSettings, settings)
            { IsEngineerDebugMode = true, UiScheduler = action => action() };
            await vm.ProgramSelection.RefreshProgramsCommand.ExecuteAsync();
            var entry = new PlanParameterOverride
            {
                PlanId = vm.ProgramSelection.SelectedProgram!.Id,
                MemberKey = OpenTapParameterInfo.FormatStepMemberKey(SampleProgramFactory.AcquireStepId.ToString(), "SampleCount"),
                Value = "0",
            };
            settings.AppSettings.PlanParameterOverrides.Add(entry);
            await vm.ProgramSelection.RefreshProgramsCommand.ExecuteAsync();
            Assert.False(vm.IsSelectedProgramReady);
            Assert.Contains("SampleCount", vm.ProgramDetailsText);
            Assert.False(vm.CanStartRun);
            entry.Value = "1";
            await vm.ProgramSelection.RefreshProgramsCommand.ExecuteAsync();
            Assert.True(vm.IsSelectedProgramReady, vm.ProgramDetailsText);
            Assert.True(host.TryGetParameter(entry.MemberKey, out var count));
            Assert.Equal("1", count);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Theory]
    [InlineData(true, "SampleCount", "0")]
    [InlineData(false, "SampleCount", "0")]
    [InlineData(true, "SampleCount", "-1")]
    [InlineData(false, "SampleCount", "-1")]
    [InlineData(true, "IntervalMs", "-1")]
    [InlineData(false, "IntervalMs", "-1")]
    [InlineData(true, "DwellLimitMs", "-1")]
    [InlineData(false, "DwellLimitMs", "-1")]
    [InlineData(false, "LimitLow", "NaN")]
    [InlineData(true, "LimitLow", "NaN")]
    [InlineData(false, "LimitHigh", "1e999")]
    [InlineData(true, "LimitHigh", "1e999")]
    [InlineData(false, "SampleCount", "24.9")]
    [InlineData(true, "SampleCount", "24.9")]
    [InlineData(false, "SampleCount", "2147483648")]
    [InlineData(true, "SampleCount", "2147483648")]
    public async Task Invalid_numeric_override_never_replaces_saved_measurement_settings(bool isolated, string member, string invalid)
    {
        var directory = Directory.CreateTempSubdirectory("invalid-number-");
        try
        {
            var settings = new FakeSettingsStore
            {
                AppSettings = { IsEngineerDebugMode = true, UseMockVisa = true, CrashEnabled = false, DataDirectory = directory.FullName },
            };
            using var worker = isolated ? new OpenTap.Host.Worker.OpenTapWorkerClient(settings.AppSettings) : null;
            IOpenTapSession host = isolated ? worker! : new OpenTapSession(settings.AppSettings);
            using var store = new FakeRunStore();
            var vm = new RunTestViewModel(host, host, host, new OperatorSession(), new FakeRunControl(),
                new FakeReportService(), store, settings.AppSettings, settings)
            { IsEngineerDebugMode = true, UiScheduler = action => action() };
            var panel = vm.StationOverrides;
            var id = SampleProgramFactory.AcquireStepId.ToString();
            async Task ReloadAsync()
            {
                await vm.ProgramSelection.RefreshProgramsCommand.ExecuteAsync();
                Assert.True(vm.IsSelectedProgramReady, vm.ProgramDetailsText);
                vm.StepTree.SelectedStep = Flatten(vm.StepTree.Hierarchy).Single(node => node.Id == id);
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
                while (!panel.HasParameterFields) await Task.Delay(10, timeout.Token);
            }

            InteractionFieldViewModel Field(string name)
            {
                return panel.ParameterFields.Single(f => f.Id == OpenTapParameterInfo.FormatStepMemberKey(id, name));
            }

            await ReloadAsync();
            Field("LimitLow").Value = "1.5";
            Field("SampleCount").Value = "24";
            await panel.ApplyParametersCommand.ExecuteAsync();
            Assert.True(vm.IsSelectedProgramReady, vm.Status);
            var saved = settings.AppSettings.PlanParameterOverrides.Select(ov => (ov.MemberKey, ov.Value)).ToArray();
            Field("IntervalMs").Value = "15";
            Field(member).Value = invalid;
            await panel.ApplyParametersCommand.ExecuteAsync();
            Assert.False(vm.IsSelectedProgramReady, vm.Status);
            Assert.Equal(1, settings.SaveAppCount);
            Assert.Equal(saved, settings.AppSettings.PlanParameterOverrides.Select(ov => (ov.MemberKey, ov.Value)));
            await ReloadAsync();
            Assert.Equal("5", Field("IntervalMs").Value);
            Assert.Equal("1.5", Field("LimitLow").Value);
            Assert.Empty(Field("LimitHigh").Value);
            Assert.Equal("24", Field("SampleCount").Value);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task Isolated_mock_worker_refuses_negative_sample_count_and_preserves_saved_values()
    {
        var directory = Directory.CreateTempSubdirectory("negative-sample-count-");
        try
        {
            var settings = new FakeSettingsStore
            {
                AppSettings = { IsEngineerDebugMode = true, UseMockVisa = true, CrashEnabled = false, DataDirectory = directory.FullName },
            };
            using var worker = new OpenTap.Host.Worker.OpenTapWorkerClient(settings.AppSettings);
            using var store = new FakeRunStore();
            var vm = new RunTestViewModel(worker, worker, worker, new OperatorSession(), new FakeRunControl(),
                new FakeReportService(), store, settings.AppSettings, settings)
            {
                IsEngineerDebugMode = true,
                UiScheduler = action => action(),
            };
            var panel = vm.StationOverrides;
            var stepId = SampleProgramFactory.AcquireStepId.ToString();
            var memberKey = OpenTapParameterInfo.FormatStepMemberKey(stepId, "SampleCount");

            await vm.ProgramSelection.RefreshProgramsCommand.ExecuteAsync();
            vm.StepTree.SelectedStep = Flatten(vm.StepTree.Hierarchy).Single(node => node.Id == stepId);
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            while (!panel.HasParameterFields)
            {
                await Task.Delay(10, timeout.Token);
            }

            Assert.All(panel.ParameterFields, field => Assert.StartsWith(stepId + "/", field.Id, StringComparison.Ordinal));
            var sampleCount = panel.ParameterFields.Single(field => field.Id == memberKey);
            sampleCount.Value = "24";
            await panel.ApplyParametersCommand.ExecuteAsync();
            Assert.True(vm.IsSelectedProgramReady, vm.Status);
            var saved = settings.AppSettings.PlanParameterOverrides
                .Select(item => (item.PlanId, item.MemberKey, item.Value))
                .ToArray();
            Assert.Contains(saved, entry => entry.MemberKey == memberKey && entry.Value == "24");
            var saveCount = settings.SaveAppCount;

            sampleCount.Value = "-1";
            await panel.ApplyParametersCommand.ExecuteAsync();

            Assert.False(vm.IsSelectedProgramReady, vm.Status);
            Assert.Equal(saveCount, settings.SaveAppCount);
            Assert.Equal(saved, settings.AppSettings.PlanParameterOverrides
                .Select(item => (item.PlanId, item.MemberKey, item.Value)));
            Assert.True(worker.TryGetParameter(memberKey, out var retained));
            Assert.Equal("24", retained);

            await vm.ProgramSelection.RefreshProgramsCommand.ExecuteAsync();
            Assert.True(vm.IsSelectedProgramReady, vm.ProgramDetailsText);
            vm.StepTree.SelectedStep = Flatten(vm.StepTree.Hierarchy).Single(node => node.Id == stepId);
            while (!panel.HasParameterFields)
            {
                await Task.Delay(10, timeout.Token);
            }
            Assert.Equal("24", panel.ParameterFields.Single(field => field.Id == memberKey).Value);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task Unconfirmed_measurement_setting_blocks_every_dispatch_until_reload(bool acquire, bool runSelected)
    {
        var host = new FakeOpenTapSession { LoseMeasurementReply = true };
        var vm = CreateVm(host, settings: new AppSettings { IsEngineerDebugMode = true, UseMockVisa = true });
        vm.IsEngineerDebugMode = true;
        await vm.ProgramSelection.RefreshProgramsCommand.ExecuteAsync();
        await ConfirmReadyAsync(vm);
        var id = acquire ? SampleProgramFactory.AcquireStepId : SampleProgramFactory.MeanGteStepId;
        var step = Flatten(vm.StepTree.Hierarchy).Single(node => node.Id == id.ToString());
        vm.StepTree.SelectedStep = step;
        var panel = vm.StationOverrides;
        panel.DebugSlotName = host.InstrumentSlots[0].Name;
        panel.DebugSampleCount = 51;
        panel.DebugIntervalMs = 5;
        panel.DebugThreshold = 2.5;
        if (runSelected) await vm.Run.RunSelectedCommand.ExecuteAsync();
        else panel.ApplyDebugPatch();
        if (acquire) Assert.Equal((step.Path, 51, 5), host.LastAcquirePatch);
        else Assert.Equal((step.Path, 2.5), host.LastThresholdPatch);
        Assert.False(vm.IsSelectedProgramReady);
        Assert.Contains("Reload the plan", vm.Status);
        host.LoseMeasurementReply = false;
        await vm.Run.RunSelectedCommand.ExecuteAsync();
        await vm.Run.RunCommand.ExecuteAsync();
        Assert.Null(host.LastStation);
        Assert.Equal(0, host.RunCount);
        Assert.Equal(0, host.SelectionRunCount);
        await vm.ProgramSelection.RefreshProgramsCommand.ExecuteAsync();
        Assert.True(vm.IsSelectedProgramReady);
    }

    [Fact]
    public async Task Unconfirmed_parameter_mask_write_blocks_both_runs_and_does_not_save_partial_settings()
    {
        var host = new FakeOpenTapSession { LoseEnabledReply = true };
        var store = new FakeSettingsStore { AppSettings = { IsEngineerDebugMode = true, UseMockVisa = true } };
        var vm = CreateVm(host, settings: store.AppSettings, settingsStore: store);
        vm.IsEngineerDebugMode = true;
        await vm.ProgramSelection.RefreshProgramsCommand.ExecuteAsync();
        await ConfirmReadyAsync(vm, "SN-UNCONFIRMED");
        var acquire = Flatten(vm.StepTree.Hierarchy).Single(node => node.Id == SampleProgramFactory.AcquireStepId.ToString());
        vm.StepTree.SelectedStep = acquire;
        vm.StationOverrides.ParameterFields.Single(field => field.Id.EndsWith("/Enabled", StringComparison.Ordinal)).BoolValue = false;
        await vm.StationOverrides.ApplyParametersCommand.ExecuteAsync();
        Assert.False(OpenTapStepNode.Resolve(host.StepTree, acquire.Path)!.Enabled);
        Assert.Empty(vm.StationOverrides.ParameterFields);
        var slot = Assert.Single(host.Slots);
        var resource = slot.ResourceName;
        vm.StationOverrides.DebugSlotName = slot.Name;
        vm.StationOverrides.DebugResource = "MOCK::REFUSED";
        vm.StationOverrides.DebugStepEnabled = true;
        vm.StationOverrides.ApplyDebugPatch();
        await vm.StationOverrides.ApplyParametersCommand.ExecuteAsync();
        Assert.False(OpenTapStepNode.Resolve(host.StepTree, acquire.Path)!.Enabled);
        Assert.Equal(resource, slot.ResourceName);
        await vm.Run.RunCommand.ExecuteAsync();
        await vm.Run.RunSelectedCommand.ExecuteAsync();
        Assert.Equal(0, host.RunCount);
        Assert.Equal(0, host.SelectionRunCount);
        Assert.Null(host.LastStation);
        Assert.Empty(store.AppSettings.PlanParameterOverrides);
        Assert.Equal(0, store.SaveAppCount);
        Assert.False(vm.IsSelectedProgramReady);
        Assert.Contains("Reload the plan", vm.ProgramAvailabilityMessage);
        host.ThrowOnLoad = true;
        await vm.ProgramSelection.RefreshProgramsCommand.ExecuteAsync();
        Assert.False(vm.IsSelectedProgramReady);
        host.LoseEnabledReply = host.ThrowOnLoad = false;
        await vm.ProgramSelection.RefreshProgramsCommand.ExecuteAsync();
        Assert.True(vm.IsSelectedProgramReady);
        Assert.True(OpenTapStepNode.Resolve(host.StepTree, acquire.Path)!.Enabled);
    }

    [Fact]
    public async Task Station_overrides_panel_lists_and_applies_in_engineer_mode()
    {
        var openTap = new FakeOpenTapSession();
        var settingsStore = new FakeSettingsStore { AppSettings = { IsEngineerDebugMode = true } };
        var vm = CreateVm(openTap, settings: settingsStore.AppSettings, settingsStore: settingsStore);
        vm.IsEngineerDebugMode = true;
        await vm.ProgramSelection.RefreshProgramsCommand.ExecuteAsync();
        await ConfirmReadyAsync(vm, "SN-PARAM");

        var acquire = Flatten(vm.StepTree.Hierarchy).First(s =>
            s.Children.Count == 0 && s.Name.Contains("Acquire", StringComparison.OrdinalIgnoreCase));
        vm.StepTree.SelectedStep = acquire;

        Assert.True(vm.StationOverrides.HasParameterFields);
        Assert.Contains(vm.StationOverrides.ParameterFields, f => f.Label.Contains("Sample", StringComparison.OrdinalIgnoreCase));
        var sampleField = vm.StationOverrides.ParameterFields.First(f => f.Id.EndsWith("/SampleCount", StringComparison.OrdinalIgnoreCase));
        sampleField.Value = "24";

        await vm.StationOverrides.ApplyParametersCommand.ExecuteAsync();

        Assert.Equal(1, settingsStore.SaveAppCount);
        Assert.True(openTap.TryGetParameter(sampleField.Id, out var value));
        Assert.Equal("24", value);
        Assert.Contains(settingsStore.AppSettings.PlanParameterOverrides, o =>
            string.Equals(o.PlanId, "sample", StringComparison.OrdinalIgnoreCase)
            && string.Equals(o.MemberKey, sampleField.Id, StringComparison.OrdinalIgnoreCase)
            && o.Value == "24");
        Assert.Contains("station override", vm.Status, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Station_overrides_shows_annotation_mixin_group_on_identity()
    {
        var openTap = new FakeOpenTapSession();
        var vm = CreateVm(openTap, settings: new AppSettings { IsEngineerDebugMode = true });
        vm.IsEngineerDebugMode = true;
        await vm.ProgramSelection.RefreshProgramsCommand.ExecuteAsync();
        await ConfirmReadyAsync(vm, "SN-MIXIN");

        var identity = Flatten(vm.StepTree.Hierarchy).First(s =>
            s.Children.Count == 0 && s.Name.Contains("Identity", StringComparison.OrdinalIgnoreCase));
        vm.StepTree.SelectedStep = identity;

        Assert.True(vm.StationOverrides.HasParameterFields);
        Assert.Contains(vm.StationOverrides.ParameterFields, f =>
            f.Label.Contains("Annotation", StringComparison.OrdinalIgnoreCase)
            && f.Label.Contains("Note", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task Station_overrides_panel_hidden_without_engineer_mode()
    {
        var openTap = new FakeOpenTapSession();
        var vm = CreateVm(openTap, settings: new AppSettings { IsEngineerDebugMode = false });
        vm.IsEngineerDebugMode = false;
        await vm.ProgramSelection.RefreshProgramsCommand.ExecuteAsync();
        await ConfirmReadyAsync(vm, "SN-PARAM-OP");

        var acquire = Flatten(vm.StepTree.Hierarchy).First(s =>
            s.Children.Count == 0 && s.Name.Contains("Acquire", StringComparison.OrdinalIgnoreCase));
        vm.StepTree.SelectedStep = acquire;

        Assert.False(vm.StationOverrides.HasParameterFields);
        Assert.Empty(vm.StationOverrides.ParameterFields);
    }

    [Fact]
    public async Task Session_stamps_part_and_session_id_on_record()
    {
        var openTap = new FakeOpenTapSession();
        var store = new FakeRunStore();
        var session = new OperatorSession();
        var vm = CreateVm(openTap, store: store, session: session);
        await vm.ProgramSelection.RefreshProgramsCommand.ExecuteAsync();
        vm.SessionPanel.DutSerialInput = "SN-PART";
        vm.SessionPanel.DutPartInput = "PN-1";
        vm.SessionPanel.DutRevisionInput = "A";
        vm.SessionPanel.OperatorInput = "Tech";
        // Sample requirements do not require part/operator; stamp via ConfirmDut fields through TryConfirm
        Assert.True(session.TryConfirm(
            new ProgramRequirements { RequireSerial = true, RequirePartNumber = true, RequireOperator = true },
            "SN-PART",
            "PN-1",
            "A",
            "Tech",
            "demo",
            out _));
        vm.SessionPanel.ShowSessionForm = false;
        vm.SessionPanel.SessionBlocked = false;
        await vm.Run.RunCommand.ExecuteAsync();
        var saved = await store.LoadAsync(vm.LastRunId!);
        Assert.Equal("SN-PART", saved!.DutSerial);
        Assert.Equal("PN-1", saved.DutPartNumber);
        Assert.Equal("A", saved.DutRevision);
        Assert.Equal("Tech", saved.OperatorName);
        Assert.False(string.IsNullOrWhiteSpace(saved.SessionId));
        Assert.NotEmpty(saved.Steps);
    }

    [Fact]
    public async Task RefreshPrograms_loads_sample()
    {
        var vm = CreateVm();
        await vm.ProgramSelection.RefreshProgramsCommand.ExecuteAsync();
        Assert.NotEmpty(vm.ProgramSelection.Programs);
        Assert.Contains(vm.ProgramSelection.Programs, p => p.IsSample);
    }

    [Theory]
    [InlineData("electrical-v1-torn.duty", "electrical shutdown")]
    [InlineData("incomplete.json", "physical restoration")]
    public async Task Run_blocked_by_unreadable_restoration_records_names_the_failed_check(string marker, string check)
    {
        var directory = Directory.CreateTempSubdirectory("restoration-check-");
        try
        {
            var openTap = new FakeOpenTapSession();
            var settings = new AppSettings { UseMockVisa = true, DataDirectory = directory.FullName, CrashEnabled = false };
            var vm = CreateVm(openTap, settings: settings);
            await vm.ProgramSelection.RefreshProgramsCommand.ExecuteAsync();
            await ConfirmReadyAsync(vm, "SN-100");
            var folder = directory.CreateSubdirectory("physical-restoration");
            await File.WriteAllTextAsync(Path.Combine(folder.FullName, marker), "{");
            await vm.Run.RunCommand.ExecuteAsync();
            Assert.Equal(0, openTap.RunCount);
            Assert.StartsWith($"Cannot verify {check}.", vm.BannerMessage);
            Assert.Equal(vm.BannerMessage, vm.Status);
        }
        finally { directory.Delete(recursive: true); }
    }

    [Fact]
    public async Task Run_blocked_without_dut()
    {
        var openTap = new FakeOpenTapSession();
        var vm = CreateVm(openTap);
        await vm.ProgramSelection.RefreshProgramsCommand.ExecuteAsync();
        await vm.Run.RunCommand.ExecuteAsync();
        Assert.Equal(0, openTap.RunCount);
        Assert.Contains("Confirm DUT", vm.Status, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Run_after_confirm_stamps_dut_and_generates_report()
    {
        var openTap = new FakeOpenTapSession();
        var reports = new FakeReportService();
        var store = new FakeRunStore();
        var vm = CreateVm(openTap, reports, store: store);
        await vm.ProgramSelection.RefreshProgramsCommand.ExecuteAsync();
        await ConfirmReadyAsync(vm, "SN-100");
        await vm.Run.RunCommand.ExecuteAsync();

        Assert.Equal(1, openTap.RunCount);
        Assert.Equal("SN-100", openTap.LastDut?.Serial);
        Assert.False(string.IsNullOrWhiteSpace(vm.LastRunId));
        Assert.Equal(1, reports.GenerateCount);
        var saved = await store.LoadAsync(vm.LastRunId!);
        Assert.Equal("SN-100", saved!.DutSerial);
    }

    [Fact]
    public async Task Run_does_not_set_history_banner_when_setting_disabled()
    {
        var openTap = new FakeOpenTapSession { Delay = TimeSpan.FromMilliseconds(5) };
        var historyStore = new FakeRunStore();
        historyStore.Seed(new TestRunRecord
        {
            RunId = "prior",
            PlanId = "sample",
            PlanName = "Sample Hardware Suite",
            DutSerial = "SN-BANNER",
            StartedAt = DateTimeOffset.UtcNow.AddHours(-1),
            Result = RunResult.Passed,
            Samples = [new StoredSample { Channel = "VDC", Value = 10, Timestamp = DateTimeOffset.UtcNow }],
        });
        var settings = new AppSettings { ShowDutHistoryOnRun = false, PlotRefreshHz = 60 };
        var vm = CreateVm(
            openTap,
            settings: settings,
            store: historyStore,
            dutHistory: new DutHistoryService(historyStore));
        await vm.ProgramSelection.RefreshProgramsCommand.ExecuteAsync();
        await ConfirmReadyAsync(vm, "SN-BANNER");
        await vm.Run.RunCommand.ExecuteAsync();
        Assert.True(string.IsNullOrEmpty(vm.HistoryBanner));
    }

    [Fact]
    public async Task Run_sets_history_banner_when_setting_enabled()
    {
        var openTap = new FakeOpenTapSession { Delay = TimeSpan.FromMilliseconds(5) };
        var historyStore = new FakeRunStore();
        historyStore.Seed(new TestRunRecord
        {
            RunId = "prior",
            PlanId = "sample",
            PlanName = "Sample Hardware Suite",
            DutSerial = "SN-BANNER-ON",
            StartedAt = DateTimeOffset.UtcNow.AddHours(-1),
            Result = RunResult.Passed,
            Samples = [new StoredSample { Channel = "VDC", Value = 10, Timestamp = DateTimeOffset.UtcNow }],
        });
        var settings = new AppSettings { ShowDutHistoryOnRun = true, PlotRefreshHz = 60 };
        var vm = CreateVm(
            openTap,
            settings: settings,
            store: historyStore,
            dutHistory: new DutHistoryService(historyStore));
        await vm.ProgramSelection.RefreshProgramsCommand.ExecuteAsync();
        await ConfirmReadyAsync(vm, "SN-BANNER-ON");
        await vm.Run.RunCommand.ExecuteAsync();
        Assert.False(string.IsNullOrWhiteSpace(vm.HistoryBanner));
    }

    [Fact]
    public async Task ChangeDut_clears_and_blocks_run()
    {
        var openTap = new FakeOpenTapSession();
        var vm = CreateVm(openTap);
        await vm.ProgramSelection.RefreshProgramsCommand.ExecuteAsync();
        await ConfirmReadyAsync(vm, "SN-1");
        await vm.SessionPanel.ChangeSessionCommand.ExecuteAsync();
        await vm.Run.RunCommand.ExecuteAsync();
        Assert.Equal(0, openTap.RunCount);
        Assert.True(vm.SessionPanel.NeedsDutConfirm);
    }

    [Fact]
    public async Task Second_run_same_dut_does_not_require_reconfirm()
    {
        var openTap = new FakeOpenTapSession();
        var vm = CreateVm(openTap);
        await vm.ProgramSelection.RefreshProgramsCommand.ExecuteAsync();
        await ConfirmReadyAsync(vm, "SN-22");
        await vm.Run.RunCommand.ExecuteAsync();
        await vm.Run.RunCommand.ExecuteAsync();
        Assert.Equal(2, openTap.RunCount);
    }

    [Fact]
    public async Task Cancel_during_run_marks_cancelled()
    {
        var openTap = new FakeOpenTapSession { Delay = TimeSpan.FromSeconds(5) };
        var vm = CreateVm(openTap);
        await vm.ProgramSelection.RefreshProgramsCommand.ExecuteAsync();
        await ConfirmReadyAsync(vm, "SN-C");
        var runTask = vm.Run.RunCommand.ExecuteAsync();
        await Task.Delay(50);
        await vm.Run.CancelCommand.ExecuteAsync();
        await runTask;
        Assert.Contains("Cancelled", vm.Status, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Failed_result_still_attempts_report()
    {
        var openTap = new FakeOpenTapSession { CompletionResult = RunResult.Failed };
        var reports = new FakeReportService();
        var vm = CreateVm(openTap, reports);
        await vm.ProgramSelection.RefreshProgramsCommand.ExecuteAsync();
        await ConfirmReadyAsync(vm, "SN-F");
        await vm.Run.RunCommand.ExecuteAsync();
        Assert.Equal(1, reports.GenerateCount);
        Assert.Contains("Failed", vm.Status, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Failed_full_run_keeps_the_fail_visible_under_the_fail_filter()
    {
        var openTap = new FakeOpenTapSession { CompletionResult = RunResult.Failed };
        var vm = CreateVm(openTap);
        vm.UiScheduler = action => action();
        var scrolled = 0;
        await vm.ProgramSelection.RefreshProgramsCommand.ExecuteAsync();
        vm.StepTree.RequestScrollToSelectedStep += (_, _) => scrolled++;
        await ConfirmReadyAsync(vm, "SN-FAILVIS");
        vm.StepTree.StepStatusFilter = StepStatusFilter.Pass;

        await vm.Run.RunCommand.ExecuteAsync();

        Assert.True(vm.StepTree.IsFilterFail);
        Assert.NotNull(vm.StepTree.SelectedStep);
        Assert.Equal(
            "Fail",
            StatusChip.FromStatus(vm.StepTree.SelectedStep.StatusText, vm.StepTree.SelectedStep.Verdict));
        Assert.True(vm.StepTree.IsSelectedStepVisible());
        Assert.Same(vm.StepTree.SelectedStep, vm.StepTree.SelectedStepListItem?.Step);
        Assert.True(scrolled >= 1);
    }

    [Fact]
    public async Task Stale_session_blocks_until_same_dut_confirmed()
    {
        var session = new OperatorSession();
        session.ConfirmDut("SN-STALE");
        session.OperatorName = "Tech";
        session.MarkStale();
        var openTap = new FakeOpenTapSession();
        var vm = CreateVm(openTap, session: session);
        await vm.ProgramSelection.RefreshProgramsCommand.ExecuteAsync();
        vm.SessionPanel.OperatorInput = "Tech";
        await vm.Run.RunCommand.ExecuteAsync();
        Assert.Equal(0, openTap.RunCount);
        await vm.SessionPanel.ConfirmSameDutCommand.ExecuteAsync();
        await vm.Run.RunCommand.ExecuteAsync();
        Assert.Equal(1, openTap.RunCount);
    }

    [Fact]
    public async Task Require_dut_confirm_every_run_marks_stale_after_pass()
    {
        var settings = new AppSettings { RequireDutConfirmEveryRun = true, UseMockVisa = true };
        var openTap = new FakeOpenTapSession();
        var vm = CreateVm(openTap, settings: settings);
        await vm.ProgramSelection.RefreshProgramsCommand.ExecuteAsync();
        await ConfirmReadyAsync(vm, "SN-EVERY");
        await vm.Run.RunCommand.ExecuteAsync();
        Assert.Equal(1, openTap.RunCount);
        Assert.Equal(OperatorSessionState.Stale, vm.SessionPanel.Session.State);
        Assert.True(vm.SessionPanel.SessionBlocked);
        await vm.Run.RunCommand.ExecuteAsync();
        Assert.Equal(1, openTap.RunCount);
        await vm.SessionPanel.ConfirmSameDutCommand.ExecuteAsync();
        await vm.Run.RunCommand.ExecuteAsync();
        Assert.Equal(2, openTap.RunCount);
    }

    [Fact]
    public async Task Completed_inconclusive_run_consumes_the_confirmed_dut()
    {
        var settings = new AppSettings { RequireDutConfirmEveryRun = true, UseMockVisa = true };
        using var store = new FakeRunStore();
        var tap = new FakeOpenTapSession();
        var vm = CreateVm(tap, store: store, settings: settings);
        await vm.ProgramSelection.RefreshProgramsCommand.ExecuteAsync();
        await ConfirmReadyAsync(vm, "SN-INCONCLUSIVE");
        tap.RunResponse = id =>
        {
            var pending = store.LoadAsync(id).GetAwaiter().GetResult()!;
            return new OpenTapRunSummary
            {
                RunId = id,
                PlanName = pending.PlanName,
                Selection = pending.Selection,
                Result = RunResult.Unknown,
                Verdict = "Inconclusive",
                StartedAt = pending.StartedAt,
                CompletedAt = pending.StartedAt.AddSeconds(1),
            };
        };

        await vm.Run.RunCommand.ExecuteAsync();
        var saved = Assert.IsType<TestRunRecord>(await store.LoadAsync(vm.LastRunId!));
        Assert.Equal(RunResult.Unknown, saved.Result);
        Assert.False(saved.HasWorkerLoss);
        Assert.Equal(OperatorSessionState.Stale, vm.SessionPanel.Session.State);
        await vm.Run.RunCommand.ExecuteAsync();
        Assert.Equal(1, tap.RunCount);
        await vm.SessionPanel.ConfirmSameDutCommand.ExecuteAsync();
        await vm.Run.RunCommand.ExecuteAsync();
        Assert.Equal(2, tap.RunCount);
    }

    [Fact]
    public async Task Run_selected_records_attempt_counts()
    {
        var openTap = new FakeOpenTapSession();
        using var store = new FakeRunStore();
        var vm = CreateVm(openTap, store: store);
        await vm.ProgramSelection.RefreshProgramsCommand.ExecuteAsync();
        await ConfirmReadyAsync(vm, "SN-ATT");
        var leaf = Flatten(vm.StepTree.Hierarchy).First(s => s.Children.Count == 0);
        vm.StepTree.SelectedStep = leaf;
        await vm.Run.RunSelectedCommand.ExecuteAsync();

        openTap.CompletionResult = RunResult.Unknown;
        await CheckAttemptAsync(2);
        openTap.CompletionResult = RunResult.Passed;
        await CheckAttemptAsync(3);

        async Task CheckAttemptAsync(int number)
        {
            await vm.Run.RunSelectedCommand.ExecuteAsync();
            var saved = Assert.IsType<TestRunRecord>(await store.LoadAsync(vm.LastRunId!));
            Assert.Equal(openTap.CompletionResult, saved.Result);
            Assert.Contains($"Attempt #{number} ", vm.Status);
            var ledger = Assert.Single(saved.StepAttempts, attempt => attempt.StepPath == leaf.Path);
            Assert.Equal(number, ledger.AttemptCount);
            Assert.Equal(Enumerable.Range(1, number), ledger.Attempts.Select(step => step.AttemptNumber));
            Assert.Equal(ledger.Display, vm.StepDetail.AttemptSummaryChip);
            Assert.Equal(number, vm.StepDetail.AttemptHistoryLines.Count);
        }
    }

    [Theory]
    [InlineData(RunResult.Unknown, false, true, false, false)]
    [InlineData(RunResult.Unknown, true, false, false, false)]
    [InlineData(RunResult.Unknown, true, true, true, false)]
    [InlineData(RunResult.Unknown, true, true, false, true)]
    [InlineData(RunResult.Error, true, false, false, false)]
    [InlineData(RunResult.Cancelled, true, false, false, false)]
    public async Task Only_completed_inconclusive_steps_enter_the_session_ledger(RunResult result, bool completed, bool steps, bool lost, bool counted)
    {
        using var store = new FakeRunStore();
        var tap = new FakeOpenTapSession();
        var settings = new AppSettings { UseMockVisa = true };
        var vm = CreateVm(tap, store: store, settings: settings);
        vm.UiScheduler = action => action();
        await vm.ProgramSelection.RefreshProgramsCommand.ExecuteAsync();
        await ConfirmReadyAsync(vm);
        await vm.Run.RunCommand.ExecuteAsync();
        var first = Assert.IsType<TestRunRecord>(await store.LoadAsync(vm.LastRunId!));
        var path = first.Steps[0].StepPath;
        Assert.Equal(1, vm.Run.FindAttempt(path)?.AttemptCount);
        settings.RequireDutConfirmEveryRun = true;
        tap.TerminalDeliveryFailure = lost ? new IOException("retirement failed") : null;
        tap.RunResponse = id => new OpenTapRunSummary
        {
            RunId = id,
            PlanName = first.PlanName,
            StartedAt = first.StartedAt.AddMinutes(1),
            CompletedAt = completed ? first.StartedAt.AddMinutes(2) : default,
            Result = result,
            Verdict = result == RunResult.Unknown ? "Inconclusive" : result.ToString(),
            Steps = steps ? [new() { StepPath = path, StepType = "second", Passed = false, Message = "second" }] : [],
        };
        await vm.Run.RunCommand.ExecuteAsync();
        var saved = Assert.IsType<TestRunRecord>(await store.LoadAsync(vm.LastRunId!));
        Assert.NotEqual(first.RunId, saved.RunId);
        Assert.Equal(result, saved.Result);
        Assert.Equal(lost, saved.HasWorkerLoss);
        Assert.Equal(completed, vm.SessionPanel.SessionBlocked);
        Assert.Equal(counted ? 2 : 1, vm.Run.FindAttempt(path)?.AttemptCount);
        if (counted)
        {
            var ledger = Assert.Single(saved.StepAttempts, a => a.StepPath == path);
            Assert.Equal(2, ledger.AttemptCount);
            Assert.Equal("second", ledger.Attempts[1].Message);
            Assert.Equal("second", Assert.Single(saved.Steps, step => step.StepPath == path).Message);
            var untouched = first.Steps.First(step => step.StepPath != path);
            var retained = Assert.Single(saved.Steps, step => step.StepPath == untouched.StepPath);
            Assert.Equal(untouched.Message, retained.Message);
            Assert.Equal(untouched.CompletedAt, retained.CompletedAt);
        }
        else
        {
            Assert.Empty(saved.StepAttempts);
            Assert.Equal(steps ? 1 : 0, saved.Steps.Count);
        }
    }

    [Theory]
    [InlineData(RunResult.Skipped, true, false)]
    [InlineData(RunResult.Skipped, false, false)]
    [InlineData(RunResult.Skipped, true, true)]
    [InlineData(RunResult.Unknown, true, false)]
    public async Task Skipped_observation_after_a_pass_preserves_only_completed_attempts(RunResult result, bool step, bool lost)
    {
        using var store = new FakeRunStore();
        var tap = new FakeOpenTapSession();
        var reports = new FakeReportService();
        var settings = new AppSettings { UseMockVisa = true };
        var vm = CreateVm(tap, reports, settings, store: store);
        vm.UiScheduler = action => action();
        await vm.ProgramSelection.RefreshProgramsCommand.ExecuteAsync();
        await ConfirmReadyAsync(vm);
        await vm.Run.RunCommand.ExecuteAsync();
        var first = Assert.IsType<TestRunRecord>(await store.LoadAsync(vm.LastRunId!));
        var prior = first.Steps.First();
        Assert.True(prior.Passed);
        settings.RequireDutConfirmEveryRun = true;
        var skip = new StoredSample
        {
            StepPath = prior.StepPath,
            MetricKey = "12.4",
            RowVerdict = "Skipped",
            SkipReason = "No connector",
            Value = 123456,
            LimitHigh = 5,
        };
        var completed = prior.CompletedAt.AddMinutes(2);
        tap.TerminalDeliveryFailure = lost ? new IOException("retirement failed") : null;
        tap.RunResponse = id => new OpenTapRunSummary
        {
            RunId = id,
            PlanName = first.PlanName,
            StartedAt = completed.AddMinutes(-1),
            CompletedAt = completed,
            Result = result,
            Verdict = result == RunResult.Unknown ? "Inconclusive" : "Skipped",
            Samples = [skip],
            Steps = step ? [new()
            {
                StepId = prior.StepId, StepPath = prior.StepPath, Message = "Skipped",
                OutcomeDetail = skip.SkipDescription, CompletedAt = completed,
            }] : [],
        };
        await vm.Run.RunCommand.ExecuteAsync();
        var saved = Assert.IsType<TestRunRecord>(await store.LoadAsync(vm.LastRunId!));
        RunExecutionScopes.RequireConsistentEvidence(saved);
        Assert.Equal(result, saved.Result);
        Assert.True(vm.SessionPanel.SessionBlocked);
        Assert.Equal(lost ? result : null, saved.WorkerDeliveryResult);
        Assert.Equal(step && !lost ? 2 : 1, vm.Run.FindAttempt(prior.StepPath)?.AttemptCount);
        if (step && !lost)
        {
            var ledger = Assert.Single(saved.StepAttempts, a => a.StepPath == prior.StepPath);
            Assert.Null(ledger.LatestPassed);
            Assert.Equal("2 (0F/1P/1S)", ledger.Display);
        }
        else
        {
            Assert.Empty(saved.StepAttempts);
        }
        if (step)
        {
            Assert.Equal("Skipped", Assert.Single(saved.Steps, s => s.StepPath == prior.StepPath).OutcomeLabel);
            Assert.Equal("Skipped", Flatten(vm.StepTree.Hierarchy).Single(s => s.Path == prior.StepPath).ChipText);
        }
        else
        {
            Assert.Empty(saved.Steps);
            Assert.Contains("No step attempts recorded", vm.Status);
            Assert.Equal("Pending", vm.HeroChipText);
            Assert.Equal("Pending", vm.StepDetail.DetailChipText);
            Assert.All(Flatten(vm.StepTree.Hierarchy), item => Assert.Equal("Pending", item.ChipText));
            Assert.Empty(vm.StepDetail.AttemptSummaryChip);
        }
        var results = new Features.Results.ResultsViewModel(store, reports) { UiScheduler = action => action() };
        await results.OpenRunByIdAsync(saved.RunId);
        var row = Assert.Single(results.EvaluatedRows);
        Assert.Equal("Skipped", row.Verdict);
        Assert.Equal("—", row.Value);
        Assert.False(row.HasLimits);
        Assert.Empty(results.MeasurementTiles);
    }

    [Fact]
    public async Task Interrupted_diagnostic_run_does_not_inherit_attempts_from_another_mask()
    {
        var tap = new FakeOpenTapSession(preloadSample: false) { SampleTreeFactory = DiagnosticTree };
        using var store = new FakeRunStore();
        var vm = CreateVm(tap, settings: new AppSettings { IsEngineerDebugMode = true, UseMockVisa = true }, store: store);
        vm.UiScheduler = action => action();
        await vm.ProgramSelection.RefreshProgramsCommand.ExecuteAsync();
        await ConfirmReadyAsync(vm);
        var suites = tap.Tree.Single().Children;
        var path = suites[0].Children.Single().Path;
        vm.ApplySelectionFromInspect(path);
        Assert.True(tap.TrySetStepEnabled(suites[1].Path, false));
        await vm.Run.RunCommand.ExecuteAsync();
        var first = Assert.IsType<TestRunRecord>(await store.LoadAsync(vm.LastRunId!));
        Assert.True(first.IsDiagnosticSelection);
        Assert.NotEmpty(Flatten(vm.StepTree.Hierarchy).Single(step => step.Path == path).AttemptsText);

        Assert.True(tap.TrySetStepEnabled(suites[2].Path, false));
        tap.TerminalDeliveryFailure = new IOException("retirement failed");
        await vm.Run.RunCommand.ExecuteAsync();
        var interrupted = Assert.IsType<TestRunRecord>(await store.LoadAsync(vm.LastRunId!));
        Assert.True(interrupted.IsDiagnosticSelection);
        Assert.NotEqual(first.Selection!.EffectiveMaskSha256, interrupted.Selection!.EffectiveMaskSha256);
        Assert.Equal(RunResult.Passed, interrupted.WorkerDeliveryResult);
        Assert.Empty(interrupted.StepAttempts);
        Assert.Empty(Flatten(vm.StepTree.Hierarchy).Single(step => step.Path == path).AttemptsText);
        Assert.Null(vm.Run.FindAttempt(path));
        Assert.Empty(vm.StepDetail.AttemptHistoryLines);

        tap.TerminalDeliveryFailure = null;
        await vm.Run.RunCommand.ExecuteAsync();
        Assert.Equal(1, vm.Run.FindAttempt(path)?.AttemptCount);
    }

    [Fact]
    public async Task Session_blocked_until_confirmed()
    {
        var vm = CreateVm();
        await vm.ProgramSelection.RefreshProgramsCommand.ExecuteAsync();
        Assert.True(vm.SessionPanel.SessionBlocked);
        await ConfirmReadyAsync(vm);
        Assert.False(vm.SessionPanel.SessionBlocked);
    }

    [Fact]
    public async Task Burst_progress_is_throttled_and_details_capped()
    {
        var settings = new AppSettings { PlotRefreshHz = 20 };
        var vm = CreateVm(settings: settings);
        vm.UiScheduler = action => action();
        vm.StepDetail.ShowLiveLog = true;
        await vm.ProgramSelection.RefreshProgramsCommand.ExecuteAsync();

        var publishRef = vm.Live.PlotYs;
        const int burst = 500;
        for (var i = 0; i < burst; i++)
        {
            vm.IngestProgress(new OpenTapProgress
            {
                Message = $"Sample {i}",
                StepName = "Acquire",
                Sample = new MeasurementSampleEvent("VDC", i, i * 0.01, DateTimeOffset.UtcNow),
                OverallPercent = i * 100.0 / burst,
            });
        }

        vm.IngestProgress(new OpenTapProgress
        {
            Message = "Done",
            OverallPercent = 100,
            IsCompleted = true,
        });

        await Task.Delay(250);

        Assert.True(vm.PlotUiFlushCount < burst / 4, $"PlotUiFlushCount={vm.PlotUiFlushCount} for burst={burst}");
        Assert.True(vm.StepDetail.DetailLines.Count <= 200);
        Assert.True(vm.Live.PlotYsLength <= 2048);
        Assert.Same(publishRef, vm.Live.PlotYs);
    }

    [Fact]
    public async Task ApplyDebugPatch_clamps_sample_count_and_interval()
    {
        var openTap = new FakeOpenTapSession();
        var vm = CreateVm(openTap, settings: new AppSettings { IsEngineerDebugMode = true });
        vm.IsEngineerDebugMode = true;
        await vm.ProgramSelection.RefreshProgramsCommand.ExecuteAsync();
        vm.StepTree.SelectedStep = vm.StepTree.Hierarchy.Count > 0
            ? Flatten(vm.StepTree.Hierarchy).FirstOrDefault()
            : null;
        if (vm.StepTree.SelectedStep is null)
        {
            // Sample tree should exist after load.
            Assert.Fail("Expected hierarchy after loading sample program.");
        }

        vm.StationOverrides.DebugSlotName = openTap.InstrumentSlots[0].Name;
        vm.StationOverrides.DebugSampleCount = 50_000;
        vm.StationOverrides.DebugIntervalMs = 0;
        await vm.StationOverrides.ApplyDebugPatchCommand.ExecuteAsync();
        Assert.Equal(4096, vm.StationOverrides.DebugSampleCount);
        Assert.Equal(1, vm.StationOverrides.DebugIntervalMs);
    }

    [Fact]
    public void Rollup_pass_pending_sibling_is_pending()
    {
        var parent = new HierarchyStepViewModel(new OpenTapStepNode
        {
            Id = "p",
            Name = "Parent",
            Path = "Parent",
            IsStage = true,
            Children =
            [
                new() { Id = "a", Name = "A", Path = "Parent/A" },
                new() { Id = "b", Name = "B", Path = "Parent/B" },
            ],
        });
        parent.Children[0].StatusText = "Pass";
        parent.Children[0].Verdict = "Pass";
        parent.Children[1].StatusText = "Pending";
        parent.Children[1].Verdict = "NotSet";
        HierarchyRollup.Apply([parent]);
        Assert.Equal("Pending", parent.StatusText);
        Assert.Equal("Pending", parent.ChipText);
        Assert.Equal("1/2", parent.ProgressText);
    }

    [Fact]
    public void Rollup_all_pass_is_pass_any_fail_is_fail()
    {
        var parent = new HierarchyStepViewModel(new OpenTapStepNode
        {
            Id = "p",
            Name = "Parent",
            Path = "Parent",
            IsStage = true,
            Children =
            [
                new() { Id = "a", Name = "A", Path = "Parent/A" },
                new() { Id = "b", Name = "B", Path = "Parent/B" },
            ],
        });
        parent.Children[0].StatusText = "Pass";
        parent.Children[1].StatusText = "Pass";
        HierarchyRollup.Apply([parent]);
        Assert.Equal("Pass", parent.StatusText);

        parent.Children[1].StatusText = "Fail";
        HierarchyRollup.Apply([parent]);
        Assert.Equal("Fail", parent.StatusText);
        Assert.Equal("Fail", parent.ChipText);
        Assert.Equal("2/2 · 1F", parent.ProgressText);
        Assert.Equal("Fail", parent.Node.StatusText);
    }

    [Fact]
    public void Rollup_writes_status_to_host_node()
    {
        var parent = new HierarchyStepViewModel(new OpenTapStepNode
        {
            Id = "p",
            Name = "Parent",
            Path = "Parent",
            IsStage = true,
            Children =
            [
                new() { Id = "a", Name = "A", Path = "Parent/A" },
                new() { Id = "b", Name = "B", Path = "Parent/B" },
            ],
        });
        parent.Children[0].StatusText = "Pass";
        parent.Children[1].StatusText = "Pass";
        HierarchyRollup.Apply([parent]);
        Assert.Equal("Pass", parent.Node.StatusText);
        Assert.Equal("Pass", parent.Children[0].Node.StatusText);
    }

    [Fact]
    public async Task Step_filter_and_search_narrow_StepRows()
    {
        var openTap = new FakeOpenTapSession();
        var vm = CreateVm(openTap);
        vm.UiScheduler = action => action();
        await vm.ProgramSelection.RefreshProgramsCommand.ExecuteAsync();
        await ConfirmReadyAsync(vm, "SN-FILT");
        await vm.Run.RunCommand.ExecuteAsync();

        vm.StepTree.StepStatusFilter = StepStatusFilter.Fail;
        Assert.Empty(vm.StepTree.StepRows);

        vm.StepTree.StepStatusFilter = StepStatusFilter.All;
        vm.StepTree.StepSearchText = "Acquire";
        Assert.Contains(vm.StepTree.StepRows, r => r.Name.Contains("Acquire", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(vm.StepTree.StepRows, r => r.Name.Contains("Identity", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task NextFail_selects_failed_leaf()
    {
        var openTap = new FakeOpenTapSession { CompletionResult = RunResult.Failed };
        var vm = CreateVm(openTap);
        vm.UiScheduler = action => action();
        await vm.ProgramSelection.RefreshProgramsCommand.ExecuteAsync();
        await ConfirmReadyAsync(vm, "SN-NF");
        await vm.Run.RunCommand.ExecuteAsync();

        await vm.StepTree.NextFailCommand.ExecuteAsync();
        Assert.NotNull(vm.StepTree.SelectedStep);
        Assert.Equal("Fail", StatusChip.FromStatus(vm.StepTree.SelectedStep.StatusText, vm.StepTree.SelectedStep.Verdict));
    }

    [Fact]
    public async Task Inspect_refresh_matches_run_pass_after_rollup()
    {
        var openTap = new FakeOpenTapSession();
        var vm = CreateVm(openTap);
        vm.UiScheduler = action => action();
        await vm.ProgramSelection.RefreshProgramsCommand.ExecuteAsync();
        await ConfirmReadyAsync(vm, "SN-INSP");
        await vm.Run.RunCommand.ExecuteAsync();

        var inspect = new Features.Inspect.InspectViewModel(openTap);
        inspect.Refresh();
        var identity = Flatten(inspect.Hierarchy).First(s => s.Name == "Identity" || s.Path.EndsWith("/Identity", StringComparison.Ordinal));
        Assert.Equal("Pass", identity.ChipText);
    }

    [Fact]
    public async Task ApplySelectionFromInspect_selects_leaf_on_run()
    {
        var openTap = new FakeOpenTapSession();
        var vm = CreateVm(openTap);
        await vm.ProgramSelection.RefreshProgramsCommand.ExecuteAsync();
        const string path = "Sample Hardware Suite/Voltage Sweep/Acquire VDC";
        var scrolled = 0;
        vm.StepTree.RequestScrollToSelectedStep += (_, _) => scrolled++;
        vm.StepTree.StepSearchText = "zzz-no-match";
        vm.ApplySelectionFromInspect(path);
        Assert.Equal(path, vm.StepTree.SelectedStep?.Path);
        Assert.Equal(string.Empty, vm.StepTree.StepSearchText);
        Assert.True(vm.StepTree.IsSelectedStepVisible());
        Assert.Same(vm.StepTree.SelectedStep, vm.StepTree.SelectedStepListItem?.Step);
        Assert.True(scrolled >= 1);
    }

    [Fact]
    public async Task Suite_summary_counts_after_run()
    {
        var openTap = new FakeOpenTapSession();
        var vm = CreateVm(openTap);
        vm.UiScheduler = action => action();
        await vm.ProgramSelection.RefreshProgramsCommand.ExecuteAsync();
        await ConfirmReadyAsync(vm, "SN-SUM");
        await vm.Run.RunCommand.ExecuteAsync();
        Assert.Equal(6, vm.StepTree.SuitePassedCount);
        Assert.Equal(0, vm.StepTree.SuiteFailedCount);
    }

    [Fact]
    public async Task Board_demo_program_exposes_nested_sections()
    {
        var openTap = new FakeOpenTapSession();
        var vm = CreateVm(openTap);
        await vm.ProgramSelection.RefreshProgramsCommand.ExecuteAsync();
        Assert.Contains(vm.ProgramSelection.Programs, p => p.Path == BoardDemoProgramFactory.EmbeddedName);
        vm.ProgramSelection.SelectedProgram = vm.ProgramSelection.Programs.First(p => p.Path == BoardDemoProgramFactory.EmbeddedName);
        for (var i = 0; i < 40 && vm.StepTree.Stages.All(s => s.DisplayName != "Power Rails"); i++)
        {
            await Task.Delay(25);
        }

        var power = vm.StepTree.Stages.FirstOrDefault(s => s.DisplayName == "Power Rails");
        Assert.NotNull(power);
        vm.StepTree.SelectedStage = power;
        Assert.True(vm.StepTree.HasSubsections);
        Assert.Contains(vm.StepTree.Subsections, s => s.DisplayName == "3V3 Rail");
        Assert.Equal("Power Rails", vm.StepTree.CurrentScopeName);
        Assert.True(vm.StepTree.ShowGroupSelector);
        Assert.DoesNotContain(vm.StepTree.StepListItems, row => row.IsCurrentScope);
        vm.StepTree.SelectedSubsection = vm.StepTree.Subsections.First(s => s.DisplayName == "3V3 Rail");
        Assert.Contains(vm.StepTree.StepRows, r => r.Name.Contains("Acquire 3V3", StringComparison.Ordinal));
        Assert.Contains(
            vm.StepTree.StepListItems,
            i => i.IsHeader && i.DisplayName == "3V3 Rail" && i.IsRunnable);
    }

    [Fact]
    public async Task Selecting_the_pinned_group_targets_the_whole_stage()
    {
        var openTap = new FakeOpenTapSession();
        var vm = CreateVm(openTap);
        await vm.ProgramSelection.RefreshProgramsCommand.ExecuteAsync();
        await ConfirmReadyAsync(vm, "SN-STAGE-HDR");
        vm.ProgramSelection.SelectedProgram = vm.ProgramSelection.Programs.First(p => p.Path == BoardDemoProgramFactory.EmbeddedName);
        for (var i = 0; i < 40 && vm.StepTree.Stages.All(s => s.DisplayName != "Power Rails"); i++)
        {
            await Task.Delay(25);
        }

        var power = vm.StepTree.Stages.First(s => s.DisplayName == "Power Rails");
        vm.StepTree.SelectedStage = power;
        Assert.True(vm.StepTree.ShowGroupSelector);
        await vm.StepTree.SelectCurrentGroupCommand.ExecuteAsync();

        Assert.Equal(power.Step!.Path, vm.StepTree.SelectedStep?.Path);
        await vm.Run.RunSelectedCommand.ExecuteAsync();
        Assert.Equal(1, openTap.SelectionRunCount);
        Assert.Equal(power.Step.Path, openTap.LastSelectionPath);
    }

    [Fact]
    public async Task Entire_program_step_list_includes_stage_and_section_headers()
    {
        var openTap = new FakeOpenTapSession();
        var vm = CreateVm(openTap);
        await vm.ProgramSelection.RefreshProgramsCommand.ExecuteAsync();
        vm.ProgramSelection.SelectedProgram = vm.ProgramSelection.Programs.First(p => p.Path == BoardDemoProgramFactory.EmbeddedName);
        for (var i = 0; i < 40 && vm.StepTree.Stages.All(s => s.DisplayName != "Power Rails"); i++)
        {
            await Task.Delay(25);
        }

        var entire = vm.StepTree.Stages.First(s => s.Step is null);
        vm.StepTree.SelectedStage = entire;

        Assert.Contains(vm.StepTree.StepListItems, i => i.IsHeader && i.DisplayName == "3V3 Rail");
        Assert.Contains(vm.StepTree.StepListItems, i => i.IsHeader && i.DisplayName == "5V Rail");
        Assert.Contains(vm.StepTree.StepListItems, i => i.IsHeader && i.DisplayName.Contains("Communications", StringComparison.Ordinal));
        Assert.Contains(vm.StepTree.StepListItems, i => !i.IsHeader && i.DisplayName.Contains("Acquire 3V3", StringComparison.Ordinal));
        Assert.Contains(vm.StepTree.StepListItems, i => !i.IsHeader && i.DisplayName == "Seat Board Fixture");
    }

    [Fact]
    public async Task Section_header_selection_runs_that_subtree()
    {
        var openTap = new FakeOpenTapSession();
        var vm = CreateVm(openTap);
        await vm.ProgramSelection.RefreshProgramsCommand.ExecuteAsync();
        await ConfirmReadyAsync(vm, "SN-SECTION");
        vm.ProgramSelection.SelectedProgram = vm.ProgramSelection.Programs.First(p => p.Path == BoardDemoProgramFactory.EmbeddedName);
        for (var i = 0; i < 40 && vm.StepTree.Stages.All(s => s.DisplayName != "Power Rails"); i++)
        {
            await Task.Delay(25);
        }

        var entire = vm.StepTree.Stages.First(s => s.Step is null);
        vm.StepTree.SelectedStage = entire;

        var sectionHeader = vm.StepTree.StepListItems.First(i =>
            i.IsHeader && i.DisplayName == "3V3 Rail" && i.Step is not null);
        vm.StepTree.SelectedStepListItem = sectionHeader;

        Assert.Equal(sectionHeader.Step!.Path, vm.StepTree.SelectedStep?.Path);
        Assert.True(sectionHeader.IsRunnable);

        await vm.Run.RunSelectedCommand.ExecuteAsync();

        Assert.Equal(1, openTap.SelectionRunCount);
        Assert.Equal(sectionHeader.Step.Path, openTap.LastSelectionPath);
        Assert.Contains("3V3", vm.Status, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Run_selected_preserves_sibling_section_status()
    {
        var openTap = new FakeOpenTapSession();
        var vm = CreateVm(openTap);
        vm.UiScheduler = action => action();
        await vm.ProgramSelection.RefreshProgramsCommand.ExecuteAsync();
        await ConfirmReadyAsync(vm, "SN-PRESERVE");
        vm.ProgramSelection.SelectedProgram = vm.ProgramSelection.Programs.First(p => p.Path == BoardDemoProgramFactory.EmbeddedName);
        for (var i = 0; i < 40 && vm.StepTree.Stages.All(s => s.DisplayName != "Power Rails"); i++)
        {
            await Task.Delay(25);
        }

        await vm.Run.RunCommand.ExecuteAsync();

        static IEnumerable<HierarchyStepViewModel> Flat(IEnumerable<HierarchyStepViewModel> roots)
        {
            foreach (var n in roots)
            {
                yield return n;
                foreach (var c in Flat(n.Children))
                {
                    yield return c;
                }
            }
        }

        var acquire5V = Flat(vm.StepTree.Hierarchy).First(s => s.Name.Contains("Acquire 5V", StringComparison.Ordinal));
        Assert.Equal("Pass", acquire5V.StatusText);
        acquire5V.KeyValue = "5V=5.010";
        acquire5V.Node.KeyValue = "5V=5.010";

        var entire = vm.StepTree.Stages.First(s => s.Step is null);
        vm.StepTree.SelectedStage = entire;
        var sectionHeader = vm.StepTree.StepListItems.First(i =>
            i.IsHeader && i.DisplayName == "3V3 Rail" && i.Step is not null);
        vm.StepTree.SelectedStepListItem = sectionHeader;
        await vm.Run.RunSelectedCommand.ExecuteAsync();

        Assert.Equal(1, openTap.SelectionRunCount);
        Assert.Equal("Pass", acquire5V.StatusText);
        Assert.Equal("5V=5.010", acquire5V.KeyValue);
        Assert.True(vm.StepTree.SuitePassedCount > 0);
        Assert.True(vm.StepTree.SuitePendingCount < Flat(vm.StepTree.Hierarchy).Count(s => s.Children.Count == 0));
    }

    [Fact]
    public async Task Sample_entire_program_step_list_follows_plan_order_with_stage_headers()
    {
        var vm = CreateVm();
        await vm.ProgramSelection.RefreshProgramsCommand.ExecuteAsync();
        var entire = vm.StepTree.Stages.First(s => s.Step is null);
        vm.StepTree.SelectedStage = entire;

        var names = vm.StepTree.StepListItems.Select(i => i.DisplayName).ToList();
        Assert.Contains("Identity", names);
        Assert.Contains("Voltage Sweep", names);
        Assert.Contains(vm.StepTree.StepListItems, i => i.IsHeader && i.DisplayName == "Sample Hardware Suite" && i.Depth == 0);

        var identity = names.IndexOf("Identity");
        var confirm = names.IndexOf("Confirm Sweep Area Clear");
        var install = names.IndexOf("Install Sweep Fixture");
        var voltage = names.IndexOf("Voltage Sweep");
        var acquire = names.IndexOf("Acquire VDC");
        var shutdown = names.IndexOf("Safe Shutdown");

        Assert.True(identity >= 0 && confirm > identity);
        Assert.True(install > confirm && voltage > install);
        Assert.True(acquire > voltage && shutdown > acquire);
    }

    [Fact]
    public async Task Live_status_updates_preserve_step_list_item_identity()
    {
        var vm = CreateVm();
        vm.UiScheduler = action => action();
        await vm.ProgramSelection.RefreshProgramsCommand.ExecuteAsync();
        var entire = vm.StepTree.Stages.First(s => s.Step is null);
        vm.StepTree.SelectedStage = entire;

        var before = vm.StepTree.StepListItems.ToList();
        Assert.NotEmpty(before);
        var selectedBefore = vm.StepTree.SelectedStepListItem;
        Assert.NotNull(selectedBefore);

        vm.IsRunning = true;
        vm.IngestProgress(new OpenTapProgress
        {
            Message = "Working",
            StepName = "Acquire VDC",
            StepPath = "Sample Hardware Suite/Voltage Sweep/Acquire VDC",
            StatusText = "Running",
            KeyValue = "V=1.2",
            OverallPercent = 40,
        });
        vm.IngestProgress(new OpenTapProgress
        {
            Message = "Working",
            StepName = "Acquire VDC",
            StepPath = "Sample Hardware Suite/Voltage Sweep/Acquire VDC",
            StatusText = "Pass",
            Verdict = "Pass",
            KeyValue = "V=1.25",
            OverallPercent = 55,
        });

        Assert.Equal(before.Count, vm.StepTree.StepListItems.Count);
        Assert.True(
            before.Zip(vm.StepTree.StepListItems).All(pair => ReferenceEquals(pair.First, pair.Second)),
            "Live status flushes must not recreate step list rows (hover/focus jumps under the pointer).");
        Assert.Same(selectedBefore, vm.StepTree.SelectedStepListItem);

        var acquire = before.First(i => !i.IsHeader && i.DisplayName == "Acquire VDC");
        Assert.Equal("Pass", acquire.Step!.ChipText);
        Assert.Equal("V=1.25", acquire.Step.KeyValue);
    }

    [Fact]
    public void Compact_toggle_updates_compact_step_rows()
    {
        var vm = CreateVm();
        Assert.False(vm.StepTree.CompactStepRows);
        _ = vm.StepTree.ToggleCompactCommand.Execute().Subscribe();
        Assert.True(vm.StepTree.CompactStepRows);
        _ = vm.StepTree.ToggleCompactCommand.Execute().Subscribe();
        Assert.False(vm.StepTree.CompactStepRows);
    }

    [Fact]
    public async Task Stage_progress_includes_fail_suffix()
    {
        var openTap = new FakeOpenTapSession { CompletionResult = RunResult.Failed };
        var vm = CreateVm(openTap);
        vm.UiScheduler = action => action();
        await vm.ProgramSelection.RefreshProgramsCommand.ExecuteAsync();
        await ConfirmReadyAsync(vm, "SN-PF");
        await vm.Run.RunCommand.ExecuteAsync();
        var entire = vm.StepTree.Stages.First(s => s.Step is null);
        Assert.Contains("F", entire.ProgressText, StringComparison.Ordinal);
        Assert.Equal("Fail", entire.ChipText);
    }
    [Fact]
    public async Task StepRows_are_leaves_under_selected_stage()
    {
        var vm = CreateVm();
        await vm.ProgramSelection.RefreshProgramsCommand.ExecuteAsync();
        var identity = vm.StepTree.Stages.First(s => s.DisplayName == "Identity");
        vm.StepTree.SelectedStage = identity;
        Assert.All(vm.StepTree.StepRows, r => Assert.Empty(r.Children));
        Assert.Contains(vm.StepTree.StepRows, r => r.Name == "Identity Check");
        Assert.DoesNotContain(vm.StepTree.StepRows, r => r.Name == "Acquire VDC");
    }

    [Fact]
    public async Task Stage_progress_text_is_completed_over_total()
    {
        var openTap = new FakeOpenTapSession();
        var vm = CreateVm(openTap);
        vm.UiScheduler = action => action();
        await vm.ProgramSelection.RefreshProgramsCommand.ExecuteAsync();
        var entire = vm.StepTree.Stages.First(s => s.Step is null);
        Assert.Equal("0/6", entire.ProgressText);
        await ConfirmReadyAsync(vm, "SN-PROG");
        await vm.Run.RunCommand.ExecuteAsync();
        Assert.Equal("6/6", entire.ProgressText);
        Assert.Equal("Pass", entire.ChipText);
    }

    [Fact]
    public async Task Hero_follows_progress_step_while_running()
    {
        var vm = CreateVm();
        vm.UiScheduler = action => action();
        await vm.ProgramSelection.RefreshProgramsCommand.ExecuteAsync();
        vm.IsRunning = true;
        vm.IngestProgress(new OpenTapProgress
        {
            Message = "Working",
            StepName = "Acquire VDC",
            StepPath = "Sample Hardware Suite/Voltage Sweep/Acquire VDC",
            StatusText = "Running",
            OverallPercent = 40,
        });
        Assert.Equal("CURRENT:", vm.HeroLabel);
        Assert.Equal("Acquire VDC", vm.HeroStepName);
        Assert.Equal("Running", vm.HeroChipText);
        vm.IsRunning = false;
        Assert.Equal("SELECTED:", vm.HeroLabel);
    }

    [Fact]
    public async Task ConditionSummary_engineer_only()
    {
        var openTap = new FakeOpenTapSession();
        var vm = CreateVm(openTap, settings: new AppSettings { IsEngineerDebugMode = false });
        await vm.ProgramSelection.RefreshProgramsCommand.ExecuteAsync();
        var acquire = Flatten(vm.StepTree.Hierarchy).First(s => s.Name.Contains("Acquire", StringComparison.OrdinalIgnoreCase));
        vm.StepTree.SelectedStep = acquire;
        Assert.True(string.IsNullOrEmpty(vm.StepDetail.ConditionSummary));

        vm.IsEngineerDebugMode = true;
        vm.OpenSelectedStepDetail();
        Assert.Contains("Samples=", vm.StepDetail.ConditionSummary, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Detail_uses_failure_first_bindings()
    {
        var vm = CreateVm();
        await vm.ProgramSelection.RefreshProgramsCommand.ExecuteAsync();
        var leaf = Flatten(vm.StepTree.Hierarchy).First(s => s.Children.Count == 0);
        leaf.StatusText = "Fail";
        leaf.KeyValue = "mean=0.1";
        vm.StepTree.SelectedStep = null;
        vm.StepTree.SelectedStep = leaf;
        vm.OpenSelectedStepDetail();
        Assert.Equal("Fail", vm.StepDetail.DetailChipText);
        Assert.Equal("mean=0.1", vm.StepDetail.DetailPrimaryLine);
        Assert.Equal(leaf.Name, vm.StepDetail.DetailStep?.Name);
    }

    [Fact]
    public async Task Selecting_step_does_not_force_open_collapsed_detail()
    {
        var vm = CreateVm();
        await vm.ProgramSelection.RefreshProgramsCommand.ExecuteAsync();
        var leaves = Flatten(vm.StepTree.Hierarchy).Where(s => s.Children.Count == 0).Take(2).ToList();
        Assert.True(leaves.Count >= 2);

        vm.StepTree.SelectedStep = leaves[0];
        await vm.StepDetail.CloseDetailCommand.ExecuteAsync();
        Assert.False(vm.StepDetail.ShowDetailRegion);

        vm.StepTree.SelectedStep = leaves[1];
        Assert.False(vm.StepDetail.ShowDetailRegion);
        Assert.Equal(leaves[1].Name, vm.StepDetail.DetailStep?.Name);
        Assert.Equal(RunWorkspace.Steps, vm.Workspace.Selected);
    }

    [Fact]
    public async Task OpenSelectedStepDetail_and_fail_nav_reopen_detail()
    {
        var openTap = new FakeOpenTapSession { CompletionResult = RunResult.Failed };
        var vm = CreateVm(openTap);
        vm.UiScheduler = action => action();
        await vm.ProgramSelection.RefreshProgramsCommand.ExecuteAsync();
        await ConfirmReadyAsync(vm, "SN-DETAIL");
        await vm.Run.RunCommand.ExecuteAsync();

        var leaf = Flatten(vm.StepTree.Hierarchy).First(s => s.Children.Count == 0);
        vm.StepTree.SelectedStep = leaf;
        await vm.StepDetail.CloseDetailCommand.ExecuteAsync();
        Assert.False(vm.StepDetail.ShowDetailRegion);

        vm.OpenSelectedStepDetail();
        Assert.True(vm.StepDetail.ShowDetailRegion);
        Assert.Equal(RunWorkspace.Details, vm.Workspace.Selected);

        await vm.StepDetail.CloseDetailCommand.ExecuteAsync();
        Assert.False(vm.StepDetail.ShowDetailRegion);
        Assert.Equal(RunWorkspace.Steps, vm.Workspace.Selected);

        await vm.StepTree.NextFailCommand.ExecuteAsync();
        Assert.True(vm.StepDetail.ShowDetailRegion);
        Assert.Equal(RunWorkspace.Details, vm.Workspace.Selected);
    }

    [Fact]
    public async Task RefreshHero_clears_status_line_while_awaiting()
    {
        var vm = CreateVm();
        vm.UiScheduler = action => action();
        vm.Status = "Suite running…";
        vm.IngestProgress(new OpenTapProgress
        {
            Message = "Install fixture",
            AwaitingOperator = true,
            OperatorPromptMessage = "Install fixture",
            OverallPercent = 10,
        });
        await Task.Delay(50);

        Assert.True(vm.Interaction.IsAwaitingOperator);
        Assert.Equal("Install fixture", vm.Interaction.OperatorPromptMessage);
        Assert.True(string.IsNullOrEmpty(vm.HeroStatusLine));
        Assert.Equal("Awaiting", vm.HeroChipText);
    }

    [Fact]
    public async Task Chart_workspace_restores_after_operator_prompt()
    {
        var vm = CreateVm(settings: new AppSettings { PlotRefreshHz = 60 });
        vm.UiScheduler = action => action();
        await vm.ProgramSelection.RefreshProgramsCommand.ExecuteAsync();
        await ConfirmReadyAsync(vm, "SN-CHART");
        vm.StepTree.SelectedStep = Flatten(vm.StepTree.Hierarchy).First(step => step.Name == "Acquire VDC");
        vm.IngestProgress(new OpenTapProgress
        {
            Message = "Acquire",
            StepName = "Acquire VDC",
            StepPath = "Sample Hardware Suite/Voltage Sweep/Acquire VDC",
            Sample = new MeasurementSampleEvent("VDC", 0, 1.2, DateTimeOffset.UtcNow, DisplayRole: "timeseries"),
            OverallPercent = 20,
        });
        await Task.Delay(50);
        Assert.True(vm.Live.HasChartData);
        vm.Workspace.OpenChart();
        Assert.True(vm.Workspace.ShowChart);

        vm.IngestProgress(new OpenTapProgress
        {
            Message = "Install fixture",
            AwaitingOperator = true,
            OperatorPromptMessage = "Install fixture",
            OverallPercent = 30,
        });
        await Task.Delay(50);
        Assert.True(vm.Workspace.ShowInteraction);
        Assert.True(vm.Workspace.ShowChart);
        Assert.Equal(RunWorkspace.Chart, vm.Workspace.Selected);

        await vm.ContinueOperatorCommand.ExecuteAsync();
        Assert.False(vm.Workspace.ShowInteraction);
        Assert.True(vm.Workspace.ShowChart);
    }

    [Fact]
    public async Task Out_of_band_warns_via_shell_without_leaving_steps()
    {
        var shell = new ShellNotificationViewModel();
        var vm = CreateVm(settings: new AppSettings { PlotRefreshHz = 60 }, shellNotification: shell);
        vm.UiScheduler = action => action();
        await vm.ProgramSelection.RefreshProgramsCommand.ExecuteAsync();
        await ConfirmReadyAsync(vm, "SN-OOB");
        var acquire = Flatten(vm.StepTree.Hierarchy).First(s =>
            s.Name.Contains("Acquire", StringComparison.OrdinalIgnoreCase));
        _ = vm.Live.ApplySample(
            new MeasurementSampleEvent(
                "VDC",
                0,
                9.9,
                DateTimeOffset.UtcNow,
                DisplayRole: "timeseries",
                LimitLow: 0,
                LimitHigh: 1),
            acquire.Path,
            null,
            acquire);
        Assert.True(vm.Live.HasChartAttention);
        Assert.Equal(RunWorkspace.Steps, vm.Workspace.Selected);
        Assert.True(shell.HasContent);
        Assert.Contains("Out of band", shell.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal("View chart", shell.PrimaryLabel);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task Saving_a_changed_debug_mode_requires_a_fresh_program_load(bool engineer, bool active)
    {
        var store = new FakeSettingsStore { AppSettings = { IsEngineerDebugMode = engineer, UseMockVisa = true } };
        var tap = new FakeOpenTapSession(preloadSample: false) { SampleTreeFactory = DiagnosticTree };
        var vm = CreateVm(tap, settingsStore: store);
        vm.UiScheduler = action => action();
        await vm.ProgramSelection.RefreshProgramsCommand.ExecuteAsync();
        Assert.True(vm.IsSelectedProgramReady, vm.ProgramDetailsText);
        await store.SaveAppSettingsAsync();
        Assert.True(vm.IsSelectedProgramReady);
        vm.IsRunning = active;
        store.AppSettings.IsEngineerDebugMode = !engineer;
        await store.SaveAppSettingsAsync();
        Assert.Equal(active, vm.IsRunning);
        vm.IsRunning = false;
        Assert.False(vm.IsSelectedProgramReady);
        Assert.Contains("Reload", vm.ProgramAvailabilityMessage);
        Assert.False(vm.CanEditDiagnostics);
        Assert.Empty(vm.DiagnosticPaths);
        await vm.ProgramSelection.RefreshProgramsCommand.ExecuteAsync();
        Assert.True(vm.IsSelectedProgramReady, vm.ProgramDetailsText);
        Assert.Equal(!engineer, vm.CanEditDiagnostics);
    }

    [Fact]
    public async Task AppSettingsSaved_syncs_engineer_mode_to_run_board()
    {
        var store = new FakeSettingsStore { AppSettings = { IsEngineerDebugMode = false } };
        var vm = CreateVm(settings: store.AppSettings, settingsStore: store);
        Assert.False(vm.IsEngineerDebugMode);

        store.AppSettings.IsEngineerDebugMode = true;
        await store.SaveAppSettingsAsync();

        Assert.True(vm.IsEngineerDebugMode);
    }

    [Fact]
    public async Task Run_blocks_mock_resources_when_UseMockVisa_false()
    {
        var openTap = new FakeOpenTapSession();
        await openTap.LoadSampleProgramAsync();
        var settings = new AppSettings { UseMockVisa = false };
        var shell = new ShellNotificationViewModel();
        var vm = CreateVm(openTap, settings: settings, shellNotification: shell);
        StationBindRequestedEventArgs? bind = null;
        vm.NavigateToInstrumentsRequested += (_, e) => bind = e;
        await vm.ProgramSelection.RefreshProgramsCommand.ExecuteAsync();
        await ConfirmReadyAsync(vm, "SN-MOCK");

        await vm.Run.RunCommand.ExecuteAsync();

        Assert.Contains("Use mock VISA is off", vm.Status, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(0, openTap.RunCount);
        Assert.NotNull(bind);
        Assert.Equal("sample", bind.PlanId);
        Assert.Contains("DMM", bind.SlotNames);
        Assert.Equal("Open Instruments", shell.PrimaryLabel);
        Assert.True(shell.HasPrimaryAction);
    }

    [Fact]
    public async Task Run_blocks_unbound_slots_and_requests_instruments_bind()
    {
        var openTap = new FakeOpenTapSession();
        await openTap.LoadSampleProgramAsync();
        openTap.Slots[0].ResourceName = string.Empty;
        var vm = CreateVm(openTap);
        StationBindRequestedEventArgs? bind = null;
        vm.NavigateToInstrumentsRequested += (_, e) => bind = e;
        await vm.ProgramSelection.RefreshProgramsCommand.ExecuteAsync();
        await ConfirmReadyAsync(vm, "SN-UNBOUND");

        await vm.Run.RunCommand.ExecuteAsync();

        Assert.Contains("unbound", vm.Status, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(0, openTap.RunCount);
        Assert.NotNull(bind);
        Assert.Contains("DMM", bind.SlotNames);
    }

    [Fact]
    public async Task RefreshPrograms_lists_built_in_demos_once()
    {
        var openTap = new FakeOpenTapSession();
        var vm = CreateVm(openTap);
        await vm.ProgramSelection.RefreshProgramsCommand.ExecuteAsync();
        Assert.Equal(1, vm.ProgramSelection.Programs.Count(p => p.Id == "sample"));
        Assert.Equal(1, vm.ProgramSelection.Programs.Count(p => p.Id == "board-demo"));
        Assert.Equal(1, vm.ProgramSelection.Programs.Count(p => p.Id == "sweep-demo"));
        Assert.Equal(1, vm.ProgramSelection.Programs.Count(p => p.Id == "timing-demo"));
        Assert.Equal(1, vm.ProgramSelection.Programs.Count(p => p.Id == "envelope-sweep-demo"));
        Assert.Equal(1, vm.ProgramSelection.Programs.Count(p => p.Id == "station-health"));
        Assert.Equal(ProgramLoadKind.FactorySample, vm.ProgramSelection.Programs.First(p => p.Id == "sample").LoadKind);
        Assert.Equal(ProgramLoadKind.FactoryBoardDemo, vm.ProgramSelection.Programs.First(p => p.Id == "board-demo").LoadKind);
        Assert.Equal(ProgramLoadKind.FactorySweepDemo, vm.ProgramSelection.Programs.First(p => p.Id == "sweep-demo").LoadKind);
        Assert.Equal(ProgramLoadKind.FactoryTimingDemo, vm.ProgramSelection.Programs.First(p => p.Id == "timing-demo").LoadKind);
        Assert.Equal(ProgramLoadKind.FactoryEnvelopeSweepDemo, vm.ProgramSelection.Programs.First(p => p.Id == "envelope-sweep-demo").LoadKind);
        var health = vm.ProgramSelection.Programs.First(p => p.Id == "station-health");
        Assert.Equal(ProgramLoadKind.FactoryStationHealthDemo, health.LoadKind);
        Assert.False(health.Requirements.RequireSerial);
        Assert.False(health.RequireStationHealth);
        Assert.Equal(HardwareTest.Core.StationHealth.ProgramKinds.StationHealth, health.ProgramKind);
    }

    [Fact]
    public async Task Timing_demo_shows_stages_and_step_list()
    {
        var openTap = new FakeOpenTapSession();
        var vm = CreateVm(openTap);
        await vm.ProgramSelection.RefreshProgramsCommand.ExecuteAsync();
        vm.ProgramSelection.SelectedProgram =
            vm.ProgramSelection.Programs.First(p => p.Id == "timing-demo");
        for (var i = 0; i < 40 && vm.StepTree.Stages.All(s => s.DisplayName != "Derived timing checks"); i++)
        {
            await Task.Delay(25);
        }

        Assert.Contains(vm.StepTree.Stages, s => s.DisplayName == "Bump waveform");
        Assert.Contains(vm.StepTree.Stages, s => s.DisplayName == "Derived timing checks");
        Assert.Contains(vm.StepTree.Stages, s => s.DisplayName == "Safety");

        var entire = vm.StepTree.Stages.First(s => s.Step is null);
        vm.StepTree.SelectedStage = entire;
        var names = vm.StepTree.StepListItems.Select(i => i.DisplayName).ToList();
        Assert.Contains(names, n => n.Contains("Simulate bump waveform", StringComparison.Ordinal));
        Assert.Contains(names, n => n.Contains("Bump rise time", StringComparison.Ordinal));
        Assert.Contains(names, n => n.Contains("Peak overshoot", StringComparison.Ordinal));
        Assert.Contains(names, n => n.Contains("Safe Shutdown", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Envelope_sweep_demo_shows_bit_walk_stages()
    {
        var openTap = new FakeOpenTapSession();
        var vm = CreateVm(openTap);
        await vm.ProgramSelection.RefreshProgramsCommand.ExecuteAsync();
        vm.ProgramSelection.SelectedProgram =
            vm.ProgramSelection.Programs.First(p => p.Id == "envelope-sweep-demo");
        for (var i = 0; i < 40 && vm.StepTree.Stages.All(s => s.DisplayName != "Bit walk"); i++)
        {
            await Task.Delay(25);
        }

        Assert.Contains(vm.StepTree.Stages, s => s.DisplayName == "Bit walk");
        Assert.Contains(vm.StepTree.Stages, s => s.DisplayName == "Safety");

        var entire = vm.StepTree.Stages.First(s => s.Step is null);
        vm.StepTree.SelectedStage = entire;
        var names = vm.StepTree.StepListItems.Select(i => i.DisplayName).ToList();
        Assert.Contains(names, n => n.Contains("Bit walk Vout", StringComparison.Ordinal));
        Assert.Contains(names, n => n.Contains("Series summaries", StringComparison.Ordinal));
        Assert.Contains(names, n => n.Contains("In-band percent", StringComparison.Ordinal));
        Assert.Contains(names, n => n.Contains("Safe Shutdown", StringComparison.Ordinal));
    }

    [Fact]
    public async Task SessionLogExpanded_defaults_false()
    {
        var vm = CreateVm();
        await vm.ProgramSelection.RefreshProgramsCommand.ExecuteAsync();
        Assert.False(vm.StepDetail.SessionLogExpanded);
    }

    [Fact]
    public async Task Replay_recording_applies_pass_statuses_for_filters_and_inspect()
    {
        var openTap = new FakeOpenTapSession();
        await openTap.LoadSampleProgramAsync();
        var recordings = Path.GetFullPath(
            Path.Combine(AppContext.BaseDirectory, "fixtures", "opentap", "recordings"));
        var summary = openTap.ReplayRecording(recordings, "sample-pass");
        Assert.Equal(RunResult.Passed, summary.Result);
        Assert.Equal(
            "Pass",
            FlattenNodes(openTap.StepTree).First(n => n.Name == "Acquire VDC").StatusText);

        var vm = CreateVm(openTap);
        vm.UiScheduler = action => action();
        await vm.ProgramSelection.RefreshProgramsCommand.ExecuteAsync();

        var leaf = Flatten(vm.StepTree.Hierarchy).First(s => s.Name == "Acquire VDC");
        Assert.Equal("Pass", leaf.StatusText);

        vm.StepTree.StepStatusFilter = StepStatusFilter.Fail;
        Assert.Empty(vm.StepTree.StepRows);
        vm.StepTree.StepStatusFilter = StepStatusFilter.All;
        Assert.Contains(vm.StepTree.StepRows, r => r.Name == "Acquire VDC");
        Assert.Equal(2, vm.StepTree.SuitePassedCount);

        var inspect = new Features.Inspect.InspectViewModel(openTap);
        inspect.Refresh();
        var identity = Flatten(inspect.Hierarchy)
            .First(s => s.Name == "Identity" || s.Path.EndsWith("/Identity", StringComparison.Ordinal));
        Assert.Equal("Pass", identity.ChipText);
    }

    [Fact]
    public async Task LoadPlanShape_empty_group_exposes_no_leaves_under_empty_section()
    {
        var openTap = new FakeOpenTapSession();
        await openTap.LoadPlanShapeAsync(PlanShapeFixtures.EmptyGroupName);
        var empty = FlattenNodes(openTap.StepTree)
            .First(n => n.Name.Equals("Empty Section", StringComparison.OrdinalIgnoreCase));
        Assert.Empty(empty.Children);
    }

    [Fact]
    public async Task Block_gate_disables_start_and_override_off_restores_it()
    {
        var settingsStore = new FakeSettingsStore();
        var healthStore = new FakeStationHealthStore();
        var settings = settingsStore.AppSettings;
        var gate = new StationHealthGate(healthStore, settings);
        var vm = CreateVm(
            settings: settings,
            settingsStore: settingsStore,
            clock: new FakeClock(new DateTimeOffset(2026, 9, 10, 12, 0, 0, TimeSpan.Zero)),
            stationHealthStore: healthStore,
            stationHealthGate: gate);
        await ConfirmReadyAsync(vm);
        vm.ProgramSelection.Programs.Add(new ProgramItemViewModel
        {
            Id = "dut-gated",
            DisplayName = "DUT gated",
            Path = SampleProgramFactory.EmbeddedName,
            DutFamily = "generic",
            LoadKind = ProgramLoadKind.FactorySample,
            Requirements = ProgramRequirements.Sample,
            RequireStationHealth = true,
            StationHealthGate = StationHealthGates.Block,
            StationHealthMaxAgeHours = 24,
        });
        vm.ProgramSelection.SelectedProgram = vm.ProgramSelection.Programs[^1];
        vm.RefreshStationHealthGate();

        Assert.False(vm.CanStartRun);
        Assert.Contains("missing", vm.CanStartRunTip, StringComparison.OrdinalIgnoreCase);

        settings.StationHealthGateOverride = StationHealthGateOverrides.Off;
        await settingsStore.SaveAppSettingsAsync();
        Assert.True(vm.CanStartRun);
    }

    private static IEnumerable<OpenTapStepNode> FlattenNodes(IEnumerable<OpenTapStepNode> roots)
    {
        foreach (var node in roots)
        {
            yield return node;
            foreach (var child in FlattenNodes(node.Children))
            {
                yield return child;
            }
        }
    }

    private static IEnumerable<HierarchyStepViewModel> Flatten(IEnumerable<HierarchyStepViewModel> roots)
    {
        foreach (var root in roots)
        {
            yield return root;
            foreach (var child in Flatten(root.Children))
            {
                yield return child;
            }
        }
    }
}
