using System.Collections.ObjectModel;
using System.Globalization;
using HardwareTest.Core.Runs;
using HardwareTest.Features.Presentation;
using HardwareTest.Widgets.Presentation;
using ReactiveUI.SourceGenerators;

namespace HardwareTest.Features.Results;

public partial class ResultsViewModel
{
    private sealed record ExecutionTrace(string Attempt, string? Route, string? Captures);

    private StoredSample[] _evaluated = [];
    private StoredSample[] _matches = [];
    private Dictionary<Guid, ExecutionTrace> _traces = [];
    private string _revisions = string.Empty;
    private int _failedCount;
    private int _skippedCount;
    private bool _resettingEvaluation;

    public ResultsPager EvaluatedPager => field ??= new("evaluated results", 50, ShowEvaluatedPage);

    public ObservableCollection<EvaluatedResultRow> EvaluatedRows { get; } = [];

    [Reactive] private string _evaluatedSearch = string.Empty;
    [Reactive] private bool _showFailedMetricsOnly;
    [Reactive] private bool _hasEvaluatedRows;
    [Reactive] private string _evaluatedSummary = string.Empty;

    private void ResetEvaluatedRows()
    {
        var run = OpenedRun;
        var evaluated = run?.Samples.Where(sample => !string.IsNullOrWhiteSpace(sample.RowVerdict)).ToArray() ?? [];
        _traces = run is null || evaluated.Length == 0 ? [] : BuildExecutionTraces(run, evaluated);
        _revisions = string.Join(Environment.NewLine, run?.Events
            .Where(mark => mark.Name is "procedure.source" or "tables")
            .Select(mark => mark.Label).Where(label => !string.IsNullOrWhiteSpace(label)) ?? []);
        _evaluated = [.. evaluated.OrderByDescending(IsFailedMeasurement)];
        _failedCount = _evaluated.Count(IsFailedMeasurement);
        _skippedCount = _evaluated.Count(sample => sample.IsSkipped);
        HasEvaluatedRows = _evaluated.Length > 0;

        _resettingEvaluation = true;
        try
        {
            EvaluatedSearch = string.Empty;
            ShowFailedMetricsOnly = _failedCount > 0;
        }
        finally { _resettingEvaluation = false; }
        RebuildEvaluatedRows();
    }

    // Use timestamps and break ties by publication order, before failure sorting or filtering.
    private static Dictionary<Guid, ExecutionTrace> BuildExecutionTraces(TestRunRecord run, StoredSample[] evaluated)
    {
        var captures = run.Samples.Where(point => !point.IsSkipped && point.StepRunId.HasValue && (point.IsCapture
            || CaptureTrace.HasCaptureCoordinates(point.SampleIndex, point.CaptureId, point.CaptureCoordinateBasis,
                point.CaptureCoordinate, point.CaptureCoordinateUnit))).ToLookup(point => point.StepRunId!.Value);
        var events = run.Events.Where(mark => mark.StepRunId.HasValue).ToLookup(mark => mark.StepRunId!.Value);
        var traces = new Dictionary<Guid, ExecutionTrace>();
        foreach (var producer in evaluated.Where(sample => sample.StepRunId.HasValue).GroupBy(sample => sample.ProducerStepId))
        {
            var attempt = 0;
            foreach (var id in producer.OrderBy(sample => sample.Timestamp).Select(sample => sample.StepRunId!.Value).Distinct())
            {
                attempt++;
                if (traces.ContainsKey(id)) continue;
                var route = events[id].FirstOrDefault(mark => mark.Name == "case.route")?.Label;
                var configuration = events[id].FirstOrDefault(mark => mark.Name == "case.configuration")?.Label;
                var points = captures[id];
                var count = points.Count();
                var channels = points.Select(point => point.EffectiveMetricKey).Distinct();
                traces.Add(id, new ExecutionTrace(
                    $"Attempt {attempt}" + (configuration is null ? string.Empty : $" · {configuration}"),
                    route, count == 0 ? null : $"{count} capture points · {string.Join(", ", channels)}"));
            }
        }
        return traces;
    }

