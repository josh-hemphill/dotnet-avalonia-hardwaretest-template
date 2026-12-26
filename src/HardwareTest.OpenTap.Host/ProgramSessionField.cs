using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.RegularExpressions;
using HardwareTest.Core.Settings;

namespace HardwareTest.OpenTap.Host;

/// An operator entry collected and frozen when a program session is confirmed.
public sealed record ProgramSessionField(string Id, string Label, string Kind, bool Required = false)
{
    public const string Text = "string";
    public const string Number = "number";
    public const string Integer = "integer";
    public const string Boolean = "boolean";

    public decimal? Minimum { get; init; }
    public decimal? Maximum { get; init; }
    public string? Unit { get; init; }
    public string? Hint { get; init; }
    public string? Pattern { get; init; }
    public IReadOnlyList<string>? Choices
    {
        get;
        init => field = value is null ? null : Array.AsReadOnly(value.ToArray());
    }

    public bool IsNumeric() => Kind is Number or Integer;

    internal bool RequiresVersion2() => Kind == Integer || Minimum.HasValue || Maximum.HasValue
        || Unit is not null || Hint is not null || Pattern is not null || Choices is not null;

    // Confirmation survives a reload of identical definitions, including the ordered choice list.
    public bool Equals(ProgramSessionField? other)
        => other is not null && Id == other.Id && Label == other.Label && Kind == other.Kind && Required == other.Required
            && Minimum == other.Minimum && Maximum == other.Maximum && Unit == other.Unit && Hint == other.Hint
            && Pattern == other.Pattern && (Choices is null ? other.Choices is null
                : other.Choices is not null && Choices.SequenceEqual(other.Choices));

    public override int GetHashCode() => HashCode.Combine(Id, Label, Kind, Required, Minimum, Maximum, Unit, Pattern);

