using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using HardwareTest.Core.BenchReferences;
using HardwareTest.Core.Runs;
using HardwareTest.Core.Text;
using HardwareTest.OpenTap.Host;
using StepFilter = HardwareTest.Features.RunTest.StepStatusFilter;

namespace HardwareTest.Features.RunTest;

/// Reference acceptance, terminal presentation, immutable attempt evidence and reports.
public sealed partial class RunExecutionViewModel
{
    private static OpenTapRunSummary WithReferenceOutcome(OpenTapRunSummary summary, IReadOnlyList<BenchReferenceEvaluation> evaluations)
    {
        var failed = evaluations.Any(evaluation => !evaluation.Passed);
        var steps = summary.Steps.ToList();
        foreach (var evaluation in evaluations)
        {
            steps.Add(new StepResultRecord
            {
                StepId = "reference:" + evaluation.RuleId,
                StepType = "Bench reference acceptance",
                StepPath = $"Reference acceptance/{evaluation.MetricKey} [{evaluation.RuleId}]",
                Passed = evaluation.Passed,
                Message = evaluation.Message,
                StartedAt = summary.StartedAt,
                CompletedAt = summary.CompletedAt,
            });
        }

        var error = summary.ErrorMessage;
        if (failed)
        {
            var comparison = "Reference acceptance failed: " + string.Join(" ", evaluations.Where(evaluation => !evaluation.Passed).Select(evaluation => evaluation.Message));
            error = string.IsNullOrWhiteSpace(error) ? comparison : $"{error} {comparison}";
        }

        return summary with
        {
            Result = failed && summary.Result == RunResult.Passed ? RunResult.Failed : summary.Result,
            ErrorMessage = error,
            Steps = steps,
            Verdict = failed ? "Fail" : summary.Verdict,
        };
    }

    private static bool SkippedWithoutSteps(OpenTapRunSummary summary)
        => summary.Result == RunResult.Skipped && summary.Steps.Count == 0;

    // A diagnostic run can also cover the whole plan with some of its steps switched off.
    private void PublishRunOutcome(
        bool selectionOnly,
        bool diagnostic,
        string? selectionPath,
        string? selectionName,
        OpenTapRunSummary summary)
    {
        var part = selectionOnly || diagnostic;
        if (SkippedWithoutSteps(summary)) _stepTree.ClearRunState(keepProgramOutcome: part);
        else _host.SyncHierarchyLive();
        _stepTree.ApplyStepResults(summary.Steps, summary.Result, selectionOnly: part, samples: summary.Samples);
        _stepTree.ApplyAttemptTexts();
        if (summary.Result == RunResult.Passed && !_stepTree.HasFailedLeaves && _stepTree.IsFilteredToFail)
            _stepTree.StepStatusFilter = StepFilter.All;
        if (!selectionOnly && summary.Result == RunResult.Failed)
        {
            _stepTree.ClearScope();
            _stepTree.StepStatusFilter = StepFilter.Fail;
            _stepTree.MaybeAutoFocusFail();
        }

        if (!string.IsNullOrWhiteSpace(selectionPath))
        {
            _stepTree.ResolveSelectedStep(selectionPath);
        }

        _host.OpenSelectedDetail(revealDetail: false);
        _host.Status = BuildCompletionStatus(selectionOnly, selectionPath, selectionName, summary);
        var completionSeverity = summary.Result switch
        {
            RunResult.Passed when !summary.DeliveryFailed => RunBannerSeverity.Info,
            RunResult.Failed or RunResult.Error => RunBannerSeverity.Error,
            _ => RunBannerSeverity.Warning,
        };
        if (_host is RunTestViewModel completedBoard) completedBoard.SetRunCompletionBanner(completionSeverity, _host.Status);
        else _host.SetBanner(completionSeverity, _host.Status);
        _stepDetail.AttemptSummaryChip = string.Empty;
        if (!summary.DeliveryFailed && summary.WorkerLoss is null && selectionOnly && !SkippedWithoutSteps(summary)
            && !string.IsNullOrWhiteSpace(selectionPath)
            && _attemptLedger.TryGetValue(selectionPath, out var ledger))
        {
            _stepDetail.AttemptSummaryChip = ledger.Display;
        }
    }

