using System.Text.Json;
using System.Text;

namespace HardwareTest.Authoring;

/// Load/save a planning directory against versioned authoring.json.
public static class AuthoringWorkspaceLoader
{
    public const string ManifestFileName = "authoring.json";

    private static readonly HashSet<string> KnownProperties = new(StringComparer.Ordinal)
    {
        "$schema",
        "schemaVersion",
        "displayName",
        "plansDirectory",
        "package",
        "dependencies",
        "optionalDependencies",
        "instrumentComponentsPackage",
        "pluginProjects",
        "shellAppProjects",
        "includeTui",
        "excludedProgramIds",
        "programAssets",
        "recordingsDirectory",
        "catalogs",
    };

    public static AuthoringWorkspace Load(string root)
        => Load(root, null);

    internal static AuthoringWorkspace Load(string root, Action<AuthoringCaptureBoundary>? boundary)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(root);
        string fullRoot;
        try
        {
            fullRoot = Path.GetFullPath(root);
        }
        catch (Exception ex)
        {
            throw new AuthoringWorkspaceException($"Invalid workspace root '{root}'.", ex);
        }

        if (!Directory.Exists(fullRoot))
        {
            throw new AuthoringWorkspaceException($"Workspace root not found: {fullRoot}");
        }

        var lease = AuthoringWorkspaceLease.Open(fullRoot);
        return LoadOwned(lease, boundary);
    }

    internal static AuthoringWorkspace Load(AuthoringWorkspaceLease lease,
        Action<AuthoringCaptureBoundary>? boundary = null)
    {
        ArgumentNullException.ThrowIfNull(lease);
        lease.Authenticate(lease.RootPath, lease.RootIdentity);
        return LoadOwned(lease.Retain(), boundary);
    }

    private static AuthoringWorkspace LoadOwned(AuthoringWorkspaceLease lease,
        Action<AuthoringCaptureBoundary>? boundary)
    {
        var fullRoot = lease.RootPath;
        var anchoredRoot = lease.Root;
        try
        {
        boundary?.Invoke(new(AuthoringCaptureStages.RootOpened, fullRoot));

        var manifestPath = Path.Combine(fullRoot, ManifestFileName);
        if (!File.Exists(manifestPath))
        {
            throw new AuthoringWorkspaceException(
                $"Missing {ManifestFileName} in '{fullRoot}'. Do not invent a product pack.");
        }

        byte[] manifestBytes;
        try
        {
            boundary?.Invoke(new(AuthoringCaptureStages.BeforeFileOpen, fullRoot, ManifestFileName));
            manifestBytes = anchoredRoot.CaptureFile(ManifestFileName, materialize: true,
                () => boundary?.Invoke(new(AuthoringCaptureStages.FileOpened, fullRoot, ManifestFileName))).Bytes;
        }
        catch (Exception ex)
        {
            throw new AuthoringWorkspaceException($"Failed to read {manifestPath}.", ex);
        }

        string raw;
        using (var reader = new StreamReader(new MemoryStream(manifestBytes, writable: false), Encoding.UTF8,
            detectEncodingFromByteOrderMarks: true))
        {
            raw = reader.ReadToEnd();
        }

        if (string.IsNullOrWhiteSpace(raw))
        {
            throw new AuthoringWorkspaceException($"Empty {ManifestFileName} at {manifestPath}.");
        }

        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(raw);
        }
        catch (Exception ex)
        {
            throw new AuthoringWorkspaceException($"Invalid JSON in {manifestPath}: {ex.Message}", ex);
        }

        using (document)
        {
            if (document.RootElement.ValueKind != JsonValueKind.Object)
            {
                throw new AuthoringWorkspaceException($"{ManifestFileName} must be a JSON object.");
            }

            var schemaVersion = ReadSchemaVersion(document.RootElement, manifestPath);
            if (schemaVersion < AuthoringSchemaVersions.Manifest)
            {
                throw new AuthoringWorkspaceException(
                    $"Unsupported {ManifestFileName} schema {schemaVersion}; this app requires schema {AuthoringSchemaVersions.Manifest}.");
            }

            var isFuture = schemaVersion > AuthoringSchemaVersions.Manifest;
            if (!isFuture)
            {
                RejectUnknownProperties(document.RootElement, manifestPath);
            }

            AuthoringManifest manifest;
            try
            {
                manifest = JsonSerializer.Deserialize(raw, AuthoringJsonContext.Default.AuthoringManifest)
                    ?? throw new AuthoringWorkspaceException($"Failed to deserialize {manifestPath}.");
            }
            catch (AuthoringWorkspaceException)
            {
                throw;
            }
            catch (Exception ex)
            {
                throw new AuthoringWorkspaceException($"Invalid {ManifestFileName}: {ex.Message}", ex);
            }

            if (!isFuture && (manifest.ExcludedProgramIds is null || manifest.ExcludedProgramIds.Any(string.IsNullOrWhiteSpace)))
                throw new AuthoringWorkspaceException("excludedProgramIds must be an array of nonempty program IDs.");
            if (!isFuture) AuthoringProgramAssets.Validate(manifest);
            manifest.SchemaVersion = schemaVersion;
            var plansDirectory = OpenPlansDirectory(lease, manifest.PlansDirectory);
            boundary?.Invoke(new(AuthoringCaptureStages.PlansValidated, fullRoot,
                AuthoringManifest.RelativePlansDirectory(manifest.PlansDirectory)));
            var tapPlans = EnumerateTapPlans(plansDirectory);
            lease.Revalidate();
            return new AuthoringWorkspace(fullRoot, manifest, tapPlans)
            {
                IsReadOnly = isFuture,
                ManifestBytes = manifestBytes,
                WorkspaceRootIdentity = anchoredRoot.Identity,
                PlansRootIdentity = plansDirectory.Identity,
                PlansRootPath = plansDirectory.DisplayPath,
                WorkspaceLease = lease,
            };
        }
        }
        catch
        {
            lease.Dispose();
            throw;
        }
    }

    public static void SaveManifest(string root, AuthoringManifest manifest)
        => SaveManifest(root, manifest, null);

    internal static void SaveManifest(string root, AuthoringManifest manifest, Action<string, string>? replaceFile)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(root);
        ArgumentNullException.ThrowIfNull(manifest);

        var fullRoot = Path.GetFullPath(root);
        var paths = new AuthoringDocumentStore(fullRoot);
        var manifestPath = paths.ValidatePath(Path.Combine(fullRoot, ManifestFileName));
        if (File.Exists(manifestPath))
        {
            var existing = Load(fullRoot);
            if (existing.IsReadOnly)
            {
                throw new AuthoringWorkspaceException(
                    $"Refusing to overwrite future-schema {ManifestFileName} (schema {existing.Manifest.SchemaVersion} > {AuthoringSchemaVersions.Manifest}).");
            }
        }

        if (manifest.SchemaVersion != AuthoringSchemaVersions.Manifest)
        {
            throw new AuthoringWorkspaceException(
                $"Cannot write {ManifestFileName} schema {manifest.SchemaVersion}; this app requires schema {AuthoringSchemaVersions.Manifest}.");
        }

        _ = Directory.CreateDirectory(fullRoot);

        var json = JsonSerializer.Serialize(manifest, AuthoringJsonContext.Default.AuthoringManifest);
        var temporaryPath = paths.ValidatePath(manifestPath + "." + Guid.NewGuid().ToString("N") + ".saving");
        try
        {
            using (var stream = new FileStream(temporaryPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                using var writer = new StreamWriter(stream, leaveOpen: true);
                writer.Write(json + Environment.NewLine);
                writer.Flush();
                stream.Flush(flushToDisk: true);
            }
            if (replaceFile is null) File.Move(temporaryPath, manifestPath, overwrite: true);
            else replaceFile(temporaryPath, manifestPath);
        }
        finally
        {
            try { File.Delete(temporaryPath); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    private static int ReadSchemaVersion(JsonElement root, string manifestPath)
    {
        if (!root.TryGetProperty("schemaVersion", out var versionElement)
            || versionElement.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
        {
            throw new AuthoringWorkspaceException(
                $"{ManifestFileName} at {manifestPath} is missing required schemaVersion.");
        }

        if (versionElement.ValueKind != JsonValueKind.Number || !versionElement.TryGetInt32(out var version))
        {
            throw new AuthoringWorkspaceException(
                $"{ManifestFileName} schemaVersion must be a positive integer.");
        }

        if (version <= 0)
        {
            throw new AuthoringWorkspaceException(
                $"{ManifestFileName} schemaVersion must be a positive integer (got {version}).");
        }

        return version;
    }

    private static void RejectUnknownProperties(JsonElement root, string manifestPath)
    {
        foreach (var property in root.EnumerateObject())
        {
            if (!KnownProperties.Contains(property.Name))
            {
                throw new AuthoringWorkspaceException(
                    $"Unknown property '{property.Name}' in {manifestPath}.");
            }
        }
    }

    internal static string ResolvePlansDirectory(string root, string? plansDirectory)
        => ResolvePlansDirectory(root, plansDirectory, string.Empty, string.Empty);

    internal static string ResolvePlansDirectory(AuthoringWorkspace workspace)
    {
        var resolved = workspace.WorkspaceLease is { } retained
            ? ResolvePlansDirectory(retained, workspace.Manifest.PlansDirectory,
                workspace.WorkspaceRootIdentity, workspace.PlansRootIdentity)
            : ResolvePlansDirectory(workspace.Root, workspace.Manifest.PlansDirectory,
                workspace.WorkspaceRootIdentity, workspace.PlansRootIdentity);
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        if (workspace.PlansRootPath.Length != 0
            && !string.Equals(Path.GetFullPath(workspace.PlansRootPath), Path.GetFullPath(resolved), comparison))
        {
            throw new AuthoringWorkspaceException(
                "BUILD_INPUT_CHANGED: plansDirectory changed after workspace validation. Reload the workspace before packing.");
        }
        return resolved;
    }

    internal static string ResolvePlansDirectory(string root, string? plansDirectory,
        string expectedRootIdentity, string expectedPlansIdentity)
    {
        var fullRoot = Path.GetFullPath(root);
        using var lease = AuthoringWorkspaceLease.Open(fullRoot, expectedRootIdentity);
        return ResolvePlansDirectory(lease, plansDirectory, expectedRootIdentity, expectedPlansIdentity);
    }

    private static string ResolvePlansDirectory(AuthoringWorkspaceLease lease, string? plansDirectory,
        string expectedRootIdentity, string expectedPlansIdentity)
    {
        if (expectedRootIdentity.Length != 0)
            lease.Authenticate(lease.RootPath, expectedRootIdentity);
        var plans = OpenPlansDirectory(lease, plansDirectory);
        if (expectedPlansIdentity.Length != 0
            && !string.Equals(expectedPlansIdentity, plans.Identity, StringComparison.Ordinal))
            throw new AuthoringWorkspaceException($"BUILD_INPUT_CHANGED: Plans directory identity changed: '{plans.DisplayPath}'. Capture a new build.");
        lease.Revalidate();
        return plans.DisplayPath;
    }

    private static AuthoringAnchoredDirectory OpenPlansDirectory(AuthoringWorkspaceLease lease, string? plansDirectory)
    {
        var relative = AuthoringManifest.RelativePlansDirectory(plansDirectory);
        if (Path.IsPathRooted(relative)
            || relative.Split([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar], StringSplitOptions.RemoveEmptyEntries)
                .Contains("..", StringComparer.Ordinal))
        {
            throw new AuthoringWorkspaceException(
                $"Plans directory must be a relative path without parent traversal: '{relative}'.");
        }

        var combined = Path.GetFullPath(Path.Combine(lease.RootPath, relative));
        try
        {
            return lease.BindPlans(relative);
        }
        catch (IOException error)
        {
            throw new AuthoringWorkspaceException($"Plans directory not found: {combined}", error);
        }
    }

    private static IReadOnlyList<string> EnumerateTapPlans(AuthoringAnchoredDirectory plansDirectory)
    {
        var paths = new List<string>();
        foreach (var path in Directory.EnumerateFiles(plansDirectory.DisplayPath, "*.TapPlan", SearchOption.TopDirectoryOnly)
            .Order(StringComparer.OrdinalIgnoreCase))
        {
            var name = Path.GetFileName(path);
            plansDirectory.ValidateFile(name);
            paths.Add(Path.GetFullPath(path));
        }
        return paths.AsReadOnly();
    }
}
