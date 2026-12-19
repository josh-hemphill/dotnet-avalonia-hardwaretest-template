using System.IO.Compression;
using System.Security.Cryptography;
using System.Xml.Linq;
using HardwareTest.OpenTap.Host;
using HardwareTest.OpenTap.Plugins.Basic;
using HardwareTest.OpenTap.Plugins.Mixins;
using OpenTap;

namespace HardwareTest.Authoring;

/// Builds an isolated OpenTAP tree with Editor packs and explicitly declared instrument adapters.
public sealed class OpenTapHomeBootstrapper : IOpenTapHomeBootstrapper
{
    internal Func<AuthoringPackageDependency, string, CancellationToken, Stream>? DownloadPackage { get; init; }
    internal Func<AuthoringPackageApproval, bool>? ApproveDownloadedPackage { get; init; }
    internal Action? BeforeArchiveInspection { get; init; }
    internal Action<AuthoringPackageApproval>? BeforeParseDownloadedPackage { get; init; }
    internal Action<string>? BeforeParseImportedPackage { get; init; }
    internal Action<string>? AfterArchiveExtractionWrite { get; init; }
    internal AuthoringArchiveLimits ArchiveLimits { get; init; } = AuthoringArchiveLimits.Default;
    internal TimeSpan DownloadDeadline { get; init; } = TimeSpan.FromMinutes(2);
    internal HardwareTest.MachinePolicy.MachinePolicySnapshot? ApprovalPolicy { get; init; }
    internal Action<string, CancellationToken>? ValidatePreparedHome { get; init; }
    public const string DefaultHomeRelativePath = ".authoring/opentap";
    public const string InstrumentComponentsPackageName = "InstrumentComponents.OpenTap";

    private static readonly XNamespace PackageNs = "http://opentap.io/schemas/package";

    private static readonly string[] OpenTapRuntimeFiles =
    [
        "OpenTap.dll",
        "OpenTap.Package.dll",
        "tap.dll",
        "tap.runtimeconfig.json",
    ];

    public OpenTapHome Bootstrap(AuthoringWorkspace workspace, BootstrapOptions options)
    {
        if (options.AllowUnsignedDevelopmentPackages)
            throw new AuthoringWorkspaceException("Use WithDevelopmentHome for disposable unsigned development.");
        return BootstrapCore(workspace, options, null);
    }

    /// Run a synchronous development operation inside a fresh, disposable copy.
    /// The copy is never published, even when the operation fails or is cancelled.
    public void WithDevelopmentHome(AuthoringWorkspace workspace, BootstrapOptions options, Action<OpenTapHome> use)
    {
        ArgumentNullException.ThrowIfNull(use);
        if (!options.AllowUnsignedDevelopmentPackages || !options.Offline || options.RequireFreshHome)
            throw new AuthoringWorkspaceException("Disposable development requires explicit offline opt-in.");
        _ = BootstrapCore(workspace, options, use);
    }

