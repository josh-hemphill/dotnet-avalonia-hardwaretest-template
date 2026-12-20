using System.Text.Json;
using System.Text.Json.Serialization;

namespace HardwareTest.Reporting.Pdf;

/// Keep one JSON string on the wire while bounding the writer's temporary
/// escape and UTF-8 buffers for large virtual files and legacy input values.
internal static class ReportRequestWriter
{
    private const int SegmentLength = 16 * 1024;
    private static readonly ReportWorkerJsonContext WriteContext = new(
        new JsonSerializerOptions(ReportWorkerJsonContext.Default.Options)
        {
            Converters = { new SegmentedStringConverter() },
        });

    public static void Write(Stream destination, ReportWorkerRequest request)
    {
        // Keep the pooled serializer for small requests. Its intermediate buffer
        // would retain an entire long string even if the converter called Flush.
        if (request.Template is not { Length: > SegmentLength }
            && !request.Inputs.Values.Any(text => text.Length > SegmentLength)
            && !request.TextFiles.Values.Any(text => text.Length > SegmentLength))
        {
            JsonSerializer.Serialize(destination, request, ReportWorkerJsonContext.Default.ReportWorkerRequest);
            return;
        }

        using var writer = new Utf8JsonWriter(destination);
        JsonSerializer.Serialize(writer, request, WriteContext.ReportWorkerRequest);
    }

    private sealed class SegmentedStringConverter : JsonConverter<string>
    {
        public override string? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
            => reader.GetString();

        public override void WriteAsPropertyName(Utf8JsonWriter writer, string value, JsonSerializerOptions options)
            => writer.WritePropertyName(value);

        public override void Write(Utf8JsonWriter writer, string value, JsonSerializerOptions options)
        {
            if (value.Length <= SegmentLength)
            {
                writer.WriteStringValue(value);
                return;
            }

            var remaining = value.AsSpan();
            while (remaining.Length > SegmentLength)
            {
                writer.WriteStringValueSegment(remaining[..SegmentLength], isFinalSegment: false);
                writer.Flush();
                remaining = remaining[SegmentLength..];
            }
            writer.WriteStringValueSegment(remaining, isFinalSegment: true);
        }
    }
}
