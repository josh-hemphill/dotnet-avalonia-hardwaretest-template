using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;
using HardwareTest.Core.Settings;
using Serilog;
using StreamJsonRpc;
using ILogger = Serilog.ILogger;

namespace HardwareTest.OpenTap.Host.Worker;

public sealed class OpenTapWorkerProcessException(string message) : InvalidOperationException(message)
{
}

/// Owns the OpenTAP worker child process and its StreamJsonRpc channel.
public sealed class OpenTapWorkerProcess(ILogger? logger = null, string? executablePath = null, TimeSpan? initializationTimeout = null) : IDisposable
{
    public const string ExecutableName = "HardwareTest.OpenTap.Worker";

    private readonly ILogger _logger = logger ?? Log.ForContext<OpenTapWorkerProcess>();
    private readonly ConcurrentDictionary<long, ProgressAdmission> _eventHandlers = new();
    private readonly StringBuilder _stderr = new();
    private readonly object _stderrLock = new();
    private readonly object _lifecycleSync = new();
    private readonly SemaphoreSlim _startGate = new(1, 1);
    private long _generation;
    private PhysicalReadinessChannel? _readiness;

    internal PhysicalReadinessChannel? ReadinessFor(long generation)
    {
        lock (_lifecycleSync)
        {
            if (_process is null || Generation != generation)
                throw new InvalidOperationException("Worker generation changed before readiness.");
            return _readiness;
        }
    }
    internal long Generation => Interlocked.Read(ref _generation);
    private int? _lastExitCode;
    private Process? _process;
    private JsonRpc? _rpc;
    private long _nextId = 1;
    private int _disposed;
    private long _lostGeneration = -1;
    private Task _lostConnectionDrain = Task.CompletedTask;
    private string[] _executableArguments = [];
    internal Func<long, Task>? LostConnectionRetirement { get; init; }

    private Task BeginLostConnectionRetirement(long generation)
    {
        lock (_lifecycleSync)
        {
            if (Generation != generation) return Task.CompletedTask;
            if (_lostGeneration == generation) return _lostConnectionDrain;
            _lostGeneration = generation;
            var retire = LostConnectionRetirement;
            return _lostConnectionDrain = retire is null ? Task.CompletedTask : Task.Run(() => retire(generation));
        }
    }

    public string? ExecutablePath { get; } = executablePath;

    internal void SetExecutableArguments(IReadOnlyList<string> arguments)
    {
        ArgumentNullException.ThrowIfNull(arguments);
        lock (_lifecycleSync)
        {
            if (_process is not null) throw new InvalidOperationException("Worker startup arguments cannot change after process startup.");
            _executableArguments = [.. arguments];
        }
    }

    public bool IsAlive
    {
        get
        {
            try
            {
                return _process is { HasExited: false };
            }
            catch (InvalidOperationException)
            {
                return false;
            }
        }
    }

    public int? ExitCode
    {
        get
        {
            try
            {
                return _process is { HasExited: true } p ? p.ExitCode : _process is null ? _lastExitCode : null;
            }
            catch (InvalidOperationException)
            {
                return null;
            }
        }
    }

    public string StderrTail
    {
        get
        {
            lock (_stderrLock)
            {
                return _stderr.ToString();
            }
        }
    }

    public static string ResolveExecutablePath(string? overridePath = null)
    {
        if (!string.IsNullOrWhiteSpace(overridePath) && File.Exists(overridePath))
        {
            return overridePath;
        }

        var fileName = OperatingSystem.IsWindows() ? ExecutableName + ".exe" : ExecutableName;
        var path = Path.Combine(AppContext.BaseDirectory, fileName);
        if (File.Exists(path))
        {
            return path;
        }

        throw new FileNotFoundException($"OpenTAP worker executable not found at '{path}'.", path);
    }

    public void EnsureStarted(AppSettings settings)
    {
        if (!IsAlive) Start(settings);
    }

    public void Start(AppSettings settings) => StartAsync(settings, CancellationToken.None).GetAwaiter().GetResult();

    public Task StartAsync(AppSettings settings, CancellationToken cancellationToken)
        => StartPreparedAsync(WorkerStartupConfiguration.Prepare(settings), cancellationToken);

    internal async Task<WorkerSnapshot> StartPreparedAsync(WorkerStartupConfiguration startup, CancellationToken cancellationToken, Action? committingReplacement = null)
    {
        await _startGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try { return await StartPreparedCoreAsync(startup, cancellationToken, committingReplacement).ConfigureAwait(false); }
        finally { _ = _startGate.Release(); }
    }

