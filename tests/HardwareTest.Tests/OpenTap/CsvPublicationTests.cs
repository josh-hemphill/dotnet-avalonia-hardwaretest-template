using System.Text;
using HardwareTest.Core.Runs;
using HardwareTest.OpenTap.Host;
using HardwareTest.Tests.Fixtures;
using OpenTap;
using Xunit;

namespace HardwareTest.Tests.OpenTap;

public sealed class CsvPublicationTests
{
    [Fact]
    public void Each_table_flushes_once_including_empty_tables()
    {
        using var temp = new TempDataDirectory();
        using var stream = new ObservedStream();
        var exporter = new OpenTapFileResultExporter(temp.Path) { OpenStream = _ => stream };
        var step = Guid.NewGuid();
        try
        {
            static ResultTable Table(int rows) => new("Scope", [.. Enumerable.Range(0, 12)
                .Select(i => new ResultColumn("Column" + i, Enumerable.Range(0, rows).ToArray()))]);

            exporter.WriteUntyped(step, Table(1001));

            Assert.Equal(1, stream.FlushCount);
            Assert.InRange(stream.WriteCount, 1, 200);
            var lines = Encoding.UTF8.GetString(stream.ToArray()).Split(Environment.NewLine);
            Assert.Equal(1003, lines.Length);
            Assert.Equal($"{step:D}," + string.Join(",", Enumerable.Repeat("1000", 12)), lines[^2]);

            exporter.WriteUntyped(step, Table(0));

            Assert.Equal(2, stream.FlushCount);
            Assert.EndsWith($"{step:D}" + new string(',', 12) + Environment.NewLine, Encoding.UTF8.GetString(stream.ToArray()));
        }
        finally { exporter.Close(); }
    }

