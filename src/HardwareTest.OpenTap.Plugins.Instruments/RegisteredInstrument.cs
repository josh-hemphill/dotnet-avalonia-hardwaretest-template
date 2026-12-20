using System.Collections.Frozen;
using System.ComponentModel;
using System.Xml.Serialization;
using HardwareTest.Core.Hardware;
using HardwareTest.Core.Runs;
using InstrumentComponents.Drivers;
using InstrumentComponents.Drivers.Catalog;
using InstrumentComponents.OpenTap;
using InstrumentComponents.Runtime;
using InstrumentComponents.Scpi;
using InstrumentComponents.Workflows;
using OpenTap;

namespace HardwareTest.OpenTap.Plugins.Instruments;

/// Session-local host connector. Metadata and constructors do not initialize transport.
public interface IRegisteredDeviceStep { RegisteredInstrument Instrument { get; set; } }
/// <summary>Passive configured-step validation. It does not open or dispatch a device.</summary>
public interface IRegisteredDeviceValidationStep : IRegisteredDeviceStep
{
    string? ValidationIssue(DeviceBinding? configuredBinding = null, bool allowUnresolvedConfiguration = false);
}
/// <summary>Authoring metadata for an ordinary registered operation without loading publication types.</summary>
public interface IRegisteredDeviceTransportStep : IRegisteredDeviceValidationStep
{
    IReadOnlyList<string> RequiredOperations { get; }
    /// <summary>A trusted upper bound for ordinary logical driver dispatches, or null when execution must be refused.</summary>
    int? MaximumHardwareOperations => null;
    string? ConfiguredTransportIssue(MessageCapabilities? capabilities, bool managedTextKnown = false, DeviceBinding? configuredBinding = null);
}
public interface IRegisteredDeviceOperationStep : IRegisteredDeviceTransportStep
{
    string Operation { get; }
}

public enum DeviceExecutionPolicy { LegacySeparateCalls, OwnedWorkflows }

/// <summary>Report and host presentation captured from one private opened generation.</summary>
public sealed class RegisteredCapture<T>
{
    public WorkflowReport<T> Report { get; }
    public OpenTapDevicePresentation Presentation { get; }
    internal RegisteredCapture(WorkflowReport<T> report, OpenTapDevicePresentation presentation) { Report = report; Presentation = presentation; }
}

public static partial class RegisteredDevices
{
    private static readonly SessionLocal<Func<TimeSpan, IScpiConnector>?> Binding = new(null, autoDispose: false);
    public static Func<TimeSpan, IScpiConnector>? Connector { get => Binding.Value; set => Binding.Value = value; }
    private static readonly SessionLocal<Guid?> Composition = new(null, autoDispose: false);
    private static readonly AsyncLocal<Guid?> ClrComposition = new();
    internal static Guid? CompositionOwner
    {
        get => Composition.Value ?? ClrComposition.Value;
        set { Composition.Value = value; ClrComposition.Value = value; }
    }
    internal static void ClearClrComposition() => ClrComposition.Value = null;

