using HardwareTest.OpenTap.Host;
using OpenTap;
using OpenTap.Package;

namespace HardwareTest.Authoring;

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
        Action<AuthoringPackageDependency, string, Stream, CancellationToken>? download = null,
        bool allowUnsignedDevelopment = false, CancellationToken cancellationToken = default,
        ExecutablePackageReadBudget? budget = null,
        HardwareTest.MachinePolicy.MachinePolicySnapshot? approvalPolicy = null)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(TimeSpan.FromMinutes(2));
        var token = deadline.Token;
        var missing = AuthoringEnvironmentAssessment.Packages(manifest, new(home)).Where(p => !p.Optional && !p.Satisfied).ToArray();
        if (missing.Length == 0) return;
        var repository = RepositoryUri(repositoryUrl).AbsoluteUri;
        var visiting = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var requirements = manifest.Dependencies.Concat(manifest.OptionalDependencies).ToList();
        try
        {
            foreach (var requirement in missing) Install(new() { Package = requirement.Package, Version = requirement.RequiredVersion });
        }
        catch (OperationCanceledException error) when (!cancellationToken.IsCancellationRequested && deadline.IsCancellationRequested)
        {
            throw new TimeoutException("Package preparation did not complete within two minutes. The selected home was preserved.", error);
        }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            throw new AuthoringWorkspaceException("Package download/preparation failed. The selected home was preserved. "
                + "Open the package source, copy requirements, then use Import offline package to continue. " + error.Message, error);
        }

        void Install(AuthoringPackageDependency requirement)
        {
            token.ThrowIfCancellationRequested();
            var check = new AuthoringManifest { Dependencies = [requirement] };
            if (AuthoringEnvironmentAssessment.Packages(check, new(home)).All(p => p.Satisfied)) return;
            if (IsBundled(requirement.Package))
                throw new AuthoringWorkspaceException($"'{requirement.Package}' requires a compatible bundled release or a matching manual import; automatic downloads do not replace the authoring runtime or its bundled adapters.");
            if (visiting.Count >= 64 || !visiting.Add(requirement.Package))
                throw new AuthoringWorkspaceException("Package dependencies contain a cycle or exceed the preparation limit.");
            progress?.Invoke($"Downloading {requirement.Package} ({requirement.Version})");
            using var incoming = new BoundedPackageStream(ExecutablePackageTrust.MaximumPackageBytes, token);
            (download ?? Download)(requirement, repository, incoming, token);
            incoming.Position = 0;
            var snapshot = ExecutablePackageTrust.Capture(incoming, token, budget);
            HardwareTest.MachinePolicy.MachinePackagePin? approval;
            try
            {
                approval = approvalPolicy is null
                    ? ExecutablePackageTrust.RequirePackageArchive(snapshot, home: home, allowUnsignedDevelopment: allowUnsignedDevelopment)
                    : ExecutablePackageTrust.RequirePackageArchive(snapshot, approvalPolicy);
            }
            catch (InvalidDataException error) { throw new AuthoringWorkspaceException(error.Message, error); }
            var package = OfflineBenchArchive.Read(snapshot.Bytes, OfflineBenchBundle.CurrentOS,
                OfflineBenchBundle.CurrentArchitecture, token, packageBudget: budget,
                packageSha256: snapshot.Sha256);
            try { ExecutablePackageTrust.RequirePackageIdentity(approval, package.Name, package.Version); }
            catch (InvalidDataException error) { throw new AuthoringWorkspaceException(error.Message, error); }
            if (!package.Name.Equals(requirement.Package, StringComparison.OrdinalIgnoreCase)
                || !VersionSpecifier.Parse(requirement.Version).IsCompatible(SemanticVersion.Parse(package.Version)))
            {
                throw new AuthoringWorkspaceException($"Downloaded archive does not match '{requirement.Package}' {requirement.Version} for this platform.");
            }

            var dependencies = package.Dependencies.Select(d => new AuthoringPackageDependency { Package = d.Name, Version = d.VersionRange }).ToArray();
            requirements.AddRange(dependencies);
            // The importer validates every known constraint against the actual archive bytes.
            var constraints = new AuthoringManifest { Dependencies = requirements };
            progress?.Invoke($"Checking {requirement.Package}");
            if (approvalPolicy is null)
            {
                AuthoringPackageImport.Install(snapshot, home, constraints, CopyDirectory,
                    allowUnsignedDevelopment: allowUnsignedDevelopment, cancellationToken: token, budget: budget);
            }
            else
            {
                AuthoringPackageImport.Install(snapshot, approvalPolicy, home, constraints, CopyDirectory, token, budget);
            }
            foreach (var dependency in dependencies) Install(dependency);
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

    private static void Download(AuthoringPackageDependency requirement, string repositoryUrl, Stream destination,
        CancellationToken cancellationToken)
    {
        var staging = Directory.CreateTempSubdirectory("hardwaretest-package-download-");
        try
        {
            var repository = CreateRepository(repositoryUrl);
            var specifier = new PackageSpecifier(requirement.Package, VersionSpecifier.Parse(requirement.Version), ArchitectureHelper.HostArchitecture, HostOS);
            var package = repository.GetPackages(specifier, cancellationToken, [])
                .Where(p => p.Name.Equals(requirement.Package, StringComparison.OrdinalIgnoreCase)
                    && specifier.Version.IsCompatible(p.Version) && p.IsPlatformCompatible(ArchitectureHelper.HostArchitecture, HostOS))
                .OrderByDescending(p => p.Version).FirstOrDefault()
                ?? throw new AuthoringWorkspaceException($"No compatible '{requirement.Package}' {requirement.Version} was found in the configured repository.");
            var path = Path.Combine(staging.FullName, "package.TapPackage");
            repository.DownloadPackage(package, path, cancellationToken);
            using var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read,
                bufferSize: 64 * 1024, FileOptions.SequentialScan);
            input.CopyTo(destination, 64 * 1024);
        }
        finally { staging.Delete(recursive: true); }
    }

    private static void CopyDirectory(string source, string destination)
    {
        _ = Directory.CreateDirectory(destination);
        foreach (var file in Directory.EnumerateFiles(source)) File.Copy(file, Path.Combine(destination, Path.GetFileName(file)), true);
        foreach (var child in Directory.EnumerateDirectories(source)) CopyDirectory(child, Path.Combine(destination, Path.GetFileName(child)));
    }

    internal sealed class BoundedPackageStream(long maximum, CancellationToken cancellationToken) : Stream
    {
        private readonly MemoryStream _inner = new();

        public override bool CanRead => true;
        public override bool CanSeek => true;
        public override bool CanWrite => true;
        public override long Length => _inner.Length;
        public override long Position
        {
            get => _inner.Position;
            set
            {
                if (value < 0 || value > maximum) throw new InvalidDataException("Downloaded OpenTAP package exceeds the supported size.");
                _inner.Position = value;
            }
        }

        public override void Flush() => _inner.Flush();
        public override int Read(byte[] buffer, int offset, int count) => _inner.Read(buffer, offset, count);
        public override long Seek(long offset, SeekOrigin origin)
        {
            var prior = _inner.Position;
            var result = _inner.Seek(offset, origin);
            if (result >= 0 && result <= maximum) return result;
            _inner.Position = prior;
            throw new InvalidDataException("Downloaded OpenTAP package exceeds the supported size.");
        }

        public override void SetLength(long value)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (value < 0 || value > maximum) throw new InvalidDataException("Downloaded OpenTAP package exceeds the supported size.");
            _inner.SetLength(value);
        }

        public override void Write(byte[] buffer, int offset, int count)
        {
            cancellationToken.ThrowIfCancellationRequested();
            RequireGrowth(count);
            _inner.Write(buffer, offset, count);
        }

        public override void Write(ReadOnlySpan<byte> buffer)
        {
            cancellationToken.ThrowIfCancellationRequested();
            RequireGrowth(buffer.Length);
            _inner.Write(buffer);
        }

        public override void WriteByte(byte value)
        {
            cancellationToken.ThrowIfCancellationRequested();
            RequireGrowth(1);
            _inner.WriteByte(value);
        }

        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken token = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            token.ThrowIfCancellationRequested();
            RequireGrowth(buffer.Length);
            await _inner.WriteAsync(buffer, token).ConfigureAwait(false);
        }

        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken token)
        {
            cancellationToken.ThrowIfCancellationRequested();
            token.ThrowIfCancellationRequested();
            RequireGrowth(count);
            return _inner.WriteAsync(buffer, offset, count, token);
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing) _inner.Dispose();
            base.Dispose(disposing);
        }

        private void RequireGrowth(int count)
        {
            if (count < 0 || Position > maximum - count)
                throw new InvalidDataException("Downloaded OpenTAP package exceeds the supported size.");
        }
    }
}
