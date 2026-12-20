using System.Text.Json;
using HardwareTest.Core.Hardware;
using HardwareTest.Core.Runs;
using HardwareTest.Core.Settings;
using HardwareTest.OpenTap.Host;
using HardwareTest.OpenTap.Host.Worker;
using HardwareTest.OpenTap.Plugins.Basic;
using HardwareTest.Tests.Fixtures;
using OpenTap;
using Xunit;

namespace HardwareTest.Tests.OpenTap;

[Collection("OpenTapSerial")]
public sealed class WorkerLifecycleTests(ITestOutputHelper output)
{
    // Characterize the opportunity for a future owner hook. Step callbacks can be
    // missing after partial setup, and independent resources can close concurrently.
    private const string Attempt = "41";

    [Theory]
    [InlineData("normal", RunResult.Passed)]
    [InlineData("fault", RunResult.Error)]
    [InlineData("open", RunResult.Error)]
    [InlineData("setup", RunResult.Error)]
    [InlineData("stop", RunResult.Cancelled)]
    [InlineData("parallel-normal", RunResult.Passed)]
    [InlineData("parallel-fault", RunResult.Error)]
    [InlineData("parallel-stop", RunResult.Cancelled)]
    [InlineData("safety", RunResult.Cancelled)]
    [InlineData("decline", RunResult.Cancelled)]
    [InlineData("rejected", RunResult.Cancelled)]
    [InlineData("lost-ack", RunResult.Cancelled)]
    public async Task Worker_drains_before_serial_post_plan_and_releases_before_terminal(string scenario, RunResult expected)
    {
        using var temp = new TempDataDirectory();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        var token = timeout.Token;
        var executable = Path.Combine(AppContext.BaseDirectory, "HardwareTest.OpenTap.WorkerFixture" + (OperatingSystem.IsWindows() ? ".exe" : ""));
        Assert.True(File.Exists(executable), executable);
        using var worker = new OpenTapWorkerProcess(executablePath: executable);
        worker.SetExecutableArguments(["--lifecycle", scenario]);
        await worker.StartAsync(new AppSettings { DataDirectory = temp.Path, UseMockVisa = true, CrashEnabled = false }, token);
        var generation = worker.Generation;
        OpenTapPluginSearch.SearchSerialized();
        var path = Path.Combine(temp.Path, "lifecycle.TapPlan");
        new TestPlan().Save(path); // The isolated fixture binds its resources before both admission passes.
        var loaded = await worker.RequestGeneration(generation, WorkerProtocol.LoadPlan, new WorkerPathRequest { Path = path },
            WorkerJsonContext.Default.WorkerPathRequest, token);
        Assert.True(loaded.Ok, loaded.Error);
        var snapshot = WorkerProtocol.ReadPayload(loaded, WorkerJsonContext.Default.WorkerSnapshot)!;
        var admission = OpenTapRunAdmission.Capture(snapshot.PlanLoadId!.Value,
            snapshot.LoadedProgramArtifactIdentity, snapshot.StepTree, false, null, true);

        var probe = new Probe(worker, generation, temp.Path, scenario, admission, token, output);
        var trace = Path.Combine(temp.Path, "lifecycle.jsonl");
        try
        {
            await probe.RunAsync(expected);
            AssertTrace([.. File.ReadAllLines(trace).Select(line => JsonSerializer.Deserialize<Entry>(line)!)], scenario, expected);
        }
        finally
        {
            if (File.Exists(trace)) output.WriteLine(File.ReadAllText(trace));
        }
    }

    private static bool Parallel(string scenario) => scenario is "parallel-stop" or "parallel-normal" or "parallel-fault";

