using System.Text.Json;
using System.Threading.Channels;
using HardwareTest.Core.Engine;
using HardwareTest.Core.Hardware;
using HardwareTest.Core.Settings;
using HardwareTest.MachinePolicy;
using HardwareTest.OpenTap.Plugins.Basic;
using Serilog;
using StreamJsonRpc;
using ILogger = Serilog.ILogger;

namespace HardwareTest.OpenTap.Host.Worker;

/// Worker-process dispatcher: one in-process <see cref="OpenTapSession"/> exposed over JSON-RPC.
public static class OpenTapWorkerServer
{
    internal const string FixtureMachinePolicyFileName = ".worker-machine-policy.fixture.json";
    public static Task RunAsync(Stream input, Stream output, CancellationToken cancellationToken)
        => RunCoreAsync(input, output, cancellationToken, null, null);
    internal static Task RunIsolatedAsync(Stream input, Stream output, Action expire,
        Func<AppSettings, WorkerTransportComposition>? fixtureComposition = null,
        Action<string?>? machineScopeValidator = null, Action<OpenTapRunControlState>? beforeRunDispatch = null)
        => RunCoreAsync(input, output, CancellationToken.None, fixtureComposition, beforeRunDispatch, expire,
            machineScopeValidator: machineScopeValidator);

