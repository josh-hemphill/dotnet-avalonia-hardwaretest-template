using HardwareTest.Core.Credentials;
using HardwareTest.Reporting.NativePrinting;
using Xunit;

namespace HardwareTest.ViewModels.Tests;

public sealed class LpReportPrintServiceTests
{
    [Fact]
    public void Exact_path_is_one_argument_without_shell_interpretation()
    {
        const string path = "/reports/old revision;$(touch bad).pdf";
        var start = SystemLpPrintBackend.CreateStartInfo(path);
        Assert.Equal("lp", start.FileName);
        Assert.False(start.UseShellExecute);
        Assert.Equal([path], start.ArgumentList);
        Assert.Empty(start.Arguments);
    }

    [Theory]
    [InlineData(0, "Submitted to printer")]
    [InlineData(1, "Print failed")]
    public async Task Reports_submission_only_after_successful_exit(int code, string expected)
    {
        var completion = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        var backend = new Backend(completion.Task);
        var operation = new LpReportPrintService(backend).PrintAsync("revision.pdf");
        Assert.False(operation.IsCompleted);
        completion.SetResult(code);
        Assert.StartsWith(expected, await operation);
        Assert.Equal("revision.pdf", backend.Path);
    }

    [Fact]
    public async Task Missing_lp_does_not_claim_submission_or_fall_back_to_viewer()
    {
        var service = new LpReportPrintService(new Backend(Task.FromException<int>(new IOException("lp is unavailable"))));
        Assert.StartsWith("Print failed", await service.PrintAsync("revision.pdf"));
    }

    [Fact]
    public async Task System_backend_consumes_authorization_immediately_before_launcher()
    {
        var consumed = 0;
        var launched = 0;
        var authorization = new ReportActionAuthorization(
            Guid.NewGuid(), ReportActionKind.Print, "run", "revision", "certification", "revision.pdf",
            submission =>
            {
                Assert.Equal("revision.pdf", submission.Path);
                Interlocked.Increment(ref consumed);
            },
            _ => { });
        Assert.True(authorization.TryAdopt(
            authorization.TransitionId, "run", "revision", "certification", "revision.pdf"));
        var backend = new SystemLpPrintBackend(_ =>
        {
            Assert.Equal(1, Volatile.Read(ref consumed));
            Interlocked.Increment(ref launched);
            return null;
        });

        var result = await new LpReportPrintService(backend)
            .PrintAsync("revision.pdf", authorization);

        Assert.StartsWith("Print failed", result);
        Assert.Equal(1, consumed);
        Assert.Equal(1, launched);
    }

    [Theory]
    [InlineData("live")]
    [InlineData("expired")]
    [InlineData("revoked")]
    public async Task Physical_grant_is_rechecked_at_system_launcher_after_queueing(string scenario)
    {
        using var issued = new PhysicalPrintFixture();
        using var grant = await issued.IssueAsync();
        var launches = 0;
        var backend = new SystemLpPrintBackend(_ => { Interlocked.Increment(ref launches); return null; });
        var resume = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        async Task<string> Submit()
        {
            await resume.Task;
            return await new LpReportPrintService(backend).PrintAsync(grant.PdfPath, grant);
        }
        var queued = Submit();
        Assert.True(grant.IsActive);
        issued.Change(scenario);
        resume.SetResult();
        _ = await queued;
        Assert.Equal(scenario == "live" ? 1 : 0, launches);
        Assert.False(grant.IsActive);
        _ = Assert.ThrowsAny<InvalidOperationException>(() => grant.Consume(new ReportActionSubmission(grant.PdfPath)));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Queued_backend_consumes_or_revokes_authorization_at_submission(bool cancel)
    {
        var consumed = 0;
        var revoked = 0;
        var authorization = new ReportActionAuthorization(
            Guid.NewGuid(), ReportActionKind.Print, "run", "revision", "certification", "revision.pdf",
            _ => Interlocked.Increment(ref consumed),
            _ => Interlocked.Increment(ref revoked));
        Assert.True(authorization.TryAdopt(
            authorization.TransitionId, "run", "revision", "certification", "revision.pdf"));
        var backend = new QueuedBackend();
        using var cancellation = new CancellationTokenSource();
        var operation = new LpReportPrintService(backend)
            .PrintAsync("revision.pdf", authorization, cancellation.Token);
        await backend.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(authorization.IsActive);
        if (cancel) cancellation.Cancel();

        _ = backend.Release.TrySetResult();
        var result = await operation;

        Assert.StartsWith(cancel ? "Print cancelled" : "Submitted to printer", result);
        Assert.Equal(cancel ? 0 : 1, consumed);
        Assert.Equal(cancel ? 1 : 0, revoked);
        Assert.False(authorization.IsActive);
    }

    private sealed class Backend(Task<int> result) : ILpPrintBackend
    {
        public string? Path { get; private set; }
        public Task<int> SubmitAsync(string pdfPath, CancellationToken cancellationToken) { Path = pdfPath; return result; }
    }

    private sealed class QueuedBackend : ILpPrintBackend
    {
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task<int> SubmitAsync(string pdfPath, CancellationToken cancellationToken)
            => throw new InvalidOperationException("The authorization-aware submission overload is required.");

        public async Task<int> SubmitAsync(
            string pdfPath,
            ReportActionAuthorization? authorization,
            CancellationToken cancellationToken)
        {
            _ = Started.TrySetResult();
            await Release.Task;
            cancellationToken.ThrowIfCancellationRequested();
            authorization?.Consume(new ReportActionSubmission(pdfPath));
            return 0;
        }
    }
}