    // Use the production process and RPC callbacks, with a test peer in the parent's
    // watchdog slot. Returning the notice origin models an arm, without starting a kill timer.
    private sealed class Probe(OpenTapWorkerProcess worker, long generation, string directory, string scenario,
        OpenTapRunAdmission admission, CancellationToken token, ITestOutputHelper output)
    {
        private readonly TaskCompletionSource _blocked = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource<string> _prompt = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _allowProgress = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _allowReceipt = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly List<RunResult?> _completed = [];
        private int _notices;
        private bool RejectPrompt => scenario is "rejected" or "lost-ack";

        internal async Task RunAsync(RunResult expected)
        {
            var run = worker.RequestGeneration(generation, WorkerProtocol.Run, new WorkerRunRequest { RunId = scenario, Admission = admission },
                WorkerJsonContext.Default.WorkerRunRequest, token, Progress, Attempt,
                TimeSpan.FromMilliseconds(AppSettings.DefaultOpenTapWorkerKillTimeoutMilliseconds), OnStop);
            try
            {
                if (Parallel(scenario) || scenario is "stop" or "safety") await DrainAsync(run);
                var promptId = RejectPrompt || scenario == "decline" ? await HandlePromptAsync() : null;
                await CheckReleaseAsync(run);
                var response = await run.WaitAsync(token);
                Assert.True(await TerminalAsync());
                AssertOutcome(response, expected, promptId);
            }
            finally
            {
                _ = _allowProgress.TrySetResult();
                _ = _allowReceipt.TrySetResult();
            }
        }

        private void Progress(WorkerEnvelope envelope)
        {
            var progress = WorkerProtocol.ReadPayload(envelope, WorkerJsonContext.Default.OpenTapProgress)!;
            if (scenario == "safety" && _blocked.TrySetResult()) _allowProgress.Task.Wait(token);
            if (progress.IsCompleted) _completed.Add(progress.Result);
            if (progress.InteractionRequest is not { } request) return;
            _prompt.SetResult(request.Id);
            if (RejectPrompt) throw new IOException("Synthetic prompt delivery rejected");
        }

        private long? OnStop(long origin)
        {
            _ = Interlocked.Increment(ref _notices);
            // Withhold the matching RPC response until the worker has denied the budget.
            if (scenario == "lost-ack") _allowReceipt.Task.Wait(token);
            return origin;
        }

        private async Task DrainAsync(Task<WorkerEnvelope> run)
        {
            await WaitForAsync("entered-main", run);
            if (Parallel(scenario)) await WaitForAsync("entered-aux", run);
            if (scenario == "safety") await _blocked.Task.WaitAsync(token);
            Assert.False(await TerminalAsync());
            if (scenario is "stop" or "parallel-stop" or "safety")
            {
                var abort = await worker.RequestGeneration(generation, WorkerProtocol.Abort,
                    new WorkerAbortRequest { SafetyStop = scenario == "safety" },
                    WorkerJsonContext.Default.WorkerAbortRequest, token, runAttempt: Attempt);
                Assert.True(abort.Ok, abort.Error);
                output.WriteLine($"RPC {scenario} Abort accepted during active transfer");
            }
            Release("release-main");
            if (Parallel(scenario))
            {
                await WaitForAsync("finally-main", run);
                Assert.False(await TerminalAsync());
                output.WriteLine("RPC main drained, aux still busy, attempt nonterminal");
                Release("release-aux");
            }
        }

        private async Task<string> HandlePromptAsync()
        {
            var id = await _prompt.Task.WaitAsync(token);
            Assert.Equal(id, Assert.Single(RestorationRecovery.Inspect(directory)).PromptId);
            if (scenario == "decline")
            {
                var resume = await worker.RequestGeneration(generation, WorkerProtocol.Resume,
                    new WorkerResumeRequest { Response = OperatorInteractionResponse.Cancel(id) },
                    WorkerJsonContext.Default.WorkerResumeRequest, token, runAttempt: Attempt);
                Assert.True(resume.Ok, resume.Error);
            }
            output.WriteLine($"RPC {scenario} prompt, no Abort sent");
            return id;
        }

        private async Task CheckReleaseAsync(Task<WorkerEnvelope> run)
        {
            await WaitForAsync("post-main", run);
            if (scenario == "lost-ack")
            {
                Assert.Equal(1, Volatile.Read(ref _notices));
                _allowReceipt.SetResult();
            }
            Assert.False(await TerminalAsync());
            output.WriteLine("RPC inside main PostPlanRun, attempt nonterminal");
            Release("release-post");

            await WaitForAsync("closing-main", run);
            Assert.False(await TerminalAsync());
            Assert.False(run.IsCompleted);
            var overlap = await worker.RequestGeneration(generation, WorkerProtocol.Run, new WorkerRunRequest { Admission = admission },
                WorkerJsonContext.Default.WorkerRunRequest, token, runAttempt: "42");
            Assert.False(overlap.Ok);
            Assert.Contains("already in progress", overlap.Error, StringComparison.Ordinal);
            output.WriteLine("RPC inside provider close, attempt nonterminal, second run refused");
            Release("release-close");

            if (scenario == "safety")
            {
                while (!await TerminalAsync()) await Task.Delay(10, token);
                Assert.Equal(1, Volatile.Read(ref _notices));
                Assert.False(run.IsCompleted);
                output.WriteLine("RPC terminal after release while progress still blocked");
                _allowProgress.SetResult();
            }
        }

        private async Task WaitForAsync(string marker, Task<WorkerEnvelope> run)
        {
            while (!File.Exists(Path.Combine(directory, marker)))
            {
                if (run.IsCompleted)
                    Assert.Fail($"Run ended before {marker}. {(await run).Error} {worker.StderrTail}");
                await Task.Delay(10, token);
            }
        }

        private void Release(string gate) => File.WriteAllText(Path.Combine(directory, gate), "");

        private async Task<bool> TerminalAsync()
        {
            var state = await worker.RequestGeneration(generation, WorkerProtocol.GetRunAttemptState,
                new WorkerResumeRequest(), WorkerJsonContext.Default.WorkerResumeRequest, token, runAttempt: Attempt);
            Assert.True(state.Ok, state.Error);
            return Assert.IsType<WorkerBoolResult>(WorkerProtocol.ReadPayload(state, WorkerJsonContext.Default.WorkerBoolResult)).Ok;
        }

        private void AssertOutcome(WorkerEnvelope response, RunResult expected, string? promptId)
        {
            if (RejectPrompt)
            {
                Assert.False(response.Ok);
                Assert.Contains("Synthetic prompt delivery rejected", response.Error, StringComparison.Ordinal);
                Assert.Empty(_completed);
            }
            else
            {
                Assert.True(response.Ok, response.Error);
                Assert.Equal(expected, Assert.Single(_completed));
            }
            var result = WorkerProtocol.ReadPayload(response, WorkerJsonContext.Default.WorkerRunResult);
            Assert.NotNull(result);
            Assert.Equal(scenario, result.Summary.RunId);
            Assert.Equal(expected, result.Summary.Result);
            Assert.Equal(expected == RunResult.Cancelled ? 1 : 0, _notices);
            var pending = RestorationRecovery.Inspect(directory);
            if (promptId is not null) Assert.Equal(promptId, Assert.Single(pending).PromptId);
            else Assert.Empty(pending);
            output.WriteLine($"RPC {scenario} result={result.Summary.Result} ok={response.Ok} notices={_notices} pending={pending.Count}");
        }
    }