    private OpenTapHome BootstrapCore(AuthoringWorkspace workspace, BootstrapOptions options, Action<OpenTapHome>? use)
    {
        ArgumentNullException.ThrowIfNull(workspace);
        ArgumentNullException.ThrowIfNull(options);

        var homeRoot = Path.GetFullPath(
            string.IsNullOrWhiteSpace(options.HomeDirectory)
                ? Path.Combine(workspace.Root, DefaultHomeRelativePath)
                : options.HomeDirectory);
        if (use is not null)
            RequirePackageTrust(() => _ = (ApprovalPolicy ?? HardwareTest.MachinePolicy.MachinePolicyStore.LoadRequired())
                .RequireUnsignedDevelopmentHome(homeRoot, options.AllowUnsignedDevelopmentPackages));
        RequirePackageTrust(() => ExecutablePackageTrust.RequireHomeMode(homeRoot,
            options.AllowUnsignedDevelopmentPackages, ApprovalPolicy));
        if (options.RequireFreshHome)
        {
            homeRoot = Path.TrimEndingDirectorySeparator(homeRoot);
            if (Path.Exists(homeRoot) || new FileInfo(homeRoot).LinkTarget is not null)
                throw new AuthoringWorkspaceException($"A package lock requires a new OpenTAP home. Choose an unused --opentap-home path. Existing home preserved: {homeRoot}");
        }
        var ownedParent = options.RequireFreshHome || options.AllowUnsignedDevelopmentPackages
            ? Path.GetDirectoryName(homeRoot)! : Path.GetTempPath();
        var owned = Path.Combine(ownedParent, ".ht-bootstrap-" + Guid.NewGuid().ToString("N"));
        try
        {
            var selected = CaptureSelectedHome(homeRoot);
            if (options.RequireFreshHome && (selected.Files.Count != 0 || selected.Links.Count != 0))
                throw new AuthoringWorkspaceException($"An OpenTAP home appeared during package preparation. Retry with an unused path: {homeRoot}");
            var identity = new AuthoringBuildRequest(workspace.Root, new PackOptions(), [selected], AuthoringBuildService.CaptureEnvironment());
            _ = Directory.CreateDirectory(owned);
            foreach (var file in selected.Files)
            {
                var destination = Path.Combine(owned, file.RelativePath);
                _ = Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
                AuthoringBuildService.Materialize(file, destination);
            }
            _ = BootstrapOwned(workspace, new BootstrapOptions
            {
                HomeDirectory = owned,
                Offline = options.Offline,
                PackageRepositoryUrl = options.PackageRepositoryUrl,
                Progress = options.Progress,
                OfflinePackagePath = options.OfflinePackagePath,
                LocalPackages = options.LocalPackages,
                InstrumentComponentsPackagePath = options.InstrumentComponentsPackagePath,
                TuiPackagePath = options.TuiPackagePath,
                AllowUnsignedDevelopmentPackages = options.AllowUnsignedDevelopmentPackages,
                CancellationToken = options.CancellationToken
            }, identity.EnvironmentValues);
            AuthoringBuildService.Recheck(identity);
            ValidatePreparedHome?.Invoke(owned, options.CancellationToken);
            if (use is not null)
            {
                options.CancellationToken.ThrowIfCancellationRequested();
                use(new OpenTapHome(owned));
                return new OpenTapHome(homeRoot);
            }
            if (options.RequireFreshHome) Directory.Move(owned, homeRoot);
            else AuthoringBuildService.Publish(owned, homeRoot, options.CancellationToken);
            return new OpenTapHome(homeRoot);
        }
        finally { if (Directory.Exists(owned)) Directory.Delete(owned, recursive: true); }
    }

    private static BuildInputTree CaptureSelectedHome(string root)
    {
        try { return AuthoringBuildService.CaptureTree(root, "operation-home", true); }
        catch (IOException error)
        {
            throw new AuthoringWorkspaceException($"Cannot capture the selected OpenTAP home: {error.Message}", error);
        }
    }

