using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization.Metadata;
using System.Text.RegularExpressions;
using HardwareTest.Core.Serialization;
using HardwareTest.Core.Runs;
using HardwareTest.Core.Time;
using HardwareTest.OpenTap.Host;
using HardwareTest.OpenTap.Plugins.Basic;
using OpenTap;
using Xunit;

namespace HardwareTest.Authoring.Tests;

/// One table, three paths: the board preview, --eval-formulas and the compiled plan must reach the same value and decision
/// for the same samples. The plan and the recording are saved and loaded, and the command runs on that workspace;
/// only the instrument reading is replaced, and the Operator's own listener makes the recording.
[Collection("AuthoringOpenTap")]
public sealed class FormulaPathParityTests
{
    private const string Refused = "refused";
    private const string FailedOrRefused = "failed or refused";

    [Theory]
    // Limits are inclusive.
    [InlineData("max(V) - min(V)", null, 3d, null, "1 2 4", "pass 3")]
    [InlineData("max(V) - min(V)", null, 2.999, null, "1 2 4", "fail 3")]
    [InlineData("max(V)", 4d, null, null, "1 2 4", "pass 4")]
    [InlineData("max(V)", 4.001, null, null, "1 2 4", "fail 4")]
    // Conditions.
    [InlineData("max(V) < 5 && min(V) > 0", null, null, null, "1 2 4", "pass 1")]
    [InlineData("max(V) < 5 && min(V) > 1", null, null, null, "1 2 4", "fail 0")]
    [InlineData("peak = max(V)\nif(peak > 3, peak == 4, min(V) > 9)", null, null, null, "1 2 4", "pass 1")]
    // A mean with a threshold runs as a Channel Average step; with limits it runs as a Formula Check.
    [InlineData("mean(V)", null, null, 2d, "1 2 3", "pass 2")]
    [InlineData("mean(V)", null, null, 2.001, "1 2 3", "fail 2")]
    // A threshold is a second lower limit, and the higher one applies.
    [InlineData("mean(V)", 4d, 6d, 2d, "3", "fail 3")]
    [InlineData("mean(V)", 2d, 6d, 4d, "3", "fail 3")]
    [InlineData("mean(V)", 2d, 6d, 4d, "4", "pass 4")]
    [InlineData("mean(V)", 4d, 6d, 2d, "7", "fail 7")]
    [InlineData("mean(V)", null, null, 1.2, "1.2 1.2 1.2 1.2 1.2 1.2 1.2 1.2 1.2 1.2", "pass 1.2")]
    [InlineData("mean(V)", 1.2, 1.2, null, "1.2 1.2 1.2 1.2 1.2 1.2 1.2 1.2 1.2 1.2", "pass 1.2")]
    // Sample standard deviation: the population value would be 2.
    [InlineData("std(V)", 2.138, 2.139, null, "2 4 4 4 5 5 7 9", "pass 2.1380899352994")]
    // The squares of these are too small for a number to hold.
    [InlineData("std(V * 2^-600) * 2^600", null, 1d, null, "-1 1", "fail 1.4142135623731")]
    // The mean, 2^53 + 1, is not a number that can be stored. The offset must not change the deviation.
    [InlineData("std(V + 2^53)", null, 1.5, null, "0 2", "pass 1.4142135623731")]
    // Where the plain sum, or the plain sum of squares, is too large for a number to hold, a formula never passed.
    [InlineData("std(V * 2^600) * 2^-600", null, 2d, null, "-1 1", Refused)]
    [InlineData("std(V)", null, 0d, null, "1e308 1e308", Refused)]
    [InlineData("std((V + 2^52) * 2^512) / 2^512", null, 1d, null, "0 1", Refused)]
    [InlineData("mean(V * 1e308) / 1e308", null, 1d, null, "1 1", Refused)]
    [InlineData("mean(V)", null, 1e308, null, "1e308 1e308", Refused)]
    [InlineData("median(V)", null, 1e308, null, "1e308 1e308", Refused)]
    // A Channel Average step always could calculate this mean.
    [InlineData("mean(V)", null, null, 1e308, "1e308 1e308", "pass 1E+308")]
    // Elapsed milliseconds, 5 ms apart: 1.5 is half way through the first step and 3 is half way through the second.
    [InlineData("rise_time(V, 1.5, 3)", 5d, 5d, null, "1 2 4", "pass 5")]
    [InlineData("rise_time(V, 1.5, 3)", null, 4.9, null, "1 2 4", "fail 5")]
    [InlineData("rise_time(V, 1.5, 5)", 0d, null, null, "1 2 4", Refused)]
    [InlineData("rise_time(V, 0.5, 3)", 0d, null, null, "1 2 4", Refused)]
    [InlineData("rise_time(V, 1.5, 3)", 0d, null, null, "1 2 4 no-clock", Refused)]
    // Uneven clock: 2 is reached half way to 10 ms and 7 half way from 10 to 40 ms.
    [InlineData("rise_time(V, 2, 7)", 20d, 20d, null, "0@0 4@10 10@40", "pass 20")]
    [InlineData("rise_time(V, 0, 7)", 0d, null, null, "0@0 4@10 10@40", Refused)]
    [InlineData("rise_time(V, 7, 2)", 0d, null, null, "0@0 4@10 10@40", Refused)]
    // The span of these two samples is larger than a number can hold; the crossings are still at 2.5 and 7.5 ms.
    [InlineData("rise_time(V, -5e307, 5e307)", null, 4.9, null, "-1e308@0 1e308@10", "fail 5")]
    // A clock so large that it cannot hold half a millisecond: the crossings are 0.5 and 1 ms after the second sample.
    [InlineData("rise_time(V, 1, 2)", null, 0d, null, "0@0 0@9007199254740992 4@9007199254740994", "fail 0.5")]
    // The lower level is reached exactly at the second sample, after a wait that is much longer than the rise.
    [InlineData("rise_time(V, 1, 2)", null, 0d, null, "0@0 1@9007199254740992 5@9007199254740994", "fail 0.5")]
    // The part of the step between the levels is too small a fraction for a number to hold. The rise is still 1e-20 ms.
    [InlineData("rise_time(V, 1e-20, 2e-20) * 1e20", null, 0.5, null, "0@0 1e308@1e308", "fail 1")]
    // Both levels are crossed between the same two samples.
    [InlineData("rise_time(V, 2, 4)", 5d, 5d, null, "0@0 1@10 9@30", "pass 5")]
    [InlineData("rise_time(V, 2, 7)", 0d, null, null, "0@0 4@10 10@10", Refused)]
    [InlineData("rise_time(V, 2, 7)", 0d, null, null, "0@0 4@10 10@5", Refused)]
    // The same rise in whole samples, which needs no clock.
    [InlineData("rise_samples(V, 2, 7)", 1d, 1d, null, "0@0 4@10 10@40", "pass 1")]
    [InlineData("rise_samples(V, 1.5, 3)", 1d, 1d, null, "1 2 4 no-clock", "pass 1")]
    [InlineData("rise_samples(V, 1.5, 3)", null, 0d, null, "1 2 4", "fail 1")]
    [InlineData("rise_samples(V, 2, 4)", 1d, null, null, "0 1 9", "fail 0")]
    [InlineData("rise_samples(V, 1.5, 5)", 0d, null, null, "1 2 4", Refused)]
    [InlineData("rise_samples(V, 1, 3)", 0d, null, null, "1 2 4", Refused)]
    [InlineData("rise_samples(V, 7, 2)", 0d, null, null, "0 4 10", Refused)]
    // Input that cannot decide anything.
    [InlineData("min(V)", 0d, null, null, "1 NaN 4", Refused)]
    [InlineData("min(V) != 9", null, null, null, "1 NaN 4", Refused)]
    [InlineData("mean(V)", null, null, 0d, "1 NaN 4", Refused)]
    [InlineData("max(V)", 0d, null, null, "", Refused)]
    [InlineData("mean(V)", null, null, 0d, "", Refused)]
    [InlineData("1 / (min(V) - 1)", 0d, null, null, "1 2 4", Refused)]
    [InlineData("std(V)", null, 5d, null, "1", Refused)]
    // Only the chosen answer of if, and the side of || that decides, are calculated.
    [InlineData("if(mean(V) > 0, 1, 1 / 0)", 1d, 1d, null, "1 2 4", "pass 1")]
    [InlineData("max(V) > 3 || 1 / 0 > 1", null, null, null, "1 2 4", "pass 1")]
    [InlineData("if(mean(V) < 0, 1, 1 / 0)", 1d, 1d, null, "1 2 4", Refused)]
    // Each repeat is decided on its own samples.
    [InlineData("max(V) - min(V)", null, 1d, null, "1 2 | 5 6", "pass 1, pass 1")]
    [InlineData("max(V)", null, 4d, null, "1 2 | 3 4", "pass 2, pass 4")]
    [InlineData("mean(V)", 4d, 6d, null, "0 0 | 10 10", "fail 0 in repeat 1")]
    [InlineData("mean(V)", null, null, 4d, "0 0 | 10 10", "fail 0 in repeat 1")]
    [InlineData("max(V)", 5d, null, null, "6 6 | 4 4", "fail 4 in repeat 2")]
    // One repeat fails its limit and the other cannot be calculated: every path has to fail, for either reason.
    [InlineData("max(V)", null, 2d, null, "5 5 | 1 NaN", FailedOrRefused)]
    [InlineData("max(V)", null, 2d, null, "1 NaN | 5 5", FailedOrRefused)]
    public void Preview_recorded_run_and_bench_agree(string formula, double? low, double? high, double? threshold, string samples, string expected)
    {
        var limits = low is null && high is null && threshold is null ? null : new LimitSpec(low, high, threshold);
        Compare([("V", samples)], formula, limits, expected);
    }

    [Theory]
    [InlineData("1 2", "3 4", "pass 11")]
    [InlineData("1 2 | 2 2", "3 4 | 2 3.5", "pass 11, pass 11")]
    [InlineData("1 2", "3 4 5", Refused)]
    [InlineData("1 2", "", Refused)]
    // One channel recorded nothing in the second repeat.
    [InlineData("1 2 | ", "3 4 | 5", Refused)]
    [InlineData("1 2 | 5", "3 4 | ", Refused)]
    public void Two_channels_agree(string volts, string amps, string expected)
        => Compare([("V", volts), ("I", amps)], "sum(V .* I)", new LimitSpec(11, 11, null), expected);

    /// Sections only organize the sequence.
    [Theory]
    [InlineData("1 2 | 3 4", "pass 2, pass 4")]
    [InlineData("1 2 | 3 9", "fail 9 in repeat 2")]
    [InlineData("1 2 | 3 NaN", Refused)]
    public void A_section_inside_a_repeat_changes_nothing(string samples, string expected)
        => Compare([("V", samples)], "max(V)", new(null, 4, null), expected, sectioned: true);

    /// Another channel or a later repeat proves that the repeat ran.
    [Theory]
    [InlineData("4 | ", "2 | 3", Refused)]
    [InlineData(" | 4", "2 | 3", Refused)]
    [InlineData("4 | ", " | 3", Refused)]
    [InlineData("4 | 3", "2 | ", "pass 4, pass 3")]
    // Nothing at all was recorded in the first or second repeat, but the numbering of the later one shows that it ran.
    [InlineData(" | 4", " | 3", Refused)]
    [InlineData("4 |  | 4", "2 |  | 3", Refused)]
    // The last repeat recorded an event and no sample.
    [InlineData("4 | ", "2 | event", Refused)]
    [InlineData("4 | 3", "2 | event", "pass 4, pass 3")]
    public void A_repeat_without_the_channel_is_not_overlooked(string volts, string amps, string expected)
    {
        foreach (var change in new Action<TestRunRecord>[] { _ => { }, ForgetSteps, ForgetVerdicts, run => { ForgetSteps(run); ForgetVerdicts(run); } })
            Compare([("V", volts), ("I", amps)], "max(V)", new LimitSpec(null, 5, null), expected, change: change);
    }

    /// A step can record that a check was skipped on purpose. That row has no reading, so it is neither a sample nor a second publisher.
    [Theory]
    [InlineData("1 2 | 3 4", "pass 2, pass 4")]
    [InlineData("1 2 | 3 9", "fail 9 in repeat 2")]
    [InlineData("1 2 | ", Refused)]
    public void A_skipped_observation_with_the_name_of_the_channel_changes_nothing(string volts, string expected)
        => Compare([("V", volts)], "max(V)", new LimitSpec(null, 5, null), expected, change: run =>
        {
            var (loop, step) = (run.Samples.First(sample => sample.Channel == "V"), Guid.NewGuid());
            run.Samples.AddRange(new[] { 1, 2 }.Select(repeat => new StoredSample
            {
                Channel = "V", MetricKey = "V", IsScalar = true, Value = double.NaN, RowVerdict = "Skipped", SkipReason = "No fixture",
                ProducerStepId = step, StepRunId = Guid.NewGuid(), LoopRunId = loop.LoopRunId, LoopPath = loop.LoopPath, IterationIndex = repeat,
            }));
        });

    /// The last repeat recorded nothing at all. Only the verdicts of its steps show that it ran.
    [Theory]
    [InlineData("4 | ", 1)]
    [InlineData("4 | 3 | 2 | ", 2)]
    public void A_last_repeat_that_recorded_nothing_is_not_overlooked(string volts, int outer)
    {
        var (read, check) = (Read("V"), Formula(["V"], "max(V)", new(null, 5, null)));
        var inner = new RepeatNode(2, [read, check]);
        var draft = MockDmmDraftFixture.Create("parity") with { Measure = [outer == 1 ? inner : new RepeatNode(outer, [inner])] };
        Compare(draft, check, plan => ReplaceReading(plan, read.NodeId, ("V", volts)), Refused);
        Compare(draft, check, plan => ReplaceReading(plan, read.NodeId, ("V", volts)), Refused, ForgetSteps);
    }

    /// A step is known by its ID. Another tool may have written its path or the ID differently in one row.
    [Theory]
    [InlineData("4 | ", "max(V)", Refused)]
    [InlineData("4 | 3", "max(V)", "pass 4, pass 3")]
    [InlineData("4 1 | 3 1", "length(V)", "pass 2, pass 2")]
    public void A_step_with_two_paths_is_still_one_step(string volts, string formula, string expected)
    {
        var (read, check) = (Read("V"), Formula(["V"], formula, new(null, 5, null)));
        var draft = MockDmmDraftFixture.Create("parity") with { Measure = [new RepeatNode(2, [read, check])] };
        foreach (var (id, path) in new (string?, string?)[] { (null, ""), (null, "Renamed"), (null, null), (read.NodeId.ToString("B").ToUpperInvariant(), "Renamed"), ("", null), ("unknown", null) })
        {
            void Change(TestRunRecord run)
            {
                var result = run.Steps.Last(step => step.StepId == read.NodeId.ToString());
                if (id is null) run.Samples.First(sample => sample.Channel == "V").StepPath = path!;
                if (id is null || path is not null) result.StepPath = path!;
                result.StepId = id ?? result.StepId;
            }

            Compare(draft, check, plan => ReplaceReading(plan, read.NodeId, ("V", volts)), expected, Change);
        }
    }

    /// No result of the step gives its ID, so only the path that its samples also have shows how often it ran.
    [Theory]
    [InlineData("4 | ", "path", Refused)]
    [InlineData("4 | 3", "path", "pass 4, pass 3")]
    // There is nothing left that names the step.
    [InlineData("4 | ", "nothing", Refused)]
    // Another step has the same path, so nothing shows which of them ran without recording anything.
    [InlineData("4 | ", "shared path", Refused)]
    [InlineData("4 | 3", "shared path", Refused)]
    [InlineData("4 | ", "shared path, last result", Refused)]
    // The ID is not the one that the samples have.
    [InlineData("4 | ", "path and another ID", Refused)]
    public void Results_without_the_id_of_their_step_are_not_overlooked(string volts, string names, string expected)
    {
        var sharedPath = names.StartsWith("shared path", StringComparison.Ordinal);
        var (read, other, check) = (Read("V"), Read("I"), Formula(["V"], "max(V)", new(null, 5, null)));
        if (sharedPath) other = other with { Metric = other.Metric with { Name = read.Metric.Name } };
        var draft = MockDmmDraftFixture.Create("parity") with { Measure = [new RepeatNode(2, sharedPath ? [read, other, check] : [read, check])] };
        foreach (var all in new[] { false, true })
            CompareRecording(draft, draft, check, plan => { ReplaceReading(plan, read.NodeId, ("V", volts)); if (sharedPath) ReplaceReading(plan, other.NodeId, ("I", "1 | ")); }, expected, run =>
            {
                var id = names == "path and another ID" ? Guid.NewGuid().ToString() : "";
                var results = run.Steps.Where(step => all || step.StepPath.EndsWith(read.Metric.Name, StringComparison.Ordinal)).ToArray();
                if (names.EndsWith("last result", StringComparison.Ordinal)) results = [.. run.Steps.Where(step => step.StepId == read.NodeId.ToString()).TakeLast(1)];
                foreach (var result in results)
                    (result.StepId, result.StepPath) = (id, names == "nothing" ? "" : result.StepPath);
            });
    }

    /// One sample contradicts the others about its repeat or its run. Judged apart from them, both parts would be within the limit.
    [Theory]
    [InlineData("iteration", false)]
    [InlineData("iteration", true)]
    [InlineData("iteration zero", false)]
    [InlineData("iteration zero", true)]
    [InlineData("no iteration", false)]
    [InlineData("no iteration", true)]
    [InlineData("loop", false)]
    [InlineData("loop", true)]
    [InlineData("loop run", false)]
    [InlineData("step run", false)]
    public void A_sample_in_the_wrong_repeat_is_not_judged_apart(string field, bool older)
    {
        var (read, check) = (Read("V"), Formula(["V"], "length(V) * 10 + max(V)", new(null, 25, null)));
        foreach (var nested in new[] { false, true })
        {
            IReadOnlyList<MeasureNode> nodes = [new RepeatNode(2, [read, check])];
            var draft = MockDmmDraftFixture.Create("parity") with { Measure = nested ? [new RepeatNode(2, nodes)] : nodes };
            void Change(TestRunRecord run) => ChangeOne(run, samples => samples.First());
            void ChangeOne(TestRunRecord run, Func<IEnumerable<StoredSample>, StoredSample> choose)
            {
                if (older) ForgetSteps(run);
                var sample = choose(run.Samples.Where(sample => sample.Channel == "V"));
                if (field == "iteration zero") sample.IterationIndex = 0;
                else if (field == "iteration") sample.IterationIndex = nested ? int.MaxValue : 3;
                else if (field == "no iteration") sample.IterationIndex = null;
                else if (field == "loop") sample.LoopPath = "Other";
                else if (field == "loop run") sample.LoopRunId = Guid.NewGuid();
                else sample.StepRunId = Guid.NewGuid();
            }

            CompareRecording(draft, draft, check, plan => ReplaceReading(plan, read.NodeId, ("V", nested ? "9 1 | 2 1 | 2 1 | 2 1" : "9 1 | 2 1")), Refused, Change);
            // As the last sample, a wrong number does not even go back.
            if (!nested) CompareRecording(draft, draft, check, plan => ReplaceReading(plan, read.NodeId, ("V", "2 1 | 1 9")), Refused, run => ChangeOne(run, samples => samples.Last()));
            // A second repeat that recorded nothing must not be taken for the repeat that the wrong sample names.
            if (!nested && field != "iteration") CompareRecording(draft, draft, check, plan => ReplaceReading(plan, read.NodeId, ("V", "4 3 | ")), Refused, Change);
        }
    }