    // External observers run in a separate OpenTAP context and cannot inherit
    // the engine's private CLR or TAP composition value, including child tasks.
    internal static void InvokeObserver(Action observer)
    {
        var previousClr = ClrComposition.Value;
        try
        {
            TapThread.WithNewContext(() =>
            {
                using var scope = Session.Create(SessionOptions.None);
                Composition.Value = null; ClrComposition.Value = null;
                observer();
            }, null!);
        }
        finally { ClrComposition.Value = previousClr; }
    }
    private static readonly SessionLocal<Func<DeviceBinding, DeviceBinding>?> Resolver = new(null, autoDispose: false);
    public static Func<DeviceBinding, DeviceBinding>? BindingResolver { get => Resolver.Value; set => Resolver.Value = value; }
    private static readonly SessionLocal<IReadOnlyDictionary<Guid, string>?> Slots = new(null, autoDispose: false);
    public static IReadOnlyDictionary<Guid, string>? AuthoredSlots { get => Slots.Value; internal set => Slots.Value = value; }
    public static string AuthoredSlot(Guid stepId, RegisteredInstrument instrument) => AuthoredSlots?.GetValueOrDefault(stepId) ?? instrument.Name;
    public static DeviceBinding ResolveBinding(DeviceBinding raw) => BindingResolver?.Invoke(raw) ?? DeviceBindingSettings.Merge(raw, new("", raw.Address));
    private static readonly SessionLocal<Action<CommissioningKey, string>?> Evidence = new(null, autoDispose: false);
    internal static Action<CommissioningKey, string>? RegisterCommissioning { get => Evidence.Value; set => Evidence.Value = value; }
    private static readonly SessionLocal<Action<string, Exception>?> Failure = new(null, autoDispose: false);
    public static Action<string, Exception>? OperationFailure { get => Failure.Value; set => Failure.Value = value; }
    private static readonly SessionLocal<Action?> Gate = new(null, autoDispose: false);
    private static readonly SessionLocal<Action<int>?> ExecutionBudget = new(null, autoDispose: false);
    private static readonly SessionLocal<CancellationToken> RunStop = new(CancellationToken.None, autoDispose: false);
    public static CancellationToken RunCancellation { get => RunStop.Value; set => RunStop.Value = value; }
    public static CancellationTokenSource LinkStepCancellation() => CancellationTokenSource.CreateLinkedTokenSource(RunCancellation, TapThread.Current.AbortToken);
    /// The owning run gates new operations; closing a resource must never wait for Resume.
    public static Action? WaitForExecution { get => Gate.Value; set => Gate.Value = value; }
    internal static Action<int>? ReserveHardwareOperations { get => ExecutionBudget.Value; set => ExecutionBudget.Value = value; }

    /// Embedded OpenTAP resources deserialize per property. A named slot represents one
    /// physical device, so bind its capability steps to one instance before execution.
    public static void SharePlanResources(ITestStepParent plan)
    {
        ArgumentNullException.ThrowIfNull(plan);
        var slots = new Dictionary<string, RegisteredInstrument>(StringComparer.OrdinalIgnoreCase);
        var assignments = new List<(IRegisteredDeviceStep Step, RegisteredInstrument Resource)>();
        Visit(plan);
        // Validate the entire plan before mutating any step association. Distinct slot
        // names must survive load, even when portable placeholder addresses match.
        foreach (var assignment in assignments) assignment.Step.Instrument = assignment.Resource;
        void Visit(ITestStepParent parent)
        {
            foreach (var step in parent.ChildTestSteps)
            {
                if (step is IRegisteredDeviceStep { Instrument: { } resource } operation)
                {
                    if (slots.TryGetValue(resource.Name, out var existing))
                    {
                        if (existing.ExecutionPolicy != resource.ExecutionPolicy || existing.Binding != resource.Binding)
                            throw new InvalidOperationException($"Instrument slot '{resource.Name}' has conflicting saved bindings. Repair it before running.");
                        assignments.Add((operation, existing));
                    }
                    else
                    {
                        slots.Add(resource.Name, resource);
                    }
                }
                Visit(step);
            }
        }
    }
}

