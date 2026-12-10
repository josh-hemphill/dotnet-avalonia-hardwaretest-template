using System.Globalization;
using HardwareTest.Core.Settings;

namespace HardwareTest.Features.Settings;

public partial class SettingsViewModel
{
    public string ReportTypedPlotCap { get; set; } = string.Empty;
    public bool ReportLogFrequency { get; set; }
    public bool PrioritizeAcceptanceReportPlots { get; set; }

    public bool CanEditReportTypedPlotCap => !_settingsStore.IsOverridden(nameof(AppSettings.ReportTypedPlotCap));
    public bool CanEditReportLogFrequency => !_settingsStore.IsOverridden(nameof(AppSettings.ReportLogFrequency));
    public bool CanEditAcceptancePlotPriority => !_settingsStore.IsOverridden(nameof(AppSettings.PrioritizeAcceptanceReportPlots));

    private void LoadReportPlotSettings(AppSettings settings)
    {
        ReportTypedPlotCap = ReportPlotPolicy.ClampTypedCap(settings.ReportTypedPlotCap).ToString(CultureInfo.InvariantCulture);
        ReportLogFrequency = settings.ReportLogFrequency;
        PrioritizeAcceptanceReportPlots = settings.PrioritizeAcceptanceReportPlots;
    }

    private bool TryReadTypedPlotCap(out int value)
        => int.TryParse(ReportTypedPlotCap, NumberStyles.None, CultureInfo.InvariantCulture, out value)
            && value == ReportPlotPolicy.ClampTypedCap(value);
}
