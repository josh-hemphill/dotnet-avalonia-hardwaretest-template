using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using HardwareTest.Core.BenchReferences;
using HardwareTest.Core.Diagnostics;
using HardwareTest.Core.Hardware;
using HardwareTest.Core.Reporting;
using HardwareTest.Core.Runs;
using HardwareTest.Core.Settings;
using HardwareTest.Core.StationHealth;
using HardwareTest.Core.Storage;
using HardwareTest.Core.Text;
using HardwareTest.OpenTap.Host;
using Serilog.Context;

namespace HardwareTest.Features.RunTest;

public sealed partial class RunExecutionViewModel
{
    private async Task RunPipelineAsync(
        SelectionTarget? target,
        RunSelectionEvidence? listRequest,
        string? stagePath,
        ProgramItemViewModel program,
        DebugSelection? overlay,
        string requestedChanges,
        StationHealthGateResult? gate,
        StationHealthUse? healthEvidence,
        CancellationToken cancellationToken)
    {
        var selectionOnly = target is not null || listRequest is not null;
        var selectionPath = target?.Path;
        if (overlay is not null && target is not null)
            overlay = await PreserveBlankMeasurementsAsync(program, target, overlay, cancellationToken);
        await _host.LoadSelectedProgramAsync(stagePath, selectionPath, cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        if (_host is RunTestViewModel loadedBoard && !loadedBoard.IsProgramReadyFor(program))
        {
            await _host.RunOnUiAsync(() => _host.Status = loadedBoard.ProgramAvailabilityMessage)
                .ConfigureAwait(false);
            return;
        }

        // Capture the two digests as one immutable snapshot before any station work or dispatch.
        // Worker-backed sessions expose it only for the currently admitted process generation.
        var admittedArtifacts = _plan.LoadedProgramArtifactIdentity;
        if (program.LoadKind == ProgramLoadKind.TapPlanFile && admittedArtifacts is null)
            throw new InvalidOperationException("The loaded external program has no admitted artifact identity. Reload the complete bench program before Run.");
        if (listRequest is not null && CaptureDiagnosticList() != listRequest)
            throw new InvalidOperationException("The diagnostic program or steps changed. Reload and reselect the steps.");
        var station = PrepareStation(target, overlay);
        if (station is null) return;

        var dut = _session.ToDutIdentity();
        var sessionId = _session.SessionId;
        var operatorName = _session.OperatorName;

        // A previous debug selection can leave a temporary binding on a reused
        // plan. Restore the requested addresses and their diagnostics together
        // before evaluating readiness, without reloading other live step edits.
        bool HasStaleBinding()
        {
            return _station.InstrumentSlots.Any(slot => slot.ProjectedOverride is { } previous
                && previous != station.SlotToResource.GetValueOrDefault(slot.Name));
        }
        var resetBindings = HasStaleBinding();
        if (resetBindings)
        {
            await _station.ApplyStationAndDutAsync(station, dut, cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            if (HasStaleBinding())
            {
                throw new InvalidOperationException("A temporary station binding is still active. Reload the program before running.");
            }
        }

        var participants = StationParticipants(target, program.SelectionIncludesCleanup, listRequest);
        var snapshots = _station.InstrumentSlots.Where(s => !selectionOnly || string.IsNullOrEmpty(s.StationSerialSlot)).Select(s =>
        {
            return new StationSlotSnapshot
            {
                SlotName = s.Name,
                PlanId = program.Id,
                RoleHint = s.RoleHint,
                TypeName = s.TypeName,
                ConfigurationIssue = s.StationIssueStepIds is { Length: > 0 } ids && !ids.Any(participants.Contains)
                    ? string.Empty : s.ConfigurationIssue,
                // A raw plan may defer commissioning to station inventory. Do not
                // promote its advisory warning into a pre-composition Run blocker.
                // The Worker validates effective bindings for actual participants.
                EffectiveResource = station.EffectiveResource(s),
            };
        }).ToList();
        var readiness = StationReadinessEvaluator.Evaluate(
            snapshots,
            _visaModeController?.EffectiveUseMockVisa ?? _settings.UseMockVisa);
        if (!readiness.CanRun)
        {
            _host.Status = readiness.OperatorSummary;
            _host.SetBanner(RunBannerSeverity.Error, readiness.OperatorSummary);
            _host.OverallPercent = 0;
            _onStationNotReady?.Invoke(program.Id, readiness.BlockingSlotNames);
            return;
        }

        var references = _host is RunTestViewModel referenceBoard
            ? await referenceBoard.FreezeBenchReferencesAsync(program, selectionOnly, listRequest?.Roots).ConfigureAwait(false) : null;
        if (references is not null)
            station = station with { ReferenceAcceptancePrepared = true, ReferenceAcquisition = references.IsAcquisition };
        if (!resetBindings || references is not null)
        {
            await _station.ApplyStationAndDutAsync(station, dut, cancellationToken).ConfigureAwait(false);
        }
        cancellationToken.ThrowIfCancellationRequested();
        _session.TouchActivity();

        var admission = await PrepareRunAsync(program, admittedArtifacts, target, listRequest, requestedChanges,
            references?.IsAcquisition == true, cancellationToken).ConfigureAwait(false);
        var diagnostic = admission.Evidence.ExecutionScope == RunExecutionScopes.DiagnosticSelection;
        var runId = Guid.NewGuid().ToString("N");
        var runDirectory = _runStore.GetRunDirectory(runId);
        using var activeAttempt = RunAttemptOwnership.TryAcquire(runDirectory)
            ?? throw new IOException("Could not reserve this run's evidence directory.");
        var training = Training;
        var scripted = training && _settings.NativeGpibSimulation is { };
        var selected = scripted && _settings.NativeGpibSimulation is { IsMapped: true } map ? map.Select(program.Id) : null;
        var simulation = scripted ? new RunSimulationEvidence("native-gpib",
            selected?.Sha256 ?? _settings.NativeGpibSimulation!.Sha256, selected?.Scenario) : null;
        List<string> reportKinds = scripted || diagnostic ? [ReportKinds.Status] : [.. program.ReportKinds];
        var defaultReportKind = scripted || diagnostic ? ReportKinds.Status : program.DefaultReportKind;
        var plotPolicy = ReportPlotPolicy.FromSettings(_settings, program.ReportPlotPolicy);
        var reportTemplates = scripted || diagnostic ? [] : ReportTemplateSnapshot.Capture(runDirectory, reportKinds,
            program.ReportTemplates, program.Path, _settings, cancellationToken);
        VerifyAdmission(program, gate);
        RequireDiagnosticMode(admission.Evidence);
        using var qualification = diagnostic ? null : BeginQualification(program, training, scripted, selectionOnly, references?.IsAcquisition == true);
        _host.LastRunId = runId;
        var startedAt = _clock.UtcNow;
        if (healthEvidence is not null) healthEvidence = healthEvidence with { AdmittedAt = startedAt };
        await _runStore.SaveAsync(new TestRunRecord
        {
            RunId = runId,
            PlanId = program.Id,
            StationHealth = healthEvidence,
            PlanName = program.DisplayName,
            PlanSha256 = admittedArtifacts?.PlanSha256,
            ProgramSidecarSha256 = admittedArtifacts?.ProgramSidecarSha256,
            ExecutionScope = admission.Evidence.ExecutionScope,
            Selection = admission.Evidence,
            SelectedStepPath = selectionOnly ? selectionPath : null,
            ReferenceContext = references?.Context,
            ReferenceRules = references?.Rules.Select(BenchReferenceEvaluator.CloneRule).ToList() ?? [],
            ReferenceUses = references?.Uses.Select(BenchReferenceEvaluator.CloneUse).ToList() ?? [],
            DutSerial = dut.Serial,
            DutPartNumber = dut.PartNumber,
            DutRevision = dut.Revision,
            SessionId = sessionId,
            SessionFields = new(dut.SessionFields, StringComparer.OrdinalIgnoreCase),
            RequestedReportKinds = reportKinds,
            DefaultReportKind = defaultReportKind,
            Simulation = simulation,
            ReportTemplates = reportTemplates,
            InitialPlotPolicy = plotPolicy,
            OperatorName = operatorName,
            StartedAt = startedAt,
            Result = RunResult.Unknown,
            IsInProgress = true,
            AppVersion = _buildInfo.InformationalVersion,
            AppCommitSha = _buildInfo.CommitSha,
        }).ConfigureAwait(false);

        using var runLog = LogContext.PushProperty("TestRunId", runId);
        await _host.RunOnUiAsync(() =>
        {
            if (_host is RunTestViewModel savedBoard) savedBoard.MarkLastRunSaved(runId);
            if (selectionOnly || diagnostic) return;
            _stepTree.StartFullRun();
            _host.SyncHierarchyLive();
        }).ConfigureAwait(false);
        OpenTapRunSummary summary;
        try
        {
            VerifyAdmission(program, gate);
            summary = await ExecuteVerifiedAsync(admission, runId, simulation, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception error)
        {
            var cancelled = error is OperationCanceledException && cancellationToken.IsCancellationRequested;
            summary = new OpenTapRunSummary
            {
                RunId = runId,
                PlanName = program.DisplayName,
                Result = cancelled ? RunResult.Cancelled : RunResult.Error,
                Verdict = cancelled ? "Aborted" : "Error",
                ErrorMessage = error.Message,
                StartedAt = startedAt,
                CompletedAt = _clock.UtcNow,
            };
        }

        await _host.RunOnUiAsync(EndTransportPause).ConfigureAwait(false);

        // This attempt already owns a durable record and its report-template snapshot.
        summary = summary with
        {
            RunId = runId,
            Selection = admission.Evidence,
            PlanName = string.IsNullOrWhiteSpace(summary.PlanName) ? program.DisplayName : summary.PlanName,
        };

        _host.ForceUiFlush();
        await _host.WaitForPendingFlushesAsync().ConfigureAwait(false);

        summary = summary with { Simulation = summary.Simulation ?? simulation };
        var backendResult = summary.Result;
        var referenceRecord = new TestRunRecord
        {
            ReferenceRules = references?.Rules.Select(BenchReferenceEvaluator.CloneRule).ToList() ?? [],
            StartedAt = summary.StartedAt,
            CompletedAt = summary.CompletedAt,
            SelectedStepPath = selectionOnly ? selectionPath : null,
            ExecutionScope = admission.Evidence.ExecutionScope,
            Selection = admission.Evidence,
            Samples = summary.Samples,
        };
        var referenceEvaluations = references is { IsAcquisition: false } && summary.Result is RunResult.Passed or RunResult.Failed
            ? BenchReferenceEvaluator.Evaluate(referenceRecord, references.Uses).ToList() : [];
        if (referenceEvaluations.Count > 0) summary = WithReferenceOutcome(summary, referenceEvaluations);
        // Preserve the terminal observations and reference comparisons, but never
        // use a failed delivery to qualify the station or replace a prior attempt.
        RunResult? deliveryResult = summary.DeliveryFailed && summary.WorkerLoss is null ? backendResult : null;
        if (deliveryResult.HasValue && summary.Result == RunResult.Passed)
            summary = summary with { Result = RunResult.Error, Verdict = "Error" };

        // A completed worker reply consumes the confirmed DUT even when its verdict was inconclusive.
        var terminal = summary.CompletedAt != default || summary.Result is RunResult.Passed or RunResult.Failed
            or RunResult.Error or RunResult.Cancelled or RunResult.Skipped;
        var interrupted = summary.DeliveryFailed || summary.WorkerLoss is not null || !terminal
            || SkippedWithoutSteps(summary)
            || (summary.Steps.Count == 0 && summary.Result is RunResult.Unknown or RunResult.Cancelled or RunResult.Error);
        UpdateAttempts(admission.Evidence, interrupted ? [] : summary.Steps);

        var unknownOrInterrupted = summary.Result == RunResult.Unknown || interrupted;
        await _host.RunOnUiAsync(() =>
        {
            PublishRunOutcome(selectionOnly, diagnostic, selectionPath, target?.Name, summary);
            if (_host is RunTestViewModel outcomeBoard)
                outcomeBoard.SetReferenceOutcome(references, referenceEvaluations, backendResult);
            if (references?.IsAcquisition == true && !unknownOrInterrupted)
            {
                _host.Status = $"Reference acquisition: {backendResult}. Not a production pass. Save qualified values from Results.";
                if (_host is RunTestViewModel acquisitionBoard) acquisitionBoard.SetRunCompletionBanner(RunBannerSeverity.Warning, _host.Status);
            }
            else if (referenceEvaluations.Any(evaluation => !evaluation.Passed))
            {
                _host.Status = WithDeliveryWarning($"Reference acceptance: Failed. Saved result {ShortId.Display(summary.RunId)}.", summary);
                if (_host is RunTestViewModel failedBoard) failedBoard.SetRunCompletionBanner(RunBannerSeverity.Error, _host.Status);
            }
            if (diagnostic)
            {
                _host.Status = $"Diagnostic selection. Cannot certify or qualify this run. {_host.Status}";
                if (_host is RunTestViewModel diagnosticBoard) diagnosticBoard.SetRunCompletionBanner(RunBannerSeverity.Warning, _host.Status);
            }
            if (ProgramKinds.IsStationHealth(program.ProgramKind) && (unknownOrInterrupted || diagnostic || references?.IsAcquisition == true || selectionOnly))
            {
                _host.Status += " Health qualification was not updated; complete a full production run.";
                var severity = summary.Result is RunResult.Failed or RunResult.Error ? RunBannerSeverity.Error : RunBannerSeverity.Warning;
                if (_host is RunTestViewModel healthBoard) healthBoard.SetRunCompletionBanner(severity, _host.Status);
            }
            if (healthEvidence is { VariancePending: true })
            {
                _host.Status += " Expired station health used. Engineering variance review pending.";
                _host.SetBanner(RunBannerSeverity.Warning, _host.Status);
            }
            if (terminal && _settings.RequireDutConfirmEveryRun)
            {
                _sessionPanel.ApplyConfirmEveryRunPolicy(runReachedTerminal: true);
            }
            else if (terminal)
            {
                _session.TouchActivity();
                _sessionPanel.RefreshSessionSummary();
            }
        }).ConfigureAwait(false);

        var record = new TestRunRecord
        {
            RunId = summary.RunId,
            PlanId = program.Id,
            StationHealth = healthEvidence,
            PlanName = summary.PlanName,
            PlanSha256 = admittedArtifacts?.PlanSha256,
            ProgramSidecarSha256 = admittedArtifacts?.ProgramSidecarSha256,
            ExecutionScope = admission.Evidence.ExecutionScope,
            Selection = admission.Evidence,
            SelectedStepPath = selectionOnly ? selectionPath : null,
            ReferenceContext = references?.Context,
            ReferenceRules = references?.Rules.Select(BenchReferenceEvaluator.CloneRule).ToList() ?? [],
            ReferenceUses = references?.Uses.Select(BenchReferenceEvaluator.CloneUse).ToList() ?? [],
            ReferenceEvaluations = referenceEvaluations,
            SpectrumEnvelopes = summary.SpectrumEnvelopes,
            SpectrumEnvelopeResults = summary.SpectrumEnvelopeResults,
            ReferenceBackendResult = references is null ? null : backendResult,
            DutSerial = summary.DutSerial ?? dut.Serial,
            DutPartNumber = summary.DutPartNumber ?? dut.PartNumber,
            DutRevision = summary.DutRevision ?? dut.Revision,
            SessionId = sessionId,
            SessionFields = new(dut.SessionFields, StringComparer.OrdinalIgnoreCase),
            RequestedReportKinds = reportKinds,
            DefaultReportKind = defaultReportKind,
            Simulation = summary.Simulation ?? simulation,
            ReportTemplates = reportTemplates,
            InitialPlotPolicy = plotPolicy,
            OperatorName = operatorName,
            StartedAt = summary.StartedAt,
            CompletedAt = summary.CompletedAt,
            Result = summary.Result,
            ErrorMessage = summary.ErrorMessage,
            Samples = summary.Samples,
            Events = summary.Events,
            Commissioning = summary.Commissioning,
            CommissioningUses = summary.CommissioningUses,
            WorkerLoss = summary.WorkerLoss,
            WorkerDeliveryResult = deliveryResult,
            Steps = interrupted || selectionOnly || diagnostic ? summary.Steps : BuildRolledUpSteps(summary),
            StepAttempts = interrupted ? [] : [.. _attemptLedger.Values.OrderBy(a => a.StepPath)],
            AppVersion = _buildInfo.InformationalVersion,
            AppCommitSha = _buildInfo.CommitSha,
        };
        await _runStore.SaveAsync(record).ConfigureAwait(false);
        if (!record.HasWorkerLoss && qualification is not null && record.Simulation is null && training == Training
            && (training || program.LoadKind == ProgramLoadKind.FactoryStationHealthDemo || !record.Samples.Any(s => s.IsTrainingMeasurement)))
        {
            await qualification.CompleteAsync(_clock, program.Id, record.RunId, record.Result, record.Samples).ConfigureAwait(false);
        }
        await _host.RunOnUiAsync(() =>
        {
            if (_host is RunTestViewModel savedBoard)
            {
                savedBoard.MarkLastRunSaved(record.RunId);
                savedBoard.OfferSavedRunResult(record.RunId);
            }
        }).ConfigureAwait(false);
        if (record.HasWorkerLoss) return;
        var historyReport = await AnalyzeHistoryAsync(record, summary.Result).ConfigureAwait(false);
        await GenerateReportsAsync(record, program, summary.Result, historyReport).ConfigureAwait(false);
    }
}
