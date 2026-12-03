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

    private static ResultTable Table(string name, ResultColumn[] columns, params ResultParameter[] additional)
        => new(name, columns, [new ResultParameter("SchemaVersion", 1), new ResultParameter("PublicationId", Guid.NewGuid().ToString("D")),
            new ResultParameter("Operation", "TestFixture"), .. additional]);
}
