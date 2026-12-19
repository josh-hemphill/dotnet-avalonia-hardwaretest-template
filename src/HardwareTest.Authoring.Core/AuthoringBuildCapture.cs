using System.Security.Cryptography;

namespace HardwareTest.Authoring;

public static partial class AuthoringBuildService
{
    public static AuthoringBuildRequest CaptureSaved(AuthoringWorkspace workspace, PackOptions options)
        => CaptureSaved(workspace, options, null);

    internal static AuthoringBuildRequest CaptureSaved(AuthoringWorkspace workspace, PackOptions options,
        AuthoringWorkspaceLease? operationLease)
    {
        ArgumentNullException.ThrowIfNull(workspace);
        ArgumentNullException.ThrowIfNull(options);
        options.CancellationToken.ThrowIfCancellationRequested();
        var environment = CaptureEnvironment();
        if (!WorkspacePacker.IsWritableWorkspace(workspace) || !WorkspacePacker.ProbeWorkspaceWriteAccess(workspace))
            throw new PackPreflightException(new PackPreflightReport([new("PACK_WORKSPACE", "Open an existing writable workspace before packing.", true, workspace.Root)]));
        // Always reload disk: caller manifests and drafts are deliberately ignored.
        var saved = operationLease is null
            ? AuthoringWorkspaceLoader.Load(workspace.Root, options.CaptureBoundary)
            : AuthoringWorkspaceLoader.Load(operationLease, options.CaptureBoundary);
        try
        {
        options.CaptureBoundary?.Invoke(new(AuthoringCaptureStages.WorkspaceLoaded, saved.Root));
        if (saved.IsReadOnly) throw new AuthoringWorkspaceException("BUILD_SOURCE: Future manifest cannot be built.");
        var preliminary = new List<PackPreflightFinding>();
        foreach (var entry in saved.Manifest.PluginProjects)
        {
            var path = Resolve(saved.Root, entry);
            if (!File.Exists(path) || !(path.EndsWith(".TapPackage", StringComparison.OrdinalIgnoreCase) || path.EndsWith(".zip", StringComparison.OrdinalIgnoreCase)))
                preliminary.Add(new(AuthoringPackCodes.PluginMissing, $"Missing or unsupported plugin package '{entry}'.", true, path));
        }
        foreach (var entry in saved.Manifest.ShellAppProjects)
        {
            var path = Resolve(saved.Root, entry);
            if (!File.Exists(path) || !path.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase))
                preliminary.Add(new(AuthoringPackCodes.ShellAppFailed, $"Missing or unsupported shell project '{entry}'.", true, path));
        }
        if (preliminary.Count > 0) throw new PackPreflightException(new PackPreflightReport(preliminary.AsReadOnly()));
        var home = options.Home is { } selectedHome ? new OpenTapHome(Path.GetFullPath(selectedHome.Root))
            : new OpenTapHomeBootstrapper().Bootstrap(saved,
            new BootstrapOptions { Offline = options.Offline, HomeDirectory = options.BootstrapHomeDirectory });
        var tuiHome = new OpenTapHome(Path.GetFullPath((options.TuiHome ?? home).Root));
        var plansRoot = PlansRoot(saved);
        var workspaceTree = CaptureTree(saved.Root, "workspace", false,
            p => Path.GetFileName(p) == AuthoringWorkspaceLoader.ManifestFileName,
            expectedRootIdentity: saved.WorkspaceRootIdentity, boundary: options.CaptureBoundary,
            retainedRoot: saved.WorkspaceLease?.Root);
        if (workspaceTree.Files.Count != 1 || !workspaceTree.Files[0].Bytes.SequenceEqual(saved.ManifestBytes))
            throw new AuthoringWorkspaceException("BUILD_INPUT_CHANGED: Saved authoring.json changed after workspace validation. Capture a new build.");
        var trees = new List<BuildInputTree>
        {
            workspaceTree,
            CaptureTree(plansRoot, "workspace/plans", false,
                expectedRootIdentity: saved.PlansRootIdentity, boundary: options.CaptureBoundary,
                retainedRoot: saved.WorkspaceLease?.Plans),
            CaptureTree(Path.Combine(saved.Root, "authoring-drafts"), "workspace/authoring-drafts", false,
                p => p.EndsWith(".authoring.json", StringComparison.Ordinal), boundary: options.CaptureBoundary),
            CaptureTree(home.Root, "home", true, EnvironmentInput, boundary: options.CaptureBoundary),
        };
        var assets = AuthoringProgramAssets.Included(saved).ToArray();
        if (assets.Length != 0)
        {
            trees.Add(CaptureFiles(plansRoot, "workspace/plans", assets, materialize: true,
                expectedRootIdentity: saved.PlansRootIdentity, boundary: options.CaptureBoundary,
                retainedRoot: saved.WorkspaceLease?.Plans));
        }
        if (!string.Equals(Path.GetFullPath(home.Root), Path.GetFullPath(tuiHome.Root), StringComparison.Ordinal))
            trees.Add(CaptureTree(tuiHome.Root, "tui-home", true, EnvironmentInput, boundary: options.CaptureBoundary));
        for (var i = 0; i < saved.Manifest.PluginProjects.Count; i++)
        {
            var path = Resolve(saved.Root, saved.Manifest.PluginProjects[i]);
            if (!File.Exists(path)) throw new AuthoringWorkspaceException($"BUILD_DEPENDENCY: Missing '{path}'.");
            trees.Add(CaptureTree(Path.GetDirectoryName(path)!, $"plugins/{i}", false,
                p => Path.GetFullPath(p) == path, boundary: options.CaptureBoundary));
        }
        if (saved.Manifest.ShellAppProjects.Count != 0)
        {
            trees.AddRange(CaptureShellInputs(saved, options.Offline, environment));
            var sdkRoot = environment.GetValueOrDefault("DOTNET_ROOT");
            if (string.IsNullOrWhiteSpace(sdkRoot) || !File.Exists(Path.Combine(sdkRoot, OperatingSystem.IsWindows() ? "dotnet.exe" : "dotnet")))
                throw new AuthoringWorkspaceException("BUILD_SHELL_INPUTS: Set DOTNET_ROOT to the SDK home so its identity can be captured.");
            trees.Add(CaptureTree(sdkRoot, "sdk-identity", true, null, materialize: false,
                boundary: options.CaptureBoundary));
        }
        var executable = ResolveDotNetExecutable(environment);
        trees.Add(CaptureTree(Path.GetDirectoryName(executable)!, "dotnet-host", false,
            p => Path.GetFullPath(p) == executable, materialize: false, boundary: options.CaptureBoundary));
        var shared = Path.Combine(Path.GetDirectoryName(executable)!, "shared");
        if (Directory.Exists(shared) && !trees.Any(t => t.StageRelativePath == "sdk-identity"))
            trees.Add(CaptureTree(shared, "dotnet-runtime", true, null, materialize: false,
                boundary: options.CaptureBoundary));
        // Compiler and built-in plugin identities are part of the snapshot as well.
        foreach (var assembly in AppDomain.CurrentDomain.GetAssemblies().Where(a => !a.IsDynamic &&
            (a.GetName().Name?.StartsWith("HardwareTest", StringComparison.Ordinal) == true || a.GetName().Name == "OpenTap")))
        {
            var path = assembly.Location;
            if (path.Length != 0)
            {
                trees.Add(CaptureTree(Path.GetDirectoryName(path)!, $"compiler/{trees.Count}", false,
                p => Path.GetFullPath(p) == path, boundary: options.CaptureBoundary));
            }
        }
        var request = new AuthoringBuildRequest(saved.Root, new PackOptions
        {
            Home = home,
            TuiHome = tuiHome,
            DotNetExecutable = executable,
            Offline = options.Offline,
            Compat = options.Compat,
            Progress = options.Progress,
            PreflightCompleted = options.PreflightCompleted
        }, trees.AsReadOnly(), environment, saved.WorkspaceLease);
        try
        {
            Recheck(request);
            return request;
        }
        catch
        {
            request.ReleaseWorkspaceLease();
            throw;
        }
        }
        finally
        {
            saved.WorkspaceLease?.Dispose();
        }
    }

    internal static BuildInputTree CaptureTree(string root, string stage, bool recursive, Func<string, bool>? select = null,
        bool materialize = true, Func<string, bool>? traverse = null, string? expectedRootIdentity = null,
        Action<AuthoringCaptureBoundary>? boundary = null, AuthoringAnchoredDirectory? retainedRoot = null)
    {
        root = Path.GetFullPath(root);
        if (!Directory.Exists(root))
        {
            retainedRoot?.RevalidatePath();
            return new(root, stage, recursive, [], [], materialize, stage == "shell" ? select : null,
                traverse, "missing", []);
        }
        AuthoringAnchoredDirectory? ownedRoot = null;
        var anchoredRoot = retainedRoot ?? (ownedRoot = AuthoringAnchoredDirectory.Open(root));
        try
        {
        if (!SamePath(root, anchoredRoot.DisplayPath))
            throw new AuthoringWorkspaceException($"BUILD_INPUT_CHANGED: Authorized directory path changed: '{root}'. Capture a new build.");
        if (!string.IsNullOrEmpty(expectedRootIdentity)
            && !string.Equals(expectedRootIdentity, anchoredRoot.Identity, StringComparison.Ordinal))
            throw new AuthoringWorkspaceException($"BUILD_INPUT_CHANGED: Authorized directory identity changed: '{root}'. Capture a new build.");
        anchoredRoot.RevalidatePath();
        boundary?.Invoke(new(AuthoringCaptureStages.RootOpened, root));
        var files = new List<BuildInputFile>();
        var links = new List<string>();
        var directories = new List<BuildInputDirectory> { new(".", anchoredRoot.Identity) };
        if (Directory.Exists(root)) Walk(anchoredRoot, root, string.Empty);
        anchoredRoot.RevalidatePath();
        return new(root, stage, recursive, files.AsReadOnly(), links.AsReadOnly(), materialize,
            stage == "shell" ? select : null, traverse, anchoredRoot.Identity, directories.AsReadOnly());

        void Walk(AuthoringAnchoredDirectory anchoredDirectory, string directory, string relativeDirectory)
        {
            foreach (var path in Directory.EnumerateFiles(directory).Order(StringComparer.Ordinal))
            {
                if (select is not null && !select(path)) continue;
                var name = Path.GetFileName(path);
                var relative = relativeDirectory.Length == 0 ? name : Path.Combine(relativeDirectory, name);
                boundary?.Invoke(new(AuthoringCaptureStages.BeforeFileOpen, root, relative));
                var content = anchoredDirectory.CaptureFile(name, materialize,
                    () => boundary?.Invoke(new(AuthoringCaptureStages.FileOpened, root, relative)));
                var displayPath = Path.GetFullPath(Path.Combine(root, relative));
                files.Add(new(displayPath, relative, CapturedTarget(displayPath, content.Target),
                    content.Identity, content.Hash, content.Bytes, content.UnixMode));
            }
            if (recursive)
            {
                foreach (var sub in Directory.EnumerateDirectories(directory).Order(StringComparer.Ordinal))
                {
                    if (stage == "shell" && !ShellInput(sub)) continue;
                    if (traverse is not null && !traverse(sub)) continue;
                    if ((stage is "home" or "tui-home") && !EnvironmentInput(sub)) continue;
                    var name = Path.GetFileName(sub);
                    var relative = relativeDirectory.Length == 0 ? name : Path.Combine(relativeDirectory, name);
                    using var child = anchoredDirectory.OpenDirectory(name, followFinalLink: false);
                    directories.Add(new(relative, child.Identity));
                    Walk(child, sub, relative);
                }
            }
        }
        }
        finally
        {
            ownedRoot?.Dispose();
        }
    }

    private static BuildInputTree CaptureFiles(string root, string stage, IReadOnlyList<string> relativePaths,
        bool materialize, string? expectedRootIdentity = null, Action<AuthoringCaptureBoundary>? boundary = null,
        AuthoringAnchoredDirectory? retainedRoot = null)
    {
        root = Path.GetFullPath(root);
        AuthoringAnchoredDirectory? ownedRoot = null;
        var anchoredRoot = retainedRoot ?? (ownedRoot = AuthoringAnchoredDirectory.Open(root));
        try
        {
        if (!SamePath(root, anchoredRoot.DisplayPath))
            throw new AuthoringWorkspaceException($"BUILD_INPUT_CHANGED: Authorized directory path changed: '{root}'. Capture a new build.");
        if (!string.IsNullOrEmpty(expectedRootIdentity)
            && !string.Equals(expectedRootIdentity, anchoredRoot.Identity, StringComparison.Ordinal))
            throw new AuthoringWorkspaceException($"BUILD_INPUT_CHANGED: Authorized directory identity changed: '{root}'. Capture a new build.");
        anchoredRoot.RevalidatePath();
        boundary?.Invoke(new(AuthoringCaptureStages.RootOpened, root));
        var files = new List<BuildInputFile>();
        foreach (var relative in relativePaths.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal))
        {
            boundary?.Invoke(new(AuthoringCaptureStages.BeforeFileOpen, root, relative));
            var content = anchoredRoot.CaptureFile(relative, materialize,
                () => boundary?.Invoke(new(AuthoringCaptureStages.FileOpened, root, relative)));
            var displayPath = Path.GetFullPath(Path.Combine(root, relative));
            files.Add(new(displayPath, relative, CapturedTarget(displayPath, content.Target),
                content.Identity, content.Hash, content.Bytes, content.UnixMode));
        }
        anchoredRoot.RevalidatePath();
        return new(root, stage, false, files.AsReadOnly(), [], materialize, RootIdentity: anchoredRoot.Identity,
            Directories: [new BuildInputDirectory(".", anchoredRoot.Identity)], ExplicitRelativePaths: relativePaths.ToArray());
        }
        finally
        {
            ownedRoot?.Dispose();
        }
    }

    internal static void Recheck(AuthoringBuildRequest request)
    {
        request.WorkspaceLease?.Authenticate(request.WorkspaceRoot, request.WorkspaceRootIdentity);
        request.WorkspaceLease?.Revalidate();
        var currentEnvironment = CaptureEnvironment();
        if (!request.EnvironmentValues.SequenceEqual(currentEnvironment))
            throw new AuthoringWorkspaceException("BUILD_ENVIRONMENT_CHANGED: Inherited build environment changed. Capture a new build.");
        foreach (var entry in request.EnvironmentValues)
        {
            if (Environment.GetEnvironmentVariable(entry.Key) != entry.Value)
                throw new AuthoringWorkspaceException($"BUILD_ENVIRONMENT_CHANGED: Environment input '{entry.Key}' changed. Capture a new build.");
        }

        foreach (var tree in request.Trees)
        {
            BuildInputTree current;
            if (tree.ExplicitRelativePaths is not null)
            {
                current = CaptureFiles(tree.Root, tree.StageRelativePath, tree.ExplicitRelativePaths,
                    materialize: false, expectedRootIdentity: tree.RootIdentity,
                    retainedRoot: RetainedRoot(request, tree));
            }
            else
            {
            var selected = tree.Files.Select(f => f.Path).ToHashSet(StringComparer.Ordinal);
            Func<string, bool>? filter = tree.StageRelativePath == "workspace"
                ? p => Path.GetFileName(p) == AuthoringWorkspaceLoader.ManifestFileName
                : tree.StageRelativePath.StartsWith("shell-config/", StringComparison.Ordinal)
                    ? p => ShellConfigurationNames.Contains(Path.GetFileName(p), StringComparer.Ordinal)
                : tree.StageRelativePath == "workspace/authoring-drafts"
                    ? p => p.EndsWith(".authoring.json", StringComparison.Ordinal)
                    : tree.StageRelativePath.StartsWith("workspace/plans/", StringComparison.Ordinal) || tree.StageRelativePath.StartsWith("plugins/", StringComparison.Ordinal) || tree.StageRelativePath.StartsWith("compiler/", StringComparison.Ordinal) || tree.StageRelativePath == "dotnet-host" || tree.StageRelativePath.StartsWith("shell-assets/", StringComparison.Ordinal)
                        ? selected.Contains : tree.StageRelativePath == "shell" ? tree.ShellFiles ?? ShellInput
                        : tree.StageRelativePath is "home" or "tui-home" ? EnvironmentInput : null;
                current = CaptureTree(tree.Root, tree.StageRelativePath, tree.Recursive, filter,
                    materialize: false, tree.ShellDirectories, expectedRootIdentity: tree.RootIdentity,
                    retainedRoot: RetainedRoot(request, tree));
            }
            if (!string.Equals(tree.RootIdentity, current.RootIdentity, StringComparison.Ordinal)
                || !tree.Files.Select(f => (f.Path, f.RelativePath, f.Target, f.Identity, f.Hash, f.UnixMode))
                    .SequenceEqual(current.Files.Select(f => (f.Path, f.RelativePath, f.Target, f.Identity, f.Hash, f.UnixMode)))
                || !tree.Links.SequenceEqual(current.Links)
                || !(tree.Directories ?? []).SequenceEqual(current.Directories ?? []))
            {
                throw new AuthoringWorkspaceException($"BUILD_INPUT_CHANGED: Saved input or dependency changed: '{tree.Root}'. Capture a new build.");
            }
        }
    }

    private static AuthoringAnchoredDirectory? RetainedRoot(AuthoringBuildRequest request, BuildInputTree tree)
    {
        var lease = request.WorkspaceLease;
        if (lease is null) return null;
        if (tree.StageRelativePath == "workspace" && SamePath(tree.Root, lease.RootPath)) return lease.Root;
        if (tree.StageRelativePath == "workspace/plans" && SamePath(tree.Root, lease.Plans.DisplayPath)) return lease.Plans;
        return null;
    }

    private static bool SamePath(string first, string second)
        => string.Equals(Path.GetFullPath(first), Path.GetFullPath(second),
            OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);
    private static string ResolveDotNetExecutable(IReadOnlyDictionary<string, string?>? environment = null)
    {
        var root = environment is null ? Environment.GetEnvironmentVariable("DOTNET_ROOT") : environment.GetValueOrDefault("DOTNET_ROOT");
        var name = OperatingSystem.IsWindows() ? "dotnet.exe" : "dotnet";
        if (!string.IsNullOrWhiteSpace(root) && File.Exists(Path.Combine(root, name))) return ResolvedPath(Path.Combine(root, name));
        foreach (var directory in ((environment is null ? Environment.GetEnvironmentVariable("PATH") : environment.GetValueOrDefault("PATH")) ?? "").Split(Path.PathSeparator))
            if (directory.Length > 0 && File.Exists(Path.Combine(directory, name))) return ResolvedPath(Path.Combine(directory, name));
        throw new AuthoringWorkspaceException("BUILD_PREREQUISITE: dotnet executable was not found.");
    }
    private static bool EnvironmentInput(string path) => !path.Split(Path.DirectorySeparatorChar).Any(p => p is "SessionLogs" or ".opentap_recent_logs" or ".PackageCache" || p.StartsWith(".PackageCache.", StringComparison.Ordinal));
    private static string CapturedTarget(string displayPath, string target)
        => string.Equals(displayPath, target,
            OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal)
            ? displayPath : target;
    internal static string Hash(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes));
    internal static string Resolve(string root, string path) => Path.GetFullPath(Path.IsPathRooted(path) ? path : Path.Combine(root, path));
    internal static string PlansRoot(AuthoringWorkspace workspace)
        => AuthoringWorkspaceLoader.ResolvePlansDirectory(workspace);
    internal static void EnsureContained(string root, string path)
    {
        var relative = Path.GetRelativePath(Path.GetFullPath(root), Path.GetFullPath(path));
        if (Path.IsPathRooted(relative) || relative == ".." || relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal))
            throw new AuthoringWorkspaceException($"BUILD_CONTAINMENT: '{path}' escapes '{root}'.");
    }
    internal static string ResolvedPath(string path)
    {
        var comparison = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
        var activeLinks = new HashSet<string>(comparison);
        var traversals = 0;
        return ResolveTarget(Path.GetFullPath(path));

        string ResolveTarget(string candidate)
        {
            var current = Path.GetPathRoot(candidate)!;
            foreach (var component in candidate[current.Length..].Split([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar], StringSplitOptions.RemoveEmptyEntries))
            {
                if (component == ".") continue;
                if (component == "..") { current = Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(current)) ?? current; continue; }
                current = Path.Combine(current, component);
                FileSystemInfo entry = Directory.Exists(current) ? new DirectoryInfo(current) : new FileInfo(current);
                var rawTarget = entry.LinkTarget;
                if (rawTarget is null) continue;
                var link = current;
                if (++traversals > 64 || !activeLinks.Add(link))
                    throw new AuthoringWorkspaceException($"BUILD_LINK: Link cycle or excessive link chain at '{link}'.");
                try
                {
                    if (Path.IsPathRooted(rawTarget) && !Path.IsPathFullyQualified(rawTarget))
                        throw new AuthoringWorkspaceException($"BUILD_LINK: Ambiguous symlink target '{rawTarget}'.");
                    var target = Path.IsPathFullyQualified(rawTarget) ? rawTarget : Path.Combine(Path.GetDirectoryName(link)!, rawTarget);
                    // Keep raw '..' until preceding directory links have resolved, matching File.Open.
                    current = ResolveTarget(target);
                }
                finally { _ = activeLinks.Remove(link); }
            }
            return Path.GetFullPath(current);
        }
    }
}
