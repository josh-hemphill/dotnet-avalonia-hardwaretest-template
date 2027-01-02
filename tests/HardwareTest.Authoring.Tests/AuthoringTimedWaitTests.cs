using System.Text.Json;
using HardwareTest.OpenTap.Host;
using HardwareTest.OpenTap.Plugins.Basic;
using OpenTap;
using Xunit;

namespace HardwareTest.Authoring.Tests;

[Collection("AuthoringOpenTap")]
public sealed class AuthoringTimedWaitTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("timed-wait-").FullName;

    private readonly List<AuthoringWorkspaceViewModel> _opened = [];

    public void Dispose()
    {
        // Recovery copies are written in the background.
        foreach (var vm in _opened) vm.StopRecoveryAsync().GetAwaiter().GetResult();
        Directory.Delete(_root, recursive: true);
    }

    private string Folder() => Directory.CreateDirectory(Path.Combine(_root, Path.GetRandomFileName())).FullName;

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
        Assert.Equal(((WaitNode)draft.Measure[1]).Wait with { Name = "Soak 2" }, Assert.IsType<WaitNode>(draft.Measure[2]).Wait);
        draft = AuthoringSequenceOperations.AddSection(draft, "Power");
        draft = AuthoringSequenceOperations.MoveToSection(draft, Row(draft, id), draft.Measure[^1].NodeId);
        Assert.Equal(id, Assert.Single(Assert.IsType<SectionNode>(draft.Measure[^1]).Children).NodeId);
    }

    [Fact]
    public void Added_and_duplicated_waits_get_names_that_Operator_accepts()
    {
        var draft = Program();
        ProgramDraft Add(SequenceRow? at)
        {
            return AuthoringSequenceOperations.Insert(draft, AuthoringRecipeIds.Wait, at, before: false);
        }
        ProgramDraft Copy(Guid id)
        {
            return AuthoringSequenceOperations.Duplicate(draft, Row(draft, id));
        }

        // Setup, Measure, and two loops, which give their steps the same path.
        draft = Add(Row(draft, draft.Setup[^1].NodeId));
        draft = Copy(draft.Setup[^1].NodeId);
        draft = Add(null);
        draft = Copy(draft.Measure[^1].NodeId);
        draft = AuthoringSequenceOperations.Repeat(draft, Row(draft, draft.Measure[0].NodeId));
        draft = Add(Row(draft, Assert.IsType<RepeatNode>(draft.Measure[0]).Children[0].NodeId));
        draft = Copy(draft.Measure[0].NodeId);
        // An author who numbers their own steps gets the next number.
        draft = AuthoringSequenceOperations.Rename(draft, Row(draft, draft.Measure[^1].NodeId), "Zone 7");
        draft = Copy(draft.Measure[^1].NodeId);
        Assert.Equal(["Timed Wait", "Timed Wait 2", "Timed Wait 5", "Timed Wait 6", "Timed Wait 3", "Zone 7", "Zone 8"],
            AuthoringWaits.In(draft).Select(item => item.Wait.Name));

        // The metric keeps its name when its loop is copied, so compile the waits alone.
        var waits = draft with { Measure = [.. draft.Measure.Select(node => node is RepeatNode loop ? loop with { Children = [loop.Children[^1]] } : node)] };
        var path = Path.Combine(Folder(), "sample.TapPlan");
        new PlanCompiler().Save(waits, path);
        Assert.DoesNotContain(PlanContractValidator.ValidateFile(path, new PlanContractOptions()).Findings, finding => finding.Code == PlanContractValidator.Codes.DuplicateLeafPath);
    }

    [Theory]
    [InlineData(false, true)]
    [InlineData(true, true)]
    [InlineData(true, false)]
    public void Waits_keep_their_phase_in_a_program_called_Setup(bool inSetup, bool inMeasure)
    {
        var draft = Program();
        draft.Sidecar.DisplayName = "Setup";
        var measured = new WaitNode(new("Soak", "Soaking", 5));
        var before = new TimedWaitSetup(new("Warm up", "Warming", 10));
        draft = draft with { Setup = inSetup ? [before] : [], Measure = inMeasure ? [measured] : [] };
        var path = Path.Combine(Folder(), draft.PlanId + ".TapPlan");
        for (var round = 0; round < 2; round++)
        {
            new PlanCompiler().Save(draft, path);
            draft = new PlanCompiler().Load(path);
            Assert.Equal(inSetup ? [before.NodeId] : [], draft.Setup.Select(action => action.NodeId));
            Assert.Equal(inMeasure ? [measured] : [], draft.Measure);
        }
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
        var measure = new WaitNode(new("Settle", "Supply settling", BasicExecutionLimits.MinimumWaitSeconds, WaitSkipPolicy.WhileWaiting, WaitPausePolicy.FreezeCountdown));
        var draft = Program();
        draft = draft with { Setup = [draft.Setup[0], setup, .. draft.Setup.Skip(1)], Measure = [draft.Measure[0], measure, .. draft.Measure.Skip(1)] };

        Assert.DoesNotContain(AuthoringIssueService.GetIssues(draft), issue => issue.Code == AuthoringCompileCodes.WaitDuration);
        var json = JsonSerializer.Serialize(AuthoringDocumentDto.FromDraft(draft), AuthoringDocumentJsonContext.Default.AuthoringDocumentDto);
        Assert.Contains("\"pause\": \"FreezeCountdown\"", json, StringComparison.Ordinal);
        var source = JsonSerializer.Deserialize(json, AuthoringDocumentJsonContext.Default.AuthoringDocumentDto)!.ToDraft();
        Assert.True(AuthoringDocumentSnapshot.Capture(draft).ContentEquals(AuthoringDocumentSnapshot.Capture(source)));

        var path = Path.Combine(Folder(), "sample.TapPlan");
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
        Assert.Equal((node.NodeId, nameof(AuthoringWorkspaceViewModel.WaitDurationSeconds)), (issue.NodeId, issue.Field));
        // Text typed over an unusable time is one problem, not two.
        var state = draft.AuthoringState.Clone();
        state.IncompleteNumericText[AuthoringDocumentState.FieldKey(node.NodeId, nameof(AuthoringWorkspaceViewModel.WaitDurationSeconds))] = "abc";
        issue = Assert.Single(AuthoringIssueService.GetIssues(draft with { AuthoringState = state }), issue => issue.Code == AuthoringCompileCodes.WaitDuration);
        Assert.EndsWith("Saved input: 'abc'.", issue.Message, StringComparison.Ordinal);
        var path = Path.Combine(Folder(), "sample.TapPlan");
        Assert.Contains(AuthoringCompileCodes.WaitDuration, Assert.Throws<AuthoringWorkspaceException>(() => new PlanCompiler().Save(draft, path)).Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Waits_that_exceed_the_run_budget_are_reported_and_block_compilation()
    {
        var first = new WaitNode(new("Warm up", "Warming", 1_000));
        var second = new WaitNode(new("Soak", "Soaking", 400));
        var draft = Program();
        ProgramDraft With(int repeats)
        {
            return draft with
            {
                Setup = [.. draft.Setup, new TimedWaitSetup(new("Settle", "Settling", 1.5))],
                Measure = [.. draft.Measure, first, new RepeatNode(repeats, [second])],
            };
        }

        Assert.DoesNotContain(AuthoringIssueService.GetIssues(With(1)), issue => issue.Code == AuthoringCompileCodes.WaitTotal);
        var over = With(3);
        var issue = Assert.Single(AuthoringIssueService.GetIssues(over), issue => issue.Code == AuthoringCompileCodes.WaitTotal);
        Assert.Equal(second.NodeId, issue.NodeId); // 1,200 s in the loop is more than the 1,000 s wait.
        Assert.Contains("take 220", issue.Message, StringComparison.Ordinal);
        Assert.Contains("1800 s", issue.Message, StringComparison.Ordinal);
        Assert.Equal("Edit wait time", issue.RecoveryLabel);
        var path = Path.Combine(Folder(), "sample.TapPlan");
        Assert.Contains(AuthoringCompileCodes.WaitTotal, Assert.Throws<AuthoringWorkspaceException>(() => new PlanCompiler().Save(over, path)).Message, StringComparison.Ordinal);

        // Authoring and the host agree on both sides of the limit, acquisitions included.
        new PlanCompiler().Save(With(1), path);
        PlanExecutionBudget.Validate(TestPlan.Load(path));
        var exact = draft with { Setup = [], Measure = [first, new WaitNode(new("Rest", "Resting", 800))] };
        Assert.Null(AuthoringWaits.TotalIssue(exact));

        // While a time is being retyped, the last usable one is not part of a definite total. The unfinished field has its own finding.
        var retyped = new AuthoringDocumentState();
        retyped.IncompleteNumericText[AuthoringDocumentState.FieldKey(first.NodeId, nameof(AuthoringWorkspaceViewModel.WaitDurationSeconds))] = "";
        Assert.Equal([AuthoringCompileCodes.WaitDuration], AuthoringIssueService.GetIssues(over with { AuthoringState = retyped })
            .Select(item => item.Code).Where(code => code is AuthoringCompileCodes.WaitDuration or AuthoringCompileCodes.WaitTotal));
        ProgramDraft Fractions(double seconds)
        {
            return exact with { Measure = [new WaitNode(new("Rest", "Resting", seconds)), new WaitNode(new("Soak", "Soaking", 1783.9))] };
        }

        Assert.Null(AuthoringWaits.TotalIssue(Fractions(16.1)));
        // The compiler runs a loop at least once, so the total counts it once too.
        Assert.Contains("take 1900 s", AuthoringWaits.TotalIssue(exact with { Measure = [new RepeatNode(0, [first]), new WaitNode(new("Rest", "Resting", 900))] })!.Value.Message, StringComparison.Ordinal);
        Assert.Null(AuthoringWaits.TotalIssue(exact with { Measure = [new WaitNode(new("Rest", "Resting", 9_000)), new RepeatNode(2, [first])] }));
        Assert.Contains("take 1800.001 s", AuthoringWaits.TotalIssue(Fractions(16.1001))!.Value.Message, StringComparison.Ordinal);
        var acquisition = draft with { Setup = [], Measure = [.. exact.Measure, draft.Measure[0]] };
        _ = Assert.NotNull(AuthoringWaits.TotalIssue(acquisition));
        Assert.Null(AuthoringWaits.TotalIssue(draft with { Measure = [.. Enumerable.Repeat(draft.Measure[0], 5)] }));
    }

    [Theory]
    [InlineData(AuthoringFunctionIds.BasicAcquireVoltage, null, null)]
    [InlineData(AuthoringFunctionIds.BasicAcquireVoltage, "samplecount", "12")]
    [InlineData(AuthoringFunctionIds.BasicAcquireVoltage, "INTERVALMS", "9")]
    [InlineData(AuthoringFunctionIds.BasicAcquireVoltage, "Enabled", "false")]
    [InlineData(AuthoringFunctionIds.BasicBitSweepAcquire, null, null)]
    [InlineData(AuthoringFunctionIds.BasicBitSweepAcquire, "bitcount", "7")]
    public void Total_counts_an_acquisition_exactly_as_Operator_does(string function, string? setting, string? value)
    {
        var settings = new Dictionary<string, string>();
        if (setting is not null) settings[setting] = value!;
        var metric = new MetricDraft("Acquire", "VDC", "Series", "V", null, null, new MeasureSource("DMM", function, settings));
        // Find the acquisition's share that Operator counts, then put the total on its limit and one step above it.
        var plan = new TestPlan();
        plan.ChildTestSteps.Add(PlanCompiler.PreviewStep(metric));
        var counted = Enumerable.Range(0, 1_000).First(limit =>
        {
            try { PlanExecutionBudget.Validate(plan, new() { MaximumPlannedDwellMilliseconds = limit }); return true; }
            catch (InvalidDataException) { return false; }
        });
        Assert.Equal(value == "false", counted == 0);
        foreach (var over in new[] { 0, 1 })
        {
            var seconds = (BasicExecutionLimits.MaximumPlannedDwellMilliseconds - counted + over) / 1_000d;
            var draft = Program() with { Setup = [], Measure = [new MetricNode(metric), new WaitNode(new("Soak", "Soaking", seconds - 900)), new WaitNode(new("Rest", "Resting", 900))] };
            Assert.Equal(over == 1, AuthoringWaits.TotalIssue(draft) is not null);
        }
    }

    [Theory]
    [InlineData(AuthoringFunctionIds.BasicAcquireVoltage, "SampleCount")]
    [InlineData(AuthoringFunctionIds.BasicBitSweepAcquire, "BitCount")]
    public void Total_counts_an_acquisition_that_a_file_stores_as_an_algorithm(string function, string count)
    {
        var settings = new Dictionary<string, string> { [count] = "11", ["IntervalMs"] = "10000" };
        static ProgramDraft With(MetricSource source)
        {
            return Program() with { Setup = [], Measure = [new MetricNode(new("Acquire", "VDC", "Series", "V", null, null, source)), new WaitNode(new("Soak", "Soaking", 1_750))] };
        }

        var expected = AuthoringWaits.TotalIssue(With(new MeasureSource("DMM", function, settings)))!.Value.Message;
        Assert.Contains("take 1850 s", expected, StringComparison.Ordinal);
        Assert.Equal(expected, AuthoringWaits.TotalIssue(With(new AlgorithmSource(function, [], settings) { InstrumentSlot = "DMM" }))!.Value.Message);
    }

    [Fact]
    public void Total_blames_the_acquisitions_when_no_shorter_wait_can_help()
    {
        static MetricNode Acquire(int samples)
        {
            return new(new("Acquire", "VDC", "Series", "V", null, null, new MeasureSource("DMM", AuthoringFunctionIds.BasicAcquireVoltage,
                new Dictionary<string, string> { ["SampleCount"] = samples.ToString(System.Globalization.CultureInfo.InvariantCulture), ["IntervalMs"] = "10000" })));
        }

        var (shorter, longer) = (Acquire(31), Acquire(61));
        ProgramDraft With(int times)
        {
            return Program() with { Setup = [], Measure = [shorter, new RepeatNode(times, [longer]), new WaitNode(new("Soak", "Soaking", 60))] };
        }

        // 300 s and twice 600 s leave room for the wait. A third time takes more than the limit without it.
        Assert.Null(AuthoringWaits.TotalIssue(With(2)));
        var issue = Assert.Single(AuthoringIssueService.GetIssues(With(3)), issue => issue.Code == AuthoringCompileCodes.WaitTotal);
        Assert.Equal(longer.NodeId, issue.NodeId);
        Assert.Null(issue.Field);
        Assert.Contains("Timed acquisitions alone take 2100 s", issue.Message, StringComparison.Ordinal);
        Assert.Contains("Take fewer samples", issue.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("Shorten a wait", issue.Message, StringComparison.Ordinal);
        // The acquisitions fit, so a shorter wait is still the answer.
        Assert.Contains("Shorten a wait", AuthoringWaits.TotalIssue(With(2) with { Measure = [shorter, longer, longer, new WaitNode(new("Soak", "Soaking", 600))] })!.Value.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("SampleCount", "")]
    [InlineData("SampleCount", "10001")]
    [InlineData("IntervalMs", "-1")]
    [InlineData("Enabled", "maybe")]
    public void Total_leaves_an_unusable_acquisition_to_its_own_check(string setting, string value)
    {
        var settings = new Dictionary<string, string> { ["SampleCount"] = "10", ["IntervalMs"] = "1000", [setting] = value };
        var metric = new MetricDraft("Acquire", "VDC", "Series", "V", null, null, new MeasureSource("DMM", AuthoringFunctionIds.BasicAcquireVoltage, settings));
        Assert.Null(AuthoringWaits.TotalIssue(Program() with { Setup = [], Measure = [new MetricNode(metric), new WaitNode(new("Soak", "Soaking", 1800))] }));
    }

    [Fact]
    public void New_wait_avoids_the_name_of_a_disabled_one()
    {
        // Authoring keeps a disabled step as it was, and Operator counts it when it looks for shared paths.
        var draft = Program();
        var path = Path.Combine(Folder(), draft.PlanId + ".TapPlan");
        new PlanCompiler().Save(draft with { Measure = [new SectionNode("Rail", [draft.Measure[0], new WaitNode(AuthoringWaits.NewWait)])] }, path);
        var plan = TestPlan.Load(path);
        plan.ChildTestSteps.RecursivelyGetAllTestSteps(TestStepSearch.All).OfType<TimedWaitStep>().Single().Enabled = false;
        plan.Save(path);
        draft = new PlanCompiler().Load(path);
        var section = Assert.IsType<SectionNode>(draft.Measure[0]);
        _ = Assert.IsType<RawStepNode>(section.Children[1]);
        var added = AuthoringWaits.WithUniqueName(AuthoringWaits.NewWait, AuthoringWaits.StepNames(draft));
        Assert.Equal("Timed Wait 2", added.Name);
        new PlanCompiler().Save(draft with { Measure = [section with { Children = [.. section.Children, new WaitNode(added)] }] }, path);
        Assert.DoesNotContain(PlanContractValidator.ValidateFile(path, new PlanContractOptions()).Findings, finding => finding.Code == PlanContractValidator.Codes.DuplicateLeafPath);
        Assert.DoesNotContain("<TestStep", AuthoringWaits.StepNames(draft with { Measure = [new RawStepNode("Vendor.Step", "<TestStep")] }));
    }

    [Theory]
    [InlineData("Fixed_Count", 900, null)]
    [InlineData("Fixed_Count", 1000, "take 2000 s")]
    [InlineData("Until", 1, "has no limit")]
    public void Total_counts_an_imported_engine_repeat(string action, double seconds, string? expected)
    {
        AuthoringPluginSearch.Search();
        var repeat = (ITestStep)TypeData.GetTypeData("OpenTap.Plugins.BasicSteps.RepeatStep").CreateInstance();
        var kind = repeat.GetType().GetProperty("Action")!;
        kind.SetValue(repeat, Enum.Parse(kind.PropertyType, action));
        repeat.GetType().GetProperty("Count")!.SetValue(repeat, 2u);
        repeat.ChildTestSteps.Add(new TimedWaitStep { Name = "Soak", DurationSeconds = seconds });
        var plan = new TestPlan();
        plan.ChildTestSteps.Add(repeat);
        var path = Path.Combine(Folder(), "raw.TapPlan");
        plan.Save(path);
        var xml = System.Xml.Linq.XDocument.Load(path).Descendants().First(element => element.Name.LocalName == "TestStep");
        var imported = new RawStepNode(repeat.GetType().FullName!, xml.ToString(System.Xml.Linq.SaveOptions.DisableFormatting));
        var issue = AuthoringWaits.TotalIssue(Program() with { Setup = [], Measure = [imported] });
        Assert.Equal(expected is null ? null : imported.NodeId, issue?.NodeId);
        if (expected is null) return;
        Assert.Contains(expected, issue!.Value.Message, StringComparison.Ordinal);
        Assert.Contains("in the editor that created", issue.Value.Message, StringComparison.Ordinal);

        // An imported step has no wait form, so the finding selects the step instead of a field.
        var vm = Opened();
        vm.ReplaceSelected(vm.SelectedProgram! with { Measure = [imported] });
        var finding = Assert.Single(vm.EditingIssues, item => item.Code == AuthoringCompileCodes.WaitTotal);
        Assert.Equal((null, null, "Open location"), (finding.Section, finding.Field, finding.RecoveryLabel));
        var target = vm.NavigateEditingIssue(finding)!;
        Assert.Equal((imported.NodeId, null, null), (target.NodeId, target.Section, target.Field));
        Assert.Equal(imported.NodeId, vm.SelectedSequence!.NodeId);
    }

    [Fact]
    public void Total_counts_what_an_imported_group_holds()
    {
        AuthoringPluginSearch.Search();
        RawStepNode Imported(bool enabled)
        {
            // A group that Authoring cannot show keeps its original steps.
            var group = new RepeatLoopStep { Name = "Vendor", Count = 1, Enabled = enabled };
            group.ChildTestSteps.Add(new TimedWaitStep { Name = "Soak", DurationSeconds = 700 });
            group.ChildTestSteps.Add(new AcquireVoltageStep { SampleCount = 101, IntervalMs = 1_000 });
            var plan = new TestPlan();
            plan.ChildTestSteps.Add(group);
            var path = Path.Combine(Folder(), "raw.TapPlan");
            plan.Save(path);
            var xml = System.Xml.Linq.XDocument.Load(path).Descendants().First(element => element.Name.LocalName == "TestStep");
            return new(group.GetType().FullName!, xml.ToString(System.Xml.Linq.SaveOptions.DisableFormatting));
        }

        var rest = new WaitNode(new("Rest", "Resting", 300));
        var draft = Program() with { Setup = [], Measure = [new RepeatNode(2, [Imported(true)]), rest] };
        var (nodeId, editable, message) = AuthoringWaits.TotalIssue(draft)!.Value;
        Assert.Contains("take 1900 s", message, StringComparison.Ordinal);
        // Every edit checks a copy of the program. The copy must not read the imported step from disk again.
        var copy = Assert.IsType<RepeatNode>(AuthoringDocumentSnapshot.Capture(draft).Restore().Measure[0]);
        Assert.True(AuthoringWaits.ImportedDwell.TryGetValue(Assert.IsType<RawStepNode>(copy.Children[0]).XmlFragment, out _));
        Assert.True(editable);
        Assert.Equal(rest.NodeId, nodeId); // The wait that can be edited here, although the import takes longer.
        var alone = Imported(true);
        Assert.Equal(alone.NodeId, AuthoringWaits.TotalIssue(draft with { Measure = [new RepeatNode(3, [alone])] })!.Value.NodeId);
        Assert.Null(AuthoringWaits.TotalIssue(draft with { Measure = [new RepeatNode(2, [Imported(false)]), rest] }));
        Assert.Null(AuthoringWaits.TotalIssue(draft with { Measure = [new RepeatNode(3, [new RawStepNode("Vendor.TimedWaitStep", "<TestStep type='Vendor.TimedWaitStep' />")]), rest] }));
    }

    [Theory]
    [InlineData("End of section")]
    [InlineData("End of matching phase")]
    public void Wait_added_at_the_end_follows_the_selected_phase(string position)
    {
        foreach (var asynchronous in new[] { false, true })
        {
            var draft = Program();
            var first = Row(draft, draft.Setup[0].NodeId);
            ProgramDraft Insert(SequenceRow selected)
            {
                if (asynchronous)
                {
                    return AuthoringWorkspaceViewModel.EvaluateRecipeAvailability(new(Guid.NewGuid(), AuthoringDocumentSnapshot.Capture(draft),
                        selected.NodeId, AuthoringRecipeIds.Wait, position, "", true)).Prepared!;
                }

                var vm = Opened(demo: true);
                vm.InsertRecipeAtSectionEnd(AuthoringRecipeIds.Prompt);
                vm.InsertRecipeAtSectionEnd(AuthoringRecipeIds.Acquire);
                vm.InsertRecipeAtSectionEnd(AuthoringRecipeIds.Prompt);
                vm.SelectSequence(vm.SequenceItems.ToList().FindIndex(row => selected.Section == SequenceSection.Setup
                    ? row.Kind == SequenceRowKind.Setup : row.Kind == SequenceRowKind.Metric));
                vm.SelectedRecipeId = AuthoringRecipeIds.Wait;
                vm.InsertionPosition = position;
                vm.InsertSelectedRecipe();
                return vm.SelectedProgram!;
            }

            _ = Assert.IsType<TimedWaitSetup>(Insert(first).Setup[^1]);
            var measured = Insert(Row(draft, draft.Measure[0].NodeId));
            Assert.DoesNotContain(measured.Setup, action => action is TimedWaitSetup);
            _ = Assert.Single(AuthoringWaits.In(measured));
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Wait_can_be_the_first_step_of_an_empty_Setup(bool otherSteps)
    {
        var vm = Opened();
        if (otherSteps)
        {
            vm.SelectedRecipeId = AuthoringRecipeIds.Wait;
            vm.InsertSelectedRecipe();
        }

        Assert.Empty(vm.SelectedProgram!.Setup);
        vm.SelectedRecipeId = AuthoringRecipeIds.Wait;
        vm.InsertionPosition = vm.InsertionPositions.Single(position => position == "End of Setup");
        Assert.True(vm.CanInsertRecipe, vm.SelectedRecipePrerequisites);
        if (!otherSteps)
        {
            Assert.Equal("No steps yet. The first step goes into Setup.", vm.SequenceOperationTarget);
            // Safe Shutdown has a phase of its own, whatever insertion point is chosen.
            vm.SelectedRecipeId = AuthoringRecipeIds.Shutdown;
            Assert.True(vm.CanInsertRecipe, vm.SelectedRecipePrerequisites);
            Assert.Equal("No steps yet. The first step goes into its matching phase.", vm.SequenceOperationTarget);
            // Setup is named only for a step that can go there, or the palette would contradict its own line below.
            foreach (var recipe in new[]
            {
                AuthoringRecipeIds.Acquire, AuthoringRecipeIds.MeanGte, AuthoringRecipeIds.BandScalar, AuthoringRecipeIds.SeriesCompliance, AuthoringRecipeIds.Formula,
                AuthoringRecipeIds.TransferFunction, AuthoringRecipeIds.Repeat, AuthoringRecipeIds.Identity, AuthoringRecipeIds.Prompt, AuthoringRecipeIds.Input,
            })
            {
                vm.SelectedRecipeId = recipe;
                Assert.Equal(recipe, vm.SelectedRecipe?.Id);
                var fits = recipe is AuthoringRecipeIds.Identity or AuthoringRecipeIds.Prompt or AuthoringRecipeIds.Input;
                Assert.Equal((recipe, fits), (recipe, vm.SequenceOperationTarget.Contains("goes into Setup", StringComparison.Ordinal)));
                Assert.True(fits || !vm.CanInsertRecipe, recipe);
            }

            vm.SelectedRecipeId = AuthoringRecipeIds.Wait;
        }

        var prepared = AuthoringWorkspaceViewModel.EvaluateRecipeAvailability(new(Guid.NewGuid(), AuthoringDocumentSnapshot.Capture(vm.SelectedProgram!),
            vm.SelectedSequence?.NodeId, AuthoringRecipeIds.Wait, vm.InsertionPosition, "", true)).Prepared!;
        vm.InsertSelectedRecipe();
        foreach (var draft in new[] { vm.SelectedProgram!, prepared })
        {
            _ = Assert.IsType<TimedWaitSetup>(Assert.Single(draft.Setup));
            Assert.Equal(otherSteps ? 2 : 1, AuthoringWaits.In(draft).Count());
        }

        Assert.Equal(SequenceSection.Setup, vm.SelectedSequence!.Section);
        Assert.True(vm.HasWaitEditor);
        Assert.False(vm.HasSectionEditor);
        vm.InsertSelectedRecipe();
        Assert.Equal(2, vm.SelectedProgram!.Setup.Count);
        var path = Path.Combine(Folder(), "wait.TapPlan");
        new PlanCompiler().Save(vm.SelectedProgram!, path);
        Assert.Equal(2, new PlanCompiler().Load(path).Setup.OfType<TimedWaitSetup>().Count());

        foreach (var recipe in new[] { AuthoringRecipeIds.Acquire, AuthoringRecipeIds.Formula })
        {
            vm.SelectedRecipeId = recipe;
            Assert.False(vm.CanInsertRecipe);
            Assert.StartsWith("Select an insertion point in Measure", vm.SelectedRecipePrerequisites, StringComparison.Ordinal);
        }
    }

    [Theory]
    [InlineData("\"skip\": \"BeforeStart\"", "\"skip\": 99")]
    [InlineData("\"pause\": \"FreezeCountdown\"", "\"pause\": -1")]
    public void Source_with_an_unknown_wait_choice_is_refused(string known, string unknown)
    {
        var draft = Program();
        draft = draft with { Measure = [.. draft.Measure, new WaitNode(new("Soak", "Soaking", 5, WaitSkipPolicy.BeforeStart, WaitPausePolicy.FreezeCountdown))] };
        var json = JsonSerializer.Serialize(AuthoringDocumentDto.FromDraft(draft), AuthoringDocumentJsonContext.Default.AuthoringDocumentDto);
        Assert.Contains(known, json, StringComparison.Ordinal);
        var changed = JsonSerializer.Deserialize(json.Replace(known, unknown, StringComparison.Ordinal), AuthoringDocumentJsonContext.Default.AuthoringDocumentDto)!;
        Assert.Contains("on the wait 'Soak'", Assert.Throws<InvalidDataException>(changed.ToDraft).Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Draft_schema_requires_the_settings_of_a_wait_at_every_level()
    {
        using var stream = typeof(PlanCompiler).Assembly.GetManifestResourceStream("HardwareTest.Authoring.authoring-draft.schema.json")!;
        var schema = System.Text.Json.Nodes.JsonNode.Parse(stream)!;
        var node = schema["$defs"]!["node"]!;
        foreach (var list in new[] { schema["properties"]!["setup"], schema["properties"]!["measure"], node["properties"]!["children"] })
            Assert.Equal("#/$defs/node", (string?)list!["items"]!["$ref"]);
        Assert.Equal("wait", (string?)node["if"]!["properties"]!["kind"]!["const"]);
        Assert.Equal(["name", "wait"], node["then"]!["required"]!.AsArray().Select(item => (string?)item));
        var wait = schema["$defs"]!["wait"]!["properties"]!;
        Assert.Equal(Enum.GetNames<WaitSkipPolicy>(), wait["skip"]!["enum"]!.AsArray().Select(item => (string?)item));
        Assert.Equal(Enum.GetNames<WaitPausePolicy>(), wait["pause"]!["enum"]!.AsArray().Select(item => (string?)item));
        Assert.Equal(BasicExecutionLimits.MaximumPlannedDwellMilliseconds / 1_000, (double?)wait["durationSeconds"]!["maximum"]);
    }

    [Theory]
    [InlineData("delay")]
    [InlineData("soak")]
    [InlineData("settle")]
    [InlineData("warm up")]
    [InlineData("countdown")]
    public void Palette_finds_the_wait_by_the_words_an_author_would_use(string words)
    {
        var vm = Opened();
        vm.RecipeSearch = words;
        Assert.Contains(vm.Recipes, recipe => recipe.Id == AuthoringRecipeIds.Wait);
    }

    [Fact]
    public void Waits_alone_are_not_a_measurement()
        => Assert.False(AuthoringSequence.HasMeasurement([new WaitNode(new("Soak", "Soaking", 5))]));

    [Theory]
    [InlineData(SequenceSection.Setup)]
    [InlineData(SequenceSection.Measure)]
    public void Inspector_edits_settings_and_keeps_an_incomplete_duration(SequenceSection section)
    {
        var vm = Opened();
        vm.SelectedRecipeId = AuthoringRecipeIds.Prompt;
        vm.InsertSelectedRecipe();
        vm.SelectedRecipeId = AuthoringRecipeIds.Wait;
        vm.InsertionPosition = section == SequenceSection.Setup ? "After selected" : "End of test steps";
        Assert.True(vm.CanInsertRecipe, vm.SelectedRecipePrerequisites);
        vm.InsertSelectedRecipe();
        Assert.Equal(section, vm.SelectedSequence!.Section);
        Assert.True(vm.HasWaitEditor);
        Assert.False(vm.HasMetricPresentation);
        Assert.False(vm.HasSetupEditor);
        Assert.Equal(["Not allowed", "Before it starts", "While waiting", "Before it starts or while waiting"], vm.WaitSkipOptions);
        Assert.Equal(["Not allowed", "Finish the wait, then pause", "Freeze the countdown"], vm.WaitPauseOptions);

        vm.WaitMessage = "Chamber settling";
        vm.WaitSkip = "While waiting";
        vm.WaitPause = "Finish the wait, then pause";
        vm.WaitDurationSeconds = "2000";
        Assert.Equal("2000", vm.WaitDurationSeconds);
        Assert.NotEmpty(vm.WaitDurationError);
        Assert.Equal(30, Selected(vm).DurationSeconds);
        Assert.Equal($"Wait time: {AuthoringWaits.DurationRequirement} Your entry is kept in this draft.", vm.SelectedStepErrors);
        var issue = Assert.Single(vm.EditingIssues, item => item.NodeId == vm.SelectedSequence.NodeId);
        Assert.Equal($"'Timed Wait': {AuthoringWaits.DurationRequirement} Saved input: '2000'.", issue.Message);
        Assert.Equal(nameof(vm.WaitDurationSeconds), vm.NavigateEditingIssue(issue)!.Field);
        Assert.Contains("operator can end it early", vm.WaitSkipHelp, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("If the operator pauses, the time still passes", vm.WaitPauseHelp, StringComparison.Ordinal);
        vm.WaitDurationSeconds = "45.5";
        Assert.Empty(vm.WaitDurationError);
        Assert.Equal(new TimedWaitDraft("Timed Wait", "Chamber settling", 45.5, WaitSkipPolicy.WhileWaiting, WaitPausePolicy.AfterWait), Selected(vm));
        Assert.Equal("Wait 45.5 s · can skip · can pause", vm.SelectedSequence.Detail);
        vm.WaitSkip = "Before it starts";
        Assert.Equal("Wait 45.5 s · asks first · can pause", vm.SelectedSequence.Detail);
        vm.WaitSkip = "Before it starts or while waiting";
        Assert.Equal("Wait 45.5 s · asks first · can skip · can pause", vm.SelectedSequence.Detail);
        vm.WaitSkip = "While waiting";
        // A total that Operator would refuse shows at the field, not only in Issues.
        vm.WaitDurationSeconds = "1000";
        Assert.Empty(vm.WaitDurationError);
        vm.DuplicateSelectedSequence();
        Assert.Contains("take 2000 s in one run", vm.WaitDurationError, StringComparison.Ordinal);
        vm.Undo();
        vm.WaitDurationSeconds = "45.5";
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

    private AuthoringWorkspaceViewModel Opened(bool demo = false)
    {
        var root = Folder();
        File.WriteAllText(Path.Combine(root, "authoring.json"), """{"schemaVersion":2,"displayName":"Wait","plansDirectory":"."}""");
        var vm = new AuthoringWorkspaceViewModel();
        _opened.Add(vm);
        vm.Open(root);
        if (demo) vm.CreateDemoProgram("wait");
        else _ = vm.InitializePlan(new("wait"));
        return vm;
    }

    private static TimedWaitDraft Selected(AuthoringWorkspaceViewModel vm)
        => vm.SelectedSetup is TimedWaitSetup setup ? setup.Wait : Assert.IsType<WaitNode>(vm.SelectedMeasure).Wait;

    private static ProgramDraft Program()
        => new[] { AuthoringRecipeIds.Prompt, AuthoringRecipeIds.Acquire, AuthoringRecipeIds.BandScalar }
            .Aggregate(MockDmmDraftFixture.Create("sample"), (draft, recipe) => AuthoringRecipeCatalog.Apply(draft, recipe));

    private static SequenceRow Row(ProgramDraft draft, Guid id)
        => AuthoringSequence.Flatten(draft).Single(row => row.NodeId == id);
}
