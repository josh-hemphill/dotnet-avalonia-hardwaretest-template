using HardwareTest.Core.Runs;
using HardwareTest.OpenTap.Plugins.Basic;
using Repeat = (System.Guid? LoopRunId, string? LoopPath, int? Iteration);

namespace HardwareTest.Authoring;

/// Groups a run's published samples by their names, preserving publication order.
public static class RunDatasetBinder
{
    /// Only the requested producer contributes; executions and repeat iterations remain separate.
    /// `channel` is the name under which the step publishes samples, or null when it publishes other results.
    public static IReadOnlyList<IReadOnlyList<StoredSample>> SeriesForProducer(TestRunRecord run, string key, Guid producer, string? channel = null)
    {
        RunDatasetCatalog.RequireNoWorkerLoss(run);
        return SeriesForProducer(new RecordingIndex(run), key, producer, channel);
    }

    internal static IReadOnlyList<IReadOnlyList<StoredSample>> SeriesForProducer(RecordingIndex run, string name, Guid producer, string? channel, string? stepName = null)
    {
        var candidates = run.OfStep(name, producer, stepName);
        return Separate(channel is null ? candidates : SamplesOf(candidates, channel));
    }

    /// What a step that Authoring can edit recorded. When Authoring opens a plan from another editor, such a step takes the name that the results
    /// show for its channel, so a recording of the original plan has the samples under their former channel.
    internal static IReadOnlyList<IReadOnlyList<StoredSample>> SeriesForAuthored(RecordingIndex run, string channel, Guid producer, string stepName)
    {
        var candidates = run.OfStep(channel, producer, stepName);
        var samples = SamplesOf(candidates, channel);
        if (samples.Length > 0) return Separate(samples);
        if (run.IsUnclear(channel)) throw UnknownRun();
        return Separate([.. candidates.Where(sample => MayBeRead(sample) && IsSampleOf(run, sample, channel))]);
    }

    /// Whether a result that is shown under this name is a sample, and not a summary or another single result.
    /// Only samples have a time. An older recording does not say in another way that these are samples.
    internal static bool IsSampleOf(RecordingIndex run, StoredSample sample, string channel) => !sample.IsScalar && (Same(sample.Channel, channel) || run.HasTimes(sample));

    private static IReadOnlyList<IReadOnlyList<StoredSample>> Separate(StoredSample[] samples)
        => SeparateRuns(samples).GroupBy(sample => (RecordingIndex.StepOf(sample), sample.StepRunId, RepeatOf(sample)))
            .Select(group => (IReadOnlyList<StoredSample>)[.. group]).ToArray();

    /// The repeat a sample was recorded in. Samples outside a repeat share one key.
    internal static Repeat RepeatOf(StoredSample sample)
        => (sample.LoopRunId, sample.LoopPath, sample.IterationIndex);

    /// What a formula reads under this name, whichever step published it, for each repeat.
    internal static IReadOnlyList<IReadOnlyList<StoredSample>> SeriesByRepeat(RecordingIndex run, string name, Func<StoredSample, bool> readable)
    {
        IReadOnlyList<StoredSample>[] repeats = [.. SeparateRuns(ReadAs(name, run.Named(name).Where(readable))).GroupBy(RepeatOf).Select(group => (IReadOnlyList<StoredSample>)[.. group])];
        // Two runs of a step in one repeat are two results, and nothing says which one the formula means.
        return repeats.Any(group => group.Select(sample => (RecordingIndex.StepOf(sample), sample.StepRunId)).Distinct().CountBy(run => run.Item1).Any(step => step.Value > 1)) ? throw UnknownRun() : repeats;
    }

    /// Each run of a step belongs to one repeat, and a step always stands in the same loop, whose repeats are numbered from one.
    /// Samples that say otherwise would be judged apart from the others.
    private static StoredSample[] SeparateRuns(StoredSample[] rows)
    {
        if (rows.Where(sample => sample.StepRunId is not null).Select(sample => (sample.StepRunId, Repeat: RepeatOf(sample))).Distinct()
            .GroupBy(run => run.StepRunId).Any(repeats => repeats.Skip(1).Any())
            || rows.Any(sample => sample.IterationIndex < 1)
            || rows.Select(sample => (Step: RecordingIndex.StepOf(sample), sample.LoopPath, InLoop: sample.LoopRunId is not null, Numbered: sample.IterationIndex is not null)).Distinct()
                .GroupBy(loop => loop.Step).Any(loops => loops.Skip(1).Any())) throw UnknownRun();
        // Older recordings number the repeats of a loop, but do not say which run of the loop they belong to.
        // Where the numbers go back, a loop ran again, and its samples would look like more samples of the first run.
        return rows.Where(sample => sample.LoopRunId is null && sample.IterationIndex is not null).GroupBy(sample => (RecordingIndex.StepOf(sample), sample.LoopPath))
            .Any(loop => loop.Zip(loop.Skip(1)).Any(pair => pair.Second.IterationIndex < pair.First.IterationIndex)) ? throw UnknownRun() : rows;
    }

    /// What a formula reads under this name when the publisher is not known to publish samples. One result may be shown under any name.
    /// Of several, only the samples count: 100 percent is not a voltage. Recordings made before `IsScalar` do not say which rows are samples.
    internal static StoredSample[] ReadAs(string name, IEnumerable<StoredSample> rows) => ReadAs(name, Readable(rows));

