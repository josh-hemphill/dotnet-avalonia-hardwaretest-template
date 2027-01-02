namespace HardwareTest.OpenTap.Plugins.Basic;

/// <summary>Hard limits for plan-controlled work performed by the bundled Basic steps.</summary>
public static class BasicExecutionLimits
{
    public const int IdentityHardwareOperations = 1;
    public const int MaximumSampleCount = 10_000;
    public const int MaximumIntervalMilliseconds = 60_000;
    public const int MaximumRepeatCount = 1_000;
    public const long MaximumAcquisitionDwellMilliseconds = 10 * 60 * 1_000;

    /// Waits are counted and recorded in milliseconds.
    public const double MinimumWaitSeconds = 0.001;
    public const double MaximumWaitSeconds = 30 * 60;

    /// All waits and timed acquisitions of one run together, repeats included.
    public const long MaximumPlannedDwellMilliseconds = 30L * 60 * 1_000;

    public static bool IsValidWait(double seconds)
        => seconds is >= MinimumWaitSeconds and <= MaximumWaitSeconds;

    /// What a wait counts toward <see cref="MaximumPlannedDwellMilliseconds"/>. Decimal, because 16.1 * 1000 is above 16100 in binary.
    public static long WaitMilliseconds(double seconds)
    {
        ValidateWait(seconds, nameof(seconds));
        return (long)decimal.Ceiling((decimal)seconds * 1_000);
    }

    public static bool IsValidSampleCount(int value)
        => value is >= 1 and <= MaximumSampleCount;

    public static bool IsValidInterval(int value)
        => value is >= 0 and <= MaximumIntervalMilliseconds;

    public static bool IsValidAcquisition(int sampleCount, int intervalMilliseconds)
        => IsValidSampleCount(sampleCount)
           && IsValidInterval(intervalMilliseconds)
           && (long)(sampleCount - 1) * intervalMilliseconds <= MaximumAcquisitionDwellMilliseconds;

    public static bool IsValidRepeatCount(int value)
        => value is >= 1 and <= MaximumRepeatCount;

    /// <summary>Returns the shared preflight/runtime cost of configuring and reading an acquisition.</summary>
    public static int AcquisitionHardwareOperations(int sampleCount, int intervalMilliseconds)
    {
        ValidateAcquisition(
            sampleCount,
            intervalMilliseconds,
            nameof(sampleCount),
            nameof(intervalMilliseconds));
        return checked(sampleCount + 1);
    }

    /// <summary>Returns the shared preflight/runtime cost of an unconfigured measurement loop.</summary>
    public static int MeasurementHardwareOperations(int sampleCount)
    {
        ValidateSampleCount(sampleCount, nameof(sampleCount));
        return sampleCount;
    }

    public static void ValidateSampleCount(int value, string parameterName)
    {
        if (!IsValidSampleCount(value))
        {
            throw new ArgumentOutOfRangeException(
                parameterName,
                value,
                $"The value must be between 1 and {MaximumSampleCount}.");
        }
    }

    public static void ValidateWait(double seconds, string parameterName)
    {
        if (!IsValidWait(seconds))
        {
            throw new ArgumentOutOfRangeException(
                parameterName,
                seconds,
                FormattableString.Invariant($"The wait must take {MinimumWaitSeconds} to {MaximumWaitSeconds} seconds."));
        }
    }

    public static void ValidateInterval(int value, string parameterName)
    {
        if (!IsValidInterval(value))
        {
            throw new ArgumentOutOfRangeException(
                parameterName,
                value,
                $"The value must be between 0 and {MaximumIntervalMilliseconds} milliseconds.");
        }
    }

    public static void ValidateAcquisition(
        int sampleCount,
        int intervalMilliseconds,
        string sampleCountParameterName,
        string intervalParameterName)
    {
        ValidateSampleCount(sampleCount, sampleCountParameterName);
        ValidateInterval(intervalMilliseconds, intervalParameterName);
        if (!IsValidAcquisition(sampleCount, intervalMilliseconds))
        {
            throw new ArgumentOutOfRangeException(
                intervalParameterName,
                intervalMilliseconds,
                $"The acquisition dwell must not exceed {MaximumAcquisitionDwellMilliseconds} milliseconds.");
        }
    }

    public static void ValidateRepeatCount(int value, string parameterName)
    {
        if (!IsValidRepeatCount(value))
        {
            throw new ArgumentOutOfRangeException(
                parameterName,
                value,
                $"The value must be between 1 and {MaximumRepeatCount}.");
        }
    }
}