    private async Task<WorkerSnapshot> StartPreparedCoreAsync(WorkerStartupConfiguration startup, CancellationToken cancellationToken, Action? committingReplacement)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        cancellationToken.ThrowIfCancellationRequested();
        var exe = ResolveExecutablePath(ExecutablePath);
        var psi = new ProcessStartInfo
        {
            FileName = exe,
            WorkingDirectory = Path.GetDirectoryName(exe) ?? AppContext.BaseDirectory,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            StandardErrorEncoding = Encoding.UTF8
        };
        foreach (var argument in _executableArguments) psi.ArgumentList.Add(argument);
        // A worker receives only the explicit Init snapshot. User/CLI environment policy and
        // plugin overlays cannot become an alternate authority in the child.
        psi.Environment.Clear();
        // A framework-dependent apphost also needs to locate the runtime when the
        // SDK is installed outside the system search path. Use this process's
        // loaded shared framework, never an arbitrary DOTNET_ROOT environment value.
        var runtime = new DirectoryInfo(System.Runtime.InteropServices.RuntimeEnvironment.GetRuntimeDirectory());
        if (runtime.Parent is { Name: "Microsoft.NETCore.App", Parent: { Name: "shared", Parent: { } hostRoot } }
            && File.Exists(Path.Combine(hostRoot.FullName, OperatingSystem.IsWindows() ? "dotnet.exe" : "dotnet")))
        {
            psi.Environment["DOTNET_ROOT"] = hostRoot.FullName;
        }
        if (OperatingSystem.IsWindows())
        {
            // The Windows known-folder resolver needs the machine environment
            // even in an otherwise clean process. Never copy caller overrides.
            var windows = Path.GetDirectoryName(Environment.SystemDirectory)
                ?? throw new InvalidDataException("Windows system directory is unavailable.");
            // CommonApplicationData may be registered relative to %SystemDrive%.
            // Resolve the drive from the OS, independent of caller configuration.
            var volume = Path.GetPathRoot(windows);
            if (volume is not { Length: 3 } || volume[1] != ':')
                throw new InvalidDataException("Windows system volume is unavailable.");
            psi.Environment["SystemDrive"] = volume[..2];
            psi.Environment["SystemRoot"] = windows;
            psi.Environment["WINDIR"] = windows;
            psi.Environment["ProgramData"] = HardwareTest.MachinePolicy.WindowsAuthority.CommonData();
        }
        psi.Environment["DOTNET_SYSTEM_CONSOLE_ALLOW_ANSI_COLOR_REDIRECTION"] = "false";
        var process = new Process { StartInfo = psi, EnableRaisingEvents = true };
        var relay = new WorkerLogRelay();
        process.ErrorDataReceived += (_, eventArgs) =>
        {
            if (string.IsNullOrEmpty(eventArgs.Data)) return;
            if (!ReferenceEquals(Volatile.Read(ref _process), process)) return;
            AppendStderr(eventArgs.Data);
            _logger.Write(relay.LevelOf(eventArgs.Data), "OpenTAP worker stderr: {Line}", eventArgs.Data);
        };
        long? generation = null;
        try
        {
            lock (_lifecycleSync)
            {
                ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
                cancellationToken.ThrowIfCancellationRequested();
                RequireRetirementComplete();
                committingReplacement?.Invoke(); // Internal view invalidation, before old-channel commitment.
                StopUnderLock(writeDossier: false);
                if (startup.MachinePolicy is { } launchPolicy)
                {
                    _ = launchPolicy.Revalidate();
                    _readiness = new PhysicalReadinessChannel();
                    psi.Environment[PhysicalReadinessChannel.AddressVariable] = _readiness.Address;
                }
                generation = Generation;
                _lastExitCode = null;
                if (!process.Start()) throw new InvalidOperationException($"Failed to start OpenTAP worker '{exe}'.");
                _process = process;
                process.BeginErrorReadLine();
                var handler = new HeaderDelimitedMessageHandler(process.StandardInput.BaseStream, process.StandardOutput.BaseStream, WorkerProtocol.CreateFormatter());
                var rpc = new JsonRpc(handler);
                _rpc = rpc;
                rpc.AddLocalRpcTarget(new CallbackTarget(this, generation.Value));
                rpc.StartListening();
            }
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            deadline.CancelAfter(initializationTimeout ?? TimeSpan.FromSeconds(15));
            try
            {
                var init = await RequestGeneration(generation.Value, WorkerProtocol.Init, startup.InitPayload,
                    WorkerJsonContext.Default.JsonElement, deadline.Token).WaitAsync(deadline.Token).ConfigureAwait(false);
                if (!init.Ok) throw new InvalidOperationException(init.Error ?? "OpenTAP worker init failed.");
                var snapshot = RequireIsolatedWatchdog(init);
                if (startup.MachinePolicy is { } policy && (!string.Equals(snapshot.MachinePolicyDigest, policy.Digest, StringComparison.Ordinal)
                    || snapshot.MachinePolicyGeneration != policy.Policy.Generation
                    || !string.Equals(snapshot.MachineStationId, policy.Policy.StationId, StringComparison.Ordinal)))
                {
                    throw new InvalidOperationException("Worker did not independently confirm the Operator machine policy.");
                }

                if (startup.SimulationDigest is { } digest)
                {
                    if (snapshot.EffectiveUseMockVisa != true || snapshot.EffectiveNativeGpibInterfaceClear != false
                        || (startup.Selection is { } selected && snapshot.EffectiveNativeGpibSimulationScenario != selected.Scenario)
                        || !string.Equals(snapshot.EffectiveNativeGpibSimulationDigest, digest, StringComparison.OrdinalIgnoreCase))
                    {
                        throw new InvalidOperationException("The installed Worker did not confirm the approved native GPIB simulation transcript.");
                    }
                }
                if (startup.InterfaceClearEnabled && snapshot.EffectiveNativeGpibInterfaceClear != true)
                {
                    throw new InvalidOperationException("The installed Worker did not confirm the native GPIB interface-clear configuration.");
                }
                lock (_lifecycleSync)
                {
                    if (Generation != generation.Value || !ReferenceEquals(_process, process) || _rpc is null || !IsAlive)
                        throw new OpenTapWorkerProcessException("Worker initialization completed for a retired generation.");
                }
                return snapshot;
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            { throw new TimeoutException($"OpenTAP worker did not finish initialization: '{exe}'."); }
        }
        catch (Exception primary)
        {
            try { if (generation is { } owned) _ = StopGeneration(owned); }
            catch (Exception cleanup)
            { throw new AggregateException("Worker startup failed and retirement is unverified.", primary, cleanup); }
            finally { if (!ReferenceEquals(_process, process)) process.Dispose(); }
            throw;
        }
    }

