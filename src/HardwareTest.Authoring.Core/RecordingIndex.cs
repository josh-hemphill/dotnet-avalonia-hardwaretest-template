using HardwareTest.Core.Runs;
using LoopRun = (System.Guid? LoopRunId, string? LoopPath, bool Counted);
using Repeat = (System.Guid? LoopRunId, string? LoopPath, int? Iteration);

namespace HardwareTest.Authoring;

/// A recording, indexed because every step of a program looks for its own samples and repeats. Samples keep the order of publication.
/// An observation that was skipped on purpose has no reading, so it is under no name. It still says that its repeat ran.
internal sealed class RecordingIndex
{
    // Each name with the groups of samples that have it. Many names can belong to the same channels, so names with the same groups share their results.
    private readonly ILookup<string, StoredSample[]> _groups;
    private readonly Dictionary<string, Results> _named = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, Results> _ofGroups = [];
    private readonly Lazy<HashSet<string>> _stepNames;
    private readonly Dictionary<StoredSample, int> _order;

    // The names of a channel of a step, where the results show only some of its samples under another name.
    private readonly Dictionary<(Guid?, string, string), string[]> _names = [];
    private readonly HashSet<string> _unclearNames = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<(Guid?, string, string)> _timed;

    // The loops in which a step recorded something. Where a sample does not name its step, its channel tells.
    private readonly ILookup<Guid, LoopRun> _loopsOfStep;
    private readonly ILookup<LoopRun, Repeat> _repeats;

    public RecordingIndex(TestRunRecord run)
    {
        StoredSample[] samples = [.. run.Samples.Where(sample => !sample.IsSkipped)];
        FindNames(run, samples);
        _timed = [.. samples.Where(sample => sample.ElapsedMs is not null).Select(ChannelOf)];
        _groups = samples.GroupBy(sample => (ChannelOf(sample), HasSharedNames(sample) ? null : sample.EffectiveMetricKey.ToUpperInvariant())).Select(group => group.ToArray())
            .SelectMany(group => NamesOf(group[0]), (group, name) => (Name: name, Group: group)).ToLookup(item => item.Name, item => item.Group, StringComparer.OrdinalIgnoreCase);
        _stepNames = new(() => [.. run.Samples.Select(sample => sample.StepPath).Concat(run.Events.Select(mark => mark.StepPath)).Concat(run.Steps.Select(step => step.StepPath)).Select(path => LastName(path))]);
        _order = samples.Distinct().Select((sample, index) => (sample, index)).ToDictionary();
        NamesEveryStep = run.Samples.All(sample => sample.ProducerStepId is not null);

        var marks = run.Samples.Select(sample => (Step: sample.ProducerStepId, sample.StepRunId, Repeat: RunDatasetBinder.RepeatOf(sample)))
            .Concat(run.Events.Select(mark => (Step: mark.ProducerStepId, mark.StepRunId, Repeat: (mark.LoopRunId, mark.LoopPath, mark.IterationIndex))))
            .Where(mark => !IsLoop(mark.StepRunId, mark.Repeat)).ToArray();
        _loopsOfStep = marks.Where(mark => mark.Step is not null).Select(mark => (Step: mark.Step!.Value, Loop: LoopOf(mark.Repeat))).Distinct().ToLookup(mark => mark.Step, mark => mark.Loop);
        _repeats = marks.Select(mark => mark.Repeat).Distinct().ToLookup(LoopOf);
    }

    /// Whether the recording says for every sample which step published it. Older ones do not.
    public bool NamesEveryStep { get; }

    /// The names of a sample: the one of its channel, by which the bench finds it, and the one that the results show.
    /// A display name belongs to a channel of a step, so it finds all samples of that channel.
    private string[] NamesOf(StoredSample sample)
        => HasSharedNames(sample) ? _names[ChannelOf(sample)]
            : string.Equals(sample.EffectiveMetricKey, sample.Channel, StringComparison.OrdinalIgnoreCase) ? [sample.Channel] : [sample.EffectiveMetricKey, sample.Channel];

    private bool HasSharedNames(StoredSample sample) => IsNamedSample(sample) && _names.ContainsKey(ChannelOf(sample));

    /// Whether the recording has samples under this name, but does not say whether samples without it are from the same step.
    public bool IsUnclear(string name) => _unclearNames.Contains(name);

    /// Whether the step gave a time to any sample of this channel. Only samples have a time.
    public bool HasTimes(StoredSample sample) => _timed.Contains(ChannelOf(sample));

