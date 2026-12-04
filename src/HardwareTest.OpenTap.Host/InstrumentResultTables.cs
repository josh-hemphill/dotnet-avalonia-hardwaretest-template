using System.Globalization;
using HardwareTest.Core.Runs;
using OpenTap;

namespace HardwareTest.OpenTap.Host;

internal static class InstrumentResultTables
{
    private const string Prefix = "InstrumentComponents.";
    internal const string Waveform = Prefix + "Waveform.v1";
    internal const string Envelope = Prefix + "Envelope.v1";
    internal const string Spectrum = Prefix + "Spectrum.v1";
    internal const string SpectrumCapture = Prefix + "Spectrum.v2";
    internal const string Quantity = Prefix + "Quantity.v1";
    internal const string Count = Prefix + "Count.v1";
    internal const string Boolean = Prefix + "Boolean.v1";
    internal const string Amplitude = Prefix + "Amplitude.v1";

    internal static bool IsTyped(string name) => name is Waveform or Envelope or Spectrum or SpectrumCapture or Quantity or Count or Boolean or Amplitude;

    internal static string Parameter(ResultTable table, string name)
        => Convert.ToString(table.Parameters[name], CultureInfo.InvariantCulture) ?? string.Empty;

    private static readonly string[] HostParameters =
    [
        "HardwareTestChannel", "HardwareTestDriverId", "HardwareTestHostCommissioning",
        "HardwareTestLimitLow", "HardwareTestLimitHigh", "HardwareTestSimulation"
    ];

    private static InstrumentResultProvenance Provenance(ResultTable table, TestStepRun? stepRun)
    {
        var parameters = table.Parameters.GroupBy(parameter => parameter.Name, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => Convert.ToString(group.First().Value, CultureInfo.InvariantCulture) ?? "", StringComparer.Ordinal);
        if (stepRun is not null)
        {
            // These metadata properties are snapshotted with the step execution before publication.
            foreach (var name in HostParameters)
            {
                if (stepRun.Parameters[name, "HardwareTest"] is { } value)
                    parameters[name] = Convert.ToString(value, CultureInfo.InvariantCulture) ?? string.Empty;
            }
        }

        return new(table.Name, Parameter(table, "PublicationId"), parameters);
    }

    internal static StoredSample[] Read(ResultTable table, DateTimeOffset receivedAt, TestStepRun? stepRun = null)
    {
        var metadata = Provenance(table, stepRun);
        var schemaVersion = table.Name == SpectrumCapture ? "2" : "1";
        if (!Guid.TryParse(metadata.PublicationId, out _) || Parameter(table, "SchemaVersion") != schemaVersion || table.Rows is < 1 or > 1_000_000)
            throw Invalid(table);
        var operation = Parameter(table, "Operation");
        if (string.IsNullOrWhiteSpace(operation)) throw Invalid(table);
        var samples = table.Name switch
        {
            Waveform => ReadCapture(table, "TimeSeconds", "VoltageVolts", "s", "V", "Samples"),
            Envelope => ReadCapture(table, "IntervalStartSeconds", "MinVoltageVolts", "s", "V", "MinMaxEnvelope"),
            Spectrum => ReadCapture(table, "NominalFrequencyHz", "AmplitudeDbm", "Hz", "dBm", Parameter(table, "Representation")),
            SpectrumCapture => ReadSpectrumCapture(table),
            _ => [ReadScalar(table)]
        };
        var channel = Parameter(table, "RequestedChannel");
        var configuredChannel = metadata.Parameters.GetValueOrDefault("HardwareTestChannel");
        var metric = string.IsNullOrWhiteSpace(configuredChannel) ? operation : configuredChannel;
        var low = OptionalNumber(metadata.Parameters.GetValueOrDefault("HardwareTestLimitLow"));
        var high = OptionalNumber(metadata.Parameters.GetValueOrDefault("HardwareTestLimitHigh"));
        foreach (var sample in samples)
        {
            sample.Timestamp = receivedAt;
            sample.TimestampIsHostReceipt = true;
            sample.MetricKey = sample.Channel = string.IsNullOrEmpty(channel) ? metric : $"{metric} CH{channel}";
            sample.CaptureId = sample.IsCapture ? metadata.PublicationId : null;
            sample.HistoryEnabled = false;
        }
        if (!samples[0].IsCapture && samples[0].InstrumentStatus != "Overload" && (low.HasValue || high.HasValue))
        {
            var scalar = samples[0];
            scalar.DisplayRole = "passband";
            scalar.LimitLow = low;
            scalar.LimitHigh = high;
            scalar.RowVerdict = scalar.Value < low || scalar.Value > high ? "Fail" : "Pass";
        }
        samples[0].InstrumentResult = metadata;
        return samples;
    }

