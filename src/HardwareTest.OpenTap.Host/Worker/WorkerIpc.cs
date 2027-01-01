using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using HardwareTest.Core.Settings;
using HardwareTest.OpenTap.Plugins.Basic;
using StreamJsonRpc;

namespace HardwareTest.OpenTap.Host.Worker;

/// Worker method names and source-generated payload serialization.
public static class WorkerProtocol
{
    // Both ends must preserve the optional station I/O timeout through Init and ApplySettings
    // and carry fresh saved slot overrides on explicit plan loads and the trace setting on each run.
    public const int SchemaVersion = 15;
    internal const long MaxWatchdogTicks = (uint.MaxValue - 1L) * TimeSpan.TicksPerMillisecond;

    public const string Init = "init";
    public const string ApplySettings = "applySettings";
    public const string Ping = "ping";
    public const string GetSnapshot = "getSnapshot";
    public const string Shutdown = "shutdown";
    public const string LoadPlan = "loadPlan";
    public const string LoadSample = "loadSample";
    public const string LoadBoardDemo = "loadBoardDemo";
    public const string LoadSweepDemo = "loadSweepDemo";
    public const string LoadTimingDemo = "loadTimingDemo";
    public const string LoadEnvelopeSweepDemo = "loadEnvelopeSweepDemo";
    public const string LoadStationHealthDemo = "loadStationHealthDemo";
    public const string LoadPlanShape = "loadPlanShape";
    public const string TrySetStepEnabled = "trySetStepEnabled";
    public const string TryGetStepConditionSummary = "tryGetStepConditionSummary";
    public const string VerifyRunSelection = "verifyRunSelection";
    public const string Run = "run";
    public const string QueryStationIdentity = "queryStationIdentity";
    public const string RunSelection = "runSelection";
    public const string PrepareRun = "prepareRun";
    public const string Pause = "pause";
    public const string Resume = "resume";
    public const string Abort = "abort";
    public const string GetRunAttemptState = "getRunAttemptState";
    public const string ApplyStationAndDut = "applyStationAndDut";
    public const string TrySetAcquireSettings = "trySetAcquireSettings";
    public const string TrySetMeanGteThreshold = "trySetMeanGteThreshold";
    public const string TryBindSlotResource = "tryBindSlotResource";
    public const string EnumerateParameters = "enumerateParameters";
    public const string TryGetParameter = "tryGetParameter";
    public const string TrySetParameter = "trySetParameter";
    public const string ListPluginDirectories = "listPluginDirectories";
    public const string ListInstalledPackages = "listInstalledPackages";
    public const string ListDiscoveredDeviceAddresses = "listDiscoveredDeviceAddresses";
    public const string Progress = "progress";
    internal const string ArmStopWatchdog = "armStopWatchdog";

    public static SystemTextJsonFormatter CreateFormatter()
    {
        var formatter = new SystemTextJsonFormatter();
        formatter.JsonSerializerOptions.TypeInfoResolverChain.Insert(0, WorkerJsonContext.Default);
        return formatter;
    }

    public static JsonElement SerializePayload<T>(T value, JsonTypeInfo<T> typeInfo)
        => JsonSerializer.SerializeToElement(value, typeInfo);

    public static T? ReadPayload<T>(WorkerEnvelope envelope, JsonTypeInfo<T> typeInfo)
    {
        if (envelope.Payload is not { } payload
            || payload.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null)
        {
            return default;
        }

        return payload.Deserialize(typeInfo);
    }
}

public sealed class WorkerEnvelope
{
    public long Id { get; set; }
    public string? RunAttempt { get; set; }
    public long? WatchdogAdmission { get; set; }
    public long? WatchdogTicks { get; set; }
    public string Method { get; set; } = string.Empty;
    public bool Ok { get; set; } = true;
    public string? Error { get; set; }
    public JsonElement? Payload { get; set; }
}

public sealed class WorkerSettingsApplyResult
{
    public bool Applied { get; set; }
    public bool EffectiveUseMockVisa { get; set; }
    public string? Reason { get; set; }
    public WorkerSnapshot? Snapshot { get; set; }
}
public sealed class WorkerSnapshot
{
    public Guid? PlanLoadId { get; set; }
    public bool ReferenceAcquisition { get; set; }
    public int? IsolatedWatchdogVersion { get; set; }
    public bool? EffectiveUseMockVisa { get; set; }
    public string? EffectiveNativeGpibSimulationScenario { get; set; }
    public string? EffectiveNativeGpibSimulationDigest { get; set; }
    public bool? EffectiveNativeGpibInterfaceClear { get; set; }
    public string? MachinePolicyDigest { get; set; }
    public long? MachinePolicyGeneration { get; set; }
    public string? MachineStationId { get; set; }
    public string? LoadedPlanPath { get; set; }
    public string? LoadedPlanName { get; set; }
    public OpenTapProgramArtifactIdentity? LoadedProgramArtifactIdentity { get; set; }
    public List<OpenTapStepNode> StepTree { get; set; } = [];
    public List<OpenTapInstrumentSlot> InstrumentSlots { get; set; } = [];
    public bool IsExecuting { get; set; }
    public bool IsAwaitingOperator { get; set; }
    public string? OperatorPromptMessage { get; set; }
    public OperatorInteractionRequest? PendingInteraction { get; set; }
    /// Set only on a Resume response. Captured under the control lock before this snapshot.
    public bool? OperatorResponseAccepted { get; set; }

