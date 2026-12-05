using System.Globalization;
using System.Text.Json;

namespace HardwareTest.OpenTap.Host;

/// An operator entry collected and frozen when a program session is confirmed.
public sealed record ProgramSessionField(string Id, string Label, string Kind, bool Required = false)
{
    public const string Text = "string";
    public const string Number = "number";
    public const string Boolean = "boolean";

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

            if (string.IsNullOrWhiteSpace(field.Label) || field.Label.Length > 120 || field.Label.Any(char.IsControl))
                return $"Session field '{field.Id}' needs a printable label of at most 120 characters.";
            if (field.Kind is not (Text or Number or Boolean))
                return $"Session field '{field.Id}' kind must be string, number or boolean.";
        }
        return null;
    }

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
        else
        {
            switch (Kind)
            {
                case Text:
                    value = JsonSerializer.SerializeToElement(text, ProgramCatalogJsonContext.Default.String);
                    break;
                case Number when decimal.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var number):
                    value = JsonSerializer.SerializeToElement(number, ProgramCatalogJsonContext.Default.Decimal);
                    break;
                case Boolean when bool.TryParse(text, out var boolean):
                    value = JsonSerializer.SerializeToElement(boolean, ProgramCatalogJsonContext.Default.Boolean);
                    break;
                default:
                    error = Kind == Boolean ? $"{Label} must be true or false." : $"{Label} must be a number (use a decimal point).";
                    break;
            }
        }
        return error is null;
    }
}
