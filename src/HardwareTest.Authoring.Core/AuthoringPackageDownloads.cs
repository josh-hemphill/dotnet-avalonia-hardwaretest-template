using OpenTap.Package;

namespace HardwareTest.Authoring;

internal sealed record AuthoringPackageApproval(
    string Package,
    string Version,
    string Repository,
    string Sha256,
    long CompressedBytes,
    long ExpandedBytes,
    int Entries);

/// Downloads into operation-owned staging; publication still uses the checked bootstrap transaction.
internal static class AuthoringPackageDownloads
{
    public const string DefaultRepository = "https://packages.opentap.io";

    public static Uri RepositoryUri(string? value)
    {
        if (!Uri.TryCreate(value?.Trim(), UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps
            || !string.IsNullOrEmpty(uri.UserInfo) || !string.IsNullOrEmpty(uri.Query) || !string.IsNullOrEmpty(uri.Fragment))
        {
            throw new AuthoringWorkspaceException("Use an HTTPS package repository URL without credentials, a query or a fragment. Manual download and offline import remain available.");
        }

        return uri;
    }

    internal static void Prepare(AuthoringManifest manifest, string home, string repositoryUrl,
        Action<string>? progress = null,
        Func<AuthoringPackageDependency, string, CancellationToken, Stream>? download = null,
        Func<AuthoringPackageApproval, bool>? approve = null,
        Action<AuthoringPackageApproval>? beforeParse = null,
        AuthoringArchiveLimits? limits = null,
        TimeSpan? downloadDeadline = null,
        CancellationToken cancellationToken = default, HardwareTest.MachinePolicy.MachinePolicySnapshot? approvalPolicy = null)
    {
        var missing = AuthoringEnvironmentAssessment.Packages(manifest, new(home)).Where(p => !p.Optional && !p.Satisfied).ToArray();
        if (missing.Length == 0) return;
        var repository = RepositoryUri(repositoryUrl).AbsoluteUri;
        var selectedLimits = limits ?? AuthoringArchiveLimits.Default;
        selectedLimits.Validate();
        var operationBudget = new AuthoringArchiveOperationBudget(selectedLimits);
        var callerToken = cancellationToken;
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(callerToken);
        deadline.CancelAfter(downloadDeadline ?? TimeSpan.FromMinutes(2));
        cancellationToken = deadline.Token;
        var owned = Path.Combine(home, ".package-download-" + Guid.NewGuid().ToString("N"));
        _ = Directory.CreateDirectory(owned);
        var visiting = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var requirements = manifest.Dependencies.Concat(manifest.OptionalDependencies).ToList();
        try
        {
            foreach (var requirement in missing) Install(new() { Package = requirement.Package, Version = requirement.RequiredVersion });
        }
        catch (OperationCanceledException error) when (deadline.IsCancellationRequested && !callerToken.IsCancellationRequested)
        {
            throw new AuthoringWorkspaceException(
                "Package preparation did not complete within two minutes or the configured deadline. Try again or use manual download.",
                new TimeoutException("The package operation deadline expired.", error));
        }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            throw new AuthoringWorkspaceException("Package download/preparation failed. The selected home was preserved. "
                + "Open the package source, copy requirements, then use Import offline package to continue. " + error.Message, error);
        }
        finally { Directory.Delete(owned, recursive: true); }

        void Install(AuthoringPackageDependency requirement)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var check = new AuthoringManifest { Dependencies = [requirement] };
            if (AuthoringEnvironmentAssessment.Packages(check, new(home)).All(p => p.Satisfied)) return;
            if (IsBundled(requirement.Package))
                throw new AuthoringWorkspaceException($"'{requirement.Package}' requires a compatible bundled release or a matching manual import; automatic downloads do not replace the authoring runtime or its bundled adapters.");
            if (visiting.Count >= 64 || !visiting.Add(requirement.Package))
                throw new AuthoringWorkspaceException("Package dependencies contain a cycle or exceed the preparation limit.");
            var archive = Path.Combine(owned, Guid.NewGuid().ToString("N") + ".TapPackage");
            progress?.Invoke($"Downloading {requirement.Package} ({requirement.Version})");
            AuthoringArchiveSnapshot snapshot;
            using (var source = (download ?? Download)(requirement, repository, cancellationToken))
                snapshot = AuthoringPackageImport.CaptureArchive(source, archive, cancellationToken,
                    selectedLimits, operationBudget);
            cancellationToken.ThrowIfCancellationRequested();
            var approval = new AuthoringPackageApproval(requirement.Package, requirement.Version, repository,
                snapshot.Sha256, snapshot.CompressedBytes, snapshot.ExpandedBytes, snapshot.Entries);
            var pin = approve is null
                ? (approvalPolicy ?? HardwareTest.MachinePolicy.MachinePolicyStore.LoadRequired(cancellationToken)).RequirePackage(snapshot.Sha256)
                : null;
            if (approve is not null && !approve(approval))
                throw new AuthoringWorkspaceException($"Downloaded archive for '{requirement.Package}' was not approved for this exact digest.");
            cancellationToken.ThrowIfCancellationRequested();
            // Approval is bound to all captured resource pins. Reopen immediately before parsing so
            // the parser and importer consume the exact private snapshot that was approved.
            snapshot = AuthoringPackageImport.ReopenArchiveSnapshot(snapshot, cancellationToken);
            beforeParse?.Invoke(approval);
            cancellationToken.ThrowIfCancellationRequested();
            var package = PackageDef.FromPackage(snapshot.Path);
            cancellationToken.ThrowIfCancellationRequested();
            if (!package.Name.Equals(requirement.Package, StringComparison.OrdinalIgnoreCase)
                || !VersionSpecifier.Parse(requirement.Version).IsCompatible(package.Version)
                || !package.IsPlatformCompatible(ArchitectureHelper.HostArchitecture, HostOS))
            {
                throw new AuthoringWorkspaceException($"Downloaded archive does not match '{requirement.Package}' {requirement.Version} for this platform.");
            }

            HardwareTest.OpenTap.Host.ExecutablePackageTrust.RequirePackageIdentity(pin, package.Name, package.Version.ToString());
            var dependencies = package.Dependencies.Select(d => new AuthoringPackageDependency { Package = d.Name, Version = d.Version.ToString() }).ToArray();
            requirements.AddRange(dependencies);
            // The importer validates every known constraint against the actual archive bytes.
            var constraints = new AuthoringManifest { Dependencies = requirements };
            progress?.Invoke($"Checking {requirement.Package}");
            OpenTapHomeBootstrapper.InstallFileOrDirectoryPackage(snapshot, home, constraints, cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            foreach (var dependency in dependencies) Install(dependency);
            cancellationToken.ThrowIfCancellationRequested();
            _ = visiting.Remove(requirement.Package);
        }
    }

