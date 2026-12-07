using System.Diagnostics;
using System.Reflection;
using System.Runtime.InteropServices;
using HardwareTest.Core.Hardware.Safety;
using HardwareTest.OpenTap.Host.Worker;
using HardwareTest.Tests.Fixtures;
using Xunit;

namespace HardwareTest.Tests.OpenTap;

[Collection("OpenTapSerial")]
public sealed class WorkerKernelExitObserverTests
{
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(15);
    private static TaskCompletionSource Signal() => new(TaskCreationOptions.RunContinuationsAsynchronously);
    private static Process Create(string releaseFile, bool events = false)
    {
        var path = Environment.GetEnvironmentVariable("HARDWARETEST_WORKER_FIXTURE");
        if (string.IsNullOrWhiteSpace(path))
        {
            var directory = new DirectoryInfo(AppContext.BaseDirectory);
            while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "Directory.Build.props"))) directory = directory.Parent;
            Assert.NotNull(directory);
            var configuration = typeof(WorkerKernelExitObserverTests).Assembly.GetCustomAttribute<AssemblyConfigurationAttribute>()!.Configuration;
            path = Path.Combine(directory.FullName, "tests", "HardwareTest.OpenTap.WorkerFixture", "bin", configuration,
                "net10.0", RuntimeInformation.RuntimeIdentifier, "HardwareTest.OpenTap.WorkerFixture" + (OperatingSystem.IsWindows() ? ".exe" : ""));
        }
        Assert.True(File.Exists(path), "Build the actual Worker fixture: " + path);
        var info = new ProcessStartInfo(path)
        { UseShellExecute = false, RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true };
        info.ArgumentList.Add("--kernel-exit-fixture"); info.ArgumentList.Add(releaseFile);
        return new() { StartInfo = info, EnableRaisingEvents = events };
    }
    private static async Task Ready(Process process)
    {
        Assert.True(process.Start());
        Assert.Equal("kernel-fixture-ready", await process.StandardError.ReadLineAsync().WaitAsync(Limit));
    }
    private static async Task Cleanup(Process process, string releaseFile, Task? stream = null)
    {
        await File.WriteAllTextAsync(releaseFile, "release inherited writer");
        // These fixture Processes have no blocking event handler at this point.
        if (!process.WaitForExit(0)) process.Kill(entireProcessTree: true);
        Assert.True(process.WaitForExit(15_000));
        // Keep the release file alive until the inherited writer has closed its
        // stream, even in cases that did not start a reader during the test.
        await (stream ?? process.StandardError.ReadToEndAsync()).WaitAsync(Limit);
    }

    [Fact]
    public async Task Exact_kernel_exit_completes_while_inherited_stderr_and_windows_managed_callback_remain_held()
    {
        using var temp = new TempDataDirectory(); var releaseFile = Path.Combine(temp.Path, "release-writer");
        using var process = Create(releaseFile, events: OperatingSystem.IsWindows());
        using var releaseEvent = new ManualResetEventSlim(); var eventEntered = Signal(); var eventLeft = Signal();
        if (OperatingSystem.IsWindows())
        {
            process.Exited += (_, _) =>
        {
            _ = eventEntered.TrySetResult();
            try { if (!releaseEvent.Wait(Limit)) throw new TimeoutException("Managed event was not released."); }
            finally { _ = eventLeft.TrySetResult(); }
        };
        }
        // The production observer is constructed before the successful launch.
        var observer = new WorkerKernelExitObserver(process); Task<string>? stderr = null;
        try
        {
            await Ready(process); observer.BindSuccessfulLaunchAndStart(); stderr = process.StandardError.ReadToEndAsync();
            await process.StandardInput.WriteLineAsync("exit"); await process.StandardInput.FlushAsync();
            if (OperatingSystem.IsWindows()) await eventEntered.Task.WaitAsync(Limit);
            var result = await observer.Completion.WaitAsync(Limit); await observer.JoinObserver().WaitAsync(Limit);
            Assert.True(result.ExitConfirmed); Assert.True(result.OwnershipConfirmed); Assert.Null(result.Actual.Failure);
            Assert.False(stderr.IsCompleted);
            if (OperatingSystem.IsWindows()) Assert.False(eventLeft.Task.IsCompleted);
        }
        finally
        {
            releaseEvent.Set();
            if (OperatingSystem.IsWindows() && eventEntered.Task.IsCompleted) await eventLeft.Task.WaitAsync(Limit);
            await Cleanup(process, releaseFile, stderr);
        }
    }

    private sealed class Launcher(Exception? before = null, Exception? after = null,
        Action? entry = null, Exception? entryError = null, Exception? exitError = null) : IBenchOwnedThreadLauncher
    {
        public void Prepare(BenchOwnedWorkKind kind) { }
        public void Start(BenchOwnedWorkKind kind, Thread thread) => thread.UnsafeStart();
        public void BeforeObserverRegistration(BenchOwnedWorkKind kind) { if (kind == BenchOwnedWorkKind.ProcessExit && before is not null) throw before; }
        public void AfterObserverRegistration(BenchOwnedWorkKind kind) { if (kind == BenchOwnedWorkKind.ProcessExit && after is not null) throw after; }
        public void BeforeObserverEntry(BenchOwnedWorkKind kind)
        { if (kind != BenchOwnedWorkKind.ProcessExit) return; entry?.Invoke(); if (entryError is not null) throw entryError; }
        public void BeforeObserverExit(BenchOwnedWorkKind kind) { if (kind == BenchOwnedWorkKind.ProcessExit && exitError is not null) throw exitError; }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Preparation_failure_keeps_an_installed_observer_owned_until_it_actually_returns(bool installed)
    {
        using var temp = new TempDataDirectory(); var releaseFile = Path.Combine(temp.Path, "release-writer");
        using var process = Create(releaseFile); using var releaseObserver = new ManualResetEventSlim();
        var entered = Signal(); var error = new IOException("observer preparation");
        var launcher = new Launcher(before: installed ? null : error, after: installed ? error : null, entry: () =>
        { entered.SetResult(); if (!releaseObserver.Wait(Limit)) throw new TimeoutException("Observer was not released."); });
        var observer = new WorkerKernelExitObserver(process, launcher);
        try
        {
            await Ready(process); observer.BindSuccessfulLaunchAndStart();
            if (installed)
            {
                await entered.Task.WaitAsync(Limit);
                Assert.False(observer.Completion.IsCompleted); Assert.False(observer.JoinObserver().IsCompleted);
            }
            releaseObserver.Set();
            var result = await observer.Completion.WaitAsync(Limit); await observer.JoinObserver().WaitAsync(Limit);
            Assert.Same(error, result.ObserverPreparationFailure); Assert.False(result.ExitConfirmed); Assert.False(result.OwnershipConfirmed);
            Assert.Same(error, (await observer.ExitOnly.WaitAsync(Limit)).Failure); Assert.Same(error, result.Actual.Failure);
            Assert.Equal(BenchOwnedHandoffState.NotStarted, result.Work.Handoff); Assert.False(result.Work.ActualEntered);
            Assert.False(process.WaitForExit(0));
            if (OperatingSystem.IsWindows()) Assert.False(process.SafeHandle.IsClosed);
        }
        finally { releaseObserver.Set(); await Cleanup(process, releaseFile); }
    }

    [Fact]
    public async Task Exit_fact_survives_paired_observer_errors_while_cleanup_ownership_remains_unconfirmed()
    {
        using var temp = new TempDataDirectory(); var releaseFile = Path.Combine(temp.Path, "release-writer");
        using var process = Create(releaseFile); var entry = new IOException("observer entry"); var exit = new IOException("observer exit");
        var observer = new WorkerKernelExitObserver(process, new Launcher(entryError: entry, exitError: exit));
        try
        {
            await Ready(process); observer.BindSuccessfulLaunchAndStart();
            await process.StandardInput.WriteLineAsync("exit"); await process.StandardInput.FlushAsync();
            var result = await observer.Completion.WaitAsync(Limit); await observer.JoinObserver().WaitAsync(Limit);
            Assert.True(result.ExitConfirmed); Assert.False(result.OwnershipConfirmed);
            Assert.Same(entry, result.ObserverEntryFailure); Assert.Same(exit, result.ObserverExitFailure);
        }
        finally { await Cleanup(process, releaseFile); }
    }

    [Fact]
    public async Task Missing_successful_launch_binding_never_becomes_an_exit_fact()
    {
        using var process = new Process(); var observer = new WorkerKernelExitObserver(process);
        observer.BindSuccessfulLaunchAndStart();
        var result = await observer.Completion.WaitAsync(Limit); await observer.JoinObserver().WaitAsync(Limit);
        Assert.False(result.ExitConfirmed); Assert.Equal(BenchKernelProcessState.Unknown, result.Actual.State);
        Assert.NotNull(result.Actual.Failure);
        _ = Assert.Throws<InvalidOperationException>(observer.BindSuccessfulLaunchAndStart);
    }

    [Fact]
    public async Task Exact_exit_only_fact_does_not_join_held_observer_cleanup_or_inherited_streams()
    {
        using var temp = new TempDataDirectory(); var releaseFile = Path.Combine(temp.Path, "release-writer");
        using var process = Create(releaseFile); using var releaseObserver = new ManualResetEventSlim(); var entered = Signal();
        var observer = new WorkerKernelExitObserver(process, new Launcher(entry: () =>
        { entered.SetResult(); if (!releaseObserver.Wait(Limit)) throw new TimeoutException("Observer was not released."); }));
        Task<string>? stderr = null;
        try
        {
            await Ready(process); observer.BindSuccessfulLaunchAndStart(); stderr = process.StandardError.ReadToEndAsync();
            await process.StandardInput.WriteLineAsync("exit"); await process.StandardInput.FlushAsync();
            var actual = await observer.ExitOnly.WaitAsync(Limit); await entered.Task.WaitAsync(Limit);
            Assert.Equal(BenchKernelProcessState.Exited, actual.State); Assert.Null(actual.Failure);
            Assert.False(observer.Completion.IsCompleted); Assert.False(observer.JoinObserver().IsCompleted); Assert.False(stderr.IsCompleted);
            releaseObserver.Set(); var settled = await observer.Completion.WaitAsync(Limit); await observer.JoinObserver().WaitAsync(Limit);
            Assert.True(settled.ExitConfirmed); Assert.True(settled.OwnershipConfirmed); Assert.False(stderr.IsCompleted);
        }
        finally { releaseObserver.Set(); await Cleanup(process, releaseFile, stderr); }
    }

    private sealed class LateLauncher(Action awaitWorker) : IBenchOwnedThreadLauncher
    {
        internal readonly IOException Error = new("late kernel launcher diagnostic");
        public void Prepare(BenchOwnedWorkKind kind) { }
        public void Start(BenchOwnedWorkKind kind, Thread thread)
        { thread.UnsafeStart(); if (kind == BenchOwnedWorkKind.ProcessExit) { awaitWorker(); throw Error; } }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Positive_probe_ownership_survives_both_orders_of_worker_wins_and_late_launcher_error(bool completeFirst)
    {
        using var temp = new TempDataDirectory(); var releaseFile = Path.Combine(temp.Path, "release-writer");
        using var process = Create(releaseFile); WorkerKernelExitObserver? observer = null;
        var launcher = new LateLauncher(() =>
        { Assert.True(SpinWait.SpinUntil(() => completeFirst ? observer!.Work.Completion.IsCompleted : observer!.Work.Current.ActualEntered, Limit)); });
        observer = new(process, launcher);
        try
        {
            await Ready(process);
            if (completeFirst) { await process.StandardInput.WriteLineAsync("exit"); await process.StandardInput.FlushAsync(); }
            observer.BindSuccessfulLaunchAndStart();
            if (!completeFirst) { await process.StandardInput.WriteLineAsync("exit"); await process.StandardInput.FlushAsync(); }
            var result = await observer.Completion.WaitAsync(Limit); await observer.JoinObserver().WaitAsync(Limit);
            Assert.True(result.ExitConfirmed); Assert.True(result.OwnershipConfirmed);
            Assert.Same(launcher.Error, observer.Work.Current.LauncherFailure);
        }
        finally { await Cleanup(process, releaseFile); }
    }
}
