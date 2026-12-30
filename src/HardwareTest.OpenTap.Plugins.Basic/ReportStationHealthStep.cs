using HardwareTest.FormulaEngine;
using OpenTap;

namespace HardwareTest.OpenTap.Plugins.Basic;

/// Queries mock station cal and publishes age + offset Scalars (executed, never skipped).
[Display(
    "Report Station Health",
    Groups: ["HardwareTest", "Station"],
    Description: "Query mock daily self-cal and publish cal.dc.offset plus cal.age.hours.")]
public sealed class ReportStationHealthStep : RuntimeAwareTestStep
{
    public const string OffsetMetric = "cal.dc.offset";
    public const string AgeMetric = "cal.age.hours";
    public const string MeasuredSource = "measured";
    public const string CachedSource = "cached";

    [Display("Offset volts", Order: 1, Description: "Mock DC offset (queried cal).")]
    public double OffsetVolts { get; set; } = 0.002;

    [Display("Offset limit low", Order: 2)]
    public double OffsetLimitLow { get; set; } = -0.01;

    [Display("Offset limit high", Order: 3)]
    public double OffsetLimitHigh { get; set; } = 0.01;

    [Display("Age hours", Order: 4, Description: "Hours since the mock cal. 0 = just queried.")]
    public double AgeHours { get; set; }

    [Display("Max age hours", Order: 5)]
    public double MaxAgeHours { get; set; } = 24;

    [Display(
        "Result source",
        Order: 6,
        Description: "measured (queried instrument) or cached (recalled file).")]
    public string ResultSource { get; set; } = MeasuredSource;

    [Display(
        "Mock cal path",
        Order: 7,
        Description: "Optional JSON { offsetVolts, ageHours, resultSource } overlay. The step fails when it judges and cannot read this file.")]
    public string MockCalPath { get; set; } = string.Empty;

    [Display("Fail when out of band", Order: 8)]
    public bool FailWhenOutOfBand { get; set; } = true;

    public override void Run()
    {
        WaitIfPaused();
        var calibration = ReadMockFile();
        // The settings stay as they are: a value from this file must not stand in for one that the next file leaves out.
        var (offset, age) = (calibration?.OffsetVolts ?? OffsetVolts, calibration?.AgeHours ?? AgeHours);
        var source = NormalizeResultSource(calibration?.ResultSource ?? ResultSource);
        PublishScalar(OffsetMetric, offset, "V", OffsetLimitLow, OffsetLimitHigh, source);
        PublishScalar(AgeMetric, age, "h", double.NaN, MaxAgeHours, source);

        if (!FailWhenOutOfBand)
        {
            UpgradeVerdict(Verdict.Pass);
            return;
        }

        if (calibration is null)
        {
            Log.Error("The mock cal file could not be read, so the station values are unknown.");
            UpgradeVerdict(Verdict.Fail);
            return;
        }

        if (!SeriesStatistics.IsInBand(offset, OffsetLimitLow, OffsetLimitHigh))
        {
            Log.Error("{0}={1} outside [{2},{3}]", OffsetMetric, offset, OffsetLimitLow, OffsetLimitHigh);
            UpgradeVerdict(Verdict.Fail);
            return;
        }

        if (!SeriesStatistics.IsInBand(age, null, MaxAgeHours))
        {
            Log.Error("{0}={1} is not within LimitHigh={2}", AgeMetric, age, MaxAgeHours);
            UpgradeVerdict(Verdict.Fail);
            return;
        }

        UpgradeVerdict(Verdict.Pass);
    }

    private void PublishScalar(
        string name,
        double value,
        string unit,
        double limitLow,
        double limitHigh,
        string resultSource)
    {
        Results.Publish(
            "Scalar",
            ["Name", "Value", "Unit", "LimitLow", "LimitHigh", "ResultSource"],
            name,
            value,
            unit,
            limitLow,
            limitHigh,
            resultSource);
    }

    /// What the configured file holds, or null when it cannot be read as a whole. No configured file means that the step's own values apply.
    private (double? OffsetVolts, double? AgeHours, string? ResultSource)? ReadMockFile()
    {
        if (string.IsNullOrWhiteSpace(MockCalPath))
        {
            return (null, null, null);
        }

        try
        {
            using var doc = System.Text.Json.JsonDocument.Parse(File.ReadAllText(MockCalPath));
            var root = doc.RootElement;
            return (root.TryGetProperty("offsetVolts", out var offset) ? offset.GetDouble() : null,
                root.TryGetProperty("ageHours", out var age) ? age.GetDouble() : null,
                root.TryGetProperty("resultSource", out var source) && source.ValueKind == System.Text.Json.JsonValueKind.String ? source.GetString() : null);
        }
        catch (Exception ex)
        {
            Log.Warning("Could not read mock cal at {0}: {1}", MockCalPath, ex.Message);
            return null;
        }
    }

    private static string NormalizeResultSource(string? source)
        => string.Equals(source, CachedSource, StringComparison.OrdinalIgnoreCase)
            ? CachedSource
            : MeasuredSource;
}
