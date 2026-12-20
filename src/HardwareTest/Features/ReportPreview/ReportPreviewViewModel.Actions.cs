using HardwareTest.Core.Credentials;
using HardwareTest.Core.Reporting;
using HardwareTest.Core.Runs;
using HardwareTest.Reporting;

namespace HardwareTest.Features.ReportPreview;

public partial class ReportPreviewViewModel
{
    private void RequireDisplayedEvidence(string path, string ownedCopy, CancellationToken token)
    {
        PreviewState displayed;
        lock (_selectionLock)
        {
            token.ThrowIfCancellationRequested();
            displayed = _activePreview ?? throw new InvalidDataException("Reopen the selected report before continuing.");
            if (_previewDisposed || _selectionLoading || !ReportAttestationService.PathEquals(displayed.SelectedPath, path))
                throw new InvalidDataException("Report selection changed. Reopen the selected report.");
        }
        if (!displayed.Snapshot.MatchesSelectedFile(ownedCopy, token))
            throw new InvalidDataException("The displayed report changed. Reopen the selected report.");
        token.ThrowIfCancellationRequested();
    }

    private async Task ReviewAgainAsync(ReviewedWorkingReport review, long version)
    {
        lock (_selectionLock)
        {
            if (_previewDisposed || version != _selectionVersion) return;
            // A failed refresh can leave the last good page visible. It must
            // never restore the old signing request, even if the file reappears.
            _activePreview?.InvalidateReview();
        }
        var refreshed = await LoadFromPathCoreAsync(review.Path, version, review).ConfigureAwait(false);
        if (refreshed is null) return;
        await RunOnUiAsync(() =>
        {
            if (IsCurrentSelection(refreshed))
                Status = "The working report changed. Review it again from page 1 before signing.";
        }).ConfigureAwait(false);
    }

