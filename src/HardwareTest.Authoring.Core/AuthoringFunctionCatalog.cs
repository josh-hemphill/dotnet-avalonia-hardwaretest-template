using HardwareTest.OpenTap.Plugins.Basic;
using HardwareTest.OpenTap.Plugins.Instruments;
using OpenTap;

namespace HardwareTest.Authoring;

/// Closed FunctionId / AlgorithmId table (not a reflection scan of every OpenTAP Display).
public static class AuthoringFunctionIds
{
    public const string BasicAcquireVoltage = "Basic.AcquireVoltage";
    public const string BasicChannelAverage = "Basic.ChannelAverage";
    public const string BasicFormulaCheck = "Basic.FormulaCheck";
    public const string BasicMeanGte = "Basic.MeanGte";
    public const string BasicPublishBandScalar = "Basic.PublishBandScalar";
    public const string BasicBitSweepAcquire = "Basic.BitSweepAcquire";
    public const string BasicPublishTimedSample = "Basic.PublishTimedSample";
    public const string BasicPublishSeriesCompliance = "Basic.PublishSeriesCompliance";
    public const string BasicRepeatLoop = "Basic.RepeatLoop";
    public const string BasicReportStationHealth = "Basic.ReportStationHealth";
    public const string BasicSafeShutdown = "Basic.SafeShutdown";
    public const string BasicOperatorPrompt = "Basic.OperatorPrompt";
    public const string BasicOperatorInput = "Basic.OperatorInput";
    public const string BasicIdentityCheck = "Basic.IdentityCheck";
    public const string BasicApplyTransferFunction = "Basic.ApplyTransferFunction";
    public const string WorkflowScalarSeries = "Workflow.ScalarSeries";
    public const string WorkflowDcPolling = "Workflow.DcPolling";
    public const string WorkflowScopeCapture = "Workflow.ScopeCapture";
    public const string WorkflowZeroSpan = "Workflow.ZeroSpan";
    public const string IcIdentityQuery = "IC.IdentityQuery";
    public const string IcSafeShutdown = "IC.SafeShutdown";
}

public sealed record AuthoringFunctionSpec(
    string Id,
    string Pack,
    string TypeName,
    bool NeedsInstrument,
    bool IsAlgorithm);

public static class AuthoringFunctionCatalog
{
    private static readonly AuthoringFunctionSpec[] Specs =
    [
        new(AuthoringFunctionIds.WorkflowScalarSeries, "InstrumentComponents.Workflows", nameof(DeviceScalarSeriesStep), true, false),
        new(AuthoringFunctionIds.WorkflowDcPolling, "InstrumentComponents.Workflows", nameof(DeviceDcPollingStep), true, false),
        new(AuthoringFunctionIds.WorkflowScopeCapture, "InstrumentComponents.Workflows", nameof(DeviceScopeCaptureStep), true, false),
        new(AuthoringFunctionIds.WorkflowZeroSpan, "InstrumentComponents.Workflows", nameof(DeviceZeroSpanStep), true, false),
        new(AuthoringFunctionIds.BasicAcquireVoltage, "HardwareTest Basic", nameof(AcquireVoltageStep), true, false),
        new(AuthoringFunctionIds.BasicChannelAverage, "HardwareTest Basic", nameof(ChannelAverageStep), false, true),
        new(AuthoringFunctionIds.BasicFormulaCheck, "HardwareTest Basic", nameof(FormulaCheckStep), false, true),
        new(AuthoringFunctionIds.BasicMeanGte, "HardwareTest Basic", nameof(MeanGteStep), true, true),
        new(AuthoringFunctionIds.BasicPublishBandScalar, "HardwareTest Basic", nameof(PublishBandScalarStep), false, true),
        new(AuthoringFunctionIds.BasicBitSweepAcquire, "HardwareTest Basic", nameof(BitSweepAcquireStep), true, false),
        new(AuthoringFunctionIds.BasicPublishTimedSample, "HardwareTest Basic", nameof(PublishTimedSampleStep), false, false),
        new(AuthoringFunctionIds.BasicPublishSeriesCompliance, "HardwareTest Basic", nameof(PublishSeriesComplianceStep), false, true),
        new(AuthoringFunctionIds.BasicApplyTransferFunction, "HardwareTest Basic", nameof(ApplyTransferFunctionStep), false, true),
        new(AuthoringFunctionIds.BasicIdentityCheck, "HardwareTest Basic", nameof(IdentityCheckStep), true, false),
        new(AuthoringFunctionIds.BasicReportStationHealth, "HardwareTest Basic", nameof(ReportStationHealthStep), false, false),
        new(AuthoringFunctionIds.IcIdentityQuery, "InstrumentComponents.OpenTap", "IdentityQueryStep", true, false),
        new(AuthoringFunctionIds.IcSafeShutdown, "InstrumentComponents.OpenTap", "SafeShutdownStep", true, false),
    ];

    public static IReadOnlyList<AuthoringFunctionSpec> All { get; } = [.. Specs, .. global::HardwareTest.OpenTap.Plugins.Instruments.DeviceDriverCatalog.OperationNames.Select(operation => new AuthoringFunctionSpec("Device." + operation,
            "InstrumentComponents.OpenTap", "DeviceOperationStep", true, false))];

    public static bool ConsumesInputChannels(string functionId) => functionId == AuthoringFunctionIds.BasicChannelAverage;

