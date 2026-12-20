using System.Collections.ObjectModel;
using System.Threading.Tasks;
using Avalonia.Media.Imaging;
using HardwareTest.Core.Credentials;
using HardwareTest.Core.Reporting;
using HardwareTest.Core.Runs;
using HardwareTest.Core.Settings;
using HardwareTest.OpenTap.Host;
using HardwareTest.Reporting;
using HardwareTest.Reporting.NativePrinting;
using HardwareTest.Reporting.Pdf;
using HardwareTest.UiThreading;
using ReactiveUI;
using ReactiveUI.SourceGenerators;

namespace HardwareTest.Features.ReportPreview;

public partial class ReportPreviewViewModel : ReactiveObject, IDisposable
{
    private readonly IRunStore _runStore;
    private readonly IReportService _reportService;
    private readonly OperatorSession? _operatorSession;
    private readonly IReportAttestationService? _attestation;
    private readonly IReportPrintService? _printer;
    private readonly IReportDesktopActions? _desktop;
    private readonly AppSettings? _settings;
    private readonly object _selectionLock = new();
    private bool _selectionLoading;
    private bool _actionInProgress;
    internal Func<string, List<Bitmap>>? PreviewRenderer { get; set; }
    internal Func<string, int, CancellationToken, (int PageCount, ReportPreviewPage Page)> EncodedPreviewRenderer
    { get; set; } = ReportWorkerClient.RenderPreviewPage;
    internal Func<ReportPreviewPage, Bitmap>? PreviewBitmapDecoder { get; set; }
    private readonly SemaphoreSlim _actionGate = new(1, 1);
    private readonly SemaphoreSlim _previewSwapGate = new(1, 1);
    private CancellationTokenSource _selectionCancellation = new();
    private CancellationTokenSource? _signingCancellation;
    private CancellationTokenSource? _printCancellation;
    private OwnedEvidenceSnapshot? _viewerEvidence;
    private long _selectionVersion;
    private PendingAction? _pending;
    private OperatorCredential? _capturedCredential;
    private enum ActionKind { Sign, Save, Print, Open }
    private sealed record PendingAction(TestRunRecord Run, string Kind, ActionKind Action, long Version, ReviewedWorkingReport Review);
    private sealed record LoadedSelection(long Version, CancellationToken Token);
    private sealed record SigningOperation(PendingAction Pending, CancellationToken Token, string? Pin, OperatorCredential? Credential);


    /// Test seam: routes UI work synchronously instead of through the Avalonia dispatcher.
    public Action<Action>? UiScheduler { get; set; }

    public ReportPreviewViewModel(
        IRunStore runStore,
        IReportService reportService,
        OperatorSession? operatorSession = null,
        IReportAttestationService? attestation = null,
        IReportPrintService? printer = null,
        IReportDesktopActions? desktop = null,
        AppSettings? settings = null)
    {
        _runStore = runStore;
        _reportService = reportService;
        _operatorSession = operatorSession;
        _attestation = attestation;
        _printer = printer;
        _desktop = desktop;
        _settings = settings;
        Pages = [];
        Status = "Select a run PDF to preview.";

        PreviousPageCommand = ReactiveCommand.CreateFromTask(() => NavigateToPageAsync(CurrentPage - 1));
        NextPageCommand = ReactiveCommand.CreateFromTask(() => NavigateToPageAsync(CurrentPage + 1));
        GoToPageCommand = ReactiveCommand.CreateFromTask(() =>
            NavigateToPageAsync(int.TryParse(PageInput, out var number) ? number : 0));
        RetryPageCommand = ReactiveCommand.CreateFromTask(() => NavigateToPageAsync(_failedPage));
        LoadLatestCommand = ReactiveCommand.CreateFromTask(LoadLatestAsync);
        PrintCommand = ReactiveCommand.CreateFromTask(() => RequestActionAsync(ActionKind.Print));
        SignCommand = ReactiveCommand.CreateFromTask(() => RequestActionAsync(ActionKind.Sign));
        SaveCopyCommand = ReactiveCommand.CreateFromTask(() => RequestActionAsync(ActionKind.Save));
        OpenInViewerCommand = ReactiveCommand.CreateFromTask(() => RequestActionAsync(ActionKind.Open));
        SignAndContinueCommand = ReactiveCommand.CreateFromTask(() => CompleteSigningAsync(false));
        UsePresenceCommand = ReactiveCommand.CreateFromTask(() => CompleteSigningAsync(true));
        CancelSigningCommand = ReactiveCommand.Create(CancelSigning);
        CancelPrintCommand = ReactiveCommand.Create(CancelPrint);
        NavigateToResultsCommand = ReactiveCommand.Create(
            () => NavigateToResultsRequested?.Invoke(this, EventArgs.Empty));
    }

