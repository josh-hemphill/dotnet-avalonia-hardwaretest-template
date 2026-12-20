using HardwareTest.Core.Settings;
using OpenTap;

namespace HardwareTest.OpenTap.Host;

/// Builds instrument slot metadata from a plan without binding the live OpenTAP session.
public static class InstrumentSlotCollector
{
    public static IReadOnlyList<OpenTapInstrumentSlot> FromPlan(TestPlan plan, StationDeviceContext? stationContext = null, string? planId = null)
        => FromPlan(plan, stationContext, planId, null, false);

    public static IReadOnlyList<OpenTapInstrumentSlot> FromPlan(TestPlan plan, StationDeviceContext? stationContext, string? planId,
        IReadOnlyDictionary<string, StationSerialEndpoint>? serialEndpoints, bool scriptedNativeGpib)
    {
        ArgumentNullException.ThrowIfNull(plan);
        if (stationContext is not null) ArgumentException.ThrowIfNullOrWhiteSpace(planId);
        var enabledSerial = serialEndpoints is null ? null : InstrumentResourceAccess.CollectFromSteps(
            OpenTapStepTree.Flatten(plan).Where(PlanDeviceOverlay.IsEnabled)).OfType<IStationSerialResource>().ToHashSet(ReferenceEqualityComparer.Instance);
        var resources = new List<Instrument>(); var named = new Dictionary<string, Plugins.Instruments.RegisteredInstrument>(StringComparer.OrdinalIgnoreCase);
        foreach (var resource in InstrumentResourceAccess.CollectFromPlan(plan))
        {
            if (enabledSerial is not null && resource is IStationSerialResource serial && !enabledSerial.Contains(serial)) continue;
            if (resource is Plugins.Instruments.RegisteredInstrument registered)
            {
                if (named.TryGetValue(resource.Name, out var previous))
                {
                    if (previous.Binding != registered.Binding || previous.ExecutionPolicy != registered.ExecutionPolicy)
                        throw new InvalidOperationException($"Instrument slot '{resource.Name}' has conflicting saved declarations.");
                    continue;
                }
                named.Add(resource.Name, registered);
            }
            resources.Add(resource);
        }
        return resources.Select(resource => Describe(resource, stationContext, planId, serialEndpoints, scriptedNativeGpib)).ToArray();
    }
    private static OpenTapInstrumentSlot Describe(Instrument resource, StationDeviceContext? context, string? planId,
        IReadOnlyDictionary<string, StationSerialEndpoint>? serialEndpoints, bool scriptedNativeGpib)
    {
        var name = string.IsNullOrWhiteSpace(resource.Name) ? resource.GetType().Name : resource.Name;
        var issue = string.Empty; var warning = string.Empty; bool? identity = null;
        var address = InstrumentResourceAccess.GetResource(resource); var driver = (resource as Plugins.Instruments.RegisteredInstrument)?.DriverId;
        if (resource is Plugins.Instruments.RegisteredInstrument registered)
        {
            try
            {
                var binding = context?.ResolvePortable(planId!, name, registered.Binding) ?? registered.Binding;
                driver = binding.DriverId; address = binding.Address;
                var configured = Plugins.Instruments.DeviceDriverCatalog.InspectConfiguredOperations(binding);
                if (configured is null)
                {
                    warning = "Station inventory or commissioning remains unresolved.";
                }
                else
                {
                    identity = (context?.Capabilities(binding.Address) is { } capabilities
                    ? Plugins.Instruments.DeviceDriverCatalog.TransportOperations(binding, capabilities)
                    : Plugins.Instruments.DeviceDriverCatalog.ManagedTextOperations(binding))?.Contains("QueryIdentity", StringComparer.Ordinal);
                }
            }
            catch (Exception error) when (error is ArgumentException or FormatException or OverflowException or InstrumentComponents.Drivers.DriverException)
            { issue = error.Message; }
        }
        if (serialEndpoints is not null && resource is IStationSerialResource { StationSerialSlot.Length: > 0 } serial)
        {
            if (serialEndpoints.TryGetValue(serial.StationSerialSlot!, out var endpoint))
            {
                address = endpoint.Address;
                issue = PlanDeviceOverlay.SerialMappingIssue(serial, endpoint, scriptedNativeGpib, context?.IndependentAddressOverride(name)) ?? string.Empty;
            }
            else
            {
                address = string.Empty;
                issue = $"Configure the serial station slot '{serial.StationSerialSlot}' before running.";
            }
        }
        else if (resource is not Plugins.Instruments.RegisteredInstrument && context is not null)
        {
            try
            {
                address = InstrumentResourceAccess.UsesVisaAddress(resource)
                    ? context.ResolveVisaAddress(planId!, name, resource, address) : context.ResolveIndependentAddress(name, address);
                if (address != InstrumentResourceAccess.GetResource(resource) && !InstrumentResourceAccess.HasWritableResourceProperty(resource))
                    issue = "The selected address is read-only and cannot be rebound safely.";
            }
            catch (ArgumentException error) { issue = error.Message; }
        }
        var model = driver is null ? null : Plugins.Instruments.DeviceDriverCatalog.All.FirstOrDefault(info => info.Id == driver);
        return new()
        {
            Name = name,
            TypeName = driver is null ? resource.GetType().Name : (model?.Summary ?? driver) + " · " + PublishedInstrumentComponents.BundledVersion,
            RoleHint = model?.Families ?? GuessRole(name),
            ResourceName = address,
            ConfigurationIssue = issue,
            ConfigurationWarning = warning,
            SupportsIdentityQuery = resource is IStationSerialResource ? false : identity,
            StationSerialSlot = (resource as IStationSerialResource)?.StationSerialSlot
        };
    }

    /// Materializes a catalog entry as an in-memory plan (no session mutation).
    public static TestPlan CreatePlan(ProgramCatalogEntry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);
        OpenTapPluginSearch.SearchSerialized();

        return entry.LoadKind switch
        {
            ProgramLoadKind.FactorySample => SampleProgramFactory.Create(),
            ProgramLoadKind.FactoryBoardDemo => BoardDemoProgramFactory.Create(),
            ProgramLoadKind.FactorySweepDemo => SweepDemoProgramFactory.Create(),
            ProgramLoadKind.FactoryTimingDemo => TimingDemoProgramFactory.Create(),
            ProgramLoadKind.FactoryEnvelopeSweepDemo => EnvelopeSweepDemoProgramFactory.Create(),
            ProgramLoadKind.FactoryStationHealthDemo => StationHealthDemoProgramFactory.Create(),
            ProgramLoadKind.TapPlanFile => LoadTapPlanFile(entry.Path),
            _ => throw new ArgumentOutOfRangeException(nameof(entry), entry.LoadKind, "Unknown program load kind."),
        };
    }

    private static TestPlan LoadTapPlanFile(string path)
    {
        if (!File.Exists(path))
        {
            throw new FileNotFoundException("Test plan not found.", path);
        }

        var plan = TestPlan.Load(path);
        LogicalInstrumentBindings.Canonicalize(plan, path);
        return plan;
    }

    private static string GuessRole(string? name)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            return "dmm";
        }

        var n = name.Trim().ToLowerInvariant();
        if (n.Contains("scope", StringComparison.Ordinal))
        {
            return "scope";
        }

        if (n.Contains("supply", StringComparison.Ordinal) || n.Contains("psu", StringComparison.Ordinal))
        {
            return "psu";
        }

        return "dmm";
    }
}
