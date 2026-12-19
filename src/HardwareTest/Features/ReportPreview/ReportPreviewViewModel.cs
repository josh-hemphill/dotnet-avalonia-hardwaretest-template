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
    internal Func<string, CancellationToken, IReadOnlyList<ReportPreviewPage>>? EncodedPreviewRenderer { get; set; }
    internal Func<ReportPreviewPage, Bitmap>? PreviewBitmapDecoder { get; set; }
    private readonly SemaphoreSlim _actionGate = new(1, 1);
    private readonly SemaphoreSlim _previewSwapGate = new(1, 1);
    private CancellationTokenSource _selectionCancellation = new();
    private CancellationTokenSource? _signingCancellation;
    private CancellationTokenSource? _printCancellation;
    private long _selectionVersion;
    private PendingAction? _pending;
    private OperatorCredential? _capturedCredential;
    private enum ActionKind { Sign, Save, Print, Open }
    private sealed record PendingAction(TestRunRecord Run, string Kind, ActionKind Action, long Version);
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

    private async Task<LoadedSelection?> LoadFromPathCoreAsync(string path, long? expectedVersion)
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
            string summary;
            try
            {
                var selectedRun = await Task.Run(() => FindRunForPdfAsync(path)).ConfigureAwait(false);
                summary = await Task.Run(() => DescribeReport(selectedRun, path)).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                summary = "Verification failed: " + ex.Message;
            }
            if (version != _selectionVersion) return null;
            if (!File.Exists(path))
            {
                await RunOnUiAsync(() =>
                {
                    if (version == _selectionVersion) Status = $"File not found: {path}";
                }).ConfigureAwait(false);
                return null;
            }

            try
            {
                _ = await ReplacePreviewAsync(path, summary, selection).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                await RunOnUiAsync(() =>
                {
                    if (version != _selectionVersion) return;
                    Status = $"Preview failed: {ex.Message}";
                    this.RaisePropertyChanged(nameof(ShowEmptyState));
                }).ConfigureAwait(false);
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
        var version = ResetSelection(null, loading: true)!.Value;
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

            var path = ReportAttestationService.ResolveDefaultWorkingPdfPath(run, run.DefaultReportKind ?? ProgramCatalog.ResolveDefaultReportKind(run.PlanId));
            if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
            {
                if (run.IsSchemaReadOnly)
                {
                    await RunOnUiAsync(() => { if (version == _selectionVersion) Status = "This run is read-only; its working report is unavailable."; }).ConfigureAwait(false);
                    return;
                }
                var kinds = run.RequestedReportKinds.Count > 0 ? run.RequestedReportKinds : ProgramCatalog.ResolveReportKinds(run.PlanId);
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
            if (expectedVersion is not null && expectedVersion != _selectionVersion) return null;
            version = ++_selectionVersion;
            _selectionLoading = loading;
            printCancellation = _printCancellation;
            _selectionCancellation.Cancel();
            _selectionCancellation.Dispose();
            _selectionCancellation = new CancellationTokenSource();
            _signingCancellation?.Cancel();
            _pending = null;
            _capturedCredential = null;
        }
        if (printCancellation is not null) PostPrintCancellationStatus(printCancellation);
        UiDispatch.Post(() =>
        {
            if (version != _selectionVersion) return;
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
        string selectedPath,
        PreviewState preview,
        long version,
        CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (!await RevalidateActionGrantAsync(
                action, selectedPath, preview, version, token).ConfigureAwait(false))
        {
            await RunOnUiAsync(() =>
            {
                if (version == _selectionVersion)
                    Status = "The selected report or its authorization changed. The action was cancelled.";
            }).ConfigureAwait(false);
            return;
        }
        string message;
        switch (action)
        {
            case ActionKind.Print:
                message = await PrintSelectedAsync(
                    preview.Snapshot.Path,
                    selectedPath,
                    async workerToken =>
                    {
                        workerToken.ThrowIfCancellationRequested();
                        return await RevalidateActionGrantAsync(
                            action, selectedPath, preview, version, token).ConfigureAwait(false);
                    },
                    token).ConfigureAwait(false);
                break;
            case ActionKind.Save:
                if (_desktop is not IRevalidatingReportSaveActions saveActions)
                    throw new InvalidOperationException("Secure saving is unavailable.");
                using (var target = await saveActions.PickSaveCopyDestinationAsync(
                           selectedPath, token).ConfigureAwait(false))
                {
                    if (target is null)
                    {
                        message = "Save cancelled.";
                        break;
                    }
                    if (!await RevalidateActionGrantAsync(
                            action, selectedPath, preview, version, token, target).ConfigureAwait(false))
                    {
                        message = "The selected report, authorization, or save target changed. Save was cancelled.";
                        break;
                    }
                    var saved = await saveActions.SaveCopyToAsync(
                        preview.Snapshot.Path, target, token).ConfigureAwait(false);
                    message = "Saved a copy to " + saved;
                }
                break;
            case ActionKind.Open:
                if (_desktop is null) throw new InvalidOperationException("Opening a PDF viewer is unavailable.");
                await _desktop.OpenInViewerAsync(preview.Snapshot.Path, token).ConfigureAwait(false);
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

    private async Task<bool> RevalidateActionGrantAsync(
        ActionKind action,
        string selectedPath,
        PreviewState preview,
        long version,
        CancellationToken token,
        IReportSaveTarget? saveTarget = null)
    {
        token.ThrowIfCancellationRequested();
        lock (_selectionLock)
        {
            if (_selectionLoading || version != _selectionVersion || token != _selectionCancellation.Token
                || preview.Released || !ReferenceEquals(_activePreview, preview)
                || !ReportAttestationService.PathEquals(PdfPath, selectedPath)
                || !ReportAttestationService.PathEquals(preview.SelectedPath, selectedPath)) return false;
        }
        if (!File.Exists(selectedPath)) return false;
        if (saveTarget is not null)
        {
            if (string.IsNullOrWhiteSpace(saveTarget.LocalPath)
                || ReportAttestationService.PathEquals(saveTarget.LocalPath, selectedPath)
                || ReportAttestationService.PathEquals(saveTarget.LocalPath, preview.Snapshot.Path)) return false;
            _ = Path.GetFullPath(saveTarget.LocalPath);
        }

        var run = await Task.Run(() => FindRunForPdfAsync(selectedPath), token).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        if (run is not null)
        {
            var effective = action == ActionKind.Print
                ? ReportAttestationService.ResolvePrintOrExportPdfPath(run, selectedPath)
                : selectedPath;
            if (!ReportAttestationService.PathEquals(effective, selectedPath)
                || !ReportAttestationService.RunOwnsPdf(run, selectedPath)) return false;
            var kind = ReportAttestationService.KindForPdf(run, selectedPath);
            var artifact = run.Reports.FirstOrDefault(report =>
                ReportAttestationService.PathEquals(report.PdfPath, selectedPath));
            var needsAuthorization = action is ActionKind.Save or ActionKind.Print
                && _attestation?.NeedsAttestation(run, kind) == true;
            if (needsAuthorization && (artifact is null || !ReportArtifactRoles.IsIssued(artifact.Role)
                    || _attestation?.HasValidAttestationForPdf(run, kind, selectedPath) != true)) return false;
        }
        if (!preview.Snapshot.MatchesSelectedFile(selectedPath, token)) return false;

        lock (_selectionLock)
        {
            return !_selectionLoading && version == _selectionVersion
                && token == _selectionCancellation.Token && !token.IsCancellationRequested
                && !preview.Released && ReferenceEquals(_activePreview, preview)
                && ReportAttestationService.PathEquals(PdfPath, selectedPath)
                && ReportAttestationService.PathEquals(preview.SelectedPath, selectedPath);
        }
    }

    private async Task<string> PrintSelectedAsync(
        string inputPath,
        string displayPath,
        Func<CancellationToken, Task<bool>> revalidate,
        CancellationToken selectionToken)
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
                    : $"Printing {displayPath}…";
            }).ConfigureAwait(false);
            cancellation.Token.ThrowIfCancellationRequested();
            // Await the actual job: native dialog/driver calls cannot be interrupted safely.
            message = await _printer.PrintAsync(
                inputPath, revalidate, cancellation.Token).ConfigureAwait(false);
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

    private string DescribeReport(TestRunRecord? run, string path)
    {
        var artifact = run?.Reports.FirstOrDefault(r => ReportAttestationService.PathEquals(r.PdfPath, path));
        if (run is null || artifact is null || !ReportArtifactRoles.IsIssued(artifact.Role)) return "Unsigned · working copy";
        var stamp = ReportAttestationService.FindForArtifact(run, artifact);
        var label = _attestation?.HasValidAttestationForPdf(run, artifact.Kind, path) == true
            ? stamp?.Kind == AttestationKind.Signed ? stamp.Algorithm == AttestationAlgorithm.MockHmac ? "Digitally signed (mock)" : "Digitally signed" : "Presence attested"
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
