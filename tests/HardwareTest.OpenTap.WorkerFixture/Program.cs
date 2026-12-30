using System.Globalization;
using System.Reflection;
using System.Text;
using System.Text.Json;
using HardwareTest.Core.Hardware;
using HardwareTest.Core.Settings;
using HardwareTest.MachinePolicy;
using HardwareTest.OpenTap.Host;
using HardwareTest.OpenTap.Host.Worker;
using HardwareTest.OpenTap.Plugins.Basic;
using Ivi.Visa;
using CoreSession = HardwareTest.Core.Hardware.IVisaSession;

if (args is ["--worker-loss", var scenario])
{
    await WorkerLossFixture.RunAsync(scenario);
    return;
}

if (args is ["--offline-journey-operator", var policyPath, var applicationDirectory, .. var command])
{
    var policy = OfflineJourneyPolicy(policyPath);
    if (OfflineBenchCli.TryRun(command, applicationDirectory, Console.Out, out var exitCode, policy))
    {
        Environment.ExitCode = exitCode;
        return;
    }
    _ = MachinePolicyRuntime.RequireInstalledApplication(applicationDirectory, policy);
    var prepared = OfflineBenchStartup.PrepareArguments(command, applicationDirectory, policy);
    var parsed = ConfigurationArgs.Parse(prepared);
    if (!parsed.PrintConfig) throw new InvalidDataException("The offline journey fixture only launches the configuration probe.");
    Console.WriteLine(ConfigurationBootstrap.ResolveStage1(parsed).RootDirectory);
    return;
}

if (args is ["--offline-journey-worker", var workerPolicyPath, var workerApplicationDirectory])
{
    var policy = OfflineJourneyPolicy(workerPolicyPath);
    _ = MachinePolicyRuntime.RequireInstalledApplication(workerApplicationDirectory, policy);
    _ = OfflineBenchStartup.RequireCurrentMachinePolicy(workerApplicationDirectory, policy);
    OpenTapPluginSearch.SearchSerialized([workerApplicationDirectory]);
    Console.SetOut(new StreamWriter(Console.OpenStandardError(), new UTF8Encoding(false)) { AutoFlush = true });
    await OpenTapWorkerServer.RunIsolatedAsync(Console.OpenStandardInput(), Console.OpenStandardOutput(), static () =>
    {
        using var worker = System.Diagnostics.Process.GetCurrentProcess();
        worker.Kill();
    });
    return;
}

if (args is ["--serial-crash-fixture", var directory, var endpoint])
{
    _ = StationSerialClaim.Begin(directory, endpoint, Guid.NewGuid());
    await File.WriteAllTextAsync(Path.Combine(directory, "serial-owner-ready"), "claimed");
    _ = await Console.In.ReadLineAsync();
    Environment.Exit(42);
}

// Exact-process lifetime oracle. This path never creates an instrument provider
// or starts the Worker RPC server. A descendant deliberately retains stderr so
// parent kernel exit can be tested independently of redirected-stream EOF.
if (args is ["--kernel-writer-fixture", var releaseFile])
{
    await File.WriteAllTextAsync(releaseFile + ".ready", Environment.ProcessId.ToString(CultureInfo.InvariantCulture));
    var deadline = System.Diagnostics.Stopwatch.StartNew();
    while (!File.Exists(releaseFile))
    {
        if (deadline.Elapsed > TimeSpan.FromSeconds(60)) throw new TimeoutException("Kernel writer fixture was not released.");
        await Task.Delay(10);
    }
    return;
}
if (args is ["--kernel-exit-fixture", var writerRelease])
{
    var info = new System.Diagnostics.ProcessStartInfo(Environment.ProcessPath!) { UseShellExecute = false };
    info.ArgumentList.Add("--kernel-writer-fixture"); info.ArgumentList.Add(writerRelease);
    using var child = System.Diagnostics.Process.Start(info) ?? throw new InvalidOperationException("No kernel writer child.");
    var deadline = System.Diagnostics.Stopwatch.StartNew();
    while (!File.Exists(writerRelease + ".ready"))
    {
        if (deadline.Elapsed > TimeSpan.FromSeconds(30)) throw new TimeoutException("Kernel writer did not start.");
        await Task.Delay(10);
    }
    await Console.Error.WriteLineAsync("kernel-fixture-ready");
    _ = await Console.In.ReadLineAsync();
    return;
}

