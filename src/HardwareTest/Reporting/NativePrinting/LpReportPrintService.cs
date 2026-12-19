using System.Diagnostics;
using HardwareTest.Core.Credentials;

namespace HardwareTest.Reporting.NativePrinting;

public interface ILpPrintBackend
{
    Task<int> SubmitAsync(string pdfPath, CancellationToken cancellationToken);
    Task<int> SubmitAsync(
        string pdfPath,
        ReportActionAuthorization? authorization,
        CancellationToken cancellationToken)
    {
        if (authorization is null) return SubmitAsync(pdfPath, cancellationToken);
        authorization.Dispose();
        return Task.FromException<int>(
            new InvalidOperationException("This lp backend cannot consume report authorization."));
    }
}

public sealed class LpReportPrintService(ILpPrintBackend backend) : IReportPrintService
{
    public async Task<string> PrintAsync(string pdfPath, CancellationToken cancellationToken = default)
        => await PrintAsync(pdfPath, null, cancellationToken).ConfigureAwait(false);

    public async Task<string> PrintAsync(
        string pdfPath,
        ReportActionAuthorization? authorization,
        CancellationToken cancellationToken = default)
    {
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            var exitCode = await backend.SubmitAsync(pdfPath, authorization, cancellationToken).ConfigureAwait(false);
            return exitCode == 0
                ? "Submitted to printer."
                : $"Print failed: lp exited with code {exitCode}. Retry, save a copy, or open the PDF viewer.";
        }
        catch (OperationCanceledException) { return "Print cancelled. No submission was confirmed."; }
        catch (Exception ex) { return "Print failed: " + ex.Message + " Retry, save a copy, or open the PDF viewer."; }
        finally { authorization?.Dispose(); }
    }
}

public sealed class SystemLpPrintBackend(Func<ProcessStartInfo, Process?>? startProcess = null) : ILpPrintBackend
{
    internal static ProcessStartInfo CreateStartInfo(string pdfPath)
    {
        var start = new ProcessStartInfo("lp") { UseShellExecute = false, CreateNoWindow = true };
        start.ArgumentList.Add(pdfPath);
        return start;
    }

    public Task<int> SubmitAsync(string pdfPath, CancellationToken cancellationToken)
        => SubmitAsync(pdfPath, null, cancellationToken);

    public Task<int> SubmitAsync(
        string pdfPath,
        ReportActionAuthorization? authorization,
        CancellationToken cancellationToken) => Task.Run(async () =>
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (authorization is not null)
        {
            if (authorization.Action != ReportActionKind.Print)
                throw new InvalidOperationException("Report authorization is not valid for printing.");
            authorization.Consume(new ReportActionSubmission(pdfPath));
        }
        var launcher = startProcess ?? (info => Process.Start(info));
        using var process = launcher(CreateStartInfo(pdfPath)) ?? throw new IOException("lp could not be started.");
        try { await process.WaitForExitAsync(cancellationToken).ConfigureAwait(false); }
        catch (OperationCanceledException)
        {
            // Reap the process before releasing its resources. A spooler may already have accepted the job.
            try { if (!process.HasExited) process.Kill(entireProcessTree: true); } catch (InvalidOperationException) { }
            await process.WaitForExitAsync(CancellationToken.None).ConfigureAwait(false);
            throw;
        }
        return process.ExitCode;
    }, cancellationToken);
}
