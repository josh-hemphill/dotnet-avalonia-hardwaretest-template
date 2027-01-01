using Serilog.Events;

namespace HardwareTest.OpenTap.Host.Worker;

/// Finds the level of each stderr line of one Worker, so that its warnings and errors
/// reach the Operator log. Everything else stays at Debug.
internal sealed class WorkerLogRelay
{
    private LogEventLevel _entry = LogEventLevel.Debug;
    private bool _afterHeader;

    internal LogEventLevel LevelOf(string line)
    {
        if (HeaderLevel(line) is { } level)
        {
            _entry = level;
            _afterHeader = true;
            return level;
        }

        // An exception follows its entry: one line with its type, then indented or "---" lines.
        // Plugins also print here. Their text must not inherit the level of an earlier entry.
        var continues = _afterHeader || char.IsWhiteSpace(line, 0) || line.StartsWith("---", StringComparison.Ordinal);
        _afterHeader = false;
        return continues ? _entry : LogEventLevel.Debug;
    }

    /// Reads "HH:mm:ss.fff [WRN] ", the start of each entry in the Worker's output template.
    private static LogEventLevel? HeaderLevel(string line)
    {
        const int level = 14;
        if (line.Length < level + 4 || line[2] != ':' || line[5] != ':' || line[8] != '.'
            || line[level - 1] != '[' || line[level + 3] != ']')
        {
            return null;
        }

        return line.Substring(level, 3) switch
        {
            "WRN" => LogEventLevel.Warning,
            // Fatal to the Worker, not to the Operator.
            "ERR" or "FTL" => LogEventLevel.Error,
            _ => LogEventLevel.Debug,
        };
    }
}