    private async Task<DutHistoryReport?> AnalyzeHistoryAsync(TestRunRecord record, RunResult result)
    {
        if (_dutHistory is null || record.IsDiagnosticSelection || record.Simulation is not null || result is not (RunResult.Passed or RunResult.Failed))
        {
            return null;
        }

        try
        {
            var report = await _dutHistory.AnalyzeAsync(record).ConfigureAwait(false);
            await _host.RunOnUiAsync(() =>
            {
                if (!_settings.ShowDutHistoryOnRun)
                {
                    return;
                }

                _host.HistoryBanner = report.OperatorSummary;
                if (!string.IsNullOrWhiteSpace(report.OperatorSummary))
                {
                    _host.Status += " " + report.OperatorSummary;
                }
            }).ConfigureAwait(false);
            return report;
        }
        catch (Exception ex)
        {
            if (_settings.ShowDutHistoryOnRun)
            {
                await _host.RunOnUiAsync(() => _host.HistoryBanner = $"DUT history unavailable: {ex.Message}")
                    .ConfigureAwait(false);
            }

            return null;
        }
    }

    private async Task GenerateReportsAsync(
        TestRunRecord record,
        ProgramItemViewModel program,
        RunResult result,
        DutHistoryReport? historyReport)
    {
        if (!record.IsDiagnosticSelection && record.Simulation is null && result is not (RunResult.Passed or RunResult.Failed))
        {
            return;
        }

        try
        {
            IReadOnlyList<string> kinds = record.IsDiagnosticSelection || record.Simulation is not null ? [ReportKinds.Status]
                : record.RequestedReportKinds.Count > 0
                    ? record.RequestedReportKinds
                    : ProgramCatalog.ResolveReportKinds(program.Id);
            _ = await _reportService.GenerateReportsAsync(record, kinds, historyReport).ConfigureAwait(false);
            await _host.RunOnUiAsync(() => _host.Status += " Report(s) generated.").ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            await _host.RunOnUiAsync(() => _host.Status += $" Report failed: {ex.Message}").ConfigureAwait(false);
        }
    }

    private string BuildCompletionStatus(
        bool selectionOnly,
        string? selectionPath,
        string? selectionName,
        OpenTapRunSummary summary)
    {
        if (summary.WorkerLoss is { } loss)
            return (summary.Simulation is null ? "" : "Simulation · ") + $"Worker lost. {summary.Result}. {loss.Description} Open Results for details.";
        if (summary.DeliveryFailed)
            return WithDeliveryWarning((summary.Simulation is null ? "" : "Simulation · ") + $"Attempt ended with {summary.Result}.", summary);
        string status;
        if (SkippedWithoutSteps(summary))
        {
            status = $"Skipped. No step attempts recorded. Results entry {ShortId.Display(summary.RunId)}.";
        }
        else if (selectionOnly && !string.IsNullOrWhiteSpace(selectionPath))
        {
            _ = _attemptLedger.TryGetValue(selectionPath, out var ledger);
            var attemptNo = ledger?.AttemptCount ?? 1;
            var badge = ledger?.Display ?? $"{attemptNo}";
            status = $"Attempt #{attemptNo} for {selectionName ?? selectionPath}: {summary.Result} ({badge}). Snapshot also saved to Results.";
        }

        else if (summary.ExecutionScope == RunExecutionScopes.DiagnosticSelection)
        {
            status = $"Finished with {summary.Result}. Results entry {ShortId.Display(summary.RunId)}.";
        }
        else
        {
            status = $"Suite finished: {summary.Result}. Session attempts rolled up; Results entry {ShortId.Display(summary.RunId)}.";
        }

        if (!string.IsNullOrWhiteSpace(summary.ErrorMessage)
            && (summary.Result == RunResult.Error || summary.ErrorMessage.Contains("Device I/O failed", StringComparison.Ordinal)))
        {
            var detail = summary.ErrorMessage.Length > 220 ? summary.ErrorMessage[..220] + "…" : summary.ErrorMessage;
            status += " " + detail + " Open Results for the full error and recovery details.";
        }
        return summary.Simulation is null ? status : "Simulation · " + status;
    }

