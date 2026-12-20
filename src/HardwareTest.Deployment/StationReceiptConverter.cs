using System.Text.Json;
using System.Text.Json.Serialization;

namespace HardwareTest.Deployment;

// Return one normalized receipt from both public deployment APIs and JSON.
// Preserve the original wire contract when saving an existing installation.
internal sealed class StationReceiptConverter : JsonConverter<StationReceipt>
{
    public override StationReceipt Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        using var document = JsonDocument.ParseValue(ref reader);
        var root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("schemaVersion", out var value)
            || value.ValueKind != JsonValueKind.Number || !value.TryGetInt32(out var version) || version is not (1 or 2))
        {
            throw new InvalidDataException("Unsupported station receipt schema.");
        }

        if (version == 1)
        {
            var legacy = root.Deserialize(StationReceiptJson.Default.StationReceiptV1)!;
            return new StationReceipt(1, legacy.Rid, legacy.Release, legacy.ReleaseSha256, legacy.Plan,
                legacy.PluginDirectories, legacy.Smoke, legacy.Program, legacy.Files);
        }

        StationDeployment.CheckProgramCount(root);
        var contents = root.Deserialize(StationReceiptJson.Default.StationReceiptV2)!;
        if (contents.Programs is not { Length: > 0 } || contents.PluginDirectories is null || contents.Files is null)
            throw new InvalidDataException("Missing program or file inventory.");
        var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var program in contents.Programs)
        {
            if (program is null || !StationDeployment.ValidProgramId(program.Id) || !ids.Add(program.Id)
                || program.Program is null || string.IsNullOrEmpty(program.Plan) || !StationDeployment.ValidSmoke(program.Smoke))
            {
                throw new InvalidDataException("Each program needs a unique portable ID, plan path and smoke expectations.");
            }
        }

        var first = contents.Programs[0];
        return new StationReceipt(2, contents.Rid, contents.Release, contents.ReleaseSha256, first.Plan,
            contents.PluginDirectories, first.Smoke, first.Program, contents.Files)
        { Programs = contents.Programs };
    }

    public override void Write(Utf8JsonWriter writer, StationReceipt value, JsonSerializerOptions options)
    {
        if (value.SchemaVersion == 1)
        {
            JsonSerializer.Serialize(writer, new StationReceiptV1(1, value.Rid, value.Release, value.ReleaseSha256, value.Plan,
                value.PluginDirectories, value.Smoke, value.Program, value.Files), StationReceiptJson.Default.StationReceiptV1);
        }
        else if (value.SchemaVersion == 2)
        {
            JsonSerializer.Serialize(writer, new StationReceiptV2(2, value.Rid, value.Release, value.ReleaseSha256, value.Programs,
                value.PluginDirectories, value.Files), StationReceiptJson.Default.StationReceiptV2);
        }
        else
        {
            throw new InvalidDataException("Unsupported station receipt schema.");
        }
    }
}
