using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Globalization;
using System.Linq;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using HardwareTest.OpenTap.Plugins.Basic;
using ReactiveUI;
using ReactiveUI.SourceGenerators;

namespace HardwareTest.Features.RunTest;

/// Mid-run operator interaction card: prompt, typed fields and response validation.
public partial class InteractionHostViewModel(Func<string?>? planPath = null) : ReactiveObject
{
    public ObservableCollection<InteractionFieldViewModel> InteractionFields { get; } = [];

    private long _readoutSequence = -1;
    private static readonly IBrush NormalBrush = new SolidColorBrush(Color.Parse("#FB8C00"));
    private static readonly IBrush SafetyBrush = new SolidColorBrush(Color.Parse("#C62828"));

    [Reactive] private bool _continueOnly;
    [Reactive] private bool _requiresDeliberateConfirmation;
    [Reactive] private string _continueLabel = "Continue";
    private OperatorPromptSeverity _severity;
    [Reactive] private IBrush _promptBorder = NormalBrush;
    [Reactive] private string? _severityLabel;
    [Reactive] private Bitmap? _diagram;
    [Reactive] private string? _diagramDescription;
    [Reactive] private string? _readoutText;
    private InteractionFieldViewModel? _invalidChoice;

    internal string? RequestId { get; private set; }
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

        _severity = request?.Severity ?? OperatorPromptSeverity.Normal;
        RequiresDeliberateConfirmation = request?.RequiresDeliberateConfirmation == true;
        ContinueLabel = RequiresDeliberateConfirmation ? "Acknowledge and continue" : "Continue";
        RequestId = request?.Id;
        _readoutSequence = -1;
        ReadoutText = null;
        if (request is not null) ApplyReadout(request);
        ContinueOnly = request?.ContinueOnly == true;
        PromptBorder = request?.Severity == OperatorPromptSeverity.Safety ? SafetyBrush : NormalBrush;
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
        ProducerStepName = request?.ProducerStepName;
        InteractionValidationError = null;
        InteractionTitle = request?.Title ?? "Operator attention";
        OperatorPromptMessage = request?.Restoration is { } duty
            ? $"{request.Message}\n\nAfter the run, restore the station in Settings → Physical restoration. {duty.Instructions}"
            : request?.Message ?? fallbackMessage;
        ClearFields();
        if (request?.Fields is { Count: > 0 })
        {
            foreach (var field in request.Fields)
            {
                var editor = new InteractionFieldViewModel(field);
                if (editor.IsChoice)
                    editor.PropertyChanged += OnChoiceChanged;
                InteractionFields.Add(editor);
            }
        }

        HasInteractionFields = InteractionFields.Count > 0;
        RequestFocusFirstField?.Invoke(this, EventArgs.Empty);
    }

    public void Clear()
    {
        RequestId = null;
        _severity = OperatorPromptSeverity.Normal;
        RequiresDeliberateConfirmation = false;
        ContinueLabel = "Continue";
        _readoutSequence = -1;
        ReadoutText = null;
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

    private void ApplyReadout(OperatorInteractionRequest request)
    {
        if (request.ReadoutSequence <= _readoutSequence || request.Readout is not { } readout) return;
        _readoutSequence = request.ReadoutSequence;
        ReadoutText = readout.Value is { } value
            ? $"{readout.Label} · {value.ToString("G6", CultureInfo.CurrentCulture)} {readout.Unit}".TrimEnd()
            : $"{readout.Label} · unavailable";
    }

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

            InteractionValidationError = "The prompt changed. Review the current request before continuing.";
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
