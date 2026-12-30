using System.Globalization;
using HardwareTest.Core.Runs;
using HardwareTest.OpenTap.Host;
using HardwareTest.OpenTap.Plugins.Basic;
using OpenTap;
using Xunit;

namespace HardwareTest.Authoring.Tests;

[Collection("AuthoringOpenTap")]
public sealed class FormulaCheckStepTests
{
    [Theory]
    [InlineData("max(VDC) - min(VDC)", null, 3d, Verdict.Pass, 3)]
    [InlineData("max(VDC) - min(VDC)", null, 2.9, Verdict.Fail, 3)]
    [InlineData("max(VDC)", 4d, null, Verdict.Pass, 4)]
    [InlineData("max(VDC)", 4.1, null, Verdict.Fail, 4)]
    [InlineData("max(VDC) < 5 && min(VDC) > 0", null, null, Verdict.Pass, 1)]
    [InlineData("max(VDC) < 5 && min(VDC) > 1", null, null, Verdict.Fail, 0)]
    [InlineData("rise_time(VDC, 1.5, 3)", 5d, 5d, Verdict.Pass, 5)]
    public void Verdict_follows_the_formula(string formula, double? low, double? high, Verdict verdict, double value)
    {
        var results = new ScalarListener();
        var run = Plan(new Producer { Values = [1, 2, 4] }, Check(formula, low, high)).Execute([results], []);
        Assert.Equal(verdict, run.Verdict);
        var row = Assert.Single(results.Rows);
        Assert.Equal(value, row.Value, 9);
        // Reports re-derive pass or fail from the published row, so it must carry the same decision.
        var reported = !(row.Value < row.Low) && !(row.Value > row.High);
        Assert.Equal(verdict == Verdict.Pass, reported);
        Assert.Equal(low is null && high is null ? "" : "V", row.Unit);
    }

    [Theory]
    [InlineData("VDC", 0d, null, "one value, not a whole series")]
    [InlineData("VDC < 5", null, null, "one value, not a whole series")]
    [InlineData("max(Other)", 0d, null, "missing series 'Other'")]
    [InlineData("max(VDC)", null, null, "needs a lower or upper limit")]
    [InlineData("max(VDC) < 5", 0d, null, "takes no limits")]
    [InlineData("1 < 2", null, null, "at least one channel")]
    [InlineData("max(VDC", 0d, null, "is not closed")]
    [InlineData("", 0d, null, "formula is empty")]
    [InlineData("1 / (min(VDC) - 1)", -1e9, 1e9, "finite number")]
    [InlineData("filter([1],[1],VDC)", 0d, null, "run as their own step")]
    public void A_check_that_cannot_decide_fails_and_publishes_nothing(string formula, double? low, double? high, string reason)
    {
        var results = new ScalarListener();
        var check = Check(formula, low, high);
        Assert.Equal(Verdict.Fail, Plan(new Producer { Values = [1, 2, 4] }, check).Execute([results], []).Verdict);
        Assert.Equal(Verdict.Fail, check.Verdict);
        Assert.Empty(results.Rows);
        Assert.Contains(reason, Reason(formula, low, high), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(double.NaN)]
    [InlineData(double.PositiveInfinity)]
    public void Invalid_samples_fail(double invalid)
        => Assert.Equal(Verdict.Fail, Plan(new Producer { Values = [1, invalid] }, Check("min(VDC) != 5")).Execute().Verdict);

    /// The good sample alone, or a zero in place of the bad one, would pass both checks.
    [Theory]
    [InlineData(null)]
    [InlineData("n/a")]
    public void A_blank_or_text_sample_is_not_a_measured_zero(string? cell)
    {
        Assert.Equal(Verdict.Pass, Plan(new CellProducer(0d), Check("max(VDC)", 0, 5)).Execute().Verdict);
        Assert.Equal(Verdict.Fail, Plan(new CellProducer(cell), Check("max(VDC)", 0, 5)).Execute().Verdict);
        var producer = new CellProducer(cell);
        var average = new ChannelAverageStep { InputChannel = "VDC", ProducerStepId = producer.Id, Channel = "average", Threshold = -1 };
        Assert.Equal(Verdict.Fail, Plan(producer, average).Execute().Verdict);
    }

    /// Text is read in the language of the station, as before. Another reading of the same text could turn a failed plan into a pass.
    [Theory]
    [InlineData("en-US", "-1.500", -1.5)]
    [InlineData("de-DE", "-1.500", -1500d)]
    [InlineData("de-DE", "1,5", 1.5)]
    [InlineData("en-US", "-2e-3", -0.002)]
    [InlineData("en-US", "high", double.NaN)]
    [InlineData("de-DE", "", double.NaN)]
    [InlineData("de-DE", null, double.NaN)]
    [InlineData("de-DE", 3, 3d)]
    public void A_result_cell_is_read_in_the_language_of_the_station(string language, object? cell, double expected)
    {
        var culture = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = new CultureInfo(language);
            Assert.Equal(expected, ResultCell.Number(cell));
        }
        finally { CultureInfo.CurrentCulture = culture; }
    }

