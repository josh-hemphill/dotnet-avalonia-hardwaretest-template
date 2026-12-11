using HardwareTest.Core.Runs;
using HardwareTest.Widgets.MeasurementPlot;
using ReactiveUI;
using ReactiveUI.SourceGenerators;

namespace HardwareTest.Features.Presentation;

public sealed record WaveformLayerSource(
    object Identity, string Label, string? Unit, bool UsesTimeAxis, string StepPath, string MetricKey, Func<PlotTrace> ReadTrace,
    string? CoordinateBasis = null)
{
    public PlotAxis Axis { get; init; } = new(UsesTimeAxis ? PlotAxisKind.Elapsed : PlotAxisKind.Index);

    public string CompactLabel
    {
        get
        {
            const string captureTag = ".capture.";
            var capture = Label.IndexOf(captureTag, StringComparison.Ordinal);
            if (capture < 0) return Label;
            var sourceEnd = Label.IndexOf(" · ", StringComparison.Ordinal);
            var prefix = sourceEnd >= 0 && sourceEnd < capture ? Label[..(sourceEnd + 3)] : string.Empty;
            var trace = Label[(capture + captureTag.Length)..];
            return prefix + trace.Replace($" ({Unit})", string.Empty, StringComparison.Ordinal);
        }
    }

    public bool IsCompatibleWith(WaveformLayerSource primary)
        => !Equals(Identity, primary.Identity)
           && !string.IsNullOrWhiteSpace(Unit)
           && string.Equals(Unit, primary.Unit, StringComparison.Ordinal)
           && Axis.IsComparable && Axis == primary.Axis
           && (Axis.Kind != PlotAxisKind.Numeric || !string.IsNullOrWhiteSpace(CoordinateBasis))
           && (string.IsNullOrWhiteSpace(CoordinateBasis)
               ? string.IsNullOrWhiteSpace(primary.CoordinateBasis)
                   && string.Equals(StepPath, primary.StepPath, StringComparison.OrdinalIgnoreCase)
                   && string.Equals(MetricKey, primary.MetricKey, StringComparison.OrdinalIgnoreCase)
               : string.Equals(CoordinateBasis, primary.CoordinateBasis, StringComparison.Ordinal)
                   || (CaptureCoordinateContract.IsPointSamples(CoordinateBasis)
                       && CaptureCoordinateContract.IsPointSamples(primary.CoordinateBasis)));
}

public sealed record WaveformReferenceRun(string RunId, string Label, bool IsGoldenSource);

public sealed partial class WaveformOverlayViewModel : ReactiveObject
{
    [Reactive] private IReadOnlyList<WaveformLayerSource> _choices = [];
    [Reactive] private WaveformLayerSource? _first;
    [Reactive] private WaveformLayerSource? _second;
    [Reactive] private bool _hasLimits;
    [Reactive] private IReadOnlyList<WaveformReferenceRun> _referenceRuns = [];
    [Reactive] private WaveformReferenceRun? _selectedReferenceRun;
    [Reactive] private string _referenceStatus = string.Empty;
    private bool _hasPrimary;

    public bool HasChoices => Choices.Count > 0;
    public bool HasLayers => First is not null || Second is not null;
    public bool HasReferenceRuns => ReferenceRuns.Count > 0;
    public bool CanOpen => _hasPrimary && (HasChoices || HasReferenceRuns);

    public WaveformOverlayViewModel()
    {
        PropertyChanged += (_, change) =>
        {
            if (change.PropertyName == nameof(Choices))
            {
                this.RaisePropertyChanged(nameof(HasChoices));
                this.RaisePropertyChanged(nameof(CanOpen));
            }
            if (change.PropertyName == nameof(ReferenceRuns))
            {
                this.RaisePropertyChanged(nameof(HasReferenceRuns));
                this.RaisePropertyChanged(nameof(CanOpen));
            }
            if (change.PropertyName == nameof(First) && First is not null && ReferenceEquals(First, Second)) Second = null;
            if (change.PropertyName == nameof(Second) && Second is not null && ReferenceEquals(First, Second)) First = null;
            if (change.PropertyName is nameof(First) or nameof(Second)) this.RaisePropertyChanged(nameof(HasLayers));
        };
    }

    public void SetSources(WaveformLayerSource? primary, IEnumerable<WaveformLayerSource> sources)
    {
        var hasPrimary = primary is not null;
        if (_hasPrimary != hasPrimary)
        {
            _hasPrimary = hasPrimary;
            this.RaisePropertyChanged(nameof(CanOpen));
        }

        var next = primary is null ? [] : sources.Where(source => source.IsCompatibleWith(primary)).ToArray();
        if (Choices.Count == next.Length && Choices.Zip(next).All(pair =>
            Equals(pair.First.Identity, pair.Second.Identity) && pair.First.Label == pair.Second.Label
            && pair.First.Axis == pair.Second.Axis && pair.First.CoordinateBasis == pair.Second.CoordinateBasis))
        {
            return;
        }

        var first = First?.Identity;
        var second = Second?.Identity;
        Choices = next;
        First = next.FirstOrDefault(source => Equals(source.Identity, first));
        Second = next.FirstOrDefault(source => Equals(source.Identity, second));
    }

    public void ClearLayers()
    {
        First = null;
        Second = null;
    }

    public PlotTrace?[] ReadLayers()
        => HasLayers ? [First?.ReadTrace(), Second?.ReadTrace()] : [];
}
