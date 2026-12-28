using HardwareTest.OpenTap.Plugins.Basic;
using HardwareTest.OpenTap.Plugins.Instruments;
using OpenTap;

namespace HardwareTest.OpenTap.Host;

internal sealed record ExecutionResourceLimits
{
    public const long DefaultMaximumHardwareOperations = 100_000;
    public const long DefaultMaximumSafetyCleanupOperations = 1_024;
    public const long DefaultMaximumRetainedRows = 100_000;
    public const long DefaultMaximumRetainedBytes = 64L * 1024 * 1024;
    public const long DefaultMaximumPlannedDwellMilliseconds = BasicExecutionLimits.MaximumPlannedDwellMilliseconds;
    public static ExecutionResourceLimits Default { get; } = new();

    public long MaximumHardwareOperations { get; init; } = DefaultMaximumHardwareOperations;
    public long MaximumSafetyCleanupOperations { get; init; } = DefaultMaximumSafetyCleanupOperations;
    public long MaximumRetainedRows { get; init; } = DefaultMaximumRetainedRows;
    public long MaximumRetainedBytes { get; init; } = DefaultMaximumRetainedBytes;
    public long MaximumPlannedDwellMilliseconds { get; init; } = DefaultMaximumPlannedDwellMilliseconds;
    public TimeSpan MaximumRunDuration { get; init; } = TimeSpan.FromHours(1);

    public void Validate()
    {
        if (MaximumHardwareOperations < 1 || MaximumSafetyCleanupOperations < 1
            || MaximumRetainedRows < 1 || MaximumRetainedBytes < 1
            || MaximumPlannedDwellMilliseconds < 0 || MaximumRunDuration <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(ExecutionResourceLimits), "Execution resource limits must be positive.");
        }
    }
}

/// Rejects excessive enabled work before OpenTAP can configure or read hardware.
internal static class PlanExecutionBudget
{
    private const long EstimatedRetainedBytesPerRow = 512;

    private readonly record struct Cost(
        long HardwareOperations,
        long SafetyCleanupOperations,
        long RetainedRows,
        long RetainedBytes,
        long DwellMilliseconds)
    {
        public static Cost operator +(Cost left, Cost right)
        {
            return new(
                SaturatingAdd(left.HardwareOperations, right.HardwareOperations),
                SaturatingAdd(left.SafetyCleanupOperations, right.SafetyCleanupOperations),
                SaturatingAdd(left.RetainedRows, right.RetainedRows),
                SaturatingAdd(left.RetainedBytes, right.RetainedBytes),
                SaturatingAdd(left.DwellMilliseconds, right.DwellMilliseconds));
        }

        public Cost Multiply(int factor)
            => new(
                SaturatingMultiply(HardwareOperations, factor),
                SaturatingMultiply(SafetyCleanupOperations, factor),
                SaturatingMultiply(RetainedRows, factor),
                SaturatingMultiply(RetainedBytes, factor),
                SaturatingMultiply(DwellMilliseconds, factor));
    }

    public static void Validate(TestPlan plan, ExecutionResourceLimits? limits = null, bool physical = false,
        int ownerShutdownOperations = 0)
    {
        ArgumentNullException.ThrowIfNull(plan);
        limits ??= ExecutionResourceLimits.Default;
        limits.Validate();
        ArgumentOutOfRangeException.ThrowIfNegative(ownerShutdownOperations);
        var cost = EstimateChildren(plan, physical) + SafetyCleanup(ownerShutdownOperations);
        if (cost.HardwareOperations > limits.MaximumHardwareOperations)
        {
            throw new InvalidDataException(
                $"Plan requests more than {limits.MaximumHardwareOperations} hardware operations.");
        }

        if (cost.SafetyCleanupOperations > limits.MaximumSafetyCleanupOperations)
        {
            throw new InvalidDataException(
                $"Plan requests more than {limits.MaximumSafetyCleanupOperations} safety-cleanup operations.");
        }

        if (cost.RetainedRows > limits.MaximumRetainedRows)
        {
            throw new InvalidDataException(
                $"Plan requests more than {limits.MaximumRetainedRows} retained result rows.");
        }

        if (cost.RetainedBytes > limits.MaximumRetainedBytes)
        {
            throw new InvalidDataException(
                $"Plan requests more than {limits.MaximumRetainedBytes} estimated retained-result bytes.");
        }

        if (cost.DwellMilliseconds > limits.MaximumPlannedDwellMilliseconds)
        {
            throw new InvalidDataException(
                $"Plan requests more than {limits.MaximumPlannedDwellMilliseconds} milliseconds of scheduled dwell.");
        }
    }

    /// The dwell that a run would count for one step and everything in it. Authoring uses the same number.
    internal static long DwellMilliseconds(ITestStep step) => Estimate(step, physical: false).DwellMilliseconds;

    private static Cost EstimateChildren(ITestStepParent parent, bool physical)
    {
        var total = default(Cost);
        foreach (var child in parent.ChildTestSteps)
        {
            total += Estimate(child, physical);
        }

        return total;
    }

    private static Cost Estimate(ITestStep step, bool physical)
    {
        if (!step.Enabled)
        {
            return default;
        }

        try
        {
            var own = StepCost(step, physical) + Rows(1); // The listener retains one completion record per execution.
            var children = EstimateChildren(step, physical);
            if (step is RepeatLoopStep repeat)
            {
                BasicExecutionLimits.ValidateRepeatCount(repeat.Count, nameof(repeat.Count));
                children = children.Multiply(repeat.Count);
            }

            return own + children;
        }
        catch (Exception error) when (error is ArgumentException or FormatException or OverflowException)
        {
            throw new InvalidDataException(
                $"Plan step '{step.Name}' has unsafe execution settings: {error.Message}",
                error);
        }
    }

