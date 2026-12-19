using System.Text.Json;
using System.Text.Json.Serialization;
using HardwareTest.Core.Settings;
using HardwareTest.OpenTap.Host;

namespace HardwareTest.Authoring;

public enum AuthoringOperationKind { Bootstrap, Validate, Pack, ImportWorkspace }
public sealed record AuthoringOperationProgress(string Stage, string? Message = null);
public sealed record AuthoringOperationLog(string Stream, string Text);
public sealed record AuthoringOperationResult(string? Home, PlanContractBatchReport? Validation, AuthoringBuildResult? Build)
{
    [JsonInclude]
    internal AuthoringImportSnapshot? ImportedWorkspace { get; init; }
}
internal sealed record AuthoringChildRequest(int Version, string Id, AuthoringOperationKind Kind, string WorkspaceRoot,
    string OwnedRoot, string? Home, bool Offline, string? OfflinePackageSha256 = null,
    long? OfflinePackageLength = null, long? OfflinePackageExpandedBytes = null,
    int? OfflinePackageEntries = null,
    string PackageRepositoryUrl = AuthoringPackageDownloads.DefaultRepository, string? ImportHomeOverride = null,
    string WorkspaceRootIdentity = "")
{
    public string ResolveSelectedHome() => Path.GetFullPath(string.IsNullOrWhiteSpace(Home)
        ? Path.Combine(WorkspaceRoot, OpenTapHomeBootstrapper.DefaultHomeRelativePath) : Home);
}
internal sealed record AuthoringSnapshot(string Root, string WorkspaceRootIdentity, string Home, string TuiHome,
    string DotNetExecutable, bool Offline,
    IReadOnlyList<BuildInputTree> Trees, IReadOnlyList<AuthoringBuildEnvironmentIdentity> Environment)
{
    public static AuthoringSnapshot From(AuthoringBuildRequest request) => new(request.WorkspaceRoot,
        request.WorkspaceRootIdentity,
        request.Options.Home!.Root, request.Options.TuiHome!.Root, request.Options.DotNetExecutable!, request.Options.Offline,
        request.Trees, request.Environment);
    public AuthoringBuildRequest ToRequest(AuthoringWorkspaceLease parentLease)
    {
        parentLease.Authenticate(Root, WorkspaceRootIdentity);
        // The protocol carries environment hashes only; inherited credentials never enter result files.
        var request = new AuthoringBuildRequest(Root, new PackOptions
        {
            Home = new(Home),
            TuiHome = new(TuiHome),
            DotNetExecutable = DotNetExecutable,
            Offline = Offline
        }, Trees, AuthoringBuildService.CaptureEnvironment(), parentLease);
        if (!request.Environment.SequenceEqual(Environment))
            throw new AuthoringWorkspaceException("BUILD_ENVIRONMENT_CHANGED: Child and parent inherited environments differ.");
        return request;
    }
}
internal sealed record AuthoringChildResult(int Version, string Id, AuthoringOperationKind Kind,
    string OwnedRoot, AuthoringOperationResult? Result, AuthoringSnapshot? Snapshot, BuildInputTree? SelectedHome,
    BuildInputTree? ManifestIdentity, string? ReceiptHash, IReadOnlyList<AuthoringBuildEnvironmentIdentity> Environment,
    string WorkspaceRootIdentity, string? Error);

[JsonSerializable(typeof(AuthoringChildRequest))]
[JsonSerializable(typeof(AuthoringChildResult))]
[JsonSerializable(typeof(AuthoringOperationProgress))]
[JsonSerializable(typeof(AuthoringChildExit))]
[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow)]
internal partial class AuthoringOperationJsonContext : JsonSerializerContext;

/// Private headless authoring protocol. Results use an owned file; stdout and stderr are diagnostics only.
public static class AuthoringOperationChild
{
    public const string Switch = "--authoring-operation";
    public static int Run(string requestPath) => Run(requestPath, null);

