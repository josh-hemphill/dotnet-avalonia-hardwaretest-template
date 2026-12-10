namespace HardwareTest.Core.Settings;

/// Plot inputs captured by a working report revision.
public sealed record ReportPlotPolicy(bool EmbedPlots, int TypedCap, bool LogFrequency, bool PrioritizeAcceptance)
{
    public const int DefaultTypedCap = 4;
    public const int MaximumTypedCap = 64;

    public static int ClampTypedCap(int value) => Math.Clamp(value, 0, MaximumTypedCap);

    public static ReportPlotPolicy FromSettings(AppSettings settings)
        => new(settings.EmbedPlotsInReport, ClampTypedCap(settings.ReportTypedPlotCap),
            settings.ReportLogFrequency, settings.PrioritizeAcceptanceReportPlots);
}
