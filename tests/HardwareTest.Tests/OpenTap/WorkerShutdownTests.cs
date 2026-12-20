using System.Diagnostics;
using System.Text.Json;
using HardwareTest.Core.Hardware;
using HardwareTest.Core.Runs;
using HardwareTest.Core.Serialization;
using HardwareTest.Core.Settings;
using HardwareTest.OpenTap.Host;
using HardwareTest.OpenTap.Host.Worker;
using HardwareTest.OpenTap.Plugins.Basic;
using HardwareTest.OpenTap.Plugins.Instruments;
using HardwareTest.Tests.Fixtures;
using OpenTap;
using Xunit;

namespace HardwareTest.Tests.OpenTap;

[Collection("OpenTapSerial")]
public sealed class WorkerShutdownTests
{
    private readonly ITestOutputHelper output;

    public WorkerShutdownTests(ITestOutputHelper output)
    {
        this.output = output;
        _ = PublishedLibraryMetadataFixture.Assembly;
    }

    private const string Attempt = "41";
    private static string Executable => Path.Combine(AppContext.BaseDirectory,
        "HardwareTest.OpenTap.WorkerFixture" + (OperatingSystem.IsWindows() ? ".exe" : ""));
    private static AppSettings Mock(string directory) => new() { UseMockVisa = true, CrashEnabled = false, DataDirectory = directory };

    private static string Plan(string directory)
    {
        OpenTapPluginSearch.SearchSerialized();
        var path = Path.Combine(directory, "supplies.TapPlan");
        new TestPlan().Save(path);
        return path;
    }

    private sealed record Entry(string Event, string Owner, bool? Open, bool Tap, bool Run, bool Broker,
        bool? TransferCancelled, bool? Budget, int? Timeout);

    [Fact]
    public async Task Diagnostic_scope_is_confirmed_before_enrollment_and_preserved_through_shutdown()
    {
        using var root = new TempDataDirectory();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(40));
        var token = timeout.Token;
        using var process = new OpenTapWorkerProcess(executablePath: Executable);
        process.SetExecutableArguments(["--lifecycle", "dc-normal"]);
        var settings = Mock(root.Path);
        settings.IsEngineerDebugMode = true;
        await process.StartAsync(settings, token);
        var generation = process.Generation;
        var loaded = await process.RequestGeneration(generation, WorkerProtocol.LoadPlan,
            new WorkerPathRequest { Path = Plan(root.Path) }, WorkerJsonContext.Default.WorkerPathRequest, token);
        Assert.True(loaded.Ok, loaded.Error);
        var snapshot = WorkerProtocol.ReadPayload(loaded, WorkerJsonContext.Default.WorkerSnapshot)!;
        string[] paths = [snapshot.StepTree[0].Path];
        var admission = OpenTapRunAdmission.CaptureDiagnostic(snapshot.PlanLoadId!.Value,
            snapshot.LoadedProgramArtifactIdentity, snapshot.StepTree, false, paths);
        var notices = 0;
        Task<WorkerEnvelope> Run(string attempt, OpenTapRunAdmission selected)
        {
            return process.RequestGeneration(generation, WorkerProtocol.RunSelection,
                new WorkerRunSelectionRequest { RunId = attempt, Admission = selected, StepPaths = paths },
                WorkerJsonContext.Default.WorkerRunSelectionRequest, token, _ => { }, attempt,
                TimeSpan.FromSeconds(8), origin => { _ = Interlocked.Increment(ref notices); return origin; });
        }

        var trace = Path.Combine(root.Path, "lifecycle.jsonl");
        var stale = await Run("41", admission with { LoadId = Guid.NewGuid() });
        Assert.False(stale.Ok);
        Assert.False(File.Exists(trace));
        Assert.False(ElectricalRecovery.IsPending(root.Path));
        Assert.Equal(0, notices);

