using System.Reflection;
using System.Text.Json;
using HardwareTest.Core.Crash;
using HardwareTest.Core.Hardware;
using HardwareTest.Core.Runs;
using HardwareTest.Core.Serialization;
using HardwareTest.Core.Settings;
using HardwareTest.OpenTap.Host;
using OpenTap;
using Serilog;
using Xunit;

namespace HardwareTest.Tests.OpenTap;

[Collection("OpenTapSerial")]
public sealed class HelperCompletionEvidenceTests
{
    private sealed class CallbackReport(Action<OpenTapProgress> action) : IProgress<OpenTapProgress>
    { public void Report(OpenTapProgress value) => action(value); }
    private sealed class PassingStep : TestStep
    { public override void Run() => UpgradeVerdict(Verdict.Pass); }
    private static OpenTapSession BareSession(IBenchOperationCoordinator? bench = null)
    {
        var session = new OpenTapSession(new AppSettings { UseMockVisa = true }, bench: bench);
        var plan = new TestPlan(); plan.ChildTestSteps.Add(new PassingStep());
        typeof(OpenTapSession).GetMethod("BindPlan", BindingFlags.Instance | BindingFlags.NonPublic)!
            .Invoke(session, [plan, "completion.TapPlan", "completion", null, null]);
        return session;
    }

    [Fact]
    public async Task Passing_execution_does_not_publish_success_before_bench_release_failure()
    {
        var session = BareSession(new FailingBench()); var terminals = new List<OpenTapProgress>();
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => session.RunAsync(new CallbackReport(p => { if (p.IsCompleted) terminals.Add(p); })));
        Assert.Equal("bench release fixture", error.Message);
        Assert.Empty(terminals);
        Assert.False(session.IsExecuting);
    }

    [Fact]
    public async Task Rejected_terminal_observer_retains_post_cleanup_summary_and_releases_admission()
    {
        var bench = new BenchOperationCoordinator(); var session = BareSession(bench); var terminals = 0;
        var error = await Assert.ThrowsAsync<OpenTapProgressDeliveryException>(() => session.RunAsync(new CallbackReport(p =>
        {
            if (!p.IsCompleted) return;
            terminals++;
            Assert.True(session.IsExecuting);
            Assert.Null(bench.Current);
            Assert.False(session.TryGetParameter("missing", out _));
            Assert.False(session.TryGetStepConditionSummary("missing", out _));
            throw new InvalidOperationException("terminal observer fixture");
        })));
        Assert.Equal(1, terminals);
        Assert.Equal(RunResult.Passed, error.Summary.Result);
        Assert.Contains("terminal observer fixture", error.InnerException!.Message);
        Assert.False(session.IsExecuting);
        Assert.Null(bench.Current);
        Assert.Equal(RunResult.Passed, (await session.RunAsync()).Result);
    }

    [Fact]
    public async Task Throwing_initial_context_observer_cannot_retain_owned_control()
    {
        using var logger = new LoggerConfiguration().CreateLogger();
        using var context = new OpenTapRunContext(new AppSettings(), logger);
        _ = await Assert.ThrowsAsync<InvalidOperationException>(() => context.ExecuteAsync(new TestPlan(), "raw", null, null,
            new CallbackReport(_ => throw new InvalidOperationException("starting observer fixture")), CancellationToken.None, "raw",
            (_, _, _, _, _) => { }, (_, _) => null, null, null, null));
        Assert.False(context.Control.Token.CanBeCanceled);
    }

    [Fact]
    public void Detailed_attempts_are_capture_owned_and_preserve_schema_v1_outcome_vocabulary()
    {
        var first = new SafetyAttemptObservation(); first.MarkUnverified();
        var second = new SafetyAttemptObservation(); second.MarkUnverified(); second.MarkFailed(); second.MarkUnverified();
        Assert.Equal(SafetyAttemptStatus.Unverified, first.Status);
        Assert.Equal(SafetyAttemptStatus.Failed, second.Status);
        var report = CrashDossierWriter.BuildReport(null, false, "fixture", SafeStopOutcome.Failed, null, null, null, false);
        report.SafetyAttempt = first.Status;
        var json = JsonSerializer.Serialize(report, AppJsonContext.Default.CrashReportDocument);
        Assert.Contains("\"safeStopOutcome\": \"Failed\"", json);
        var actual = JsonSerializer.Deserialize(json, AppJsonContext.Default.CrashReportDocument)!;
        Assert.Equal(SafeStopOutcome.Failed, actual.SafeStopOutcome);
        Assert.Equal(SafetyAttemptStatus.Unverified, actual.SafetyAttempt);
        using var parsed = JsonDocument.Parse(json);
        // A legacy reader's enum vocabulary still accepts the original field.
        Assert.True(Enum.TryParse<SafeStopOutcome>(parsed.RootElement.GetProperty("safeStopOutcome").GetString(), out _));
    }

    private sealed class FailingBench : IBenchOperationCoordinator
    {
        public BenchOperation? Current => BenchOperation.Run;
        public bool TryEnter(BenchOperation operation, out IDisposable? lease, out string statusMessage)
        { lease = new FailingRelease(); statusMessage = ""; return true; }
        private sealed class FailingRelease : IDisposable
        { public void Dispose() => throw new InvalidOperationException("bench release fixture"); }
    }
}
