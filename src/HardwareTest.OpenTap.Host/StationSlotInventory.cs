using HardwareTest.Core.Settings;
using OpenTap;

namespace HardwareTest.OpenTap.Host;

/// Station declarations for one passive Instruments refresh. No provider, broker or simulation is started.
public sealed class StationSlotInventory
{
    private readonly NativeGpibEndpoint[] _routes;
    private readonly IReadOnlyDictionary<string, StationSerialEndpoint> _serial;
    private readonly bool _useMockVisa;
    private readonly bool _scripted;
    private readonly StationDeviceContext _discovery;
    private bool _fileMetadataReady;

    public StationSlotInventory(AppSettings settings, bool useMockVisa)
    {
        _useMockVisa = useMockVisa;
        _scripted = useMockVisa && settings.NativeGpibSimulation is not null;
        // The Worker installs native routes only for physical or scripted VISA.
        _routes = useMockVisa && !_scripted ? [] : Worker.WorkerStartupConfiguration.CanonicalRoutes(settings.NativeGpibEndpoints);
        _serial = StationSerialEndpoint.Canonicalize(settings.SerialEndpoints, allowMock: _scripted)
            .ToDictionary(endpoint => endpoint.Slot, StringComparer.OrdinalIgnoreCase);
        _discovery = StationDeviceContext.ForStation("discovery", _routes, new Dictionary<string, string>());
    }

    public IReadOnlyList<EditableInstrumentSlot> Describe(ProgramCatalogEntry entry, IEnumerable<PlanSlotOverride> overrides)
    {
        // Portable registered steps need the bundled publication types even before the
        // first station route has been configured. Never install an execution provider.
        if (entry.LoadKind == ProgramLoadKind.TapPlanFile && !_fileMetadataReady)
        {
            OpenTapPluginSearch.SearchSerialized(bindTransport: false, loadInstrumentLibrary: true);
            _fileMetadataReady = true;
        }
        return Describe(InstrumentSlotCollector.CreatePlan(entry), entry.Id, overrides);
    }

    internal IReadOnlyList<EditableInstrumentSlot> Describe(TestPlan plan, string planId, IEnumerable<PlanSlotOverride> overrides)
    {
        var addresses = StationDeviceContext.SavedSlotAddresses(planId, overrides);
        var context = _discovery.ForPlan(planId, addresses);
        var resources = InstrumentSlotCollector.Collect(plan, enabledSerialOnly: true, out var enabled);
        var saved = new List<OpenTapInstrumentSlot>();
        var entries = resources.Select(resource =>
        {
            OpenTapInstrumentSlot Describe(StationDeviceContext current)
            {
                return InstrumentSlotCollector.Describe(resource, current, planId, _serial, _scripted, enabled.Contains(resource));
            }

            var slot = Describe(context);
            saved.Add(slot);
            return new EditableInstrumentSlot(slot, InstrumentResourceAccess.GetResource(resource),
                addresses.GetValueOrDefault(slot.Name), address =>
                {
                    var preview = Describe(context.WithAddress(slot.Name, address));
                    preview.SharedTimeoutConflict = InstrumentSlotCollector.HasTimeoutConflict(preview, saved.Where(other => other != slot));
                    return preview;
                });
        }).ToArray();
        InstrumentSlotCollector.UpdateSharedTimeoutWarnings(saved);
        return entries;
    }

    // Discovery may outlive a settings edit. Recheck against a fresh alias and
    // route snapshot before opening and before publishing an identity reply.
    public bool StillAllowsManagedQuery(string address, AppSettings settings, bool useMockVisa)
    {
        if (useMockVisa != _useMockVisa || !AllowsManagedQuery(address)) return false;
        try
        {
            var current = new StationSlotInventory(settings, useMockVisa);
            return current._scripted == _scripted && current._routes.SequenceEqual(_routes)
                && current.AllowsManagedQuery(address);
        }
        catch (Exception error) when (error is ArgumentException or InvalidDataException) { return false; }
    }

    // A generic VISA diagnostic cannot own a native board, including through an alias.
    public bool AllowsManagedQuery(string address)
    {
        if (_routes.Length == 0) return !_scripted;
        try
        {
            var resolved = _discovery.Resolve(_discovery.PlanId, "discovery", new("", address));
            return _discovery.Capabilities(resolved.Address) is null
                && (!_scripted || resolved.Address.StartsWith("MOCK::", StringComparison.OrdinalIgnoreCase));
        }
        catch (ArgumentException) { return false; }
    }
}

/// The authored address and the saved spelling survive alias resolution and station composition.
public sealed record EditableInstrumentSlot(OpenTapInstrumentSlot Effective, string PlanDefaultResource,
    string? OverrideResource, Func<string, OpenTapInstrumentSlot> Preview);