// Test-only executable. Both providers are replaced; every unmatched request fails.
// Standard output is exclusively the actual production Worker's JSON-RPC stream.
Console.SetOut(new StreamWriter(Console.OpenStandardError(), new UTF8Encoding(false)) { AutoFlush = true });
ScriptedStation? scripted = null;
await OpenTapWorkerServer.RunIsolatedAsync(Console.OpenStandardInput(), Console.OpenStandardOutput(),
    static () =>
    {
        using var worker = System.Diagnostics.Process.GetCurrentProcess();
        worker.Kill();
    },
    settings => args is ["--mock-flat"]
        ? new WorkerTransportComposition(
            (mock, gate, _) => mock ? (new MockVisaSessionFactory(gate), new MockVisaResourceDiscovery())
                : throw new InvalidOperationException("Mock only"),
            (_, _, _) => throw new InvalidOperationException("No native opens"))
        : args is ["--lifecycle", var scenario]
        ? new LifecycleStation(settings, scenario).Composition
        : (scripted = new ScriptedStation(settings)).Composition,
    beforeRunDispatch: control => scripted?.HoldDispatch(control));

static MachinePolicySnapshot OfflineJourneyPolicy(string path)
{
    path = Path.GetFullPath(path);
    return MachinePolicyStore.ParseForTests(File.ReadAllBytes(path), path);
}

internal sealed class ScriptedStation
{
    private readonly string _directory;
    private readonly JsonElement[] _commands;
    private readonly string _address;
    private int _index;
    private int _opens;
    private int _closes;
    private byte[]? _pending;
    private int _offset;
    private bool _block;
    private readonly bool _expectInterfaceClear;
    private readonly TaskCompletionSource _interfaceCleared = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly object _sync = new();
    internal WorkerTransportComposition Composition => new((_, _, _) => (new RejectManaged(Fail), new EmptyDiscovery()), Open, BindRecordingDevices);

    private void BindRecordingDevices(OpenTap.TestPlan plan)
    {
        // Transport qualification has no live device. Model the shutdown of each recorded resource
        // with a metered step so both admission passes see exactly the objects that will run.
        var devices = OpenTapStepTree.Flatten(plan).SelectMany(InstrumentResourceAccess.CollectFromStep)
            .Distinct<OpenTap.Instrument>(ReferenceEqualityComparer.Instance).ToArray();
        foreach (var device in devices)
            plan.ChildTestSteps.Add(new RecordingShutdown { Instrument = device, Name = $"Shutdown {plan.ChildTestSteps.Count}", Trace = _directory });
    }

    public sealed class RecordingShutdown : RuntimeAwareTestStep, ISafeShutdownStep, IExecutionResourceCost
    {
        public OpenTap.Instrument Instrument { get; set; } = null!;
        public string Trace { get; set; } = string.Empty;
        public int MaximumHardwareOperations => 0;
        public int MaximumSafetyCleanupOperations => 1;

        public override void Run()
        {
            ReserveSafetyCleanupOperations(1);
            File.AppendAllText(Path.Combine(Trace, "recorded-cleanup"), Instrument.Name + Environment.NewLine);
            UpgradeVerdict(OpenTap.Verdict.Pass);
        }
    }
    internal ScriptedStation(AppSettings settings)
    {
        _directory = settings.DataDirectory;
        if (File.Exists(Path.Combine(_directory, "exit-during-init.fixture")))
        {
            File.WriteAllText(Path.Combine(_directory, "init-entered.fixture"), "entered");
            Environment.Exit(42);
        }
        var path = Path.Combine(_directory, "worker-transport-script.json");
        if (new FileInfo(path).Length > 2000000) throw Fail("Fixture script exceeds its bound.");
        using var document = JsonDocument.Parse(File.ReadAllBytes(path));
        var root = document.RootElement; _address = root.GetProperty("Address").GetString()!;
        _expectInterfaceClear = root.TryGetProperty("InterfaceClear", out var clear) && clear.GetBoolean();
        if (!settings.NativeGpibEndpoints.Any(route => route.Address == _address)) throw Fail("Fixture address must be explicitly commissioned.");
        _commands = [.. root.GetProperty("Script").EnumerateArray().Select(command => command.Clone())];
        if (_commands.Length > 10000) throw Fail("Fixture command count exceeds its bound.");
        Mark("fixture-ready");
    }
    private InvalidDataException Fail(string message)
    {
        File.AppendAllText(Path.Combine(_directory, "provider-violations.log"), message + "\n");
        return new InvalidDataException(message);
    }
    private Func<MethodInfo, object?[], object?> Guard(Func<MethodInfo, object?[], object?> callback) => (method, arguments) =>
    {
        try { return callback(method, arguments); }
        catch (Exception error) when (error is not OperationCanceledException || !_expectInterfaceClear || !BrokerDeviceConnector.RunCancellation.IsCancellationRequested)
        {
            _ = Fail(method.Name + ": " + error.Message);
            throw;
        }
    };
    // Lets a test stop the run after the Worker accepted it and before it starts.
    internal void HoldDispatch(OpenTapRunControlState control)
    {
        if (!File.Exists(Path.Combine(_directory, "hold-dispatch.fixture"))) return;
        Mark("dispatch-held");
        if (!SpinWait.SpinUntil(() => control.IsCancellationRequested, TimeSpan.FromSeconds(30))) throw Fail("No stop reached the held run.");
    }

