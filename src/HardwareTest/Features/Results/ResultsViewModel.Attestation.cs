using HardwareTest.Core.Credentials;
using HardwareTest.Core.Reporting;
using HardwareTest.Core.Runs;
using HardwareTest.OpenTap.Host;
using HardwareTest.Reporting;
using ReactiveUI.SourceGenerators;

namespace HardwareTest.Features.Results;

public partial class ResultsViewModel
{
    private const string PendingExport = "export";
    private const string PendingPrint = "print";

    private string? _pendingAttestationAction;
    private string? _pendingAttestationKind;
    private string? _pendingPrintPath;
    private OperatorCredential? _capturedAttestationCredential;
    private TestRunRecord? _pendingAttestationRun;
    private CancellationTokenSource? _pendingAttestationCancellation;
    private long _pendingAttestationVersion;
    public void CancelPendingReportAction()
    {
        if (ShowAttestationPrompt)
        {
            CancelAttestation();
        }
        else
        {
            DismissAttestationPrompt();
        }
    }

    [Reactive] private bool _showAttestationPrompt;
    [Reactive] private bool _showAttestationPin;
    [Reactive] private string _attestationPin = string.Empty;
    [Reactive] private string _attestationPromptStatus = string.Empty;
    [Reactive] private bool _isCapturingAttestation;
    [Reactive] private bool _allowPresenceFallback;

    /// True when site policy requires a badge and this run/kind is not yet attested.
    private bool TryBeginCertifiedAction(
        TestRunRecord run,
        string reportKind,
        string pendingAction,
        ReportActionKind action,
        string? issuedPdfPath,
        bool allowNewRevision,
        out ReportActionAuthorization? authorization)
    {
        authorization = null;
        if (run.HasWorkerLoss) { Status = "Partial worker diagnostics cannot be certified."; return false; }
        if (run.IsDiagnosticSelection)
        {
            if (pendingAction == PendingPrint && reportKind == ReportKinds.Status
                && ReportAttestationService.PathEquals(ReportAttestationService.ResolveWorkingPdfPath(run, reportKind), _pendingPrintPath))
            {
                return true;
            }

            Status = "Diagnostic selections support unsigned status PDFs only.";
            return false;
        }
        if (_attestation is null)
        {
            if (_settings?.RequireAttestationBeforeExport != true) return true;
            Status = "Report certification service is unavailable.";
            return false;
        }
        if (!_attestation.NeedsAttestation(run, reportKind))
        {
            return true;
        }

        authorization = _attestation.AuthorizeAction(run, reportKind, issuedPdfPath, action);
        if (authorization is not null)
        {
            return true;
        }

        if (!allowNewRevision && issuedPdfPath is not null)
        {
            Status = "Verification failed for this issued revision. Select a working report to create a new revision.";
            return false;
        }
        if (run.IsSchemaReadOnly)
        {
            Status = "This run uses a read-only schema and cannot be signed.";
            return false;
        }
        _pendingAttestationCancellation?.Cancel();
        _pendingAttestationCancellation?.Dispose();
        _pendingAttestationCancellation = new CancellationTokenSource();
        _pendingAttestationVersion++;
        _pendingAttestationRun = run;
        _pendingAttestationAction = pendingAction;
        _pendingAttestationKind = reportKind;
        _capturedAttestationCredential = null;
        ShowAttestationPin = false;
        AttestationPin = string.Empty;
        AllowPresenceFallback = _settings?.AllowPresenceInLieuOfSigning == true;
        ShowAttestationPrompt = true;
        AttestationPromptStatus = ReportCaptureGate.BadgeInstructions;
        Status = "Certify this report before export or print.";
        return false;
    }

    private void DismissAttestationPrompt()
    {
        _pendingAttestationVersion++;
        var cancellation = _pendingAttestationCancellation;
        _pendingAttestationCancellation = null;
        cancellation?.Cancel();
        cancellation?.Dispose();
        _pendingAttestationRun = null;
        ShowAttestationPrompt = false;
        ShowAttestationPin = false;
        IsCapturingAttestation = false;
        AttestationPin = string.Empty;
        _capturedAttestationCredential = null;
        _pendingAttestationAction = null;
        _pendingAttestationKind = null;
        _pendingPrintPath = null;
        _pendingExportRequest = null;
        AttestationPromptStatus = string.Empty;
    }

