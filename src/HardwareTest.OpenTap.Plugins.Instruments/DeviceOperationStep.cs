using System.ComponentModel;
using System.Xml.Serialization;
using HardwareTest.Core.Runs;
using HardwareTest.FormulaEngine;
using InstrumentComponents.Drivers.Catalog;
using OpenTap;

namespace HardwareTest.OpenTap.Plugins.Instruments;

[Display("Device operation", Groups: ["HardwareTest", "Instrument Components"], Description: "Executes an explicitly advertised operation on a shared registered device.")]
public sealed partial class DeviceOperationStep : TestStep, IFormatName, IRegisteredDeviceOperationStep
{
    [Display("Instrument", Order: 1)]
    public RegisteredInstrument Instrument { get; set; } = null!;
    [Display("Operation", Order: 2)]
    public string Operation { get; set; } = nameof(CatalogOperation.DmmMeasureVoltageDc);
    [Display("Publication policy", Group: "Results", Description: "Independent of execution policy. Missing saved values retain the established legacy projections.")]
    public InstrumentComponents.OpenTap.CatalogPublicationPolicy PublicationPolicy { get; set; } = InstrumentComponents.OpenTap.CatalogPublicationPolicy.LegacyCompatibleV1;
    [Display("Arguments", Order: 3, Description: "One name=value per line. See the operation's guidance for omitted arguments.")]
    public string Arguments { get; set; } = string.Empty;
    [MetaData(Name = "HardwareTestChannel", Group = "HardwareTest")]
    [Display("Result channel", Order: 4)]
    public string Channel { get; set; } = "measurement";

    [MetaData(Name = "HardwareTestLimitLow", Group = "HardwareTest")]
    [Display("Limit low", Group: "Criteria")]
    public double? LimitLow { get; set; }
    [MetaData(Name = "HardwareTestLimitHigh", Group = "HardwareTest")]
    [Display("Limit high", Group: "Criteria")]
    public double? LimitHigh { get; set; }
    [MetaData(Name = "HardwareTestMarkerLimitUnit", Group = "HardwareTest")]
    [Display("Marker limit unit", Group: "Criteria", Description: "For Marker Y, use dBm or dBV. Empty retains dBm for saved limits.")]
    public string MarkerLimitUnit { get; set; } = string.Empty;

    [Browsable(false), XmlIgnore, MetaData(Group = "HardwareTest")]
    public string HardwareTestEndpoint => Instrument?.EffectiveBinding.Address ?? string.Empty;
    [Browsable(false), XmlIgnore, MetaData(Group = "HardwareTest")]
    public string HardwareTestDriverId => Instrument?.EffectiveBinding.DriverId ?? string.Empty;

    [Browsable(false), XmlIgnore, MetaData(Group = "HardwareTest")]
    public string HardwareTestHostCommissioning => CommissioningKey.Reference(Instrument?.EffectiveBinding.Commissioning);

    public DeviceOperationStep()
    {
        Rules.Add(() => Instrument is not null, "Choose an instrument.", nameof(Instrument));
        Rules.Add(() => ValidationIssue(allowUnresolvedConfiguration: Instrument?.IsConnected != true) is null, () => ValidationIssue(allowUnresolvedConfiguration: Instrument?.IsConnected != true) ?? string.Empty, nameof(Arguments));
    }

    public string GetFormattedName() => $"{Name} @ {Instrument?.Name ?? "unbound"}";