    /// The recording was made while the check was still inside the repeat.
    [Fact]
    public void A_check_that_was_moved_out_of_a_repeat_can_use_an_older_recording()
    {
        var (volts, amps, check) = (Read("V"), Read("I"), Formula(["V"], "max(V)", new(null, 5, null)));
        var before = MockDmmDraftFixture.Create("parity") with { Measure = [new RepeatNode(2, [volts, check]), amps] };
        var moved = check with { Metric = check.Metric with { Source = new ExpressionAlgorithm(["I"], "max(I)") } };
        var after = before with { Measure = [new RepeatNode(2, [volts]), amps, moved] };
        var root = AuthoringBuildSnapshotTests.Temp();
        try
        {
            var path = Path.Combine(root, "parity.TapPlan");
            new PlanCompiler().Save(before, path);
            var plan = TestPlan.Load(path);
            ReplaceReading(plan, volts.NodeId, ("V", "1 | 2"));
            ReplaceReading(plan, amps.NodeId, ("I", "3"));
            var run = SaveRecording(root, after, Execute(plan).Run);
            Assert.Equal(["pass 3"], Preview(after, run, moved));
            Assert.Equal("pass 3", EvalFormulas(root));
        }
        finally { Directory.Delete(root, true); }
    }

    /// The same for a filter with its check. The verdicts that the filter gave inside the repeat say nothing about the readings it uses now.
    [Fact]
    public void A_filter_that_was_moved_out_of_a_repeat_can_use_an_older_recording()
    {
        var (volts, amps, filter, check) = (Read("V"), Read("I"), Filter("F", "filter([1], [1], V)"), Formula(["F"], "max(F)", new(null, 5, null)));
        var moved = filter with { Metric = filter.Metric with { Source = new ExpressionAlgorithm(["I"], "filter([1], [1], I)") } };
        var before = MockDmmDraftFixture.Create("parity") with { Measure = [new RepeatNode(2, [volts, filter, check]), amps] };
        CompareRecording(before, before with { Measure = [new RepeatNode(2, [volts]), amps, moved, check] }, check,
            plan => { ReplaceReading(plan, volts.NodeId, ("V", "1 | 2")); ReplaceReading(plan, amps.NodeId, ("I", "3 4")); }, "pass 4");
    }

    /// Older recordings number the inner repeats, but do not say which outer repeat they ran in. Joining 0 and 10 from two of them would give a difference that the bench never saw.
    [Theory]
    [InlineData(2, true, FormulaDeploymentIntent.Deploy, true)]
    [InlineData(2, false, FormulaDeploymentIntent.Deploy, true)]
    [InlineData(1, true, FormulaDeploymentIntent.Deploy, true)]
    [InlineData(1, false, FormulaDeploymentIntent.Deploy, true)]
    [InlineData(2, true, FormulaDeploymentIntent.Explore, true)]
    [InlineData(1, false, FormulaDeploymentIntent.Explore, true)]
    // The program lost its outer repeat after the recording was made. The repeat numbers that start again still show it.
    [InlineData(2, false, FormulaDeploymentIntent.Deploy, false)]
    [InlineData(2, false, FormulaDeploymentIntent.Explore, false)]
    public void An_older_recording_of_a_repeat_inside_a_repeat_is_refused(int inner, bool outerReading, FormulaDeploymentIntent intent, bool stillNested)
    {
        var (outer, read, last, check) = (Read("I"), Read("V"), Read("W"), Formula(["V"], "max(V) - min(V)", new(5, null, null)));
        MeasureNode Repeats(params MeasureNode[] steps) => new RepeatNode(2, outerReading ? [outer, new RepeatNode(inner, steps)] : [new RepeatNode(inner, steps)]);
        var before = MockDmmDraftFixture.Create("parity") with { Measure = [Repeats(read, check), last] };
        MeasureNode Now(params MeasureNode[] steps) => stillNested ? Repeats(steps) : new RepeatNode(inner, steps);
        var after = before with { Measure = intent == FormulaDeploymentIntent.Deploy ? [Now(read, check), last] : [Now(read), last, check], AuthoringState = new() };
        after.AuthoringState.FormulaIntent[check.NodeId] = intent;
        CompareRecording(before, after, check, plan =>
        {
            ReplaceReading(plan, outer.NodeId, ("I", "1 | 1"));
            ReplaceReading(plan, read.NodeId, ("V", inner == 1 ? "0 | 10" : "0 | 0 | 10 | 10"));
            ReplaceReading(plan, last.NodeId, ("W", "1"));
        }, Refused, run => { ForgetSteps(run); ForgetVerdicts(run); }, "does not say clearly which run");
    }

    /// A formula outside the repeat reads what the current filter gives, also when the recording holds the output of an older one.
    [Theory]
    [InlineData(true, false, "fail 4 in repeat 1")]
    [InlineData(false, false, "fail 4 in repeat 1")]
    [InlineData(true, true, Refused)]
    public void Exploring_a_filter_from_a_repeat_uses_the_current_filter(bool recorded, bool before, string expected)
    {
        var (read, filter, check) = (Read("V"), Filter("F", "filter([2], [1], V)"), Formula(["F"], "max(F)", new(null, 3, null)));
        MeasureNode repeat = new RepeatNode(2, [read, filter]);
        var draft = MockDmmDraftFixture.Create("parity") with { Measure = before ? [check, repeat] : [repeat, check] };
        draft.AuthoringState.FormulaIntent[check.NodeId] = FormulaDeploymentIntent.Explore;
        CompareRecording(draft, draft, check, plan => ReplaceReading(plan, read.NodeId, ("V", "1 2 | 1 2")), expected, run =>
        {
            if (!recorded) _ = run.Samples.RemoveAll(sample => sample.Channel == "F");
            foreach (var sample in run.Samples.Where(sample => sample.Channel == "F")) sample.Value /= 2;
        }, before ? "comes later or could not be calculated" : "");
    }

    /// Two steps publish the channel, so nothing says which one the formula means.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Exploring_a_filter_that_shares_its_channel_is_refused(bool measured)
    {
        var (read, filter, check) = (Read("V"), Filter("F", "filter([2], [1], V)"), Formula(["F"], "max(F)", new(null, 5, null)));
        var before = MockDmmDraftFixture.Create("parity") with { Measure = [new RepeatNode(2, [read, filter]), check] };
        var after = before with { Measure = [new RepeatNode(2, [read, filter, .. measured ? Array.Empty<MeasureNode>() : [Filter("F", "filter([1], [1], V)")]]), .. measured ? new MeasureNode[] { new RepeatNode(1, [Read("F")]) } : [], check] };
        foreach (var draft in new[] { before, after }) draft.AuthoringState.FormulaIntent[check.NodeId] = FormulaDeploymentIntent.Explore;
        CompareRecording(before, before, check, plan => ReplaceReading(plan, read.NodeId, ("V", "1 2 | 1 2")), "pass 4, pass 4");
        CompareRecording(before, after, check, plan => ReplaceReading(plan, read.NodeId, ("V", "1 2 | 1 2")), Refused);
        // The preview names the cause.
        List<StoredSample> samples = [.. new[] { 0d, 5d }.Select(elapsed => new StoredSample { Channel = "V", Value = 1, ElapsedMs = elapsed, ProducerStepId = read.NodeId })];
        Assert.Contains("'F' was published by more than one step", BoardPreviewBuilder.Build(after, new TestRunRecord { PlanId = "parity", Samples = samples }).Single(tile => tile.NodeId == check.NodeId).Preview.Note);
    }

    /// An exploration formula can read the channels of a repeat, so its names must not hide them either.
    [Theory]
    [InlineData("V = max(I)\nV < 5", true, Refused)]
    [InlineData("V = max(I)\nV < 5", false, Refused)]
    // No formula can read what the recording holds under this name: a capture and a sample without a channel name.
    [InlineData("peak = max(I)\npeak < 5", true, "pass 1")]
    // The name of its own output is not another channel, although an older recording may hold it.
    [InlineData("check = max(I)\ncheck < 5", true, "pass 1")]
    public void Exploring_from_outside_a_repeat_does_not_hide_its_channels(string formula, bool inProgram, string expected)
    {
        var (volts, amps, other, check) = (Read("V"), Read("I"), Read("W"), Formula(["I"], formula, null));
        var before = MockDmmDraftFixture.Create("parity") with { Measure = [new RepeatNode(1, [volts, amps]), other, check] };
        before.AuthoringState.FormulaIntent[check.NodeId] = FormulaDeploymentIntent.Explore;
        CompareRecording(before, inProgram ? before : before with { Measure = [new RepeatNode(1, [amps]), other, check] }, check, plan =>
        {
            ReplaceReading(plan, volts.NodeId, ("V", "9"));
            ReplaceReading(plan, amps.NodeId, ("I", "4"));
            ReplaceReading(plan, other.NodeId, ("W", "1"));
        }, expected, run => run.Samples.AddRange([
            new StoredSample { Channel = "check", MetricKey = "check", Value = 1, ProducerStepId = check.NodeId, StepRunId = check.NodeId },
            new StoredSample { Channel = "peak", MetricKey = "peak", Value = 1, IsCapture = true },
            new StoredSample { Channel = "peak", MetricKey = "peak", Value = 1, IsUnnamed = true }]), expected == Refused ? "is also a channel" : "");
    }

    /// A file may name the step of a formula instead of the formula itself. The bench runs both, so every path must calculate both.
    [Theory]
    [InlineData(true, "Formula", null, null)]
    [InlineData(false, "Formula", null, null)]
    [InlineData(true, "Formula", null, "")]
    [InlineData(false, "Formula", null, "")]
    [InlineData(false, "Formula", null, "Basic.ChannelAverage")]
    [InlineData(true, "Formula", "LimitHigh", null)]
    [InlineData(true, "Text", null, null)]
    [InlineData(true, "Formula", null, null, null)]
    public void A_formula_stored_under_the_name_of_its_step_is_calculated(bool algorithm, string setting, string? extra, string? unused, string? formula = "max(V)")
    {
        var read = Read("V");
        var settings = new Dictionary<string, string> { [setting] = formula! };
        if (extra is not null) settings[extra] = "100";
        var check = Formula(["V"], "", new(null, 5, null));
        check = check with { Metric = check.Metric with { Source = algorithm ? new AlgorithmSource(AuthoringFunctionIds.BasicFormulaCheck, ["V"], settings) : new MeasureSource("", AuthoringFunctionIds.BasicFormulaCheck, settings) } };
        var stored = AuthoringDocumentDto.FromDraft(MockDmmDraftFixture.Create("parity") with { Measure = [read, check] });
        var source = Assert.Single(stored.Measure, node => node.NodeId == check.NodeId).Source!;
        // The bench ignores the name that belongs to the other kind of source.
        if (algorithm) source.FunctionId = unused; else source.AlgorithmId = unused;
        if (setting != "Formula" || extra is not null || formula is null)
        {
            Assert.Contains("stored with its formula only", Assert.Throws<InvalidDataException>(stored.ToDraft).Message, StringComparison.Ordinal);
            return;
        }

        Compare(stored.ToDraft(), check, plan => ReplaceReading(plan, read.NodeId, ("V", "9")), "fail 9");
    }

    /// A repeat inside a repeat: "|" separates every single reading. The current was read in both outer repeats, so the voltage must be there too.
    [Theory]
    [InlineData("4 | 3 | 2 | 1", "pass 4, pass 3, pass 2, pass 1")]
    [InlineData("4 | 3 | 9 | 1", "fail 9 in repeat 3")]
    [InlineData("4 | 3 |  | ", Refused)]
    [InlineData(" |  | 2 | 1", Refused)]
    public void A_repeat_inside_a_repeat_is_not_overlooked(string volts, string expected)
    {
        var (outer, inner, check) = (Read("I"), Read("V"), Formula(["V"], "max(V)", new(null, 5, null)));
        var draft = MockDmmDraftFixture.Create("parity") with { Measure = [new RepeatNode(2, [outer, new RepeatNode(2, [inner, check])])] };
        foreach (var change in new Action<TestRunRecord>[] { _ => { }, ForgetVerdicts })
            Compare(draft, check, plan => { ReplaceReading(plan, outer.NodeId, ("I", "1 | 1")); ReplaceReading(plan, inner.NodeId, ("V", volts)); }, expected, change);
    }

    /// The bench reads the channel. The other name is only what the results show.
    [Theory]
    [InlineData("max(V)", 5d, "pass 4")]
    [InlineData("max(V)", 3d, "fail 4")]
    public void An_imported_reading_with_a_display_name_agrees(string formula, double high, string expected)
    {
        var step = new PublishTimedSampleStep { Name = "Imported", Channel = "V", Value = 4, ElapsedMs = 0 };
        _ = OpenTapMixinAttach.AttachPresentation(step, "supply.voltage", "timeseries", "V");
        var raw = Raw(step);
        var check = Formula(["V"], formula, new(null, high, null));
        var draft = MockDmmDraftFixture.Create("parity") with { Measure = [raw, check] };
        Compare(draft, check, _ => { }, expected, run => Assert.Equal("supply.voltage", Assert.Single(run.Samples, sample => sample.Channel == "V").MetricKey));
        Compare(draft with { Measure = [new RepeatNode(2, [raw, check])] }, check, _ => { }, expected == "pass 4" ? "pass 4, pass 4" : "fail 4 in repeat 1",
            ForgetSteps);
        Compare(draft with { Measure = [raw, Read("I"), check] }, check, _ => { }, expected);

        // The name for the results was changed after the recording was made.
        var renamed = new PublishTimedSampleStep { Id = step.Id, Name = "Imported", Channel = "V", Value = 4, ElapsedMs = 0 };
        _ = OpenTapMixinAttach.AttachPresentation(renamed, "output.voltage", "timeseries", "V");
        foreach (var change in new Action<TestRunRecord>?[] { null, ForgetSteps })
        {
            CompareRecording(draft, draft with { Measure = [Raw(renamed), check] }, check, _ => { }, expected, change);
            CompareRecording(draft with { Measure = [new RepeatNode(2, [raw, check])] }, draft with { Measure = [new RepeatNode(2, [Raw(renamed), check])] }, check, _ => { }, expected == "pass 4" ? "pass 4, pass 4" : "fail 4 in repeat 1", change);
        }
    }

    /// The same for a plan from an OpenTAP editor. A step whose results are shown under another name than its channel keeps both names
    /// when another step uses one of them.
    [Theory]
    [InlineData("shown", "V", "supply", "I", "I", "max(V)", "pass 4")]
    [InlineData("shown", "V", "supply", "I", "I", "max(V) * 2", "fail 8")]
    [InlineData("shown", "V", "supply", "I", "I", "max(supply)", Refused)]
    // Each reading is shown under the channel of the other.
    [InlineData("swapped", "V", "I", "I", "V", "max(V)", "pass 4")]
    [InlineData("swapped", "V", "I", "I", "V", "max(I)", "pass 1")]
    // The formula calls a value V, which is a channel on the bench although the results show it under another name.
    [InlineData("shown", "V", "supply", "I", "I", "V = max(I)\nV + 1", Refused)]
    [InlineData("filter to V", "I", "I", "W", "W", "V = max(I)\nV + 1", Refused)]
    [InlineData("filter to V", "I", "I", "W", "W", "max(V) + max(I)", "fail 8")]
    [InlineData("filter", "V", "supply", "I", "I", "max(F)", "pass 4")]
    [InlineData("acquire", "V", "supply", "I", "I", "max(V)", "pass 4")]
    [InlineData("acquire", "V", "I", "I", "V", "max(V)", "pass 4")]
    [InlineData("sweep", "V", "supply", "I", "I", "max(V)", "pass 4")]
    [InlineData("average", "V", "supply", "I", "I", "max(V)", "pass 4")]
    public void A_plan_with_display_names_agrees_after_it_is_opened(string kind, string first, string firstShown, string second, string secondShown, string formula, string expected)
    {
        static ITestStep Shown(ITestStep step, string name) { _ = OpenTapMixinAttach.AttachPresentation(step, name, "timeseries", "V"); return step; }
        ITestStep Timed(string name, string channel, string shown, double value, double elapsed = 0) => Shown(new PublishTimedSampleStep { Name = name, Channel = channel, Value = value, ElapsedMs = elapsed }, shown);
        var plan = new TestPlan();
        ITestStep reading = kind switch
        {
            "acquire" or "filter to V" => Shown(new AcquireVoltageStep { Name = "First", Channel = first, SampleCount = 2, IntervalMs = 5, Instrument = new MockDmmInstrument { Name = "DMM" } }, firstShown),
            "sweep" => Shown(new BitSweepAcquireStep { Name = "First", Channel = first, BitCount = 2, IntervalMs = 0, ScriptedValues = "1,4", Instrument = new MockDmmInstrument { Name = "DMM" } }, firstShown),
            _ => Timed("First", first, firstShown, 4),
        };
        plan.ChildTestSteps.Add(reading);
        if (kind.StartsWith("filter", StringComparison.Ordinal))
        {
            if (kind == "filter") plan.ChildTestSteps.Add(Timed("Again", first, firstShown, 4, 5));
            plan.ChildTestSteps.Add(Shown(new ApplyTransferFunctionStep { Name = "Filter", InputChannel = first, Channel = kind == "filter" ? "F" : "V", TsSeconds = 0.005, Numerator = [1], Denominator = [1] }, "smooth"));
        }

        plan.ChildTestSteps.Add(Timed("Second", second, secondShown, 1));
        if (kind == "average") plan.ChildTestSteps.Add(Shown(new ChannelAverageStep { Name = "Average", InputChannel = first, ProducerStepId = plan.ChildTestSteps[0].Id, Channel = "mean", Threshold = 4 }, "mean"));
        var step = new FormulaCheckStep { Name = "Check", Channel = "check", Unit = "V", Formula = formula, LimitHigh = 5 };
        plan.ChildTestSteps.Add(step);
        var root = AuthoringBuildSnapshotTests.Temp();
        try
        {
            var path = Path.Combine(root, "parity.TapPlan");
            plan.Save(path);
            void Script(TestPlan loaded) { if (reading is AcquireVoltageStep) ReplaceReading(loaded, reading.Id, (first, "1 4"), firstShown); }
            var opened = TestPlan.Load(path);
            Script(opened);
            var original = Execute(opened);
            Assert.Equal(expected.StartsWith("pass", StringComparison.Ordinal) ? Verdict.Pass : Verdict.Fail, original.Verdict);
            var draft = new PlanCompiler().Load(path);
            var check = Assert.IsType<MetricNode>(BoardPreviewBuilder.AllSteps(draft.Measure).Single(node => node.NodeId == step.Id));
            var run = SaveRecording(root, draft, original.Run);
            Assert.Equal(expected, Summary(Preview(draft, run, check)));
            Assert.Equal(expected, EvalFormulas(root));
            // Without a recording, only a scripted value is an example of what an imported step measures.
            Assert.Equal(kind is "acquire" or "sweep", !BoardPreviewBuilder.Build(draft).Any(tile => tile.NodeId == reading.Id && tile.Preview.CannedSamples.Count > 0));
            if (expected == Refused) return;
            Compare(draft, check, Script, expected, saved => Assert.Equal(original.Run.Samples.Select(sample => (sample.Channel, sample.MetricKey, sample.Value)), saved.Samples.Select(sample => (sample.Channel, sample.MetricKey, sample.Value))));
            // The filter may have been changed after the recording was made, so what it gave then does not count.
            foreach (var sample in original.Run.Samples.Where(sample => sample.MetricKey == "smooth")) sample.Value += 100;
            run = SaveRecording(root, draft, original.Run);
            Assert.Equal(expected, Summary(Preview(draft, run, check)));
            Assert.Equal(expected, EvalFormulas(root));
            if (first == firstShown) return;
            // When this recording was made, the two names of the step were the other way round, so it has samples of another channel.
            foreach (var sample in original.Run.Samples.Where(sample => sample.ProducerStepId == reading.Id)) (sample.Channel, sample.MetricKey) = (sample.EffectiveMetricKey, sample.Channel);
            run = SaveRecording(root, draft, original.Run);
            Assert.Equal(Refused, Summary(Preview(draft, run, check)));
            Assert.Equal(Refused, EvalFormulas(root));
        }
        finally { Directory.Delete(root, true); }
    }

