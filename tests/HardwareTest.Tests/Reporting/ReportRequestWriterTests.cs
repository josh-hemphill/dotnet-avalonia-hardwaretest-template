using System.Text;
using System.Text.Json;
using HardwareTest.Reporting.Pdf;
using HardwareTest.Tests.Fixtures;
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
        var restored = ReportRequestJson.Read(output.ToArray());
        Assert.Equal(operation, restored.Operation);
        Assert.Equal(request.Template, restored.Template);
        Assert.Equal(request.TextFiles, restored.TextFiles);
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
        output.Write(Encoding.UTF8.Preamble);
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

    [Fact]
    public void Public_renderer_imports_virtual_source_and_reads_legacy_and_file_inputs_together()
    {
        const string json = """{"name":"Mètre Ω"}""";
        var assets = new TypstReportAssets("""
            #import "helper.typ": label
            #assert(label == json("run.json").name)
            #assert(sys.inputs.runJson == read("run.json"))
            #label
            """, new Dictionary<string, byte[]>());
        using var renderer = new TypstPdfRenderer();

        var pdf = renderer.Compile(assets,
            new Dictionary<string, string> { ["runJson"] = json },
            new Dictionary<string, string> { ["helper.typ"] = """#let label = "Mètre Ω" """, ["run.json"] = json });

        Assert.True(pdf.AsSpan().StartsWith("%PDF-"u8));
    }

    [Fact]
    public void Invalid_character_data_is_rejected_in_long_escaped_text()
    {
        var prefix = "{\"operation\":\"compile\",\"template\":\"" + new string('x', 17_000) + "\\n";
        var incompletePair = Encoding.UTF8.GetBytes(prefix + "\\uD800\"}");
        var error = Assert.Throws<JsonException>(() => ReportRequestJson.Read(incompletePair));
        _ = Assert.IsType<InvalidOperationException>(error.InnerException);

        // A short Unicode escape leaves room for a replacement character.
        // Reject invalid input both with and without that extra capacity.
        foreach (var padding in new[] { "", "\\u0041" })
        {
            var invalidUtf8 = Encoding.UTF8.GetBytes(prefix + padding + "x\"}");
            invalidUtf8[^3] = 0xff;
            var failure = Assert.Throws<JsonException>(() => ReportRequestJson.Read(invalidUtf8));
            Assert.Contains("Invalid UTF-8", failure.Message, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void Empty_incomplete_and_null_request_documents_are_rejected()
    {
        _ = Assert.Throws<JsonException>(() => ReportRequestJson.Read([]));
        _ = Assert.Throws<JsonException>(() => ReportRequestJson.Read("{"u8));
        _ = Assert.Throws<InvalidDataException>(() => ReportRequestJson.Read("null"u8));
    }

    [Theory]
    [InlineData(0L)]
    [InlineData(ReportWorkerLimits.MaxRequestBytes + 1)]
    public void Worker_refuses_out_of_bounds_request_files_before_dispatch(long bytes)
    {
        using var temp = new TempDataDirectory();
        var input = Directory.CreateDirectory(Path.Combine(temp.Path, ReportWorkerClient.InputDirectoryName));
        using (var file = File.Create(Path.Combine(input.FullName, ReportWorkerClient.RequestFileName)))
            file.SetLength(bytes);

        var failure = Assert.Throws<InvalidDataException>(() => ReportWorkerServer.Run(temp.Path));
        Assert.Contains("serialized input limit", failure.Message, StringComparison.Ordinal);
        Assert.False(Directory.Exists(Path.Combine(temp.Path, ReportWorkerClient.OutputDirectoryName)));
    }

    [Fact]
    public void Worker_inspects_previews_and_renders_the_same_letter_page_for_print()
    {
        using var temp = new TempDataDirectory();
        var path = Path.Combine(temp.Path, "page.pdf");
        File.WriteAllBytes(path, PdfTestFixture.CreateMinimalPdf("Report worker input"));

        Assert.Equal((612d, 792d), Assert.Single(ReportWorkerClient.InspectPdf(path)));
        var preview = Assert.Single(ReportWorkerClient.RenderPreview(path));
        var print = ReportWorkerClient.RenderPrintPage(path, 0);
        Assert.NotEmpty(preview.PngBytes);
        Assert.NotEmpty(print.PngBytes);
        Assert.True(preview.Height > preview.Width);
        Assert.True(print.Height > print.Width);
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