    internal static WorkerSnapshot RequireIsolatedWatchdog(WorkerEnvelope init)
    {
        var snapshot = WorkerProtocol.ReadPayload(init, WorkerJsonContext.Default.WorkerSnapshot);
        if (snapshot?.IsolatedWatchdogVersion != WorkerProtocol.SchemaVersion)
            throw new InvalidOperationException("Worker did not confirm the isolated stop watchdog. Install matching Operator and Worker versions.");
        return snapshot;
    }

    public Task<WorkerEnvelope> Request(string method, CancellationToken cancellationToken)
        => RequestCore<object?>(method, null, null, cancellationToken, onEvent: null);

    public Task<WorkerEnvelope> Request<TPayload>(
        string method,
        TPayload payload,
        System.Text.Json.Serialization.Metadata.JsonTypeInfo<TPayload> payloadType,
        CancellationToken cancellationToken,
        Action<WorkerEnvelope>? onEvent = null, string? runAttempt = null)
        => RequestCore(method, payload, payloadType, cancellationToken, onEvent, runAttempt: runAttempt);

    internal Task<WorkerEnvelope> RequestGeneration(long generation, string method, CancellationToken stop)
        => RequestCore<object?>(method, null, null, stop, null, generation);

    internal Task<WorkerEnvelope> RequestGeneration<T>(long generation, string method, T payload,
        System.Text.Json.Serialization.Metadata.JsonTypeInfo<T> type, CancellationToken stop,
        Action<WorkerEnvelope>? onEvent = null, string? runAttempt = null,
        TimeSpan? watchdog = null, Func<long, long?>? onStop = null)
        => RequestCore(method, payload, type, stop, onEvent, generation, runAttempt, watchdog, onStop);

    internal void RequireRetirementComplete()
    {
        lock (_lifecycleSync)
            if (!_lostConnectionDrain.IsCompleted) throw new OpenTapWorkerProcessException("The prior Worker retirement is still draining; replacement is blocked.");
    }

    internal Task WaitForLostConnectionRetirementAsync()
    {
        lock (_lifecycleSync) return _lostConnectionDrain;
    }

    internal bool OwnsGeneration(long generation)
    {
        lock (_lifecycleSync) return Generation == generation && _process is not null;
    }

