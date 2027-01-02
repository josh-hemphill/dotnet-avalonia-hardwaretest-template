using System.Globalization;
using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using HardwareTest.Core.Settings;
using InstrumentComponents.Drivers;
using InstrumentComponents.Scpi;
using Ivi.Visa;
using Serilog;

namespace HardwareTest.OpenTap.Host;

/// Implements the upstream connector's VISA surface using station-approved bytes.
internal sealed class NativeGpibSimulation
{
    private readonly Dictionary<string, Script> _scripts;
    private Attempt? _active;
    private readonly ILogger? _logger;

    internal BusCoordinator Coordinator => ActiveAttempt.Coordinator;
    private Attempt ActiveAttempt => Volatile.Read(ref _active)
        ?? throw new InvalidOperationException("Native GPIB simulation requires an admitted run.");

    internal string Scenario { get; }
    internal string Digest { get; }

    internal NativeGpibSimulation(NativeGpibSimulationProfile profile, IReadOnlyList<NativeGpibEndpoint> routes, ILogger? logger = null,
        NativeGpibScenario? selection = null)
    {
        _logger = logger;
        var mapped = selection is not null;
        var maximum = mapped ? NativeGpibSimulationContract.MaximumScenarioBytes : NativeGpibSimulationProfile.MaximumTranscriptBytes;
        if (File.GetAttributes(profile.Path).HasFlag(FileAttributes.ReparsePoint))
            throw new InvalidDataException("Use a regular native GPIB simulation transcript.");
        using var stream = File.OpenRead(profile.Path);
        if (stream.Length <= 0 || stream.Length > maximum) throw new InvalidDataException("Invalid native GPIB simulation transcript size.");
        var bytes = new byte[checked((int)stream.Length)];
        stream.ReadExactly(bytes);
        if (stream.ReadByte() != -1) throw new InvalidDataException("The native GPIB transcript changed while being read.");
        Digest = Convert.ToHexStringLower(SHA256.HashData(bytes));
        if (!string.Equals(Digest, profile.Sha256, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("The native GPIB transcript digest does not match the approved digest.");
        if (mapped) CheckScenarioBounds(bytes);
        var document = JsonSerializer.Deserialize(bytes, mapped
            ? NativeGpibScenarioJson.Default.SimulationDocument : NativeGpibSimulationJson.Default.SimulationDocument);
        if (document is not { Scenario.Length: > 0 and <= 100, Routes.Length: > 0 and <= 256 }
            || document.Version != (mapped ? 2 : 1) || document.Scenario.Any(char.IsControl)
            || (mapped && (document.Scenario != selection!.Scenario
                || !string.Equals(selection.Sha256, Digest, StringComparison.OrdinalIgnoreCase))))
        {
            throw new InvalidDataException("Invalid native GPIB simulation transcript version, scenario or routes.");
        }

        Scenario = document.Scenario;
        _scripts = new(StringComparer.Ordinal);
        var addresses = routes.Select(route => route.Address).ToHashSet(StringComparer.Ordinal);
        foreach (var route in document.Routes)
        {
            if (route is not { Address.Length: > 0, Operations: not null } || !addresses.Contains(route.Address)
                || !route.HasValidLength(mapped)
                || !_scripts.TryAdd(route.Address, new Script(route.Address, route.Operations)))
            {
                throw new InvalidDataException("Native GPIB simulation needs one valid transcript per commissioned route.");
            }
            for (var i = 0; i < route.Operations.Length; i++)
                ValidateOperation(route.Operations[i], route.Address, i + 1);
        }

        if (_scripts.Count != addresses.Count || addresses.Count != routes.Count)
            throw new InvalidDataException("Every commissioned native GPIB route needs a simulation transcript.");
    }

    // Count before source-generated deserialization allocates any route,
    // operation or base64 array. Only routes and operations can be arrays.
    private static void CheckScenarioBounds(ReadOnlySpan<byte> bytes)
    {
        var reader = new Utf8JsonReader(bytes);
        var routes = 0;
        var operations = 0;
        while (reader.Read())
        {
            var token = reader.TokenType;
            var depth = reader.CurrentDepth;
            if (token == JsonTokenType.StartArray && depth is not (1 or 3))
                throw new InvalidDataException("Unexpected nested native GPIB simulation array.");
            if (depth is not (2 or 4) || token is JsonTokenType.EndArray or JsonTokenType.EndObject) continue;
            if (token != JsonTokenType.StartObject || (depth == 2 ? ++routes > 256
                    : ++operations > NativeGpibSimulationContract.MaximumScenarioOperations))
            {
                throw new InvalidDataException("Native GPIB v2 requires up to 256 routes and 100000 operations total.");
            }
        }
    }

    private static void ValidateOperation(SimulationOperation? operation, string address, int index)
    {
        if (operation is not null && (!operation.WaitForSafetyStop || operation.Kind == "query") && operation.Kind switch
        {
            "open" or "close" or "clear" => operation.Request is null && operation.Reply is null && operation.Value is null,
            "status" => operation.Request is null && operation.Reply is null && operation.Value is >= 0 and <= 255,
            "write" => operation.Request is { Length: > 0 } && operation.Reply is null && operation.Value is null,
            "query" => operation.Request is { Length: > 0 } && operation.Reply is { Length: > 0 } && operation.Value is null,
            _ => false
        })
        {
            return;
        }

        throw new InvalidDataException($"Native GPIB '{address}', operation {index}: invalid operation.");
    }

    internal IDisposable BeginAttempt()
    {
        var attempt = new Attempt(this, _scripts.Values, _logger);
        if (Interlocked.CompareExchange(ref _active, attempt, null) is not null)
            throw new InvalidOperationException("A native GPIB simulation attempt is already active.");
        return attempt;
    }

    internal IVisaSession Open(string address) => ActiveAttempt.Open(address);

    internal string? CompletionError() => Volatile.Read(ref _active)?.CompletionError();

    internal void RequestSafetyStop() => Volatile.Read(ref _active)?.RequestSafetyStop();

    private sealed record Script(string Address, SimulationOperation[] Operations)
    {
        internal uint Board
        {
            get
            {
                _ = NativeGpibEndpoint.TryParseAddress(Address, out var board, out _, out _);
                return board;
            }
        }
    }

    private sealed class Attempt(NativeGpibSimulation owner, IReadOnlyCollection<Script> scripts, ILogger? logger) : IDisposable
    {
        private readonly CancellationTokenSource _stop = new();
        private readonly object _stopGate = new();
        private bool _disposed;
        private readonly Dictionary<string, Cursor> _cursors = scripts.ToDictionary(s => s.Address, s => new Cursor(s, logger), StringComparer.Ordinal);

        internal BusCoordinator Coordinator { get; } = CreateBoards(scripts);

        private static BusCoordinator CreateBoards(IEnumerable<Script> scripts)
        {
            var coordinator = new BusCoordinator();
            foreach (var board in scripts.Select(script => script.Board).Distinct())
                coordinator.RegisterBus(new("HardwareTest.Visa", board));
            return coordinator;
        }

        internal void RequestSafetyStop()
        {
            lock (_stopGate)
            {
                if (!_disposed) _stop.Cancel();
            }
        }

        internal IGpibSession Open(string address) => _cursors.TryGetValue(address, out var cursor)
            ? cursor.Open(_stop.Token) : throw new InvalidDataException($"No approved native GPIB transcript for '{address}'.");

        internal string? CompletionError() => _cursors.Values.Select(cursor => cursor.CompletionError()).FirstOrDefault(error => error is not null);

        public void Dispose()
        {
            _ = Interlocked.CompareExchange(ref owner._active, null, this);
            lock (_stopGate)
            {
                if (_disposed) return;
                _disposed = true;
                _stop.Dispose();
            }
        }
    }

    private sealed class Cursor(Script script, ILogger? logger)
    {
        private readonly object _gate = new();
        private int _index;
        private int _offset;
        private byte[]? _reply;
        private int _generation;
        private int _timeout;
        private bool _waitForStop;
        private bool _open;
        private string? _failure;

        internal string? CompletionError()
        {
            lock (_gate)
            {
                return _failure ?? (_index != script.Operations.Length || _open || _reply is not null
                    ? $"Native GPIB '{script.Address}', operation {_index + 1}: transcript did not complete." : null);
            }
        }

        internal IGpibSession Open(CancellationToken safetyStop)
        {
            int session;
            lock (_gate)
            {
                if (_open) throw Fail("concurrent open");
                _ = Next("open");
                _open = true;
                session = ++_generation;
            }

            _ = NativeGpibEndpoint.TryParseAddress(script.Address, out var board, out var primary, out var secondary);
            var raw = NativeGpibSimulationProxy.Create<IMessageBasedRawIO>((method, args) => Raw(session, safetyStop, method, args));
            return NativeGpibSimulationProxy.Create<IGpibSession>((method, args) =>
            {
                lock (_gate)
                {
                    if (!_open || session != _generation) throw Fail("session after close");
                    return method.Name switch
                    {
                        "get_ResourceClass" => "INSTR",
                        "get_HardwareInterfaceType" => HardwareInterfaceType.Gpib,
                        "get_HardwareInterfaceNumber" => Convert.ChangeType(board, method.ReturnType, CultureInfo.InvariantCulture),
                        "get_PrimaryAddress" => Convert.ChangeType(primary, method.ReturnType, CultureInfo.InvariantCulture),
                        "get_SecondaryAddress" => Convert.ChangeType((int?)secondary ?? -1, method.ReturnType, CultureInfo.InvariantCulture),
                        "get_RawIO" => raw,
                        "set_TerminationCharacterEnabled" when args is [false] => null,
                        "set_SendEndEnabled" when args is [true] => null,
                        "set_TimeoutMilliseconds" when args is [var milliseconds] => SetTimeout(Convert.ToInt32(milliseconds, CultureInfo.InvariantCulture)),
                        "ReadStatusByte" => (StatusByteFlags)(Next("status").Value ?? 0),
                        "Clear" => Clear(),
                        "Dispose" => Close(),
                        _ => throw Fail(method.Name)
                    };
                }
            });
        }

        private object? Raw(int session, CancellationToken safetyStop, MethodInfo method, object?[] args)
        {
            lock (_gate)
            {
                if (!_open || session != _generation) throw Fail("raw operation after close");
                if (method.Name == "Write" && args is [byte[] bytes] && _reply is null)
                {
                    var operation = Next("write", "query");
                    if (!bytes.AsSpan().SequenceEqual(operation.Request)) throw Fail("request byte mismatch", _index);
                    _reply = operation.Reply;
                    _waitForStop = operation.WaitForSafetyStop;
                    _offset = 0;
                    return null;
                }
                if (method.Name == "Read" && args is [var capacity, _] && _reply is { } reply)
                {
                    var count = Convert.ToInt32(capacity, CultureInfo.InvariantCulture);
                    if (count <= 0) throw Fail("invalid read capacity");
                    if (_waitForStop)
                    {
                        _waitForStop = false;
                        _reply = null;
                        logger?.Information("Scripted native GPIB transfer awaiting safety stop on {Address} in Worker {WorkerProcessId}",
                            script.Address, Environment.ProcessId);
                        if (safetyStop.WaitHandle.WaitOne(_timeout))
                            throw new DriverException(DriverErrorKind.Cancelled, "Scripted native transfer interrupted by safety stop.");
                        throw new DriverException(DriverErrorKind.Timeout, "Scripted native transfer timed out waiting for safety stop.");
                    }

                    var length = Math.Min(count, reply.Length - _offset);
                    var value = reply.AsSpan(_offset, length).ToArray();
                    _offset += length;
                    args[1] = _offset == reply.Length ? ReadStatus.EndReceived : ReadStatus.MaximumCountReached;
                    if (_offset == reply.Length) _reply = null;
                    return value;
                }
                throw Fail($"unexpected raw {method.Name}");
            }
        }

        private object? SetTimeout(int milliseconds)
        {
            _timeout = milliseconds;
            return null;
        }

        private object? Clear()
        {
            _ = Next("clear");
            _reply = null;
            return null;
        }

        private object? Close()
        {
            _open = false;
            if (_reply is not null) _ = Fail("close with unread response", _index);
            _reply = null;
            if (_index < script.Operations.Length && script.Operations[_index].Kind == "close") _index++;
            else _ = Fail("unexpected close");
            return null;
        }

        private SimulationOperation Next(string kind, string? alternative = null)
        {
            if (_index >= script.Operations.Length) throw Fail($"unexpected {kind} after end of transcript");
            var operation = script.Operations[_index];
            if (operation.Kind != kind && operation.Kind != alternative) throw Fail($"unexpected {kind}");
            _index++;
            return operation;
        }

        private InvalidDataException Fail(string reason, int? operation = null)
        {
            _failure ??= $"Native GPIB '{script.Address}', operation {operation ?? (_index + 1)}: {reason}.";
            return new InvalidDataException(_failure);
        }
    }
}

// Native OpenTAP Worker runs managed. Only this scripted adapter uses runtime proxies.
public class NativeGpibSimulationProxy : DispatchProxy
{
    private Func<MethodInfo, object?[], object?>? _handler;

    internal static T Create<T>(Func<MethodInfo, object?[], object?> handler) where T : class
    {
        var proxy = DispatchProxy.Create<T, NativeGpibSimulationProxy>();
        ((NativeGpibSimulationProxy)(object)proxy)._handler = handler;
        return proxy;
    }

    protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        => _handler!(targetMethod!, args ?? []);
}

internal sealed record SimulationDocument(int Version, string Scenario, SimulationRoute[] Routes);
internal sealed record SimulationRoute(string Address, SimulationOperation[] Operations, JsonElement Unused = default)
{
    // Distinguish an absent v1 field from an explicit null or false.
    internal bool HasValidLength(bool mapped)
        => mapped
            ? Unused.ValueKind switch
            {
                JsonValueKind.True => Operations.Length == 0,
                JsonValueKind.False or JsonValueKind.Undefined => Operations.Length > 0,
                _ => false
            }
            : Unused.ValueKind == JsonValueKind.Undefined && Operations.Length is > 0 and <= 10000;
}

internal sealed record SimulationOperation(string Kind, byte[]? Request = null, byte[]? Reply = null, int? Value = null, bool WaitForSafetyStop = false);

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow)]
[JsonSerializable(typeof(SimulationDocument))]
internal sealed partial class NativeGpibSimulationJson : JsonSerializerContext;

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, AllowDuplicateProperties = false,
    UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow)]
[JsonSerializable(typeof(SimulationDocument))]
internal sealed partial class NativeGpibScenarioJson : JsonSerializerContext;
