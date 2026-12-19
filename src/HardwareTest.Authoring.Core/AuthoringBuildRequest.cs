using System.Collections.ObjectModel;

namespace HardwareTest.Authoring;

/// A saved build owns its bytes; neither mutable manifests nor editor drafts are retained.
public sealed class AuthoringBuildRequest
{
    private AuthoringWorkspaceLease? _workspaceLease;

    internal AuthoringBuildRequest(string root, PackOptions options, IReadOnlyList<BuildInputTree> trees,
        IReadOnlyDictionary<string, string?> environment, AuthoringWorkspaceLease? workspaceLease = null,
        string workspaceRootIdentity = "")
    {
        WorkspaceRoot = Path.GetFullPath(root);
        if (workspaceLease is not null)
        {
            workspaceLease.Authenticate(WorkspaceRoot, workspaceLease.RootIdentity);
            _workspaceLease = workspaceLease.Retain();
            WorkspaceRootIdentity = workspaceLease.RootIdentity;
        }
        else
        {
            WorkspaceRootIdentity = workspaceRootIdentity;
        }
        EnvironmentValues = new ReadOnlyDictionary<string, string?>(environment.ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.Ordinal));
        Environment = AuthoringBuildService.EnvironmentIdentity(EnvironmentValues);
        Options = new PackOptions
        {
            Home = options.Home,
            TuiHome = options.TuiHome,
            Compat = options.Compat,
            DotNetExecutable = options.DotNetExecutable,
            Offline = options.Offline,
            Progress = options.Progress,
            PreflightCompleted = options.PreflightCompleted
        };
        Trees = trees;
        Inputs = new ReadOnlyCollection<AuthoringBuildInput>(trees.SelectMany(t => t.Files.Select(f =>
            new AuthoringBuildInput(f.Path, f.Hash, f.Target) { UnixMode = f.UnixMode })).ToArray());
    }
    public string WorkspaceRoot { get; }
    internal string WorkspaceRootIdentity { get; }
    public IReadOnlyList<AuthoringBuildInput> Inputs { get; }
    public IReadOnlyList<AuthoringBuildEnvironmentIdentity> Environment { get; }
    internal IReadOnlyDictionary<string, string?> EnvironmentValues { get; }
    internal PackOptions Options { get; }
    internal IReadOnlyList<BuildInputTree> Trees { get; }
    internal AuthoringWorkspaceLease? WorkspaceLease => _workspaceLease;

    internal void ReleaseWorkspaceLease()
    {
        Interlocked.Exchange(ref _workspaceLease, null)?.Dispose();
        GC.SuppressFinalize(this);
    }

    ~AuthoringBuildRequest() => Interlocked.Exchange(ref _workspaceLease, null)?.Dispose();
}

