using HardwareTest.Core.Settings;
using HardwareTest.Core.Time;

namespace HardwareTest.Core.StationHealth;

/// Reads the station store and applies DUT sidecar + optional station override.
public sealed class StationHealthGate : IStationHealthGate
{
    public const double DefaultMaxAgeHours = 24;

    private readonly IStationHealthStore _store;
    private readonly AppSettings _settings;

    public StationHealthGate(IStationHealthStore store, AppSettings settings)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(settings);
        _store = store;
        _settings = settings;
    }

    /// Off when the program is health, sidecar omitted the keys, or the station pin is off.
    public StationHealthGateResult Evaluate(StationHealthGateRequest program, IClock clock)
    {
        ArgumentNullException.ThrowIfNull(program);
        ArgumentNullException.ThrowIfNull(clock);

        if (ProgramKinds.IsStationHealth(program.ProgramKind) || !program.RequireStationHealth)
        {
            return Off();
        }

        var pin = _settings.StationHealthGateOverride?.Trim();
        if (string.Equals(pin, StationHealthGateOverrides.Off, StringComparison.OrdinalIgnoreCase))
        {
            return Off();
        }

        var enforcement = ResolveEnforcement(pin, program.Gate);
        var profileId = FirstNonEmpty(
            program.ProfileId,
            _settings.StationHealthProfileId,
            FileStationHealthStore.DefaultProfileId);
        var record = (program.Training ? _store.Training : _store)?.ReadForAdmission(profileId);
        if (record is null)
        {
            return Decision(enforcement, age: null, verdict: null, missing: true);
        }

        var now = clock.UtcNow;
        var age = now - record.MeasuredAt;
        if (!string.Equals(record.Verdict, StationHealthVerdicts.Pass, StringComparison.OrdinalIgnoreCase))
            return Decision(enforcement, age, record.Verdict, missing: false);

        var maxHours = ResolveMaxAgeHours(program.MaxAgeHours, record.MaxAgeHours);
        if (record.MeasuredAt == default || age < TimeSpan.Zero || !double.IsFinite(maxHours)
            || maxHours >= (DateTimeOffset.MaxValue - record.MeasuredAt).TotalHours
            || record.ExpiresAt <= record.MeasuredAt
            || (record.Source == StationHealthSources.Recalled && record.ExpiresAt is null)
            || record.Source is not (StationHealthSources.Queried or StationHealthSources.Recalled)
            || !string.Equals(record.ProfileId, profileId, StringComparison.OrdinalIgnoreCase))
        {
            return Decision(enforcement, age, "unverified", missing: false);
        }

        var deadline = record.MeasuredAt.ToUniversalTime().AddHours(maxHours);
        if (record.ExpiresAt is { } original && original < deadline) deadline = original;
        var evidence = new StationHealthUse(profileId, record.ProgramId, record.RunId, record.Source,
            record.MeasuredAt, deadline, program.Training);
        if (now >= deadline)
            return Decision(enforcement, age, record.Verdict, missing: false, evidence);

        return new StationHealthGateResult
        {
            Level = StationHealthGateLevels.Ok,
            Age = age,
            Verdict = record.Verdict,
            Evidence = evidence,
        };
    }

    private static StationHealthGateResult Off()
        => new() { Level = StationHealthGateLevels.Off };

    private static StationHealthGateResult Decision(
        string enforcement,
        TimeSpan? age,
        string? verdict,
        bool missing,
        StationHealthUse? evidence = null)
    {
        var level = string.Equals(enforcement, StationHealthGates.Block, StringComparison.OrdinalIgnoreCase)
            ? StationHealthGateLevels.Block
            : StationHealthGateLevels.Warn;
        return new StationHealthGateResult
        {
            Level = level,
            Evidence = evidence,
            Message = !string.IsNullOrWhiteSpace(evidence?.RunId) && !string.IsNullOrWhiteSpace(evidence.ProgramId)
                ? $"Station health expired {evidence.ExpiresAt:u}. Repeat the health check or review a one-run exception."
                : FormatMessage(age, verdict, missing),
            Age = age,
            Verdict = verdict,
        };
    }

    /// Operator-facing stale / missing copy used on the Run banner and tip.
    public static string FormatMessage(TimeSpan? age, string? verdict, bool missing)
    {
        if (missing)
        {
            return "Station health missing. Run Station health or wait for a passing cal.";
        }

        var ageText = FormatAge(age);
        if (!string.IsNullOrWhiteSpace(verdict)
            && !string.Equals(verdict, StationHealthVerdicts.Pass, StringComparison.OrdinalIgnoreCase))
        {
            return string.IsNullOrEmpty(ageText)
                ? $"Station health {verdict}. Run Station health or wait for a passing cal."
                : $"Station health {verdict} ({ageText}). Run Station health or wait for a passing cal.";
        }

        return string.IsNullOrEmpty(ageText)
            ? "Station health stale. Run Station health or wait for a passing cal."
            : $"Station health stale ({ageText}). Run Station health or wait for a passing cal.";
    }

    public static string FormatAge(TimeSpan? age)
    {
        if (age is not { } span || span < TimeSpan.Zero)
        {
            return string.Empty;
        }

        if (span.TotalHours >= 1)
        {
            return $"{(int)span.TotalHours} h";
        }

        return $"{Math.Max(1, (int)span.TotalMinutes)} m";
    }

    /// DUT sidecar max age wins when set; otherwise the stored record; otherwise 24 h.
    private static double ResolveMaxAgeHours(double? sidecarHours, double? recordHours)
    {
        if (sidecarHours is > 0)
        {
            return sidecarHours.Value;
        }

        if (recordHours is > 0)
        {
            return recordHours.Value;
        }

        return DefaultMaxAgeHours;
    }

    private static string ResolveEnforcement(string? pin, string? sidecarGate)
    {
        if (string.Equals(pin, StationHealthGateOverrides.Warn, StringComparison.OrdinalIgnoreCase)
            || string.Equals(pin, StationHealthGateOverrides.Block, StringComparison.OrdinalIgnoreCase))
        {
            return pin!;
        }

        return string.IsNullOrWhiteSpace(sidecarGate) ? StationHealthGates.Warn : sidecarGate.Trim();
    }

    private static string FirstNonEmpty(params string?[] values)
    {
        foreach (var value in values)
        {
            if (!string.IsNullOrWhiteSpace(value))
            {
                return value.Trim();
            }
        }

        return FileStationHealthStore.DefaultProfileId;
    }
}
