using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using HardwareTest.Core.Runs;
using OpenTap;
using Serilog;
using ILogger = Serilog.ILogger;

namespace HardwareTest.OpenTap.Host;

/// Writes OpenTAP published ResultTables as CSV under a run folder (MES / QA handoff).
internal sealed class OpenTapFileResultExporter(string outputDirectory, ILogger? logger = null)
{
    private readonly string _outputDirectory = outputDirectory;
    private readonly ILogger _logger = logger ?? Serilog.Log.ForContext<OpenTapFileResultExporter>();
    private readonly object _sync = new();
    private readonly Dictionary<string, StreamWriter> _writers = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _headersWritten = new(StringComparer.OrdinalIgnoreCase);

    internal void Start()
    {
        try
        {
            _ = Directory.CreateDirectory(_outputDirectory);
        }
        catch (Exception ex)
        {
            _logger.Warning(ex, "OpenTAP result export: could not create {Directory}", _outputDirectory);
        }
    }

    internal void WriteUntyped(Guid stepRunId, ResultTable result)
    {
        if (result is null || string.IsNullOrWhiteSpace(result.Name) || InstrumentResultTables.IsTyped(result.Name))
        {
            return;
        }

        try
        {
            lock (_sync)
            {
                WriteTable(stepRunId, result);
            }
        }
        catch (Exception ex)
        {
            _logger.Warning(ex, "OpenTAP result export failed for table {Table}", result.Name);
        }
    }

    internal void Close() => FlushAndClose();

    internal void WriteInstrumentPublication(Guid stepRunId, ResultTable result, DateTimeOffset receivedAt, InstrumentResultProvenance metadata)
    {
        try
        {
            lock (_sync)
            {
                var writer = GetOrCreateWriter("InstrumentComponents.Publications", ["Table", "PublicationId", "HostReceivedUtc", "ParametersJson"]);
                writer?.WriteLine(string.Join(",", new[] { stepRunId.ToString("D"), metadata.Table, metadata.PublicationId,
                    receivedAt.ToString("O", CultureInfo.InvariantCulture),
                    JsonSerializer.Serialize(metadata.Parameters, InstrumentExportJson.Default.DictionaryStringString) }.Select(Escape)));
                WriteTable(stepRunId, result, metadata.PublicationId);
            }
        }
        catch (Exception ex)
        {
            _logger.Warning(ex, "OpenTAP result export failed for table {Table}", result.Name);
        }
    }

    private void WriteTable(Guid stepRunId, ResultTable result, string? publication = null)
    {
        var columns = result.Columns ?? [];
        var writer = GetOrCreateWriter(result.Name, columns.Select(column => column.Name), publication is not null);
        if (writer is null)
        {
            return;
        }

        var rowCount = result.Rows > 0
            ? result.Rows
            : columns.Length == 0
                ? 0
                : columns.Max(c => c.Data?.Length ?? 0);

        if (rowCount == 0)
        {
            writer.Write(Escape(stepRunId.ToString()));
            for (var c = 0; c < columns.Length; c++)
            {
                writer.Write(',');
            }

            writer.WriteLine();
            return;
        }

        for (var row = 0; row < rowCount; row++)
        {
            writer.Write(Escape(stepRunId.ToString()));
            if (publication is not null)
            {
                writer.Write(',');
                writer.Write(Escape(publication));
            }
            foreach (var column in columns)
            {
                writer.Write(',');
                var value = column.Data is not null && row < column.Data.Length
                    ? FormatCell(column.Data.GetValue(row))
                    : string.Empty;
                writer.Write(Escape(value));
            }

            writer.WriteLine();
        }
    }

    private StreamWriter? GetOrCreateWriter(string tableName, IEnumerable<string> columns, bool typed = false)
    {
        if (_writers.TryGetValue(tableName, out var existing))
        {
            return existing;
        }

        try
        {
            _ = Directory.CreateDirectory(_outputDirectory);
            var path = Path.Combine(_outputDirectory, SanitizeFileName(tableName) + ".csv");
            var writer = new StreamWriter(File.Open(path, FileMode.Append, FileAccess.Write, FileShare.Read), Encoding.UTF8)
            {
                AutoFlush = true,
            };
            _writers[tableName] = writer;

            if (_headersWritten.Add(tableName))
            {
                writer.Write(typed ? "StepRunId,PublicationId" : "StepRunId");
                foreach (var column in columns)
                {
                    writer.Write(',');
                    writer.Write(Escape(column ?? string.Empty));
                }

                writer.WriteLine();
            }

            return writer;
        }
        catch (Exception ex)
        {
            _logger.Warning(ex, "OpenTAP result export: could not open CSV for {Table}", tableName);
            return null;
        }
    }

    private void FlushAndClose()
    {
        lock (_sync)
        {
            foreach (var writer in _writers.Values)
            {
                try
                {
                    writer.Flush();
                    writer.Dispose();
                }
                catch (Exception ex)
                {
                    _logger.Warning(ex, "OpenTAP result export: flush/close failed");
                }
            }

            _writers.Clear();
        }
    }

    private static string FormatCell(object? value)
    {
        if (value is null)
        {
            return string.Empty;
        }

        return value switch
        {
            IFormattable f => f.ToString(null, CultureInfo.InvariantCulture) ?? string.Empty,
            _ => Convert.ToString(value, CultureInfo.InvariantCulture) ?? string.Empty,
        };
    }

    private static string Escape(string value)
    {
        if (value.IndexOfAny([',', '"', '\r', '\n']) < 0)
        {
            return value;
        }

        return "\"" + value.Replace("\"", "\"\"") + "\"";
    }

    internal static string SanitizeFileName(string name)
    {
        foreach (var c in Path.GetInvalidFileNameChars())
        {
            name = name.Replace(c, '_');
        }

        return string.IsNullOrWhiteSpace(name) ? "results" : name;
    }
}

[JsonSerializable(typeof(Dictionary<string, string>))]
internal partial class InstrumentExportJson : JsonSerializerContext;