    private static StoredSample[] ReadAs(string name, (StoredSample[] Rows, bool OneResult) readable)
        => readable.OneResult ? readable.Rows : Named(channel: name, readable.Rows);

    private static (StoredSample[] Rows, bool OneResult) Readable(IEnumerable<StoredSample> rows)
    {
        StoredSample[] results = [.. rows.Where(MayBeRead)];
        if (results.Any(sample => !sample.IsScalar)) results = [.. results.Where(sample => !sample.IsScalar)];
        return (results, results.All(sample => Same(sample.Channel, results[0].Channel)));
    }

    /// Whether samples that meet the condition were published under this name in one of these repeats, or anywhere.
    internal static bool HasSamples(RecordingIndex run, string name, Predicate<StoredSample> condition, IReadOnlySet<Repeat>? repeats = null)
        => SamplesOf(run.Named(name), name).Any(sample => condition(sample) && repeats?.Contains(RepeatOf(sample)) != false);

    /// A check on the bench reads neither a capture, which is a table of its own, nor a sample that was published without a channel name.
    internal static bool MayBeRead(StoredSample sample) => sample is { IsCapture: false, IsUnnamed: false };

    /// The program may have changed since the recording was made, so the recording itself must say that these are samples of the channel.
    /// A step can show other results under the same name, such as the summaries of a bit sweep, but their row still has their own name.
    private static StoredSample[] SamplesOf(IEnumerable<StoredSample> rows, string channel)
        => Named(channel, [.. rows.Where(sample => MayBeRead(sample) && !sample.IsScalar)]);

    private static StoredSample[] Named(string channel, StoredSample[] rows)
    {
        // Recordings made before `IsScalar` do not mark the summaries of a bit sweep. One of them may have the name of this channel.
        if (IsSummary(channel) && rows.Any(sample => !sample.IsScalar && !Same(sample.Channel, channel) && IsSummary(sample.Channel)))
            throw new AuthoringWorkspaceException($"{AuthoringCompileCodes.FormulaEval}: this recording does not say which results of '{channel}' are samples and which are summaries. Record the program again.");
        return [.. rows.Where(sample => sample.Channel.Length == 0 || Same(sample.Channel, channel))];
    }

    private static bool IsSummary(string channel) => SeriesComplianceModes.SummaryMetrics.Contains(channel, StringComparer.OrdinalIgnoreCase);

    private static bool Same(string left, string right) => string.Equals(left, right, StringComparison.OrdinalIgnoreCase);

    /// Two steps on one channel are refused, also when one of them is no longer in the program: joining or dropping samples would hide which one was measured.
    /// The formula does not read what an `unread` step published. The steps in `together` make up one series.
    internal static void RequireOneProducer(RecordingIndex run, string name, Predicate<Guid> unread, HashSet<Guid> together)
    {
        if (run.IsUnclear(name)) throw UnknownRun();
        foreach (var repeat in ReadAs(name, run.Named(name)).Where(sample => sample.ProducerStepId is not { } step || !unread(step)).GroupBy(RepeatOf))
        {
            var publishers = repeat.Select(RecordingIndex.StepOf).Distinct().ToArray();
            if (publishers.Length > 1 && (publishers.Length > together.Count || publishers.Any(step => step.Id is { } id && !together.Contains(id)))) throw RecordedByAnother(name);
        }
    }

    internal static AuthoringWorkspaceException SharedChannel(string channel)
        => new($"{AuthoringCompileCodes.FormulaEval}: channel '{channel}' was published by more than one step; give each step its own channel.");

    /// The program may have been corrected since then, but this recording cannot show what it gives now.
    internal static AuthoringWorkspaceException RecordedByAnother(string channel)
        => new($"{AuthoringCompileCodes.FormulaEval}: channel '{channel}' was published by more than one step when this recording was made; give each step its own channel and record the program again.");

    internal static AuthoringWorkspaceException MissingInRepeat(string channel)
        => new($"{AuthoringCompileCodes.FormulaEval}: Missing input channel '{channel}' in at least one repeat.");

    internal static AuthoringWorkspaceException UnknownRun()
        => new("This recording does not say clearly which run of which step its samples belong to. Record the program again.");

    /// Extra MetricKeys in the run are kept; missing InputChannelKeys fail at eval.
    public static IReadOnlyDictionary<string, IReadOnlyList<StoredSample>> SeriesByMetric(TestRunRecord run)
    {
        ArgumentNullException.ThrowIfNull(run);
        RunDatasetCatalog.RequireNoWorkerLoss(run);
        var index = new RecordingIndex(run);
        var read = new Dictionary<StoredSample[], (StoredSample[], bool)>();
        var series = new Dictionary<string, IReadOnlyList<StoredSample>>(StringComparer.OrdinalIgnoreCase);
        foreach (var name in index.Names.Where(name => !string.IsNullOrWhiteSpace(name)))
        {
            // Many names can belong to the same channels. They give the same samples, so these are looked through once.
            var samples = index.Named(name);
            if (!read.TryGetValue(samples, out var readable)) read[samples] = readable = Readable(samples);
            series[name] = ReadAs(name, readable);
        }

        return series;
    }
}
