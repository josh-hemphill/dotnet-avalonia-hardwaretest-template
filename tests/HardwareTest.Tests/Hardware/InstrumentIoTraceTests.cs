using System.Diagnostics;
using HardwareTest.Core.Engine;
using HardwareTest.Core.Hardware;
using HardwareTest.Tests.Fixtures;
using Xunit;

namespace HardwareTest.Tests.Hardware;

// Only one trace can be active in a process, as in the Worker.
[Collection("OpenTapSerial")]
public sealed class InstrumentIoTraceTests
{
    private static readonly DateTimeOffset Started = new(2026, 12, 31, 10, 0, 0, TimeSpan.Zero);

    private static string Read(string directory, string name = InstrumentIoTrace.FileName)
    {
        using var stream = new FileStream(Path.Combine(directory, name), FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }

    /// Closing a trace waits only briefly for the writer, so a busy computer can finish the file later.
    internal static string ReadFinished(string directory)
    {
        var text = string.Empty;
        Assert.True(SpinWait.SpinUntil(() =>
        {
            // The file is briefly absent before it is created and while it rolls over.
            try { text = Read(directory); }
            catch (IOException) { return false; }
            return text.EndsWith("-- end of run" + Environment.NewLine, StringComparison.Ordinal);
        }, TimeSpan.FromSeconds(20)), "The trace never ended.");
        return text;
    }

    [Fact]
    public async Task Records_every_kind_of_managed_exchange_and_its_failure()
    {
        using var root = new TempDataDirectory();
        var gate = new VisaSessionGate();
        var visa = new VisaModeController(true, gate, new RunControl(gate),
            buildInners: (_, owner, _) => (new ScriptedFactory(owner), new MockVisaResourceDiscovery()));
        using (InstrumentIoTrace.TryStart(root.Path, "run 1", Started))
        {
            InstrumentIoTrace.Mark("step: Measure");
            await using var session = await visa.OpenAsync("MOCK::TRACE");
            await session.WriteAsync("*RST");
            _ = await session.QueryAsync("*IDN?");
            _ = await ((IBoundedVisaQuery)session).QueryBoundedAsync("CURV?", 10, CancellationToken.None);
            _ = await Assert.ThrowsAsync<IOException>(() => ((IBoundedVisaQuery)session).QueryBoundedAsync("FAIL?", 10, CancellationToken.None));
            await session.DisposeAsync();
        }

        var text = ReadFinished(root.Path);
        Assert.Contains("-- step: Measure", text);
        Assert.Contains("MOCK::TRACE > open", text);
        Assert.Contains("MOCK::TRACE > write \"*RST\"", text);
        Assert.Contains("MOCK::TRACE > query \"*IDN?\"", text);
        Assert.Contains("ms \"reply\\nto *IDN?\"", text);
        Assert.Contains("MOCK::TRACE > query \"CURV?\"", text);
        Assert.Contains("ms \"bounded\"", text);
        Assert.Matches("MOCK::TRACE ! [0-9.]+ ms IOException: \"no answer\"", text);
        Assert.Contains("MOCK::TRACE > close", text);
        Assert.EndsWith("-- end of run" + Environment.NewLine, text);
    }

    [Fact]
    public async Task A_message_without_an_answer_is_already_in_the_file()
    {
        using var root = new TempDataDirectory();
        using var trace = InstrumentIoTrace.TryStart(root.Path, "run", Started);
        _ = InstrumentIoTrace.Begin("GPIB0::1::INSTR", "query", "HANG?");

        var path = Path.Combine(root.Path, InstrumentIoTrace.FileName);
        var deadline = Stopwatch.StartNew();
        while (!(File.Exists(path) && Read(root.Path).Contains("> query \"HANG?\"", StringComparison.Ordinal)))
        {
            Assert.True(deadline.Elapsed < TimeSpan.FromSeconds(20), "The pending message never reached the file.");
            await Task.Delay(10);
        }
        Assert.DoesNotContain("-- end of run", Read(root.Path));
    }

    [Fact]
    public void A_blocked_disk_delays_neither_exchanges_nor_the_end_of_the_run()
    {
        using var root = new TempDataDirectory();
        using var release = new ManualResetEventSlim();
        var elapsed = Stopwatch.StartNew();
        var trace = InstrumentIoTrace.TryStart(root.Path, "run", Started, null, null,
            path => { release.Wait(); return new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete); }, long.MaxValue);
        try
        {
            for (var index = 0; index < InstrumentIoTrace.QueueCapacity * 2; index++)
                InstrumentIoTrace.Begin("SLOW", "write", "X").Complete();
            trace!.Dispose();
            Assert.True(elapsed.Elapsed < TimeSpan.FromSeconds(10), $"Took {elapsed.Elapsed}.");
            // The next run records even though the old writer is still blocked.
            using var next = InstrumentIoTrace.TryStart(Path.Combine(root.Path, "next"), "next", Started);
            Assert.NotNull(next);
        }
        finally { release.Set(); }

        // The queue kept the first lines, so the gap is at the end and not before the first line.
        var lines = ReadFinished(root.Path).TrimEnd().Split(Environment.NewLine);
        Assert.Contains("SLOW > write", lines[1]);
        Assert.Contains($"-- {InstrumentIoTrace.QueueCapacity * 3} lines lost", lines[^2]);
        Assert.Equal(InstrumentIoTrace.QueueCapacity + 3, lines.Length);
    }

