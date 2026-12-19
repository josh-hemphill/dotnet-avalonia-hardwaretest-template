using System.Buffers;
using System.Buffers.Binary;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Xml;
using System.Xml.Linq;
using OpenTap;
using OpenTap.Package;

namespace HardwareTest.Authoring;

internal readonly record struct AuthoringArchiveLimits(
    long MaximumArchiveBytes,
    int MaximumEntries,
    int MaximumPathDepth,
    long MaximumEntryBytes,
    long MaximumExpandedBytes,
    long MaximumCompressionRatio)
{
    internal static readonly AuthoringArchiveLimits Default = new(
        512L * 1024 * 1024, 10_000, 32, 512L * 1024 * 1024, 512L * 1024 * 1024, 1_000);

    internal void Validate()
    {
        if (MaximumArchiveBytes <= 0 || MaximumEntries <= 0 || MaximumPathDepth <= 0
            || MaximumEntryBytes <= 0 || MaximumExpandedBytes <= 0 || MaximumCompressionRatio <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(AuthoringArchiveLimits), "Archive limits must be positive.");
        }
    }
}

internal sealed record AuthoringArchiveSnapshot(
    string Path,
    string Sha256,
    long CompressedBytes,
    long ExpandedBytes,
    int Entries,
    AuthoringArchiveLimits Limits);

internal sealed class AuthoringArchiveOperationBudget(AuthoringArchiveLimits limits)
{
    private long compressedBytes;
    private long expandedBytes;
    private int entries;

    internal long RemainingCompressedBytes => limits.MaximumArchiveBytes - compressedBytes;
    internal long RemainingExpandedBytes => limits.MaximumExpandedBytes - expandedBytes;
    internal int RemainingEntries => limits.MaximumEntries - entries;

    internal void Reserve(long compressed, long expanded, int entryCount)
    {
        if (compressed > limits.MaximumArchiveBytes - compressedBytes
            || expanded > limits.MaximumExpandedBytes - expandedBytes
            || entryCount > limits.MaximumEntries - entries)
        {
            throw new AuthoringWorkspaceException("Package preparation exceeds the aggregate archive resource budget.");
        }

        compressedBytes += compressed;
        expandedBytes += expanded;
        entries += entryCount;
    }
}

/// Validates an incoming package against its own bytes before merging into a selected home.
internal static partial class AuthoringPackageImport
{
    private const long MaximumMetadataBytes = 8L * 1024 * 1024;

    internal static AuthoringArchiveSnapshot CaptureArchive(string path, string destination,
        CancellationToken cancellationToken, AuthoringArchiveLimits? limits = null,
        AuthoringArchiveOperationBudget? operationBudget = null)
    {
        using var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read,
            bufferSize: 64 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
        return CaptureArchive(input, destination, cancellationToken, limits, operationBudget);
    }

    internal static AuthoringArchiveSnapshot CaptureArchive(Stream input, string destination,
        CancellationToken cancellationToken, AuthoringArchiveLimits? limits = null,
        AuthoringArchiveOperationBudget? operationBudget = null)
    {
        ArgumentNullException.ThrowIfNull(input);
        var selectedLimits = limits ?? AuthoringArchiveLimits.Default;
        selectedLimits.Validate();
        cancellationToken.ThrowIfCancellationRequested();
        var available = Math.Min(selectedLimits.MaximumArchiveBytes,
            operationBudget?.RemainingCompressedBytes ?? selectedLimits.MaximumArchiveBytes);
        long? declaredLength = null;
        if (input.CanSeek)
        {
            declaredLength = input.Length - input.Position;
            if (declaredLength < 0 || declaredLength > available)
                throw new AuthoringWorkspaceException("Offline archive exceeds the supported compressed-size limit.");
        }

        var createdDestination = false;
        try
        {
            using var output = new FileStream(destination, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                bufferSize: 64 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
            createdDestination = true;
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            var buffer = ArrayPool<byte>.Shared.Rent(64 * 1024);
            long total = 0;
            try
            {
                int count;
                while ((count = input.ReadAsync(buffer.AsMemory(0, buffer.Length), cancellationToken)
                    .AsTask().GetAwaiter().GetResult()) != 0)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (count > available - total)
                        throw new AuthoringWorkspaceException("Offline archive grew beyond the supported compressed-size limit.");
                    hash.AppendData(buffer, 0, count);
                    output.WriteAsync(buffer.AsMemory(0, count), cancellationToken).AsTask().GetAwaiter().GetResult();
                    total += count;
                }
                cancellationToken.ThrowIfCancellationRequested();
                if (declaredLength is not null && total != declaredLength)
                    throw new AuthoringWorkspaceException("Offline archive changed while it was being captured.");
                output.Flush(flushToDisk: true);
                output.Dispose();
                var inspectionLimits = selectedLimits with
                {
                    MaximumArchiveBytes = available,
                    MaximumExpandedBytes = Math.Min(selectedLimits.MaximumExpandedBytes,
                        operationBudget?.RemainingExpandedBytes ?? selectedLimits.MaximumExpandedBytes),
                    MaximumEntries = Math.Min(selectedLimits.MaximumEntries,
                        operationBudget?.RemainingEntries ?? selectedLimits.MaximumEntries)
                };
                var inspection = InspectArchive(destination, inspectionLimits, cancellationToken);
                operationBudget?.Reserve(total, inspection.ExpandedBytes, inspection.Entries);
                return new(destination, Convert.ToHexString(hash.GetHashAndReset()), total,
                    inspection.ExpandedBytes, inspection.Entries, selectedLimits);
            }
            finally { ArrayPool<byte>.Shared.Return(buffer); }
        }
        catch
        {
            try { if (createdDestination && File.Exists(destination)) File.Delete(destination); }
            catch (IOException) { /* The operation-owned directory is removed by its coordinator. */ }
            catch (UnauthorizedAccessException) { /* Preserve the original intake failure. */ }
            throw;
        }
    }