    internal async Task<bool> WaitForExitGenerationAsync(long generation, TimeSpan timeout)
    {
        Process? process;
        lock (_lifecycleSync)
        {
            if (Generation != generation) return true;
            process = _process;
        }
        if (process is null) return true;
        using var deadline = new CancellationTokenSource(timeout);
        try { await process.WaitForExitAsync(deadline.Token).ConfigureAwait(false); return true; }
        catch (OperationCanceledException) when (deadline.IsCancellationRequested) { return false; }
        catch (Exception error) when (error is InvalidOperationException or ObjectDisposedException)
        {
            lock (_lifecycleSync)
            {
                if (Generation != generation) return true; // Only confirmed exit advances identity.
            }
            throw;
        }
    }

    internal bool StopGeneration(long generation)
    {
        lock (_lifecycleSync)
        {
            if (Generation != generation) return false;
            Stop(writeDossier: false);
            return true;
        }
    }

    private async Task<WorkerEnvelope> RequestCore<TPayload>(
        string method,
        TPayload? payload,
        System.Text.Json.Serialization.Metadata.JsonTypeInfo<TPayload>? payloadType,
        CancellationToken cancellationToken,
        Action<WorkerEnvelope>? onEvent, long? expectedGeneration = null, string? runAttempt = null,
        TimeSpan? watchdog = null, Func<long, long?>? onStop = null)
    {
        JsonRpc? rpc; long generation;
        lock (_lifecycleSync)
        {
            generation = Generation;
            if (expectedGeneration is not null && expectedGeneration != generation)
                throw new OpenTapWorkerProcessException("The selected Worker generation is no longer current.");
            RequireRetirementComplete();
            rpc = _rpc;
        }
        if (!IsAlive || rpc is null)
        {
            throw new OpenTapWorkerProcessException("OpenTAP worker is not running.");
        }

        var id = Interlocked.Increment(ref _nextId);
        var envelope = new WorkerEnvelope { Id = id, Method = method, Ok = true, RunAttempt = runAttempt, WatchdogTicks = watchdog?.Ticks };
        if (payload is not null && payloadType is not null)
        {
            envelope.Payload = WorkerProtocol.SerializePayload(payload, payloadType);
        }

        if (onEvent is not null)
        {
            var admission = new ProgressAdmission(onEvent, generation, runAttempt, watchdog, onStop);
            if (watchdog.HasValue) envelope.WatchdogAdmission = admission.AdmittedAt;
            _eventHandlers[id] = admission;
        }
        try
        {
            var response = await rpc.InvokeWithCancellationAsync<WorkerEnvelope>(
                    "invoke",
                    [envelope],
                    cancellationToken)
                .ConfigureAwait(false);
            if (method == WorkerProtocol.Shutdown && response.Ok)
            {
                _ = StopGeneration(generation);
            }

            return response;
        }
        catch (ConnectionLostException ex)
        {
            var stderr = StderrTail.Trim();
            var connectionFailure = new OpenTapWorkerProcessException(
                string.IsNullOrWhiteSpace(stderr) ? ex.Message : $"{ex.Message} {stderr}");
            // Commit generation retirement before awaiting an entered caller progress
            // handler. Retirement dispatches independent safety before its exit budget.
            try { await BeginLostConnectionRetirement(generation).ConfigureAwait(false); }
            catch (Exception cleanup) { throw new AggregateException("Worker connection and retirement failed.", connectionFailure, cleanup); }
            throw connectionFailure;
        }
        finally
        {
            if (_eventHandlers.TryRemove(id, out var admission)) await admission.CloseAsync().ConfigureAwait(false);
        }
    }

    public void KillTree()
    {
        var process = _process;
        if (process is null)
        {
            return;
        }

        try
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
            }

