using Avalonia;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using HardwareTest.Core.Runs;
using HardwareTest.Features.ReportPreview;
using HardwareTest.Reporting.Pdf;
using HardwareTest.ViewModels.Tests.Fakes;
using SkiaSharp;
using Xunit;

namespace HardwareTest.ViewModels.Tests;

public sealed partial class ReportActionTests
{
    [Fact]
    public async Task Page_navigation_rasterizes_only_the_requested_page_from_the_original_snapshot()
    {
        var store = new FileRunStore(_root);
        var run = await SeedAsync(store, "hundred-pages");
        var path = run.Reports[0].PdfPath;
        WriteHundredPages(path);
        var before = ReportDecodedImageBudget.Current;
        var requested = new List<int>();
        using var vm = new ReportPreviewViewModel(store, new FakeReportService())
        {
            UiScheduler = action => action(),
            EncodedPreviewRenderer = (snapshot, index, token) =>
            {
                requested.Add(index);
                return ReportWorkerClient.RenderPreviewPage(snapshot, index, token);
            }
        };
        await vm.LoadFromPathAsync(path);
        Assert.True(vm.PageCount == 100, vm.Status);
        Check(1);
        await File.WriteAllTextAsync(path, "%PDF-1.4 replaced after preview");
        foreach (var number in new[] { 10, 11, 25, 100, 25, 1 })
        {
            vm.PageInput = number.ToString();
            await vm.GoToPageCommand.ExecuteAsync();
            Check(number);
        }
        Assert.Equal([0, 9, 10, 24, 99, 24, 0], requested);
        vm.Dispose();
        Assert.Equal(before, ReportDecodedImageBudget.Current);

        void Check(int number)
        {
            Assert.Equal(string.Empty, vm.PageMessage);
            Assert.Equal($"Page {number} of 100", vm.PageLocation);
            Assert.Equal(number > 1, vm.HasPreviousPage);
            Assert.Equal(number < 100, vm.HasNextPage);
            var bitmap = Assert.Single(vm.Pages);
            Assert.Equal(new PixelSize((100 + number) * 2, 144), bitmap.PixelSize);
            Assert.Equal(before.Pixels + ((long)bitmap.PixelSize.Width * bitmap.PixelSize.Height),
                ReportDecodedImageBudget.Current.Pixels);
        }
    }

    [Fact]
    public async Task Page_selection_keeps_existing_batch_preview_callers_bounded()
    {
        var run = await SeedAsync(new FileRunStore(_root), "batch-pages");
        var path = run.Reports[0].PdfPath;
        WriteHundredPages(path);
        var batch = ReportWorkerClient.RenderPreview(path);
        Assert.Equal(ReportWorkerLimits.MaxPreviewPages, batch.Count);
        Assert.Equal(202, batch[0].Width);
        Assert.Equal(220, batch[^1].Width);
    }

    private static void WriteHundredPages(string path)
    {
        using var pdf = SKDocument.CreatePdf(path);
        // Each page has a distinct width. The bitmap size proves which page the worker read.
        for (var number = 1; number <= 100; number++)
        {
            pdf.BeginPage(100 + number, 72).Clear(SKColors.White);
            pdf.EndPage();
        }
        pdf.Close();
    }