    public ObservableCollection<Bitmap> Pages { get; }
    public ReactiveCommand<ReactiveUI.Primitives.RxVoid, ReactiveUI.Primitives.RxVoid> LoadLatestCommand { get; }
    public ReactiveCommand<ReactiveUI.Primitives.RxVoid, ReactiveUI.Primitives.RxVoid> PrintCommand { get; }
    public ReactiveCommand<ReactiveUI.Primitives.RxVoid, ReactiveUI.Primitives.RxVoid> NavigateToResultsCommand { get; }

    /// Raised when the operator wants to open Results to pick a PDF.
    public event EventHandler? NavigateToResultsRequested;

    public ReactiveCommand<ReactiveUI.Primitives.RxVoid, ReactiveUI.Primitives.RxVoid> SignCommand { get; }
    public ReactiveCommand<ReactiveUI.Primitives.RxVoid, ReactiveUI.Primitives.RxVoid> SaveCopyCommand { get; }
    public ReactiveCommand<ReactiveUI.Primitives.RxVoid, ReactiveUI.Primitives.RxVoid> OpenInViewerCommand { get; }
    public ReactiveCommand<ReactiveUI.Primitives.RxVoid, ReactiveUI.Primitives.RxVoid> SignAndContinueCommand { get; }
    public ReactiveCommand<ReactiveUI.Primitives.RxVoid, ReactiveUI.Primitives.RxVoid> UsePresenceCommand { get; }
    public ReactiveCommand<ReactiveUI.Primitives.RxVoid, ReactiveUI.Primitives.RxVoid> CancelSigningCommand { get; }
    public ReactiveCommand<ReactiveUI.Primitives.RxVoid, ReactiveUI.Primitives.RxVoid> CancelPrintCommand { get; }
    [Reactive] private bool _showSigningPrompt;
    [Reactive] private bool _showSigningPin;
    [Reactive] private string _signingPin = string.Empty;
    [Reactive] private string _signingPromptStatus = string.Empty;
    [Reactive] private string _signButtonLabel = "Sign report";
    [Reactive] private string _reportSummary = "Unsigned";
    public bool AllowPresenceFallback => _settings?.AllowPresenceInLieuOfSigning == true;

    [Reactive] private string? _pdfPath;
    [Reactive] private string _status = string.Empty;
    [Reactive] private bool _isBusy;
    [Reactive] private bool _isLoadingReport;
    [Reactive] private bool _isPrinting;
    [Reactive] private string _printStatus = string.Empty;

    public bool ShowEmptyState => Pages.Count == 0 && !IsLoadingReport;

    private Task RunOnUiAsync(Action action) => UiDispatch.RunAsync(action, UiScheduler);

    public Task LoadFromPathAsync(string path) => LoadFromPathCoreAsync(path, null);

