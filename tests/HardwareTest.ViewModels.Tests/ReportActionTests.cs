using System.Buffers.Binary;
using System.Text.Json;
using Avalonia;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Skia;
using HardwareTest.Core.Credentials;
using HardwareTest.Core.Reporting;
using HardwareTest.Core.Runs;
using HardwareTest.Core.Serialization;
using HardwareTest.Core.Settings;
using HardwareTest.Core.Storage;
using HardwareTest.Features.ReportPreview;
using HardwareTest.Features.Results;
using HardwareTest.Reporting;
using HardwareTest.Reporting.Pdf;
using HardwareTest.ViewModels.Tests.Fakes;
using Xunit;

namespace HardwareTest.ViewModels.Tests;

public sealed partial class ReportActionTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "report-actions-" + Guid.NewGuid().ToString("N"));

    static ReportActionTests() => SkiaPlatform.Initialize(new SkiaOptions());

    [Fact]
    public async Task Diagnostic_preview_can_save_an_unsigned_copy_but_never_requests_a_badge()
    {
        var store = new FileRunStore(_root);
        var path = Path.Combine(store.GetRunDirectory("diagnostic"), "status.pdf");
        await File.WriteAllBytesAsync(path, "%PDF-1.4 mock report"u8.ToArray());
        var run = new TestRunRecord
        {
            RunId = "diagnostic",
            ExecutionScope = RunExecutionScopes.DiagnosticSelection,
            Reports = [new() { Kind = ReportKinds.Status, PdfPath = path }],
        };
        await store.SaveAsync(run);
        var settings = new AppSettings { RequireAttestationBeforeExport = true, AllowPresenceInLieuOfSigning = true };
        var service = new FixtureReportAttestationService(new MockOperatorCredentialBroker(), store, settings);
        var actions = new Actions(Path.Combine(_root, "copy.pdf"));
        var vm = new ReportPreviewViewModel(store, new FakeReportService(), attestation: service, printer: actions,
            desktop: actions, settings: settings)
        { UiScheduler = action => action(), PreviewRenderer = _ => [] };
        await vm.LoadFromPathAsync(path);
        Assert.Equal(path, vm.PdfPath);
        await vm.SignCommand.ExecuteAsync();
        Assert.False(vm.ShowSigningPrompt);
        Assert.Contains("unsigned", vm.Status);
        await vm.SaveCopyCommand.ExecuteAsync();
        Assert.False(ReportAttestationService.PathEquals(path, Assert.Single(actions.Saves)));
        Assert.Equal(await File.ReadAllBytesAsync(path), Assert.Single(actions.SaveBytes));
        Assert.Empty((await store.LoadAsync(run.RunId))!.Attestations);
    }

    [Fact]
    public async Task Standalone_sign_creates_revision_and_previews_without_print_or_save()
    {
        var (run, vm, actions, _) = await SetupAsync();
        await vm.SignCommand.ExecuteAsync();
        Assert.True(vm.ShowSigningPrompt);
        Assert.Equal("Sign report", vm.SignButtonLabel);
        await vm.SignAndContinueCommand.ExecuteAsync();
        var loaded = (await new FileRunStore(_root).LoadAsync(run.RunId))!;
        var issued = ReportRevisions.Latest(loaded, ReportKinds.Certification)!;
        Assert.Equal(issued.PdfPath, vm.PdfPath);
        Assert.Contains("Digitally signed", vm.ReportSummary);
        Assert.Empty(actions.Prints);
        Assert.Empty(actions.Saves);
    }

    [Fact]
    public async Task Dimension_mismatch_keeps_active_report_without_entering_decoder()
    {
        var store = new FileRunStore(_root);
        var first = await SeedAsync(store, "preview-a");
        var second = await SeedAsync(store, "preview-b");
        var decodeCalls = 0;
        var vm = new ReportPreviewViewModel(store, new FakeReportService())
        {
            UiScheduler = action => action(),
            EncodedPreviewRenderer = (_, _, _) =>
                (1, new ReportPreviewPage(PngEnvelope(1, 1), decodeCalls == 1 ? 2 : 1, 1)),
            PreviewBitmapDecoder = page =>
            {
                decodeCalls++;
                return new WriteableBitmap(new PixelSize(page.Width, page.Height), new Vector(96, 96),
                    PixelFormat.Bgra8888, AlphaFormat.Premul);
            },
        };
        await vm.LoadFromPathAsync(first.Reports[0].PdfPath);
        Assert.Equal(1, decodeCalls);

        await vm.LoadFromPathAsync(second.Reports[0].PdfPath);

        Assert.Equal(1, decodeCalls);
        Assert.Equal(first.Reports[0].PdfPath, vm.PdfPath);
        _ = Assert.Single(vm.Pages);
        vm.Dispose();
    }

    [Fact]
    public async Task Malformed_png_keeps_active_report_without_entering_decoder()
    {
        var store = new FileRunStore(_root);
        var first = await SeedAsync(store, "malformed-a");
        var second = await SeedAsync(store, "malformed-b");
        var decodeCalls = 0;
        var vm = new ReportPreviewViewModel(store, new FakeReportService())
        {
            UiScheduler = action => action(),
            EncodedPreviewRenderer = (_, _, _) => decodeCalls == 1
                ? (1, new ReportPreviewPage([1, 2, 3], 1, 1))
                : (1, new ReportPreviewPage(PngEnvelope(1, 1), 1, 1)),
            PreviewBitmapDecoder = page =>
            {
                decodeCalls++;
                return new WriteableBitmap(new PixelSize(page.Width, page.Height), new Vector(96, 96),
                    PixelFormat.Bgra8888, AlphaFormat.Premul);
            },
        };
        await vm.LoadFromPathAsync(first.Reports[0].PdfPath);

        await vm.LoadFromPathAsync(second.Reports[0].PdfPath);

        Assert.Equal(1, decodeCalls);
        Assert.Equal(first.Reports[0].PdfPath, vm.PdfPath);
        _ = Assert.Single(vm.Pages);
        vm.Dispose();
    }

    [Fact]
    public async Task Over_limit_page_keeps_active_report_without_entering_decoder()
    {
        var store = new FileRunStore(_root);
        var first = await SeedAsync(store, "page-limit-a");
        var second = await SeedAsync(store, "page-limit-b");
        var decodeCalls = 0;
        var vm = new ReportPreviewViewModel(store, new FakeReportService())
        {
            UiScheduler = action => action(),
            EncodedPreviewRenderer = (_, _, _) => decodeCalls == 1
                ? (1, new ReportPreviewPage(PngEnvelope(5000, 4000), 5000, 4000))
                : (1, new ReportPreviewPage(PngEnvelope(1, 1), 1, 1)),
            PreviewBitmapDecoder = page =>
            {
                decodeCalls++;
                return new WriteableBitmap(new PixelSize(page.Width, page.Height), new Vector(96, 96),
                    PixelFormat.Bgra8888, AlphaFormat.Premul);
            },
        };
        await vm.LoadFromPathAsync(first.Reports[0].PdfPath);

        await vm.LoadFromPathAsync(second.Reports[0].PdfPath);

        Assert.Equal(1, decodeCalls);
        Assert.Equal(first.Reports[0].PdfPath, vm.PdfPath);
        _ = Assert.Single(vm.Pages);
        vm.Dispose();
    }

    [Fact]
    public async Task Cumulative_limit_keeps_active_report_without_entering_decoder()
    {
        var store = new FileRunStore(_root);
        var first = await SeedAsync(store, "aggregate-limit-a");
        var second = await SeedAsync(store, "aggregate-limit-b");
        var decodeCalls = 0;
        var vm = new ReportPreviewViewModel(store, new FakeReportService())
        {
            UiScheduler = action => action(),
            EncodedPreviewRenderer = (_, _, _) => (10, new ReportPreviewPage(PngEnvelope(1, 1), 1, 1)),
            PreviewBitmapDecoder = page =>
            {
                decodeCalls++;
                return new WriteableBitmap(new PixelSize(page.Width, page.Height), new Vector(96, 96),
                    PixelFormat.Bgra8888, AlphaFormat.Premul);
            },
        };
        await vm.LoadFromPathAsync(first.Reports[0].PdfPath);

        var remainingPixels = ReportWorkerLimits.MaxPreviewPixels - 1;
        using var otherPreviews = ReportDecodedImageBudget.ReservePreview(remainingPixels, remainingPixels * 4);
        await vm.LoadFromPathAsync(second.Reports[0].PdfPath);

        Assert.Equal(1, decodeCalls);
        Assert.Equal(first.Reports[0].PdfPath, vm.PdfPath);
        _ = Assert.Single(vm.Pages);
        vm.Dispose();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Replacement_within_valid_role_cannot_change_displayed_action_bytes(bool save)
    {
        var store = new FileRunStore(_root);
        var run = await SeedAsync(store, "displayed");
        var actions = new Actions(Path.Combine(_root, "different.pdf"));
        using var vm = new ReportPreviewViewModel(store, new FakeReportService(), printer: actions, desktop: actions)
        {
            UiScheduler = action => action(),
            PreviewRenderer = _ => [],
        };
        var path = run.Reports[0].PdfPath;
        await vm.LoadFromPathAsync(path);
        Assert.Equal(path, vm.PdfPath);
        await File.AppendAllTextAsync(path, "% changed after preview");
        if (save) await vm.SaveCopyCommand.ExecuteAsync();
        else await vm.PrintCommand.ExecuteAsync();
        Assert.Empty(actions.Saves);
        Assert.Empty(actions.Prints);
        Assert.False(File.Exists(actions.Destination));
        Assert.Contains("changed", vm.Status, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Failed_issued_preview_cannot_authorize_a_pending_action(bool save)
    {
        var store = new FileRunStore(_root);
        var run = await SeedAsync(store, "failed-issue-preview");
        var settings = new AppSettings { RequireAttestationBeforeExport = true };
        var service = new FixtureReportAttestationService(new MockOperatorCredentialBroker(canSign: true), store, settings);
        var actions = new Actions(Path.Combine(_root, "copy.pdf"));
        var renders = 0;
        using var vm = new ReportPreviewViewModel(store, new FakeReportService(), attestation: service,
            printer: actions, desktop: actions, settings: settings)
        {
            UiScheduler = action => action(),
            PreviewRenderer = _ => ++renders == 1 ? [] : throw new InvalidDataException("controlled preview failure"),
        };
        var path = run.Reports[0].PdfPath;
        await vm.LoadFromPathAsync(path);
        if (save) await vm.SaveCopyCommand.ExecuteAsync();
        else await vm.PrintCommand.ExecuteAsync();
        await vm.SignAndContinueCommand.ExecuteAsync();
        Assert.Equal(2, renders);
        Assert.Equal(path, vm.PdfPath);
        Assert.Empty(actions.Saves);
        Assert.Empty(actions.Prints);
        Assert.False(File.Exists(actions.Destination));
    }

    [Fact]
    public async Task Ten_page_replacement_holds_only_displayed_and_candidate_images()
    {
        var store = new FileRunStore(_root);
        var first = await SeedAsync(store, "ten-page-a");
        var second = await SeedAsync(store, "ten-page-b");
        var initialPixels = ReportDecodedImageBudget.Current.Pixels;
        long peak = 0;
        var vm = new ReportPreviewViewModel(store, new FakeReportService())
        {
            UiScheduler = action => action(),
            EncodedPreviewRenderer = (_, _, _) => (10, new ReportPreviewPage(PngEnvelope(1224, 1584), 1224, 1584)),
            PreviewBitmapDecoder = page =>
            {
                peak = Math.Max(peak, ReportDecodedImageBudget.Current.Pixels - initialPixels);
                return new WriteableBitmap(
                    new PixelSize(page.Width, page.Height), new Vector(96, 96),
                    PixelFormat.Bgra8888, AlphaFormat.Premul);
            },
        };
        await vm.LoadFromPathAsync(first.Reports[0].PdfPath);

        await vm.LoadFromPathAsync(second.Reports[0].PdfPath);

        Assert.Equal(second.Reports[0].PdfPath, vm.PdfPath);
        _ = Assert.Single(vm.Pages);
        Assert.Equal(10, vm.PageCount);
        Assert.Equal(2L * 1224 * 1584, peak);
        var heldPixels = ReportDecodedImageBudget.Current.Pixels;
        Assert.Equal(initialPixels + 1_938_816L, heldPixels);
        Assert.True(heldPixels <= initialPixels + ReportWorkerLimits.MaxPreviewPixels);
        vm.Dispose();
    }

    [Fact]
    public async Task Decoder_failure_releases_candidate_and_retains_previous_report()
    {
        var store = new FileRunStore(_root);
        var first = await SeedAsync(store, "restore-a");
        var second = await SeedAsync(store, "restore-b");
        var failNextDecode = false;
        var vm = new ReportPreviewViewModel(store, new FakeReportService())
        {
            UiScheduler = action => action(),
            EncodedPreviewRenderer = (_, _, _) => (10, new ReportPreviewPage(PngEnvelope(1224, 1584), 1224, 1584)),
            PreviewBitmapDecoder = page =>
            {
                if (failNextDecode)
                {
                    failNextDecode = false;
                    throw new InvalidDataException("controlled decoder failure");
                }
                return new WriteableBitmap(new PixelSize(page.Width, page.Height), new Vector(96, 96),
                    PixelFormat.Bgra8888, AlphaFormat.Premul);
            },
        };
        var before = ReportDecodedImageBudget.Current;
        await vm.LoadFromPathAsync(first.Reports[0].PdfPath);
        var active = ReportDecodedImageBudget.Current;
        failNextDecode = true;

        await vm.LoadFromPathAsync(second.Reports[0].PdfPath);

        Assert.Equal(first.Reports[0].PdfPath, vm.PdfPath);
        _ = Assert.Single(vm.Pages);
        Assert.Equal(10, vm.PageCount);
        Assert.Contains("Preview failed", vm.Status, StringComparison.Ordinal);
        Assert.Equal(active, ReportDecodedImageBudget.Current);
        vm.Dispose();
        Assert.Equal(before, ReportDecodedImageBudget.Current);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Report_action_stops_when_issued_revision_is_no_longer_approved(bool save)
    {
        var store = new FileRunStore(_root);
        var run = await SeedAsync(store, "policy-changed");
        var settings = new AppSettings { RequireAttestationBeforeExport = true };
        var service = new FixtureReportAttestationService(new MockOperatorCredentialBroker(canSign: true), store, settings);
        var attestation = new NotifyingAttestation(service)
        {
            AfterSigning = _ => settings.UseMockOperatorCredential = false,
        };
        var actions = new Actions(Path.Combine(_root, "copy.pdf"));
        var vm = new ReportPreviewViewModel(store, new FakeReportService(), attestation: attestation,
            printer: actions, desktop: actions, settings: settings)
        {
            UiScheduler = action => action(),
            PreviewRenderer = _ => [],
        };
        await vm.LoadFromPathAsync(run.Reports[0].PdfPath);
        if (save) await vm.SaveCopyCommand.ExecuteAsync();
        else await vm.PrintCommand.ExecuteAsync();
        await vm.SignAndContinueCommand.ExecuteAsync();

        var persisted = (await store.LoadAsync(run.RunId))!;
        var issued = Assert.Single(persisted.Reports, report => ReportArtifactRoles.IsIssued(report.Role));
        Assert.Equal(issued.PdfPath, vm.PdfPath);
        Assert.Contains("Protected policy or credential mode", vm.Status, StringComparison.Ordinal);
        Assert.Empty(actions.Prints);
        Assert.Empty(actions.Saves);
    }

    [Fact]
    public async Task Signed_save_resumes_the_returned_revision_when_another_issue_is_already_newer()
    {
        var store = new FileRunStore(_root);
        var run = await SeedAsync(store, "exact-issued-result");
        var settings = new AppSettings { RequireAttestationBeforeExport = true };
        var service = new FixtureReportAttestationService(new MockOperatorCredentialBroker(canSign: true), store, settings);
        var interleaved = new InterleavedIssuance(service);
        var actions = new Actions(Path.Combine(_root, "saved-exact.pdf"));
        var vm = new ReportPreviewViewModel(store, new FakeReportService(), attestation: interleaved,
            desktop: actions, settings: settings)
        { UiScheduler = action => action(), PreviewRenderer = _ => [] };
        await vm.LoadFromPathAsync(run.Reports[0].PdfPath);
        await vm.SaveCopyCommand.ExecuteAsync();
        await vm.SignAndContinueCommand.ExecuteAsync();
        var loaded = (await store.LoadAsync(run.RunId))!;
        Assert.Equal(2, loaded.Reports.Count(r => ReportArtifactRoles.IsIssued(r.Role)));
        var returned = loaded.Reports.Single(r => r.RevisionId == interleaved.ReturnedRevisionId);
        Assert.NotEqual(returned.RevisionId, ReportRevisions.Latest(loaded, ReportKinds.Certification)!.RevisionId);
        Assert.Equal(returned.PdfPath, vm.PdfPath);
        Assert.False(ReportAttestationService.PathEquals(returned.PdfPath, Assert.Single(actions.Saves)));
        Assert.Equal(await File.ReadAllBytesAsync(returned.PdfPath), Assert.Single(actions.SaveBytes));
        Assert.True(service.HasValidAttestation(loaded, ReportKinds.Certification, returned.RevisionId));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Policy_gated_save_or_print_resumes_exactly_once(bool save)
    {
        var (run, vm, actions, _) = await SetupAsync();
        if (save) await vm.SaveCopyCommand.ExecuteAsync();
        else await vm.PrintCommand.ExecuteAsync();
        Assert.True(vm.ShowSigningPrompt);
        Assert.Equal("Sign and continue", vm.SignButtonLabel);
        Assert.Empty(actions.Prints);
        Assert.Empty(actions.Saves);
        await vm.SignAndContinueCommand.ExecuteAsync();
        await vm.SignAndContinueCommand.ExecuteAsync();
        var issued = ReportRevisions.Latest((await new FileRunStore(_root).LoadAsync(run.RunId))!, ReportKinds.Certification)!;
        Assert.False(ReportAttestationService.PathEquals(issued.PdfPath, Assert.Single(save ? actions.Saves : actions.Prints)));
        Assert.Equal(await File.ReadAllBytesAsync(issued.PdfPath),
            Assert.Single(save ? actions.SaveBytes : actions.PrintBytes));
        if (save) Assert.Equal(await File.ReadAllBytesAsync(issued.PdfPath), await File.ReadAllBytesAsync(actions.Destination));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Printing_working_copy_uses_existing_latest_issue_without_creating_another(bool tamperLatest)
    {
        var (run, vm, actions, service) = await SetupAsync();
        vm.PreviewRenderer = _ => [];
        var working = run.Reports[0].PdfPath;
        Assert.True((await service.AttestAsync(run, ReportKinds.Certification)).Succeeded);
        var issued = ReportRevisions.Latest(run, ReportKinds.Certification)!;
        var issuedBytes = await File.ReadAllBytesAsync(issued.PdfPath);
        await File.WriteAllTextAsync(working, "changed unsigned working bytes");
        if (tamperLatest) await File.AppendAllTextAsync(issued.PdfPath, "tampered latest");

        await vm.PrintCommand.ExecuteAsync();

        Assert.False(vm.ShowSigningPrompt);
        if (tamperLatest)
        {
            Assert.Empty(actions.Prints);
            Assert.Equal(working, vm.PdfPath);
            Assert.Contains("issued revision remains unchanged", vm.Status, StringComparison.Ordinal);
        }
        else
        {
            Assert.False(ReportAttestationService.PathEquals(issued.PdfPath, Assert.Single(actions.Prints)));
            Assert.Equal(issued.PdfPath, vm.PdfPath);
            Assert.Equal(issuedBytes, Assert.Single(actions.PrintBytes));
        }
        var persisted = (await new FileRunStore(_root).LoadAsync(run.RunId))!;
        _ = Assert.Single(persisted.Reports, r => ReportArtifactRoles.IsIssued(r.Role));
        Assert.Equal("changed unsigned working bytes", await File.ReadAllTextAsync(working));
    }

    [Fact]
    public async Task Saving_copy_to_distinct_case_name_on_linux_preserves_source_and_exact_bytes()
    {
        if (!OperatingSystem.IsLinux()) return;
        _ = Directory.CreateDirectory(_root);
        var source = Path.Combine(_root, "report.pdf");
        var destination = Path.Combine(_root, "REPORT.pdf");
        var bytes = "original report bytes"u8.ToArray();
        await File.WriteAllBytesAsync(source, bytes);
        await File.WriteAllTextAsync(destination, "old destination");
        await ReportDesktopActions.CopyToLocalPathAsync(source, destination);
        Assert.Equal(bytes, await File.ReadAllBytesAsync(source));
        Assert.Equal(bytes, await File.ReadAllBytesAsync(destination));
        _ = await Assert.ThrowsAsync<IOException>(() => ReportDesktopActions.CopyToLocalPathAsync(source, source));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Queued_signed_selection_reset_cannot_resume_after_user_replaces_or_cancels_selection(bool cancelOnly)
    {
        var store = new FileRunStore(_root);
        var run = await SeedAsync(store, "queued-signed-reset");
        var other = await SeedAsync(store, "replacement-selection");
        var settings = new AppSettings { RequireAttestationBeforeExport = true };
        var real = new FixtureReportAttestationService(new MockOperatorCredentialBroker(canSign: true), store, settings);
        var service = new NotifyingAttestation(real);
        var actions = new Actions(Path.Combine(_root, "should-not-save.pdf"));
        var vm = new ReportPreviewViewModel(store, new FakeReportService(), attestation: service, desktop: actions,
            printer: actions, settings: settings)
        { UiScheduler = action => action(), PreviewRenderer = _ => [] };
        await vm.LoadFromPathAsync(run.Reports[0].PdfPath);
        await vm.SaveCopyCommand.ExecuteAsync();
        Assert.True(vm.ShowSigningPrompt, vm.Status);
        // Real issuance includes file I/O. Start the dispatch watchdog only after issuance.
        var issued = new TaskCompletionSource<ReportAttestationResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var queuedReset = new TaskCompletionSource<Action>(TaskCreationOptions.RunContinuationsAsynchronously);
        service.AfterSigning = result =>
        {
            if (result.Succeeded) vm.UiScheduler = action => queuedReset.TrySetResult(action);
            issued.SetResult(result);
        };
        var signing = vm.SignAndContinueCommand.ExecuteAsync();
        var first = await Task.WhenAny(issued.Task, signing).WaitAsync(TimeSpan.FromMinutes(1));
        if (first == signing) await signing;
        Assert.True(issued.Task.IsCompletedSuccessfully, vm.Status);
        var result = await issued.Task;
        Assert.True(result.Succeeded, result.Message);
        var oldReset = await queuedReset.Task.WaitAsync(TimeSpan.FromSeconds(10));
        vm.UiScheduler = action => action();
        try
        {
            if (cancelOnly) vm.CancelPendingAction();
            else await vm.LoadFromPathAsync(other.Reports[0].PdfPath).WaitAsync(TimeSpan.FromSeconds(30));
        }
        finally
        {
            oldReset();
            await signing.WaitAsync(TimeSpan.FromSeconds(30));
        }
        Assert.Empty(actions.Saves);
        Assert.Empty(actions.Prints);
        Assert.False(Assert.IsType<ReportActionAuthorization>(service.LastAuthorization).IsActive);
        Assert.Equal(cancelOnly ? run.Reports[0].PdfPath : other.Reports[0].PdfPath, vm.PdfPath);
        _ = Assert.Single((await store.LoadAsync(run.RunId))!.Reports, r => ReportArtifactRoles.IsIssued(r.Role));
    }

    [Fact]
    public async Task Cancellation_before_queued_signing_capture_does_not_call_provider()
    {
        var store = new FileRunStore(_root);
        var run = await SeedAsync(store, "cancel-before-signing-capture");
        var settings = new AppSettings { RequireAttestationBeforeExport = true };
        var service = new NotifyingAttestation(new FixtureReportAttestationService(
            new MockOperatorCredentialBroker(canSign: true), store, settings));
        var actions = new Actions(Path.Combine(_root, "should-not-save.pdf"));
        var vm = new ReportPreviewViewModel(store, new FakeReportService(), attestation: service,
            desktop: actions, settings: settings)
        { UiScheduler = action => action(), PreviewRenderer = _ => [] };
        await vm.LoadFromPathAsync(run.Reports[0].PdfPath);
        await vm.SaveCopyCommand.ExecuteAsync();
        var queuedCapture = new TaskCompletionSource<Action>(TaskCreationOptions.RunContinuationsAsynchronously);
        var scheduled = 0;
        vm.UiScheduler = action =>
        {
            if (Interlocked.Increment(ref scheduled) == 1) action(); // BeginAction owns the shared gate.
            else _ = queuedCapture.TrySetResult(action);
        };
        var signing = vm.SignAndContinueCommand.ExecuteAsync();
        var capture = await queuedCapture.Task.WaitAsync(TimeSpan.FromSeconds(5));
        vm.UiScheduler = action => action();
        vm.CancelPendingAction();
        capture();
        await signing.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(0, service.Calls);
        Assert.Empty(actions.Saves);
        Assert.DoesNotContain((await store.LoadAsync(run.RunId))!.Reports, r => ReportArtifactRoles.IsIssued(r.Role));
        Assert.False(vm.ShowSigningPrompt);
        Assert.False(vm.IsBusy);
    }

    [Fact]
    public async Task Signed_save_keeps_action_gate_and_busy_state_until_picker_returns()
    {
        var store = new FileRunStore(_root);
        var run = await SeedAsync(store, "held-save-picker");
        var settings = new AppSettings { RequireAttestationBeforeExport = true };
        var service = new FixtureReportAttestationService(new MockOperatorCredentialBroker(canSign: true), store, settings);
        var desktop = new HeldDesktopActions();
        var vm = new ReportPreviewViewModel(store, new FakeReportService(), attestation: service,
            desktop: desktop, printer: desktop, settings: settings)
        { UiScheduler = action => action(), PreviewRenderer = _ => [] };
        await vm.LoadFromPathAsync(run.Reports[0].PdfPath);
        await vm.SaveCopyCommand.ExecuteAsync();
        var signing = vm.SignAndContinueCommand.ExecuteAsync();
        await desktop.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(vm.IsBusy);
        await vm.SaveCopyCommand.ExecuteAsync();
        await vm.PrintCommand.ExecuteAsync();
        await vm.OpenInViewerCommand.ExecuteAsync();
        Assert.Equal(1, desktop.SaveCalls);
        Assert.Equal(0, desktop.PrintCalls);
        Assert.Equal(0, desktop.OpenCalls);
        Assert.True(vm.IsBusy);
        var statusWhilePickerIsHeld = vm.Status;
        var otherRun = await SeedAsync(store, "independent-capture-during-save");
        var otherPreview = new ReportPreviewViewModel(store, new FakeReportService(), attestation: service, settings: settings)
        { UiScheduler = action => action(), PreviewRenderer = _ => [] };
        await otherPreview.LoadFromPathAsync(otherRun.Reports[0].PdfPath);
        await otherPreview.SignCommand.ExecuteAsync();
        await otherPreview.SignAndContinueCommand.ExecuteAsync().WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(service.HasValidAttestation((await store.LoadAsync(otherRun.RunId))!, ReportKinds.Certification));
        Assert.False(otherPreview.IsBusy);
        Assert.False(otherPreview.ShowSigningPrompt);
        Assert.Equal(statusWhilePickerIsHeld, vm.Status);
        Assert.True(vm.IsBusy);
        Assert.Equal(1, desktop.SaveCalls);
        vm.CancelPendingAction();
        Assert.True(vm.IsBusy);
        _ = desktop.Release.TrySetResult();
        await signing;
        Assert.False(vm.IsBusy);
        Assert.Equal(1, desktop.SaveCalls);
        Assert.Equal(0, desktop.ConsumedAuthorizations);
        Assert.False(Assert.IsType<ReportActionAuthorization>(desktop.LastAuthorization).IsActive);
    }

    [Fact]
    public async Task Pending_save_revalidates_policy_after_picker_wait()
    {
        var store = new FileRunStore(_root);
        var run = await SeedAsync(store, "policy-change-during-picker");
        var settings = new AppSettings { RequireAttestationBeforeExport = true };
        var service = new FixtureReportAttestationService(
            new MockOperatorCredentialBroker(canSign: true), store, settings);
        var desktop = new HeldDesktopActions();
        var vm = new ReportPreviewViewModel(
            store,
            new FakeReportService(),
            attestation: service,
            desktop: desktop,
            settings: settings)
        { UiScheduler = action => action(), PreviewRenderer = _ => [] };
        await vm.LoadFromPathAsync(run.Reports[0].PdfPath);
        await vm.SaveCopyCommand.ExecuteAsync();
        var signing = vm.SignAndContinueCommand.ExecuteAsync();
        await desktop.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));

        settings.UseMockVisa = false;
        _ = desktop.Release.TrySetResult();
        await signing;

        Assert.Equal(0, desktop.ConsumedAuthorizations);
        Assert.False(Assert.IsType<ReportActionAuthorization>(desktop.LastAuthorization).IsActive);
        Assert.Contains("failed", vm.Status, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(false, false)]
    public async Task Queued_save_or_print_revalidates_after_reselection_or_revocation(
        bool save,
        bool reselect)
    {
        var store = new FileRunStore(_root);
        var run = await SeedAsync(store, "queued-action");
        var other = await SeedAsync(store, "queued-action-replacement");
        var settings = new AppSettings { RequireAttestationBeforeExport = true };
        var service = new FixtureReportAttestationService(
            new MockOperatorCredentialBroker(canSign: true), store, settings);
        Assert.True((await service.AttestAsync(run, ReportKinds.Certification)).Succeeded);
        var issued = ReportRevisions.Latest(run, ReportKinds.Certification)!;
        var actions = new HeldDesktopActions();
        var vm = new ReportPreviewViewModel(store, new FakeReportService(), attestation: service,
            desktop: actions, printer: actions, settings: settings)
        { UiScheduler = action => action(), PreviewRenderer = _ => [] };
        await vm.LoadFromPathAsync(issued.PdfPath);

        var action = save
            ? vm.SaveCopyCommand.ExecuteAsync()
            : vm.PrintCommand.ExecuteAsync();
        await actions.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        if (reselect)
        {
            await vm.LoadFromPathAsync(other.Reports[0].PdfPath);
        }
        else
        {
            // Ordinary saves preserve issued history. Revoke the active credential policy.
            Assert.True(service.HasValidAttestationForPdf(run, issued.Kind, issued.PdfPath));
            settings.UseMockOperatorCredential = false;
            Assert.False(service.HasValidAttestationForPdf(run, issued.Kind, issued.PdfPath));
        }
        _ = actions.Release.TrySetResult();

        await action;

        Assert.Equal(0, actions.SaveToCalls);
        Assert.Equal(0, actions.PrintCalls);
        if (reselect)
        {
            Assert.Equal(other.Reports[0].PdfPath, vm.PdfPath);
        }
        else
        {
            Assert.Contains("Protected policy or credential mode",
            vm.Status, StringComparison.OrdinalIgnoreCase);
        }
    }

    [Fact]
    public async Task Selecting_older_revision_keeps_exact_bytes_for_save_print_and_viewer()
    {
        var (run, vm, actions, service) = await SetupAsync();
        Assert.True((await service.AttestAsync(run, ReportKinds.Certification)).Succeeded);
        var first = ReportRevisions.Latest(run, ReportKinds.Certification)!;
        await File.WriteAllTextAsync(ReportAttestationService.ResolveWorkingPdfPath(run, ReportKinds.Certification)!, "changed working");
        Assert.True((await service.AttestAsync(run, ReportKinds.Certification)).Succeeded);
        await vm.LoadFromPathAsync(first.PdfPath);
        await vm.SaveCopyCommand.ExecuteAsync();
        await vm.PrintCommand.ExecuteAsync();
        await vm.OpenInViewerCommand.ExecuteAsync();
        Assert.False(ReportAttestationService.PathEquals(first.PdfPath, Assert.Single(actions.Saves)));
        Assert.False(ReportAttestationService.PathEquals(first.PdfPath, Assert.Single(actions.Prints)));
        Assert.False(ReportAttestationService.PathEquals(first.PdfPath, Assert.Single(actions.Opens)));
        Assert.Equal(await File.ReadAllBytesAsync(first.PdfPath), Assert.Single(actions.SaveBytes));
        Assert.Equal(await File.ReadAllBytesAsync(first.PdfPath), Assert.Single(actions.PrintBytes));
        Assert.Equal(await File.ReadAllBytesAsync(first.PdfPath), Assert.Single(actions.OpenBytes));
        Assert.Contains("revision 1", vm.ReportSummary);
        Assert.Equal(await File.ReadAllBytesAsync(first.PdfPath), await File.ReadAllBytesAsync(actions.Destination));
    }

    [Fact]
    public async Task Failed_historical_verification_cannot_silently_issue_or_print_another_revision()
    {
        var (run, vm, actions, service) = await SetupAsync();
        Assert.True((await service.AttestAsync(run, ReportKinds.Certification)).Succeeded);
        var issued = ReportRevisions.Latest(run, ReportKinds.Certification)!;
        await File.WriteAllTextAsync(issued.PdfPath, "tampered");
        await vm.LoadFromPathAsync(issued.PdfPath);
        await vm.PrintCommand.ExecuteAsync();
        Assert.False(vm.ShowSigningPrompt);
        Assert.Empty(actions.Prints);
        Assert.Contains("Verification failed", vm.ReportSummary);
        _ = Assert.Single((await new FileRunStore(_root).LoadAsync(run.RunId))!.Attestations);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Cancel_or_selection_navigation_suppresses_late_signing_resume(bool cancel)
    {
        var store = new FileRunStore(_root);
        var original = await SeedAsync(store, "original");
        var other = await SeedAsync(store, "other");
        var delayed = new DelayedAttestation();
        var actions = new Actions(Path.Combine(_root, "saved.pdf"));
        var vm = new ReportPreviewViewModel(store, new FakeReportService(), attestation: delayed, printer: actions, desktop: actions)
        {
            UiScheduler = action => action(),
            PreviewRenderer = _ => [],
        };
        await vm.LoadFromPathAsync(original.Reports[0].PdfPath);
        await vm.PrintCommand.ExecuteAsync();
        var signing = vm.SignAndContinueCommand.ExecuteAsync();
        await delayed.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        if (cancel) vm.CancelPendingAction();
        else await vm.LoadFromPathAsync(other.Reports[0].PdfPath);
        _ = delayed.Release.TrySetResult();
        await signing;
        Assert.Equal(original.RunId, delayed.CapturedRunId);
        Assert.Empty(actions.Prints);
        Assert.False(vm.ShowSigningPrompt);
        if (!cancel) Assert.Equal(other.Reports[0].PdfPath, vm.PdfPath);
    }

    [Fact]
    public async Task Readonly_working_run_cannot_sign_or_satisfy_required_policy()
    {
        var (run, vm, actions, _) = await SetupAsync();
        run.SchemaVersion = SchemaVersions.TestRunRecord + 1;
        await File.WriteAllTextAsync(Path.Combine(new FileRunStore(_root).GetRunDirectory(run.RunId), "run.json"),
            JsonSerializer.Serialize(run, AppJsonContext.Default.TestRunRecord));
        await vm.LoadFromPathAsync(run.Reports[0].PdfPath);
        await vm.SignCommand.ExecuteAsync();
        Assert.False(vm.ShowSigningPrompt);
        Assert.Contains("newer schema", vm.Status);
        await vm.PrintCommand.ExecuteAsync();
        Assert.Empty(actions.Prints);
        Assert.False(vm.ShowSigningPrompt);
    }

    [Fact]
    public async Task Atomic_save_overwrites_longer_destination_with_exact_bytes_and_preserves_source()
    {
        _ = Directory.CreateDirectory(_root);
        var source = Path.Combine(_root, "source.pdf");
        var destination = Path.Combine(_root, "copy.pdf");
        byte[] bytes = [0, 255, 5, 10, 13, 128];
        await File.WriteAllBytesAsync(source, bytes);
        await File.WriteAllBytesAsync(destination, new byte[4096]);
        await ReportDesktopActions.CopyToLocalPathAsync(source, destination);
        Assert.Equal(bytes, await File.ReadAllBytesAsync(destination));
        Assert.Equal(bytes, await File.ReadAllBytesAsync(source));
        _ = await Assert.ThrowsAsync<IOException>(() => ReportDesktopActions.CopyToLocalPathAsync(source, source));
        Assert.Equal(bytes, await File.ReadAllBytesAsync(source));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Results_pending_print_cannot_resume_after_cancel_or_opened_run_changes(bool cancel)
    {
        var store = new FileRunStore(_root);
        var first = await SeedAsync(store, "results-first");
        var other = await SeedAsync(store, "results-other");
        var delayed = new DelayedAttestation();
        var vm = new ResultsViewModel(store, new FakeReportService(), attestation: delayed,
            settings: new AppSettings { RequireAttestationBeforeExport = true })
        {
            UiScheduler = action => action(),
            OpenedRun = first
        };
        var prints = new List<string>();
        vm.CertifiedPrintReady += (_, authorization) =>
        {
            prints.Add(authorization.PdfPath);
            authorization.Dispose();
        };
        await vm.RequestCertifiedPrintAsync(first.Reports[0].PdfPath);
        Assert.True(vm.ShowAttestationPrompt);
        var capture = vm.CaptureAttestationCommand.ExecuteAsync();
        await delayed.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        if (cancel) vm.CancelPendingReportAction();
        else vm.OpenedRun = other;
        _ = delayed.Release.TrySetResult();
        await capture;
        Assert.Equal(first.RunId, delayed.CapturedRunId);
        Assert.Empty(prints);
        Assert.False(vm.ShowAttestationPrompt);
        if (!cancel) Assert.Same(other, vm.OpenedRun);
    }

    [Fact]
    public async Task Presence_attestation_label_and_cancelled_save_do_not_trigger_printing()
    {
        var store = new FileRunStore(_root);
        var run = await SeedAsync(store, "presence");
        var settings = new AppSettings { RequireAttestationBeforeExport = true, AllowPresenceInLieuOfSigning = true };
        var service = new FixtureReportAttestationService(new MockOperatorCredentialBroker(canSign: false), store, settings);
        var actions = new Actions(Path.Combine(_root, "unused.pdf")) { CancelSave = true };
        var vm = new ReportPreviewViewModel(store, new FakeReportService(), attestation: service, printer: actions, desktop: actions, settings: settings)
        {
            UiScheduler = action => action(),
            PreviewRenderer = _ => [],
        };
        await vm.LoadFromPathAsync(run.Reports[0].PdfPath);
        Assert.Contains("Unsigned", vm.ReportSummary);
        await vm.SaveCopyCommand.ExecuteAsync();
        await vm.UsePresenceCommand.ExecuteAsync();
        Assert.Contains("Presence recorded", vm.ReportSummary);
        Assert.Equal("Save cancelled.", vm.Status);
        Assert.Empty(actions.Saves);
        Assert.Empty(actions.Prints);
        Assert.False(File.Exists(actions.Destination));
    }

    [Fact]
    public async Task Actions_are_not_ready_during_new_selection_lookup()
    {
        var store = new FileRunStore(_root);
        var first = await SeedAsync(store, "first");
        var second = await SeedAsync(store, "second");
        var delayed = new DelayedStore(store, second.RunId);
        var actions = new Actions(Path.Combine(_root, "saved.pdf"));
        var vm = new ReportPreviewViewModel(delayed, new FakeReportService(), printer: actions, desktop: actions)
        { UiScheduler = action => action(), PreviewRenderer = _ => [] };
        await vm.LoadFromPathAsync(first.Reports[0].PdfPath);
        var loading = vm.LoadFromPathAsync(second.Reports[0].PdfPath);
        await delayed.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await vm.PrintCommand.ExecuteAsync();
        await vm.SaveCopyCommand.ExecuteAsync();
        await vm.SignCommand.ExecuteAsync();
        Assert.Empty(actions.Prints);
        Assert.Empty(actions.Saves);
        Assert.False(vm.ShowSigningPrompt);
        _ = delayed.Release.TrySetResult();
        await loading;
        await vm.PrintCommand.ExecuteAsync();
        Assert.False(ReportAttestationService.PathEquals(second.Reports[0].PdfPath, Assert.Single(actions.Prints)));
        Assert.Equal(await File.ReadAllBytesAsync(second.Reports[0].PdfPath), Assert.Single(actions.PrintBytes));
    }

    [Fact]
    public async Task Cancelling_selection_during_render_clears_busy_and_ignores_late_errors()
    {
        var store = new FileRunStore(_root);
        var run = await SeedAsync(store, "render");
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var vm = new ReportPreviewViewModel(store, new FakeReportService())
        {
            UiScheduler = action => action(),
            PreviewRenderer = unused =>
            {
                _ = started.TrySetResult();
                release.Task.GetAwaiter().GetResult();
                throw new IOException("stale rendering error");
            },
        };
        var loading = vm.LoadFromPathAsync(run.Reports[0].PdfPath);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(vm.IsBusy);
        vm.CancelPendingAction();
        Assert.False(vm.IsBusy);
        var status = vm.Status;
        _ = release.TrySetResult();
        await loading;
        Assert.False(vm.IsBusy);
        Assert.Equal(status, vm.Status);
    }

    [Fact]
    public async Task Cancelled_signing_ignores_already_queued_pin_callback()
    {
        var store = new FileRunStore(_root);
        var run = await SeedAsync(store, "queued-pin");
        var delayed = new DelayedAttestation
        {
            Result = new ReportAttestationResult { PinRequired = true, Message = "old PIN request", Credential = new OperatorCredential() },
        };
        var vm = new ReportPreviewViewModel(store, new FakeReportService(), attestation: delayed)
        { UiScheduler = action => action(), PreviewRenderer = _ => [] };
        await vm.LoadFromPathAsync(run.Reports[0].PdfPath);
        await vm.SignCommand.ExecuteAsync();
        var signing = vm.SignAndContinueCommand.ExecuteAsync();
        await delayed.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var queue = new System.Collections.Concurrent.ConcurrentQueue<Action>();
        var queued = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        vm.UiScheduler = action => { queue.Enqueue(action); _ = queued.TrySetResult(); };
        _ = delayed.Release.TrySetResult();
        await queued.Task.WaitAsync(TimeSpan.FromSeconds(5));
        vm.CancelPendingAction();
        vm.UiScheduler = action => action();
        while (queue.TryDequeue(out var callback)) callback();
        await signing;
        Assert.False(vm.ShowSigningPin);
        Assert.False(vm.ShowSigningPrompt);
        Assert.DoesNotContain("old PIN request", vm.Status);
    }

    [Fact]
    public async Task Lookup_failure_refuses_unverified_input_before_rendering()
    {
        var store = new FileRunStore(_root);
        var run = await SeedAsync(store, "lookup-error");
        var broken = new DelayedStore(store, run.RunId) { FailLookup = true };
        var decoded = false;
        var vm = new ReportPreviewViewModel(broken, new FakeReportService())
        { UiScheduler = action => action(), PreviewRenderer = _ => { decoded = true; return []; } };
        await vm.LoadFromPathAsync(run.Reports[0].PdfPath);
        Assert.False(decoded);
        Assert.Null(vm.PdfPath);
        Assert.Contains("Verification failed", vm.Status);
        Assert.False(vm.IsBusy);
    }

    private sealed class DelayedStore(IRunStore inner, string delayedId) : IRunStore
    {
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public bool FailLookup { get; init; }
        public async Task<TestRunRecord?> LoadAsync(string runId, CancellationToken cancellationToken = default)
        {
            if (runId == delayedId)
            {
                if (FailLookup) throw new IOException("Store unavailable");
                _ = Started.TrySetResult();
                await Release.Task;
            }
            return await inner.LoadAsync(runId, cancellationToken);
        }
        public Task SaveAsync(TestRunRecord run, CancellationToken cancellationToken = default) => inner.SaveAsync(run, cancellationToken);
        public Task<IReadOnlyList<TestRunSummary>> ListAsync(CancellationToken cancellationToken = default) => inner.ListAsync(cancellationToken);
        public string GetRunDirectory(string runId) => inner.GetRunDirectory(runId);
    }

    [Fact]
    public async Task Save_copy_cannot_overwrite_another_managed_issued_revision()
    {
        var managed = Path.Combine(_root, "runs");
        var first = Path.Combine(managed, "first", "issued", "certification", "rev1", "certification.pdf");
        var second = Path.Combine(managed, "second", "issued", "certification", "rev2", "certification.pdf");
        _ = Directory.CreateDirectory(Path.GetDirectoryName(first)!);
        _ = Directory.CreateDirectory(Path.GetDirectoryName(second)!);
        await File.WriteAllBytesAsync(first, [1, 2, 3]);
        await File.WriteAllBytesAsync(second, [9, 8, 7]);
        _ = await Assert.ThrowsAsync<IOException>(() => ReportDesktopActions.CopyToLocalPathAsync(first, second,
            managedRunsDirectory: managed));
        Assert.Equal(new byte[] { 9, 8, 7 }, await File.ReadAllBytesAsync(second));
        Assert.Equal(new byte[] { 1, 2, 3 }, await File.ReadAllBytesAsync(first));
        var copy = Path.Combine(_root, "runs-copies", "saved.pdf");
        await ReportDesktopActions.CopyToLocalPathAsync(first, copy, managedRunsDirectory: managed);
        Assert.Equal(await File.ReadAllBytesAsync(first), await File.ReadAllBytesAsync(copy));
    }

    [Fact]
    public async Task Save_copy_rejects_parent_directory_alias_into_managed_history()
    {
        var managed = Path.Combine(_root, "managed-runs");
        var issued = Path.Combine(managed, "run", "issued", "rev1", "report.pdf");
        var source = Path.Combine(_root, "source.pdf");
        var alias = Path.Combine(_root, "outside-alias");
        _ = Directory.CreateDirectory(Path.GetDirectoryName(issued)!);
        await File.WriteAllBytesAsync(issued, [9, 8, 7]);
        await File.WriteAllBytesAsync(source, [1, 2, 3]);
        if (OperatingSystem.IsWindows())
        {
            using var process = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("cmd.exe",
                $"/c mklink /J \"{alias}\" \"{managed}\"")
            { UseShellExecute = false, CreateNoWindow = true });
            Assert.NotNull(process);
            await process.WaitForExitAsync();
            Assert.Equal(0, process.ExitCode);
        }
        else
        {
            _ = Directory.CreateSymbolicLink(alias, managed);
        }

        try
        {
            var destination = Path.Combine(alias, "run", "issued", "rev1", "report.pdf");
            _ = await Assert.ThrowsAsync<IOException>(() => ReportDesktopActions.CopyToLocalPathAsync(source, destination,
                managedRunsDirectory: managed));
            Assert.Equal(new byte[] { 9, 8, 7 }, await File.ReadAllBytesAsync(issued));
        }
        finally { Directory.Delete(alias); }
    }

    [Fact]
    public async Task Cancelled_provider_remains_single_flight_and_new_capture_can_retry_after_completion()
    {
        var store = new FileRunStore(_root);
        var first = await SeedAsync(store, "old-provider");
        var second = await SeedAsync(store, "new-provider");
        var delayed = new DelayedAttestation { Result = new ReportAttestationResult { Message = "Signing unavailable" } };
        var vm = new ReportPreviewViewModel(store, new FakeReportService(), attestation: delayed)
        { UiScheduler = action => action(), PreviewRenderer = _ => [] };
        await vm.LoadFromPathAsync(first.Reports[0].PdfPath);
        await vm.SignCommand.ExecuteAsync();
        Assert.Contains("Keep your smart card inserted", vm.SigningPromptStatus, StringComparison.Ordinal);
        var oldAttempt = vm.SignAndContinueCommand.ExecuteAsync();
        await delayed.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(vm.IsBusy);
        Assert.False(vm.IsLoadingReport);
        await vm.CancelSigningCommand.ExecuteAsync();
        Assert.False(vm.IsLoadingReport);
        Assert.False(vm.ShowSigningPrompt);
        Assert.Equal("Report signing cancelled.", vm.Status);
        await vm.LoadFromPathAsync(second.Reports[0].PdfPath);
        await vm.SignCommand.ExecuteAsync();
        await vm.UsePresenceCommand.ExecuteAsync();
        Assert.Equal(1, delayed.Calls);
        Assert.Contains("still finishing", vm.SigningPromptStatus);
        _ = delayed.Release.TrySetResult();
        await oldAttempt;
        await vm.SignCommand.ExecuteAsync();
        await vm.SignAndContinueCommand.ExecuteAsync();
        Assert.Equal(2, delayed.Calls);
        Assert.Equal(second.RunId, delayed.CapturedRunId);
        Assert.Equal("Signing unavailable", vm.SigningPromptStatus);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Cancelled_results_capture_blocks_new_results_or_preview_capture_until_provider_returns(bool navigateToPreview)
    {
        var store = new FileRunStore(_root);
        var first = await SeedAsync(store, "results-old");
        var second = await SeedAsync(store, "results-new");
        var delayed = new DelayedAttestation { Result = new ReportAttestationResult { Message = "Signing unavailable" } };
        var settings = new AppSettings { RequireAttestationBeforeExport = true, AllowPresenceInLieuOfSigning = true };
        var results = new ResultsViewModel(store, new FakeReportService(), attestation: delayed, settings: settings);
        await results.RequestCertifiedPrintAsync(first.Reports[0].PdfPath);
        var oldAttempt = results.CaptureAttestationCommand.ExecuteAsync();
        await delayed.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        results.CancelPendingReportAction();
        if (navigateToPreview)
        {
            var preview = new ReportPreviewViewModel(store, new FakeReportService(), attestation: delayed)
            { UiScheduler = action => action(), PreviewRenderer = _ => [] };
            await preview.LoadFromPathAsync(second.Reports[0].PdfPath);
            await preview.SignCommand.ExecuteAsync();
            await preview.UsePresenceCommand.ExecuteAsync();
            Assert.Equal(1, delayed.Calls);
            Assert.Contains("still finishing", preview.SigningPromptStatus);
            _ = delayed.Release.TrySetResult();
            await oldAttempt;
            await preview.SignAndContinueCommand.ExecuteAsync();
        }
        else
        {
            await results.RequestCertifiedPrintAsync(second.Reports[0].PdfPath);
            await results.UsePresenceAttestationCommand.ExecuteAsync();
            Assert.Equal(1, delayed.Calls);
            Assert.Contains("still finishing", results.AttestationPromptStatus);
            _ = delayed.Release.TrySetResult();
            await oldAttempt;
            await results.UsePresenceAttestationCommand.ExecuteAsync();
        }
        Assert.Equal(2, delayed.Calls);
        Assert.Equal(second.RunId, delayed.CapturedRunId);
    }

    [Fact]
    public async Task Results_export_releases_badge_capture_while_package_copy_is_blocked()
    {
        var store = new FileRunStore(_root);
        var exportRun = await SeedAsync(store, "blocked-certified-export");
        var otherRun = await SeedAsync(store, "capture-during-export");
        var settings = new AppSettings { RequireAttestationBeforeExport = true };
        var service = new FixtureReportAttestationService(new MockOperatorCredentialBroker(canSign: true), store, settings);
        var exports = new HeldExportTargets(_root);
        var results = new ResultsViewModel(store, new FakeReportService(), attestation: service, settings: settings,
            exportTargets: exports)
        { UiScheduler = action => action() };
        await results.RequestCertifiedPrintAsync(exportRun.Reports[0].PdfPath);
        await results.ExportPackageCommand.ExecuteAsync();
        var export = results.CaptureAttestationCommand.ExecuteAsync();
        try
        {
            await exports.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.True(results.IsBusy);
            var statusWhileExportIsHeld = results.Status;
            var preview = new ReportPreviewViewModel(store, new FakeReportService(), attestation: service, settings: settings)
            { UiScheduler = action => action(), PreviewRenderer = _ => [] };
            await preview.LoadFromPathAsync(otherRun.Reports[0].PdfPath);
            await preview.SignCommand.ExecuteAsync();
            await preview.SignAndContinueCommand.ExecuteAsync().WaitAsync(TimeSpan.FromSeconds(5));
            Assert.True(service.HasValidAttestation((await store.LoadAsync(otherRun.RunId))!, ReportKinds.Certification));
            Assert.False(preview.ShowSigningPrompt);
            Assert.Equal(statusWhileExportIsHeld, results.Status);
            Assert.True(results.IsBusy);
        }
        finally { _ = exports.Release.TrySetResult(); }
        await export.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.False(results.IsBusy);
        Assert.Contains("Exported package", results.Status, StringComparison.Ordinal);
    }

    private sealed class HeldExportTargets(string root) : IExportTargetService
    {
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public IReadOnlyList<ExportTarget> ListTargets() =>
            [new() { Id = "held-export", DisplayName = "Held export", RootPath = root }];
        public string WriteAtomic(ExportTarget target, string relativePath, byte[] content, long? minFreeBytes = null)
            => throw new NotSupportedException();
        public string ExportPackage(ExportTarget target, string packageFolderName,
            IEnumerable<(string SourcePath, string RelativeName)> files,
            ExportPublicationAuthorization? authorization = null)
        {
            _ = Started.TrySetResult();
            Release.Task.WaitAsync(TimeSpan.FromSeconds(10)).GetAwaiter().GetResult();
            return new ExportTargetService(new AppSettings(), root, removableRoots: () => [])
                .ExportPackage(target, packageFolderName, files, authorization);
        }
    }

    private async Task<(TestRunRecord, ReportPreviewViewModel, Actions, ReportAttestationService)> SetupAsync()
    {
        var store = new FileRunStore(_root);
        var run = await SeedAsync(store, "actions");
        var settings = new AppSettings { RequireAttestationBeforeExport = true, AllowPresenceInLieuOfSigning = true };
        var service = new FixtureReportAttestationService(new MockOperatorCredentialBroker(canSign: true), store, settings);
        var actions = new Actions(Path.Combine(_root, "saved.pdf"));
        var vm = new ReportPreviewViewModel(store, new FakeReportService(), attestation: service, printer: actions, desktop: actions, settings: settings)
        {
            UiScheduler = action => action(),
            PreviewRenderer = _ => [],
        };
        await vm.LoadFromPathAsync(run.Reports[0].PdfPath);
        return (run, vm, actions, service);
    }

    private static byte[] PngEnvelope(int width, int height)
    {
        var bytes = new List<byte> { 137, 80, 78, 71, 13, 10, 26, 10 };
        var header = new byte[13];
        BinaryPrimitives.WriteUInt32BigEndian(header.AsSpan(0, 4), checked((uint)width));
        BinaryPrimitives.WriteUInt32BigEndian(header.AsSpan(4, 4), checked((uint)height));
        header[8] = 8;
        header[9] = 6;
        AddPngChunk(bytes, "IHDR"u8, header);
        AddPngChunk(bytes, "IDAT"u8, []);
        AddPngChunk(bytes, "IEND"u8, []);
        return [.. bytes];
    }

    private static void AddPngChunk(List<byte> output, ReadOnlySpan<byte> type, ReadOnlySpan<byte> data)
    {
        var encoded = new byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(encoded, checked((uint)data.Length));
        output.AddRange(encoded);
        output.AddRange(type.ToArray());
        output.AddRange(data.ToArray());
        var crc = uint.MaxValue;
        foreach (var value in type.ToArray().Concat(data.ToArray()))
        {
            crc ^= value;
            for (var bit = 0; bit < 8; bit++)
                crc = (crc & 1) == 0 ? crc >> 1 : 0xEDB88320u ^ (crc >> 1);
        }
        BinaryPrimitives.WriteUInt32BigEndian(encoded, ~crc);
        output.AddRange(encoded);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Physical_Preview_requires_two_captures_and_distinct_issued_revisions(bool save)
    {
        var store = new FileRunStore(_root);
        var run = await SeedAsync(store, "presence-action");
        var broker = new PhysicalRecordingBroker();
        var settings = new AppSettings { RequireAttestationBeforeExport = true, AllowPresenceInLieuOfSigning = true };
        var service = new FixtureReportAttestationService(broker, store, settings);
        var actions = new Actions(Path.Combine(_root, "physical-copy.pdf"));
        var preview = new ReportPreviewViewModel(store, new FakeReportService(), attestation: service,
            printer: actions, desktop: actions, settings: settings)
        { UiScheduler = action => action(), PreviewRenderer = _ => [] };
        await preview.LoadFromPathAsync(run.Reports[0].PdfPath);
        var revisions = new HashSet<string>();
        var submitted = save ? actions.Saves : actions.Prints;
        for (var ordinal = 1; ordinal <= 2; ordinal++)
        {
            if (save) await preview.SaveCopyCommand.ExecuteAsync();
            else await preview.PrintCommand.ExecuteAsync();
            Assert.Equal(ordinal - 1, submitted.Count);
            await preview.UsePresenceCommand.ExecuteAsync();
            Assert.True(ordinal == submitted.Count, $"Action {ordinal}, captures {broker.Captures}, {preview.Status}, {preview.SigningPromptStatus}");
            Assert.Equal(ordinal, broker.Captures);
            var saved = (await store.LoadAsync(run.RunId))!;
            var issued = ReportAttestationService.ResolveIssuedPdfPath(saved, ReportKinds.Certification)!;
            Assert.True(revisions.Add(issued));
            Assert.Equal(await File.ReadAllBytesAsync(issued), (save ? actions.SaveBytes : actions.PrintBytes).Last());
        }
    }

    internal static async Task<TestRunRecord> SeedAsync(FileRunStore store, string id)
    {
        var path = Path.Combine(store.GetRunDirectory(id), "certification.pdf");
        await File.WriteAllBytesAsync(path, "%PDF-1.4 mock report"u8.ToArray());
        var run = new TestRunRecord { RunId = id, Reports = [new() { Kind = ReportKinds.Certification, PdfPath = path }] };
        await store.SaveAsync(run);
        return run;
    }

    private sealed class Actions(string destination) : IReportPrintService, IReportDesktopActions
    {
        public string Destination => destination;
        public bool CancelSave { get; init; }
        public List<string> Prints { get; } = [];
        public List<string> Saves { get; } = [];
        public List<string> Opens { get; } = [];
        public List<byte[]> PrintBytes { get; } = [];
        public List<byte[]> SaveBytes { get; } = [];
        public List<byte[]> OpenBytes { get; } = [];
        public Task<string> PrintAsync(string pdfPath, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Prints.Add(pdfPath);
            PrintBytes.Add(File.ReadAllBytes(pdfPath));
            return Task.FromResult("Print requested.");
        }
        public Task<string> PrintAsync(
            string pdfPath,
            ReportActionAuthorization? authorization,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            authorization?.Consume(new ReportActionSubmission(pdfPath));
            Prints.Add(pdfPath);
            PrintBytes.Add(File.ReadAllBytes(pdfPath));
            return Task.FromResult("Print requested.");
        }
        public async Task<string?> SaveCopyAsync(string pdfPath, CancellationToken cancellationToken = default)
        {
            if (CancelSave) return null;
            SaveBytes.Add(await File.ReadAllBytesAsync(pdfPath, cancellationToken));
            await ReportDesktopActions.CopyToLocalPathAsync(pdfPath, destination, cancellationToken);
            Saves.Add(pdfPath);
            SaveBytes.Add(File.ReadAllBytes(destination));
            return destination;
        }
        public async Task<string?> SaveCopyAsync(
            string pdfPath,
            ReportActionAuthorization? authorization,
            CancellationToken cancellationToken = default)
        {
            if (CancelSave) return null;
            await ReportDesktopActions.CopyToLocalPathAsync(
                pdfPath, destination, authorization, cancellationToken);
            Saves.Add(pdfPath);
            SaveBytes.Add(File.ReadAllBytes(destination));
            return destination;
        }
        public Task OpenInViewerAsync(string pdfPath, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Opens.Add(pdfPath);
            OpenBytes.Add(File.ReadAllBytes(pdfPath));
            return Task.CompletedTask;
        }
    }

    private sealed class InterleavedIssuance(IReportAttestationService inner) : IReportAttestationService
    {
        public string? ReturnedRevisionId { get; private set; }
        public TimeSpan PresenceTimeout => inner.PresenceTimeout;
        public bool NeedsAttestation(TestRunRecord run, string kind) => inner.NeedsAttestation(run, kind);
        public bool HasValidAttestation(TestRunRecord run, string kind) => inner.HasValidAttestation(run, kind);
        public bool HasValidAttestation(TestRunRecord run, string kind, string? revisionId) => inner.HasValidAttestation(run, kind, revisionId);
        public bool HasValidAttestationForPdf(TestRunRecord run, string kind, string path) => inner.HasValidAttestationForPdf(run, kind, path);
        public ReportActionAuthorization? AuthorizeAction(TestRunRecord run, string kind, string? path, ReportActionKind action)
            => inner.AuthorizeAction(run, kind, path, action);
        public async Task<ReportAttestationResult> AttestReviewedAsync(
            TestRunRecord run, string kind, ReviewedWorkingReport review, ReportActionKind? action,
            OperatorCredential? credential, string? pin, bool skipSigning, CancellationToken cancellationToken)
        {
            var result = await inner.AttestReviewedAsync(run, kind, review, action, credential, pin, skipSigning, cancellationToken);
            ReturnedRevisionId = result.Attestation!.RevisionId;
            Assert.True((await inner.AttestAsync(run, kind, credential, pin, skipSigning, cancellationToken)).Succeeded);
            return result;
        }
        public async Task<ReportAttestationResult> AttestAsync(TestRunRecord run, string kind,
            OperatorCredential? credential = null, string? pin = null, bool skipSigning = false,
            CancellationToken cancellationToken = default)
        {
            var result = await inner.AttestAsync(run, kind, credential, pin, skipSigning, cancellationToken);
            ReturnedRevisionId = result.Attestation!.RevisionId;
            Assert.True((await inner.AttestAsync(run, kind, credential, pin, skipSigning, cancellationToken)).Succeeded);
            return result;
        }
        public async Task<ReportAttestationResult> AttestForActionAsync(
            TestRunRecord run, string kind, ReportActionKind action, OperatorCredential? credential = null,
            string? pin = null, bool skipSigning = false, CancellationToken cancellationToken = default)
        {
            var result = await inner.AttestForActionAsync(run, kind, action, credential, pin, skipSigning, cancellationToken);
            ReturnedRevisionId = result.Attestation!.RevisionId;
            Assert.True((await inner.AttestAsync(run, kind, credential, pin, skipSigning, cancellationToken)).Succeeded);
            return result;
        }
    }

    private sealed class NotifyingAttestation(IReportAttestationService inner) : IReportAttestationService
    {
        public Action<ReportAttestationResult>? AfterSigning { get; set; }
        public ReportActionAuthorization? LastAuthorization { get; private set; }
        public int Calls { get; private set; }
        public TimeSpan PresenceTimeout => inner.PresenceTimeout;
        public bool NeedsAttestation(TestRunRecord run, string kind) => inner.NeedsAttestation(run, kind);
        public bool HasValidAttestation(TestRunRecord run, string kind) => inner.HasValidAttestation(run, kind);
        public bool HasValidAttestationForPdf(TestRunRecord run, string kind, string path) => inner.HasValidAttestationForPdf(run, kind, path);
        public ReportActionAuthorization? AuthorizeAction(TestRunRecord run, string kind, string? path, ReportActionKind action)
            => inner.AuthorizeAction(run, kind, path, action);
        public async Task<ReportAttestationResult> AttestReviewedAsync(
            TestRunRecord run, string kind, ReviewedWorkingReport review, ReportActionKind? action,
            OperatorCredential? credential, string? pin, bool skipSigning, CancellationToken cancellationToken)
        {
            Calls++;
            var result = await inner.AttestReviewedAsync(run, kind, review, action, credential, pin, skipSigning, cancellationToken);
            LastAuthorization = result.Authorization;
            AfterSigning?.Invoke(result);
            return result;
        }
        public async Task<ReportAttestationResult> AttestAsync(TestRunRecord run, string kind,
            OperatorCredential? credential = null, string? pin = null, bool skipSigning = false, CancellationToken cancellationToken = default)
        {
            Calls++;
            var result = await inner.AttestAsync(run, kind, credential, pin, skipSigning, cancellationToken);
            AfterSigning?.Invoke(result);
            return result;
        }
        public async Task<ReportAttestationResult> AttestForActionAsync(
            TestRunRecord run, string kind, ReportActionKind action, OperatorCredential? credential = null,
            string? pin = null, bool skipSigning = false, CancellationToken cancellationToken = default)
        {
            Calls++;
            var result = await inner.AttestForActionAsync(run, kind, action, credential, pin, skipSigning, cancellationToken);
            LastAuthorization = result.Authorization;
            AfterSigning?.Invoke(result);
            return result;
        }
    }

    private sealed class HeldDesktopActions : IReportDesktopActions, IReportPrintService
    {
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int SaveCalls { get; private set; }
        public int SaveToCalls { get; private set; }
        public int PrintCalls { get; private set; }
        public int OpenCalls { get; private set; }
        public int ConsumedAuthorizations { get; private set; }
        public ReportActionAuthorization? LastAuthorization { get; private set; }
        public async Task<string?> SaveCopyAsync(string path, CancellationToken cancellationToken = default)
        {
            SaveCalls++;
            _ = Started.TrySetResult();
            await Release.Task;
            cancellationToken.ThrowIfCancellationRequested();
            return "saved.pdf";
        }
        public async Task<string?> SaveCopyAsync(
            string path,
            ReportActionAuthorization? authorization,
            CancellationToken cancellationToken = default)
        {
            SaveCalls++;
            LastAuthorization = authorization;
            _ = Started.TrySetResult();
            await Release.Task;
            cancellationToken.ThrowIfCancellationRequested();
            authorization?.Consume(new ReportActionSubmission(path));
            if (authorization is not null) ConsumedAuthorizations++;
            SaveToCalls++;
            return "saved.pdf";
        }
        public Task<string> PrintAsync(string path, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            PrintCalls++;
            return Task.FromResult("Submitted.");
        }
        public async Task<string> PrintAsync(
            string path,
            ReportActionAuthorization? authorization,
            CancellationToken cancellationToken = default)
        {
            _ = Started.TrySetResult();
            await Release.Task;
            cancellationToken.ThrowIfCancellationRequested();
            authorization?.Consume(new ReportActionSubmission(path));
            PrintCalls++;
            return "Submitted.";
        }
        public Task OpenInViewerAsync(string path, CancellationToken cancellationToken = default)
        { OpenCalls++; return Task.CompletedTask; }
    }

    private sealed class DelayedAttestation : IReportAttestationService
    {
        public ReportAttestationResult Result { get; init; } = new() { Succeeded = true };
        public TimeSpan PresenceTimeout => TimeSpan.FromSeconds(20);
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public string? CapturedRunId { get; private set; }
        public int Calls { get; private set; }
        public bool NeedsAttestation(TestRunRecord run, string reportKind) => true;
        public bool HasValidAttestation(TestRunRecord run, string reportKind) => false;
        public ReportActionAuthorization? AuthorizeAction(TestRunRecord run, string reportKind, string? path, ReportActionKind action) => null;
        public Task<ReportAttestationResult> AttestReviewedAsync(
            TestRunRecord run, string kind, ReviewedWorkingReport review, ReportActionKind? action,
            OperatorCredential? credential, string? pin, bool skipSigning, CancellationToken cancellationToken)
            => AttestAsync(run, kind, credential, pin, skipSigning, cancellationToken);
        public async Task<ReportAttestationResult> AttestAsync(TestRunRecord run, string reportKind, OperatorCredential? credential = null,
            string? pin = null, bool skipSigning = false, CancellationToken cancellationToken = default)
        {
            CapturedRunId = run.RunId;
            Calls++;
            _ = Started.TrySetResult();
            await Release.Task;
            // Simulate a provider completing late despite cancellation; it must never resume the old action.
            return Result;
        }
        public Task<ReportAttestationResult> AttestForActionAsync(
            TestRunRecord run, string reportKind, ReportActionKind action, OperatorCredential? credential = null,
            string? pin = null, bool skipSigning = false, CancellationToken cancellationToken = default)
            => AttestAsync(run, reportKind, credential, pin, skipSigning, cancellationToken);
    }

    public void Dispose() { if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true); }
}

internal sealed class PhysicalRecordingBroker : IOperatorCredentialBroker
{
    internal int Captures { get; private set; }
    internal OperatorCredential Badge => new() { DisplayName = "Current badge", Serial = "current", CapturedAt = DateTimeOffset.UtcNow.AddSeconds(-1) };
    public bool IsMock => false;
    public bool CanSign => false;
    public string? SigningAlgorithm => null;
    public string StatusText => "Recording presence";
    public Task<CredentialCaptureResult> WaitForPresenceAsync(TimeSpan timeout, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Captures++;
        return Task.FromResult(new CredentialCaptureResult { Credential = Badge });
    }
    public Task<CredentialSignResult> TrySignPayloadAsync(byte[] payload, OperatorCredential credential,
        string? pin = null, CancellationToken cancellationToken = default) => throw new NotSupportedException();
}


internal sealed class PhysicalPrintFixture : IDisposable, Core.Time.IClock
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("print-grant-");
    private readonly AppSettings _settings = new() { AllowPresenceInLieuOfSigning = true, RequireAttestationBeforeExport = true };
    private TimeSpan _offset;
    public DateTimeOffset UtcNow => DateTimeOffset.UtcNow + _offset;
    public void Dispose() => _root.Delete(recursive: true);

    internal async Task<ReportActionAuthorization> IssueAsync()
    {
        var store = new FileRunStore(_root.FullName);
        var run = await ReportActionTests.SeedAsync(store, "print-boundary");
        var broker = new PhysicalRecordingBroker();
        var service = new FixtureReportAttestationService(broker, store, _settings, clock: this);
        var approved = await service.AttestForActionAsync(run, ReportKinds.Certification, ReportActionKind.Print, broker.Badge);
        Assert.True(approved.Succeeded, approved.Message);
        var grant = Assert.IsType<ReportActionAuthorization>(approved.Authorization);
        var transition = Guid.NewGuid();
        Assert.True(grant.TryBindTransition(transition));
        Assert.True(grant.TryAdopt(transition, run.RunId, grant.RevisionId, grant.ReportKind, grant.PdfPath));
        return grant;
    }

    internal void Change(string scenario)
    {
        if (scenario == "expired") _offset = TimeSpan.FromSeconds(61);
        if (scenario == "revoked") _settings.AllowPresenceInLieuOfSigning = false;
    }
}
