using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using Microsoft.Win32.SafeHandles;

namespace HardwareTest.Reporting.Pdf;

/// Launches bounded, one-shot native report operations outside the long-lived caller process.
public static class ReportWorkerClient
{
    private static readonly SemaphoreSlim WorkerGate = new(1, 1);
    public const string ExecutableName = "HardwareTest.Report.Worker";
    internal const string WorkerSwitch = "--hardwaretest-report-worker";
    internal const string InputDirectoryName = "input";
    internal const string OutputDirectoryName = "output";
    internal const string RequestFileName = "request.json";
    internal const string ResponseFileName = "response.json";
    internal const string InputPdfFileName = "input.pdf";
    internal const string OutputPdfFileName = "output.pdf";
    internal const string PrintPageFileName = "print-page.png";
    internal const byte WorkerReadyByte = 0x48;
    internal const byte WorkerStartByte = 0x54;

    public static byte[] Compile(
        TypstReportAssets assets,
        IReadOnlyDictionary<string, string>? inputs = null,
        IReadOnlyDictionary<string, string>? textFiles = null,
        CancellationToken cancellationToken = default)
    {
        var request = new ReportWorkerRequest
        {
            Operation = ReportWorkerOperations.Compile,
            Template = assets.Template,
            Libraries = assets.Libraries.ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.Ordinal),
            Inputs = inputs is null
                ? new(StringComparer.Ordinal)
                : inputs.ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.Ordinal),
            TextFiles = textFiles is null
                ? new(StringComparer.Ordinal)
                : textFiles.ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.Ordinal),
        };
        ReportWorkerLimits.ValidateCompileRequest(request);
        return InWorkspace(request, null, (outputDirectory, response) =>
        {
            RequireSuccess(response);
            return ReadBoundedFile(
                Path.Combine(outputDirectory, OutputPdfFileName),
                ReportWorkerLimits.MaxCompiledPdfBytes,
                "compiled PDF",
                cancellationToken);
        }, cancellationToken);
    }

    public static IReadOnlyList<ReportPreviewPage> RenderPreview(
        string pdfPath,
        CancellationToken cancellationToken = default) => RenderPreviewPages(pdfPath, -1, cancellationToken).Pages;

    /// Renders only the requested page and reports the page count from the same PDF inspection.
    public static (int PageCount, ReportPreviewPage Page) RenderPreviewPage(
        string pdfPath, int zeroBasedPage, CancellationToken cancellationToken = default)
    {
        if (zeroBasedPage is < 0 or >= ReportWorkerLimits.MaxDocumentPages)
            throw new ArgumentOutOfRangeException(nameof(zeroBasedPage));
        var (pageCount, pages) = RenderPreviewPages(pdfPath, zeroBasedPage, cancellationToken);
        return (pageCount, pages[0]);
    }

    private static (int PageCount, IReadOnlyList<ReportPreviewPage> Pages) RenderPreviewPages(
        string pdfPath, int pageIndex, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(pdfPath);
        var request = new ReportWorkerRequest { Operation = ReportWorkerOperations.Preview, PageIndex = pageIndex };
        return InWorkspace(request, (inputDirectory, token) => CopyInputPdf(pdfPath, inputDirectory, token), (outputDirectory, response) =>
        {
            RequireSuccess(response);
            if (response.Pages.Count is < 1 or > ReportWorkerLimits.MaxPreviewPages)
                throw new InvalidDataException("Report worker returned an invalid preview page count.");
            if (pageIndex >= 0 && (response.Pages.Count != 1 || response.PageCount <= pageIndex
                || response.PageCount > ReportWorkerLimits.MaxDocumentPages))
            {
                throw new InvalidDataException("Report worker returned an invalid preview page selection.");
            }

            long aggregatePixels = 0;
            long aggregateBytes = 0;
            var pages = new List<ReportPreviewPage>(response.Pages.Count);
            for (var index = 0; index < response.Pages.Count; index++)
            {
                var page = response.Pages[index];
                var expected = $"page-{(pageIndex >= 0 ? pageIndex : index):D2}.png";
                if (!string.Equals(page.FileName, expected, StringComparison.Ordinal))
                    throw new InvalidDataException("Report worker returned an invalid preview filename.");
                aggregatePixels = ReportWorkerLimits.ValidateRenderedPage(page.Width, page.Height, aggregatePixels);
                if (page.EncodedBytes is < 1 or > ReportWorkerLimits.MaxEncodedPreviewBytes)
                    throw new InvalidDataException("Report worker returned an invalid preview byte count.");
                aggregateBytes = checked(aggregateBytes + page.EncodedBytes);
                if (aggregateBytes > ReportWorkerLimits.MaxEncodedPreviewBytes)
                    throw new InvalidDataException("Report worker preview exceeds the encoded output limit.");
                var bytes = ReadBoundedFile(
                    Path.Combine(outputDirectory, expected), page.EncodedBytes, "preview page",
                    cancellationToken, requireExactLimit: true);
                _ = ReportPngValidator.Validate(
                    bytes, page.Width, page.Height, ReportWorkerLimits.MaxEncodedPreviewBytes);
                pages.Add(new(bytes, page.Width, page.Height));
            }
            return (response.PageCount, pages);
        }, cancellationToken);
    }

    public static IReadOnlyList<(double WidthPoints, double HeightPoints)> InspectPdf(
        string pdfPath,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(pdfPath);
        var request = new ReportWorkerRequest { Operation = ReportWorkerOperations.InspectPdf };
        return InWorkspace(request, (inputDirectory, token) => CopyInputPdf(pdfPath, inputDirectory, token), (_, response) =>
        {
            RequireSuccess(response);
            ReportWorkerLimits.ValidatePdfInspection(
                response.PageCount, response.PageSizes.Count,
                ReportWorkerLimits.MaxDocumentPages, "print");
            if (response.PageSizes.Any(size => !double.IsFinite(size.WidthPoints)
                    || !double.IsFinite(size.HeightPoints) || size.WidthPoints <= 0 || size.HeightPoints <= 0))
            {
                throw new InvalidDataException("Report worker returned invalid print page geometry.");
            }
            return response.PageSizes
                .Select(size => (size.WidthPoints, size.HeightPoints))
                .ToArray();
        }, cancellationToken);
    }

    public static ReportPreviewPage RenderPrintPage(
        string pdfPath,
        int zeroBasedPage,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(pdfPath);
        if (zeroBasedPage < 0) throw new ArgumentOutOfRangeException(nameof(zeroBasedPage));
        var request = new ReportWorkerRequest
        {
            Operation = ReportWorkerOperations.PrintPage,
            PageIndex = zeroBasedPage,
        };
        return InWorkspace(request, (inputDirectory, token) => CopyInputPdf(pdfPath, inputDirectory, token), (outputDirectory, response) =>
        {
            RequireSuccess(response);
            if (response.Pages is not [var page]
                || !string.Equals(page.FileName, PrintPageFileName, StringComparison.Ordinal)
                || page.EncodedBytes is < 1 or > ReportWorkerLimits.MaxEncodedPrintBytes)
            {
                throw new InvalidDataException("Report worker returned an invalid print page.");
            }
            ReportWorkerLimits.ValidateRenderedPrintPage(page.Width, page.Height);
            var bytes = ReadBoundedFile(
                Path.Combine(outputDirectory, PrintPageFileName), page.EncodedBytes,
                "print page", cancellationToken, requireExactLimit: true);
            _ = ReportPngValidator.Validate(
                bytes, page.Width, page.Height, ReportWorkerLimits.MaxEncodedPrintBytes);
            return new ReportPreviewPage(bytes, page.Width, page.Height);
        }, cancellationToken);
    }

    private static T InWorkspace<T>(ReportWorkerRequest request, Action<string, CancellationToken>? prepare,
        Func<string, ReportWorkerResponse, T> read, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        WorkerGate.Wait(cancellationToken);
        try
        {
            var executable = ResolveWorkerExecutable();
            return InPrivateWorkspace(directory =>
            {
                var inputDirectory = Directory.CreateDirectory(Path.Combine(directory, InputDirectoryName)).FullName;
                var outputDirectory = Directory.CreateDirectory(Path.Combine(directory, OutputDirectoryName)).FullName;
                if (!OperatingSystem.IsWindows())
                {
                    File.SetUnixFileMode(directory,
                        UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
                    File.SetUnixFileMode(inputDirectory,
                        UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
                    File.SetUnixFileMode(outputDirectory,
                        UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
                }
                prepare?.Invoke(inputDirectory, cancellationToken);
                StageApprovedFonts(inputDirectory, cancellationToken);
                var requestPath = Path.Combine(inputDirectory, RequestFileName);
                using (var output = new FileStream(requestPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    ReportRequestWriter.Write(output, request);
                }
                if (new FileInfo(requestPath).Length > ReportWorkerLimits.MaxRequestBytes)
                    throw new InvalidDataException("Report worker request exceeds the serialized input limit.");
                if (!OperatingSystem.IsWindows())
                {
                    File.SetUnixFileMode(requestPath, UnixFileMode.UserRead);
                    var pdfPath = Path.Combine(inputDirectory, InputPdfFileName);
                    if (File.Exists(pdfPath)) File.SetUnixFileMode(pdfPath, UnixFileMode.UserRead);
                    File.SetUnixFileMode(inputDirectory,
                        UnixFileMode.UserRead | UnixFileMode.UserExecute);
                }

                var response = RunWorkerAsync(executable, directory, cancellationToken).GetAwaiter().GetResult();
                cancellationToken.ThrowIfCancellationRequested();
                return read(outputDirectory, response);
            });
        }
        finally
        {
            _ = WorkerGate.Release();
        }
    }

    internal static T InPrivateWorkspace<T>(Func<string, T> action)
    {
        ArgumentNullException.ThrowIfNull(action);
        var directory = Directory.CreateTempSubdirectory("hardwaretest-report-").FullName;
        try
        {
            return action(directory);
        }
        finally
        {
            if (!OperatingSystem.IsWindows())
            {
                var inputDirectory = Path.Combine(directory, InputDirectoryName);
                if (Directory.Exists(inputDirectory))
                {
                    try
                    {
                        File.SetUnixFileMode(inputDirectory,
                            UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
                    }
                    catch (IOException) { }
                    catch (UnauthorizedAccessException) { }
                }
            }
            if (Directory.Exists(directory))
            {
                try { Directory.Delete(directory, recursive: true); }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException)
                {
                    throw new IOException("Could not remove the private report worker staging directory.", error);
                }
            }
        }
    }

    private static async Task<ReportWorkerResponse> RunWorkerAsync(
        string executable,
        string directory,
        CancellationToken cancellationToken)
    {
        using var limits = new ReportWorkerProcessLimits();
        if (OperatingSystem.IsWindows())
        {
            using var launched = WindowsReportWorkerLauncher.Start(
                executable, directory, CreateRestrictedEnvironment(directory), limits);
            return await ExchangeWithWorkerAsync(
                new SystemReportWorkerProcess(launched.Process),
                launched.StandardInput,
                launched.StandardOutput,
                launched.StandardError,
                directory,
                cancellationToken).ConfigureAwait(false);
        }

        var start = new ProcessStartInfo(executable)
        {
            WorkingDirectory = directory,
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
        };
        var restrictedEnvironment = CreateRestrictedEnvironment(directory);
        start.Environment.Clear();
        foreach (var (name, value) in restrictedEnvironment)
            start.Environment[name] = value;
        start.ArgumentList.Add(WorkerSwitch);

        using var process = new Process { StartInfo = start };
        if (!process.Start()) throw new InvalidOperationException("Could not start the report worker.");
        var supervised = new SystemReportWorkerProcess(process);
        try { limits.Attach(process); }
        catch
        {
            await KillAndVerifyAsync(supervised, TimeSpan.FromSeconds(5)).ConfigureAwait(false);
            throw;
        }
        return await ExchangeWithWorkerAsync(
            supervised,
            process.StandardInput.BaseStream,
            process.StandardOutput.BaseStream,
            process.StandardError,
            directory,
            cancellationToken).ConfigureAwait(false);
    }

    private static Task<ReportWorkerResponse> ExchangeWithWorkerAsync(
        IReportWorkerProcess process,
        Stream standardInput,
        Stream standardOutput,
        StreamReader standardError,
        string directory,
        CancellationToken cancellationToken)
        => ExchangeWithWorkerAsync(process, standardInput, standardOutput, standardError, directory,
            ReportWorkerLimits.MaxWallTime, TimeSpan.FromSeconds(5), TimeSpan.FromMilliseconds(25), cancellationToken);

    internal static async Task<ReportWorkerResponse> ExchangeWithWorkerAsync(
        IReportWorkerProcess process,
        Stream standardInput,
        Stream standardOutput,
        StreamReader standardError,
        string directory,
        TimeSpan maxWallTime,
        TimeSpan killTimeout,
        TimeSpan pollInterval,
        CancellationToken cancellationToken)
    {
        var stderr = DrainAsync(standardError);
        try
        {
            var ready = new byte[1];
            var readyCount = await standardOutput.ReadAsync(ready, cancellationToken)
                .AsTask().WaitAsync(maxWallTime, cancellationToken).ConfigureAwait(false);
            if (readyCount != 1 || ready[0] != WorkerReadyByte)
                throw new InvalidOperationException("Report worker did not confirm sandbox and resource limits.");
            var startSignal = "T"u8.ToArray();
            await standardInput.WriteAsync(startSignal, cancellationToken).ConfigureAwait(false);
            await standardInput.FlushAsync(cancellationToken).ConfigureAwait(false);
            standardInput.Close();
            await ObserveBudgetsAsync(process, maxWallTime, pollInterval, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception error)
        {
            await KillAndVerifyAsync(process, killTimeout).ConfigureAwait(false);
            var failureTail = await stderr.ConfigureAwait(false);
            if (error is OperationCanceledException || string.IsNullOrWhiteSpace(failureTail)) throw;
            throw new InvalidOperationException(
                error.Message + " " + failureTail.Trim(), error);
        }

        var errorTail = await stderr.ConfigureAwait(false);
        if (process.ExitCode != 0)
        {
            throw new InvalidOperationException("Report worker failed." +
                (string.IsNullOrWhiteSpace(errorTail) ? string.Empty : " " + errorTail.Trim()));
        }

        if (!File.Exists(Path.Combine(directory, OutputDirectoryName, ResponseFileName)))
            throw new InvalidDataException("Report worker returned no response. " + errorTail.Trim());
        var responseBytes = ReadBoundedFile(
            Path.Combine(directory, OutputDirectoryName, ResponseFileName),
            ReportWorkerLimits.MaxResponseBytes, "worker response", cancellationToken);
        return JsonSerializer.Deserialize(responseBytes, ReportWorkerJsonContext.Default.ReportWorkerResponse)
            ?? throw new InvalidDataException("Report worker returned an empty response.");
    }

    private static async Task ObserveBudgetsAsync(
        IReportWorkerProcess process,
        TimeSpan maxWallTime,
        TimeSpan pollInterval,
        CancellationToken cancellationToken)
    {
        var elapsed = Stopwatch.StartNew();
        while (true)
        {
            if (process.HasExited) break;
            if (cancellationToken.IsCancellationRequested)
                throw new OperationCanceledException(cancellationToken);
            try
            {
                process.Refresh();
                if (process.HasExited) break;
                if (process.WorkingSet64 > ReportWorkerLimits.MaxWorkerMemoryBytes)
                    throw new InvalidDataException("Report worker exceeded its memory limit.");
                if (process.TotalProcessorTime > ReportWorkerLimits.MaxCpuTime)
                    throw new InvalidDataException("Report worker exceeded its CPU-time limit.");
            }
            // A short-lived renderer can exit between HasExited and the OS statistics read.
            // On Linux, Process.GetStat reports that race as a Win32Exception.
            catch (Exception error) when (error is InvalidOperationException or Win32Exception && process.HasExited)
            {
                break;
            }
            if (elapsed.Elapsed > maxWallTime)
                throw new TimeoutException("Report worker exceeded its wall-clock limit.");
            await Task.Delay(pollInterval, cancellationToken).ConfigureAwait(false);
        }
        await process.WaitForExitAsync(CancellationToken.None).ConfigureAwait(false);
    }

    internal static async Task KillAndVerifyAsync(IReportWorkerProcess process, TimeSpan timeout)
    {
        if (!process.HasExited)
        {
            try { process.Kill(); }
            catch (InvalidOperationException) when (process.HasExited) { }
        }
        using var deadline = new CancellationTokenSource(timeout);
        try { await process.WaitForExitAsync(deadline.Token).ConfigureAwait(false); }
        catch (OperationCanceledException) when (deadline.IsCancellationRequested)
        { throw new InvalidOperationException("Report worker exit could not be verified after termination."); }
    }

    private static async Task<string> DrainAsync(StreamReader reader)
    {
        var retained = new StringBuilder(ReportWorkerLimits.MaxDiagnosticCharacters);
        var buffer = new char[1024];
        while (true)
        {
            var read = await reader.ReadAsync(buffer).ConfigureAwait(false);
            if (read == 0) break;
            var available = ReportWorkerLimits.MaxDiagnosticCharacters - retained.Length;
            if (available > 0) _ = retained.Append(buffer, 0, Math.Min(read, available));
        }
        return retained.ToString();
    }

    internal static IReadOnlyDictionary<string, string> CreateRestrictedEnvironment(string? stagingDirectory = null)
    {
        var restricted = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var name in new[] { "SystemRoot", "WINDIR" })
        {
            var value = Environment.GetEnvironmentVariable(name);
            if (!string.IsNullOrWhiteSpace(value)) restricted[name] = value;
        }
        if (OperatingSystem.IsWindows())
        {
            // AppContainer profile resolution needs this known folder in the child block.
            // No ACL is added to that folder and no other user variables are inherited.
            var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            if (string.IsNullOrEmpty(local)) throw new InvalidOperationException("Missing Windows local application folder.");
            restricted["LOCALAPPDATA"] = local;
        }
        restricted["DOTNET_EnableDiagnostics"] = "0";
        restricted["COMPlus_EnableDiagnostics"] = "0";
        restricted["DOTNET_GCHeapHardLimit"] = $"0x{ReportWorkerLimits.WorkerGcHeapBytes:X}";
        restricted["DOTNET_GCRegionRange"] = $"0x{ReportWorkerLimits.WorkerGcRegionRangeBytes:X}";
        restricted["DOTNET_PROCESSOR_COUNT"] = ReportWorkerLimits.WorkerProcessorCount.ToString();
        restricted["RAYON_NUM_THREADS"] = ReportWorkerLimits.WorkerProcessorCount.ToString();
        restricted["MALLOC_ARENA_MAX"] = ReportWorkerLimits.WorkerMallocArenaCount.ToString();
        if (stagingDirectory is not null)
        {
            var temporaryDirectory = Path.Combine(stagingDirectory, OutputDirectoryName);
            restricted["TEMP"] = temporaryDirectory;
            restricted["TMP"] = temporaryDirectory;
            restricted["TMPDIR"] = temporaryDirectory;
            var fontConfig = Path.Combine(stagingDirectory, InputDirectoryName, "fonts.conf");
            if (File.Exists(fontConfig))
            {
                restricted["FONTCONFIG_FILE"] = fontConfig;
                restricted["FONTCONFIG_PATH"] = Path.GetDirectoryName(fontConfig)!;
            }
        }
        return restricted;
    }

    private static string ResolveWorkerExecutable()
        => ResolveWorkerExecutable(
            AppContext.BaseDirectory,
            RuntimeInformation.RuntimeIdentifier,
            OperatingSystem.IsWindows(),
            RuntimeInformation.ProcessArchitecture,
            OperatingSystem.IsLinux(),
            OperatingSystem.IsMacOS());

    internal static string ResolveWorkerExecutable(
        string baseDirectory,
        string rid,
        bool isWindows,
        Architecture architecture,
        bool isLinux,
        bool isMacOS)
    {
        var supported = (isLinux && architecture == Architecture.X64)
            || (isWindows && architecture == Architecture.X64)
            || (isMacOS && architecture == Architecture.Arm64);
        if (!supported)
        {
            throw new PlatformNotSupportedException(
                $"The report worker has no sandbox for {rid}.");
        }

        var fileName = isWindows ? ExecutableName + ".exe" : ExecutableName;
        var packaged = Path.Combine(baseDirectory, "report-worker", rid, fileName);
        if (File.Exists(packaged)) return packaged;
        var adjacent = Path.Combine(baseDirectory, fileName);
        if (File.Exists(adjacent)) return adjacent;
        throw new FileNotFoundException(
            $"The dedicated report worker for '{rid}' was not packaged at '{packaged}'.", packaged);
    }

    private static void CopyInputPdf(
        string sourcePath,
        string directory,
        CancellationToken cancellationToken)
    {
        using var source = new FileStream(sourcePath, FileMode.Open, FileAccess.Read,
            FileShare.Read | FileShare.Delete, 64 * 1024, FileOptions.SequentialScan);
        if (source.Length > ReportWorkerLimits.MaxInputPdfBytes)
            throw new InvalidDataException("PDF exceeds the 64 MiB worker input limit.");
        using var destination = new FileStream(Path.Combine(directory, InputPdfFileName),
            FileMode.CreateNew, FileAccess.Write, FileShare.None, 64 * 1024, FileOptions.SequentialScan);
        var buffer = new byte[64 * 1024];
        long total = 0;
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var read = source.Read(buffer, 0, buffer.Length);
            if (read == 0) break;
            total = checked(total + read);
            if (total > ReportWorkerLimits.MaxInputPdfBytes)
                throw new InvalidDataException("PDF exceeds the 64 MiB worker input limit.");
            destination.Write(buffer, 0, read);
        }
    }

    private static void StageApprovedFonts(string inputDirectory, CancellationToken cancellationToken)
    {
        if (!OperatingSystem.IsLinux()) return;
        const int maximumFiles = 128;
        const long maximumBytes = 32L * 1024 * 1024;
        var roots = new[] { "/usr/share/fonts", "/usr/local/share/fonts" }
            .Where(Directory.Exists)
            .ToArray();
        var candidates = roots.SelectMany(root => Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories))
            .Where(path => Path.GetExtension(path) is ".ttf" or ".otf" or ".ttc")
            .Take(maximumFiles + 1)
            .Order(StringComparer.Ordinal)
            .ToArray();
        if (candidates.Length == 0) return;

        var fontDirectory = Directory.CreateDirectory(Path.Combine(inputDirectory, "fonts")).FullName;
        long copied = 0;
        var count = 0;
        foreach (var sourcePath in candidates)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (count == maximumFiles) break;
            var source = new FileInfo(sourcePath);
            if (source.LinkTarget is not null || source.Length < 1) continue;
            copied = checked(copied + source.Length);
            if (copied > maximumBytes) break;
            var destination = Path.Combine(fontDirectory, $"{count:D3}-{Path.GetFileName(sourcePath)}");
            using var input = new FileStream(sourcePath, FileMode.Open, FileAccess.Read, FileShare.Read);
            using var output = new FileStream(destination, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            input.CopyTo(output);
            count++;
        }
        if (count == 0)
        {
            Directory.Delete(fontDirectory);
            return;
        }

        var escaped = fontDirectory.Replace("&", "&amp;", StringComparison.Ordinal)
            .Replace("<", "&lt;", StringComparison.Ordinal)
            .Replace(">", "&gt;", StringComparison.Ordinal);
        File.WriteAllText(Path.Combine(inputDirectory, "fonts.conf"),
            $"<?xml version=\"1.0\"?><fontconfig><dir>{escaped}</dir></fontconfig>");
    }

    private static byte[] ReadBoundedFile(
        string path,
        long limit,
        string label,
        CancellationToken cancellationToken,
        bool requireExactLimit = false)
    {
        cancellationToken.ThrowIfCancellationRequested();
        using var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (input.Length < 1 || input.Length > limit || (requireExactLimit && input.Length != limit))
            throw new InvalidDataException($"Report worker returned an invalid {label} size.");
        if (input.Length > int.MaxValue) throw new InvalidDataException($"Report worker {label} is too large.");
        var bytes = new byte[(int)input.Length];
        var offset = 0;
        while (offset < bytes.Length)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var read = input.Read(bytes, offset, Math.Min(64 * 1024, bytes.Length - offset));
            if (read == 0) throw new EndOfStreamException($"Report worker {label} changed while reading.");
            offset += read;
        }
        cancellationToken.ThrowIfCancellationRequested();
        if (input.ReadByte() != -1) throw new InvalidDataException($"Report worker {label} changed while reading.");
        return bytes;
    }

    private static void RequireSuccess(ReportWorkerResponse response)
    {
        if (response.Success) return;
        var message = string.IsNullOrWhiteSpace(response.Error) ? "Report worker rejected the operation." : response.Error;
        if (string.Equals(response.ErrorKind, "invalidData", StringComparison.Ordinal))
            throw new InvalidDataException(message);
        throw new InvalidOperationException(message);
    }

}

