using System;
using System.Buffers.Binary;
using System.IO;
using System.Linq;
using Avalonia.Media.Imaging;

namespace HardwareTest.Features.RunTest;

internal static class PromptDiagramFile
{
    public static Bitmap? Load(string? plan, string? relative)
    {
        if (string.IsNullOrWhiteSpace(plan) || relative is null
            || !relative.StartsWith("prompts/", StringComparison.Ordinal)
            || !relative.EndsWith(".png", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        var path = Path.GetDirectoryName(Path.GetFullPath(plan))!;
        try
        {
            foreach (var segment in relative.Split('/'))
            {
                if (segment is "" or "." or ".." || segment.Any(ch => !char.IsAsciiLetterOrDigit(ch) && ch is not ('-' or '_' or '.')))
                    return null;
                path = Path.Combine(path, segment);
                if (File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint)) return null;
            }
            using var stream = File.OpenRead(path);
            if (stream.Length is < 24 or > 4_194_304) return null;
            Span<byte> header = stackalloc byte[24];
            stream.ReadExactly(header);
            if (BinaryPrimitives.ReadUInt64BigEndian(header) != 0x89504e470d0a1a0aUL
                || !header[12..16].SequenceEqual("IHDR"u8)
                || BinaryPrimitives.ReadUInt32BigEndian(header[16..]) is 0 or > 2048
                || BinaryPrimitives.ReadUInt32BigEndian(header[20..]) is 0 or > 2048)
            {
                return null;
            }
            stream.Position = 0;
            return new Bitmap(stream);
        }
        catch (Exception error) when (error is IOException or ArgumentException or UnauthorizedAccessException or InvalidOperationException or InvalidDataException or NotSupportedException)
        {
            return null;
        }
    }
}
