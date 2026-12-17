using System.Globalization;
using System.Text.Json;
using HardwareTest.Core.Runs;
using HardwareTest.OpenTap.Plugins.Instruments;
using InstrumentComponents.Drivers.Catalog;
using OpenTap;

namespace HardwareTest.OpenTap.Host;

internal static class InstrumentResultTables
{
    private const string Prefix = "InstrumentComponents.";
    internal const string Waveform = Prefix + "Waveform.v1";
    internal const string Envelope = Prefix + "Envelope.v1";
    internal const string Spectrum = Prefix + "Spectrum.v1";
    internal const string SpectrumTime = Prefix + "SpectrumTime.v1";
    internal const string SpectrumCapture = Prefix + "Spectrum.v2";
    internal const string Quantity = Prefix + "Quantity.v1";
    internal const string Count = Prefix + "Count.v1";
    internal const string Boolean = Prefix + "Boolean.v1";
    internal const string Amplitude = Prefix + "Amplitude.v1";

    internal static bool IsTyped(string name) => name.StartsWith(Prefix, StringComparison.OrdinalIgnoreCase);

    internal static ResultTable Snapshot(ResultTable table) => SnapshotCore(table, workflow: false);
    internal static ResultTable SnapshotWorkflow(ResultTable table) => SnapshotCore(table, workflow: true);
    private static ResultTable SnapshotCore(ResultTable table, bool workflow)
    {
        if ((!(workflow && table.Name == "Sample") && table.Name is not (Waveform or Envelope or Spectrum or SpectrumCapture or SpectrumTime or Quantity or Count or Boolean or Amplitude))
            || table.Rows is < 1 or > 1000000)
        {
            throw Invalid(table);
        }

        var columns = table.Columns.Take(17).ToArray(); var parameters = table.Parameters.Take(257).Select(parameter => new { parameter.Name, parameter.Group, parameter.Value }).ToArray();
        if (columns.Length is < 1 or > 16 || parameters.Length > 256
            || columns.Select(c => c.Name).Distinct(StringComparer.Ordinal).Count() != columns.Length
            || parameters.Select(p => p.Name).Distinct(StringComparer.Ordinal).Count() != parameters.Length)
        {
            throw Invalid(table);
        }

        long bytes = 0; var ownedColumns = new List<ResultColumn>();
        foreach (var column in columns)
        {
            if (column.Name is null || column.Name.Length > 256 || column.Data.Length != table.Rows) throw Invalid(table);
            var data = (Array)column.Data.Clone();
            bytes += data switch
            {
                double[] => data.Length * 8L,
                float[] => data.Length * 4L,
                ulong[] or long[] => data.Length * 8L,
                uint[] or int[] => data.Length * 4L,
                bool[] => data.Length,
                string[] text => text.Sum(value => value is { Length: <= 65536 } ? (value.Length * 2L) + 8 : throw Invalid(table)),
                _ => throw Invalid(table),
            };
            if (bytes > 32000000) throw Invalid(table);
            ownedColumns.Add(new(column.Name, data));
        }
        var ownedParameters = new List<IParameter>();
        foreach (var parameter in parameters)
        {
            var value = parameter.Value;
            if (parameter.Name is null || parameter.Name.Length > 256 || parameter.Group is { Length: > 256 } || value is not (null or string or bool or byte or int or uint or long or ulong or double or float)) throw Invalid(table);
            if (value is string { Length: > 1000000 } || (value is double d && !double.IsFinite(d)) || (value is float f && !float.IsFinite(f))) throw Invalid(table);
            bytes += (parameter.Name.Length * 2L) + (value is string text ? text.Length * 2L : 16);
            if (bytes > 32000000) throw Invalid(table);
            ownedParameters.Add(new ResultParameter(parameter.Group, parameter.Name, value, ""));
        }
        return new(table.Name, [.. ownedColumns], [.. ownedParameters]);
    }

    internal static string Parameter(ResultTable table, string name)
        => Convert.ToString(table.Parameters[name], CultureInfo.InvariantCulture) ?? string.Empty;