    /// The second table says that a sample was taken but not what it was.
    [Theory]
    [InlineData(true, Verdict.Pass)]
    [InlineData(false, Verdict.Fail)]
    public void A_sample_table_without_a_value_column_is_a_missing_sample(bool withValue, Verdict expected)
        => Assert.Equal(expected, Plan(new TableProducer(withValue), Check("max(VDC)", 0, 5)).Execute().Verdict);

    [Fact]
    public void A_whole_series_is_refused_even_when_it_has_one_sample()
    {
        var results = new ScalarListener();
        Assert.Equal(Verdict.Fail, Plan(new Producer { Values = [2] }, Check("VDC", 0)).Execute([results], []).Verdict);
        Assert.Equal(Verdict.Pass, Plan(new Producer { Values = [2] }, Check("mean(VDC)", 0)).Execute([results], []).Verdict);
        Assert.Equal(2, Assert.Single(results.Rows).Value);
    }

    [Fact]
    public void One_channel_from_two_steps_is_refused()
    {
        var results = new ScalarListener();
        Assert.Equal(Verdict.Fail, Plan(new Producer { Values = [1] }, new Producer { Values = [2] }, Check("max(VDC)", 0)).Execute([results], []).Verdict);
        Assert.Empty(results.Rows);
    }

    /// A plan that was not made in the editor gets the same refusal: 'VDC < 5' would judge the current and hide the voltage of 9.
    [Theory]
    [InlineData("vdc = max(I)\nvdc < 5", false, Verdict.Fail)]
    [InlineData("peak = max(I)\npeak < 5", false, Verdict.Pass)]
    // The voltage belongs to another group, so this formula cannot read it and the name is free.
    [InlineData("vdc = max(I)\nvdc < 5", true, Verdict.Pass)]
    public void A_name_that_hides_a_measured_channel_is_refused(string formula, bool otherGroup, Verdict expected)
    {
        ITestStep volts = new Producer { Values = [9] };
        if (otherGroup)
        {
            var group = new TestGroupStep();
            group.ChildTestSteps.Add(volts);
            volts = group;
        }

        var results = new ScalarListener();
        var plan = Plan(volts, new Producer { Channel = "I", Values = [4] }, Check(formula));
        Assert.Equal(expected, plan.Execute([results], []).Verdict);
        Assert.Equal(expected == Verdict.Pass ? 1 : 0, results.Rows.Count);
    }

    [Fact]
    public void Channels_from_different_steps_combine()
    {
        var results = new ScalarListener();
        var plan = Plan(new Producer { Values = [5, 5] }, new Producer { Channel = "I", Values = [2, 4] }, Check("mean(VDC .* I)", 15, 15));
        Assert.Equal(Verdict.Pass, plan.Execute([results], []).Verdict);
        Assert.Equal(15, Assert.Single(results.Rows).Value);
    }

    [Fact]
    public void Each_repeat_uses_its_own_samples()
    {
        var loop = new RepeatLoopStep { Count = 2 };
        loop.ChildTestSteps.Add(new Producer { Values = [2], LaterValues = [4] });
        loop.ChildTestSteps.Add(Check("sum(VDC)", 0));
        var results = new ScalarListener();
        Assert.Equal(Verdict.Pass, Plan(loop).Execute([results], []).Verdict);
        Assert.Equal([2d, 4d], results.Rows.Select(row => row.Value));
    }