    internal static int Run(string requestPath, OpenTapHomeBootstrapper? bootstrapper)
    {
        var request = JsonSerializer.Deserialize(File.ReadAllBytes(requestPath), AuthoringOperationJsonContext.Default.AuthoringChildRequest)
            ?? throw new InvalidDataException("Empty operation request.");
        if (request.Version != 1 || !Guid.TryParseExact(request.Id, "N", out _)
            || string.IsNullOrWhiteSpace(request.WorkspaceRootIdentity)
            || Path.GetFullPath(requestPath) != Path.Combine(Path.GetFullPath(request.OwnedRoot), "request.json"))
        {
            throw new InvalidDataException("Unsupported operation request or ownership.");
        }

        using var operationCancellation = new AuthoringOperationCancellation(request.OwnedRoot);
        var cancellationToken = operationCancellation.Token;
        AuthoringChildResult response;
        BuildInputTree? selectedHome = null;
        BuildInputTree? manifestIdentity = null;
        var observedRootIdentity = string.Empty;
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            using var workspaceLease = AuthoringWorkspaceLease.Open(request.WorkspaceRoot, request.WorkspaceRootIdentity);
            observedRootIdentity = workspaceLease.RootIdentity;
            if (request.Kind == AuthoringOperationKind.ImportWorkspace)
            {
                Stage("Importing workspace and test programs");
                var draft = AuthoringSourceWorkspaceLoader.LoadForEditing(request.WorkspaceRoot, request.ImportHomeOverride);
                var imported = new AuthoringOperationResult(request.ResolveSelectedHome(), null, null) { ImportedWorkspace = AuthoringImportSnapshot.Capture(draft) };
                workspaceLease.Revalidate();
                return WriteResult(new(1, request.Id, request.Kind, request.OwnedRoot, imported, null, null, null,
                    null, [], observedRootIdentity, null));
            }

            manifestIdentity = AuthoringBuildService.CaptureTree(request.WorkspaceRoot, "workspace", false,
                path => Path.GetFileName(path) == AuthoringWorkspaceLoader.ManifestFileName,
                expectedRootIdentity: observedRootIdentity, retainedRoot: workspaceLease.Root);
            Stage("Prepare authoring environment");
            var workspace = AuthoringWorkspaceLoader.Load(workspaceLease);
            var selectedRoot = request.ResolveSelectedHome();
            var originalHome = AuthoringBuildService.CaptureTree(selectedRoot, "operation-home", true);
            selectedHome = originalHome with { Materialize = false, Files = originalHome.Files.Select(file => file with { Bytes = [] }).ToArray() };
            var isolatedHome = Path.Combine(request.OwnedRoot, "home");
            _ = Directory.CreateDirectory(isolatedHome);
            foreach (var file in originalHome.Files)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var destination = Path.Combine(isolatedHome, file.RelativePath);
                AuthoringBuildService.EnsureContained(isolatedHome, destination);
                _ = Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
                AuthoringBuildService.Materialize(file, destination);
            }
            var importPath = Path.Combine(request.OwnedRoot, "import.TapPackage");
            AuthoringArchiveSnapshot? importSnapshot = null;
            if (request.OfflinePackageSha256 is not null)
            {
                if (request.Kind != AuthoringOperationKind.Bootstrap || request.OfflinePackageLength is null
                    || request.OfflinePackageExpandedBytes is null || request.OfflinePackageEntries is null)
                    throw new InvalidDataException("Offline import identity differs from captured request.");
                importSnapshot = AuthoringPackageImport.OpenArchiveSnapshot(importPath,
                    request.OfflinePackageSha256, request.OfflinePackageLength.Value,
                    request.OfflinePackageExpandedBytes.Value, request.OfflinePackageEntries.Value,
                    cancellationToken);
            }

            var home = (bootstrapper ?? new OpenTapHomeBootstrapper()).BootstrapOwned(workspace, new BootstrapOptions
            {
                HomeDirectory = isolatedHome,
                Offline = request.Offline,
                PackageRepositoryUrl = request.PackageRepositoryUrl,
                Progress = Stage,
                OfflinePackagePath = request.OfflinePackageSha256 is null ? null : importPath,
                OfflinePackageSnapshot = importSnapshot,
                CancellationToken = cancellationToken
            });
            AuthoringOperationResult result;
            AuthoringSnapshot? snapshot = null;
            string? receiptHash = null;
            if (request.Kind == AuthoringOperationKind.Pack)
            {
                Stage("Capture saved bytes");
                var captured = AuthoringBuildService.CaptureSaved(workspace,
                    new PackOptions { Home = home, Offline = request.Offline, Progress = Stage }, workspaceLease);
                var capturedWithoutSelectedHome = captured;
                captured = new AuthoringBuildRequest(captured.WorkspaceRoot, captured.Options,
                    captured.Trees.Append(selectedHome).ToArray(), captured.EnvironmentValues, workspaceLease);
                capturedWithoutSelectedHome.ReleaseWorkspaceLease();
                // Parent owns this tree and is responsible for disposal after the child exits.
                Stage("Compile, validate, check compatibility and package");
                var prepared = AuthoringBuildService.PrepareOwned(captured, Path.Combine(request.OwnedRoot, "prepared"));
                snapshot = AuthoringSnapshot.From(captured);
                receiptHash = prepared.ReceiptSha256;
                result = new(selectedRoot, null, prepared.Result);
            }
            else if (request.Kind == AuthoringOperationKind.Validate)
            {
                Stage("Validate saved plans");
                AuthoringSourceExportGuard.EnsureCurrent(workspace);
                var report = PlanContractValidator.Validate(workspace.TapPlanPaths,
                    new PlanContractOptions
                    {
                        Strict = true,
                        EnablePhysicalExecution = false,
                        Settings = new AppSettings { UseMockVisa = true, OpenTapPluginDirectories = [home.Root] },
                        TrustConfiguredPluginDirectories = true
                    });
                result = new(selectedRoot, report, null);
            }
            else
            {
                result = request.Kind == AuthoringOperationKind.Bootstrap
                    ? new(selectedRoot, null, null)
                    : throw new InvalidDataException("Unknown operation kind.");
            }

