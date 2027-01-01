using HardwareTest.Core.Logging;
using HardwareTest.Core.Settings;
using HardwareTest.Tests.Fixtures;
using Serilog;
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
            logging.SetMinimumLevel("Debug");
            Assert.True(Log.IsEnabled(LogEventLevel.Debug));
            logging.SetMinimumLevel("Warning");
            Assert.False(Log.IsEnabled(LogEventLevel.Information));
            Assert.Contains("Log level changes from \"Debug\" to \"Warning\"", RingBufferSink.Shared!.DrainText());
            logging.SetMinimumLevel("unknown");
            Assert.True(Log.IsEnabled(LogEventLevel.Information));
            logging.SetMinimumLevel("Error");
            logging.SetMinimumLevel("9");
            Assert.True(Log.IsEnabled(LogEventLevel.Information));
        }
        finally
        {
            Log.Logger = logger;
            RingBufferSink.Shared = ring;
        }
    }
}