    // The operation child already owns a cloned home and publishes through its coordinator.
    internal OpenTapHome BootstrapOwned(AuthoringWorkspace workspace, BootstrapOptions options,
        IReadOnlyDictionary<string, string?>? capturedEnvironment = null)
    {
        capturedEnvironment ??= AuthoringBuildService.CaptureEnvironment();
        var homeRoot = Path.GetFullPath(options.HomeDirectory!);
        if (StandaloneVisaReadiness.InstalledClaimIssue(new(homeRoot)) is { } claimIssue)
            throw new AuthoringWorkspaceException(claimIssue);
        try { AuthoringAdapterPayloadInspection.RejectAlternateLibraryPayloads(homeRoot); }
        catch (IOException error) { throw new AuthoringWorkspaceException(error.Message, error); }
        _ = Directory.CreateDirectory(homeRoot);
        _ = Directory.CreateDirectory(Path.Combine(homeRoot, "Packages"));

        var packageBudget = new ExecutablePackageReadBudget();
        if (options.OfflinePackageSnapshot is { } staged)
        {
            var ownedBytes = ExecutablePackageTrust.Capture(staged.Path, options.CancellationToken, packageBudget);
            if (ownedBytes.Bytes.LongLength != staged.CompressedBytes ||
                !HardwareTest.MachinePolicy.MachinePolicySnapshot.SameHash(ownedBytes.Sha256, staged.Sha256))
                throw new AuthoringWorkspaceException("Offline import identity differs from captured request.");
            var pin = ExecutablePackageTrust.RequirePackageArchive(ownedBytes, null, homeRoot,
                options.AllowUnsignedDevelopmentPackages, ApprovalPolicy);
            AuthoringPackageImport.InstallAuthenticated(ownedBytes, pin, homeRoot, workspace.Manifest,
                CopyDirectory, options.CancellationToken, packageBudget, AfterArchiveExtractionWrite, BeforeParseImportedPackage, BeforeArchiveInspection);
        }
        else InstallOptionalFilePackage(options.OfflinePackagePath, homeRoot, workspace.Manifest,
            options.AllowUnsignedDevelopmentPackages, options.CancellationToken, packageBudget, ApprovalPolicy);
        CopyOpenTapRuntime(homeRoot);
        InstallInTreePack(homeRoot, "HardwareTest Basic", typeof(MockDmmInstrument));
        InstallInTreePack(homeRoot, "HardwareTest Mixins", typeof(AnnotationMixinBuilder));
        if (string.IsNullOrWhiteSpace(options.OfflinePackagePath)) InstallInstrumentComponentsIfRequired(workspace, options, homeRoot, capturedEnvironment, packageBudget);
        InstallStandaloneCounterpartForLibrary(workspace.Manifest, homeRoot,
            !string.IsNullOrWhiteSpace(options.OfflinePackagePath), options.CancellationToken, packageBudget);
        InstallOptionalFilePackage(options.TuiPackagePath, homeRoot, workspace.Manifest,
            options.AllowUnsignedDevelopmentPackages, options.CancellationToken, packageBudget, ApprovalPolicy);
        if (options.LocalPackages.Count > 0) AuthoringLocalPackages.Install(options.LocalPackages, new OpenTapHome(homeRoot),
            options.AllowUnsignedDevelopmentPackages, options.CancellationToken, packageBudget, ApprovalPolicy,
            ArchiveLimits, BeforeParseImportedPackage);

        if (string.IsNullOrWhiteSpace(options.OfflinePackagePath) && !options.Offline)
            AuthoringPackageDownloads.Prepare(workspace.Manifest, homeRoot, options.PackageRepositoryUrl ?? AuthoringPackageDownloads.DefaultRepository,
                options.Progress, DownloadPackage, ApproveDownloadedPackage, BeforeParseDownloadedPackage,
                ArchiveLimits, DownloadDeadline, options.CancellationToken, ApprovalPolicy, BeforeArchiveInspection);

        var home = new OpenTapHome(homeRoot);
        if (StandaloneVisaReadiness.ExecutionPrerequisite(home, requiresInstrumentLibrary: false) is { } unavailable)
            throw new AuthoringWorkspaceException(unavailable);
        var unsafePaths = AuthoringEnvironmentAssessment.UnsafeInstalledPaths(home);
        if (unsafePaths.Count != 0) throw new AuthoringWorkspaceException(string.Join("; ", unsafePaths));
        if (string.IsNullOrWhiteSpace(options.OfflinePackagePath))
        {
            var missing = AuthoringEnvironmentAssessment.Packages(workspace.Manifest, home).Where(p => !p.Optional && !p.Satisfied).ToArray();
            if (missing.Length != 0) throw new AuthoringWorkspaceException(string.Join("; ", missing.Select(p => p.DisplayText)));
        }
        return home;
    }

