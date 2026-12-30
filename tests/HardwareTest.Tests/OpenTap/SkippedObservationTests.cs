using System.Text.Json;
using HardwareTest.Core.Reporting;
using HardwareTest.Core.Runs;
using HardwareTest.Core.Serialization;
using HardwareTest.Core.Settings;
using HardwareTest.OpenTap.Host;
using HardwareTest.OpenTap.Host.Worker;
using HardwareTest.OpenTap.Plugins.Basic;
using HardwareTest.Tests.Fixtures;
using HardwareTest.Tests.Time;
using MiPdf;
using MiPdf.Text;
using OpenTap;
using Xunit;

namespace HardwareTest.Tests.OpenTap;

[Collection("OpenTapSerial")]
public sealed class SkippedObservationTests
{
    private sealed class Publisher(Action<ResultSource> publish, Verdict terminal = Verdict.Pass) : TestStep
    {
        public override void Run()
        {
            publish(Results);
            UpgradeVerdict(terminal);
        }
    }

    [AllowAnyChild]
    private sealed class Container(Action<ResultSource>? publish = null, Verdict terminal = Verdict.Pass) : TestStep
    {
        public override void Run()
        {
            publish?.Invoke(Results);
            _ = RunChildSteps();
            UpgradeVerdict(terminal);
        }
    }

    private sealed class Frames : IProgress<OpenTapProgress>
    {
        public List<OpenTapProgress> Items { get; } = [];
        public void Report(OpenTapProgress value) => Items.Add(value);
    }

    private static async Task<OpenTapRunSummary> Execute(TempDataDirectory temp, Frames frames, params TestStep[] steps)
    {
        var plan = new TestPlan();
        foreach (var step in steps) plan.ChildTestSteps.Add(step);
        var settings = new AppSettings { DataDirectory = temp.Path, UseMockVisa = true, ExportOpenTapResults = true };
        using var context = new OpenTapRunContext(settings, Serilog.Log.Logger);
        return await context.ExecuteAsync(plan, "Acceptance", null, null, frames, CancellationToken.None, "skip-test",
            (_, _, _, _, _) => { }, (_, name) => "Acceptance/" + name, null, null, null);
    }

    private static Publisher Skip(string alias = "NA", Verdict terminal = Verdict.Pass, string reason = "Operator declined erase")
        => new(results => results.PublishTable("Evaluated", ["Name", "Verdict", "SkipReason"],
            new[] { "12.4" }, new[] { alias }, new[] { reason }), terminal)
        { Name = "12.4 Memory" };

    private static TestRunRecord Record(OpenTapRunSummary summary) => new()
    {
        RunId = summary.RunId,
        PlanName = summary.PlanName,
        ExecutionScope = RunExecutionScopes.FullSuite,
        Steps = summary.Steps,
        Samples = summary.Samples,
        Result = summary.Result,
        StartedAt = summary.StartedAt,
        CompletedAt = summary.CompletedAt,
    };

    [Fact]
    public async Task Mixed_publications_survive_wire_csv_storage_and_rendered_certification()
    {
        using var temp = new TempDataDirectory();
        var frames = new Frames();
        var step = new Publisher(results => results.PublishTable("Evaluated",
            ["Name", "DisplayName", "Verdict", "Value", "LimitLow", "LimitHigh", "Reason"],
            new[] { "12.1", "12.2" }, new[] { "Voltage", "Programming" }, new[] { "Pass", " N/A " },
            new[] { 1.0, double.NaN }, new[] { 0.0, 7654321 }, new[] { 2.0, 8765432 }, new[] { "", "Factory only, withheld" }))
        { Name = "12 Device" };
        var summary = await Execute(temp, frames, step, Skip("skipped"));
        Assert.True(summary.Result == RunResult.Passed, summary.ErrorMessage);
        Assert.Equal(["Pass", "Skipped"], summary.Steps.Select(record => record.OutcomeLabel));
        Assert.Contains("12.2", summary.Steps[0].OutcomeDetail);
        Assert.False(summary.Steps[1].Passed);
        Assert.Contains("Operator declined erase", summary.Steps[1].OutcomeDetail);

        var progress = Assert.Single(frames.Items, frame => frame.Sample?.MetricKey == "12.2");
        var live = JsonSerializer.Deserialize(JsonSerializer.Serialize(progress, WorkerJsonContext.Default.OpenTapProgress),
            WorkerJsonContext.Default.OpenTapProgress)!;
        Assert.Equal("Factory only, withheld", live.Sample!.SkipReason);
        Assert.True(live.Sample.IsSkipped);
        Assert.Contains("12.2", live.KeyValue);
        Assert.Contains("Skipped", live.KeyValue);
        Assert.DoesNotContain("NaN", live.KeyValue);
        Assert.Equal(live.Sample.SkipReason, OpenTapProgressFrameDto.From(live).ToProgress().Sample!.SkipReason);
        var wire = JsonSerializer.Serialize(summary, WorkerJsonContext.Default.OpenTapRunSummary);
        var record = Record(JsonSerializer.Deserialize(wire, WorkerJsonContext.Default.OpenTapRunSummary)!);
        var store = new FileRunStore(temp.RunsDirectory);
        await store.SaveAsync(record);
        var saved = (await store.LoadAsync(record.RunId))!;
        var row = Assert.Single(saved.Samples, sample => sample.MetricKey == "12.2");
        Assert.Equal("Programming", row.MetricDisplayName);
        Assert.Equal("Skipped", row.RowVerdict);
        Assert.Equal("Factory only, withheld", row.SkipReason);
        Assert.Equal(step.Id, row.ProducerStepId);
        Assert.Equal(live.Sample.StepRunId, row.StepRunId);
        Assert.Equal("Acceptance/12 Device", row.StepPath);
        Assert.True(double.IsNaN(row.Value));
        Assert.Null(row.LimitLow);
        Assert.Null(row.LimitHigh);
        Assert.DoesNotContain("NaN", row.ToDisplayLine());
        var triage = RunTriageSummary.FromRecord(saved);
        Assert.Null(triage.FirstFail);
        Assert.Equal(1, triage.PathPassCount);
        Assert.Equal(1, triage.PathSkippedCount);
        Assert.Equal(0, triage.PathFailCount);

        var directory = store.GetRunDirectory(record.RunId);
        var csv = string.Join("\n", Directory.GetFiles(Path.Combine(directory, "opentap-results"), "Evaluated*.csv").Select(File.ReadAllText));
        Assert.Contains($"{row.StepRunId:D},12.2,Programming,Skipped,—,—,—,\"Factory only, withheld\"", csv);
        Assert.Contains("12.4,Skipped,Operator declined erase,—", csv);
        Assert.DoesNotContain("NaN", csv);
        var data = await File.ReadAllBytesAsync(Path.Combine(directory, "run.json"));
        _ = Assert.Throws<SchemaReadOnlyException>(() => DocumentSchemaGate.RequireCurrentHeader(data, SchemaDocumentTypes.TestRunRecord, 8));
        saved.SchemaVersion = 8;
        _ = await Assert.ThrowsAsync<InvalidDataException>(() => store.SaveAsync(saved));
        saved = (await store.LoadAsync(record.RunId))!;

        using var service = new TypstReportService(store, new AppSettings { DataDirectory = temp.Path });
        using var pdf = PdfDocument.Open(await service.CompileReportAsync(saved, ReportKinds.Certification));
        var text = PdfTextExtractor.ExtractText(pdf).Replace("\u200b", "").Replace("\u00ad", "");
        Assert.Contains("1 evaluated rows / 2 steps marked N/A (Skipped)", text);
        Assert.Contains("FULL SUITE PASSED", text);
        Assert.Contains("12.2", text);
        Assert.Contains("12.4", text);
        Assert.Contains("Programming", text);
        Assert.Contains("N/A (Skipped) · Factory only, withheld", text);
        Assert.Contains("N/A (Skipped) · Operator declined erase", text);
        Assert.DoesNotContain("NaN", text);
        Assert.DoesNotContain("7654321", text);
    }

