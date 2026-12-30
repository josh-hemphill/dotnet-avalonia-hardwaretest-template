using HardwareTest.Core.Runs;
using HardwareTest.OpenTap.Plugins.Basic;
using Repeat = (System.Guid? LoopRunId, string? LoopPath, int? Iteration);
using SampleGroups = System.Collections.Generic.IReadOnlyList<System.Collections.Generic.IReadOnlyList<HardwareTest.Core.Runs.StoredSample>>;

namespace HardwareTest.Authoring;

public static partial class BoardPreviewBuilder
{
    /// One pass over a program in the order of its steps, with a recording or with example values. A step gets one tile for each repeat.
    private sealed class Evaluation(ProgramDraft program, TestRunRecord? recording)
    {
        private readonly RecordingIndex? _index = recording is null ? null : new(recording);
        private readonly RecordedMarks? _marks = recording is null ? null : new(recording.Events);
        private readonly StepResults? _results = recording is null ? null : new(recording);

        // What each formula or filter gave; null while it has given nothing.
        private readonly Dictionary<Guid, SampleGroups?> _calculated = [];

        private readonly Lazy<ILookup<string, Guid>> _measuring = new(() => AllSteps(program.Measure).Where(IsMeasured)
            .SelectMany(step => PublishedChannels([step]), (step, channel) => (step.NodeId, Channel: channel)).ToLookup(item => item.Channel, item => item.NodeId, StringComparer.OrdinalIgnoreCase));

        // An older recording gives only the names of the steps.
        private readonly Lazy<(HashSet<Guid> Ids, ILookup<string, Guid> ByName)> _measuringSteps = new(() =>
        {
            var steps = AllSteps(program.Measure).Where(IsMeasured).ToArray();
            return ([.. steps.Select(step => step.NodeId)], steps.ToLookup(step => RecordingIndex.LastName(StepName(step)), step => step.NodeId));
        });

        // The steps that calculate, with the channel that is calculated here. An imported step that calculates has none.
        private readonly Lazy<(Guid Id, string Name, string? Channel)[]> _calculating = new(() => [.. AllSteps(program.Measure).SelectMany(step => step switch
        {
            MetricNode { Metric: var metric } => IsCalculated(metric) ? [(step.NodeId, metric.Name, metric.ChannelKey)] : [],
            RawStepNode raw => PlanCompiler.CalculatingSteps(raw).Select(xml => (xml.Parent is null ? raw.NodeId : (Guid?)xml.Attribute("Id") ?? Guid.Empty, PlanCompiler.SerializedStepName(xml), (string?)null)),
            _ => Enumerable.Empty<(Guid, string, string?)>(),
        })]);

        // Steps that publish samples, and not only a single result.
        private readonly Lazy<HashSet<Guid>> _sampling = new(() => [.. AllSteps(program.Measure).Where(PublishesSamples).Select(step => step.NodeId)]);

        // The program as it would be saved, without the formulas that are only for exploration.
        private readonly Lazy<IReadOnlyList<MeasureNode>> _saved = new(() => AuthoringFormulaDeployment.Project(program).Measure);

        private readonly Lazy<IReadOnlySet<string>> _repeatedChannels = new(() => PlanCompiler.RepeatedChannelKeys(program.Measure));

        // Steps inside an imported step. On the bench, a check outside that step cannot read what they publish.
        private readonly Lazy<HashSet<Guid>> _isolated = new(() => [.. AllSteps(program.Measure).OfType<RawStepNode>().SelectMany(PlanCompiler.NestedSteps)]);

        private readonly List<BoardPreviewTile> _tiles = [];

        public List<BoardPreviewTile> Run()
        {
            Evaluate(program.Measure, around: 1, depth: 0);
            return _tiles;
        }

        /// Steps that can read each other's channels: those of the program, or those of one repeat.
        private sealed record Sequence(IReadOnlyList<MetricDraft> Metrics, KnownRuns Runs, SequenceChannels Available)
        {
            private readonly Dictionary<string, HashSet<Guid>> _publishers = new(StringComparer.OrdinalIgnoreCase);
            private readonly HashSet<Guid> _timed = [];