    private async Task<LoadedSelection?> LoadFromPathCoreAsync(string path, long? expectedVersion,
        ReviewedWorkingReport? refresh = null)
    {
        LoadedSelection? selection = null;
        await RunOnUiAsync(() =>
        {
            var resetVersion = ResetSelection(expectedVersion, loading: true);
            if (resetVersion is null) return;
            lock (_selectionLock)
            {
                if (resetVersion != _selectionVersion) return;
                selection = new LoadedSelection(resetVersion.Value, _selectionCancellation.Token);
            }
            IsBusy = true;
            IsLoadingReport = true;
            Status = "Loading report…";
            this.RaisePropertyChanged(nameof(ShowEmptyState));
        }).ConfigureAwait(false);
        if (selection is null) return null;
        var version = selection.Version;
        _operatorSession?.TouchActivity();
        try
        {
            TestRunRecord? refreshedRun = null;
            if (refresh is not null)
            {
                try
                {
                    (path, refreshedRun) = await refresh.ResolveRefreshAsync(_runStore, _reportService, selection.Token)
                        .ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    await RunOnUiAsync(() =>
                    {
                        if (IsCurrentSelection(selection)) Status = "Report refresh failed: " + ex.Message;
                    }).ConfigureAwait(false);
                    return null;
                }
            }
            if (!File.Exists(path))
            {
                await RunOnUiAsync(() =>
                {
                    if (version == _selectionVersion) Status = $"File not found: {path}";
                }).ConfigureAwait(false);
                return null;
            }

            string summary;
            TestRunRecord? selectedRun = null;
            RunReportArtifact? artifact = null;
            Exception? ownershipFailure = null;
            try
            {
                selectedRun = await Task.Run(() => FindRunForPdfAsync(path)).ConfigureAwait(false)
                    ?? throw new InvalidDataException("The selected PDF is not owned by a saved run.");
                artifact = selectedRun.Reports.FirstOrDefault(report =>
                    ReportAttestationService.PathEquals(report.PdfPath, path))
                    ?? throw new InvalidDataException("The selected PDF is not an unambiguous report artifact.");
                summary = await Task.Run(() => DescribeReport(selectedRun, path)).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                ownershipFailure = ex;
                summary = "Verification failed: " + ex.Message;
            }
            if (version != _selectionVersion) return null;
            if (ownershipFailure is not null)
            {
                await RunOnUiAsync(() =>
                {
                    if (version == _selectionVersion) Status = summary;
                }).ConfigureAwait(false);
                return null;
            }
            if (selectedRun is null || artifact is null)
                throw new InvalidDataException("The selected PDF ownership lookup did not complete.");
            try
            {
                var directory = _runStore.GetRunDirectory(selectedRun.RunId);
                RunEvidenceSnapshot? working = null;
                OwnedEvidenceSnapshot evidence;
                // Serialize working-copy capture with regeneration, but never hold the
                // report lock while rendering, waiting for the UI or prompting for a badge.
                using (var lease = _attestation is not null && ReportArtifactRoles.IsWorking(artifact.Role)
                    ? await ReportRevisions.LockAsync(directory, selection.Token).ConfigureAwait(false) : null)
                {
                    if (lease is not null)
                    {
                        working = await _runStore.LoadEvidenceSnapshotAsync(selectedRun.RunId, selection.Token).ConfigureAwait(false);
                        if (working is null || !ReportAttestationService.PathEquals(path,
                                ReportAttestationService.ResolveWorkingPdfPath(working.Run, artifact.Kind)))
                        {
                            throw new InvalidDataException("The working report changed. Reopen it to review.");
                        }
                    }
                    if (refresh is not null && !refresh.MatchesRefresh(refreshedRun!, working, artifact.Kind))
                        throw new InvalidDataException("The run changed again during review. Reopen the working report.");
                    evidence = RunEvidenceFiles.Capture(directory, path, RunEvidenceFiles.LocationFor(artifact), Path.GetFileName(path));
                }
                using var owned = evidence;
                if (!await ReplacePreviewAsync(path, owned.Path, summary, selection, working, artifact.Kind).ConfigureAwait(false))
                    return null;
            }
            catch (Exception ex)
            {
                await RunOnUiAsync(() =>
                {
                    if (version != _selectionVersion) return;
                    Status = $"Preview failed: {ex.Message}";
                    this.RaisePropertyChanged(nameof(ShowEmptyState));
                }).ConfigureAwait(false);
                return null;
            }
        }
        finally
        {
            lock (_selectionLock)
            {
                if (version == _selectionVersion) _selectionLoading = false;
            }
            await RunOnUiAsync(() =>
            {
                FinishLoadingReport(version);
            }).ConfigureAwait(false);
        }
        lock (_selectionLock)
        {
            return selection.Version == _selectionVersion && selection.Token == _selectionCancellation.Token
                && !selection.Token.IsCancellationRequested ? selection : null;
        }
    }

