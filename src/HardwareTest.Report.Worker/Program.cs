using System.Globalization;
using HardwareTest.Reporting.Pdf;

namespace HardwareTest.Report.Worker;

public static class Program
{
    public static int Main(string[] args)
    {
        CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
        CultureInfo.CurrentUICulture = CultureInfo.InvariantCulture;
        CultureInfo.DefaultThreadCurrentCulture = CultureInfo.InvariantCulture;
        CultureInfo.DefaultThreadCurrentUICulture = CultureInfo.InvariantCulture;
        if (args is not [ReportWorkerClient.WorkerSwitch]) return 64;
        var directory = Directory.GetCurrentDirectory();
        var ready = false;
        try
        {
            // Resolve the runtime globalization library before the filesystem sandbox is active.
            if (OperatingSystem.IsLinux()) _ = CultureInfo.GetCultureInfo("en-US").CompareInfo;
            if (OperatingSystem.IsMacOS())
            {
                // Initialize managed protocol metadata only. The start byte still gates input and all native work.
                _ = ReportWorkerJsonContext.Default.ReportWorkerRequest;
                _ = ReportWorkerJsonContext.Default.ReportWorkerResponse;
            }
            ReportWorkerSandbox.Prepare(directory);
            using var output = Console.OpenStandardOutput();
            output.WriteByte(ReportWorkerClient.WorkerReadyByte);
            output.Flush();
            ready = true;
            using var input = Console.OpenStandardInput();
            if (input.ReadByte() != ReportWorkerClient.WorkerStartByte) return 65;
            ReportWorkerServer.Run(directory);
            return 0;
        }
        catch (Exception error)
        {
            Console.Error.WriteLine(error.Message.Length > 1024 ? error.Message[..1024] : error.Message);
            ReportWorkerServer.WriteFailure(directory, error);
            return ready ? 0 : 70;
        }
    }
}
