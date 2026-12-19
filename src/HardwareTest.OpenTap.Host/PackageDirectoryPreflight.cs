using System.Buffers.Binary;

namespace HardwareTest.OpenTap.Host;

internal static class PackageDirectoryPreflight
{
    internal static void RequireDeclaredEntryCount(Stream archive, int maximumEntries,
        CancellationToken cancellationToken)
    {
        const uint endSignature = 0x06054B50;
        const uint zip64LocatorSignature = 0x07064B50;
        const uint zip64EndSignature = 0x06064B50;
        const int endSize = 22;
        cancellationToken.ThrowIfCancellationRequested();
        if (archive.Length < endSize) throw new InvalidDataException("Offline archive has no ZIP directory.");
        var tailLength = (int)Math.Min(archive.Length, endSize + ushort.MaxValue);
        var tail = new byte[tailLength];
        archive.Position = archive.Length - tailLength;
        archive.ReadExactlyAsync(tail, cancellationToken).AsTask().GetAwaiter().GetResult();
        var endOffset = -1;
        for (var index = tail.Length - endSize; index >= 0; index--)
        {
            var candidate = tail.AsSpan(index);
            if (BinaryPrimitives.ReadUInt32LittleEndian(candidate) != endSignature) continue;
            var commentLength = BinaryPrimitives.ReadUInt16LittleEndian(candidate[20..]);
            if (index + endSize + commentLength == tail.Length) { endOffset = index; break; }
        }
        if (endOffset < 0) throw new InvalidDataException("Offline archive has no valid ZIP directory.");
        var end = tail.AsSpan(endOffset, endSize);
        var disk = BinaryPrimitives.ReadUInt16LittleEndian(end[4..]);
        var centralDisk = BinaryPrimitives.ReadUInt16LittleEndian(end[6..]);
        var diskEntries = BinaryPrimitives.ReadUInt16LittleEndian(end[8..]);
        var totalEntries = BinaryPrimitives.ReadUInt16LittleEndian(end[10..]);
        var centralSize = BinaryPrimitives.ReadUInt32LittleEndian(end[12..]);
        var centralOffset = BinaryPrimitives.ReadUInt32LittleEndian(end[16..]);
        if (disk != 0 || centralDisk != 0 || diskEntries != totalEntries)
            throw new InvalidDataException("Multi-volume offline archives are not supported.");

        ulong declaredEntries = totalEntries;
        ulong directorySize = centralSize;
        ulong directoryOffset = centralOffset;
        if (totalEntries == ushort.MaxValue || centralSize == uint.MaxValue || centralOffset == uint.MaxValue)
        {
            var absoluteEnd = archive.Length - tailLength + endOffset;
            if (absoluteEnd < 20) throw new InvalidDataException("Offline ZIP64 archive has no directory locator.");
            var locator = ReadAt(archive, absoluteEnd - 20, 20, cancellationToken);
            if (BinaryPrimitives.ReadUInt32LittleEndian(locator) != zip64LocatorSignature
                || BinaryPrimitives.ReadUInt32LittleEndian(locator.AsSpan(4)) != 0
                || BinaryPrimitives.ReadUInt32LittleEndian(locator.AsSpan(16)) != 1)
            {
                throw new InvalidDataException("Offline ZIP64 archive has an invalid directory locator.");
            }
            var zip64Offset = BinaryPrimitives.ReadUInt64LittleEndian(locator.AsSpan(8));
            if (archive.Length < 56 || zip64Offset > (ulong)(archive.Length - 56))
                throw new InvalidDataException("Offline ZIP64 archive has an invalid directory offset.");
            var zip64End = ReadAt(archive, (long)zip64Offset, 56, cancellationToken);
            if (BinaryPrimitives.ReadUInt32LittleEndian(zip64End) != zip64EndSignature
                || BinaryPrimitives.ReadUInt64LittleEndian(zip64End.AsSpan(4)) < 44
                || BinaryPrimitives.ReadUInt32LittleEndian(zip64End.AsSpan(16)) != 0
                || BinaryPrimitives.ReadUInt32LittleEndian(zip64End.AsSpan(20)) != 0)
            {
                throw new InvalidDataException("Multi-volume offline ZIP64 archives are not supported.");
            }
            var zip64DiskEntries = BinaryPrimitives.ReadUInt64LittleEndian(zip64End.AsSpan(24));
            declaredEntries = BinaryPrimitives.ReadUInt64LittleEndian(zip64End.AsSpan(32));
            directorySize = BinaryPrimitives.ReadUInt64LittleEndian(zip64End.AsSpan(40));
            directoryOffset = BinaryPrimitives.ReadUInt64LittleEndian(zip64End.AsSpan(48));
            if (zip64DiskEntries != declaredEntries)
                throw new InvalidDataException("Multi-volume offline ZIP64 archives are not supported.");
        }
        cancellationToken.ThrowIfCancellationRequested();
        if (declaredEntries > (ulong)maximumEntries)
            throw new InvalidDataException("Offline archive exceeds the supported entry-count limit.");
        RequireCentralDirectoryEntries(archive, directoryOffset, directorySize, declaredEntries, cancellationToken);
        archive.Position = 0;
    }

