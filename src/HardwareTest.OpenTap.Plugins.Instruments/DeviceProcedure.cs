using HardwareTest.Core.Hardware;
using InstrumentComponents.Drivers;
using InstrumentComponents.Drivers.Catalog;
using InstrumentComponents.Runtime;
using InstrumentComponents.Workflows;

namespace HardwareTest.OpenTap.Plugins.Instruments;

/// <summary>Product-level ownership of several registered devices. This is a logical host lease,
/// not an electrical interlock or a board mutex. Device execution remains synchronous and bounded.</summary>
public sealed class DeviceProcedure : IDisposable
{
    private readonly Entry[] _entries;
    private readonly WorkflowOptions _options;
    private int _busy, _disposed;
    private readonly CancellationToken _reservationStop;
    private sealed class Entry(RegisteredInstrument resource, RegisteredInstrument.ProcedurePin pin,
        IReadOnlyList<CatalogOperation> required, DeviceReservation reservation)
    {
        internal RegisteredInstrument Resource { get; } = resource;
        internal RegisteredInstrument.ProcedurePin Pin { get; } = pin;
        internal IReadOnlyList<CatalogOperation> Required { get; } = required;
        internal DeviceReservation Reservation { get; set; } = reservation;
        internal Guid ReservationId { get; set; } = Guid.NewGuid();
        internal bool Detached { get; set; }
        internal List<DispatchReceipt> Retired { get; } = [];
    }
    private DeviceProcedure(Entry[] entries, WorkflowOptions options, CancellationToken stop)
    { _entries = entries; _options = options; _reservationStop = stop; }

