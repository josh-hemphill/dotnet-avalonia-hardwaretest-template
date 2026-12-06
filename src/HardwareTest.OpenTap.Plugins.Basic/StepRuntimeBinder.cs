using OpenTap;

namespace HardwareTest.OpenTap.Plugins.Basic;

/// Walks a plan (or subtree) and attaches a per-run <see cref="IStepRuntime"/>.
public static class StepRuntimeBinder
{
    public static void Attach(ITestStepParent parent, IStepRuntime runtime)
    {
        ArgumentNullException.ThrowIfNull(parent);
        ArgumentNullException.ThrowIfNull(runtime);
        if (parent is IRuntimeAwareStep root)
        {
            root.AttachRuntime(runtime);
        }

        foreach (var step in Flatten(parent))
        {
            if (step is IRuntimeAwareStep aware)
            {
                aware.AttachRuntime(runtime);
            }
        }
    }

    public static void Detach(ITestStepParent parent)
    {
        ArgumentNullException.ThrowIfNull(parent);
        List<Exception>? failures = null;
        var steps = (parent is IRuntimeAwareStep root ? new[] { root } : Array.Empty<IRuntimeAwareStep>())
            .Concat(Flatten(parent).OfType<IRuntimeAwareStep>()).ToArray();
        foreach (var step in steps)
            try { step.AttachRuntime(NoOpStepRuntime.Instance); }
            catch (Exception error) { (failures ??= []).Add(error); }
        if (failures is not null) throw new AggregateException("Runtime detachment failed for one or more steps.", failures);
    }

    public static IEnumerable<ITestStep> Flatten(ITestStepParent parent)
    {
        foreach (var child in parent.ChildTestSteps)
        {
            yield return child;
            foreach (var nested in Flatten(child))
            {
                yield return nested;
            }
        }
    }
}
