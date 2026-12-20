using HardwareTest.Core.Hardware;
using HardwareTest.Core.Settings;
using HardwareTest.OpenTap.Host.Worker;
using HardwareTest.OpenTap.Plugins.Instruments;
using InstrumentComponents.Drivers.Catalog;
using OpenTap;

namespace HardwareTest.OpenTap.Host;

// The internal isolated-worker composition is the only source of authority.
// Neither a plan marker, an address, an inventory assertion nor a saved duty
// can opt a station into this rehearsal.
internal sealed class SimulatedDcStation(IVisaBroker broker, IReadOnlyList<string> endpoints)
{
    internal WorkerShutdown Prepare(AppSettings settings, PlanDeviceOverlay overlay, FinalPlanAdmission admission,
        RestorationAttempt? restoration, OpenTapRunControlState control)
    {
        if (!settings.UseMockVisa || settings.NativeGpibSimulation is not null
            || settings.NativeGpibEndpoints.Count != 0 || settings.SerialEndpoints.Count != 0
            || admission.PolicyDigest != "mock" || admission.PlanSha256 is null || restoration is null
            || control.StopWatchdog is not { IsIsolated: true } watchdog)
        {
            throw new InvalidOperationException("Simulated shutdown requires an isolated worker, mock-only routes and a station attempt.");
        }

        var owners = overlay.RegisteredOwners;
        if (endpoints.Count is < 1 or > 64 || owners.Count != endpoints.Count
            || endpoints.Distinct(StringComparer.Ordinal).Count() != endpoints.Count)
        {
            throw new InvalidOperationException("The station must authorize each composed owner exactly once.");
        }

        var ordered = new List<RegisteredInstrument>();
        foreach (var endpoint in endpoints)
        {
            var owner = owners.SingleOrDefault(item => item.EffectiveBinding.Address == endpoint);
            if (!endpoint.StartsWith("MOCK::", StringComparison.Ordinal)
                || owner?.EffectiveBinding is not { DriverId: "keysight.e3631a", Outputs: "psu:1" } binding
                || owner.ExecutionPolicy != DeviceExecutionPolicy.LegacySeparateCalls)
            {
                throw new InvalidOperationException("Expected a simulated direct-call supply with only output 1.");
            }

            DeviceDriverCatalog.ValidateRequest(binding, new DcPowerSupplyOutputEnableRequest(1, false));
            DeviceDriverCatalog.ValidateRequest(binding, new DcPowerSupplyOutputStateQueryRequest(1));
            ordered.Add(owner);
        }
        return new(HostBusOwnership.RestrictToExplicitMock(broker), ordered, admission.PlanSha256, restoration, watchdog);
    }
}

internal sealed class WorkerShutdown(IVisaBroker broker, IReadOnlyList<RegisteredInstrument> owners, string planHash,
    RestorationAttempt restoration, WorkerStopWatchdog watchdog)
{
    private sealed record Participant(ElectricalAction Action, RegisteredInstrument.ShutdownLease Lease, ShutdownTransport Transport);
    private readonly List<Participant> _participants = [];
    private bool _armed;
    private bool _finished;

    internal int MaximumOperations => 2 * owners.Count;

    internal void Arm(string runId)
    {
        foreach (var owner in owners)
        {
            var binding = owner.EffectiveBinding;
            var transport = new ShutdownTransport(watchdog);
            var lease = owner.RetainForShutdown(new BrokerDeviceConnector(broker,
                TimeSpan.FromMilliseconds(binding.TimeoutMilliseconds ?? IviVisaSessionFactory.DefaultIoTimeoutMilliseconds), transport));
            var action = new ElectricalAction(binding.Address, binding.DriverId, $"supply-{_participants.Count + 1}-dc1",
                "Verify simulated DC output 1 is disabled. Software readback cannot establish isolation.");
            _participants.Add(new(action, lease, transport));
        }
        // The full checklist must be durable before OpenTAP may open any owner.
        _ = restoration.RequireShutdown(runId, planHash, _participants.Select(p => p.Action).ToArray(), DateTimeOffset.UtcNow);
        _armed = true;
    }

    // Only the owning engine finally enters here. Close and plugin finally
    // requests may race, but can only seal their individual owners.
    internal void Finish(Action<string> failure)
    {
        if (!_armed || _finished) return;
        _finished = true;
        watchdog.Start();
        var verified = false;
        foreach (var owner in _participants) owner.Lease.Seal();
        var drained = Task.WhenAll(_participants.Select(p => p.Lease.Drained));
        try
        {
            var deadline = watchdog.ConfirmShutdown();
            if (!drained.Wait(watchdog.Remaining)) deadline = null;
            TapThread.WithNewContext(() =>
            {
                using var session = Session.Create(SessionOptions.None);
                verified = Collect(deadline, failure);
            }, null!);
        }
        catch (Exception error)
        {
            verified = false;
            failure($"Electrical shutdown unavailable ({error.GetType().Name}).");
        }
        finally
        {
            // A timed-out owner still has custody. No active transfer can
            // race the first close. Only the isolated kill/probe deadline
            // can cut short this release fence if the driver never returns.
            drained.GetAwaiter().GetResult();
            foreach (var owner in _participants)
            {
                try { owner.Lease.Release(); }
                catch (Exception)
                {
                    verified = false;
                    failure($"{owner.Action.Endpoint} shutdown owner release failed");
                }
            }
        }

        if (verified && watchdog.Remaining > TimeSpan.Zero)
        {
            try { restoration.ReleaseVerifiedShutdown(); return; }
            catch (Exception) { /* The duty remains authoritative. */ }
        }
        failure("Electrical shutdown unverified. Keep the station isolated and inspect the pending duty");
    }

    private bool Collect(CancellationToken? deadline, Action<string> failure)
    {
        var complete = true;
        foreach (var owner in _participants)
        {
            var verified = false;
            string detail;
            try
            {
                if (deadline is not { IsCancellationRequested: false } stop || watchdog.Remaining <= TimeSpan.Zero
                    || TapThread.Current.AbortToken.IsCancellationRequested)
                {
                    detail = "No confirmed shutdown window after drain.";
                }
                else
                {
                    verified = owner.Transport.DisableAndVerify(owner.Lease, stop);
                    detail = verified ? "Simulated output 1 reported off." : "Output 1 off state not confirmed.";
                }
            }
            catch (Exception error)
            {
                detail = $"Shutdown unavailable or incomplete ({error.GetType().Name}).";
            }
            try { restoration.RecordShutdown(owner.Action.ActionId, verified, detail, DateTimeOffset.UtcNow); }
            catch (Exception)
            {
                verified = false;
                failure($"{owner.Action.Endpoint} shutdown observation could not be saved.");
            }
            if (!verified) failure($"{owner.Action.Endpoint} {detail}");
            complete &= verified;
        }
        return complete;
    }
}