    [Fact]
    public void A_skipped_producer_never_leaves_old_samples_behind()
    {
        var loop = new RepeatLoopStep { Count = 2 };
        loop.ChildTestSteps.Add(new Producer { Values = [2], DisableAfterRun = true });
        loop.ChildTestSteps.Add(Check("sum(VDC)", 0));
        var results = new ScalarListener();
        Assert.Equal(Verdict.Fail, Plan(loop).Execute([results], []).Verdict);
        Assert.Equal(2, Assert.Single(results.Rows).Value);

        var producer = new Producer { Values = [2] };
        var plan = Plan(producer, Check("sum(VDC)", 0));
        Assert.Equal(Verdict.Pass, plan.Execute().Verdict);
        producer.Enabled = false;
        Assert.Equal(Verdict.Fail, plan.Execute().Verdict);
    }

    /// Each repeat forgets what its own steps published, on every channel, and nothing else.
    [Fact]
    public void A_new_repeat_forgets_all_of_its_own_samples_and_no_others()
    {
        var loop = new RepeatLoopStep { Count = 2 };
        loop.ChildTestSteps.Add(new Producer { Values = [2], DisableAfterRun = true });
        loop.ChildTestSteps.Add(new Producer { Channel = "IDC", Values = [3], DisableAfterRun = true });
        loop.ChildTestSteps.Add(Check("sum(VDC)", 0));
        loop.ChildTestSteps.Add(Check("sum(IDC)", 0));
        var results = new ScalarListener();
        Assert.Equal(Verdict.Fail, Plan(new Producer { Values = [5] }, loop, Check("sum(VDC)", 0)).Execute([results], []).Verdict);
        Assert.Equal([2, 3, 5], results.Rows.Select(row => row.Value));
    }