    private sealed record Entry(string Event, string Owner, int Thread, bool? Open, bool Tap, bool Run, bool Broker,
        bool? TransferCancelled, bool? Budget);

    private static void AssertTrace(Entry[] trace, string scenario, RunResult expected)
    {
        var setup = scenario is "setup" or "open";
        var stopped = expected == RunResult.Cancelled;
        string[] owners = Parallel(scenario) || scenario == "setup" ? ["main", "aux"] : ["main"];
        int Index(string name, string owner)
        {
            return Array.IndexOf(trace, Assert.Single(trace, e => e.Event == name && e.Owner == owner));
        }

        var firstPost = Array.FindIndex(trace, e => e.Event == "post-enter");
        var lastPost = Array.FindLastIndex(trace, e => e.Event == "post-exit");
        var firstClose = Array.FindIndex(trace, e => e.Event == "owner-close");
        Assert.True(firstPost >= 0 && firstPost < lastPost && lastPost < firstClose);

        foreach (var owner in owners)
        {
            Assert.True(Index("open", owner) < firstPost);
            Assert.True(trace[Index("owner-close", owner)].Open);
            Assert.True(Index("owner-close", owner) < Index("close", owner));
            Assert.True(Index("close", owner) < Index("released", owner));
            Assert.True(Index("released", owner) < Index("owner-closed", owner));
            Assert.False(trace[Index("owner-closed", owner)].Open);
            if (setup) continue;
            Assert.True(Index("open", owner) < Index("enter", owner));
            Assert.True(Index("enter", owner) < Index("drain", owner));
            Assert.Equal(scenario is "stop" or "safety" or "parallel-stop", trace[Index("drain", owner)].TransferCancelled);
            Assert.True(Index("drain", owner) < Index("finally", owner));
            Assert.True(Index("finally", owner) < firstPost);
        }
        if (setup)
        {
            Assert.DoesNotContain(trace, e => e.Event is "enter" or "drain" or "finally" || e.Owner == "trailing");
            Assert.True(Index(scenario + "-failed", "aux") < firstPost);
            if (scenario == "open") Assert.False(trace[Index("owner-close", "aux")].Open);
            else Assert.True(trace[Index("setup-failed", "aux")].Open);
        }
        if (Parallel(scenario))
        {
            Assert.True(Index("enter", "aux") < Index("drain", "main"));
            Assert.True(Index("finally", "main") < Index("drain", "aux"));
        }
        Assert.Equal(owners.Length, trace.Count(e => e.Event == "open"));
        Assert.Equal(owners.Length, trace.Count(e => e.Event == "close"));
        Assert.Equal(owners.Length, trace.Count(e => e.Event == "released"));
        Assert.Equal(expected == RunResult.Passed ? 1 : 0, trace.Count(e => e.Event == "trailing"));
        if (expected == RunResult.Passed)
        {
            var trailing = Index("trailing", "main");
            Assert.True(trace[trailing].Open);
            Assert.InRange(trailing, Array.FindLastIndex(trace, e => e.Event == "finally") + 1, firstPost - 1);
        }
        if (scenario is "fault" or "parallel-fault") Assert.True(Index("fault", "main") < Index("drain", "main"));

        var callbacks = trace.Where(e => e.Event is "post-enter" or "post-exit").ToArray();
        var participants = setup ? owners : [.. owners, "trailing"];
        Assert.Equal(participants.Order(), callbacks.Where(e => e.Event == "post-enter").Select(e => e.Owner).Order());
        _ = Assert.Single(callbacks.Select(e => e.Thread).Distinct());
        foreach (var pair in callbacks.Chunk(2))
        {
            Assert.Equal(["post-enter", "post-exit"], pair.Select(e => e.Event));
            Assert.Equal(pair[0].Owner, pair[1].Owner);
        }
        Assert.All(callbacks, e =>
        {
            Assert.True(e.Open);
            Assert.Equal(stopped, e.Tap);
            Assert.Equal(stopped, e.Run);
            Assert.Equal(stopped, e.Broker);
        });
        if (stopped)
        {
            var receipt = Assert.Single(trace, e => e.Event.StartsWith("receipt-", StringComparison.Ordinal));
            Assert.Equal(scenario == "lost-ack" ? "receipt-denied" : "receipt-confirmed", receipt.Event);
            Assert.Equal(scenario != "lost-ack", receipt.Budget);
        }
    }
}
