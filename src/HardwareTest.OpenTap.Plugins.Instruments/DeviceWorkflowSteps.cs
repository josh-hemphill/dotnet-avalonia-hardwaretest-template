using System.ComponentModel;
using System.Globalization;
using System.Xml.Serialization;
using InstrumentComponents.Drivers;
using InstrumentComponents.Drivers.Catalog;
using InstrumentComponents.OpenTap;
using InstrumentComponents.Workflows;
using OpenTap;

namespace HardwareTest.OpenTap.Plugins.Instruments;

public sealed class WorkflowExecutionException(WorkflowTermination termination, bool? callerStopped, Exception? primary)
    : Exception($"Device workflow ended {termination}; incomplete data was not published.", primary)
{
    public WorkflowTermination Termination { get; } = termination;
    public bool? CallerStoppedAtPrimaryFailure { get; } = callerStopped;
}

/// <summary>Shared application authoring options. Device lifecycles remain in the optional SDK Workflows package.</summary>
public abstract partial class DeviceWorkflowStep : TestStep, IRegisteredDeviceTransportStep
{
    public const string ObservationVersionParameter = "HardwareTest.WorkflowObservationVersion";
    public RegisteredInstrument Instrument { get; set; } = null!;
    public string Channel { get; set; } = "measurement";
    [Display("Workflow timeout (ms)", Group: "Timing")]
    public int TimeoutMilliseconds { get; set; } = 30000;
    [Display("Independent cleanup timeout (ms)", Group: "Timing")]
    public int CleanupTimeoutMilliseconds { get; set; } = 5000;
    [Browsable(false), XmlIgnore, MetaData(Group = "HardwareTest")]
    public string HardwareTestEndpoint => Instrument?.EffectiveBinding.Address ?? string.Empty;
    [Browsable(false), XmlIgnore, MetaData(Group = "HardwareTest")]
    public string HardwareTestDriverId => Instrument?.EffectiveBinding.DriverId ?? string.Empty;
    [Browsable(false), XmlIgnore, MetaData(Group = "HardwareTest")]
    public string HardwareTestHostCommissioning => Core.Runs.CommissioningKey.Reference(Instrument?.EffectiveBinding.Commissioning);
    [Browsable(false), XmlIgnore, MetaData(Name = "HardwareTestChannel", Group = "HardwareTest")]
    public string HardwareTestChannel => Channel;
    protected WorkflowOptions Options()
    {
        if (Instrument is null || Instrument.EffectiveExecutionPolicy != DeviceExecutionPolicy.OwnedWorkflows)
            throw new InvalidOperationException("Choose an instrument with execution policy OwnedWorkflows.");
        return new(TimeSpan.FromMilliseconds(TimeoutMilliseconds), TimeSpan.FromMilliseconds(CleanupTimeoutMilliseconds));
    }
    protected void ReserveHardwareOperations()
    {
        var count = MaximumHardwareOperations
            ?? throw new InvalidOperationException("This device workflow has no trusted hardware-operation bound.");
        if (count < 0) throw new InvalidOperationException("This device workflow has an invalid hardware-operation bound.");
        RegisteredDevices.ReserveHardwareOperations?.Invoke(count);
    }
    protected T Require<T>(WorkflowReport<T> report, CancellationToken stop)
    {
        if (report.Termination == WorkflowTermination.Complete) { stop.ThrowIfCancellationRequested(); return report.RequireComplete(); }
        if (report.Termination == WorkflowTermination.Cancelled && report.CallerCancellationAtPrimaryFailure != false && stop.IsCancellationRequested)
            throw new OperationCanceledException("Device workflow stopped; incomplete data was not published.", report.PrimaryFailure, stop);
        throw RegisteredDevices.ReportWorkflow(Instrument.Name, report);
    }
    protected void PublishSeries(WorkflowReport<ObservationSeries> report, CancellationToken stop)
    {
        var series = Require(report, stop); var binding = report.FinalState.Binding; bool invalid = false;
        for (int i = 0; i < series.Observations.Count; i++)
        {
            stop.ThrowIfCancellationRequested();
            var sample = series.Observations[i];
            if (sample.Value.Status != MeasurementStatus.Valid || !double.IsFinite(sample.Value.Value))
            {
                invalid = true;
                Results.Publish("MeasurementOutcome", ["Channel", "Status", "Unit", "Resource", "Driver", "Operation", "Index"],
                    Channel, sample.Value.Status.ToString(), DeviceOperationStep.Symbol(series.Unit), binding.Endpoint.Address, binding.DriverId, sample.Dispatch.Operation.ToString(), i);
            }
            else
            {
                Results.PublishTable(new ResultTable("Sample",
                [new("Channel", new[]{Channel}), new("Index", new[]{i}), new("Value", new[]{sample.Value.Value}),
                 new("Unit", new[]{DeviceOperationStep.Symbol(series.Unit)}), new("ElapsedMs", new[]{sample.HostEnd.TotalMilliseconds}),
                 new("HostStartMs", new[]{sample.HostStart.TotalMilliseconds}), new("RecipeId", new[]{report.RecipeId.ToString("D")}),
                 new("BindingId", new[]{binding.ClientId.ToString("D")}), new("TimingBasis", new[]{"HostMonotonicBracket"})],
                [new ResultParameter(ObservationVersionParameter, 1)]));
            }
        }
        UpgradeVerdict(invalid ? Verdict.Fail : Verdict.Pass);
    }
    protected static uint[] Channels(string text)
    {
        var parts = text.Split(',', StringSplitOptions.TrimEntries);
        if (parts.Length is < 1 or > 16) throw new ArgumentException("Declare 1..16 channels.");
        return [.. parts.Select(p => uint.TryParse(p, NumberStyles.None, CultureInfo.InvariantCulture, out var c) && c > 0
            ? c : throw new ArgumentException("Channels must be positive comma-separated integers."))];
    }
}