    internal static AuthoringArchiveSnapshot OpenArchiveSnapshot(string path, string expectedSha256,
        long expectedLength, long expectedExpandedBytes, int expectedEntries,
        CancellationToken cancellationToken, AuthoringArchiveLimits? limits = null)
    {
        var selectedLimits = limits ?? AuthoringArchiveLimits.Default;
        selectedLimits.Validate();
        var info = new FileInfo(path);
        if (!info.Exists || info.Length != expectedLength || info.Length > selectedLimits.MaximumArchiveBytes)
            throw new AuthoringWorkspaceException("Offline import identity differs from captured request.");
        var actualHash = HashArchive(path, selectedLimits.MaximumArchiveBytes, cancellationToken);
        if (!actualHash.Equals(expectedSha256, StringComparison.OrdinalIgnoreCase))
            throw new AuthoringWorkspaceException("Offline import identity differs from captured request.");
        var inspection = InspectArchive(path, selectedLimits, cancellationToken);
        if (inspection.ExpandedBytes != expectedExpandedBytes || inspection.Entries != expectedEntries)
            throw new AuthoringWorkspaceException("Offline import resource pins differ from the captured request.");
        return new(path, actualHash, info.Length, inspection.ExpandedBytes, inspection.Entries, selectedLimits);
    }

    internal static AuthoringArchiveSnapshot ReopenArchiveSnapshot(AuthoringArchiveSnapshot snapshot,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        return OpenArchiveSnapshot(snapshot.Path, snapshot.Sha256, snapshot.CompressedBytes,
            snapshot.ExpandedBytes, snapshot.Entries, cancellationToken, snapshot.Limits);
    }

    internal static void Install(string path, string home, AuthoringManifest manifest,
        Action<string, string, CancellationToken> copy, CancellationToken cancellationToken = default,
        Action<string>? afterExtractionWrite = null, Action<string>? beforeParse = null)
        => Install(path, home, manifest, copy, AuthoringArchiveLimits.Default, cancellationToken,
            afterExtractionWrite, beforeParse);