    internal static Task RunAsync(Stream input, Stream output, CancellationToken cancellationToken,
        Func<AppSettings, WorkerTransportComposition> fixtureComposition, Action<OpenTapRunControlState>? beforeRunDispatch = null,
        Action<Thread>? launchDeadline = null)
    {
        ArgumentNullException.ThrowIfNull(fixtureComposition);
        return RunCoreAsync(input, output, cancellationToken, fixtureComposition, beforeRunDispatch, launchDeadline: launchDeadline);
    }
    private static async Task RunCoreAsync(Stream input, Stream output, CancellationToken cancellationToken,
        Func<AppSettings, WorkerTransportComposition>? fixtureComposition, Action<OpenTapRunControlState>? beforeRunDispatch, Action? expire = null,
        Action<Thread>? launchDeadline = null, Action<string?>? machineScopeValidator = null)
    {
        var handler = new HeaderDelimitedMessageHandler(output, input, WorkerProtocol.CreateFormatter());
        using var rpc = new JsonRpc(handler);
        var target = new RpcTarget(rpc, fixtureComposition, beforeRunDispatch, expire, launchDeadline, machineScopeValidator);
        using var stopReadiness = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        if (expire is not null && Environment.GetEnvironmentVariable(PhysicalReadinessChannel.AddressVariable) is { Length: > 0 } address)
            _ = PhysicalReadinessChannel.ServeAsync(address, target.ReadinessSession, stopReadiness.Token);
        rpc.AddLocalRpcTarget(target);
        rpc.Disconnected += (_, _) => target.Disconnect();
        rpc.StartListening();
        using var registration = cancellationToken.Register(rpc.Dispose);
        Exception? connectionFailure = null;
        try { await rpc.Completion.ConfigureAwait(false); }
        catch (Exception error) { connectionFailure = error; }
        finally { stopReadiness.Cancel(); target.Disconnect(); }
        // This property is only a drain fence after listening has stopped.
        try { await rpc.DispatchCompletion.ConfigureAwait(false); }
        catch (Exception error)
        {
            throw connectionFailure is null ? error : new AggregateException("Worker connection and dispatch cleanup failed.", connectionFailure, error);
        }
        if (target.DisconnectFailure is { } cleanupFailure)
            throw connectionFailure is null ? cleanupFailure : new AggregateException("Worker connection and execution cleanup failed.", connectionFailure, cleanupFailure);
        if (connectionFailure is not null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(connectionFailure).Throw();
    }

    internal static async Task DispatchAsync(
        WorkerEnvelope envelope,
        Action<OpenTapSession> setSession,
        Func<VisaModeController?> getVisa,
        Action<VisaModeController> setVisa,
        Func<AppSettings> getSettings,
        Action<AppSettings> setSettings,
        ILogger log,
        Action<long, string, JsonElement?> writeOk,
        Action<long, string, string> writeError,
        Action<long, string, OpenTapProgress> writeEvent,
        Func<OpenTapSession> requireSession,
        Func<WorkerSnapshot> requireSnapshot,
        OpenTapRunControlState? admittedRunControl,
        Func<AppSettings, WorkerTransportComposition>? fixtureComposition,
        Action<string?>? machineScopeValidator = null)
    {
        var method = envelope.Method;

        void WriteRunOutcome(OpenTapRunSummary summary)
        {
            JsonElement payload;
            try
            {
                payload = WorkerProtocol.SerializePayload(
                    new WorkerRunResult { Summary = summary, Snapshot = requireSnapshot() },
                    WorkerJsonContext.Default.WorkerRunResult);
            }
            catch
            {
                // RpcTarget retains this payload on the failed envelope. Never rerun the plan.
                writeOk(envelope.Id, method, WorkerProtocol.SerializePayload(
                    new WorkerRunResult { Summary = summary }, WorkerJsonContext.Default.WorkerRunResult));
                throw;
            }
            writeOk(envelope.Id, method, payload);
        }

        try
        {
            switch (method)
            {
                case WorkerProtocol.Init:
                    {
                        var init = WorkerProtocol.ReadPayload(envelope, WorkerJsonContext.Default.WorkerInitRequest);
                        if (init?.ProtocolVersion != WorkerProtocol.SchemaVersion)
                            throw new InvalidDataException("Stop watchdog protocol mismatch. Install matching Operator and Worker versions.");
                        machineScopeValidator?.Invoke(init.MachinePolicyIdentity);
                        var requestedSettings = init.Settings ?? new AppSettings();
                        PhysicalPolicySnapshot? fixturePolicy = null;
                        if (fixtureComposition is not null && PlanExecutionAdmission.RequiresPhysicalAdmission(requestedSettings))
                        {
                            fixturePolicy = PhysicalAdmissionPolicy.LoadForTests(Path.Combine(requestedSettings.DataDirectory,
                                FixtureMachinePolicyFileName));
                        }
                        var prepared = WorkerStartupConfiguration.Prepare(requestedSettings, fixturePolicy);
                        var settings = prepared.CopySettings();
                        var policy = prepared.MachinePolicy;
                        if (policy is not null && (!string.Equals(init.MachinePolicyDigest, policy.Digest, StringComparison.Ordinal)
                            || init.MachinePolicyGeneration != policy.Policy.Generation
                            || !string.Equals(init.MachineStationId, policy.Policy.StationId, StringComparison.Ordinal)))
                        {
                            throw new InvalidDataException("Operator and Worker machine-policy identities disagree; reload the canonical installation.");
                        }

                        var composition = fixtureComposition?.Invoke(settings);
                        if (fixtureComposition is not null && (composition?.Managed is null || composition.OpenNative is null))
                            throw new InvalidOperationException("A fixture must replace both managed and native transports.");
                        var gate = new VisaSessionGate();
                        var bench = new BenchOperationCoordinator();
                        var runControl = new RunControl(gate);
                        var visa = new VisaModeController(
                            settings.UseMockVisa,
                            gate,
                            runControl,
                            message => log.Warning("{Message}", message),
                            buildInners: composition?.Managed, bench: bench);
                        var session = new OpenTapSession(
                            settings,
                            log,
                            visa,
                            bench,
                            cancelExecuteWithToken: true, clock: null, nativeOpen: composition?.OpenNative,
                            machinePolicy: policy is null ? null : policy.Revalidate,
                            bindFixtureDevices: composition?.BindFixtureDevices)
                        {
                            SimulatedShutdown = composition?.SimulatedDcOutputs is { } outputs
                                ? new(visa, outputs.ToArray()) : null
                        };
                        // Publish only after complete construction; the Init admission
                        // state keeps every other nontrivial method out until its reply is ready.
                        setSettings(settings); setVisa(visa); setSession(session);
                        var snapshot = requireSnapshot();
                        snapshot.EffectiveNativeGpibSimulationScenario = session.NativeGpibSimulationScenario;
                        snapshot.EffectiveNativeGpibSimulationDigest = session.NativeGpibSimulationDigest;
                        snapshot.EffectiveNativeGpibInterfaceClear = session.NativeGpibInterfaceClearEnabled;
                        snapshot.MachinePolicyDigest = policy?.Digest;
                        snapshot.MachinePolicyGeneration = policy?.Policy.Generation;
                        snapshot.MachineStationId = policy?.Policy.StationId;
                        writeOk(envelope.Id, method, WorkerProtocol.SerializePayload(snapshot, WorkerJsonContext.Default.WorkerSnapshot));
                        return;
                    }

                case WorkerProtocol.GetSnapshot:
                    writeOk(envelope.Id, method, WorkerProtocol.SerializePayload(requireSnapshot(), WorkerJsonContext.Default.WorkerSnapshot));
                    return;

                case WorkerProtocol.Ping:
                    writeOk(envelope.Id, method, null);
                    return;

                case WorkerProtocol.Shutdown:
                    writeOk(envelope.Id, method, null);
                    return;

                case WorkerProtocol.ApplySettings:
                    {
                        var incoming = WorkerProtocol.ReadPayload(envelope, WorkerJsonContext.Default.AppSettings)
                            ?? throw new InvalidDataException("Worker settings are missing.");
                        // Settings updates cannot resolve or replace machine policy. Native identity
                        // changes are refused below and require a freshly admitted Worker generation.
                        incoming = WorkerStartupConfiguration.CloneSettings(incoming);
                        var current = getSettings(); var controller = getVisa() ?? throw new InvalidOperationException("Worker is not initialized.");
                        var directories = incoming.OpenTapPluginDirectories?.ToList() ?? throw new InvalidDataException("Plugin directories are missing.");
                        bool applied = false; string? reason = null;
                        if (!WorkerStartupConfiguration.SameRoutes(current, incoming))
                        {
                            reason = "Native route declarations changed. Recreate the Worker before applying these settings.";
                        }
                        else if (incoming.UseMockVisa != controller.EffectiveUseMockVisa)
                        {
                            reason = "VISA mode is generation-bound. Recreate the Worker and reload the plan to change it.";
                        }
                        else if (!controller.TryApply(incoming.UseMockVisa, out var modeReason))
                        {
                            reason = modeReason;
                        }
                        else
                        {
                            // Every fallible conversion/allocation precedes the mode commit.
                            incoming.OpenTapPluginDirectories = directories; CopySettings(current, incoming);
                            requireSession().InvalidatePreparedRun();
                            applied = true;
                        }
                        var outcome = new WorkerSettingsApplyResult { Applied = applied, EffectiveUseMockVisa = controller.EffectiveUseMockVisa, Reason = reason };
                        JsonElement payload;
                        try
                        {
                            outcome.Snapshot = requireSnapshot();
                            outcome.Snapshot.EffectiveUseMockVisa = outcome.EffectiveUseMockVisa;
                            payload = WorkerProtocol.SerializePayload(outcome, WorkerJsonContext.Default.WorkerSettingsApplyResult);
                        }
                        catch (Exception error)
                        {
                            // A snapshot can fail either during capture or during JSON encoding.
                            // The settings decision has already been made in both cases.
                            outcome.Snapshot = null;
                            outcome.Reason = (reason is null ? string.Empty : reason + " ") + "Snapshot unavailable: " + ErrorText(error);
                            payload = WorkerProtocol.SerializePayload(outcome, WorkerJsonContext.Default.WorkerSettingsApplyResult);
                        }
                        writeOk(envelope.Id, method, payload);
                        return;
                    }

                case WorkerProtocol.LoadPlan:
                case WorkerProtocol.LoadSample:
                case WorkerProtocol.LoadBoardDemo:
                case WorkerProtocol.LoadSweepDemo:
                case WorkerProtocol.LoadTimingDemo:
                case WorkerProtocol.LoadEnvelopeSweepDemo:
                case WorkerProtocol.LoadStationHealthDemo:
                case WorkerProtocol.LoadPlanShape:
                    {
                        var request = WorkerProtocol.ReadPayload(envelope, WorkerJsonContext.Default.WorkerPlanLoadRequest);
                        var session = requireSession();
                        // The mutation gate excludes settings changes, edits and runs. Scope
                        // incoming declarations to this load, including when the load fails.
                        var settings = getSettings();
                        var previous = settings.PlanSlotOverrides;
                        try
                        {
                            settings.PlanSlotOverrides = request?.PlanSlotOverrides ?? previous;
                            await (method switch
                            {
                                WorkerProtocol.LoadPlan => session.LoadPlanAsync(request?.Path ?? throw new InvalidOperationException("loadPlan requires a path.")),
                                WorkerProtocol.LoadSample => session.LoadSampleProgramAsync(),
                                WorkerProtocol.LoadBoardDemo => session.LoadBoardDemoProgramAsync(),
                                WorkerProtocol.LoadSweepDemo => session.LoadSweepDemoProgramAsync(),
                                WorkerProtocol.LoadTimingDemo => session.LoadTimingDemoProgramAsync(),
                                WorkerProtocol.LoadEnvelopeSweepDemo => session.LoadEnvelopeSweepDemoProgramAsync(),
                                WorkerProtocol.LoadStationHealthDemo => session.LoadStationHealthDemoProgramAsync(),
                                WorkerProtocol.LoadPlanShape => session.LoadPlanShapeAsync(request?.FixtureFileName ?? throw new InvalidOperationException("loadPlanShape requires a fixture name.")),
                                _ => throw new InvalidOperationException("Unknown plan load method."),
                            }).ConfigureAwait(false);
                        }
                        finally { settings.PlanSlotOverrides = previous; }
                        writeOk(envelope.Id, method, WorkerProtocol.SerializePayload(requireSnapshot(), WorkerJsonContext.Default.WorkerSnapshot));
                        return;
                    }

                case WorkerProtocol.TrySetStepEnabled:
                    {
                        var req = WorkerProtocol.ReadPayload(envelope, WorkerJsonContext.Default.WorkerSetEnabledRequest)
                                  ?? throw new InvalidOperationException("trySetStepEnabled requires a payload.");
                        var ok = requireSession().TrySetStepEnabled(req.StepPath, req.Enabled);
                        writeOk(
                            envelope.Id,
                            method,
                            WorkerProtocol.SerializePayload(
                                new WorkerBoolResult { Ok = ok, Snapshot = requireSnapshot() },
                                WorkerJsonContext.Default.WorkerBoolResult));
                        return;
                    }

                case WorkerProtocol.TryGetStepConditionSummary:
                    {
                        var req = WorkerProtocol.ReadPayload(envelope, WorkerJsonContext.Default.WorkerPathRequest)
                                  ?? throw new InvalidOperationException("tryGetStepConditionSummary requires a payload.");
                        var ok = requireSession().TryGetStepConditionSummary(req.Path, out var summary);
                        writeOk(
                            envelope.Id,
                            method,
                            WorkerProtocol.SerializePayload(
                                new WorkerBoolResult { Ok = ok, Value = summary, Snapshot = requireSnapshot() },
                                WorkerJsonContext.Default.WorkerBoolResult));
                        return;
                    }

                case WorkerProtocol.VerifyRunSelection:
                    {
                        var expected = WorkerProtocol.ReadPayload(envelope, WorkerJsonContext.Default.OpenTapRunAdmission)
                            ?? throw new InvalidOperationException("Missing execution scope. Load a plan and verify the current selection before running.");
                        var session = requireSession();
                        var actual = expected.Evidence.Roots is { } roots
                            ? await session.PrepareDiagnosticAsync(roots.Paths(), CancellationToken.None).ConfigureAwait(false)
                            : await session.PrepareRunAsync(expected.Evidence.StepPath,
                                expected.Evidence.IncludeCleanup, CancellationToken.None).ConfigureAwait(false);
                        expected.RequireMatch(actual);
                        writeOk(envelope.Id, method, WorkerProtocol.SerializePayload(actual, WorkerJsonContext.Default.OpenTapRunAdmission));
                        return;
                    }

                case WorkerProtocol.Run:
                case WorkerProtocol.QueryStationIdentity:
                    {
                        var req = WorkerProtocol.ReadPayload(envelope, WorkerJsonContext.Default.WorkerRunRequest)
                                  ?? new WorkerRunRequest();
                        var identityRequest = method == WorkerProtocol.QueryStationIdentity;
                        if (identityRequest != (req.IdentityTarget is not null))
                            throw new InvalidOperationException("Identity requests require an explicit program slot and separate method.");
                        if (req.TraceInstrumentIo is { } traceRun) getSettings().TraceInstrumentIo = traceRun;
                        var progress = new SynchronousProgress<OpenTapProgress>(
                            p => writeEvent(envelope.Id, WorkerProtocol.Progress, p));
                        // The Worker owns this token before dispatch. Abort can cancel the attempt
                        // even if the OpenTAP execution context has yet to be created.
                        var summary = await requireSession()
                            .RunWorkerAsync(progress, admittedRunControl!, req.RunId,
                                identity: req.IdentityTarget,
                                expected: req.Admission ?? throw new InvalidOperationException("Missing execution scope. Load a plan and verify the current selection before running."))
                            .ConfigureAwait(false);
                        WriteRunOutcome(summary);
                        return;
                    }

                case WorkerProtocol.RunSelection:
                    {
                        var req = WorkerProtocol.ReadPayload(envelope, WorkerJsonContext.Default.WorkerRunSelectionRequest)
                                  ?? throw new InvalidOperationException("runSelection requires a payload.");
                        var progress = new SynchronousProgress<OpenTapProgress>(
                            p => writeEvent(envelope.Id, WorkerProtocol.Progress, p));
                        if ((req.StepPath is null) == (req.StepPaths is null))
                            throw new InvalidOperationException("Supply exactly one selected step or a diagnostic list.");
                        if (req.TraceInstrumentIo is { } traceSelection) getSettings().TraceInstrumentIo = traceSelection;
                        // Cooperative cancel is Abort; see Run above.
                        var summary = await requireSession()
                            .RunWorkerAsync(progress, admittedRunControl!, req.RunId,
                                req.StepPath, req.IncludeCleanup,
                                expected: req.Admission ?? throw new InvalidOperationException("Missing execution scope. Load a plan and verify the current selection before running."),
                                stepPaths: req.StepPaths)
                            .ConfigureAwait(false);
                        WriteRunOutcome(summary);
                        return;
                    }

                case WorkerProtocol.Pause:
                    requireSession().Pause();
                    writeOk(
                        envelope.Id,
                        method,
                        WorkerProtocol.SerializePayload(requireSnapshot(), WorkerJsonContext.Default.WorkerSnapshot));
                    return;

                case WorkerProtocol.Resume:
                    {
                        var req = WorkerProtocol.ReadPayload(envelope, WorkerJsonContext.Default.WorkerResumeRequest);
                        var session = requireSession();
                        if (req?.TransportOnly == true) session.ResumeTransport();
                        else session.Resume(req?.Response);
                        writeOk(
                            envelope.Id,
                            method,
                            WorkerProtocol.SerializePayload(requireSnapshot(), WorkerJsonContext.Default.WorkerSnapshot));
                        return;
                    }

                case WorkerProtocol.Abort:
                    {
                        var req = WorkerProtocol.ReadPayload(envelope, WorkerJsonContext.Default.WorkerAbortRequest)
                                  ?? new WorkerAbortRequest();
                        requireSession().Abort(req.SafetyStop);
                        writeOk(
                            envelope.Id,
                            method,
                            WorkerProtocol.SerializePayload(requireSnapshot(), WorkerJsonContext.Default.WorkerSnapshot));
                        return;
                    }

                case WorkerProtocol.ApplyStationAndDut:
                    {
                        var req = WorkerProtocol.ReadPayload(envelope, WorkerJsonContext.Default.WorkerStationDutRequest)
                                  ?? throw new InvalidOperationException("applyStationAndDut requires a payload.");
                        await requireSession()
                            .ApplyStationAndDutAsync(
                                new StationProfile(req.SlotToResource)
                                {
                                    ReferenceAcceptancePrepared = req.ReferenceAcceptancePrepared,
                                    ReferenceAcquisition = req.ReferenceAcquisition,
                                },
                                new DutIdentity(req.Serial, req.PartNumber, req.Revision, req.Family)
                                {
                                    OperatorName = req.OperatorName,
                                    SessionFields = req.SessionFields,
                                })
                            .ConfigureAwait(false);
                        writeOk(
                            envelope.Id,
                            method,
                            WorkerProtocol.SerializePayload(requireSnapshot(), WorkerJsonContext.Default.WorkerSnapshot));
                        return;
                    }

                case WorkerProtocol.TrySetAcquireSettings:
                    {
                        var req = WorkerProtocol.ReadPayload(envelope, WorkerJsonContext.Default.WorkerAcquireSettingsRequest)
                                  ?? throw new InvalidOperationException("trySetAcquireSettings requires a payload.");
                        var ok = requireSession().TrySetAcquireSettings(req.StepPath, req.SampleCount, req.IntervalMs);
                        writeOk(
                            envelope.Id,
                            method,
                            WorkerProtocol.SerializePayload(
                                new WorkerBoolResult { Ok = ok, Snapshot = requireSnapshot() },
                                WorkerJsonContext.Default.WorkerBoolResult));
                        return;
                    }

                case WorkerProtocol.TrySetMeanGteThreshold:
                    {
                        var req = WorkerProtocol.ReadPayload(envelope, WorkerJsonContext.Default.WorkerMeanGteRequest)
                                  ?? throw new InvalidOperationException("trySetMeanGteThreshold requires a payload.");
                        var ok = requireSession().TrySetMeanGteThreshold(req.StepPath, req.Threshold);
                        writeOk(
                            envelope.Id,
                            method,
                            WorkerProtocol.SerializePayload(
                                new WorkerBoolResult { Ok = ok, Snapshot = requireSnapshot() },
                                WorkerJsonContext.Default.WorkerBoolResult));
                        return;
                    }

                case WorkerProtocol.TryBindSlotResource:
                    {
                        var req = WorkerProtocol.ReadPayload(envelope, WorkerJsonContext.Default.WorkerBindSlotRequest)
                                  ?? throw new InvalidOperationException("tryBindSlotResource requires a payload.");
                        var ok = requireSession().TryBindSlotResource(req.SlotName, req.Resource);
                        writeOk(
                            envelope.Id,
                            method,
                            WorkerProtocol.SerializePayload(
                                new WorkerBoolResult { Ok = ok, Snapshot = requireSnapshot() },
                                WorkerJsonContext.Default.WorkerBoolResult));
                        return;
                    }

                case WorkerProtocol.EnumerateParameters:
                    {
                        var req = WorkerProtocol.ReadPayload(envelope, WorkerJsonContext.Default.WorkerEnumerateParametersRequest)
                                  ?? new WorkerEnumerateParametersRequest();
                        var items = requireSession()
                            .EnumerateParameters(req.Scope, req.StepPath, req.IncludeReadOnly, req.Listing)
                            .ToList();
                        writeOk(
                            envelope.Id,
                            method,
                            WorkerProtocol.SerializePayload(
                                new WorkerParameterListResult { Items = items },
                                WorkerJsonContext.Default.WorkerParameterListResult));
                        return;
                    }

                case WorkerProtocol.TryGetParameter:
                    {
                        var req = WorkerProtocol.ReadPayload(envelope, WorkerJsonContext.Default.WorkerMemberKeyRequest)
                                  ?? throw new InvalidOperationException("tryGetParameter requires a payload.");
                        var ok = requireSession().TryGetParameter(req.MemberKey, out var value);
                        writeOk(
                            envelope.Id,
                            method,
                            WorkerProtocol.SerializePayload(
                                new WorkerBoolResult { Ok = ok, Value = value },
                                WorkerJsonContext.Default.WorkerBoolResult));
                        return;
                    }

                case WorkerProtocol.TrySetParameter:
                    {
                        var req = WorkerProtocol.ReadPayload(envelope, WorkerJsonContext.Default.WorkerMemberKeyRequest)
                                  ?? throw new InvalidOperationException("trySetParameter requires a payload.");
                        var ok = requireSession().TrySetParameter(req.MemberKey, req.Value ?? string.Empty);
                        writeOk(
                            envelope.Id,
                            method,
                            WorkerProtocol.SerializePayload(
                                new WorkerBoolResult { Ok = ok, Snapshot = requireSnapshot() },
                                WorkerJsonContext.Default.WorkerBoolResult));
                        return;
                    }

                case WorkerProtocol.ListPluginDirectories:
                    writeOk(
                        envelope.Id,
                        method,
                        WorkerProtocol.SerializePayload(
                            new WorkerPluginDirectoryListResult { Items = [.. requireSession().ListPluginDirectories()] },
                            WorkerJsonContext.Default.WorkerPluginDirectoryListResult));
                    return;

                case WorkerProtocol.ListInstalledPackages:
                    writeOk(
                        envelope.Id,
                        method,
                        WorkerProtocol.SerializePayload(
                            new WorkerPackageListResult { Items = [.. requireSession().ListInstalledPackages()] },
                            WorkerJsonContext.Default.WorkerPackageListResult));
                    return;

                case WorkerProtocol.ListDiscoveredDeviceAddresses:
                    writeOk(
                        envelope.Id,
                        method,
                        WorkerProtocol.SerializePayload(
                            new WorkerDiscoveredAddressListResult
                            {
                                Items = [.. requireSession().ListDiscoveredDeviceAddresses()],
                            },
                            WorkerJsonContext.Default.WorkerDiscoveredAddressListResult));
                    return;

                default:
                    writeError(envelope.Id, method, $"Unknown worker method '{method}'.");
                    return;
            }
        }
        catch (OpenTapProgressDeliveryException error)
        {
            writeOk(envelope.Id, method, WorkerProtocol.SerializePayload(
                new WorkerRunResult { Summary = error.Summary },
                WorkerJsonContext.Default.WorkerRunResult));
            throw;
        }

    }

    private static string ErrorText(Exception error)
    {
        try { return error.ToString(); }
        catch { return "Unformattable error: " + error.GetType().FullName; }
    }

    private sealed class RpcTarget(JsonRpc rpc, Func<AppSettings, WorkerTransportComposition>? fixtureComposition, Action<OpenTapRunControlState>? beforeRunDispatch,
        Action? expire, Action<Thread>? launchDeadline, Action<string?>? machineScopeValidator)
    {
        private readonly ILogger _log = Log.ForContext(typeof(OpenTapWorkerServer));
        private OpenTapSession? _session;
        private VisaModeController? _visa;
        private AppSettings _settings = new();
        private readonly object _runAdmission = new();
        private AcceptedRun? _admittedRun;
        private string? _latestTerminalAttempt;
        private ulong _attemptHighWater;
        private bool _disconnected;
        private bool _retiring;
        private Exception? _disconnectFailure;
        internal Exception? DisconnectFailure { get { lock (_runAdmission) return _disconnectFailure; } }
        private int _initialization;
        private bool _settingsUpdating;

        private sealed class AcceptedRun(string id, CancellationTokenSource cancellation, OpenTapRunControlState control)
        {
            internal readonly string Id = id;
            internal readonly CancellationTokenSource Cancellation = cancellation;
            internal readonly OpenTapRunControlState Control = control;
            internal bool Terminal { get; private set; }
            internal void MarkTerminal()
            {
                Control.StopWatchdog!.Complete();
                Terminal = true;
                if (Controls == 0) _ = ControlsDrained.TrySetResult();
            }
            internal int Controls;
            internal readonly TaskCompletionSource ControlsDrained = new(TaskCreationOptions.RunContinuationsAsynchronously);
        }

        public void Disconnect()
        {
            AcceptedRun? active;
            lock (_runAdmission)
            {
                if (_disconnected) return;
                _disconnected = true;
                active = _admittedRun is { Terminal: false } run ? run : null;
                if (active is not null)
                {
                    active.Controls++;
                    active.Control.StopWatchdog!.Disconnect();
                }
            }
            if (active is not null)
            {
                _ = Task.Run(() =>
                {
                    try { active.Cancellation.Cancel(); }
                    catch (Exception error)
                    {
                        lock (_runAdmission) _disconnectFailure = error;
                        Warn(error, "Worker disconnect stop failed");
                    }
                    finally { FinishControl(active); }
                });
            }
        }

        private void FinishControl(AcceptedRun attempt)
        {
            lock (_runAdmission)
                if (--attempt.Controls == 0 && attempt.Terminal) _ = attempt.ControlsDrained.TrySetResult();
        }

        private void Warn(Exception error, string message)
        {
            try { _log.Warning(error, "{Message}", message); } catch { /* Diagnostics cannot bypass ownership cleanup. */ }
        }

        private static bool ValidAttempt(string? id, out ulong sequence)
        {
            sequence = 0;
            return id is { Length: > 0 and <= 20 } && id[0] is >= '1' and <= '9'
                && id.All(character => character is >= '0' and <= '9')
                && ulong.TryParse(id, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out sequence);
        }

        private static bool Passive(string method) => method is WorkerProtocol.Ping
            or WorkerProtocol.GetRunAttemptState or WorkerProtocol.GetSnapshot;

        [JsonRpcMethod("invoke")]
        public async Task<WorkerEnvelope> InvokeAsync(WorkerEnvelope envelope)
        {
            WorkerEnvelope? response = null;
            using var progressPump = envelope.Method is WorkerProtocol.Run or WorkerProtocol.RunSelection or WorkerProtocol.QueryStationIdentity ? new ProgressPump(rpc) : null;
            using var runCancellation = progressPump is null ? null : new CancellationTokenSource();
            using var admittedControl = progressPump is null ? null : new OpenTapRunControlState();
            AcceptedRun? ownedRun = null;
            AcceptedRun? controlTarget = null;
            var idleAbort = false;
            var ownsMutation = false;
            var isRunControl = envelope.Method is WorkerProtocol.Abort or WorkerProtocol.Pause or WorkerProtocol.Resume;
            lock (_runAdmission)
            {
                if (_disconnected || _retiring) return Refuse(envelope, "Worker connection is stopped or retiring.");
                if (envelope.Method == WorkerProtocol.Init)
                {
                    if (_initialization != 0) return Refuse(envelope, "Worker initialization is one-shot. Recreate the process.");
                    _initialization = 1;
                }
                else if (_initialization != 2 && envelope.Method is not (WorkerProtocol.Ping or WorkerProtocol.Shutdown))
                {
                    return Refuse(envelope, "Worker initialization is pending or failed. Recreate the process.");
                }

                if (envelope.Method == WorkerProtocol.GetRunAttemptState)
                {
                    if (!ValidAttempt(envelope.RunAttempt, out _)) return Refuse(envelope, "An exact private attempt sequence is required.");
                    var current = _admittedRun?.Id == envelope.RunAttempt ? _admittedRun : null;
                    if (current is null && _latestTerminalAttempt != envelope.RunAttempt) return Refuse(envelope, "Unknown run attempt.");
                    return new WorkerEnvelope
                    {
                        Id = envelope.Id,
                        Method = envelope.Method,
                        Ok = true,
                        Payload = WorkerProtocol.SerializePayload(new WorkerBoolResult { Ok = current?.Terminal ?? true }, WorkerJsonContext.Default.WorkerBoolResult)
                    };
                }
                if (envelope.Method == WorkerProtocol.ApplySettings)
                {
                    if (_settingsUpdating || _admittedRun is not null)
                    {
                        return new WorkerEnvelope
                        {
                            Id = envelope.Id,
                            Method = envelope.Method,
                            Ok = true,
                            Payload = WorkerProtocol.SerializePayload(new WorkerSettingsApplyResult
                            {
                                Applied = false,
                                EffectiveUseMockVisa = _visa?.EffectiveUseMockVisa ?? _settings.UseMockVisa,
                                Reason = "Settings cannot change during an admitted run or another settings transaction."
                            }, WorkerJsonContext.Default.WorkerSettingsApplyResult)
                        };
                    }

                    _settingsUpdating = true; ownsMutation = true;
                }
                else if (runCancellation is not null)
                {
                    if (_admittedRun is not null || _settingsUpdating) return Refuse(envelope, "A run or settings transaction is already in progress.");
                    if (!ValidAttempt(envelope.RunAttempt, out var sequence) || sequence <= _attemptHighWater)
                        return Refuse(envelope, "A fresh monotone private attempt sequence is required.");
                    // Raw requests without a client override use the admitted settings.
                    var timeout = TimeSpan.FromMilliseconds(Math.Clamp(_settings.OpenTapWorkerKillTimeoutMilliseconds,
                        AppSettings.MinOpenTapWorkerKillTimeoutMilliseconds, AppSettings.MaxOpenTapWorkerKillTimeoutMilliseconds));
                    var admittedAt = System.Diagnostics.Stopwatch.GetTimestamp();
                    if (envelope.WatchdogTicks is { } ticks)
                    {
                        if (ticks is <= 0 or > WorkerProtocol.MaxWatchdogTicks)
                            return Refuse(envelope, "Invalid worker watchdog duration.");
                        if (envelope.WatchdogAdmission is not { } origin || origin <= 0 || origin > admittedAt)
                            return Refuse(envelope, "Invalid worker watchdog admission.");
                        admittedAt = origin;
                        timeout = TimeSpan.FromTicks(ticks);
                    }
                    admittedControl!.BeginRun(runCancellation.Token);
                    var pending = new AcceptedRun(envelope.RunAttempt!, runCancellation, admittedControl);
                    try
                    {
                        admittedControl.StopWatchdog = new(envelope.Id, envelope.RunAttempt!, timeout,
                            (notice, stop) => WorkerStopWatchdog.RequestAsync(rpc, notice, stop), expire, admittedAt, launchDeadline);
                    }
                    catch (Exception)
                    {
                        return Refuse(envelope, "Cannot start the worker stop watchdog. No run was admitted. Check system resources and restart Operator.");
                    }
                    _attemptHighWater = sequence;
                    _admittedRun = ownedRun = pending;
                }
                else if (isRunControl)
                {
                    idleAbort = envelope.Method == WorkerProtocol.Abort && envelope.RunAttempt == string.Empty;
                    if (idleAbort)
                    {
                        if (_admittedRun is not null || _settingsUpdating) return Refuse(envelope, "Idle invalidation cannot target an admitted run or settings transaction.");
                        _settingsUpdating = true;
                    }
                    else
                    {
                        if (!ValidAttempt(envelope.RunAttempt, out _) || _admittedRun is null || _admittedRun.Id != envelope.RunAttempt || _admittedRun.Terminal)
                            return Refuse(envelope, "The requested run attempt no longer accepts controls.");
                        controlTarget = _admittedRun;
                        controlTarget.Controls++;
                    }
                }
                else if (!Passive(envelope.Method))
                {
                    if (_admittedRun is not null || _settingsUpdating) return Refuse(envelope, "The admitted run or settings transaction owns plan mutation and retirement.");
                    _settingsUpdating = true; ownsMutation = true;
                    if (envelope.Method == WorkerProtocol.Shutdown) _retiring = true;
                }
            }

            try
            {
                if (isRunControl)
                {
                    try
                    {
                        WorkerAbortRequest? abort = null;
                        if (!idleAbort && envelope.Method == WorkerProtocol.Abort)
                        {
                            abort = WorkerProtocol.ReadPayload(envelope, WorkerJsonContext.Default.WorkerAbortRequest);
                            controlTarget!.Control.StopWatchdog!.Start(abort?.WatchdogArmedAt);
                        }
                        return await Task.Run(() =>
                        {
                            bool? accepted = null;
                            if (idleAbort)
                            {
                                RequireSession().Abort();
                            }
                            else if (envelope.Method == WorkerProtocol.Abort)
                            {
                                // The linked token is the one the engine consults when it classifies device errors.
                                if (abort?.SafetyStop == true)
                                    controlTarget!.Control.LatchSafetyStop(RequireSession().RequestNativeGpibSafetyStop);
                                controlTarget!.Cancellation.Cancel();
                            }
                            else if (envelope.Method == WorkerProtocol.Pause)
                            {
                                controlTarget!.Control.Pause();
                            }
                            else
                            {
                                var request = WorkerProtocol.ReadPayload(envelope, WorkerJsonContext.Default.WorkerResumeRequest);
                                accepted = controlTarget!.Control.TryResume(request?.Response, request?.TransportOnly == true);
                            }
                            var snapshot = RequireSnapshot();
                            snapshot.OperatorResponseAccepted = accepted;
                            return new WorkerEnvelope
                            {
                                Id = envelope.Id,
                                Method = envelope.Method,
                                Ok = true,
                                Payload = WorkerProtocol.SerializePayload(snapshot, WorkerJsonContext.Default.WorkerSnapshot)
                            };
                        }).ConfigureAwait(false);
                    }
                    finally
                    {
                        if (controlTarget is not null) FinishControl(controlTarget);
                    }
                }

                void WriteOk(long id, string method, JsonElement? payload)
                {
                    response = new WorkerEnvelope { Id = id, Method = method, Ok = true, Payload = payload };
                }

                void WriteError(long id, string method, string error)
                {
                    response = new WorkerEnvelope { Id = id, Method = method, Ok = false, Error = error };
                }

                void WriteEvent(long id, string method, OpenTapProgress progress)
                {
                    if (progress.IsCompleted)
                    {
                        lock (_runAdmission)
                        {
                            if (ownedRun is null || !ReferenceEquals(_admittedRun, ownedRun)) throw new InvalidOperationException("Terminal progress has no owning attempt.");
                            ownedRun.MarkTerminal();
                        }
                    }
                    (progressPump ?? throw new InvalidOperationException("Progress requires a run request.")).Enqueue(id, method, envelope.RunAttempt, progress);
                }
                Task Dispatch()
                {
                    return DispatchAsync(envelope, session => _session = session, () => _visa, visa => _visa = visa,
                    () => _settings, settings => _settings = settings, _log, WriteOk, WriteError, WriteEvent,
                    RequireSession, RequireSnapshot, admittedControl, fixtureComposition, machineScopeValidator);
                }

                Exception? executionFailure = null;
                Exception? stopFailure = null;
                Exception? deliveryFailure = null;
                if (progressPump is not null)
                {
                    var execution = Task.Run(async () =>
                    {
                        try { beforeRunDispatch?.Invoke(admittedControl!); await Dispatch().ConfigureAwait(false); }
                        finally
                        {
                            // The execution task owns this fact; a concurrently blocked
                            // stop callback cannot postpone terminal observation.
                            lock (_runAdmission)
                            {
                                ownedRun!.MarkTerminal();
                                _latestTerminalAttempt = ownedRun.Id;
                            }
                        }
                    });
                    try
                    {
                        if (await Task.WhenAny(execution, progressPump.Completion).ConfigureAwait(false) == progressPump.Completion
                            && !progressPump.Completion.IsCompletedSuccessfully)
                        {
                            Task? stop = null;
                            lock (_runAdmission)
                            {
                                if (!ownedRun!.Terminal)
                                {
                                    ownedRun.Controls++;
                                    ownedRun.Control.StopWatchdog!.Start();
                                    stop = Task.Run(() =>
                                    {
                                        try { runCancellation!.Cancel(); }
                                        finally { FinishControl(ownedRun); }
                                    });
                                }
                            }
                            if (stop is not null)
                            {
                                try { await stop.ConfigureAwait(false); }
                                catch (Exception error) { stopFailure = error; }
                            }
                        }
                        // Always observe actual dispatch/resource cleanup, even after a stop failure.
                        try { await execution.ConfigureAwait(false); }
                        catch (Exception error) { executionFailure = error; }
                    }
                    finally
                    {
                        // Dispatch completion is observed even if a stop callback fails.
                        if (!execution.IsCompleted)
                        {
                            try { await execution.ConfigureAwait(false); }
                            catch (Exception error) { executionFailure ??= error; }
                        }
                    }
                    await ownedRun!.ControlsDrained.Task.ConfigureAwait(false);
                    try { await progressPump.CompleteAsync().ConfigureAwait(false); }
                    catch (Exception error) { deliveryFailure = error; }
                    var failures = new[] { executionFailure, stopFailure, deliveryFailure }.OfType<Exception>().ToArray();
                    if (failures.Length == 1) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failures[0]).Throw();
                    if (failures.Length > 1) throw new AggregateException("Worker execution and cleanup failed.", failures);
                }
                else
                {
                    await Task.Run(Dispatch).ConfigureAwait(false);
                }
            }
            catch (Exception error)
            {
                lock (_runAdmission)
                {
                    if (_disconnected && ownedRun is not null)
                        _disconnectFailure = _disconnectFailure is null ? error : new AggregateException("Worker disconnect and dispatch cleanup failed.", _disconnectFailure, error);
                }
                Warn(error, "OpenTAP worker request " + envelope.Method + " failed");
                if (envelope.Method != WorkerProtocol.ApplySettings || response?.Ok != true)
                {
                    response = envelope.Method == WorkerProtocol.ApplySettings
                        ? new WorkerEnvelope
                        {
                            Id = envelope.Id,
                            Method = envelope.Method,
                            Ok = true,
                            Payload = WorkerProtocol.SerializePayload(new WorkerSettingsApplyResult
                            {
                                Applied = false,
                                EffectiveUseMockVisa = _visa?.EffectiveUseMockVisa ?? _settings.UseMockVisa,
                                Reason = ErrorText(error)
                            }, WorkerJsonContext.Default.WorkerSettingsApplyResult)
                        }
                        : new WorkerEnvelope { Id = envelope.Id, Method = envelope.Method, Ok = false, Error = ErrorText(error), Payload = response?.Payload };
                }
            }
            finally
            {
                try
                {
                    Exception? disposalFailure = null;
                    try { admittedControl?.Dispose(); } catch (Exception error) { disposalFailure = error; }
                    try { runCancellation?.Dispose(); } catch (Exception error) { disposalFailure = disposalFailure is null ? error : new AggregateException(disposalFailure, error); }
                    try { progressPump?.Dispose(); } catch (Exception error) { disposalFailure = disposalFailure is null ? error : new AggregateException(disposalFailure, error); }
                    if (disposalFailure is not null)
                    {
                        response = new WorkerEnvelope
                        {
                            Id = envelope.Id,
                            Method = envelope.Method,
                            Ok = false,
                            Error = (response?.Error is null ? "" : response.Error + "\n") + ErrorText(disposalFailure),
                            Payload = response?.Payload
                        };
                    }
                }
                finally
                {
                    lock (_runAdmission)
                    {
                        if (envelope.Method == WorkerProtocol.Init) _initialization = response?.Ok == true ? 2 : 3;
                        if (ownsMutation || idleAbort) _settingsUpdating = false;
                        if (ownedRun is not null && ReferenceEquals(_admittedRun, ownedRun)) _admittedRun = null;
                    }
                }
            }
            return response ?? Refuse(envelope, "Worker request completed without a response.");
        }

        internal OpenTapSession ReadinessSession() => RequireSession();

        private OpenTapSession RequireSession()
            => _session ?? throw new InvalidOperationException("Worker is not initialized.");

        private static WorkerEnvelope Refuse(WorkerEnvelope request, string reason) => new() { Id = request.Id, Method = request.Method, Ok = false, Error = reason };
        private WorkerSnapshot RequireSnapshot()
        {
            var snapshot = WorkerSnapshot.Capture(RequireSession());
            snapshot.EffectiveUseMockVisa = _visa?.EffectiveUseMockVisa;
            if (expire is not null) snapshot.IsolatedWatchdogVersion = WorkerProtocol.SchemaVersion;
            return snapshot;
        }

    }