    /// No step of the plan uses a name, so Authoring gives the opened step the name that the results show.
    /// A recording of the original plan still has the former channel.
    [Theory]
    [InlineData("timed", 5d, "pass 4")]
    [InlineData("timed", 3d, "fail 4")]
    [InlineData("acquire", 5d, "pass 4")]
    [InlineData("sweep", 5d, "pass 4")]
    // Without its samples, the results of a step are not taken for them, also when an older recording does not mark them.
    [InlineData("three summaries", 200d, Refused)]
    [InlineData("one summary", 200d, Refused)]
    public void An_opened_step_finds_its_samples_in_a_recording_of_the_original_plan(string kind, double high, string expected)
    {
        ITestStep reading = kind switch
        {
            "timed" => new PublishTimedSampleStep { Name = "First", Channel = "V", Value = 4, ElapsedMs = 0 },
            "acquire" => new AcquireVoltageStep { Name = "First", Channel = "V", SampleCount = 2, IntervalMs = 5, Instrument = new MockDmmInstrument { Name = "DMM" } },
            _ => new BitSweepAcquireStep { Name = "First", Channel = "V", BitCount = 2, IntervalMs = 5, ScriptedValues = "1,4", PublishSummaries = true, Instrument = new MockDmmInstrument { Name = "DMM" } },
        };
        _ = OpenTapMixinAttach.AttachPresentation(reading, "supply", "timeseries", "V");
        var loop = new RepeatLoopStep { Count = 2 };
        loop.ChildTestSteps.Add(reading);
        var plan = new TestPlan();
        plan.ChildTestSteps.Add(loop);
        var root = AuthoringBuildSnapshotTests.Temp();
        try
        {
            var path = Path.Combine(root, "parity.TapPlan");
            plan.Save(path);
            var opened = new PlanCompiler().Load(path);
            var repeat = Assert.IsType<RepeatNode>(Assert.Single(opened.Measure));
            Assert.Equal("supply", Assert.IsType<MetricNode>(Assert.Single(repeat.Children)).Metric.ChannelKey);
            var check = Formula(["supply"], "max(supply)", new(null, high, null));
            var draft = opened with { Measure = [repeat with { Children = [.. repeat.Children, check] }] };
            void Script(TestPlan loaded) { if (kind == "acquire") ReplaceReading(loaded, reading.Id, ("V", "1 4 | 1 4"), "supply"); }
            var original = TestPlan.Load(path);
            Script(original);
            var record = Execute(original).Run;
            if (kind.Contains("summar", StringComparison.Ordinal)) _ = record.Samples.RemoveAll(sample => !sample.IsScalar || (kind == "one summary" && sample.Channel != "series.inband.pct"));
            Assert.NotEmpty(record.Samples);
            foreach (var older in new[] { false, true })
            {
                if (older)
                {
                    ForgetSteps(record);
                    foreach (var sample in record.Samples) sample.IsScalar = false;
                }

                var run = SaveRecording(root, draft, record);
                Assert.Equal(expected == Refused, !BoardPreviewBuilder.Build(draft, run).Any(tile => tile.NodeId == reading.Id && tile.Preview.CannedSamples.Count > 0));
                var all = expected.StartsWith("pass", StringComparison.Ordinal) ? $"{expected}, {expected}" : expected == Refused ? Refused : $"{expected} in repeat 1";
                Assert.Equal(all, Summary(Preview(draft, run, check)));
                Assert.Equal(all, EvalFormulas(root));
                // The saved plan publishes the samples under the name of the step.
                if (expected != Refused) Compare(draft, check, loaded => { if (kind == "acquire") ReplaceReading(loaded, reading.Id, ("supply", "1 4 | 1 4")); }, all);
            }
        }
        finally { Directory.Delete(root, true); }
    }

    /// The results showed only some samples of the opened step under the name that it has now. The others belong to the same channel.
    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void An_opened_step_finds_samples_that_were_not_shown_under_its_name(bool explored, bool timed)
    {
        var reading = new AcquireVoltageStep { Name = "First", Channel = "V", SampleCount = 2, IntervalMs = 5, Instrument = new MockDmmInstrument { Name = "DMM" } };
        _ = OpenTapMixinAttach.AttachPresentation(reading, "supply", "timeseries", "V");
        CompareOpened([reading], "max(supply)", explored, plan => ReplaceReading(plan, reading.Id, ("V", "9 1"), "supply"), "fail 9", run =>
        {
            var sample = run.Samples.First(sample => sample.Channel == "V");
            Assert.Equal(("supply", 9), (sample.MetricKey, sample.Value));
            sample.MetricKey = "V";
            if (!timed) sample.ElapsedMs = null;
        });
    }

    /// The step showed samples of two channels under one name, so it is not known which of them that name means now.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void An_opened_step_that_showed_two_channels_is_refused(bool explored)
    {
        var reading = new AcquireVoltageStep { Name = "First", Channel = "V", SampleCount = 2, IntervalMs = 5, Instrument = new MockDmmInstrument { Name = "DMM" } };
        _ = OpenTapMixinAttach.AttachPresentation(reading, "supply", "timeseries", "V");
        CompareOpened([reading], "max(supply)", explored, plan => ReplaceReading(plan, reading.Id, ("V", "1 2"), "supply"), Refused, run => run.Samples.First(sample => sample.Channel == "V").Channel = "I");
    }

    /// Two steps may have the same name and channel, but show their results under different names. An older recording tells them apart only by that.
    [Theory]
    [InlineData("rail", false)]
    [InlineData("rail", true)]
    [InlineData("V", false)]
    [InlineData("V", true)]
    public void Opened_steps_with_one_name_keep_their_own_samples(string other, bool explored)
    {
        ITestStep[] readings = [.. new[] { "supply", other }.Select((shown, index) =>
        {
            var step = new PublishTimedSampleStep { Name = "Read", Channel = "V", Value = index == 0 ? 1 : 9, ElapsedMs = 0 };
            _ = OpenTapMixinAttach.AttachPresentation(step, shown, "timeseries", "V");
            return step;
        })];
        CompareOpened(readings, "max(supply)", explored, _ => { }, "pass 1");
    }

    private static void CompareOpened(ITestStep[] steps, string formula, bool explored, Action<TestPlan> replace, string expected, Action<TestRunRecord>? change = null)
    {
        var plan = new TestPlan();
        foreach (var step in steps) plan.ChildTestSteps.Add(step);
        var root = AuthoringBuildSnapshotTests.Temp();
        try
        {
            var path = Path.Combine(root, "parity.TapPlan");
            plan.Save(path);
            var opened = new PlanCompiler().Load(path);
            var check = Formula(["supply"], formula, new(null, 5, null));
            var draft = opened with { Measure = [.. opened.Measure, check] };
            if (explored) draft.AuthoringState.FormulaIntent[check.NodeId] = FormulaDeploymentIntent.Explore;
            var original = TestPlan.Load(path);
            replace(original);
            var record = Execute(original).Run;
            change?.Invoke(record);
            foreach (var older in new[] { false, true })
            {
                if (older) ForgetSteps(record);
                var run = SaveRecording(root, draft, record);
                Assert.Equal((older, expected), (older, Summary(Preview(draft, run, check))));
                Assert.Equal((older, expected), (older, EvalFormulas(root)));
            }

            // Without the step results, an older recording does not say whether the other samples are from the same step.
            ForgetVerdicts(record);
            Assert.Equal(Refused, Summary(Preview(draft, SaveRecording(root, draft, record), check)));
            Assert.Equal(Refused, EvalFormulas(root, expected == Refused ? "" : "does not say clearly which run"));
        }
        finally { Directory.Delete(root, true); }
    }

    /// Another tool may write null for anything it does not know. The recording is then read without it, or refused with a reason.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Anything_in_a_recording_can_be_null(bool older)
    {
        var (read, marks, filter, check, average, explored) = (Read("V"), Read("I"), Filter("F", "filter([1], [1], V)"), Formula(["F"], "max(F)", new(null, 5, null)),
            Formula(["V"], "mean(V)", new(null, null, 1)), Formula(["V"], "max(V)", null));
        average = average with { Metric = average.Metric with { ChannelKey = "average" } };
        explored = explored with { Metric = explored.Metric with { ChannelKey = "explored" } };
        var draft = MockDmmDraftFixture.Create("parity") with { Measure = [new RepeatNode(2, [read, marks, filter, check, average]), explored] };
        draft.AuthoringState.FormulaIntent[explored.NodeId] = FormulaDeploymentIntent.Explore;
        var root = AuthoringBuildSnapshotTests.Temp();
        try
        {
            var file = Path.Combine(root, "parity.TapPlan");
            new PlanCompiler().Save(draft, file);
            var plan = TestPlan.Load(file);
            ReplaceReading(plan, read.NodeId, ("V", "1 2 | 3 4"));
            ReplaceReading(plan, marks.NodeId, ("I", "event | event"));
            var record = Execute(plan).Run;
            if (older) ForgetSteps(record);
            Assert.NotEmpty(FormulaDatasetEval.EvaluateProgram(draft, SaveRecording(root, draft, record)));

            var path = Path.Combine(root, "recordings", "parity", "bench", "run.json");
            var text = File.ReadAllText(path);
            var problems = new List<string>();
            void Check(string what, Action<JsonNode> change)
            {
                var json = JsonNode.Parse(text)!;
                change(json);
                File.WriteAllText(path, json.ToJsonString());
                foreach (var use in new Action[] { () => BoardPreviewBuilder.Build(draft, RunDatasetCatalog.Load(path).Run), () => FormulaDatasetEval.EvaluateProgram(draft, RunDatasetCatalog.Load(path).Run) })
                {
                    try { use(); }
                    catch (AuthoringWorkspaceException) { /* Refused with a reason. */ }
                    catch (Exception error) { problems.Add($"{what}: {error.GetType().Name}"); }
                }
            }

            foreach (var property in AppJsonContext.Default.TestRunRecord.Properties) Check(property.Name, json => json[property.Name] = null);
            foreach (var (list, type) in new (string, JsonTypeInfo)[] { ("samples", AppJsonContext.Default.StoredSample), ("events", AppJsonContext.Default.StoredEvent), ("steps", AppJsonContext.Default.StepResultRecord) })
            {
                Assert.NotEmpty(JsonNode.Parse(text)![list]!.AsArray());
                Check($"{list}[]", json => json[list]!.AsArray()[0] = null);
                foreach (var property in type.Properties) Check($"{list}.{property.Name}", json => { foreach (var item in json[list]!.AsArray()) item![property.Name] = null; });
            }

            Assert.Empty(problems.Distinct());
        }
        finally { Directory.Delete(root, true); }
    }

    /// The display name was changed after the recording was made, or only some results had it. The channel is the same.
    [Theory]
    [InlineData("max(V)", 5d, 1, "fail 9")]
    [InlineData("max(V)", 5d, 2, "fail 9")]
    [InlineData("max(V)", 9d, 1, "pass 9")]
    [InlineData("length(V)", 2d, 2, "pass 2")]
    public void A_display_name_does_not_hide_samples(string formula, double high, int renamed, string expected)
    {
        void Rename(TestRunRecord run)
        {
            foreach (var sample in run.Samples.Where(sample => sample.Channel == "V").Take(renamed)) sample.MetricKey = "supply.voltage";
            Assert.Equal([9, 1], RunDatasetBinder.SeriesByMetric(run)["V"].Select(sample => sample.Value));
        }

        Compare([("V", "9 1")], formula, new(null, high, null), expected, change: Rename);
        Compare([("V", "9 1")], formula, new(null, high, null), expected, change: run => { Rename(run); ForgetSteps(run); });
    }

    /// The sweep itself judges nothing here and still passes, but the check must not decide without the reading that is no number.
    [Theory]
    [InlineData("1,oops,2", Refused)]
    [InlineData("1,,2", Refused)]
    [InlineData("1,2,", "pass 2")]
    public void A_scripted_reading_that_is_no_number_is_missing(string scripted, string expected)
    {
        var sweep = new MetricNode(new MetricDraft("Sweep", "V", "timeseries", "V", null, null, new MeasureSource("DMM", AuthoringFunctionIds.BasicBitSweepAcquire,
            new Dictionary<string, string> { ["BitCount"] = "2", ["IntervalMs"] = "0", ["ScriptedValues"] = scripted, ["SeriesCompliance"] = "none" })));
        var check = Formula(["V"], "max(V)", new(null, 5, null));
        var draft = MockDmmDraftFixture.Create("parity") with { Measure = [sweep, check] };
        Compare(draft, check, _ => { }, expected, run => Assert.True(Assert.Single(run.Steps, step => step.StepId == sweep.NodeId.ToString()).Passed));
    }

    /// The summaries of a bit sweep are recorded under the name of its channel, and 100 percent is not a voltage.
    [Theory]
    [InlineData("max(V)", 5d, null, false, "fail 2")]
    [InlineData("max(V)", 5d, null, true, "fail 2")]
    [InlineData("min(V)", 1d, null, true, "pass 1")]
    [InlineData("mean(V)", null, 1.6, true, "fail 1.5")]
    [InlineData("length(V)", 2d, null, true, "pass 2")]
    public void Summaries_of_a_bit_sweep_are_not_samples(string formula, double? low, double? threshold, bool summaries, string expected)
    {
        var sweep = new MetricNode(new MetricDraft("Sweep", "V", "timeseries", "V", null, null, new MeasureSource("DMM", AuthoringFunctionIds.BasicBitSweepAcquire,
            new Dictionary<string, string> { ["BitCount"] = "2", ["IntervalMs"] = "0", ["ScriptedValues"] = "1,2", ["PublishSummaries"] = summaries ? "true" : "false" })));
        var check = Formula(["V"], formula, new(low, null, threshold));
        var draft = MockDmmDraftFixture.Create("parity") with { Measure = [sweep, check] };
        Compare(draft, check, _ => { }, expected, run => Assert.Equal(summaries ? 5 : 2, run.Samples.Count(sample => sample.MetricKey == "V")));
    }

    /// The step kept its identity and its channel, but it had another function when the recording was made.
    [Theory]
    [InlineData(AuthoringFunctionIds.BasicBitSweepAcquire, "fail 2")]
    [InlineData(AuthoringFunctionIds.BasicPublishSeriesCompliance, Refused)]
    [InlineData(AuthoringFunctionIds.BasicReportStationHealth, Refused)]
    [InlineData(AuthoringFunctionIds.BasicPublishBandScalar, Refused)]
    public void Other_results_of_a_step_are_not_samples_after_its_function_changed(string function, string expected)
    {
        var settings = new Dictionary<string, string>(function switch
        {
            AuthoringFunctionIds.BasicBitSweepAcquire => new() { ["BitCount"] = "2", ["IntervalMs"] = "0", ["ScriptedValues"] = "1,2", ["PublishSummaries"] = "true" },
            AuthoringFunctionIds.BasicPublishSeriesCompliance => new() { ["Values"] = "1,2" },
            AuthoringFunctionIds.BasicReportStationHealth => new() { ["AgeHours"] = "12", ["MaxAgeHours"] = "100" },
            _ => new Dictionary<string, string> { ["MetricName"] = "temperature", ["Value"] = "30" },
        });
        var read = Read("V");
        var before = read with { Metric = read.Metric with { Limits = new(0, 100, null), Source = new MeasureSource(function == AuthoringFunctionIds.BasicBitSweepAcquire ? "DMM" : "", function, settings) } };
        foreach (var intent in new[] { FormulaDeploymentIntent.Deploy, FormulaDeploymentIntent.Explore })
        {
            var check = Formula(["V"], "max(V)", new(5, null, null));
            var recorded = MockDmmDraftFixture.Create("parity") with { Measure = [before] };
            var draft = MockDmmDraftFixture.Create("parity") with { Measure = [read, check] };
            draft.AuthoringState.FormulaIntent[check.NodeId] = intent;
            CompareRecording(recorded, draft, check, _ => { }, expected);
            if (function == AuthoringFunctionIds.BasicBitSweepAcquire)
                CompareRecording(recorded, draft, check, _ => { }, Refused, run => run.Samples.RemoveAll(sample => sample.Channel == "V"));
        }

        // Exploring the unchanged step: one result can be read under any name, but several cannot be told apart.
        var explored = Formula(["V"], "max(V)", new(5, null, null));
        var unchanged = MockDmmDraftFixture.Create("parity") with { Measure = [before, explored] };
        unchanged.AuthoringState.FormulaIntent[explored.NodeId] = FormulaDeploymentIntent.Explore;
        CompareRecording(unchanged, unchanged, explored, _ => { }, function == AuthoringFunctionIds.BasicPublishBandScalar ? "pass 30" : expected);
    }

