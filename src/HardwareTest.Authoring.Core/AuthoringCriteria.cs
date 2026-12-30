using HardwareTest.FormulaEngine;
using InstrumentComponents.Drivers.Catalog;

namespace HardwareTest.Authoring;

/// Recipe criteria are independent of Presentation. Bounds are inclusive and finite.
public sealed record CriterionRequirements(bool RequiresThreshold, bool RequiresBand, string Unit,
    bool Inclusive = true, bool RequiresFiniteNumbers = true);

public static class AuthoringCriteria
{
    internal static bool CollectsScalarSeries(MetricDraft metric)
        => metric.Source is MeasureSource { FunctionId: AuthoringFunctionIds.WorkflowScalarSeries or AuthoringFunctionIds.WorkflowDcPolling };

    internal static bool UsesUnitAwareSpectrum(MetricDraft metric)
    {
        if (metric.Source is not MeasureSource source) return false;
        if (source.FunctionId is AuthoringFunctionIds.WorkflowZeroSpan or AuthoringFunctionIds.WorkflowScopeCapture) return true;
        return source.FunctionId.StartsWith("Device.", StringComparison.Ordinal)
            && Enum.TryParse<CatalogOperation>(source.FunctionId[7..], out var operation) && Enum.IsDefined(operation)
            && operation.Describe().Result is ReplyKind.Trace or ReplyKind.Samples or ReplyKind.CalibratedWaveform or ReplyKind.SpectrumTrace or ReplyKind.SpectrumCapture or ReplyKind.SpectrumTimeTrace;
    }

    public static CriterionRequirements? Requirements(MetricDraft metric)
    {
        var id = metric.Source switch
        {
            AlgorithmSource a => a.AlgorithmId,
            MeasureSource m => m.FunctionId,
            ExpressionAlgorithm e when FormulaParser.TryParse(e.Source, out var ast, out _)
                && FormulaLowerer.RecipeFor(ast!, metric.Limits) == FormulaRecipe.ChannelAverage => AuthoringFunctionIds.BasicChannelAverage,
            _ => string.Empty,
        };
        if (metric.Source is MeasureSource measure
            && (id is AuthoringFunctionIds.BasicAcquireVoltage or AuthoringFunctionIds.BasicBitSweepAcquire)
            && measure.Settings.TryGetValue("SeriesCompliance", out var mode)
            && HardwareTest.OpenTap.Plugins.Basic.SeriesComplianceModes.IsEnabled(mode))
        {
            return new(false, true, metric.YUnit);
        }

        return id switch
        {
            AuthoringFunctionIds.BasicMeanGte or AuthoringFunctionIds.BasicChannelAverage
                => new(true, false, metric.YUnit),
            AuthoringFunctionIds.BasicPublishBandScalar or AuthoringFunctionIds.BasicPublishSeriesCompliance or AuthoringFunctionIds.BasicReportStationHealth
                => new(false, true, metric.YUnit),
            _ => null,
        };
    }

    /// Whether a formula that runs as a Formula Check gives a number or a condition; null for any other metric.
    public static FormulaKind? FormulaCheckKind(MetricDraft metric)
    {
        if (metric.Source is not ExpressionAlgorithm expression || !FormulaParser.TryParse(expression.Source, out var ast, out _)
            || FormulaLowerer.RecipeFor(ast!, metric.Limits) != FormulaRecipe.FormulaCheck)
        {
            return null;
        }

        try { return FormulaLowerer.ShapeIssue(ast!) is null ? FormulaEvaluator.Check(ast!).Result : null; }
        catch (AuthoringWorkspaceException) { return null; }
    }

    /// Whether the formula gives a number that limits can decide. A mean with only a threshold does too: adding a limit turns it into a Formula Check.
    public static bool TakesNumberLimits(MetricDraft metric)
        => FormulaCheckKind(metric) == FormulaKind.Number || (metric.Source is ExpressionAlgorithm && Requirements(metric)?.RequiresThreshold == true);

    /// A Formula Check has one lower and one upper limit. A threshold is a lower limit, so the stricter of the two applies.
    public static (double? Low, double? High) FormulaLimits(LimitSpec? limits)
        // One that is no number stays, so that the check refuses it.
        => limits is { Low: { } low, Threshold: { } threshold } ? (!double.IsFinite(low) ? low : double.IsFinite(threshold) ? Math.Max(low, threshold) : threshold, limits.High)
            : (limits?.Low ?? limits?.Threshold, limits?.High);

    public static void Validate(MetricDraft metric)
    {
        var required = Requirements(metric);
        var limits = metric.Limits;
        if ((required?.RequiresThreshold == true && limits?.Threshold is null)
            || (required?.RequiresBand == true && (limits?.Low is null || limits.High is null)))
        {
            var missing = required.RequiresBand ? "low and high bounds" : metric.Source is ExpressionAlgorithm ? "a threshold or a limit" : "a threshold";
            throw new AuthoringWorkspaceException($"{AuthoringCompileCodes.MissingLimits}: '{metric.ChannelKey}' requires {missing}.");
        }

        if (limits is null) return;
        if (metric.Source is MeasureSource { FunctionId: "Device.SpectrumAnalyzerMarkerY" } && limits.Threshold.HasValue)
            throw new AuthoringWorkspaceException($"{AuthoringCompileCodes.MissingLimits}: Use low or high limits for '{metric.ChannelKey}' Marker Y.");
        if (CollectsScalarSeries(metric) && (limits.Low.HasValue || limits.High.HasValue || limits.Threshold.HasValue))
        {
            throw new AuthoringWorkspaceException($"{AuthoringCompileCodes.CollectionLimits}: Clear the criteria on '{metric.ChannelKey}'. This step collects observations; use a separate analysis to choose and evaluate a series statistic or compliance rule.");
        }
        if (UsesUnitAwareSpectrum(metric) && (limits.Low.HasValue || limits.High.HasValue || limits.Threshold.HasValue))
        {
            throw new AuthoringWorkspaceException($"{AuthoringCompileCodes.SpectrumCaptureLimits}: Clear the criteria on '{metric.ChannelKey}'. Use a separate analysis with limits in the capture's reported unit.");
        }

        foreach (var value in new[] { limits.Low, limits.High, limits.Threshold })
        {
            if (value is { } number && !double.IsFinite(number))
                throw new AuthoringWorkspaceException($"{AuthoringCompileCodes.MissingLimits}: '{metric.ChannelKey}' criteria must be finite.");
        }

        if (limits.Low > limits.High)
            throw new AuthoringWorkspaceException($"{AuthoringCompileCodes.MissingLimits}: '{metric.ChannelKey}': the lower limit is above the upper limit.");
    }

    public static bool IsRuntimeLimit(string key) => key.Equals("Threshold", StringComparison.OrdinalIgnoreCase)
        || key.Equals("LimitLow", StringComparison.OrdinalIgnoreCase) || key.Equals("LimitHigh", StringComparison.OrdinalIgnoreCase)
        || key.Equals("OffsetLimitLow", StringComparison.OrdinalIgnoreCase) || key.Equals("OffsetLimitHigh", StringComparison.OrdinalIgnoreCase);
}