    private static readonly string[] HostParameters =
    [
        "HardwareTestChannel", "HardwareTestDriverId", "HardwareTestHostCommissioning",
        "HardwareTestLimitLow", "HardwareTestLimitHigh", "HardwareTestMarkerLimitUnit", "HardwareTestSimulation"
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

    internal static StoredSample[] Read(ResultTable table, DateTimeOffset receivedAt, TestStepRun? stepRun = null,
        Func<CommissioningKey, CommissioningEvidence>? resolve = null)
    {
        if (table.Name is not (Waveform or Envelope or Spectrum or SpectrumCapture or SpectrumTime or Quantity or Count or Boolean or Amplitude))
            throw Invalid(table);
        var metadata = Provenance(table, stepRun);
        CommissioningEvidence? evidence = null;
        if (CommissioningKey.FromClaims(metadata.Parameters) is { } key)
        {
            evidence = resolve?.Invoke(key) ?? throw Invalid(table);
            metadata = metadata with { Commissioning = key };
        }
        var schemaVersion = table.Name == SpectrumCapture ? "2" : "1";
        if (!Guid.TryParse(metadata.PublicationId, out var publicationId) || publicationId == Guid.Empty || Parameter(table, "SchemaVersion") != schemaVersion || table.Rows is < 1 or > 1_000_000)
            throw Invalid(table);
        var operation = Parameter(table, "Operation");
        if (!Enum.TryParse<CatalogOperation>(operation, out var parsedOperation) || !Enum.IsDefined(parsedOperation) || parsedOperation.ToString() != operation) throw Invalid(table);
        var expectedKind = table.Name switch
        {
            Waveform or Envelope => ReplyKind.CalibratedWaveform,
            Spectrum => ReplyKind.SpectrumTrace,
            SpectrumCapture => ReplyKind.SpectrumCapture,
            SpectrumTime => ReplyKind.SpectrumTimeTrace,
            Quantity => ReplyKind.Quantity,
            Count => ReplyKind.Count,
            Boolean => ReplyKind.Boolean,
            Amplitude => ReplyKind.Amplitude,
            _ => throw Invalid(table),
        };
        if (parsedOperation.Describe().Result != expectedKind) throw Invalid(table);
        var expectedColumns = ExpectedColumns(table.Name);
        if (table.Columns.Length != expectedColumns.Length || expectedColumns.Any(name => table.Columns.Count(column => column.Name == name) != 1)) throw Invalid(table);
        var samples = table.Name switch
        {
            Waveform => ReadCapture(table, "TimeSeconds", "VoltageVolts", "s", "V", "Samples"),
            Envelope => ReadCapture(table, "IntervalStartSeconds", "MinVoltageVolts", "s", "V", "MinMaxEnvelope"),
            Spectrum => ReadFrequencySpectrum(table, legacy: true),
            SpectrumCapture => ReadSpectrumCapture(table),
            SpectrumTime => ReadSpectrumTime(table),
            _ => [ReadScalar(table)]
        };
        if (parsedOperation == CatalogOperation.SpectrumAnalyzerMarkerY && samples[0].Unit == "dBV"
            && DeviceDriverCatalog.IsHp3585ScalarCommissioning(evidence?.Key.DriverId ?? metadata.Parameters.GetValueOrDefault("HardwareTestDriverId"),
                evidence?.Definition ?? metadata.Parameters.GetValueOrDefault("HardwareTestHostCommissioning")))
        {
            throw Invalid(table);
        }
        var channel = Parameter(table, "RequestedChannel");
        if (table.Name is Waveform or Envelope && (!uint.TryParse(channel, NumberStyles.None, CultureInfo.InvariantCulture, out var channelNumber)
            || channelNumber == 0 || channel != channelNumber.ToString(CultureInfo.InvariantCulture)))
        {
            throw Invalid(table);
        }

        if (table.Name is Waveform or Envelope)
        {
            using var arguments = Arguments(table);
            if (arguments is not null && (!arguments.RootElement.TryGetProperty("channel", out var requestedChannel)
                || requestedChannel.ValueKind != JsonValueKind.Number || !requestedChannel.TryGetUInt32(out var requested) || requested.ToString(CultureInfo.InvariantCulture) != channel))
            {
                throw Invalid(table);
            }
        }
        var configuredChannel = metadata.Parameters.GetValueOrDefault("HardwareTestChannel");
        var metric = string.IsNullOrWhiteSpace(configuredChannel) ? operation : configuredChannel;
        double? Limit(string name)
        {
            var text = metadata.Parameters.GetValueOrDefault(name);
            return string.IsNullOrEmpty(text) || text == "Unreported" ? null : OptionalNumber(text) ?? throw Invalid(table);
        }
        var low = Limit("HardwareTestLimitLow"); var high = Limit("HardwareTestLimitHigh");
        if (low > high) throw Invalid(table);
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
            var markerLimitUnit = metadata.Parameters.GetValueOrDefault("HardwareTestMarkerLimitUnit");
            if (parsedOperation == CatalogOperation.SpectrumAnalyzerMarkerY && markerLimitUnit is not (null or "" or "dBm" or "dBV"))
                throw Invalid(table);
            if (parsedOperation == CatalogOperation.SpectrumAnalyzerMarkerY && scalar.Unit != (string.IsNullOrEmpty(markerLimitUnit) ? "dBm" : markerLimitUnit))
            {
                scalar.RowVerdict = "Fail";
            }
            else
            {
                scalar.DisplayRole = "passband";
                scalar.LimitLow = low;
                scalar.LimitHigh = high;
                scalar.RowVerdict = scalar.Value < low || scalar.Value > high ? "Fail" : "Pass";
            }
        }
        samples[0].InstrumentResult = metadata;
        return samples;
    }