    public string? ValidationIssue(DeviceBinding? configuredBinding = null, bool allowUnresolvedConfiguration = false)
    {
        try
        {
            if ((LimitLow is { } low && !double.IsFinite(low)) || (LimitHigh is { } high && !double.IsFinite(high)) || LimitLow > LimitHigh)
                return "Limits must be finite and low must not exceed high.";
            var request = DeviceOperationRequests.Create(Operation, Arguments);
            if (!string.IsNullOrEmpty(MarkerLimitUnit) && (request is not SpectrumAnalyzerMarkerYRequest || MarkerLimitUnit is not ("dBm" or "dBV")))
                return "Marker limit unit must be dBm or dBV and is only available for Marker Y.";
            var binding = Instrument?.IsConnected == true ? Instrument.EffectiveBinding : configuredBinding ?? Instrument?.Binding;
            if (request is SpectrumAnalyzerMarkerYRequest && MarkerLimitUnit == "dBV" && (LimitLow.HasValue || LimitHigh.HasValue)
                && DeviceDriverCatalog.IsHp3585ScalarCommissioning(binding?.DriverId, binding?.Commissioning))
            {
                return "HP 3585B scalar commissioning reports Marker Y in dBm. Use dBm bounds or confirm normal-mode trace commissioning.";
            }
            if (request is SpectrumAnalyzerFetchSpectrumRequest or SpectrumAnalyzerFetchTraceRequest or SpectrumAnalyzerCaptureTimeTraceRequest or SpectrumAnalyzerFetchCompletedTimeTraceRequest or OscilloscopeCaptureWaveformRequest or OscilloscopeCaptureVoltageTraceRequest && (LimitLow.HasValue || LimitHigh.HasValue))
                return "Use a separate analysis with limits in the reported dBm or dBV unit for unit-aware spectrum points.";
            if (Instrument?.EffectiveExecutionPolicy == DeviceExecutionPolicy.OwnedWorkflows
                && InstrumentComponents.Workflows.CatalogLifecycles.Role(request.Operation) is not
                    (InstrumentComponents.Workflows.CatalogLifecycleRole.Atomic or InstrumentComponents.Workflows.CatalogLifecycleRole.Configuration or InstrumentComponents.Workflows.CatalogLifecycleRole.ExplicitRetirement))
            {
                return $"{Operation} is session-managed. Use an owned composite step or explicit manual reservation. Existing separate-call plans require LegacySeparateCalls.";
            }

            var available = Instrument is null ? null : Instrument.IsConnected ? Instrument.AvailableOperations
                : allowUnresolvedConfiguration ? DeviceDriverCatalog.InspectConfiguredOperations(binding!) : DeviceDriverCatalog.AvailableOperations(binding!);
            if (Instrument is not null && available is not null && !available.Contains(Operation, StringComparer.Ordinal))
            {
                if (Instrument.IsConnected && DeviceDriverCatalog.AvailableOperations(binding!).Contains(Operation, StringComparer.Ordinal))
                    return $"{Operation} requires a commissioned station connector with capabilities beyond the active transport for '{Instrument.Name}'.";
                return $"{DeviceDriverCatalog.Find(binding!.DriverId).DisplayName} does not advertise {Operation} for this inventory. Choose another operation or confirm its inventory in Hardware.";
            }
            if (Instrument is not null && available is not null) DeviceDriverCatalog.ValidateRequest(binding!, request);
            else if (binding is { DriverId.Length: > 0 } && !DeviceDriverCatalog.Find(binding.DriverId).Operations.Contains(Operation, StringComparer.Ordinal))
                return $"The selected model envelope does not advertise {Operation}.";
            return null;
        }
        catch (Exception error) when (error is ArgumentException or FormatException or OverflowException or InstrumentComponents.Drivers.DriverException)
        { return error.Message; }
    }

    [Browsable(false), XmlIgnore]
    public IReadOnlyList<string> RequiredOperations => Array.AsReadOnly([Operation]);

    [Browsable(false), XmlIgnore]
    public int? MaximumHardwareOperations => 1;

    public string? ManagedTransportIssue() => ConfiguredTransportIssue(null, managedTextKnown: true);

    public string? ConfiguredTransportIssue(InstrumentComponents.Scpi.MessageCapabilities? capabilities, bool managedTextKnown = false, DeviceBinding? configuredBinding = null)
    {
        if (Instrument is null || (capabilities is null && !managedTextKnown)) return null;
        var binding = configuredBinding ?? (Instrument.IsConnected ? Instrument.EffectiveBinding : Instrument.Binding);
        var operations = capabilities is null ? DeviceDriverCatalog.ManagedTextOperations(binding)
            : DeviceDriverCatalog.TransportOperations(binding, capabilities);
        if (operations is null || operations.Contains(Operation, StringComparer.Ordinal)) return null;
        return capabilities is null
            ? $"{Operation} on '{Instrument.Name}' requires a commissioned station connector with capabilities beyond the built-in managed VISA text session."
            : $"{Operation} on '{Instrument.Name}' exceeds the configured native GPIB transport's capabilities or message bound.";
    }