    private static string WithDeliveryWarning(string status, OpenTapRunSummary summary)
        => summary.DeliveryFailed ? status + " Worker delivery failed. Retained for review only. Open Results for details." : status;

    private readonly Dictionary<string, StepAttemptSummary> _ordinaryAttempts = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, StepAttemptSummary> _diagnosticAttempts = new(StringComparer.OrdinalIgnoreCase);
    private string? _diagnosticMask;
    private Dictionary<string, StepAttemptSummary> _attemptLedger => _diagnosticMask is null ? _ordinaryAttempts : _diagnosticAttempts;

    public void ClearAttempts()
    {
        _ordinaryAttempts.Clear();
        _diagnosticAttempts.Clear();
        _diagnosticMask = null;
    }

    private static string AttemptPath(StepResultRecord step)
        => string.IsNullOrWhiteSpace(step.StepPath) ? step.StepType : step.StepPath;

    private void UpdateAttempts(RunSelectionEvidence evidence, IReadOnlyList<StepResultRecord> steps)
    {
        // An earlier diagnostic measurement cannot supply a missing step in a
        // later suite, or inherit an ordinary attempt as diagnostic evidence.
        var mask = evidence.ExecutionScope == RunExecutionScopes.DiagnosticSelection ? evidence.EffectiveMaskSha256 : null;
        if (_diagnosticMask != mask) _diagnosticAttempts.Clear();
        _diagnosticMask = mask;
        foreach (var step in steps)
        {
            var path = AttemptPath(step);
            if (string.IsNullOrWhiteSpace(path))
            {
                continue;
            }

            if (!_attemptLedger.TryGetValue(path, out var ledger))
            {
                ledger = new StepAttemptSummary
                {
                    StepPath = path,
                    StepName = step.StepType,
                };
                _attemptLedger[path] = ledger;
            }

            ledger.Attempts.Add(new StepResultRecord
            {
                Commissioning = step.Commissioning,
                StepId = step.StepId,
                StepType = step.StepType,
                StepPath = path,
                AttemptNumber = ledger.AttemptCount + 1,
                Passed = step.Passed,
                Message = step.Message,
                OutcomeDetail = step.OutcomeDetail,
                TimedWait = step.TimedWait,
                StartedAt = step.StartedAt,
                CompletedAt = step.CompletedAt,
            });
            ledger.AttemptCount++;
            if (step.Passed)
            {
                ledger.PassedCount++;
            }
            else if (step.OutcomeLabel == "Fail")
            {
                ledger.FailedCount++;
            }

            ledger.LatestPassed = step.OutcomeLabel == ObservationVerdict.Skipped ? null : step.Passed;
            ledger.LatestMessage = step.Message;
            ledger.StepName = step.StepType;
        }
    }

    private List<StepResultRecord> BuildRolledUpSteps(OpenTapRunSummary run)
    {
        // Earlier commissioned attempts remain in the session history. Their
        // declarations belong to the original run and cannot qualify this attempt.
        var uses = run.CommissioningUses.ToHashSet();
        // Steps that share a name share a path, so each step of this run keeps its own last
        // result. A path that this run did not reach keeps its last earlier one.
        var reached = run.Steps.ToLookup(AttemptPath, StringComparer.OrdinalIgnoreCase);
        return [.. _attemptLedger.Values
            .SelectMany(l => l.Attempts.TakeLast(Math.Max(1, reached[l.StepPath].Count()))
                .GroupBy(step => step.StepId, StringComparer.OrdinalIgnoreCase).Select(same => same.Last()))
            .Where(step => step.Commissioning is null || uses.Contains(step.Commissioning))
            .OrderBy(step => step.StepPath)];
    }
}
