using System.IO.Compression;
using System.Xml.Linq;
using HardwareTest.OpenTap.Host;
using OpenTap;
using OpenTap.Package;

namespace HardwareTest.Authoring;

/// Validates an incoming package against its own bytes before merging into a selected home.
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

internal static partial class AuthoringPackageImport
{
    private const long MaximumMetadataBytes = 8L * 1024 * 1024;
    internal static void Install(string path, string home, AuthoringManifest manifest, Action<string, string> copy,
        string? embeddedReleaseSha256 = null, bool allowUnsignedDevelopment = false,
        CancellationToken cancellationToken = default, ExecutablePackageReadBudget? budget = null,
        HardwareTest.MachinePolicy.MachinePolicySnapshot? approvalPolicy = null)
    {
        if (Directory.Exists(path))
        {
            RequireAuthenticity(() => ExecutablePackageTrust.RequireUnpackedDevelopmentPackage(home,
                allowUnsignedDevelopment, approvalPolicy));
            // Validate and publish the same owned bytes, even if the unpacked source changes later.
            var captured = AuthoringBuildService.CaptureTree(path, "import", true);
            if (captured.Files.Any(file => file.Target != file.Path)) throw new AuthoringWorkspaceException("Offline package cannot contain links.");
            var ownedFolder = Path.Combine(Path.GetTempPath(), "ht-import-folder-" + Guid.NewGuid().ToString("N"));
            _ = Directory.CreateDirectory(ownedFolder);
            try
            {
                foreach (var file in captured.Files)
                {
                    var destination = Path.Combine(ownedFolder, file.RelativePath);
                    AuthoringBuildService.EnsureContained(ownedFolder, destination);
                    _ = Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
                    AuthoringBuildService.Materialize(file, destination);
                }
                var package = Validate(ownedFolder, Path.Combine(ownedFolder, "package.xml"), manifest);
                PublishLayout(ownedFolder, "package.xml", package, home, copy);
            }
            finally { Directory.Delete(ownedFolder, recursive: true); }
            return;
        }
        if (!path.EndsWith(".TapPackage", StringComparison.OrdinalIgnoreCase) && !path.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
            throw new AuthoringWorkspaceException("Use a .TapPackage, .zip or unpacked package folder.");
        AuthoringArchiveSnapshot snapshot;
        try { snapshot = ExecutablePackageTrust.Capture(path, cancellationToken, budget); }
        catch (InvalidDataException error) { throw new AuthoringWorkspaceException(error.Message, error); }
        Install(snapshot, home, manifest, copy, embeddedReleaseSha256, allowUnsignedDevelopment,
            cancellationToken, approvalPolicy, budget);
    }

    internal static void Install(AuthoringArchiveSnapshot snapshot, string home, AuthoringManifest manifest,
        Action<string, string> copy, string? embeddedReleaseSha256 = null, bool allowUnsignedDevelopment = false,
        CancellationToken cancellationToken = default,
        HardwareTest.MachinePolicy.MachinePolicySnapshot? approvalPolicy = null,
        ExecutablePackageReadBudget? budget = null)
    {
        HardwareTest.MachinePolicy.MachinePackagePin? approval = null;
        RequireAuthenticity(() => approval = ExecutablePackageTrust.RequirePackageArchive(snapshot,
            embeddedReleaseSha256, home, allowUnsignedDevelopment, approvalPolicy));
        InstallAuthenticated(snapshot, approval, home, manifest, copy, cancellationToken, budget);
    }

    internal static void Install(AuthoringArchiveSnapshot snapshot, HardwareTest.MachinePolicy.MachinePolicySnapshot policy,
        string home, AuthoringManifest manifest, Action<string, string> copy,
        CancellationToken cancellationToken = default, ExecutablePackageReadBudget? budget = null)
    {
        HardwareTest.MachinePolicy.MachinePackagePin? approval = null;
        RequireAuthenticity(() => approval = ExecutablePackageTrust.RequirePackageArchive(snapshot, policy));
        InstallAuthenticated(snapshot, approval, home, manifest, copy, cancellationToken, budget);
    }

    private static void InstallAuthenticated(AuthoringArchiveSnapshot snapshot,
        HardwareTest.MachinePolicy.MachinePackagePin? approval, string home, AuthoringManifest manifest,
        Action<string, string> copy, CancellationToken cancellationToken, ExecutablePackageReadBudget? budget)
    {
        var owned = Path.Combine(Path.GetTempPath(), "ht-import-" + Guid.NewGuid().ToString("N"));
        _ = Directory.CreateDirectory(owned);
        try
        {
            using (var bounded = new MemoryStream(snapshot.Bytes, writable: false))
                PreflightPackage(bounded, AuthoringArchiveLimits.Default, cancellationToken);
            using (var input = new MemoryStream(snapshot.Bytes, writable: false))
            using (var archive = new ZipArchive(input, ZipArchiveMode.Read, leaveOpen: false))
            {
                var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                long expanded = 0;
                foreach (var entry in archive.Entries)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var relative = SafeRelative(entry.FullName.TrimEnd('/'));
                    if (!names.Add(relative) || ((entry.ExternalAttributes >> 16) & 0xF000) == 0xA000)
                        throw new AuthoringWorkspaceException("Offline archive contains duplicate paths or links.");
                    var destination = Path.Combine(owned, relative);
                    AuthoringBuildService.EnsureContained(owned, destination);
                    if (entry.FullName.EndsWith('/')) { _ = Directory.CreateDirectory(destination); continue; }
                    if (entry.Length < 0 || entry.Length > ExecutablePackageTrust.MaximumPackageBytes
                        || checked(expanded += entry.Length) > ExecutablePackageTrust.MaximumPackageClosureBytes)
                    {
                        throw new AuthoringWorkspaceException("Offline archive expanded payload exceeds the supported limits.");
                    }
                    budget?.ReserveExpanded(snapshot.Sha256, relative.Replace('\\', '/'), entry.Length);
                    _ = Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
                    using var source = entry.Open();
                    var bytes = OfflineBenchReadBudget.Read(source, ExecutablePackageTrust.MaximumPackageBytes, cancellationToken);
                    if (bytes.LongLength != entry.Length) throw new AuthoringWorkspaceException("Offline archive entry length changed while extracting its owned snapshot.");
                    using var output = new FileStream(destination, FileMode.CreateNew, FileAccess.Write, FileShare.None);
                    output.Write(bytes);
                }
            }
            var metadata = Directory.GetFiles(owned, "package.xml", SearchOption.AllDirectories);
            if (metadata.Length != 1) throw new AuthoringWorkspaceException("Offline archive must contain one package.xml identity.");
            var package = Validate(owned, metadata[0], manifest);
            RequireAuthenticity(() => ExecutablePackageTrust.RequirePackageIdentity(approval, package.Name, package.Version));
            var relativeMetadata = Path.GetRelativePath(owned, metadata[0]).Replace('\\', '/');
            PublishLayout(owned, relativeMetadata, package, home, copy);
        }
        finally { Directory.Delete(owned, recursive: true); }
    }

