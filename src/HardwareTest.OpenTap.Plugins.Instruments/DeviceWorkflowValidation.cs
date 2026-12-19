using InstrumentComponents.Drivers;
using InstrumentComponents.Scpi;
using InstrumentComponents.Workflows;

namespace HardwareTest.OpenTap.Plugins.Instruments;

public abstract partial class DeviceWorkflowStep
{
    protected abstract void ValidatePlan(WorkflowOptions options);
    public IReadOnlyList<string> RequiredOperations => this switch
    {
        DeviceScalarSeriesStep scalar => new[] { scalar.Operation },
        DeviceDcPollingStep => DeviceWorkflowOperations.DcPolling,
        DeviceScopeCaptureStep => DeviceWorkflowOperations.ScopeCapture,
        DeviceZeroSpanStep => DeviceWorkflowOperations.ZeroSpan,
        _ => throw new InvalidOperationException("Unknown composite step."),
    };

    [System.ComponentModel.Browsable(false), System.Xml.Serialization.XmlIgnore]
    public int? MaximumHardwareOperations => this switch
    {
        DeviceScalarSeriesStep scalar => scalar.Count,
        DeviceDcPollingStep polling => checked(polling.Count + 2),
        DeviceScopeCaptureStep scope => checked(Channels(scope.CaptureChannels).Length + 2),
        DeviceZeroSpanStep zeroSpan => checked(zeroSpan.MaximumReadinessQueries + 7),
        _ => null,
    };

    /// <summary>Passive configured-step validation. Does not open a transport, resolve
    /// physical facts or replace actual opened recipe admission.</summary>
    public string? ValidationIssue(DeviceBinding? knownBinding = null, bool allowUnresolvedConfiguration = false)
    {
        try
        {
            var options = Options(); ValidatePlan(options);
            var binding = Instrument.IsConnected ? Instrument.EffectiveBinding : knownBinding ?? Instrument.Binding;
            if (string.IsNullOrWhiteSpace(binding.DriverId))
                return allowUnresolvedConfiguration ? null : "Choose a configured device model before running.";
            var model = DeviceDriverCatalog.Find(binding.DriverId);
            var configured = allowUnresolvedConfiguration ? DeviceDriverCatalog.InspectConfiguredOperations(binding) : DeviceDriverCatalog.AvailableOperations(binding);
            foreach (var operation in RequiredOperations)
            {
                if (!model.Operations.Contains(operation, StringComparer.Ordinal)) return $"{model.DisplayName} does not advertise {operation}.";
                var awaitingAuthority = allowUnresolvedConfiguration && binding.UngatedZeroSpanNormalModeConfirmed is null
                    && operation is "SpectrumAnalyzerCaptureTimeTrace" or "SpectrumAnalyzerFetchCompletedTimeTrace";
                if (configured is not null && !configured.Contains(operation, StringComparer.Ordinal) && !awaitingAuthority)
                    return $"Configured inventory or authority does not advertise {operation}.";
            }
            if (this is DeviceScalarSeriesStep scalar)
            {
                if (configured is not null) DeviceDriverCatalog.ValidateRequest(binding, DeviceOperationRequests.Create(scalar.Operation, scalar.Arguments));
            }
            if (this is DeviceScopeCaptureStep scope) DeviceDriverCatalog.ValidateScopeChannels(binding, scope.CreatePlan(options));
            return null;
        }
        catch (Exception failure) when (failure is ArgumentException or FormatException or OverflowException or InvalidOperationException or WorkflowException or DriverException)
        { return failure.Message; }
    }
    public string? ConfiguredTransportIssue(MessageCapabilities? capabilities, bool managedTextKnown = false, DeviceBinding? configuredBinding = null)
    {
        if (Instrument is null || (capabilities is null && !managedTextKnown)) return null;
        var binding = Instrument.IsConnected ? Instrument.EffectiveBinding : configuredBinding ?? Instrument.Binding;
        var available = capabilities is null ? DeviceDriverCatalog.ManagedTextOperations(binding) : DeviceDriverCatalog.TransportOperations(binding, capabilities);
        var missing = RequiredOperations.Except(available ?? RequiredOperations, StringComparer.Ordinal).ToArray();
        return missing.Length == 0 ? null : "Configured transport cannot admit this composite before opening: " + string.Join(", ", missing);
    }
}
public sealed partial class DeviceScalarSeriesStep
{
    private ScalarSeriesPlan CreatePlan(WorkflowOptions options) => new(DeviceOperationRequests.Create(Operation, Arguments), Unit, Count, TimeSpan.FromMilliseconds(DelayAfterCompletionMilliseconds), options);
    protected override void ValidatePlan(WorkflowOptions options) => _ = CreatePlan(options);
}
public sealed partial class DeviceDcPollingStep
{
    private DcPollingPlan CreatePlan(WorkflowOptions options) => new(Count, TimeSpan.FromMilliseconds(DelayAfterCompletionMilliseconds), ExclusiveControlConfirmed, ZeroTriggerDelayAuthorized, options);
    protected override void ValidatePlan(WorkflowOptions options) => _ = CreatePlan(options);
}
public sealed partial class DeviceScopeCaptureStep
{
    internal ScopeCapturePlan CreatePlan(WorkflowOptions options) => new(Channels(CaptureChannels), Channels(HostDeclaredAvailableChannels), options, MaximumTotalVoltageValues, RequiredRepresentation, HostDeclaredRepresentation);
    protected override void ValidatePlan(WorkflowOptions options) => _ = CreatePlan(options);
}
public sealed partial class DeviceZeroSpanStep
{
    private ZeroSpanPlan CreatePlan(WorkflowOptions options) => new(CarrierHz, InputOhms, AmplitudeUnit, ReferenceLevel, SweepSeconds,
        TimeSpan.FromMilliseconds(ReadinessPollIntervalMilliseconds), UngatedNormalModeConfirmed, options,
        HostDeclaredDbmCalibrationImpedanceOhms, sweepTimeToleranceSeconds: SweepTimeToleranceSeconds, maxReadinessQueries: MaximumReadinessQueries);
    protected override void ValidatePlan(WorkflowOptions options) => _ = CreatePlan(options);
}
