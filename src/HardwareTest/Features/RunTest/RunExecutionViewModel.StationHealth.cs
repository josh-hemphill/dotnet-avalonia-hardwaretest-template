using HardwareTest.Core.StationHealth;

namespace HardwareTest.Features.RunTest;

public sealed record StationHealthApproval(string Operator, string Reason);

public sealed partial class RunExecutionViewModel
{
    public Func<StationHealthUse, string?, Task<StationHealthApproval?>>? RequestHealthApproval { get; set; }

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
            || !string.IsNullOrWhiteSpace(identity) && identity.Trim() != approval.Operator.Trim()
            || sessionId != _session.SessionId || identity != _session.OperatorName || !_session.CanRun)
            return null;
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
        if (initial?.Level != current?.Level || initial?.Evidence != current?.Evidence
            || initial?.Verdict != current?.Verdict || _programs.SelectedProgram != program)
            throw new InvalidOperationException("The program or station health changed. Review the current result before starting again.");
    }
}