    private async Task LoadLatestAsync()
    {
        if (ResetSelection(null, loading: true) is not { } version) return;
        try
        {
            var runs = await _runStore.ListAsync().ConfigureAwait(false);
            var latest = runs.FirstOrDefault();
            if (latest is null)
            {
                await RunOnUiAsync(() => { if (version == _selectionVersion) Status = "No saved runs."; }).ConfigureAwait(false);
                return;
            }

            var run = await _runStore.LoadAsync(latest.RunId).ConfigureAwait(false);
            if (run is null)
            {
                await RunOnUiAsync(() => { if (version == _selectionVersion) Status = "Failed to load run."; }).ConfigureAwait(false);
                return;
            }
            if (version != _selectionVersion) return;

            if (run.HasWorkerLoss)
            {
                await RunOnUiAsync(() =>
                {
                    if (version == _selectionVersion)
                        Status = "The latest report is unavailable after a Worker failure. Open Results to review diagnostics.";
                }).ConfigureAwait(false);
                return;
            }

            var path = ReportAttestationService.ResolveDefaultWorkingPdfPath(run, run.DefaultReportKind ?? ProgramCatalog.ResolveDefaultReportKind(run.PlanId));
            if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
            {
                if (run.IsSchemaReadOnly)
                {
                    await RunOnUiAsync(() => { if (version == _selectionVersion) Status = "This run is read-only; its working report is unavailable."; }).ConfigureAwait(false);
                    return;
                }
                IReadOnlyList<string> kinds = run.IsDiagnosticSelection ? [ReportKinds.Status]
                    : run.RequestedReportKinds.Count > 0 ? run.RequestedReportKinds : ProgramCatalog.ResolveReportKinds(run.PlanId);
                _ = await _reportService.GenerateReportsAsync(run, kinds).ConfigureAwait(false);
                path = ReportAttestationService.ResolveDefaultWorkingPdfPath(run, run.DefaultReportKind ?? ProgramCatalog.ResolveDefaultReportKind(run.PlanId));
            }
            if (string.IsNullOrWhiteSpace(path))
            {
                await RunOnUiAsync(() => { if (version == _selectionVersion) Status = "No working report available."; }).ConfigureAwait(false);
                return;
            }

            _ = await LoadFromPathCoreAsync(path, version).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            await RunOnUiAsync(() => { if (version == _selectionVersion) Status = "Report load failed: " + ex.Message; }).ConfigureAwait(false);
        }
        finally
        {
            lock (_selectionLock)
            {
                if (version == _selectionVersion) _selectionLoading = false;
            }
            await RunOnUiAsync(() => FinishLoadingReport(version)).ConfigureAwait(false);
        }
    }

    public void CancelPendingAction() => ResetSelection(null);

    private void CancelSigning() => ResetSelection(null, signingCancelled: true);

    private void FinishLoadingReport(long version)
    {
        if (version != _selectionVersion)
        {
            return;
        }

        IsLoadingReport = false;
        IsBusy = _actionInProgress;
        this.RaisePropertyChanged(nameof(ShowEmptyState));
    }

    private void CancelPrint()
    {
        CancellationTokenSource? cancellation;
        lock (_selectionLock)
        {
            cancellation = _printCancellation;
            cancellation?.Cancel();
        }
        if (cancellation is null) return;
        PostPrintCancellationStatus(cancellation);
    }

    private void PostPrintCancellationStatus(CancellationTokenSource cancellation)
    {
        UiDispatch.Post(() =>
        {
            if (ReferenceEquals(_printCancellation, cancellation) && IsPrinting)
                PrintStatus = "Cancellation requested. Waiting for the printer driver to return.";
        }, UiScheduler);
    }

