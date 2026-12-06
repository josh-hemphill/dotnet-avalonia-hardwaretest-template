using System.Diagnostics;
using HardwareTest.OpenTap.Plugins.Instruments;
using InstrumentComponents.Analysis;
using InstrumentComponents.Drivers;
using InstrumentComponents.Drivers.Catalog;
using InstrumentComponents.Runtime;
using InstrumentComponents.Workflows;

namespace HardwareTest.Examples.AdvancedProcedure;

/// <summary>Explicit product topology and limits, separate from instrument protocols.
/// Route acknowledgments are command-state evidence, never electrical isolation.</summary>
public sealed class StationPilotPlan
{
    public uint SourceChannel { get; }
    public IReadOnlyList<uint> OldChannels { get; }
    public IReadOnlyList<uint> NewChannels { get; }
    public double Volts { get; }
    public double CurrentLimitAmperes { get; }
    public int ObservationCount { get; }
    public TimeSpan Settle { get; }
    public TimeSpan ObservationDelay { get; }
    public WorkflowOptions Options { get; }
    public bool MockAddressesOnly { get; }
    public StationPilotPlan(uint sourceChannel, IEnumerable<uint> oldChannels, IEnumerable<uint> newChannels,
        double volts, double currentLimitAmperes, double maximumAuthorizedVolts, double maximumAuthorizedAmperes,
        int observationCount, TimeSpan settle, TimeSpan observationDelay, WorkflowOptions options,
        bool hostAuthorized, bool mockAddressesOnly = true)
    {
        ArgumentNullException.ThrowIfNull(oldChannels); ArgumentNullException.ThrowIfNull(newChannels); ArgumentNullException.ThrowIfNull(options);
        if (!hostAuthorized) throw new ArgumentException("Explicit host authorization of source limits and route topology is required.");
        var old = oldChannels.Take(33).ToArray(); var selected = newChannels.Take(33).ToArray();
        if (sourceChannel == 0 || old.Length + selected.Length is < 1 or > 32 || selected.Length == 0
            || old.Concat(selected).Any(channel => channel == 0) || old.Concat(selected).Distinct().Count() != old.Length + selected.Length
            || !double.IsFinite(volts) || volts < 0 || !double.IsFinite(currentLimitAmperes) || currentLimitAmperes <= 0
            || !double.IsFinite(maximumAuthorizedVolts) || maximumAuthorizedVolts <= 0 || volts > maximumAuthorizedVolts
            || !double.IsFinite(maximumAuthorizedAmperes) || maximumAuthorizedAmperes <= 0 || currentLimitAmperes > maximumAuthorizedAmperes
            || observationCount is < 1 or > 128 || settle < TimeSpan.Zero || settle > TimeSpan.FromSeconds(10)
            || observationDelay < TimeSpan.Zero || observationDelay > TimeSpan.FromSeconds(10))
        {
            throw new ArgumentException("Use distinct approved old/new channels (32 total), bounded source limits, 1..128 observations, and delays in [0,10s].");
        }
        // Validate every finite command before acquiring any reservation or sending source-off.
        new DcPowerSupplySetVoltageRequest(sourceChannel, volts).Validate();
        new DcPowerSupplySetCurrentLimitRequest(sourceChannel, currentLimitAmperes).Validate();
        SourceChannel = sourceChannel; OldChannels = Array.AsReadOnly(old); NewChannels = Array.AsReadOnly(selected);
        Volts = volts; CurrentLimitAmperes = currentLimitAmperes; ObservationCount = observationCount;
        Settle = settle; ObservationDelay = observationDelay; Options = options; MockAddressesOnly = mockAddressesOnly;
    }
}

public sealed record StationTransition(int Sequence, string Phase, BindingContext Binding, CatalogOperation? Operation,
    TimeSpan HostStart, TimeSpan HostEnd, bool Accepted, DispatchReceipt? Dispatch, Exception? Failure);
public sealed record StationObservation(Quantity Value, TimeSpan HostStart, TimeSpan HostEnd);
public sealed record StationPilotReport(string EvidenceBasis, IReadOnlyList<StationTransition> Transitions,
    IReadOnlyList<StationObservation> Observations, StatisticsSummary? Statistics,
    Exception? PrimaryFailure, IReadOnlyList<CleanupOutcome> Cleanup, Exception? CleanupFailure)
{
    public StatisticsSummary RequireSuccess() => Succeeded ? Statistics! : throw new InvalidOperationException("Station procedure is incomplete or cleanup is unresolved; inspect primary and cleanup diagnostics.", PrimaryFailure ?? CleanupFailure);
    public bool Succeeded => PrimaryFailure is null && CleanupFailure is null && Statistics is not null && Cleanup.All(outcome => outcome.Succeeded);
}

