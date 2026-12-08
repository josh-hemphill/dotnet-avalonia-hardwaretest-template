using System.Text;
using TypstInterop;

namespace HardwareTest.Reporting.Pdf;

/// Renders a Typst template with named inputs and virtual files using the installed native engine.
public sealed class TypstPdfRenderer : IDisposable
{
    private readonly TypstCompiler _compiler = new();

    public byte[] Compile(
        TypstReportAssets assets,
        IReadOnlyDictionary<string, string>? inputs = null,
        IReadOnlyDictionary<string, string>? textFiles = null,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var result = _compiler.Compile(config =>
        {
            var builder = config.WithSource(assets.Template);
            if (textFiles is not null)
            {
                foreach (var (path, content) in textFiles)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    builder = builder.WithFile(path, content, Encoding.UTF8);
                }
            }

            if (inputs is not null)
            {
                foreach (var (name, value) in inputs)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    builder = builder.WithInput(name, value);
                }
            }

            return assets.RegisterLibraries(builder, cancellationToken);
        });

        cancellationToken.ThrowIfCancellationRequested();
        if (!result.IsSuccess)
        {
            throw new InvalidOperationException($"Typst compilation failed: {result.ErrorMessage}");
        }

        return result.Output.ToArray();
    }

    public void Dispose() => _compiler.Dispose();
}