        var accepted = await Run("42", admission);
        Assert.True(accepted.Ok, accepted.Error);
        var summary = WorkerProtocol.ReadPayload(accepted, WorkerJsonContext.Default.WorkerRunResult)!.Summary;
        Assert.Equal(RunResult.Passed, summary.Result);
        Assert.Equal(RunExecutionScopes.DiagnosticSelection, summary.ExecutionScope);
        Assert.Equal(admission.Evidence, summary.Selection);
        Assert.Equal(1, notices);
        AssertTrace([.. File.ReadAllLines(trace).Select(line => JsonSerializer.Deserialize<Entry>(line)!)], "normal");
        Assert.False(ElectricalRecovery.IsPending(root.Path));
        _ = Assert.Single(Directory.GetFiles(Path.Combine(root.Path, "electrical-shutdown-audit"), "*.verified"));
    }

    [Theory]
    [InlineData("normal", RunResult.Passed)]
    [InlineData("verified", RunResult.Passed)]
    [InlineData("early", RunResult.Passed)]
    [InlineData("fault", RunResult.Error)]
    [InlineData("resource-limit", RunResult.Error)]
    [InlineData("parallel", RunResult.Passed)]
    [InlineData("detached", RunResult.Passed)]
    [InlineData("busy", RunResult.Error, true)]
    [InlineData("parallel-stop", RunResult.Error, true)]
    [InlineData("stop", RunResult.Cancelled)]
    [InlineData("paused", RunResult.Cancelled)]
    [InlineData("paused-prompt", RunResult.Cancelled)]
    [InlineData("safety", RunResult.Cancelled)]
    [InlineData("lost", RunResult.Cancelled)]
    [InlineData("decline", RunResult.Cancelled)]
    [InlineData("open", RunResult.Error, true)]
    [InlineData("quarantine", RunResult.Error, true)]
    [InlineData("off-error", RunResult.Error, true)]
    [InlineData("still-on", RunResult.Error, true)]
    [InlineData("close", RunResult.Error, true)]
    [InlineData("deadline", RunResult.Error, true)]
    [InlineData("expired", RunResult.Error, true)]
    [InlineData("no-ack", RunResult.Error, true)]
    public async Task Enrolled_owners_are_drained_metered_and_released_once(string mode, RunResult expected, bool pending = false)
    {
        using var root = new TempDataDirectory();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(40));
        var token = timeout.Token;
        using var process = new OpenTapWorkerProcess(executablePath: Executable);
        process.SetExecutableArguments(["--lifecycle", "dc-" + mode]);
        await process.StartAsync(Mock(root.Path), token);
        var generation = process.Generation;
        var plan = Plan(root.Path);
        var loaded = await process.RequestGeneration(generation, WorkerProtocol.LoadPlan, new WorkerPathRequest { Path = plan },
            WorkerJsonContext.Default.WorkerPathRequest, token);
        Assert.True(loaded.Ok, loaded.Error);
        var snapshot = WorkerProtocol.ReadPayload(loaded, WorkerJsonContext.Default.WorkerSnapshot)!;
        var admission = OpenTapRunAdmission.Capture(snapshot.PlanLoadId!.Value,
            snapshot.LoadedProgramArtifactIdentity, snapshot.StepTree, false, null, true);
        var watchdog = TimeSpan.FromMilliseconds(mode is "deadline" or "expired" or "busy" or "paused" ? 1000 : 8000);
        var pause = mode is "paused" or "paused-prompt";
        RestorationNotice? restoration = null;
        var notices = 0;
        var notified = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var receipt = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var prompt = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var terminal = new List<RunResult?>();
        var trace = Path.Combine(root.Path, "lifecycle.jsonl");
        Entry[] Events()
        {
            return [.. File.ReadAllLines(trace).Select(line => JsonSerializer.Deserialize<Entry>(line)!)];
        }

        void Release(string marker)
        {
            File.WriteAllText(Path.Combine(root.Path, marker), "");
        }

        var run = process.RequestGeneration(generation, WorkerProtocol.Run, new WorkerRunRequest { RunId = mode, Admission = admission },
            WorkerJsonContext.Default.WorkerRunRequest, token, envelope =>
            {
                var progress = WorkerProtocol.ReadPayload(envelope, WorkerJsonContext.Default.OpenTapProgress)!;
                if (progress.IsCompleted) terminal.Add(progress.Result);
                if (progress.InteractionRequest is not { } request) return;
                _ = prompt.TrySetResult(request.Id);
                if (mode == "lost") throw new IOException("Simulated lost prompt receipt");
            }, Attempt, watchdog, origin =>
            {
                _ = Interlocked.Increment(ref notices);
                _ = notified.TrySetResult();
                if (mode == "no-ack") receipt.Task.Wait(token);
                return origin;
            });

        async Task Wait(string marker)
        {
            while (!File.Exists(Path.Combine(root.Path, marker)))
            {
                if (run.IsCompleted) Assert.Fail($"Missing {marker}. {(await run).Error} {process.StderrTail}");
                await Task.Delay(10, token);
            }
        }
        async Task<bool> Terminal()
        {
            var state = await process.RequestGeneration(generation, WorkerProtocol.GetRunAttemptState,
                new WorkerResumeRequest(), WorkerJsonContext.Default.WorkerResumeRequest, token, runAttempt: Attempt);
            Assert.True(state.Ok, state.Error);
            return WorkerProtocol.ReadPayload(state, WorkerJsonContext.Default.WorkerBoolResult)!.Ok;
        }
        async Task PauseAsync()
        {
            if (mode == "paused-prompt")
            {
                var id = await prompt.Task.WaitAsync(token);
                restoration = Assert.Single(RestorationRecovery.Inspect(root.Path));
                Assert.Equal(id, restoration.PromptId);
                Assert.Equal(mode, restoration.RunId);
                Assert.Equal("synthetic", restoration.ActionId);
            }
            else
            {
                await Wait("active");
            }

            var reply = await process.RequestGeneration(generation, WorkerProtocol.Pause,
                new WorkerResumeRequest(), WorkerJsonContext.Default.WorkerResumeRequest, token, runAttempt: Attempt);
            Assert.True(reply.Ok, reply.Error);
            var paused = WorkerProtocol.ReadPayload(reply, WorkerJsonContext.Default.WorkerSnapshot)!;
            Assert.Equal(restoration?.PromptId, paused.PendingInteraction?.Id);
            Assert.Equal(restoration is not null, paused.IsAwaitingOperator);
            if (mode == "paused")
            {
                Release("release");
                await Wait("paused");
            }
            Assert.False(await Terminal());
            Assert.True(ElectricalRecovery.IsPending(root.Path));
            Assert.Equal(0, Volatile.Read(ref notices));
            Assert.DoesNotContain(Events(), e => e.Event is "resumed" or "off" or "verify" or "close");
            output.WriteLine($"Pause accepted, nonterminal, watchdog {watchdog.TotalMilliseconds} ms. Sending Abort without Resume.");
        }
        try
        {
            if (pause || mode is "stop" or "safety" or "no-ack" or "expired")
            {
                if (pause) await PauseAsync();
                else await Wait("active");
                var origin = Stopwatch.GetTimestamp();
                if (mode == "expired") await Task.Delay(600, token);
                var abort = await process.RequestGeneration(generation, WorkerProtocol.Abort,
                    new WorkerAbortRequest { SafetyStop = mode == "safety", WatchdogArmedAt = origin },
                    WorkerJsonContext.Default.WorkerAbortRequest, token, runAttempt: Attempt);
                Assert.True(abort.Ok, abort.Error);
                if (!pause) Release("release");
            }
            if (mode is "detached" or "busy")
            {
                await Wait("inside");
                await notified.Task.WaitAsync(token);
                if (mode == "busy") await Task.Delay(650, token);
                Assert.False(await Terminal());
                _ = Assert.Single(Events(), e => e.Event == "finally");
                Assert.DoesNotContain(Events(), e => e.Event is "off" or "verify" or "close" or "drain");
                Release("release");
            }
            if (mode is "parallel" or "parallel-stop")
            {
                await Wait("active-main");
                await Wait("active-aux");
                Release("release-main");
                await Wait("finally-main");
                if (mode == "parallel-stop")
                {
                    var abort = await process.RequestGeneration(generation, WorkerProtocol.Abort,
                        new WorkerAbortRequest(), WorkerJsonContext.Default.WorkerAbortRequest, token, runAttempt: Attempt);
                    Assert.True(abort.Ok, abort.Error);
                }
                Assert.False(await Terminal());
                Assert.DoesNotContain(Events(), e => e.Event is "off" or "verify" or "close");
                Release("release-aux");
            }
            if (mode == "decline")
            {
                var id = await prompt.Task.WaitAsync(token);
                var reply = await process.RequestGeneration(generation, WorkerProtocol.Resume,
                    new WorkerResumeRequest { Response = OperatorInteractionResponse.Cancel(id) },
                    WorkerJsonContext.Default.WorkerResumeRequest, token, runAttempt: Attempt);
                Assert.True(reply.Ok, reply.Error);
            }
            if (mode is "stop" or "no-ack" or "paused-prompt")
            {
                await Wait("closing");
                Assert.False(await Terminal());
                Assert.True(ElectricalRecovery.IsPending(root.Path));
                if (restoration is not null)
                {
                    Assert.Equal(restoration, Assert.Single(RestorationRecovery.Inspect(root.Path)));
                    output.WriteLine("Close held after readback, attempt nonterminal, electrical and restoration records pending.");
                }
                Assert.Equal(1, Volatile.Read(ref notices));
                _ = receipt.TrySetResult();
                Release("release-close");
            }
            var response = await run.WaitAsync(token);
            Assert.True(await Terminal());
            Assert.Equal(1, notices);
            if (mode == "close")
            {
                Assert.False(response.Ok);
                Assert.Empty(terminal);
                Assert.Contains("Run ended Error", response.Error);
                Assert.Contains("Cannot restore a run binding before actual resource release", response.Error);
            }
            else
            {
                if (mode == "lost") Assert.Contains("Simulated lost prompt receipt", response.Error);
                else Assert.True(response.Ok, response.Error);
                var summary = WorkerProtocol.ReadPayload(response, WorkerJsonContext.Default.WorkerRunResult)!.Summary;
                output.WriteLine($"{mode} {summary.Result} {summary.ErrorMessage}");
                Assert.Equal(expected, summary.Result);
                if (mode == "resource-limit")
                {
                    Assert.Equal("Execution resource limit exceeded: Run exceeded the hardware-operation budget.", summary.ErrorMessage);
                    Assert.Contains(snapshot.StepTree, step => step.Enabled && step.Name == "Independent cleanup");
                    Assert.False(File.Exists(Path.Combine(root.Path, "recorded-cleanup")));
                }
                if (mode != "lost") Assert.Equal(expected, Assert.Single(terminal));
            }
            if (restoration is not null)
                Assert.Equal(restoration, Assert.Single(RestorationRecovery.Inspect(root.Path)));
            else Assert.Equal(mode is "lost" or "decline", RestorationRecovery.Inspect(root.Path).Count > 0);
            AssertTrace(Events(), mode);
            Assert.Equal(pending, ElectricalRecovery.IsPending(root.Path));
            if (!pending)
            {
                var audit = Assert.Single(Directory.GetFiles(Path.Combine(root.Path, "electrical-shutdown-audit"), "*.verified"));
                if (pause)
                {
                    var verified = JsonSerializer.Deserialize(File.ReadAllText(audit), AppJsonContext.Default.ElectricalInspection)!;
                    Assert.Equal(mode, verified.Duty.RunId);
                    var action = Assert.Single(verified.Duty.Actions);
                    Assert.Equal("MOCK::main", action.Endpoint);
                    var observation = Assert.Single(verified.Observations);
                    Assert.Equal(action.ActionId, observation.ActionId);
                    Assert.True(observation.Verified);
                    if (restoration is not null) Assert.Equal(restoration.AttemptId, verified.Duty.AttemptId);
                    output.WriteLine($"Verified {action.Endpoint} once, restoration record retained = {restoration is not null}");
                }
                return;
            }
            var inspection = ElectricalRecovery.ReadyForClearance(root.Path)!;
            Assert.Equal(mode, inspection.Duty.RunId);
            Assert.Equal(BenchProgramHandoff.Hash(File.ReadAllBytes(plan)), inspection.Duty.PlanSha256);
            Assert.Equal(inspection.Duty.Actions.Count, inspection.Observations.Count);
            if (mode != "close") Assert.Contains(inspection.Observations, item => !item.Verified);
            if (mode is "open" or "quarantine" or "off-error" or "parallel-stop") _ = Assert.Single(inspection.Observations, item => item.Verified);
            var next = await process.RequestGeneration(generation, WorkerProtocol.Run, new WorkerRunRequest { RunId = mode, Admission = admission },
                WorkerJsonContext.Default.WorkerRunRequest, token, _ => { }, "42", watchdog, origin => origin);
            Assert.False(next.Ok);
            Assert.Contains(mode == "close" ? "unresolved run binding restoration" : "Electrical shutdown unverified", next.Error);
        }
        finally
        {
            _ = receipt.TrySetResult();
            if (File.Exists(trace)) output.WriteLine(File.ReadAllText(trace));
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Outstanding_shutdown_token_joins_an_earlier_stop_or_disconnect(bool disconnect)
    {
        var calls = 0;
        var watchdog = new WorkerStopWatchdog(1, Attempt, TimeSpan.FromSeconds(10), (notice, cancellationToken) =>
        {
            _ = Interlocked.Increment(ref calls);
            return Task.FromResult<WorkerStopReceipt?>(new(notice, notice.StartedAt));
        }, () => { });
        try
        {
            var authorized = watchdog.ConfirmShutdown();
            _ = Assert.NotNull(authorized);
            var token = authorized.Value;
            Assert.False(token.IsCancellationRequested);
            Assert.InRange(watchdog.Remaining.TotalSeconds, 0.01, 4);
            Assert.Equal(token, watchdog.ConfirmShutdown());
            var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            using var registration = token.Register(() => cancelled.TrySetResult());
            if (disconnect) watchdog.Disconnect();
            else watchdog.Start(Stopwatch.GetTimestamp() - (5 * Stopwatch.Frequency));
            await cancelled.Task.WaitAsync(TimeSpan.FromSeconds(2));
            Assert.Null(watchdog.ConfirmShutdown());
            Assert.Equal(TimeSpan.Zero, watchdog.Remaining);
            Assert.Equal(1, calls);
        }
        finally { watchdog.Complete(); }
    }

    [Fact]
    public void Preflight_counts_plan_and_owner_shutdown_together()
    {
        var plan = new TestPlan();
        plan.ChildTestSteps.Add(new SafeShutdownStep());
        var limits = ExecutionResourceLimits.Default with { MaximumSafetyCleanupOperations = 3 };
        PlanExecutionBudget.Validate(plan, limits);
        _ = Assert.Throws<InvalidDataException>(() => PlanExecutionBudget.Validate(plan, limits, ownerShutdownOperations: 2));
    }

    [Theory]
    [InlineData(1000)]
    [InlineData(8000)]
    public async Task Lost_prompt_and_unresponsive_disable_leave_the_duty_for_recovery(int milliseconds)
    {
        using var root = new TempDataDirectory();
        using var client = new OpenTapWorkerClient(Mock(root.Path), executablePath: Executable,
            killTimeout: TimeSpan.FromMilliseconds(milliseconds));
        client.SetExecutableArguments("--lifecycle", "dc-hung");
        await client.LoadPlanAsync(Plan(root.Path));
        var progress = new RejectPrompt();
        var run = client.RunAsync(progress);
        var start = await progress.Rejected.Task.WaitAsync(TimeSpan.FromSeconds(20));
        var summary = await run.WaitAsync(TimeSpan.FromMilliseconds(milliseconds + 5000));
        var elapsed = Stopwatch.GetElapsedTime(start);
        output.WriteLine($"Parent timeout {milliseconds} ms, completion {elapsed.TotalMilliseconds} ms");
        Assert.Equal(RunResult.Cancelled, summary.Result);
        Assert.True(elapsed >= TimeSpan.FromMilliseconds(milliseconds - 50));
        Assert.True(File.Exists(Path.Combine(root.Path, "hung")));
        _ = Assert.Single(RestorationRecovery.Inspect(root.Path));
        Assert.Empty(ElectricalRecovery.ReadyForClearance(root.Path)!.Observations);
        var lines = File.ReadAllLines(Path.Combine(root.Path, "lifecycle.jsonl"));
        output.WriteLine(string.Join(Environment.NewLine, lines));
        var events = lines.Select(line => JsonSerializer.Deserialize<Entry>(line)!).ToArray();
        _ = Assert.Single(events, e => e.Event == "off");
        Assert.DoesNotContain(events, e => e.Event is "close" or "verify");
    }

    private sealed class RejectPrompt : IProgress<OpenTapProgress>
    {
        internal readonly TaskCompletionSource<long> Rejected = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public void Report(OpenTapProgress progress)
        {
            if (progress.InteractionRequest is null) return;
            _ = Rejected.TrySetResult(Stopwatch.GetTimestamp());
            throw new IOException("Simulated lost prompt receipt");
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Direct_host_cannot_acquire_a_worker_shutdown_lease(bool requestEnrollment)
    {
        using var root = new TempDataDirectory();
        var path = Plan(root.Path);
        var broker = new DirectBroker();
        var session = new OpenTapSession(Mock(root.Path), visaBroker: broker)
        {
            SimulatedShutdown = requestEnrollment ? new(broker, ["MOCK::direct"]) : null
        };
        var instrument = new RegisteredInstrument
        {
            Name = "Direct",
            DriverId = "keysight.e3631a",
            VisaAddress = "MOCK::direct",
            Outputs = "psu:1"
        };
        var plan = new TestPlan();
        plan.ChildTestSteps.Add(new DeviceOperationStep { Instrument = instrument, Operation = "Shutdown" });
        plan.Save(path);
        await session.LoadPlanAsync(path);
        if (requestEnrollment)
        {
            var refused = await Assert.ThrowsAsync<InvalidOperationException>(() => session.RunAsync());
            Assert.Contains("isolated worker", refused.Message);
            Assert.Empty(broker.Calls);
        }
        else
        {
            Assert.Equal(RunResult.Passed, (await session.RunAsync()).Result);
            Assert.Equal(["open", ":OUTP1 OFF", "close"], broker.Calls);
        }
        Assert.False(ElectricalRecovery.IsPending(root.Path));
        _ = Assert.Throws<InvalidOperationException>(instrument.RequestShutdownOnRelease);
    }

    private sealed class DirectBroker : IVisaBroker, IVisaSession
    {
        internal List<string> Calls { get; } = [];
        public string ResourceName => "MOCK::direct";
        public int IoTimeoutMilliseconds { get; set; }
        public Task<IVisaSession> OpenAsync(string resourceName, CancellationToken token)
        {
            Assert.Equal(ResourceName, resourceName);
            Calls.Add("open");
            return Task.FromResult<IVisaSession>(this);
        }
        public Task WriteAsync(string command, CancellationToken token) { Calls.Add(command); return Task.CompletedTask; }
        public Task<string> QueryAsync(string command, CancellationToken token) => throw new InvalidOperationException(command);
        public ValueTask DisposeAsync() { Calls.Add("close"); return ValueTask.CompletedTask; }
    }

    private static void AssertTrace(Entry[] events, string mode)
    {
        if (mode is "paused" or "paused-prompt" or "resource-limit")
        {
            string[] gate = mode == "paused" ? ["paused", "cancelled"] : [];
            Assert.Equal(["open", "on", "drain", "finally", .. gate, "off", "verify", "close", "released"],
                events.Select(e => e.Event));
            Assert.Equal(5000, Assert.Single(events, e => e.Event == "on").Timeout);
            Assert.All(events.Where(e => e.Event is "paused" or "off" or "verify"), e => Assert.False(e.Run || e.Broker));
            Assert.All(events.Where(e => e.Event is "cancelled" or "close" or "released"), e => Assert.True(e.Run && e.Broker));
        }
        var two = mode is "early" or "parallel" or "parallel-stop" or "quarantine" or "off-error" or "deadline";
        string[] owners = two ? ["main", "aux"] : ["main"];
        Assert.Equal(owners.Length, events.Count(e => e.Event == "open"));
        Assert.Equal(owners.Length, events.Count(e => e.Event == "close"));
        var firstClose = Array.FindIndex(events, e => e.Event == "close");
        Assert.True(firstClose > Array.FindLastIndex(events, e => e.Event is "off" or "verify" or "deadline"));
        var drained = Array.FindLastIndex(events, e => e.Event is "drain" or "finally");
        Assert.True(firstClose > drained);
        if (mode == "open") _ = Assert.Single(events, e => e.Event == "open-failed");
        if (mode == "deadline") _ = Assert.Single(events, e => e.Event == "deadline");
        foreach (var owner in owners)
        {
            var calls = events.Where(e => e.Owner == owner).ToArray();
            Assert.True(Assert.Single(calls, e => e.Event == "close").Budget);
            if (mode != "open" && !(mode == "quarantine" && owner == "aux"))
                _ = Assert.Single(calls, e => e.Event == "on");
            var skip = mode is "no-ack" or "expired" or "busy" || (mode == "quarantine" && owner == "main")
                || (mode is "deadline" or "parallel-stop" && owner == "aux");
            if (skip)
            {
                Assert.DoesNotContain(calls, e => e.Event is "off" or "verify");
                continue;
            }
            var off = Assert.Single(calls, e => e.Event == "off");
            Assert.True(Array.IndexOf(events, off) > drained);
            if (mode is not ("normal" or "verified")) Assert.InRange(off.Timeout!.Value, 100, mode is "deadline" or "paused" ? 500 : 4000);
            if (mode is "deadline" || (mode == "off-error" && owner == "main"))
            {
                Assert.DoesNotContain(calls, e => e.Event == "verify");
            }
            else
            {
                var verify = Assert.Single(calls, e => e.Event == "verify");
                Assert.True(Array.IndexOf(events, verify) > Array.IndexOf(events, off));
                Assert.InRange(verify.Timeout!.Value, 100, Math.Min(off.Timeout!.Value, mode == "verified" ? 5000 : 4000));
            }
        }
        Assert.All(events.Where(e => e.Event is "off" or "verify"), e =>
        {
            Assert.True(e.Budget);
            Assert.False(e.TransferCancelled);
            Assert.False(e.Tap);
        });
        Assert.All(events.Where(e => e.Event == "finally"), e =>
        {
            Assert.True(e.Open);
            if (mode is "stop" or "safety" or "no-ack" or "expired" or "resource-limit")
                Assert.True(e.Run && e.Broker && e.Tap);
        });
    }
}