[Display("Sample scalar series", Groups: ["HardwareTest", "Instrument Components"], Description: "Finite atomic observations with host monotonic brackets and fixed delay after completion.")]
public sealed partial class DeviceScalarSeriesStep : DeviceWorkflowStep
{
    public string Operation { get; set; } = nameof(CatalogOperation.DmmMeasureVoltageDc);
    public string Arguments { get; set; } = string.Empty;
    public Unit Unit { get; set; } = Unit.Volt;
    public int Count { get; set; } = 10;
    public int DelayAfterCompletionMilliseconds { get; set; } = 10;
    public override void Run()
    {
        if (ValidationIssue() is { } issue) throw new InvalidOperationException(issue);
        ReserveHardwareOperations();
        RegisteredDevices.WaitForExecution?.Invoke(); using var stop = RegisteredDevices.LinkStepCancellation();
        var plan = CreatePlan(Options());
        PublishSeries(Instrument.Sample(plan, stop.Token), stop.Token);
    }
}
[Display("Poll configured DC voltage", Groups: ["HardwareTest", "Instrument Components"], Description: "Qualified Begin/Poll/End with one READ per dispatched Poll, no implicit configuration restore.")]
public sealed partial class DeviceDcPollingStep : DeviceWorkflowStep
{
    public int Count { get; set; } = 10;
    public int DelayAfterCompletionMilliseconds { get; set; } = 10;
    public bool ExclusiveControlConfirmed { get; set; }
    public bool ZeroTriggerDelayAuthorized { get; set; }
    public override void Run()
    {
        if (ValidationIssue() is { } issue) throw new InvalidOperationException(issue);
        ReserveHardwareOperations();
        RegisteredDevices.WaitForExecution?.Invoke(); using var stop = RegisteredDevices.LinkStepCancellation();
        var plan = CreatePlan(Options());
        PublishSeries(Instrument.PollVoltageDc(plan, stop.Token), stop.Token);
    }
}
[Display("Capture scope channels", Groups: ["HardwareTest", "Instrument Components"], Description: "One owned Single/Wait/capture group, with independent channel axes. No physical simultaneity or common-grid claim.")]
public sealed partial class DeviceScopeCaptureStep : DeviceWorkflowStep
{
    public string CaptureChannels { get; set; } = "1,2";
    public string HostDeclaredAvailableChannels { get; set; } = string.Empty;
    public WaveformRepresentation? HostDeclaredRepresentation { get; set; }
    public WaveformRepresentation? RequiredRepresentation { get; set; }
    public int MaximumTotalVoltageValues { get; set; } = 1000000;
    public override void Run()
    {
        if (ValidationIssue() is { } issue) throw new InvalidOperationException(issue);
        ReserveHardwareOperations();
        RegisteredDevices.WaitForExecution?.Invoke(); using var stop = RegisteredDevices.LinkStepCancellation();
        var plan = CreatePlan(Options());
        var captured = Instrument.CaptureChannelsWithPresentation(plan, stop.Token, RegisteredDevices.AuthoredSlot(Id, Instrument));
        var report = captured.Report; var presentation = captured.Presentation; var group = Require(report, stop.Token);
        foreach (var capture in group.Channels)
        { stop.Token.ThrowIfCancellationRequested(); _ = CatalogResultPublisher.Publish(Results, CatalogResultPublisher.FromWorkflow(report, capture.Channel, presentation)); }
        UpgradeVerdict(Verdict.Pass);
    }
}
[Display("Capture zero-span sweep", Groups: ["HardwareTest", "Instrument Components"], Description: "Configure one ungated retained sweep and fetch its completed nominal-time peak bins. Timing is not sample-accurate.")]
public sealed partial class DeviceZeroSpanStep : DeviceWorkflowStep
{
    public double CarrierHz { get; set; } = 1000;
    public double InputOhms { get; set; } = 1000000;
    public SpectrumAmplitudeUnit AmplitudeUnit { get; set; } = SpectrumAmplitudeUnit.Dbv;
    public double ReferenceLevel { get; set; } = 0;
    public double SweepSeconds { get; set; } = 1;
    public double SweepTimeToleranceSeconds { get; set; }
    public double? HostDeclaredDbmCalibrationImpedanceOhms { get; set; }
    public bool UngatedNormalModeConfirmed { get; set; }
    public int ReadinessPollIntervalMilliseconds { get; set; } = 20;
    public int MaximumReadinessQueries { get; set; } = 1000000;
    public override void Run()
    {
        if (ValidationIssue() is { } issue) throw new InvalidOperationException(issue);
        ReserveHardwareOperations();
        RegisteredDevices.WaitForExecution?.Invoke(); using var stop = RegisteredDevices.LinkStepCancellation();
        var plan = CreatePlan(Options());
        var captured = Instrument.CaptureZeroSpanWithPresentation(plan, stop.Token, RegisteredDevices.AuthoredSlot(Id, Instrument));
        var report = captured.Report; var presentation = captured.Presentation; _ = Require(report, stop.Token);
        _ = CatalogResultPublisher.Publish(Results, CatalogResultPublisher.FromWorkflow(report, presentation)); UpgradeVerdict(Verdict.Pass);
    }
}