/// <summary>Finite application example using typed requests and optional pure calculations.
/// It owns the procedure wrapper privately for the entire proof-to-enable sequence.</summary>
public static class OwnedStationPilot
{
    public static StationPilotReport Run(RegisteredInstrument source, RegisteredInstrument router,
        RegisteredInstrument dmm, StationPilotPlan plan, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(source); ArgumentNullException.ThrowIfNull(router); ArgumentNullException.ThrowIfNull(dmm); ArgumentNullException.ThrowIfNull(plan);
        var entrySample = plan.Options.Clock.Now;
        var budgetOrigin = plan.Options.ForwardOrigin ?? entrySample; var budgetLast = entrySample;
        if (entrySample < TimeSpan.Zero || budgetOrigin < TimeSpan.Zero || budgetOrigin > entrySample)
            throw new ArgumentException("Workflow clock must be nonnegative and a supplied forward origin must not be in the future.");
        var forwardOptions = plan.Options.WithForwardOrigin(budgetOrigin);
        void CheckBudget()
        {
            cancellationToken.ThrowIfCancellationRequested();
            var now = plan.Options.Clock.Now;
            if (now < budgetLast) throw new WorkflowException(WorkflowErrorCode.InvalidPlan, "Workflow clock regressed.");
            budgetLast = now;
            if (now - budgetOrigin >= plan.Options.Timeout) throw new TimeoutException("Station measurement/publication budget elapsed.");
        }
        RegisteredInstrument[] resources = [source, router, dmm];
        if (resources.Distinct(ReferenceEqualityComparer.Instance).Count() != 3) throw new ArgumentException("Use three distinct source, switch and DMM resources.");
        CatalogOperation[] sourceOperations = [CatalogOperation.DcPowerSupplyOutputEnable, CatalogOperation.DcPowerSupplyOutputStateQuery,
            CatalogOperation.DcPowerSupplySetVoltage, CatalogOperation.DcPowerSupplySetCurrentLimit];
        CatalogOperation[] routeOperations = [CatalogOperation.SwitchOpenChannels, CatalogOperation.SwitchCloseChannels, CatalogOperation.SwitchChannelIsClosed];
        CatalogOperation[] dmmOperations = [CatalogOperation.DmmMeasureVoltageDc];
        // The wrapper pins ALL actual generations before checking endpoint policy,
        // descriptor/actual capabilities, known inventory and every configured request.
        var routeChannels = plan.OldChannels.Concat(plan.NewChannels).ToArray();
        using var procedure = DeviceProcedure.Reserve([
            new(source, sourceOperations, [plan.SourceChannel], [new DcPowerSupplySetVoltageRequest(plan.SourceChannel, plan.Volts),
                new DcPowerSupplySetCurrentLimitRequest(plan.SourceChannel, plan.CurrentLimitAmperes), new DcPowerSupplyOutputEnableRequest(plan.SourceChannel, false),
                new DcPowerSupplyOutputStateQueryRequest(plan.SourceChannel)], plan.MockAddressesOnly),
            new(router, routeOperations, routeChannels, routeChannels.Select(channel => (CatalogRequest)new SwitchChannelIsClosedRequest(channel)), plan.MockAddressesOnly),
            new(dmm, dmmOperations, requestsToValidate: [new DmmMeasureVoltageDcRequest(null)], mockAddressesOnly: plan.MockAddressesOnly)
        ], forwardOptions, cancellationToken);
        var transitions = new List<StationTransition>(); var observations = new List<StationObservation>();
        var origin = Stopwatch.GetTimestamp(); Exception? primary = null; Exception? cleanupFailure = null; StatisticsSummary? statistics = null;
        IReadOnlyList<CleanupOutcome> cleanup = [];
        TimeSpan Now()
        {
            return Stopwatch.GetElapsedTime(origin);
        }

        CatalogReply Call(string phase, RegisteredInstrument target, CatalogRequest request, bool? requiredState = null)
        {
            var start = Now(); int cursor = procedure.Dispatches(target).Count; Exception? failure = null;
            try
            {
                CheckBudget();
                var reply = procedure.Invoke(target, request, cancellationToken);
                CheckBudget();
                if (requiredState is { } expected && reply.IntoBoolean() != expected)
                    throw new InvalidOperationException(phase + " readback contradicted the required command state; the next transition is refused.");
                return reply;
            }
            catch (Exception error) { failure = error; throw; }
            finally
            {
                var dispatches = procedure.Dispatches(target);
                transitions.Add(new(transitions.Count, phase, procedure.Binding(target), request.Operation,
                    start, Now(), failure is null, dispatches.Count > cursor ? dispatches[^1] : null, failure));
            }
        }
        void Delay(string phase, TimeSpan duration)
        {
            var start = Now(); Exception? failure = null;
            try { CheckBudget(); procedure.Delay(dmm, duration, cancellationToken); CheckBudget(); }
            catch (Exception error) { failure = error; throw; }
            finally { transitions.Add(new(transitions.Count, phase, procedure.Binding(dmm), null, start, Now(), failure is null, null, failure)); }
        }
        void RequireOpen(uint channel)
        { _ = Call("verify-old-open", router, new SwitchChannelIsClosedRequest(channel), requiredState: false).IntoBoolean(); }
        try
        {
            Call("source-off", source, new DcPowerSupplyOutputEnableRequest(plan.SourceChannel, false)).IntoUnit();
            _ = Call("verify-source-off", source, new DcPowerSupplyOutputStateQueryRequest(plan.SourceChannel), requiredState: false).IntoBoolean();
            if (plan.OldChannels.Count != 0)
            {
                Call("open-old", router, new SwitchOpenChannelsRequest(new ChannelSelection(plan.OldChannels))).IntoUnit();
                foreach (var channel in plan.OldChannels) RequireOpen(channel);
            }
            Call("close-new", router, new SwitchCloseChannelsRequest(new ChannelSelection(plan.NewChannels))).IntoUnit();
            foreach (var channel in plan.NewChannels)
                _ = Call("verify-new-closed", router, new SwitchChannelIsClosedRequest(channel), requiredState: true).IntoBoolean();
            _ = Call("verify-source-off-before-program", source, new DcPowerSupplyOutputStateQueryRequest(plan.SourceChannel), requiredState: false).IntoBoolean();
            foreach (var channel in plan.OldChannels)
                _ = Call("verify-old-open-before-program", router, new SwitchChannelIsClosedRequest(channel), requiredState: false).IntoBoolean();
            foreach (var channel in plan.NewChannels)
                _ = Call("verify-new-closed-before-program", router, new SwitchChannelIsClosedRequest(channel), requiredState: true).IntoBoolean();
            Call("program-voltage", source, new DcPowerSupplySetVoltageRequest(plan.SourceChannel, plan.Volts)).IntoUnit();
            Call("program-current-limit", source, new DcPowerSupplySetCurrentLimitRequest(plan.SourceChannel, plan.CurrentLimitAmperes)).IntoUnit();
            // Programming can reveal a changed instrument state. Reconfirm all gates
            // immediately before enable while exclusive custody and pins are retained.
            _ = Call("verify-source-off-before-enable", source, new DcPowerSupplyOutputStateQueryRequest(plan.SourceChannel), requiredState: false).IntoBoolean();
            foreach (var channel in plan.OldChannels)
                _ = Call("verify-old-open-before-enable", router, new SwitchChannelIsClosedRequest(channel), requiredState: false).IntoBoolean();
            foreach (var channel in plan.NewChannels)
                _ = Call("verify-new-closed-before-enable", router, new SwitchChannelIsClosedRequest(channel), requiredState: true).IntoBoolean();
            Call("source-enable", source, new DcPowerSupplyOutputEnableRequest(plan.SourceChannel, true)).IntoUnit();
            Delay("settle", plan.Settle);
            for (int index = 0; index < plan.ObservationCount; index++)
            {
                var start = Now(); var value = Call("observe-dmm", dmm, new DmmMeasureVoltageDcRequest(null)).IntoQuantity();
                observations.Add(new(value, start, Now()));
                if (index + 1 < plan.ObservationCount) Delay("observation-delay", plan.ObservationDelay);
            }
            statistics = Calculations.Summarize(observations.Select(observation => observation.Value), Unit.Volt, MissingPolicy.Reject);
        }
        catch (Exception error) { primary = error; }
        finally
        {
            try
            {
                var sourceId = procedure.Binding(source).ClientId; var routeId = procedure.Binding(router).ClientId;
                var channels = plan.OldChannels.Concat(plan.NewChannels).ToArray();
                var steps = new List<CleanupStep>
                {
                    new("source-off", sourceId, new CleanupAction.DisableDcOutput(plan.SourceChannel), true),
                    new("source-off-confirmed", sourceId, new CleanupAction.VerifyDcOutputOff(plan.SourceChannel), true, ["source-off"]),
                    new("routes-open", routeId, new CleanupAction.OpenChannels(new ChannelSelection(channels)), true, ["source-off-confirmed"]),
                };
                steps.AddRange(channels.Select(channel => new CleanupStep("route-open-" + channel.ToString(System.Globalization.CultureInfo.InvariantCulture),
                    routeId, new CleanupAction.VerifyChannelOpen(channel), true, ["routes-open"])));
                // Fresh helper cleanup budget; the station's outer cancellation authority still applies.
                cleanup = procedure.Cleanup(new CleanupPlan(steps));
                if (primary is null && cleanup.All(outcome => outcome.Succeeded)) procedure.Complete();
            }
            catch (Exception error) { cleanupFailure = error; }
        }
        // Fresh cleanup does not extend the original whole-procedure publication budget.
        if (primary is null)
        {
            try { CheckBudget(); }
            catch (Exception error) { primary = error; statistics = null; }
        }
        return new(plan.MockAddressesOnly ? "MockAddressDeclaredCommandState" : "HostCommandStateOnly",
            Array.AsReadOnly(transitions.ToArray()), Array.AsReadOnly(observations.ToArray()), statistics, primary, cleanup, cleanupFailure);
    }
}
