using System.Diagnostics;
using System.IO.Ports;
using System.Text;
using HardwareTest.Core.Hardware;
using HardwareTest.Core.Settings;
using InstrumentComponents.IO;
using OpenTap;

namespace HardwareTest.Examples.AdvancedProcedure;

[Display("Serial DUT Port", Groups: ["HardwareTest Examples"], Description: "Typed example DUT operations over checked bounded ASCII exchanges.")]
public sealed class SerialDutPort : Instrument, IStationSerialResource
{
    public const string MockAddress = "MOCK::SERIAL";
    private readonly Func<string, int, IBoundedBytePort>? _testPortFactory;
    public SerialDutPort() { }
    internal SerialDutPort(Func<string, int, IBoundedBytePort> testPortFactory) => _testPortFactory = testPortFactory;
    private bool _testOpenUnresolved;
    private bool _openAttemptFailed;
    private int _busy;
    private LineSession? _session;
    private SerialEndpointOwnership.Claim? _claim;
    private Configuration? _opened;
    private SerialPort? _failedOpeningPort;
    private StationSerialEndpoint? _stationEndpoint;
    private string? _stationDataDirectory;
    private StationSerialClaim? _stationClaim;

    private sealed record Configuration(string Address, int Baud, int Timeout, bool Physical);
    private Configuration ConfigurationNow => _stationEndpoint is { } endpoint
        ? new(endpoint.Address, endpoint.BaudRate, endpoint.TimeoutMilliseconds, EnablePhysicalPort && !SupportsMockSerialEndpoint(endpoint.Address))
        : new(Address, BaudRate, TimeoutMs, EnablePhysicalPort);
    public string? StationSerialSlot { get; set; }

    public bool SupportsMockSerialEndpoint(string address) => address.Equals(MockAddress, StringComparison.OrdinalIgnoreCase);

    internal bool HasSimulationConfiguration()
    {
        var config = ConfigurationNow;
        return !config.Physical && SupportsMockSerialEndpoint(config.Address)
            && config.Baud > 0 && config.Timeout is >= 1 and <= 60000;
    }

    public IDisposable ApplyStationSerialEndpoint(StationSerialEndpoint? endpoint, string stationDataDirectory)
    {
        if (IsConnected || _opened is not null || _stationDataDirectory is not null)
            throw new InvalidOperationException("Close the serial resource before applying a station binding.");
        _stationEndpoint = endpoint;
        _stationDataDirectory = stationDataDirectory;
        return new StationBinding(this);
    }

    private sealed class StationBinding(SerialDutPort port) : IDisposable
    {
        private bool _disposed;

        public void Dispose()
        {
            if (_disposed) return;
            if (port.IsConnected || port._opened is not null)
                throw new InvalidOperationException("The station binding cannot be retired before serial close.");
            port._stationEndpoint = null;
            port._stationDataDirectory = null;
            _disposed = true;
        }
    }
    public string Address { get; set; } = MockAddress;
    public int BaudRate { get; set; } = 115200;
    public int TimeoutMs { get; set; } = 1000;
    public bool EnablePhysicalPort { get; set; }
    // Getter-only evidence is part of the OpenTAP reflection/serialization contract.
#pragma warning disable IDE0032 // An auto-property would add a setter to evidence metadata.
    private Guid? _lastUncertainGeneration;
    public Guid? PeerBoundaryGeneration => _claim?.Generation ?? _lastUncertainGeneration;
#pragma warning restore IDE0032

