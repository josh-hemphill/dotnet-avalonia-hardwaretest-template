using HardwareTest.OpenTap.Host;
using OpenTap;
using Xunit;

namespace HardwareTest.Tests.OpenTap;

public sealed class InstrumentResultTableTests
{
    [Fact]
    public void Scope_envelope_recovers_both_extrema_and_relative_interval_without_timestamping_either()
    {
        var received = DateTimeOffset.Parse("2026-12-03T12:34:56Z", System.Globalization.CultureInfo.InvariantCulture);
        var publication = Table(InstrumentResultTables.Envelope,
            [new("IntervalStartSeconds", new[] { -0.001, 0.001 }), new("DurationSeconds", new[] { 0.002, 0.002 }),
                new("MinVoltageVolts", new[] { -1.0, -0.5 }), new("MaxVoltageVolts", new[] { 2.0, 1.0 })],
            new ResultParameter("Representation", "MinMaxEnvelope"));
        var samples = InstrumentResultTables.Read(publication, received);
        Assert.Equal(2, samples.Length);
        Assert.All(samples, sample => Assert.True(sample.TimestampIsHostReceipt && sample.Timestamp == received));
        Assert.Equal(-0.001, samples[0].CaptureIntervalStart);
        Assert.Equal(0.001, samples[0].CaptureCoordinateEnd);
        Assert.Equal(-1, samples[0].Value);
        Assert.Equal(2, samples[0].CaptureMaximum);
        Assert.Equal(samples[0].CaptureId, samples[1].CaptureId);
        Assert.Equal("MinMaxEnvelope", samples[0].InstrumentResult!.Parameters["Representation"]);
        Assert.Null(samples[1].InstrumentResult);
    }

    [Fact]
    public void Invalid_interval_rejects_the_whole_publication_and_overload_is_not_a_gauge()
    {
        var bad = Table(InstrumentResultTables.Envelope,
            [new("IntervalStartSeconds", new[] { 0.0, 1.0 }), new("DurationSeconds", new[] { 1.0, 0.0 }),
                new("MinVoltageVolts", new[] { -1.0, -0.5 }), new("MaxVoltageVolts", new[] { 2.0, 1.0 })],
            new ResultParameter("Representation", "MinMaxEnvelope"));
        _ = Assert.Throws<InvalidDataException>(() => InstrumentResultTables.Read(bad, DateTimeOffset.UtcNow));
        var overload = Table(InstrumentResultTables.Quantity,
            [new("Value", new[] { 0.0 }), new("Unit", new[] { "Volt" }), new("UnitSymbol", new[] { "V" }), new("Status", new[] { "Overload" })]);
        var reading = Assert.Single(InstrumentResultTables.Read(overload, DateTimeOffset.UtcNow));
        Assert.Equal("Overload", reading.InstrumentStatus);
        Assert.Equal("instrument outcome", reading.DisplayRole);
        Assert.Equal("Volt", reading.InstrumentUnit);
        Assert.True(double.IsNaN(reading.Value));
        Assert.Equal(0, reading.InstrumentReportedValue);
        Assert.False(reading.HistoryEnabled);
    }

    [Theory]
    [InlineData("dBm")]
    [InlineData("dBV")]
    public void Unit_aware_spectrum_retains_amplitude_unit_peak_bins_and_provenance(string unit)
    {
        var received = DateTimeOffset.UtcNow;
        var publication = SpectrumCapture(unit, schemaVersion: 2);
        Assert.True(InstrumentResultTables.IsTyped(publication.Name));
        var samples = InstrumentResultTables.Read(publication, received);
        Assert.All(samples, sample =>
        {
            Assert.True(sample.IsCapture);
            Assert.Equal(unit, sample.Unit);
            Assert.Equal("Hz", sample.CaptureCoordinateUnit);
            Assert.Equal("InstrumentComponents PeakBins", sample.CaptureCoordinateBasis);
            Assert.Equal(received, sample.Timestamp);
            Assert.True(sample.TimestampIsHostReceipt);
        });
        Assert.Equal(-19.0, samples[0].Value);
        Assert.Equal(100.0, samples[0].CaptureCoordinate);
        Assert.All(samples, sample => Assert.Null(sample.CaptureCoordinateEnd));
        var metadata = samples[0].InstrumentResult!;
        Assert.Equal(samples[1].CaptureId, metadata.PublicationId);
        Assert.Equal("2", metadata.Parameters["SchemaVersion"]);
        Assert.Equal(unit, metadata.Parameters["AmplitudeUnit"]);
        Assert.Equal("-10", metadata.Parameters["ReferenceLevel"]);
        Assert.Equal("2", metadata.Parameters["BinWidthHz"]);
        Assert.Equal("2.5", metadata.Parameters["ReportedSweepTimeSeconds"]);
    }

