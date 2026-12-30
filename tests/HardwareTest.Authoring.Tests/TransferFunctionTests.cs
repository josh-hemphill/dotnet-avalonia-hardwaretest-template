using System.Globalization;
using System.Text.Json;
using HardwareTest.Authoring;
using HardwareTest.Core.Runs;
using HardwareTest.OpenTap.Host;
using HardwareTest.OpenTap.Plugins.Basic;
using OpenTap;
using Xunit;

namespace HardwareTest.Authoring.Tests;

[Collection("AuthoringOpenTap")]
public sealed class TransferFunctionTests
{
    private const double AbsEpsilon = 1e-9;
    private const double RelEpsilon = 1e-6;

    [Fact]
    public void Filter_impulse_matches_checked_in_biquad_golden()
    {
        var golden = ReadVectorGolden("biquad.impulse.json");
        var actual = TransferFunctionFilter.Filter(golden.Numerator, golden.Denominator, golden.Input);
        AssertVectors(golden.Output, actual);
    }

    [Fact]
    public void FiltFilt_matches_checked_in_odd_pad_vector()
    {
        var golden = ReadVectorGolden("filtfilt.odd-pad.json");
        var actual = TransferFunctionFilter.FiltFilt(golden.Numerator, golden.Denominator, golden.Input);
        AssertVectors(golden.Output, actual);
    }

    [Fact]
    public void TimeBase_maps_null_elapsed_to_nan_without_dropping_rows()
    {
        StoredSample[] series =
        [
            new() { Channel = "VDC", Value = 1, ElapsedMs = 0 },
            new() { Channel = "VDC", Value = 2, ElapsedMs = null },
            new() { Channel = "VDC", Value = 3, ElapsedMs = 10 },
        ];
        var elapsed = TransferFunctionTimeBase.ElapsedMs(series);
        var values = TransferFunctionTimeBase.Values(series);
        Assert.Equal(3, elapsed.Count);
        Assert.Equal(3, values.Count);
        Assert.Equal(0, elapsed[0]);
        Assert.True(double.IsNaN(elapsed[1]));
        Assert.Equal(10, elapsed[2]);
        Assert.Equal([1d, 2d, 3d], values);
    }