    internal static void Install(string path, string home, AuthoringManifest manifest,
        Action<string, string, CancellationToken> copy, AuthoringArchiveLimits limits,
        CancellationToken cancellationToken = default, Action<string>? afterExtractionWrite = null,
        Action<string>? beforeParse = null)
    {
        limits.Validate();
        cancellationToken.ThrowIfCancellationRequested();
        if (Directory.Exists(path))
        {
            // Validate and publish the same owned bytes, even if the unpacked source changes later.
            var captured = AuthoringBuildService.CaptureTree(path, "import", true);
            if (captured.Files.Any(file => file.Target != file.Path)) throw new AuthoringWorkspaceException("Offline package cannot contain links.");
            var ownedFolder = Path.Combine(Path.GetTempPath(), "ht-import-folder-" + Guid.NewGuid().ToString("N"));
            _ = Directory.CreateDirectory(ownedFolder);
            try
            {
                foreach (var file in captured.Files)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var destination = Path.Combine(ownedFolder, file.RelativePath);
                    AuthoringBuildService.EnsureContained(ownedFolder, destination);
                    _ = Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
                    AuthoringBuildService.Materialize(file, destination);
                }
                beforeParse?.Invoke(ownedFolder);
                cancellationToken.ThrowIfCancellationRequested();
                var package = Validate(ownedFolder, Path.Combine(ownedFolder, "package.xml"), manifest,
                    cancellationToken);
                cancellationToken.ThrowIfCancellationRequested();
                PublishLayout(ownedFolder, "package.xml", package, home, copy, cancellationToken);
            }
            finally { Directory.Delete(ownedFolder, recursive: true); }
            return;
        }
        if (!path.EndsWith(".TapPackage", StringComparison.OrdinalIgnoreCase) && !path.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
            throw new AuthoringWorkspaceException("Use a .TapPackage, .zip or unpacked package folder.");
        var capturedArchive = Path.Combine(Path.GetTempPath(), "ht-import-snapshot-" + Guid.NewGuid().ToString("N") + ".TapPackage");
        try
        {
            var snapshot = CaptureArchive(path, capturedArchive, cancellationToken, limits);
            Install(snapshot, home, manifest, copy, cancellationToken, afterExtractionWrite, beforeParse);
        }
        finally { if (File.Exists(capturedArchive)) File.Delete(capturedArchive); }
    }

    internal static void Install(AuthoringArchiveSnapshot snapshot, string home, AuthoringManifest manifest,
        Action<string, string, CancellationToken> copy, CancellationToken cancellationToken = default,
        Action<string>? afterExtractionWrite = null, Action<string>? beforeParse = null,
        HardwareTest.MachinePolicy.MachinePackagePin? pin = null,
        HardwareTest.OpenTap.Host.ExecutablePackageReadBudget? budget = null)
    {
        snapshot = ReopenArchiveSnapshot(snapshot, cancellationToken);
        var limits = snapshot.Limits;
        limits.Validate();
        cancellationToken.ThrowIfCancellationRequested();
        var owned = Path.Combine(Path.GetTempPath(), "ht-import-" + Guid.NewGuid().ToString("N"));
        _ = Directory.CreateDirectory(owned);
        try
        {
            using (var archiveStream = new FileStream(snapshot.Path, FileMode.Open, FileAccess.Read, FileShare.Read,
                bufferSize: 64 * 1024, FileOptions.RandomAccess))
            {
                var archiveLength = archiveStream.Length;
                if (archiveLength != snapshot.CompressedBytes || archiveLength > limits.MaximumArchiveBytes)
                    throw new AuthoringWorkspaceException("Offline archive changed after its bounded capture.");
                RequireDeclaredEntryCount(archiveStream, limits.MaximumEntries, cancellationToken);
                using (var archive = new ZipArchive(archiveStream, ZipArchiveMode.Read, leaveOpen: true))
                {
                    var plan = PlanArchive(archive, owned, limits, cancellationToken);
                    if (plan.Count != snapshot.Entries || plan.Sum(item => item.Entry.Length) != snapshot.ExpandedBytes)
                        throw new AuthoringWorkspaceException("Offline archive changed after its bounded preflight.");
                    foreach (var entry in plan.Where(item => !item.Directory))
                        budget?.ReserveExpanded(snapshot.Sha256, entry.Relative, entry.Entry.Length);
                    ExtractArchive(plan, owned, limits, cancellationToken, afterExtractionWrite);
                }
                if (archiveStream.Length != archiveLength)
                    throw new AuthoringWorkspaceException("Offline archive changed while it was being extracted.");
            }
            var metadata = Directory.GetFiles(owned, "package.xml", SearchOption.AllDirectories);
            if (metadata.Length != 1) throw new AuthoringWorkspaceException("Offline archive must contain one package.xml identity.");
            beforeParse?.Invoke(snapshot.Path);
            cancellationToken.ThrowIfCancellationRequested();
            var package = Validate(owned, metadata[0], manifest, cancellationToken);
            if (pin is not null)
            {
                var version = (string?)XElement.Load(metadata[0]).Attribute("Version") ?? string.Empty;
                RequireAuthenticity(() => HardwareTest.OpenTap.Host.ExecutablePackageTrust.RequirePackageIdentity(pin, package.Name, version));
            }
            var relativeMetadata = Path.GetRelativePath(owned, metadata[0]).Replace('\\', '/');
            cancellationToken.ThrowIfCancellationRequested();
            PublishLayout(owned, relativeMetadata, package, home, copy, cancellationToken);
        }
        finally { Directory.Delete(owned, recursive: true); }
    }

