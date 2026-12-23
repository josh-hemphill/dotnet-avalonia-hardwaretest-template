using System.Globalization;
using HardwareTest.Core.Spectra;

namespace HardwareTest.Authoring;

public sealed class SpectrumEnvelopeDraft(SpectrumEnvelope? source, bool writable)
{
    public string Id { get; set; } = source?.Id ?? string.Empty;
    public string Revision { get; set; } = (source is null ? 1L : (long)source.Revision + (writable ? 1 : 0)).ToString(CultureInfo.InvariantCulture);
    public string MetricKey { get; set; } = source?.MetricKey ?? string.Empty;
    public string CaptureProducer { get; set; } = source?.CaptureProducerStepId?.ToString() ?? string.Empty;
    public bool ScorePublishedPeaks { get; set; } = source?.ScoringBasis == SpectrumEnvelope.PublishedPeakBins;
    public IReadOnlyList<string> Units { get; } = ["dBV", "dBm"];
    public string Unit { get; set; } = source?.Unit ?? "dBV";
    public string EditedBy { get; set; } = writable ? string.Empty : source?.EditedBy ?? string.Empty;
    public string ChangeReason { get; set; } = writable ? string.Empty : source?.ChangeReason ?? string.Empty;
    public string Knots { get; set; } = string.Join(Environment.NewLine,
        (source?.Knots ?? []).Where(row => row is not null).Select(row => FormattableString.Invariant($"{row.Hz:R}\t{row.Golden:R}\t{row.Lower:R}\t{row.Upper:R}")));
    public string Bands { get; set; } = string.Join(Environment.NewLine,
        (source?.Bands ?? []).Where(row => row is not null).Select(FormatBand));

    public string FrequencyPreviewValue { get; set; } = string.Empty;
    public IReadOnlyList<string> FrequencyModes { get; } = [SpectrumFrequencyBinding.Offset, SpectrumFrequencyBinding.Proportional];
    public string FrequencyMode { get; set; } = source?.FrequencyBinding?.Mode ?? SpectrumFrequencyBinding.Offset;
    public string FrequencyKey { get; set; } = source?.FrequencyBinding?.Key ?? string.Empty;
    public IReadOnlyList<string> FrequencyUnits { get; } = ["Hz", "kHz", "MHz", "GHz"];
    public string FrequencyUnit { get; set; } = source?.FrequencyBinding?.Unit ?? "Hz";
    public string FrequencyProducer { get; set; } = source?.FrequencyBinding?.ProducerStepId?.ToString() ?? string.Empty;
    public string FrequencyMinimum { get; set; } = FormatNumber(source?.FrequencyBinding?.Minimum ?? 0);
    public string FrequencyMaximum { get; set; } = FormatNumber(source?.FrequencyBinding?.Maximum);
    public string FrequencyAnchor { get; set; } = FormatNumber(source?.FrequencyBinding?.AnchorHz ?? 0);
    public string FrequencyScale { get; set; } = FormatNumber(source?.FrequencyBinding?.Scale ?? 1);
    public string FrequencyReferenceMultiplier { get; set; } = FormatNumber(source?.FrequencyBinding?.ReferenceMultiplier);

    public bool IsReadOnly => !writable;
    public bool IsIdReadOnly => !writable || source is not null;

    public string LastRevision => source is null ? string.Empty :
        $"Revision {source.Revision} · {source.EditedBy} · {source.EditedAt:u}\n{source.ChangeReason}";

    internal SpectrumEnvelope ToEnvelope(DateTimeOffset editedAt)
    {
        if (!int.TryParse(Revision, NumberStyles.None, CultureInfo.InvariantCulture, out var revision)
            || revision <= (source?.Revision ?? 0))
        {
            throw new AuthoringWorkspaceException(source is null
                ? "Enter a positive revision."
                : $"Enter a revision higher than {source.Revision}.");
        }

        var captureProducer = Clean(CaptureProducer);
        if (captureProducer.Length != 0 && !Guid.TryParse(captureProducer, out _))
            throw new AuthoringWorkspaceException("Enter a valid capture producer step ID or leave it blank.");

        return new(Clean(Id), revision, Clean(MetricKey), Unit, Clean(EditedBy), editedAt, Clean(ChangeReason),
            ParseRows(Knots, "Knot", 4, 4096, row => new SpectrumKnot(Number(row[0]), Number(row[1]), Number(row[2]), Number(row[3]))),
            ParseRows(Bands, "Band", 6, 64, row => new SpectrumBand(row[0], Number(row[1]), Number(row[2]),
                OptionalNumber(row[3]), Number(row[4]), int.Parse(row[5], NumberStyles.None, CultureInfo.InvariantCulture))
            {
                MaximumMeanExcursionDb = OptionalNumber(row.ElementAtOrDefault(6)),
                MaximumPeakExcursionDb = OptionalNumber(row.ElementAtOrDefault(7)),
            }, optionalColumns: 2))
        {
            CaptureProducerStepId = captureProducer.Length == 0 ? null : Guid.Parse(captureProducer),
            ScoringBasis = ScorePublishedPeaks ? SpectrumEnvelope.PublishedPeakBins : null,
            FrequencyBinding = ParseFrequencyBinding(),
        };
    }

