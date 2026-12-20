using System.Text;
using TypstInterop;

namespace HardwareTest.Reporting.Pdf;

/// Native compiler entry point. Only the dedicated report worker assembly can call this boundary.
internal static class TypstWorkerCompiler
{
    public static byte[] Compile(ReportWorkerRequest request)
    {
        ReportWorkerLimits.ValidateCompileRequest(request);
        using var compiler = new TypstCompiler();
        var assets = new TypstReportAssets(request.Template!, request.Libraries);
        var result = compiler.Compile(config =>
        {
            var builder = config.WithSource(assets.Template);
            foreach (var (path, content) in request.TextFiles)
                builder = builder.WithFile(path, Encoding.UTF8.GetBytes(content));
            foreach (var (name, value) in request.Inputs)
                builder = builder.WithInput(name, value);
            return assets.RegisterLibraries(builder, CancellationToken.None);
        });
        if (!result.IsSuccess)
            throw new InvalidOperationException($"Typst compilation failed: {result.ErrorMessage}");
        return result.Output.ToArray();
    }
}
