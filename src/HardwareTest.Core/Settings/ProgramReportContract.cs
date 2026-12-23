using System.Text.Json;

namespace HardwareTest.Core.Settings;

// Also compiled into Deployment, which cannot load the Operator or OpenTAP.
// One receipt token in canonical order. Preserve the spelling of every earlier subset.
internal static class ProgramReportContract
{
    internal const int MaximumTypedCap = 64;
    internal const string References = "bench-references-v1";
    internal const string Plots = "report-plots-v1";

    internal static string Capability(bool references, bool plots, bool extended = false, bool frequency = false)
    {
        List<string> features = [];
        if (references) features.Add(References);
        if (plots) features.Add(Plots);
        if (extended) features.Add(ProgramSessionFormat.Extended);
        if (frequency) features.Add(ProgramSessionFormat.Frequency);
        return string.Join('+', features);
    }

    internal static bool IsSupported(string? token)
    {
        if (token is null) return false;
        var parts = token.Split('+');
        return token == Capability(parts.Contains(References), parts.Contains(Plots),
            parts.Contains(ProgramSessionFormat.Extended), parts.Contains(ProgramSessionFormat.Frequency));
    }

    internal static string RequiredCapability(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object)
            throw new InvalidDataException("The program sidecar must be an object.");
        var references = false;
        var plots = false;
        foreach (var property in root.EnumerateObject())
        {
            if (property.Name.Equals("referenceRules", StringComparison.OrdinalIgnoreCase))
                references |= property.Value.ValueKind == JsonValueKind.Array && property.Value.GetArrayLength() > 0;
            if (!property.Name.Equals("reportPlotPolicy", StringComparison.OrdinalIgnoreCase)) continue;
            if (plots || property.Name != "reportPlotPolicy" || property.Value.ValueKind != JsonValueKind.Object)
                throw new InvalidDataException("Declare reportPlotPolicy once as an object using its exact name.");
            plots = true;
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var field in property.Value.EnumerateObject())
            {
                var valid = field.Name switch
                {
                    "embedPlots" or "logFrequency" or "prioritizeAcceptance" =>
                        field.Value.ValueKind is JsonValueKind.True or JsonValueKind.False,
                    "typedCap" => field.Value.ValueKind == JsonValueKind.Number && field.Value.TryGetInt32(out var cap)
                        && cap is >= 0 and <= MaximumTypedCap,
                    _ => false,
                };
                if (!valid || !seen.Add(field.Name))
                    throw new InvalidDataException($"Invalid or duplicate reportPlotPolicy field '{field.Name}'. Use booleans and an integer typedCap from 0 to {MaximumTypedCap}.");
            }
            if (seen.Count == 0)
                throw new InvalidDataException("Supply at least one reportPlotPolicy setting or omit the object.");
        }
        var (extended, frequency) = ProgramSessionFormat.Requirements(root);
        return Capability(references, plots, extended, frequency);
    }
}