    public static IReadOnlyList<AuthoringInstalledPackage> ListInstalledPackages(OpenTapHome home)
    {
        ArgumentNullException.ThrowIfNull(home);
        var packagesDir = Path.Combine(home.Root, "Packages");
        if (!Directory.Exists(packagesDir))
        {
            return [];
        }

        var found = new List<AuthoringInstalledPackage>();
        foreach (var child in Directory.EnumerateDirectories(packagesDir))
        {
            var xmlPath = Path.Combine(child, "package.xml");
            if (!File.Exists(xmlPath))
            {
                continue;
            }

            if (!TryReadPackageIdentity(xmlPath, out var name, out var version))
            {
                continue;
            }

            found.Add(new AuthoringInstalledPackage(name, version, Path.GetFullPath(child)));
        }

        return found
            .OrderBy(p => p.Name, StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    internal static string ResolveOpenTapRuntimeDirectory()
    {
        string[] candidates =
        [
            Path.GetDirectoryName(typeof(TestPlan).Assembly.Location) ?? string.Empty,
            Path.GetDirectoryName(typeof(OpenTapHomeBootstrapper).Assembly.Location) ?? string.Empty,
            AppContext.BaseDirectory,
        ];
        foreach (var candidate in candidates.Where(c => c.Length > 0).Select(Path.GetFullPath).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (Directory.Exists(Path.Combine(candidate, "Packages", "OpenTAP")))
            {
                return candidate;
            }
        }

        return Path.GetDirectoryName(typeof(TestPlan).Assembly.Location)
               ?? throw new AuthoringWorkspaceException("OpenTAP runtime directory was not found beside OpenTap.dll.");
    }

    private static void CopyOpenTapRuntime(string homeRoot)
    {
        if (StandaloneVisaReadiness.OpenTapRuntimeIssue(new(homeRoot), allowMissing: true) is { } issue)
            throw new AuthoringWorkspaceException("The selected OpenTAP runtime is unsupported or invalid; preparation preserved the selected home. " + issue);
        if (StandaloneVisaReadiness.OpenTapRuntimeIssue(new(homeRoot)) is null) return;
        var sourceDir = ResolveOpenTapRuntimeDirectory();
        if (string.IsNullOrWhiteSpace(sourceDir) || !Directory.Exists(sourceDir))
        {
            throw new AuthoringWorkspaceException("OpenTAP runtime directory was not found beside OpenTap.dll.");
        }

        if (StandaloneVisaReadiness.OpenTapRuntimeIssue(new(sourceDir)) is { } bundledIssue)
            throw new AuthoringWorkspaceException("The bundled OpenTAP runtime cannot repair the selected home. " + bundledIssue);
        var bundledMetadata = Path.Combine(sourceDir, "Packages", "OpenTAP", "package.xml");
        var bundledDeclarations = XDocument.Load(bundledMetadata).Descendants()
            .Where(element => element.Name.LocalName == "File")
            .ToDictionary(element => ((string)element.Attribute("Path")!).Replace('\\', '/'), StringComparer.OrdinalIgnoreCase);
        var installedMetadata = Path.Combine(homeRoot, "Packages", "OpenTAP", "package.xml");
        if (File.Exists(installedMetadata))
        {
            if (!TryReadPackageIdentity(installedMetadata, out var installedName, out var installedVersion)
                || !TryReadPackageIdentity(bundledMetadata, out var bundledName, out var bundledVersion)
                || installedName != bundledName || installedVersion != bundledVersion)
            {
                throw new AuthoringWorkspaceException("The selected incomplete OpenTAP runtime differs from the bundled version. Restore its matching runtime payload or import a complete matching package; preparation preserved the selected home.");
            }

            foreach (var declaration in XDocument.Load(installedMetadata).Descendants().Where(element => element.Name.LocalName == "File"))
            {
                var relative = ((string)declaration.Attribute("Path")!).Replace('\\', '/');
                var destination = Path.Combine(homeRoot, relative.Replace('/', Path.DirectorySeparatorChar));
                if (File.Exists(destination)) continue;
                var source = Path.Combine(sourceDir, relative.Replace('/', Path.DirectorySeparatorChar));
                var hash = declaration.Elements().SingleOrDefault(element => element.Name.LocalName == "Hash")?.Value.Trim();
                if (Directory.Exists(destination) || !bundledDeclarations.ContainsKey(relative)
                    || !AuthoringEnvironmentAssessment.RuntimeFileAvailable(new(sourceDir), relative)
                    || (hash is not null && !Convert.ToHexString(SHA1.HashData(File.ReadAllBytes(source))).Equals(hash, StringComparison.OrdinalIgnoreCase)))
                {
                    throw new AuthoringWorkspaceException($"OpenTAP declared runtime payload '{relative}' cannot be repaired from the genuine bundled runtime; preparation preserved the selected home.");
                }
            }
        }

        var runtimeFiles = new HashSet<string>(OpenTapRuntimeFiles, StringComparer.OrdinalIgnoreCase);
        runtimeFiles.UnionWith(bundledDeclarations.Keys);
        _ = runtimeFiles.Add(OperatingSystem.IsWindows() ? "tap.exe" : "tap");
        AddDirectory("Dependencies");
        AddDirectory("Packages/OpenTAP");
        var missingFiles = runtimeFiles.Where(relative => !File.Exists(Destination(relative))).ToArray();
        foreach (var relative in missingFiles)
        {
            var destination = Destination(relative);
            AuthoringBuildService.EnsureContained(homeRoot, AuthoringBuildService.ResolvedPath(destination));
            for (var parent = Path.GetDirectoryName(destination); parent is not null; parent = Path.GetDirectoryName(parent))
            {
                if (File.Exists(parent)) throw new AuthoringWorkspaceException($"OpenTAP runtime destination '{relative}' has a file in its directory path; preparation preserved the selected home.");
                if (Path.GetRelativePath(homeRoot, parent) == ".") break;
            }
            if (Directory.Exists(destination) || !AuthoringEnvironmentAssessment.RuntimeFileAvailable(new(sourceDir), relative))
                throw new AuthoringWorkspaceException($"OpenTAP runtime payload '{relative}' cannot be safely repaired; preparation preserved the selected home.");
        }
        foreach (var relative in missingFiles)
        {
            var destination = Destination(relative);
            _ = Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
            File.Copy(Path.Combine(sourceDir, relative.Replace('/', Path.DirectorySeparatorChar)), destination, overwrite: false);
        }
        if (StandaloneVisaReadiness.OpenTapRuntimeIssue(new(homeRoot)) is { } repairedIssue)
            throw new AuthoringWorkspaceException("The bundled OpenTAP runtime could not completely repair the selected home; preparation preserved the selected home. " + repairedIssue);

        string Destination(string relative)
        {
            return Path.Combine(homeRoot, relative.Replace('/', Path.DirectorySeparatorChar));
        }

        void AddDirectory(string relative)
        {
            var source = Path.Combine(sourceDir, relative.Replace('/', Path.DirectorySeparatorChar));
            if (!Directory.Exists(source)) return;
            foreach (var file in Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories))
                _ = runtimeFiles.Add(Path.GetRelativePath(sourceDir, file).Replace('\\', '/'));
        }
    }

    private static void InstallInTreePack(string homeRoot, string packageName, Type marker)
    {
        var assemblyPath = marker.Assembly.Location;
        if (string.IsNullOrWhiteSpace(assemblyPath) || !File.Exists(assemblyPath))
        {
            throw new AuthoringWorkspaceException($"Authoring pack assembly not found for '{packageName}'.");
        }

        var packageXml = FindPackageXml(packageName);
        var dest = Path.Combine(homeRoot, "Packages", packageName);
        if (File.Exists(Path.Combine(dest, "package.xml"))) return;
        _ = Directory.CreateDirectory(dest);
        File.Copy(packageXml, Path.Combine(dest, "package.xml"), overwrite: true);
        foreach (var fileName in ReadPackageFileNames(packageXml))
        {
            var source = Path.Combine(Path.GetDirectoryName(assemblyPath)!, fileName);
            if (!File.Exists(source))
            {
                source = Path.Combine(Path.GetDirectoryName(packageXml)!, fileName);
            }

            if (!File.Exists(source))
            {
                throw new AuthoringWorkspaceException($"Pack file '{fileName}' for '{packageName}' was not found.");
            }

            File.Copy(source, Path.Combine(dest, fileName), overwrite: true);
        }
    }

    private void InstallInstrumentComponentsIfRequired(
        AuthoringWorkspace workspace,
        BootstrapOptions options,
        string homeRoot,
        IReadOnlyDictionary<string, string?> capturedEnvironment,
        ExecutablePackageReadBudget packageBudget)
    {
        var required = workspace.Manifest.Dependencies.Any(d =>
            string.Equals(d.Package, InstrumentComponentsPackageName, StringComparison.OrdinalIgnoreCase));
        if (!required)
        {
            return;
        }

        var selectedLibrary = ListInstalledPackages(new(homeRoot)).FirstOrDefault(package =>
            package.Name.Equals(InstrumentComponentsPackageName, StringComparison.OrdinalIgnoreCase));
        if (selectedLibrary is not null && selectedLibrary.Version.Split('+')[0] != PublishedInstrumentComponents.BundledVersion)
            throw new AuthoringWorkspaceException($"The selected Instrument Components dependency version is unsupported. Preparation requires InstrumentComponents.OpenTap {PublishedInstrumentComponents.BundledVersion}.");

        var requirement = AuthoringEnvironmentAssessment.Packages(workspace.Manifest, new(homeRoot))
            .First(package => package.Package.Equals(InstrumentComponentsPackageName, StringComparison.OrdinalIgnoreCase));
        if (requirement.Satisfied && AuthoringInstrumentCatalog.LibraryPayloadAvailability(new(homeRoot)).Available) return;

        var path = FirstNonEmpty(
            options.InstrumentComponentsPackagePath,
            workspace.Manifest.InstrumentComponentsPackage,
            capturedEnvironment.GetValueOrDefault("HARDWARETEST_INSTRUMENT_COMPONENTS_PACKAGE"));
        if (string.IsNullOrWhiteSpace(path))
        {
            var archive = Path.Combine(Path.GetTempPath(), "ht-bundled-" + Guid.NewGuid().ToString("N") + ".TapPackage");
            try
            {
                PublishedInstrumentComponents.MaterializeArchive(archive);
                InstallFileOrDirectoryPackage(archive, homeRoot, workspace.Manifest, PublishedInstrumentComponents.BundledSha256,
                    options.AllowUnsignedDevelopmentPackages, options.CancellationToken, packageBudget, ApprovalPolicy);
                var provenance = Path.Combine(homeRoot, "Packages", InstrumentComponentsPackageName, "hardwaretest-provenance.json");
                using var output = File.Create(provenance);
                using var writer = new System.Text.Json.Utf8JsonWriter(output);
                writer.WriteStartObject();
                writer.WriteString("package", PublishedInstrumentComponents.PackageName);
                writer.WriteString("version", PublishedInstrumentComponents.BundledVersion);
                writer.WriteString("origin", PublishedInstrumentComponents.BundledOrigin);
                writer.WriteString("archiveSha256", PublishedInstrumentComponents.BundledSha256);
                writer.WriteEndObject();
            }
            finally { if (File.Exists(archive)) File.Delete(archive); }
            return;
        }

        path = ResolveAgainstWorkspace(workspace.Root, path);
        if (!File.Exists(path) && !Directory.Exists(path))
        {
            throw new AuthoringWorkspaceException(
                $"{AuthoringBootstrapCodes.InstrumentComponentsPackageMissing}: InstrumentComponents package not found at '{path}'.");
        }

        InstallFileOrDirectoryPackage(path, homeRoot, workspace.Manifest, allowUnsignedDevelopment: options.AllowUnsignedDevelopmentPackages,
            cancellationToken: options.CancellationToken, budget: packageBudget, approvalPolicy: ApprovalPolicy);
    }

    private void InstallStandaloneCounterpartForLibrary(AuthoringManifest manifest, string homeRoot,
        bool explicitPartialImport, CancellationToken cancellationToken, ExecutablePackageReadBudget packageBudget)
    {
        var home = new OpenTapHome(homeRoot);
        if (!StandaloneVisaReadiness.RequiresStandaloneReadiness(home)
            && !manifest.Dependencies.Any(dependency => dependency.Package.Equals(InstrumentComponentsPackageName, StringComparison.OrdinalIgnoreCase)))
        {
            return;
        }

        if (explicitPartialImport && !StandaloneVisaReadiness.RequiresStandaloneReadiness(home)) return;
        if (StandaloneVisaReadiness.SupportedDependencies(home) is { } reason) throw new AuthoringWorkspaceException(reason);
        var declaredDependencies = new AuthoringManifest
        {
            Dependencies = [.. manifest.Dependencies.Where(dependency => dependency.Package.Equals(InstrumentComponentsPackageName, StringComparison.OrdinalIgnoreCase)
                || dependency.Package.Equals("OpenTAP", StringComparison.OrdinalIgnoreCase))]
        };
        var unmet = AuthoringEnvironmentAssessment.Packages(declaredDependencies, home).Where(package => !package.Satisfied).ToArray();
        if (unmet.Length != 0) throw new AuthoringWorkspaceException(string.Join("; ", unmet.Select(package => package.DisplayText)));
        if (StandaloneVisaReadiness.Assess(home).Available) return;
        var archive = Path.Combine(Path.GetTempPath(), "ht-standalone-visa-" + Guid.NewGuid().ToString("N") + ".TapPackage");
        try
        {
            using (var source = StandaloneVisaPackage.OpenArchive())
            using (var destination = new FileStream(archive, FileMode.CreateNew, FileAccess.Write)) source.CopyTo(destination);
            InstallFileOrDirectoryPackage(archive, homeRoot, manifest, StandaloneVisaPackage.BundledSha256,
                cancellationToken: cancellationToken, budget: packageBudget, approvalPolicy: ApprovalPolicy);
        }
        finally { if (File.Exists(archive)) File.Delete(archive); }
    }

    private static void InstallOptionalFilePackage(string? path, string homeRoot, AuthoringManifest manifest,
        bool allowUnsignedDevelopment, CancellationToken cancellationToken, ExecutablePackageReadBudget packageBudget,
        HardwareTest.MachinePolicy.MachinePolicySnapshot? approvalPolicy)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return;
        }

