using System.Globalization;
using HardwareTest.Core.Spectra;

namespace HardwareTest.Authoring;

public sealed class SpectrumEnvelopeDraft(SpectrumEnvelope? source, bool writable)
{
    public string Id { get; set; } = source?.Id ?? string.Empty;
    public string Revision { get; set; } = (source is null ? 1L : (long)source.Revision + (writable ? 1 : 0)).ToString(CultureInfo.InvariantCulture);
    public string MetricKey { get; set; } = source?.MetricKey ?? string.Empty;
    public IReadOnlyList<string> Units { get; } = ["dBV", "dBm"];
    public string Unit { get; set; } = source?.Unit ?? "dBV";
    public string EditedBy { get; set; } = writable ? string.Empty : source?.EditedBy ?? string.Empty;
    public string ChangeReason { get; set; } = writable ? string.Empty : source?.ChangeReason ?? string.Empty;
    public string Knots { get; set; } = string.Join(Environment.NewLine,
        (source?.Knots ?? []).Where(row => row is not null).Select(row => FormattableString.Invariant($"{row.Hz:R}\t{row.Golden:R}\t{row.Lower:R}\t{row.Upper:R}")));
    public string Bands { get; set; } = string.Join(Environment.NewLine,
        (source?.Bands ?? []).Where(row => row is not null).Select(row => FormattableString.Invariant($"{row.Name}\t{row.StartHz:R}\t{row.EndHz:R}\t{row.MaximumDeviationDb:R}\t{row.MaximumGapHz:R}\t{row.MinimumPoints}")));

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

        return new(Clean(Id), revision, Clean(MetricKey), Unit, Clean(EditedBy), editedAt, Clean(ChangeReason),
            ParseRows(Knots, "Knot", 4, 4096, row => new SpectrumKnot(Number(row[0]), Number(row[1]), Number(row[2]), Number(row[3]))),
            ParseRows(Bands, "Band", 6, 64, row => new SpectrumBand(row[0], Number(row[1]), Number(row[2]),
                Number(row[3]), Number(row[4]), int.Parse(row[5], NumberStyles.None, CultureInfo.InvariantCulture))));
    }

    private static string Clean(string? value) => value?.Trim() ?? string.Empty;

    private static double Number(string value) => double.Parse(value, NumberStyles.Float, CultureInfo.InvariantCulture);

    private static T[] ParseRows<T>(string? text, string name, int columns, int maximum, Func<string[], T> parse)
    {
        var result = new List<T>();
        using var reader = new StringReader(text ?? string.Empty);
        for (var line = 1; reader.ReadLine() is { } value; line++)
        {
            if (string.IsNullOrWhiteSpace(value)) continue;
            if (result.Count == maximum) throw new AuthoringWorkspaceException($"Use at most {maximum} {name.ToLowerInvariant()} rows.");
            var cells = value.Contains('\t') ? value.Split('\t', StringSplitOptions.TrimEntries)
                : value.Split(',', StringSplitOptions.TrimEntries);
            if (cells.Length != columns)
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