    private static void RequireCentralDirectoryEntries(Stream archive, ulong directoryOffset,
        ulong directorySize, ulong declaredEntries, CancellationToken cancellationToken)
    {
        const uint entrySignature = 0x02014B50;
        const uint signatureRecord = 0x05054B50;
        const int headerSize = 46;
        var archiveLength = (ulong)archive.Length;
        if (directoryOffset > archiveLength || directorySize > archiveLength - directoryOffset)
            throw new InvalidDataException("Offline archive has an invalid central-directory range.");
        var directoryEnd = directoryOffset + directorySize;
        archive.Position = (long)directoryOffset;
        var header = new byte[headerSize];
        for (ulong index = 0; index < declaredEntries; index++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if ((ulong)archive.Position > directoryEnd || directoryEnd - (ulong)archive.Position < headerSize)
                throw new InvalidDataException("Offline archive entry count does not match its central directory.");
            archive.ReadExactlyAsync(header, cancellationToken).AsTask().GetAwaiter().GetResult();
            if (BinaryPrimitives.ReadUInt32LittleEndian(header) != entrySignature)
                throw new InvalidDataException("Offline archive entry count does not match its central directory.");
            var nameLength = BinaryPrimitives.ReadUInt16LittleEndian(header.AsSpan(28));
            var extraLength = BinaryPrimitives.ReadUInt16LittleEndian(header.AsSpan(30));
            var commentLength = BinaryPrimitives.ReadUInt16LittleEndian(header.AsSpan(32));
            var startDisk = BinaryPrimitives.ReadUInt16LittleEndian(header.AsSpan(34));
            if (startDisk != 0 && startDisk != ushort.MaxValue)
                throw new InvalidDataException("Multi-volume offline archives are not supported.");
            var variableLength = (ulong)nameLength + extraLength + commentLength;
            if ((ulong)archive.Position > directoryEnd || variableLength > directoryEnd - (ulong)archive.Position)
                throw new InvalidDataException("Offline archive has a truncated central-directory entry.");
            archive.Position += (long)variableLength;
        }
        var remaining = directoryEnd - (ulong)archive.Position;
        if (remaining == 0) return;
        if (remaining < 6) throw new InvalidDataException("Offline archive entry count does not match its central directory.");
        var signature = new byte[6];
        archive.ReadExactlyAsync(signature, cancellationToken).AsTask().GetAwaiter().GetResult();
        var signatureLength = BinaryPrimitives.ReadUInt16LittleEndian(signature.AsSpan(4));
        if (BinaryPrimitives.ReadUInt32LittleEndian(signature) != signatureRecord || remaining != 6UL + signatureLength)
            throw new InvalidDataException("Offline archive entry count does not match its central directory.");
    }

    private static byte[] ReadAt(Stream stream, long offset, int length,
        CancellationToken cancellationToken)
    {
        var bytes = new byte[length];
        stream.Position = offset;
        stream.ReadExactlyAsync(bytes, cancellationToken).AsTask().GetAwaiter().GetResult();
        return bytes;
    }
}
