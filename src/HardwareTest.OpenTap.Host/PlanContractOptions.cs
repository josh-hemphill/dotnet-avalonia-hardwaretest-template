using HardwareTest.Core.Settings;

namespace HardwareTest.OpenTap.Host;

public enum PlanContractFormat
{
    Text,
    Json,
    Sarif,
}

/// Options for authoring / pack-gate validation. Operator Run does not use this.
public sealed class PlanContractOptions
{
    public AppSettings? Settings { get; init; }
    /// <summary>Optional immutable declarations for the plan's selected station. Absence keeps portable facts unresolved.</summary>
    public StationDeviceContext? StationContext { get; init; }

    /// Trust <see cref="AppSettings.OpenTapPluginDirectories"/> (CLI) for this process.
    public bool TrustConfiguredPluginDirectories { get; init; }

    /// Missing sidecar is an error (pack/CI). Ad-hoc authoring keeps a warning.
    public bool Strict { get; init; }

    /// Opt in to owned physical execution library/provider initialization when a broker is supplied.
    public bool EnablePhysicalExecution { get; init; }

    /// Load verified instrument type definitions for passive station package validation.
    public bool LoadInstrumentLibrary { get; init; }

    /// Check all staged native routes and require complete effective bindings at installation.
    public bool ValidateNativeInventory { get; init; }

    /// Require named serial slots to resolve uniquely in the selected station's settings.
    public bool ValidateStationSerialBindings { get; init; }

    public PlanContractFormat Format { get; init; } = PlanContractFormat.Text;
}
