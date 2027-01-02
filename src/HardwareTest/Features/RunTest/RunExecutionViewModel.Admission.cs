using HardwareTest.Core.Hardware;
using HardwareTest.Core.StationHealth;
using HardwareTest.OpenTap.Host;

namespace HardwareTest.Features.RunTest;

public sealed record StationHealthApproval(string Operator, string Reason);

public sealed partial class RunExecutionViewModel
{
    public Func<StationHealthUse, string?, Task<StationHealthApproval?>>? RequestHealthApproval { get; set; }

    private bool _approvalPending;

    private string? RestorationBlock()
    {
        if (string.IsNullOrWhiteSpace(_settings.DataDirectory)) return null;
        var check = "electrical shutdown";
        try
        {
            if (ElectricalRecovery.IsPending(_settings.DataDirectory))
                return "Electrical shutdown unverified. Keep the station isolated. Open Settings → Electrical shutdown.";
            check = "physical restoration";
            return RestorationRecovery.Inspect(_settings.DataDirectory).Count == 0 ? null
                : "Physical restoration pending. Verify equipment safety independently, then open Settings → Physical restoration.";
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException
            or ArgumentException or InvalidOperationException or System.Text.Json.JsonException)
        {
            return $"Cannot verify {check}. {error.Message}";
        }
    }

    private void BlockStart(RunBannerSeverity severity, string message)
    {
        _host.Status = message;
        _host.SetBanner(severity, message);
    }

    // A path alone can point to another step after a forwarded rename.
    private sealed record SelectionTarget(string Id, string Path, string Name)
    {
        public bool Matches(HierarchyStepViewModel? step) => step?.Id == Id && step.Path == Path;
    }

    private bool CanRunSelection(string? selectionPath)
    {
        if (string.IsNullOrWhiteSpace(selectionPath))
        {
            BlockStart(RunBannerSeverity.Warning, "Select a visible stage or step to run.");
            return false;
        }

        if (_stepTree.IsReadOnlyEvidenceSelection)
        {
            BlockStart(RunBannerSeverity.Warning, "Reference acceptance is read-only evidence. Select the measured test or use Run to evaluate it again.");
            return false;
        }

        if (_stepTree.IsWholePlanSelection(selectionPath))
        {
            BlockStart(
                RunBannerSeverity.Warning,
                "Run Selected needs a specific stage or step — not the entire program. Use Run for the full suite.");
            return false;
        }

        if (!_stepTree.IsSelectedStepVisible())
        {
            BlockStart(RunBannerSeverity.Warning, "Select a visible stage or step to run.");
            return false;
        }
        return true;
    }

    private sealed record DebugSelection(string SlotName, string Resource, bool Enabled,
        string SampleCount, string IntervalMs, string Threshold)
    {
        public IReadOnlyList<OpenTapParameterInfo> Preserved { get; init; } = [];
    }

    // Even on a ready plan, preparation replays saved station parameters,
    // including aliases. Blank inputs refer to the live values before replay.
    private async Task<DebugSelection> PreserveBlankMeasurementsAsync(ProgramItemViewModel program,
        SelectionTarget target, DebugSelection overlay, CancellationToken token)
    {
        if (!_settings.PlanParameterOverrides.Any(item => string.Equals(item.PlanId, program.Id, StringComparison.OrdinalIgnoreCase)))
            return overlay;
        var step = _stepTree.SelectedStep;
        if (!target.Matches(step) || _stationOverrides.ResolveLiveStep(step) is not { } current)
            throw new InvalidOperationException("The selected step changed or is ambiguous. Reload the plan and select the step again.");
        var keys = new List<string>();
        void KeepIfBlank(string input, string name)
        {
            if (string.IsNullOrWhiteSpace(input))
                keys.Add(OpenTapParameterInfo.FormatStepMemberKey(target.Id, name));
        }
        if (current.MeasurementSettings == DebugMeasurementSettings.Acquisition)
        {
            KeepIfBlank(overlay.SampleCount, "SampleCount");
            KeepIfBlank(overlay.IntervalMs, "IntervalMs");
        }
        if (current.MeasurementSettings == DebugMeasurementSettings.MeanThreshold)
            KeepIfBlank(overlay.Threshold, "Threshold");
        if (keys.Count == 0) return overlay;

        var live = await _station.EnumerateParametersAsync(OpenTapParameterScope.Step, target.Path,
            includeReadOnly: true, OpenTapParameterListing.StationOverrides, token);
        var preserved = live.Where(item => keys.Contains(item.MemberKey)).ToArray();
        if (preserved.Any(item => item.StepId != target.Id || item.StepPath != target.Path || string.IsNullOrWhiteSpace(item.Value))
            || keys.Any(key => preserved.Count(item => item.MemberKey == key) != 1))
        {
            throw new InvalidOperationException("Cannot confirm the current measurement settings. Reload the plan and check the step.");
        }

        return overlay with { Preserved = preserved };
    }

    private DebugSelection? CaptureOverlay(ProgramItemViewModel program)
    {
        var slot = _stationOverrides.DebugSlotName;
        if (!_host.IsEngineerDebugMode || program.ReferenceRules.Count != 0 || string.IsNullOrWhiteSpace(slot)) return null;
        return new DebugSelection(slot, _stationOverrides.DebugResource, _stationOverrides.DebugStepEnabled,
            _stationOverrides.DebugSampleCountText, _stationOverrides.DebugIntervalText, _stationOverrides.DebugThresholdText);
    }

