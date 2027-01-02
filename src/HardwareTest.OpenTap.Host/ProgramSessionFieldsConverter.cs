using System.Text.Json;
using System.Text.Json.Serialization;
using HardwareTest.Core.Settings;

namespace HardwareTest.OpenTap.Host;

public sealed class ProgramSessionFieldsConverter : JsonConverter<ProgramSessionField[]>
{
    public override ProgramSessionField[] Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        using var document = JsonDocument.ParseValue(ref reader);
        var fields = ProgramSessionFormat.ReadFields(document.RootElement);
        return fields.Deserialize(ProgramCatalogJsonContext.Default.ProgramSessionFieldArray)!;
    }

    public override void Write(Utf8JsonWriter writer, ProgramSessionField[] value, JsonSerializerOptions options)
    {
        var extended = value.Any(field => field.RequiresVersion2());
        if (extended)
        {
            writer.WriteStartObject();
            writer.WriteNumber("version", 2);
            writer.WritePropertyName("fields");
        }
        JsonSerializer.Serialize(writer, value, ProgramCatalogJsonContext.Default.ProgramSessionFieldArray);
        if (extended) writer.WriteEndObject();
    }
}