[Display("Registered device", Groups: ["HardwareTest", "Instrument Components"], Description: "One physical device with explicitly selected vendor driver and shared capability views.")]
public sealed partial class RegisteredInstrument : Instrument
{
    private readonly object _sync = new();
    private DeviceHandle? _handle;
    private SyncDeviceClient? _client;
    private DeviceBinding? _openedBinding;
    private DeviceBinding? _composedBinding;
    private FrozenDictionary<string, BindingSettingSource>? _slotTimeoutSources;
    private Guid? _compositionOwner;
    private DeviceBinding? _compositionRawBinding;
    private bool _compositionReleased;
    private DeviceBinding? _rawOpenedBinding;
    private DeviceExecutionPolicy _openedPolicy;
    private bool _opening;
    [Display("Execution policy", Group: "Connection", Order: 4, Description: "Legacy preserves separate calls in saved plans. Owned workflows enforce acquired-state lifecycles and enable composite steps.")]
    public DeviceExecutionPolicy ExecutionPolicy
    {
        get { lock (_sync) return field; }
        set { lock (_sync) { if (_compositionOwner is not null || _opening || _closing || _handle is not null || _client is not null) throw new InvalidOperationException("Execution policy is fixed until actual run/resource release."); field = value; } }
    }
    [Browsable(false), XmlIgnore]
    public DeviceBinding EffectiveBinding => _openedBinding ?? _composedBinding ?? RegisteredDevices.ResolveBinding(Binding);
    [Browsable(false), XmlIgnore]
    public DeviceExecutionPolicy EffectiveExecutionPolicy => _openedBinding is null ? ExecutionPolicy : _openedPolicy;
    [VisaAddress, Display("Resource address", Group: "Connection", Order: 1)]
    public string VisaAddress { get; set; } = string.Empty;
    [Display("Device model / driver", Group: "Connection", Order: 2)]
    public string DriverId { get; set; } = string.Empty;
    [Display("I/O timeout (ms)", Group: "Connection", Order: 3, Description: "100–120000 ms per transfer. Leave blank to inherit the station value or use 5000 ms if both are blank.")]
    public int? IoTimeoutMilliseconds { get; set; }
    [Display("Sweep timeout (ms)", Group: "Sweep qualification", Description: "Optional driver sweep/completion budget, separate from the per-transfer I/O bound. Null inherits the station declaration; conflicting explicit values refuse.")]
    public int? SweepTimeoutMilliseconds { get; set; }
    [Display("Ungated zero-span normal mode confirmed", Group: "Sweep qualification", Description: "Null inherits a station declaration; false is an explicit denial. This is host commissioning, not live physical proof.")]
    public bool? UngatedZeroSpanNormalModeConfirmed { get; set; }
    [Display("Confirmed channels", Group: "Inventory", Description: "Optional comma-separated positive channels. Empty uses the published profile inventory.")]
    public string Channels { get; set; } = string.Empty;
    [Display("Confirmed output inventory", Group: "Inventory", Description: "Empty retains unknown inventory. Use none, fgen or psu:1,psu:2 only after confirming all outputs.")]
    public string Outputs { get; set; } = string.Empty;
    [Display("Commissioning assertion", Group: "Inventory", Description: "Required only by specialized factories. A saved assertion is not physical qualification.")]
    public string Commissioning { get; set; } = string.Empty;
    [Browsable(false), XmlIgnore]
    public DeviceBinding Binding => new(DriverId, VisaAddress, Channels, Outputs, Commissioning, IoTimeoutMilliseconds, SweepTimeoutMilliseconds, UngatedZeroSpanNormalModeConfirmed);
    [Browsable(false), XmlIgnore]
    public IReadOnlyList<string> AvailableOperations => _client is { } client ? DeviceDriverCatalog.Operations(client.Operations)
        : _handle is { } handle ? DeviceDriverCatalog.Operations(handle.Operations) : DeviceDriverCatalog.AvailableOperations(EffectiveBinding);

