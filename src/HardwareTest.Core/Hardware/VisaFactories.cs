using System.Globalization;

namespace HardwareTest.Core.Hardware;

/// Scripted SCPI responses for demos and CI without a vendor VISA runtime.
public sealed class MockVisaSession : IVisaSession
{
    private readonly Dictionary<string, string> _responses;
    private readonly object _sync = new();
    private double _phase;

    public MockVisaSession(string resourceName, IReadOnlyDictionary<string, string>? responses = null)
    {
        ResourceName = resourceName;
        _responses = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["*IDN?"] = "MOCK,HardwareTestDemo,SN-0001,1.0",
            ["*OPC?"] = "1",
            ["SYST:ERR?"] = "0,\"No error\"",
        };

        if (responses is not null)
        {
            foreach (var pair in responses)
            {
                _responses[pair.Key] = pair.Value;
            }
        }
    }

    public string ResourceName { get; }

    public int IoTimeoutMilliseconds { get; set; } = IviVisaSessionFactory.DefaultIoTimeoutMilliseconds;

    public Task WriteAsync(string command, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Task.CompletedTask;
    }

    public Task<string> QueryAsync(string command, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var key = command.Trim();
        lock (_sync)
        {
            if (_responses.TryGetValue(key, out var response))
            {
                return Task.FromResult(response);
            }

            // Explicit alpha demo replies; these are simulated values, never device qualification.
            if (key == ":MEAS:VOLT:DC? DEF,DEF")
            {
                return Task.FromResult(ResourceName switch
                {
                    "MOCK::AGILENT-OVERLOAD" => "+9.90000000E+37",
                    "MOCK::AGILENT-ZERO" => "+0.00000000E+00",
                    _ => "+1.25000000E+00"
                });
            }

            if (key == ":VOLT:DC:NPLC?") return Task.FromResult("1");
            if (key.Equals(":SOUR:FREQ?", StringComparison.OrdinalIgnoreCase) || key.Equals(":MEASure:FREQuency?", StringComparison.OrdinalIgnoreCase)) return Task.FromResult("1000");
            if (key.StartsWith(":MEASure:VPP? CHAN", StringComparison.OrdinalIgnoreCase)) return Task.FromResult("1.25");
            if (key.StartsWith(":MEAS:VOLT", StringComparison.OrdinalIgnoreCase) || key.StartsWith("MEAS:VOLT", StringComparison.OrdinalIgnoreCase)
                || key.StartsWith("READ?", StringComparison.OrdinalIgnoreCase))
            {
                _phase += 0.2;
                var value = 1.0 + (Math.Sin(_phase) * 0.25);
                return Task.FromResult(value.ToString("F6", CultureInfo.InvariantCulture));
            }
        }

        return Task.FromResult(string.Empty);
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}

public sealed class MockVisaSessionFactory(VisaSessionGate gate) : IVisaSessionFactory
{
    private readonly VisaSessionGate _gate = gate;

    public Task<IVisaSession> OpenAsync(string resourceName, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        IVisaSession session = new TracingVisaSession(new MockVisaSession(resourceName), _gate);
        return Task.FromResult(session);
    }
}

/// Opens real IVI VISA message-based sessions when a vendor runtime is installed.
public sealed class IviVisaSessionFactory : IVisaSessionFactory
{
    public const int DefaultIoTimeoutMilliseconds = 5000;
    public const int MinIoTimeoutMilliseconds = 100;
    public const int MaxIoTimeoutMilliseconds = 120_000;

    private readonly VisaSessionGate _gate;
    private readonly Func<string, Ivi.Visa.IVisaSession> _open;
    private readonly int _ioTimeoutMilliseconds;

    public IviVisaSessionFactory(VisaSessionGate gate, int ioTimeoutMilliseconds = DefaultIoTimeoutMilliseconds)
        : this(gate, Ivi.Visa.GlobalResourceManager.Open, ioTimeoutMilliseconds)
    {
    }

    internal IviVisaSessionFactory(VisaSessionGate gate, Func<string, Ivi.Visa.IVisaSession> open,
        int ioTimeoutMilliseconds = DefaultIoTimeoutMilliseconds)
    {
        _gate = gate;
        _open = open;
        _ioTimeoutMilliseconds = Math.Clamp(ioTimeoutMilliseconds, MinIoTimeoutMilliseconds, MaxIoTimeoutMilliseconds);
    }

