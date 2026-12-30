using HardwareTest.Core.Runs;
using HardwareTest.OpenTap.Host;
using HardwareTest.OpenTap.Plugins.Basic;

namespace HardwareTest.Authoring;

public static partial class BoardPreviewBuilder
{
    /// A filter that has two names is kept as an imported step. The recording may be older than the filter, so what the filter recorded
    /// does not count: it is calculated here like the filters that can be edited.
    internal static ProgramDraft WithImportedFilters(ProgramDraft program)
    {
        return program with { Measure = Typed(program.Measure) };

        static IReadOnlyList<MeasureNode> Typed(IReadOnlyList<MeasureNode> nodes) => [.. nodes.Select(node => node switch
        {
            RepeatNode repeat => repeat with { Children = Typed(repeat.Children) },
            SectionNode section => section with { Children = Typed(section.Children) },
            RawStepNode raw => Filter(raw) ?? node,
            _ => node,
        })];

        static MeasureNode? Filter(RawStepNode raw)
        {
            try { return PlanCompiler.ImportedFilter(raw); }
            catch (Exception error) when (IsPreviewIssue(error)) { return null; /* The step's own tile reports this. */ }
        }
    }

    /// Returns the name by which a formula reads what the step publishes, if the preview knows it, and whether other steps can add to it.
    private static (string Channel, bool Timed)? AddRaw(RawStepNode raw, TestRunRecord? recording, RecordingIndex? index, RecordedMarks? marks,
        SequenceChannels available, List<BoardPreviewTile> tiles)
    {
        (string Channel, bool Timed)? published = null;
        try
        {
            if (recording is not null) RunDatasetCatalog.RequirePreviewSamples(recording);
            var step = PlanCompiler.PreviewRawStep(raw);
            if (!step.Enabled) return null;
            var hints = OpenTapPresentation.TryReadMixin(step);
            var (channel, key) = Published(step, hints) ?? throw NoPublisher();
            // As on the bench, samples are read by their channel. The display key only names them in the recording.
            var timed = step is PublishTimedSampleStep;
            var samples = PlanCompiler.SampleChannel(step);
            var readAs = samples ?? key;
            published = (readAs, timed);
            IReadOnlyList<IReadOnlyList<StoredSample>> groups;
            if (index is not null)
            {
                groups = RunDatasetBinder.SeriesForProducer(index, readAs, raw.NodeId, samples, step.Name);
                if (groups.Count == 0) throw new AuthoringWorkspaceException($"Missing recording channel '{readAs}' for this imported publisher.");
            }
            else
            {
                var (value, elapsed, unit) = step switch
                {
                    PublishTimedSampleStep point => (point.Value, point.ElapsedMs, hints?.YUnit ?? string.Empty),
                    PublishBandScalarStep scalar => (scalar.Value, null, hints?.YUnit ?? scalar.Unit),
                    _ => throw NoPublisher(), // There is no example of what another step measures.
                };
                if (!double.IsFinite(value)) throw new AuthoringWorkspaceException("Imported publisher requires a finite value.");
                groups = [new[] { new StoredSample { Channel = channel, MetricKey = key, Value = value, ElapsedMs = elapsed, Unit = unit } }];
            }
            var role = hints?.DisplayRole ?? (step is PublishBandScalarStep ? PresentationRoles.Scalar : PresentationRoles.Timeseries);
            foreach (var group in groups)
            {
                var preview = new MetricPreview(key, role, PresentationRoles.TryMapRole(role), group[0].Unit ?? string.Empty,
                    group[^1].Value, group.Select(sample => sample.Value).ToArray(), group.Select(sample => sample.ElapsedMs).ToArray(),
                    group[0].LimitLow, group[0].LimitHigh, null, recording is null ? null : "Recording samples; no hardware execution.");
                tiles.Add(new(raw.NodeId, step.Name, Describe(group[0], recording is null), preview, AuthoringPreviewChromeBuilder.From(preview, marks?.For(group))));
            }
            _ = available.Publish(readAs, channel, groups, timed);
        }
        catch (Exception error) when (IsPreviewIssue(error))
        {
            if (published is { } failed) available.Set(failed.Channel, []);
            var preview = MetricPreviewBuilder.Empty with { ChannelKey = published?.Channel ?? string.Empty, Note = error.Message };
            tiles.Add(new(raw.NodeId, raw.TypeName, recording is null ? "Example" : "Recording", preview, AuthoringPreviewChromeBuilder.From(preview)));
        }

        return published;
    }

    private static AuthoringWorkspaceException NoPublisher() => new("This imported step does not expose a supported preview publisher.");

    private static (string Channel, string Key)? Published(global::OpenTap.ITestStep step, OpenTapPresentation.MixinHints? hints)
    {
        var channel = PlanCompiler.SampleChannel(step) ?? (step as PublishBandScalarStep)?.MetricName;
        return channel is null ? null : (channel, string.IsNullOrWhiteSpace(hints?.ChannelKey) ? channel : hints.ChannelKey);
    }

    /// The names under which a formula can read what these steps publish: the channel, and the name that the results show.
    private static HashSet<string> PublishedChannels(IEnumerable<MeasureNode> steps)
        => steps.SelectMany(step => Published(step) is { } names ? new[] { names.Channel, names.Key } : []).ToHashSet(StringComparer.OrdinalIgnoreCase);

    private static (string Channel, string Key)? Published(MeasureNode node)
    {
        if (node is MetricNode metric) return (metric.Metric.ChannelKey, metric.Metric.ChannelKey);
        if (node is not RawStepNode raw) return null;
        try
        {
            var step = PlanCompiler.PreviewRawStep(raw);
            return Published(step, OpenTapPresentation.TryReadMixin(step));
        }
        catch (Exception error) when (IsPreviewIssue(error)) { return null; /* The step's own tile reports this. */ }
    }

    private static bool PublishesSamples(MeasureNode node)
    {
        try { return node is RawStepNode raw ? PlanCompiler.SampleChannel(PlanCompiler.PreviewRawStep(raw)) is not null : node is MetricNode { Metric: var metric } && PlanCompiler.SampleChannel(PlanCompiler.PreviewStep(metric)) is not null; }
        catch (Exception error) when (IsPreviewIssue(error)) { return true; /* Nothing else is read for a step that is not known. */ }
    }

    private static bool IsPreviewIssue(Exception error)
        => error is AuthoringWorkspaceException or FormatException or OverflowException or global::OpenTap.TestPlan.PlanLoadException or System.Xml.XmlException;
}
