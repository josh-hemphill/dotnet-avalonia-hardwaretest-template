using System.Runtime.CompilerServices;
using HardwareTest.FormulaEngine;
using OpenTap;

namespace HardwareTest.OpenTap.Plugins.Basic;

/// Captures only the latest execution of each producer within the current plan/iteration.
internal sealed class SampleTableCapture : IResultSink
{
    private readonly object _sync = new();
    // Trusted Basic repeat boundaries clear descendant captures even when a producer
    // is skipped. Unknown composite execution boundaries are rejected during retrieval.
    private static readonly ConditionalWeakTable<TestPlanRun, List<SampleTableCapture>> Captures = [];
    // Kept by channel and by the run that published it, and with the channels of each producer:
    // a check in a long repeat must not walk through every other sample of the plan.
    private readonly Dictionary<string, List<(TestStepRun Run, List<(string Channel, double Value, double ElapsedMs)> Rows)>> _published = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<Guid, HashSet<string>> _channels = [];
    private readonly Dictionary<Guid, (Guid TestStepId, Guid Parent)> _runs = [];

    // RepeatLoop drains queued results before clearing its descendants. Clearing even when a
    // producer is skipped prevents a later iteration from consuming that producer's old rows.
    internal static void BeginIteration(TestPlanRun planRun, ITestStepParent loop)
    {
        if (!Captures.TryGetValue(planRun, out var captures))
        {
            return;
        }

        var ids = DescendantIds(loop).ToHashSet();
        lock (captures)
        {
            foreach (var capture in captures)
            {
                lock (capture._sync)
                {
                    capture.Forget(ids);
                    // Results have drained and descendant rows are gone. Their old
                    // execution ancestry is no longer needed by any live sample.
                    foreach (var runId in capture._runs.Where(pair => ids.Contains(pair.Value.TestStepId))
                                 .Select(pair => pair.Key).ToArray())
                    {
                        _ = capture._runs.Remove(runId);
                    }
                }
            }
        }
    }

    private static IEnumerable<Guid> DescendantIds(ITestStepParent parent)
    {
        foreach (var child in parent.ChildTestSteps)
        {
            yield return child.Id;
            foreach (var id in DescendantIds(child))
            {
                yield return id;
            }
        }
    }

    public void OnTestPlanRunStart(TestPlanRun planRun)
    {
        lock (_sync)
        {
            _published.Clear();
            _channels.Clear();
            _runs.Clear();
        }

        var captures = Captures.GetOrCreateValue(planRun);
        lock (captures)
        {
            if (!captures.Contains(this))
            {
                captures.Add(this);
            }
        }
    }

    public void OnTestPlanRunCompleted(TestPlanRun planRun)
    {
    }

    public void OnTestStepRunStart(TestStepRun stepRun)
    {
        lock (_sync)
        {
            Forget([stepRun.TestStepId]);
            _runs[stepRun.Id] = (stepRun.TestStepId, stepRun.Parent);
        }
    }