            /// Steps that have not run yet at this point.
            public HashSet<Guid> Later { get; } = [];

            /// Why a channel has no usable samples.
            public Dictionary<string, string> Problems { get; } = new(StringComparer.OrdinalIgnoreCase);

            public void Publishes(string channel, Guid step, bool timed = false)
            {
                if (!_publishers.TryGetValue(channel, out var steps)) _publishers[channel] = steps = [];
                _ = steps.Add(step);
                if (timed) _ = _timed.Add(step);
            }

            public IReadOnlyCollection<Guid> PublishersOf(string channel) => _publishers.GetValueOrDefault(channel) ?? [];

            /// Several steps publish the channel. Only a filter can read it then, and only when each step adds one timed sample to the series.
            public bool IsShared(string channel, bool byFilter) => PublishersOf(channel) is { Count: > 1 } steps && !(byFilter && steps.All(_timed.Contains));
        }

        private void Evaluate(IReadOnlyList<MeasureNode> nodes, long around, int depth)
        {
            // Sections organize the sequence without introducing a new dataflow scope.
            var steps = PlanCompiler.FlattenSections(nodes).ToArray();
            var sequence = new Sequence([.. steps.OfType<MetricNode>().Select(node => node.Metric)], RunsOf(_index, steps, around, depth), new(_index));
            sequence.Later.UnionWith(steps.Select(step => step.NodeId));
            foreach (var step in steps)
            {
                _ = sequence.Later.Remove(step.NodeId);
                if (step is RepeatNode repeat) Evaluate(repeat.Children, sequence.Runs.Count, depth + 1);
                else if (step is MetricNode metric) Evaluate(metric, sequence);
                else if (step is RawStepNode raw && AddRaw(raw, recording, _index, _marks, sequence.Available, _tiles) is { } published) sequence.Publishes(published.Channel, raw.NodeId, published.Timed);
            }
        }

        private void Evaluate(MetricNode node, Sequence sequence)
        {
            var metric = node.Metric;
            try
            {
                if (recording is not null) RunDatasetCatalog.RequirePreviewSamples(recording);
                if (recording is not null && !string.IsNullOrWhiteSpace(recording.PlanId) && !string.Equals(recording.PlanId, program.PlanId, StringComparison.OrdinalIgnoreCase))
                    throw new AuthoringWorkspaceException("Recording belongs to another program.");
                if (recording is null) PlanCompiler.RequireCompleteInput(node.NodeId, program.AuthoringState.IncompleteNumericText);
                if (!PlanCompiler.PreviewEnabled(metric))
                {
                    // Disabled nodes do not replace a preceding enabled publisher's binding.
                    Add(node, MetricPreviewBuilder.Empty with { ChannelKey = metric.ChannelKey, YUnit = metric.YUnit, Note = "Step is disabled in the source plan." }, recording is null ? "Example" : "Recording");
                }
                else if (Inputs(metric) is { Count: > 0 } inputs) Calculate(node, inputs, sequence);
                else Acquire(node, sequence);
            }
            catch (Exception error) when (error is InvalidOperationException || IsPreviewIssue(error))
            {
                sequence.Publishes(metric.ChannelKey, node.NodeId);
                sequence.Available.Set(metric.ChannelKey, []);
                sequence.Problems[metric.ChannelKey] = error.Message;
                Add(node, MetricPreviewBuilder.Empty with { ChannelKey = metric.ChannelKey, YUnit = metric.YUnit, Note = error.Message }, recording is null ? "Example" : "Recording");
            }
        }