public sealed record AuthoringBuildInput(string Path, string Sha256, string ResolvedPath)
{
    public int? UnixMode { get; init; }
}
public sealed record AuthoringBuildOutput(string Path, string Sha256);
public sealed record AuthoringBuildSource(string PlanId, long? SavedRevision, string? SourceSha256);
public sealed record AuthoringCompileMapEntry(Guid StepId, Guid? NodeId, string Kind);
public sealed record AuthoringCompileResult
{
    public AuthoringCompileResult(string planId, string planSha256, IReadOnlyList<AuthoringCompileMapEntry> sourceMap, IReadOnlyList<Guid>? excludedExplorationNodes = null)
    { PlanId = planId; PlanSha256 = planSha256; SourceMap = Array.AsReadOnly(sourceMap.ToArray()); ExcludedExplorationNodes = Array.AsReadOnly((excludedExplorationNodes ?? []).ToArray()); }
    public string PlanId { get; }
    public string PlanSha256 { get; }
    public IReadOnlyList<AuthoringCompileMapEntry> SourceMap { get; }
    public IReadOnlyList<Guid> ExcludedExplorationNodes { get; }
}
public sealed record AuthoringBuildReceipt
{
    public AuthoringBuildReceipt(int schemaVersion, string buildId, DateTimeOffset completedAt,
        IReadOnlyList<string> includedPlans, IReadOnlyList<string> excludedPlans,
        IReadOnlyList<AuthoringBuildSource> sources, IReadOnlyList<AuthoringBuildInput> inputs,
        IReadOnlyList<ShipDependency> dependencies, IReadOnlyList<PackPreflightFinding> requiredChecks,
        IReadOnlyList<AuthoringCompileResult> compilation, IReadOnlyList<AuthoringBuildOutput> outputs, long? workspaceSavedRevision = null, IReadOnlyList<AuthoringBuildEnvironmentIdentity>? environment = null)
    {
        SchemaVersion = schemaVersion; BuildId = buildId; CompletedAt = completedAt; WorkspaceSavedRevision = workspaceSavedRevision;
        IncludedPlans = Array.AsReadOnly(includedPlans.ToArray()); ExcludedPlans = Array.AsReadOnly(excludedPlans.ToArray());
        Sources = Array.AsReadOnly(sources.ToArray()); Inputs = Array.AsReadOnly(inputs.ToArray());
        Dependencies = Array.AsReadOnly(dependencies.ToArray()); RequiredChecks = Array.AsReadOnly(requiredChecks.ToArray());
        Compilation = Array.AsReadOnly(compilation.ToArray()); Outputs = Array.AsReadOnly(outputs.ToArray());
        Environment = Array.AsReadOnly((environment ?? []).ToArray());
    }
    public int SchemaVersion { get; }
    public long? WorkspaceSavedRevision { get; }
    public string BuildId { get; }
    public DateTimeOffset CompletedAt { get; }
    public IReadOnlyList<string> IncludedPlans { get; }
    public IReadOnlyList<string> ExcludedPlans { get; }
    public IReadOnlyList<AuthoringBuildSource> Sources { get; }
    public IReadOnlyList<AuthoringBuildInput> Inputs { get; }
    public IReadOnlyList<ShipDependency> Dependencies { get; }
    public IReadOnlyList<PackPreflightFinding> RequiredChecks { get; }
    public IReadOnlyList<AuthoringCompileResult> Compilation { get; }
    public IReadOnlyList<AuthoringBuildOutput> Outputs { get; }
    public IReadOnlyList<AuthoringBuildEnvironmentIdentity> Environment { get; }
}
public sealed record AuthoringBuildResult
{
    public AuthoringBuildResult(ShipManifest manifest, AuthoringBuildReceipt receipt)
    {
        Manifest = manifest with
        {
            Files = Array.AsReadOnly(manifest.Files.ToArray()),
            Dependencies = Array.AsReadOnly(manifest.Dependencies.ToArray())
        };
        Receipt = receipt;
    }
    public ShipManifest Manifest { get; }
    public AuthoringBuildReceipt Receipt { get; }
}
internal sealed record BuildInputFile(string Path, string RelativePath, string Target, string Identity, string Hash, byte[] Bytes, int? UnixMode = null);
internal sealed record BuildInputDirectory(string Path, string Identity);
internal sealed record BuildInputTree(string Root, string StageRelativePath, bool Recursive,
    IReadOnlyList<BuildInputFile> Files, IReadOnlyList<string> Links, bool Materialize = true,
    Func<string, bool>? ShellFiles = null, Func<string, bool>? ShellDirectories = null,
    string RootIdentity = "", IReadOnlyList<BuildInputDirectory>? Directories = null,
    IReadOnlyList<string>? ExplicitRelativePaths = null);

internal sealed record AuthoringCaptureBoundary(string Stage, string Root, string? RelativePath = null);

internal static class AuthoringCaptureStages
{
    internal const string WorkspaceLoaded = "workspace-loaded";
    internal const string PlansValidated = "plans-validated";
    internal const string RootOpened = "root-opened";
    internal const string BeforeFileOpen = "before-file-open";
    internal const string FileOpened = "file-opened";
}

/// Owns isolated prepared artifacts until publication or disposal. No live paths or editable buffers are exposed.
public sealed class AuthoringPreparedBuild : IDisposable
{
    internal AuthoringPreparedBuild(AuthoringBuildRequest request, string stagingRoot, AuthoringBuildResult result)
    {
        Request = request; StagingRoot = stagingRoot; Result = result;
        ReceiptSha256 = AuthoringBuildService.Hash(File.ReadAllBytes(Path.Combine(stagingRoot, "output", AuthoringBuildService.ReceiptFileName)));
    }
    internal AuthoringBuildRequest Request { get; }
    internal string StagingRoot { get; }
    internal string ReceiptSha256 { get; }
    internal bool Consumed { get; set; }
    public AuthoringBuildResult Result { get; }
    public void Dispose()
    {
        lock (this)
        {
            Consumed = true;
            Request.ReleaseWorkspaceLease();
            AuthoringBuildService.CleanupStaging(StagingRoot);
        }
    }
}
