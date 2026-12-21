using System.Globalization;
using HardwareTest.Core.Settings;
using ReactiveUI.SourceGenerators;

namespace HardwareTest.Features.Settings;

public partial class SettingsViewModel
{
    [Reactive] private bool _useProgramEmbedding;
    [Reactive] private bool _useProgramPlotCap;
    [Reactive] private bool _useProgramLogFrequency;
    [Reactive] private bool _useProgramAcceptancePriority;

    public string ReportTypedPlotCap
    {
        get;
        set
        {
            if (field != value) UseProgramPlotCap = false;
            field = value;
        }
    } = string.Empty;

    public bool ReportLogFrequency
    {
        get;
        set
        {
            if (field != value) UseProgramLogFrequency = false;
            field = value;
        }
    }

    public bool PrioritizeAcceptanceReportPlots
    {
        get;
        set
        {
            if (field != value) UseProgramAcceptancePriority = false;
            field = value;
        }
    }

    public bool CanEditReportTypedPlotCap => !_settingsStore.IsOverridden(nameof(AppSettings.ReportTypedPlotCap));
    public bool CanEditReportLogFrequency => !_settingsStore.IsOverridden(nameof(AppSettings.ReportLogFrequency));
    public bool CanEditAcceptancePlotPriority => !_settingsStore.IsOverridden(nameof(AppSettings.PrioritizeAcceptanceReportPlots));

    private void LoadReportPlotSettings(AppSettings settings)
    {
        ReportTypedPlotCap = ReportPlotPolicy.ClampTypedCap(settings.ReportTypedPlotCap).ToString(CultureInfo.InvariantCulture);
        ReportLogFrequency = settings.ReportLogFrequency;
        PrioritizeAcceptanceReportPlots = settings.PrioritizeAcceptanceReportPlots;
        var station = settings.PlotOverrides;
        UseProgramEmbedding = !station.EmbedPlots.HasValue;
        UseProgramPlotCap = !station.TypedCap.HasValue;
        UseProgramLogFrequency = !station.LogFrequency.HasValue;
        UseProgramAcceptancePriority = !station.PrioritizeAcceptance.HasValue;
    }

    // A present legacy value may have been intentional, even when it equals the built-in default.
    // Only the operator can release a station override. Preserve locked values field by field.
    private ReportPlotDefaults? ReadPlotOverrides(ReportPlotDefaults current)
    {
        var cap = current.TypedCap;
        if (CanEditReportTypedPlotCap)
        {
            if (UseProgramPlotCap) cap = null;
            else if (TryReadTypedPlotCap(out var value)) cap = value;
            else return null;
        }
        return new(
            EmbedPlotsInReportReadOnly ? current.EmbedPlots : UseProgramEmbedding ? null : EmbedPlotsInReport,
            cap,
            !CanEditReportLogFrequency ? current.LogFrequency : UseProgramLogFrequency ? null : ReportLogFrequency,
            !CanEditAcceptancePlotPriority ? current.PrioritizeAcceptance : UseProgramAcceptancePriority ? null : PrioritizeAcceptanceReportPlots);
    }

    private bool TryReadTypedPlotCap(out int value)
        => int.TryParse(ReportTypedPlotCap, NumberStyles.None, CultureInfo.InvariantCulture, out value)
            && value == ReportPlotPolicy.ClampTypedCap(value);
}
