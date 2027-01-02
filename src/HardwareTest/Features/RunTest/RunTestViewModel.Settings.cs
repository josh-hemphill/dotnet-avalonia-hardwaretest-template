using HardwareTest.Core.Settings;
using HardwareTest.UiThreading;

namespace HardwareTest.Features.RunTest;

public partial class RunTestViewModel
{
    private (string Slot, string Resource)[]? _loadedSlotAssignments;

    // Capture values, since an Instruments save can replace the list or edit
    // the same settings instance. Preserve duplicate entries for load diagnostics.
    private (string Slot, string Resource)[] SlotAssignments(ProgramItemViewModel program)
        => [.. _settings.PlanSlotOverrides
            .Where(item => string.Equals(item.PlanId, program.Id, StringComparison.OrdinalIgnoreCase)
                && !string.IsNullOrWhiteSpace(item.SlotName) && !string.IsNullOrWhiteSpace(item.Resource))
            .Select(item => (Slot: item.SlotName.ToUpperInvariant(), item.Resource))
            .OrderBy(item => item.Slot, StringComparer.Ordinal)
            .ThenBy(item => item.Resource, StringComparer.Ordinal)];

    internal bool SlotAssignmentsMatch(ProgramItemViewModel program)
        => _loadedSlotAssignments is { } loaded && loaded.SequenceEqual(SlotAssignments(program));

    private void ReloadChangedAssignments()
    {
        if (IsRunning || _loadedSlotAssignments is null || ProgramSelection.SelectedProgram is not { } program
            || SlotAssignmentsMatch(program))
        {
            return;
        }

        InvalidateSelectedProgram();
        StationOverrides.ClearTemporaryBinding();
        StationOverrides.StationSlotSummary = "Station assignments changed. Reloading the selected program.";
        References.Configure(program, null);
        Observe(LoadSelectedProgramAsync());
    }

    /// Applies live settings and keeps engineer-debug in sync after save.
    private void BindLiveSettings(ISettingsStore? settingsStore, AppSettings settings)
    {
        Status = "Confirm DUT, then Run.";
        IsEngineerDebugMode = settings.IsEngineerDebugMode;
        settingsStore?.AppSettingsSaved += (_, _) => UiDispatch.Post(() =>
            {
                var engineer = settingsStore.AppSettings.IsEngineerDebugMode;
                if (engineer != IsEngineerDebugMode && (IsProgramLoading || _readyProgram is not null))
                    InvalidateSelectedProgram("Engineer/Debug mode changed. Reload programs to load the current selection in the new mode.");
                IsEngineerDebugMode = engineer;
                ReloadChangedAssignments();
                if (SessionPanel is { } panel)
                {
                    panel.RefreshRequirementFlags();
                    panel.RefreshSessionSummary();
                }
                RefreshVisaMode();
                RefreshStationHealthGate();
            }, UiScheduler);
    }
}