    private long? ResetSelection(long? expectedVersion, bool loading = false, bool signingCancelled = false)
    {
        long version;
        CancellationTokenSource? printCancellation;
        lock (_selectionLock)
        {
            if (_previewDisposed || (expectedVersion is not null && expectedVersion != _selectionVersion)) return null;
            version = ++_selectionVersion;
            _selectionLoading = loading;
            printCancellation = _printCancellation;
            _selectionCancellation.Cancel();
            _selectionCancellation.Dispose();
            _selectionCancellation = new CancellationTokenSource();
            var signingCancellation = _signingCancellation;
            _signingCancellation = null;
            signingCancellation?.Cancel();
            signingCancellation?.Dispose();
            _pending = null;
            _capturedCredential = null;
        }
        if (printCancellation is not null) PostPrintCancellationStatus(printCancellation);
        UiDispatch.Post(() =>
        {
            if (version != _selectionVersion) return;
            ResetPageRequest();
            IsLoadingReport = loading && _selectionLoading;
            IsBusy = IsLoadingReport || _actionInProgress;
            ShowSigningPrompt = false;
            ShowSigningPin = false;
            SigningPromptStatus = string.Empty;
            SigningPin = string.Empty;
            if (signingCancelled)
            {
                Status = "Report signing cancelled.";
            }

            this.RaisePropertyChanged(nameof(ShowEmptyState));
        }, UiScheduler);
        return version;
    }

    private async Task PerformActionAsync(
        ActionKind action,
        string path,
        CancellationToken token,
        ReportActionAuthorization? authorization = null)
    {
        token.ThrowIfCancellationRequested();
        string message;
        switch (action)
        {
            case ActionKind.Print:
                message = await PrintSelectedAsync(path, token, authorization).ConfigureAwait(false);
                break;
            case ActionKind.Save:
                var saved = _desktop is null ? throw new InvalidOperationException("Saving is unavailable.")
                    : await _desktop.SaveCopyAsync(path, authorization, token).ConfigureAwait(false);
                message = saved is null ? "Save cancelled." : "Saved a copy to " + saved;
                break;
            case ActionKind.Open:
                if (_desktop is null) throw new InvalidOperationException("Opening a PDF viewer is unavailable.");
                await _desktop.OpenInViewerAsync(path, token).ConfigureAwait(false);
                message = "Opened PDF in the system viewer.";
                break;
            default: return;
        }
        if (!token.IsCancellationRequested)
        {
            await RunOnUiAsync(() =>
        {
            if (!token.IsCancellationRequested) Status = message;
        }).ConfigureAwait(false);
        }
    }

    private async Task<string> PrintSelectedAsync(
        string path,
        CancellationToken selectionToken,
        ReportActionAuthorization? authorization)
    {
        if (_printer is null) return "Printing is unavailable.";
        CancellationTokenSource cancellation;
        lock (_selectionLock)
        {
            selectionToken.ThrowIfCancellationRequested();
            if (_printCancellation is not null) return "A print operation is already in progress. Wait for it to finish.";
            cancellation = CancellationTokenSource.CreateLinkedTokenSource(selectionToken);
            _printCancellation = cancellation;
        }
        var message = "Print cancelled. No submission was confirmed.";
        try
        {
            await RunOnUiAsync(() =>
            {
                if (!ReferenceEquals(_printCancellation, cancellation)) return;
                IsPrinting = true;
                PrintStatus = cancellation.IsCancellationRequested
                    ? "Cancellation requested. Waiting for the printer driver to return."
                    : $"Printing {path}…";
            }).ConfigureAwait(false);
            cancellation.Token.ThrowIfCancellationRequested();
            // Await the actual job: native dialog/driver calls cannot be interrupted safely.
            message = await _printer.PrintAsync(path, authorization, cancellation.Token).ConfigureAwait(false);
            return message;
        }
        catch (OperationCanceledException) { return message; }
        catch (Exception ex)
        {
            message = "Print failed: " + ex.Message + " Retry, save a copy, or open the PDF viewer.";
            return message;
        }
        finally
        {
            try
            {
                await RunOnUiAsync(() =>
                {
                    if (!ReferenceEquals(_printCancellation, cancellation)) return;
                    IsPrinting = false;
                    PrintStatus = selectionToken.IsCancellationRequested ? "Previous print job: " + message : message;
                }).ConfigureAwait(false);
            }
            finally
            {
                lock (_selectionLock)
                {
                    if (ReferenceEquals(_printCancellation, cancellation)) _printCancellation = null;
                }
                cancellation.Dispose();
            }
        }
    }

