using HardwareTest.Core.Settings;

namespace HardwareTest.OpenTap.Host;

/// A single explicitly selected native slot. The address alone never selects a driver.
public sealed record StationIdentityTarget(string PlanId, string PlanPath, OpenTapProgramArtifactIdentity Artifacts,
    string SlotName, string? SavedOverride, string EditedOverride, NativeGpibEndpoint Route, bool UseMockVisa,
    string? SimulationDigest)
{
    internal const string Changed = "The program, slot or station connection changed. Refresh slots and query again.";

    internal ProgramCatalogEntry RequireConfiguration(AppSettings settings)
    {
        var entry = ProgramCatalog.FromFile(PlanPath);
        if (PlanId != entry.Id || PlanPath != entry.Path || string.IsNullOrWhiteSpace(SlotName))
            throw new InvalidOperationException(Changed);
        var profile = settings.NativeGpibSimulation;
        var digest = profile is { IsMapped: true } ? profile.Select(PlanId).Sha256 : profile?.Sha256;
        if (entry.PlanSha256 != Artifacts.PlanSha256 || entry.SidecarSha256 != Artifacts.ProgramSidecarSha256
            || UseMockVisa != settings.UseMockVisa || UseMockVisa != (profile is not null)
            || SimulationDigest != digest || !settings.NativeGpibEndpoints.Contains(Route)
            || StationDeviceContext.SavedSlotAddresses(PlanId, settings.PlanSlotOverrides).GetValueOrDefault(SlotName) != SavedOverride)
        {
            throw new InvalidOperationException(Changed);
        }
        return entry;
    }

    // Resolve the edited spelling (including approved aliases) independently of the displayed address.
    public void RequireCurrent(AppSettings settings)
    {
        var entry = RequireConfiguration(settings);
        var slots = new StationSlotInventory(settings, UseMockVisa)
            .Describe(entry, settings.PlanSlotOverrides);
        var matches = slots.Where(slot => string.Equals(slot.Effective.Name, SlotName, StringComparison.OrdinalIgnoreCase)).ToArray();
        if (matches.Length != 1 || matches[0].Effective.Name != SlotName) throw new InvalidOperationException(Changed);
        var effective = matches[0].Preview(EditedOverride);
        if (slots.Any(slot => !ReferenceEquals(slot, matches[0]) && slot.Effective.ResourceName == Route.Address)
            || effective.ResourceName != Route.Address || effective.SupportsIdentityQuery != true
            || effective.ConfigurationIssue.Length != 0 || effective.ConfigurationWarning.Length != 0)
        {
            throw new InvalidOperationException(Changed);
        }
    }
}

public sealed record StationIdentityReply(StationIdentityTarget Target, string Identity);

/// Implementations publish under exclusive bench ownership after the Worker closes the instrument,
/// and only while the program, its files and the station settings still match the target.
public interface IOpenTapStationIdentity
{
    Task QueryStationIdentityAsync(StationIdentityTarget target, DutIdentity dut,
        Func<StationIdentityReply, CancellationToken, Task> publish, CancellationToken cancellationToken);

    /// Stops a query in progress the way Stop ends a run. Does nothing when none is active.
    void StopStationIdentity();
}
