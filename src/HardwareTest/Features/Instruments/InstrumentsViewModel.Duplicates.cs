using HardwareTest.Core.Settings;
using ReactiveUI;
using ReactiveUI.SourceGenerators;

namespace HardwareTest.Features.Instruments;

/// Immutable copies let the operator distinguish even identical entries and detect stale reviews.
public sealed record SavedSlotEntry(int Number, string PlanId, string SlotName, string Resource, string RoleHint)
{
    public string Description => $"#{Number} · {PlanId} / {SlotName} → {Resource}"
        + (string.IsNullOrWhiteSpace(RoleHint) ? string.Empty : $" ({RoleHint})");

    internal bool Matches(string planId, string slotName)
        => StringComparer.OrdinalIgnoreCase.Equals(PlanId, planId)
            && StringComparer.OrdinalIgnoreCase.Equals(SlotName, slotName);
}

public partial class InstrumentsViewModel
{
    private SavedSlotEntry[] _savedEntries = [];
    [Reactive] private SavedSlotEntry? _selectedDuplicate;

    public IReadOnlyList<SavedSlotEntry> DuplicateOverrides { get; private set; } = [];
    public bool HasDuplicateOverrides => DuplicateOverrides.Count > 0;

    private static IEnumerable<SavedSlotEntry> Snapshot(IEnumerable<PlanSlotOverride> saved)
        => saved.Select((item, index) => new SavedSlotEntry(index + 1, item.PlanId, item.SlotName, item.Resource, item.RoleHint));

    private void ReviewSavedEntries(IEnumerable<PlanSlotOverride> saved)
    {
        // Match StationDeviceContext.SavedSlotAddresses even when the plan failed to load.
        _savedEntries = [.. Snapshot(saved)];
        SelectedDuplicate = null;
        DuplicateOverrides = _savedEntries
            .Where(item => !string.IsNullOrWhiteSpace(item.Resource) && !string.IsNullOrWhiteSpace(item.SlotName))
            .GroupBy(item => item.PlanId, StringComparer.OrdinalIgnoreCase)
            .SelectMany(plan => plan.GroupBy(item => item.SlotName, StringComparer.OrdinalIgnoreCase))
            .Where(group => group.Count() > 1)
            .SelectMany(group => group)
            .ToArray();
        this.RaisePropertyChanged(nameof(DuplicateOverrides));
        this.RaisePropertyChanged(nameof(HasDuplicateOverrides));
    }

    private List<PlanSlotOverride>? ResolveDuplicate(List<PlanSlotOverride> saved)
    {
        if (SelectedDuplicate is not { } keep || !DuplicateOverrides.Any(item => ReferenceEquals(item, keep)))
        {
            Status = "Select the saved entry to keep for one repeated slot.";
            return null;
        }

        // Reloading the failed plan refreshes the whole catalog. Never lose or commit other drafts.
        if (SlotOverrides.Any(slot => slot.OverrideResource.Trim() != (_savedEntries.FirstOrDefault(item =>
            item.Matches(slot.PlanId, slot.SlotName) && !string.IsNullOrWhiteSpace(item.Resource))?.Resource ?? string.Empty)))
        {
            Status = "Save your other edits with Save overrides or discard them with Refresh slots, then choose the entry to keep.";
            return null;
        }

        var remove = DuplicateOverrides.Where(item => item != keep && item.Matches(keep.PlanId, keep.SlotName))
            .Select(item => item.Number).ToHashSet();
        return [.. saved.Where((_, index) => !remove.Contains(index + 1))];
    }
}
