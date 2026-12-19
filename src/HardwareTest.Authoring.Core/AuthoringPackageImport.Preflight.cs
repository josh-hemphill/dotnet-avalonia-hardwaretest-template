using System.IO.Compression;
using HardwareTest.OpenTap.Host;

namespace HardwareTest.Authoring;

internal static partial class AuthoringPackageImport
{
    private sealed record ArchiveEntryPlan(ZipArchiveEntry Entry, string Relative, bool Directory);
    private readonly record struct ArchiveInspection(int Entries, long ExpandedBytes);

    private static ArchiveInspection InspectArchive(Stream archiveStream, AuthoringArchiveLimits limits,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (archiveStream.Length > limits.MaximumArchiveBytes)
            throw new AuthoringWorkspaceException("Offline archive exceeds the supported compressed-size limit.");
        RequireDeclaredEntryCount(archiveStream, limits.MaximumEntries, cancellationToken);
        using var archive = new ZipArchive(archiveStream, ZipArchiveMode.Read, leaveOpen: true);
        var plan = PlanArchive(archive, Path.GetTempPath(), limits, cancellationToken);
        return new(plan.Count, plan.Sum(item => item.Entry.Length));
    }

    private static void RequireDeclaredEntryCount(Stream stream, int maximumEntries, CancellationToken token)
    {
        try { PackageDirectoryPreflight.RequireDeclaredEntryCount(stream, maximumEntries, token); }
        catch (InvalidDataException error) { throw new AuthoringWorkspaceException(error.Message, error); }
    }

    // Inspect the exact owned input. Never reopen a caller path between approval and preflight.
    internal static void PreflightPackage(Stream input, AuthoringArchiveLimits limits, CancellationToken token,
        AuthoringArchiveOperationBudget? operation = null)
    {
        limits.Validate();
        if (operation is not null)
            limits = limits with
            {
                MaximumEntries = Math.Min(limits.MaximumEntries, operation.RemainingEntries),
                MaximumArchiveBytes = Math.Min(limits.MaximumArchiveBytes, operation.RemainingCompressedBytes),
                MaximumExpandedBytes = Math.Min(limits.MaximumExpandedBytes, operation.RemainingExpandedBytes),
            };
        var inspection = InspectArchive(input, limits, token);
        operation?.Reserve(input.Length, inspection.ExpandedBytes, inspection.Entries);
        input.Position = 0;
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
            var kind = (entry.ExternalAttributes >> 16) & 0xF000;
            if (!names.Add(relative) || kind != 0 && kind != (entry.FullName.EndsWith('/') ? 0x4000 : 0x8000))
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
}
