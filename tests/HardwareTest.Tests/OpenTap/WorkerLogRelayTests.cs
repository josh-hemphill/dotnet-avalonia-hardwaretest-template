using HardwareTest.OpenTap.Host.Worker;
using Serilog.Events;
using Xunit;

namespace HardwareTest.Tests.OpenTap;

public sealed class WorkerLogRelayTests
{
    [Fact]
    public void Warnings_and_errors_keep_their_level_with_their_exception_lines()
    {
        var relay = new WorkerLogRelay();
        (string Line, LogEventLevel Level)[] output =
        [
            ("   at Something.Before.Any.Entry()", LogEventLevel.Debug),
            ("10:00:00.000 [INF] Ready", LogEventLevel.Debug),
            ("10:00:00.001 [WRN] Trace stopped.", LogEventLevel.Warning),
            ("System.IO.IOException: disk", LogEventLevel.Warning),
            (" ---> System.Exception: cause", LogEventLevel.Warning),
            ("   at A.B()", LogEventLevel.Warning),
            ("--- End of stack trace from previous location ---", LogEventLevel.Warning),
            ("plugin text", LogEventLevel.Debug),
            ("   indented plugin text", LogEventLevel.Debug),
            ("--- plugin heading", LogEventLevel.Debug),
            ("10:00:00.002 [ERR] Failed", LogEventLevel.Error),
            ("10:00:00.003 [INF] Next", LogEventLevel.Debug),
            ("   at Not.An.Error()", LogEventLevel.Debug),
            ("10:00:00.004 [FTL] OpenTAP worker failed.", LogEventLevel.Error),
            ("10:00:00.005 [DBG] detail", LogEventLevel.Debug),
            ("[WRN]", LogEventLevel.Debug),
            ("x", LogEventLevel.Debug),
        ];
        Assert.All(output, entry => Assert.Equal(entry.Level, relay.LevelOf(entry.Line)));
    }
}