    public static WorkerSnapshot Capture(OpenTapSession session)
        => new()
        {
            PlanLoadId = session.PlanLoadId,
            ReferenceAcquisition = session.ReferenceAcquisition,
            LoadedPlanPath = session.LoadedPlanPath,
            LoadedPlanName = session.LoadedPlanName,
            LoadedProgramArtifactIdentity = session.LoadedProgramArtifactIdentity,
            StepTree = CloneTree(session.StepTree),
            InstrumentSlots = [.. session.InstrumentSlots.Select(CloneSlot)],
            IsExecuting = session.IsExecuting,
            IsAwaitingOperator = session.IsAwaitingOperator,
            OperatorPromptMessage = session.OperatorPromptMessage,
            PendingInteraction = session.PendingInteraction,
        };

    private static List<OpenTapStepNode> CloneTree(IReadOnlyList<OpenTapStepNode> nodes)
        => [.. nodes.Select(CloneNode)];

    private static OpenTapStepNode CloneNode(OpenTapStepNode node)
        => new()
        {
            Id = node.Id,
            Name = node.Name,
            Path = node.Path,
            Enabled = node.Enabled,
            AuthoredEnabled = node.AuthoredEnabled,
            Guard = node.Guard,
            IsSafeShutdown = node.IsSafeShutdown,
            Verdict = node.Verdict,
            StatusText = node.StatusText,
            KeyValue = node.KeyValue,
            IsStage = node.IsStage,
            MeasurementSettings = node.MeasurementSettings,
            RequiresFullPath = node.RequiresFullPath,
            Children = CloneTree(node.Children),
        };

    private static OpenTapInstrumentSlot CloneSlot(OpenTapInstrumentSlot slot)
        => new()
        {
            Name = slot.Name,
            TypeName = slot.TypeName,
            RoleHint = slot.RoleHint,
            ResourceName = slot.ResourceName,
            ProjectedOverride = slot.ProjectedOverride,
            ConfigurationIssue = slot.ConfigurationIssue,
            StationIssueStepIds = slot.StationIssueStepIds?.ToArray(),
            ConfigurationWarning = slot.ConfigurationWarning,
            SupportsIdentityQuery = slot.SupportsIdentityQuery,
            StationSerialSlot = slot.StationSerialSlot,
        };
}

public sealed class WorkerInitRequest
{
    [System.Text.Json.Serialization.JsonRequired]
    public int ProtocolVersion { get; set; } = WorkerProtocol.SchemaVersion;
    public AppSettings Settings { get; set; } = new();
    public string? MachinePolicyIdentity { get; set; }
    public string? MachinePolicyDigest { get; set; }
    public long? MachinePolicyGeneration { get; set; }
    public string? MachineStationId { get; set; }
}

// Existing path, fixture and empty built-in load requests remain valid. Only
// explicit loads carry fresh saved overrides, never idle reads or run controls.
public sealed class WorkerPlanLoadRequest
{
    public string? Path { get; init; }
    public string? FixtureFileName { get; init; }
    public List<PlanSlotOverride>? PlanSlotOverrides { get; init; }
}

public sealed class WorkerPathRequest
{
    public string Path { get; set; } = string.Empty;
}

public sealed class WorkerFixtureRequest
{
    public string FixtureFileName { get; set; } = string.Empty;
}

public sealed class WorkerRunRequest
{
    public StationIdentityTarget? IdentityTarget { get; set; }
    public OpenTapRunAdmission? Admission { get; set; }
    public string? RunId { get; set; }
    /// The saved setting when this run starts. Init keeps its value for as long as the Worker lives.
    public bool? TraceInstrumentIo { get; set; }
    public WorkerRunPermit? Permit { get; set; }
}

public sealed class WorkerRunSelectionRequest
{
    public OpenTapRunAdmission? Admission { get; set; }
    public string? StepPath { get; set; }
    public string[]? StepPaths { get; set; }
    public bool IncludeCleanup { get; set; } = true;
    public string? RunId { get; set; }
    public bool? TraceInstrumentIo { get; set; }
    public WorkerRunPermit? Permit { get; set; }
}