    [Theory]
    [InlineData("dBV", 1)]
    [InlineData("", 2)]
    [InlineData("V", 2)]
    public void Unit_aware_spectrum_rejects_unrecognized_schema_or_unit(string unit, int schemaVersion)
        => Assert.Throws<InvalidDataException>(() => InstrumentResultTables.Read(SpectrumCapture(unit, schemaVersion), DateTimeOffset.UtcNow));

    [Fact]
    public void Legacy_spectrum_keeps_its_original_columns_and_dbm_unit()
    {
        var publication = Table(InstrumentResultTables.Spectrum,
            [new("NominalFrequencyHz", new[] { 100.0, 102.0 }), new("AmplitudeDbm", new[] { -19.0, -28.0 })],
            new ResultParameter("Representation", "PointSamples"));
        var samples = InstrumentResultTables.Read(publication, DateTimeOffset.UtcNow);
        Assert.All(samples, sample =>
        {
            Assert.Equal("dBm", sample.Unit);
            Assert.Equal("InstrumentComponents PointSamples", sample.CaptureCoordinateBasis);
            Assert.Null(sample.CaptureCoordinateEnd);
        });
    }

    [Theory]
    [InlineData("")]
    [InlineData(null)]
    [InlineData("PointSamples")]
    public void Time_trace_rejects_explicit_invalid_representation_but_accepts_omitted_legacy_field(string? representation)
    {
        var valid = TimeTrace(); Assert.Equal(2, InstrumentResultTables.Read(valid, DateTimeOffset.UtcNow).Length);
        var explicitValid = TimeTrace(new ResultParameter("Representation", "PeakBins"));
        Assert.Equal(2, InstrumentResultTables.Read(explicitValid, DateTimeOffset.UtcNow).Length);
        _ = Assert.Throws<InvalidDataException>(() => InstrumentResultTables.Read(TimeTrace(new ResultParameter("Representation", representation!)), DateTimeOffset.UtcNow));
    }
    [Theory]
    [InlineData("BogusUnit", "V", "DmmMeasureVoltageDc")]
    [InlineData("Volt", "mV", "DmmMeasureVoltageDc")]
    [InlineData("Ampere", "A", "DmmMeasureVoltageDc")]
    [InlineData("Volt", "V", "NoSuchCatalogOperation")]
    [InlineData("Volt", "V", "Identify")]
    [InlineData("Dbv", "dBm", "SpectrumAnalyzerMarkerY")]
    [InlineData("Volt", "V", "SpectrumAnalyzerMarkerY")]
    [InlineData("SpectrumLogAmplitude", "dBV", "SpectrumAnalyzerMarkerY")]
    public void Reserved_quantity_refuses_unknown_operation_wrong_kind_unit_and_symbol(string unit, string symbol, string operation)
    {
        var table = new ResultTable(InstrumentResultTables.Quantity,
            [new("Value", new[] { 1.0 }), new("Unit", new[] { unit }), new("UnitSymbol", new[] { symbol }), new("Status", new[] { "Valid" })],
            [new ResultParameter("SchemaVersion", 1), new ResultParameter("PublicationId", Guid.NewGuid().ToString("D")), new ResultParameter("Operation", operation)]);
        _ = Assert.Throws<InvalidDataException>(() => InstrumentResultTables.Read(table, DateTimeOffset.UtcNow));
    }
    [Theory]
    [InlineData("QualifiedNativeScalarConfirmed")]
    [InlineData("1")]
    public void Marker_y_rejects_dbv_for_hp3585b_scalar_only_commissioning(string commissioning)
    {
        var table = new ResultTable(InstrumentResultTables.Quantity,
            [new("Value", new[] { -42.75 }), new("Unit", new[] { "Dbv" }), new("UnitSymbol", new[] { "dBV" }), new("Status", new[] { "Valid" })],
            [new ResultParameter("SchemaVersion", 1), new ResultParameter("PublicationId", Guid.NewGuid().ToString("D")),
                new ResultParameter("Operation", "SpectrumAnalyzerMarkerY"), new ResultParameter("HardwareTestDriverId", "keysight.hp3585b"),
                new ResultParameter("HardwareTestHostCommissioning", commissioning)]);
        _ = Assert.Throws<InvalidDataException>(() => InstrumentResultTables.Read(table, DateTimeOffset.UtcNow));
    }