    /// A channel may have the name of a summary. A recording from before summaries were marked does not say which rows are its samples.
    [Theory]
    [InlineData(false, true)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    [InlineData(true, false)]
    public void A_bit_sweep_channel_with_the_name_of_a_summary_is_read(bool summaries, bool marked)
    {
        var name = SeriesComplianceModes.SummaryMetrics[0];
        var sweep = new MetricNode(new MetricDraft("Sweep", name, "timeseries", "V", null, null, new MeasureSource("DMM", AuthoringFunctionIds.BasicBitSweepAcquire,
            new Dictionary<string, string> { ["BitCount"] = "2", ["IntervalMs"] = "0", ["ScriptedValues"] = "1,2", ["PublishSummaries"] = summaries ? "true" : "false" })));
        var check = Formula([name], $"max({name})", new(null, 3, null));
        var draft = MockDmmDraftFixture.Create("parity") with { Measure = [sweep, check] };
        if (marked) Compare(draft, check, _ => { }, "pass 2");
        else CompareRecording(draft, draft, check, _ => { }, summaries ? Refused : "pass 2", run => run.Samples.ForEach(sample => sample.IsScalar = false), summaries ? "which are summaries" : "");
    }

    /// Only a summary of an older recording lacks both a time and a mark. A sample without a time counts under every name.
    [Theory]
    [InlineData("9", "W", "fail 9")]
    [InlineData("NaN", "W", Refused)]
    [InlineData("3", "W", "pass 3")]
    [InlineData("9", "series.excursion.max", FailedOrRefused)]
    public void A_sample_without_a_time_counts_also_under_the_name_of_a_summary(string value, string other, string expected)
    {
        var name = SeriesComplianceModes.SummaryMetrics[0];
        var (read, check) = (Read(name), Formula([name], $"max({name})", new(null, 5, null)));
        Compare(MockDmmDraftFixture.Create("parity") with { Measure = [read, check] }, check, plan => ReplaceReading(plan, read.NodeId, step =>
        {
            var rows = new Rows { Name = step, Samples = $"{name} {value}, {name} 1 5, {other} 2 10" };
            _ = OpenTapMixinAttach.AttachPresentation(rows, name, "timeseries", "V");
            return rows;
        }), expected, run => Assert.Equal(3, run.Samples.Count(sample => sample.MetricKey == name && !sample.IsScalar)));
    }

    /// 100 percent must not stand in for samples that are missing. One scalar alone may be shown under any name.
    [Theory]
    [InlineData(FormulaDeploymentIntent.Deploy, 3, Refused)]
    [InlineData(FormulaDeploymentIntent.Explore, 3, Refused)]
    [InlineData(FormulaDeploymentIntent.Explore, 1, "pass 100")]
    public void Summaries_without_their_samples_are_refused(FormulaDeploymentIntent intent, int summaries, string expected)
    {
        var sweep = new MetricNode(new MetricDraft("Sweep", "V", "timeseries", "V", null, null, new MeasureSource("DMM", AuthoringFunctionIds.BasicBitSweepAcquire,
            new Dictionary<string, string> { ["BitCount"] = "2", ["IntervalMs"] = "0", ["ScriptedValues"] = "1,2" })));
        var check = Formula(["V"], "max(V)", new(5, null, null));
        foreach (var inProgram in summaries == 3 ? new[] { true, false } : [false])
        {
            var draft = MockDmmDraftFixture.Create("parity") with { Measure = inProgram ? [sweep, check] : [check] };
            draft.AuthoringState.FormulaIntent[check.NodeId] = intent;
            var root = AuthoringBuildSnapshotTests.Temp();
            try
            {
                var run = SaveRecording(root, draft, [.. SeriesComplianceModes.SummaryMetrics.Take(summaries).Select((name, index) =>
                    new StoredSample { Channel = name, MetricKey = "V", Value = index == 0 ? 100 : 0, ProducerStepId = sweep.NodeId, StepRunId = sweep.NodeId })]);
                Assert.Equal(expected, Summary(Preview(draft, run, check)));
                Assert.Equal(expected, EvalFormulas(root));
            }
            finally { Directory.Delete(root, true); }
        }
    }

    [Theory]
    [InlineData("NaN")]
    [InlineData("")]
    public void A_channel_in_the_answer_not_chosen_must_still_be_valid(string amps)
        => Compare([("V", "1 2"), ("I", amps)], "if(max(V) > 0, max(V), max(I))", new LimitSpec(0, null, null), Refused);

    /// The recording holds what an older filter gave. Every path must judge what the current filter gives.
    [Fact]
    public void A_check_reads_the_current_filter_and_not_the_recorded_output()
    {
        var read = Read("V");
        var filter = new MetricNode(new MetricDraft("Filter", "F", "timeseries", "V", null, null, new ExpressionAlgorithm(["V"], "filter([2], [1], V)")));
        var check = Formula(["F"], "max(F)", new(null, 3, null));
        IReadOnlyList<MeasureNode> nodes = [read, filter, check];
        foreach (var (measure, samples, expected) in new[] { (nodes, "1 2", "fail 4"), ([new RepeatNode(2, nodes)], "0 1 | 1 2", "fail 4 in repeat 2") })
        {
            var draft = MockDmmDraftFixture.Create("parity") with { Measure = measure };
            var root = AuthoringBuildSnapshotTests.Temp();
            try
            {
                var path = Path.Combine(root, "parity.TapPlan");
                new PlanCompiler().Save(draft, path);
                var plan = TestPlan.Load(path);
                ReplaceReading(plan, read.NodeId, ("V", samples));
                var (verdict, record) = Execute(plan);
                var recorded = record.Samples;
                Assert.Equal(Verdict.Fail, verdict);
                Assert.Equal(4, recorded.Last(sample => sample.Channel == "check").Value);
                foreach (var sample in recorded.Where(sample => sample.Channel == "F")) sample.Value /= 2;
                var run = SaveRecording(root, draft, recorded);
                Assert.Equal(expected, Summary(Preview(draft, run, check)));
                Assert.Equal(expected, EvalFormulas(root));
                run = SaveRecording(root, draft, [.. recorded.Where(sample => sample.Channel != "F")]);
                Assert.Equal(expected, Summary(Preview(draft, run, check)));
                Assert.Equal(expected, EvalFormulas(root));
            }
            finally { Directory.Delete(root, true); }
        }
    }

    /// Saving leaves exploration formulas out, so their outputs must not change what a check next to them reads.
    [Theory]
    [InlineData("max(V) - min(V)", "ripple", "ripple = max(V) - min(V)\nripple < 5", "pass 1")]
    [InlineData("filter([9], [1], V)", "F", "max(F) < 5", "pass 1")]
    public void An_exploration_formula_does_not_change_a_check_next_to_it(string explored, string output, string formula, string expected)
    {
        var read = Read("V");
        var exploration = new MetricNode(new MetricDraft("Exploration", output, "timeseries", "V", null, null, new ExpressionAlgorithm(["V"], explored)));
        var filter = new MetricNode(new MetricDraft("Filter", "F", "timeseries", "V", null, null, new ExpressionAlgorithm(["V"], "filter([1], [1], V)")));
        var check = Formula([output == "F" ? "F" : "V"], formula, null);
        foreach (var measure in new MeasureNode[][] { [read, exploration, filter, check], [read, filter, exploration, check] })
        {
            var draft = MockDmmDraftFixture.Create("parity") with { Measure = measure };
            draft.AuthoringState.FormulaIntent[exploration.NodeId] = FormulaDeploymentIntent.Explore;
            var root = AuthoringBuildSnapshotTests.Temp();
            try
            {
                var path = Path.Combine(root, "parity.TapPlan");
                new PlanCompiler().Save(draft, path);
                var plan = TestPlan.Load(path);
                ReplaceReading(plan, read.NodeId, ("V", "1 2 4"));
                var (verdict, record) = Execute(plan);
                var recorded = record.Samples;
                Assert.Equal(Verdict.Pass, verdict);
                Assert.Equal(1, Assert.Single(recorded, sample => sample.Channel == "check").Value);
                var run = SaveRecording(root, draft, recorded);
                var tiles = BoardPreviewBuilder.Build(draft, run);
                Assert.Equal(measure.Select(node => node.NodeId), tiles.Select(tile => tile.NodeId));
                Assert.NotEmpty(Assert.Single(tiles, tile => tile.NodeId == exploration.NodeId).Preview.CannedSamples);
                Assert.Equal(expected, Summary(Preview(draft, run, check)));
                var (stdout, stderr) = (new StringWriter(), new StringWriter());
                Assert.Equal(0, AuthoringCli.Run(["--eval-formulas", root], stdout, stderr));
                Assert.Contains("check=1", stdout.ToString(), StringComparison.Ordinal);
            }
            finally { Directory.Delete(root, true); }
        }
    }

    /// Exploring may read a channel from another part of the program. A check after it still has only its own channels.
    [Fact]
    public void Exploring_a_channel_from_elsewhere_does_not_change_a_later_check()
    {
        var (volts, amps) = (Read("V"), Read("I"));
        var exploration = new MetricNode(new MetricDraft("Exploration", "peak", "scalar", "V", null, null, new ExpressionAlgorithm(["V"], "max(V)")));
        var check = Formula(["I"], "V = max(I)\nV + 1", new(0, 10, null));
        var draft = MockDmmDraftFixture.Create("parity") with { Measure = [new RepeatNode(1, [volts]), amps, exploration, check] };
        draft.AuthoringState.FormulaIntent[exploration.NodeId] = FormulaDeploymentIntent.Explore;
        Compare(draft, check, plan => { ReplaceReading(plan, volts.NodeId, ("V", "9")); ReplaceReading(plan, amps.NodeId, ("I", "3")); }, "pass 4");
    }

    /// Exploring may read any channel, but not leave out a repeat that is known to have run without it.
    [Theory]
    [InlineData("3 | 4", "1 | 1", 1, "pass 3, pass 4")]
    [InlineData(" | 4", "1 | 1", 1, Refused)]
    [InlineData("4 | ", "1 | 1", 1, Refused)]
    [InlineData("4 | ", "1 | event", 1, Refused)]
    [InlineData("4 | ", "1 | ", 1, Refused)]
    // The voltage was read in a repeat of its own inside the repeat of the current.
    [InlineData("4 | 3 | 2 | 1", "1 | 1", 2, "pass 4, pass 3, pass 2, pass 1")]
    [InlineData("4 | 3 |  | ", "1 | 1", 2, Refused)]
    [InlineData("4 | 3 | 2 | ", "1 | 1", 2, Refused)]
    public void Exploring_a_channel_from_a_repeat_needs_every_repeat(string volts, string amps, int inner, string expected)
    {
        var (read, other, outside) = (Read("V"), Read("I"), Read("W"));
        var explored = new[] { "max(V)", "min(V)" }.Select(formula => Formula(["V"], formula, new(null, 5, null))).ToArray();
        var draft = MockDmmDraftFixture.Create("parity") with { Measure = [new RepeatNode(2, inner == 1 ? [other, read] : [other, new RepeatNode(inner, [read])]), outside, .. explored] };
        foreach (var node in explored) draft.AuthoringState.FormulaIntent[node.NodeId] = FormulaDeploymentIntent.Explore;
        var root = AuthoringBuildSnapshotTests.Temp();
        try
        {
            var path = Path.Combine(root, "parity.TapPlan");
            new PlanCompiler().Save(draft, path);
            var plan = TestPlan.Load(path);
            ReplaceReading(plan, read.NodeId, ("V", volts));
            ReplaceReading(plan, other.NodeId, ("I", amps));
            ReplaceReading(plan, outside.NodeId, ("W", "1"));
            var record = Execute(plan).Run;
            var onlyVerdicts = volts.EndsWith("| ", StringComparison.Ordinal) && (amps.EndsWith("| ", StringComparison.Ordinal) || volts.StartsWith("4 | 3 | 2", StringComparison.Ordinal));
            var removed = draft with { Measure = [new RepeatNode(2, [other]), .. explored] };
            var cases = new List<(ProgramDraft Program, Action<TestRunRecord>? Forget)> { (draft, null), (removed, null) };
            // An older recording of a repeat inside a repeat is always refused, so it is left out.
            if (inner == 1) cases.AddRange([(draft, ForgetSteps), (removed, null)]);
            if (!onlyVerdicts) cases.Add((draft, ForgetVerdicts));
            foreach (var (program, forget) in cases)
            {
                forget?.Invoke(record);
                var run = SaveRecording(root, program, record);
                foreach (var node in explored) Assert.Equal(expected, Summary(Preview(program, run, node)));
                var exit = AuthoringCli.Run(["--eval-formulas", root], new StringWriter(), new StringWriter());
                Assert.Equal(expected == Refused ? 1 : 0, exit);
            }
        }
        finally { Directory.Delete(root, true); }
    }

    /// An exploration formula reads the whole recording, so its place in the program changes nothing.
    [Theory]
    [InlineData("max(V)", "pass 4")]
    [InlineData("max(V) + max(I)", "pass 5")]
    [InlineData("max(V) * 2", "fail 8")]
    [InlineData("V = max(I)\nV < 5", Refused)]
    [InlineData("x = max(I)\nx < 5", "pass 1")]
    [InlineData("max(W)", Refused)]
    public void Exploring_gives_the_same_result_at_every_place(string formula, string expected)
    {
        var (volts, amps) = (Read("V"), Read("I"));
        var check = Formula([.. "VIW".Where(name => formula.Contains($"({name})", StringComparison.Ordinal)).Select(name => $"{name}")], formula, formula.Contains('<') ? null : new(null, 5, null));
        var recorded = MockDmmDraftFixture.Create("parity") with { Measure = [volts, amps] };
        MeasureNode[][] places = [[volts, amps, check], [volts, check, amps], [check, volts, amps], [new SectionNode("First", [check]), volts, amps], [new RepeatNode(1, [check]), volts, amps], [volts, amps, new RepeatNode(1, [check])]];
        foreach (var place in places)
        {
            var draft = recorded with { Measure = place, AuthoringState = new() };
            draft.AuthoringState.FormulaIntent[check.NodeId] = FormulaDeploymentIntent.Explore;
            CompareRecording(recorded, draft, check, plan => { ReplaceReading(plan, volts.NodeId, ("V", "4")); ReplaceReading(plan, amps.NodeId, ("I", "1")); }, expected);
        }

        // A check that is saved reads only what was measured before it.
        CompareRecording(recorded, recorded with { Measure = places[2] }, check, plan => { ReplaceReading(plan, volts.NodeId, ("V", "4")); ReplaceReading(plan, amps.NodeId, ("I", "1")); }, Refused);
    }

    /// Imported steps may share a channel when they are in different repeats. One of them must not hide that the other recorded nothing.
    [Theory]
    [InlineData("4 | 3", "2 | 1", "pass 4, pass 3, pass 2, pass 1")]
    [InlineData("4 | 3", "9 | 1", "fail 9 in repeat 3")]
    [InlineData("4 | 3", "2 | ", Refused)]
    [InlineData("4 | 3", " | ", Refused)]
    public void Exploring_a_channel_of_two_repeats_needs_every_run_of_both(string first, string second, string expected)
    {
        RawStepNode Imported(string name) => Raw(new PublishTimedSampleStep { Name = name, Channel = "V", Value = 1, ElapsedMs = 0 });
        var (one, two, check) = (Imported("One"), Imported("Two"), Formula(["V"], "max(V)", new(null, 5, null)));
        var recorded = MockDmmDraftFixture.Create("parity") with { Measure = [new RepeatNode(2, [one]), new RepeatNode(2, [two])] };
        // Next to one of the readings, the formula must not leave out what the other one gave.
        MeasureNode[][] places = [[.. recorded.Measure, check], [check, .. recorded.Measure], [new RepeatNode(2, [one, check]), recorded.Measure[1]], [recorded.Measure[0], new RepeatNode(2, [check, two])], [recorded.Measure[0], new RepeatNode(2, [two, check])]];
        foreach (var place in places)
        {
            var draft = recorded with { Measure = place, AuthoringState = new() };
            draft.AuthoringState.FormulaIntent[check.NodeId] = FormulaDeploymentIntent.Explore;
            foreach (var older in new[] { false, true })
                CompareRecording(recorded, draft, check, plan => { ReplaceReading(plan, one.NodeId, ("V", first)); ReplaceReading(plan, two.NodeId, ("V", second)); }, expected, older ? ForgetSteps : null);
        }
    }

    /// A filter joins the timed steps before it. A step in another repeat that publishes the same channel must not be left out silently.
    [Theory]
    [InlineData(false, "pass 4, pass 4")]
    [InlineData(true, Refused)]
    public void Exploring_a_joined_series_does_not_leave_out_another_repeat(bool another, string expected)
    {
        RawStepNode Imported(string name, double elapsed) => Raw(new PublishTimedSampleStep { Name = name, Channel = "V", Value = 4, ElapsedMs = elapsed });
        var (filter, check) = (Filter("F", "filter([1], [1], V)"), Formula(["F"], "max(F)", new(null, 5, null)));
        var draft = MockDmmDraftFixture.Create("parity") with { Measure = [new RepeatNode(2, [Imported("One", 0), Imported("Two", 5), filter, check]), .. another ? new MeasureNode[] { new RepeatNode(2, [Imported("Three", 0)]) } : []] };
        draft.AuthoringState.FormulaIntent[filter.NodeId] = draft.AuthoringState.FormulaIntent[check.NodeId] = FormulaDeploymentIntent.Explore;
        CompareRecording(draft, draft, check, _ => { }, expected);
        // Without the other repeat in the program, the recording still has what was measured in it.
        CompareRecording(draft, draft with { Measure = [draft.Measure[0]] }, check, _ => { }, expected);
        CompareRecording(draft, draft with { Measure = [draft.Measure[0]] }, check, _ => { }, expected, ForgetSteps);
    }

    /// The recording has two runs of the reading, but no repeat that they belong to.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Exploring_does_not_join_two_runs_of_a_step(bool results)
    {
        var (read, check) = (Read("V"), Formula(["V"], "max(V)", new(null, 5, null)));
        var draft = MockDmmDraftFixture.Create("parity") with { Measure = [read, check] };
        draft.AuthoringState.FormulaIntent[check.NodeId] = FormulaDeploymentIntent.Explore;
        CompareRecording(draft, draft, check, plan => ReplaceReading(plan, read.NodeId, ("V", "4 3")), Refused, run =>
        {
            run.Samples[^1].StepRunId = Guid.NewGuid();
            if (!results) run.Steps.Clear();
        });
    }

    /// The recording has the output of the filter under both of its names, but the filter may have been changed since then.
    /// With a check that reads `F`, the filter is kept as imported and its channel stays `F`. Otherwise it is called `smooth`.
    [Theory]
    [InlineData(true, "F", "fail 4")]
    [InlineData(true, "smooth", Refused)]
    [InlineData(false, "smooth", "fail 4")]
    [InlineData(false, "F", Refused)]
    public void Exploring_never_reads_what_a_filter_gave_in_the_recording(bool kept, string channel, string expected)
    {
        var plan = new TestPlan();
        foreach (var elapsed in new[] { 0d, 5d }) plan.ChildTestSteps.Add(new PublishTimedSampleStep { Name = $"At {elapsed}", Channel = "V", Value = 4, ElapsedMs = elapsed });
        var filter = new ApplyTransferFunctionStep { Name = "Filter", InputChannel = "V", Channel = "F", TsSeconds = 0.005, Numerator = [1], Denominator = [1] };
        _ = OpenTapMixinAttach.AttachPresentation(filter, "smooth", "timeseries", "V");
        plan.ChildTestSteps.Add(filter);
        if (kept) plan.ChildTestSteps.Add(new FormulaCheckStep { Name = "Peak", Channel = "peak", Unit = "V", Formula = "max(F)", LimitHigh = 5 });
        var root = AuthoringBuildSnapshotTests.Temp();
        try
        {
            var path = Path.Combine(root, "parity.TapPlan");
            plan.Save(path);
            var record = Execute(TestPlan.Load(path)).Run;
            var opened = new PlanCompiler().Load(path);
            var explored = Formula([channel], $"max({channel})", new(null, 3, null));
            foreach (var older in new[] { false, true })
            {
                if (older) ForgetSteps(record);
                foreach (var before in new[] { 1, 100 })
                {
                    foreach (var sample in record.Samples.Where(sample => sample.Channel == "F")) sample.Value = before;
                    var draft = opened with { Measure = [.. opened.Measure, explored] };
                    draft.AuthoringState.FormulaIntent[explored.NodeId] = FormulaDeploymentIntent.Explore;
                    var run = SaveRecording(root, draft, record);
                    Assert.Equal(expected, Summary(Preview(draft, run, explored)));
                    Assert.Equal(expected, EvalFormulas(root));
                }
            }
        }
        finally { Directory.Delete(root, true); }
    }

    /// An imported step that calculates may be newer than the recording, and it is not calculated again.
    [Theory]
    [InlineData("check", false)]
    [InlineData("check", true)]
    [InlineData("average", false)]
    [InlineData("average", true)]
    [InlineData("filter", true)]
    public void Exploring_never_reads_what_an_imported_step_calculated(string kind, bool grouped)
    {
        var reading = new BitSweepAcquireStep { Name = "Reading", Channel = "V", BitCount = 2, IntervalMs = 5, ScriptedValues = "4,4", Instrument = new MockDmmInstrument { Name = "DMM" } };
        ITestStep step = kind switch
        {
            "check" => new FormulaCheckStep { Name = "Result", Channel = "R", Unit = "V", Formula = "max(V)", LimitHigh = 5 },
            "average" => new ChannelAverageStep { Name = "Result", InputChannel = "V", ProducerStepId = reading.Id, Channel = "R", Threshold = 3 },
            _ => new ApplyTransferFunctionStep { Name = "Result", InputChannel = "V", Channel = "R", TsSeconds = 0.005, Numerator = [1], Denominator = [1] },
        };
        var group = new TestGroupStep { Name = "Imported" };
        var plan = new TestPlan();
        if (grouped) plan.ChildTestSteps.Add(group);
        foreach (var child in new ITestStep[] { reading, step }) (grouped ? group.ChildTestSteps : plan.ChildTestSteps).Add(child);
        var root = AuthoringBuildSnapshotTests.Temp();
        try
        {
            var record = Execute(plan).Run;
            Assert.Contains(record.Samples, sample => sample.Channel == "R" && sample.Value == 4);
            var (explored, input) = (Formula(["R"], "max(R)", new(null, 5, null)), Formula(["V"], "max(V)", new(null, 5, null)));
            input = input with { Metric = input.Metric with { ChannelKey = "input", Name = "input" } };
            var draft = MockDmmDraftFixture.Create("parity") with { Measure = [.. plan.ChildTestSteps.Select(Raw), explored, input] };
            foreach (var formula in new[] { explored, input }) draft.AuthoringState.FormulaIntent[formula.NodeId] = FormulaDeploymentIntent.Explore;
            foreach (var older in new[] { false, true })
            {
                if (older) ForgetSteps(record);
                var run = SaveRecording(root, draft, record);
                Assert.Equal(Refused, Summary(Preview(draft, run, explored)));
                Assert.Contains("'R' holds what 'Result' gave", BoardPreviewBuilder.Build(draft, run).Single(tile => tile.NodeId == explored.NodeId).Preview.Note, StringComparison.Ordinal);
                Assert.Equal("pass 4", Summary(Preview(draft, run, input)));
                Assert.Equal(Refused, EvalFormulas(root, "'R' holds what 'Result' gave"));
            }
        }
        finally { Directory.Delete(root, true); }
    }

    /// The bench reads a channel by its own name. The first step shows its samples under another name, which must not hide them.
    [Theory]
    [InlineData("4 | 3", "2 | 1", "pass 4, pass 3, pass 2, pass 1")]
    [InlineData("9 | 3", "2 | 1", "fail 9 in repeat 1")]
    [InlineData("4 | ", "2 | 1", Refused)]
    [InlineData(" | ", "2 | 1", Refused)]
    public void Exploring_a_channel_finds_samples_shown_under_another_name(string first, string second, string expected)
    {
        var step = new PublishTimedSampleStep { Name = "One", Channel = "V", Value = 1, ElapsedMs = 0 };
        _ = OpenTapMixinAttach.AttachPresentation(step, "supply.voltage", "timeseries", "V");
        var (one, two) = (Raw(step), Raw(new PublishTimedSampleStep { Name = "Two", Channel = "V", Value = 1, ElapsedMs = 0 }));
        var check = Formula(["V"], "max(V)", new(null, 5, null));
        var draft = MockDmmDraftFixture.Create("parity") with { Measure = [new RepeatNode(2, [one]), new RepeatNode(2, [two]), check] };
        draft.AuthoringState.FormulaIntent[check.NodeId] = FormulaDeploymentIntent.Explore;
        foreach (var older in new[] { false, true })
            CompareRecording(draft, draft, check, plan => { ReplaceReading(plan, one.NodeId, ("V", first), "supply.voltage"); ReplaceReading(plan, two.NodeId, ("V", second)); }, expected, older ? ForgetSteps : null);
    }

    /// The plan can be saved, because only the run shows that a second step publishes the channel. Joining its samples or leaving them out
    /// would hide which step was measured, so no calculation that Authoring saves may do so.
    [Theory]
    [InlineData("filter", "1@0 2@5", "9@10 9@15")]
    [InlineData("filter", "1@0 2@5", "3@10 3@15")]
    [InlineData("model", "1@0 2@5", "3@10 3@15")]
    [InlineData("mean", "5", "0")]
    [InlineData("mean", "5", "5")]
    [InlineData("limit", "5", "5")]
    public void A_channel_that_another_step_also_published_is_refused(string kind, string first, string second)
    {
        var (read, other) = (Read("V"), Read("I"));
        var filter = kind == "filter" ? Filter("F", "filter([1], [1], V)")
            : new MetricNode(new MetricDraft("Model", "F", "timeseries", "V", null, null, new TransferFunctionAlgorithm("V", [1], [1], 0.005, "filter")));
        var check = kind switch
        {
            "filter" or "model" => Formula(["F"], "max(F)", new(null, 5, null)),
            _ => Formula(["V"], "mean(V)", kind == "mean" ? new(null, null, 4) : new(4, null, null)),
        };
        var draft = MockDmmDraftFixture.Create("parity") with { Measure = kind is "filter" or "model" ? [read, other, filter, check] : [read, other, check] };
        Compare(draft, check, plan => { ReplaceReading(plan, read.NodeId, ("V", first)); ReplaceReading(plan, other.NodeId, ("V", second)); }, Refused);
    }

    /// When the check runs, the bench does not have these samples yet.
    [Theory]
    [InlineData("max(V)", null, "pass 2")]
    [InlineData("mean(V)", 1d, "pass 1.5")]
    [InlineData("max(F)", null, "pass 2")]
    public void A_channel_that_a_later_step_also_published_is_read_as_it_was(string formula, double? threshold, string expected)
    {
        var (read, other) = (Read("V"), Read("I"));
        var check = Formula(["V", "F"], formula, new(null, threshold is null ? 5 : null, threshold));
        MeasureNode[] nodes = [read, Filter("F", "filter([1], [1], V)"), check, other];
        foreach (var repeats in new[] { 1, 2 })
        {
            var draft = MockDmmDraftFixture.Create("parity") with { Measure = repeats == 1 ? nodes : [new RepeatNode(repeats, nodes)] };
            Compare(draft, check, plan => { ReplaceReading(plan, read.NodeId, ("V", repeats == 1 ? "1 2" : "1 2 | 1 2")); ReplaceReading(plan, other.NodeId, ("V", repeats == 1 ? "9" : "9 | 9")); }, repeats == 1 ? expected : $"{expected}, {expected}");
        }
    }

    /// The command does not judge an average that was not written as a formula, so only the preview and the bench are compared.
    [Fact]
    public void An_average_of_a_channel_that_another_step_also_published_has_no_verdict()
    {
        var (read, other) = (Read("V"), Read("I"));
        var check = new MetricNode(new MetricDraft("Check", "check", "scalar", "V", new(null, null, 4), null, new AlgorithmSource(AuthoringFunctionIds.BasicChannelAverage, ["V"], new Dictionary<string, string>())));
        var draft = MockDmmDraftFixture.Create("parity") with { Measure = [read, other, check] };
        var root = AuthoringBuildSnapshotTests.Temp();
        try
        {
            var path = Path.Combine(root, "parity.TapPlan");
            new PlanCompiler().Save(draft, path);
            var plan = TestPlan.Load(path);
            ReplaceReading(plan, read.NodeId, ("V", "5"));
            ReplaceReading(plan, other.NodeId, ("V", "0"));
            var (verdict, run) = Execute(plan);
            Assert.Equal(Verdict.Fail, verdict);
            Assert.Equal([Refused], Preview(draft, run, check));
        }
        finally { Directory.Delete(root, true); }
    }

    /// A step inside an imported group publishes where the check cannot read, so it does not count.
    [Theory]
    [InlineData("max(V)", null, "pass 1")]
    [InlineData("mean(V)", 1d, "pass 1")]
    [InlineData("max(F)", null, "pass 1")]
    public void A_channel_inside_an_imported_group_is_another_channel(string formula, double? threshold, string expected)
    {
        var group = new TestGroupStep { Name = "Imported" };
        group.ChildTestSteps.Add(new PublishTimedSampleStep { Name = "Inside", Channel = "V", Value = 9, ElapsedMs = 0 });
        var (read, check) = (Read("V"), Formula(["V", "F"], formula, new(null, threshold is null ? 5 : null, threshold)));
        var draft = MockDmmDraftFixture.Create("parity") with { Measure = [read, Raw(group), Filter("F", "filter([1], [1], V)"), check] };
        Compare(draft, check, plan => ReplaceReading(plan, read.NodeId, ("V", "1 1")), expected);
    }

    /// The recording names the first reading, which gave the channel no samples. Those of the other reading, which was deleted, are not its own.
    /// Without step results, only another sample or an event names it.
    [Theory]
    [InlineData("an unnamed sample", true)]
    [InlineData("an event", true)]
    [InlineData("nothing", true)]
    [InlineData("an unnamed sample", false)]
    [InlineData("an event", false)]
    public void An_older_recording_does_not_give_a_step_the_samples_of_another(string gave, bool verdicts)
    {
        var (read, deleted, check) = (Read("V"), Read("I"), Formula(["V"], "max(V)", new(null, 5, null)));
        ProgramDraft With(params MeasureNode[] nodes) => MockDmmDraftFixture.Create("parity") with { Measure = nodes };
        CompareRecording(With(read, deleted), With(read, check), check, plan =>
        {
            if (gave == "an unnamed sample") ReplaceReading(plan, read.NodeId, name => new OtherRows { Name = name, Kind = "unnamed", Other = 1 });
            else ReplaceReading(plan, read.NodeId, ("V", gave == "an event" ? "event" : " "));
            ReplaceReading(plan, deleted.NodeId, ("V", "2"));
        }, Refused, run =>
        {
            ForgetSteps(run);
            if (!verdicts) ForgetVerdicts(run);
        });
    }

    /// The step was deleted, and an older recording does not name it. Its second repeat is known only from the other channel of that loop.
    [Theory]
    [InlineData("4 | 3", "pass 4, pass 3")]
    [InlineData("4 | ", Refused)]
    public void Exploring_a_channel_of_a_deleted_step_needs_every_repeat(string volts, string expected)
    {
        var (deleted, other, check) = (Read("V"), Read("W"), Formula(["V"], "max(V)", new(null, 5, null)));
        var recorded = MockDmmDraftFixture.Create("parity") with { Measure = [new RepeatNode(2, [deleted, other])] };
        var draft = recorded with { Measure = [check] };
        draft.AuthoringState.FormulaIntent[check.NodeId] = FormulaDeploymentIntent.Explore;
        CompareRecording(recorded, draft, check, plan => { ReplaceReading(plan, deleted.NodeId, ("V", volts), "supply.voltage"); ReplaceReading(plan, other.NodeId, ("W", "1 | 1")); }, expected,
            run => { ForgetSteps(run); ForgetVerdicts(run); });
    }

    /// A step elsewhere recorded both. The other result is no sample of the channel, also for a formula that may read any channel.
    [Theory]
    [InlineData("V", "capture", 1d, 9d, "pass 1, pass 1")]
    [InlineData("V", "capture", 9d, 1d, "fail 9 in repeat 1")]
    [InlineData("VDC", "unnamed", 1d, 9d, "pass 1, pass 1")]
    [InlineData("VDC", "unnamed", 9d, 1d, "fail 9 in repeat 1")]
    public void Exploring_a_channel_reads_only_its_samples(string channel, string kind, double sample, double other, string expected)
    {
        var (read, check) = (Read(channel), Formula([channel], $"max({channel})", new(null, 5, null)));
        var draft = MockDmmDraftFixture.Create("parity") with { Measure = [new RepeatNode(2, [read]), check] };
        draft.AuthoringState.FormulaIntent[check.NodeId] = FormulaDeploymentIntent.Explore;
        CompareRecording(draft, draft, check, plan => ReplaceReading(plan, read.NodeId, _ => new OtherRows { Channel = channel, Kind = kind, Sample = sample, Other = other }), expected);
    }

    /// The step recorded nothing else, so nothing in the recording says that the channel was measured.
    [Theory]
    [InlineData("V", "capture")]
    [InlineData("VDC", "unnamed")]
    [InlineData("V", "blank")]
    public void Exploring_a_channel_without_samples_is_refused(string channel, string kind)
    {
        var (read, check) = (Read(channel), Formula([channel], $"max({channel})", new(null, 5, null)));
        var draft = MockDmmDraftFixture.Create("parity") with { Measure = [new RepeatNode(2, [read]), check] };
        draft.AuthoringState.FormulaIntent[check.NodeId] = FormulaDeploymentIntent.Explore;
        CompareRecording(draft, draft, check, plan => ReplaceReading(plan, read.NodeId, _ => new OtherRows { Channel = channel, Kind = kind, Other = 1 }), Refused);
    }

    /// An exploration filter follows the clock of its samples, whatever period the acquisition is set to. The saved one runs at 5 ms.
    [Theory]
    [InlineData(10, "1@0 2@10 3@20", true, true)]
    [InlineData(5, "1@0 2@10 3@20", true, true)]
    [InlineData(10, "1@0 2@10 3@25", true, false)]
    [InlineData(10, "1@0", true, false)]
    [InlineData(10, "1@0 2@10 3@20", false, false)]
    public void An_exploration_filter_follows_the_clock_of_the_recording(int intervalMs, string samples, bool explore, bool filtered)
    {
        var read = new MetricNode(new MetricDraft("Read", "V", "timeseries", "V", null, null,
            new MeasureSource("DMM", AuthoringFunctionIds.BasicAcquireVoltage, new Dictionary<string, string> { ["SampleCount"] = "3", ["IntervalMs"] = intervalMs.ToString(CultureInfo.InvariantCulture) })));
        var filter = Filter("F", "filter([1], [1], V)");
        var draft = MockDmmDraftFixture.Create("parity") with { Measure = [read, filter] };
        if (explore) draft.AuthoringState.FormulaIntent[filter.NodeId] = FormulaDeploymentIntent.Explore;
        var root = AuthoringBuildSnapshotTests.Temp();
        try
        {
            var run = SaveRecording(root, draft, [.. samples.Split(' ').Select(sample => sample.Split('@')).Select(sample => new StoredSample
            {
                Channel = "V",
                MetricKey = "V",
                Value = double.Parse(sample[0], CultureInfo.InvariantCulture),
                ElapsedMs = double.Parse(sample[1], CultureInfo.InvariantCulture),
                ProducerStepId = read.NodeId,
                StepRunId = read.NodeId,
            })]);
            var tile = Assert.Single(BoardPreviewBuilder.Build(draft, run), tile => tile.NodeId == filter.NodeId).Preview;
            Assert.Null(tile.Passed);
            Assert.Equal(filtered ? [1, 2, 3] : [], tile.CannedSamples);
            var (output, error) = (new StringWriter(), new StringWriter());
            Assert.Equal(filtered ? 0 : 1, AuthoringCli.Run(["--eval-formulas", root], output, error));
            Assert.Contains(filtered ? "F=3" : AuthoringCompileCodes.TfGrid, (filtered ? output : error).ToString(), StringComparison.Ordinal);
        }
        finally { Directory.Delete(root, true); }
    }

    /// Each step adds one sample to the series of every repeat. Without all of them the filter would give another answer than on the bench.
    [Theory]
    [InlineData("nothing", false, "pass 3, pass 3")]
    [InlineData("nothing", true, "pass 3, pass 3")]
    [InlineData("a step that was added later", false, Refused)]
    [InlineData("a step that was added later", true, Refused)]
    [InlineData("one sample", false, Refused)]
    [InlineData("one sample", true, Refused)]
    [InlineData("one sample, but another step has two", false, Refused)]
    public void A_filter_needs_the_sample_of_every_timed_step(string missing, bool older, string expected)
    {
        RawStepNode Point(double value, double at) => Raw(new PublishTimedSampleStep { Name = $"At {at}", Channel = "V", Value = value, ElapsedMs = at });
        var (first, second, third, filter, check) = (Point(1, 0), Point(2, 5), Point(3, 10), Filter("F", "filter([1], [1], V)"), Formula(["F"], "max(F)", new(null, 5, null)));
        ProgramDraft With(params MeasureNode[] nodes) => MockDmmDraftFixture.Create("parity") with { Measure = [new RepeatNode(2, nodes)] };
        CompareRecording(missing == "a step that was added later" ? With(second, third, filter, check) : With(first, second, third, filter, check), With(first, second, third, filter, check), check, _ => { }, expected, run =>
        {
            if (missing == "one sample") Assert.Equal(1, run.Samples.RemoveAll(sample => sample is { Channel: "V", Value: 1, IterationIndex: 2 }));
            if (missing == "one sample, but another step has two")
            {
                // The second step recorded two samples, so the number of samples is right.
                var (one, two) = (run.Samples.Single(sample => sample is { Channel: "V", Value: 1, IterationIndex: 2 }), run.Samples.Single(sample => sample is { Channel: "V", Value: 2, IterationIndex: 2 }));
                (one.ProducerStepId, one.StepRunId, one.StepPath) = (two.ProducerStepId, two.StepRunId, two.StepPath);
            }

            ForgetVerdicts(run);
            if (older) ForgetSteps(run);
        });
    }

    /// A filter can be stored as a formula, as a model or as a step of the catalog.
    [Theory]
    [InlineData("formula")]
    [InlineData("model")]
    [InlineData("step")]
    public void Every_kind_of_filter_joins_the_timed_steps_before_it(string stored)
    {
        RawStepNode Point(double value, double at) => Raw(new PublishTimedSampleStep { Name = $"At {at}", Channel = "V", Value = value, ElapsedMs = at });
        var filter = new MetricNode(new MetricDraft("Filter", "F", "timeseries", "V", null, null, stored switch
        {
            "formula" => new ExpressionAlgorithm(["V"], "filter([2], [1], V)"),
            "model" => new TransferFunctionAlgorithm("V", [2], [1], 0.005, "filter"),
            _ => new AlgorithmSource(AuthoringFunctionIds.BasicApplyTransferFunction, ["V"], new Dictionary<string, string> { ["InputChannel"] = "V", ["Numerator"] = "2", ["Denominator"] = "1", ["TsSeconds"] = "0.005" }),
        }));
        var check = Formula(["F"], "max(F)", new(null, 5, null));
        var draft = MockDmmDraftFixture.Create("parity") with { Measure = [Point(1, 0), Point(3, 5), Point(2, 10), filter, check] };
        Compare(draft, check, _ => { }, "fail 6");
    }

    /// An older recording still gives the path of each step. A step that was renamed since then shows everything that was recorded.
    [Theory]
    [InlineData("At 0", "At 5", "1 | 1 | 2 | 2")]
    [InlineData("At", "At", "1 2 | 1 2 | 1 2 | 1 2")]
    [InlineData("At 0", "Renamed", "1 | 1 | 1 | 2 | 1 | 2")]
    public void An_older_recording_shows_what_each_step_gave(string first, string second, string expected)
    {
        RawStepNode Point(string name, double value, double at) => Raw(new PublishTimedSampleStep { Name = name, Channel = "V", Value = value, ElapsedMs = at });
        var (one, two, filter) = (Point(first, 1, 0), Point(second, 2, 5), Filter("F", "filter([1], [1], V)"));
        var draft = MockDmmDraftFixture.Create("parity") with { Measure = [new RepeatNode(2, [one, two, filter])] };
        StoredSample Sample(string name, double value, double at, int repeat) => new() { Channel = "V", MetricKey = "V", Value = value, ElapsedMs = at, StepPath = $"Measure/Repeat/{name}", LoopPath = "Measure/Repeat", IterationIndex = repeat };
        var tiles = BoardPreviewBuilder.Build(draft, new TestRunRecord { PlanId = "parity", Samples = [.. new[] { 1, 2 }.SelectMany(repeat => new[] { Sample(first, 1, 0, repeat), Sample(second == "Renamed" ? "At 5" : second, 2, 5, repeat) })] });
        Assert.Equal(expected, string.Join(" | ", tiles.Where(tile => tile.NodeId != filter.NodeId).Select(tile => string.Join(" ", tile.Preview.CannedSamples))));
        Assert.All(tiles.Where(tile => tile.NodeId == filter.NodeId), tile => Assert.Equal([1, 2], tile.Preview.CannedSamples));
        Assert.Equal(2, tiles.Count(tile => tile.NodeId == filter.NodeId));
    }

    /// An acquisition has a clock of its own, so its samples and those of another step do not make up one series, also not when exploring.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void An_exploration_filter_joins_only_timed_samples(bool acquired)
    {
        MetricNode Timed(double at) => new(new MetricDraft("Point", "V", "timeseries", "V", null, null,
            new AlgorithmSource(AuthoringFunctionIds.BasicPublishTimedSample, [], new Dictionary<string, string> { ["Value"] = "1", ["ElapsedMs"] = at.ToString(CultureInfo.InvariantCulture) })));
        var (first, second, filter) = (acquired ? Read("V") : Timed(0), Timed(10), Filter("F", "filter([1], [1], V)"));
        var draft = MockDmmDraftFixture.Create("parity") with { Measure = [first, second, filter] };
        draft.AuthoringState.FormulaIntent[filter.NodeId] = FormulaDeploymentIntent.Explore;
        StoredSample Sample(MetricNode step, double value, double at) => new() { Channel = "V", MetricKey = "V", Value = value, ElapsedMs = at, ProducerStepId = step.NodeId, StepRunId = step.NodeId };
        var tile = Assert.Single(BoardPreviewBuilder.Build(draft, new TestRunRecord { PlanId = "parity", Samples = [Sample(first, 1, 0), Sample(second, 2, 10)] }), tile => tile.NodeId == filter.NodeId).Preview;
        Assert.Equal(acquired ? [] : [1, 2], tile.CannedSamples);
        if (acquired) Assert.Contains("published by more than one step", tile.Note, StringComparison.Ordinal);
    }

    /// The filter stands outside the repeat of these steps, or before the second of them. On the bench it could not join them.
    [Theory]
    [InlineData("an acquisition and a timed step", true)]
    [InlineData("two timed steps", true)]
    [InlineData("an acquisition and a timed step", false)]
    [InlineData("two timed steps", false)]
    [InlineData("two acquisitions", false)]
    public void An_exploration_filter_joins_only_steps_before_it_in_its_own_sequence(string publishers, bool outside)
    {
        RawStepNode Timed(double value, double at) => Raw(new PublishTimedSampleStep { Name = $"At {at}", Channel = "V", Value = value, ElapsedMs = at });
        MeasureNode first = publishers == "two timed steps" ? Timed(1, 0) : Read("V"), second = publishers == "two acquisitions" ? Read("I") : Timed(2, 5);
        var (filter, check) = (Filter("F", "filter([1], [1], V)"), Formula(["F"], "max(F)", new(null, 5, null)));
        IReadOnlyList<MeasureNode> nodes = outside ? [new RepeatNode(1, [first, second]), filter, check] : [first, filter, check, second];
        var draft = MockDmmDraftFixture.Create("parity") with { Measure = nodes };
        draft.AuthoringState.FormulaIntent[filter.NodeId] = draft.AuthoringState.FormulaIntent[check.NodeId] = FormulaDeploymentIntent.Explore;
        CompareRecording(draft, draft, check, plan =>
        {
            ReplaceReading(plan, first.NodeId, ("V", "1@0"));
            ReplaceReading(plan, second.NodeId, ("V", "2@5"));
        }, Refused, reason: "published by more than one step");
    }

    /// The plan cannot be saved with two results of one name, so none of the two may pass over a recording. The value stays visible.
    [Theory]
    [InlineData("check", "min(V)", FormulaDeploymentIntent.Deploy, Refused, Refused)]
    [InlineData(" CHECK ", "min(V)", FormulaDeploymentIntent.Deploy, Refused, Refused)]
    [InlineData("check", null, FormulaDeploymentIntent.Deploy, Refused, Refused)]
    [InlineData("other", "min(V)", FormulaDeploymentIntent.Deploy, "pass 1", "pass 1")]
    [InlineData("check", "min(V)", FormulaDeploymentIntent.Explore, "pass 1", "pass 1, pass 1")]
    public void Two_results_with_one_name_are_refused(string name, string? formula, FormulaDeploymentIntent intent, string shown, string printed)
    {
        var (read, check) = (Read("V"), Formula(["V"], "max(V)", new(null, 5, null)));
        var second = formula is null ? Read(name) : new MetricNode(new MetricDraft("Second", name, "scalar", "V", new(null, 5, null), null, new ExpressionAlgorithm(["V"], formula)));
        var draft = MockDmmDraftFixture.Create("parity") with { Measure = [read, check, second] };
        draft.AuthoringState.FormulaIntent[second.NodeId] = intent;
        var root = AuthoringBuildSnapshotTests.Temp();
        try
        {
            var run = SaveRecording(root, draft, [new StoredSample { Channel = "V", MetricKey = "V", Value = 1, ProducerStepId = read.NodeId, StepRunId = read.NodeId }]);
            var tile = BoardPreviewBuilder.Build(draft, run).Single(tile => tile.NodeId == check.NodeId);
            Assert.Equal(shown, Summary(Preview(draft, run, check)));
            Assert.Equal(1, tile.Preview.CannedValue);
            Assert.Equal(shown == Refused, tile.Preview.Note!.Contains(AuthoringCompileCodes.DuplicateChannelKey, StringComparison.Ordinal));
            Assert.Equal(printed, EvalFormulas(root, shown == Refused ? AuthoringCompileCodes.DuplicateChannelKey : string.Empty));
            if (shown == Refused) Assert.Contains(AuthoringCompileCodes.DuplicateChannelKey, Assert.Throws<AuthoringWorkspaceException>(() => new PlanCompiler().Save(draft, Path.Combine(root, "parity.TapPlan"))).Message, StringComparison.Ordinal);
        }
        finally { Directory.Delete(root, true); }
    }

    /// The recording was made before the filter was added. It shows that another step of the program publishes under the name of the filter,
    /// and on the bench both would. What an older filter gave under that name does not count.
    [Theory]
    [InlineData("a reading", false, Refused)]
    [InlineData("a reading", true, Refused)]
    [InlineData("a reading after the check", false, "pass 2")]
    [InlineData("a reading outside the repeat", false, "pass 2")]
    [InlineData("a filter that was deleted", false, "pass 2")]
    [InlineData("a filter that was deleted", true, "pass 2")]
    [InlineData("nothing", false, "pass 2")]
    public void A_step_that_was_recorded_under_the_name_of_a_filter_is_a_second_publisher(string publisher, bool older, string expected)
    {
        var (read, other, filter, check) = (Read("V"), Read("I"), Filter("F", "filter([1], [1], V)"), Formula(["F"], "max(F)", new(null, 5, null)));
        ProgramDraft With(params MeasureNode[] nodes) => MockDmmDraftFixture.Create("parity") with { Measure = nodes };
        var former = Filter("F", "filter([3], [1], V)");
        var (recorded, draft) = publisher switch
        {
            "a reading after the check" => (With(read, other), With(read, filter, check, other)),
            "a reading outside the repeat" => (With(other, new RepeatNode(1, [read])), With(other, new RepeatNode(1, [read, filter, check]))),
            "a filter that was deleted" => (With(read, former), With(read, filter, check)),
            _ => (With(read, other), With(read, other, filter, check)),
        };
        CompareRecording(recorded, draft, check, plan =>
        {
            ReplaceReading(plan, read.NodeId, ("V", "1@0 2@5"));
            ReplaceReading(plan, other.NodeId, (publisher == "nothing" ? "I" : "F", "9@0"));
        }, expected, older ? ForgetSteps : null);
        if (publisher == "a filter that was deleted" || older) return;
        Compare(draft, check, plan =>
        {
            ReplaceReading(plan, read.NodeId, ("V", "1@0 2@5"));
            ReplaceReading(plan, other.NodeId, (publisher == "nothing" ? "I" : "F", "9@0"));
        }, expected);
    }

    /// An imported scalar step may have published something else when the recording was made. An exploration formula reads neither.
    [Theory]
    [InlineData("scalar", "pass 1")]
    [InlineData("capture", Refused)]
    [InlineData("unnamed", Refused)]
    public void An_imported_scalar_offers_only_what_a_formula_can_read(string kind, string expected)
    {
        var scalar = Raw(new PublishBandScalarStep { Name = "Imported", MetricName = "VDC", Value = 1 });
        var check = Formula(["VDC"], "max(VDC)", new(null, 5, null));
        var draft = MockDmmDraftFixture.Create("parity") with { Measure = [scalar, check] };
        draft.AuthoringState.FormulaIntent[check.NodeId] = FormulaDeploymentIntent.Explore;
        CompareRecording(draft, draft, check, plan => ReplaceReading(plan, scalar.NodeId, name => new OtherRows { Name = name, Channel = "VDC", Kind = kind, Other = 1 }), expected);
    }

    /// Without a recording, an exploration formula is shown with example values, also where the bench check could not read the channel.
    [Theory]
    [InlineData("max(V)", 5d, null, "a scalar")]
    [InlineData("max(V) < 5", null, null, "a scalar")]
    [InlineData("mean(V)", null, 1d, "a scalar")]
    [InlineData("max(V)", 5d, null, "a repeat")]
    [InlineData("max(V) < 5", null, null, "a repeat")]
    public void An_exploration_formula_has_an_example(string formula, double? high, double? threshold, string publisher)
    {
        var check = Formula(["V"], formula, high is null && threshold is null ? null : new(null, high, threshold));
        MeasureNode source = publisher == "a scalar" ? Raw(new PublishBandScalarStep { Name = "Imported", MetricName = "V", Value = 1 }) : new RepeatNode(2, [Read("V")]);
        var draft = MockDmmDraftFixture.Create("parity") with { Measure = [source, check] };
        draft.AuthoringState.FormulaIntent[check.NodeId] = FormulaDeploymentIntent.Explore;
        var tile = Assert.Single(BoardPreviewBuilder.Build(draft, null), tile => tile.NodeId == check.NodeId).Preview;
        Assert.DoesNotContain("MISSING_CHANNEL", tile.Note ?? string.Empty, StringComparison.Ordinal);
        Assert.NotEmpty(tile.CannedSamples);
    }

    /// The bench check reads the samples of a channel. A sample without a channel name belongs to none, and a capture is another result.
    [Theory]
    [InlineData("VDC", "unnamed", 1d, 1d, Refused)]
    [InlineData("V", "unnamed", 1d, 9d, "pass 1")]
    [InlineData("V", "blank", 1d, 1d, Refused)]
    [InlineData("V", "capture", 1d, 1d, Refused)]
    [InlineData("V", "capture", 9d, 1d, "fail 9")]
    [InlineData("V", "capture", 1d, 9d, "pass 1")]
    public void Only_samples_of_the_channel_are_read(string channel, string kind, double sample, double other, string expected)
    {
        var (read, check) = (Read(channel), Formula([channel], $"min({channel})", new(null, 5, null)));
        var draft = MockDmmDraftFixture.Create("parity") with { Measure = [read, check] };
        Compare(draft, check, plan => ReplaceReading(plan, read.NodeId, _ => new OtherRows { Channel = channel, Kind = kind, Sample = expected == Refused ? null : sample, Other = other }), expected);
    }

    /// The reading was deleted and created again. Only an older recording can still be used, because it does not say which step recorded a sample.
    [Theory]
    [InlineData("4 | 3", true, "pass 4, pass 3")]
    [InlineData("4 | 3", false, Refused)]
    [InlineData("4 | ", true, Refused)]
    public void A_recording_of_a_deleted_reading_needs_every_repeat(string volts, bool older, string expected)
    {
        var (deleted, created, check) = (Read("V"), Read("V"), Formula(["V"], "max(V)", new(null, 5, null)));
        var recorded = MockDmmDraftFixture.Create("parity") with { Measure = [new RepeatNode(2, [deleted])] };
        CompareRecording(recorded, recorded with { Measure = [new RepeatNode(2, [created, check])] }, check,
            plan => ReplaceReading(plan, deleted.NodeId, ("V", volts)), expected, older ? ForgetSteps : null);
    }

    /// A number without limits is compared with the limits that its own repeat was recorded with, whatever name the results show.
    [Theory]
    [InlineData(5d, 3d, false, "fail 4 in repeat 2")]
    [InlineData(3d, 5d, false, "fail 4 in repeat 1")]
    [InlineData(5d, 6d, false, "pass 4, pass 4")]
    [InlineData(5d, 3d, true, "fail 4 in repeat 2")]
    [InlineData(5d, 6d, true, "pass 4, pass 4")]
    public void Recorded_limits_belong_to_their_repeat(double first, double second, bool renamed, string expected)
    {
        var step = new PublishTimedSampleStep { Name = "Imported", Channel = "V", Value = 4, ElapsedMs = 0 };
        _ = OpenTapMixinAttach.AttachPresentation(step, "supply.voltage", "timeseries", "V");
        MeasureNode read = renamed ? Raw(step) : Read("V");
        var (check, loop) = (Formula(["V"], "max(V)", null), Guid.NewGuid());
        var draft = MockDmmDraftFixture.Create("parity") with { Measure = [new RepeatNode(2, [read, check])] };
        var root = AuthoringBuildSnapshotTests.Temp();
        try
        {
            _ = SaveRecording(root, draft, [.. new[] { first, second }.Select((high, index) => new StoredSample
            {
                Channel = "V", MetricKey = renamed ? "supply.voltage" : "V", Value = 4, LimitHigh = high, ProducerStepId = read.NodeId, StepRunId = Guid.NewGuid(), LoopRunId = loop, IterationIndex = index + 1,
            })]);
            Assert.Equal(expected, EvalFormulas(root));
            var output = new StringWriter();
            if (expected.StartsWith("pass", StringComparison.Ordinal)) Assert.Equal(0, AuthoringCli.Run(["--eval-formulas", root], output, output));
            Assert.DoesNotContain("no verdict", output.ToString(), StringComparison.Ordinal);
        }
        finally { Directory.Delete(root, true); }
    }

    /// A station may write numbers with a comma. The command's output is read by other programs.
    [Fact]
    public void The_command_writes_numbers_the_same_in_every_language()
    {
        var before = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("de-DE");
            Compare([("V", "1.5 2.5")], "max(V)", new(null, 3, null), "pass 2.5");
            Compare([("V", "1.5 2.5")], "max(V)", new(null, 2.25, null), "fail 2.5");
        }
        finally { CultureInfo.CurrentCulture = before; }
    }

