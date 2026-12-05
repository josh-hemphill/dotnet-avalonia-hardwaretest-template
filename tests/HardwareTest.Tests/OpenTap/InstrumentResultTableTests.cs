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
        Assert.Equal(100.0, samples[0].CaptureIntervalStart);
        Assert.Equal(102.0, samples[0].CaptureCoordinateEnd);
        var metadata = samples[0].InstrumentResult!;
        Assert.Equal(samples[1].CaptureId, metadata.PublicationId);
        Assert.Equal("2", metadata.Parameters["SchemaVersion"]);
        Assert.Equal(unit, metadata.Parameters["AmplitudeUnit"]);
        Assert.Equal("-10", metadata.Parameters["ReferenceLevel"]);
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

    private static ResultTable SpectrumCapture(string unit, int schemaVersion)
        => new(InstrumentResultTables.SpectrumCapture,
            [new("NominalFrequencyHz", new[] { 100.0, 102.0 }), new("Amplitude", new[] { -19.0, -28.0 })],
            [new ResultParameter("SchemaVersion", schemaVersion), new ResultParameter("PublicationId", Guid.NewGuid().ToString("D")),
                new ResultParameter("Operation", "SpectrumAnalyzerFetchSpectrum"), new ResultParameter("AmplitudeUnit", unit),
                new ResultParameter("Representation", "PeakBins"), new ResultParameter("BinWidthHz", 2.0),
                new ResultParameter("ReferenceLevel", -10.0), new ResultParameter("ReportedSweepTimeSeconds", 2.5)]);

    private static ResultTable Table(string name, ResultColumn[] columns, params ResultParameter[] additional)
        => new(name, columns, [new ResultParameter("SchemaVersion", 1), new ResultParameter("PublicationId", Guid.NewGuid().ToString("D")),
            new ResultParameter("Operation", "TestFixture"), .. additional]);
}
