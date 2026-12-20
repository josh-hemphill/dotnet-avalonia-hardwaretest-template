using HardwareTest.Core.Reporting;
using HardwareTest.Core.Runs;
using HardwareTest.Core.Settings;
using HardwareTest.Tests.Fixtures;
using MiPdf;
using MiPdf.Text;
using Xunit;

namespace HardwareTest.Tests.Reporting;

public sealed class LegacyPlotPreviewTests
{
    [Theory]
    [InlineData(5, true)]
    [InlineData(6, true)]
    [InlineData(7, true)]
    [InlineData(5, false)]
    [InlineData(6, false)]
    [InlineData(7, false)]
    public async Task Working_copy_without_metadata_keeps_its_legacy_preview_cap(int version, bool working)
    {
        using var temp = new TempDataDirectory();
        var store = new FileRunStore(temp.RunsDirectory);
        var run = new TestRunRecord
        {
            RunId = "legacy-preview",
            SchemaVersion = version,
            Samples = [.. Enumerable.Range(0, 8).SelectMany(i => Enumerable.Range(0, 12)
                .Select(j => new StoredSample
                {
                    StepRunId = Guid.Parse("00000000-0000-0000-0000-000000000001"),
                    CaptureId = $"capture-{i}",
                    Channel = $"response-{i}",
                    IsCapture = true,
                    Unit = "dBm",
                    CaptureCoordinate = 10 + (90 * j),
                    CaptureCoordinateBasis = "PointSamples",
                    CaptureCoordinateUnit = "Hz",
                    Value = -30 + j,
                    Timestamp = DateTimeOffset.UnixEpoch,
                }))],
        };
        if (working) run.Reports.Add(new() { Kind = "STATUS", PdfPath = "status.pdf" });
        await store.SaveAsync(run);
        var stored = Assert.IsType<TestRunRecord>(await store.LoadAsync(run.RunId));
        var settings = new AppSettings { ReportTypedPlotCap = 1 };
        using var service = new TypstReportService(store, settings);
        await CheckPreview(working ? 4 : 1);
        settings.ReportTypedPlotCap = 6;
        settings.ReportLogFrequency = true;
        settings.PrioritizeAcceptanceReportPlots = true;
        await CheckPreview(working ? 4 : 6);
        Assert.Equal(version, stored.SchemaVersion);
        if (working) Assert.Null(Assert.Single(stored.Reports).PlotPolicy);
        else Assert.Empty(stored.Reports);

        async Task CheckPreview(int cap)
        {
            using var pdf = PdfDocument.Open(await service.CompileTemplateAsync(stored));
            Assert.Contains($"Rendered {cap} of 8 eligible plots.", PdfTextExtractor.ExtractText(pdf));
        }
    }
}