    [Fact]
    public void Settings_report_a_problem_before_the_run()
    {
        Assert.Null(Check("max(VDC)", 0).Error is { Length: > 0 } unexpected ? unexpected : null);
        Assert.Contains("needs a lower or upper limit", Check("max(VDC)").Error, StringComparison.Ordinal);
        Assert.Contains("is not closed", Check("max(VDC", 0).Error, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("max(vdc) - min(vdc)", null, 1d)]
    [InlineData("max(vdc)", 1d, 2d)]
    [InlineData("mean(vdc)", 1d, 2d)]
    [InlineData("peak = max(vdc)\nlow = min(vdc)\n\nif(peak - low < 1,\n   peak < 2,\n   low > 1)", null, null)]
    public void A_saved_formula_reopens_unchanged_and_runs_like_its_preview(string formula, double? low, double? high)
    {
        var root = AuthoringBuildSnapshotTests.Temp();
        var path = Path.Combine(root, "check.TapPlan");
        try
        {
            var limits = low is null && high is null ? null : new LimitSpec(low, high, null);
            var acquire = new MetricDraft("Read", "vdc", "timeseries", "V", null, null,
                new MeasureSource("DMM", AuthoringFunctionIds.BasicAcquireVoltage,
                    new Dictionary<string, string> { ["SampleCount"] = "3", ["IntervalMs"] = "0" }));
            var check = new MetricDraft("Check", "check", "scalar", "V", limits, null, new ExpressionAlgorithm(["vdc"], formula));
            var draft = MockDmmDraftFixture.Create("check") with { Measure = [new MetricNode(acquire), new MetricNode(check)] };
            new PlanCompiler().Save(draft, path);

            var reopened = new PlanCompiler().Load(path).Measure.OfType<MetricNode>().Select(node => node.Metric).Single(metric => metric.ChannelKey == "check");
            Assert.Equal(formula, Assert.IsType<ExpressionAlgorithm>(reopened.Source).Source);
            Assert.Equal(limits, reopened.Limits);

            var results = new ScalarListener();
            var bench = TestPlan.Load(path).Execute([results], []);
            Assert.Equal(Verdict.Pass, bench.Verdict);
            var recorded = new Dictionary<string, IReadOnlyList<StoredSample>>
            {
                ["vdc"] = [.. results.Samples.Select((value, index) => new StoredSample { Channel = "vdc", MetricKey = "vdc", Value = value, ElapsedMs = index })],
            };
            var preview = MetricPreviewBuilder.From(check, recorded: recorded);
            Assert.True(preview.Passed);
            Assert.Equal(results.Rows.Single(row => row.Name == "check").Value, preview.CannedValue);
        }
        finally { Directory.Delete(root, true); }
    }

    [Theory]
    [InlineData("vdc", 0d, null)]
    [InlineData("vdc * 2", 0d, null)]
    [InlineData("max(vdc)", null, null)]
    [InlineData("max(vdc) < 5", 1d, null)]
    [InlineData("1 < 2", null, null)]
    [InlineData("max(filter([1],[1],vdc))", 0d, null)]
    public void A_formula_without_one_checkable_answer_cannot_be_saved(string formula, double? low, double? high)
    {
        var limits = low is null && high is null ? null : new LimitSpec(low, high, null);
        _ = Assert.Throws<AuthoringWorkspaceException>(() => FormulaLowerer.Lower(new ExpressionAlgorithm(["vdc"], formula), limits));
        Assert.NotEqual(FormulaSaveOutcomeKind.PacksFormulaCheck, FormulaLowerer.DescribeSaveOutcome(formula, limits).Kind);
    }

    [Fact]
    public void Duplicating_a_loop_renames_channels_but_not_values_defined_in_the_formula()
    {
        MetricNode Node(string key, MetricSource source) => new(new MetricDraft(key, key, "scalar", "V", new(0, null, null), null, source));
        ProgramDraft Draft(string formula)
        {
            var read = Node("vdc", new MeasureSource("DMM", AuthoringFunctionIds.BasicAcquireVoltage, new Dictionary<string, string>()));
            read = read with { Metric = read.Metric with { DisplayRole = "timeseries", Limits = null } };
            return MockDmmDraftFixture.Create("copy") with
            {
                Measure = [new RepeatNode(2, [read, Node("check", new ExpressionAlgorithm(["vdc"], formula))])],
            };
        }

        static string Copy(ProgramDraft draft)
        {
            var row = AuthoringSequence.Flatten(draft).Single(item => item.NodeId == draft.Measure[0].NodeId);
            var copy = Assert.IsType<RepeatNode>(AuthoringSequenceOperations.Duplicate(draft, row).Measure[1]);
            return Assert.IsType<ExpressionAlgorithm>(copy.Children.OfType<MetricNode>().Single(node => node.Metric.Source is ExpressionAlgorithm).Metric.Source).Source;
        }

        var copied = Copy(Draft("peak = max(vdc)\npeak - min(vdc)"));
        var channel = Assert.Single(FormulaParser.Parse(copied).Channels);
        Assert.NotEqual("vdc", channel);
        Assert.Equal($"peak = max({channel})\npeak - min({channel})", copied);
        // A named value that matches the new channel name would silently replace the channel.
        _ = Assert.Throws<AuthoringWorkspaceException>(() => Copy(Draft($"{channel} = 1\nmax(vdc) + {channel}")));
    }

    [Theory]
    [InlineData("max(vdc) < 5", null, null, null)]
    [InlineData("filter([1], [1], vdc)", null, null, null)]
    [InlineData("max(vdc)", 2d, null, null)]
    [InlineData("mean(vdc)", null, null, 2d)]
    public void Editing_a_formula_leaves_no_hidden_limit(string formula, double? low, double? high, double? threshold)
        => Assert.Equal(low is null && high is null && threshold is null ? null : new LimitSpec(low, high, threshold),
            FormulaLowerer.CarryLimits(FormulaParser.Parse(formula), formula.StartsWith("mean", StringComparison.Ordinal) ? new(2, null, null) : new(null, null, 2)));

    [Fact]
    public void Saving_never_replaces_a_plan_whose_expressions_would_be_lost()
    {
        var root = AuthoringBuildSnapshotTests.Temp();
        var path = Path.Combine(root, "check.TapPlan");
        try
        {
            var draft = MockDmmDraftFixture.Create("check");
            new PlanCompiler().Save(draft, path);
            new PlanCompiler().Save(draft, path);
            var text = File.ReadAllText(path).Replace("</TestPlan>",
                "<OpenTap.Expressions><ExpressionObject><Member>Top</Member><Expression>4 + 1</Expression></ExpressionObject></OpenTap.Expressions></TestPlan>", StringComparison.Ordinal);
            File.WriteAllText(path, text);
            var error = Assert.Throws<AuthoringWorkspaceException>(() => new PlanCompiler().Save(draft, path));
            Assert.Contains(AuthoringCompileCodes.ExpressionsNotKept, error.Message, StringComparison.Ordinal);
            Assert.Equal(text, File.ReadAllText(path));
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public void Recorded_runs_reject_a_false_condition()
    {
        var run = new TestRunRecord { Samples = [new StoredSample { Channel = "vdc", MetricKey = "vdc", Value = 6 }] };
        ProgramDraft Draft(string formula) => MockDmmDraftFixture.Create("eval") with
        {
            Measure = [new MetricNode(new MetricDraft("Acquire", "vdc", "timeseries", "V", null, null, new MeasureSource("DMM", AuthoringFunctionIds.BasicAcquireVoltage, new Dictionary<string, string>()))),
                new MetricNode(new MetricDraft("Check", "check", "scalar", "V", null, null, new ExpressionAlgorithm(["vdc"], formula)))],
        };
        Assert.Equal(1, Assert.Single(FormulaDatasetEval.EvaluateProgram(Draft("max(vdc) > 5"), run)).Value);
        var error = Assert.Throws<AuthoringWorkspaceException>(() => FormulaDatasetEval.EvaluateProgram(Draft("max(vdc) < 5"), run));
        Assert.Contains("'check' is false", error.Message, StringComparison.Ordinal);
    }

    /// Rounded to a few digits, the value would look as if it were on the limit.
    [Fact]
    public void A_failed_check_logs_the_exact_value_and_the_limits()
        => Assert.Contains("check = 4.0000001 is outside its limits [1 … 4].", Logged("max(VDC) + 0.0000001", 1, 4));

    private static string Reason(string formula, double? low, double? high)
        => string.Join('\n', Logged(formula, low, high).Where(line => line.Contains("FORMULA_CHECK", StringComparison.Ordinal)));

    private static IReadOnlyList<string> Logged(string formula, double? low, double? high)
        => PlanLog.Of(Plan(new Producer { Values = [1, 2, 4] }, Check(formula, low, high)));

    private static FormulaCheckStep Check(string formula, double? low = null, double? high = null)
        => new() { Formula = formula, Channel = "check", Unit = "V", LimitLow = low, LimitHigh = high };

    private static TestPlan Plan(params ITestStep[] steps)
    {
        var plan = new TestPlan();
        foreach (var step in steps) plan.ChildTestSteps.Add(step);
        return plan;
    }

    private sealed class Producer : TestStep
    {
        public string Channel { get; set; } = "VDC";
        public double[] Values { get; set; } = [];
        public double[]? LaterValues { get; set; }
        public bool DisableAfterRun { get; set; }
        private int _runs;

        public override void Run()
        {
            var values = _runs++ > 0 ? LaterValues ?? Values : Values;
            for (var i = 0; i < values.Length; i++) Results.Publish("Sample", ["Channel", "Value", "ElapsedMs"], Channel, values[i], i * 5d);
            if (DisableAfterRun) Enabled = false;
            UpgradeVerdict(Verdict.Pass);
        }
    }

    private sealed class TableProducer(bool withValue) : TestStep
    {
        public override void Run()
        {
            Results.Publish("Sample", ["Channel", "Value"], "VDC", 1d);
            Results.Publish("Sample", ["Channel", withValue ? "Value" : "Index"], "VDC", 2d);
            UpgradeVerdict(Verdict.Pass);
        }
    }

    private sealed class CellProducer(object? cell) : TestStep
    {
        public override void Run()
        {
            Results.PublishTable("Sample", ["Channel", "Value"], new[] { "VDC", "VDC" }, new[] { 1d, cell });
            UpgradeVerdict(Verdict.Pass);
        }
    }

    private sealed class ScalarListener : ResultListener
    {
        public List<(string Name, double Value, string Unit, double Low, double High)> Rows { get; } = [];
        public List<double> Samples { get; } = [];

        public override void OnResultPublished(Guid stepRunId, ResultTable result)
        {
            object? Cell(string column, int row) => result.Columns.Single(item => item.Name == column).Data.GetValue(row);
            for (var row = 0; row < result.Rows; row++)
            {
                if (result.Name == "Sample") Samples.Add(Convert.ToDouble(Cell("Value", row)));
                if (result.Name == "Scalar")
                    Rows.Add((Convert.ToString(Cell("Name", row))!, Convert.ToDouble(Cell("Value", row)), Convert.ToString(Cell("Unit", row))!,
                        Convert.ToDouble(Cell("LimitLow", row)), Convert.ToDouble(Cell("LimitHigh", row))));
            }
        }
    }
}