    private static string HostOS => System.OperatingSystem.IsWindows() ? "Windows" : System.OperatingSystem.IsMacOS() ? "MacOS" : "Linux";

    private static bool IsBundled(string name) => new[] { "OpenTAP", "HardwareTest Basic", "HardwareTest Mixins",
        "HardwareTest Standalone VISA", OpenTapHomeBootstrapper.InstrumentComponentsPackageName }.Contains(name, StringComparer.OrdinalIgnoreCase);

    private static IPackageRepository CreateRepository(string repositoryUrl)
    {
        // A bootstrap child can reach downloads before any plan import initializes
        // OpenTAP's resolver for SDK assemblies shipped under Dependencies/.
        AuthoringPluginSearch.Search();
        return new HttpPackageRepository(repositoryUrl);
    }

    private static Stream Download(AuthoringPackageDependency requirement, string repositoryUrl,
        CancellationToken cancellationToken)
    {
        var repository = CreateRepository(repositoryUrl);
        var specifier = new PackageSpecifier(requirement.Package, VersionSpecifier.Parse(requirement.Version), ArchitectureHelper.HostArchitecture, HostOS);
        _ = repository.GetPackages(specifier, cancellationToken, [])
            .Where(p => p.Name.Equals(requirement.Package, StringComparison.OrdinalIgnoreCase)
                && specifier.Version.IsCompatible(p.Version) && p.IsPlatformCompatible(ArchitectureHelper.HostArchitecture, HostOS))
            .OrderByDescending(p => p.Version).FirstOrDefault()
            ?? throw new AuthoringWorkspaceException($"No compatible '{requirement.Package}' {requirement.Version} was found in the configured repository.");
        throw new AuthoringWorkspaceException("The configured repository exposes only an unbounded filename download API. Use the bounded manual offline import for the selected package.");
    }
}
