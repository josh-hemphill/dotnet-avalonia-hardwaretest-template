using HardwareTest.Core.Settings;
using HardwareTest.UiThreading;

namespace HardwareTest.Features.RunTest;

public partial class RunTestViewModel
{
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