    [Fact]
    public async Task A_file_error_ends_the_trace_and_leaves_the_exchange_alone()
    {
        using var root = new TempDataDirectory();
        using var trace = InstrumentIoTrace.TryStart(root.Path, "run", Started, null, null,
            _ => throw new UnauthorizedAccessException("read-only"), long.MaxValue);
        await using var session = new TracingVisaSession(new MockVisaSession("MOCK::1"), new VisaSessionGate());
        for (var index = 0; index < 20; index++) Assert.NotEmpty(await session.QueryAsync("*IDN?"));
    }

    [Fact]
    public void A_long_run_keeps_its_latest_messages_within_two_files()
    {
        using var root = new TempDataDirectory();
        const int limit = 4096;
        using (InstrumentIoTrace.TryStart(root.Path, "run", Started, null, null,
            path => new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete), limit))
        {
            for (var index = 0; index < 500; index++) InstrumentIoTrace.Begin("MOCK::LONG", "write", $"CMD{index}").Complete();
        }

        var latest = ReadFinished(root.Path);
        Assert.Equal(2, Directory.GetFiles(root.Path).Length);
        Assert.Contains("\"CMD499\"", latest + Read(root.Path, InstrumentIoTrace.PreviousFileName));
        Assert.All(Directory.GetFiles(root.Path), path => Assert.InRange(new FileInfo(path).Length, 1, limit + 512));
    }

    [Fact]
    public void A_file_that_cannot_be_rolled_over_keeps_the_latest_messages()
    {
        using var root = new TempDataDirectory();
        // A folder with the previous file's name makes the move fail on every platform.
        var blocker = Directory.CreateDirectory(Path.Combine(root.Path, InstrumentIoTrace.PreviousFileName)).FullName;
        const int limit = 40 * 1024;
        using (InstrumentIoTrace.TryStart(root.Path, "run", Started, null, null,
            path => new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete), limit))
        {
            for (var index = 0; index < 500; index++) InstrumentIoTrace.Begin("MOCK::LONG", "write", $"CMD{index}").Complete();
        }

        var text = ReadFinished(root.Path);
        Assert.InRange(text.Length, limit, limit * 2);
        Assert.Contains("\"CMD0\"", text);
        Assert.Contains("\"CMD499\"", text);
        Assert.True(Directory.Exists(blocker));
    }

    [Fact]
    public async Task A_cancelled_query_ends_its_record_and_is_a_warning_and_the_next_run_gets_its_own_file()
    {
        using var root = new TempDataDirectory();
        var levels = new List<Serilog.Events.LogEventLevel>();
        using var logger = new Serilog.LoggerConfiguration().MinimumLevel.Information().WriteTo.Sink(new LevelSink(levels)).CreateLogger();
        await using var session = new TracingVisaSession(new Scripted("MOCK::STOP"), new VisaSessionGate(), logger);
        foreach (var run in new[] { "first", "second" })
        {
            using var stop = new CancellationTokenSource();
            using (InstrumentIoTrace.TryStart(Path.Combine(root.Path, run), run, Started))
            {
                var pending = session.QueryAsync("WAIT?", stop.Token);
                await stop.CancelAsync();
                _ = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);
            }
            var text = ReadFinished(Path.Combine(root.Path, run));
            Assert.Contains("-- " + run, text);
            Assert.Contains("#1 MOCK::STOP > query \"WAIT?\"", text);
            Assert.Matches("#1 MOCK::STOP ! [0-9.]+ ms TaskCanceledException", text);
        }
        Assert.Equal([Serilog.Events.LogEventLevel.Warning, Serilog.Events.LogEventLevel.Warning], levels);

        _ = await Assert.ThrowsAsync<IOException>(() => session.QueryBoundedAsync("FAIL?", 10, CancellationToken.None));
        Assert.Equal(Serilog.Events.LogEventLevel.Error, levels[^1]);
    }

    private sealed class LevelSink(List<Serilog.Events.LogEventLevel> levels) : Serilog.Core.ILogEventSink
    {
        public void Emit(Serilog.Events.LogEvent logEvent) => levels.Add(logEvent.Level);
    }

    [Fact]
    public void Large_and_binary_replies_are_capped_and_control_characters_escaped()
    {
        using var root = new TempDataDirectory();
        using (InstrumentIoTrace.TryStart(root.Path, "run", Started))
        {
            InstrumentIoTrace.Begin("MOCK::BIG", "query", "A\0\"B\\").Complete(new string('z', 1_000_000));
            InstrumentIoTrace.Begin("MOCK::BIN", "query", "RAW?").Complete(new byte[5000]);
        }

        var text = ReadFinished(root.Path);
        Assert.Contains("\"A\\x00\\\"B\\\\\"", text);
        Assert.Contains("(1000000 characters)", text);
        Assert.Contains("5000 bytes: 0000", text);
        Assert.InRange(text.Length, 1, 8192);
    }

    [Fact]
    public void Low_disk_space_or_no_trace_writes_nothing()
    {
        using var root = new TempDataDirectory();
        using (InstrumentIoTrace.TryStart(Path.Combine(root.Path, "run"), "run", Started, () => false))
            InstrumentIoTrace.Begin("MOCK", "write", "X").Complete();
        InstrumentIoTrace.Begin("MOCK", "write", "X").Complete();
        InstrumentIoTrace.Mark("step");
        Assert.False(Directory.Exists(Path.Combine(root.Path, "run")));
    }

    private sealed class ScriptedFactory(VisaSessionGate gate) : IVisaSessionFactory
    {
        public Task<IVisaSession> OpenAsync(string resourceName, CancellationToken cancellationToken = default)
            => Task.FromResult<IVisaSession>(new TracingVisaSession(new Scripted(resourceName), gate));
    }

    private sealed class Scripted(string resourceName) : IVisaSession, IBoundedVisaQuery
    {
        public string ResourceName => resourceName;
        public int IoTimeoutMilliseconds { get; set; }
        public bool SupportsBoundedQuery => true;
        public Task WriteAsync(string command, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public async Task<string> QueryAsync(string command, CancellationToken cancellationToken = default)
        {
            if (command == "WAIT?") await Task.Delay(Timeout.Infinite, cancellationToken);
            return "reply\nto " + command;
        }
        public Task<string> QueryBoundedAsync(string command, int maxBytes, CancellationToken cancellationToken)
            => command == "FAIL?" ? Task.FromException<string>(new IOException("no answer")) : Task.FromResult("bounded");
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