    public Task<IVisaSession> OpenAsync(string resourceName, CancellationToken cancellationToken = default)
        => _gate.RunAsync(token => Task.FromResult(Open(resourceName, token)), cancellationToken);

    private IVisaSession Open(string resourceName, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        try
        {
            var raw = _open(resourceName);
            try
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (raw is not Ivi.Visa.IMessageBasedSession messageSession)
                    throw new InvalidOperationException($"Resource '{resourceName}' is not a message-based VISA session.");

                messageSession.TimeoutMilliseconds = _ioTimeoutMilliseconds;
                messageSession.SendEndEnabled = true;
                messageSession.TerminationCharacter = (byte)'\n';
                messageSession.TerminationCharacterEnabled = true;
                var session = new TracingVisaSession(new IviMessageVisaSession(messageSession), _gate);
                cancellationToken.ThrowIfCancellationRequested();
                return session;
            }
            catch
            {
                // Preserve the failed or canceled open even when vendor cleanup also fails.
                try { raw.Dispose(); } catch (Exception) { }
                throw;
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            throw new InvalidOperationException(
                $"Failed to open VISA resource '{resourceName}'. Ensure a vendor VISA runtime is installed, or enable UseMockVisa.",
                ex);
        }
    }
}

internal sealed class IviMessageVisaSession(Ivi.Visa.IMessageBasedSession session) : IVisaSession, IBoundedVisaQuery
{
    private const int MaximumResponseBytes = 1_048_576;
    private readonly Ivi.Visa.IMessageBasedSession _session = session;

    public string ResourceName { get; } = session.ResourceName;

    public int IoTimeoutMilliseconds
    {
        get => _session.TimeoutMilliseconds;
        set => _session.TimeoutMilliseconds = Math.Clamp(
            value,
            IviVisaSessionFactory.MinIoTimeoutMilliseconds,
            IviVisaSessionFactory.MaxIoTimeoutMilliseconds);
    }

    public Task WriteAsync(string command, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var payload = command.EndsWith('\n') ? command : command + "\n";
        _session.RawIO.Write(System.Text.Encoding.UTF8.GetBytes(payload));
        cancellationToken.ThrowIfCancellationRequested();
        return Task.CompletedTask;
    }

    public bool SupportsBoundedQuery => true;

    public Task<string> QueryAsync(string command, CancellationToken cancellationToken = default)
        => QueryCompleteMessageAsync(command, MaximumResponseBytes, MaximumResponseBytes, cancellationToken);

    public Task<string> QueryBoundedAsync(string command, int maxBytes, CancellationToken cancellationToken)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(maxBytes, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(maxBytes, MaximumResponseBytes);
        // A declared operation limit applies to the body. Allow a CR/LF terminator on the wire.
        return QueryCompleteMessageAsync(command, maxBytes, maxBytes + 2, cancellationToken);
    }

    private Task<string> QueryCompleteMessageAsync(string command, int maxBodyBytes, int maxMessageBytes, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var payload = command.EndsWith('\n') ? command : command + "\n";
        _session.RawIO.Write(System.Text.Encoding.UTF8.GetBytes(payload));
        cancellationToken.ThrowIfCancellationRequested();
        var bytes = _session.RawIO.Read(maxMessageBytes + 1L, out var status);
        if (bytes.Length > maxMessageBytes || status is not (Ivi.Visa.ReadStatus.EndReceived or Ivi.Visa.ReadStatus.TerminationCharacterEncountered))
        {
            throw new IOException("VISA response exceeded the complete-message bound. Close the connection and resynchronize before retrying.");
        }
        var length = bytes.Length;
        while (length > 0 && bytes[length - 1] is (byte)'\r' or (byte)'\n') length--;
        if (length > maxBodyBytes) throw new IOException("VISA response exceeded the operation response bound.");
        var response = new System.Text.UTF8Encoding(false, true).GetString(bytes, 0, length);
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult(response);
    }

    public ValueTask DisposeAsync()
    {
        _session.Dispose();
        return ValueTask.CompletedTask;
    }
}

/// Chooses mock or real VISA based on settings.
public sealed class ConfigurableVisaSessionFactory(bool useMock, VisaSessionGate gate) : IVisaSessionFactory
{
    private readonly IVisaSessionFactory _inner = useMock
            ? new MockVisaSessionFactory(gate)
            : new IviVisaSessionFactory(gate);

    public Task<IVisaSession> OpenAsync(string resourceName, CancellationToken cancellationToken = default)
        => _inner.OpenAsync(resourceName, cancellationToken);
}
