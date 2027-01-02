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
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Unhandled_exception_is_one_fatal_entry_with_or_without_a_dossier(bool dossiers)
    {
        var crash = new InvalidOperationException("background crash");
        var events = Record(dossiers, () => CrashHandler.OnUnhandledException(crash));

        var fatal = Assert.Single(events, item => item.Level == LogEventLevel.Fatal);
        Assert.Same(crash, fatal.Exception);
        Assert.Equal(dossiers ? [LogEventLevel.Error] : [], DossierLevels(events));
    }

    [Fact]
    public void Recovered_exception_stays_a_warning()
    {
        var events = Record(true, () => CrashHandler.Capture(new InvalidOperationException("recovered"), isFatal: false, source: "test"));

        Assert.Equal([LogEventLevel.Warning], DossierLevels(events));
        Assert.DoesNotContain(events, item => item.Level >= LogEventLevel.Error);
    }

    private static LogEventLevel[] DossierLevels(List<LogEvent> events)
        => [.. events.Where(item => item.MessageTemplate.Text.StartsWith("Crash dossier written", StringComparison.Ordinal)).Select(item => item.Level)];

    private static List<LogEvent> Record(bool dossiers, Action action)
    {
        var root = Directory.CreateTempSubdirectory("ht-crash-log-").FullName;
        var store = new SettingsStore(root);
        var sink = new ListSink();
        var logger = Log.Logger;
        try
        {
            store.AppSettings.CrashEnabled = dossiers;
            CrashHandler.Configure(store, BuildInfo.FromEntryAssembly());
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
        public List<LogEvent> Events { get; } = [];
        public void Emit(LogEvent logEvent) => Events.Add(logEvent);
    }
}