    /// The filter step on the bench runs at 5 ms. A recording with another clock would apply the coefficients at a rate they never have there.
    [Theory]
    [InlineData("1@0 2@5 4@10", "pass 4")]
    [InlineData("1@0 2@10 4@20", Refused)]
    [InlineData("1@0 2@5 4@11", Refused)]
    [InlineData("1 2 4 no-clock", Refused)]
    public void A_filter_runs_at_the_sample_period_of_the_bench(string samples, string expected)
    {
        var read = Read("V");
        var filter = new MetricNode(new MetricDraft("Filter", "F", "timeseries", "V", null, null, new ExpressionAlgorithm(["V"], "filter([1], [1], V)")));
        var check = Formula(["F"], "max(F)", new(null, 5, null));
        var draft = MockDmmDraftFixture.Create("parity") with { Measure = [read, filter, check] };
        Compare(draft, check, plan => ReplaceReading(plan, read.NodeId, ("V", samples)), expected);
    }

    /// The document keeps the last complete limit next to the unfinished text, so that old limit must not decide.
    [Theory]
    [InlineData(FormulaDeploymentIntent.Deploy)]
    [InlineData(FormulaDeploymentIntent.Explore)]
    public void An_unfinished_limit_is_refused_until_it_is_repaired(FormulaDeploymentIntent intent)
    {
        var (read, check, other) = (Read("V"), Formula(["V"], "max(V)", new(null, 5, null)), Read("I"));
        var draft = MockDmmDraftFixture.Create("parity") with { Measure = [read, check, other] };
        if (intent == FormulaDeploymentIntent.Explore) draft.AuthoringState.FormulaIntent[check.NodeId] = intent;
        var root = AuthoringBuildSnapshotTests.Temp();
        try
        {
            List<StoredSample> samples = [new StoredSample { Channel = "V", MetricKey = "V", Value = 4, ProducerStepId = read.NodeId, StepRunId = read.NodeId }];
            draft.AuthoringState.IncompleteNumericText[AuthoringDocumentState.FieldKey(other.NodeId, "SampleCount")] = "1e-";
            var run = SaveRecording(root, draft, samples);
            Assert.Equal(["pass 4"], Preview(draft, run, check));
            Assert.Equal("pass 4", EvalFormulas(root));
            draft.AuthoringState.IncompleteNumericText[AuthoringDocumentState.FieldKey(check.NodeId, "LimitHigh")] = "1e-";
            run = SaveRecording(root, draft, samples);
            Assert.Equal([Refused], Preview(draft, run, check));
            Assert.Equal(Refused, EvalFormulas(root, "'LimitHigh'"));
        }
        finally { Directory.Delete(root, true); }
    }

