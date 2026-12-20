using HardwareTest.Core.Hardware;

namespace HardwareTest.OpenTap.Plugins.Instruments;

public enum BindingSettingSource { Unspecified, Plan, Station, PlanAndStation }

/// <summary>Presence-aware station/plan composition. Explicit denials are never overwritten or OR-ed into permissions.</summary>
public static class DeviceBindingSettings
{
    public static void Validate(DeviceBinding binding)
    {
        ArgumentNullException.ThrowIfNull(binding);
        ArgumentNullException.ThrowIfNull(binding.Address); ArgumentNullException.ThrowIfNull(binding.DriverId);
        ArgumentNullException.ThrowIfNull(binding.Channels); ArgumentNullException.ThrowIfNull(binding.Outputs); ArgumentNullException.ThrowIfNull(binding.Commissioning);
        if (binding.TimeoutMilliseconds is < IviVisaSessionFactory.MinIoTimeoutMilliseconds or > IviVisaSessionFactory.MaxIoTimeoutMilliseconds)
            throw new ArgumentException("I/O timeout must be between 100 and 120000 milliseconds.");
        if (binding.SweepTimeoutMilliseconds is <= 0 or > 600000)
            throw new ArgumentException("Sweep timeout must be 1..600000 whole milliseconds, independent of the transfer timeout.");
        if (!Enum.IsDefined(binding.IoTimeoutSource) || !Enum.IsDefined(binding.SweepTimeoutSource) || !Enum.IsDefined(binding.UngatedZeroSpanSource))
            throw new ArgumentException("Unknown setting provenance.");
    }
    public static DeviceBinding Merge(DeviceBinding plan, DeviceBinding station)
    {
        Validate(plan); Validate(station);
        if (!(string.IsNullOrWhiteSpace(plan.Address) && string.IsNullOrWhiteSpace(station.Address))
            && HostBusOwnership.CanonicalDeclaredEndpoint(plan.Address) != HostBusOwnership.CanonicalDeclaredEndpoint(station.Address))
        {
            throw new ArgumentException("Station and plan bindings refer to different endpoints.");
        }

        var (ioTimeout, ioSource) = MergeOptional(plan.TimeoutMilliseconds, station.TimeoutMilliseconds, "I/O timeout");
        var (sweepTimeout, sweepSource) = MergeOptional(plan.SweepTimeoutMilliseconds, station.SweepTimeoutMilliseconds, "sweep timeout");
        var (ungated, ungatedSource) = MergeOptional(plan.UngatedZeroSpanNormalModeConfirmed, station.UngatedZeroSpanNormalModeConfirmed, "ungated zero-span authority");
        return plan with
        {
            DriverId = MergeText(plan.DriverId, station.DriverId, "driver"),
            Channels = MergeText(plan.Channels, station.Channels, "channel inventory"),
            Outputs = MergeText(plan.Outputs, station.Outputs, "output inventory"),
            Commissioning = MergeText(plan.Commissioning, station.Commissioning, "commissioning"),
            TimeoutMilliseconds = ioTimeout ?? IviVisaSessionFactory.DefaultIoTimeoutMilliseconds,
            IoTimeoutSource = ioSource,
            SweepTimeoutMilliseconds = sweepTimeout,
            SweepTimeoutSource = sweepSource,
            UngatedZeroSpanNormalModeConfirmed = ungated ?? false,
            UngatedZeroSpanSource = ungatedSource,
        };
    }
    private static string MergeText(string plan, string station, string name)
    {
        if (!string.IsNullOrWhiteSpace(plan) && !string.IsNullOrWhiteSpace(station) && plan != station)
            throw new ArgumentException($"Station and plan explicitly disagree about {name}.");
        return string.IsNullOrWhiteSpace(plan) ? station : plan;
    }
    private static (T? Value, BindingSettingSource Source) MergeOptional<T>(T? plan, T? station, string name) where T : struct
    {
        if (plan is { } p && station is { } s && !EqualityComparer<T>.Default.Equals(p, s))
            throw new ArgumentException($"Station and plan explicitly disagree about {name}.");
        return (plan ?? station, plan.HasValue ? station.HasValue ? BindingSettingSource.PlanAndStation : BindingSettingSource.Plan
            : station.HasValue ? BindingSettingSource.Station : BindingSettingSource.Unspecified);
    }
}
