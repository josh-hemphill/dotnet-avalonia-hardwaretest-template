using HardwareTest.Core.Runs;
using HardwareTest.OpenTap.Plugins.Basic;

namespace HardwareTest.Authoring;

public sealed record BoardPreviewTile(Guid NodeId, string Title, string Scope, MetricPreview Preview,
    AuthoringPreviewChrome Chrome)
{
    /// What a formula or filter gave, with the repeat it was calculated for. Empty for measured channels and refusals.
    public IReadOnlyList<StoredSample> Calculated { get; init; } = [];

    /// Why a calculated value gets no verdict, although it can be shown.
    public string? Withheld { get; init; }

    /// The limits that the samples it was calculated from were recorded with.
    public (double? Low, double? High) RecordedLimits { get; init; }
}

/// Evaluates preceding dependency chains; each producer execution owns its own sample input.
public static partial class BoardPreviewBuilder
{
    public static IReadOnlyList<BoardPreviewTile> Build(ProgramDraft? program, TestRunRecord? recording = null)
    {
        if (program is null) return [];
        program = WithImportedFilters(program);
        var explored = AuthoringFormulaDeployment.ExcludedNodes(program).ToHashSet();
        if (explored.Count == 0) return new Evaluation(program, recording).Run();
        // An exploration formula reads the whole draft. Every other step reads only what saving keeps, so that it gets the answer of the bench.
        var saved = new Evaluation(AuthoringFormulaDeployment.Project(program), recording).Run().ToLookup(tile => tile.NodeId);
        return [.. new Evaluation(program, recording).Run().GroupBy(tile => tile.NodeId).SelectMany(node => explored.Contains(node.Key) ? node : saved[node.Key])];
    }

    private static string Describe(StoredSample sample, bool example)
        => example ? $"Example · publisher channel {sample.Channel}" : $"Recording · publisher channel {sample.Channel} · producer {sample.ProducerStepId?.ToString() ?? "unknown"} · execution {sample.StepRunId?.ToString() ?? "unknown"} · loop execution {sample.LoopRunId?.ToString() ?? "none/unknown"} · iteration {sample.IterationIndex?.ToString() ?? "none/unknown"}";

    private static IReadOnlyList<string> Inputs(MetricDraft metric) => PlanCompiler.AuthoringInputChannels(metric.Source);

    /// A filter joins the timed publishers before it in its sequence into one grid. Any other calculation needs one publisher for each channel.
    private static bool CombinesPublishers(MetricDraft metric)
        => metric.Source switch
        {
            TransferFunctionAlgorithm => true,
            ExpressionAlgorithm => RecipeOf(metric) == FormulaRecipe.TransferFunction,
            _ => PlanCompiler.PreviewStep(metric) is ApplyTransferFunctionStep,
        };

    private static FormulaRecipe? RecipeOf(MetricDraft metric)
        => metric.Source is ExpressionAlgorithm expression ? FormulaLowerer.RecipeFor(FormulaParser.Parse(expression.Source), metric.Limits) : null;

    private static bool? PublisherVerdict(MetricDraft metric, IReadOnlyList<StoredSample> samples)
    {
        var step = PlanCompiler.PreviewStep(metric);
        if (step is PublishBandScalarStep scalar)
        {
            AuthoringCriteria.Validate(metric);
            return !scalar.FailWhenOutOfBand || samples.All(sample => !SeriesComplianceModes.IsOutOfBand(sample.Value, scalar.LimitLow, scalar.LimitHigh));
        }
        var mode = step switch { AcquireVoltageStep acquire => acquire.SeriesCompliance, BitSweepAcquireStep sweep => sweep.SeriesCompliance, _ => null };
        if (!SeriesComplianceModes.IsEnabled(mode)) return null;
        AuthoringCriteria.Validate(metric);
        var (fail, low, high, dwell, interval) = step switch
        {
            AcquireVoltageStep acquire => (acquire.FailWhenOutOfBand, acquire.LimitLow, acquire.LimitHigh, acquire.DwellLimitMs, acquire.IntervalMs),
            BitSweepAcquireStep sweep => (sweep.FailWhenOutOfBand, sweep.LimitLow, sweep.LimitHigh, sweep.DwellLimitMs, sweep.IntervalMs),
            _ => (false, null, null, null, 0),
        };
        var dwellMs = 0d;
        var passed = step is not BitSweepAcquireStep scripted || scripted.ScriptIssue() is null;
        foreach (var sample in samples)
            if (SeriesComplianceModes.ShouldFailSample(mode, fail, sample.Value, low, high, dwell, interval, ref dwellMs)) passed = false;
        return passed;
    }

    private static IReadOnlyList<StoredSample> Example(MetricDraft metric)
    {
        var step = PlanCompiler.PreviewStep(metric);
        if (!step.Enabled) throw new AuthoringWorkspaceException("Step is disabled in the source plan.");
        var nominal = metric.Limits is { Low: { } low, High: { } high } ? (low / 2) + (high / 2) : metric.Limits?.Threshold ?? 1;
        var (values, elapsed, unit) = step switch
        {
            PublishTimedSampleStep timed => (new[] { timed.Value }, new double?[] { timed.ElapsedMs }, metric.YUnit),
            PublishBandScalarStep scalar => (new[] { scalar.Value }, new double?[] { null }, string.IsNullOrWhiteSpace(metric.YUnit) ? scalar.Unit : metric.YUnit),
            AcquireVoltageStep acquire => (Enumerable.Repeat(nominal, Math.Max(0, acquire.SampleCount)).ToArray(), Enumerable.Range(0, Math.Max(0, acquire.SampleCount)).Select(index => (double?)(index * acquire.IntervalMs)).ToArray(), metric.YUnit),
            BitSweepAcquireStep sweep => (Enumerable.Repeat(nominal, Math.Max(0, sweep.BitCount)).ToArray(), Enumerable.Range(0, Math.Max(0, sweep.BitCount)).Select(index => (double?)(index * sweep.IntervalMs)).ToArray(), metric.YUnit),
            _ => (new[] { nominal }, new double?[] { null }, metric.YUnit),
        };
        if (values.Any(value => !double.IsFinite(value))) throw new AuthoringWorkspaceException("Example publisher requires finite values.");
        if (values.Length == 0) throw new AuthoringWorkspaceException("Example acquisition has no samples.");
        var publishedChannel = step is PublishBandScalarStep scalarPublisher ? scalarPublisher.MetricName : metric.ChannelKey;
        return values.Select((value, index) => new StoredSample { Channel = publishedChannel, MetricKey = metric.ChannelKey, Value = value, ElapsedMs = elapsed[index], Unit = unit }).ToArray();
    }
}