    private void Mark(string name) => File.WriteAllText(Path.Combine(_directory, name), Environment.ProcessId.ToString(CultureInfo.InvariantCulture));
    private JsonElement Next(string kind, string? message = null)
    {
        if (_index >= _commands.Length) throw Fail("Unexpected fixture command after transcript.");
        var next = _commands[_index];
        if (next.GetProperty("kind").GetString() != kind || (message is not null && next.GetProperty("message").GetString() != message))
            throw Fail($"Fixture command {_index}: expected {next}, received {kind} {message}.");
        _index++;
        File.AppendAllText(Path.Combine(_directory, "wire.log"), kind + " " + message + "\n");
        return next;
    }
    private Ivi.Visa.IVisaSession Open(string address, AccessModes access, int timeout)
    {
        if (_expectInterfaceClear && address == _address.Split("::")[0] + "::INTFC" && access == AccessModes.None)
        {
            if (timeout != 1000) throw Fail("Interface open must keep its independent emergency timeout.");
            var controller = DispatchProxy.Create<IGpibInterfaceSession, MethodProxy>();
            ((MethodProxy)(object)controller).Handle = Guard((method, args) =>
            {
                switch (method.Name)
                {
                    case "set_TimeoutMilliseconds" when args is [1000]: return null;
                    case "SendInterfaceClear":
                        if (File.Exists(Path.Combine(_directory, "hang-interface-clear.fixture")))
                        {
                            Mark("provider-interface-parked");
                            Thread.Sleep(TimeSpan.FromSeconds(45));
                            throw Fail("Watchdog did not terminate a parked interface clear.");
                        }
                        if (!File.Exists(Path.Combine(_directory, "provider-entered")) || !_interfaceCleared.TrySetResult())
                            throw Fail("Interface clear was outside the active read or repeated.");
                        Mark("provider-interface-cleared");
                        return null;
                    case "Dispose": return null;
                    default: throw Fail("Unexpected interface method: " + method.Name);
                }
            });
            return controller;
        }
        if (address != _address || access != AccessModes.ExclusiveLock || timeout is < 1 or > 600000 || Interlocked.Increment(ref _opens) != 1)
            throw Fail("Fixture rejects unmatched or repeated native open.");
        Mark("provider-opened");
        if (File.Exists(Path.Combine(_directory, "fail-setup-and-release.fixture")))
        {
            // The host refuses a session that is not GPIB, and then cannot close it.
            var wrong = DispatchProxy.Create<Ivi.Visa.IVisaSession, MethodProxy>();
            ((MethodProxy)(object)wrong).Handle = (method, _) => throw new IOException("Fixture failure in " + method.Name);
            return wrong;
        }
        var wrongAddress = File.Exists(Path.Combine(_directory, "wrong-address-and-release.fixture"));
        var parts = address.Split("::");
        var raw = DispatchProxy.Create<IMessageBasedRawIO, MethodProxy>();
        ((MethodProxy)(object)raw).Handle = Guard((method, arguments) =>
        {
            if (method.Name == "Write")
            {
                lock (_sync)
                {
                    if (_pending is not null) throw Fail("A reply was not drained.");
                    var message = Encoding.ASCII.GetString((byte[])arguments[0]!);
                    if (_index >= _commands.Length) throw Fail("Unexpected write.");
                    var kind = _commands[_index].GetProperty("kind").GetString()!;
                    if (kind is not ("write" or "query" or "raw")) throw Fail("Expected fixture control operation.");
                    var command = Next(kind, message);
                    if (kind != "write")
                    {
                        _pending = command.TryGetProperty("bytes", out var bytes) ? [.. bytes.EnumerateArray().Select(value => value.GetByte())]
                            : Encoding.ASCII.GetBytes(command.GetProperty("response").GetString()!);
                        _offset = 0; _block = command.TryGetProperty("blockUntilAbort", out var flag) && flag.GetBoolean();
                    }
                    return null;
                }
            }
            if (method.Name != "Read") throw Fail("Unexpected raw method: " + method.Name);
            var change = Path.Combine(_directory, "change-program.fixture");
            if (File.Exists(change)) File.AppendAllText(File.ReadAllText(change), " ");
            if (_block)
            {
                Mark("provider-entered");
                if (_expectInterfaceClear)
                {
                    if (!_interfaceCleared.Task.Wait(TimeSpan.FromSeconds(30))) throw new TimeoutException("No interface clear reached the blocked vendor read.");
                    lock (_sync) _pending = null;
                    BrokerDeviceConnector.RunCancellation.ThrowIfCancellationRequested();
                    throw Fail("Interface clear reached the provider before run cancellation.");
                }
                if (!BrokerDeviceConnector.RunCancellation.WaitHandle.WaitOne(TimeSpan.FromSeconds(30))) throw new TimeoutException("No actual Worker stop reached the provider.");
                Mark("provider-stop-observed");
                var until = System.Diagnostics.Stopwatch.StartNew();
                while (!File.Exists(Path.Combine(_directory, "release-provider")))
                { if (until.Elapsed > TimeSpan.FromSeconds(30)) throw new TimeoutException("Parent did not release fixture provider."); Thread.Sleep(5); }
                _block = false; Mark("provider-returning");
            }
            lock (_sync)
            {
                if (_pending is null) throw Fail("Read without a fixture query.");
                var count = Math.Min(Convert.ToInt32(arguments[0], CultureInfo.InvariantCulture), _pending.Length - _offset);
                if (count <= 0) throw Fail("Invalid fixture read bound.");
                var result = _pending.AsSpan(_offset, count).ToArray(); _offset += count;
                arguments[1] = _offset == _pending.Length ? ReadStatus.EndReceived : ReadStatus.MaximumCountReached;
                if (_offset == _pending.Length) _pending = null;
                return result;
            }
        });
        var session = DispatchProxy.Create<IGpibSession, MethodProxy>();
        ((MethodProxy)(object)session).Handle = Guard((method, arguments) =>
        {
            object Numeric(int value)
            {
                return Convert.ChangeType(value, method.ReturnType, CultureInfo.InvariantCulture);
            }

            lock (_sync)
            {
                switch (method.Name)
                {
                    case "get_ResourceClass": return "INSTR";
                    case "get_HardwareInterfaceType": return HardwareInterfaceType.Gpib;
                    case "get_HardwareInterfaceNumber": return Numeric(int.Parse(parts[0].AsSpan(4), CultureInfo.InvariantCulture));
                    case "get_PrimaryAddress": return Numeric(int.Parse(parts[1], CultureInfo.InvariantCulture) + (wrongAddress ? 1 : 0));
                    case "get_SecondaryAddress": return Numeric(parts.Length == 4 ? int.Parse(parts[2], CultureInfo.InvariantCulture) : -1);
                    case "set_TerminationCharacterEnabled": case "set_SendEndEnabled": return null;
                    case "set_TimeoutMilliseconds": if (Convert.ToInt32(arguments[0], CultureInfo.InvariantCulture) is < 1 or > 600000) throw Fail("Bad timeout."); return null;
                    case "get_RawIO": return raw;
                    case "ReadStatusByte": return (StatusByteFlags)Next("status").GetProperty("value").GetByte();
                    case "Clear": _ = Next("clear"); return null;
                    case "Dispose" when wrongAddress: throw new IOException("Fixture failure in Dispose");
                    case "Dispose":
                        if (++_closes != 1) throw Fail("Duplicate actual provider close.");
                        if (_pending is not null) throw Fail("Close with undrained response.");
                        _ = Next("close");
                        if (_index != _commands.Length) throw Fail("Close before the transcript completed.");
                        if (File.Exists(Path.Combine(_directory, "fail-release.fixture"))) throw new IOException("Fixture failure in Dispose");
                        if (File.Exists(Path.Combine(_directory, "provider-violations.log"))) throw Fail("A previous fixture protocol violation remains unresolved.");
                        File.WriteAllText(Path.Combine(_directory, "provider-terminal.json"), JsonSerializer.Serialize(new
                        {
                            Environment.ProcessId,
                            Opens = _opens,
                            Closes = _closes,
                            Consumed = _index,
                            Expected = _commands.Length,
                            ScriptSha256 = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(Path.Combine(_directory, "worker-transport-script.json"))))
                        }));
                        Mark("provider-released"); return null;
                    default: throw Fail("Unexpected session method: " + method.Name);
                }
            }
        });
        return session;
    }
    private sealed class RejectManaged(Func<string, InvalidDataException> fail) : IVisaSessionFactory
    { public Task<CoreSession> OpenAsync(string resourceName, CancellationToken cancellationToken = default) => throw fail("Fixture forbids every managed provider open: " + resourceName); }
    private sealed class EmptyDiscovery : IVisaResourceDiscovery
    { public Task<IReadOnlyList<VisaResourceInfo>> FindAsync(CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyList<VisaResourceInfo>>([]); }
}
public class MethodProxy : DispatchProxy
{
    public Func<MethodInfo, object?[], object?> Handle { get; set; } = null!;
    protected override object? Invoke(MethodInfo? method, object?[]? arguments) => Handle(method!, arguments ?? []);
}
