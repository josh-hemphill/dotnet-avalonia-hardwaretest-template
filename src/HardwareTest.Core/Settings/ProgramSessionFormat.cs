using System.Globalization;
using System.Text.Json;

namespace HardwareTest.Core.Settings;

/// Shared by Deployment (without OpenTAP) and the Operator host. A v1 reader expects an array
/// and must fail to deserialize a v2 declaration even when a loose plan has no receipt.
internal static class ProgramSessionFormat
{
    internal const string References = "bench-references-v1";
    internal const string Extended = "session-fields-v2";
    internal const string Both = References + "+" + Extended;

    internal static string Capability(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object) throw new InvalidDataException("Expected a program sidecar object.");
        var references = false;
        var extended = false;
        var found = false;
        foreach (var property in root.EnumerateObject())
        {
            if (property.Name.Equals("referenceRules", StringComparison.OrdinalIgnoreCase)
                && property.Value.ValueKind == JsonValueKind.Array && property.Value.GetArrayLength() > 0)
            {
                references = true;
            }

            if (!property.Name.Equals("sessionFields", StringComparison.OrdinalIgnoreCase)) continue;
            if (found || property.Name != "sessionFields")
                throw new InvalidDataException("Duplicate or incorrectly named sessionFields declaration.");
            found = true;
            if (property.Value.ValueKind == JsonValueKind.Null) continue;
            _ = ReadFields(property.Value);
            extended = property.Value.ValueKind == JsonValueKind.Object;
        }
        if (extended) return references ? Both : Extended;
        return references ? References : string.Empty;
    }

    internal static JsonElement ReadFields(JsonElement declaration)
    {
        var extended = declaration.ValueKind == JsonValueKind.Object;
        var fields = declaration;
        if (extended && (declaration.GetPropertyCount() != 2
            || !declaration.TryGetProperty("version", out var version)
            || version.ValueKind != JsonValueKind.Number || !version.TryGetInt32(out var number) || number != 2
            || !declaration.TryGetProperty("fields", out fields)))
        {
            throw new InvalidDataException("Unsupported sessionFields version or members. Use version 2 and fields.");
        }

        if (fields.ValueKind != JsonValueKind.Array)
            throw new InvalidDataException("Expected an array of session fields.");
        foreach (var field in fields.EnumerateArray())
        {
            if (field.ValueKind != JsonValueKind.Object)
                throw new InvalidDataException("Each session field must be an object.");
            var names = new HashSet<string>(StringComparer.Ordinal);
            foreach (var member in field.EnumerateObject())
            {
                var basic = member.Name is "id" or "label" or "required" or "kind";
                if (!names.Add(member.Name) || member.Value.ValueKind == JsonValueKind.Null
                    || (!basic && member.Name is not ("minimum" or "maximum" or "unit" or "hint" or "pattern" or "choices")))
                {
                    throw new InvalidDataException($"Unsupported, null or duplicate session field member '{member.Name}'.");
                }

                if (!extended && (!basic || (member.Name == "kind"
                    && member.Value.ValueKind == JsonValueKind.String && member.Value.ValueEquals("integer"))))
                {
                    throw new InvalidDataException("Integer and constrained session fields require sessionFields version 2.");
                }

                if (member.Name is "minimum" or "maximum"
                    && (member.Value.ValueKind != JsonValueKind.Number || !TryExactDecimal(member.Value.GetRawText(), out _)))
                {
                    throw new InvalidDataException($"Session field {member.Name} must be an exact decimal number.");
                }
            }
        }
        return fields;
    }

    internal static bool TryExactDecimal(string text, out decimal value)
    {
        value = 0;
        if (text.Length > 1024 || text.Any(char.IsControl)
            || !decimal.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out value))
        {
            return false;
        }

        // Decimal.TryParse can round excessive precision or underflow to zero. Reject loss
        // of significant digits so a limit cannot move or an entry round into range.
        static string SignificantDigits(string number)
        {
            var exponent = number.AsSpan().IndexOfAny('e', 'E');
            var mantissa = exponent < 0 ? number : number[..exponent];
            return mantissa.Trim().TrimStart('+', '-').Replace(".", "", StringComparison.Ordinal).Trim('0');
        }
        return SignificantDigits(text) == SignificantDigits(value.ToString(CultureInfo.InvariantCulture));
    }
}