    /// Acknowledgements are awaited off the plan thread, which may hold session/control locks.
    private sealed class ProgressPump : IDisposable
    {
        private readonly JsonRpc _rpc;
        private readonly Channel<WorkerEnvelope> _queue = Channel.CreateBounded<WorkerEnvelope>(new BoundedChannelOptions(4096)
        {
            SingleReader = true,
            FullMode = BoundedChannelFullMode.Wait,
            AllowSynchronousContinuations = false,
        });
        private readonly CancellationTokenSource _disconnected = new();
        private readonly object _enqueueGate = new();
        private readonly object _lifetimeGate = new();
        private bool _disposed;

        public Task Completion { get; }

        public ProgressPump(JsonRpc rpc)
        {
            _rpc = rpc;
            rpc.Disconnected += OnDisconnected;
            Completion = ConsumeAsync();
        }

        public void Enqueue(long id, string method, string? attempt, OpenTapProgress progress)
        {
            lock (_enqueueGate)
            {
                var envelope = new WorkerEnvelope
                {
                    Id = id,
                    Method = method,
                    RunAttempt = attempt,
                    Ok = true,
                    Payload = WorkerProtocol.SerializePayload(progress, WorkerJsonContext.Default.OpenTapProgress),
                };
                if (!_queue.Writer.TryWrite(envelope))
                {
                    var error = new IOException("Worker progress delivery stopped or its pending queue exceeded 4096 events.");
                    _ = _queue.Writer.TryComplete(error);
                    throw error;
                }
            }
        }

