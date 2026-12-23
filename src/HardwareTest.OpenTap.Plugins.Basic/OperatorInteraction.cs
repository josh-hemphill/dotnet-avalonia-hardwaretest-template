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

/// Display metadata stays fixed for a prompt. Only the host publishes live values.
public sealed record OperatorPromptReadout(string Label, string Unit, double? Value = null)
{
    public double? Target { get; init; }
    public double? LimitLow { get; init; }
    public double? LimitHigh { get; init; }
    public string? Format { get; init; }
    public bool RequireInRange { get; init; }

    public bool IsInRange() => Value is { } value && double.IsFinite(value)
        && (LimitLow is null || value >= LimitLow)
        && (LimitHigh is null || value <= LimitHigh);

    public void Validate()
    {
        static bool Invalid(double? value)
        {
            return value.HasValue && !double.IsFinite(value.Value);
        }

        if (Invalid(Target) || Invalid(LimitLow) || Invalid(LimitHigh)
            || LimitLow > LimitHigh || Target < LimitLow || Target > LimitHigh)
        {
            throw new ArgumentException("Readout target and limits must be finite and ordered.");
        }

        if (RequireInRange && LimitLow is null && LimitHigh is null)
            throw new ArgumentException("RequireInRange needs at least one readout limit.");
        // Exclude custom literals, scaling, percent and unbounded precision.
        if (Format is not null && (Format.Length is < 1 or > 3
            || Format[0] is not ('F' or 'f' or 'G' or 'g' or 'E' or 'e')
            || (Format.Length > 1 && !char.IsAsciiDigit(Format[1]))
            || (Format.Length == 3 && (Format[1] != '1' || Format[2] is < '0' or > '7'))))
        {
            throw new ArgumentException("Use F, G or E with optional precision 0–17 for readout format.");
        }
    }
}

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

    public bool CanContinueWithReadout() => Readout is not { RequireInRange: true }
        || (ReadoutSequence > 0 && Readout.IsInRange());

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
    public long? ReadoutSequence { get; init; }
    public bool Cancelled { get; init; }
    public Dictionary<string, string> Values { get; init; } = new(StringComparer.OrdinalIgnoreCase);

    public static OperatorInteractionResponse Continue(string requestId, Dictionary<string, string>? values = null)
        => Continue(requestId, values, null);

    /// Echo the exact guarded reading reviewed by the operator.
    public static OperatorInteractionResponse Continue(string requestId, Dictionary<string, string>? values, long? readoutSequence)
        => new()
        {
            RequestId = requestId,
            ReadoutSequence = readoutSequence,
            Cancelled = false,
            Values = values ?? new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase),
        };

    public static OperatorInteractionResponse Cancel(string requestId)
        => new() { RequestId = requestId, Cancelled = true };
}