        if (!File.Exists(path) && !Directory.Exists(path))
        {
            throw new AuthoringWorkspaceException($"Optional OpenTAP package not found at '{path}'.");
        }

        InstallFileOrDirectoryPackage(path, homeRoot, manifest, allowUnsignedDevelopment: allowUnsignedDevelopment,
            cancellationToken: cancellationToken, budget: packageBudget, approvalPolicy: approvalPolicy);
    }

    internal static void InstallFileOrDirectoryPackage(string path, string homeRoot, AuthoringManifest manifest,
        string? embeddedReleaseSha256 = null, bool allowUnsignedDevelopment = false,
        CancellationToken cancellationToken = default, ExecutablePackageReadBudget? budget = null,
        HardwareTest.MachinePolicy.MachinePolicySnapshot? approvalPolicy = null)
        => AuthoringPackageImport.Install(path, homeRoot, manifest, CopyDirectory, embeddedReleaseSha256,
            allowUnsignedDevelopment, cancellationToken, budget, approvalPolicy);

    internal static void InstallFileOrDirectoryPackage(AuthoringArchiveSnapshot snapshot, string homeRoot,
        AuthoringManifest manifest, CancellationToken cancellationToken = default)
        => AuthoringPackageImport.Install(snapshot, homeRoot, manifest,
            (src, dest, token) => CopyDirectory(src, dest), cancellationToken);

    private static void RequirePackageTrust(Action check)
    {
        try { check(); }
        catch (InvalidDataException error) { throw new AuthoringWorkspaceException(error.Message, error); }
    }

    private static string FindPackageXml(string packageName)
    {
        var bundled = Path.Combine(AppContext.BaseDirectory, "AuthoringPackages", packageName, "package.xml");
        return File.Exists(bundled) ? bundled : FindRepoPackageXml(packageName);
    }

    private static string FindRepoPackageXml(string packageName)
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            if (dir.EnumerateFiles("dirs.proj").Any())
            {
                string[] candidates =
                [
                    Path.Combine(dir.FullName, "src", "HardwareTest.OpenTap.Plugins.Basic", "package.xml"),
                    Path.Combine(dir.FullName, "src", "HardwareTest.OpenTap.Plugins.Mixins", "package.xml"),
                ];
                foreach (var candidate in candidates)
                {
                    if (File.Exists(candidate)
                        && TryReadPackageIdentity(candidate, out var name, out _)
                        && string.Equals(name, packageName, StringComparison.OrdinalIgnoreCase))
                    {
                        return candidate;
                    }
                }

                break;
            }

            dir = dir.Parent;
        }

        throw new AuthoringWorkspaceException($"Could not locate package.xml for '{packageName}'.");
    }

    private static IReadOnlyList<string> ReadPackageFileNames(string packageXml)
    {
        var doc = XDocument.Load(packageXml);
        return doc.Descendants(PackageNs + "File")
            .Concat(doc.Descendants("File"))
            .Select(e => (string?)e.Attribute("Path"))
            .Where(p => !string.IsNullOrWhiteSpace(p))
            .Select(p => Path.GetFileName(p)!)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    private static bool TryReadPackageIdentity(string packageXml, out string name, out string version)
    {
        name = string.Empty;
        version = string.Empty;
        try
        {
            var root = XDocument.Load(packageXml).Root;
            if (root is null || !string.Equals(root.Name.LocalName, "Package", StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            name = ((string?)root.Attribute("Name"))?.Trim() ?? string.Empty;
            version = ((string?)root.Attribute("Version"))?.Trim() ?? string.Empty;
            return name.Length > 0;
        }
        catch
        {
            return false;
        }
    }

    private static void CopyDirectory(string source, string dest)
    {
        _ = Directory.CreateDirectory(dest);
        foreach (var file in Directory.EnumerateFiles(source))
        {
            File.Copy(file, Path.Combine(dest, Path.GetFileName(file)), overwrite: true);
        }

        foreach (var child in Directory.EnumerateDirectories(source))
        {
            CopyDirectory(child, Path.Combine(dest, Path.GetFileName(child)));
        }
    }

    private static string ResolveAgainstWorkspace(string workspaceRoot, string path)
    {
        if (Path.IsPathRooted(path))
        {
            return Path.GetFullPath(path);
        }

        return Path.GetFullPath(Path.Combine(workspaceRoot, path));
    }

    private static string? FirstNonEmpty(params string?[] values)
        => values.FirstOrDefault(v => !string.IsNullOrWhiteSpace(v));
}
