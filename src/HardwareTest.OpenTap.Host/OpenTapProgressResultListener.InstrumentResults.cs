using HardwareTest.Core.Runs;
using OpenTap;

namespace HardwareTest.OpenTap.Host;

internal sealed partial class ProgressResultListener
{
    private readonly System.Collections.Concurrent.ConcurrentDictionary<CommissioningKey, string> _commissioning = new();
    private readonly HashSet<CommissioningKey> _published = [];
    private readonly List<CommissioningEvidence> _definitions;
    private readonly List<CommissioningUse> _uses;

    private CommissioningUse RecordUse(CommissioningKey key, Guid stepRunId, Guid? stepId, string? publicationId)
    {
        var use = new CommissioningUse(key, stepRunId, stepId, publicationId);
        var registered = Resolve(key);
        lock (_published)
        {
            var definition = _published.Add(key) ? registered : null;
            if (definition is not null) _definitions.Add(definition);
            _uses.Add(use);
            _export?.WriteCommissioning(use, definition);
        }
        return use;
    }

    private CommissioningUse? RecordStepCommissioning(TestStepRun step)
    {
        if (step.Parameters["HardwareTestHostCommissioning", "HardwareTest"] is not string digest
            || !digest.StartsWith(CommissioningKey.Prefix, StringComparison.Ordinal))
        {
            return null;
        }
        try
        {
            var address = (string)step.Parameters["HardwareTestEndpoint", "HardwareTest"];
            var driver = (string)step.Parameters["HardwareTestDriverId", "HardwareTest"];
            return RecordUse(new(address, driver, digest[CommissioningKey.Prefix.Length..]), step.Id, step.TestStepId, null);
        }
        catch (Exception)
        {
            RejectInstrumentPublication("commissioning");
            return null;
        }
    }

    internal void RegisterCommissioning(CommissioningKey key, string text) => _commissioning.TryAdd(key, text);

    private CommissioningEvidence Resolve(CommissioningKey key)
    {
        if (!_commissioning.TryGetValue(key, out var definition))
            throw new InvalidDataException("Unregistered instrument commissioning reference.");
        return new(1, key, definition);
    }

    private string? _instrumentPublicationError;
    internal string? InstrumentPublicationError => Volatile.Read(ref _instrumentPublicationError);
    private void RejectInstrumentPublication(string name)
    {
        var failure = "Invalid reserved instrument result publication: " + name[..Math.Min(name.Length, 256)];
        if (Interlocked.CompareExchange(ref _instrumentPublicationError, failure, null) is null)
        { try { _instrumentPublicationFailure?.Invoke(failure); } catch { /* The retained error remains authoritative if a host sink fails. */ } }
    }
    private void PublishInstrumentResult(ResultTable result, Guid stepRunId)
    {
        result = InstrumentResultTables.Snapshot(result);
        var received = _clock.UtcNow;
        var producer = ResultProducer(stepRunId);
        var path = _resolvePath(producer.Id ?? "", producer.Name) ?? string.Empty;
        var rows = InstrumentResultTables.Read(result, received, _executions.GetValueOrDefault(stepRunId)?.StepRun, Resolve);
        if (rows[0].InstrumentResult is { Commissioning: { } key } first)
        {
            _ = RecordUse(key, stepRunId, _executions.GetValueOrDefault(stepRunId)?.Producer, first.PublicationId);
        }
        foreach (var sample in rows)
        {
            sample.StepPath = path;
            sample.IsScalar = !sample.IsCapture;
            StampExecution(sample, stepRunId);
        }
        _samples.AddRange(rows);
        if (rows[0].InstrumentResult is { } publication) _export?.WriteInstrumentPublication(stepRunId, result, received, publication);
        if (rows[0].IsCapture)
        {
            if (_progress is null) return;
            foreach (var batch in rows.Chunk(128))
            {
                _progress.Report(new OpenTapProgress
                {
                    Message = "Instrument capture",
                    StepId = producer.Id,
                    StepName = producer.Name,
                    StepPath = path,
                    CaptureSamples = [.. batch.Select(sample => MeasurementSampleEvent.FromStored(sample, sample.SampleIndex ?? 0))],
                    OverallPercent = OverallPercent
                });
            }
            return;
        }

        var reading = rows[0];
        ObserveRow(stepRunId, reading, evaluated: false);
        var detail = reading.InstrumentStatus == "Overload"
            ? $"{reading.Channel} — Overload: no valid measurement ({reading.Unit}). Check the signal and configured range before retrying."
            : FormatSampleKey(reading);
        if (reading.InstrumentStatus == "Overload")
        {
            _measurementOutcomes[stepRunId] = detail;
            if (_completedSteps.TryGetValue(stepRunId, out var completed)) completed.OutcomeDetail = detail;
        }
        if (producer.Id is not null) _updateNode(producer.Id, producer.Name, producer.Status, producer.Verdict, detail);
        _progress?.Report(new OpenTapProgress
        {
            Message = detail,
            StepId = producer.Id,
            StepName = producer.Name,
            StepPath = path,
            KeyValue = detail,
            Sample = reading.InstrumentStatus == "Overload" ? null : MeasurementSampleEvent.FromStored(reading),
            OverallPercent = OverallPercent
        });
    }
}