    private async Task RequestActionAsync(
        ActionKind action,
        long? expectedVersion = null,
        CancellationToken? expectedToken = null,
        ReportActionAuthorization? transferredAuthorization = null)
    {
        if (!await _actionGate.WaitAsync(0).ConfigureAwait(false))
        {
            transferredAuthorization?.Dispose();
            await RunOnUiAsync(() => { Status = ReportCaptureGate.WaitingMessage; SigningPromptStatus = Status; }).ConfigureAwait(false);
            return;
        }
        long version;
        CancellationToken token;
        string? path;
        ReviewedWorkingReport? displayedReview;
        lock (_selectionLock)
        {
            if (_selectionLoading || (expectedVersion is not null && expectedVersion != _selectionVersion)
                || (expectedToken is not null && expectedToken != _selectionCancellation.Token))
            {
                transferredAuthorization?.Dispose();
                _ = _actionGate.Release();
                return;
            }
            version = _selectionVersion;
            token = _selectionCancellation.Token;
            path = PdfPath;
            displayedReview = action == ActionKind.Open ? null : _activePreview?.Review;
        }
        var selectedPath = path;
        var actionTransition = Guid.NewGuid();
        try
        {
            await BeginActionAsync().ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(path) || (displayedReview is null && !File.Exists(path)))
            {
                await RunOnUiAsync(() => { if (version == _selectionVersion) Status = "No PDF selected."; }).ConfigureAwait(false);
                return;
            }
            var run = await Task.Run(() => displayedReview is null
                ? FindRunForPdfAsync(path) : _runStore.LoadAsync(displayedReview.RunId, token), token).ConfigureAwait(false);
            if (displayedReview is not null && (run is null || !ReportAttestationService.RunOwnsPdf(run, path)))
            {
                await ReviewAgainAsync(displayedReview, version).ConfigureAwait(false);
                return;
            }
            if (run is null) throw new InvalidDataException("The selected PDF is not owned by a saved run.");
            _ = run.Reports.FirstOrDefault(report => ReportAttestationService.PathEquals(report.PdfPath, path))
                ?? throw new InvalidDataException("The selected PDF is not an unambiguous report artifact.");
            if (version != _selectionVersion || token.IsCancellationRequested) return;
            if (action == ActionKind.Print)
                path = ReportAttestationService.ResolvePrintOrExportPdfPath(run, path);
            var artifact = run.Reports.FirstOrDefault(r => ReportAttestationService.PathEquals(r.PdfPath, path));
            var kind = ReportAttestationService.KindForPdf(run, path);
            var issued = artifact is not null && ReportArtifactRoles.IsIssued(artifact.Role);
            if (run.IsDiagnosticSelection && (action == ActionKind.Sign || issued || kind != ReportKinds.Status))
            {
                await RunOnUiAsync(() =>
                {
                    if (version == _selectionVersion) Status = "Diagnostic selections support unsigned status PDFs only.";
                }).ConfigureAwait(false);
                return;
            }
            var needsAuthorization = action is ActionKind.Save or ActionKind.Print
                && _attestation?.NeedsAttestation(run, kind) == true;
            var authorization = transferredAuthorization;
            if (authorization is not null && (authorization.Action != ToReportAction(action)
                || !ReportAttestationService.PathEquals(authorization.PdfPath, path)))
            {
                authorization.Dispose();
                authorization = null;
            }
            if (authorization is null && needsAuthorization && issued)
            {
                authorization = await Task.Run(
                    () => _attestation!.AuthorizeAction(run!, kind, path, ToReportAction(action)), token)
                    .ConfigureAwait(false);
            }
            transferredAuthorization = authorization;
            if (authorization is { IsAdopted: false } && !authorization.TryBindTransition(actionTransition))
                return;
            if (version != _selectionVersion || token.IsCancellationRequested) return;
            var needsSignature = action == ActionKind.Sign || (needsAuthorization && authorization is null);
            if (needsSignature)
            {
                // A consumed presence grant cannot authorize a later action. Display the
                // working source again before prompting for a separate capture and revision.
                var recapture = false;
                if (action is ActionKind.Print or ActionKind.Save && issued && !run.IsSchemaReadOnly
                    && artifact is not null && ReportAttestationService.FindForArtifact(run, artifact)?.Kind == AttestationKind.Presence
                    && ReportAttestationService.HasIntactIssuedFiles(run, artifact)
                    && ReportAttestationService.PathEquals(ReportAttestationService.ResolveIssuedPdfPath(run, kind), path)
                    && ReportAttestationService.ResolveWorkingPdfPath(run, kind) is { } working)
                {
                    if (!ReportAttestationService.PathEquals(selectedPath, working))
                    {
                        if (!ReportAttestationService.PathEquals(selectedPath, path)) return;
                        var selection = await LoadFromPathCoreAsync(working, version).ConfigureAwait(false);
                        if (selection is null) return;
                        version = selection.Version;
                        token = selection.Token;
                    }
                    path = working;
                    artifact = run.Reports.Single(r => ReportAttestationService.PathEquals(r.PdfPath, path));
                    issued = ReportArtifactRoles.IsIssued(artifact.Role);
                    recapture = !issued;
                }
                if (_attestation is null || run.IsSchemaReadOnly || issued)
                {
                    await RunOnUiAsync(() =>
                    {
                        if (version != _selectionVersion || token.IsCancellationRequested) return;
                        Status = run.IsSchemaReadOnly
                        ? "This run uses a newer schema and cannot be signed."
                        : issued ? "Select a working copy to create a new signed revision. This issued revision remains unchanged."
                        : "Signing is unavailable for this PDF.";
                    }).ConfigureAwait(false);
                    return;
                }
                ReviewedWorkingReport review;
                bool needsRefresh;
                lock (_selectionLock)
                {
                    if (version != _selectionVersion || token.IsCancellationRequested) return;
                    review = _activePreview?.Review ?? throw new InvalidDataException("Reopen the working report to sign.");
                    needsRefresh = _activePreview.NeedsRefresh;
                }
                if (needsRefresh || !ReportAttestationService.PathEquals(review.Path, path)
                    || !await review.IsCurrentAsync(_runStore, run.RunId, kind, token).ConfigureAwait(false))
                {
                    await ReviewAgainAsync(review, version).ConfigureAwait(false);
                    return;
                }
                lock (_selectionLock)
                {
                    if (version != _selectionVersion || token.IsCancellationRequested) return;
                    _signingCancellation?.Cancel();
                    _signingCancellation?.Dispose();
                    _signingCancellation = CancellationTokenSource.CreateLinkedTokenSource(token);
                    _pending = new PendingAction(run, kind, action, version, review);
                    _capturedCredential = null;
                }
                await RunOnUiAsync(() =>
                {
                    if (version != _selectionVersion) return;
                    ShowSigningPrompt = true;
                    ShowSigningPin = false;
                    SignButtonLabel = action == ActionKind.Sign ? "Sign report" : "Sign and continue";
                    SigningPromptStatus = ReportCaptureGate.BadgeInstructions;
                    Status = recapture ? "Review this working copy and present your badge again to issue a new revision."
                        : action == ActionKind.Sign ? "Sign this working report." : "Sign this report to continue the requested action.";
                }).ConfigureAwait(false);
                return;
            }
            if (action == ActionKind.Print && !ReportAttestationService.PathEquals(selectedPath, path))
            {
                var selection = await LoadFromPathCoreAsync(path, version).ConfigureAwait(false);
                if (selection is null) return;
                version = selection.Version;
                token = selection.Token;
            }
            if (authorization is not null && !authorization.IsAdopted)
            {
                var loadedRun = await FindRunForPdfAsync(path).ConfigureAwait(false);
                var loadedArtifact = loadedRun?.Reports.FirstOrDefault(item => ReportArtifactRoles.IsIssued(item.Role)
                    && ReportAttestationService.PathEquals(item.PdfPath, path));
                if (loadedRun is null || loadedArtifact?.RevisionId is null
                    || !authorization.TryAdopt(
                        actionTransition,
                        loadedRun.RunId,
                        loadedArtifact.RevisionId,
                        loadedArtifact.Kind,
                        loadedArtifact.PdfPath))
                {
                    await RunOnUiAsync(() => Status = "Report authorization no longer matches the loaded revision.").ConfigureAwait(false);
                    return;
                }
            }
            var actionArtifact = run.Reports.SingleOrDefault(report =>
                ReportAttestationService.PathEquals(report.PdfPath, path)) ?? throw new InvalidDataException("The selected PDF is not an unambiguous report artifact.");
            OwnedEvidenceSnapshot? evidence = RunEvidenceFiles.Capture(_runStore.GetRunDirectory(run.RunId), path,
                RunEvidenceFiles.LocationFor(actionArtifact), Path.GetFileName(path));
            try
            {
                RequireDisplayedEvidence(path, evidence.Path, token);
                await PerformActionAsync(action, evidence.Path, token, authorization).ConfigureAwait(false);
                if (action == ActionKind.Open)
                {
                    lock (_selectionLock)
                    {
                        token.ThrowIfCancellationRequested();
                        Interlocked.Exchange(ref _viewerEvidence, evidence)?.Dispose();
                        evidence = null;
                    }
                }
            }
            finally { evidence?.Dispose(); }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            await RunOnUiAsync(() =>
            {
                if (version == _selectionVersion && !token.IsCancellationRequested) Status = "Report action failed: " + ex.Message;
            }).ConfigureAwait(false);
        }
        finally
        {
            try
            {
                transferredAuthorization?.Dispose();
                await EndActionAsync().ConfigureAwait(false);
            }
            finally { _ = _actionGate.Release(); }
        }
    }

    private static ReportActionKind ToReportAction(ActionKind action)
        => action switch
        {
            ActionKind.Print => ReportActionKind.Print,
            ActionKind.Save => ReportActionKind.SaveCopy,
            _ => throw new InvalidOperationException("This report action does not use submission authorization."),
        };

    private Task BeginActionAsync() => RunOnUiAsync(() =>
    {
        _actionInProgress = true;
        IsBusy = true;
    });

    private Task EndActionAsync() => RunOnUiAsync(() =>
    {
        _actionInProgress = false;
        IsBusy = _selectionLoading;
    });

    private async Task CompleteSigningAsync(bool presence)
    {
        if (!await _actionGate.WaitAsync(0).ConfigureAwait(false))
        {
            await RunOnUiAsync(() => { Status = ReportCaptureGate.WaitingMessage; SigningPromptStatus = Status; }).ConfigureAwait(false);
            return;
        }
        try
        {
            await BeginActionAsync().ConfigureAwait(false);
            await CompleteSigningCoreAsync(presence).ConfigureAwait(false);
        }
        finally
        {
            try { await EndActionAsync().ConfigureAwait(false); }
            finally { _ = _actionGate.Release(); }
        }
    }

    private async Task CompleteSigningCoreAsync(bool presence)
    {
        if (_attestation is null) return;
        SigningOperation? operation = null;
        await RunOnUiAsync(() =>
        {
            lock (_selectionLock)
            {
                var pendingAction = _pending;
                var cancellation = _signingCancellation;
                if (pendingAction is null || cancellation is null || pendingAction.Version != _selectionVersion
                    || cancellation.IsCancellationRequested)
                {
                    return;
                }

                operation = new SigningOperation(pendingAction, cancellation.Token,
                    ShowSigningPin ? SigningPin : null, _capturedCredential);
                SigningPromptStatus = presence ? "Recording badge presence…" : "Reading the badge and preparing to sign…";
            }
        }).ConfigureAwait(false);
        if (operation is null) return;
        var pending = operation.Pending;
        var token = operation.Token;
        using var capture = ReportCaptureGate.TryEnter(_attestation);
        if (capture is null)
        {
            await RunOnUiAsync(() =>
            {
                if (!ReferenceEquals(_pending, pending) || pending.Version != _selectionVersion || token.IsCancellationRequested) return;
                SigningPromptStatus = ReportCaptureGate.WaitingMessage;
                Status = SigningPromptStatus;
            }).ConfigureAwait(false);
            return;
        }
        var effectVersion = pending.Version;
        ReportActionAuthorization? authorization = null;
        try
        {
            var result = await Task.Run(() => _attestation.AttestReviewedAsync(
                pending.Run, pending.Kind, pending.Review,
                pending.Action == ActionKind.Sign ? null : ToReportAction(pending.Action),
                operation.Credential, operation.Pin, presence, token), token).ConfigureAwait(false);
            if (!ReferenceEquals(_pending, pending) || pending.Version != _selectionVersion || token.IsCancellationRequested)
            {
                result.Authorization?.Dispose();
                return;
            }
            if (result.ReviewRequired)
            {
                result.Authorization?.Dispose();
                capture.Dispose();
                await ReviewAgainAsync(pending.Review, pending.Version).ConfigureAwait(false);
                return;
            }
            if (!result.Succeeded)
            {
                await RunOnUiAsync(() =>
                {
                    if (!ReferenceEquals(_pending, pending) || pending.Version != _selectionVersion || token.IsCancellationRequested) return;
                    SigningPromptStatus = result.Message;
                    Status = result.Message;
                    if (result.PinRequired) { _capturedCredential = result.Credential; ShowSigningPin = true; }
                    SigningPin = string.Empty;
                }).ConfigureAwait(false);
                return;
            }
            var revision = (result.Attestation?.RevisionId is { } revisionId
                ? pending.Run.Reports.FirstOrDefault(r => r.RevisionId == revisionId
                    && ReportArtifactRoles.IsIssued(r.Role) && string.Equals(r.Kind, pending.Kind, StringComparison.OrdinalIgnoreCase))
                : null) ?? throw new InvalidOperationException("Signing did not commit a report revision.");
            authorization = result.Authorization;
            if (pending.Action == ActionKind.Sign && authorization is not null)
                throw new InvalidOperationException("Sign-only report issuance returned unexpected action authority.");
            if (pending.Action != ActionKind.Sign
                && (authorization is null || authorization.Action != ToReportAction(pending.Action)))
            {
                throw new InvalidOperationException("Report issuance did not authorize the requested action.");
            }

            var revisionTransition = Guid.NewGuid();
            if (authorization is not null && !authorization.TryBindTransition(revisionTransition))
                throw new InvalidOperationException("This revision transition is no longer available.");
            // Transfer the pending request and grant before capture or selection teardown.
            lock (_selectionLock)
            {
                if (!ReferenceEquals(_pending, pending) || pending.Version != _selectionVersion || token.IsCancellationRequested) return;
                _pending = null;
            }
            capture.Dispose();
            var selection = await LoadFromPathCoreAsync(revision.PdfPath, pending.Version).ConfigureAwait(false);
            if (selection is null) return;
            effectVersion = selection.Version;
            if (pending.Action != ActionKind.Sign)
            {
                if (!authorization!.TryAdopt(
                        revisionTransition,
                        pending.Run.RunId,
                        revision.RevisionId!,
                        revision.Kind,
                        revision.PdfPath))
                {
                    throw new InvalidOperationException("Report authorization no longer matches the loaded revision.");
                }

                using var evidence = RunEvidenceFiles.Capture(_runStore.GetRunDirectory(pending.Run.RunId),
                    revision.PdfPath, RunEvidenceFiles.LocationFor(revision), Path.GetFileName(revision.PdfPath));
                RequireDisplayedEvidence(revision.PdfPath, evidence.Path, selection.Token);
                await PerformActionAsync(
                    pending.Action, evidence.Path, selection.Token, authorization).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            await RunOnUiAsync(() =>
            {
                if (effectVersion == _selectionVersion && (effectVersion != pending.Version || !token.IsCancellationRequested))
                    Status = "Signing failed: " + ex.Message;
            }).ConfigureAwait(false);
        }
        finally
        {
            authorization?.Dispose();
            if (effectVersion == _selectionVersion)
            {
                await RunOnUiAsync(() =>
            {
                if (effectVersion == _selectionVersion) SigningPin = string.Empty;
            }).ConfigureAwait(false);
            }
        }
    }

}
