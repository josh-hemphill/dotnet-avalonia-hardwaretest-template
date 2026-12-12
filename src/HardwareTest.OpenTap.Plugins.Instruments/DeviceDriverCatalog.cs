using System.Collections.Frozen;
using System.Globalization;
using InstrumentComponents.Drivers;
using InstrumentComponents.Drivers.Catalog;
using InstrumentComponents.Drivers.Keysight;
using InstrumentComponents.Drivers.Tektronix;
using InstrumentComponents.Runtime;
using InstrumentComponents.Scpi;
using InstrumentComponents.Workflows;

namespace HardwareTest.OpenTap.Plugins.Instruments;

public sealed record DeviceCommissioningOption(string Value, string Label, string Description, IReadOnlyList<string> Operations);

public sealed record DeviceSweepBindingOptions(int MinimumTimeoutMilliseconds, int MaximumTimeoutMilliseconds,
    int DefaultTimeoutMilliseconds, IReadOnlyList<string> UngatedZeroSpanOperations);

public sealed record DeviceDriverInfo(string Id, string Manufacturer, string Model, string Package,
    IReadOnlyList<string> Operations, string Commissioning = "")
{
    public string EndpointScheme { get; init; } = "scpi";
    public string ConfigurationExample { get; init; } = string.Empty;
    public IReadOnlyList<DeviceCommissioningOption> CommissioningOptions { get; init; } = [];
    public DeviceSweepBindingOptions? SweepBindingOptions { get; init; }
    public string DisplayName => $"{Manufacturer} {Model}";
    public string Families => string.Join(", ", Operations.Select(name => Enum.Parse<CatalogOperation>(name).Describe().Kind)
        .Where(kind => kind is not ("Device" or "Common")).Distinct().Select(kind => kind switch { "Dmm" => "DMM", "DcPowerSupply" => "DC power supply", "FunctionGenerator" => "Function generator", "SpectrumAnalyzer" => "Spectrum analyzer", "PowerMeter" => "Power meter", "Oscilloscope" => "Oscilloscope", _ => kind }));
    public string Summary => $"{DisplayName} · {Families}";
}

public sealed record DeviceBinding(string DriverId, string Address, string Channels = "", string Outputs = "",
    string Commissioning = "", int TimeoutMilliseconds = 5000, int? SweepTimeoutMilliseconds = null,
    bool? UngatedZeroSpanNormalModeConfirmed = null,
    BindingSettingSource SweepTimeoutSource = BindingSettingSource.Unspecified,
    BindingSettingSource UngatedZeroSpanSource = BindingSettingSource.Unspecified);

/// Explicit public-package composition. Catalog inspection never opens a connector.
public static partial class DeviceDriverCatalog
{
    public const string Version = "0.4.0-alpha.4";
    public const string RegisteredTypeId = "HardwareTest.OpenTap.Plugins.Instruments.RegisteredInstrument";
    private static readonly Endpoint CatalogEndpoint = new("scpi", "catalog-only");
    public static IReadOnlyList<DeviceDriverInfo> All { get; } = BuildCatalog();
    public static IReadOnlyList<string> OperationNames { get; } = Enum.GetNames<CatalogOperation>();

    public static DeviceDriverInfo Find(string id) => All.FirstOrDefault(item => item.Id == id)
        ?? throw new ArgumentException($"Choose a registered device model; '{id}' is not in the bundled {Version} catalog.");

    private static IReadOnlyList<IDriverFactory> GenericFactories(IScpiConnector connector) =>
    [
        .. InstrumentComponents.Drivers.Keysight.Drivers.Factories(connector),
        .. InstrumentComponents.Drivers.Keithley.Drivers.Factories(connector),
        .. InstrumentComponents.Drivers.Rigol.Drivers.Factories(connector),
        .. InstrumentComponents.Drivers.Siglent.Drivers.Factories(connector),
        .. InstrumentComponents.Drivers.Tektronix.Drivers.Factories(connector)
    ];

    private static IReadOnlyList<DeviceDriverInfo> BuildCatalog()
    {
        var replaced = new HashSet<string>(StringComparer.Ordinal) { "keysight.33210a", "keysight.33220a" };
        var result = GenericFactories(new PassiveConnector()).Where(factory => !replaced.Contains(factory.Descriptor.Id))
            .Select(factory => Info(factory.Descriptor)).ToList();
        foreach (var model in Enum.GetValues<QualifiedScpiModel>())
        {
            var commissioning = model == QualifiedScpiModel.Agilent33120A
                ? QualifiedScpiCommissioning.ContinuousSine50OhmVppOutputChangesAuthorized : QualifiedScpiCommissioning.GpibScpiConfirmed;
            var connector = new PassiveConnector();
            QualifiedScpiBinding[] bindings = [new(CatalogEndpoint, commissioning)];
            var factory = model == QualifiedScpiModel.Agilent33120A
                ? QualifiedScpiFactory.For33120A(bindings, connector)
                : new QualifiedScpiFactory(model, bindings, connector);
            result.Add(Info(factory.Descriptor) with { Commissioning = commissioning.ToString() });
        }
        result.Add(Info(new Tds1002Factory([new(CatalogEndpoint, new(Tds1002CommunicationModule.Tds2Cm, Tds1002Probe.X1, Tds1002Probe.X1, Tds1002Commissioning.QualifiedGpibNormalModeConfirmed))], new PassiveConnector()).Descriptor)
            with
        { Commissioning = nameof(Tds1002Commissioning.QualifiedGpibNormalModeConfirmed) });
        result.AddRange(SpecializedCatalog());
        return result.OrderBy(item => item.Manufacturer, StringComparer.Ordinal).ThenBy(item => item.Model, StringComparer.Ordinal).ToArray();
    }

