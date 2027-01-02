using HardwareTest.Core.Hardware;
using HardwareTest.OpenTap.Host;
using ReactiveUI;
using ReactiveUI.SourceGenerators;

namespace HardwareTest.Features.Instruments;

public partial class DiscoveredResourceItem : ReactiveObject
{
    public required string Resource { get; init; }
    public required string Description { get; init; }
    public string Interface { get; init; } = "Other";
    public string Detail { get; init; } = string.Empty;
    public bool LooksLikeAlias { get; init; }
    public bool SupportsMessageQuery { get; init; }

    [Reactive] private string _idnRaw = string.Empty;
    [Reactive] private string _idnSummary = string.Empty;

    public string Title =>
        string.IsNullOrWhiteSpace(Description) || string.Equals(Description, Resource, StringComparison.Ordinal)
            ? Resource
            : Description;

    public string Subtitle
    {
        get
        {
            var parts = new List<string> { Interface };
            if (!string.IsNullOrWhiteSpace(Detail))
            {
                parts.Add(Detail);
            }

            if (LooksLikeAlias)
            {
                parts.Add("Alias?");
            }

            return string.Join(" · ", parts);
        }
    }

    public bool HasIdn => !string.IsNullOrWhiteSpace(IdnSummary);
}

public partial class OpenTapDiscoveredResourceItem : ReactiveObject
{
    public required string Address { get; init; }
    public required string Source { get; init; }
    public required string Kind { get; init; }
    public string Interface { get; init; } = "Other";
    public string Detail { get; init; } = string.Empty;
    public bool LooksLikeAlias { get; init; }
    public bool SupportsMessageQuery { get; init; }

    [Reactive] private string _idnRaw = string.Empty;
    [Reactive] private string _idnSummary = string.Empty;

    public string Title => Address;

    public string Subtitle
    {
        get
        {
            var parts = new List<string> { Interface, Source };
            if (!string.IsNullOrWhiteSpace(Detail))
            {
                parts.Add(Detail);
            }

            if (LooksLikeAlias)
            {
                parts.Add("Alias?");
            }

            return string.Join(" · ", parts);
        }
    }

    public bool HasIdn => !string.IsNullOrWhiteSpace(IdnSummary);
}

public partial class SlotOverrideItemViewModel : ReactiveObject
{
    private readonly Func<string, OpenTapInstrumentSlot>? _preview;
    private OpenTapInstrumentSlot _slot;
    private string? _editIssue;

    public SlotOverrideItemViewModel(
        string planId,
        string planDisplayName,
        OpenTapInstrumentSlot slot,
        string? overrideResource,
        bool useMockVisa,
        string? lastIdnSummary = null,
        string? planDefaultResource = null,
        Func<string, OpenTapInstrumentSlot>? preview = null)
    {
        PlanId = planId;
        PlanDisplayName = planDisplayName;
        SlotName = slot.Name;
        _slot = slot;
        _preview = preview;
        PlanDefaultResource = planDefaultResource ?? slot.ResourceName;
        StationSerialSlot = slot.StationSerialSlot;
        UseMockVisa = useMockVisa;
        LastIdnSummary = lastIdnSummary ?? string.Empty;
        SavedOverride = overrideResource;
        OverrideResource = overrideResource ?? string.Empty;
        PropertyChanged += (_, args) =>
        {
            if (args.PropertyName == nameof(OverrideResource))
            {
                BindingVersion++;
                if (_preview is not null)
                {
                    try
                    {
                        _slot = _preview(OverrideResource);
                        _editIssue = null;
                    }
                    catch (ArgumentException error) { _editIssue = error.Message; }
                }
                LastIdnSummary = string.Empty;
                this.RaisePropertyChanged(nameof(TypeName));
                this.RaisePropertyChanged(nameof(RoleHint));
                this.RaisePropertyChanged(nameof(ConfigurationWarning));
                this.RaisePropertyChanged(nameof(SupportsIdentityQuery));
                this.RaisePropertyChanged(nameof(EffectiveResource));
                this.RaisePropertyChanged(nameof(ConfigurationIssue));
                this.RaisePropertyChanged(nameof(StatusText));
                this.RaisePropertyChanged(nameof(Summary));
                this.RaisePropertyChanged(nameof(IsOverridden));
                this.RaisePropertyChanged(nameof(Readiness));
            }

            if (args.PropertyName == nameof(LastIdnSummary))
            {
                this.RaisePropertyChanged(nameof(HasLastIdn));
            }
        };
    }

