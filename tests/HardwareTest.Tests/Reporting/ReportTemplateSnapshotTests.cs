using HardwareTest.Core.Reporting;
using HardwareTest.Core.Runs;
using HardwareTest.Core.Settings;
using HardwareTest.Tests.Fixtures;
using MiPdf;
using MiPdf.Text;
using Xunit;

namespace HardwareTest.Tests.Reporting;

public sealed class ReportTemplateSnapshotTests
{
    [Fact]
    public async Task Program_and_station_kinds_use_frozen_entries_and_libraries_on_regeneration()
    {
        using var temp = new TempDataDirectory();
        var store = new FileRunStore(temp.RunsDirectory);
        var programRoot = Directory.CreateDirectory(Path.Combine(temp.Path, "program")).FullName;
        var program = Write(programRoot, "reports/job.typ", "#import \"lib/entry.typ\": entry\n#entry");
        _ = Write(programRoot, "reports/lib/entry.typ", "#let entry = [Program job template]");
        _ = Write(temp.Path, "reports/job.typ", "Overridden station job");
        _ = Write(temp.Path, "reports/shift.typ", "Station shift template");
        var settings = new AppSettings
        {
            DataDirectory = temp.Path,
            ReportTemplates = new() { ["job"] = "job.typ", ["shift"] = "shift.typ" },
        };
        var run = new TestRunRecord { RunId = "frozen-templates", PlanId = "demo" };
        var runDirectory = store.GetRunDirectory(run.RunId);
        run.ReportTemplates = ReportTemplateSnapshot.Capture(runDirectory, ["job", "shift"],
            new Dictionary<string, string> { ["job"] = "reports/job.typ" }, Path.Combine(programRoot, "demo.TapPlan"), settings);

        File.WriteAllText(program, "Changed after Run");
        using var service = new TypstReportService(store, settings);
        var first = await service.GenerateReportsAsync(run, ["job", "shift"]);
        Assert.Equal(2, first.Count);
        var saved = Assert.IsType<TestRunRecord>(await store.LoadAsync(run.RunId));
        using var job = PdfDocument.Open(await service.CompileReportAsync(saved, "job"));
        using var shift = PdfDocument.Open(await service.CompileReportAsync(saved, "shift"));
        Assert.Contains("Program job template", PdfTextExtractor.ExtractText(job), StringComparison.Ordinal);
        Assert.Contains("Station shift template", PdfTextExtractor.ExtractText(shift), StringComparison.Ordinal);

        _ = Write(runDirectory, "report-assets/job/lib/entry.typ", "#let entry = [Edited evidence]");
        _ = await Assert.ThrowsAsync<InvalidDataException>(() => service.CompileReportAsync(saved, "job"));
        _ = await Assert.ThrowsAsync<InvalidDataException>(() => service.CompileReportAsync(saved, "unknown"));
    }

    [Theory]
    [InlineData("../escape.typ")]
    [InlineData("reports/../escape.typ")]
    [InlineData("/reports/absolute.typ")]
    public void Program_templates_cannot_leave_the_program_reports_directory(string path)
    {
        using var temp = new TempDataDirectory();
        _ = Assert.Throws<InvalidDataException>(() => ReportTemplateSnapshot.Capture(temp.RunsDirectory, ["job"],
            new Dictionary<string, string> { ["job"] = path }, Path.Combine(temp.Path, "demo.TapPlan"), new AppSettings()));
        Assert.False(Directory.Exists(Path.Combine(temp.RunsDirectory, ReportTemplateSnapshot.DirectoryName)));
    }

    private static string Write(string root, string relative, string source)
    {
        var path = Path.Combine(root, relative);
        _ = Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, source);
        return path;
    }
}
