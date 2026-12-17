namespace HardwareTest.OpenTap.Plugins.Basic;

public enum OperatorInteractionFieldKind
{
    String,
    Number,
    Boolean,
}

/// One editable field on an operator interaction (confirm-only requests have none).
public sealed class OperatorInteractionField
{
    public required string Id { get; init; }
    public required string Label { get; init; }
    public OperatorInteractionFieldKind Kind { get; init; } = OperatorInteractionFieldKind.String;
    public string? DefaultValue { get; init; }
    public IReadOnlyList<string> Choices { get; init; } = [];
    public bool Required { get; init; }
    public string? ValidationHint { get; init; }
}

public enum OperatorPromptSeverity { Normal, Caution, Safety }

/// The station must durably record this physical duty before the operator sees the prompt.
public sealed record OperatorRestoration(string ActionId, string Instructions);

public sealed record OperatorPromptDiagram(string Path, string Description);

public sealed record OperatorPromptReadout(string Label, string Unit, double? Value = null);

/// Request from a plan step to the host/UI. Empty Fields = confirm-only.
/// Called on the OpenTAP plan thread — must not touch Avalonia controls directly.
public sealed record OperatorInteractionRequest
{
    public required string Id { get; init; }
    public string Title { get; init; } = "Operator attention";
    public required string Message { get; init; }
    public Guid? ProducerStepId { get; init; }
    public string? ProducerStepName { get; init; }
    public IReadOnlyList<OperatorInteractionField> Fields { get; init; } = [];

    public OperatorRestoration? Restoration { get; init; }
    public OperatorPromptSeverity Severity { get; init; }
    [System.Text.Json.Serialization.JsonIgnore]
    public bool RequiresDeliberateConfirmation => Restoration is not null || Severity is not (OperatorPromptSeverity.Normal or OperatorPromptSeverity.Caution);
    public bool ContinueOnly { get; init; }
    public OperatorPromptDiagram? Diagram { get; init; }
    public OperatorPromptReadout? Readout { get; init; }
    /// Changes only when a readout refresh is published for this request.
    public long ReadoutSequence { get; init; }

    internal OperatorInteractionRequest ForStep(Guid id, string name)
        => this with { ProducerStepId = id, ProducerStepName = name };

    public static OperatorInteractionRequest ConfirmOnly(string message, string? title = null)
        => new()
        {
            Id = Guid.NewGuid().ToString("N"),
            Title = title ?? "Operator attention",
            Message = message,
            Fields = [],
        };
}

/// Response from the host/UI after Continue or cancel.
public sealed class OperatorInteractionResponse
{
    public required string RequestId { get; init; }
    public bool Cancelled { get; init; }
    public Dictionary<string, string> Values { get; init; } = new(StringComparer.OrdinalIgnoreCase);

    public static OperatorInteractionResponse Continue(string requestId, Dictionary<string, string>? values = null)
        => new()
        {
            RequestId = requestId,
            Cancelled = false,
            Values = values ?? new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase),
        };

    public static OperatorInteractionResponse Cancel(string requestId)
        => new() { RequestId = requestId, Cancelled = true };
}