    [Fact]
    public void Reserved_snapshot_owns_arrays_and_refuses_unknown_or_duplicate_fields()
    {
        double[] x = [1.0, 2.0], y = [-1.0, -2.0];
        var original = Table(InstrumentResultTables.Spectrum, [new("NominalFrequencyHz", x), new("AmplitudeDbm", y)], new ResultParameter("Representation", "PointSamples"));
        var owned = InstrumentResultTables.Snapshot(original); x[0] = 99; y[0] = 100;
        Assert.Equal(-1.0, InstrumentResultTables.Read(owned, DateTimeOffset.UtcNow)[0].Value);
        Assert.True(InstrumentResultTables.IsTyped("instrumentcomponents.Future.v99"));
        _ = Assert.Throws<InvalidDataException>(() => InstrumentResultTables.Snapshot(new("instrumentcomponents.Future.v99", [new("Value", new[] { 1.0 })])));
        _ = Assert.Throws<InvalidDataException>(() => InstrumentResultTables.Snapshot(new(InstrumentResultTables.Quantity, [new("Value", new[] { 1.0 }), new("Value", new[] { 2.0 })])));
    }
    [Theory]
    [InlineData("nonexistent", null)]
    [InlineData("0", null)]
    [InlineData("01", null)]
    [InlineData("1", "{\"channel\":2}")]
    [InlineData("1", "{\"channel\":\"1\"}")]
    [InlineData("1", "{\"channel\":1,\"channel\":2}")]
    [InlineData("1", "[]")]
    [InlineData("1", "{")]
    public void Scope_rejects_invalid_channel_or_contradictory_request(string channel, string? arguments)
    {
        foreach (var envelope in new[] { false, true })
        {
            var table = Table(envelope ? InstrumentResultTables.Envelope : InstrumentResultTables.Waveform,
                envelope ? [new("IntervalStartSeconds", new[] { 0.0 }), new("DurationSeconds", new[] { 1.0 }), new("MinVoltageVolts", new[] { -1.0 }), new("MaxVoltageVolts", new[] { 1.0 })]
                    : [new("TimeSeconds", new[] { 0.0 }), new("VoltageVolts", new[] { 1.0 })],
                new ResultParameter("Representation", envelope ? "MinMaxEnvelope" : "Samples"));
            var parameters = table.Parameters.Where(parameter => parameter.Name != "RequestedChannel").ToList();
            parameters.Add(new ResultParameter("RequestedChannel", channel));
            if (arguments is not null) parameters.Add(new ResultParameter("RequestedArguments", arguments));
            var bad = new ResultTable(table.Name, table.Columns, [.. parameters]);
            _ = Assert.Throws<InvalidDataException>(() => InstrumentResultTables.Read(bad, DateTimeOffset.UtcNow));
        }
    }

    [Theory]
    [InlineData(10.0, "False", "{\"value\":1,\"maximum_error\":0.01,\"amplitude_unit\":\"Vrms\"}")]
    [InlineData(1.0, "True", null)]
    [InlineData(1.0, "False", "{\"value\":2,\"maximum_error\":0.01,\"amplitude_unit\":\"Vrms\"}")]
    [InlineData(1.0, "False", "{\"value\":1,\"maximum_error\":0.02,\"amplitude_unit\":\"Vrms\"}")]
    [InlineData(1.0, "False", "{\"value\":1,\"maximum_error\":0.01,\"amplitude_unit\":\"Vpp\"}")]
    [InlineData(1.0, "False", "{\"value\":\"1\",\"maximum_error\":0.01,\"amplitude_unit\":\"Vrms\"}")]
    public void Amplitude_rejects_tolerance_physical_claim_or_request_contradictions(double observed, string physicalClaim, string? arguments)
        => Assert.Throws<InvalidDataException>(() => InstrumentResultTables.Read(Amplitude(observed, physicalClaim, arguments), DateTimeOffset.UtcNow));

