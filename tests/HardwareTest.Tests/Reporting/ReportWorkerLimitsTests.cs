using HardwareTest.Reporting.Pdf;
using System.Buffers.Binary;
using Xunit;

namespace HardwareTest.Tests.Reporting;

public sealed class ReportWorkerLimitsTests
{
    [Fact]
    public void Darwin_budget_accounts_for_runtime_reservations_before_releasing_native_work()
    {
        const long gib = 1L << 30;
        Assert.Equal((ulong)(3 * gib), ReportWorkerSandbox.DarwinAddressLimit(gib / 2, gib / 8));
        Assert.Equal((ulong)(403 * gib - ReportWorkerLimits.MaxWorkerMemoryBytes),
            ReportWorkerSandbox.DarwinAddressLimit(400 * gib, gib / 8));
        Assert.Throws<InvalidOperationException>(() => ReportWorkerSandbox.DarwinAddressLimit(0, 0));
        Assert.Throws<InvalidOperationException>(() => ReportWorkerSandbox.DarwinAddressLimit(400 * gib, gib));
        Assert.Throws<OverflowException>(() => ReportWorkerSandbox.DarwinAddressLimit(long.MaxValue, gib / 8));
    }

    [Fact]
    public void Preview_rejects_extreme_page_geometry_before_rasterization()
    {
        var error = Assert.Throws<InvalidDataException>(() =>
            ReportWorkerLimits.ValidatePreviewGeometry([(100_000d, 100_000d)]));

        Assert.Contains("pixel preview limit", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Preview_rejects_aggregate_live_bitmap_budget()
    {
        var pages = Enumerable.Repeat((WidthPoints: 1000d, HeightPoints: 1000d), 9);

        var error = Assert.Throws<InvalidDataException>(() =>
            ReportWorkerLimits.ValidatePreviewGeometry(pages));

        Assert.Contains("aggregate pixel limit", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Preview_preserves_ten_ordinary_letter_pages()
    {
        var pages = Enumerable.Repeat((WidthPoints: 612d, HeightPoints: 792d), 10);

        var pixels = ReportWorkerLimits.ValidatePreviewGeometry(pages);

        Assert.Equal(19_388_160L, pixels);
        Assert.True(pixels < ReportWorkerLimits.MaxPreviewPixels);
    }

    [Fact]
    public void Printing_preserves_ordinary_letter_page()
    {
        var page = ReportWorkerLimits.ValidatePrintGeometry(612d, 792d);

        Assert.Equal((2550, 3300, 8_415_000L), page);
    }

    [Fact]
    public void Printing_rejects_extreme_page_geometry_before_rasterization()
    {
        var error = Assert.Throws<InvalidDataException>(() =>
            ReportWorkerLimits.ValidatePrintGeometry(100_000d, 100_000d));

        Assert.Contains("pixel printing limit", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Compiled_pdf_rejects_excess_page_count()
    {
        var error = Assert.Throws<InvalidDataException>(() =>
            ReportWorkerLimits.ValidatePdfInspection(
                ReportWorkerLimits.MaxCompiledPages + 1,
                ReportWorkerLimits.MaxCompiledPages + 1,
                ReportWorkerLimits.MaxCompiledPages,
                "compiled"));

        Assert.Contains("page limit", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Compile_request_preserves_normal_virtual_assets()
    {
        var request = new ReportWorkerRequest
        {
            Operation = ReportWorkerOperations.Compile,
            Template = "#import \"lib/report.typ\": render\n#render()",
            Libraries = new(StringComparer.Ordinal) { ["lib/report.typ"] = "#let render() = [ok]"u8.ToArray() },
            Inputs = new(StringComparer.Ordinal) { ["title"] = "Ordinary report" },
            TextFiles = new(StringComparer.Ordinal) { ["run.json"] = "{}" },
        };

        ReportWorkerLimits.ValidateCompileRequest(request);
    }

    [Fact]
    public void Png_validation_rejects_header_mismatch_before_decode()
    {
        var png = PngHeader(10, 20);

        var error = Assert.Throws<InvalidDataException>(() =>
            ReportPngValidator.Validate(png, 11, 20, 1024));

        Assert.Contains("dimensions", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Png_validation_rejects_animation_before_decode()
    {
        var png = PngHeader(10, 20, animated: true);

        var error = Assert.Throws<InvalidDataException>(() =>
            ReportPngValidator.Validate(png, 10, 20, 1024));

        Assert.Contains("Animated", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Decoded_reservations_release_exact_budget()
    {
        var before = ReportDecodedImageBudget.Current;
        using (ReportDecodedImageBudget.Reserve(100, 400))
        {
            var held = ReportDecodedImageBudget.Current;
            Assert.Equal(before.Pixels + 100, held.Pixels);
            Assert.Equal(before.Bytes + 400, held.Bytes);
        }

        Assert.Equal(before, ReportDecodedImageBudget.Current);
    }

    [Fact]
    public void Worker_environment_caps_managed_allocators()
    {
        var environment = ReportWorkerClient.CreateRestrictedEnvironment();

        Assert.Equal("0x10000000", environment["DOTNET_GCHeapHardLimit"]);
        Assert.Equal("0x10000000", environment["DOTNET_GCRegionRange"]);
        Assert.Equal("2", environment["DOTNET_PROCESSOR_COUNT"]);
        Assert.Equal("2", environment["RAYON_NUM_THREADS"]);
        Assert.Equal("1", environment["MALLOC_ARENA_MAX"]);
        Assert.Equal("0", environment["DOTNET_EnableDiagnostics"]);
    }

    private static byte[] PngHeader(int width, int height, bool animated = false)
    {
        var bytes = new List<byte>(64) { 137, 80, 78, 71, 13, 10, 26, 10 };
        var header = new byte[13];
        BinaryPrimitives.WriteUInt32BigEndian(header.AsSpan(0, 4), checked((uint)width));
        BinaryPrimitives.WriteUInt32BigEndian(header.AsSpan(4, 4), checked((uint)height));
        header[8] = 8;
        header[9] = 6;
        AddPngChunk(bytes, "IHDR"u8, header);
        if (animated) AddPngChunk(bytes, "acTL"u8, []);
        AddPngChunk(bytes, "IDAT"u8, []);
        AddPngChunk(bytes, "IEND"u8, []);
        return [.. bytes];
    }

    private static void AddPngChunk(List<byte> output, ReadOnlySpan<byte> type, ReadOnlySpan<byte> data)
    {
        var length = new byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(length, checked((uint)data.Length));
        output.AddRange(length);
        output.AddRange(type.ToArray());
        output.AddRange(data.ToArray());
        var crc = uint.MaxValue;
        foreach (var value in type.ToArray().Concat(data.ToArray()))
        {
            crc ^= value;
            for (var bit = 0; bit < 8; bit++)
                crc = (crc & 1) == 0 ? crc >> 1 : 0xEDB88320u ^ (crc >> 1);
        }
        BinaryPrimitives.WriteUInt32BigEndian(length, ~crc);
        output.AddRange(length);
    }
}