public sealed class WorkerPrepareRunRequest
{
    public WorkerRunPermit? ControlPermit { get; set; }
    public string RunId { get; set; } = string.Empty;
    public string? StepPath { get; set; }
    public string[]? StepPaths { get; set; }
    public bool IncludeCleanup { get; set; } = true;
}

public sealed class WorkerPrepareRunResult
{
    public bool Accepted { get; set; }
    public string? Error { get; set; }
    public bool Required { get; set; }
    public WorkerRunChallenge? Challenge { get; set; }
}

public sealed class WorkerRunChallenge
{
    public string SessionGeneration { get; set; } = string.Empty;
    public string RunId { get; set; } = string.Empty;
    public string Intent { get; set; } = string.Empty;
    public string Nonce { get; set; } = string.Empty;
    public long IssuedAtUnixMilliseconds { get; set; }
    public long ExpiresAtUnixMilliseconds { get; set; }
    public string StationId { get; set; } = string.Empty;
    public string PolicyDigest { get; set; } = string.Empty;
    public string BindingDigest { get; set; } = string.Empty;

    internal byte[] CanonicalBytes() => System.Text.Encoding.UTF8.GetBytes(string.Join("\n",
        SessionGeneration, RunId, Intent, Nonce,
        IssuedAtUnixMilliseconds.ToString(System.Globalization.CultureInfo.InvariantCulture),
        ExpiresAtUnixMilliseconds.ToString(System.Globalization.CultureInfo.InvariantCulture),
        StationId, PolicyDigest, BindingDigest));
}

public sealed class WorkerRunPermit
{
    public WorkerRunChallenge Challenge { get; set; } = new();
    public string SignerId { get; set; } = string.Empty;
    public byte[] Signature { get; set; } = [];
}

public sealed class WorkerResumeRequest
{
    public bool TransportOnly { get; set; }
    public OperatorInteractionResponse? Response { get; set; }
}

public sealed class WorkerAbortRequest
{
    public long? WatchdogArmedAt { get; set; }
    public bool SafetyStop { get; set; }
}

public sealed class WorkerStationDutRequest
{
    public Dictionary<string, string> SlotToResource { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public string Serial { get; set; } = string.Empty;
    public string? PartNumber { get; set; }
    public string? Revision { get; set; }
    public string Family { get; set; } = "generic";
    public string? OperatorName { get; set; }
    public Dictionary<string, JsonElement> SessionFields { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public bool ReferenceAcceptancePrepared { get; set; }
    public bool ReferenceAcquisition { get; set; }
}

public sealed class WorkerSetEnabledRequest
{
    public string StepPath { get; set; } = string.Empty;
    public bool Enabled { get; set; }
}

public sealed class WorkerAcquireSettingsRequest
{
    public string StepPath { get; set; } = string.Empty;
    public int? SampleCount { get; set; }
    public int? IntervalMs { get; set; }
}

public sealed class WorkerMeanGteRequest
{
    public string StepPath { get; set; } = string.Empty;
    public double Threshold { get; set; }
}

public sealed class WorkerBindSlotRequest
{
    public string SlotName { get; set; } = string.Empty;
    public string Resource { get; set; } = string.Empty;
}

public sealed class WorkerEnumerateParametersRequest
{
    public OpenTapParameterScope Scope { get; set; }
    public string? StepPath { get; set; }
    public bool IncludeReadOnly { get; set; }
    public OpenTapParameterListing Listing { get; set; } = OpenTapParameterListing.StationOverrides;
}

public sealed class WorkerMemberKeyRequest
{
    public string MemberKey { get; set; } = string.Empty;
    public string? Value { get; set; }
}

public sealed class WorkerBoolResult
{
    public bool Ok { get; set; }
    public string? Value { get; set; }
    public WorkerSnapshot? Snapshot { get; set; }
}

public sealed class WorkerRunResult
{
    public OpenTapRunSummary Summary { get; set; } = new()
    {
        RunId = string.Empty,
        PlanName = string.Empty,
        Result = Core.Runs.RunResult.Cancelled,
    };

    public WorkerSnapshot Snapshot { get; set; } = new();
}

public sealed class WorkerParameterListResult
{
    public List<OpenTapParameterInfo> Items { get; set; } = [];
}

public sealed class WorkerPluginDirectoryListResult
{
    public List<OpenTapPluginDirectoryInfo> Items { get; set; } = [];
}

public sealed class WorkerPackageListResult
{
    public List<OpenTapPackageInfo> Items { get; set; } = [];
}

public sealed class WorkerDiscoveredAddressListResult
{
    public List<OpenTapDiscoveredAddress> Items { get; set; } = [];
}
