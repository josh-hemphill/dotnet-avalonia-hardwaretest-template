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
        ReportRequestWriter.Write(output, request);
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

        ReportRequestWriter.Write(output, request);

        Assert.Equal(expected, output.ToArray());
        Assert.InRange(output.LargestWrite, 1, 128 * 1024);
        var read = JsonSerializer.Deserialize(output.ToArray(), ReportWorkerJsonContext.Default.ReportWorkerRequest)!;
        Assert.Equal(text, read.TextFiles["run.json"]);
        Assert.Equal(legacy ? text : null, read.Inputs.GetValueOrDefault("runJson"));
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
