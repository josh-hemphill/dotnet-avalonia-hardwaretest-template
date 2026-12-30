using HardwareTest.OpenTap.Plugins.Basic;
using OpenTap;
using Xunit;

namespace HardwareTest.Authoring.Tests;

[Collection("AuthoringOpenTap")]
public sealed class ChannelAverageRuntimeTests
{
    [Fact]
    public void Evaluator_uses_inclusive_threshold_and_handles_large_finite_values()
    {
        Assert.Equal(new ChannelAverageResult(2, true), ChannelAverageEvaluator.Evaluate([1, 2, 3], 2));
        Assert.False(ChannelAverageEvaluator.Evaluate([1, 2, 3], 2.1).Passed);
        Assert.Equal(double.MaxValue, ChannelAverageEvaluator.Evaluate(Enumerable.Repeat(double.MaxValue, 9).ToArray(), double.MaxValue).Average);
    }

    [Theory]
    [InlineData(double.NaN)]
    [InlineData(double.PositiveInfinity)]
    [InlineData(double.NegativeInfinity)]
    public void Evaluator_rejects_invalid_sample_or_threshold(double invalid)
    {
        _ = Assert.Throws<InvalidOperationException>(() => ChannelAverageEvaluator.Evaluate([1, invalid], 1));
        _ = Assert.Throws<InvalidOperationException>(() => ChannelAverageEvaluator.Evaluate([1], invalid));
    }

    [Fact]
    public void Evaluator_rejects_empty_samples()
        => Assert.Throws<InvalidOperationException>(() => ChannelAverageEvaluator.Evaluate([], 1));

    [Fact]
    public void Execution_uses_only_intended_producer_and_publishes_shared_result()
    {
        var producer = new SampleProducer { Values = [1, 2, 3] };
        var unrelated = new SampleProducer { Values = [100] };
        var average = AverageFor(producer);
        average.Unit = "V";
        var results = new ScalarListener();
        var run = PlanWith(producer, unrelated, average).Execute([results], []);
        Assert.Equal(Verdict.Pass, run.Verdict);
        Assert.Equal("V", Assert.Single(results.Units));
        Assert.Equal(ChannelAverageEvaluator.Evaluate(producer.Values, average.Threshold).Average, Assert.Single(results.Values));
    }

    /// Plans saved before this setting existed keep their verdict. Authoring turns it on for every plan that it saves.
    [Theory]
    [InlineData(false, Verdict.Pass)]
    [InlineData(true, Verdict.Fail)]
    public void A_saved_plan_refuses_a_channel_that_another_step_also_published(bool refuse, Verdict expected)
    {
        var (producer, other) = (new SampleProducer { Values = [5, 5] }, new SampleProducer { Values = [5, 5], StartMs = 10 });
        var average = AverageFor(producer);
        average.RefuseOtherPublishers = refuse;
        Assert.Equal(expected, PlanWith(producer, other, average).Execute().Verdict);
        (producer, other) = (new SampleProducer { Values = [5, 5] }, new SampleProducer { Values = [5, 5], StartMs = 10 });
        var filter = new ApplyTransferFunctionStep { InputChannel = "VDC", Channel = "filtered", TsSeconds = 0.005, RefuseOtherPublishers = refuse };
        Assert.Equal(expected, PlanWith(producer, other, filter).Execute().Verdict);
    }

    [Theory]
    [InlineData(false, Verdict.Pass)]
    [InlineData(true, Verdict.Fail)]
    public void A_filter_joins_timed_samples_but_not_those_of_another_kind_of_step(bool mixed, Verdict expected)
    {
        var timed = Enumerable.Range(0, 3).Select(index => new PublishTimedSampleStep { Channel = "VDC", Value = 5, ElapsedMs = index * 5 });
        var filter = new ApplyTransferFunctionStep { InputChannel = "VDC", Channel = "filtered", TsSeconds = 0.005, RefuseOtherPublishers = true };
        ITestStep[] steps = [.. timed, .. mixed ? new[] { new SampleProducer { Values = [5], StartMs = 15 } } : [], filter];
        Assert.Equal(expected, PlanWith(steps).Execute().Verdict);
    }

    [Fact]
    public void Successive_plan_runs_do_not_use_disabled_producer_previous_rows()
    {
        var producer = new SampleProducer { Values = [2] };
        var average = AverageFor(producer);
        var plan = PlanWith(producer, average);
        Assert.Equal(Verdict.Pass, plan.Execute().Verdict);
        producer.Enabled = false;
        Assert.Equal(Verdict.Fail, plan.Execute().Verdict);
        Assert.Equal(Verdict.Fail, average.Verdict);
    }