    [Theory]
    [InlineData("V = max(I)\nV > 1", FormulaDeploymentIntent.Deploy)]
    [InlineData("V = max(I)\nV > 1", FormulaDeploymentIntent.Explore)]
    [InlineData("V = max(I)\nV + 1", FormulaDeploymentIntent.Explore)]
    // A number without limits: exploration in practice, although nobody marked it so.
    [InlineData("V = max(I)\nV + 1", FormulaDeploymentIntent.Deploy)]
    public void A_name_that_hides_a_channel_is_refused_everywhere(string formula, FormulaDeploymentIntent intent)
    {
        var (volts, amps) = (Read("V"), Read("I"));
        var check = Formula(["I"], formula, null);
        var draft = MockDmmDraftFixture.Create("parity") with { Measure = [volts, amps, check] };
        draft.AuthoringState.FormulaIntent[check.NodeId] = intent;
        var root = AuthoringBuildSnapshotTests.Temp();
        try
        {
            var run = SaveRecording(root, draft, [.. new[] { volts, amps }.Select(read =>
                new StoredSample { Channel = read.Metric.ChannelKey, MetricKey = read.Metric.ChannelKey, Value = 2, ProducerStepId = read.NodeId, StepRunId = read.NodeId })]);
            const string reason = "is also a channel";
            foreach (var recording in new[] { run, null })
            {
                var tile = Assert.Single(BoardPreviewBuilder.Build(draft, recording), tile => tile.NodeId == check.NodeId).Preview;
                Assert.Contains(reason, tile.Note, StringComparison.Ordinal);
                Assert.Empty(tile.CannedSamples);
                Assert.Null(tile.Passed);
            }
            Assert.Equal(Refused, EvalFormulas(root, reason));
            if (intent == FormulaDeploymentIntent.Deploy && formula.Contains('>', StringComparison.Ordinal)) Assert.Contains(reason, Assert.Throws<AuthoringWorkspaceException>(() => new PlanCompiler().Save(draft, Path.Combine(root, "parity.TapPlan"))).Message, StringComparison.Ordinal);
        }
        finally { Directory.Delete(root, true); }
    }

