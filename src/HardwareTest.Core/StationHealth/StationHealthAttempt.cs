using System.Security.Cryptography;
using HardwareTest.Core.Runs;
using HardwareTest.Core.Time;

namespace HardwareTest.Core.StationHealth;

/// Reserves one profile before dispatch. An interrupted attempt leaves its qualification invalid.
public sealed class StationHealthAttempt : IDisposable
{
    private readonly IStationHealthStore _store;
    private readonly string _profile;
    private readonly FileStream? _lease;
    private readonly byte[] _previous = [];
    private readonly bool _priorAttempt;
    private bool _finished;

    internal StationHealthAttempt(IStationHealthStore store, string profile)
    {
        _store = store;
        _profile = profile;
        if (store is not FileStationHealthStore files) return;
        var path = files.PathFor(profile);
        var marker = path + FileStationHealthStore.CommitSuffix;
        FileStream lease;
        try
        {
            lease = new FileStream(marker, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None);
        }
        catch (IOException) when (File.Exists(marker))
        {
            lease = new FileStream(marker, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
            _priorAttempt = true;
        }
        try
        {
            // Only a successful exclusive create can establish a new profile. Check for
            // historical records while holding the lease, including a surviving backup.
            _priorAttempt |= File.Exists(path) || File.Exists(path + ".bak");
            if (lease.Length == SHA256.HashSizeInBytes)
            {
                _previous = new byte[SHA256.HashSizeInBytes];
                lease.ReadExactly(_previous);
            }
            // Invalidate even after an abrupt shutdown, before a measurement can be taken.
            lease.SetLength(0);
            lease.Flush(flushToDisk: true);
            _lease = lease;
        }
        catch
        {
            lease.Dispose();
            throw;
        }
    }

    public Task CompleteAsync(IClock clock, string programId, string runId, RunResult result,
        IReadOnlyList<StoredSample> samples, CancellationToken cancellationToken = default)
    {
        if (!StationHealthRecorder.ShouldPersist(ProgramKinds.StationHealth, result, samples))
        {
            // A successful run with no eligible data cannot renew the previous measurement.
            if (result == RunResult.Passed) Finish(_previous);
            return Task.CompletedTask;
        }
        return CommitAsync(StationHealthRecorder.Create(_profile, programId, runId, result, samples, clock), cancellationToken);
    }

    internal async Task CommitAsync(StationHealthRecord record, CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(_finished, this);
        if (_store is FileStationHealthStore files)
        {
            if (_priorAttempt && record is { Source: StationHealthSources.Recalled, Verdict: StationHealthVerdicts.Pass })
            {
                var previous = files.TryRead(_profile);
                if (previous is null || !_previous.AsSpan().SequenceEqual(FileStationHealthStore.Digest(previous)))
                    throw new InvalidDataException("Repeat the station check with fresh measurements after an interrupted qualification.");
                // Replaying a cached pass cannot erase a later failure or extend the same measurement.
                if (record.MeasuredAt <= previous.MeasuredAt)
                {
                    Finish(_previous);
                    return;
                }
            }
            var digest = await files.WriteRecordAsync(record, cancellationToken).ConfigureAwait(false);
            Finish(digest);
        }
        else
        {
            await _store.WriteAsync(record, cancellationToken).ConfigureAwait(false);
            Finish([]);
        }
    }

    private void Finish(byte[] digest)
    {
        ObjectDisposedException.ThrowIf(_finished, this);
        if (_lease is not null)
        {
            _lease.Position = 0;
            _lease.Write(digest);
            _lease.Flush(flushToDisk: true);
        }
        Dispose();
    }

    public void Dispose()
    {
        _finished = true;
        _lease?.Dispose();
    }
}