    [Theory]
    [InlineData(Verdict.Pass, RunResult.Skipped, "Skipped")]
    [InlineData(Verdict.NotSet, RunResult.Skipped, "Skipped")]
    [InlineData(Verdict.Fail, RunResult.Failed, "Fail")]
    [InlineData(Verdict.Error, RunResult.Error, "Error")]
    [InlineData(Verdict.Aborted, RunResult.Cancelled, "Cancelled")]
    public async Task Only_skipped_observations_never_override_engine_failures(Verdict engine, RunResult result, string label)
    {
        using var temp = new TempDataDirectory();
        var summary = await Execute(temp, new(), Skip(terminal: engine));
        Assert.Equal(result, summary.Result);
        var step = Assert.Single(summary.Steps);
        Assert.Equal(label, step.OutcomeLabel);
        Assert.False(step.Passed);
        Assert.True(Assert.Single(summary.Samples).IsSkipped);
    }

    [Fact]
    public async Task Group_in_which_nothing_ran_does_not_make_skipped_observations_pass()
    {
        using var temp = new TempDataDirectory();
        var summary = await Execute(temp, new(), new HardwareTest.OpenTap.Plugins.Basic.TestGroupStep { Name = "Left out" }, Skip());
        Assert.Equal(RunResult.Skipped, summary.Result);
        Assert.All(summary.Steps, step => Assert.Equal(("Skipped", false), (step.OutcomeLabel, step.Passed)));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task Replayed_diagnostic_skip_preserves_selection_plot_defaults_and_simulation_in_status_pdf(bool scripted, bool list)
    {
        using var temp = new TempDataDirectory();
        var frames = new Frames();
        var selection = new RunSelectionEvidence("", "", new string('a', 64), list ? "" : "-meter",
            RunExecutionScopes.DiagnosticSelection, null, null, true)
        {
            Roots = list ? new([new("memory", "Acceptance/12.4 Memory"), new("rail", "Acceptance/13 Rail")]) : null,
        };
        var simulation = scripted ? new RunSimulationEvidence("native-gpib", "digest", "training") : null;
        var summary = await Execute(temp, frames, Skip("N/A"));
        OpenTapRunRecordingStore.WriteBeside(temp.Path, "demo", frames.Items.Select(OpenTapProgressFrameDto.From),
            summary with { Selection = selection, Simulation = simulation });
        var replay = OpenTapRunRecordingStore.LoadBeside(temp.Path, "demo").Summary.ToSummary();
        Assert.Equal(simulation, replay.Simulation);
        Assert.Equal(selection, replay.Selection);
        var run = Record(replay);
        run.Selection = replay.Selection;
        run.ExecutionScope = replay.ExecutionScope;
        run.Simulation = replay.Simulation;
        run.InitialPlotPolicy = new(true, 3, true, false);
        var store = new FileRunStore(temp.RunsDirectory, scriptedRuns: scripted);
        await store.SaveAsync(run);
        using var service = new TypstReportService(store, new AppSettings { DataDirectory = temp.Path, ReportTypedPlotCap = 1 });
        var saved = Assert.IsType<TestRunRecord>(await store.LoadAsync(run.RunId));
        Assert.Equal(RunResult.Skipped, saved.Result);
        Assert.Equal(simulation, saved.Simulation);
        Assert.Equal(selection, saved.Selection);
        _ = await Assert.ThrowsAsync<InvalidDataException>(() => service.CompileReportAsync(saved, ReportKinds.Certification));
        var artifact = Assert.Single(await service.GenerateReportsAsync(saved, [ReportKinds.Status]));
        Assert.Equal(run.InitialPlotPolicy, artifact.PlotPolicy);
        using var pdf = PdfDocument.Open(await File.ReadAllBytesAsync(artifact.PdfPath));
        var text = PdfTextExtractor.ExtractText(pdf).Replace("\u200b", "").Replace("\u00ad", "");
        Assert.Contains("0 evaluated rows / 1 steps marked N/A (Skipped)", text);
        Assert.Contains("12.4", text);
        Assert.Contains("Operator declined erase", text);
        Assert.DoesNotContain("NaN", text);

        var reopened = Assert.IsType<TestRunRecord>(await store.LoadAsync(run.RunId));
        Assert.Equal(selection, reopened.Selection);
        Assert.Equal("Operator declined erase", Assert.Single(reopened.Samples).SkipReason);
        Assert.Equal(run.InitialPlotPolicy, Assert.Single(reopened.Reports).PlotPolicy);
        if (!list) return;

        // The owner projection does not read sample bodies. It must retain the
        // exact root list while the full member keeps its observation evidence.
        var suites = new FileSuiteRunStore(store, temp.RunsDirectory);
        await suites.SaveAsync(new SuiteRunRecord { SuiteRunId = "union", PlanRuns = [reopened] });
        var member = Assert.Single((await suites.LoadAsync("union"))!.PlanRuns);
        Assert.Equal(selection, member.Selection);
        Assert.Equal("Operator declined erase", Assert.Single(member.Samples).SkipReason);
        Directory.Delete(store.GetRunDirectory(run.RunId), recursive: true);
        member.Selection = selection with { Roots = new([selection.Roots!.Items[0]]) };
        _ = await Assert.ThrowsAsync<InvalidOperationException>(() => store.SaveAsync(member));
        member.Selection = selection;
        await store.SaveAsync(member);
        var restored = Assert.IsType<TestRunRecord>(await store.LoadAsync(run.RunId));
        Assert.Equal(selection, restored.Selection);
        Assert.Equal(RunResult.Skipped, restored.Result);
        Assert.Equal("Operator declined erase", Assert.Single(restored.Samples).SkipReason);
    }

    [Fact]
    public async Task Container_pass_cannot_qualify_a_skipped_group()
    {
        using var temp = new TempDataDirectory();
        var group = new Container { Name = "12" };
        group.ChildTestSteps.Add(Skip());
        var summary = await Execute(temp, new(), group);
        Assert.Equal(RunResult.Skipped, summary.Result);
        Assert.Equal(2, summary.Steps.Count);
        Assert.All(summary.Steps, step => Assert.Equal("Skipped", step.OutcomeLabel));
        var store = new FileRunStore(temp.RunsDirectory);
        await store.SaveAsync(Record(summary));
        var saved = (await store.LoadAsync(summary.RunId))!;
        Assert.Equal(RunResult.Skipped, saved.Result);
        using var reports = new TypstReportService(store, new AppSettings { DataDirectory = temp.Path });
        using var pdf = PdfDocument.Open(await reports.CompileReportAsync(saved, ReportKinds.Certification));
        var text = PdfTextExtractor.ExtractText(pdf);
        Assert.Contains("0 evaluated rows / 1 steps marked N/A (Skipped)", text);
        Assert.Contains("NOT CERTIFIED", text);
        Assert.DoesNotContain("FULL SUITE PASSED", text);
        saved.Result = RunResult.Passed;
        _ = await Assert.ThrowsAsync<InvalidDataException>(() => store.SaveAsync(saved));
    }

    [Theory]
    [InlineData(false, RunResult.Skipped)]
    [InlineData(true, RunResult.Passed)]
    public async Task A_step_with_child_steps_passes_beside_a_skip_only_by_an_evaluated_table(bool evaluated, RunResult expected)
    {
        using var temp = new TempDataDirectory();
        var group = new Container(results =>
        {
            if (evaluated) results.Publish("Evaluated", ["Name", "Value", "Verdict"], "Level", 1.0, "Pass");
            else results.Publish("Sample", ["Channel", "Value"], "VDC", 1.0);
        })
        { Name = "Group" };
        group.ChildTestSteps.Add(Skip());
        var summary = await Execute(temp, new(), group);
        Assert.Equal(expected, summary.Result);
        // The Run page shows the group by its own result, and the step in it as skipped.
        Assert.Equal([evaluated ? "Pass" : "Skipped", "Skipped"], new[] { "Group", "12.4 Memory" }
            .Select(name => Assert.Single(summary.Steps, step => step.StepPath?.EndsWith(name, StringComparison.Ordinal) == true).Message));
    }

    [Theory]
    [InlineData(false, false, RunResult.Skipped)]
    [InlineData(false, true, RunResult.Skipped)]
    [InlineData(true, false, RunResult.Passed)]
    public async Task Pass_of_an_empty_group_does_not_judge_the_reading_of_its_parent(bool evaluated, bool nested, RunResult expected)
    {
        using var temp = new TempDataDirectory();
        var parent = new Container(results =>
        {
            if (evaluated) results.Publish("Evaluated", ["Name", "Value", "Verdict"], "Level", 1.0, "Pass");
            else results.Publish("Sample", ["Channel", "Value"], "VDC", 1.0);
        }, Verdict.NotSet)
        { Name = "Parent" };
        var group = new TestGroupStep { Name = "Empty" };
        if (nested) group.ChildTestSteps.Add(new TestGroupStep { Name = "Inner" });
        parent.ChildTestSteps.Add(group);
        var summary = await Execute(temp, new(), parent, Skip());
        Assert.Equal(expected, summary.Result);
    }

    [Theory]
    [InlineData(true, Verdict.Pass, "SKIPPED")]
    [InlineData(true, Verdict.Fail, "FAIL")]
    [InlineData(false, Verdict.Pass, "PASS")]
    [InlineData(false, Verdict.Fail, "FAIL")]
    public async Task Full_suite_status_banner_distinguishes_skips_from_pass_and_failure(bool skipped, Verdict engine, string expected)
    {
        using var temp = new TempDataDirectory();
        var step = skipped ? Skip(terminal: engine) : new Publisher(results => results.PublishTable("Evaluated",
            ["Name", "Verdict", "Value"], new[] { "12.5" }, new[] { engine.ToString() }, new[] { 0.0 }), engine);
        var run = Record(await Execute(temp, new(), step));
        var store = new FileRunStore(temp.RunsDirectory);
        await store.SaveAsync(run);
        using var reports = new TypstReportService(store, new AppSettings { DataDirectory = temp.Path });
        using var pdf = PdfDocument.Open(await reports.CompileReportAsync(run, ReportKinds.Status));
        var text = PdfTextExtractor.ExtractText(pdf);
        Assert.Equal(expected, Assert.Single(new[] { "PASS", "FAIL", "SKIPPED" }, label => text.Contains(label, StringComparison.Ordinal)));
    }

    [Theory]
    [InlineData("", 1.0, RunResult.Error)]
    [InlineData("NotSet", 1.0, RunResult.Error)]
    [InlineData("N/A?", 1.0, RunResult.Error)]
    [InlineData("Pass", double.NaN, RunResult.Error)]
    [InlineData("Fail", 1.0, RunResult.Failed)]
    [InlineData("Cancelled", 1.0, RunResult.Cancelled)]
    [InlineData("Error", 1.0, RunResult.Error)]
    public async Task A_skip_does_not_hide_malformed_or_negative_rows(string verdict, double value, RunResult expected)
    {
        using var temp = new TempDataDirectory();
        var summary = await Execute(temp, new(), new Publisher(results => results.PublishTable("Evaluated",
            ["Name", "Value", "Verdict", "SkipReason"], new[] { "1", "2", "3" },
            new[] { 1.0, value, 999.0 }, new[] { "Pass", verdict, "NA" }, new[] { "", "", "Refurbished" })));
        Assert.Equal(expected, summary.Result);
        var skipped = Assert.Single(summary.Samples, row => row.IsSkipped);
        Assert.Equal("3", skipped.MetricKey);
        Assert.True(double.IsNaN(skipped.Value));
        Assert.False(Assert.Single(summary.Steps).Passed);
    }

    /// The reading that was lost stays in the recording, so nothing can judge the others as if they were all.
    [Theory]
    [InlineData("Evaluated", "1 volt", "Pass", "999")]
    [InlineData("Scalar", "1 volt", "Pass", "999")]
    // An unreadable value is an error, not a measured failure.
    [InlineData("Evaluated", "1 volt", "Fail", "999")]
    // Only the placeholder of the skip is unreadable.
    [InlineData("Evaluated", "1", "Pass", "unknown")]
    [InlineData("Scalar", "1", "Pass", "unknown")]
    public async Task A_skip_does_not_hide_an_unreadable_value(string table, string value, string verdict, string placeholder)
    {
        using var temp = new TempDataDirectory();
        var summary = await Execute(temp, new(), new Publisher(results => results.PublishTable(table,
            ["Name", "Value", "Verdict", "SkipReason"], new[] { "1", "2", "3" },
            new[] { "1", value, placeholder }, new[] { "Pass", verdict, "NA" }, new[] { "", "", "Refurbished" })));
        Assert.Equal(RunResult.Error, summary.Result);
        Assert.Equal(["1", "2", "3"], summary.Samples.Select(row => row.MetricKey));
        Assert.Equal([1, value == "1" ? 1 : double.NaN, double.NaN], summary.Samples.Select(row => row.Value));
        Assert.Equal([false, false, true], summary.Samples.Select(row => row.IsSkipped));
    }

    [Theory]
    [InlineData("Pass", RunResult.Passed)]
    [InlineData("Fail", RunResult.Failed)]
    [InlineData("Cancelled", RunResult.Cancelled)]
    [InlineData("Error", RunResult.Error)]
    [InlineData("Pass", RunResult.Passed, "RowVerdict")]
    [InlineData("Fail", RunResult.Failed, "RowVerdict")]
    public async Task Mixed_siblings_include_a_negative_row_even_when_the_engine_says_pass(
        string sibling, RunResult expected, string column = "Verdict")
    {
        using var temp = new TempDataDirectory();
        var group = new Container { Name = "12" };
        group.ChildTestSteps.Add(Skip());
        group.ChildTestSteps.Add(new Publisher(results => results.PublishTable("Evaluated", ["Name", "Value", column],
            new[] { "12.5" }, new[] { 1.0 }, new[] { sibling }))
        { Name = "12.5 Rail" });
        var summary = await Execute(temp, new(), group);
        Assert.Equal(expected, summary.Result);
        Assert.Equal("Skipped", summary.Steps[0].OutcomeLabel);
        Assert.Equal(sibling, Assert.Single(summary.Samples, row => row.MetricKey == "12.5").RowVerdict);
        Assert.Equal(sibling, summary.Steps[1].OutcomeLabel);
        Assert.Equal(sibling, summary.Steps[2].OutcomeLabel);

        var store = new FileRunStore(temp.RunsDirectory);
        await store.SaveAsync(Record(summary));
        var saved = Assert.IsType<TestRunRecord>(await store.LoadAsync(summary.RunId));
        Assert.Equal(expected, saved.Result);
        using var reports = new TypstReportService(store, new AppSettings { DataDirectory = temp.Path });
        using var pdf = PdfDocument.Open(await reports.CompileReportAsync(saved, ReportKinds.Status));
        var text = PdfTextExtractor.ExtractText(pdf).Replace("\u200b", "").Replace("\u00ad", "");
        Assert.Contains("1 evaluated rows / 1 steps marked N/A (Skipped)", text);
        Assert.Contains("N/A (Skipped) · Operator declined erase", text);
        Assert.Contains("12.5", text);
    }

    private static Publisher Control(string name, Verdict terminal) => new(_ => { }, terminal) { Name = name };
    private static Publisher Reading(string table, Verdict terminal)
        => new(results => results.PublishTable(table, ["Name", "Value"], new[] { "12.6" }, new[] { 1.0 }), terminal) { Name = "Reading" };

    [Fact]
    public async Task Passing_prompts_and_cleanup_cannot_qualify_an_all_skipped_run()
    {
        using var temp = new TempDataDirectory();
        var summary = await Execute(temp, new(), Control("Confirm fixture", Verdict.Pass), Skip(), Control("Shutdown", Verdict.Pass));
        Assert.Equal(RunResult.Skipped, summary.Result);
        Assert.Equal(["Pass", "Skipped", "Pass"], summary.Steps.Select(step => step.OutcomeLabel));
        var store = new FileRunStore(temp.RunsDirectory);
        await store.SaveAsync(Record(summary));
        var saved = (await store.LoadAsync(summary.RunId))!;
        using var reports = new TypstReportService(store, new AppSettings { DataDirectory = temp.Path });
        using var pdf = PdfDocument.Open(await reports.CompileReportAsync(saved, ReportKinds.Certification));
        var text = PdfTextExtractor.ExtractText(pdf);
        Assert.Contains("NOT CERTIFIED", text);
        Assert.DoesNotContain("FULL SUITE PASSED", text);
        // A record relabelled as a pass is refused too.
        saved.Result = RunResult.Passed;
        _ = await Assert.ThrowsAsync<InvalidDataException>(() => store.SaveAsync(saved));
    }

    [Theory]
    [InlineData("Pass", RunResult.Passed)]
    [InlineData("Fail", RunResult.Failed)]
    [InlineData(null, RunResult.Passed)]
    public async Task A_group_goes_by_the_row_it_judged_when_the_engine_has_no_verdict_for_it(string? row, RunResult expected)
    {
        using var temp = new TempDataDirectory();
        var group = new Container(results => { if (row is not null) results.Publish("Evaluated", ["Name", "Value", "Verdict"], "Level", 1.0, row); }, Verdict.NotSet) { Name = "Group" };
        group.ChildTestSteps.Add(Skip(terminal: Verdict.NotSet));
        var summary = await Execute(temp, new(), group, Reading("Scalar", Verdict.Pass));
        Assert.Equal(expected, summary.Result);
        Assert.Equal(row ?? "Skipped", Assert.Single(summary.Steps, step => step.StepPath?.EndsWith("Group", StringComparison.Ordinal) == true).Message);
    }

    [Theory]
    [InlineData("Scalar", Verdict.Pass, RunResult.Passed)]
    [InlineData("Scalar", Verdict.NotSet, RunResult.Skipped)]
    [InlineData("Sample", Verdict.Pass, RunResult.Passed)]
    public async Task A_step_that_judged_its_own_reading_still_counts_beside_a_skip(string table, Verdict verdict, RunResult expected)
    {
        using var temp = new TempDataDirectory();
        var summary = await Execute(temp, new(), Skip(), Reading(table, verdict));
        Assert.Equal(expected, summary.Result);
        await new FileRunStore(temp.RunsDirectory).SaveAsync(Record(summary));
    }

    [Theory]
    [InlineData("Pass", "Fail")]
    [InlineData("", "Fail")]
    [InlineData("Fail", "Pass")]
    public async Task Either_verdict_column_of_an_ordinary_table_blocks_a_pass_beside_a_skip(string verdict, string rowVerdict)
    {
        using var temp = new TempDataDirectory();
        var rail = new Publisher(results => results.PublishTable("Scalar", ["Name", "Value", "Verdict", "RowVerdict"],
            new[] { "12.5" }, new[] { 1.0 }, new[] { verdict }, new[] { rowVerdict }))
        { Name = "Rail" };
        Assert.Equal(RunResult.Failed, (await Execute(temp, new(), Skip(), rail)).Result);
        Assert.Equal(RunResult.Passed, (await Execute(temp, new(), rail)).Result);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_calibration_row_cannot_hide_the_other_verdict_beside_a_skip(bool skipFirst)
    {
        using var temp = new TempDataDirectory();
        var offset = new Publisher(results => results.PublishTable("Scalar", ["Name", "Value", "Verdict", "RowVerdict"],
            new[] { "cal.dc.offset" }, new[] { 1.0 }, new[] { "Pass" }, new[] { "Fail" }))
        { Name = "Offset" };
        var summary = await Execute(temp, new(), skipFirst ? [Skip(), offset] : [offset, Skip()]);
        Assert.Equal(RunResult.Failed, summary.Result);
        var store = new FileRunStore(temp.RunsDirectory);
        await store.SaveAsync(Record(summary));
        Assert.Equal("Fail", Assert.Single((await store.LoadAsync(summary.RunId))!.Samples, row => !row.IsSkipped).RowVerdict);
        Assert.Equal(RunResult.Passed, (await Execute(temp, new(), offset)).Result);
    }

    [Theory]
    [InlineData("Scalar", "Name", true)]
    [InlineData("Scalar", "Name", false)]
    [InlineData("Sample", "Channel", true)]
    [InlineData("Capture", "Channel", false)]
    [InlineData("Analyze", "Average", true)]
    public async Task A_table_without_its_result_column_blocks_a_pass_beside_a_skip(string table, string column, bool skipFirst)
    {
        using var temp = new TempDataDirectory();
        var lost = new Publisher(results => results.PublishTable(table, [column, "Volts"], new[] { "12.6" }, new[] { 1.0 })) { Name = "Lost" };
        TestStep[] others = [Skip(), Reading("Sample", Verdict.Pass)];
        var summary = await Execute(temp, new(), skipFirst ? [.. others, lost] : [lost, .. others]);
        Assert.Equal(RunResult.Error, summary.Result);
        var store = new FileRunStore(temp.RunsDirectory);
        await store.SaveAsync(Record(summary));
        Assert.Equal(RunResult.Error, (await store.LoadAsync(summary.RunId))!.Result);
        Assert.Equal(RunResult.Passed, (await Execute(temp, new(), lost, Reading("Sample", Verdict.Pass))).Result);
    }

    [Theory]
    [InlineData("Pass", "Fail", true, RunResult.Error)]
    [InlineData("Pass", "Fail", false, RunResult.Error)]
    [InlineData("Pass", null, true, RunResult.Error)]
    [InlineData("Pass", " pass", true, RunResult.Passed)]
    public async Task An_evaluated_row_with_two_different_verdicts_never_passes_beside_a_skip(string verdict, string? row, bool skipFirst, RunResult expected)
    {
        using var temp = new TempDataDirectory();
        var both = new Publisher(results => results.PublishTable("Evaluated", ["Name", "Value", "Verdict", "RowVerdict"],
            new[] { "12.5" }, new[] { 1.0 }, new[] { verdict }, new[] { row }))
        { Name = "Both" };
        var summary = await Execute(temp, new(), skipFirst ? [Skip(), both] : [both, Skip()]);
        Assert.Equal(expected, summary.Result);
        await new FileRunStore(temp.RunsDirectory).SaveAsync(Record(summary));
        Assert.Equal(RunResult.Passed, (await Execute(temp, new(), both)).Result);
    }

    [Theory]
    [InlineData("1", RunResult.Passed)]
    [InlineData("null", RunResult.Error)]
    [InlineData("DBNull", RunResult.Error)]
    [InlineData("NaN", RunResult.Error)]
    [InlineData("1,Infinity", RunResult.Error)]
    [InlineData("1,bad", RunResult.Error)]
    [InlineData("true", RunResult.Error)]
    [InlineData("false", RunResult.Error)]
    [InlineData("1,true", RunResult.Error)]
    [InlineData("state", RunResult.Error)]
    [InlineData("", RunResult.Skipped)]
    public async Task An_analysis_without_a_finite_mean_never_passes_beside_a_skip(string means, RunResult expected)
    {
        using var temp = new TempDataDirectory();
        object?[] cells = [.. means.Split(',', StringSplitOptions.RemoveEmptyEntries).Select(cell => cell switch
        {
            "null" => (object?)null,
            "DBNull" => DBNull.Value,
            "NaN" => double.NaN,
            "Infinity" => double.PositiveInfinity,
            "true" => true,
            "false" => false,
            "state" => Verdict.Pass,
            _ => cell,
        })];
        var analysis = new Publisher(results => results.PublishTable("Analyze", ["Mean"], cells)) { Name = "Analysis" };
        TestStep[] others = [Skip(), Reading("Sample", Verdict.NotSet)];
        var store = new FileRunStore(temp.RunsDirectory);
        foreach (var skipFirst in new[] { true, false })
        {
            var summary = await Execute(temp, new(), skipFirst ? [.. others, analysis] : [analysis, .. others]);
            Assert.Equal(expected, summary.Result);
            await store.SaveAsync(Record(summary));
            Assert.Equal(expected, (await store.LoadAsync(summary.RunId))!.Result);
        }
        // Without a skip the step's own result decides, as before.
        Assert.Equal(RunResult.Passed, (await Execute(temp, new(), Reading("Sample", Verdict.NotSet), analysis)).Result);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Analysis_steps_refuse_an_empty_reading(bool average)
    {
        using var temp = new TempDataDirectory();
        var source = new Publisher(results => results.PublishTable("Sample", ["Channel", "Value", "ElapsedMs"],
            new[] { "VDC", "VDC" }, new object?[] { 12.0, null }, new[] { 0.0, 5.0 }), Verdict.NotSet)
        { Name = "Source" };
        TestStep check = average
            ? new ChannelAverageStep { InputChannel = "VDC", ProducerStepId = source.Id, Channel = "Mean", Threshold = 0 }
            : new ApplyTransferFunctionStep { InputChannel = "VDC", Channel = "Filtered", Numerator = [1], Denominator = [1], TsSeconds = 0.005 };
        var summary = await Execute(temp, new(), Skip(), source, check);
        Assert.Equal(RunResult.Failed, summary.Result);
        Assert.DoesNotContain(summary.Samples, row => row.MetricKey is "Mean" or "Filtered");
    }

    [Theory]
    [InlineData("Sample", true)]
    [InlineData("Sample", false)]
    [InlineData("Scalar", true)]
    [InlineData("Scalar", false)]
    [InlineData("Evaluated", true)]
    [InlineData("Evaluated", false)]
    [InlineData("mixed", true)]
    [InlineData("mixed", false)]
    public async Task A_boolean_or_a_named_state_is_not_a_reading_beside_a_skip(string table, bool state)
    {
        using var temp = new TempDataDirectory();
        var store = new FileRunStore(temp.RunsDirectory);
        object value = state ? Verdict.Pass : true;
        foreach (var valueFirst in new[] { true, false })
        {
            object[] beside = valueFirst ? [value, null!] : [value, true];
            var reading = new Publisher(results =>
            {
                switch (table)
                {
                    case "Sample":
                        results.PublishTable(table, ["Channel", "Value"], new[] { "VDC" }, new[] { value });
                        break;
                    case "Scalar":
                        results.PublishTable(table, ["Name", "Value"], new[] { "Level" }, new[] { value });
                        break;
                    case "Evaluated":
                        results.PublishTable(table, ["Name", "Value", "Verdict"], new[] { "Level" }, new[] { value }, new[] { "Pass" });
                        break;
                    default:
                        results.PublishTable("Evaluated", ["Name", "Value", "Verdict", "SkipReason"], new[] { "Level", "Erase" },
                            beside, new[] { "Pass", "Skipped" }, new[] { "", "Not fitted" });
                        break;
                }
            })
            { Name = "Reading" };
            var summary = await Execute(temp, new(), valueFirst ? [reading, Skip()] : [Skip(), reading]);
            Assert.Equal(RunResult.Error, summary.Result);
            await store.SaveAsync(Record(summary));
            var saved = (await store.LoadAsync(summary.RunId))!;
            Assert.Equal(RunResult.Error, saved.Result);
            Assert.Equal(Convert.ToDouble(value), Assert.Single(saved.Samples, sample => !sample.IsSkipped).Value);
        }
    }

    [Theory]
    [InlineData("null", RunResult.Skipped)]
    [InlineData("DBNull", RunResult.Skipped)]
    [InlineData("zero", RunResult.Passed)]
    public async Task An_empty_reading_is_not_a_zero_beside_a_skip(string cell, RunResult expected)
    {
        using var temp = new TempDataDirectory();
        var reading = new Publisher(results => results.PublishTable("Sample", ["Channel", "Value"], new[] { "VDC" },
            new object?[] { cell switch { "null" => null, "DBNull" => DBNull.Value, _ => 0.0 } }))
        { Name = "Reading" };
        var summary = await Execute(temp, new(), Skip(), reading);
        Assert.Equal(expected, summary.Result);
        var store = new FileRunStore(temp.RunsDirectory);
        await store.SaveAsync(Record(summary));
        var row = Assert.Single((await store.LoadAsync(summary.RunId))!.Samples, sample => !sample.IsSkipped);
        Assert.Equal(cell == "zero" ? 0 : double.NaN, row.Value);
    }

    [Fact]
    public async Task The_step_decides_whether_a_reading_may_be_missing_beside_a_skip()
    {
        using var temp = new TempDataDirectory();
        foreach (var verdict in new[] { Verdict.Pass, Verdict.Fail })
        {
            var reading = new Publisher(results => results.PublishTable("Sample", ["Channel", "Value"],
                new[] { "VDC", "VDC" }, new object?[] { 1.0, null }), verdict)
            { Name = "Reading" };
            Assert.Equal(verdict == Verdict.Pass ? RunResult.Passed : RunResult.Failed, (await Execute(temp, new(), Skip(), reading)).Result);
        }
    }

    [Fact]
    public async Task An_unreadable_reading_blocks_a_pass_beside_a_skip()
    {
        using var temp = new TempDataDirectory();
        var reading = new Publisher(results => results.PublishTable("Sample", ["Channel", "Value"],
            new[] { "VDC", "VDC" }, new[] { "1", "bad" }))
        { Name = "Reading" };
        var summary = await Execute(temp, new(), Skip(), reading);
        Assert.Equal(RunResult.Error, summary.Result);
        Assert.Equal([1.0, double.NaN], summary.Samples.Where(row => !row.IsSkipped).Select(row => row.Value));
        Assert.Equal(RunResult.Passed, (await Execute(temp, new(), reading)).Result);
    }

    [Fact]
    public async Task An_analysis_of_another_steps_readings_counts_beside_a_skip()
    {
        using var temp = new TempDataDirectory();
        var analysis = new Publisher(results => results.Publish("Analyze", ["Mean", "Threshold"], 1.0, 0.5)) { Name = "Analyze" };
        var summary = await Execute(temp, new(), Skip(), Reading("Sample", Verdict.NotSet), analysis);
        Assert.Equal(RunResult.Passed, summary.Result);
        await new FileRunStore(temp.RunsDirectory).SaveAsync(Record(summary));
    }

    [Fact]
    public async Task A_mean_that_cannot_be_read_replaces_the_mean_of_the_previous_repeat()
    {
        using var temp = new TempDataDirectory();
        var frames = new Frames();
        var step = new Publisher(results =>
        {
            foreach (var means in new object?[][] { [1.0], [double.NaN], [2.0], [], ["bad"] })
                results.PublishTable("Analyze", ["Mean"], means);
            results.Publish("Analyze", ["Peak"], 3.0);
        })
        { Name = "Analysis" };
        _ = await Execute(temp, frames, step);
        // The step and its row keep their text when a frame has none.
        Assert.Equal(["mean=1.0000", "mean=unavailable", "mean=2.0000", "mean=unavailable", "mean=unavailable", null],
            frames.Items.Where(frame => frame.StatusText == "Analyze").Select(frame => frame.KeyValue));
    }

    [Fact]
    public async Task An_analysis_without_any_reading_cannot_qualify_a_skip()
    {
        using var temp = new TempDataDirectory();
        var analysis = new Publisher(results => results.Publish("Analyze", ["Mean", "Threshold"], 1.0, 0.5)) { Name = "Analyze" };
        var summary = await Execute(temp, new(), Skip(), analysis);
        Assert.Equal(RunResult.Skipped, summary.Result);
        await new FileRunStore(temp.RunsDirectory).SaveAsync(Record(summary));
    }

    [Theory]
    [InlineData("Fail", "Verdict", true, RunResult.Failed)]
    [InlineData("Fail", "Verdict", false, RunResult.Failed)]
    [InlineData("Fail", "RowVerdict", true, RunResult.Failed)]
    [InlineData("Fail", "RowVerdict", false, RunResult.Failed)]
    [InlineData("Error", "Verdict", true, RunResult.Error)]
    [InlineData("Cancelled", "Verdict", false, RunResult.Cancelled)]
    [InlineData("FAIL", "Verdict", true, RunResult.Failed)]
    [InlineData(" fail ", "RowVerdict", false, RunResult.Failed)]
    [InlineData("Pass", "Verdict", true, RunResult.Passed)]
    public async Task An_ordinary_table_with_a_negative_row_blocks_a_passing_step_beside_a_skip(
        string verdict, string column, bool skipFirst, RunResult expected)
    {
        using var temp = new TempDataDirectory();
        var rail = new Publisher(results => results.PublishTable("Scalar", ["Name", "Value", column],
            new[] { "12.5", "12.6" }, new[] { 1.0, 2.0 }, new[] { verdict, "Pass" }))
        { Name = "Rail" };
        var summary = await Execute(temp, new(), skipFirst ? [Skip(), rail] : [rail, Skip()]);
        Assert.Equal(expected, summary.Result);
        var label = verdict.Trim().Equals("Fail", StringComparison.OrdinalIgnoreCase) ? "Fail" : verdict;
        Assert.Equal(label, summary.Steps[skipFirst ? 1 : 0].OutcomeLabel);
        Assert.Equal("Skipped", summary.Steps[skipFirst ? 0 : 1].OutcomeLabel);
        var store = new FileRunStore(temp.RunsDirectory);
        await store.SaveAsync(Record(summary));
        var saved = (await store.LoadAsync(summary.RunId))!;
        Assert.Equal(expected, saved.Result);
        Assert.Equal(verdict == "Pass" ? null : label, Assert.Single(saved.Samples, row => row.MetricKey == "12.5").RowVerdict);
        // Without a skip, the step's own result still decides.
        rail = new Publisher(results => results.PublishTable("Scalar", ["Name", "Value", column],
            new[] { "12.5" }, new[] { 1.0 }, new[] { verdict }))
        { Name = "Rail" };
        summary = await Execute(temp, new(), rail);
        Assert.Equal(RunResult.Passed, summary.Result);
        Assert.Null(Assert.Single(summary.Samples).RowVerdict);
    }

    [Theory]
    [InlineData("bad", "Verdict", true)]
    [InlineData("bad", "Verdict", false)]
    [InlineData("bad", "RowVerdict", true)]
    [InlineData("bad", "RowVerdict", false)]
    [InlineData(null, "Verdict", true)]
    [InlineData(null, "Verdict", false)]
    [InlineData(null, "RowVerdict", true)]
    [InlineData(null, "RowVerdict", false)]
    public async Task Rows_lost_from_an_ordinary_table_block_a_pass_beside_a_skip(string? unreadable, string column, bool skipFirst)
    {
        using var temp = new TempDataDirectory();
        // The failed row either cannot be converted or comes in a table without values.
        var rail = new Publisher(results =>
        {
            if (unreadable is not null)
            {
                results.PublishTable("Scalar", ["Name", "Value", column],
                    new[] { "12.5", "12.6" }, new[] { "1", unreadable }, new[] { "Pass", "Fail" });
                return;
            }
            results.PublishTable("Scalar", ["Name", "Value"], new[] { "12.5" }, new[] { 1.0 });
            results.PublishTable("Scalar", ["Name", column], new[] { "12.6" }, new[] { "Fail" });
        })
        { Name = "Rail" };
        var summary = await Execute(temp, new(), skipFirst ? [Skip(), rail] : [rail, Skip()]);
        Assert.Equal(RunResult.Error, summary.Result);
        Assert.Equal("Error", summary.Steps[skipFirst ? 1 : 0].OutcomeLabel);
        Assert.Contains("incomplete observation evidence", summary.ErrorMessage, StringComparison.Ordinal);
        var store = new FileRunStore(temp.RunsDirectory);
        await store.SaveAsync(Record(summary));
        var saved = (await store.LoadAsync(summary.RunId))!;
        Assert.Equal(RunResult.Error, saved.Result);
        Assert.Contains(saved.Samples, row => row.MetricKey == "12.5");
        if (unreadable is not null)
            Assert.True(double.IsNaN(Assert.Single(saved.Samples, row => row.MetricKey == "12.6").Value));
        // Without a skip, the step's own result still decides.
        Assert.Equal(RunResult.Passed, (await Execute(temp, new(), new Publisher(results => results.PublishTable("Scalar",
            ["Name", "Value", column], new[] { "12.5" }, new[] { "bad" }, new[] { "Fail" })))).Result);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task One_step_can_take_a_reading_and_explain_a_skip_in_separate_tables(bool skipFirst)
    {
        using var temp = new TempDataDirectory();
        static void Explain(ResultSource results)
        {
            results.PublishTable("Evaluated", ["Name", "Verdict", "SkipReason"], new[] { "12.4" }, new[] { "NA" }, new[] { "No fixture" });
        }
        var summary = await Execute(temp, new(), new Publisher(results =>
        {
            if (skipFirst) Explain(results);
            results.PublishTable("Scalar", ["Name", "Value"], new[] { "12.6" }, new[] { 1.0 });
            if (!skipFirst) Explain(results);
        }));
        Assert.Equal(RunResult.Passed, summary.Result);
        var step = Assert.Single(summary.Steps);
        Assert.Equal("Pass", step.OutcomeLabel);
        Assert.Contains("No fixture", step.OutcomeDetail);
        var store = new FileRunStore(temp.RunsDirectory);
        await store.SaveAsync(Record(summary));
        var saved = (await store.LoadAsync(summary.RunId))!;
        Assert.Equal(RunResult.Passed, saved.Result);
        Assert.Equal(1, saved.Samples.Count(row => row.IsSkipped));
    }

    [Theory]
    [InlineData(true, RunResult.Passed)]
    [InlineData(false, RunResult.Skipped)]
    public async Task A_completed_step_without_a_verdict_does_not_hold_the_run_open(bool measured, RunResult expected)
    {
        using var temp = new TempDataDirectory();
        var steps = new List<TestStep> { Control("Settle", Verdict.NotSet), Skip() };
        if (measured) steps.Add(Reading("Scalar", Verdict.Pass));
        var summary = await Execute(temp, new(), [.. steps]);
        Assert.Equal(expected, summary.Result);
        Assert.Equal("Pass", summary.Steps[0].OutcomeLabel);
        var store = new FileRunStore(temp.RunsDirectory);
        var run = Record(summary);
        await store.SaveAsync(run);
        using var reports = new TypstReportService(store, new AppSettings { DataDirectory = temp.Path });
        _ = Assert.Single(await reports.GenerateReportsAsync(run, [ReportKinds.Status]));
    }

    [Theory]
    [InlineData("bad", "Fail", RunResult.Error)]
    [InlineData("bad", "Pass", RunResult.Error)]
    [InlineData(null, "Pass", RunResult.Error)]
    [InlineData(null, "Fail", RunResult.Failed)]
    public async Task A_legacy_table_with_a_skip_keeps_and_reports_an_unreadable_row(string? reading, string verdict, RunResult expected)
    {
        using var temp = new TempDataDirectory();
        var summary = await Execute(temp, new(), new Publisher(results => results.PublishTable("Scalar",
            ["Name", "Value", "Verdict", "SkipReason"], new[] { "1", "2", "3" }, new[] { "1", reading, "0" },
            new[] { "Pass", verdict, "NA" }, new[] { "", "", "Refurbished" })));
        Assert.Equal(expected, summary.Result);
        Assert.Equal(["1", "2", "3"], summary.Samples.Select(row => row.MetricKey));
        Assert.True(double.IsNaN(summary.Samples[1].Value));
        Assert.Equal(verdict, summary.Samples[1].RowVerdict);
    }

    [Theory]
    [InlineData(5)]
    [InlineData(8)]
    public async Task A_suite_report_accepts_an_older_member_with_an_unexplained_NA(int schema)
    {
        using var temp = new TempDataDirectory();
        var store = new FileRunStore(temp.RunsDirectory);
        var member = new TestRunRecord
        {
            SchemaVersion = schema,
            RunId = "older",
            PlanName = "Older",
            Result = RunResult.Passed,
            Samples = [new() { MetricKey = "12.4", Value = 0, RowVerdict = "NA" }],
        };
        await store.SaveAsync(member);
        using var reports = new TypstReportService(store, new AppSettings { DataDirectory = temp.Path });
        var path = await reports.GenerateSuitePdfAsync(new SuiteRunRecord
        { SuiteRunId = "suite", SuiteName = "Suite", Result = RunResult.Passed, PlanRuns = [member] });
        using var pdf = PdfDocument.Open(await File.ReadAllBytesAsync(path));
        Assert.Contains("12.4", PdfTextExtractor.ExtractText(pdf).Replace("\u200b", ""));
    }

    [Fact]
    public async Task Legacy_not_set_and_invalid_data_without_a_skip_keep_engine_semantics()
    {
        using var temp = new TempDataDirectory();
        var summary = await Execute(temp, new(), new Publisher(results => results.PublishTable("Evaluated",
            ["Name", "Value", "Verdict"], new[] { "12.3" }, new[] { double.NaN }, new[] { "NotSet" }), Verdict.NotSet));
        Assert.Equal(RunResult.Unknown, summary.Result);
        Assert.True(Assert.Single(summary.Steps).Passed);
        Assert.False(Assert.Single(summary.Samples).IsSkipped);
    }

    [Theory]
    [InlineData("Pass")]
    [InlineData("Skipped")]
    public async Task Two_verdict_columns_beside_a_skip_never_pass(string verdict)
    {
        using var temp = new TempDataDirectory();
        var summary = await Execute(temp, new(), new Publisher(results => results.PublishTable("Evaluated",
            ["Name", "Value", "Verdict", "RowVerdict", "SkipReason"], new[] { "12.4" }, new[] { 1.0 },
            new[] { verdict }, new[] { "Skipped" }, new[] { "No fixture" })));
        Assert.Equal(RunResult.Error, summary.Result);
        Assert.True(Assert.Single(summary.Samples).IsSkipped);
    }

    [Fact]
    public async Task Blank_skip_reason_is_visible_but_cannot_be_accepted()
    {
        using var temp = new TempDataDirectory();
        var summary = await Execute(temp, new(), Skip(reason: " "));
        Assert.Equal(RunResult.Error, summary.Result);
        Assert.True(Assert.Single(summary.Samples).IsSkipped);
    }

    [Fact]
    public void A_late_skip_is_bound_to_the_original_execution_during_a_repeat()
    {
        var samples = new List<StoredSample>();
        var steps = new List<StepResultRecord>();
        var plan = new TestPlan();
        var publisher = Skip();
        plan.ChildTestSteps.Add(publisher);
        var listener = new ProgressResultListener(null, samples, [], steps, [], (_, _, _, _, _) => { },
            (_, _) => "12.4", plan, new FakeClock(DateTimeOffset.UtcNow));
        var parent = Guid.NewGuid();
        var first = new TestStepRun(publisher, parent, []);
        listener.OnTestStepRunStart(first);
        first.UpgradeVerdict(Verdict.Pass);
        listener.OnTestStepRunCompleted(first);
        var second = new TestStepRun(publisher, parent, []);
        listener.OnTestStepRunStart(second);
        listener.OnResultPublished(first.Id, new ResultTable("Evaluated",
            [new("Name", new[] { "12.4" }), new("Verdict", new[] { "N/A" }), new("Reason", new[] { "No fixture" })]));
        listener.OnResultPublished(second.Id, new ResultTable("Evaluated",
            [new("Name", new[] { "12.4" }), new("Verdict", new[] { "Pass" }), new("Value", new[] { 1.0 })]));
        second.UpgradeVerdict(Verdict.Pass);
        listener.OnTestStepRunCompleted(second);
        Assert.Equal(first.Id, samples[0].StepRunId);
        Assert.Equal(second.Id, samples[1].StepRunId);
        Assert.Equal("Skipped", steps[0].OutcomeLabel);
        Assert.Contains("No fixture", steps[0].OutcomeDetail);
        Assert.Equal("Pass", steps[1].OutcomeLabel);
        Assert.Null(steps[1].OutcomeDetail);
    }

    [Fact]
    public void Null_or_missing_cells_do_not_infer_a_skip()
    {
        var samples = new List<StoredSample>();
        var listener = new ProgressResultListener(null, samples, [], [], [], (_, _, _, _, _) => { }, (_, _) => null,
            new TestPlan(), new FakeClock(DateTimeOffset.UtcNow));
        listener.OnResultPublished(Guid.NewGuid(), new ResultTable("Evaluated",
            [new("Name", new[] { "A", "B", "C" }), new("Value", new object?[] { null, DBNull.Value, double.NaN }),
                new("RowVerdict", new[] { "NA", "Pass", "" }), new("Reason", new[] { "Omitted", "", "" })]));
        Assert.Equal([true, false, false], samples.Select(row => row.IsSkipped));
        Assert.All(samples, row => Assert.True(double.IsNaN(row.Value)));
        listener.OnResultPublished(Guid.NewGuid(), new ResultTable("Evaluated",
            [new("Name", new[] { "D" }), new("Verdict", new[] { "Pass" })]));
        Assert.Equal(3, samples.Count);
    }
}