    private void Forget(HashSet<Guid> producers)
    {
        var channels = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var producer in producers) if (_channels.Remove(producer, out var published)) channels.UnionWith(published);
        foreach (var channel in channels) _ = _published[channel].RemoveAll(entry => producers.Contains(entry.Run.TestStepId));
    }

    public void OnTestStepRunCompleted(TestStepRun stepRun)
    {
    }

    public void OnResultPublished(TestStepRun run, ResultTable result)
    {
        if (result is null || !string.Equals(result.Name, "Sample", StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        var channelCol = result.Columns.FirstOrDefault(c => c.Name == "Channel");
        var valueCol = result.Columns.FirstOrDefault(c => c.Name == "Value");
        var elapsedCol = result.Columns.FirstOrDefault(c => c.Name == "ElapsedMs");
        lock (_sync)
        {
            // A table without a Value column still says that a sample was taken, so its rows count as missing numbers.
            for (var i = 0; i < (valueCol?.Data.Length ?? result.Rows); i++)
            {
                var value = ResultCell.Number(valueCol?.Data.GetValue(i));
                var channel = channelCol is null
                    ? string.Empty
                    : Convert.ToString(channelCol.Data.GetValue(i)) ?? string.Empty;
                var elapsed = ResultCell.Number(elapsedCol?.Data.GetValue(i));
                if (!_published.TryGetValue(channel, out var entries)) _published[channel] = entries = [];
                if (!_channels.TryGetValue(run.TestStepId, out var channels)) _channels[run.TestStepId] = channels = new(StringComparer.OrdinalIgnoreCase);
                // A producer that is new to the channel has no entry to look for, and the entry of one that is not new was added last.
                var rows = channels.Add(channel) ? null : entries.FindLast(entry => entry.Run.Id == run.Id).Rows;
                if (rows is null) entries.Add((run, rows = []));
                rows.Add((channel, value, elapsed));
            }
        }
    }

    public IReadOnlyList<(string Channel, double Value, double ElapsedMs)> RowsFor(string channel, TestStepRun consumer, ITestStep consumerStep, Guid? producerStepId = null)
        => Rows(channel, consumer, consumerStep)
            .Where(row => producerStepId is null || row.Publisher.TestStepId == producerStepId)
            .Select(row => (row.Channel, row.Value, row.ElapsedMs))
            .ToArray();

    /// Whether a step in the consumer's scope has published this channel.
    public bool HasChannel(string channel, TestStepRun consumer, ITestStep consumerStep) => Rows(channel, consumer, consumerStep).Count > 0;

    /// Refuses a channel that two steps published: joining their samples, or leaving some out, would hide which one was measured.
    /// Several Publish Timed Sample steps can make up one series for a filter.
    public void RequireOnePublisher(string channel, TestStepRun consumer, ITestStep consumerStep, bool joinTimedSamples = false)
        => RequireOnePublisher(channel, Rows(channel, consumer, consumerStep), joinTimedSamples);

    private static void RequireOnePublisher(string channel, IReadOnlyList<(string Channel, double Value, double ElapsedMs, TestStepRun Publisher)> rows, bool joinTimedSamples = false)
    {
        var publishers = rows.Select(row => row.Publisher).DistinctBy(run => run.TestStepId).ToArray();
        if (publishers.Length > 1 && !(joinTimedSamples && publishers.All(run => run.TestStepTypeName == typeof(PublishTimedSampleStep).AssemblyQualifiedName)))
            throw new InvalidOperationException($"channel '{channel}' was published by more than one step; give each step its own channel");
    }

    /// One channel for a formula.
    public FormulaSeries SeriesFor(string channel, TestStepRun consumer, ITestStep consumerStep)
    {
        var rows = Rows(channel, consumer, consumerStep);
        RequireOnePublisher(channel, rows);
        return new FormulaSeries([.. rows.Select(row => row.Value)], [.. rows.Select(row => row.ElapsedMs)]);
    }

    private IReadOnlyList<(string Channel, double Value, double ElapsedMs, TestStepRun Publisher)> Rows(string channel, TestStepRun consumer, ITestStep consumerStep)
    {
        var plan = RequireKnownExecutionBoundary(consumerStep);
        var sectionIds = SectionIds(plan).ToHashSet();
        lock (_sync)
        {
            return !_published.TryGetValue(channel, out var entries) ? [] : [.. entries
                .Where(entry => SameExecutionScope(entry.Run, consumer, sectionIds))
                .SelectMany(entry => entry.Rows.Select(row => (row.Channel, row.Value, row.ElapsedMs, entry.Run)))];
        }
    }

    private static TestPlan RequireKnownExecutionBoundary(ITestStep consumer)
    {
        var parent = consumer.Parent;
        while (parent is ITestStep step)
        {
            if (step is not TestGroupStep and not RepeatLoopStep)
            {
                throw new InvalidOperationException(
                    "SAMPLE_SCOPE: unsupported execution boundary; place the producer and check in a Basic Test Group or Repeat Loop.");
            }

            parent = step.Parent;
        }
        if (parent is not TestPlan plan)
            throw new InvalidOperationException("SAMPLE_SCOPE: capture requires an attached TestPlan execution boundary.");
        return plan;
    }

    private static IEnumerable<Guid> SectionIds(ITestStepParent parent)
    {
        foreach (var child in parent.ChildTestSteps)
        {
            if (child is TestGroupStep { AuthoringSection: true }) yield return child.Id;
            foreach (var id in SectionIds(child)) yield return id;
        }
    }

    private bool SameExecutionScope(TestStepRun producer, TestStepRun consumer, HashSet<Guid> sectionIds)
        => ExecutionScope(producer, sectionIds) == ExecutionScope(consumer, sectionIds);

    private Guid ExecutionScope(TestStepRun run, HashSet<Guid> sectionIds)
    {
        // Only named authoring sections are transparent. Keep the actual enclosing
        // execution identity, so repeats and imported groups remain isolated.
        var parent = run.Parent;
        while (_runs.TryGetValue(parent, out var group) && sectionIds.Contains(group.TestStepId))
            parent = group.Parent;
        return parent;
    }
}
