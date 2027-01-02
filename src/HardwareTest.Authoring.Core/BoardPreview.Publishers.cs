using HardwareTest.Core.Runs;
using Repeat = (System.Guid? LoopRunId, string? LoopPath, int? Iteration);
using SampleGroups = System.Collections.Generic.IReadOnlyList<System.Collections.Generic.IReadOnlyList<HardwareTest.Core.Runs.StoredSample>>;

namespace HardwareTest.Authoring;

public static partial class BoardPreviewBuilder
{
    /// What the channels of a sequence hold at one point in it, one group for each repeat. A channel is empty when its step has no usable samples.
    private sealed class SequenceChannels(RecordingIndex? recording)
    {
        private readonly Dictionary<string, SampleGroups> _groups = new(StringComparer.OrdinalIgnoreCase);

        // Series to which several timed publishers add a sample.
        private readonly Dictionary<string, TimedSeries> _joined = new(StringComparer.OrdinalIgnoreCase);

        public bool Contains(string channel) => _groups.ContainsKey(channel);

        public SampleGroups? Read(string channel)
            => _joined.TryGetValue(channel, out var series) ? series.ByRepeat(channel, recording) : _groups.GetValueOrDefault(channel);

        /// Adds what a step published and returns whether a formula can read any of it. Several results of one step are shown together,
        /// but a formula cannot tell which one is meant.
        public bool Publish(string channel, string publishedAs, SampleGroups groups, bool timed)
        {
            SampleGroups readable = [.. groups.Select(group => RunDatasetBinder.ReadAs(publishedAs, group)).Where(group => group.Length > 0)];
            if (timed) Join(channel, readable);
            else Set(channel, readable);
            return readable.Count > 0;
        }

        /// Replaces what preceding steps published. Without groups, the step has failed.
        public void Set(string channel, SampleGroups groups)
        {
            _ = _joined.Remove(channel);
            _groups[channel] = groups;
        }

        /// Adds what a timed publisher gave in each repeat. A series that lacks the sample of a publisher cannot be read.
        private void Join(string channel, SampleGroups groups)
        {
            if (!_joined.TryGetValue(channel, out var series))
            {
                if (_groups.TryAdd(channel, groups)) return;
                series = new();
                series.Add(_groups[channel]);
                _joined[channel] = series;
            }

            series.Add(groups);
        }
    }

    /// Typed and raw scripted publishers form one grid per actual loop iteration.
    private sealed class TimedSeries
    {
        private readonly List<StoredSample> _samples = [];
        private readonly Dictionary<(Repeat, Guid?), Guid?> _runs = [];
        private readonly Dictionary<Repeat, int> _publishersIn = [];
        private int _publishers;
        private SampleGroups? _byRepeat;

        public void Add(SampleGroups groups)
        {
            _byRepeat = null;
            _publishers++;
            foreach (var sample in groups.SelectMany(group => group))
            {
                var step = (RunDatasetBinder.RepeatOf(sample), sample.ProducerStepId);
                if (!_runs.TryAdd(step, sample.StepRunId) && _runs[step] != sample.StepRunId)
                    throw new AuthoringWorkspaceException("Ambiguous recording executions cannot form one input grid.");
                _samples.Add(sample);
            }

            foreach (var repeat in groups.SelectMany(group => group).Select(RunDatasetBinder.RepeatOf).Distinct())
                _publishersIn[repeat] = _publishersIn.GetValueOrDefault(repeat) + 1;
        }

        /// Runtime consumes published rows in order, even when their times are invalid. Put together once, when a step reads it.
        /// Every publisher adds a sample to each repeat. In an older recording, a step that is not found by its name was given all
        /// samples, so there only their number shows that one is missing.
        public SampleGroups ByRepeat(string channel, RecordingIndex? recording)
        {
            _byRepeat ??= [.. (recording?.InOrder(_samples) ?? _samples).GroupBy(RunDatasetBinder.RepeatOf).Select(repeat => (IReadOnlyList<StoredSample>)[.. repeat])];
            return _byRepeat.All(repeat => repeat.Count >= _publishers && _publishersIn[RunDatasetBinder.RepeatOf(repeat[0])] == _publishers) ? _byRepeat : throw RunDatasetBinder.MissingInRepeat(channel);
        }
    }
}