    public static string? InputChannelIssue(string functionId, IReadOnlyList<string> channels)
        => ConsumesInputChannels(functionId) && (channels.Count != 1 || string.IsNullOrWhiteSpace(channels[0]))
            ? "Channel Average requires exactly one non-empty input channel." : null;

    /// Written in their own editor (formula text or coefficients), not chosen from the function list.
    public static bool HasOwnEditor(string functionId)
        => functionId is AuthoringFunctionIds.BasicApplyTransferFunction or AuthoringFunctionIds.BasicFormulaCheck;

    public static bool HasInstrumentDependency(string functionId) => !TryGet(functionId, out var spec) || spec.NeedsInstrument;

    public static bool TryGet(string id, out AuthoringFunctionSpec spec)
    {
        foreach (var candidate in All)
        {
            if (string.Equals(candidate.Id, id, StringComparison.Ordinal))
            {
                spec = candidate;
                return true;
            }
        }

        spec = null!;
        return false;
    }

    public static bool TryGetByStep(ITestStep step, out AuthoringFunctionSpec spec)
    {
        ArgumentNullException.ThrowIfNull(step);
        if (step is IRegisteredDeviceOperationStep operation)
            return TryGet("Device." + operation.Operation, out spec);
        var typeName = step.GetType().Name;
        foreach (var candidate in All)
        {
            if (!string.Equals(candidate.TypeName, typeName, StringComparison.Ordinal))
            {
                continue;
            }

            if (candidate.Id.StartsWith("IC.", StringComparison.Ordinal)
                && !IsInstrumentComponentsType(step.GetType()))
            {
                continue;
            }

            spec = candidate;
            return true;
        }

        spec = null!;
        return false;
    }

    public static ITestStep CreateStep(string functionId)
    {
        if (!TryGet(functionId, out var spec))
        {
            throw new AuthoringWorkspaceException(
                $"{AuthoringCompileCodes.UnknownFunction}: '{functionId}' is not in the authoring function catalog.");
        }

        if (functionId.StartsWith("Device.", StringComparison.Ordinal))
        {
            return CreateDeviceStep(functionId);
        }

        // Keep the execution-library type graph out of basic authoring's JIT
        // path. Portable basic drafts do not require loading an execution home.
        if (functionId.StartsWith("Workflow.", StringComparison.Ordinal)) return CreateWorkflowStep(spec.Id);
        ITestStep? created = spec.Id switch
        {
            AuthoringFunctionIds.BasicAcquireVoltage => new AcquireVoltageStep(),
            AuthoringFunctionIds.BasicChannelAverage => new ChannelAverageStep(),
            AuthoringFunctionIds.BasicFormulaCheck => new FormulaCheckStep(),
            AuthoringFunctionIds.BasicMeanGte => new MeanGteStep(),
            AuthoringFunctionIds.BasicPublishBandScalar => new PublishBandScalarStep(),
            AuthoringFunctionIds.BasicBitSweepAcquire => new BitSweepAcquireStep(),
            AuthoringFunctionIds.BasicPublishTimedSample => new PublishTimedSampleStep(),
            AuthoringFunctionIds.BasicPublishSeriesCompliance => new PublishSeriesComplianceStep(),
            AuthoringFunctionIds.BasicApplyTransferFunction => new ApplyTransferFunctionStep(),
            AuthoringFunctionIds.BasicIdentityCheck => new IdentityCheckStep(),
            AuthoringFunctionIds.BasicReportStationHealth => new ReportStationHealthStep(),
            _ => TryCreateFromPluginManager(spec.TypeName),
        } ?? throw new AuthoringWorkspaceException(
                $"{AuthoringCompileCodes.UnknownFunction}: '{functionId}' ({spec.TypeName}) is not loaded.");
        return created;
    }

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private static ITestStep CreateDeviceStep(string functionId) => new DeviceOperationStep
    {
        Operation = functionId[7..],
        Arguments = DeviceOperationRequests.Template(functionId[7..]),
    };

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private static ITestStep CreateWorkflowStep(string functionId) => functionId switch
    {
        AuthoringFunctionIds.WorkflowScalarSeries => new DeviceScalarSeriesStep(),
        AuthoringFunctionIds.WorkflowDcPolling => new DeviceDcPollingStep(),
        AuthoringFunctionIds.WorkflowScopeCapture => new DeviceScopeCaptureStep(),
        AuthoringFunctionIds.WorkflowZeroSpan => new DeviceZeroSpanStep(),
        _ => throw new AuthoringWorkspaceException($"{AuthoringCompileCodes.UnknownFunction}: Unknown workflow '{functionId}'."),
    };

    private static ITestStep? TryCreateFromPluginManager(string typeName)
    {
        foreach (var type in PluginManager.GetPlugins<ITestStep>())
        {
            if (!string.Equals(type.Name, typeName, StringComparison.Ordinal))
            {
                continue;
            }

            if (Activator.CreateInstance(type) is ITestStep step)
            {
                return step;
            }
        }

        return null;
    }

    private static bool IsInstrumentComponentsType(Type type)
    {
        var ns = type.Namespace ?? string.Empty;
        return string.Equals(ns, "InstrumentComponents.OpenTap", StringComparison.Ordinal)
               || ns.StartsWith("InstrumentComponents.OpenTap.", StringComparison.Ordinal);
    }
}