    private static string[] ExpectedColumns(string name) => name switch
    {
        Waveform => ["TimeSeconds", "VoltageVolts"],
        Envelope => ["IntervalStartSeconds", "DurationSeconds", "MinVoltageVolts", "MaxVoltageVolts"],
        Spectrum => ["NominalFrequencyHz", "AmplitudeDbm"],
        SpectrumCapture => ["NominalFrequencyHz", "Amplitude"],
        SpectrumTime => ["NominalTimeSeconds", "Amplitude"],
        Quantity => ["Value", "Unit", "UnitSymbol", "Status"],
        Count => ["Count"],
        Boolean => ["Value"],
        Amplitude => ["ObservedValue", "AmplitudeUnit"],
        _ => throw new InvalidDataException("Unknown typed result schema."),
    };

    internal static ResultColumn[] OrderedColumns(ResultTable table) => [.. ExpectedColumns(table.Name).Select(name => table.Columns.Single(column => column.Name == name))];

    private static double Required(ResultTable table, string name)
        => OptionalNumber(Parameter(table, name)) ?? throw Invalid(table);
    private static double? Optional(ResultTable table, string name)
        => !table.Parameters.Any(parameter => parameter.Name == name) || Parameter(table, name) == "Unreported" ? null : Required(table, name);
    private static bool? VideoFilter(ResultTable table)
        => !table.Parameters.Any(parameter => parameter.Name == "VideoFilterEnabled") ? null : Parameter(table, "VideoFilterEnabled") switch
        { "Unreported" => null, "True" => true, "False" => false, _ => throw Invalid(table) };
    private static StoredSample[] ReadSpectrumCapture(ResultTable table) => ReadFrequencySpectrum(table, legacy: false);
    private static StoredSample[] ReadFrequencySpectrum(ResultTable table, bool legacy)
    {
        var unit = legacy ? "dBm" : Parameter(table, "AmplitudeUnit");
        var representation = Parameter(table, "Representation");
        if (unit is not ("dBm" or "dBV") || representation is not ("PointSamples" or "PeakBins")) throw Invalid(table);
        var trace = new SpectrumCapture(Column<double>(table, "NominalFrequencyHz"), Column<double>(table, legacy ? "AmplitudeDbm" : "Amplitude"),
            Required(table, "StartFrequencyHz"), Required(table, "StopFrequencyHz"), Required(table, "ResolutionBandwidthHz"), Optional(table, "VideoBandwidthHz"),
            VideoFilter(table), Required(table, legacy ? "ReferenceLevelDbm" : "ReferenceLevel"), Required(table, "DbPerDivision"),
            unit == "dBm" ? SpectrumAmplitudeUnit.Dbm : SpectrumAmplitudeUnit.Dbv,
            representation == "PeakBins" ? SpectrumRepresentation.PeakBins : SpectrumRepresentation.PointSamples,
            Optional(table, "BinWidthHz"), Optional(table, "InputImpedanceOhms"), Optional(table, "DbmCalibrationImpedanceOhms"),
            legacy ? null : Optional(table, "ReportedSweepTimeSeconds"));
        if (!trace.IsValid()) throw Invalid(table);
        return ReadCapture(table, "NominalFrequencyHz", legacy ? "AmplitudeDbm" : "Amplitude", "Hz", unit, representation);
    }