    public override void Open()
    {
        DeviceBinding raw; DeviceBinding? composed; DeviceExecutionPolicy policy;
        lock (_sync)
        {
            RequireCompositionOwner();
            if (_compositionReleased || _shutdown is { Sealed: true }) throw new InvalidOperationException("This run resource has already reached actual release.");
            if (_opening || _closing) throw new InvalidOperationException("This resource is opening or closing.");
            if (_handle is not null || _client is not null)
            { EnsureUnchanged(); if (!IsConnected) throw new InvalidOperationException("The previous resource release is unresolved."); return; }
            if (_compositionRawBinding is not null && _compositionRawBinding != Binding)
                throw new InvalidOperationException("Raw resource configuration changed after run admission.");
            raw = Binding; composed = _composedBinding; policy = ExecutionPolicy;
            if (!Enum.IsDefined(policy)) throw new ArgumentException("Unknown execution policy.");
            _opening = true;
        }
        DeviceHandle? handle = null; SyncDeviceClient? client = null;
        var journal = RegisteredDevices.Journal;
        try
        {
            var binding = composed ?? RegisteredDevices.ResolveBinding(raw);
            var connector = RegisteredDevices.Connector;
            _ = DeviceDriverCatalog.AvailableOperations(binding);
            _ = Presentation(binding, policy);
            var connection = new RegisteredConnection(Name, binding, journal);
            var timeout = binding.TimeoutMilliseconds ?? IviVisaSessionFactory.DefaultIoTimeoutMilliseconds;
            var transport = _shutdown?.Connector ?? connector?.Invoke(TimeSpan.FromMilliseconds(timeout))
                ?? throw new InvalidOperationException("No HardwareTest device connector is registered.");
            if (policy == DeviceExecutionPolicy.OwnedWorkflows) client = DeviceDriverCatalog.OpenClient(binding, transport);
            else handle = DeviceDriverCatalog.Open(binding, transport);
            lock (_sync) { _connection = connection; _handle = handle; _client = client; _openedBinding = binding; _rawOpenedBinding = raw; _openedPolicy = policy; }
            base.Open();
            lock (_sync) _shutdown?.Register(connection);
        }
        catch (Exception primary)
        {
            if (_shutdown is not null && handle is not null)
            {
                // A failure publishing the connection cannot release an
                // acquired provider ahead of the other enrolled owners.
                _shutdown.Seal();
                journal?.ReportLifecycle($"{Name} [{raw.Address}] / open", primary, opening: true);
                throw;
            }
            var failures = new List<Exception> { primary };
            try { client?.JoinClose(); handle?.Close(); } catch (Exception cleanup) { failures.Add(cleanup); }
            try { ClearReleased(); } catch (Exception cleanup) { failures.Add(cleanup); }
            journal?.ReportLifecycle($"{Name} [{raw.Address}] / open", primary, opening: true);
            foreach (var cleanup in failures.Skip(1))
                journal?.ReportLifecycle($"{Name} [{raw.Address}] / release after failed open", cleanup, opening: false);
            if (failures.Count > 1) throw new AggregateException("Device open failed; actual release also reported a failure.", failures);
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(primary).Throw(); throw;
        }
        finally { lock (_sync) { _opening = false; _shutdown?.ObserveDrain(); } }
    }
    internal Action ComposeExistingRunOwner(DeviceBinding effective, Guid owner,
        FrozenDictionary<string, BindingSettingSource> slotTimeoutSources)
    {
        lock (_sync)
        {
            if (_compositionOwner is not null || _opening || _closing || _client is not null || _handle is not null || IsConnected)
                throw new InvalidOperationException("Another execution owns this resource configuration, or resource release remains unresolved.");
            if (owner == Guid.Empty) throw new ArgumentException("Run composition requires an owner.", nameof(owner));
            _compositionOwner = owner; _compositionRawBinding = Binding; _compositionReleased = false;
            var previous = _composedBinding; _composedBinding = effective;
            _slotTimeoutSources = slotTimeoutSources;
            return () =>
            {
                lock (_sync)
                {
                    if (_compositionOwner != owner) throw new InvalidOperationException("Run composition ownership does not match.");
                    if (_opening || _closing || _client is not null || _handle is not null || IsConnected)
                        throw new InvalidOperationException("Cannot restore a run binding before actual resource release.");
                    _slotTimeoutSources = null;
                    _shutdown = null; _composedBinding = previous; _compositionOwner = null; _compositionRawBinding = null; _compositionReleased = false;
                }
            };
        }
    }
    // A run owner retains the already composed declaration and provenance. Public
    // saved properties remain raw authoring data on the original resource.
    internal RegisteredInstrument CreateRunOwner(DeviceBinding effective)
    {
        DeviceBindingSettings.Validate(effective);
        return new RegisteredInstrument
        {
            Name = Name,
            VisaAddress = effective.Address,
            DriverId = effective.DriverId,
            IoTimeoutMilliseconds = effective.TimeoutMilliseconds,
            Channels = effective.Channels,
            Outputs = effective.Outputs,
            Commissioning = effective.Commissioning,
            SweepTimeoutMilliseconds = effective.SweepTimeoutMilliseconds,
            UngatedZeroSpanNormalModeConfirmed = effective.UngatedZeroSpanNormalModeConfirmed,
            ExecutionPolicy = ExecutionPolicy,
        };
    }
    private void RequireCompositionOwner()
    {
        var caller = RegisteredDevices.CompositionOwner;
        if ((_compositionOwner is not null || caller is not null) && caller != _compositionOwner)
            throw new InvalidOperationException("This resource does not belong to the current run composition.");
    }
    private void EnsureUnchanged()
    {
        RequireCompositionOwner();
        if (_openedBinding is not null && (_rawOpenedBinding != Binding || _openedPolicy != ExecutionPolicy))
            throw new InvalidOperationException("Connection configuration changed while open. Close the resource before applying it.");
    }
    private SyncDeviceClient Owned()
    {
        lock (_sync)
        { EnsureAvailable(); return _client ?? throw new InvalidOperationException("Choose OwnedWorkflows and open this resource before using composite or manual workflow APIs."); }
    }
    [Browsable(false), XmlIgnore]
    public OpenTapDevicePresentation ResultPresentation
    {
        get
        {
            DeviceBinding binding; DeviceExecutionPolicy policy;
            lock (_sync) { EnsureUnchanged(); binding = _openedBinding ?? throw new InvalidOperationException("Device is not open."); policy = _openedPolicy; }
            return Presentation(binding, policy);
        }
    }
    private OpenTapDevicePresentation Presentation(DeviceBinding binding, DeviceExecutionPolicy policy, string? authoredLogicalSlot = null)
    {
        if (authoredLogicalSlot is not null && _slotTimeoutSources?.TryGetValue(authoredLogicalSlot, out var source) == true
            && source != binding.IoTimeoutSource)
        {
            binding = binding with { IoTimeoutSource = source };
        }
        var presentation = DescribeBinding(binding, policy, Name, authoredLogicalSlot);
        if (presentation.HostClaims.TryGetValue(CommissioningKey.DigestClaim, out var digest))
            RegisteredDevices.RegisterCommissioning?.Invoke(new(binding.Address, binding.DriverId, digest), binding.Commissioning);
        return presentation;
    }