    /// The program does not show what the other step publishes. As on the bench, only a sample that the check could read makes the name a channel.
    [Theory]
    [InlineData("sample", "before", Refused)]
    [InlineData("sample", "after", "pass 1")]
    [InlineData("sample", "in a group", "pass 1")]
    [InlineData("sample", "in another loop", "pass 1")]
    [InlineData("scalar", "before", "pass 1")]
    [InlineData("capture", "before", "pass 1")]
    public void A_name_that_only_the_run_shows_to_be_a_channel_is_refused(string kind, string place, string expected)
    {
        var (read, other, check) = (Read("V"), Read("I"), Formula(["V"], "peak = max(V)\npeak < 5", null));
        var group = new TestGroupStep { Name = "Imported" };
        group.ChildTestSteps.Add(new PublishTimedSampleStep { Name = "Inside", Channel = "peak", Value = 9, ElapsedMs = 0 });
        MeasureNode[] nodes = place switch
        {
            "before" => [read, other, check],
            "after" => [read, check, other],
            "in a group" => [read, Raw(group), check],
            _ => [new RepeatNode(1, [other]), read, check],
        };
        foreach (var repeats in new[] { 1, 2 })
        {
            var draft = MockDmmDraftFixture.Create("parity") with { Measure = repeats == 1 ? nodes : [new RepeatNode(repeats, nodes)] };
            Compare(draft, check, plan =>
            {
                ReplaceReading(plan, read.NodeId, ("V", repeats == 1 ? "1 4" : "1 4 | 1 4"));
                ReplaceReading(plan, other.NodeId, name => new OtherRows { Name = name, Channel = "peak", Kind = kind, Other = 9 });
            }, expected == Refused || repeats == 1 ? expected : $"{expected}, {expected}");
        }
    }

    /// The recording has samples of `peak` from a filter that now publishes them as `F`.
    [Fact]
    public void A_name_that_was_the_output_of_a_filter_can_be_used()
    {
        var (read, filter, check) = (Read("V"), Filter("peak", "filter([1], [1], V)"), Formula(["V"], "peak = max(V)\npeak < 5", null));
        var recorded = MockDmmDraftFixture.Create("parity") with { Measure = [read, filter] };
        CompareRecording(recorded, recorded with { Measure = [read, filter with { Metric = filter.Metric with { ChannelKey = "F" } }, check] }, check, plan => ReplaceReading(plan, read.NodeId, ("V", "1 4")), "pass 1");
    }

    /// A check on the bench reads samples only, so a result of the same name neither counts nor stands in for them.
    [Theory]
    [InlineData("1 2", "pass 2")]
    [InlineData("", Refused)]
    public void A_scalar_with_the_name_of_the_channel_is_not_a_sample(string samples, string expected)
    {
        var (read, other, check) = (Read("V"), Read("I"), Formula(["V"], "max(V)", new(null, 20, null)));
        var draft = MockDmmDraftFixture.Create("parity") with { Measure = [read, other, check] };
        Compare(draft, check, plan =>
        {
            ReplaceReading(plan, read.NodeId, ("V", samples));
            ReplaceReading(plan, other.NodeId, name => new OtherRows { Name = name, Channel = "V", Kind = "scalar", Other = 9 });
        }, expected);
        Compare(draft, check, plan => ReplaceReading(plan, read.NodeId, name => new OtherRows { Name = name, Channel = "V", Kind = "scalar", Sample = samples.Length == 0 ? null : 2, Other = 9 }), expected);
    }

    /// Only the formula text says what is read, and limits that are all empty are no limits.
    [Fact]
    public void An_unused_input_and_empty_limits_do_not_change_the_result()
    {
        var read = Read("V");
        var root = AuthoringBuildSnapshotTests.Temp();
        try
        {
            List<StoredSample> samples = [new StoredSample { Channel = "V", MetricKey = "V", Value = 4, ProducerStepId = read.NodeId, StepRunId = read.NodeId }];
            var judged = Formula(["Unused"], "max(V)", new(null, 5, null));
            var draft = MockDmmDraftFixture.Create("parity") with { Measure = [read, judged] };
            Assert.Equal(["pass 4"], Preview(draft, SaveRecording(root, draft, samples), judged));
            Assert.Equal("pass 4", EvalFormulas(root));
            var explored = Formula(["V"], "max(V)", new(null, null, null));
            draft = draft with { Measure = [read, explored] };
            Assert.Equal([Refused], Preview(draft, SaveRecording(root, draft, samples), explored));
            Assert.Equal("pass 4 without a verdict", EvalFormulas(root));
        }
        finally { Directory.Delete(root, true); }
    }

    /// A number without limits is judged by the limits that its inputs were recorded with. Of several, those of the first declared input count, as before.
    /// A declared channel that the formula does not read is not an input.
    [Theory]
    [InlineData("B", "A", "fail 7")]
    [InlineData("A", "B", "pass 7")]
    [InlineData("Unused", "B", "fail 7")]
    [InlineData("Unused", "", "pass 7")]
    [InlineData("Unread", "A", "pass 7")]
    public void The_first_declared_input_gives_the_recorded_limits(string first, string second, string expected)
    {
        var (a, b, unread, check) = (Read("A"), Read("B"), Read("Unread"), Formula([first, second], "max(A) + max(B)", null));
        var draft = MockDmmDraftFixture.Create("parity") with { Measure = [a, b, unread, check] };
        draft.AuthoringState.FormulaIntent[check.NodeId] = FormulaDeploymentIntent.Explore;
        var root = AuthoringBuildSnapshotTests.Temp();
        try
        {
            _ = SaveRecording(root, draft, [
                new StoredSample { Channel = "A", MetricKey = "A", Value = 4, LimitHigh = 10, ProducerStepId = a.NodeId, StepRunId = a.NodeId },
                new StoredSample { Channel = "B", MetricKey = "B", Value = 3, LimitHigh = 5, ProducerStepId = b.NodeId, StepRunId = b.NodeId },
                new StoredSample { Channel = "Unread", MetricKey = "Unread", Value = 0, LimitHigh = 1, ProducerStepId = unread.NodeId, StepRunId = unread.NodeId }]);
            Assert.Equal(expected, EvalFormulas(root));
        }
        finally { Directory.Delete(root, true); }
    }

    /// Without this check JSON would supply zero for a sample that was never recorded.
    [Theory]
    [InlineData("\"value\": 0", "pass 0", "")]
    [InlineData("\"unit\": \"V\"", Refused, "a sample has no value")]
    [InlineData("\"value\": null", Refused, "Invalid run.json")]
    public void A_recorded_sample_without_a_value_is_refused(string property, string expected, string reason)
    {
        var (read, check) = (Read("V"), Formula(["V"], "max(V)", new(null, 1, null)));
        var draft = MockDmmDraftFixture.Create("parity") with { Measure = [read, check] };
        var root = AuthoringBuildSnapshotTests.Temp();
        try
        {
            _ = SaveRecording(root, draft, [new StoredSample { Channel = "V", MetricKey = "V", Value = 0, ProducerStepId = read.NodeId, StepRunId = read.NodeId }]);
            var path = Path.Combine(root, "recordings", "parity", "bench", "run.json");
            var text = File.ReadAllText(path).Replace("\"value\": 0", property, StringComparison.Ordinal);
            Assert.Contains(property, text, StringComparison.Ordinal);
            File.WriteAllText(path, text);
            if (expected == Refused) Assert.Contains(reason, Assert.Throws<AuthoringWorkspaceException>(() => RunDatasetCatalog.Load(path)).Message, StringComparison.Ordinal);
            Assert.Equal(expected, EvalFormulas(root, reason));
        }
        finally { Directory.Delete(root, true); }
    }

    /// The step that took the second reading was removed from the program after the run. Which reading counts is not known.
    [Theory]
    [InlineData("max(V)", null, 5d)]
    [InlineData("mean(V)", 1d, null)]
    public void A_recorded_step_that_is_no_longer_in_the_program_is_not_ignored(string formula, double? threshold, double? high)
    {
        var (read, check) = (Read("V"), Formula(["V"], formula, new(null, high, threshold)));
        var draft = MockDmmDraftFixture.Create("parity") with { Measure = [read, check] };
        var root = AuthoringBuildSnapshotTests.Temp();
        try
        {
            StoredSample Sample(Guid step, double value) => new() { Channel = "V", MetricKey = "V", Value = value, ProducerStepId = step, StepRunId = step };
            Assert.Equal(["pass 4"], Preview(draft, SaveRecording(root, draft, [Sample(read.NodeId, 4)]), check));
            Assert.Equal("pass 4", EvalFormulas(root));
            Assert.Equal([Refused], Preview(draft, SaveRecording(root, draft, [Sample(read.NodeId, 4), Sample(Guid.NewGuid(), 9)]), check));
            Assert.Equal(Refused, EvalFormulas(root, "record the program again"));
        }
        finally { Directory.Delete(root, true); }
    }

    /// Using only the last step would hide the first reading, which is outside the limit.
    [Theory]
    [InlineData("max(V)", 5d, FormulaDeploymentIntent.Explore)]
    [InlineData("max(V)", null, FormulaDeploymentIntent.Explore)]
    [InlineData("max(V)", null, FormulaDeploymentIntent.Deploy)]
    [InlineData("max(V) < 5", null, FormulaDeploymentIntent.Explore)]
    public void Two_steps_on_one_channel_are_refused_also_when_exploring(string formula, double? high, FormulaDeploymentIntent intent)
    {
        var (first, second, check) = (Read("V"), Read("V"), Formula(["V"], formula, high is null ? null : new(null, high, null)));
        var draft = MockDmmDraftFixture.Create("parity") with { Measure = [first, second, check] };
        draft.AuthoringState.FormulaIntent[check.NodeId] = intent;
        var root = AuthoringBuildSnapshotTests.Temp();
        try
        {
            StoredSample Sample(Guid step, double value) => new() { Channel = "V", MetricKey = "V", Value = value, ProducerStepId = step, StepRunId = step };
            var run = SaveRecording(root, draft, [Sample(first.NodeId, 9), Sample(second.NodeId, 1)]);
            foreach (var recording in new[] { run, null })
            {
                var tile = Assert.Single(BoardPreviewBuilder.Build(draft, recording), tile => tile.NodeId == check.NodeId).Preview;
                Assert.Matches("published by more than one step|ambiguous Sample producers", tile.Note);
                Assert.Empty(tile.CannedSamples);
                Assert.Null(tile.Passed);
            }
            Assert.Equal(Refused, EvalFormulas(root, "published by more than one step"));
        }
        finally { Directory.Delete(root, true); }
    }

    /// An imported check that the command cannot calculate must not look checked. The first is inside a plain group, the second uses a filter.
    [Theory]
    [InlineData(true, true, true, 1)]
    [InlineData(false, true, true, 1)]
    [InlineData(false, false, true, 0)]
    [InlineData(true, false, true, 0)]
    [InlineData(true, true, false, 0)]
    public void An_imported_check_that_cannot_be_evaluated_fails_the_command(bool grouped, bool enabled, bool groupEnabled, int exit)
    {
        var (read, other) = (Read("V"), Formula(["V"], "max(V)", new(null, 5, null)));
        var step = new FormulaCheckStep { Name = "Imported ripple", Enabled = enabled, Channel = "ripple", LimitLow = 0, Formula = grouped ? "max(V)" : "max(filter([1], [1], V))" };
        ITestStep imported = step;
        if (grouped)
        {
            imported = new TestGroupStep { Name = "Group", Enabled = groupEnabled };
            imported.ChildTestSteps.Add(step);
        }
        var root = AuthoringBuildSnapshotTests.Temp();
        try
        {
            var raw = Raw(imported);
            var draft = MockDmmDraftFixture.Create("parity") with { Measure = [read, other, new RepeatNode(1, [raw])] };
            _ = SaveRecording(root, draft, [new StoredSample { Channel = "V", MetricKey = "V", Value = 4, ProducerStepId = read.NodeId, StepRunId = read.NodeId }]);
            var (output, error) = (new StringWriter(), new StringWriter());
            Assert.Equal(exit, AuthoringCli.Run(["--eval-formulas", root], output, error));
            if (exit == 0) Assert.Contains("check=4", output.ToString(), StringComparison.Ordinal);
            else Assert.Contains("Formula Check 'Imported ripple' was imported in a form that this command cannot calculate", error.ToString(), StringComparison.Ordinal);
        }
        finally { Directory.Delete(root, true); }
    }

