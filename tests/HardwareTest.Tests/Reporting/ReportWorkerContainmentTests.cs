using System.Runtime.InteropServices;
using HardwareTest.Reporting.Pdf;
using Xunit;

namespace HardwareTest.Tests.Reporting;

public sealed class ReportWorkerContainmentTests : IDisposable
{
    private readonly string root = Path.Combine(
        Path.GetTempPath(), "report-worker-containment-" + Guid.NewGuid().ToString("N"));

    [Fact]
    public void Missing_worker_is_refused_without_creating_staging()
    {
        _ = Directory.CreateDirectory(root);

        _ = Assert.Throws<FileNotFoundException>(() => ReportWorkerClient.ResolveWorkerExecutable(
            root, "linux-x64", isWindows: false, architecture: Architecture.X64,
            isLinux: true, isMacOS: false));

        Assert.Empty(Directory.EnumerateFileSystemEntries(root));
    }

    [Fact]
    public void Missing_staging_is_refused_before_limits_or_restrictions()
    {
        _ = Directory.CreateDirectory(root);
        var limitsCalled = false;
        var restrictionsCalled = false;

        _ = Assert.Throws<InvalidDataException>(() => ReportWorkerSandbox.Prepare(
            root,
            () => limitsCalled = true,
            (_, _) => restrictionsCalled = true));

        Assert.False(limitsCalled);
        Assert.False(restrictionsCalled);
    }

    [Fact]
    public void Failed_resource_limits_prevent_restriction_and_readiness()
    {
        CreateStagingDirectories();
        var restrictionsCalled = false;

        var error = Assert.Throws<InvalidOperationException>(() => ReportWorkerSandbox.Prepare(
            root,
            () => throw new InvalidOperationException("controlled resource-limit failure"),
            (_, _) => restrictionsCalled = true));

        Assert.Contains("resource-limit", error.Message, StringComparison.Ordinal);
        Assert.False(restrictionsCalled);
    }

    [Fact]
    public void Failed_restriction_prevents_worker_readiness()
    {
        CreateStagingDirectories();
        var limitsCalled = false;

        var error = Assert.Throws<InvalidOperationException>(() => ReportWorkerSandbox.Prepare(
            root,
            () => limitsCalled = true,
            (_, _) => throw new InvalidOperationException("controlled restriction failure")));

        Assert.True(limitsCalled);
        Assert.Contains("restriction", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Cancellation_kills_and_reaps_worker()
    {
        var process = new FakeProcess();
        using var cancellation = new CancellationTokenSource(TimeSpan.FromMilliseconds(20));

        _ = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => ExchangeAsync(
            process, TimeSpan.FromSeconds(5), cancellation.Token));

        Assert.Equal(1, process.KillCalls);
        Assert.Equal(1, process.WaitCalls);
        Assert.True(process.HasExited);
    }

    [Fact]
    public async Task Timeout_kills_and_reaps_worker()
    {
        var process = new FakeProcess();

        _ = await Assert.ThrowsAsync<TimeoutException>(() => ExchangeAsync(
            process, TimeSpan.FromMilliseconds(10), CancellationToken.None));

        Assert.Equal(1, process.KillCalls);
        Assert.Equal(1, process.WaitCalls);
        Assert.True(process.HasExited);
    }

    [Fact]
    public async Task Failed_readiness_is_reaped_without_start_signal()
    {
        var process = new FakeProcess { HasExited = true };
        using var input = new MemoryStream();
        using var output = new MemoryStream();
        using var error = new StreamReader(new MemoryStream());

        _ = await Assert.ThrowsAsync<InvalidOperationException>(() => ReportWorkerClient.ExchangeWithWorkerAsync(
            process, input, output, error, root,
            TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(1), TimeSpan.FromMilliseconds(1),
            CancellationToken.None));

        Assert.Equal(0, process.KillCalls);
        Assert.Equal(1, process.WaitCalls);
        Assert.Empty(input.ToArray());
    }

    [Fact]
    public void Failed_work_removes_private_staging()
    {
        string? staged = null;

        _ = Assert.Throws<InvalidOperationException>(() => ReportWorkerClient.InPrivateWorkspace<int>(directory =>
        {
            staged = directory;
            _ = Directory.CreateDirectory(Path.Combine(directory, ReportWorkerClient.InputDirectoryName));
            throw new InvalidOperationException("controlled worker failure");
        }));

        Assert.NotNull(staged);
        Assert.False(Directory.Exists(staged));
    }

    private async Task<ReportWorkerResponse> ExchangeAsync(
        FakeProcess process,
        TimeSpan maxWallTime,
        CancellationToken cancellationToken)
    {
        _ = Directory.CreateDirectory(Path.Combine(root, ReportWorkerClient.OutputDirectoryName));
        using var input = new MemoryStream();
        using var output = new MemoryStream([ReportWorkerClient.WorkerReadyByte]);
        using var error = new StreamReader(new MemoryStream());
        return await ReportWorkerClient.ExchangeWithWorkerAsync(
            process, input, output, error, root,
            maxWallTime, TimeSpan.FromSeconds(1), TimeSpan.FromMilliseconds(1), cancellationToken);
    }

    private void CreateStagingDirectories()
    {
        _ = Directory.CreateDirectory(Path.Combine(root, ReportWorkerClient.InputDirectoryName));
        _ = Directory.CreateDirectory(Path.Combine(root, ReportWorkerClient.OutputDirectoryName));
    }

    private sealed class FakeProcess : IReportWorkerProcess
    {
        public bool HasExited { get; set; }
        public int ExitCode => 0;
        public long WorkingSet64 => 0;
        public TimeSpan TotalProcessorTime => TimeSpan.Zero;
        public int KillCalls { get; private set; }
        public int WaitCalls { get; private set; }

        public void Refresh() { }

        public void Kill()
        {
            KillCalls++;
            HasExited = true;
        }

        public Task WaitForExitAsync(CancellationToken cancellationToken)
        {
            WaitCalls++;
            return HasExited
                ? Task.CompletedTask
                : Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
        }
    }

    public void Dispose()
    {
        if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
    }
}
