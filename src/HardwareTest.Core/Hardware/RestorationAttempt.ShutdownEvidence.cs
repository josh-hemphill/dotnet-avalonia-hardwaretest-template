using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using HardwareTest.Core.Serialization;

namespace HardwareTest.Core.Hardware;

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record ShutdownObservation(string DutyHash, string ActionId, bool Verified, string Detail, DateTimeOffset RecordedAt);

public sealed record ElectricalInspection(ElectricalDuty Duty, IReadOnlyList<ShutdownObservation> Observations);

internal sealed partial class RestorationAttempt
{
    private readonly Dictionary<string, ShutdownObservation> _observed = new(StringComparer.Ordinal);
    private bool _shutdownUncertain;
    private bool _shutdownReleased;

    private static string DigestOf(ElectricalDuty duty)
        => Convert.ToHexStringLower(SHA256.HashData(EncodeDuty(duty)));

    private static string AttemptFolder(string directory, ElectricalDuty duty)
    {
        var root = Directory.CreateDirectory(Path.Combine(directory, "electrical-shutdown-audit")).FullName;
        if ((File.GetAttributes(root) & FileAttributes.ReparsePoint) != 0)
            throw new InvalidDataException("An ordinary electrical audit directory is required.");
        return Path.Combine(root, duty.AttemptId.ToString("N"));
    }

    private static string ObservationName(byte[] bytes)
        => Convert.ToHexStringLower(SHA256.HashData(bytes)) + ".observation";

    // Directory.Exists collapses denied access and missing evidence into one result.
    private static bool HasStationDirectory(string path)
    {
        FileAttributes attributes;
        try { attributes = File.GetAttributes(path); }
        catch (FileNotFoundException) { return false; }
        catch (DirectoryNotFoundException) { return false; }
        if ((attributes & (FileAttributes.ReparsePoint | FileAttributes.Directory)) != FileAttributes.Directory)
            throw new InvalidDataException("An ordinary station evidence directory is required.");
        return true;
    }

    internal static ElectricalInspection? Inspection(string directory)
    {
        var duty = InspectElectrical(directory);
        if (duty is null) return null;
        var expectedHash = DigestOf(duty);
        var folder = AttemptFolder(directory, duty);
        var observations = new Dictionary<string, ShutdownObservation>(StringComparer.Ordinal);
        if (!HasStationDirectory(folder)) return new(duty, []);
        foreach (var path in Directory.EnumerateFileSystemEntries(folder))
        {
            RequireRegular(path);
            using var stream = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            if (stream.Length is <= 0 or > 8192)
                throw new InvalidDataException("Invalid electrical observation size.");
            var bytes = new byte[stream.Length];
            stream.ReadExactly(bytes);
            if (Path.GetFileName(path) != ObservationName(bytes))
                throw new InvalidDataException("Invalid electrical shutdown observation.");
            var item = JsonSerializer.Deserialize(bytes, AppJsonContext.Default.ShutdownObservation);
            if (item is null || item.DutyHash != expectedHash || item.RecordedAt == default || !Valid(item.Detail, 512)
                || !duty.Actions.Any(action => action.ActionId == item.ActionId) || !observations.TryAdd(item.ActionId, item)
                || !JsonSerializer.SerializeToUtf8Bytes(item, AppJsonContext.Default.ShutdownObservation).AsSpan().SequenceEqual(bytes))
            {
                throw new InvalidDataException("Electrical evidence is damaged or belongs to another action.");
            }
        }

        return new(duty, duty.Actions.Where(action => observations.ContainsKey(action.ActionId))
            .Select(action => observations[action.ActionId]).ToArray());
    }

    internal void RecordShutdown(string actionId, bool verified, string detail, DateTimeOffset at)
    {
        lock (_sync)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            try
            {
                var duty = CurrentDuty();
                if (!duty.Actions.Any(action => action.ActionId == actionId) || _observed.ContainsKey(actionId)
                    || !Valid(detail, 512) || at == default)
                {
                    throw new InvalidDataException("Invalid or repeated electrical shutdown observation.");
                }

                var observation = new ShutdownObservation(DigestOf(duty), actionId, verified, detail, at);
                var bytes = JsonSerializer.SerializeToUtf8Bytes(observation, AppJsonContext.Default.ShutdownObservation);
                var folder = AttemptFolder(_directory, duty);
                SerialRecoveryReceipt.PublishNew(Path.GetDirectoryName(folder)!, Path.GetFileName(folder),
                    ObservationName(bytes), bytes);
                _observed.Add(actionId, observation);
                _shutdownUncertain |= !verified;
            }
            catch
            {
                _shutdownUncertain = true;
                throw;
            }
        }
    }

    // No reloaded record can establish ownership of a past attempt. Only this
    // live owner can match a positive observation to every in-memory action.
    internal void ReleaseVerifiedShutdown()
    {
        lock (_sync)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_shutdownReleased) return;
            try
            {
                var duty = CurrentDuty();
                var recorded = Inspection(_directory);
                if (_shutdownUncertain || recorded is null || recorded.Observations.Count != duty.Actions.Count
                    || !recorded.Observations.All(item => item.Verified && _observed.TryGetValue(item.ActionId, out var prior) && item == prior))
                {
                    throw new InvalidOperationException("Electrical shutdown unverified. Check every output independently.");
                }

                var audit = JsonSerializer.SerializeToUtf8Bytes(recorded, AppJsonContext.Default.ElectricalInspection);
                SerialRecoveryReceipt.PublishNew(_directory, "electrical-shutdown-audit", _attempt.ToString("N") + ".verified", audit);
                RemoveDuty(_directory, _electricalName!);
                _shutdownReleased = true;
            }
            catch
            {
                _shutdownUncertain = true;
                throw;
            }
        }
    }

    private ElectricalDuty CurrentDuty()
    {
        if (_shutdownReleased || _electricalName is null || InspectElectrical(_directory) is not { } duty
            || duty.AttemptId != _attempt || DutyName(EncodeDuty(duty)) != _electricalName)
        {
            throw new InvalidDataException("The electrical shutdown record changed or is unavailable.");
        }

        return duty;
    }

    private static void RemoveDuty(string directory, string name)
    {
        var root = EnsureRoot(directory);
        var path = Path.Combine(root, name);
        RequireRegular(path);
        _ = ReadElectrical(directory, path);
        File.Delete(path);
        if (OperatingSystem.IsLinux()) SerialRecoveryReceipt.FlushLinuxDirectory(root);
    }
}