    [Fact]
    public void Amplitude_accepts_producer_request_snapshot_and_explicit_historical_shape()
    {
        foreach (var arguments in new[] { null, "{\"value\":1,\"maximum_error\":0.01,\"amplitude_unit\":\"Vrms\"}" })
        {
            var sample = Assert.Single(InstrumentResultTables.Read(Amplitude(1, "False", arguments), DateTimeOffset.UtcNow));
            Assert.Equal(1, sample.Value); Assert.Equal("Vrms", sample.Unit);
        }
    }

    private static ResultTable Amplitude(double observed, string physicalClaim, string? arguments)
        => new(InstrumentResultTables.Amplitude, [new("ObservedValue", new[] { observed }), new("AmplitudeUnit", new[] { "Vrms" })],
            [new ResultParameter("SchemaVersion", 1), new ResultParameter("PublicationId", Guid.NewGuid().ToString("D")), new ResultParameter("Operation", "FunctionGeneratorProgramAmplitude"),
             new ResultParameter("RequestedValue", 1.0), new ResultParameter("MaximumProgrammingError", 0.01), new ResultParameter("MeasuredElectricalAccuracyClaim", physicalClaim),
             .. arguments is null ? [] : new ResultParameter[]{new("RequestedArguments", arguments)}]);

    private static ResultTable TimeTrace(params ResultParameter[] extra)
        => new(InstrumentResultTables.SpectrumTime, [new("NominalTimeSeconds", new[] { 0.0, 1.0 }), new("Amplitude", new[] { -1.0, -2.0 })],
            [new ResultParameter("SchemaVersion", 1), new ResultParameter("PublicationId", Guid.NewGuid().ToString("D")),
             new ResultParameter("Operation", "SpectrumAnalyzerFetchCompletedTimeTrace"), new ResultParameter("AmplitudeUnit", "dBV"),
             new ResultParameter("TimeBasis", "NominalSweepPositions"), new ResultParameter("SampleAccurateTimingClaim", false),
             new ResultParameter("CarrierFrequencyHz", 0.0), new ResultParameter("ResolutionBandwidthHz", 10.0),
             new ResultParameter("ReferenceLevel", 0.0), new ResultParameter("DbPerDivision", 10.0),
             new ResultParameter("BinDurationSeconds", 1.0), new ResultParameter("ReportedSweepTimeSeconds", 1.0), ..extra]);

    private static ResultTable SpectrumCapture(string unit, int schemaVersion)
        => new(InstrumentResultTables.SpectrumCapture,
            [new("NominalFrequencyHz", new[] { 100.0, 102.0 }), new("Amplitude", new[] { -19.0, -28.0 })],
            [new ResultParameter("SchemaVersion", schemaVersion), new ResultParameter("PublicationId", Guid.NewGuid().ToString("D")),
                new ResultParameter("Operation", "SpectrumAnalyzerFetchSpectrum"), new ResultParameter("AmplitudeUnit", unit),
                new ResultParameter("Representation", "PeakBins"), new ResultParameter("BinWidthHz", 2.0),
                new ResultParameter("ReferenceLevel", -10.0), new ResultParameter("ReportedSweepTimeSeconds", 2.5),
                new ResultParameter("StartFrequencyHz", 100.0), new ResultParameter("StopFrequencyHz", 102.0), new ResultParameter("ResolutionBandwidthHz", 10.0), new ResultParameter("DbPerDivision", 10.0)]);

    private static ResultTable Table(string name, ResultColumn[] columns, params ResultParameter[] additional)
        => new(name, columns, [new ResultParameter("SchemaVersion", 1), new ResultParameter("PublicationId", Guid.NewGuid().ToString("D")),
            new ResultParameter("Operation", name switch { InstrumentResultTables.Quantity => "DmmMeasureVoltageDc", InstrumentResultTables.Spectrum => "SpectrumAnalyzerFetchTrace", _ => "OscilloscopeCaptureWaveform" }),
            .. name is InstrumentResultTables.Waveform or InstrumentResultTables.Envelope ? new ResultParameter[]{new("RequestedChannel", 1)} : [],
            .. name == InstrumentResultTables.Spectrum ? new ResultParameter[] { new("StartFrequencyHz", ((double[])columns[0].Data)[0]), new("StopFrequencyHz", ((double[])columns[0].Data)[^1]), new("ResolutionBandwidthHz", 10.0), new("ReferenceLevelDbm", -10.0), new("DbPerDivision", 10.0) } : [],
            .. additional]);
}