    [Fact]
    public void RequireUniform_fails_empty_and_single_sample()
    {
        var empty = Assert.Throws<InvalidOperationException>(
            () => TransferFunctionGrid.RequireUniform([], 0.005));
        Assert.Contains("TF_GRID", empty.Message, StringComparison.Ordinal);
        var single = Assert.Throws<InvalidOperationException>(
            () => TransferFunctionGrid.RequireUniform([0], 0.005));
        Assert.Contains("TF_GRID", single.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void RequireUniform_fails_irregular_dt_distinct_from_ts_mismatch()
    {
        var irregular = Assert.Throws<InvalidOperationException>(
            () => TransferFunctionGrid.RequireUniform([0, 5, 20], 0.01));
        Assert.Contains("irregular", irregular.Message, StringComparison.OrdinalIgnoreCase);
        var mismatch = Assert.Throws<InvalidOperationException>(
            () => TransferFunctionGrid.RequireUniform([0, 10, 20], 0.005));
        Assert.Contains("TsSeconds", mismatch.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void RequireUniform_fails_nan_elapsed()
    {
        var ex = Assert.Throws<InvalidOperationException>(
            () => TransferFunctionGrid.RequireUniform([0, double.NaN, 10], 0.005));
        Assert.Contains("NaN", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void ApplyToSeries_missing_elapsed_keeps_length_and_fails_uniform()
    {
        var step = new ApplyTransferFunctionStep
        {
            Numerator = [0.5, 0.5],
            Denominator = [1],
            TsSeconds = 0.005,
            Method = "filter",
        };
        var ex = Assert.Throws<InvalidOperationException>(
            () => step.ApplyToSeries([1, 2, 3], [double.NaN, double.NaN, double.NaN]));
        Assert.Contains("TF_GRID", ex.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("filter")]
    [InlineData("filtfilt")]
    public void ApplyToSeries_refuses_a_filter_that_grows_without_end(string method)
    {
        var step = new ApplyTransferFunctionStep { Numerator = [1], Denominator = [1, -10], TsSeconds = 0.005, Method = method };
        double[] values = [.. Enumerable.Repeat(1.0, 400)], elapsed = [.. Enumerable.Range(0, 400).Select(index => index * 5.0)];
        var ex = Assert.Throws<InvalidOperationException>(() => step.ApplyToSeries(values, elapsed));
        Assert.Contains("TF_OUTPUT", ex.Message, StringComparison.Ordinal);
        // Preview and --eval-formulas refuse it before it reaches a station.
        var preview = Assert.Throws<AuthoringWorkspaceException>(() => TransferFunctionEval.ApplyWithSynthesizedClock(
            new("VDC", [1], [1, -10], 0.005, method), values, "VDC.filt"));
        Assert.Equal(ex.Message, preview.Message);
        string[] titles = [.. new[] { "TF_INPUT", "TF_OUTPUT", "TF_ELSE" }.Select(AuthoringIssuePresentation.Headline)];
        Assert.Equal(3, titles.Distinct().Count());
    }

    [Fact]
    public void ApplyToSeries_mixed_null_elapsed_fails_uniform()
    {
        var step = new ApplyTransferFunctionStep
        {
            Numerator = [1],
            Denominator = [1],
            TsSeconds = 0.005,
        };
        var elapsed = TransferFunctionTimeBase.ElapsedMs(
        [
            new StoredSample { Value = 1, ElapsedMs = 0 },
            new StoredSample { Value = 2, ElapsedMs = null },
            new StoredSample { Value = 3, ElapsedMs = 10 },
        ]);
        Assert.Equal(3, elapsed.Count);
        var ex = Assert.Throws<InvalidOperationException>(
            () => step.ApplyToSeries([1, 2, 3], elapsed));
        Assert.Contains("TF_GRID", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void ApplyTransferFunctionStep_exposes_public_IResultSink_for_auto_wire()
    {
        var step = new ApplyTransferFunctionStep();
        var sinks = TypeData.GetTypeData(step).GetMembers()
            .Where(member => member.TypeDescriptor.DescendsTo(TypeData.FromType(typeof(IResultSink))))
            .Select(member => member.GetValue(step))
            .OfType<IResultSink>()
            .ToArray();
        Assert.NotEmpty(sinks);
        Assert.Same(step.SampleCapture, Assert.Single(sinks));
    }

    [Fact]
    public void Execute_sibling_sample_passes_identity_filter()
    {
        var tf = new ApplyTransferFunctionStep
        {
            InputChannel = "VDC",
            Channel = "VDC.filt",
            Numerator = [1],
            Denominator = [1],
            TsSeconds = 0.005,
            Method = "filter",
        };
        var listener = new CollectingSampleListener();
        var plan = PlanWith(
            new PublishSampleSeriesStep
            {
                Values = [1, 0.5, 0.25],
                ElapsedMs = [0, 5, 10],
            },
            tf);
        var run = plan.Execute([listener], []);
        Assert.Equal(Verdict.Pass, run.Verdict);
        Assert.Equal(Verdict.Pass, tf.Verdict);
        var output = listener.RowsFor("VDC.filt");
        Assert.Equal(3, output.Count);
        Assert.Equal(1, output[0].Value);
        Assert.Equal(0.5, output[1].Value);
        Assert.Equal(0.25, output[2].Value);
        Assert.Equal(0, output[0].ElapsedMs);
        Assert.Equal(5, output[1].ElapsedMs);
        Assert.Equal(10, output[2].ElapsedMs);
    }

    [Fact]
    public void Execute_missing_elapsed_fails()
    {
        var tf = new ApplyTransferFunctionStep
        {
            InputChannel = "VDC",
            Channel = "VDC.filt",
            Numerator = [1],
            Denominator = [1],
            TsSeconds = 0.005,
        };
        var plan = PlanWith(
            new PublishSampleSeriesStep
            {
                Values = [1, 2, 3],
                IncludeElapsedColumn = false,
            },
            tf);
        var run = plan.Execute();
        Assert.Equal(Verdict.Fail, run.Verdict);
        Assert.Equal(Verdict.Fail, tf.Verdict);
    }

    [Fact]
    public void Execute_irregular_grid_fails()
    {
        var tf = new ApplyTransferFunctionStep
        {
            InputChannel = "VDC",
            Channel = "VDC.filt",
            Numerator = [1],
            Denominator = [1],
            TsSeconds = 0.005,
        };
        var plan = PlanWith(
            new PublishSampleSeriesStep
            {
                Values = [1, 2, 3],
                ElapsedMs = [0, 5, 20],
            },
            tf);
        var run = plan.Execute();
        Assert.Equal(Verdict.Fail, run.Verdict);
        Assert.Equal(Verdict.Fail, tf.Verdict);
    }

    [Fact]
    public void Execute_mixed_case_method_fails()
    {
        var tf = new ApplyTransferFunctionStep
        {
            InputChannel = "VDC",
            Channel = "VDC.filt",
            Numerator = [1],
            Denominator = [1],
            TsSeconds = 0.005,
            Method = "FILTFILT",
        };
        var plan = PlanWith(
            new PublishSampleSeriesStep
            {
                Values = [1, 0.5, 0.25],
                ElapsedMs = [0, 5, 10],
            },
            tf);
        var run = plan.Execute();
        Assert.Equal(Verdict.Fail, run.Verdict);
        Assert.Equal(Verdict.Fail, tf.Verdict);
    }

    [Fact]
    public void Import_valid_model_maps_output_channel_key()
    {
        var imported = TfModelImporter.Load(Path.Combine(FixtureRoot(), "model.valid.json"));
        Assert.Equal("VDC.filt", imported.OutputChannelKey);
        Assert.Equal("VDC", imported.Algorithm.InputChannelKey);
        Assert.Equal([0.5, 0.5], imported.Algorithm.Numerator);
        Assert.Equal([1d], imported.Algorithm.Denominator);
        Assert.Equal(0.005, imported.Algorithm.TsSeconds);
        Assert.Equal("filter", imported.Algorithm.Method);
        var metric = new MetricDraft(
            "Transfer Function",
            imported.OutputChannelKey,
            PresentationRoles.Timeseries,
            "V",
            null,
            null,
            imported.Algorithm);
        Assert.Equal("VDC.filt", metric.ChannelKey);
    }

    [Theory]
    [InlineData("{\"schemaVersion\":1,\"tsSeconds\":0,\"numerator\":[1],\"denominator\":[1],\"method\":\"filter\",\"timeBase\":\"elapsedMs\",\"inputChannelKey\":\"VDC\",\"outputChannelKey\":\"VDC.filt\",\"initialConditions\":\"zero\"}")]
    [InlineData("{\"schemaVersion\":1,\"numerator\":[1],\"denominator\":[1],\"method\":\"filter\",\"timeBase\":\"elapsedMs\",\"inputChannelKey\":\"VDC\",\"outputChannelKey\":\"VDC.filt\",\"initialConditions\":\"zero\"}")]
    [InlineData("{\"schemaVersion\":1,\"tsSeconds\":0.005,\"numerator\":[],\"denominator\":[1],\"method\":\"filter\",\"timeBase\":\"elapsedMs\",\"inputChannelKey\":\"VDC\",\"outputChannelKey\":\"VDC.filt\",\"initialConditions\":\"zero\"}")]
    [InlineData("{\"schemaVersion\":1,\"tsSeconds\":0.005,\"numerator\":[1],\"denominator\":[],\"method\":\"filter\",\"timeBase\":\"elapsedMs\",\"inputChannelKey\":\"VDC\",\"outputChannelKey\":\"VDC.filt\",\"initialConditions\":\"zero\"}")]
    [InlineData("{\"schemaVersion\":1,\"tsSeconds\":0.005,\"numerator\":[1],\"denominator\":[1],\"method\":\"filter\",\"timeBase\":\"elapsedMs\",\"inputChannelKey\":\"VDC\",\"outputChannelKey\":\"VDC.filt\",\"initialConditions\":\"zero\",\"extra\":1}")]
    [InlineData("{\"schemaVersion\":1,\"tsSeconds\":0.005,\"numerator\":[1],\"denominator\":[1],\"method\":\"filter\",\"timeBase\":\"elapsedMs\",\"inputChannelKey\":\"VDC\",\"outputChannelKey\":\"VDC.filt\",\"initialConditions\":\"zi\"}")]
    [InlineData("{\"schemaVersion\":1,\"tsSeconds\":0.005,\"numerator\":[1],\"denominator\":[1],\"method\":\"filter\",\"timeBase\":\"index\",\"inputChannelKey\":\"VDC\",\"outputChannelKey\":\"VDC.filt\",\"initialConditions\":\"zero\"}")]
    [InlineData("{\"schemaVersion\":1,\"tsSeconds\":0.005,\"numerator\":[1],\"denominator\":[1],\"method\":\"filter\",\"timeBase\":\"timestamp\",\"inputChannelKey\":\"VDC\",\"outputChannelKey\":\"VDC.filt\",\"initialConditions\":\"zero\"}")]
    [InlineData("{\"schemaVersion\":1,\"tsSeconds\":0.005,\"numerator\":[1],\"denominator\":[1],\"method\":\"filter\",\"inputChannelKey\":\"VDC\",\"outputChannelKey\":\"VDC.filt\",\"initialConditions\":\"zero\"}")]
    [InlineData("{\"schemaVersion\":1,\"tsSeconds\":0.005,\"numerator\":[1],\"denominator\":[1],\"timeBase\":\"elapsedMs\",\"inputChannelKey\":\"VDC\",\"outputChannelKey\":\"VDC.filt\",\"initialConditions\":\"zero\"}")]
    [InlineData("{\"tsSeconds\":0.005,\"numerator\":[1],\"denominator\":[1],\"method\":\"filter\",\"timeBase\":\"elapsedMs\",\"inputChannelKey\":\"VDC\",\"outputChannelKey\":\"VDC.filt\",\"initialConditions\":\"zero\"}")]
    [InlineData("{\"schemaVersion\":2,\"tsSeconds\":0.005,\"numerator\":[1],\"denominator\":[1],\"method\":\"filter\",\"timeBase\":\"elapsedMs\",\"inputChannelKey\":\"VDC\",\"outputChannelKey\":\"VDC.filt\",\"initialConditions\":\"zero\"}")]
    [InlineData("{\"schemaVersion\":1,\"tsSeconds\":0.005,\"numerator\":[1],\"denominator\":[0],\"method\":\"filter\",\"timeBase\":\"elapsedMs\",\"inputChannelKey\":\"VDC\",\"outputChannelKey\":\"VDC.filt\",\"initialConditions\":\"zero\"}")]
    [InlineData("{\"schemaVersion\":1,\"tsSeconds\":0.005,\"numerator\":[1],\"denominator\":[1],\"method\":\"Filter\",\"timeBase\":\"elapsedMs\",\"inputChannelKey\":\"VDC\",\"outputChannelKey\":\"VDC.filt\",\"initialConditions\":\"zero\"}")]
    public void Import_fail_closed_on_illegal_documents(string json)
    {
        var path = Path.Combine(NewTempDir(), "bad.tf.json");
        File.WriteAllText(path, json);
        var ex = Assert.Throws<AuthoringWorkspaceException>(() => TfModelImporter.Load(path));
        Assert.True(
            ex.Message.Contains(AuthoringCompileCodes.TfImport, StringComparison.Ordinal)
            || ex.Message.Contains(AuthoringCompileCodes.TfDenLeadingZero, StringComparison.Ordinal),
            ex.Message);
    }

    [Fact]
    public void Lower_filter_with_leading_zero_denominator_fails()
    {
        var ex = Assert.Throws<AuthoringWorkspaceException>(
            () => FormulaLowerer.Lower(new ExpressionAlgorithm(["VDC"], "filter([1],[0],VDC)"), null));
        Assert.Contains(AuthoringCompileCodes.TfDenLeadingZero, ex.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(
            $"{AuthoringCompileCodes.TfDenLeadingZero}: {AuthoringCompileCodes.TfDenLeadingZero}",
            ex.Message,
            StringComparison.Ordinal);
    }

    [Fact]
    public void Lower_filter_uses_bound_series_median_dt()
    {
        var series = new Dictionary<string, IReadOnlyList<StoredSample>>(StringComparer.OrdinalIgnoreCase)
        {
            ["VDC"] =
            [
                new StoredSample { Channel = "VDC", Value = 1, ElapsedMs = 0 },
                new StoredSample { Channel = "VDC", Value = 2, ElapsedMs = 10 },
                new StoredSample { Channel = "VDC", Value = 3, ElapsedMs = 20 },
            ],
        };
        var tf = Assert.IsType<TransferFunctionAlgorithm>(
            FormulaLowerer.Lower(new ExpressionAlgorithm(["VDC"], "filter([1],[1],VDC)"), null, series));
        Assert.Equal(0.01, tf.TsSeconds, 9);

        var draft = TfDraft(new ExpressionAlgorithm(["VDC"], "filter([1],[1],VDC)"));
        var run = new TestRunRecord { PlanId = "tf", Samples = [.. series["VDC"]] };
        // The saved filter would run at 5 ms, so only exploration may use this recording.
        Assert.Contains(AuthoringCompileCodes.TfGrid, Assert.Throws<AuthoringWorkspaceException>(() => FormulaDatasetEval.EvaluateProgram(draft, run)).Message, StringComparison.Ordinal);
        draft.AuthoringState.FormulaIntent[draft.Measure.OfType<MetricNode>().Last().NodeId] = FormulaDeploymentIntent.Explore;
        var results = FormulaDatasetEval.EvaluateProgram(draft, run);
        Assert.Equal(3, results.Count);
        Assert.Equal(0, results[0].ElapsedMs);
        Assert.Equal(10, results[1].ElapsedMs);
    }

    [Fact]
    public void Catalog_keeps_identity_check_and_apply_transfer_function()
    {
        Assert.True(AuthoringFunctionCatalog.TryGet(AuthoringFunctionIds.BasicIdentityCheck, out var identity));
        Assert.Equal(nameof(IdentityCheckStep), identity.TypeName);
        Assert.True(AuthoringFunctionCatalog.TryGet(AuthoringFunctionIds.BasicApplyTransferFunction, out var tf));
        Assert.Equal(nameof(ApplyTransferFunctionStep), tf.TypeName);
    }

    [Fact]
    public void Lower_filter_and_filtfilt_become_transfer_function_algorithms()
    {
        var filter = Assert.IsType<TransferFunctionAlgorithm>(
            FormulaLowerer.Lower(new ExpressionAlgorithm(["VDC"], "filter([0.5 0.5],[1],VDC)"), null));
        Assert.Equal("VDC", filter.InputChannelKey);
        Assert.Equal([0.5, 0.5], filter.Numerator);
        Assert.Equal([1d], filter.Denominator);
        Assert.Equal("filter", filter.Method);
        Assert.Equal(FormulaLowerer.DefaultTsSeconds, filter.TsSeconds);

        var filtfilt = Assert.IsType<TransferFunctionAlgorithm>(
            FormulaLowerer.Lower(new ExpressionAlgorithm(["VDC"], "filtfilt([0.5 0.5],[1],VDC)"), null));
        Assert.Equal("filtfilt", filtfilt.Method);
    }

    [Theory]
    [InlineData("mean(filter([1],[1],VDC))")]
    [InlineData("filter([1],[1],VDC)+1")]
    public void Nested_filter_fails_lower_not_expressions(string source)
    {
        var ex = Assert.Throws<AuthoringWorkspaceException>(
            () => FormulaLowerer.Lower(new ExpressionAlgorithm(["VDC"], source), new LimitSpec(null, null, 1.2)));
        Assert.Contains(AuthoringCompileCodes.FormulaNoLower, ex.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("Expressions", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Preview_without_dataset_synthesizes_elapsed_clock()
    {
        var metric = new MetricDraft(
            "Filter",
            "VDC.filt",
            PresentationRoles.Timeseries,
            "V",
            null,
            null,
            new TransferFunctionAlgorithm("VDC", [1], [1], 0.005, "filter"));
        var preview = MetricPreviewBuilder.From(metric);
        Assert.NotEmpty(preview.CannedSamples);
        Assert.False(string.Equals(preview.Note, "TF_GRID", StringComparison.Ordinal));
        Assert.DoesNotContain("TF_GRID", preview.Note ?? string.Empty, StringComparison.Ordinal);
        Assert.DoesNotContain("Recording samples", preview.Note ?? string.Empty, StringComparison.Ordinal);
        Assert.All(preview.CannedSamples, value => Assert.False(double.IsNaN(value)));
    }

    [Fact]
    public void Preview_with_bound_recording_missing_series_fails_closed()
    {
        var metric = new MetricDraft(
            "Filter",
            "VDC.filt",
            PresentationRoles.Timeseries,
            "V",
            null,
            null,
            new TransferFunctionAlgorithm("VDC", [1], [1], 0.005, "filter"));
        var recorded = new Dictionary<string, IReadOnlyList<StoredSample>>(StringComparer.OrdinalIgnoreCase)
        {
            ["other"] = [new StoredSample { Channel = "other", MetricKey = "other", Value = 1, ElapsedMs = 0 }],
        };
        var preview = MetricPreviewBuilder.From(metric, null, recorded);
        Assert.Empty(preview.CannedSamples);
        Assert.Contains(AuthoringCompileCodes.FormulaEval, preview.Note, StringComparison.Ordinal);
        Assert.Contains("VDC", preview.Note, StringComparison.Ordinal);
        Assert.DoesNotContain("Recording samples", preview.Note ?? string.Empty, StringComparison.Ordinal);

        var empty = MetricPreviewBuilder.From(
            metric,
            null,
            new Dictionary<string, IReadOnlyList<StoredSample>>(StringComparer.OrdinalIgnoreCase)
            {
                ["VDC"] = [],
            });
        Assert.Empty(empty.CannedSamples);
        Assert.Contains(AuthoringCompileCodes.FormulaEval, empty.Note, StringComparison.Ordinal);
        Assert.DoesNotContain("Recording samples", empty.Note ?? string.Empty, StringComparison.Ordinal);
    }

    [Fact]
    public void Preview_bound_filter_formula_surfaces_leading_zero_denominator()
    {
        var metric = new MetricDraft(
            "Filter",
            "VDC.filt",
            PresentationRoles.Timeseries,
            "V",
            null,
            null,
            new ExpressionAlgorithm(["VDC"], "filter([1],[0],VDC)"));
        var recorded = new Dictionary<string, IReadOnlyList<StoredSample>>(StringComparer.OrdinalIgnoreCase)
        {
            ["VDC"] =
            [
                new StoredSample { Channel = "VDC", MetricKey = "VDC", Value = 1, ElapsedMs = 0 },
                new StoredSample { Channel = "VDC", MetricKey = "VDC", Value = 2, ElapsedMs = 5 },
            ],
        };
        var preview = MetricPreviewBuilder.From(metric, null, recorded);
        Assert.Empty(preview.CannedSamples);
        Assert.Contains(AuthoringCompileCodes.TfDenLeadingZero, preview.Note, StringComparison.Ordinal);
        Assert.DoesNotContain("Recording samples", preview.Note ?? string.Empty, StringComparison.Ordinal);
    }

    [Fact]
    public void Eval_leading_zero_denominator_keeps_den_code()
    {
        var tf = new TransferFunctionAlgorithm("VDC", [1], [0], 0.005, "filter");
        var input = new StoredSample[]
        {
            new() { Channel = "VDC", Value = 1, ElapsedMs = 0 },
            new() { Channel = "VDC", Value = 2, ElapsedMs = 5 },
        };
        var ex = Assert.Throws<AuthoringWorkspaceException>(
            () => TransferFunctionEval.Apply(tf, input, "VDC.filt"));
        Assert.Contains(AuthoringCompileCodes.TfDenLeadingZero, ex.Message, StringComparison.Ordinal);
        Assert.DoesNotContain($"{AuthoringCompileCodes.TfGrid}:", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Preview_and_eval_fail_when_elapsed_is_missing()
    {
        var tf = new TransferFunctionAlgorithm("VDC", [0.5, 0.5], [1], 0.005, "filter");
        var metric = new MetricDraft("Filter", "VDC.filt", PresentationRoles.Timeseries, "V", null, null, tf);
        var recorded = new Dictionary<string, IReadOnlyList<StoredSample>>(StringComparer.OrdinalIgnoreCase)
        {
            ["VDC"] =
            [
                new StoredSample { Channel = "VDC", MetricKey = "VDC", Value = 1 },
                new StoredSample { Channel = "VDC", MetricKey = "VDC", Value = 2 },
            ],
        };
        var preview = MetricPreviewBuilder.From(metric, null, recorded);
        Assert.Empty(preview.CannedSamples);
        Assert.Contains(AuthoringCompileCodes.TfGrid, preview.Note, StringComparison.Ordinal);

        var mixed = new Dictionary<string, IReadOnlyList<StoredSample>>(StringComparer.OrdinalIgnoreCase)
        {
            ["VDC"] =
            [
                new StoredSample { Channel = "VDC", MetricKey = "VDC", Value = 1, ElapsedMs = 0 },
                new StoredSample { Channel = "VDC", MetricKey = "VDC", Value = 2, ElapsedMs = null },
            ],
        };
        Assert.Equal(2, TransferFunctionTimeBase.ElapsedMs(mixed["VDC"]).Count);
        var mixedPreview = MetricPreviewBuilder.From(metric, null, mixed);
        Assert.Empty(mixedPreview.CannedSamples);
        Assert.Contains(AuthoringCompileCodes.TfGrid, mixedPreview.Note, StringComparison.Ordinal);

        var draft = TfDraft(tf);
        var run = new TestRunRecord
        {
            PlanId = "tf",
            Samples = [.. recorded["VDC"]],
        };
        var eval = Assert.Throws<AuthoringWorkspaceException>(() => FormulaDatasetEval.EvaluateProgram(draft, run));
        Assert.Contains(AuthoringCompileCodes.TfGrid, eval.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Evaluate_program_applies_leaky_integrator_on_elapsed_recording()
    {
        var dataset = RunDatasetCatalog.Load(Path.Combine(FixtureRoot(), "vdc-elapsed", "run.json"));
        var tf = new TransferFunctionAlgorithm("VDC", [1], [1, -0.5], 0.005, "filter");
        var results = FormulaDatasetEval.EvaluateProgram(TfDraft(tf), dataset.Run);
        Assert.Equal(8, results.Count);
        Assert.Equal(1, results[0].Value);
        Assert.Equal(0.5, results[1].Value);
        Assert.Equal(0.25, results[2].Value);
        Assert.Equal(0, results[0].ElapsedMs);
        Assert.Equal(5, results[1].ElapsedMs);
        Assert.Equal("VDC.filt", results[0].EffectiveMetricKey);
    }

    private static TestPlan PlanWith(params ITestStep[] steps)
    {
        var plan = new TestPlan();
        foreach (var step in steps)
        {
            plan.ChildTestSteps.Add(step);
        }

        return plan;
    }

    private sealed class PublishSampleSeriesStep : TestStep
    {
        public string Channel { get; set; } = "VDC";

        public double[] Values { get; set; } = [];

        public double[] ElapsedMs { get; set; } = [];

        public bool IncludeElapsedColumn { get; set; } = true;

        public override void Run()
        {
            for (var i = 0; i < Values.Length; i++)
            {
                if (IncludeElapsedColumn)
                {
                    var elapsed = i < ElapsedMs.Length ? ElapsedMs[i] : double.NaN;
                    Results.Publish(
                        "Sample",
                        ["Channel", "Index", "Value", "LimitLow", "LimitHigh", "ElapsedMs"],
                        Channel,
                        i,
                        Values[i],
                        double.NaN,
                        double.NaN,
                        elapsed);
                }
                else
                {
                    Results.Publish(
                        "Sample",
                        ["Channel", "Index", "Value", "LimitLow", "LimitHigh"],
                        Channel,
                        i,
                        Values[i],
                        double.NaN,
                        double.NaN);
                }
            }

            UpgradeVerdict(Verdict.Pass);
        }
    }

    private sealed class CollectingSampleListener : ResultListener
    {
        private readonly object _sync = new();
        private readonly List<(string Channel, double Value, double ElapsedMs)> _rows = [];

        public override void OnResultPublished(Guid stepRunId, ResultTable result)
        {
            if (result is null || !string.Equals(result.Name, "Sample", StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            var channelCol = result.Columns.FirstOrDefault(c => c.Name == "Channel");
            var valueCol = result.Columns.FirstOrDefault(c => c.Name == "Value");
            var elapsedCol = result.Columns.FirstOrDefault(c => c.Name == "ElapsedMs");
            if (valueCol is null)
            {
                return;
            }

            lock (_sync)
            {
                for (var i = 0; i < valueCol.Data.Length; i++)
                {
                    _rows.Add((
                        channelCol is null
                            ? string.Empty
                            : Convert.ToString(channelCol.Data.GetValue(i)) ?? string.Empty,
                        Convert.ToDouble(valueCol.Data.GetValue(i)),
                        elapsedCol is null ? double.NaN : Convert.ToDouble(elapsedCol.Data.GetValue(i))));
                }
            }
        }

        public IReadOnlyList<(string Channel, double Value, double ElapsedMs)> RowsFor(string channel)
        {
            lock (_sync)
            {
                return _rows
                    .Where(row => string.Equals(row.Channel, channel, StringComparison.OrdinalIgnoreCase))
                    .ToArray();
            }
        }
    }

    private static ProgramDraft TfDraft(MetricSource source)
        => new(
            "tf",
            new ProgramSidecar { DisplayName = "tf" },
            [],
            [],
            [
                new MetricNode(new MetricDraft("Acquire", "VDC", PresentationRoles.Timeseries, "V", null, null,
                    new MeasureSource("DMM", AuthoringFunctionIds.BasicAcquireVoltage, new Dictionary<string, string> { ["SampleCount"] = "8", ["IntervalMs"] = "5" }))),
                new MetricNode(new MetricDraft(
                    "Filter",
                    "VDC.filt",
                    PresentationRoles.Timeseries,
                    "V",
                    null,
                    null,
                    source)),
            ],
            new CleanupPolicy(false, "DMM"));

    private static (double[] Numerator, double[] Denominator, double[] Input, double[] Output) ReadVectorGolden(
        string fileName)
    {
        using var document = JsonDocument.Parse(File.ReadAllText(Path.Combine(FixtureRoot(), fileName)));
        return (
            ReadArray(document.RootElement.GetProperty("numerator")),
            ReadArray(document.RootElement.GetProperty("denominator")),
            ReadArray(document.RootElement.GetProperty("input")),
            ReadArray(document.RootElement.GetProperty("output")));
    }

    private static double[] ReadArray(JsonElement element)
        => [.. element.EnumerateArray().Select(item => item.GetDouble())];

    private static void AssertVectors(IReadOnlyList<double> expected, IReadOnlyList<double> actual)
    {
        Assert.Equal(expected.Count, actual.Count);
        for (var i = 0; i < expected.Count; i++)
        {
            var scale = Math.Max(1, Math.Abs(expected[i]));
            Assert.True(
                Math.Abs(expected[i] - actual[i]) <= Math.Max(AbsEpsilon, RelEpsilon * scale),
                $"index {i}: expected {expected[i].ToString(CultureInfo.InvariantCulture)} actual {actual[i].ToString(CultureInfo.InvariantCulture)}");
        }
    }

    private static string FixtureRoot()
        => Path.Combine(FindRepoRoot(), "tests", "fixtures", "authoring", "tf");

    private static string NewTempDir()
    {
        var dir = Path.Combine(Path.GetTempPath(), "ht-tf-" + Guid.NewGuid().ToString("N"));
        _ = Directory.CreateDirectory(dir);
        return dir;
    }

    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            if (dir.EnumerateFiles("dirs.proj").Any())
            {
                return dir.FullName;
            }

            dir = dir.Parent;
        }

        throw new InvalidOperationException(
            $"Could not locate dirs.proj above '{AppContext.BaseDirectory}'.");
    }
}
