namespace HardwareTest.Core.StationHealth;

/// Persists station-scoped health records outside run history.
public interface IStationHealthStore
{
    /// Optional separate store for training. A store without one cannot qualify a mock run.
    IStationHealthStore? Training => null;
    StationHealthRecord? ReadForAdmission(string profileId) => TryRead(profileId);
    StationHealthRecord? TryRead(string profileId);
    Task WriteAsync(StationHealthRecord record, CancellationToken cancellationToken = default);
}