    private static StoredSample[] ReadSpectrumTime(ResultTable table)
    {
        var unit = Parameter(table, "AmplitudeUnit"); var representation = Parameter(table, "Representation");
        if (table.Rows < 2 || unit is not ("dBm" or "dBV") || (table.Parameters.Any(p => p.Name == "Representation") && representation != "PeakBins")
            || Parameter(table, "TimeBasis") != "NominalSweepPositions"
            || Parameter(table, "SampleAccurateTimingClaim") != "False")
        {
            throw Invalid(table);
        }

        double Required(string name)
        {
            return InstrumentResultTables.Required(table, name);
        }

        double? Optional(string name)
        {
            return InstrumentResultTables.Optional(table, name);
        }

        bool? filter = VideoFilter(table);
        var width = Required("BinDurationSeconds");
        var trace = new SpectrumTimeTrace(Column<double>(table, "NominalTimeSeconds"), Column<double>(table, "Amplitude"),
            Required("CarrierFrequencyHz"), SpectrumTimeBasis.NominalSweepPositions, Required("ResolutionBandwidthHz"), Optional("VideoBandwidthHz"),
            filter, Required("ReferenceLevel"), Required("DbPerDivision"), unit == "dBm" ? SpectrumAmplitudeUnit.Dbm : SpectrumAmplitudeUnit.Dbv,
            BinDurationS: width, InputImpedanceOhms: Optional("InputImpedanceOhms"), DbmCalibrationImpedanceOhms: Optional("DbmCalibrationImpedanceOhms"),
            ReportedSweepTimeSeconds: Required("ReportedSweepTimeSeconds"));
        if (!trace.IsValid()) throw Invalid(table);
        var samples = ReadCapture(table, "NominalTimeSeconds", "Amplitude", "s", unit, "PeakBins", allowMissingRepresentation: true, binWidth: width);
        foreach (var sample in samples) sample.CaptureCoordinateBasis = "InstrumentComponents NominalSweepPositions PeakBins";
        return samples;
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
                if (!Enum.TryParse<Unit>(sample.InstrumentUnit, out var physicalUnit) || !Enum.IsDefined(physicalUnit)
                    || physicalUnit.ToString() != sample.InstrumentUnit || sample.Unit != UnitSymbol(physicalUnit)
                    || !ContractValidation.PhysicalUnitMatches(Enum.Parse<CatalogOperation>(Parameter(table, "Operation")).Describe().Unit, physicalUnit))
                {
                    throw Invalid(table);
                }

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
                if (Parameter(table, "MeasuredElectricalAccuracyClaim") != "False") throw Invalid(table);
                var requested = Optional(table, "RequestedValue"); var tolerance = Optional(table, "MaximumProgrammingError");
                if (requested.HasValue != tolerance.HasValue || tolerance < 0
                    || (requested is { } target && ((sample.Unit != "dBm" && target <= 0) || Math.Abs(sample.Value - target) > tolerance!.Value))
                    || (Parameter(table, "Operation") == nameof(CatalogOperation.FunctionGeneratorProgramAmplitude) && requested is null))
                {
                    throw Invalid(table);
                }

                if (Parameter(table, "Operation") == nameof(CatalogOperation.FunctionGeneratorProgramAmplitude))
                {
                    using var arguments = Arguments(table);
                    if (arguments is not null)
                    {
                        var root = arguments.RootElement;
                        if (!root.TryGetProperty("value", out var value) || value.ValueKind != JsonValueKind.Number || !value.TryGetDouble(out var targetValue) || targetValue != requested
                            || !root.TryGetProperty("maximum_error", out var error) || error.ValueKind != JsonValueKind.Number || !error.TryGetDouble(out var maximumError) || maximumError != tolerance
                            || !root.TryGetProperty("amplitude_unit", out var unit) || unit.ValueKind != JsonValueKind.String
                            || unit.GetString() != Column<string>(table, "AmplitudeUnit")[0])
                        {
                            throw Invalid(table);
                        }
                    }
                }
                sample.MetricDisplayName = "Observed programmed amplitude";
                break;
        }
        if (!double.IsFinite(sample.Value) || (table.Name == Amplitude && sample.Unit != "dBm" && sample.Value <= 0)) throw Invalid(table);
        if (sample.InstrumentStatus == "Overload")
        {
            sample.InstrumentReportedValue = sample.Value;
            sample.Value = double.NaN;
        }
        return sample;
    }

    private static StoredSample[] ReadCapture(ResultTable table, string xColumn, string yColumn, string xUnit, string yUnit, string representation, bool allowMissingRepresentation = false, double? binWidth = null)
    {
        if (((!allowMissingRepresentation || table.Parameters.Any(p => p.Name == "Representation")) && Parameter(table, "Representation") != representation) || representation is not ("Samples" or "MinMaxEnvelope" or "PointSamples" or "PeakBins"))
            throw Invalid(table);
        var xs = Column<double>(table, xColumn);
        var ys = Column<double>(table, yColumn);
        var duration = representation == "MinMaxEnvelope" ? Column<double>(table, "DurationSeconds") : null;
        var maximum = representation == "MinMaxEnvelope" ? Column<double>(table, "MaxVoltageVolts") : null;
        if (duration is { } bins && (table.Rows > 500000 || bins.Any(value => value != bins[0]))) throw Invalid(table);
        // Frequency publications contain nominal positions, including the reported stop.
        // Keep the reported width in provenance without inventing a physical endpoint.
        var width = representation == "PeakBins" && xUnit != "Hz" ? binWidth ?? Positive(Parameter(table, "BinWidthHz"), table) : 0;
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

    private static JsonDocument? Arguments(ResultTable table)
    {
        var text = Parameter(table, "RequestedArguments");
        if (text is "" or "Unreported") return null; // Original schema producers did not carry a request snapshot.
        try
        {
            var document = JsonDocument.Parse(text, new JsonDocumentOptions { MaxDepth = 8 });
            if (document.RootElement.ValueKind != JsonValueKind.Object) { document.Dispose(); throw Invalid(table); }
            var properties = document.RootElement.EnumerateObject().ToArray();
            if (properties.Length > 32 || properties.Select(property => property.Name).Distinct(StringComparer.Ordinal).Count() != properties.Length)
            { document.Dispose(); throw Invalid(table); }
            return document;
        }
        catch (JsonException) { throw Invalid(table); }
    }

    private static string UnitSymbol(Unit unit) => UnitSymbols.Symbol(unit);

    private static T[] Column<T>(ResultTable table, string name)
        => table.Columns.SingleOrDefault(column => column.Name == name)?.Data is T[] data && data.Length == table.Rows
            ? data : throw Invalid(table);

    private static double? OptionalNumber(string? value)
        => double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var number) && double.IsFinite(number) ? number : null;

    private static double Positive(string value, ResultTable table)
        => OptionalNumber(value) is > 0 and var number ? number : throw Invalid(table);

    private static InvalidDataException Invalid(ResultTable table) => new($"Invalid typed result publication: {table.Name}");
}