internal interface IReportWorkerProcess
{
    bool HasExited { get; }
    int ExitCode { get; }
    long WorkingSet64 { get; }
    TimeSpan TotalProcessorTime { get; }
    void Refresh();
    void Kill();
    Task WaitForExitAsync(CancellationToken cancellationToken);
}

internal sealed class SystemReportWorkerProcess(Process process) : IReportWorkerProcess
{
    public bool HasExited => process.HasExited;
    public int ExitCode => process.ExitCode;
    public long WorkingSet64 => process.WorkingSet64;
    public TimeSpan TotalProcessorTime => process.TotalProcessorTime;
    public void Refresh() => process.Refresh();
    public void Kill() => process.Kill(entireProcessTree: true);
    public Task WaitForExitAsync(CancellationToken cancellationToken) => process.WaitForExitAsync(cancellationToken);
}

internal sealed class ReportWorkerProcessLimits : IDisposable
{
    private const uint ProcessTimeLimit = 0x00000002;
    private const uint ActiveProcessLimit = 0x00000008;
    private const uint ProcessMemoryLimit = 0x00000100;
    private const uint JobMemoryLimit = 0x00000200;
    private const uint KillOnJobClose = 0x00002000;
    private readonly SafeFileHandle? job;

    public ReportWorkerProcessLimits()
    {
        if (!OperatingSystem.IsWindows()) return;
        job = CreateJobObject(IntPtr.Zero, null);
        if (job.IsInvalid) throw new Win32Exception(Marshal.GetLastPInvokeError());
        var memory = (UIntPtr)(ulong)ReportWorkerLimits.MaxWorkerMemoryBytes;
        var information = new JobLimits
        {
            Basic = new BasicLimits
            {
                ProcessTime = ReportWorkerLimits.MaxCpuTime.Ticks,
                Flags = ProcessTimeLimit | ActiveProcessLimit | ProcessMemoryLimit | JobMemoryLimit | KillOnJobClose,
                ActiveProcessLimit = 1,
            },
            ProcessMemory = memory,
            JobMemory = memory,
        };
        if (!SetInformationJobObject(job, 9, ref information, (uint)Marshal.SizeOf<JobLimits>()))
        {
            var error = Marshal.GetLastPInvokeError();
            job.Dispose();
            throw new Win32Exception(error);
        }
    }

