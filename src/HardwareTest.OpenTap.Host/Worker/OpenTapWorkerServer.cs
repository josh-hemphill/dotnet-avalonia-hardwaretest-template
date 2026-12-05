using System.Threading.Channels;
using HardwareTest.Core.Engine;
using HardwareTest.Core.Hardware;
using HardwareTest.Core.Settings;
using HardwareTest.OpenTap.Plugins.Basic;
using Serilog;
using StreamJsonRpc;
using ILogger = Serilog.ILogger;

namespace HardwareTest.OpenTap.Host.Worker;

/// Worker-process dispatcher: one in-process <see cref="OpenTapSession"/> exposed over JSON-RPC.
public static class OpenTapWorkerServer
{
    public static async Task RunAsync(Stream input, Stream output, CancellationToken cancellationToken)
    {
        var handler = new HeaderDelimitedMessageHandler(output, input, WorkerProtocol.CreateFormatter());
        using var rpc = new JsonRpc(handler);
        rpc.AddLocalRpcTarget(new RpcTarget(rpc));
        rpc.StartListening();
        using var registration = cancellationToken.Register(rpc.Dispose);
        await rpc.Completion.ConfigureAwait(false);
    }

    private static async Task DispatchAsync(
        WorkerEnvelope envelope,
        Action<OpenTapSession> setSession,
        Func<VisaModeController?> getVisa,
        Action<VisaModeController> setVisa,
        Func<AppSettings> getSettings,
        Action<AppSettings> setSettings,
        ILogger log,
        Action<long, string, System.Text.Json.JsonElement?> writeOk,
        Action<long, string, string> writeError,
        Action<long, string, OpenTapProgress> writeEvent,
        Func<OpenTapSession> requireSession,
        Func<WorkerSnapshot> requireSnapshot,
        CancellationToken admittedRunToken)
    {
        var method = envelope.Method;
        switch (method)
        {
            case WorkerProtocol.Init:
                {
                    var init = WorkerProtocol.ReadPayload(envelope, WorkerJsonContext.Default.WorkerInitRequest)
                               ?? new WorkerInitRequest();
                    var settings = init.Settings ?? new AppSettings();
                    setSettings(settings);
                    var gate = new VisaSessionGate();
                    var bench = new BenchOperationCoordinator();
                    var runControl = new RunControl(gate);
                    var visa = new VisaModeController(
                        settings.UseMockVisa,
                        gate,
                        runControl,
                        message => log.Warning("{Message}", message),
                        bench: bench);
                    setVisa(visa);
                    var session = new OpenTapSession(
                        settings,
                        log,
                        visa,
                        bench,
                        cancelExecuteWithToken: true);
                    setSession(session);
                    writeOk(
                        envelope.Id,
                        method,
                        WorkerProtocol.SerializePayload(requireSnapshot(), WorkerJsonContext.Default.WorkerSnapshot));
                    return;
                }

            case WorkerProtocol.Ping:
                writeOk(envelope.Id, method, null);
                return;

            case WorkerProtocol.Shutdown:
                writeOk(envelope.Id, method, null);
                return;

            case WorkerProtocol.ApplySettings:
                {
                    var incoming = WorkerProtocol.ReadPayload(envelope, WorkerJsonContext.Default.AppSettings);
                    if (incoming is not null)
                    {
                        CopySettings(getSettings(), incoming);
                        _ = (getVisa()?.TryApply(incoming.UseMockVisa, out _));
                    }

                    writeOk(
                        envelope.Id,
                        method,
                        WorkerProtocol.SerializePayload(requireSnapshot(), WorkerJsonContext.Default.WorkerSnapshot));
                    return;
                }

            case WorkerProtocol.LoadPlan:
                {
                    var req = WorkerProtocol.ReadPayload(envelope, WorkerJsonContext.Default.WorkerPathRequest)
                              ?? throw new InvalidOperationException("loadPlan requires a path.");
                    await requireSession().LoadPlanAsync(req.Path).ConfigureAwait(false);
                    writeOk(
                        envelope.Id,
                        method,
                        WorkerProtocol.SerializePayload(requireSnapshot(), WorkerJsonContext.Default.WorkerSnapshot));
                    return;
                }

            case WorkerProtocol.LoadSample:
                await requireSession().LoadSampleProgramAsync().ConfigureAwait(false);
                writeOk(
                    envelope.Id,
                    method,
                    WorkerProtocol.SerializePayload(requireSnapshot(), WorkerJsonContext.Default.WorkerSnapshot));
                return;

            case WorkerProtocol.LoadBoardDemo:
                await requireSession().LoadBoardDemoProgramAsync().ConfigureAwait(false);
                writeOk(
                    envelope.Id,
                    method,
                    WorkerProtocol.SerializePayload(requireSnapshot(), WorkerJsonContext.Default.WorkerSnapshot));
                return;

            case WorkerProtocol.LoadSweepDemo:
                await requireSession().LoadSweepDemoProgramAsync().ConfigureAwait(false);
                writeOk(
                    envelope.Id,
                    method,
                    WorkerProtocol.SerializePayload(requireSnapshot(), WorkerJsonContext.Default.WorkerSnapshot));
                return;

            case WorkerProtocol.LoadTimingDemo:
                await requireSession().LoadTimingDemoProgramAsync().ConfigureAwait(false);
                writeOk(
                    envelope.Id,
                    method,
                    WorkerProtocol.SerializePayload(requireSnapshot(), WorkerJsonContext.Default.WorkerSnapshot));
                return;

            case WorkerProtocol.LoadEnvelopeSweepDemo:
                await requireSession().LoadEnvelopeSweepDemoProgramAsync().ConfigureAwait(false);
                writeOk(
                    envelope.Id,
                    method,
                    WorkerProtocol.SerializePayload(requireSnapshot(), WorkerJsonContext.Default.WorkerSnapshot));
                return;

            case WorkerProtocol.LoadStationHealthDemo:
                await requireSession().LoadStationHealthDemoProgramAsync().ConfigureAwait(false);
                writeOk(
                    envelope.Id,
                    method,
                    WorkerProtocol.SerializePayload(requireSnapshot(), WorkerJsonContext.Default.WorkerSnapshot));
                return;

            case WorkerProtocol.LoadPlanShape:
                {
                    var req = WorkerProtocol.ReadPayload(envelope, WorkerJsonContext.Default.WorkerFixtureRequest)
                              ?? throw new InvalidOperationException("loadPlanShape requires a fixture name.");
                    await requireSession().LoadPlanShapeAsync(req.FixtureFileName).ConfigureAwait(false);
                    writeOk(
                        envelope.Id,
                        method,
                        WorkerProtocol.SerializePayload(requireSnapshot(), WorkerJsonContext.Default.WorkerSnapshot));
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

            case WorkerProtocol.Run:
                {
                    var req = WorkerProtocol.ReadPayload(envelope, WorkerJsonContext.Default.WorkerRunRequest)
                              ?? new WorkerRunRequest();
                    var progress = new SynchronousProgress<OpenTapProgress>(
                        p => writeEvent(envelope.Id, WorkerProtocol.Progress, p));
                    // The Worker owns this token before dispatch. Abort can cancel the attempt
                    // even if the OpenTAP execution context has yet to be created.
                    var summary = await requireSession()
                        .RunAsync(progress, admittedRunToken, req.RunId)
                        .ConfigureAwait(false);
                    writeOk(
                        envelope.Id,
                        method,
                        WorkerProtocol.SerializePayload(
                            new WorkerRunResult { Summary = summary, Snapshot = requireSnapshot() },
                            WorkerJsonContext.Default.WorkerRunResult));
                    return;
                }

            case WorkerProtocol.RunSelection:
                {
                    var req = WorkerProtocol.ReadPayload(envelope, WorkerJsonContext.Default.WorkerRunSelectionRequest)
                              ?? throw new InvalidOperationException("runSelection requires a payload.");
                    var progress = new SynchronousProgress<OpenTapProgress>(
                        p => writeEvent(envelope.Id, WorkerProtocol.Progress, p));
                    // Cooperative cancel is Abort; see Run above.
                    var summary = await requireSession()
                        .RunSelectionAsync(req.StepPath, progress, admittedRunToken, req.RunId, req.IncludeCleanup)
                        .ConfigureAwait(false);
                    writeOk(
                        envelope.Id,
                        method,
                        WorkerProtocol.SerializePayload(
                            new WorkerRunResult { Summary = summary, Snapshot = requireSnapshot() },
                            WorkerJsonContext.Default.WorkerRunResult));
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

    private sealed class RpcTarget(JsonRpc rpc)
    {
        private readonly ILogger _log = Log.ForContext(typeof(OpenTapWorkerServer));
        private OpenTapSession? _session;
        private VisaModeController? _visa;
        private AppSettings _settings = new();
        private readonly object _runAdmission = new();
        private CancellationTokenSource? _admittedRun;

        [JsonRpcMethod("invoke")]
        public async Task<WorkerEnvelope> InvokeAsync(WorkerEnvelope envelope)
        {
            WorkerEnvelope? response = null;
            using var progressPump = envelope.Method is WorkerProtocol.Run or WorkerProtocol.RunSelection
                ? new ProgressPump(rpc)
                : null;

            using var runCancellation = progressPump is null ? null : new CancellationTokenSource();
            lock (_runAdmission)
            {
                if (runCancellation is not null)
                {
                    if (_admittedRun is not null)
                        return new WorkerEnvelope { Id = envelope.Id, Method = envelope.Method, Ok = false, Error = "A run is already in progress." };
                    _admittedRun = runCancellation;
                }
                else if (envelope.Method == WorkerProtocol.Abort)
                {
                    _admittedRun?.Cancel();
                }
            }

            void WriteOk(long id, string method, System.Text.Json.JsonElement? payload)
            {
                response = new WorkerEnvelope
                {
                    Id = id,
                    Method = method,
                    Ok = true,
                    Payload = payload,
                };
            }

            void WriteError(long id, string method, string error)
            {
                response = new WorkerEnvelope
                {
                    Id = id,
                    Method = method,
                    Ok = false,
                    Error = error,
                };
            }

            void WriteEvent(long id, string method, OpenTapProgress progress)
            {
                (progressPump ?? throw new InvalidOperationException("Progress requires a run request."))
                                .Enqueue(id, method, progress);
            }

            try
            {
                Task Dispatch()
                {
                    return DispatchAsync(
                                        envelope,
                                        session => _session = session,
                                        () => _visa,
                                        visa => _visa = visa,
                                        () => _settings,
                                        settings => _settings = settings,
                                        _log,
                                        WriteOk,
                                        WriteError,
                                        WriteEvent,
                                        RequireSession,
                                        RequireSnapshot,
                                        runCancellation?.Token ?? CancellationToken.None);
                }

                try
                {
                    if (progressPump is not null)
                    {
                        var execution = Task.Run(Dispatch);
                        if (await Task.WhenAny(execution, progressPump.Completion).ConfigureAwait(false) == progressPump.Completion
                            && (progressPump.Completion.IsFaulted || progressPump.Completion.IsCanceled))
                        {
                            // Rejected delivery can strand an operator prompt. Abort outside
                            // the source callback, then observe execution cleanup even if
                            // abort's state notifications encounter the closed progress queue.
                            try
                            {
                                RequireSession().Abort();
                            }
                            catch (Exception error)
                            {
                                _log.Warning(error, "OpenTAP abort after progress delivery failure raised an error");
                            }
                        }
                        await execution.ConfigureAwait(false);
                    }
                    else
                    {
                        await Dispatch().ConfigureAwait(false);
                    }
                }
                finally
                {
                    if (progressPump is not null)
                    {
                        await progressPump.CompleteAsync().ConfigureAwait(false);
                    }
                }
            }
            catch (Exception ex)
            {
                _log.Warning(ex, "OpenTAP worker request {Method} failed", envelope.Method);
                WriteError(envelope.Id, envelope.Method, ex.Message);
            }

            if (runCancellation is not null)
            {
                lock (_runAdmission)
                {
                    if (ReferenceEquals(_admittedRun, runCancellation)) _admittedRun = null;
                }
            }

            var result = response ?? new WorkerEnvelope
            {
                Id = envelope.Id,
                Method = envelope.Method,
                Ok = false,
                Error = "Worker request completed without a response.",
            };
            return result;
        }

        private OpenTapSession RequireSession()
            => _session ?? throw new InvalidOperationException("Worker is not initialized.");

        private WorkerSnapshot RequireSnapshot()
            => WorkerSnapshot.Capture(RequireSession());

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

        public void Enqueue(long id, string method, OpenTapProgress progress)
        {
            lock (_enqueueGate)
            {
                var envelope = new WorkerEnvelope
                {
                    Id = id,
                    Method = method,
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
        dest.OpenTapPluginDirectories = [.. src.OpenTapPluginDirectories];
        dest.ExportOpenTapResults = src.ExportOpenTapResults;
        dest.IsEngineerDebugMode = src.IsEngineerDebugMode;
        dest.LogMinimumLevel = src.LogMinimumLevel;
        dest.OpenTapWorkerKillTimeoutMilliseconds = src.OpenTapWorkerKillTimeoutMilliseconds;
    }
}
