using HardwareTest.Core.Runs;
using SampleGroups = System.Collections.Generic.IReadOnlyList<System.Collections.Generic.IReadOnlyList<HardwareTest.Core.Runs.StoredSample>>;

namespace HardwareTest.Authoring;

public static partial class BoardPreviewBuilder
{
    /// How often each step ran. A recording has one result for each time, also when the step recorded no sample.
    /// A step is known by its ID, also when its results give several paths.
    private sealed class StepResults
    {
        private readonly (Guid? Id, HashSet<string> Paths, int Times)[] _steps;
        private readonly Dictionary<string, int> _timesAtPath;
        private readonly HashSet<string> _pathsWithoutStep;
        private readonly HashSet<Guid> _ids;

        public StepResults(TestRunRecord recording)
        {
            var results = recording.Steps.Select(result => (Id: Guid.TryParse(result.StepId, out var id) ? id : (Guid?)null, result.StepPath)).ToArray();
            // A result without an ID counts for the step that has its path in another result or in a sample.
            // When several steps have that path, the result keeps only its path.
            var known = (results.All(step => step.Id is not null) ? [] : results
                .Concat(recording.Samples.Select(sample => (Id: sample.ProducerStepId, sample.StepPath))))
                .Where(step => step.Id is not null).Distinct().ToLookup(step => step.StepPath, step => step.Id);
            _steps = [.. results.Select(step => (Id: step.Id ?? (known[step.StepPath].Take(2).ToArray() is [var same] ? same : null), step.StepPath))
                .GroupBy(step => (step.Id, Path: step.Id is null ? step.StepPath : null))
                .Select(step => (step.Key.Id, step.Select(result => result.StepPath).ToHashSet(), step.Count()))];
            _timesAtPath = results.CountBy(step => step.StepPath).ToDictionary();
            _ids = [.. _steps.Select(step => step.Id).OfType<Guid>()];
            _pathsWithoutStep = [.. _steps.Where(step => step.Id is null).SelectMany(step => step.Paths)];
        }

        /// Each time a step ran that publishes the channel, it must have recorded samples: the steps of the program, and the steps that
        /// recorded these samples, which the program may no longer have.
        public void RequireSamples(string channel, SampleGroups groups, IEnumerable<Guid> publishers)
        {
            var samples = groups.SelectMany((group, repeat) => group.Select(sample => (Step: sample.ProducerStepId, sample.StepPath, Repeat: repeat))).Distinct().ToArray();
            var repeatsOfStep = samples.Where(sample => sample.Step is not null).ToLookup(sample => sample.Step!.Value, sample => sample.Repeat);
            // An older sample names only the path of its step.
            var repeatsOfPath = samples.Where(sample => sample.Step is null).ToLookup(sample => sample.StepPath, sample => sample.Repeat);
            if (Contradict(samples.Where(sample => sample.Step is not null).Select(sample => (sample.Step!.Value, sample.StepPath)).Distinct(), repeatsOfPath)) throw RunDatasetBinder.UnknownRun();

            var steps = publishers.ToHashSet();
            var unnamed = samples.Where(sample => sample.Step is null).Select(sample => sample.Repeat).ToHashSet();
            foreach (var (id, paths, times) in _steps)
            {
                var publishes = id is { } step && (steps.Contains(step) || repeatsOfStep.Contains(step));
                if (!publishes && !paths.Any(path => path.Length > 0 && repeatsOfPath.Contains(path))) continue;
                // Where a sample or a result has no path, the samples without an ID may be those of this step.
                var maybe = paths.Contains(string.Empty) ? unnamed : paths.Append(string.Empty).SelectMany(path => repeatsOfPath[path]).ToHashSet();
                if (times > maybe.Count + (id is { } known ? repeatsOfStep[known].Distinct().Count(repeat => !maybe.Contains(repeat)) : 0)) throw RunDatasetBinder.MissingInRepeat(channel);
            }
        }

        /// Whether the results and the samples disagree about the steps, so that it is not known which step ran.
        private bool Contradict(IEnumerable<(Guid Step, string Path)> identified, ILookup<string, int> repeatsOfPath)
            // An older sample does not name its run. When a step has more repeats than runs, one of its samples names the wrong repeat.
            => repeatsOfPath.Any(repeats => repeats.Key.Length > 0 && _timesAtPath.TryGetValue(repeats.Key, out var times) && times < repeats.Count())
                // A result without an ID does not say which step ran when several steps have its path, or when it has none.
                || _pathsWithoutStep.Contains(string.Empty)
                // The same when a step that recorded samples has no result, but another step has results with its path: one of the IDs is wrong.
                || identified.Any(step => _pathsWithoutStep.Contains(step.Path) || (!_ids.Contains(step.Step) && _timesAtPath.ContainsKey(step.Path)));
    }
}