    private void CompleteAttestationPrompt()
    {
        _pendingAttestationCancellation?.Dispose();
        _pendingAttestationCancellation = null;
        _pendingAttestationRun = null;
        ShowAttestationPrompt = false;
        ShowAttestationPin = false;
        IsCapturingAttestation = false;
        AttestationPin = string.Empty;
        _capturedAttestationCredential = null;
        _pendingAttestationAction = null;
        _pendingAttestationKind = null;
        _pendingPrintPath = null;
        _pendingExportRequest = null;
        AttestationPromptStatus = string.Empty;
    }

    private void CancelAttestation()
    {
        DismissAttestationPrompt();
        Status = "Report signing cancelled.";
    }

    private Task CaptureAttestationAsync() => CompleteAttestationAsync(skipSigning: false);

    private Task UsePresenceAttestationAsync() => CompleteAttestationAsync(skipSigning: true);

    private async Task CompleteAttestationAsync(bool skipSigning)
    {
        if (_attestation is null || _pendingAttestationRun is null)
        {
            DismissAttestationPrompt();
            return;
        }

        using var capture = ReportCaptureGate.TryEnter(_attestation);
        if (capture is null)
        {
            AttestationPromptStatus = ReportCaptureGate.WaitingMessage;
            Status = AttestationPromptStatus;
            return;
        }

        var run = _pendingAttestationRun;
        var version = _pendingAttestationVersion;
        var token = _pendingAttestationCancellation!.Token;
        var kind = _pendingAttestationKind ?? ReportKinds.Certification;
        var pending = _pendingAttestationAction;
        var export = _pendingExportRequest;
        var pin = ShowAttestationPin ? AttestationPin : null;
        var credential = _capturedAttestationCredential;
        var requestedAction = string.Equals(pending, PendingPrint, StringComparison.Ordinal)
            ? ReportActionKind.Print
            : ReportActionKind.ExportPackage;
        IsCapturingAttestation = true;
        if (skipSigning)
        {
            AttestationPromptStatus = "Recording presence…";
        }
        else if (ShowAttestationPin)
        {
            AttestationPromptStatus = "Signing…";
        }
        else
        {
            AttestationPromptStatus = "Reading the badge and preparing to sign…";
        }
        try
        {
            var result = await Task.Run(async () =>
            {
                token.ThrowIfCancellationRequested();
                return await _attestation.AttestForActionAsync(run, kind, requestedAction, credential,
                    pin, skipSigning, token).ConfigureAwait(false);
            }).ConfigureAwait(true);
            if (version != _pendingAttestationVersion || token.IsCancellationRequested)
            {
                result.Authorization?.Dispose();
                return;
            }
            if (export is not null && !OwnsExportRequest(export))
            {
                result.Authorization?.Dispose();
                DismissAttestationPrompt();
                return;
            }
            if (OpenedRun?.RunId == run.RunId) LoadAttestation(run);
            if (result.PinRequired && !skipSigning)
            {
                _capturedAttestationCredential = result.Credential;
                ShowAttestationPin = true;
                AttestationPin = string.Empty;
                AttestationPromptStatus = result.Message;
                Status = result.Message;
                return;
            }

            if (!result.Succeeded)
            {
                AttestationPromptStatus = result.Message;
                Status = result.Message;
                return;
            }

            var authorization = result.Authorization;
            if (authorization is null || authorization.Action != requestedAction)
            {
                authorization?.Dispose();
                AttestationPromptStatus = "Report authorization was not issued for the requested action.";
                Status = AttestationPromptStatus;
                return;
            }

            Status = result.Message;
            if (OpenedRun?.RunId == run.RunId)
            {
                OpenedRun = run;
                LoadReportItems(run);
            }
            // Transfer the exact request and grant before capture/prompt teardown can revoke them.
            CompleteAttestationPrompt();
            capture.Dispose();
            await ContinuePendingActionAsync(
                pending, kind, run, result.Attestation?.RevisionId, export, authorization, version).ConfigureAwait(true);
        }
        catch (OperationCanceledException)
        {
            if (version == _pendingAttestationVersion) AttestationPromptStatus = "Badge capture cancelled.";
        }
        finally
        {
            if (version == _pendingAttestationVersion)
            {
                IsCapturingAttestation = false;
                AttestationPin = string.Empty;
            }
        }
    }

