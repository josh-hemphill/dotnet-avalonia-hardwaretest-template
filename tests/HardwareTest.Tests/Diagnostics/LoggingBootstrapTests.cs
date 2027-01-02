using System.Diagnostics;
using System.Diagnostics.Eventing.Reader;
using System.Net;
using System.Net.Sockets;
using System.Runtime.Versioning;
using System.Text;
using HardwareTest.Core.Logging;
using HardwareTest.Core.Settings;
using HardwareTest.Tests.Fixtures;
using Serilog;
using Serilog.Core;
using Serilog.Events;
using Xunit;

namespace HardwareTest.Tests.Diagnostics;

// Replaces the process-wide logger, so nothing may run beside it.
[Collection("OpenTapSerial")]
public sealed class LoggingBootstrapTests
{
    [Fact]
    public void Level_from_the_loaded_settings_replaces_the_startup_level()
    {
        using var root = new TempDataDirectory();
        var (logger, ring) = (Log.Logger, RingBufferSink.Shared);
        try
        {
            using var logging = LoggingBootstrap.Initialize(new AppSettings(), root.Path);
            Assert.False(Log.IsEnabled(LogEventLevel.Debug));
            _ = logging.ApplySettings(new AppSettings { LogMinimumLevel = "Debug" });
            Assert.True(Log.IsEnabled(LogEventLevel.Debug));
            _ = logging.ApplySettings(new AppSettings { LogMinimumLevel = "Warning" });
            Assert.False(Log.IsEnabled(LogEventLevel.Information));
            Assert.Contains("Log level changes from \"Debug\" to \"Warning\"", RingBufferSink.Shared!.DrainText());
            _ = logging.ApplySettings(new AppSettings { LogMinimumLevel = "unknown" });
            Assert.True(Log.IsEnabled(LogEventLevel.Information));
            _ = logging.ApplySettings(new AppSettings { LogMinimumLevel = "Error" });
            _ = logging.ApplySettings(new AppSettings { LogMinimumLevel = "9" });
            Assert.True(Log.IsEnabled(LogEventLevel.Information));
        }
        finally
        {
            Log.Logger = logger;
            RingBufferSink.Shared = ring;
        }
    }

    [Fact]
    public async Task Saved_syslog_setting_sends_the_log_and_its_last_entry_before_closing()
    {
        if (OperatingSystem.IsWindows()) Assert.Skip("Windows uses the Event Log instead of syslog.");
        using var server = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var settings = new AppSettings
        {
            LogMinimumLevel = "Debug",
            EnableSyslogOnUnix = true,
            // Usually IPv6 first, but the server listens on IPv4 only.
            SyslogHost = "localhost",
            SyslogPort = ((IPEndPoint)server.Client.LocalEndPoint!).Port,
        };
        await WithLogging(async logging =>
        {
            await logging.ApplySettings(settings);
            Log.Debug("only for the log files");
            Log.Error("last entry");
        });

        var received = new List<string>();
        while (received.Count == 0 || !received[^1].Contains("last entry", StringComparison.Ordinal))
            received.Add(Encoding.UTF8.GetString((await server.ReceiveAsync(timeout.Token)).Buffer));
        Assert.Contains(received, message => message.Contains("Operator also writes its log to", StringComparison.Ordinal));
        Assert.Contains("HardwareTest", received[^1]);
        Assert.DoesNotContain(received, message => message.Contains("only for the log files", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("", 514, "The syslog host is empty.")]
    [InlineData("127.0.0.1", 0, "The syslog port must be from 1 to 65535.")]
    [InlineData("127.0.0.1", 70000, "The syslog port must be from 1 to 65535.")]
    public async Task Unusable_syslog_server_is_a_warning_and_nothing_else(string host, int port, string reason)
    {
        if (OperatingSystem.IsWindows()) Assert.Skip("Windows uses the Event Log instead of syslog.");
        await WithLogging(async logging =>
        {
            await logging.ApplySettings(new AppSettings { EnableSyslogOnUnix = true, SyslogHost = host, SyslogPort = port });
            Log.Information("still logging");
            var text = RingBufferSink.Shared!.DrainText();
            Assert.Contains($"WRN] () Operator cannot write its log to syslog at {host}:{port}: {reason} Its log files", text);
            Assert.DoesNotContain("Exception", text);
            Assert.Contains("still logging", text);
        });
    }

    [Fact]
    public async Task System_log_stays_off_by_default()
        => await WithLogging(async logging =>
        {
            await logging.ApplySettings(new AppSettings());
            Assert.DoesNotContain("writes its log to", RingBufferSink.Shared!.DrainText());
        });

    [Fact]
    public void Unregistered_event_source_names_the_administrator_command()
    {
        if (!OperatingSystem.IsWindows()) Assert.Skip("Requires the Windows Event Log.");
        var source = "HardwareTest-" + Guid.NewGuid().ToString("N");
        var error = Assert.Throws<InvalidOperationException>(() => OpenEventLog(source));
        Assert.Contains("New-EventLog -LogName Application -Source " + source, error.Message);
    }

    [Fact]
    public async Task Registered_event_source_receives_entries()
    {
        const string reason = "Registers an event source, so it only runs on Windows, as administrator, on a CI machine.";
        if (Environment.GetEnvironmentVariable("CI") is not "true" || !Environment.IsPrivilegedProcess) Assert.Skip(reason);
        if (!OperatingSystem.IsWindows())
        {
            Assert.Skip(reason);
            return;
        }
        var source = "HardwareTest-" + Guid.NewGuid().ToString("N");
        EventLog.CreateEventSource(source, "Application");
        try
        {
            using (var target = OpenEventLog(source))
            {
                target.Debug("only for the log files");
                target.Information("first entry");
                target.Error("last entry");
            }

            var entries = ReadApplicationLog(source);
            for (var attempt = 0; entries.Count < 2 && attempt < 50; attempt++)
            {
                await Task.Delay(200);
                entries = ReadApplicationLog(source);
            }
            Assert.Equal(2, entries.Count);
            Assert.Contains("first entry", entries[0]);
            Assert.Contains("last entry", entries[1]);
        }
        finally
        {
            EventLog.DeleteEventSource(source);
        }
    }

    [SupportedOSPlatform("windows")]
    private static List<string> ReadApplicationLog(string source)
    {
        using var reader = new EventLogReader(new EventLogQuery("Application", PathType.LogName, $"*[System/Provider/@Name='{source}']"));
        var entries = new List<string>();
        while (reader.ReadEvent() is { } entry)
            using (entry) entries.Add(entry.ToXml());
        return entries;
    }

    private static Logger OpenEventLog(string source)
        => OperatingSystem.IsWindows() ? SystemLogSink.OpenEventLog(source) : throw new PlatformNotSupportedException();

    private static async Task WithLogging(Func<LoggingBootstrap, Task> test)
    {
        using var root = new TempDataDirectory();
        var (logger, ring) = (Log.Logger, RingBufferSink.Shared);
        try
        {
            using var logging = LoggingBootstrap.Initialize(new AppSettings(), root.Path);
            await test(logging);
        }
        finally
        {
            Log.Logger = logger;
            RingBufferSink.Shared = ring;
        }
    }
}
