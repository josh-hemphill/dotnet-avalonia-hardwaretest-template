using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using Serilog;

namespace HardwareTest.Core.Hardware;

/// Opt-in record of the messages exchanged with instruments during one run.
/// Recording never throws, never waits for the disk and never changes an exchange. Callers only
/// queue a capped copy; one background thread owns the file and gives up after the first file error.
public sealed class InstrumentIoTrace : IDisposable
{
    public const string FileName = "instrument-io.txt";
    /// The part before the last rollover, so a long run keeps its most recent messages.
    public const string PreviousFileName = "instrument-io.previous.txt";

    internal const int MaximumTextLength = 2048;
    internal const int MaximumByteLength = 256;
    internal const int QueueCapacity = 2048;
    private const long DefaultMaximumFileBytes = 4L * 1024 * 1024;
    /// Long enough to finish an ordinary file, short enough not to delay a safety stop.
    private static readonly TimeSpan CloseWait = TimeSpan.FromMilliseconds(250);

    private static InstrumentIoTrace? _active;

    private readonly BlockingCollection<Entry> _queue = new(QueueCapacity);
    private readonly string _directory;
    private readonly string _title;
    private readonly DateTimeOffset _started;
    private readonly long _startedTicks = Stopwatch.GetTimestamp();
    private readonly Func<bool>? _hasSpace;
    private readonly Func<string, Stream> _open;
    private readonly long _maximumFileBytes;
    private readonly ILogger _logger;
    private readonly Thread _writer;
    private long _exchanges;
    private long _dropped;
    private volatile bool _stopped;

    private readonly record struct Entry(TimeSpan At, long Exchange, string Resource, string Text, long LostBefore);

