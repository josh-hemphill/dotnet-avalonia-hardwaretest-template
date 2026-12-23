using HardwareTest.Core.Runs;
using HardwareTest.OpenTap.Plugins.Instruments;
using InstrumentComponents.Drivers.Catalog;

namespace HardwareTest.OpenTap.Host;

public sealed partial class OpenTapSession
{
    // An identity request uses the same Worker exclusion and retirement as execution, but
    // never executes a plan step, opens the other resources or publishes a suite result.
    private async Task<OpenTapRunSummary> QueryIdentityUnderGateAsync(StationIdentityTarget target,
        string runId, CancellationToken stop, Worker.WorkerRunPermit? permit, RunSelectionEvidence selection)
    {
        stop.ThrowIfCancellationRequested();
        var plan = _plan ?? throw new InvalidOperationException(StationIdentityTarget.Changed);
        var admission = _executionAdmission ?? throw new InvalidOperationException(StationIdentityTarget.Changed);
        var transport = _catalog.NativeGpib ?? throw new InvalidOperationException("No native device connection is available.");
        (RegisteredInstrument Instrument, DeviceBinding Binding) Resolve()
        {
            _ = target.RequireConfiguration(_settings);
            if (target.PlanPath != LoadedPlanPath || target.PlanId != admission.ProgramId
                || target.Artifacts != LoadedProgramArtifactIdentity || target.UseMockVisa != (_catalog.Simulation is not null)
                || !string.Equals(target.SimulationDigest, NativeGpibSimulationDigest, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException(StationIdentityTarget.Changed);
            }
            var resources = InstrumentSlotCollector.Collect(plan, enabledSerialOnly: true, out _)
                .Where(item => string.Equals(item.Name, target.SlotName, StringComparison.OrdinalIgnoreCase)).ToArray();
            if (resources is not [RegisteredInstrument instrument] || instrument.Name != target.SlotName
                || _slots.Count(slot => slot.ResourceName == target.Route.Address) != 1)
            {
                throw new InvalidOperationException("Select one unambiguous registered instrument slot.");
            }
            var station = transport.CreateContext(target.PlanId, _stationSlotAddresses);
            var binding = station.ResolvePortable(target.PlanId, target.SlotName, instrument.Binding);
            if (binding is null || binding.Address != target.Route.Address || transport.Capabilities(binding.Address) is not { } capabilities
                || DeviceDriverCatalog.TransportOperations(binding, capabilities)?.Contains("QueryIdentity", StringComparer.Ordinal) != true)
            {
                throw new InvalidOperationException("The configured driver and route do not support identity queries for this slot.");
            }
            return (instrument, binding);
        }

        var started = _clock.UtcNow;
        var (resource, configured) = Resolve();
        var owner = resource.CreateRunOwner(configured);
        using var simulation = BeginNativeSimulation();
        await using var nativeStop = transport.BeginStopAttempt();
        var final = admission.ValidateBeforeExecution(plan, _settings, _dutIdentity,
            PlanExecutionAdmission.RequiresPhysicalAdmission(_settings) ? _machinePolicy() : null,
            _planGeneration, _stationGeneration, PlanExecutionAdmission.SelectionDigest(plan));
        ConsumeRunPermit(final, runId, selection, permit);
        var previousConnector = RegisteredDevices.Connector;
        var previousResolver = RegisteredDevices.BindingResolver;
        var previousToken = BrokerDeviceConnector.RunCancellation;
        string raw;
        try
        {
            RegisteredDevices.Connector = transport.IdentityConnector;
            RegisteredDevices.BindingResolver = _ => configured;
            BrokerDeviceConnector.RunCancellation = stop;
            stop.ThrowIfCancellationRequested();
            owner.Open();
            try
            {
                stop.ThrowIfCancellationRequested();
                if (owner.Execute(new QueryIdentityRequest(), stop).Reply is not CatalogReply.Identity identity
                    || string.IsNullOrWhiteSpace(identity.Value.Model))
                {
                    throw new InvalidOperationException("The configured driver returned no instrument model.");
                }
                raw = string.Join(",", identity.Value.Manufacturer, identity.Value.Model, identity.Value.Serial, identity.Value.Revision);
            }
            finally { owner.Close(); }
        }
        finally
        {
            BrokerDeviceConnector.RunCancellation = previousToken;
            RegisteredDevices.BindingResolver = previousResolver;
            RegisteredDevices.Connector = previousConnector;
        }
        stop.ThrowIfCancellationRequested();
        if (Resolve() != (resource, configured)) throw new InvalidOperationException(StationIdentityTarget.Changed);
        return CompleteNativeSimulation(new OpenTapRunSummary
        {
            RunId = runId,
            PlanName = LoadedPlanName ?? target.PlanId,
            Result = RunResult.Passed,
            StartedAt = started,
            CompletedAt = _clock.UtcNow,
            Verdict = "Pass",
            StationIdentity = new(target, raw),
        });
    }
}
