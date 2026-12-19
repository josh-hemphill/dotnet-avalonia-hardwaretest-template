using System.Reflection;
using OpenTap;

namespace HardwareTest.OpenTap.Host;

/// Reads/writes common VISA resource properties on OpenTAP instruments.
public static class InstrumentResourceAccess
{
    // Prefer VisaAddress (SCPI convention), then ResourceName / Address fallbacks.
    private static readonly string[] ResourcePropertyNames = ["VisaAddress", "ResourceName", "Address"];

    /// <summary>Only explicitly VISA-shaped properties select the VISA route policy.
    /// A serial/DUT port's generic Address remains independent of native GPIB.</summary>
    internal static bool UsesVisaAddress(Instrument instrument) => instrument is Plugins.Instruments.RegisteredInstrument
        || instrument.GetType().GetProperties(BindingFlags.Public | BindingFlags.Instance).Any(property =>
            property.PropertyType == typeof(string) && (property.Name is "VisaAddress" or "ResourceName" || property.IsDefined(typeof(VisaAddressAttribute))));

    internal static PropertyInfo? ResourceProperty(Instrument instrument)
        => ResourcePropertyNames.Select(name => instrument.GetType().GetProperty(name, BindingFlags.Public | BindingFlags.Instance))
            .FirstOrDefault(property => property?.PropertyType == typeof(string) && property.CanRead && property.GetIndexParameters().Length == 0);

    public static string GetResource(Instrument instrument) => ResourceProperty(instrument)?.GetValue(instrument) as string ?? string.Empty;
    public static bool TrySetResource(Instrument instrument, string resource)
    {
        // The setter and restoration must refer to the SAME selected field as
        // reads and actual opens. Never fall through to an unrelated property.
        var property = ResourceProperty(instrument);
        if (property?.CanWrite != true) return false;
        property.SetValue(instrument, resource); return true;
    }
    public static bool HasWritableResourceProperty(Instrument instrument) => ResourceProperty(instrument)?.CanWrite == true;

    public static IEnumerable<Instrument> CollectFromPlan(TestPlan plan) => CollectFromSteps(FlattenSteps(plan));

    internal static IEnumerable<Instrument> CollectFromSteps(IEnumerable<ITestStep> steps)
    {
        var seen = new HashSet<Instrument>(ReferenceEqualityComparer.Instance);
        foreach (var step in steps)
        {
            foreach (var instrument in CollectFromStep(step))
            {
                if (seen.Add(instrument))
                {
                    yield return instrument;
                }
            }
        }
    }

    internal static IEnumerable<Instrument> CollectFromStep(ITestStep step)
    {
        foreach (var prop in step.GetType().GetProperties(BindingFlags.Instance | BindingFlags.Public))
        {
            if (!typeof(Instrument).IsAssignableFrom(prop.PropertyType) || !prop.CanRead || prop.GetIndexParameters().Length != 0)
            {
                continue;
            }

            if (prop.GetValue(step) is Instrument instrument)
            {
                yield return instrument;
            }
        }
    }

    private static IEnumerable<ITestStep> FlattenSteps(ITestStepParent parent)
    {
        foreach (var child in parent.ChildTestSteps)
        {
            yield return child;
            foreach (var nested in FlattenSteps(child))
            {
                yield return nested;
            }
        }
    }
}
