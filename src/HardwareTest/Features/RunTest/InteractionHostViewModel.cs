using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Globalization;
using System.Linq;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using HardwareTest.OpenTap.Plugins.Basic;
using HardwareTest.Widgets.Presentation;
using ReactiveUI;
using ReactiveUI.SourceGenerators;

namespace HardwareTest.Features.RunTest;

/// Mid-run operator interaction card: prompt, typed fields and response validation.
public partial class InteractionHostViewModel(Func<string?>? planPath = null, Func<bool>? isPaused = null,
    Action<Action>? post = null) : ReactiveObject
{
    public ObservableCollection<InteractionFieldViewModel> InteractionFields { get; } = [];

    private long _readoutSequence = -1;
    private static readonly IBrush NormalBrush = new SolidColorBrush(Color.Parse("#FB8C00"));
    private static readonly IBrush WaitBrush = new SolidColorBrush(Color.Parse(ChipPalette.Running));
    private static readonly IBrush SafetyBrush = new SolidColorBrush(Color.Parse("#C62828"));

    [Reactive] private bool _continueOnly;
    [Reactive] private bool _requiresDeliberateConfirmation;
    [Reactive] private string _continueLabel = "Continue";
    private OperatorPromptSeverity _severity;
    [Reactive] private IBrush _promptBorder = NormalBrush;
    [Reactive] private string? _severityLabel;
    [Reactive] private Bitmap? _diagram;
    internal bool IsDiagramExpanded { get; set; }
    [Reactive] private string? _diagramDescription;
    [Reactive] private string? _readoutText;
    [Reactive] private LimitReadout? _readoutGauge;
    [Reactive] private bool _readoutReady = true;
    /// Set while a pause stops the live reading that the prompt needs.
    [Reactive] private string? _readoutNote;
    /// Set on an ordinary prompt during a pause, which its answer ends.
    [Reactive] private string? _pauseNote;
    private bool _isQuestion;
    private OperatorPromptReadout? _requiredReadout;
    private InteractionFieldViewModel? _invalidChoice;

    /// Longer than the slowest usual double-click setting.
    private static readonly TimeSpan SettleTime = TimeSpan.FromSeconds(1);
    /// Both are replaced by tests.
    internal Func<TimeSpan, Task> SettleDelay { get; set; } = static time => Task.Delay(time);
    internal Func<long> Milliseconds { get; set; } = static () => Environment.TickCount64;
    private int _settleGeneration;
    private long? _waitCardClosedAt;
    /// Off for a moment after a wait card opens or closes, so the second click of a double-click
    /// cannot answer a card that the operator has not seen.
    [Reactive] private bool _actionsReady = true;
    [Reactive] private string _continueAutomationName = "Continue operator prompt";
    [Reactive] private bool _isWait;
    [Reactive] private bool _isWaitRunning;
    [Reactive] private bool _canSkipWait;
    [Reactive] private string? _waitRemainingText;
    [Reactive] private double _waitPercent;
    private WaitPausePolicy _waitPause;
    private bool _freezesOnceStarted;
    private bool _canSkipLater;
    internal bool IsWaitFrozen { get; private set; }
    [Reactive] private bool _canPauseWait;
    [Reactive] private string _pauseWaitLabel = string.Empty;
    [Reactive] private string? _waitNote;
    /// A small window shows two lines of a wait message until the operator asks for all of it.
    [Reactive] private bool _isMessageExpanded;
    /// Set by the view, which knows the size of the text.
    [Reactive] private bool _isMessageCut;

    // Entries of a prompt that another one covered, by request. A Safety prompt starts over when it returns.
    private readonly Dictionary<string, InteractionFieldViewModel[]> _coveredFields = new(StringComparer.Ordinal);

    /// The open request of each step, also while another card covers it.
    private readonly Dictionary<Guid, OperatorInteractionRequest> _openRequests = [];
    internal IReadOnlyDictionary<Guid, OperatorInteractionRequest> OpenRequests => _openRequests;

    internal string? RequestId { get; private set; }
    /// The request that the operator has answered. What follows it does not cover it.
    /// Cleared when the card changes, because a later request can have the same ID.
    internal string? SubmittedId { get; private set; }
    /// The card that followed that request before the host confirmed the answer.
    private int _followed;
    internal Guid? ProducerStepId { get; private set; }
    internal string? ProducerStepName { get; private set; }

    [Reactive] private bool _isAwaitingOperator;
    [Reactive] private string? _operatorPromptMessage;
    [Reactive] private string _interactionTitle = "Operator attention";
    [Reactive] private bool _hasInteractionFields;
    [Reactive] private string? _interactionValidationError;

    /// Raised after fields are rebuilt so the view can focus the first editable control.
    public event EventHandler? RequestFocusFirstField;
    public event Action<string>? RequestFocusField;

    /// Shows the prompt card for a host request, falling back to a plain progress message.
    public void Apply(OperatorInteractionRequest? request, string? fallbackMessage)
    {
        if (request is not null && request.Id == RequestId && request.Severity == _severity)
        {
            ApplyReadout(request);
            return;
        }

        if (request is not null && RequestId is { } covered && InteractionFields.Count > 0 && !RequiresDeliberateConfirmation)
            _coveredFields[covered] = [.. InteractionFields];
        SettleActions(request);
        _severity = request?.Severity ?? OperatorPromptSeverity.Normal;
        RequiresDeliberateConfirmation = request?.RequiresDeliberateConfirmation == true;
        ContinueLabel = request?.Wait is not null ? "Start wait"
            : RequiresDeliberateConfirmation ? "Acknowledge and continue" : "Continue";
        ContinueAutomationName = request?.Wait is not null ? "Start wait" : "Continue operator prompt";
        IsMessageExpanded = false;
        IsWait = request?.Wait is not null;
        _isQuestion = request is { Wait: null };
        IsWaitRunning = request?.Wait?.Running == true;
        CanSkipWait = request?.Wait?.CanSkip == true;
        _waitPause = IsWaitRunning ? request!.Wait!.Pause : WaitPausePolicy.Never;
        _freezesOnceStarted = request?.Wait is { Running: false, Pause: WaitPausePolicy.FreezeCountdown };
        _canSkipLater = request?.Wait?.CanSkipLater == true;
        ResetReadout();
        _requiredReadout = request?.Readout is { RequireInRange: true } required ? required : null;
        RefreshPause();
        WaitRemainingText = null;
        WaitPercent = 0;
        RequestId = request?.Id;
        if (request is not null) ApplyReadout(request);
        ContinueOnly = request?.ContinueOnly == true;
        if (!IsWaitRunning) PromptBorder = request?.Severity == OperatorPromptSeverity.Safety ? SafetyBrush : NormalBrush;
        SeverityLabel = request?.Severity switch
        {
            OperatorPromptSeverity.Safety => "Safety instruction",
            OperatorPromptSeverity.Caution => "Caution",
            _ => null,
        };
        var previousDiagram = Diagram;
        Diagram = PromptDiagramFile.Load(planPath?.Invoke(), request?.Diagram?.Path);
        previousDiagram?.Dispose();
        DiagramDescription = request?.Diagram is { } diagram
            ? Diagram is null ? $"Diagram unavailable. {diagram.Description}" : diagram.Description
            : null;
        ProducerStepId = request?.ProducerStepId;
        Track(request);
        ProducerStepName = request?.ProducerStepName;
        InteractionValidationError = null;
        InteractionTitle = request?.Title ?? "Operator attention";
        OperatorPromptMessage = request?.Restoration is { } duty
            ? $"{request.Message}\n\nAfter the run, restore the station in Settings → Physical restoration. {duty.Instructions}"
            : request?.Message ?? fallbackMessage;
        ClearFields();
        if (request?.Fields is { Count: > 0 })
        {
            if (!_coveredFields.Remove(request.Id, out var editors)) editors = [.. request.Fields.Select(field => new InteractionFieldViewModel(field))];
            foreach (var editor in editors)
            {
                if (editor.IsChoice)
                    editor.PropertyChanged += OnChoiceChanged;
                InteractionFields.Add(editor);
            }
        }

        HasInteractionFields = InteractionFields.Count > 0;
        RequestFocusFirstField?.Invoke(this, EventArgs.Empty);
    }

    /// Its row must show its state, also if another request covers it before its card has been drawn.
    internal void Track(OperatorInteractionRequest? request)
    {
        if (request?.ProducerStepId is not { } step) return;
        _openRequests[step] = request;
        RefreshPause();
    }

    /// A request that is over does not return, so its entries must not fill a later one with the same ID.
    internal void Forget(string requestId)
    {
        _ = _coveredFields.Remove(requestId);
        foreach (var step in _openRequests.Where(open => open.Value.Id == requestId).Select(open => open.Key).ToArray()) _ = _openRequests.Remove(step);
        // The shown prompt may have named the countdown that just ended.
        RefreshPause();
    }

    /// For a new or finished run, which has no covered requests.
    public void Clear()
    {
        _coveredFields.Clear();
        _openRequests.Clear();
        CloseCard();
    }

    /// Takes the shown request off the card. The requests that it covered can still return.
    internal void CloseCard()
    {
        SettleActions(null);
        RequestId = null;
        _severity = OperatorPromptSeverity.Normal;
        RequiresDeliberateConfirmation = false;
        ContinueLabel = "Continue";
        ContinueAutomationName = "Continue operator prompt";
        ResetReadout();
        _isQuestion = false;
        IsWait = false;
        IsWaitRunning = false;
        CanSkipWait = false;
        _waitPause = WaitPausePolicy.Never;
        RefreshPause();
        WaitRemainingText = null;
        WaitPercent = 0;
        ContinueOnly = false;
        SeverityLabel = null;
        PromptBorder = NormalBrush;
        var previousDiagram = Diagram;
        Diagram = null;
        previousDiagram?.Dispose();
        DiagramDescription = null;
        ProducerStepId = null;
        ProducerStepName = null;
        ClearFields();
        HasInteractionFields = false;
        InteractionTitle = "Operator attention";
        InteractionValidationError = null;
    }

    private void ResetReadout()
    {
        _readoutSequence = -1;
        ReadoutText = null;
        ReadoutGauge = null;
        ReadoutReady = true;
        _requiredReadout = null;
    }

    private void ApplyReadout(OperatorInteractionRequest request)
    {
        if (request.ReadoutSequence <= _readoutSequence || request.Readout is not { } readout) return;
        readout.Validate();
        _readoutSequence = request.ReadoutSequence;
        // The host stops reading during a pause and refuses the last value.
        if (ReadoutNote is not null)
        {
            RetireReading(readout);
            return;
        }

        ReadoutReady = request.CanContinueWithReadout();
        if (request.Wait is { } wait)
        {
            var remaining = TimeSpan.FromSeconds(readout.Value ?? wait.Seconds);
            WaitRemainingText = wait.Running ? $"{FormatWait(remaining)} remaining" : $"Wait time: {FormatOffer(wait.Seconds)}";
            WaitPercent = Math.Clamp(100 * (1 - (remaining.TotalSeconds / wait.Seconds)), 0, 100);
            return;
        }

        var value = readout.Value ?? double.NaN;
        ReadoutGauge = LimitReadout.Create(value, readout.LimitLow, readout.LimitHigh, readout.Unit,
            instrumentValue: null, numericFormat: readout.Format);
        var culture = ReadoutGauge is null ? CultureInfo.CurrentCulture : CultureInfo.InvariantCulture;
        string Display(double number)
        {
            return $"{number.ToString(readout.Format ?? "G6", culture)} {readout.Unit}".TrimEnd();
        }

        var target = readout.Target is { } aim ? $" · Target {Display(aim)}" : string.Empty;
        var status = !double.IsFinite(value) ? "unavailable"
            : ReadoutGauge is null ? Display(value) : readout.IsInRange() ? "In range" : "Out of range";
        ReadoutText = $"{readout.Label}{target} · {status}" + (ReadoutReady ? "" : " · Waiting for an in-range reading");
    }

    internal void RejectReading(OperatorInteractionRequest submitted)
    {
        // A refresh may already be displayed while the RPC is returning. Only
        // retire the rejected value, never a newer reading or the field drafts.
        if (submitted.Id != RequestId || submitted.ReadoutSequence != _readoutSequence
            || submitted.Readout is not { RequireInRange: true } readout)
        {
            return;
        }

        RetireReading(readout);
    }

    private void RetireReading(OperatorPromptReadout readout)
    {
        ReadoutReady = false;
        ReadoutText = $"{readout.Label} · {(ReadoutNote is null ? "Waiting for a new reading" : "Readings paused")}";
        ReadoutGauge = null;
    }

    /// Brings keyboard and screen reader focus to the open card.
    internal void RequestAttention() => RequestFocusFirstField?.Invoke(this, EventArgs.Empty);

    internal void Submit(string requestId)
    {
        SubmittedId = requestId;
        _followed = 0;
    }

    /// The host refused the answer, so a card that came up in the meantime covers a request that is still open.
    internal void AnswerRefused()
    {
        SubmittedId = null;
        if (_followed == _settleGeneration) Settle(SettleTime);
    }

    private void SettleActions(OperatorInteractionRequest? next)
    {
        if (IsWait) _waitCardClosedAt = Milliseconds();
        _settleGeneration++;
        // A card that covers an unanswered one can come up under a click that was meant for the other.
        var answered = RequestId is not null && RequestId == SubmittedId;
        var covers = RequestId is not null && !answered;
        SubmittedId = null;
        if (next is null || (next.Wait is null && !covers && !(Milliseconds() - _waitCardClosedAt < SettleTime.TotalMilliseconds)))
        {
            ActionsReady = true;
            if (next is not null && answered) _followed = _settleGeneration;
            return;
        }

        // A short countdown must leave time to use the actions it offers.
        Settle(next.Wait is { Running: true } wait && wait.Seconds / 2 < SettleTime.TotalSeconds
            ? TimeSpan.FromSeconds(wait.Seconds / 2) : SettleTime);
    }

    private void Settle(TimeSpan time)
    {
        var generation = _settleGeneration;
        var delay = SettleDelay(time);
        // Read once. A delay that ends between two readings would leave the actions off for good.
        var settled = delay.IsCompleted;
        ActionsReady = settled;
        if (settled) return;
        void Ready()
        {
            if (generation == _settleGeneration) ActionsReady = true;
        }
        _ = delay.ContinueWith(_ => (post ?? (action => action()))(Ready), TaskScheduler.Default);
    }

    /// Matches the pause button, the notes and a required reading to the run's current pause state.
    internal void RefreshPause()
    {
        var paused = isPaused?.Invoke() == true;
        var readingPaused = paused && _requiredReadout is not null;
        var readingChanged = readingPaused != (ReadoutNote is not null);
        ReadoutNote = readingPaused ? "The run is paused, so there is no new reading. Select Resume before you continue." : null;
        if (readingChanged && _requiredReadout is { } readout) RetireReading(readout);
        PauseNote = !paused || readingPaused || !_isQuestion ? null
            : _openRequests.Values.Any(open => open.Wait is { Running: true, Pause: WaitPausePolicy.FreezeCountdown })
                ? "A countdown is paused. Your answer also resumes it." : "The run is paused. Your answer also resumes it.";
        // A pause that was already on its way holds the program after any wait, also one that offers none.
        var pause = paused && IsWait && _waitPause == WaitPausePolicy.Never ? WaitPausePolicy.AfterWait : _waitPause;
        CanPauseWait = pause != WaitPausePolicy.Never || readingPaused;
        var offered = "The program stops here until you start or skip this wait. "
            + (_canSkipLater ? "You can still skip it after it starts." : "Once started, it cannot be skipped.");
        const string Automatic = "The program continues by itself when the time is up.";
        (PauseWaitLabel, WaitNote) = (pause, paused) switch
        {
            (WaitPausePolicy.AfterWait, false) => ("Pause after wait", Automatic),
            (WaitPausePolicy.AfterWait, true) => ("Don't pause", IsWaitRunning ? "The program will pause when this wait ends."
                : offered + (_freezesOnceStarted ? " You asked for a pause, so the countdown starts paused." : " The pause you asked for follows.")),
            (WaitPausePolicy.FreezeCountdown, false) => ("Pause countdown", Automatic),
            (WaitPausePolicy.FreezeCountdown, true) => ("Resume countdown", CanSkipWait
                ? "Countdown paused. Skipping the wait does not resume the program."
                : "Countdown paused. The program stops here until you resume it."),
            _ => (readingPaused ? "Resume" : string.Empty, IsWaitRunning ? Automatic : IsWait ? offered : null),
        };
        // An open pausable countdown that is frozen, as opposed to a pause that has not begun yet.
        IsWaitFrozen = paused && _waitPause == WaitPausePolicy.FreezeCountdown;
        if (IsWaitRunning) PromptBorder = IsWaitFrozen ? NormalBrush : WaitBrush;
    }

    /// An offer names the authored time. A countdown rounds up to whole seconds.
    private static string FormatOffer(double seconds)
        => seconds == Math.Floor(seconds) ? FormatWait(TimeSpan.FromSeconds(seconds))
            : seconds.ToString("0.#########", CultureInfo.InvariantCulture) + " s";

    private static string FormatWait(TimeSpan time)
        => time.ToString(time.TotalHours >= 1 ? @"h\:mm\:ss" : @"m\:ss", CultureInfo.InvariantCulture);

    /// Validates fields and returns the values to send back to the host.
    /// Required text must be present, required booleans must be checked, and any filled
    /// number (required or optional) must parse. Sets <see cref="InteractionValidationError"/>
    /// and returns false when a field is unusable.
    public bool TryCollectResponse(
        OperatorInteractionRequest? request,
        out Dictionary<string, string> values)
    {
        values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (request?.Id != RequestId || (request is not null && request.Severity != _severity))
        {
            if (request is not null)
                Apply(request, fallbackMessage: null);

            InteractionValidationError = ReadoutNote ?? "The prompt changed. Review the current request before continuing.";
            return false;
        }

        if (request?.Readout is { RequireInRange: true }
            && (!ReadoutReady || _readoutSequence != request.ReadoutSequence || !request.CanContinueWithReadout()))
        {
            ApplyReadout(request);
            InteractionValidationError = ReadoutNote ?? "Review the latest in-range reading before continuing.";
            return false;
        }

        _invalidChoice = null;
        foreach (var field in InteractionFields) field.ValidationError = string.Empty;
        if (request is not null && InteractionFields.Count > 0)
        {
            foreach (var field in InteractionFields)
            {
                if (field.IsBoolean)
                {
                    if (field.Required && !field.BoolValue)
                    {
                        RejectField(field, $"{field.Label} is required.");
                        return false;
                    }

                    continue;
                }

                var trimmed = field.ToResponseValue();
                if (field.IsChoice && (field.Required || trimmed.Length > 0) &&
                    !field.Choices.Contains(trimmed, StringComparer.Ordinal))
                {
                    _invalidChoice = field;
                    RejectField(field, $"Select an option for {field.Label.ToLowerInvariant()} before continuing.");
                    return false;
                }

                if (field.Required && string.IsNullOrWhiteSpace(trimmed))
                {
                    RejectField(field, $"{field.Label} is required.");
                    return false;
                }

                if (field.Kind == OperatorInteractionFieldKind.Number
                    && !string.IsNullOrWhiteSpace(trimmed)
                    && !double.TryParse(
                        trimmed,
                        NumberStyles.Float,
                        CultureInfo.InvariantCulture,
                        out _))
                {
                    RejectField(field, $"{field.Label} must be a number.");
                    return false;
                }
            }
        }

        InteractionValidationError = null;
        values = InteractionFields.ToDictionary(
            f => f.Id,
            f => f.ToResponseValue(),
            StringComparer.OrdinalIgnoreCase);
        return true;
    }

    private void RejectField(InteractionFieldViewModel field, string message)
    {
        field.ValidationError = message;
        InteractionValidationError = message;
        RequestFocusField?.Invoke(field.Id);
    }

    private void OnChoiceChanged(object? sender, PropertyChangedEventArgs change)
    {
        if (change.PropertyName == nameof(InteractionFieldViewModel.SelectedChoice)
            && _invalidChoice is { SelectedChoice: { } selected } field
            && ReferenceEquals(sender, field)
            && field.Choices.Contains(selected, StringComparer.Ordinal))
        {
            _invalidChoice = null;
            field.ValidationError = string.Empty;
            InteractionValidationError = null;
        }
    }

    private void ClearFields()
    {
        foreach (var field in InteractionFields)
            field.PropertyChanged -= OnChoiceChanged;
        InteractionFields.Clear();
        _invalidChoice = null;
    }
}