    // Shared passive contract for direct operations, composite captures and deployment.
    internal static void ValidatePresentation(DeviceBinding binding, DeviceExecutionPolicy policy, string owner)
        => _ = DescribeBinding(binding, policy, owner);

    private static OpenTapDevicePresentation DescribeBinding(DeviceBinding binding, DeviceExecutionPolicy policy,
        string owner, string? authoredLogicalSlot = null)
    {
        var claims = new Dictionary<string, string>
        {
            ["AuthoredLogicalSlot"] = authoredLogicalSlot ?? owner,
            ["ActualOwnerSlot"] = owner,
            ["Endpoint"] = binding.Address,
            ["DriverId"] = binding.DriverId,
            ["ExecutionPolicy"] = policy.ToString(),
            ["IoTimeoutMilliseconds"] = (binding.TimeoutMilliseconds ?? IviVisaSessionFactory.DefaultIoTimeoutMilliseconds).ToString(System.Globalization.CultureInfo.InvariantCulture),
            ["IoTimeoutSource"] = binding.IoTimeoutSource.ToString(),
            ["SweepTimeoutMilliseconds"] = binding.SweepTimeoutMilliseconds?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "DriverDefault",
            ["SweepTimeoutSource"] = binding.SweepTimeoutSource.ToString(),
            ["UngatedZeroSpanNormalModeConfirmed"] = (binding.UngatedZeroSpanNormalModeConfirmed ?? false).ToString(),
            ["UngatedZeroSpanSource"] = binding.UngatedZeroSpanSource.ToString(),
        };
        if (binding.Commissioning.Length != 0)
            claims[CommissioningKey.DigestClaim] = CommissioningKey.Digest(binding.Commissioning);
        return new(hostClaims: claims);
    }
    public OpenTapExecutionResult Execute(CatalogRequest request, CancellationToken cancellationToken = default, string? authoredLogicalSlot = null)
    {
        bool journaled = false;
        try
        {
            return ExecuteTracked(request, authoredLogicalSlot ?? Name, null, cancellationToken, out journaled, (connection, token) =>
            {
                DeviceHandle? handle; SyncDeviceClient? client; DeviceBinding binding; DeviceExecutionPolicy policy;
                lock (_sync)
                {
                    EnsureAvailable();
                    if (!ReferenceEquals(connection, _connection)) throw new InvalidOperationException("Device generation changed before dispatch.");
                    _shutdown?.BeginNormal(request);
                    handle = _handle; client = _client; binding = _openedBinding!; policy = _openedPolicy;
                }
                var presentation = Presentation(binding, policy, authoredLogicalSlot);
                var result = client is not null ? CatalogResultPublisher.Execute(client, request, presentation, token)
                    : CatalogResultPublisher.Execute(handle!, request, presentation, token);
                if (_shutdown is { } shutdown) lock (_sync) shutdown.CompleteNormal(result.Reply);
                return result;
            }, execution => execution.Reply);
        }
        catch (Exception error)
        {
            if (cancellationToken.IsCancellationRequested)
            {
                if (error is OperationCanceledException) throw;
                if (error is DriverException { Kind: DriverErrorKind.Cancelled or DriverErrorKind.CancelledBeforeDispatch })
                    throw new OperationCanceledException("Requested device operation stop.", error, cancellationToken);
            }
            if (!journaled)
                RegisteredDevices.ReportFailure($"{authoredLogicalSlot ?? Name} (owner {Name}) [{VisaAddress}] / {request?.Operation}", error);
            throw;
        }
    }
    public CatalogReply Invoke(CatalogRequest request) => Execute(request).Reply;
    public WorkflowReport<ObservationSeries> Sample(ScalarSeriesPlan plan, CancellationToken stop = default)
    {
        ArgumentNullException.ThrowIfNull(plan);
        return WithOwnedClient(stop, plan.Options, (client, _, connection, token) =>
            Observe(connection, client.Sample(plan, token)));
    }
    public WorkflowReport<ObservationSeries> PollVoltageDc(DcPollingPlan plan, CancellationToken stop = default)
    {
        ArgumentNullException.ThrowIfNull(plan);
        return WithOwnedClient(stop, plan.Options, (client, _, connection, token) =>
            Observe(connection, client.PollVoltageDc(plan, token)));
    }
    public WorkflowReport<ScopeCaptureGroup> CaptureChannels(ScopeCapturePlan plan, CancellationToken stop = default)
        => CaptureChannelsWithPresentation(plan, stop).Report;
    public RegisteredCapture<ScopeCaptureGroup> CaptureChannelsWithPresentation(ScopeCapturePlan plan, CancellationToken stop = default, string? authoredLogicalSlot = null)
    {
        ArgumentNullException.ThrowIfNull(plan);
        return WithOwnedClient(stop, plan.Options, (client, binding, connection, token) =>
        {
            DeviceDriverCatalog.ValidateScopeChannels(binding, plan);
            var presentation = Presentation(binding, DeviceExecutionPolicy.OwnedWorkflows, authoredLogicalSlot);
            return new RegisteredCapture<ScopeCaptureGroup>(Observe(connection, client.CaptureChannels(plan, token)), presentation);
        });
    }
    public WorkflowReport<ZeroSpanCapture> CaptureZeroSpan(ZeroSpanPlan plan, CancellationToken stop = default)
        => CaptureZeroSpanWithPresentation(plan, stop).Report;
    public RegisteredCapture<ZeroSpanCapture> CaptureZeroSpanWithPresentation(ZeroSpanPlan plan, CancellationToken stop = default, string? authoredLogicalSlot = null)
    {
        ArgumentNullException.ThrowIfNull(plan);
        return WithOwnedClient(stop, plan.Options, (client, binding, connection, token) =>
        {
            if (binding.UngatedZeroSpanNormalModeConfirmed != true)
                throw new InvalidOperationException("Zero-span acquisition requires confirmed ungated normal-mode authority in the opened binding before any setup or arm operation.");
            var presentation = Presentation(binding, DeviceExecutionPolicy.OwnedWorkflows, authoredLogicalSlot);
            return new RegisteredCapture<ZeroSpanCapture>(Observe(connection, client.CaptureZeroSpan(plan, token)), presentation);
        });
    }
    /// <summary>Passive envelope and explicit host-declaration evidence. Unknown endpoint facts remain unknown.</summary>
    public PreflightReport Inspect(WorkflowRequirements requirements, EndpointFacts? facts = null)
        => DeviceDriverCatalog.Inspect(EffectiveBinding, requirements, facts);
    /// <summary>Evaluate actual opened private-client capabilities, preserving unknown physical authority.</summary>
    public PreflightReport EvaluateOpened(WorkflowRequirements requirements, EndpointFacts? facts = null)
    { ArgumentNullException.ThrowIfNull(requirements); return requirements.EvaluateOpened(Owned(), facts); }
    public DeviceReservation ReserveManual(IEnumerable<CatalogOperation> required, WorkflowOptions options, CancellationToken stop = default)
        // A raw lease outlives admission. Preserve its caller token for the full lifetime.
        => WithOwnedClient(stop, options, (client, _, _, _) => client.Reserve(required, options, stop));