    private static void RequireAuthenticity(Action check)
    {
        try { check(); }
        catch (InvalidDataException error) { throw new AuthoringWorkspaceException(error.Message, error); }
    }

    private sealed record PackageLayout(string Name, string Version, IReadOnlyList<string> Files);

    private static PackageLayout Validate(string root, string metadata, AuthoringManifest manifest)
    {
        var xml = XDocument.Load(metadata).Root;
        if (xml?.Name.LocalName != "Package") throw new AuthoringWorkspaceException("Offline package has no package identity.");
        var name = ((string?)xml.Attribute("Name"))?.Trim();
        if (string.IsNullOrWhiteSpace(name) || name is "." or ".." || name.IndexOfAny(['/', '\\', ':']) >= 0)
            throw new AuthoringWorkspaceException("Invalid offline package identity.");
        SemanticVersion version;
        try
        {
            version = SemanticVersion.Parse((string?)xml.Attribute("Version") ?? "");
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
            ? OpenTapHomeBootstrapper.InstrumentComponentsPackageName : name, version.ToString(), files.ToArray());
    }

    private static void PublishLayout(string source, string metadata, PackageLayout package, string home, Action<string, string> copy)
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
            copy(filtered, homeLayout ? home : Path.Combine(home, "Packages", package.Name));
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
            if (outgoing.Replace('\\', '/').Equals(metadataTarget, StringComparison.OrdinalIgnoreCase)
                && incoming.Replace('\\', '/') != metadata)
            {
                throw new AuthoringWorkspaceException("Offline package payload cannot replace its validated package metadata.");
            }

            var destination = Path.Combine(filtered, outgoing.Replace('/', Path.DirectorySeparatorChar));
            AuthoringBuildService.EnsureContained(filtered, destination);
            _ = Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
            File.Copy(Path.Combine(source, incoming.Replace('/', Path.DirectorySeparatorChar)), destination, overwrite: true);
        }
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
        if (normalized.StartsWith('/') || normalized.Split('/').Length > maximumDepth || normalized.Split('/').Any(part => part is ".." or "." or ""))
            throw new AuthoringWorkspaceException("Offline package payload escapes its owned layout.");
        return normalized.Replace('/', Path.DirectorySeparatorChar);
    }
}