            if (!process.WaitForExit(milliseconds: 2000))
                throw new OpenTapWorkerProcessException("The prior Worker has not exited; replacement is blocked.");
        }
        catch (Exception ex)
        {
            _logger.Warning(ex, "Failed to retire OpenTAP worker process tree.");
            throw new OpenTapWorkerProcessException("The prior Worker exit is unverified; replacement is blocked: " + ex.Message);
        }
    }

    public void Stop(bool writeDossier)
    {
        lock (_lifecycleSync) StopUnderLock(writeDossier);
    }

    private void StopUnderLock(bool writeDossier)
    {
        _ = writeDossier;
        _readiness?.Dispose();
        _readiness = null;
        try
        {
            _rpc?.Dispose();
        }
        catch
        {
            // ignore
        }

        _rpc = null;
        // Request owners remove and drain their own callback admission; an already
        // entered callback cannot be forgotten merely because the channel closed.
        KillTree();
        _lastExitCode = _process is { HasExited: true } exited ? exited.ExitCode : _lastExitCode;
        try
        {
            _process?.Dispose();
        }
        catch
        {
            // ignore
        }

        _process = null;
        // A generation change is evidence the prior process really exited.
        _ = Interlocked.Increment(ref _generation);
        lock (_stderrLock)
        {
            _ = _stderr.Clear();
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 0)
        {
            Stop(writeDossier: false);
        }
    }

    internal WorkerStopReceipt? ArmStopWatchdog(long source, WorkerStopNotice? notice)
    {
        if (source != Generation || notice is not { StartedAt: > 0, Id: > 0 }
            || notice.StartedAt > Stopwatch.GetTimestamp() || string.IsNullOrEmpty(notice.RunAttempt)
            || !_eventHandlers.TryGetValue(notice.Id, out var handler) || !handler.TryEnter())
        {
            return null;
        }

        try { return handler.TryArm(source, notice); }
        finally { handler.Leave(); }
    }

    private async Task<WorkerEnvelope> DispatchProgress(long source, WorkerEnvelope envelope)
    {
        var acknowledgement = new WorkerEnvelope { Id = envelope.Id, Method = WorkerProtocol.Progress, Ok = true };
        if (!_eventHandlers.TryGetValue(envelope.Id, out var handler) || !handler.Accepts(source, envelope.RunAttempt)
            || !handler.TryEnter())
        {
            acknowledgement.Ok = false;
            acknowledgement.Error = "Worker progress request is inactive; no callback can accept this event.";
            return acknowledgement;
        }

        try
        {
            // Retain admission until the caller returns but free the RPC reader
            // to handle stop notifications while user progress is blocked.
            await Task.CompletedTask.ConfigureAwait(ConfigureAwaitOptions.ForceYielding);
            handler.Callback(envelope);
        }
        catch (Exception ex)
        {
            try { _logger.Warning(ex, "OpenTAP worker event handler failed."); } catch { }
            var cause = ex.GetBaseException();
            acknowledgement.Ok = false;
            acknowledgement.Error = $"{cause.GetType().Name}: {cause.Message}";
        }
        finally { handler.Leave(); }
        return acknowledgement;
    }

    private sealed class ProgressAdmission(Action<WorkerEnvelope> callback, long generation, string? attempt,
        TimeSpan? watchdog, Func<long, long?>? onStop)
    {
        internal long AdmittedAt { get; } = Stopwatch.GetTimestamp();
        private readonly object _sync = new();
        private readonly TaskCompletionSource _drained = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private bool _closed;
        private int _active;
        internal Action<WorkerEnvelope> Callback { get; } = callback;
        internal WorkerStopReceipt? TryArm(long source, WorkerStopNotice notice)
            => generation == source && attempt == notice.RunAttempt && notice.StartedAt >= AdmittedAt
               && watchdog?.Ticks == notice.TimeoutTicks
               && onStop?.Invoke(notice.StartedAt) is { } origin ? new(notice, origin) : null;

        // Progress is keyed by the unique RPC request, never the public run label.
        internal bool Accepts(long source, string? suppliedAttempt)
            => generation == source && (suppliedAttempt is null || suppliedAttempt == attempt);
        internal bool TryEnter()
        {
            lock (_sync) { if (_closed) return false; _active++; return true; }
        }
        internal void Leave()
        {
            lock (_sync) { if (--_active == 0 && _closed) _ = _drained.TrySetResult(); }
        }
        internal Task CloseAsync()
        {
            lock (_sync) { _closed = true; if (_active == 0) _ = _drained.TrySetResult(); return _drained.Task; }
        }
    }

    private void AppendStderr(string line)
    {
        lock (_stderrLock)
        {
            _ = _stderr.AppendLine(line);
            const int maxChars = 32 * 1024;
            if (_stderr.Length > maxChars)
            {
                _ = _stderr.Remove(0, _stderr.Length - maxChars);
            }
        }
    }

    private sealed class CallbackTarget(OpenTapWorkerProcess owner, long source)
    {
        [JsonRpcMethod(WorkerProtocol.ArmStopWatchdog)]
        public WorkerStopReceipt? ArmStopWatchdog(WorkerStopNotice notice) => owner.ArmStopWatchdog(source, notice);

        [JsonRpcMethod("progress")]
        public Task<WorkerEnvelope> Progress(WorkerEnvelope envelope)
            => owner.DispatchProgress(source, envelope);
    }
}