    private sealed record PackageLayout(string Name, IReadOnlyList<string> Files);
    private sealed record ArchiveEntryPlan(ZipArchiveEntry Entry, string Relative, bool Directory);
    private readonly record struct ArchiveInspection(int Entries, long ExpandedBytes);

    private static ArchiveInspection InspectArchive(string path, AuthoringArchiveLimits limits,
        CancellationToken cancellationToken)
    {
        using var archiveStream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read,
            bufferSize: 64 * 1024, FileOptions.RandomAccess);
        if (archiveStream.Length > limits.MaximumArchiveBytes)
            throw new AuthoringWorkspaceException("Offline archive exceeds the supported compressed-size limit.");
        RequireDeclaredEntryCount(archiveStream, limits.MaximumEntries, cancellationToken);
        using var archive = new ZipArchive(archiveStream, ZipArchiveMode.Read, leaveOpen: true);
        var plan = PlanArchive(archive, Path.GetTempPath(), limits, cancellationToken);
        return new(plan.Count, plan.Sum(item => item.Entry.Length));
    }

    private static void RequireDeclaredEntryCount(FileStream archive, int maximumEntries,
        CancellationToken cancellationToken)
    {
        const uint endSignature = 0x06054B50;
        const uint zip64LocatorSignature = 0x07064B50;
        const uint zip64EndSignature = 0x06064B50;
        const int endSize = 22;
        cancellationToken.ThrowIfCancellationRequested();
        if (archive.Length < endSize) throw new AuthoringWorkspaceException("Offline archive has no ZIP directory.");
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
        if (endOffset < 0) throw new AuthoringWorkspaceException("Offline archive has no valid ZIP directory.");
        var end = tail.AsSpan(endOffset, endSize);
        var disk = BinaryPrimitives.ReadUInt16LittleEndian(end[4..]);
        var centralDisk = BinaryPrimitives.ReadUInt16LittleEndian(end[6..]);
        var diskEntries = BinaryPrimitives.ReadUInt16LittleEndian(end[8..]);
        var totalEntries = BinaryPrimitives.ReadUInt16LittleEndian(end[10..]);
        var centralSize = BinaryPrimitives.ReadUInt32LittleEndian(end[12..]);
        var centralOffset = BinaryPrimitives.ReadUInt32LittleEndian(end[16..]);
        if (disk != 0 || centralDisk != 0 || diskEntries != totalEntries)
            throw new AuthoringWorkspaceException("Multi-volume offline archives are not supported.");

        ulong declaredEntries = totalEntries;
        ulong directorySize = centralSize;
        ulong directoryOffset = centralOffset;
        if (totalEntries == ushort.MaxValue || centralSize == uint.MaxValue || centralOffset == uint.MaxValue)
        {
            var absoluteEnd = archive.Length - tailLength + endOffset;
            if (absoluteEnd < 20) throw new AuthoringWorkspaceException("Offline ZIP64 archive has no directory locator.");
            var locator = ReadAt(archive, absoluteEnd - 20, 20, cancellationToken);
            if (BinaryPrimitives.ReadUInt32LittleEndian(locator) != zip64LocatorSignature
                || BinaryPrimitives.ReadUInt32LittleEndian(locator.AsSpan(4)) != 0
                || BinaryPrimitives.ReadUInt32LittleEndian(locator.AsSpan(16)) != 1)
            {
                throw new AuthoringWorkspaceException("Offline ZIP64 archive has an invalid directory locator.");
            }
            var zip64Offset = BinaryPrimitives.ReadUInt64LittleEndian(locator.AsSpan(8));
            if (archive.Length < 56 || zip64Offset > (ulong)(archive.Length - 56))
                throw new AuthoringWorkspaceException("Offline ZIP64 archive has an invalid directory offset.");
            var zip64End = ReadAt(archive, (long)zip64Offset, 56, cancellationToken);
            if (BinaryPrimitives.ReadUInt32LittleEndian(zip64End) != zip64EndSignature
                || BinaryPrimitives.ReadUInt64LittleEndian(zip64End.AsSpan(4)) < 44
                || BinaryPrimitives.ReadUInt32LittleEndian(zip64End.AsSpan(16)) != 0
                || BinaryPrimitives.ReadUInt32LittleEndian(zip64End.AsSpan(20)) != 0)
            {
                throw new AuthoringWorkspaceException("Multi-volume offline ZIP64 archives are not supported.");
            }
            var zip64DiskEntries = BinaryPrimitives.ReadUInt64LittleEndian(zip64End.AsSpan(24));
            declaredEntries = BinaryPrimitives.ReadUInt64LittleEndian(zip64End.AsSpan(32));
            directorySize = BinaryPrimitives.ReadUInt64LittleEndian(zip64End.AsSpan(40));
            directoryOffset = BinaryPrimitives.ReadUInt64LittleEndian(zip64End.AsSpan(48));
            if (zip64DiskEntries != declaredEntries)
                throw new AuthoringWorkspaceException("Multi-volume offline ZIP64 archives are not supported.");
        }
        cancellationToken.ThrowIfCancellationRequested();
        if (declaredEntries > (ulong)maximumEntries)
            throw new AuthoringWorkspaceException("Offline archive exceeds the supported entry-count limit.");
        RequireCentralDirectoryEntries(archive, directoryOffset, directorySize, declaredEntries, cancellationToken);
        archive.Position = 0;
    }

    private static void RequireCentralDirectoryEntries(FileStream archive, ulong directoryOffset,
        ulong directorySize, ulong declaredEntries, CancellationToken cancellationToken)
    {
        const uint entrySignature = 0x02014B50;
        const uint signatureRecord = 0x05054B50;
        const int headerSize = 46;
        var archiveLength = (ulong)archive.Length;
        if (directoryOffset > archiveLength || directorySize > archiveLength - directoryOffset)
            throw new AuthoringWorkspaceException("Offline archive has an invalid central-directory range.");
        var directoryEnd = directoryOffset + directorySize;
        archive.Position = (long)directoryOffset;
        var header = new byte[headerSize];
        for (ulong index = 0; index < declaredEntries; index++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if ((ulong)archive.Position > directoryEnd || directoryEnd - (ulong)archive.Position < headerSize)
                throw new AuthoringWorkspaceException("Offline archive entry count does not match its central directory.");
            archive.ReadExactlyAsync(header, cancellationToken).AsTask().GetAwaiter().GetResult();
            if (BinaryPrimitives.ReadUInt32LittleEndian(header) != entrySignature)
                throw new AuthoringWorkspaceException("Offline archive entry count does not match its central directory.");
            var nameLength = BinaryPrimitives.ReadUInt16LittleEndian(header.AsSpan(28));
            var extraLength = BinaryPrimitives.ReadUInt16LittleEndian(header.AsSpan(30));
            var commentLength = BinaryPrimitives.ReadUInt16LittleEndian(header.AsSpan(32));
            var startDisk = BinaryPrimitives.ReadUInt16LittleEndian(header.AsSpan(34));
            if (startDisk != 0 && startDisk != ushort.MaxValue)
                throw new AuthoringWorkspaceException("Multi-volume offline archives are not supported.");
            var variableLength = (ulong)nameLength + extraLength + commentLength;
            if ((ulong)archive.Position > directoryEnd || variableLength > directoryEnd - (ulong)archive.Position)
                throw new AuthoringWorkspaceException("Offline archive has a truncated central-directory entry.");
            archive.Position += (long)variableLength;
        }
        var remaining = directoryEnd - (ulong)archive.Position;
        if (remaining == 0) return;
        if (remaining < 6) throw new AuthoringWorkspaceException("Offline archive entry count does not match its central directory.");
        var signature = new byte[6];
        archive.ReadExactlyAsync(signature, cancellationToken).AsTask().GetAwaiter().GetResult();
        var signatureLength = BinaryPrimitives.ReadUInt16LittleEndian(signature.AsSpan(4));
        if (BinaryPrimitives.ReadUInt32LittleEndian(signature) != signatureRecord || remaining != 6UL + signatureLength)
            throw new AuthoringWorkspaceException("Offline archive entry count does not match its central directory.");
    }

    private static byte[] ReadAt(FileStream stream, long offset, int length,
        CancellationToken cancellationToken)
    {
        var bytes = new byte[length];
        stream.Position = offset;
        stream.ReadExactlyAsync(bytes, cancellationToken).AsTask().GetAwaiter().GetResult();
        return bytes;
    }

    private static IReadOnlyList<ArchiveEntryPlan> PlanArchive(ZipArchive archive, string owned,
        AuthoringArchiveLimits limits, CancellationToken cancellationToken)
    {
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var plan = new List<ArchiveEntryPlan>();
        long expandedBytes = 0;
        foreach (var entry in archive.Entries)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (plan.Count >= limits.MaximumEntries)
                throw new AuthoringWorkspaceException("Offline archive exceeds the supported entry-count limit.");
            var relative = SafeRelative(entry.FullName.TrimEnd('/'), limits.MaximumPathDepth);
            if (!names.Add(relative) || ((entry.ExternalAttributes >> 16) & 0xF000) == 0xA000)
                throw new AuthoringWorkspaceException("Offline archive contains duplicate paths or links.");
            var directory = entry.FullName.EndsWith('/');
            if (entry.Length > limits.MaximumEntryBytes || (directory && entry.Length != 0))
                throw new AuthoringWorkspaceException("Offline archive entry exceeds the supported payload-size limit.");
            if (Path.GetFileName(relative).Equals("package.xml", StringComparison.OrdinalIgnoreCase)
                && entry.Length > MaximumMetadataBytes)
            {
                throw new AuthoringWorkspaceException("Offline package identity exceeds the supported metadata-size limit.");
            }
            if (entry.Length > limits.MaximumExpandedBytes - expandedBytes)
                throw new AuthoringWorkspaceException("Offline archive exceeds the supported expanded-payload limit.");
            expandedBytes += entry.Length;
            if (entry.Length > 0)
            {
                var minimumCompressedBytes = entry.Length / limits.MaximumCompressionRatio
                    + (entry.Length % limits.MaximumCompressionRatio == 0 ? 0 : 1);
                if (entry.CompressedLength < minimumCompressedBytes)
                    throw new AuthoringWorkspaceException("Offline archive entry exceeds the supported compression ratio.");
            }
            var destination = Path.Combine(owned, relative);
            AuthoringBuildService.EnsureContained(owned, destination);
            plan.Add(new(entry, relative, directory));
        }
        return plan;
    }

    private static void ExtractArchive(IReadOnlyList<ArchiveEntryPlan> plan, string owned,
        AuthoringArchiveLimits limits, CancellationToken cancellationToken,
        Action<string>? afterExtractionWrite)
    {
        var buffer = ArrayPool<byte>.Shared.Rent(64 * 1024);
        long expandedBytes = 0;
        try
        {
            foreach (var item in plan)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var destination = Path.Combine(owned, item.Relative);
                if (item.Directory) { _ = Directory.CreateDirectory(destination); continue; }
                _ = Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
                using var input = item.Entry.Open();
                using var output = new FileStream(destination, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                    bufferSize: 64 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
                long entryBytes = 0;
                int count;
                while ((count = input.ReadAsync(buffer.AsMemory(0, buffer.Length), cancellationToken)
                    .AsTask().GetAwaiter().GetResult()) != 0)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (count > item.Entry.Length - entryBytes
                        || count > limits.MaximumEntryBytes - entryBytes
                        || count > limits.MaximumExpandedBytes - expandedBytes)
                    {
                        throw new AuthoringWorkspaceException("Offline archive expanded beyond its streamed payload budget.");
                    }
                    output.WriteAsync(buffer.AsMemory(0, count), cancellationToken).AsTask().GetAwaiter().GetResult();
                    entryBytes += count;
                    expandedBytes += count;
                    afterExtractionWrite?.Invoke(owned);
                    cancellationToken.ThrowIfCancellationRequested();
                }
                if (entryBytes != item.Entry.Length)
                    throw new AuthoringWorkspaceException("Offline archive entry length changed during extraction.");
            }
        }
        finally { ArrayPool<byte>.Shared.Return(buffer); }
    }

    private static PackageLayout Validate(string root, string metadata, AuthoringManifest manifest,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (new FileInfo(metadata).Length > MaximumMetadataBytes)
            throw new AuthoringWorkspaceException("Offline package identity exceeds the supported metadata-size limit.");
        using var metadataStream = File.OpenRead(metadata);
        using var reader = XmlReader.Create(metadataStream, new XmlReaderSettings
        {
            DtdProcessing = DtdProcessing.Prohibit,
            XmlResolver = null,
            MaxCharactersInDocument = MaximumMetadataBytes
        });
        var xml = XDocument.Load(reader).Root;
        cancellationToken.ThrowIfCancellationRequested();
        if (xml?.Name.LocalName != "Package") throw new AuthoringWorkspaceException("Offline package has no package identity.");
        var name = ((string?)xml.Attribute("Name"))?.Trim();
        if (string.IsNullOrWhiteSpace(name) || name is "." or ".." || name.IndexOfAny(['/', '\\', ':']) >= 0)
            throw new AuthoringWorkspaceException("Invalid offline package identity.");
        try
        {
            var version = SemanticVersion.Parse((string?)xml.Attribute("Version") ?? "");
            foreach (var dependency in manifest.Dependencies.Where(d => d.Package.Equals(name, StringComparison.OrdinalIgnoreCase)))
                RequireVersion(dependency.Version, version);
            foreach (var dependency in manifest.OptionalDependencies.Where(d => d.Package.Equals(name, StringComparison.OrdinalIgnoreCase)))
                RequireVersion(dependency.Version, version);
        }
        catch (Exception error) when (error is FormatException or ArgumentException)
        { throw new AuthoringWorkspaceException("Invalid offline package version metadata.", error); }
        var files = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var file in xml.Descendants().Where(element => element.Name.LocalName == "File"))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var relative = SafeRelative((string?)file.Attribute("Path"));
            var source = Path.Combine(root, relative);
            if (!files.Add(relative)) throw new AuthoringWorkspaceException("Offline package contains duplicate or case-colliding declared paths.");
            AuthoringBuildService.EnsureContained(root, source);
            if (!File.Exists(source)) throw new AuthoringWorkspaceException($"Offline package declared payload missing: '{relative}'.");
        }
        if (name.Equals(OpenTapHomeBootstrapper.InstrumentComponentsPackageName, StringComparison.OrdinalIgnoreCase))
        {
            try { _ = AuthoringAdapterPayloadInspection.ValidateLibraryMetadata(root, xml); }
            catch (IOException error) { throw new AuthoringWorkspaceException(error.Message, error); }
        }
        if (name.Equals("OpenTAP", StringComparison.OrdinalIgnoreCase))
        {
            foreach (var runtime in new[] { "OpenTap.dll", "OpenTap.Package.dll", "tap.dll", "tap.runtimeconfig.json" })
            {
                if (!File.Exists(Path.Combine(root, runtime))) throw new AuthoringWorkspaceException($"Offline OpenTAP runtime missing: '{runtime}'.");
                _ = files.Add(runtime);
            }
        }

        return new(name.Equals(OpenTapHomeBootstrapper.InstrumentComponentsPackageName, StringComparison.OrdinalIgnoreCase)
            ? OpenTapHomeBootstrapper.InstrumentComponentsPackageName : name, files.ToArray());
    }

    private static void PublishLayout(string source, string metadata, PackageLayout package, string home,
        Action<string, string, CancellationToken> copy, CancellationToken cancellationToken)
    {
        var rooted = metadata == $"Packages/{package.Name}/package.xml";
        if (!rooted && metadata != "package.xml")
            throw new AuthoringWorkspaceException("Offline archive package.xml must be at its root or Packages/<name>/package.xml.");
        var engine = package.Name.Equals("OpenTAP", StringComparison.OrdinalIgnoreCase);
        var library = package.Name.Equals(OpenTapHomeBootstrapper.InstrumentComponentsPackageName, StringComparison.OrdinalIgnoreCase);
        var homeLayout = rooted || engine || library;
        var metadataTarget = homeLayout ? $"Packages/{package.Name}/package.xml" : "package.xml";
        // Only declared payload and identity are published. Extra archive entries never overwrite an existing home.
        var filtered = Path.Combine(Path.GetTempPath(), "ht-import-layout-" + Guid.NewGuid().ToString("N"));
        _ = Directory.CreateDirectory(filtered);
        try
        {
            Stage(metadata, metadataTarget);
            foreach (var relative in package.Files)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var parts = relative.Replace('\\', '/').Split('/');
                if ((rooted || engine || library) && parts[0].Equals("Packages", StringComparison.OrdinalIgnoreCase)
                    && (parts.Length < 3 || !parts[1].Equals(package.Name, StringComparison.OrdinalIgnoreCase)))
                {
                    throw new AuthoringWorkspaceException("Offline package cannot replace another package's payload.");
                }

                if ((rooted || library) && !engine && parts.Length == 1 && new[] { "OpenTap.dll", "OpenTap.Package.dll", "tap.dll", "tap.runtimeconfig.json", "tap", "tap.exe" }.Contains(parts[0], StringComparer.OrdinalIgnoreCase))
                    throw new AuthoringWorkspaceException("Only an OpenTAP package can replace engine runtime files.");
                if (!library && AuthoringAdapterPayloadInspection.LibraryFiles.Contains(parts[^1], StringComparer.OrdinalIgnoreCase))
                    throw new AuthoringWorkspaceException("Only an InstrumentComponents.OpenTap package can replace its library payload.");
                Stage(relative, relative);
            }
            cancellationToken.ThrowIfCancellationRequested();
            copy(filtered, homeLayout ? home : Path.Combine(home, "Packages", package.Name), cancellationToken);
            // Importing custom bytes invalidates any earlier bundled-source attestation.
            if (library)
            {
                foreach (var directory in Directory.EnumerateDirectories(Path.Combine(home, "Packages"))
                    .Where(directory => Path.GetFileName(directory).Equals(package.Name, StringComparison.OrdinalIgnoreCase)))
                {
                    var provenance = Path.Combine(directory, "hardwaretest-provenance.json");
                    // Home publication merges files, so publish invalidation as an
                    // overwrite rather than leaving a removed file in the selected home.
                    if (File.Exists(provenance)) File.WriteAllText(provenance, """{"source":"custom"}""");
                }
            }
        }
        finally { Directory.Delete(filtered, recursive: true); }
        void Stage(string incoming, string outgoing)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (outgoing.Replace('\\', '/').Equals(metadataTarget, StringComparison.OrdinalIgnoreCase)
                && incoming.Replace('\\', '/') != metadata)
            {
                throw new AuthoringWorkspaceException("Offline package payload cannot replace its validated package metadata.");
            }

            var destination = Path.Combine(filtered, outgoing.Replace('/', Path.DirectorySeparatorChar));
            AuthoringBuildService.EnsureContained(filtered, destination);
            _ = Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
            CopyFile(Path.Combine(source, incoming.Replace('/', Path.DirectorySeparatorChar)), destination,
                cancellationToken);
        }
    }

    private static void CopyFile(string source, string destination, CancellationToken cancellationToken)
    {
        using var input = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.Read,
            bufferSize: 64 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
        using var output = new FileStream(destination, FileMode.Create, FileAccess.Write, FileShare.None,
            bufferSize: 64 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
        input.CopyToAsync(output, 64 * 1024, cancellationToken).GetAwaiter().GetResult();
        cancellationToken.ThrowIfCancellationRequested();
    }

    private static void RequireVersion(string requirement, SemanticVersion version)
    {
        if (!VersionSpecifier.Parse(requirement).IsCompatible(version))
            throw new AuthoringWorkspaceException($"Offline package version {version} does not satisfy declared requirement {requirement}.");
    }

    private static string SafeRelative(string? path, int maximumDepth = 32)
    {
        if (string.IsNullOrWhiteSpace(path) || Path.IsPathRooted(path) || path.Contains(':'))
            throw new AuthoringWorkspaceException("Invalid offline package payload path.");
        var normalized = path.Replace('\\', '/');
        var parts = normalized.Split('/');
        if (normalized.StartsWith('/') || parts.Length > maximumDepth || parts.Any(part => part is ".." or "." or ""))
            throw new AuthoringWorkspaceException("Offline package payload escapes its owned layout.");
        return normalized.Replace('/', Path.DirectorySeparatorChar);
    }

    private static string HashArchive(string path, long maximumBytes, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        using var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read,
            bufferSize: 64 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
        var expectedLength = input.Length;
        if (expectedLength > maximumBytes)
            throw new AuthoringWorkspaceException("Offline archive exceeds the supported compressed-size limit.");
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = ArrayPool<byte>.Shared.Rent(64 * 1024);
        long total = 0;
        try
        {
            int count;
            while ((count = input.ReadAsync(buffer.AsMemory(0, buffer.Length), cancellationToken)
                .AsTask().GetAwaiter().GetResult()) != 0)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (count > maximumBytes - total)
                    throw new AuthoringWorkspaceException("Offline archive grew beyond the supported compressed-size limit.");
                hash.AppendData(buffer, 0, count);
                total += count;
            }
            cancellationToken.ThrowIfCancellationRequested();
            if (total != expectedLength || input.Length != expectedLength)
                throw new AuthoringWorkspaceException("Offline archive changed while it was being captured.");
            return Convert.ToHexString(hash.GetHashAndReset());
        }
        finally { ArrayPool<byte>.Shared.Return(buffer); }
    }
}