    /// <summary>Pin every host resource, then reserve in immutable client-ID order. Failure rolls back
    /// untouched logical reservations without sending commands. All resources must already be open.</summary>
    public static DeviceProcedure Reserve(IEnumerable<DeviceProcedureParticipant> participants, WorkflowOptions options,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(participants); ArgumentNullException.ThrowIfNull(options);
        var entrySample = options.Clock.Now;
        var origin = options.ForwardOrigin ?? entrySample;
        if (entrySample < TimeSpan.Zero || origin < TimeSpan.Zero || origin > entrySample)
            throw new WorkflowException(WorkflowErrorCode.InvalidPlan, "Forward origin must be nonnegative and no later than procedure entry.");
        if (entrySample - origin >= options.Timeout)
            throw new WorkflowException(WorkflowErrorCode.Deadline, "Procedure forward deadline expired before participant preflight.");
        options = options.WithForwardOrigin(origin);
        var input = participants.Take(17).ToArray();
        if (input.Length is < 1 or > 16 || input.Any(item => item is null || item.Resource is null)
            || input.Select(item => item.Resource).Distinct(ReferenceEqualityComparer.Instance).Count() != input.Length)
        {
            throw new ArgumentException("Declare 1..16 distinct opened resources.", nameof(participants));
        }

        var pins = new List<(DeviceProcedureParticipant Participant, RegisteredInstrument.ProcedurePin Pin)>();
        var entries = new List<Entry>();
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            foreach (var item in input) pins.Add((item, item.Resource.PinForProcedure()));
            if (pins.Select(item => HostBusOwnership.CanonicalEndpoint(item.Pin.Client.Binding.Endpoint.Address)).Distinct(StringComparer.Ordinal).Count() != pins.Count)
                throw new ArgumentException("A procedure needs distinct physical endpoints; fold multifunction use into one participant.", nameof(participants));
            // Every endpoint and eligibility check uses the already pinned actual generation.
            // No foreign resolver/transport Open participates in these metadata checks.
            foreach (var (participant, pin) in pins)
            {
                if (participant.MockAddressesOnly && !HostBusOwnership.ResolveOpenAddress(pin.Client.Binding.Endpoint.Address).StartsWith("MOCK::", StringComparison.Ordinal))
                    throw new ArgumentException("This participant requires an explicitly declared MOCK endpoint.", nameof(participants));
                var requirements = new WorkflowRequirements(ExecutionMode.Sync, participant.RequiredOperations, channels: participant.RequiredChannels);
                var facts = new EndpointFacts(availableChannels: DeviceDriverCatalog.ConfirmedChannelInventory(pin.Binding));
                var envelope = DeviceDriverCatalog.Inspect(pin.Binding, requirements, facts);
                var opened = requirements.EvaluateOpened(pin.Client, facts);
                if (envelope.HasKnownFailure || opened.HasKnownFailure || opened.HasUnknown)
                {
                    throw new InvalidOperationException("Pinned participant " + pin.Client.Binding.DriverId + " lacks eligible opened requirements: "
                        + string.Join(", ", opened.Findings.Where(finding => finding.Envelope == EnvelopeEligibility.Ineligible || finding.Availability is RequirementAvailability.Unknown or RequirementAvailability.Unavailable).Select(finding => finding.Requirement)));
                }

                foreach (var request in participant.RequestsToValidate) DeviceDriverCatalog.ValidateRequest(pin.Binding, request);
            }
            foreach (var (participant, pin) in pins.OrderBy(item => item.Pin.Client.Binding.ClientId))
            {
                cancellationToken.ThrowIfCancellationRequested();
                var reservation = pin.Client.Reserve(participant.RequiredOperations, options, cancellationToken);
                entries.Add(new(participant.Resource, pin, participant.RequiredOperations, reservation));
            }
            return new([.. entries], options, cancellationToken);
        }
        catch
        {
            foreach (var entry in entries.AsEnumerable().Reverse()) entry.Reservation.Dispose();
            foreach (var (Participant, Pin) in pins.AsEnumerable().Reverse()) Pin.Dispose();
            throw;
        }
    }
    private void Enter()
    {
        if (Interlocked.CompareExchange(ref _busy, 1, 0) != 0)
            throw new InvalidOperationException("The procedure is active; no overlapping call, reentrant callback, or early disposal was admitted.");
        if (Volatile.Read(ref _disposed) != 0) { Volatile.Write(ref _busy, 0); throw new ObjectDisposedException(nameof(DeviceProcedure)); }
    }
    private void Leave() => Volatile.Write(ref _busy, 0);
    private Entry Find(RegisteredInstrument resource) => _entries.SingleOrDefault(item => ReferenceEquals(item.Resource, resource))
        ?? throw new ArgumentException("The resource is not a participant in this procedure.", nameof(resource));
    private void CheckForwardOwnership()
    {
        foreach (var entry in _entries)
        {
            var snapshot = entry.Reservation.Snapshot;
            if (snapshot.Binding.ClientId != entry.Pin.Client.Binding.ClientId || snapshot.Health != ClientHealth.Reserved
                || snapshot.CallActive || snapshot.Backend != BackendOwnership.None)
            {
                throw new InvalidOperationException("A participant no longer has an eligible healthy forward reservation.");
            }
        }
    }
    /// <summary>One typed request against an owned participant. Host Close cannot revoke a pinned participant;
    /// competing registered-device calls remain fenced by each private core reservation.</summary>
    public CatalogReply Invoke(RegisteredInstrument resource, CatalogRequest request, CancellationToken cancellationToken = default)
    {
        Enter();
        try
        {
            CheckForwardOwnership();
            var entry = Find(resource);
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _reservationStop);
            return resource.ExecuteTracked(request, resource.Name, entry.ReservationId, linked.Token, out _,
                (_, token) => entry.Reservation.Invoke(request, token), reply => reply, _options);
        }
        finally { Leave(); }
    }

    /// <summary>Retire only the faulted participant. The replacement reservation inherits
    /// the original cancellation, declared operations and forward deadline.</summary>
    public void RecoverSession(RegisteredInstrument resource, Exception failure, CancellationToken cancellationToken = default)
    {
        Enter();
        DeviceReservation? pending = null;
        try
        {
            var entry = Find(resource);
            var replacementId = Guid.NewGuid();
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _reservationStop);
            resource.Recover(failure, entry.ReservationId, (token, retired) =>
            {
                // The SDK retirement API has no forward budget. Check the same
                // origin after the pause gate, before admitting any clear.
                var elapsed = _options.Clock.Now - _options.ForwardOrigin!.Value;
                if (elapsed < TimeSpan.Zero)
                    throw new WorkflowException(WorkflowErrorCode.InvalidPlan, "Procedure clock precedes its forward origin.");
                if (elapsed >= _options.Timeout)
                    throw new WorkflowException(WorkflowErrorCode.Deadline, "Procedure deadline expired before addressed recovery.");
                token.ThrowIfCancellationRequested();
                try { entry.Reservation.RetireOwnedState(addressedDeviceClearAuthorized: true, token); }
                finally
                {
                    // The SDK may have completed retirement before reporting a
                    // late cancellation. An idle pinned client has no live owner.
                    entry.Detached = entry.Pin.Client.Snapshot.Health == ClientHealth.Idle;
                    if (entry.Detached) retired();
                }
                // Successful retirement invalidated this owner and every sub-owner.
                entry.Reservation.Dispose();
                token.ThrowIfCancellationRequested();
                pending = entry.Pin.Client.Reserve(entry.Required, _options, _reservationStop);
                token.ThrowIfCancellationRequested();
                return replacementId;
            }, linked.Token, _options);
            // Publish only after the registered owner and journal have both
            // accepted recovery. A late failure must leave no forward authority.
            lock (entry)
            {
                entry.Retired.AddRange(entry.Reservation.Dispatches);
                entry.Reservation = pending ?? throw new InvalidOperationException("Recovery did not replace the reservation.");
                entry.ReservationId = replacementId;
                entry.Detached = false;
                pending = null;
            }
        }
        finally
        {
            try { pending?.Dispose(); }
            finally { Leave(); }
        }
    }
    /// <summary>Delay with the logical reservation held, without a provider transaction or board lease.</summary>
    public void Delay(RegisteredInstrument resource, TimeSpan delay, CancellationToken cancellationToken = default)
    { Enter(); try { CheckForwardOwnership(); Find(resource).Reservation.Delay(delay, cancellationToken); } finally { Leave(); } }
    public BindingContext Binding(RegisteredInstrument resource) => Find(resource).Pin.Client.Binding;
    public IReadOnlyList<DispatchReceipt> Dispatches(RegisteredInstrument resource)
    {
        var entry = Find(resource);
        lock (entry) return [.. entry.Retired, .. entry.Reservation.Dispatches];
    }
    /// <summary>Finite safe cleanup uses the core runner's fresh budget, live transitive claims and independent healthy actions.
    /// It cannot bypass the station broker's outer run cancellation authority.</summary>
    public IReadOnlyList<CleanupOutcome> Cleanup(CleanupPlan plan, CancellationToken cancellationToken = default)
    {
        Enter();
        try
        {
            foreach (var entry in _entries) entry.Resource.InterruptRetry();
            var outcomes = CleanupCurrentOwners(plan, cancellationToken);
            foreach (var outcome in outcomes.Where(item => !item.Succeeded))
                RegisteredDevices.ReportFailure("Procedure cleanup / " + outcome.Step,
                    outcome.Failure ?? new InvalidOperationException(outcome.SkipReason ?? outcome.Disposition.ToString()),
                    _entries.Single(entry => entry.Pin.Client.Binding.ClientId == outcome.TargetBinding?.ClientId).Pin.Journal);
            return outcomes;
        }
        catch (Exception error)
        {
            RegisteredDevices.ReportFailure("Procedure cleanup", error, _entries[0].Pin.Journal);
            throw;
        }
        finally { Leave(); }
    }
    private IReadOnlyList<CleanupOutcome> CleanupCurrentOwners(CleanupPlan plan, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(plan);
        var participants = _entries.Where(entry => !entry.Detached).Select(entry => CleanupParticipant.From(entry.Reservation));
        if (!_entries.Any(entry => entry.Detached)) return CleanupRunner.Run(plan, participants, _options, token);

        // The SDK claims all participants up front. A structurally stale owner
        // would prevent even independent source-off actions from running.
        var entries = _entries.ToDictionary(entry => entry.Pin.Client.Binding.ClientId);
        var outcomes = new Dictionary<string, CleanupOutcome>(StringComparer.Ordinal);
        var live = new List<CleanupStep>();
        foreach (var step in plan.Steps)
        {
            // Preserve whole-plan validation, even for actions excluded below.
            if (!entries.TryGetValue(step.ClientId, out var entry) || !entry.Required.Contains(CleanupOperation(step.Action)))
                throw new WorkflowException(WorkflowErrorCode.InvalidPlan, "Cleanup target or operation was not declared in its reservation.");
            if (entry.Detached)
                outcomes.Add(step.Id, new(step.Id, false, false, "Reservation retired without replacement.", null,
                    CleanupDisposition.Unknown, TargetBinding: entry.Pin.Client.Binding));
            else if (step.RequiresSucceeded.Any(outcomes.ContainsKey))
                outcomes.Add(step.Id, new(step.Id, false, false, "A prerequisite has no live cleanup authority.", null,
                    CleanupDisposition.SkippedUnsafe, TargetBinding: entry.Pin.Client.Binding));
            else live.Add(step);
        }

        // One SDK run retains its shared budget and transitive authority checks.
        foreach (var outcome in CleanupRunner.Run(new CleanupPlan(live), participants, _options, token))
            outcomes.Add(outcome.Step, outcome);
        return Array.AsReadOnly(plan.Steps.Select(step => outcomes[step.Id]).ToArray());
    }

    private static CatalogOperation CleanupOperation(CleanupAction action) => action switch
    {
        CleanupAction.DisableDcOutput => CatalogOperation.DcPowerSupplyOutputEnable,
        CleanupAction.VerifyDcOutputOff => CatalogOperation.DcPowerSupplyOutputStateQuery,
        CleanupAction.DisableRfOutput => CatalogOperation.RfSignalGeneratorOutputEnable,
        CleanupAction.VerifyRfOutputOff => CatalogOperation.RfSignalGeneratorOutputStateQuery,
        CleanupAction.DisableFunctionOutput => CatalogOperation.FunctionGeneratorOutputEnable,
        CleanupAction.OpenChannels => CatalogOperation.SwitchOpenChannels,
        CleanupAction.VerifyChannelOpen => CatalogOperation.SwitchChannelIsClosed,
        _ => throw new WorkflowException(WorkflowErrorCode.InvalidPlan, "Unrecognized cleanup operation.")
    };

    public void Complete()
    {
        Enter();
        try { CheckForwardOwnership(); foreach (var entry in _entries) entry.Reservation.Complete(); }
        finally { Leave(); }
    }
    /// <summary>No protocol cleanup is implied. A concurrent active caller retains every reservation and host pin.</summary>
    public void Dispose()
    {
        if (Interlocked.CompareExchange(ref _busy, 1, 0) != 0)
            throw new InvalidOperationException("The procedure is active; retry disposal after the actual call finishes.");
        try
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
            try { foreach (var entry in _entries.Reverse()) entry.Reservation.Dispose(); }
            finally { foreach (var entry in _entries.Reverse()) entry.Pin.Dispose(); }
        }
        finally { Leave(); }
    }
}

