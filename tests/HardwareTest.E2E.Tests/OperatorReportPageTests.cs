using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Threading;
using Avalonia.VisualTree;
using HardwareTest.Core.Runs;
using HardwareTest.Features.ReportPreview;
using HardwareTest.Reporting.Pdf;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace HardwareTest.E2E.Tests;

[Collection("E2E")]
public sealed class OperatorReportPageTests
{
    [AvaloniaFact]
    public async Task Page_number_enter_next_retry_and_previous_display_one_image_in_the_compact_shell()
    {
        using var shown = E2EHarness.ShowMainWindow();
        var window = shown.Window;
        window.Width = 900;
        window.Height = 600;
        window.FontSize = 20;
        shown.Main.IsNavPaneOpen = false;
        var store = E2EHarness.RequireApp().Services.GetRequiredService<IRunStore>();
        var path = Path.Combine(store.GetRunDirectory("ui-pages"), "status.pdf");
        await File.WriteAllTextAsync(path, "%PDF-1.4 synthetic");
        await store.SaveAsync(new TestRunRecord
        {
            RunId = "ui-pages",
            Reports = [new() { Kind = ReportKinds.Status, PdfPath = path }],
        });
        shown.Main.NavigateToPageId("ReportPreview");
        var vm = shown.Main.ReportPreview;
        using var bytes = new MemoryStream();
        using (var bitmap = new WriteableBitmap(new PixelSize(360, 720), new Vector(96, 96),
                   PixelFormat.Bgra8888, AlphaFormat.Premul))
        {
            bitmap.Save(bytes, PngBitmapEncoderOptions.Default);
        }

        var page = new ReportPreviewPage(bytes.ToArray(), 360, 720);
        var failOnce = true;
        vm.EncodedPreviewRenderer = (_, index, _) =>
        {
            Assert.False(Dispatcher.UIThread.CheckAccess());
            if (index == 10 && failOnce)
            {
                failOnce = false;
                throw new InvalidDataException("Synthetic page error");
            }
            return (100, page);
        };
        await vm.LoadFromPathAsync(path);
        Assert.True(vm.PageCount == 100, vm.Status);
        await E2EHarness.PumpUiAsync();
        var view = window.GetVisualDescendants().OfType<ReportPreviewView>().Single();
        var scroll = view.FindControl<ScrollViewer>("PageScroll")!;
        var input = Named<TextBox>("PDF page number");
        var next = Named<Button>("Next PDF page");
        var previous = Named<Button>("Previous PDF page");
        var retry = Named<Button>("Retry PDF page");

        await CheckPage(1);
        Assert.False(previous.IsEffectivelyEnabled);
        scroll.ScrollToEnd();
        await E2EHarness.PumpUiAsync();
        Assert.True(scroll.Offset.Y > 0);
        EnterPage("10");
        await CheckPage(10);
        Assert.Equal(0, scroll.Offset.Y);
        OperatorWorkflowUiTests.Click(next);
        await E2EHarness.WaitUntilAsync(() => retry.IsEffectivelyVisible, TimeSpan.FromSeconds(5));
        Assert.Contains("Page 11 failed", Named<TextBlock>("PDF page status").Text);
        await CheckPage(10);
        OperatorWorkflowUiTests.Click(retry);
        await CheckPage(11);
        Assert.False(retry.IsEffectivelyVisible);
        OperatorWorkflowUiTests.Click(previous);
        await CheckPage(10);
        EnterPage("100");
        await CheckPage(100);
        Assert.False(next.IsEffectivelyEnabled);

        void EnterPage(string number)
        {
            Assert.True(input.Focus());
            input.SelectAll();
            window.KeyTextInput(number);
            window.KeyPress(Key.Enter, RawInputModifiers.None, PhysicalKey.Enter, null);
            window.KeyRelease(Key.Enter, RawInputModifiers.None, PhysicalKey.Enter, null);
        }

        T Named<T>(string name) where T : Control
        {
            return view.GetVisualDescendants().OfType<T>()
                .Single(control => AutomationProperties.GetName(control) == name);
        }

        async Task CheckPage(int number)
        {
            await E2EHarness.WaitUntilAsync(() => vm.CurrentPage == number && !vm.IsBusy,
                TimeSpan.FromSeconds(5), $"Expected page {number}. {vm.PageLocation} {vm.PageMessage}");
            using var frame = window.CaptureRenderedFrame();
            Assert.NotNull(frame);
            Assert.Equal($"Page {number} of 100", Named<TextBlock>("Displayed PDF page").Text);
            var image = Assert.Single(scroll.GetVisualDescendants().OfType<Image>());
            Assert.Same(Assert.Single(vm.Pages), image.Source);
            Assert.True(scroll.Bounds.Height > 0 && image.Bounds.Height > 0);
            foreach (var control in new Control[] { input, previous, next, retry, Named<Button>("Go to PDF page") }
                         .Where(control => control.IsEffectivelyVisible))
            {
                var point = control.TranslatePoint(default, window);
                _ = Assert.NotNull(point);
                Assert.True(new Rect(window.ClientSize).Inflate(.75).Contains(new Rect(point.Value, control.Bounds.Size)));
            }
        }
    }
}