    public override void Run()
    {
        RegisteredDevices.WaitForExecution?.Invoke();
        if (Instrument is null || ValidationIssue() is { })
            throw new InvalidOperationException(ValidationIssue() ?? "Choose an instrument before running.");
        var request = DeviceOperationRequests.Create(Operation, Arguments);
        using var stop = RegisteredDevices.LinkStepCancellation();
        var execution = Instrument.Execute(request, stop.Token, RegisteredDevices.AuthoredSlot(Id, Instrument));
        stop.Token.ThrowIfCancellationRequested();
        var publication = InstrumentComponents.OpenTap.CatalogResultPublisher.Publish(Results, execution, PublicationPolicy);
        var reply = publication.Reply;
        var isMarkerY = request is SpectrumAnalyzerMarkerYRequest;
        var hasLimits = LimitLow.HasValue || LimitHigh.HasValue;
        var expectedMarkerUnit = string.IsNullOrEmpty(MarkerLimitUnit) ? "dBm" : MarkerLimitUnit;
        var markerUnitMismatch = isMarkerY && hasLimits
            && reply is CatalogReply.Numeric { Value.Status: InstrumentComponents.Drivers.MeasurementStatus.Valid } marker
            && Symbol(marker.Value.Unit) != expectedMarkerUnit;
        var scalar = ScalarValue(reply);
        var failed = markerUnitMismatch || (hasLimits && !(scalar is { } value && SeriesStatistics.IsInBand(value, LimitLow, LimitHigh)));
        if (hasLimits && scalar is null)
            Log.Error("{0} does not return one value, so its limits cannot be checked. Clear the limits or choose a measurement.", Operation);
        if (markerUnitMismatch)
            Log.Warning("Marker Y unit does not match the {0} limits. The reading was retained without applying those bounds.", expectedMarkerUnit);
        if (publication.Disposition != InstrumentComponents.OpenTap.CatalogPublicationDisposition.LegacyProjectionRequired)
        {
            UpgradeVerdict(reply is CatalogReply.Numeric { Value.Status: not InstrumentComponents.Drivers.MeasurementStatus.Valid }
                || failed ? Verdict.Fail : Verdict.Pass);
            return;
        }
        switch (reply)
        {
            case CatalogReply.Numeric { Value.Status: not InstrumentComponents.Drivers.MeasurementStatus.Valid } overloaded:
                Results.Publish("MeasurementOutcome", ["Channel", "Status", "Unit", "Resource", "Driver", "Operation"],
                    Channel, overloaded.Value.Status.ToString(), Symbol(overloaded.Value.Unit), publication.Context.Binding?.Endpoint.Address ?? publication.Context.Presentation?.HostClaims.GetValueOrDefault("Endpoint") ?? string.Empty, publication.Context.DriverId, publication.Context.Request!.Operation.ToString());
                UpgradeVerdict(Verdict.Fail);
                return;
            case CatalogReply.Numeric numeric:
                if (isMarkerY)
                {
                    Results.Publish("Scalar", ["Name", "Value", "Unit", "LimitLow", "LimitHigh", "Verdict"],
                        Channel, numeric.Value.Value, Symbol(numeric.Value.Unit), markerUnitMismatch ? null : LimitLow, markerUnitMismatch ? null : LimitHigh,
                        hasLimits ? (failed ? "Fail" : "Pass") : "");
                }
                else
                {
                    Results.Publish("Scalar", ["Name", "Value", "Unit", "LimitLow", "LimitHigh"], Channel, numeric.Value.Value, Symbol(numeric.Value.Unit), LimitLow, LimitHigh);
                }
                break;
            case CatalogReply.State state:
                Results.Publish("Scalar", ["Name", "Value", "Unit", "LimitLow", "LimitHigh"], Channel, state.Value ? 1.0 : 0.0, "", LimitLow, LimitHigh);
                break;
            case CatalogReply.Count count:
                Results.Publish("Scalar", ["Name", "Value", "Unit", "LimitLow", "LimitHigh"], Channel, (double)count.Value, "count", LimitLow, LimitHigh);
                break;
            case CatalogReply.Identity identity:
                Results.Publish("Identity", ["Idn"], string.Join(",", identity.Value.Manufacturer, identity.Value.Model, identity.Value.Serial, identity.Value.Revision));
                break;
            case CatalogReply.Trace trace:
                for (var i = 0; i < trace.Value.Values.Count; i++)
                {
                    stop.Token.ThrowIfCancellationRequested();
                    Results.Publish("Sample", ["Channel", "Index", "Value", "Unit", "ElapsedMs"], Channel, i, trace.Value.Values[i], Symbol(trace.Value.Unit), trace.Value.SampleIntervalS is { } interval ? i * interval * 1000 : (double?)null);
                }
                break;
        }
        UpgradeVerdict(failed ? Verdict.Fail : Verdict.Pass);
    }

    private static double? ScalarValue(CatalogReply reply) => reply switch
    {
        CatalogReply.Numeric numeric => numeric.Value.Value,
        CatalogReply.State state => state.Value ? 1.0 : 0.0,
        CatalogReply.Count count => count.Value,
        CatalogReply.Amplitude amplitude => amplitude.Value.Value,
        _ => null
    };

    internal static string Symbol(Unit unit) => unit switch
    {
        Unit.Volt => "V",
        Unit.Ampere => "A",
        Unit.Ohm => "Ω",
        Unit.Hertz => "Hz",
        Unit.Second => "s",
        Unit.Watt => "W",
        Unit.Dbm => "dBm",
        Unit.Dbv => "dBV",
        Unit.Percent => "%",
        Unit.Celsius => "°C",
        Unit.Kelvin => "K",
        Unit.Count => "count",
        _ => unit.ToString()
    };
}