    private void Enter()
    { if (Interlocked.CompareExchange(ref _busy, 1, 0) != 0) throw new InvalidOperationException("The serial DUT resource is busy; no concurrent operation was admitted."); }
    private void Leave() => Volatile.Write(ref _busy, 0);
    public override void Open()
    {
        Enter();
        try
        {
            if (IsConnected) { EnsureUnchanged(); return; }
            if (_opened is not null) throw new InvalidOperationException("The previous serial release is unresolved.");
            var config = ConfigurationNow;
            if (config.Timeout is < 1 or > 60000 || config.Baud <= 0) throw new ArgumentException("Use a positive baud rate and a timeout of 1..60000 ms.");
            bool mock = SupportsMockSerialEndpoint(config.Address);
            if (!mock && !config.Physical) throw new InvalidOperationException("EnablePhysicalPort is required before opening a physical resource.");
            var claim = mock ? null : SerialEndpointOwnership.Acquire(config.Address);
            if (claim is not null && _stationDataDirectory is { } directory)
            {
                try { _stationClaim = StationSerialClaim.Begin(directory, config.Address, claim.Generation); }
                catch { claim.RecordCloseTerminal(released: true); throw; }
            }
            _claim = claim;
            _opened = config;
            base.Open();
        }
        finally { Leave(); }
    }
    private void EnsureUnchanged()
    { if (_opened != ConfigurationNow) throw new InvalidOperationException("Serial configuration changed while open; close before applying it."); }
    private LineSession Session()
    {
        EnsureUnchanged(); var config = _opened ?? throw new InvalidOperationException("Open the DUT resource first.");
        if (_openAttemptFailed) throw new InvalidOperationException("The previous serial open failed; release and confirm its peer boundary before reopening.");
        if (_session is not null) return _session;
        // Lazy OS port initialization is outside the checked transfer deadline. The DUT
        // may be attached at a prompt. No flush/discard is used as peer-boundary evidence.
        IBoundedBytePort port;
        if (_testPortFactory is not null)
        {
            // Internal deterministic seam; serialized/public construction always uses the real adapter or shared mock.
            try { port = _testPortFactory(config.Address, config.Baud) ?? throw new InvalidOperationException("Missing test port."); }
            catch { _openAttemptFailed = true; _testOpenUnresolved = true; MarkUncertain(); throw; }
        }
        else if (SupportsMockSerialEndpoint(config.Address))
        {
            port = new MockPort();
        }
        else
        {
            var serial = new SerialPort(config.Address, config.Baud, Parity.None, 8, StopBits.One) { Handshake = Handshake.None };
            try { serial.Open(); port = new PhysicalPort(serial); }
            catch
            {
                _openAttemptFailed = true; MarkUncertain();
                try { serial.Dispose(); } catch { _failedOpeningPort = serial; }
                throw;
            }
        }
        return _session = new LineSession(port, new(128, 512, OneReplyPerRequest: true));
    }
    private T Exchange<T>(string command, Func<string, T> decode, CancellationToken stop)
    {
        Enter();
        try
        {
            stop.ThrowIfCancellationRequested();
            if (!IsConnected) throw new InvalidOperationException("Open the serial DUT resource first.");
            try
            {
                long start = Stopwatch.GetTimestamp();
                var session = Session(); // OS open is not interruptible; recheck before any command.
                stop.ThrowIfCancellationRequested();
                var remaining = TimeSpan.FromMilliseconds(_opened!.Timeout) - Stopwatch.GetElapsedTime(start);
                if (remaining <= TimeSpan.Zero) throw new TimeoutException("The serial operation deadline elapsed during port initialization; no command was sent.");
                return decode(session.Exchange(command, remaining, stop));
            }
            catch (LineExchangeException error) { if (error.DispatchAttempted || _session?.Quarantined == true) MarkUncertain(); throw; }
        }
        finally { Leave(); }
    }
    public DutIdentity ReadIdentity(CancellationToken stop = default) => Exchange("*IDN?", DutProtocol.Identity, stop);
    public bool Ping(CancellationToken stop = default) => Exchange("PING", DutProtocol.Pong, stop);
    public DutStatus ReadStatus(CancellationToken stop = default) => Exchange("STATUS?", DutProtocol.Status, stop);
    public double ReadCurrentAmperes(CancellationToken stop = default) => Exchange("SENSOR:CURRENT?", DutProtocol.Current, stop);
    public uint ReadCounter(CancellationToken stop = default) => Exchange("COUNTER?", DutProtocol.Counter, stop);
    private void MarkUncertain() { _claim?.MarkUncertain(); _lastUncertainGeneration = _claim?.Generation; }
    public override void Close()
    {
        // A concurrent closer is refused before changing ownership. The accepted
        // operation retains the endpoint until terminal; callers can retry Close.
        Enter();
        try
        {
            try
            {
                if (_testOpenUnresolved) throw new InvalidOperationException("Port factory failed without actual release evidence.");
                _session?.JoinClose(); _failedOpeningPort?.Dispose(); _failedOpeningPort = null;
            }
            catch { _claim?.RecordCloseTerminal(released: false); throw; }
            try
            {
                if (_stationClaim is { } stationClaim && _claim is { } claim)
                {
                    if (claim.Generation == _lastUncertainGeneration) stationClaim.RetainFenceAfterRelease();
                    else stationClaim.CloseCleanly();
                }
            }
            finally
            {
                _claim?.RecordCloseTerminal(released: true);
                _stationClaim = null;
                _session = null; _claim = null; _opened = null; _openAttemptFailed = false;
                if (IsConnected) base.Close();
            }
        }
        finally { Leave(); }
    }
    private sealed class PhysicalPort(SerialPort port) : IBoundedBytePort
    {
        public int? BufferedByteCount => port.BytesToRead;
        private static int Milliseconds(TimeSpan remaining)
        { var ms = (int)Math.Min(60000, Math.Floor(remaining.TotalMilliseconds)); return ms > 0 ? ms : throw new TimeoutException("No whole provider millisecond remains."); }
        public int Write(ReadOnlySpan<byte> buffer, TimeSpan remaining)
        { port.WriteTimeout = Milliseconds(remaining); var copy = buffer.ToArray(); port.Write(copy, 0, copy.Length); return copy.Length; }
        public int Read(Span<byte> buffer, TimeSpan remaining)
        { port.ReadTimeout = Milliseconds(remaining); var copy = new byte[buffer.Length]; int count = port.Read(copy, 0, copy.Length); copy.AsSpan(0, count).CopyTo(buffer); return count; }
        public void Dispose() => port.Dispose();
    }
    private sealed class MockPort : IBoundedBytePort
    {
        private readonly List<byte> _request = []; private readonly Queue<byte> _reply = [];
        public int? BufferedByteCount => _reply.Count;
        public int Write(ReadOnlySpan<byte> buffer, TimeSpan remaining)
        {
            foreach (byte b in buffer)
            {
                if (b != 10)
                {
                    _request.Add(b);
                }
                else { foreach (byte reply in Encoding.ASCII.GetBytes(DutProtocol.MockReply(Encoding.ASCII.GetString([.. _request])) + "\n")) _reply.Enqueue(reply); _request.Clear(); }
            }
            return buffer.Length;
        }
        public int Read(Span<byte> buffer, TimeSpan remaining)
        { int count = 0; while (count < buffer.Length && _reply.TryDequeue(out var b)) buffer[count++] = b; return count; }
        public void Dispose() { _request.Clear(); _reply.Clear(); }
    }
}