    public void Attach(Process process)
    {
        if (job is not null && !AssignProcessToJobObject(job, process.SafeHandle))
            throw new Win32Exception(Marshal.GetLastPInvokeError());
    }

    public void Dispose() => job?.Dispose();

    [StructLayout(LayoutKind.Sequential)]
    private struct BasicLimits
    {
        public long ProcessTime, JobTime;
        public uint Flags;
        public UIntPtr MinimumWorkingSet, MaximumWorkingSet;
        public uint ActiveProcessLimit;
        public UIntPtr Affinity;
        public uint PriorityClass, SchedulingClass;
    }
    [StructLayout(LayoutKind.Sequential)]
    private struct IoCounters
    {
        public ulong ReadOperations, WriteOperations, OtherOperations, ReadBytes, WriteBytes, OtherBytes;
    }
    [StructLayout(LayoutKind.Sequential)]
    private struct JobLimits
    {
        public BasicLimits Basic;
        public IoCounters Io;
        public UIntPtr ProcessMemory, JobMemory, PeakProcessMemory, PeakJobMemory;
    }

    [DllImport("kernel32.dll", EntryPoint = "CreateJobObjectW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateJobObject(IntPtr attributes, string? name);
    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetInformationJobObject(SafeFileHandle handle, int kind, ref JobLimits information, uint length);
    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool AssignProcessToJobObject(SafeFileHandle handle, SafeProcessHandle process);
}