    private StationProfile? PrepareStation(SelectionTarget? target, DebugSelection? overlay)
    {
        var step = _stepTree.SelectedStep;
        if (target is not null && (!target.Matches(step) || _stationOverrides.ResolveLiveStep(step) is null))
        {
            BlockStart(RunBannerSeverity.Error, "The selected step changed or is ambiguous. Reload the plan and select the step again.");
            return null;
        }
        var station = _stationOverrides.BuildStationProfile();
        if (overlay is null) return station;

        if (!_host.IsEngineerDebugMode || target is null
            || !string.Equals(_stationOverrides.DebugSlotName, overlay.SlotName, StringComparison.OrdinalIgnoreCase)
            || _stationOverrides.DebugResource != overlay.Resource
            || _stationOverrides.DebugSampleCountText != overlay.SampleCount || _stationOverrides.DebugIntervalText != overlay.IntervalMs
            || _stationOverrides.DebugThresholdText != overlay.Threshold)
        {
            BlockStart(RunBannerSeverity.Error, "The debug overlay changed or no longer matches the selection. Check the step and instrument slot before running.");
            return null;
        }

        // Rebuilding the tree copies the authored Enabled value back to the UI.
        // Reapply the requested value only to the original step.
        _stationOverrides.DebugStepEnabled = overlay.Enabled;
        if (!_stationOverrides.TryApplyDebugPatchForRunPreparation(overlay.Preserved))
        {
            BlockStart(RunBannerSeverity.Error, $"The debug overlay could not be applied. {_host.Status}");
            return null;
        }
        var resources = new Dictionary<string, string>(station.SlotToResource, StringComparer.OrdinalIgnoreCase)
        {
            [overlay.SlotName] = overlay.Resource.Trim(),
        };
        return new StationProfile(resources);
    }

    private StationHealthAttempt? BeginQualification(ProgramItemViewModel program, bool training,
        bool scripted, bool selectionOnly, bool acquiringReference)
    {
        if (!ProgramKinds.IsStationHealth(program.ProgramKind) || selectionOnly || acquiringReference || scripted) return null;
        var store = training || program.LoadKind == ProgramLoadKind.FactoryStationHealthDemo
            ? _stationHealthStore?.Training : _stationHealthStore;
        return store is null ? null : StationHealthRecorder.Begin(store, program.StationHealthProfileId);
    }

    private bool CanBeginWithHealth(StationHealthGateResult? gate)
    {
        if (gate is null || gate.CanRequestVariance) return true;
        if (string.Equals(gate.Level, StationHealthGateLevels.Block, StringComparison.OrdinalIgnoreCase))
        {
            BlockStart(RunBannerSeverity.Error, gate.Message);
            return false;
        }
        if (string.Equals(gate.Level, StationHealthGateLevels.Warn, StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(gate.Message))
        {
            _host.SetBanner(RunBannerSeverity.Warning, gate.Message);
        }
        return true;
    }

    private async Task<StationHealthUse?> ConfirmExpiredAsync(ProgramItemViewModel program, StationHealthGateResult gate,
        StationHealthUse expired, SelectionTarget? target)
    {
        _approvalPending = true;
        try
        {
            var evidence = await ApproveExpiredAsync(expired);
            if (evidence is null || _host.IsRunning || program != _programs.SelectedProgram
                || (target is not null && !target.Matches(_stepTree.SelectedStep)))
            {
                BlockStart(RunBannerSeverity.Warning, "Run stopped. Using the expired station check requires approval for this run.");
                return null;
            }
            VerifyAdmission(program, gate);
            return evidence;
        }
        catch (Exception ex)
        {
            BlockStart(RunBannerSeverity.Error, ex.Message);
            return null;
        }
        finally { _approvalPending = false; }
    }

    private bool Training => _visaModeController?.EffectiveUseMockVisa ?? _settings.UseMockVisa;

    private StationHealthGateResult? EvaluateHealth(ProgramItemViewModel program)
        => _stationHealthGate?.Evaluate(program.ToGateRequest() with { Training = Training }, _clock);

    private static bool ValidText(string? value, int limit)
        => !string.IsNullOrWhiteSpace(value) && value.Length <= limit && !value.Any(char.IsControl);

    private async Task<StationHealthUse?> ApproveExpiredAsync(StationHealthUse evidence)
    {
        var identity = _session.OperatorName;
        var sessionId = _session.SessionId;
        if (RequestHealthApproval is null) return null;
        var approval = await RequestHealthApproval(evidence, identity);
        if (approval is null || !ValidText(approval.Operator, 128) || !ValidText(approval.Reason, 512)
            || (!string.IsNullOrWhiteSpace(identity) && identity.Trim() != approval.Operator.Trim())
            || sessionId != _session.SessionId || identity != _session.OperatorName || !_session.CanRun)
        {
            return null;
        }

        return evidence with
        {
            ApprovedAt = _clock.UtcNow,
            ApprovedBy = approval.Operator.Trim(),
            Reason = approval.Reason.Trim(),
        };
    }

    private void VerifyAdmission(ProgramItemViewModel program, StationHealthGateResult? initial)
    {
        var current = EvaluateHealth(program);
        if (_host is RunTestViewModel board && !board.SlotAssignmentsMatch(program))
            throw new InvalidOperationException("Station assignments changed. Check the bindings before starting again.");
        if (initial?.Level != current?.Level || initial?.Evidence != current?.Evidence
            || initial?.Verdict != current?.Verdict || _programs.SelectedProgram != program)
        {
            throw new InvalidOperationException("The program or station health changed. Review the current result before starting again.");
        }
    }
}