        private void Acquire(MetricNode node, Sequence sequence)
        {
            var metric = node.Metric;
            if (metric.Source is ExpressionAlgorithm)
                throw new AuthoringWorkspaceException(MetricPreviewBuilder.From(metric, sequence.Metrics, new Dictionary<string, IReadOnlyList<StoredSample>>()).Note ?? "A formula must read a channel.");
            var step = PlanCompiler.PreviewStep(metric);
            var timed = step is PublishTimedSampleStep;
            sequence.Publishes(metric.ChannelKey, node.NodeId, timed);
            var groups = _index is null ? [Example(metric)]
                : PlanCompiler.SampleChannel(step) is null ? RunDatasetBinder.SeriesForProducer(_index, metric.ChannelKey, node.NodeId, channel: null, metric.Name)
                : RunDatasetBinder.SeriesForAuthored(_index, metric.ChannelKey, node.NodeId, metric.Name);
            if (groups.Count == 0) throw new AuthoringWorkspaceException($"Missing recording channel '{metric.ChannelKey}' for this acquisition.");
            // Recorded samples stay visible while a limit is being typed, but the previous limit must not judge them.
            var unfinished = PlanCompiler.IncompleteInput(node.NodeId, program.AuthoringState.IncompleteNumericText);
            foreach (var group in groups)
            {
                var preview = MetricPreviewBuilder.From(metric, sequence.Metrics, new Dictionary<string, IReadOnlyList<StoredSample>>(StringComparer.OrdinalIgnoreCase) { [metric.ChannelKey] = group });
                Add(node, preview with
                {
                    Passed = unfinished is null ? PublisherVerdict(metric, group) : null,
                    YUnit = group[0].Unit ?? metric.YUnit,
                    Note = preview.CannedSamples.Count == 0 ? preview.Note : unfinished ?? (recording is null ? "Example data; no hardware execution." : "Recording samples; no hardware execution.")
                }, Describe(group[0], recording is null), group);
            }

            if (!sequence.Available.Publish(metric.ChannelKey, metric.ChannelKey, groups, timed))
                sequence.Problems[metric.ChannelKey] = "its step recorded several results under this name, but no samples.";
        }

