using System.Security.Cryptography;
using System.Text.Json;
using HardwareTest.Core.Serialization;
using HardwareTest.Core.StationHealth;

namespace HardwareTest.Core.Runs;

/// Verify the original admission decision even when a report is generated much later.
internal static class StationHealthEvidence
{
    public static void Validate(TestRunRecord run, bool seal = false)
    {
        var direct = run.StationHealth;
        var children = run.SuiteHealthVariances;
        if (direct is not null) ValidateUse(direct, run.StartedAt, direct.VariancePending);
        if (children is { Count: > 0 })
        {
            if (direct is not null) throw new InvalidDataException("Conflicting station health evidence.");
            foreach (var (id, child) in children)
            {
                if (string.IsNullOrWhiteSpace(id) || child is null) throw new InvalidDataException("Missing child variance.");
                ValidateUse(child, child.ApprovedAt ?? default, true);
            }
        }

        // A separate digest also detects the loss of an entire approval or suite member.
        // Legacy runs without station evidence need no additional field.
        var digest = direct is null && children is not { Count: > 0 } ? null : Digest(run);
        if (run.StationHealthSha256 is { } stored && stored != digest)
            throw new InvalidDataException("Station health evidence is missing or has changed.");
        if (seal) run.StationHealthSha256 = digest;
    }

    private static void ValidateUse(StationHealthUse use, DateTimeOffset started, bool variance)
    {
        var admitted = use.AdmittedAt ?? started;
        var approval = use.ApprovedAt is { } at && at >= use.ExpiresAt && at <= admitted
            && Valid(use.ApprovedBy, 128) && Valid(use.Reason, 512)
            && !string.IsNullOrWhiteSpace(use.ProgramId) && !string.IsNullOrWhiteSpace(use.RunId);
        if (use.MeasuredAt == default || use.MeasuredAt > admitted || use.ExpiresAt <= use.MeasuredAt
            || string.IsNullOrWhiteSpace(use.ProfileId) || use.Source is not (StationHealthSources.Queried or StationHealthSources.Recalled)
            || (admitted >= use.ExpiresAt) != variance || variance != approval
            || (!variance && (use.ApprovedBy is not null || use.Reason is not null || use.ApprovedAt.HasValue)))
        {
            throw new InvalidDataException("The station health interval or one-run approval is inconsistent.");
        }
    }

    private static bool Valid(string? text, int limit)
        => !string.IsNullOrWhiteSpace(text) && text.Length <= limit && !text.Any(char.IsControl);

    private static string Digest(TestRunRecord run)
    {
        using var data = new MemoryStream();
        using (var writer = new Utf8JsonWriter(data))
        {
            writer.WriteStartArray();
            writer.WriteStringValue(run.RunId);
            writer.WriteStringValue(run.StartedAt);
            if (run.StationHealth is { } direct) JsonSerializer.Serialize(writer, direct, AppJsonContext.Default.StationHealthUse);
            if (run.SuiteHealthVariances is { } children)
            {
                foreach (var (id, child) in children.OrderBy(item => item.Key, StringComparer.Ordinal))
                {
                    writer.WriteStringValue(id);
                    JsonSerializer.Serialize(writer, child, AppJsonContext.Default.StationHealthUse);
                }
            }
            writer.WriteEndArray();
        }
        return Convert.ToHexStringLower(SHA256.HashData(data.ToArray()));
    }
}