    private static DeviceDriverInfo Info(DriverDescriptor descriptor)
    {
        var identity = descriptor.Rules.OfType<ExactIdentityRule>().FirstOrDefault();
        return new(descriptor.Id, identity?.Manufacturer ?? descriptor.Id.Split('.')[0], identity?.Model ?? descriptor.Id,
            descriptor.Id.Split('.')[0] switch
            {
                "keysight" => "InstrumentComponents.Drivers.Keysight",
                "keithley" => "InstrumentComponents.Drivers.Keithley",
                "rigol" => "InstrumentComponents.Drivers.Rigol",
                "siglent" => "InstrumentComponents.Drivers.Siglent",
                _ => "InstrumentComponents.Drivers.Tektronix"
            }, Operations(descriptor.Operations));
    }

    internal static string[] Operations(IReadOnlySet<Operation> operations) => [.. Enum.GetValues<CatalogOperation>()
        .Where(operation => operations.Contains(operation.Runtime())).Select(operation => operation.ToString())];

    public static IDriverFactory CreateFactory(DeviceBinding binding, IScpiConnector connector)
    {
        DeviceBindingSettings.Validate(binding);
        var info = Find(binding.DriverId);
        if (string.IsNullOrWhiteSpace(binding.Address)) throw new ArgumentException("Enter the device resource address.");
        if (binding.TimeoutMilliseconds is < 100 or > 120000) throw new ArgumentException("I/O timeout must be between 100 and 120000 milliseconds.");
        if (SpecializedFactory(binding, connector) is { } specialized) return specialized;
        if (info.Commissioning.Length > 0 && !UsesLegacySourceProfile(binding))
        {
            if (binding.DriverId != "tektronix.tds1002" && binding.Commissioning != info.Commissioning
                && !(binding.DriverId == "keysight.34401a" && binding.Commissioning == nameof(QualifiedScpiCommissioning.GpibScpiRevision2Confirmed)))
            {
                throw new ArgumentException($"{info.DisplayName} requires explicit commissioning: {info.Commissioning}. Confirm the transport and device configuration before running.");
            }
            var endpoint = new Endpoint("scpi", binding.Address);
            if (binding.DriverId == "tektronix.tds1002")
                return new Tds1002Factory([new(endpoint, TdsConfiguration(binding.Commissioning))], connector);
            QualifiedScpiBinding[] bindings = [new(endpoint, Enum.Parse<QualifiedScpiCommissioning>(binding.Commissioning))];
            if (binding.DriverId == "keysight.33120a")
                return QualifiedScpiFactory.For33120A(bindings, connector);
            var model = binding.DriverId switch
            {
                "keysight.34401a" => QualifiedScpiModel.Agilent34401A,
                _ => QualifiedScpiModel.Agilent53132A
            };
            return new QualifiedScpiFactory(model, bindings, connector);
        }
        if (!string.IsNullOrWhiteSpace(binding.Commissioning)) throw new ArgumentException("This model does not accept a commissioned-factory assertion.");
        var profile = BoundProfile(binding);
        var descriptor = GenericFactories(connector).Single(factory => factory.Descriptor.Id == binding.DriverId).Descriptor;
        return new ScpiFactory(profile, "scpi", connector, descriptor.Rules);
    }

    private static bool UsesLegacySourceProfile(DeviceBinding binding)
        => binding.DriverId == "keysight.33220a" && string.IsNullOrWhiteSpace(binding.Commissioning);

    private static Tds1002Configuration TdsConfiguration(string text)
    {
        var parts = text.Split(';', StringSplitOptions.TrimEntries);
        if (parts.Length != 4 || parts[0] != nameof(Tds1002Commissioning.QualifiedGpibNormalModeConfirmed))
            throw new ArgumentException("TDS1002 commissioning: QualifiedGpibNormalModeConfirmed;Tds2Cm;X10;X10 (use the actual module and both probe factors).");
        return new(Enum.Parse<Tds1002CommunicationModule>(parts[1]), Enum.Parse<Tds1002Probe>(parts[2]), Enum.Parse<Tds1002Probe>(parts[3]), Tds1002Commissioning.QualifiedGpibNormalModeConfirmed);
    }

