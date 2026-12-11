using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using HardwareTest.Core.Spectra;
using OpenTap;

namespace HardwareTest.OpenTap.Host;

internal static class ProgramSpectrumDeclarations
{
    internal static void RequireSupportedJson(JsonElement root)
    {
        var envelopes = ReadDeclaration(root, "spectrumEnvelopes");
        _ = ReadDeclaration(root, "nativeGpibSimulationScenario");
        if (envelopes is null or { ValueKind: JsonValueKind.Null }) return;

        var context = ProgramCatalogJsonContext.Default;
        foreach (var envelope in ReadArray(envelopes.Value, "spectrumEnvelopes"))
        {
            RequireFields(envelope, context.SpectrumEnvelope);
            if (envelope.TryGetProperty("frequencyBinding", out var binding) && binding.ValueKind != JsonValueKind.Null)
                RequireFields(binding, context.SpectrumFrequencyBinding);
            RequireItems(envelope, "knots", context.SpectrumKnot);
            RequireItems(envelope, "bands", context.SpectrumBand);
        }
    }

    private static JsonElement? ReadDeclaration(JsonElement root, string name)
    {
        JsonElement? result = null;
        foreach (var property in root.EnumerateObject())
        {
            if (!property.Name.Equals(name, StringComparison.OrdinalIgnoreCase)) continue;
            if (property.Name != name || result is not null)
                throw new InvalidDataException($"The {name} declaration is duplicated or uses an unsupported name.");
            result = property.Value;
        }
        return result;
    }

    private static JsonElement.ArrayEnumerator ReadArray(JsonElement value, string name)
        => value.ValueKind == JsonValueKind.Array ? value.EnumerateArray()
            : throw new InvalidDataException($"The spectrum '{name}' declaration must be an array.");

    private static void RequireItems(JsonElement parent, string name, JsonTypeInfo itemType)
    {
        if (!parent.TryGetProperty(name, out var items)) return;
        foreach (var item in ReadArray(items, name)) RequireFields(item, itemType);
    }

    private static void RequireFields(JsonElement value, JsonTypeInfo type)
    {
        if (value.ValueKind != JsonValueKind.Object)
            throw new InvalidDataException($"The spectrum {type.Type.Name} declaration must be an object.");
        var names = type.Properties.Select(property => property.Name).ToHashSet(StringComparer.Ordinal);
        foreach (var field in value.EnumerateObject())
        {
            if (!names.Remove(field.Name))
                throw new InvalidDataException($"Unsupported or duplicate spectrum field '{field.Name}'. Restore a supported sidecar.");
        }
    }

    internal static string? ProducerError(IReadOnlyList<SpectrumEnvelope>? envelopes, TestPlan plan)
    {
        if (envelopes is null || !envelopes.Any(envelope =>
            envelope?.CaptureProducerStepId is not null || envelope?.FrequencyBinding?.ProducerStepId is not null))
        {
            return null;
        }
        var steps = OpenTapStepTree.Flatten(plan).Where(PlanDeviceOverlay.IsEnabled).ToLookup(step => step.Id);
        return ProgramSidecar.SpectrumProducerError(envelopes, id => steps[id].Count() == 1);
    }
}