    [Fact]
    public void A_reader_can_join_a_commissioned_publication_and_its_indexes_before_close()
    {
        using var temp = new TempDataDirectory();
        var exporter = new OpenTapFileResultExporter(temp.Path);
        var step = Guid.NewGuid();
        var producer = Guid.NewGuid();
        var id = Guid.NewGuid().ToString("D");
        const string definition = "{\"model\":\"fixture\"}";
        var key = new CommissioningKey("GPIB0::1::INSTR", "switch", CommissioningKey.Digest(definition));
        string Row(string table)
        {
            using var file = File.Open(Path.Combine(temp.Path, table + ".csv"), FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            using var reader = new StreamReader(file);
            Assert.NotNull(reader.ReadLine());
            var row = Assert.IsType<string>(reader.ReadLine());
            Assert.Null(reader.ReadLine());
            return row;
        }

        try
        {
            exporter.WriteLogicalSlot(step, producer, "slot,1", "switch");
            exporter.WriteLogicalSlot(step, producer, "slot,1", "switch");
            Assert.Equal($"{step:D},{producer:D},\"slot,1\",switch", Row("HardwareTest.AuthoredSlots"));

            exporter.WriteCommissioning(new(key, step, producer, id), new(1, key, definition));
            var fields = Row("InstrumentComponents.Commissioning").Split(',');
            Assert.Equal(step.ToString("D"), fields[0]);
            Assert.Equal(new CommissioningEvidence(1, key, definition),
                CommissioningEvidence.FromCsv(fields[1], fields[2], fields[3], fields[4], fields[5]));
            Assert.Equal($"{step:D},{producer:D},{id},{key.Endpoint},{key.DriverId},{key.Sha256}",
                Row("InstrumentComponents.CommissioningUses"));

            exporter.WriteInstrumentPublication(step, BooleanTable(), DateTimeOffset.UnixEpoch,
                new(InstrumentResultTables.Boolean, id, []) { Commissioning = key });
            Assert.StartsWith($"{step:D},{InstrumentResultTables.Boolean},{id},", Row("InstrumentComponents.Publications"));
            Assert.Equal($"{step:D},{id},True", Row(InstrumentResultTables.Boolean));
        }
        finally { exporter.Close(); }
    }

    [Theory]
    [InlineData("InstrumentComponents.Commissioning")]
    [InlineData("InstrumentComponents.CommissioningUses")]
    [InlineData("InstrumentComponents.Publications")]
    [InlineData(InstrumentResultTables.Boolean)]
    public void A_commissioned_flush_error_reaches_the_caller_and_close_still_releases_streams(string failingTable)
    {
        using var temp = new TempDataDirectory();
        var opened = new Dictionary<string, ObservedStream>();
        var exporter = new OpenTapFileResultExporter(temp.Path)
        {
            OpenStream = path =>
            {
                var table = Path.GetFileNameWithoutExtension(path);
                return opened[table] = new ObservedStream { FailFlush = table == failingTable };
            }
        };
        var key = new CommissioningKey("GPIB0::1::INSTR", "switch", CommissioningKey.Digest("{}"));
        var step = Guid.NewGuid();
        var id = Guid.NewGuid().ToString("D");
        try
        {
            var error = Assert.Throws<IOException>(() =>
            {
                exporter.WriteCommissioning(new(key, step, null, id), new(1, key, "{}"));
                exporter.WriteInstrumentPublication(step, BooleanTable(), DateTimeOffset.UnixEpoch,
                    new(InstrumentResultTables.Boolean, id, []) { Commissioning = key });
            });
            Assert.Equal("Injected flush failure", error.Message);
            if (failingTable == "InstrumentComponents.Commissioning")
                Assert.DoesNotContain("InstrumentComponents.CommissioningUses", opened.Keys);
            if (failingTable == "InstrumentComponents.Publications")
                Assert.DoesNotContain(InstrumentResultTables.Boolean, opened.Keys);
        }
        finally { exporter.Close(); }
        Assert.All(opened.Values, stream => Assert.False(stream.CanWrite));
    }

    [Fact]
    public void An_uncommissioned_flush_failure_remains_best_effort()
    {
        using var temp = new TempDataDirectory();
        using var stream = new ObservedStream { FailFlush = true };
        var exporter = new OpenTapFileResultExporter(temp.Path) { OpenStream = _ => stream };
        try
        {
            exporter.WriteUntyped(Guid.NewGuid(), new ResultTable("Custom", [new("Value", new[] { 1 })]));
            Assert.Equal(1, stream.FlushCount);
        }
        finally { exporter.Close(); }
        Assert.False(stream.CanWrite);
    }

    [Fact]
    public void Formula_like_headers_and_text_cells_are_inert_without_changing_csv_shape()
    {
        using var temp = new TempDataDirectory();
        var exporter = new OpenTapFileResultExporter(temp.Path);
        var step = Guid.NewGuid();
        try
        {
            exporter.WriteUntyped(step, new ResultTable("Custom",
            [
                new("=Equals", new[] { "=2+2" }),
                new("\t+Plus", new[] { "\t+2+2" }),
                new("\r\n-Minus", new[] { "\r\n-2+2" }),
                new(" @At,\"quoted\"", new[] { " @CONCAT(\"a,b\")" }),
                new("Ordinary", new[] { "ordinary text" }),
                new("Empty", new[] { string.Empty }),
                new("Number", new[] { -12.5m }),
            ]));
        }
        finally { exporter.Close(); }

        var rows = ParseCsv(File.ReadAllText(Path.Combine(temp.Path, "Custom.csv")));
        Assert.Equal(2, rows.Length);
        Assert.All(rows, row => Assert.Equal(8, row.Length));
        Assert.Equal(new[]
        {
            "StepRunId", "'=Equals", "'\t+Plus", "'\r\n-Minus", "' @At,\"quoted\"", "Ordinary", "Empty", "Number",
        }, rows[0]);
        Assert.Equal(new[]
        {
            step.ToString("D"), "'=2+2", "'\t+2+2", "'\r\n-2+2", "' @CONCAT(\"a,b\")", "ordinary text", "", "-12.5",
        }, rows[1]);
    }

    [Fact]
    public void Formula_like_metadata_cells_are_exported_as_inert_text()
    {
        using var temp = new TempDataDirectory();
        var exporter = new OpenTapFileResultExporter(temp.Path);
        var step = Guid.NewGuid();
        var producer = Guid.NewGuid();
        try
        {
            exporter.WriteLogicalSlot(step, producer, "\t=slot", " @owner,\"quoted\"");
        }
        finally { exporter.Close(); }

        var rows = ParseCsv(File.ReadAllText(Path.Combine(temp.Path, "HardwareTest.AuthoredSlots.csv")));
        Assert.Equal(2, rows.Length);
        Assert.All(rows, row => Assert.Equal(4, row.Length));
        Assert.Equal(new[] { "StepRunId", "ProducerStepId", "AuthoredLogicalSlot", "ActualOwnerSlot" }, rows[0]);
        Assert.Equal(new[] { step.ToString("D"), producer.ToString("D"), "'\t=slot", "' @owner,\"quoted\"" }, rows[1]);
    }

    private static string[][] ParseCsv(string csv)
    {
        var rows = new List<string[]>();
        var row = new List<string>();
        var field = new StringBuilder();
        var quoted = false;
        csv = csv.TrimStart('\uFEFF');

        for (var index = 0; index < csv.Length; index++)
        {
            var character = csv[index];
            if (quoted)
            {
                if (character == '"' && index + 1 < csv.Length && csv[index + 1] == '"')
                {
                    _ = field.Append('"');
                    index++;
                }
                else if (character == '"')
                {
                    quoted = false;
                }
                else
                {
                    _ = field.Append(character);
                }

                continue;
            }

            if (character == '"' && field.Length == 0)
            {
                quoted = true;
            }
            else if (character == ',')
            {
                row.Add(field.ToString());
                _ = field.Clear();
            }
            else if (character is '\r' or '\n')
            {
                if (character == '\r' && index + 1 < csv.Length && csv[index + 1] == '\n') index++;
                row.Add(field.ToString());
                _ = field.Clear();
                rows.Add([.. row]);
                row.Clear();
            }
            else
            {
                _ = field.Append(character);
            }
        }

        if (quoted) throw new InvalidDataException("CSV ended inside a quoted field.");
        if (field.Length > 0 || row.Count > 0)
        {
            row.Add(field.ToString());
            rows.Add([.. row]);
        }

        return [.. rows];
    }

    private static ResultTable BooleanTable() => new(InstrumentResultTables.Boolean, [new("Value", new[] { true })]);

    private sealed class ObservedStream : MemoryStream
    {
        public int FlushCount { get; private set; }
        public int WriteCount { get; private set; }
        public bool FailFlush { get; init; }

        public override void Write(byte[] buffer, int offset, int count)
        {
            WriteCount++;
            base.Write(buffer, offset, count);
        }

        public override void Flush()
        {
            FlushCount++;
            if (FailFlush) throw new IOException("Injected flush failure");
            base.Flush();
        }
    }
}