    private static Cost StepCost(ITestStep step, bool physical)
        => step switch
        {
            IdentityCheckStep => Operations(BasicExecutionLimits.IdentityHardwareOperations) + Rows(1),
            AcquireVoltageStep acquire => Acquisition(acquire.SampleCount, acquire.IntervalMs),
            MeanGteStep mean => Mean(mean.SampleCount),
            SafeShutdownStep => SafetyCleanup(2),
            BitSweepAcquireStep sweep => BitSweep(sweep),
            PublishSeriesComplianceStep publish => SeriesSummary(publish.IntervalMs),
            PublishTimedSampleStep timed => Rows(string.IsNullOrWhiteSpace(timed.EventLabel) || timed.ElapsedMs is null ? 1 : 2),
            ReportStationHealthStep => Rows(2),
            ChannelAverageStep => Rows(2),
            OperatorPromptStep or OperatorInputStep or PublishBandScalarStep or PhysicalInterventionStep => Rows(1),
            TimedWaitStep wait => Rows(1) + new Cost(0, 0, 0, 0, BasicExecutionLimits.WaitMilliseconds(wait.DurationSeconds)),
            IRegisteredDeviceTransportStep registered => Registered(registered),
            IRegisteredDeviceStep registered => registered is IExecutionResourceCost declaredRegistered
                ? Declared(declaredRegistered) + Rows(1)
                : UnboundedRegistered(registered),
            IExecutionResourceCost declared => Declared(declared),
            ISafeShutdownStep cleanup => UnboundedSafetyCleanup(cleanup),
            TestGroupStep or RepeatLoopStep or ApplyTransferFunctionStep or RequireOperatorReferenceAcceptanceStep => default,
            _ when physical => throw new InvalidDataException(
                $"Physical step '{step.GetType().Name}' needs an explicit execution-resource bound."),
            _ => default,
        };

    private static Cost Declared(IExecutionResourceCost step)
    {
        if (step.MaximumHardwareOperations < 0 || step.MaximumSafetyCleanupOperations < 0)
        {
            throw new InvalidDataException(
                $"Step '{step.GetType().Name}' has an invalid execution-resource declaration.");
        }

        return Operations(step.MaximumHardwareOperations)
            + SafetyCleanup(step.MaximumSafetyCleanupOperations);
    }

    private static Cost UnboundedSafetyCleanup(ISafeShutdownStep step)
        => throw new InvalidDataException(
            $"Safety-cleanup step '{step.GetType().Name}' has no trusted safety-cleanup-operation bound.");

    private static Cost Acquisition(int count, int intervalMilliseconds)
    {
        var operations = BasicExecutionLimits.AcquisitionHardwareOperations(count, intervalMilliseconds);
        return Operations(operations) + Rows(count) + Dwell(count, intervalMilliseconds);
    }

    private static Cost Mean(int count)
    {
        var operations = BasicExecutionLimits.MeasurementHardwareOperations(count);
        return Operations(operations) + Rows(2);
    }

    private static Cost BitSweep(BitSweepAcquireStep sweep)
    {
        var operations = BasicExecutionLimits.AcquisitionHardwareOperations(sweep.BitCount, sweep.IntervalMs);
        var rows = (2L * sweep.BitCount) + (sweep.PublishSummaries ? 3 : 0);
        return (sweep.Instrument is null ? default : Operations(operations))
            + Rows(rows)
            + Dwell(sweep.BitCount, sweep.IntervalMs);
    }

    private static Cost SeriesSummary(int intervalMilliseconds)
    {
        BasicExecutionLimits.ValidateInterval(intervalMilliseconds, nameof(PublishSeriesComplianceStep.IntervalMs));
        return Rows(3);
    }

    private static Cost Registered(IRegisteredDeviceTransportStep step)
    {
        if (step.MaximumHardwareOperations is not { } operations || operations < 0)
        {
            throw new InvalidDataException(
                $"Registered-device step '{step.GetType().Name}' has no trusted hardware-operation bound.");
        }

        // Registered result payloads are transport-bounded but data dependent; their exact
        // rows and bytes are enforced by the shared runtime retention budget.
        return Operations(operations) + Rows(1);
    }

    private static Cost UnboundedRegistered(IRegisteredDeviceStep step)
        => throw new InvalidDataException(
            $"Registered-device step '{step.GetType().Name}' has no trusted hardware-operation bound.");

    internal static int? IndependentSafetyCleanupOperations(ITestStep step)
        => step switch
        {
            SafeShutdownStep => 2,
            IExecutionResourceCost declared => declared.MaximumSafetyCleanupOperations,
            _ => null,
        };

    private static Cost Operations(long count) => new(count, 0, 0, 0, 0);

    private static Cost SafetyCleanup(long count) => new(0, count, 0, 0, 0);

    private static Cost Rows(long count)
        => new(0, 0, count, SaturatingMultiply(count, EstimatedRetainedBytesPerRow), 0);

    private static Cost Dwell(int count, int intervalMilliseconds)
        => new(0, 0, 0, 0, (long)(count - 1) * intervalMilliseconds);

    internal static long SaturatingAdd(long left, long right)
        => left > long.MaxValue - right ? long.MaxValue : left + right;

    internal static long SaturatingMultiply(long value, long factor)
        => value == 0 || factor == 0
            ? 0
            : value > long.MaxValue / factor ? long.MaxValue : value * factor;
}