    [Fact]
    public void Successive_iterations_use_each_new_series()
    {
        var producer = new SampleProducer { Values = [2], LaterValues = [4] };
        var average = AverageFor(producer);
        var loop = new RepeatLoopStep { Count = 2 };
        loop.ChildTestSteps.Add(producer);
        loop.ChildTestSteps.Add(average);
        var results = new ScalarListener();
        Assert.Equal(Verdict.Pass, PlanWith(loop).Execute([results], []).Verdict);
        Assert.Equal([2d, 4d], results.Values);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Missing_producer_in_later_iteration_fails_without_prior_rows(bool externalLoop)
    {
        var producer = new SampleProducer { Values = [2], DisableAfterRun = true };
        var average = AverageFor(producer);
        TestStep loop = externalLoop ? new ExternalRepeat() : new RepeatLoopStep { Count = 2 };
        loop.ChildTestSteps.Add(producer);
        loop.ChildTestSteps.Add(average);
        var results = new ScalarListener();
        Assert.Equal(Verdict.Fail, PlanWith(loop).Execute([results], []).Verdict);
        Assert.Equal(Verdict.Fail, average.Verdict);
        if (externalLoop) Assert.Empty(results.Values);
        else Assert.Equal(2, Assert.Single(results.Values));
    }

    [Fact]
    public void Unknown_loop_skipping_consumer_then_producer_cannot_reuse_old_samples()
    {
        var producer = new SampleProducer { Values = [2] };
        var average = AverageFor(producer);
        var loop = new AlternatingRepeat();
        loop.ChildTestSteps.Add(producer);
        loop.ChildTestSteps.Add(average);
        var results = new ScalarListener();
        Assert.Equal(Verdict.Fail, PlanWith(loop).Execute([results], []).Verdict);
        Assert.Equal(Verdict.Fail, average.Verdict);
        Assert.Empty(results.Values);
    }

    [Fact]
    public void Known_group_inside_basic_repeat_keeps_current_iteration_samples()
    {
        var producer = new SampleProducer { Values = [2], LaterValues = [4] };
        var average = AverageFor(producer);
        var group = new TestGroupStep();
        group.ChildTestSteps.Add(producer);
        group.ChildTestSteps.Add(average);
        var loop = new RepeatLoopStep { Count = 2 };
        loop.ChildTestSteps.Add(group);
        var results = new ScalarListener();
        Assert.Equal(Verdict.Pass, PlanWith(loop).Execute([results], []).Verdict);
        Assert.Equal([2d, 4d], results.Values);
    }

    [Fact]
    public void Transfer_function_does_not_reuse_prior_iteration_rows()
    {
        var producer = new SampleProducer { Values = [1, 2, 3], DisableAfterRun = true };
        var filter = new ApplyTransferFunctionStep { InputChannel = "VDC", Channel = "filtered", TsSeconds = 0.005 };
        var loop = new RepeatLoopStep { Count = 2 };
        loop.ChildTestSteps.Add(producer);
        loop.ChildTestSteps.Add(filter);
        Assert.Equal(Verdict.Fail, PlanWith(loop).Execute().Verdict);
        Assert.Equal(Verdict.Fail, filter.Verdict);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void Authoring_sections_share_samples_with_siblings_and_root(bool producerInSection, bool consumerInSection)
    {
        var producer = new SampleProducer { Values = [2, 4] };
        var average = AverageFor(producer);
        ITestStep first = producerInSection ? Section(Section(producer)) : producer;
        ITestStep second = consumerInSection ? Section(average) : average;
        var results = new ScalarListener();
        Assert.Equal(Verdict.Pass, PlanWith(first, second).Execute([results], []).Verdict);
        Assert.Equal(3, Assert.Single(results.Values));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Section_samples_stay_within_the_current_repeat_iteration(bool skipLaterProducer)
    {
        var producer = new SampleProducer { Values = [2], LaterValues = [4], DisableAfterRun = skipLaterProducer };
        var average = AverageFor(producer);
        var loop = new RepeatLoopStep { Count = 2 };
        loop.ChildTestSteps.Add(Section(producer));
        loop.ChildTestSteps.Add(Section(average));
        var results = new ScalarListener();
        var run = PlanWith(loop).Execute([results], []);
        Assert.Equal(skipLaterProducer ? Verdict.Fail : Verdict.Pass, run.Verdict);
        Assert.Equal(skipLaterProducer ? [2d] : new[] { 2d, 4d }, results.Values);
    }

    [Theory]
    [InlineData(2)]
    [InlineData(20)]
    public void Repeated_sections_keep_only_current_iteration_execution_metadata(int iterations)
    {
        var producer = new SampleProducer { Values = [2] };
        var average = AverageFor(producer);
        var loop = new RepeatLoopStep { Count = iterations };
        loop.ChildTestSteps.Add(Section(producer));
        loop.ChildTestSteps.Add(Section(average));
        var results = new ScalarListener();
        Assert.Equal(Verdict.Pass, PlanWith(loop).Execute([results], []).Verdict);
        Assert.Equal(iterations, results.Values.Count);

        // Check retention directly: all iterations succeeding alone would miss
        // an ever-growing ancestry index on long production test plans.
        var capture = average.SampleCapture;
        var runs = Assert.IsAssignableFrom<System.Collections.IDictionary>(capture.GetType()
            .GetField("_runs", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!
            .GetValue(capture));
        Assert.InRange(runs.Count, 1, 5); // loop, two sections, producer and consumer
    }

    [Fact]
    public void Sections_do_not_allow_samples_to_escape_repeat_boundaries()
    {
        var producer = new SampleProducer { Values = [2] };
        var average = AverageFor(producer);
        var loop = new RepeatLoopStep { Count = 1 };
        loop.ChildTestSteps.Add(Section(producer));
        var results = new ScalarListener();
        Assert.Equal(Verdict.Fail, PlanWith(loop, Section(average)).Execute([results], []).Verdict);
        Assert.Empty(results.Values);
    }

    [Fact]
    public void Unmarked_imported_groups_keep_their_sample_boundary()
    {
        var producer = new SampleProducer { Values = [2] };
        var group = new TestGroupStep();
        group.ChildTestSteps.Add(producer);
        var results = new ScalarListener();
        Assert.Equal(Verdict.Fail, PlanWith(group, Section(AverageFor(producer))).Execute([results], []).Verdict);
        Assert.Empty(results.Values);
    }

    [Fact]
    public void Transfer_function_reads_samples_from_another_section()
    {
        var producer = new SampleProducer { Values = [1, 2, 3] };
        var filter = new ApplyTransferFunctionStep { InputChannel = "VDC", Channel = "filtered", TsSeconds = 0.005 };
        Assert.Equal(Verdict.Pass, PlanWith(Section(producer), Section(filter)).Execute().Verdict);
        Assert.Equal(Verdict.Pass, filter.Verdict);
    }

    private static TestGroupStep Section(params ITestStep[] children)
    {
        var section = new TestGroupStep { AuthoringSection = true };
        foreach (var child in children) section.ChildTestSteps.Add(child);
        return section;
    }

    [Theory]
    [InlineData(double.NaN)]
    [InlineData(double.PositiveInfinity)]
    public void Runtime_invalid_samples_fail(double invalid)
    {
        var producer = new SampleProducer { Values = [1, invalid] };
        var average = AverageFor(producer);
        Assert.Equal(Verdict.Fail, PlanWith(producer, average).Execute().Verdict);
    }

    [Fact]
    public void Runtime_missing_or_nonfinite_threshold_fails()
    {
        var producer = new SampleProducer { Values = [2] };
        var average = AverageFor(producer);
        average.Threshold = double.NaN;
        Assert.Equal(Verdict.Fail, PlanWith(producer, average).Execute().Verdict);
    }

    [Fact]
    public void Legacy_mean_gte_keeps_fresh_instrument_reads()
    {
        var instrument = new CountingDmm();
        var acquire = new AcquireVoltageStep { Instrument = instrument, SampleCount = 3, IntervalMs = 0 };
        var legacy = new MeanGteStep { Instrument = instrument, SampleCount = 3, Threshold = 5 };
        var results = new ScalarListener();
        Assert.Equal(Verdict.Pass, PlanWith(acquire, legacy).Execute([results], []).Verdict);
        Assert.Equal(6, instrument.ReadCount);
        Assert.Equal(5, Assert.Single(results.Values));
    }

    [Theory]
    [InlineData(double.NaN, 0)]
    [InlineData(double.PositiveInfinity, 0)]
    [InlineData(1, double.NaN)]
    public void Mean_gte_never_passes_a_value_that_is_not_a_finite_number(double reading, double threshold)
        => Assert.Equal(Verdict.Fail, PlanWith(new MeanGteStep { Instrument = new CountingDmm { Reading = reading }, SampleCount = 3, Threshold = threshold }).Execute().Verdict);

    [Theory]
    [InlineData(1, 2, "mean=1 < threshold=2")]
    [InlineData(1, double.PositiveInfinity, "mean=1 < threshold=Infinity")]
    [InlineData(double.NaN, 0, "mean=NaN cannot be compared with threshold=0: the readings must be finite and the threshold must be a number")]
    [InlineData(double.NaN, double.NegativeInfinity, "mean=NaN cannot be compared with threshold=-Infinity: the readings must be finite and the threshold must be a number")]
    [InlineData(1, double.NaN, "mean=1 cannot be compared with threshold=NaN: the readings must be finite and the threshold must be a number")]
    public void Mean_gte_logs_why_it_failed(double reading, double threshold, string expected)
        => Assert.Contains(expected, PlanLog.Of(PlanWith(new MeanGteStep { Instrument = new CountingDmm { Reading = reading }, SampleCount = 3, Threshold = threshold })));

    [Fact]
    public void Channel_average_logs_why_it_failed()
    {
        var producer = new SampleProducer { Values = [1, 2] };
        var average = AverageFor(producer);
        average.Threshold = 5;
        Assert.Contains("mean of 'VDC'=1.5 < threshold=5", PlanLog.Of(PlanWith(producer, average)));
    }

    /// The plain sum of the first two overflows. It has always decided this step, so a mean that avoids the overflow must not turn the result into a pass.
    [Theory]
    [InlineData(-1e308, -1e308, Verdict.Fail)]
    [InlineData(1e308, 1e308, Verdict.Fail)]
    [InlineData(-1e307, -1e307, Verdict.Pass)]
    [InlineData(1e307, 1e307, Verdict.Pass)]
    [InlineData(1e307, 1.1e307, Verdict.Fail)]
    public void Mean_gte_still_fails_when_the_sum_of_its_readings_overflows(double reading, double threshold, Verdict expected)
        => Assert.Equal(expected, PlanWith(new MeanGteStep { Instrument = new CountingDmm { Reading = reading }, SampleCount = 2, Threshold = threshold }).Execute().Verdict);

    private static ChannelAverageStep AverageFor(ITestStep producer)
        => new() { InputChannel = "VDC", ProducerStepId = producer.Id, Channel = "average", Threshold = 2 };

    private static TestPlan PlanWith(params ITestStep[] steps)
    {
        var plan = new TestPlan();
        foreach (var step in steps)
        {
            plan.ChildTestSteps.Add(step);
        }

        return plan;
    }

    private sealed class SampleProducer : TestStep
    {
        public double[] Values { get; set; } = [];
        public double[]? LaterValues { get; set; }
        public bool DisableAfterRun { get; set; }
        public double StartMs { get; set; }
        private int _runs;

        public override void Run()
        {
            var values = _runs++ > 0 ? LaterValues ?? Values : Values;
            for (var i = 0; i < values.Length; i++)
            {
                Results.Publish("Sample", ["Channel", "Value", "ElapsedMs"], "VDC", values[i], StartMs + (i * 5d));
            }

            if (DisableAfterRun)
            {
                Enabled = false;
            }

            UpgradeVerdict(Verdict.Pass);
        }
    }

    [AllowAnyChild]
    private sealed class ExternalRepeat : TestStep
    {
        public override void Run()
        {
            _ = RunChildSteps();
            _ = RunChildSteps();
        }
    }

    [AllowAnyChild]
    private sealed class AlternatingRepeat : TestStep
    {
        public override void Run()
        {
            ChildTestSteps[1].Enabled = false;
            _ = RunChildSteps();
            ChildTestSteps[0].Enabled = false;
            ChildTestSteps[1].Enabled = true;
            _ = RunChildSteps();
        }
    }

    private sealed class CountingDmm : HardwareDmm
    {
        public int ReadCount { get; private set; }
        public double? Reading { get; init; }
        public override string QueryIdn() => "counting";
        public override void ConfigureDcVolts() { }
        public override double ReadVoltage() { ReadCount++; return Reading ?? ReadCount; }
        public override void OutputOff() { }
        public override void Reset() { }
    }

    private sealed class ScalarListener : ResultListener
    {
        public List<double> Values { get; } = [];
        public List<string> Units { get; } = [];
        public override void OnResultPublished(Guid stepRunId, ResultTable result)
        {
            if (result.Name != "Scalar")
            {
                return;
            }

            var column = result.Columns.Single(c => c.Name == "Value");
            var units = result.Columns.Single(c => c.Name == "Unit");
            foreach (var unit in units.Data)
            {
                Units.Add(Convert.ToString(unit) ?? string.Empty);
            }
            foreach (var value in column.Data)
            {
                Values.Add(Convert.ToDouble(value));
            }
        }
    }
}