        private void Calculate(MetricNode node, IReadOnlyList<string> inputs, Sequence sequence)
        {
            var metric = node.Metric;
            _calculated[node.NodeId] = null;
            var combines = CombinesPublishers(metric);
            var shared = inputs.FirstOrDefault(input => sequence.IsShared(input, byFilter: combines));
            var joined = inputs.Where(input => sequence.PublishersOf(input).Count > 1).ToHashSet(StringComparer.OrdinalIgnoreCase);
            sequence.Publishes(metric.ChannelKey, node.NodeId);
            if (recording is null && RecipeOf(metric) == FormulaRecipe.ChannelAverage && PlanCompiler.ScalarMeanPreviewExample(FormulaDeploymentClassifier.DeploymentContext(metric, program, node.NodeId), metric.ChannelKey, node.NodeId) is not null)
            {
                Add(node, MetricPreviewBuilder.FromInGraph(metric, program, node.NodeId), "Example");
                return;
            }

            PlanCompiler.RequireCompleteInput(node.NodeId, program.AuthoringState.IncompleteNumericText);
            // Exploration formulas are never deployed. They read the whole recording wherever they stand, also channels that the bench check cannot read.
            // Only a series that several steps make up is read in the sequence of the filter that joins them.
            var explored = IsExplored(node);
            var everywhere = (recording is null || !explored ? [] : inputs.Where(input => !joined.Contains(input)))
                .ToDictionary(input => input, input => Everywhere(node, input), StringComparer.OrdinalIgnoreCase);
            // Recordings supply values, never a substitute for compiler publisher capabilities or scope.
            if (!explored)
                PlanCompiler.ValidateFormulaInput(_saved.Value, metric.ChannelKey, program.AuthoringState, node.NodeId);
            if (metric.Source is ExpressionAlgorithm expression)
            {
                // The compiler's validation above does not reach an exploration formula or one without limits.
                FormulaLowerer.RequireDistinctNames(FormulaParser.Parse(expression.Source), name => sequence.Available.Contains(name) || (explored && IsChannelOfAnother(node, name)));
                // A filter that is saved runs at the sample period of its bench step. Only an exploration formula follows the clock of the recording.
                if (combines && !explored) metric = metric with { Source = FormulaLowerer.Lower(expression, metric.Limits) };
            }

            // On the bench a check does not read what these steps publish. An exploration formula reads the whole recording.
            bool Unread(Guid step) => !explored && (_isolated.Value.Contains(step) || sequence.Later.Contains(step));
            if (shared is not null) throw RunDatasetBinder.SharedChannel(shared);
            if (_index is not null)
            {
                foreach (var input in inputs)
                    RunDatasetBinder.RequireOneProducer(_index, input, Unread, combines ? [.. sequence.PublishersOf(input)] : []);
            }

            var series = inputs.ToDictionary(input => input, input => everywhere.GetValueOrDefault(input) ?? sequence.Available.Read(input) ?? [], StringComparer.OrdinalIgnoreCase);
            var key = inputs[0];
            if (series[key].Count == 0)
            {
                if (recording is null && MetricPreviewBuilder.FromInGraph(metric, program, node.NodeId) is { CannedSamples.Count: > 0 } example)
                {
                    Add(node, example, "Example");
                    return;
                }

                throw new AuthoringWorkspaceException($"{AuthoringCompileCodes.FormulaEval}: Missing input channel '{key}' for '{metric.ChannelKey}'{(sequence.Problems.GetValueOrDefault(key) is { } problem ? $": {problem}" : ".")}");
            }

            if (_index is not null)
            {
                // The program does not show every channel that its steps publish. The recording does.
                var repeats = series[key].Select(group => RunDatasetBinder.RepeatOf(group[0])).ToHashSet();
                // The bench calculates once in each repeat, from everything that was measured in it.
                if (repeats.Count < series[key].Count) throw RunDatasetBinder.UnknownRun();
                foreach (var input in inputs)
                {
                    HashSet<Guid> publishers = [.. sequence.PublishersOf(input), .. everywhere.ContainsKey(input) ? _measuring.Value[input] : []];
                    if (RunDatasetBinder.HasSamples(_index, input, sample => MeasuredBy(sample) is { Count: > 0 } steps && !steps.Any(publishers.Contains) && !steps.All(Unread), repeats)
                        // An exploration filter that joins steps may not leave out what any step gave in another repeat.
                        || (explored && joined.Contains(input) && RunDatasetBinder.HasSamples(_index, input, sample => !repeats.Contains(RunDatasetBinder.RepeatOf(sample)))))
                        throw RunDatasetBinder.RecordedByAnother(input);
                }

                // What the program calculates is known, also when the recording has an older name for it.
                if (!explored && metric.Source is ExpressionAlgorithm check)
                {
                    FormulaLowerer.RequireDistinctNames(FormulaParser.Parse(check.Source), name => RunDatasetBinder.HasSamples(_index, name,
                        sample => sample.ProducerStepId is not { } step || !(Unread(step) || _calculated.ContainsKey(step)), repeats));
                }
            }

            // Channels combine only within one repeat, as on the bench.
            var others = inputs.Skip(1).Select(other => (Key: other, ByRepeat: series[other].ToLookup(group => RunDatasetBinder.RepeatOf(group[0])))).ToArray();
            var groups = new List<IReadOnlyList<StoredSample>>();
            foreach (var input in series[key])
            {
                var bound = new Dictionary<string, IReadOnlyList<StoredSample>>(StringComparer.OrdinalIgnoreCase) { [key] = input };
                foreach (var other in others)
                {
                    if (other.ByRepeat[RunDatasetBinder.RepeatOf(input[0])].ToArray() is not [var match])
                        throw new AuthoringWorkspaceException($"{AuthoringCompileCodes.FormulaEval}: Missing or ambiguous input channel '{other.Key}'.");
                    bound[other.Key] = match;
                }

                groups.Add(CalculateRepeat(node, metric, sequence, input, bound));
            }

            var decided = groups.Select(group => RunDatasetBinder.RepeatOf(group[0])).ToHashSet();
            if (others.Any(other => other.ByRepeat.Any(group => !decided.Contains(group.Key)))) throw RunDatasetBinder.MissingInRepeat(key);
            if (recording is not null) RequireEveryRepeat(decided, sequence, series, everywhere);
            sequence.Available.Set(metric.ChannelKey, groups);
            _calculated[node.NodeId] = groups;
        }