    /// The recording holds these numbers, but the bench check could not read them.
    [Theory]
    [InlineData("max(V)", null, 5d, true, "requires a supported preceding Sample producer")]
    [InlineData("max(V)", null, 5d, false, "does not have a supported Sample publisher")]
    [InlineData("mean(V)", 3d, null, true, "requires a supported preceding Sample producer")]
    [InlineData("mean(V)", 3d, null, false, "does not have a supported Sample publisher")]
    public void A_channel_that_the_bench_check_cannot_read_is_refused_unless_exploring(string formula, double? threshold, double? high, bool otherRepeat, string reason)
    {
        var read = otherRepeat ? Read("V") : new MetricNode(new MetricDraft("Scalar", "V", "scalar", "V", new LimitSpec(0, 9, null), null,
            new AlgorithmSource(AuthoringFunctionIds.BasicPublishBandScalar, [], new Dictionary<string, string> { ["MetricName"] = "V", ["Value"] = "4" })));
        var check = Formula(["V"], formula, new(null, high, threshold));
        var draft = MockDmmDraftFixture.Create("parity") with { Measure = [otherRepeat ? new RepeatNode(1, [read]) : read, check] };
        var root = AuthoringBuildSnapshotTests.Temp();
        try
        {
            Guid? loop = otherRepeat ? Guid.NewGuid() : null;
            List<StoredSample> samples = [new StoredSample { Channel = "V", MetricKey = "V", Value = 4, ProducerStepId = read.NodeId, StepRunId = read.NodeId, LoopRunId = loop, IterationIndex = otherRepeat ? 1 : null }];
            var run = SaveRecording(root, draft, samples);
            Assert.Equal([Refused], Preview(draft, run, check));
            Assert.Equal(Refused, EvalFormulas(root, reason));
            Assert.Contains(reason, Assert.Throws<AuthoringWorkspaceException>(() => new PlanCompiler().Save(draft, Path.Combine(root, "parity.TapPlan"))).Message, StringComparison.Ordinal);
            draft.AuthoringState.FormulaIntent[check.NodeId] = FormulaDeploymentIntent.Explore;
            Assert.Equal(["pass 4"], Preview(draft, SaveRecording(root, draft, samples), check));
            Assert.Equal("pass 4", EvalFormulas(root));
        }
        finally { Directory.Delete(root, true); }
    }

    // Saving already refuses these, so no plan exists to run. FormulaCheckStepTests shows that the bench step refuses them too.
    [Theory]
    [InlineData("V", 1, "one value, not a whole series", "1")]
    // The last sample is inside the limit and the first is not: using only the last one was the old wrong pass.
    [InlineData("V", 1, "one value, not a whole series", "9 1")]
    [InlineData("1 + 2", 1, "must read at least one channel", "1")]
    [InlineData("max(V)", 2, "ambiguous Sample producers", "1")]
    public void A_formula_that_cannot_be_saved_is_refused_everywhere(string formula, int producers, string reason, string samples)
    {
        var reads = Enumerable.Range(0, producers).Select(_ => Read("V")).ToArray();
        var check = Formula(["V"], formula, new(null, 5, null));
        var draft = MockDmmDraftFixture.Create("parity") with { Measure = [.. reads, check] };
        var root = AuthoringBuildSnapshotTests.Temp();
        try
        {
            var run = SaveRecording(root, draft, [.. reads.SelectMany(read => samples.Split(' ').Select(value =>
                new StoredSample { Channel = "V", MetricKey = "V", Value = double.Parse(value, CultureInfo.InvariantCulture), ProducerStepId = read.NodeId, StepRunId = read.NodeId }))]);
            Assert.Equal([Refused], Preview(draft, run, check));
            Assert.Contains(reason, Assert.Single(BoardPreviewBuilder.Build(draft, run), tile => tile.NodeId == check.NodeId).Preview.Note, StringComparison.Ordinal);
            Assert.Equal(Refused, EvalFormulas(root, reason));
            var path = Path.Combine(root, "parity.TapPlan");
            var save = Assert.Throws<AuthoringWorkspaceException>(() => new PlanCompiler().Save(draft, path));
            Assert.Contains(producers > 1 ? "DUPLICATE_CHANNEL_KEY" : reason, save.Message, StringComparison.Ordinal);
            Assert.False(File.Exists(path));
        }
        finally { Directory.Delete(root, true); }
    }

    /// Exploration shows a number, but nothing may present it as a pass or save it as a check.
    [Theory]
    [InlineData("max(V)", null, null, 4d, "=4 · no verdict", "needs a lower or upper limit")]
    [InlineData("mean(V)", null, null, null, null, "requires a threshold or a limit")]
    [InlineData("max(V)", 5d, 3d, 4d, null, "the lower limit is above the upper limit")]
    [InlineData("max(V) < 5", 0d, null, 1d, null, "takes no limits")]
    public void Without_usable_limits_there_is_no_verdict(string formula, double? low, double? high, double? shown, string? printed, string reason)
    {
        var check = Formula(["V"], formula, low is null && high is null ? null : new LimitSpec(low, high, null));
        var read = Read("V");
        var draft = MockDmmDraftFixture.Create("parity") with { Measure = [read, check] };
        var root = AuthoringBuildSnapshotTests.Temp();
        try
        {
            var run = SaveRecording(root, draft, [.. new[] { 1d, 4d }.Select(sample =>
                new StoredSample { Channel = "V", MetricKey = "V", Value = sample, ProducerStepId = read.NodeId, StepRunId = read.NodeId })]);
            var tile = Assert.Single(BoardPreviewBuilder.Build(draft, run), tile => tile.NodeId == check.NodeId).Preview;
            Assert.Null(tile.Passed);
            Assert.Equal(shown is { } value ? [value] : [], tile.CannedSamples);
            if (printed is null) Assert.Contains(reason, tile.Note, StringComparison.Ordinal);
            var (output, error) = (new StringWriter(), new StringWriter());
            Assert.Equal(printed is null ? 1 : 0, AuthoringCli.Run(["--eval-formulas", root], output, error));
            Assert.Contains(printed ?? reason, printed is null ? error.ToString() : output.ToString(), StringComparison.Ordinal);
            var save = Assert.Throws<AuthoringWorkspaceException>(() => new PlanCompiler().Save(draft, Path.Combine(root, "parity.TapPlan")));
            Assert.Contains(reason, save.Message, StringComparison.Ordinal);
        }
        finally { Directory.Delete(root, true); }
    }

    private static void Compare((string Key, string Samples)[] channels, string formula, LimitSpec? limits, string expected, bool sectioned = false, Action<TestRunRecord>? change = null)
    {
        var reads = channels.Select(channel => Read(channel.Key)).ToArray();
        var check = Formula([.. channels.Select(channel => channel.Key)], formula, limits);
        var repeats = channels[0].Samples.Split('|').Length;
        IReadOnlyList<MeasureNode> nodes = sectioned ? [new SectionNode("Readings", reads), check] : [.. reads, check];
        var draft = MockDmmDraftFixture.Create("parity") with { Measure = repeats == 1 ? nodes : [new RepeatNode(repeats, nodes)] };
        Compare(draft, check, plan => { for (var index = 0; index < reads.Length; index++) ReplaceReading(plan, reads[index].NodeId, channels[index]); }, expected, change);
    }

    /// `change` sees the recording before it is saved.
    private static void Compare(ProgramDraft draft, MetricNode check, Action<TestPlan> replace, string expected, Action<TestRunRecord>? change = null)
    {
        var root = AuthoringBuildSnapshotTests.Temp();
        try
        {
            var path = Path.Combine(root, "parity.TapPlan");
            new PlanCompiler().Save(draft, path);
            var plan = TestPlan.Load(path);
            replace(plan);
            var (verdict, record) = Execute(plan);
            var rows = record.Samples.Where(sample => sample.Channel == check.Metric.ChannelKey).ToArray();
            change?.Invoke(record);
            var run = SaveRecording(root, draft, record);

            // A refused bench check publishes no row, so a run that failed without a failing row was refused.
            Assert.Equal(expected.StartsWith("pass", StringComparison.Ordinal) ? Verdict.Pass : Verdict.Fail, verdict);
            var decided = rows.Select(row => Outcome(!(row.Value < row.LimitLow) && !(row.Value > row.LimitHigh), row.Value)).ToArray();
            if (verdict == Verdict.Fail && decided.All(outcome => outcome.StartsWith("pass", StringComparison.Ordinal))) decided = [Refused];
            foreach (var actual in new[] { Summary(decided), Summary(Preview(draft, run, check)), EvalFormulas(root) })
            {
                if (expected == FailedOrRefused) Assert.DoesNotContain("pass", actual, StringComparison.Ordinal);
                else Assert.Equal(expected, actual);
            }
        }
        finally { Directory.Delete(root, true); }
    }

    /// Runs one program and evaluates its recording with another one, or with a changed recording. Only the preview and the command are compared.
    private static void CompareRecording(ProgramDraft recorded, ProgramDraft draft, MetricNode check, Action<TestPlan> replace, string expected, Action<TestRunRecord>? change = null, string reason = "")
    {
        var root = AuthoringBuildSnapshotTests.Temp();
        try
        {
            var path = Path.Combine(root, "parity.TapPlan");
            new PlanCompiler().Save(recorded, path);
            var plan = TestPlan.Load(path);
            replace(plan);
            var record = Execute(plan).Run;
            change?.Invoke(record);
            var run = SaveRecording(root, draft, record);
            Assert.Equal(expected, Summary(Preview(draft, run, check)));
            Assert.Equal(expected, EvalFormulas(root, reason));
        }
        finally { Directory.Delete(root, true); }
    }

    private static (Verdict Verdict, TestRunRecord Run) Execute(TestPlan plan)
    {
        var run = new TestRunRecord { PlanId = "parity" };
        var recorder = new ProgressResultListener(null, run.Samples, run.Events, run.Steps, [], (_, _, _, _, _) => { }, (id, name) => name ?? id, plan, SystemClock.Instance);
        return (plan.Execute([recorder], []).Verdict, run);
    }

    /// Older recordings do not say which step or run a result came from.
    private static void ForgetSteps(TestRunRecord run)
    {
        foreach (var sample in run.Samples) (sample.ProducerStepId, sample.StepRunId, sample.LoopRunId) = (null, null, null);
        foreach (var mark in run.Events) (mark.ProducerStepId, mark.StepRunId, mark.LoopRunId) = (null, null, null);
    }

    private static void ForgetVerdicts(TestRunRecord run) => run.Steps.Clear();

    private static TestRunRecord SaveRecording(string root, ProgramDraft draft, List<StoredSample> samples)
        => SaveRecording(root, draft, new TestRunRecord { PlanId = "parity", Samples = samples });

    /// Leaves the workspace as an engineer would: the authoring source plus the run file copied from the Operator.
    private static TestRunRecord SaveRecording(string root, ProgramDraft draft, TestRunRecord run)
    {
        var path = Path.Combine(root, "recordings", "parity", "bench", "run.json");
        _ = Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, JsonSerializer.SerializeToUtf8Bytes(run, AppJsonContext.Default.TestRunRecord));
        File.WriteAllText(Path.Combine(root, "authoring.json"), """{"schemaVersion":2,"displayName":"Parity","plansDirectory":"."}""");
        new AuthoringDocumentStore(root).Save(AuthoringDocumentDto.FromDraft(draft));
        return RunDatasetCatalog.Load(path).Run;
    }

    private static string Outcome(bool passed, double value) => $"{(passed ? "pass" : "fail")} {value.ToString("G15", CultureInfo.InvariantCulture)}";

    /// The first failing repeat decides the run, so the others are left out.
    private static string Summary(string[] outcomes)
    {
        if (outcomes.Length == 0 || outcomes.Contains(Refused)) return Refused;
        var failed = Array.FindIndex(outcomes, outcome => outcome.StartsWith("fail", StringComparison.Ordinal));
        return failed < 0 ? string.Join(", ", outcomes) : outcomes.Length == 1 ? outcomes[0] : $"{outcomes[failed]} in repeat {failed + 1}";
    }

    private static string[] Preview(ProgramDraft draft, TestRunRecord run, MetricNode check)
        => [.. BoardPreviewBuilder.Build(draft, run).Where(tile => tile.NodeId == check.NodeId)
            .Select(tile => tile.Preview.Passed is { } passed ? Outcome(passed, tile.Preview.CannedValue) : Refused)];

    /// Reads the command's output. A calculated failure names its value; anything else is a refusal.
    private static string EvalFormulas(string root, string reason = "")
    {
        var (output, error) = (new StringWriter(), new StringWriter());
        if (AuthoringCli.Run(["--eval-formulas", root], output, error) == 0)
        {
            Assert.Equal(string.Empty, error.ToString());
            var results = Regex.Matches(output.ToString(), @"^ok parity .* check=(\S+)(.*)$", RegexOptions.Multiline)
                .Select(match => Outcome(true, double.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture)) + (match.Groups[2].Value.Contains("no verdict", StringComparison.Ordinal) ? " without a verdict" : string.Empty)).ToArray();
            Assert.NotEmpty(results); // Success without a result would hide a recording that was ignored.
            return Summary(results);
        }

        // A workspace that failed to load must not look like a refused formula.
        Assert.Contains(Path.Combine("bench", "run.json"), error.ToString(), StringComparison.Ordinal);
        Assert.Contains(reason, error.ToString(), StringComparison.Ordinal);
        var failure = Regex.Match(error.ToString(), @"'check' (?:is false|(\S+) is (?:above|below)).*?( in repeat )?(\d+)?(?: \(result (\d+) of \d+\))?\.\s*$", RegexOptions.Multiline);
        if (!failure.Success) return Refused;
        // In a repeat inside a repeat, the position among all results says which one failed.
        var position = failure.Groups[2].Success ? failure.Groups[2].Value + (failure.Groups[4].Success ? failure.Groups[4] : failure.Groups[3]).Value : string.Empty;
        return Outcome(false, failure.Groups[1].Success ? double.Parse(failure.Groups[1].Value, CultureInfo.InvariantCulture) : 0) + position;
    }

    private static RawStepNode Raw(ITestStep step)
    {
        var plan = new TestPlan();
        plan.Steps.Add(step);
        using var stream = new MemoryStream();
        plan.Save(stream);
        var xml = System.Xml.Linq.XDocument.Parse(System.Text.Encoding.UTF8.GetString(stream.ToArray()).TrimStart('\uFEFF')).Descendants("TestStep").First();
        return new RawStepNode(step.GetType().FullName!, xml.ToString()) { NodeId = step.Id };
    }

    private static MetricNode Read(string key) => new(new MetricDraft($"Read {key}", key, "timeseries", "V", null, null,
        new MeasureSource("DMM", AuthoringFunctionIds.BasicAcquireVoltage, new Dictionary<string, string> { ["SampleCount"] = "3", ["IntervalMs"] = "5" })));

    private static MetricNode Formula(string[] inputs, string formula, LimitSpec? limits)
        => new(new MetricDraft("Check", "check", "scalar", "V", limits, null, new ExpressionAlgorithm(inputs, formula)));

    private static MetricNode Filter(string output, string formula)
        => new(new MetricDraft("Filter", output, "timeseries", "V", null, null, new ExpressionAlgorithm(["V"], formula)));

    private static void ReplaceReading(ITestStepParent parent, Guid id, (string Key, string Samples) channel, string? shownAs = null)
        => ReplaceReading(parent, id, name =>
        {
            var script = new Script { Name = name, Channel = channel.Key, Samples = channel.Samples };
            if (shownAs is not null) _ = OpenTapMixinAttach.AttachPresentation(script, shownAs, "timeseries", "V");
            return script;
        });

    private static void ReplaceReading(ITestStepParent parent, Guid id, Func<string, ITestStep> create)
    {
        for (var index = 0; index < parent.ChildTestSteps.Count; index++)
        {
            var step = parent.ChildTestSteps[index];
            if (step.Id != id) { ReplaceReading(step, id, create); continue; }
            parent.ChildTestSteps[index] = create(step.Name);
            parent.ChildTestSteps[index].Id = id;
        }
    }

    /// Publishes samples written as 'channel value' or 'channel value time'.
    private sealed class Rows : TestStep
    {
        public string Samples { get; set; } = string.Empty;

        public override void Run()
        {
            foreach (var row in Samples.Split(", ").Select(row => row.Split(' ')))
            {
                var value = double.Parse(row[1], CultureInfo.InvariantCulture);
                if (row.Length > 2) Results.Publish("Sample", ["Channel", "Value", "ElapsedMs"], row[0], value, double.Parse(row[2], CultureInfo.InvariantCulture));
                else Results.Publish("Sample", ["Channel", "Value"], row[0], value);
            }

            UpgradeVerdict(Verdict.Pass);
        }
    }

    /// Publishes a sample of the channel, and another row of this kind.
    private sealed class OtherRows : TestStep
    {
        public string Channel { get; set; } = string.Empty;
        public string Kind { get; set; } = string.Empty;
        public double? Sample { get; set; }
        public double Other { get; set; }

        public override void Run()
        {
            if (Sample is { } sample) Results.Publish("Sample", ["Channel", "Value"], Channel, sample);
            if (Kind == "unnamed") Results.Publish("Sample", ["Value"], Other);
            else if (Kind == "scalar") Results.Publish("Scalar", ["Name", "Value"], Channel, Other);
            else if (Kind == "sample") Results.Publish("Sample", ["Channel", "Value"], Channel, Other);
            else Results.Publish(Kind == "capture" ? "Capture" : "Sample", ["Channel", "Value"], Kind == "capture" ? Channel : string.Empty, Other);
            UpgradeVerdict(Verdict.Pass);
        }
    }

    /// Publishes scripted samples 5 ms apart, or at 'value@ms'. '|' separates repeats, 'no-clock' leaves out the elapsed time and 'event' records only an event.
    private sealed class Script : TestStep
    {
        public string Channel { get; set; } = string.Empty;
        public string Samples { get; set; } = string.Empty;
        private int _runs;

        public override void Run()
        {
            var tokens = Samples.Split('|')[_runs++].Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (tokens is ["event"])
            {
                Results.Publish("Event", ["Name", "ElapsedMs"], "mark", 0d);
                tokens = [];
            }

            var samples = tokens.Where(token => token != "no-clock").Select(token => token.Split('@').Select(part => double.Parse(part, CultureInfo.InvariantCulture)).ToArray()).ToArray();
            for (var i = 0; i < samples.Length; i++)
            {
                if (samples.Length == tokens.Length) Results.Publish("Sample", ["Channel", "Value", "ElapsedMs"], Channel, samples[i][0], samples[i].Length > 1 ? samples[i][1] : i * 5d);
                else Results.Publish("Sample", ["Channel", "Value"], Channel, samples[i][0]);
            }

            UpgradeVerdict(Verdict.Pass);
        }
    }
}