    public static string? DeclarationError(IReadOnlyList<ProgramSessionField>? fields)
    {
        if (fields is null) return null;
        var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var field in fields)
        {
            if (field is null || string.IsNullOrWhiteSpace(field.Id) || field.Id.Length > 64
                || !char.IsAsciiLetter(field.Id[0])
                || field.Id.Any(ch => !char.IsAsciiLetterOrDigit(ch) && ch is not ('-' or '_'))
                || RequiredFieldIds.IsKnown(field.Id) || !ids.Add(field.Id))
            {
                return "Session field IDs must be unique, start with a letter, use letters, digits, hyphens or underscores, and differ from built-in IDs.";
            }

            if (field.DeclarationError() is { } error) return $"Session field '{field.Id}' {error}";
        }
        return null;
    }

    private static bool Printable(string? text, int length)
        => !string.IsNullOrWhiteSpace(text) && text.Length <= length && !text.Any(char.IsControl);

    private string? DeclarationError()
    {
        if (!Printable(Label, 120)) return "needs a printable label of at most 120 characters.";
        if (!IsNumeric() && Kind is not (Text or Boolean)) return "kind must be string, number, integer or boolean.";
        if (Hint is not null && !Printable(Hint, 240)) return "needs a printable hint of at most 240 characters.";
        if (!IsNumeric() && (Minimum.HasValue || Maximum.HasValue || Unit is not null))
            return "can only use minimum, maximum or unit with number or integer.";
        if (Unit is not null && !Printable(Unit, 32)) return "needs a printable unit of at most 32 characters.";
        if (Minimum > Maximum) return "minimum must not exceed maximum.";
        if (Kind == Integer && (Minimum.GetValueOrDefault() % 1 != 0 || Maximum.GetValueOrDefault() % 1 != 0))
            return "needs whole number bounds.";
        if (Choices is not null || Pattern is not null)
        {
            if (Kind != Text || (Choices is not null && Pattern is not null))
                return "can only use choices or a pattern on a string, one at a time.";
            if (Choices is not null && (Choices.Count is < 1 or > 64
                || Choices.Any(choice => !Printable(choice, 120) || choice != choice.Trim())
                || Choices.Distinct(StringComparer.Ordinal).Count() != Choices.Count))
            {
                return "needs 1 to 64 unique, trimmed choices of up to 120 printable characters.";
            }

            if (Pattern is not null)
            {
                if (!Printable(Pattern, 256)) return "needs a printable pattern of at most 256 characters.";
                try
                {
                    _ = FullMatchRegex();
                }
                catch (Exception error) when (error is ArgumentException or NotSupportedException)
                {
                    return "has an invalid or unsupported non-backtracking pattern.";
                }
            }
        }
        return null;
    }

    private static Regex CreateRegex(string pattern) => new(pattern,
        RegexOptions.NonBacktracking | RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(100));

    // Building one is slow. Kept outside the record so that equality still compares only its values.
    private static readonly ConditionalWeakTable<string, Regex> FullMatches = [];

    private Regex FullMatchRegex() => FullMatches.GetValue(Pattern!, static pattern =>
    {
        // Parse it on its own as well so an unmatched parenthesis cannot escape the full-match group.
        _ = CreateRegex(pattern);
        return CreateRegex(@"\A(?:" + pattern + @")\z");
    });

    public string? InputHint()
    {
        var format = Kind switch
        {
            Integer => "Enter a whole number.",
            Number => "Use a decimal point.",
            _ => null,
        };
        var range = (Minimum, Maximum) switch
        {
            ({ } min, { } max) => FormattableString.Invariant($"{min} to {max}"),
            ({ } min, null) => FormattableString.Invariant($"At least {min}"),
            (null, { } max) => FormattableString.Invariant($"At most {max}"),
            _ => null,
        };
        var hint = string.Join(" ", new[] { format, range, Unit, Hint }.Where(part => part is not null));
        return hint.Length == 0 ? null : hint;
    }

    internal static bool TryParseBound(string text, out decimal number) => ProgramSessionFormat.TryExactDecimal(text, out number);

    internal bool TryParse(string? input, out JsonElement value, out string? error)
    {
        value = default;
        error = null;
        var text = input?.Trim();
        if (string.IsNullOrEmpty(text))
        {
            error = Required ? $"{Label} is required." : null;
        }
        else if (text.Length > 1024 || text.Any(char.IsControl))
        {
            error = $"{Label} must contain at most 1,024 printable characters.";
        }
        else if (IsNumeric())
        {
            // Preserve the original decimal parser for unconstrained number fields.
            var parsed = Kind == Number && (Minimum.HasValue || Maximum.HasValue)
                ? ProgramSessionFormat.TryExactDecimal(text, out var number)
                : decimal.TryParse(text, Kind == Integer ? NumberStyles.AllowLeadingSign : NumberStyles.Float,
                    CultureInfo.InvariantCulture, out number);
            if (!parsed || number < Minimum || number > Maximum)
                error = $"{Label} is invalid. {InputHint()}";
            else
                value = JsonSerializer.SerializeToElement(number, ProgramCatalogJsonContext.Default.Decimal);
        }
        else if (Kind == Boolean)
        {
            if (bool.TryParse(text, out var boolean))
                value = JsonSerializer.SerializeToElement(boolean, ProgramCatalogJsonContext.Default.Boolean);
            else
                error = $"{Label} must be true or false.";
        }
        else if (Kind == Text)
        {
            try
            {
                if (Choices is not null && !Choices.Contains(text, StringComparer.Ordinal))
                    error = $"Choose a listed value for {Label}.";
                else if (Pattern is not null && !FullMatchRegex().IsMatch(text))
                    error = $"{Label} does not match the required format.";
                else
                    value = JsonSerializer.SerializeToElement(text, ProgramCatalogJsonContext.Default.String);
            }
            catch (RegexMatchTimeoutException)
            {
                error = $"{Label} could not be checked in time.";
            }
        }
        else
        {
            error = $"Unknown kind for {Label}.";
        }

        return error is null;
    }

    internal bool Accepts(JsonElement value)
    {
        if (value.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null) return false;
        // Reuse confirmation including the exact JSON scalar type and trimmed string value.
        var input = value.ValueKind == JsonValueKind.String ? value.GetString() : value.GetRawText();
        return TryParse(input, out var parsed, out _) && parsed.ValueKind == value.ValueKind
            && JsonElement.DeepEquals(parsed, value);
    }
}
