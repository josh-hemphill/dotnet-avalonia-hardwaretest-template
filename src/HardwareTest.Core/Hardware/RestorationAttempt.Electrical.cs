using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using HardwareTest.Core.Serialization;

namespace HardwareTest.Core.Hardware;

/// The station must verify each action before the next attempt can be admitted.
/// An action describes an inspection obligation. It is never interpreted as a command.
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record ElectricalAction(string Endpoint, string DriverId, string ActionId, string Verification);

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record ElectricalDuty(string Station, Guid AttemptId, string RunId, string PlanSha256,
    DateTimeOffset RecordedAt, IReadOnlyList<ElectricalAction> Actions);

internal sealed partial class RestorationAttempt
{
    // Previous releases enumerate this directory and deny admission on any
    // unrecognized name. A separate directory would lose that rollback fence.
    private const string Prefix = "electrical-v1-";
    private const string Suffix = ".duty";
    private const string Retiring = "retiring-";
    private const int MaxElectricalBytes = 128 * 1024;
    private string? _electricalName;

    internal ElectricalDuty RequireShutdown(string runId, string planSha256,
        IReadOnlyList<ElectricalAction> actions, DateTimeOffset recordedAt)
    {
        lock (_sync)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_shutdownReleased)
                throw new InvalidOperationException("The electrical shutdown for this attempt is complete.");
            if (_shutdownUncertain)
                throw new InvalidOperationException("The electrical manifest cannot be confirmed. Keep the station isolated.");
            try
            {
                ArgumentNullException.ThrowIfNull(actions);
                if (actions.Count is < 1 or > 64)
                    throw new InvalidDataException("Declare between one and 64 electrical shutdown actions.");
                var duty = new ElectricalDuty(StationId(_directory), _attempt, runId, planSha256, recordedAt, actions.ToArray());
                ValidateElectrical(duty, _directory);
                var content = EncodeDuty(duty);
                var name = DutyName(content);
                if (_electricalName is null)
                {
                    if (InspectElectrical(_directory) is not null)
                        throw new InvalidOperationException("Another electrical shutdown is pending.");
                    SerialRecoveryReceipt.PublishNew(_directory, Folder, name, content);
                    _electricalName = name;
                }
                if (_electricalName != name || InspectElectrical(_directory) is not { } published
                    || !EncodeDuty(published).AsSpan().SequenceEqual(content))
                {
                    throw new InvalidDataException("Electrical shutdown actions changed or the station record could not be confirmed.");
                }

                return published;
            }
            catch
            {
                // Never let the old checklist clear a conflicting declaration.
                // Independent owners can still report their shutdown outcomes.
                _shutdownUncertain = true;
                throw;
            }
        }
    }

    internal static ElectricalDuty? InspectElectrical(string directory)
        => InspectElectrical(directory, out _);

    private static ElectricalDuty? InspectElectrical(string directory, out string? marker)
    {
        marker = null;
        ElectricalDuty? duty = null;
        foreach (var path in Directory.EnumerateFileSystemEntries(EnsureRoot(directory)))
        {
            var name = Path.GetFileName(path);
            if (!name.StartsWith(Prefix, StringComparison.OrdinalIgnoreCase)) continue;
            RequireRegular(path);
            if (!IsElectricalRecord(name) || duty is not null)
                throw new InvalidDataException("Unexpected electrical shutdown records. Keep the station isolated and contact station support.");
            duty = ReadElectrical(directory, path);
            marker = path;
        }
        return duty;
    }

    private static bool IsElectricalRecord(string name)
        => name.StartsWith(Prefix, StringComparison.Ordinal)
            && name.EndsWith(Suffix, StringComparison.Ordinal)
            && (name.Length == Prefix.Length + 64 + Suffix.Length
                || (name.Length == Prefix.Length + Retiring.Length + 64 + Suffix.Length
                    && name.StartsWith(Prefix + Retiring, StringComparison.Ordinal)));

    private static string RetiringName(string name) => name.Insert(Prefix.Length, Retiring);

    private static string DutyName(byte[] content)
        => Prefix + Convert.ToHexStringLower(SHA256.HashData(content)) + Suffix;

    private static byte[] EncodeDuty(ElectricalDuty duty)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(duty, AppJsonContext.Default.ElectricalDuty);
        if (bytes.Length > MaxElectricalBytes)
            throw new InvalidDataException("Electrical shutdown record too large.");
        return bytes;
    }

    private static ElectricalDuty ReadElectrical(string directory, string path)
    {
        using var stream = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (stream.Length is <= 0 or > MaxElectricalBytes)
            throw new InvalidDataException("Invalid electrical shutdown record size.");
        var bytes = new byte[stream.Length];
        stream.ReadExactly(bytes);
        var name = DutyName(bytes);
        var actual = Path.GetFileName(path);
        if (actual != name && actual != RetiringName(name))
            throw new InvalidDataException("Electrical shutdown record damaged. Keep the station isolated.");
        var duty = JsonSerializer.Deserialize(bytes, AppJsonContext.Default.ElectricalDuty)
            ?? throw new InvalidDataException("Empty electrical shutdown record.");
        ValidateElectrical(duty, directory);
        if (!EncodeDuty(duty).AsSpan().SequenceEqual(bytes))
            throw new InvalidDataException("Electrical shutdown record is not in the expected format.");
        return duty;
    }

    private static void ValidateElectrical(ElectricalDuty duty, string directory)
    {
        if (duty.Station != StationId(directory) || duty.AttemptId == Guid.Empty || duty.RecordedAt == default
            || !Valid(duty.RunId, 128) || duty.PlanSha256 is not { Length: 64 } || !duty.PlanSha256.All(char.IsAsciiHexDigit)
            || duty.Actions is not { Count: > 0 and <= 64 })
        {
            throw new InvalidDataException("Invalid electrical shutdown identity or action count.");
        }

        var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var action in duty.Actions)
        {
            if (action is null || !Valid(action.Endpoint, 256) || !Valid(action.DriverId, 128)
                || !RestorationNotice.ValidAction(action.ActionId, action.Verification) || !ids.Add(action.ActionId))
            {
                throw new InvalidDataException("Each electrical action needs a unique ID, endpoint, driver and verification instructions.");
            }
        }
    }
}
