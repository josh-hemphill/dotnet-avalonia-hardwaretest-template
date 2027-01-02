using HardwareTest.Core.Crash;
using HardwareTest.Core.Diagnostics;
using HardwareTest.Core.Settings;
using HardwareTest.Crash;
using Serilog;
using Serilog.Core;
using Serilog.Events;
using Xunit;

namespace HardwareTest.ViewModels.Tests;

// Replaces the process-wide logger, so nothing may run beside it.
[Collection("OpenTAP catalog fixtures")]
public sealed class CrashHandlerLogTests
{
    private const string SafeStop = "safe stop";
    private const string Dossier = "Crash dossier written";
    private const string Ended = "Application terminated unexpectedly";

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Crash_attempts_the_safe_stop_first_and_ends_with_one_fatal_entry(bool dossiers)
    {
        var crash = new InvalidOperationException("background crash");
        var events = Record(dossiers, () => CrashHandler.OnUnhandledException(crash));

        (string, LogEventLevel)[] expected = dossiers
            ? [(SafeStop, LogEventLevel.Information), (Dossier, LogEventLevel.Error), (Ended, LogEventLevel.Fatal)]
            : [(SafeStop, LogEventLevel.Information), (Ended, LogEventLevel.Fatal)];
        Assert.Equal(expected, events.Select(item => (item.Text, item.Event.Level)));
        Assert.Same(crash, events[^1].Event.Exception);
    }

    [Fact]
    public void Recovered_exception_is_a_warning_without_a_safe_stop()
    {
        var events = Record(true, () => CrashHandler.Capture(new InvalidOperationException("recovered"), isFatal: false, source: "test"));

        var (text, entry) = Assert.Single(events);
        Assert.Equal((Dossier, LogEventLevel.Warning), (text, entry.Level));
    }

    /// The entries above, in order. Leftover work of other tests may also write to the shared logger.
    private static List<(string Text, LogEvent Event)> Record(bool dossiers, Action action)
    {
        var root = Directory.CreateTempSubdirectory("ht-crash-log-").FullName;
        var store = new SettingsStore(root);
        var sink = new ListSink();
        var logger = Log.Logger;
        try
        {
            store.AppSettings.CrashEnabled = dossiers;
            CrashHandler.Configure(store, BuildInfo.FromEntryAssembly(), safeStop: () =>
            {
                Log.Information(SafeStop);
                return SafeStopOutcome.Failed;
            });
            Log.Logger = new LoggerConfiguration().MinimumLevel.Verbose().WriteTo.Sink(sink).CreateLogger();
            action();
            return sink.Events;
        }
        finally
        {
            Log.Logger = logger;
            store.AppSettings.CrashEnabled = false;
            CrashHandler.Configure(store, BuildInfo.FromEntryAssembly());
            Directory.Delete(root, recursive: true);
        }
    }

    private sealed class ListSink : ILogEventSink
    {
        private readonly List<(string, LogEvent)> _events = [];

        public List<(string Text, LogEvent Event)> Events { get { lock (_events) return [.. _events]; } }

        public void Emit(LogEvent logEvent)
        {
            string[] known = [SafeStop, Dossier, Ended];
            if (known.FirstOrDefault(text => logEvent.MessageTemplate.Text.StartsWith(text, StringComparison.Ordinal)) is { } text)
                lock (_events) _events.Add((text, logEvent));
        }
    }
}
