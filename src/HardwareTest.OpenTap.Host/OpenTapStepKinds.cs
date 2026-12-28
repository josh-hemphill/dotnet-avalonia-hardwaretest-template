using HardwareTest.OpenTap.Plugins.Basic;
using OpenTap;

namespace HardwareTest.OpenTap.Host;

/// Recognizes HardwareTest Basic and InstrumentComponents.OpenTap step types without a library compile reference.
public static class OpenTapStepKinds
{
    public static bool IsIdentity(ITestStep step)
        => step is IdentityCheckStep
           || TypeNameIs(step, "IdentityCheckStep")
           || TypeNameIs(step, "IdentityQueryStep")
           || (step is Plugins.Instruments.IRegisteredDeviceOperationStep { Operation: "QueryIdentity" } && step.Parent is TestGroupStep { Name: "Setup" });

    public static bool IsSafeShutdown(ITestStep step)
        => step is ISafeShutdownStep || IsKnownSafeShutdown(step)
           || (step is Plugins.Instruments.IRegisteredDeviceOperationStep { Operation: "Shutdown" } && step.Parent is TestGroupStep { Name: "Cleanup" });

    // Only built-in cleanup types can be reconstructed by the Authoring compiler.
    internal static bool IsKnownSafeShutdown(ITestStep step)
        => step is SafeShutdownStep || TypeNameIs(step, "SafeShutdownStep");

    // A station edit can also reach a shutdown or identity operation in a
    // custom group, outside the Setup/Cleanup shape used by Authoring.
    internal static bool IsRunGuard(ITestStep step)
        => IsSafeShutdown(step) || IsIdentity(step)
            || step is RequireOperatorReferenceAcceptanceStep or PhysicalInterventionStep
            || step is Plugins.Instruments.IRegisteredDeviceOperationStep { Operation: "Shutdown" or "QueryIdentity" };

    internal static bool SupportsRunGuard(ITestStep step)
        => IsRunGuard(step) || OpenTapStepTree.Flatten(step).Any(IsRunGuard);

    public static bool IsOperatorInteraction(ITestStep step)
        => step is OperatorPromptStep or OperatorInputStep or PhysicalInterventionStep or TimedWaitStep
           || TypeNameIs(step, "OperatorPromptStep")
           || TypeNameIs(step, "PhysicalInterventionStep")
           || TypeNameIs(step, "TimedWaitStep")
           || TypeNameIs(step, "OperatorInputStep");

    /// Steps that only run their children. Their own Pass says nothing about work done. These are exact types:
    /// a vendor step that happens to be called RepeatStep can measure something itself.
    internal static bool IsGrouping(ITestStep? step)
        => step is not null && (TypeNameIs(step, "TestGroupStep") || TypeNameIs(step, "RepeatLoopStep")
            || (step.GetType() is { Namespace: "OpenTap.Plugins.BasicSteps" } type && EngineGroups.Contains(type.Name)));

    private static readonly HashSet<string> EngineGroups = new(StringComparer.Ordinal)
    {
        "SequenceStep", "ParallelStep", "RepeatStep", "SweepLoop", "SweepLoopRange", "SweepParameterStep", "SweepParameterRangeStep",
    };

    public static bool IsPresentationExempt(ITestStep step)
        => IsIdentity(step)
           || IsSafeShutdown(step)
           || IsOperatorInteraction(step)
           || step is RequireOperatorReferenceAcceptanceStep
           || step is HangForeverStep
           || step is RepeatLoopStep
           || step is TestGroupStep
           || TypeNameIs(step, "HangForeverStep")
           || TypeNameIs(step, "RepeatLoopStep")
           || TypeNameIs(step, "TestGroupStep");

    /// ApplyTransferFunctionStep is a function leaf, not Presentation-exempt.
    public static bool IsApplyTransferFunction(ITestStep step)
        => step is ApplyTransferFunctionStep || TypeNameIs(step, "ApplyTransferFunctionStep");

    /// Basic IdentityCheckStep still needs a HardwareDut; library Identity Query does not.
    public static bool RequiresHardwareDut(ITestStep step)
        => step is IdentityCheckStep || TypeNameIs(step, "IdentityCheckStep");

    /// True when <paramref name="type"/> is a Basic or InstrumentComponents.OpenTap
    /// step whose name is one of <paramref name="typeNames"/>. Used so tests can
    /// cover library type names without putting <see cref="TestStep"/> subclasses
    /// in the test assembly (those are picked up by PluginManager.Search).
    internal static bool MatchesAuthoringStepType(Type type, params string[] typeNames)
    {
        ArgumentNullException.ThrowIfNull(type);
        var ns = type.Namespace ?? string.Empty;
        if (!IsAuthoringNamespace(ns))
        {
            return false;
        }

        foreach (var name in typeNames)
        {
            if (string.Equals(type.Name, name, StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    private static bool TypeNameIs(ITestStep step, string typeName)
        => MatchesAuthoringStepType(step.GetType(), typeName);

    private static bool IsAuthoringNamespace(string ns)
        => IsExactOrChildNamespace(ns, "InstrumentComponents.OpenTap")
           || IsExactOrChildNamespace(ns, "HardwareTest.OpenTap.Plugins.Basic");

    private static bool IsExactOrChildNamespace(string ns, string prefix)
        => string.Equals(ns, prefix, StringComparison.Ordinal)
           || ns.StartsWith(prefix + ".", StringComparison.Ordinal);
}