        /// Adds the tile for one repeat and returns what the formula gave there.
        private StoredSample[] CalculateRepeat(MetricNode node, MetricDraft metric, Sequence sequence, IReadOnlyList<StoredSample> input, Dictionary<string, IReadOnlyList<StoredSample>> bound)
        {
            var preview = MetricPreviewBuilder.From(metric, sequence.Metrics, bound);
            if (preview.CannedSamples.Count == 0) throw new AuthoringWorkspaceException(preview.Note ?? "Calculation has no samples.");
            var first = input[0];
            var (oneStep, oneRun) = (input.All(sample => sample.ProducerStepId == first.ProducerStepId), input.All(sample => sample.StepRunId == first.StepRunId));
            var calculated = preview.CannedSamples.Select((value, index) => new StoredSample
            {
                Channel = metric.ChannelKey,
                MetricKey = metric.ChannelKey,
                Value = value,
                Unit = preview.YUnit,
                DisplayRole = metric.DisplayRole,
                ElapsedMs = index < preview.SampleElapsedMs.Count ? preview.SampleElapsedMs[index] : null,
                ProducerStepId = oneStep ? first.ProducerStepId : null,
                StepRunId = oneRun ? first.StepRunId : null,
                LoopRunId = first.LoopRunId,
                LoopPath = first.LoopPath,
                IterationIndex = first.IterationIndex,
            }).ToArray();
            Add(node, preview with { Note = recording is null ? null : preview.Note }, recording is null ? "Example" : "Computed offline from " + Describe(first, false), input, calculated,
                RecordedLimits(metric, bound));
            return calculated;
        }

        /// The limits of the first input that was recorded with any, in the order in which the source declares its inputs.
        private static (double?, double?) RecordedLimits(MetricDraft metric, Dictionary<string, IReadOnlyList<StoredSample>> bound)
            => (metric.Source is ExpressionAlgorithm expression ? expression.InputChannelKeys : []).OfType<string>().Concat(bound.Keys)
                .Select(input => bound.GetValueOrDefault(input)?[0]).Where(sample => sample is { LimitLow: not null } or { LimitHigh: not null })
                .Select(sample => (sample!.LimitLow, sample.LimitHigh)).FirstOrDefault();

        /// The bench decides every repeat, so one that is known to have run must have been decided here too.
        private void RequireEveryRepeat(HashSet<Repeat> decided, Sequence sequence, Dictionary<string, SampleGroups> series, Dictionary<string, SampleGroups> everywhere)
        {
            foreach (var (channel, groups) in series)
            {
                if (!everywhere.ContainsKey(channel)) sequence.Runs.Require(decided, channel);
                else foreach (var runs in RunsOf(_index!, program, channel, [.. groups.SelectMany(group => group)])) runs.Require(decided, channel);
                // Formulas and filters only pass on what other steps measured, so how often they ran says nothing.
                _results!.RequireSamples(channel, groups, everywhere.ContainsKey(channel) ? _measuring.Value[channel] : sequence.PublishersOf(channel).Where(step => !_calculated.ContainsKey(step)));
            }
        }

        /// A channel for an exploration formula, from every repeat that recorded it.
        /// What the program calculates is taken from that calculation: the recording may hold what an older formula or filter gave.
        private SampleGroups Everywhere(MetricNode formula, string channel)
        {
            var formulas = _calculating.Value.Where(step => step.Id != formula.NodeId && SameChannel(step.Channel, channel)).ToArray();
            if (formulas.Length == 0)
            {
                // A step that measures samples may have shown another result under this name when it had another function.
                var recorded = RunDatasetBinder.SeriesByRepeat(_index!, channel, sample => RunDatasetBinder.IsSampleOf(_index!, sample, channel) || !MeasuredBy(sample).Any(_sampling.Value.Contains));
                var calculating = _calculating.Value.Select(step => step.Id).ToHashSet();
                var steps = recorded.SelectMany(group => group).Where(sample => MeasuredBy(sample).All(calculating.Contains)).Select(RecordingIndex.StepOf).ToHashSet();
                foreach (var (id, name, now) in _calculating.Value)
                {
                    if (!steps.Any(step => step.Id is { } recorder ? recorder == id : RecordingIndex.LastName(step.Path) == RecordingIndex.LastName(name))) continue;
                    throw new AuthoringWorkspaceException($"{AuthoringCompileCodes.FormulaEval}: '{channel}' holds what '{name}' gave when this recording was made. "
                        + (now is null ? "That step is kept as imported and is not calculated again, so read the channel that it reads." : $"Read '{now}', which is calculated again."));
                }

                return recorded;
            }

            if (_measuring.Value.Contains(channel)) throw RunDatasetBinder.SharedChannel(channel);
            var groups = formulas.SelectMany(step => _calculated.GetValueOrDefault(step.Id)
                ?? throw new AuthoringWorkspaceException($"{AuthoringCompileCodes.FormulaEval}: Missing input channel '{channel}': '{step.Name}', which calculates it, comes later or could not be calculated.")).ToArray();
            return groups.DistinctBy(group => RunDatasetBinder.RepeatOf(group[0])).Count() == groups.Length ? groups : throw RunDatasetBinder.SharedChannel(channel);
        }