    private void RebuildEvaluatedRows()
    {
        if (_resettingEvaluation) return;
        var query = EvaluatedSearch.Trim();
        _matches = [.. _evaluated
            .Where(sample => !ShowFailedMetricsOnly || IsFailedMeasurement(sample))
            .Where(sample => query.Length == 0
                || sample.EffectiveMetricKey.Contains(query, StringComparison.OrdinalIgnoreCase)
                || sample.MetricDisplayName?.Contains(query, StringComparison.OrdinalIgnoreCase) == true
                || sample.SkipReason?.Contains(query, StringComparison.OrdinalIgnoreCase) == true
                || (sample.IsSkipped && ObservationVerdict.Skipped.Contains(query, StringComparison.OrdinalIgnoreCase))
                || sample.StepRunId?.ToString("D").Contains(query, StringComparison.OrdinalIgnoreCase) == true
                || sample.StepPath.Contains(query, StringComparison.OrdinalIgnoreCase))];
        EvaluatedPager.Reset(_matches.Length);
        GaugePager.GoToPage(1);
    }

    private void ShowEvaluatedPage(ResultsPager page)
    {
        EvaluatedRows.Clear();
        foreach (var sample in _matches.Skip(page.Offset).Take(page.PageSize))
        {
            var trace = sample.StepRunId is { } id ? _traces[id] : null;
            EvaluatedRows.Add(new EvaluatedResultRow(sample, trace?.Attempt, trace?.Route, trace?.Captures, _revisions));
        }

        EvaluatedSummary = $"{page.Describe("match", "matches")} {_failedCount} failed of {_evaluated.Length - _skippedCount} evaluated."
            + (_skippedCount > 0 ? $" {_skippedCount} skipped." : string.Empty);
    }

    private static bool IsFailedMeasurement(StoredSample sample)
        => string.Equals(sample.RowVerdict, "Fail", StringComparison.OrdinalIgnoreCase);

    public sealed class EvaluatedResultRow(StoredSample sample, string? attempt, string? input, string? captures, string revisions)
    {
        public string Name => string.IsNullOrWhiteSpace(sample.MetricDisplayName) ? sample.EffectiveMetricKey
            : sample.IsSkipped ? $"{sample.EffectiveMetricKey} · {sample.MetricDisplayName}" : sample.MetricDisplayName;
        public bool IsSkipped => sample.IsSkipped;
        public string Reason => string.IsNullOrWhiteSpace(sample.SkipReason) ? "Reason not supplied" : sample.SkipReason;
        public string Verdict => IsSkipped ? ObservationVerdict.Skipped : sample.RowVerdict ?? string.Empty;
        public string Value => WithUnit(sample.FormatInstrumentValue() ?? Format(sample.Value));
        public LimitReadout? Reading { get; } = sample.IsSkipped ? null : LimitReadout.Create(sample.Value, sample.LimitLow, sample.LimitHigh, sample.Unit, sample.FormatInstrumentValue());
        public bool HasLimits => Reading is not null;
        public string Timestamp => sample.Timestamp.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture);
        public string StepPath => sample.StepPath;
        public bool HasTrace => sample.StepRunId is not null;
        public string AttemptSummary => attempt ?? string.Empty;
        public string Trace => string.Join(Environment.NewLine, new[]
        {
            $"Timestamp {Timestamp}", $"Metric {sample.EffectiveMetricKey}", StepPath, $"Execution {sample.StepRunId:D}", input,
            captures, revisions
        }.Where(line => !string.IsNullOrWhiteSpace(line)));

        private string WithUnit(string number)
            => string.IsNullOrWhiteSpace(sample.Unit) || number == "—" ? number : $"{number} {sample.Unit}";

        private static string Format(double? number)
            => number?.ToString("G10", CultureInfo.InvariantCulture) ?? "—";
    }
}
