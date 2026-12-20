using HardwareTest.Core.Settings;
using HardwareTest.OpenTap.Host;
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
    private enum SaveAction { Edit, KeepDuplicate, RemoveInvalid }
    private SavedSlotEntry[] _savedEntries = [];
    [Reactive] private SavedSlotEntry? _selectedDuplicate;
    [Reactive] private SavedSlotEntry? _selectedInvalid;

    public IReadOnlyList<SavedSlotEntry> DuplicateOverrides { get; private set; } = [];
    public bool HasDuplicateOverrides => DuplicateOverrides.Count > 0;
    public IReadOnlyList<SavedSlotEntry> InvalidOverrides { get; private set; } = [];
    public bool HasInvalidOverrides => InvalidOverrides.Count > 0;

    private static IEnumerable<SavedSlotEntry> Snapshot(IEnumerable<PlanSlotOverride> saved)
        => saved.Select((item, index) => new SavedSlotEntry(index + 1, item.PlanId, item.SlotName, item.Resource, item.RoleHint));

    private void ReviewSavedEntries(IEnumerable<PlanSlotOverride> saved)
    {
        // Match StationDeviceContext.SavedSlotAddresses even when the plan failed to load.
        _savedEntries = [.. Snapshot(saved)];
        SelectedDuplicate = null;
        SelectedInvalid = null;
        var programs = _savedEntries
            .Where(item => !string.IsNullOrWhiteSpace(item.Resource) && !string.IsNullOrWhiteSpace(item.SlotName))
            .GroupBy(item => item.PlanId, StringComparer.OrdinalIgnoreCase)
            .Select(plan => plan.GroupBy(item => item.SlotName, StringComparer.OrdinalIgnoreCase).ToArray());
        // Role-only entries cannot select a slot. Older interactive settings ignore
        // them, but a native deployment requires explicit assignments.
        var invalid = _savedEntries.Where(entry => !string.IsNullOrWhiteSpace(entry.Resource)
            && string.IsNullOrWhiteSpace(entry.SlotName)).ToList();
        var duplicates = new List<SavedSlotEntry>();
        foreach (var slots in programs)
        {
            foreach (var group in slots)
            {
                if (group.Count() > 1) duplicates.AddRange(group);
                invalid.AddRange(group.Where(entry => slots.Length > StationDeviceContext.MaximumEntries
                    || !StationDeviceContext.ValidStationNameOrAddress(entry.SlotName)
                    || !StationDeviceContext.ValidStationNameOrAddress(entry.Resource)));
            }
        }
        InvalidOverrides = invalid;
        DuplicateOverrides = duplicates;
        this.RaisePropertyChanged(nameof(InvalidOverrides));
        this.RaisePropertyChanged(nameof(HasInvalidOverrides));
        this.RaisePropertyChanged(nameof(DuplicateOverrides));
        this.RaisePropertyChanged(nameof(HasDuplicateOverrides));
    }

    private List<PlanSlotOverride>? PrepareSave(List<PlanSlotOverride> saved, SaveAction action)
    {
        if (action == SaveAction.Edit)
        {
            var changes = EditedOverrides(saved);
            // Validate only loaded programs. Unrelated failed loads keep their original entries.
            var visible = SlotOverrides.Select(slot => slot.PlanId).ToHashSet(StringComparer.OrdinalIgnoreCase);
            foreach (var plan in changes.Where(item => visible.Contains(item.PlanId)).GroupBy(item => item.PlanId, StringComparer.OrdinalIgnoreCase))
            {
                try { _ = StationDeviceContext.SavedSlotAddresses(plan.Key, plan); }
                catch (ArgumentException error)
                {
                    Status = $"Cannot save overrides for '{plan.Key}'. {error.Message} Correct or clear the address and retry.";
                    return null;
                }
            }
            return changes;
        }

        // Reloading the failed plan refreshes the whole catalog. Never lose or commit other drafts.
        if (SlotOverrides.Any(slot => slot.OverrideResource.Trim() != (_savedEntries.FirstOrDefault(item =>
            item.Matches(slot.PlanId, slot.SlotName) && !string.IsNullOrWhiteSpace(item.Resource))?.Resource ?? string.Empty)))
        {
            Status = "Save your other edits with Save overrides or discard them with Refresh slots, then review the saved entries.";
            return null;
        }

        if (action == SaveAction.RemoveInvalid)
        {
            if (SelectedInvalid is not { } invalid || !InvalidOverrides.Any(item => ReferenceEquals(item, invalid)))
            {
                Status = "Select an invalid saved entry to remove.";
                return null;
            }
            return [.. saved.Where((_, index) => index + 1 != invalid.Number)];
        }

        if (SelectedDuplicate is not { } keep || !DuplicateOverrides.Any(item => ReferenceEquals(item, keep)))
        {
            Status = "Select the saved entry to keep for one repeated slot.";
            return null;
        }
        if (!StationDeviceContext.ValidStationNameOrAddress(keep.SlotName)
            || !StationDeviceContext.ValidStationNameOrAddress(keep.Resource))
        {
            Status = "Choose a valid entry to keep or remove the invalid entry first.";
            return null;
        }

        var remove = DuplicateOverrides.Where(item => item != keep && item.Matches(keep.PlanId, keep.SlotName))
            .Select(item => item.Number).ToHashSet();
        return [.. saved.Where((_, index) => !remove.Contains(index + 1))];
    }
}
