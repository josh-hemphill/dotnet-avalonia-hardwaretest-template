using System.ComponentModel;
using HardwareTest.OpenTap.Plugins.Basic;

namespace HardwareTest.OpenTap.Host;

/// Plan load and step-tree surface — used by Inspect and the Run board program loader.
public interface IOpenTapPlanSession
{
    string? LoadedPlanPath { get; }
    string? LoadedPlanName { get; }
    OpenTapProgramArtifactIdentity? LoadedProgramArtifactIdentity { get; }
    string? LoadedPlanSha256 => LoadedProgramArtifactIdentity?.PlanSha256;
    string? LoadedProgramSidecarSha256 => LoadedProgramArtifactIdentity?.ProgramSidecarSha256;
    IReadOnlyList<OpenTapStepNode> StepTree { get; }

    Task LoadPlanAsync(string tapPlanPath, CancellationToken cancellationToken = default);
    Task LoadSampleProgramAsync(CancellationToken cancellationToken = default);
    Task LoadBoardDemoProgramAsync(CancellationToken cancellationToken = default);
    Task LoadSweepDemoProgramAsync(CancellationToken cancellationToken = default);
    Task LoadTimingDemoProgramAsync(CancellationToken cancellationToken = default);
    Task LoadEnvelopeSweepDemoProgramAsync(CancellationToken cancellationToken = default);
    Task LoadStationHealthDemoProgramAsync(CancellationToken cancellationToken = default);

    bool TrySetStepEnabled(string stepPath, bool enabled);
    bool TryGetStepConditionSummary(string stepPath, out string? summary);
}

/// Run / pause / interaction surface — used by chrome Safety Stop and the Run execution pipeline.
/// Named to avoid collision with Core <c>IRunControl</c> (VISA/engine pause-cancel).
public interface IOpenTapRunSession : INotifyPropertyChanged
{
    /// True while <see cref="RunAsync"/> / RunSelectionAsync holds the single-flight gate.
    bool IsExecuting { get; }
    bool IsAwaitingOperator { get; }
    string? OperatorPromptMessage { get; }
    OperatorInteractionRequest? PendingInteraction { get; }

    Task<OpenTapRunSummary> RunAsync(
        IProgress<OpenTapProgress>? progress = null,
        CancellationToken cancellationToken = default,
        string? runId = null);
    Task<OpenTapRunSummary> RunSelectionAsync(
        string stepPath,
        IProgress<OpenTapProgress>? progress = null,
        CancellationToken cancellationToken = default,
        string? runId = null,
        bool includeCleanup = true);
    Task<OpenTapRunSummary> RunSelectionAsync(
        IReadOnlyList<string> stepPaths,
        IProgress<OpenTapProgress>? progress = null,
        CancellationToken cancellationToken = default,
        string? runId = null)
        => throw new NotSupportedException("This session does not support diagnostic lists.");
    void Pause();
    void Resume(OperatorInteractionResponse? response = null);
    Task<bool> SubmitOperatorResponseAsync(OperatorInteractionResponse response)
    {
        Resume(response);
        return Task.FromResult(PendingInteraction?.Id != response.RequestId);
    }
    void ResumeTransport()
    {
        if (!IsAwaitingOperator) Resume();
    }
    /// Owns the station interlock callback through completion of an admitted run stop.
    bool OwnsSafetyStopCallback => false;
    /// Requests an active transport stop or cancels local preparation before admission.
    void StopRun(Action cancelPreparation) => Abort(safetyStop: true);
    void Abort(bool safetyStop = false);
}

/// Station slots, DUT bind, and parameter/mixin bridge — used by Station Overrides and Run binding.
public interface IOpenTapStationSession
{
    IReadOnlyList<OpenTapInstrumentSlot> InstrumentSlots { get; }

    Task ApplyStationAndDutAsync(StationProfile station, DutIdentity dut, CancellationToken cancellationToken = default);

    /// Sample adapter — prefer <see cref="TrySetParameter"/> / TypeData bridge for new code.
    bool TrySetAcquireSettings(string stepPath, int? sampleCount, int? intervalMs);
    /// Sample adapter — prefer <see cref="TrySetParameter"/> / TypeData bridge for new code.
    bool TrySetMeanGteThreshold(string stepPath, double threshold);
    bool TryBindSlotResource(string slotName, string resource);

    IReadOnlyList<OpenTapParameterInfo> EnumerateParameters(
        OpenTapParameterScope scope,
        string? stepPath = null,
        bool includeReadOnly = false,
        OpenTapParameterListing listing = OpenTapParameterListing.StationOverrides);
    bool TryGetParameter(string memberKey, out string? value);
    bool TrySetParameter(string memberKey, string value);

    Task<IReadOnlyList<OpenTapParameterInfo>> EnumerateParametersAsync(OpenTapParameterScope scope, string? stepPath,
        bool includeReadOnly, OpenTapParameterListing listing, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult(EnumerateParameters(scope, stepPath, includeReadOnly, listing));
    }

    Task<bool> TrySetParameterAsync(string memberKey, string value, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult(TrySetParameter(memberKey, value));
    }
}

/// Packages, plugin dirs, and OpenTAP device discovery — used by Settings and Instruments.
public interface IOpenTapHostCatalog
{
    IReadOnlyList<OpenTapPluginDirectoryInfo> ListPluginDirectories();
    IReadOnlyList<OpenTapPackageInfo> ListInstalledPackages();
    IReadOnlyList<OpenTapDiscoveredAddress> ListDiscoveredDeviceAddresses();
}

/// Aggregating OpenTAP session façade (plan + run + station + catalog).
/// Prefer injecting a focused surface (<see cref="IOpenTapPlanSession"/>, <see cref="IOpenTapRunSession"/>,
/// <see cref="IOpenTapStationSession"/>, or <see cref="IOpenTapHostCatalog"/>) from Feature ViewModels.
/// Kept for Phase 8 contract suites and Composition until OpenTAP Phase K no longer needs the aggregate.
public interface IOpenTapSession :
    IOpenTapPlanSession,
    IOpenTapRunSession,
    IOpenTapStationSession,
    IOpenTapHostCatalog
{
}
