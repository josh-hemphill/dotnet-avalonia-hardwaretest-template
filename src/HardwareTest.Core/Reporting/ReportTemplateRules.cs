namespace HardwareTest.Core.Reporting;

public sealed record ReportTemplateIdentity(string Source, string Path, string Sha256);

/// Validates portable report IDs and template paths without a PDF engine.
public static class ReportTemplateRules
{
    public static bool IsKindId(string? id)
        => id is { Length: > 0 and <= 64 } && char.IsAsciiLetterOrDigit(id[0])
            && id.All(ch => char.IsAsciiLetterOrDigit(ch) || ch is '-' or '_') && !IsReservedName(id);

    public static bool IsTemplatePath(string? path)
        => IsAssetPath(path) && path!.EndsWith(".typ", StringComparison.OrdinalIgnoreCase);

    internal static bool IsAssetPath(string? path)
        => !string.IsNullOrEmpty(path) && path.Split('/').All(segment => segment.Length > 0
            && segment is not ("." or "..") && !segment.EndsWith('.') && !IsReservedName(segment)
            && segment.All(ch => char.IsAsciiLetterOrDigit(ch) || ch is '-' or '_' or '.'));

    private static bool IsReservedName(string name)
    {
        var stem = name.Split('.', 2)[0].ToUpperInvariant();
        return stem is "CON" or "PRN" or "AUX" or "NUL"
            || (stem.Length == 4 && stem[3] is >= '0' and <= '9' && (stem.StartsWith("COM", StringComparison.Ordinal) || stem.StartsWith("LPT", StringComparison.Ordinal)));
    }
}
