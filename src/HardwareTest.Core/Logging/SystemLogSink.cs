using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Runtime.Versioning;
using System.Security;
using HardwareTest.Core.Settings;
using Serilog;
using Serilog.Core;
using Serilog.Events;

namespace HardwareTest.Core.Logging;

/// Passes log events on to the Windows Event Log or a syslog server once the station settings are known.
/// Connecting can wait for a name server, so it runs in the background. A failure is a warning in Operator's
/// own log and never affects Operator. Debug entries stay in the log files: they can carry instrument traffic,
/// and the destination is shared or remote.
internal sealed class SystemLogSink : ILogEventSink, IDisposable
{
    internal const string EventSource = "HardwareTest";
    /// Enough to send the last entries, short enough not to hold up closing Operator.
    private static readonly TimeSpan CloseWait = TimeSpan.FromSeconds(1);

    private readonly object _sync = new();
    private Logger? _target;
    private bool _started;
    private bool _closed;

    public void Emit(LogEvent logEvent) => Volatile.Read(ref _target)?.Write(logEvent);

    /// Connects at most once. The returned task never fails.
    public Task Connect(AppSettings settings)
    {
        string name;
        Func<(Logger Target, string Name)> open;
        if (OperatingSystem.IsWindows())
        {
            if (!settings.EnableOsEventSink) return Task.CompletedTask;
            name = "the Windows Event Log";
            open = () => OperatingSystem.IsWindows() ? (OpenEventLog(EventSource), name) : throw new PlatformNotSupportedException();
        }
        else
        {
            if (!settings.EnableSyslogOnUnix) return Task.CompletedTask;
            var (host, port) = (settings.SyslogHost?.Trim(), settings.SyslogPort);
            name = $"syslog at {host}:{port}";
            open = () =>
            {
                var (target, address) = OpenSyslog(host, port);
                var resolved = address.ToString() == host ? "" : $" ({address})";
                return (target, $"{name}{resolved} over UDP, which does not confirm that anything arrives");
            };
        }

        lock (_sync)
        {
            if (_started || _closed) return Task.CompletedTask;
            _started = true;
        }
        // A crash ends the process without disposing the logger. Crash handlers installed earlier log first.
        AppDomain.CurrentDomain.UnhandledException += OnUnhandledException;
        return Task.Run(() => Open(name, open));
    }

    private void Open(string name, Func<(Logger Target, string Name)> open)
    {
        try
        {
            var (target, connected) = open();
            lock (_sync)
            {
                if (_closed) { target.Dispose(); return; }
                Volatile.Write(ref _target, target);
            }
            Log.Information("Operator also writes its log to {SystemLog:l}.", connected);
        }
        catch (Exception error)
        {
            // The message of these says what to correct. A stack trace at every start would only hide it.
            var expected = error is InvalidOperationException or SocketException;
            Log.Warning(expected ? null : error,
                "Operator cannot write its log to {SystemLog:l}: {Reason:l}. Its log files are not affected.", name, error.Message.TrimEnd('.'));
        }
    }

    [SupportedOSPlatform("windows")]
    internal static Logger OpenEventLog(string source)
    {
        // Without a registered source, Windows refuses each entry and the sink hides that.
        string? log;
        try { log = EventLog.SourceExists(source) ? EventLog.LogNameFromSourceName(source, ".") : null; }
        // Windows says this when it finds no source in the logs that an ordinary account can read.
        catch (SecurityException) { log = null; }
        if (string.IsNullOrEmpty(log))
        {
            throw new InvalidOperationException($"The event source {source} is not registered (an administrator registers it "
                + $"once in Windows PowerShell with New-EventLog -LogName Application -Source {source})");
        }
        if (!string.Equals(log, "Application", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException($"The event source {source} belongs to the log {log}, not to Application.");

        return new LoggerConfiguration().MinimumLevel.Information()
            .WriteTo.EventLog(source: source, logName: "Application", manageEventSource: false)
            .CreateLogger();
    }

    private static (Logger Target, IPAddress Address) OpenSyslog(string? host, int port)
    {
        if (string.IsNullOrEmpty(host)) throw new InvalidOperationException("The syslog host is empty.");
        if (port is < 1 or > IPEndPoint.MaxPort) throw new InvalidOperationException("The syslog port must be from 1 to 65535.");
        // The sink would take the first address. For localhost that is often IPv6, where few syslog services listen.
        var addresses = Dns.GetHostAddresses(host);
        var address = addresses.FirstOrDefault(item => item.AddressFamily == AddressFamily.InterNetwork) ?? addresses.FirstOrDefault()
            ?? throw new InvalidOperationException("The syslog host has no address.");
        var target = new LoggerConfiguration().MinimumLevel.Information()
            .WriteTo.UdpSyslog(address.ToString(), port: port, appName: "HardwareTest", format: Serilog.Sinks.Syslog.SyslogFormat.RFC5424)
            .CreateLogger();
        return (target, address);
    }

    private void OnUnhandledException(object sender, UnhandledExceptionEventArgs args) => Dispose();

    /// Sends what is still queued.
    public void Dispose()
    {
        Logger? target;
        lock (_sync)
        {
            _closed = true;
            target = _target;
            Volatile.Write(ref _target, null);
        }
        AppDomain.CurrentDomain.UnhandledException -= OnUnhandledException;
        if (target is null) return;
        try { _ = Task.Run(target.Dispose).Wait(CloseWait); }
        catch { /* Operator closes even when its last entries cannot be sent. */ }
    }
}
