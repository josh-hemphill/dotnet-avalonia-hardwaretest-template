using System.Text.Json;
using HardwareTest.Reporting.Pdf;
using Xunit;

namespace HardwareTest.Tests.Reporting;

public sealed class ReportRequestWriterTests
{
    [Theory]
    [InlineData(ReportWorkerOperations.Compile)]
    [InlineData(ReportWorkerOperations.Preview)]
    public void Small_requests_keep_the_same_wire_bytes(string operation)
    {
        var request = new ReportWorkerRequest { Operation = operation };
        if (operation == ReportWorkerOperations.Compile)
        {
            request.Template = "Small report";
            request.TextFiles["run.json"] = "{}";
        }
        using var output = new MemoryStream();
        ReportRequestJson.Write(output, request);
        Assert.Equal(JsonSerializer.SerializeToUtf8Bytes(request, ReportWorkerJsonContext.Default.ReportWorkerRequest), output.ToArray());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Large_text_keeps_the_exact_wire_bytes_across_surrogate_and_escape_boundaries(bool legacy)
    {
        // A surrogate pair spans the first segment boundary. Include quote,
        // control, markup and non-ASCII characters in subsequent segments.
        var text = new string('x', (16 * 1024) - 1) + "🎛" + new string('"', 48 * 1024) + "\n\\\u0001µΩ<>&";
        var request = new ReportWorkerRequest
        {
            Operation = ReportWorkerOperations.Compile,
            Template = "#let run = json(\"run.json\")",
            Libraries = { ["lib/palette.bin"] = [0, 1, 255] },
            Inputs = { ["title"] = "Current µA" },
            TextFiles = { ["run.json"] = text },
        };
        if (legacy) request.Inputs.Add("runJson", text);
        var expected = JsonSerializer.SerializeToUtf8Bytes(request, ReportWorkerJsonContext.Default.ReportWorkerRequest);
        using var output = new MeasuringStream();

        ReportRequestJson.Write(output, request);

        Assert.Equal(expected, output.ToArray());
        Assert.InRange(output.LargestWrite, 1, 128 * 1024);
        var read = ReportRequestJson.Read(output.ToArray());
        Assert.Equal(text, read.TextFiles["run.json"]);
        Assert.Equal(legacy ? text : null, read.Inputs.GetValueOrDefault("runJson"));
    }

    [Fact]
    public void Worker_reads_long_escaped_text_with_mixed_width_characters_and_literal_escape_markers()
    {
        var input = string.Concat(Enumerable.Repeat("µ中🎛\\u0000\n\t\"Ω", 5_000));
        var request = new ReportWorkerRequest
        {
            Operation = ReportWorkerOperations.Compile,
            Template = input,
            Inputs = { ["Trace µ"] = input },
        };
        using var output = new MemoryStream();
        output.Write(System.Text.Encoding.UTF8.Preamble);
        ReportRequestJson.Write(output, request);
        var restored = ReportRequestJson.Read(output.ToArray());
        Assert.Equal(input, restored.Template);
        Assert.Equal(input, restored.Inputs["Trace µ"]);
    }

    [Fact]
    public void Large_escaped_run_survives_worker_decode_and_virtual_file_registration()
    {
        // One escaped token large enough to require a 64 MiB stream buffer.
        // Read the file as text to isolate transport from table and plot layout.
        const string row = """{"name":"Meter","value":0.125,"unit":"V","enabled":true},""";
        var json = "[" + string.Concat(Enumerable.Repeat(row, 300_000)) + "\"Ω\"]";
        var assets = new TypstReportAssets("""
            #let source = read("run.json")
            #assert(source.starts-with("[{\"name\":\"Meter\""))
            #assert(source.ends-with(",\"Ω\"]"))
            File received
            """, new Dictionary<string, byte[]>());
        var pdf = ReportWorkerClient.Compile(assets, textFiles: new Dictionary<string, string> { ["run.json"] = json });
        Assert.True(pdf.AsSpan().StartsWith("%PDF-"u8));
    }

    private sealed class MeasuringStream : MemoryStream
    {
        public int LargestWrite { get; private set; }

        public override void Write(byte[] buffer, int offset, int count)
        {
            LargestWrite = Math.Max(LargestWrite, count);
            base.Write(buffer, offset, count);
        }

        public override void Write(ReadOnlySpan<byte> buffer)
        {
            LargestWrite = Math.Max(LargestWrite, buffer.Length);
            base.Write(buffer);
        }
    }
}