    private async Task ContinuePendingActionAsync(
        string? pending,
        string reportKind,
        TestRunRecord run,
        string? revisionId,
        ExportRequest? export,
        ReportActionAuthorization authorization,
        long expectedVersion)
    {
        var transferred = false;
        try
        {
            if (expectedVersion != _pendingAttestationVersion || revisionId is null
                || !string.Equals(authorization.RunId, run.RunId, StringComparison.Ordinal)
                || !string.Equals(authorization.RevisionId, revisionId, StringComparison.Ordinal))
            {
                return;
            }

            if (string.Equals(pending, PendingExport, StringComparison.Ordinal))
            {
                if (export is not null && OwnsExportRequest(export))
                {
                    transferred = true;
                    await ExportPackageCoreAsync(export, authorization).ConfigureAwait(true);
                }
                return;
            }

            if (!string.Equals(pending, PendingPrint, StringComparison.Ordinal)) return;
            var path = run.Reports.FirstOrDefault(r =>
                ReportArtifactRoles.IsIssued(r.Role) && r.RevisionId == revisionId
                && string.Equals(r.Kind, reportKind, StringComparison.OrdinalIgnoreCase))?.PdfPath;

            if (!string.IsNullOrWhiteSpace(path) && File.Exists(path)
                && ReportAttestationService.PathEquals(path, authorization.PdfPath))
            {
                var handler = CertifiedPrintReady;
                if (handler is null) return;
                try
                {
                    handler.Invoke(this, authorization);
                    transferred = true;
                }
                catch
                {
                    authorization.Dispose();
                    throw;
                }
            }
        }
        finally
        {
            if (!transferred) authorization.Dispose();
        }
    }

    /// Shows the badge overlay for a certification PDF print. Preview itself is not gated.
    public async Task RequestCertifiedPrintAsync(string pdfPath)
    {
        DismissAttestationPrompt();
        var requestVersion = _pendingAttestationVersion;
        var detailVersion = Volatile.Read(ref _detailVersion);
        if (string.IsNullOrWhiteSpace(pdfPath) || !File.Exists(pdfPath))
        {
            Status = "Report PDF not found.";
            return;
        }

        var run = OpenedRun;
        if (run is null || !ReportAttestationService.RunOwnsPdf(run, pdfPath))
        {
            run = await LoadRunForPdfAsync(pdfPath).ConfigureAwait(true);
        }

        if (requestVersion != _pendingAttestationVersion || detailVersion != Volatile.Read(ref _detailVersion)) return;
        if (run is null)
        {
            Status = "Open a run first.";
            return;
        }

        if (SelectedRun is null || SelectedRun.RunId == run.RunId)
        {
            OpenedRun = run;
            LoadReportItems(run);
        }
        var kind = ReportAttestationService.KindForPdf(run, pdfPath);
        var printPath = ReportAttestationService.ResolvePrintOrExportPdfPath(run, pdfPath);
        _pendingPrintPath = printPath;
        var selectedIssued = run.Reports.Any(item => ReportArtifactRoles.IsIssued(item.Role)
            && ReportAttestationService.PathEquals(item.PdfPath, pdfPath));
        if (TryBeginCertifiedAction(
                run,
                kind,
                PendingPrint,
                ReportActionKind.Print,
                printPath,
                allowNewRevision: !selectedIssued,
                out var authorization))
        {
            if (authorization is null)
            {
                Status = "This report does not require certification; open Preview to print it.";
                return;
            }
            var handler = CertifiedPrintReady;
            if (handler is null)
            {
                authorization.Dispose();
                Status = "Print handoff is unavailable.";
                return;
            }
            try { handler.Invoke(this, authorization); }
            catch
            {
                authorization.Dispose();
                throw;
            }
        }
    }

    private async Task<TestRunRecord?> LoadRunForPdfAsync(string pdfPath)
    {
        var runId = ReportAttestationService.GuessRunIdFromPdfPath(pdfPath);
        if (!string.IsNullOrWhiteSpace(runId))
        {
            var byFolder = await _runStore.LoadAsync(runId).ConfigureAwait(true);
            if (byFolder is not null && ReportAttestationService.RunOwnsPdf(byFolder, pdfPath))
            {
                return byFolder;
            }
        }

        foreach (var summary in await _runStore.ListAsync().ConfigureAwait(true))
        {
            var loaded = await _runStore.LoadAsync(summary.RunId).ConfigureAwait(true);
            if (loaded is not null && ReportAttestationService.RunOwnsPdf(loaded, pdfPath))
            {
                return loaded;
            }
        }

        return null;
    }
}