        /// The steps of the program that may have recorded this sample. Formulas and filters are left out: what they give now is calculated.
        private IReadOnlyCollection<Guid> MeasuredBy(StoredSample sample)
            => sample.ProducerStepId is not { } step ? [.. _measuringSteps.Value.ByName[RecordingIndex.LastName(sample.StepPath)]]
                : _measuringSteps.Value.Ids.Contains(step) ? [step] : [];

        /// Whether any other step of the program publishes this channel, or the recording has it, also when the results show it under another name.
        /// What the recording holds under the name of the formula itself may be an earlier result of it.
        private bool IsChannelOfAnother(MetricNode formula, string name)
            => PublishedChannels(AllSteps(program.Measure).Where(step => step.NodeId != formula.NodeId)).Contains(name)
                || (_index is not null && !SameChannel(formula.Metric.ChannelKey, name) && _index.Named(name).Any(RunDatasetBinder.MayBeRead));

        private bool IsExplored(MetricNode node) => program.AuthoringState.FormulaIntent.GetValueOrDefault(node.NodeId) == FormulaDeploymentIntent.Explore;

        private void Add(MetricNode node, MetricPreview preview, string scope, IReadOnlyList<StoredSample>? group = null, IReadOnlyList<StoredSample>? calculated = null, (double?, double?) limits = default)
        {
            // The plan cannot be saved while another step has the same channel, so this formula cannot pass on the bench.
            var withheld = IsCalculated(node.Metric) && !IsExplored(node) && _repeatedChannels.Value.Contains(node.Metric.ChannelKey.Trim()) ? PlanCompiler.DuplicateChannelKey(node.Metric.ChannelKey) : null;
            if (withheld is not null) preview = preview with { Passed = null, Note = string.IsNullOrEmpty(preview.Note) ? withheld : $"{preview.Note} {withheld}" };
            _tiles.Add(new(node.NodeId, node.Metric.Name, scope, preview, AuthoringPreviewChromeBuilder.From(preview, _marks?.For(group))) { Calculated = calculated ?? [], RecordedLimits = limits, Withheld = withheld });
        }
    }

    /// Every step, also those inside sections and repeats.
    internal static IReadOnlyList<MeasureNode> AllSteps(IEnumerable<MeasureNode> nodes)
        => [.. PlanCompiler.FlattenSections(nodes).SelectMany(node => node is RepeatNode repeat ? AllSteps(repeat.Children) : [node])];

    private static string StepName(MeasureNode node)
    {
        if (node is MetricNode metric) return metric.Metric.Name;
        try { return node is RawStepNode raw ? PlanCompiler.PreviewRawStep(raw).Name : string.Empty; }
        catch (Exception error) when (IsPreviewIssue(error)) { return string.Empty; /* The step's own tile reports this. */ }
    }

    private static HashSet<Guid> Producers(IEnumerable<StoredSample> samples) => [.. samples.Select(sample => sample.ProducerStepId).OfType<Guid>()];

    private static bool IsCalculated(MetricDraft metric) => metric.Source is ExpressionAlgorithm or TransferFunctionAlgorithm || Inputs(metric).Count > 0;

    /// Formulas and filters only pass on what other steps measured.
    private static bool IsMeasured(MeasureNode node) => node is RawStepNode || (node is MetricNode { Metric: { } metric } && !IsCalculated(metric));

    private static bool SameChannel(string? left, string right) => string.Equals(left, right, StringComparison.OrdinalIgnoreCase);
}