    private InstrumentIoTrace(string directory, string title, DateTimeOffset started, Func<bool>? hasSpace,
        ILogger? logger, Func<string, Stream>? open, long maximumFileBytes)
    {
        _directory = directory;
        _title = title;
        _started = started.ToLocalTime();
        _hasSpace = hasSpace;
        _logger = logger ?? Log.ForContext<InstrumentIoTrace>();
        _open = open ?? (static path => new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete));
        _maximumFileBytes = maximumFileBytes;
        _writer = new Thread(WriteQueued) { IsBackground = true, Name = "Instrument I/O trace", Priority = ThreadPriority.BelowNormal };
    }

    /// Starts recording into a run folder. Returns null when that is not possible; the run goes on without a trace.
    public static InstrumentIoTrace? TryStart(string directory, string title, DateTimeOffset started,
        Func<bool>? hasSpace = null, ILogger? logger = null)
        => TryStart(directory, title, started, hasSpace, logger, null, DefaultMaximumFileBytes);

    internal static InstrumentIoTrace? TryStart(string directory, string title, DateTimeOffset started,
        Func<bool>? hasSpace, ILogger? logger, Func<string, Stream>? open, long maximumFileBytes)
    {
        try
        {
            var trace = new InstrumentIoTrace(directory, title, started, hasSpace, logger, open, maximumFileBytes);
            if (Interlocked.CompareExchange(ref _active, trace, null) is not null) return null;
            try { trace._writer.UnsafeStart(); }
            catch { _ = Interlocked.CompareExchange(ref _active, null, trace); throw; }
            return trace;
        }
        catch (Exception error)
        {
            Warn(logger, error, "Instrument I/O trace could not start. The run continues without it.");
            return null;
        }
    }

    /// Records what is about to be sent, so the last line names the message when an instrument never answers.
    public static Exchange Begin(string resource, string operation, string? message = null)
    {
        try
        {
            if (Volatile.Read(ref _active) is not { _stopped: false } trace) return default;
            var exchange = new Exchange(trace, Interlocked.Increment(ref trace._exchanges), resource, Stopwatch.GetTimestamp());
            trace.Add(exchange.Id, resource, message is null ? "> " + operation : $"> {operation} {Quote(message)}");
            return exchange;
        }
        catch { return default; }
    }

    /// Adds a heading, such as the step that sends the following messages.
    public static void Mark(string text)
    {
        try
        {
            if (Volatile.Read(ref _active) is { _stopped: false } trace) trace.Add(0, string.Empty, "-- " + Cap(text));
        }
        catch { /* A trace never affects the run. */ }
    }

    /// One recorded message. The default value records nothing.
    public readonly struct Exchange
    {
        private readonly InstrumentIoTrace? _trace;
        private readonly string _resource;
        private readonly long _began;
        internal long Id { get; }

        internal Exchange(InstrumentIoTrace trace, long id, string resource, long began)
        { _trace = trace; Id = id; _resource = resource; _began = began; }

        public void Complete(string? response = null)
        {
            if (_trace is null) return;
            try { End("<", response is null ? "done" : Quote(response)); }
            catch { /* A trace never affects the exchange. */ }
        }

        public void Complete(byte[] response)
        {
            if (_trace is null) return;
            try
            {
                var shown = Math.Min(response.Length, MaximumByteLength);
                End("<", $"{response.Length} bytes: {Convert.ToHexString(response, 0, shown)}{(shown < response.Length ? "…" : string.Empty)}");
            }
            catch { /* A trace never affects the exchange. */ }
        }

        public void Fail(Exception error)
        {
            if (_trace is null) return;
            try { End("!", $"{error.GetType().Name}: {Quote(error.Message)}"); }
            catch { /* A trace never hides the original failure. */ }
        }

        private void End(string direction, string text)
            => _trace!.Add(Id, _resource, string.Create(CultureInfo.InvariantCulture,
                $"{direction} {Stopwatch.GetElapsedTime(_began).TotalMilliseconds:F1} ms {text}"));
    }

    private void Add(long exchange, string resource, string text)
    {
        if (_stopped || _queue.IsAddingCompleted) return;
        // The next line that fits carries the count, so the file shows the gap where it happened.
        var lost = Interlocked.Exchange(ref _dropped, 0);
        if (!_queue.TryAdd(new Entry(Stopwatch.GetElapsedTime(_startedTicks), exchange, resource, text, lost)))
            _ = Interlocked.Add(ref _dropped, lost + 1);
    }

    private void WriteQueued()
    {
        StreamWriter? file = null;
        try
        {
            if (_hasSpace?.Invoke() == false)
            {
                _stopped = true;
                _logger.Warning("Instrument I/O trace skipped because disk space is low.");
                return;
            }

            _ = Directory.CreateDirectory(_directory);
            var path = Path.Combine(_directory, FileName);
            file = Open(path, out var written);
            var rollAt = _maximumFileBytes;
            foreach (var entry in _queue.GetConsumingEnumerable())
            {
                written += WriteLost(file, entry.At, entry.LostBefore);
                written += Write(file, entry.At, entry.Exchange == 0 ? entry.Text
                    : string.Create(CultureInfo.InvariantCulture, $"#{entry.Exchange} {entry.Resource} {entry.Text}"));
                // Reaches the system before the next wait, so a killed Worker keeps the message it was blocked on.
                if (_queue.Count == 0) file.Flush();
                if (written < rollAt) continue;
                file.Dispose();
                file = null;
                try
                {
                    File.Move(path, Path.Combine(_directory, PreviousFileName), overwrite: true);
                    rollAt = _maximumFileBytes;
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException && written < _maximumFileBytes * 2)
                {
                    // Another program holds one of the files. Keep the newest messages and try again later.
                    rollAt = written + Math.Max(1, _maximumFileBytes / 4);
                }
                file = Open(path, out written);
            }

            var ended = Stopwatch.GetElapsedTime(_startedTicks);
            _ = WriteLost(file, ended, Interlocked.Exchange(ref _dropped, 0));
            // Its absence tells a reader that the Worker ended before the run did.
            _ = Write(file, ended, "-- end of run");
            // Here, a full disk is still reported.
            file.Flush();
        }
        catch (Exception error)
        {
            Warn(_logger, error, "Instrument I/O trace stopped. The run continues without it.");
        }
        finally
        {
            _stopped = true;
            try { file?.Dispose(); }
            catch { /* The first file error was already reported. */ }
        }
    }

    private StreamWriter Open(string path, out long written)
    {
        var stream = _open(path);
        written = stream.Length;
        var file = new StreamWriter(stream, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
        written += Write(file, Stopwatch.GetElapsedTime(_startedTicks), "-- " + Cap(_title));
        return file;
    }

    private int WriteLost(StreamWriter file, TimeSpan at, long lost) => lost == 0 ? 0
        : Write(file, at, string.Create(CultureInfo.InvariantCulture, $"-- {lost} lines lost: the disk was too slow"));

    private int Write(StreamWriter file, TimeSpan at, string text)
    {
        var line = string.Create(CultureInfo.InvariantCulture, $"{_started + at:yyyy-MM-dd HH:mm:ss.fff zzz} {text}");
        file.WriteLine(line);
        return Encoding.UTF8.GetByteCount(line) + Environment.NewLine.Length;
    }

    private static string Cap(string text) => Escape(text, MaximumTextLength);

    private static string Quote(string text) => text.Length <= MaximumTextLength
        ? $"\"{Escape(text, MaximumTextLength)}\""
        : string.Create(CultureInfo.InvariantCulture, $"\"{Escape(text, MaximumTextLength)}\"… ({text.Length} characters)");

    private static string Escape(string text, int maximum)
    {
        var shown = text.AsSpan(0, Math.Min(text.Length, maximum));
        var result = new StringBuilder(shown.Length + 8);
        foreach (var character in shown)
        {
            _ = character switch
            {
                '\r' => result.Append("\\r"),
                '\n' => result.Append("\\n"),
                '\t' => result.Append("\\t"),
                '\\' => result.Append("\\\\"),
                '"' => result.Append("\\\""),
                _ when char.IsControl(character) => result.Append(CultureInfo.InvariantCulture, $"\\x{(int)character:X2}"),
                _ => result.Append(character),
            };
        }
        return result.ToString();
    }

    private static void Warn(ILogger? logger, Exception error, string message)
    {
#pragma warning disable CA2254 // Both messages are constants in this file.
        try { (logger ?? Log.Logger).Warning(error, message); }
        catch { /* A diagnostic sink cannot affect the run. */ }
#pragma warning restore CA2254
    }

    /// Ends recording. A slow disk finishes in the background; the run does not wait for it.
    public void Dispose()
    {
        try
        {
            _ = Interlocked.CompareExchange(ref _active, null, this);
            if (_queue.IsAddingCompleted) return;
            _queue.CompleteAdding();
            _ = _writer.Join(CloseWait);
        }
        catch { /* A trace never affects the run result. */ }
    }
}
