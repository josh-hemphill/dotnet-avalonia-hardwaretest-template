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

        // The open can fail after the provider created a session that it could not release.
        // The host reports that with its own exception. The connector, the driver registry
        // and the instrument each put both failures into an AggregateException.
        static bool Unreleased(Exception? error)
        {
            return error is ResourceSetupException or AggregateException
                || (error is not null && Unreleased(error.InnerException));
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
        var raw = "";
        Exception? failure = null;
        var opening = true;
        try
        {
            RegisteredDevices.Connector = transport.IdentityConnector;
            RegisteredDevices.BindingResolver = _ => configured;
            BrokerDeviceConnector.RunCancellation = stop;
            try
            {
                // Check here, not earlier. A stop before the open must also end with a summary,
                // or the application could not ask the station for its terminal feedback.
                stop.ThrowIfCancellationRequested();
                owner.Open();
                opening = false;
                stop.ThrowIfCancellationRequested();
                if (owner.Execute(new QueryIdentityRequest(), stop).Reply is not CatalogReply.Identity identity
                    || string.IsNullOrWhiteSpace(identity.Value.Model))
                {
                    throw new InvalidOperationException("The configured driver returned no instrument model.");
                }
                raw = string.Join(",", identity.Value.Manufacturer, identity.Value.Model, identity.Value.Serial, identity.Value.Revision);
            }
            // A silent or different instrument, or Stop, ends this query like a failed run.
            // The application still asks the station for its own terminal feedback. An
            // unresolved close throws, which leaves physical reuse latched unavailable.
            catch (Exception error)
            {
                failure = error;
                if (opening && Unreleased(error)) throw;
            }
            finally
            {
                try { owner.Close(); }
                catch (Exception closeError) when (failure is not null)
                {
                    throw new AggregateException("Instrument identity query and session close both failed.", failure, closeError);
                }
            }
        }
        finally
        {
            BrokerDeviceConnector.RunCancellation = previousToken;
            RegisteredDevices.BindingResolver = previousResolver;
            RegisteredDevices.Connector = previousConnector;
        }
        if (failure is null && !stop.IsCancellationRequested)
        {
            // The connection is closed, so a program or station that changed only refuses the reply.
            try
            {
                if (Resolve() != (resource, configured)) failure = new InvalidOperationException(StationIdentityTarget.Changed);
            }
            catch (Exception error) { failure = error; }
        }
        var stopped = stop.IsCancellationRequested;
        var completed = !stopped && failure is null;
        return CompleteNativeSimulation(new OpenTapRunSummary
        {
            RunId = runId,
            PlanName = LoadedPlanName ?? target.PlanId,
            Result = completed ? RunResult.Passed : stopped ? RunResult.Cancelled : RunResult.Error,
            StartedAt = started,
            CompletedAt = _clock.UtcNow,
            Verdict = completed ? "Pass" : stopped ? "Aborted" : "Error",
            ErrorMessage = completed ? null : stopped ? "The identity query was stopped." : failure!.Message,
            StationIdentity = completed ? new(target, raw) : null,
        });
    }
}