    internal static void UpdateSharedDeviceWarnings(IEnumerable<SlotOverrideItemViewModel> program)
    {
        var rows = program.Where(item => item._editIssue is null).Select(item => (Item: item, item.ConfigurationWarning)).ToArray();
        InstrumentSlotCollector.UpdateSharedDeviceWarnings(rows.Select(row => row.Item._slot));
        foreach (var (item, previous) in rows)
        {
            if (item.ConfigurationWarning == previous) continue;
            item.RaisePropertyChanged(nameof(ConfigurationWarning));
            item.RaisePropertyChanged(nameof(StatusText));
            item.RaisePropertyChanged(nameof(Readiness));
        }
    }

    internal ProgramCatalogEntry? Program { get; init; }
    internal string? SavedOverride { get; set; }
    internal long BindingVersion { get; private set; }
    public string PlanId { get; }
    public string PlanDisplayName { get; }
    public string SlotName { get; }
    public string TypeName => _slot.TypeName;
    public string ConfigurationIssue => IsStationSerial && IsOverridden
        && !string.Equals(_slot.ResourceName, OverrideResource.Trim(), _slot.ResourceName.StartsWith("/dev/", StringComparison.Ordinal)
            ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase)
        ? "Clear the saved plan override and save changes to use the station serial mapping."
        : _editIssue ?? _slot.ConfigurationIssue;
    public string ConfigurationWarning => _editIssue is null ? _slot.ConfigurationWarning : string.Empty;
    public bool? SupportsIdentityQuery => _editIssue is null ? _slot.SupportsIdentityQuery : false;
    public string RoleHint => _slot.RoleHint;
    public string PlanDefaultResource { get; }
    public string? StationSerialSlot { get; }
    public bool IsStationSerial => !string.IsNullOrEmpty(StationSerialSlot);
    public string StationSerialHint => $"Manage the serial slot '{StationSerialSlot}' in Station Settings.";
    public bool UseMockVisa { get; }

    [Reactive] private string _overrideResource = string.Empty;
    [Reactive] private string _lastIdnSummary = string.Empty;

    public bool IsOverridden => !string.IsNullOrWhiteSpace(OverrideResource);

    public string EffectiveResource =>
        IsStationSerial || (_preview is not null && _editIssue is null) ? _slot.ResourceName
        : IsOverridden ? OverrideResource.Trim() : PlanDefaultResource;

    public StationSlotReadiness Readiness => StationReadinessEvaluator.EvaluateSlot(
        new StationSlotSnapshot
        {
            SlotName = SlotName,
            PlanId = PlanId,
            RoleHint = RoleHint,
            TypeName = TypeName,
            ConfigurationIssue = ConfigurationIssue,
            ConfigurationWarning = ConfigurationWarning,
            EffectiveResource = EffectiveResource,
        },
        UseMockVisa);

    public string StatusText => Readiness.Kind switch
    {
        StationSlotReadinessKind.Unbound => "Unbound",
        StationSlotReadinessKind.DemoOnly => "Demo only",
        StationSlotReadinessKind.ConfigurationError => "Review device configuration",
        StationSlotReadinessKind.PendingStationConfiguration => "Station commissioning pending",
        _ => IsStationSerial ? "Station mapped" : IsOverridden ? "Overridden" : "Ready",
    };

    public bool HasLastIdn => !string.IsNullOrWhiteSpace(LastIdnSummary);

    public string Summary =>
        $"{PlanDisplayName} / {SlotName} ({RoleHint}) → {EffectiveResource}";
}