    internal string PreviewFrequency(SpectrumEnvelope envelope, double? confirmed = null)
    {
        var resolved = SpectrumEnvelopeEvaluator.PreviewFrequency(envelope, confirmed ?? Number(FrequencyPreviewValue));
        return string.Join(Environment.NewLine, resolved.Bands.Select(band =>
            FormattableString.Invariant($"{band.Name}: {band.StartHz:G9}–{band.EndHz:G9} Hz")
                + (resolved.Mode == SpectrumFrequencyBinding.Proportional
                    ? FormattableString.Invariant($" · maximum gap {band.MaximumGapHz:G9} Hz") : string.Empty)));
    }

    private SpectrumFrequencyBinding? ParseFrequencyBinding()
    {
        var key = Clean(FrequencyKey);
        var producer = Clean(FrequencyProducer);
        if (key.Length == 0 && producer.Length == 0)
        {
            if (FrequencyMode == SpectrumFrequencyBinding.Offset) return null;
            throw new AuthoringWorkspaceException("Enter an input key for proportional frequency scaling.");
        }

        if (producer.Length != 0 && !Guid.TryParse(producer, out _))
            throw new AuthoringWorkspaceException("Enter a valid producer step ID or leave it blank for a session field.");

        try
        {
            return new(key, FrequencyUnit, Number(FrequencyMinimum), Number(FrequencyMaximum),
                Number(FrequencyAnchor), Number(FrequencyScale), producer.Length == 0 ? null : Guid.Parse(producer))
            {
                ReferenceMultiplier = OptionalNumber(FrequencyReferenceMultiplier),
                Mode = FrequencyMode == SpectrumFrequencyBinding.Offset && source?.FrequencyBinding?.Mode is null
                    ? null : FrequencyMode,
            };
        }
        catch (FormatException)
        {
            throw new AuthoringWorkspaceException("Enter valid frequency bounds, anchor, scale and reference multiplier. Use a decimal point for fractional values.");
        }
    }

    private static string FormatBand(SpectrumBand band)
    {
        var row = FormattableString.Invariant($"{band.Name}\t{band.StartHz:R}\t{band.EndHz:R}\t{band.MaximumDeviationDb:R}\t{band.MaximumGapHz:R}\t{band.MinimumPoints}");
        if (band.MaximumMeanExcursionDb is null && band.MaximumPeakExcursionDb is null) return row;
        return row + "\t" + FormatNumber(band.MaximumMeanExcursionDb) + "\t" + FormatNumber(band.MaximumPeakExcursionDb);
    }

    private static string FormatNumber(double? value) => value?.ToString("R", CultureInfo.InvariantCulture) ?? string.Empty;

    private static double? OptionalNumber(string? value) => string.IsNullOrWhiteSpace(value) ? null : Number(value);

    private static string Clean(string? value) => value?.Trim() ?? string.Empty;

    private static double Number(string value) => double.Parse(value, NumberStyles.Float, CultureInfo.InvariantCulture);

    private static T[] ParseRows<T>(string? text, string name, int columns, int maximum, Func<string[], T> parse, int optionalColumns = 0)
    {
        var result = new List<T>();
        using var reader = new StringReader(text ?? string.Empty);
        for (var line = 1; reader.ReadLine() is { } value; line++)
        {
            if (string.IsNullOrWhiteSpace(value)) continue;
            if (result.Count == maximum) throw new AuthoringWorkspaceException($"Use at most {maximum} {name.ToLowerInvariant()} rows.");
            var cells = value.Contains('\t') ? value.Split('\t', StringSplitOptions.TrimEntries)
                : value.Split(',', StringSplitOptions.TrimEntries);
            if (cells.Length < columns || cells.Length > columns + optionalColumns)
                throw new AuthoringWorkspaceException($"{name} row {line} needs {columns} tab- or comma-separated columns.");
            try
            {
                result.Add(parse(cells));
            }
            catch (Exception error) when (error is FormatException or OverflowException)
            {
                throw new AuthoringWorkspaceException($"{name} row {line} has an invalid number. Use a decimal point for fractional values.");
            }
        }
        return [.. result];
    }
}
