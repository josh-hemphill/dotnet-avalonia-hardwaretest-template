using HardwareTest.FormulaEngine;

namespace HardwareTest.Authoring;

/// Chip and completion items for the formula editor. The functions themselves live in FormulaFunctions.
public static class FormulaCatalog
{
    public static IReadOnlyList<string> AllowedFunctions { get; } = [.. FormulaFunctions.All.Select(function => function.Name)];

    public static IReadOnlyList<string> ReservedUnknown => FormulaFunctions.ReservedUnknown;

    public sealed record Item(
        string InsertText,
        string Name,
        string Kind,
        string Description);

    public readonly record struct IdentSpan(int Start, int Length, string Text);

    public static IReadOnlyList<Item> Completions(IReadOnlyList<string> channelKeys)
    {
        var items = FormulaFunctions.All
            .Select(function => new Item($"{function.Name}(", function.Name, "function", $"{function.Signature} — {function.Summary}."))
            .ToList();
        foreach (var key in channelKeys
                     .Where(key => !string.IsNullOrWhiteSpace(key))
                     .Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (IsReservedUnknown(key))
            {
                continue;
            }

            items.Add(new Item(
                InsertText: key,
                Name: key,
                Kind: "channel",
                Description: "Existing channel key in this program."));
        }

        return items;
    }

    public static IReadOnlyList<Item> CompletionsFor(string prefix, IReadOnlyList<string> channelKeys)
    {
        var all = Completions(channelKeys);
        if (string.IsNullOrEmpty(prefix))
        {
            return all;
        }

        return all
            .Where(item => item.Name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            .ToArray();
    }

    public static bool IsReservedUnknown(string? name)
        => !string.IsNullOrWhiteSpace(name) && ReservedUnknown.Contains(name, StringComparer.OrdinalIgnoreCase);

    /// Ident under caret using the parser rule (letters, digits, `_`, `.` before a letter).
    public static IdentSpan IdentAt(string? source, int caret)
    {
        var text = source ?? string.Empty;
        caret = Math.Clamp(caret, 0, text.Length);
        var i = 0;
        while (i < text.Length)
        {
            if (!(char.IsLetter(text[i]) || text[i] == '_'))
            {
                i++;
                continue;
            }

            var start = i;
            i++;
            while (i < text.Length)
            {
                var ch = text[i];
                if (char.IsLetterOrDigit(ch) || ch == '_')
                {
                    i++;
                    continue;
                }

                if (ch == '.' && i + 1 < text.Length && (char.IsLetter(text[i + 1]) || text[i + 1] == '_'))
                {
                    i++;
                    continue;
                }

                break;
            }

            if (caret >= start && caret <= i)
            {
                return new IdentSpan(start, i - start, text[start..i]);
            }
        }

        return new IdentSpan(caret, 0, string.Empty);
    }
}