    [Fact]
    public async Task Page_with_invalid_geometry_does_not_prevent_reviewing_other_pages()
    {
        var store = new FileRunStore(_root);
        var run = await SeedAsync(store, "oversized-page");
        var path = run.Reports[0].PdfPath;
        using (var pdf = SKDocument.CreatePdf(path))
        {
            foreach (var side in new[] { 72, 4000, 144 })
            {
                pdf.BeginPage(side, side).Clear(SKColors.White);
                pdf.EndPage();
            }
            pdf.Close();
        }

        using var vm = new ReportPreviewViewModel(store, new FakeReportService()) { UiScheduler = action => action() };
        await vm.LoadFromPathAsync(path);
        Assert.Equal("Page 1 of 3", vm.PageLocation);
        await vm.NextPageCommand.ExecuteAsync();
        Assert.Contains("Page 2 failed", vm.PageMessage);
        Assert.Equal("Page 1 of 3", vm.PageLocation);
        vm.PageInput = "3";
        await vm.GoToPageCommand.ExecuteAsync();
        Assert.Equal("Page 3 of 3", vm.PageLocation);
        Assert.Equal(new PixelSize(288, 288), Assert.Single(vm.Pages).PixelSize);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Page_failure_keeps_displayed_page_and_retries_the_failed_target(bool corruptPng)
    {
        var store = new FileRunStore(_root);
        var run = await SeedAsync(store, "retry-page");
        var requested = new List<int>();
        using var vm = new ReportPreviewViewModel(store, new FakeReportService())
        {
            UiScheduler = action => action(),
            EncodedPreviewRenderer = (_, index, _) =>
            {
                requested.Add(index);
                if (requested.Count == 2)
                    return corruptPng ? (100, new ReportPreviewPage([1, 2], 1, 1)) : (99, TinyPage());
                return (100, TinyPage());
            },
            PreviewBitmapDecoder = _ => TinyBitmap(),
        };
        await vm.LoadFromPathAsync(run.Reports[0].PdfPath);
        var original = Assert.Single(vm.Pages);
        foreach (var invalid in new[] { "0", "101", "bad" })
        {
            vm.PageInput = invalid;
            await vm.GoToPageCommand.ExecuteAsync();
            Assert.Contains("1 to 100", vm.PageMessage);
        }
        vm.PageInput = "11";
        await vm.GoToPageCommand.ExecuteAsync();
        Assert.True(vm.CanRetryPage);
        Assert.Contains("Page 11 failed", vm.PageMessage);
        Assert.Equal("Page 1 of 100", vm.PageLocation);
        Assert.Same(original, Assert.Single(vm.Pages));
        await vm.RetryPageCommand.ExecuteAsync();
        Assert.False(vm.CanRetryPage);
        Assert.Equal("Page 11 of 100", vm.PageLocation);
        await vm.PreviousPageCommand.ExecuteAsync();
        Assert.Equal("Page 10 of 100", vm.PageLocation);
        await vm.NextPageCommand.ExecuteAsync();
        Assert.Equal("Page 11 of 100", vm.PageLocation);
        Assert.Equal([0, 10, 10, 9, 10], requested);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Page_decode_finishing_after_close_or_switch_releases_candidate_and_snapshot(bool close)
    {
        var store = new FileRunStore(_root);
        var first = await SeedAsync(store, "page-old");
        var second = await SeedAsync(store, "page-new");
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var before = ReportDecodedImageBudget.Current;
        var calls = 0;
        var snapshot = string.Empty;
        CancellationToken rendering = default;
        using var vm = new ReportPreviewViewModel(store, new FakeReportService())
        {
            UiScheduler = action => action(),
            EncodedPreviewRenderer = (path, index, token) =>
            {
                if (index == 1) (snapshot, rendering) = (path, token);
                return (25, TinyPage());
            },
            PreviewBitmapDecoder = _ =>
            {
                if (++calls == 2)
                {
                    started.SetResult();
                    release.Task.WaitAsync(TimeSpan.FromSeconds(10)).GetAwaiter().GetResult();
                }
                return TinyBitmap();
            },
        };
        await vm.LoadFromPathAsync(first.Reports[0].PdfPath);
        var late = vm.NextPageCommand.ExecuteAsync();
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Task replacement = Task.CompletedTask;
        try
        {
            Assert.True(vm.IsBusy);
            Assert.Contains("Loading page 2", vm.PageMessage);
            Assert.Equal(1, vm.CurrentPage);
            Assert.Equal(before.Pixels + 2, ReportDecodedImageBudget.Current.Pixels);
            if (close) vm.Dispose();
            else replacement = vm.LoadFromPathAsync(second.Reports[0].PdfPath);
            Assert.True(rendering.IsCancellationRequested);
            Assert.True(File.Exists(snapshot));
        }
        finally { release.SetResult(); }
        await Task.WhenAll(late, replacement);
        Assert.False(File.Exists(snapshot));
        Assert.False(vm.IsBusy);
        Assert.Empty(vm.PageMessage);
        if (close)
        {
            Assert.Empty(vm.Pages);
            Assert.Equal(0, vm.PageCount);
        }
        else
        {
            Assert.Equal(second.Reports[0].PdfPath, vm.PdfPath);
            Assert.Equal("Page 1 of 25", vm.PageLocation);
            _ = Assert.Single(vm.Pages);
        }
        vm.Dispose();
        Assert.Equal(before, ReportDecodedImageBudget.Current);
    }

    private static ReportPreviewPage TinyPage() => new(PngEnvelope(1, 1), 1, 1);
    private static Bitmap TinyBitmap() => new WriteableBitmap(
        new PixelSize(1, 1), new Vector(96, 96), PixelFormat.Bgra8888, AlphaFormat.Premul);
}
