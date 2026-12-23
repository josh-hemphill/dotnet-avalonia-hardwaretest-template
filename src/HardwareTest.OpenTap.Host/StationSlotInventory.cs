using HardwareTest.Core.Hardware;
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
    private readonly NativeGpibSimulationProfile? _profile;
    private readonly StationDeviceContext _discovery;
    private bool _fileMetadataReady;

    public StationSlotInventory(AppSettings settings, bool useMockVisa)
    {
        _useMockVisa = useMockVisa;
        _scripted = useMockVisa && settings.NativeGpibSimulation is not null;
        if (_scripted && settings.NativeGpibSimulation is { } profile)
            _profile = profile with { Scenarios = profile.Scenarios?.ToArray() };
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
                    preview.SharedDeviceWarning = InstrumentSlotCollector.SharedDeviceWarning(preview, saved.Where(other => other != slot));
                    return preview;
                });
        }).ToArray();
        InstrumentSlotCollector.UpdateSharedDeviceWarnings(saved);
        return entries;
    }

    public NativeGpibEndpoint? NativeRoute(string address) => _routes.SingleOrDefault(route => route.Address == address);

    public string? SimulationDigest(string planId) => _profile is { IsMapped: true }
        ? _profile.Scenarios?.FirstOrDefault(item => item.ProgramId == planId)?.Sha256 : _profile?.Sha256;

    // Discovery may outlive a settings edit. Recheck against a fresh alias and
    // route snapshot before opening and before publishing an identity reply.
    public bool StillAllowsManagedQuery(string address, AppSettings settings, bool useMockVisa)
    {
        if (useMockVisa != _useMockVisa || ResolveManagedQueryAddress(address) is not { } target) return false;
        try
        {
            var current = new StationSlotInventory(settings, useMockVisa);
            return current._scripted == _scripted && current._routes.SequenceEqual(_routes)
                && current.ResolveManagedQueryAddress(address) == target;
        }
        catch (Exception error) when (error is ArgumentException or InvalidDataException) { return false; }
    }

    public bool AllowsManagedQuery(string address) => ResolveManagedQueryAddress(address) is not null;

    // Resolve the original spelling through the same snapshot as the slots, even
    // on managed-only stations. Native ownership is checked before normalization.
    public string? ResolveManagedQueryAddress(string address)
    {
        if (_routes.Length == 0 && _scripted) return null;
        try
        {
            var resolved = _discovery.Resolve(_discovery.PlanId, "discovery", new("", address));
            // The discovery spelling may describe a different interface from
            // the approved target. Only the latter reaches the session factory.
            var target = VisaResourceParser.Parse(resolved.Address);
            if (!target.SupportsMessageQuery || (!_useMockVisa && target.Interface == "MOCK")) return null;
            return _discovery.Capabilities(resolved.Address) is null
                && (!_scripted || MockResourceGuard.LooksLikeMockResource(resolved.Address))
                ? resolved.Address : null;
        }
        catch (ArgumentException) { return null; }
    }
}

/// The authored address and the saved spelling survive alias resolution and station composition.
public sealed record EditableInstrumentSlot(OpenTapInstrumentSlot Effective, string PlanDefaultResource,
    string? OverrideResource, Func<string, OpenTapInstrumentSlot> Preview);