    private void FindNames(TestRunRecord run, StoredSample[] samples)
    {
        var timesAtPath = run.Steps.CountBy(step => step.StepPath).ToDictionary();
        foreach (var channel in samples.Where(IsNamedSample).GroupBy(ChannelOf))
        {
            string[] shown = [.. channel.Select(sample => sample.EffectiveMetricKey).Distinct(StringComparer.OrdinalIgnoreCase)];
            if (shown.Length == 1) continue;
            var first = channel.First();
            if (first is { ProducerStepId: null, StepPath: var path })
            {
                // In an older recording these may be several steps with one name. Then they ran more often than the repeats that they recorded.
                var times = timesAtPath.GetValueOrDefault(path);
                if (times == 0) _unclearNames.UnionWith(shown.Where(name => !string.Equals(name, first.Channel, StringComparison.OrdinalIgnoreCase)));
                if (times == 0 || times > channel.Select(RunDatasetBinder.RepeatOf).Distinct().Count()) continue;
            }

            _names[channel.Key] = [.. shown.Append(first.Channel).Distinct(StringComparer.OrdinalIgnoreCase)];
        }
    }

    private static bool IsNamedSample(StoredSample sample) => RunDatasetBinder.MayBeRead(sample) && sample is { IsScalar: false, Channel.Length: > 0 };

    private static (Guid?, string, string) ChannelOf(StoredSample sample) => (sample.ProducerStepId, StepOf(sample).Path, sample.Channel.ToUpperInvariant());

    /// The step that published a sample: its ID, or its path in an older recording, which gives no ID. One step may have been recorded with several paths.
    public static (Guid? Id, string Path) StepOf(StoredSample sample) => (sample.ProducerStepId, sample.ProducerStepId is null ? sample.StepPath : string.Empty);

    /// What one step recorded under this name. An older recording gives only the names of the steps. A step that it does not name
    /// was renamed since then, so it may have recorded any of the samples.
    public StoredSample[] OfStep(string name, Guid producer, string? stepName)
    {
        var (steps, stepNames) = (Find(name).OfStep, Find(name).OfStepName);
        if (steps.Count > 1 || !steps.Contains(null)) return [.. steps[producer]];
        StoredSample[] own = stepName is null ? [] : [.. stepNames[LastName(stepName)]];
        return own.Length > 0 || (stepName is not null && _stepNames.Value.Contains(LastName(stepName))) ? own : [.. steps[null]];
    }

    internal static string LastName(string path) => path[(path.LastIndexOf('/') + 1)..];

    public IEnumerable<string> Names => _groups.Select(name => name.Key);

    /// Names that belong to the same channels give the same array.
    public StoredSample[] Named(string name) => Find(name).Samples;

    private Results Find(string name)
    {
        if (_named.TryGetValue(name, out var results)) return results;
        StoredSample[][] groups = [.. _groups[name]];
        var members = string.Join(' ', groups.Select(group => _order[group[0]]));
        if (!_ofGroups.TryGetValue(members, out results))
            _ofGroups[members] = results = new(groups is [var only] ? only : [.. groups.SelectMany(group => group).OrderBy(sample => _order[sample])]);
        return _named[name] = results;
    }

    public IEnumerable<StoredSample> InOrder(IEnumerable<StoredSample> samples)
        => samples.Distinct().Where(_order.ContainsKey).OrderBy(sample => _order[sample]);

    /// Every repeat that is known to have run in the loops of these steps, because a sample or an event was recorded in it.
    public IReadOnlyList<Repeat> RepeatsOf(IEnumerable<Guid> steps, IEnumerable<string> channels)
        => [.. steps.SelectMany(step => _loopsOfStep[step]).Concat(channels.SelectMany(channel => Find(channel).Loops)).Distinct().SelectMany(loop => _repeats[loop])];

    private static LoopRun LoopOf(Repeat repeat) => (repeat.LoopRunId, repeat.LoopPath, repeat.Iteration is not null);

    /// A step that is itself a loop says nothing about the repeats around it.
    private static bool IsLoop(Guid? stepRun, Repeat repeat) => repeat.LoopRunId is not null && repeat.LoopRunId == stepRun;

    /// What was recorded under one name.
    private sealed class Results(StoredSample[] samples)
    {
        public StoredSample[] Samples => samples;

        public ILookup<Guid?, StoredSample> OfStep => field ??= samples.ToLookup(sample => sample.ProducerStepId);

        /// Where a sample does not name its step, the end of its path is the name of that step.
        public ILookup<string, StoredSample> OfStepName => field ??= samples.Where(sample => sample.ProducerStepId is null).ToLookup(sample => LastName(sample.StepPath));

        /// The loops of the samples that do not name their step.
        public LoopRun[] Loops => field ??= [.. samples.Where(sample => sample.ProducerStepId is null && !IsLoop(sample.StepRunId, RunDatasetBinder.RepeatOf(sample)))
            .Select(sample => LoopOf(RunDatasetBinder.RepeatOf(sample))).Distinct()];
    }
}
