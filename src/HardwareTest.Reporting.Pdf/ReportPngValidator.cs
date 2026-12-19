using System.Buffers.Binary;

namespace HardwareTest.Reporting.Pdf;

/// Validates the immutable worker PNG envelope before any in-process decoder sees its bytes.
public static class ReportPngValidator
{
    private static ReadOnlySpan<byte> Signature => [137, 80, 78, 71, 13, 10, 26, 10];

    public static (long Pixels, long DecodedBytes) Validate(
        ReadOnlySpan<byte> png, int expectedWidth, int expectedHeight, long encodedLimit)
    {
        if (png.Length < 33 || png.Length > encodedLimit || !png[..8].SequenceEqual(Signature))
            throw new InvalidDataException("Report worker output is not a bounded PNG image.");
        if (BinaryPrimitives.ReadUInt32BigEndian(png[8..12]) != 13 || !png[12..16].SequenceEqual("IHDR"u8))
            throw new InvalidDataException("Report worker PNG does not begin with a single IHDR chunk.");

        var encodedWidth = BinaryPrimitives.ReadUInt32BigEndian(png[16..20]);
        var encodedHeight = BinaryPrimitives.ReadUInt32BigEndian(png[20..24]);
        if (encodedWidth > int.MaxValue || encodedHeight > int.MaxValue)
            throw new InvalidDataException("Report worker PNG dimensions exceed supported integer geometry.");
        var width = (int)encodedWidth;
        var height = (int)encodedHeight;
        if (width != expectedWidth || height != expectedHeight || width < 1 || height < 1)
            throw new InvalidDataException("Report worker PNG dimensions do not match its response.");
        if (png[24] != 8 || png[25] is not (2 or 6) || png[26] != 0 || png[27] != 0 || png[28] != 0)
            throw new InvalidDataException("Report worker PNG must be a non-interlaced 8-bit RGB or RGBA image.");

        var offset = 8;
        var chunks = 0;
        var idatSeen = false;
        var iendSeen = false;
        while (offset < png.Length)
        {
            if (png.Length - offset < 12)
                throw new InvalidDataException("Report worker PNG contains a truncated chunk.");
            var length = BinaryPrimitives.ReadUInt32BigEndian(png[offset..(offset + 4)]);
            var chunkBytes = checked((long)length + 12);
            if (chunkBytes > png.Length - offset)
                throw new InvalidDataException("Report worker PNG chunk exceeds the encoded image.");
            var type = png.Slice(offset + 4, 4);
            var chunkContentLength = checked(4 + (int)length);
            var expectedCrc = BinaryPrimitives.ReadUInt32BigEndian(
                png.Slice(offset + 8 + (int)length, 4));
            if (Crc32(png.Slice(offset + 4, chunkContentLength)) != expectedCrc)
                throw new InvalidDataException("Report worker PNG contains a corrupt chunk checksum.");
            if (chunks++ == 0 && !type.SequenceEqual("IHDR"u8))
                throw new InvalidDataException("Report worker PNG IHDR is not first.");
            if (chunks > 1 && type.SequenceEqual("IHDR"u8))
                throw new InvalidDataException("Report worker PNG contains multiple IHDR chunks.");
            if (type.SequenceEqual("acTL"u8) || type.SequenceEqual("fcTL"u8) || type.SequenceEqual("fdAT"u8))
                throw new InvalidDataException("Animated PNG output is not accepted for reports.");
            if (type.SequenceEqual("IDAT"u8)) idatSeen = true;
            if (type.SequenceEqual("IEND"u8))
            {
                if (length != 0 || offset + chunkBytes != png.Length)
                    throw new InvalidDataException("Report worker PNG has an invalid IEND boundary.");
                iendSeen = true;
            }
            offset = checked(offset + (int)chunkBytes);
        }
        if (!idatSeen || !iendSeen)
            throw new InvalidDataException("Report worker PNG is missing image data or its final boundary.");

        var pixels = checked((long)width * height);
        return (pixels, ReportWorkerLimits.DecodedBytes(width, height));
    }

    private static uint Crc32(ReadOnlySpan<byte> bytes)
    {
        var crc = uint.MaxValue;
        foreach (var value in bytes)
        {
            crc ^= value;
            for (var bit = 0; bit < 8; bit++)
                crc = (crc & 1) == 0 ? crc >> 1 : 0xEDB88320u ^ (crc >> 1);
        }
        return ~crc;
    }
}