    private static IEnumerable<ScpiProfile> Profiles() =>
    [
        .. InstrumentComponents.Drivers.Keysight.Drivers.Profiles(),
        .. InstrumentComponents.Drivers.Keithley.Drivers.Profiles(),
        .. InstrumentComponents.Drivers.Rigol.Drivers.Profiles(),
        .. InstrumentComponents.Drivers.Siglent.Drivers.Profiles(),
        .. InstrumentComponents.Drivers.Tektronix.Drivers.Profiles()
    ];

    /// <summary>Null means a model or required commissioning declaration awaits station composition.
    /// A nonempty invalid explicit declaration still fails; no provider is opened.</summary>
    public static IReadOnlyList<string>? InspectConfiguredOperations(DeviceBinding binding)
    {
        DeviceBindingSettings.Validate(binding);
        if (string.IsNullOrWhiteSpace(binding.DriverId)) return null;
        var info = Find(binding.DriverId);
        if (info.Commissioning.Length != 0 && string.IsNullOrWhiteSpace(binding.Commissioning) && !UsesLegacySourceProfile(binding)) return null;
        return AvailableOperations(binding);
    }

    public static IReadOnlyList<string> AvailableOperations(DeviceBinding binding)
    {
        // Metadata describes inventory, independent of a station's eventual address.
        // The real address is still mandatory in Open/CreateFactory before allocation.
        var metadata = string.IsNullOrWhiteSpace(binding.Address) ? binding with { Address = "UNBOUND" } : binding;
        return Operations(CreateFactory(metadata, new PassiveConnector()).Descriptor.Operations);
    }

    /// <summary>Null means the selected factory has no passive inspector. Empty means inspected but unavailable.
    /// Positive candidates are declarations only; actual opened operations remain authoritative.</summary>
    public static IReadOnlyList<string>? ManagedTextOperations(DeviceBinding binding) => TransportOperations(binding, new(BoundedQueries: true));

    public static IReadOnlyList<string>? TransportOperations(DeviceBinding binding, MessageCapabilities capabilities)
    {
        var metadata = string.IsNullOrWhiteSpace(binding.Address) ? binding with { Address = "UNBOUND" } : binding;
        var factory = CreateFactory(metadata, new PassiveConnector());
        if (factory is not IScpiFactoryInspection inspection) return null;
        return Operations(inspection.InspectOperations(new(new(new(Find(binding.DriverId).EndpointScheme, metadata.Address), new()), ConnectionOwnership.Owned), capabilities));
    }

    public static DeviceHandle Open(DeviceBinding binding, IScpiConnector connector, IReadOnlySet<Operation>? required = null)
        => new DriverRegistry([CreateFactory(binding, connector)]).Open(new(new(Find(binding.DriverId).EndpointScheme, binding.Address), new()), new(binding.DriverId), required: required);

    /// <summary>Pure descriptor/host-declaration inspection; never allocates a transport or opens hardware.</summary>
    public static PreflightReport Inspect(DeviceBinding binding, WorkflowRequirements requirements, EndpointFacts? facts = null)
    {
        ArgumentNullException.ThrowIfNull(requirements);
        var factory = CreateFactory(binding, new PassiveConnector());
        return requirements.Inspect(new DriverRegistry([factory]), new(new(Find(binding.DriverId).EndpointScheme, binding.Address), new()), new(binding.DriverId), facts);
    }

    public static SyncDeviceClient OpenClient(DeviceBinding binding, IScpiConnector connector, IEnumerable<Operation>? required = null)
        => SyncDeviceClient.Open(new DriverRegistry([CreateFactory(binding, connector)]),
            new(new(Find(binding.DriverId).EndpointScheme, binding.Address), new()), new(binding.DriverId), required: required);

    private static uint[]? ParseChannels(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        var values = text.Split(',', StringSplitOptions.TrimEntries).Select(value => uint.Parse(value, CultureInfo.InvariantCulture)).ToArray();
        if (values.Length > 4096 || values.Any(value => value == 0) || values.Distinct().Count() != values.Length)
            throw new ArgumentException("Channels must be unique positive numbers separated by commas.");
        return values;
    }

    private static Output[]? ParseOutputs(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        if (text.Trim().Equals("none", StringComparison.OrdinalIgnoreCase)) return [];
        return [.. text.Split(',', StringSplitOptions.TrimEntries).Select(value => value == "fgen"
            ? new Output(OutputKind.FunctionGenerator)
            : value.StartsWith("psu:", StringComparison.Ordinal) && uint.TryParse(value.AsSpan(4), out var channel) && channel > 0
                ? new Output(OutputKind.DcPowerSupply, channel)
                : throw new ArgumentException("Outputs: use none, fgen, or psu:1,psu:2 after confirming every physical output."))];
    }

    private sealed class PassiveConnector : IScpiConnector
    {
        public IMessageIo Open(DriverOpenContext context) => throw new InvalidOperationException("Catalog inspection must not open hardware.");
    }
}