            workspaceLease.Revalidate();
            response = new(1, request.Id, request.Kind, request.OwnedRoot, result, snapshot, selectedHome,
                manifestIdentity, receiptHash, AuthoringBuildService.EnvironmentIdentity(AuthoringBuildService.CaptureEnvironment()),
                observedRootIdentity, null);
        }
        catch (Exception error)
        {
            Console.Error.WriteLine(error);
            response = new(1, request.Id, request.Kind, request.OwnedRoot, null, null, null, null, null, [],
                observedRootIdentity, error.Message);
        }
        return WriteResult(response);

        int WriteResult(AuthoringChildResult value)
        {
            using var resultFile = File.Create(Path.Combine(request.OwnedRoot, "result.json"));
            JsonSerializer.Serialize(resultFile, value, AuthoringOperationJsonContext.Default.AuthoringChildResult);
            return value.Error is null ? 0 : 1;
        }

        void Stage(string stage)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var path = Path.Combine(request.OwnedRoot, "progress.json");
            PublishProgress(path, JsonSerializer.SerializeToUtf8Bytes(new AuthoringOperationProgress(stage), AuthoringOperationJsonContext.Default.AuthoringOperationProgress));
        }
    }

    internal static void PublishProgress(string path, byte[] record)
    {
        var temporary = path + ".tmp";
        File.WriteAllBytes(temporary, record);
        // The protocol has one publisher. ReplaceFile supports replacing an open
        // destination whose readers share deletion; MoveFileEx overwrite does not.
        if (File.Exists(path)) File.Replace(temporary, path, null);
        else File.Move(temporary, path);
    }
}

internal sealed class AuthoringOperationCancellation : IDisposable
{
    internal const string FileName = "operation-cancel";
    internal const string AcknowledgedFileName = "operation-cancelled";
    private readonly CancellationTokenSource cancellation = new();
    private readonly CancellationTokenSource monitoring = new();
    private readonly Task watcher;

    internal AuthoringOperationCancellation(string ownedRoot)
    {
        var path = Path.Combine(ownedRoot, FileName);
        watcher = Task.Run(async () =>
        {
            try
            {
                while (!monitoring.IsCancellationRequested)
                {
                    if (File.Exists(path))
                    {
                        cancellation.Cancel();
                        try { File.WriteAllText(Path.Combine(ownedRoot, AcknowledgedFileName), ""); }
                        catch (DirectoryNotFoundException) { }
                        catch (IOException) { }
                        catch (UnauthorizedAccessException) { }
                        return;
                    }
                    await Task.Delay(10, monitoring.Token).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException) when (monitoring.IsCancellationRequested) { }
        });
    }

    internal CancellationToken Token => cancellation.Token;

    internal static void Signal(string ownedRoot)
    {
        var path = Path.Combine(ownedRoot, FileName);
        try
        {
            using var signal = new FileStream(path, FileMode.OpenOrCreate, FileAccess.Write,
                FileShare.Read | FileShare.Delete);
        }
        catch (DirectoryNotFoundException) { }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    public void Dispose()
    {
        monitoring.Cancel();
        try { watcher.GetAwaiter().GetResult(); }
        catch (OperationCanceledException) { }
        monitoring.Dispose();
        cancellation.Dispose();
    }
}