    private int _procedurePins;
    private bool _closing;
    internal sealed class ProcedurePin(RegisteredInstrument resource, SyncDeviceClient client, DeviceBinding binding, RegisteredConnection connection) : IDisposable
    {
        private int _disposed;
        internal SyncDeviceClient Client { get; } = client;
        internal IDeviceOperationJournal? Journal => connection.Journal;
        internal DeviceBinding Binding { get; } = binding;
        public void Dispose() { if (Interlocked.Exchange(ref _disposed, 1) == 0) lock (resource._sync) resource._procedurePins--; }
    }
    internal ProcedurePin PinForProcedure()
    {
        lock (_sync)
        {
            EnsureUnchanged();
            if (_opening || _closing || _connection is not { Active: 0, Recovering: false } || _procedurePins != 0 || _client is null || _client.Snapshot.Health != ClientHealth.Idle)
                throw new InvalidOperationException("Procedure participants must be opened, idle OwnedWorkflows resources.");
            InterruptRetry();
            _procedurePins++; return new(this, _client, _openedBinding ?? throw new InvalidOperationException("Missing opened binding."), _connection);
        }
    }
    public override void Close() => CloseCore(null);

    private void CloseCore(ShutdownLease? release)
    {
        DeviceHandle? handle; SyncDeviceClient? client;
        RegisteredConnection? connection;
        lock (_sync)
        {
            RequireCompositionOwner();
            if (!ReferenceEquals(release, _shutdown))
            {
                if (release is not null) throw new InvalidOperationException("Wrong shutdown owner.");
                // Engine closes can arrive concurrently or before other steps drain.
                // Keep the real connection until all owners have a shutdown outcome.
                _shutdown!.Seal();
                return;
            }
            if (_opening || _closing || _connection is { Recovering: true }) throw new InvalidOperationException("A resource open, close or recovery is still active.");
            if (_procedurePins != 0) throw new InvalidOperationException("A procedure still owns this host resource; stop and drain it before closing.");
            connection = _connection;
            _closing = true; if (_compositionOwner is not null) _compositionReleased = true; handle = _handle; client = _client;
        }
        Exception? primary = null;
        try
        {
            try { client?.JoinClose(); handle?.Close(); } catch (Exception error) { primary = error; }
            try { ClearReleased(); }
            catch (Exception cleanup)
            {
                if (primary is not null) throw new AggregateException("Device close and host release bookkeeping failed.", primary, cleanup);
                throw;
            }
            if (primary is not null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(primary).Throw();
        }
        catch (Exception error)
        {
            connection?.Journal?.ReportLifecycle($"{connection.Owner} [{connection.Endpoint}] / close", error, opening: false);
            throw;
        }
        finally { lock (_sync) _closing = false; }
    }
    private void ClearReleased()
    {
        bool released;
        lock (_sync)
        {
            released = (_client is null || _client.CloseReceipt.Resource.ResourceReleased)
                && (_handle is null || _handle.ResourceReleaseSnapshot.ResourceReleased);
            if (released) { _connection = null; _handle = null; _client = null; _openedBinding = null; _rawOpenedBinding = null; }
        }
        if (released && IsConnected) base.Close();
    }
}