    private static StoredSample[] ReadSpectrumCapture(ResultTable table)
    {
        var unit = Parameter(table, "AmplitudeUnit");
        var representation = Parameter(table, "Representation");
        if (table.Rows < 2 || unit is not ("dBm" or "dBV") || representation is not ("PointSamples" or "PeakBins"))
            throw Invalid(table);
        return ReadCapture(table, "NominalFrequencyHz", "Amplitude", "Hz", unit, representation);
    }

    private static StoredSample ReadScalar(ResultTable table)
    {
        if (table.Rows != 1) throw Invalid(table);
        var sample = new StoredSample { DisplayRole = "scalar" };
        switch (table.Name)
        {
            case Quantity:
                sample.InstrumentUnit = Column<string>(table, "Unit")[0];
                sample.Value = Column<double>(table, "Value")[0];
                sample.Unit = Column<string>(table, "UnitSymbol")[0];
                sample.InstrumentStatus = Column<string>(table, "Status")[0];
                if (sample.InstrumentStatus is not ("Valid" or "Overload")) throw Invalid(table);
                if (sample.InstrumentStatus == "Overload") sample.DisplayRole = "instrument outcome";
                break;
            case Count:
                sample.InstrumentCount = Column<uint>(table, "Count")[0];
                sample.Value = sample.InstrumentCount.Value;
                sample.Unit = "count";
                break;
            case Boolean:
                sample.InstrumentBoolean = Column<bool>(table, "Value")[0];
                sample.Value = sample.InstrumentBoolean.Value ? 1 : 0;
                sample.MetricDisplayName = "Device boolean result";
                break;
            case Amplitude:
                sample.Value = Column<double>(table, "ObservedValue")[0];
                sample.Unit = Column<string>(table, "AmplitudeUnit")[0] switch
                {
                    "Vpp" => "Vpp",
                    "Vrms" => "Vrms",
                    "Dbm" => "dBm",
                    _ => throw Invalid(table)
                };
                sample.MetricDisplayName = "Observed programmed amplitude";
                break;
        }
        if (!double.IsFinite(sample.Value)) throw Invalid(table);
        if (sample.InstrumentStatus == "Overload")
        {
            sample.InstrumentReportedValue = sample.Value;
            sample.Value = double.NaN;
        }
        return sample;
    }

    private static StoredSample[] ReadCapture(ResultTable table, string xColumn, string yColumn, string xUnit, string yUnit, string representation)
    {
        if (Parameter(table, "Representation") != representation || representation is not ("Samples" or "MinMaxEnvelope" or "PointSamples" or "PeakBins"))
            throw Invalid(table);
        var xs = Column<double>(table, xColumn);
        var ys = Column<double>(table, yColumn);
        var duration = representation == "MinMaxEnvelope" ? Column<double>(table, "DurationSeconds") : null;
        var maximum = representation == "MinMaxEnvelope" ? Column<double>(table, "MaxVoltageVolts") : null;
        var width = representation == "PeakBins" ? Positive(Parameter(table, "BinWidthHz"), table) : 0;
        var rows = new StoredSample[table.Rows];
        for (var row = 0; row < rows.Length; row++)
        {
            var x = xs[row];
            var y = ys[row];
            if (!double.IsFinite(x) || !double.IsFinite(y) || (row > 0 && x <= xs[row - 1])) throw Invalid(table);
            var start = x;
            double? end = width > 0 ? x + width : null;
            if (duration is not null)
            {
                if (!double.IsFinite(duration[row]) || duration[row] <= 0 || !double.IsFinite(maximum![row]) || maximum[row] < y)
                    throw Invalid(table);
                end = x + duration[row];
            }
            if (end is { } boundary && (!double.IsFinite(boundary) || boundary <= start)) throw Invalid(table);
            rows[row] = new()
            {
                Value = y,
                Unit = yUnit,
                IsCapture = true,
                DisplayRole = "timeseries",
                SampleIndex = row,
                CaptureCoordinate = x,
                CaptureCoordinateUnit = xUnit,
                CaptureCoordinateBasis = "InstrumentComponents " + representation,
                CaptureCoordinateEnd = end,
                CaptureMaximum = maximum?[row],
                CaptureIntervalStart = end.HasValue ? start : null
            };
        }
        return rows;
    }

    private static T[] Column<T>(ResultTable table, string name)
        => table.Columns.SingleOrDefault(column => column.Name == name)?.Data is T[] data && data.Length == table.Rows
            ? data : throw Invalid(table);

    private static double? OptionalNumber(string? value)
        => double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var number) && double.IsFinite(number) ? number : null;

    private static double Positive(string value, ResultTable table)
        => OptionalNumber(value) is > 0 and var number ? number : throw Invalid(table);

    private static InvalidDataException Invalid(ResultTable table) => new($"Invalid typed result publication: {table.Name}");
}