        public async Task CompleteAsync()
        {
            _ = _queue.Writer.TryComplete();
            await Completion.ConfigureAwait(false);
        }

        private async Task ConsumeAsync()
        {
            try
            {
                await foreach (var envelope in _queue.Reader.ReadAllAsync(_disconnected.Token).ConfigureAwait(false))
                {
                    var acknowledgement = await _rpc.InvokeWithCancellationAsync<WorkerEnvelope>("progress", [envelope], _disconnected.Token)
                        .ConfigureAwait(false);
                    if (acknowledgement.Id != envelope.Id || acknowledgement.Method != WorkerProtocol.Progress)
                    {
                        throw new IOException("Worker progress acknowledgement did not match its request.");
                    }
                    if (!acknowledgement.Ok)
                    {
                        throw new IOException($"Worker progress was rejected: {acknowledgement.Error}");
                    }
                }
            }
            catch (Exception error)
            {
                _ = _queue.Writer.TryComplete(error);
                throw;
            }
        }

        private void OnDisconnected(object? sender, JsonRpcDisconnectedEventArgs args)
        {
            lock (_lifetimeGate)
            {
                if (!_disposed)
                {
                    _ = _queue.Writer.TryComplete(new IOException("Worker progress connection closed."));
                    _disconnected.Cancel();
                }
            }
        }

        public void Dispose()
        {
            lock (_lifetimeGate)
            {
                if (_disposed)
                {
                    return;
                }
                _disposed = true;
                _rpc.Disconnected -= OnDisconnected;
                _ = _queue.Writer.TryComplete();
                _disconnected.Cancel();
                while (_queue.Reader.TryRead(out _))
                {
                }
                _disconnected.Dispose();
            }
        }
    }

    private sealed class SynchronousProgress<T>(Action<T> report) : IProgress<T>
    {
        public void Report(T value) => report(value);
    }

    private static void CopySettings(AppSettings dest, AppSettings src)
    {
        dest.UseMockVisa = src.UseMockVisa;
        dest.DataDirectory = src.DataDirectory;
        dest.OpenTapPluginDirectories = src.OpenTapPluginDirectories;
        dest.ExportOpenTapResults = src.ExportOpenTapResults;
        dest.TraceInstrumentIo = src.TraceInstrumentIo;
        dest.IsEngineerDebugMode = src.IsEngineerDebugMode;
        dest.LogMinimumLevel = src.LogMinimumLevel;
        dest.OpenTapWorkerKillTimeoutMilliseconds = src.OpenTapWorkerKillTimeoutMilliseconds;
    }
}
