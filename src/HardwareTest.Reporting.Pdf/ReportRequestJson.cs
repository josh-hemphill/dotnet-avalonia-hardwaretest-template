using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace HardwareTest.Reporting.Pdf;

/// Keep a single JSON string on the wire for virtual files and legacy inputs.
/// Bound temporary buffers on both sides of the worker process boundary.
internal static class ReportRequestJson
{
    private const int SegmentLength = 16 * 1024;
    private static readonly ReportWorkerJsonContext SegmentedContext = new(
        new JsonSerializerOptions(ReportWorkerJsonContext.Default.Options)
        {
            Converters = { new SegmentedStringConverter() },
        });

    public static ReportWorkerRequest Read(ReadOnlySpan<byte> bytes)
    {
        if (bytes.StartsWith(Encoding.UTF8.Preamble)) bytes = bytes[Encoding.UTF8.Preamble.Length..];
        return JsonSerializer.Deserialize(bytes, SegmentedContext.ReportWorkerRequest)
            ?? throw new InvalidDataException("Report worker request is empty.");
    }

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
        JsonSerializer.Serialize(writer, request, SegmentedContext.ReportWorkerRequest);
    }

    private sealed class SegmentedStringConverter : JsonConverter<string>
    {
        public override string? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
        {
            // The request reader supplies one contiguous UTF-8 span. Avoid
            // retaining a power-of-two pool rental for a large escaped token.
            if (!reader.ValueIsEscaped || reader.HasValueSequence || reader.ValueSpan.Length <= SegmentLength)
                return reader.GetString();
            // CopyString can replace malformed byte sequences, expanding them
            // beyond the decoded length or silently changing a report label.
            if (!System.Text.Unicode.Utf8.IsValid(reader.ValueSpan))
                throw new JsonException("Invalid UTF-8 in report worker text.");
            var buffer = GC.AllocateUninitializedArray<byte>(UnescapedCapacity(reader.ValueSpan));
            var length = reader.CopyString(buffer);
            return StrictUtf8.GetString(buffer, 0, length);
        }

        private static readonly Encoding StrictUtf8 = new UTF8Encoding(false, true);

        // The reader has already recognized a complete JSON token. A six-byte
        // Unicode escape needs at most three UTF-8 bytes per UTF-16 code unit
        // (a surrogate pair needs four total). Other escapes shrink from two
        // bytes to one. Leave decoding and Unicode validation to CopyString.
        private static int UnescapedCapacity(ReadOnlySpan<byte> encoded)
        {
            var bytes = encoded.Length;
            int index;
            while ((index = encoded.IndexOf((byte)'\\')) >= 0)
            {
                var unicode = encoded[index + 1] == 'u';
                bytes -= unicode ? 3 : 1;
                encoded = encoded[(index + (unicode ? 6 : 2))..];
            }
            return bytes;
        }

        public override string ReadAsPropertyName(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
            => reader.GetString()!;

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