public sealed class DeviceProcedureParticipant
{
    public RegisteredInstrument Resource { get; }
    public IReadOnlyList<CatalogOperation> RequiredOperations { get; }
    public IReadOnlyList<uint> RequiredChannels { get; }
    public IReadOnlyList<CatalogRequest> RequestsToValidate { get; }
    public bool MockAddressesOnly { get; }
    public DeviceProcedureParticipant(RegisteredInstrument resource, IEnumerable<CatalogOperation> requiredOperations,
        IEnumerable<uint>? requiredChannels = null, IEnumerable<CatalogRequest>? requestsToValidate = null, bool mockAddressesOnly = false)
    {
        ArgumentNullException.ThrowIfNull(resource); ArgumentNullException.ThrowIfNull(requiredOperations);
        var copy = requiredOperations.Take(CatalogLifecycles.KnownOperations.Count + 1).ToArray();
        if (copy.Length > CatalogLifecycles.KnownOperations.Count || copy.Any(operation => !Enum.IsDefined(operation))
            || copy.Distinct().Count() != copy.Length || copy.Any(operation => CatalogLifecycles.Role(operation) is not (CatalogLifecycleRole.Atomic or CatalogLifecycleRole.Configuration)))
        {
            throw new ArgumentException("Declare bounded unique atomic/configuration operations; session-managed lifecycles use the owning composite APIs.", nameof(requiredOperations));
        }

        var channels = (requiredChannels ?? []).Take(1025).ToArray();
        var requests = (requestsToValidate ?? []).Take(257).ToArray();
        if (channels.Length > 1024 || channels.Any(channel => channel == 0) || channels.Distinct().Count() != channels.Length
            || requests.Length > 256 || requests.Any(request => request is null || !copy.Contains(request.Operation)))
        {
            throw new ArgumentException("Declare bounded unique positive channels and at most256 requests from the declared operations.");
        }

        foreach (var request in requests) request.Validate();
        Resource = resource; RequiredOperations = Array.AsReadOnly(copy); RequiredChannels = Array.AsReadOnly(channels);
        RequestsToValidate = Array.AsReadOnly(requests); MockAddressesOnly = mockAddressesOnly;
    }
}