    public async Task PrintFromPathAsync(string path)
    {
        var selection = await LoadFromPathCoreAsync(path, _selectionVersion).ConfigureAwait(false);
        if (selection is not null)
            await RequestActionAsync(ActionKind.Print, selection.Version, selection.Token).ConfigureAwait(false);
    }

    internal async Task PrintFromPathAsync(ReportActionAuthorization authorization, Guid expectedTransitionId)
    {
        ArgumentNullException.ThrowIfNull(authorization);
        try
        {
            if (!authorization.IsActive || authorization.Action != ReportActionKind.Print) return;
            var selection = await LoadFromPathCoreAsync(authorization.PdfPath, _selectionVersion).ConfigureAwait(false);
            if (selection is null) return;
            var run = await FindRunForPdfAsync(authorization.PdfPath).ConfigureAwait(false);
            var artifact = run?.Reports.FirstOrDefault(item => ReportArtifactRoles.IsIssued(item.Role)
                && ReportAttestationService.PathEquals(item.PdfPath, authorization.PdfPath));
            if (run is null || artifact?.RevisionId is null
                || !authorization.TryAdopt(
                    expectedTransitionId,
                    run.RunId,
                    artifact.RevisionId,
                    artifact.Kind,
                    artifact.PdfPath))
            {
                await RunOnUiAsync(() => Status = "Certified print handoff no longer matches the loaded revision.").ConfigureAwait(false);
                return;
            }

            await RequestActionAsync(
                ActionKind.Print,
                selection.Version,
                selection.Token,
                authorization).ConfigureAwait(false);
        }
        finally
        {
            authorization.Dispose();
        }
    }

    private string DescribeReport(TestRunRecord? run, string path)
    {
        var artifact = run?.Reports.FirstOrDefault(r => ReportAttestationService.PathEquals(r.PdfPath, path));
        if (run is null || artifact is null || !ReportArtifactRoles.IsIssued(artifact.Role)) return "Unsigned · working copy";
        var stamp = ReportAttestationService.FindForArtifact(run, artifact);
        var label = string.Equals(stamp?.Kind, AttestationKind.Presence, StringComparison.OrdinalIgnoreCase)
            ? "Presence recorded · fresh capture required for each action"
            : _attestation?.HasValidAttestationForPdf(run, artifact.Kind, path) == true
                ? stamp?.Algorithm == AttestationAlgorithm.MockHmac ? "Digitally signed (mock)" : "Digitally signed"
                : "Verification failed";
        return $"{label} · {stamp?.DisplayName ?? "Unknown signer"} · {stamp?.CapturedAt:u} · revision {artifact.RevisionNumber}";
    }

    private async Task<TestRunRecord?> FindRunForPdfAsync(string pdfPath)
    {
        var runId = ReportAttestationService.GuessRunIdFromPdfPath(pdfPath);
        if (!string.IsNullOrWhiteSpace(runId))
        {
            var byFolder = await _runStore.LoadAsync(runId).ConfigureAwait(false);
            if (byFolder is not null && ReportAttestationService.RunOwnsPdf(byFolder, pdfPath))
            {
                return byFolder;
            }
        }

        foreach (var summary in await _runStore.ListAsync().ConfigureAwait(true))
        {
            var loaded = await _runStore.LoadAsync(summary.RunId).ConfigureAwait(false);
            if (loaded is not null && ReportAttestationService.RunOwnsPdf(loaded, pdfPath))
            {
                return loaded;
            }
        }

        return null;
    }

}
