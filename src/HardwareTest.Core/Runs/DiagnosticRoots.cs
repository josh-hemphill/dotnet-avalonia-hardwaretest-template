using System.Collections.Immutable;

namespace HardwareTest.Core.Runs;

public sealed record DiagnosticRoot(string StepId, string StepPath);

/// Canonical roots are persisted in authored order. Equality must survive IPC,
/// reopening a recording and comparing an embedded suite member with its run.
public sealed record DiagnosticRoots
{
    public const int MaxCount = 64;
    public const int MaxPathLength = 1024;
    // Fits a 64 KiB readiness frame even with six-byte JSON escapes.
    public const int MaxTotalLength = 8192;

    public ImmutableArray<DiagnosticRoot> Items { get; }

    public DiagnosticRoots(ImmutableArray<DiagnosticRoot> items)
    {
        if (items.IsDefaultOrEmpty || items.Length > MaxCount
            || items.Any(item => item is null || string.IsNullOrWhiteSpace(item.StepId)
                || string.IsNullOrWhiteSpace(item.StepPath) || item.StepPath.Length > MaxPathLength)
            || items.Sum(item => item.StepPath.Length) > MaxTotalLength
            || items.DistinctBy(item => item.StepId, StringComparer.OrdinalIgnoreCase).Count() != items.Length
            || items.DistinctBy(item => item.StepPath, StringComparer.OrdinalIgnoreCase).Count() != items.Length)
        {
            throw new InvalidDataException("Invalid diagnostic selection. Check the selected steps and reload the program.");
        }

        Items = items;
    }

    public string[] Paths() => [.. Items.Select(item => item.StepPath)];

    public bool Equals(DiagnosticRoots? other) => other is not null && Items.SequenceEqual(other.Items);

    public override int GetHashCode()
    {
        var hash = new HashCode();
        foreach (var item in Items) hash.Add(item);
        return hash.ToHashCode();
    }
}
