namespace HardwareTest.Core.Settings;

/// Missing fields inherit. A station can explicitly select even a built-in default.
public sealed record ReportPlotDefaults(bool? EmbedPlots = null, int? TypedCap = null,
    bool? LogFrequency = null, bool? PrioritizeAcceptance = null)
{
    // Null identifies settings outside the plot policy.
    internal bool? IsExplicit(string key) => key switch
    {
        nameof(AppSettings.EmbedPlotsInReport) => EmbedPlots.HasValue,
        nameof(AppSettings.ReportTypedPlotCap) => TypedCap.HasValue,
        nameof(AppSettings.ReportLogFrequency) => LogFrequency.HasValue,
        nameof(AppSettings.PrioritizeAcceptanceReportPlots) => PrioritizeAcceptance.HasValue,
        _ => null,
    };
}

/// Plot inputs captured by a working report revision.
public sealed record ReportPlotPolicy(bool EmbedPlots, int TypedCap, bool LogFrequency, bool PrioritizeAcceptance)
{
    public const int DefaultTypedCap = 4;
    public const int MaximumTypedCap = ProgramReportContract.MaximumTypedCap;
    public static ReportPlotPolicy Default { get; } = new(true, DefaultTypedCap, false, false);

    public static int ClampTypedCap(int value) => Math.Clamp(value, 0, MaximumTypedCap);

    public static ReportPlotPolicy FromSettings(AppSettings settings) => FromSettings(settings, null);

    public static ReportPlotPolicy FromSettings(AppSettings settings, ReportPlotDefaults? program)
    {
        if (program?.TypedCap is < 0 or > MaximumTypedCap)
            throw new InvalidDataException($"Program plot limit must be between 0 and {MaximumTypedCap}.");
        var station = settings.PlotOverrides;
        return new(station.EmbedPlots ?? program?.EmbedPlots ?? Default.EmbedPlots,
            ClampTypedCap(station.TypedCap ?? program?.TypedCap ?? Default.TypedCap),
            station.LogFrequency ?? program?.LogFrequency ?? Default.LogFrequency,
            station.PrioritizeAcceptance ?? program?.PrioritizeAcceptance ?? Default.PrioritizeAcceptance);
    }
}
