using HardwareTest.Core.Runs;
using Repeat = (System.Guid? LoopRunId, string? LoopPath, int? Iteration);

namespace HardwareTest.Authoring;

public static partial class BoardPreviewBuilder
{
    /// What a recording proves about how often one sequence ran: the repeats that its steps recorded something in,
    /// and how often the sequence around it ran. `Depth` counts the repeats that it is inside.
    private sealed record KnownRuns(IReadOnlyList<Repeat> Repeats, long Around, int Depth)
    {
        /// Repeats are numbered from one, so the last number counts the earlier ones that recorded nothing.
        public long Count { get; } = Math.Max(Around, Repeats.GroupBy(repeat => (repeat.LoopRunId, repeat.LoopPath)).Sum(loop => loop.Max(repeat => (long)(repeat.Iteration ?? 1))));

        /// The bench decides every repeat. Refuses when one that is known to have run is not among those that were decided here.
        public void Require(IReadOnlySet<Repeat> decided, string channel)
        {
            // An older recording numbers the inner repeats, but does not say in which outer repeat they ran.
            if (Depth > 1 && decided.Any(repeat => repeat is { LoopRunId: null, Iteration: not null })) throw RunDatasetBinder.UnknownRun();
            if (Misses(decided)) throw RunDatasetBinder.MissingInRepeat(channel);
        }

        private bool Misses(IReadOnlySet<Repeat> decided)
            => Repeats.Any(repeat => !decided.Contains(repeat))
                || decided.Any(repeat => repeat.Iteration > 1 && !decided.Contains(repeat with { Iteration = repeat.Iteration - 1 }))
                // Each run of the sequence around a repeat starts that repeat again.
                || (decided.All(repeat => repeat.LoopRunId is not null) && decided.Select(repeat => repeat.LoopRunId).Distinct().Count() < Around);
    }

    /// Formulas and filters do not count. They record nothing without their input, and moving one must not make an older recording useless.
    private static KnownRuns RunsOf(RecordingIndex? recording, IReadOnlyList<MeasureNode> sequence, long around, int depth)
    {
        if (recording is null) return new([], around, depth);
        var measured = sequence.Where(IsMeasured).ToArray();
        // Where the recording does not name the step of a sample, its names tell which steps it can be.
        return new(recording.RepeatsOf(measured.Select(node => node.NodeId), recording.NamesEveryStep ? [] : PublishedChannels(measured)), around, depth);
    }

    /// The same for a channel that an exploration formula reads from elsewhere: for the steps that recorded it, and for each sequence of the program that publishes it.
    private static IEnumerable<KnownRuns> RunsOf(RecordingIndex recording, ProgramDraft program, string channel, IReadOnlyList<StoredSample> recorded)
    {
        return Sequences(program.Measure, around: 1, depth: 0).Prepend(new(recording.RepeatsOf(Producers(recorded), [channel]), Around: 1, Depth: 0));

        IEnumerable<KnownRuns> Sequences(IReadOnlyList<MeasureNode> nodes, long around, int depth)
        {
            var sequence = PlanCompiler.FlattenSections(nodes).ToArray();
            var runs = RunsOf(recording, sequence, around, depth);
            var inner = sequence.OfType<RepeatNode>().SelectMany(repeat => Sequences(repeat.Children, runs.Count, depth + 1));
            return PublishedChannels(sequence).Contains(channel) ? inner.Prepend(runs) : inner;
        }
    }

    /// The recorded events, indexed because every repeat of every step looks for its own.
    private sealed class RecordedMarks(IReadOnlyList<StoredEvent> events)
    {
        private readonly ILookup<(Guid?, int?), StoredEvent> _byRepeat = events.ToLookup(mark => (mark.LoopRunId, mark.IterationIndex));
        private readonly ILookup<Guid?, (StoredEvent Mark, int Order)> _byRun = events.Select((mark, order) => (mark, order)).ToLookup(item => item.mark.StepRunId);

        /// Per-execution overlays require recorded identity; unscoped marks remain global.
        public IReadOnlyList<StoredEvent> For(IReadOnlyList<StoredSample>? group)
        {
            if (group is null || group.Count == 0) return [];
            if (group[0].LoopRunId is { } loop) return [.. _byRepeat[(loop, group[0].IterationIndex)]];
            return [.. group.Select(sample => sample.StepRunId).Distinct().Where(run => run is not null)
                .SelectMany(run => _byRun[run]).OrderBy(item => item.Order).Select(item => item.Mark)];
        }
    }
}
