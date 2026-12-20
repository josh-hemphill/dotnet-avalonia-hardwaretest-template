using System.Runtime.InteropServices;
using HardwareTest.Core.Settings;
using HardwareTest.MachinePolicy;
using Ivi.Visa;
using Ivi.Visa.ConflictManager;

namespace HardwareTest.Core.Hardware;

public enum VisaRuntimeStatus { Available, Unverified, MissingProvider, LoadFailure, ControllerUnavailable }

public sealed record VisaRuntimeResult(VisaRuntimeStatus Status, string Message)
{
    public static VisaRuntimeResult Unverified(string reason) => new(VisaRuntimeStatus.Unverified,
        "VISA verification unavailable. " + reason);

    public static VisaRuntimeResult LoadFailure { get; } = new(VisaRuntimeStatus.LoadFailure,
        "VISA load or bitness failure. Repair x64 IVI VISA Shared Components and the matching x64 vendor VISA.NET runtime. Restart Operator.");
}

/// Windows inventory only. Run the native calls in a disposable process, even on failure.
/// An IVI ConflictManager constructor failure can leave a throwing native finalizer.
public static class VisaRuntimeInventory
{
    public static VisaRuntimeResult? CheckMode(AppSettings settings, bool? effectiveUseMockVisa)
    {
        if (settings.NativeGpibSimulation is not null || settings.UseMockVisa || effectiveUseMockVisa == true)
            return VisaRuntimeResult.Unverified("Mock or scripted VISA is selected. Keep simulation isolated and check the physical station separately.");
        if (effectiveUseMockVisa is null)
            return VisaRuntimeResult.Unverified("Cannot confirm the active VISA mode. Restart Operator and check station settings.");
        if (settings.NativeGpibEndpoints is null || NativeGpibEndpoint.ValidationError(settings.NativeGpibEndpoints) is not null)
            return VisaRuntimeResult.Unverified("Correct the native GPIB endpoint list and retry.");
        return null;
    }

    public static string[] Controllers(AppSettings settings) => [.. settings.NativeGpibEndpoints
        .Select(endpoint => endpoint.Address.Split("::")[0] + "::INTFC")
        .Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal)];

    public static VisaRuntimeResult? CheckPlatform() => CheckPlatform(OperatingSystem.IsWindows(),
        RuntimeInformation.OSArchitecture, RuntimeInformation.ProcessArchitecture);

    internal static VisaRuntimeResult? CheckPlatform(bool windows, Architecture os, Architecture process)
    {
        if (!windows || os != Architecture.X64)
            return VisaRuntimeResult.Unverified("Run this check on the Windows x64 station.");
        return process == Architecture.X64 ? null : new(VisaRuntimeStatus.LoadFailure,
            $"VISA bitness mismatch. Replace the {process} Operator with the Windows x64 build and install the matching x64 provider.");
    }

    public static VisaRuntimeResult ProbeInstalled(AppSettings settings) => CheckPlatform()
        ?? ProbeStation(settings, () => PhysicalAdmissionPolicy.LoadInstalled(AppContext.BaseDirectory),
            HasProvider, FindControllers);

    internal static VisaRuntimeResult ProbeStation(AppSettings settings, Action requirePolicy,
        Func<bool> hasProvider, Func<string, IEnumerable<string>> find)
    {
        if (CheckMode(settings, settings.UseMockVisa) is { } unavailable) return unavailable;
        try { requirePolicy(); }
        catch (Exception)
        {
            return VisaRuntimeResult.Unverified("Have the administrator verify the installed release and protected physical station policy.");
        }

        try { return Inspect(Controllers(settings), hasProvider, find); }
        catch (Exception error) when (error is BadImageFormatException or FileNotFoundException or FileLoadException or TypeLoadException)
        {
            // The managed IVI assembly itself may fail to load before Inspect can run.
            return VisaRuntimeResult.LoadFailure;
        }
    }

    private static bool HasProvider()
    {
        using var manager = new ConflictManager();
        return manager.GetInstalledVisas(ApiType.DotNet).Any(implementation => implementation.Enabled);
    }

    private static IEnumerable<string> FindControllers(string pattern) => GlobalResourceManager.Find(pattern);

    internal static VisaRuntimeResult Inspect(string[] expected, Func<bool> hasProvider,
        Func<string, IEnumerable<string>> find)
    {
        var enumerating = false;
        try
        {
            if (!hasProvider())
            {
                return new(VisaRuntimeStatus.MissingProvider,
                    "No enabled IVI VISA.NET provider. Install x64 IVI VISA Shared Components and install or enable the approved vendor VISA.NET runtime.");
            }

            if (expected.Length == 0)
                return VisaRuntimeResult.Unverified("A VISA.NET provider is registered. No native GPIB controllers are configured for verification.");

            // Only interface resources are evidence of a controller. Never discover INSTR devices.
            enumerating = true;
            var interfaces = find("GPIB?*::INTFC").ToHashSet(StringComparer.OrdinalIgnoreCase);
            return Compare(expected, interfaces);
        }
        catch (Exception error)
        {
            for (Exception? cause = error; cause is not null; cause = cause.InnerException)
            {
                if (cause is BadImageFormatException or DllNotFoundException or FileNotFoundException
                    or FileLoadException or EntryPointNotFoundException or TypeLoadException
                    or NativeVisaException { ErrorCode: NativeErrorCode.LibraryNotFound })
                {
                    return VisaRuntimeResult.LoadFailure;
                }

                if (enumerating && cause is NativeVisaException native
                    && native.ErrorCode is NativeErrorCode.ResourceNotFound or NativeErrorCode.InterfaceNumberNotConfigured)
                {
                    return Compare(expected, []);
                }
            }
            return VisaRuntimeResult.Unverified("IVI could not verify the inventory. Check provider registration and GPIB interfaces in the vendor utility.");
        }
    }

    private static VisaRuntimeResult Compare(string[] expected, HashSet<string> interfaces)
    {
        var missing = expected.Where(name => !interfaces.Contains(name)).ToArray();
        if (missing.Length == 0)
        {
            return new(VisaRuntimeStatus.Available,
                $"VISA lists the configured GPIB interfaces ({expected.Length}). Instrument communication remains untested.");
        }

        var others = missing.Length > 1 ? $" and {missing.Length - 1} more" : "";
        return new(VisaRuntimeStatus.ControllerUnavailable,
            $"Configured GPIB controller unavailable through VISA ({missing[0]}{others}). Check the controller driver, board number and VISA interface enablement in the vendor utility.");
    }
}
