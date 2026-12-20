using System.Security.Cryptography;
using HardwareTest.Core.Hardware;
using HardwareTest.Core.Settings;
using ReactiveUI;
using ReactiveUI.Primitives;
using ReactiveUI.SourceGenerators;

namespace HardwareTest.Features.Settings;

/// Transient clearance inputs live outside the station settings and autosave.
public sealed partial class ElectricalShutdownViewModel : ReactiveObject
{
    private readonly ISettingsStore _settings;
    private readonly ElectricalRecovery? _recovery;
    private ElectricalInspection? _inspection;

    public ElectricalShutdownViewModel(ISettingsStore settings, ElectricalRecovery? recovery)
    {
        _settings = settings;
        _recovery = recovery;
        RefreshCommand = ReactiveCommand.Create(Refresh);
        SignCommand = ReactiveCommand.CreateFromTask(SignAsync);
    }

    public ReactiveCommand<RxVoid, RxVoid> RefreshCommand { get; }
    public ReactiveCommand<RxVoid, RxVoid> SignCommand { get; }
    internal event Action? ClearanceAttempted;
    [Reactive] private bool _visible;
    [Reactive] private bool _busy;
    [Reactive] private bool _canSign;
    [Reactive] private bool _inspected;
    [Reactive] private string _reason = string.Empty;
    [Reactive] private string _pin = string.Empty;
    [Reactive] private string _checklist = string.Empty;
    [Reactive] private string _status = string.Empty;

    internal void Refresh()
    {
        if (Busy) return;
        Inspected = CanSign = false;
        Checklist = Pin = Reason = Status = string.Empty;
        _inspection = null;
        Visible = false;
        if (_recovery is null) return;
        try
        {
            _inspection = ElectricalRecovery.ReadyForClearance(_settings.AppSettings.DataDirectory);
            if (_inspection is not { } inspection) return;
            Visible = true;
            var duty = inspection.Duty;
            var lines = new List<string>
            {
                $"Run {duty.RunId} · {duty.RecordedAt.ToLocalTime():g}",
                $"Attempt {duty.AttemptId:D}",
                $"Station {duty.Station}",
                $"Plan {duty.PlanSha256}"
            };
            if (inspection.ObservationInterrupted)
                lines.Add("Result recording was interrupted. Verify every output independently.");
            foreach (var action in duty.Actions)
            {
                var observed = inspection.Observations.FirstOrDefault(item => item.ActionId == action.ActionId);
                var summary = observed is null ? "No result recorded."
                    : (observed.Verified ? "Reported verified. " : "Unverified. ") + observed.Detail;
                lines.Add($"{action.Endpoint} · {action.DriverId} · {action.ActionId}\n{action.Verification}\n{summary}");
            }
            Checklist = string.Join("\n\n", lines);
            CanSign = _recovery.CanSign;
            Status = CanSign ? "New runs are blocked. Electrical clearance invalidates prior production qualifications."
                : "An approved electrical supervisor badge is required. Contact station support.";
        }
        catch (Exception error) when (ExpectedFailure(error))
        {
            Visible = true;
            Status = $"Electrical shutdown unknown. Keep the station isolated. {error.Message}";
        }
    }

    private async Task SignAsync()
    {
        if (Busy || !CanSign || _inspection is not { } expected || _recovery is null) return;
        var directory = _settings.AppSettings.DataDirectory;
        var reason = Reason;
        var inspected = Inspected;
        var pin = Pin;
        Pin = string.Empty;
        Busy = true;
        Status = "Present the approved electrical supervisor badge.";
        try
        {
            await Task.Run(() => _recovery.ClearAsync(directory, expected, inspected, reason, pin));
            _inspection = null;
            Reason = Checklist = string.Empty;
            Status = "Electrical inspection recorded. Resolve any other pending actions and repeat station qualification before production.";
        }
        catch (Exception error) when (ExpectedFailure(error))
        {
            Status = $"Electrical clearance refused. Refresh the checklist before retrying. {error.Message}";
        }
        finally
        {
            CanSign = false;
            Busy = false;
            Inspected = false;
            // A storage failure can occur after some qualifications have already been retired.
            ClearanceAttempted?.Invoke();
        }
    }

    private static bool ExpectedFailure(Exception error)
        => error is IOException or UnauthorizedAccessException or ArgumentException or InvalidOperationException
            or InvalidDataException or CryptographicException or OperationCanceledException or System.Text.Json.JsonException;
}
