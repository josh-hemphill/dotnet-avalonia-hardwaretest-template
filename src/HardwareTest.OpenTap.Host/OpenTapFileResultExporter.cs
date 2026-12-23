using System.Globalization;
using System.Security.Cryptography;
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
    internal Func<string, Stream> OpenStream { get; init; }
        = static path => File.Open(path, FileMode.Append, FileAccess.Write, FileShare.Read);

    private sealed record CsvWriter(StreamWriter Stream, string[] Columns);
    private readonly Dictionary<string, CsvWriter> _writers = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _firstShape = new(StringComparer.Ordinal);
    private readonly HashSet<Guid> _slotExports = [];
    private readonly HashSet<string> _paths = new(StringComparer.OrdinalIgnoreCase);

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

    internal void WriteLogicalSlot(Guid stepRunId, Guid producerStepId, string logicalSlot, string actualOwner)
    {
        try
        {
            lock (_sync)
            {
                if (_slotExports.Contains(stepRunId)) return;
                var writer = GetOrCreateWriter("HardwareTest.AuthoredSlots", ["ProducerStepId", "AuthoredLogicalSlot", "ActualOwnerSlot"], identity: "authored-slot-index");
                if (writer is null) return;
                writer.Stream.WriteLine(string.Join(",", new[] { stepRunId.ToString("D"), producerStepId.ToString("D"), logicalSlot, actualOwner }.Select(Escape)));
                writer.Stream.Flush();
                _ = _slotExports.Add(stepRunId);
            }
        }
        catch (Exception error) { _logger.Warning(error, "OpenTAP logical slot export failed."); }
    }

    internal void Close() => FlushAndClose();

    internal void WriteCommissioning(CommissioningUse use, CommissioningEvidence? evidence)
    {
        lock (_sync)
        {
            var step = use.StepRunId.ToString("D");
            if (evidence is { Definition: { } text })
            {
                var definitions = GetOrCreateWriter("InstrumentComponents.Commissioning",
                    ["Version", "Endpoint", "DriverId", "Sha256", "DefinitionUtf8Base64"], identity: "commissioning-index")
                    ?? throw new IOException("Cannot write commissioning definitions.");
                definitions.Stream.WriteLine(string.Join(",", new[] { step,
                    evidence.Version.ToString(CultureInfo.InvariantCulture), evidence.Key.Endpoint, evidence.Key.DriverId,
                    evidence.Key.Sha256, Convert.ToBase64String(Encoding.UTF8.GetBytes(text)) }.Select(Escape)));
                definitions.Stream.Flush();
            }
            var links = GetOrCreateWriter("InstrumentComponents.CommissioningUses",
                ["StepId", "PublicationId", "Endpoint", "DriverId", "Sha256"], identity: "commissioning-uses")
                ?? throw new IOException("Cannot write commissioning uses.");
            links.Stream.WriteLine(string.Join(",", new[] { step, use.StepId?.ToString("D") ?? "",
                use.PublicationId ?? "", use.Key.Endpoint, use.Key.DriverId, use.Key.Sha256 }.Select(Escape)));
            links.Stream.Flush();
        }
    }

    internal void WriteInstrumentPublication(Guid stepRunId, ResultTable result, DateTimeOffset receivedAt, InstrumentResultProvenance metadata)
    {
        try
        {
            lock (_sync)
            {
                var writer = GetOrCreateWriter("InstrumentComponents.Publications", ["Table", "PublicationId", "HostReceivedUtc", "ParametersJson"], identity: "publication-index");
                if (writer is null && metadata.Commissioning is not null) throw new IOException("Cannot write commissioning reference.");
                writer?.Stream.WriteLine(string.Join(",", new[] { stepRunId.ToString("D"), metadata.Table, metadata.PublicationId,
                    receivedAt.ToString("O", CultureInfo.InvariantCulture),
                    JsonSerializer.Serialize(metadata.Parameters, InstrumentExportJson.Default.DictionaryStringString) }.Select(Escape)));
                writer?.Stream.Flush();
                WriteTable(stepRunId, result, metadata.PublicationId, required: metadata.Commissioning is not null);
            }
        }
        catch (Exception ex)
        {
            _logger.Warning(ex, "OpenTAP result export failed for table {Table}", result.Name);
            if (metadata.Commissioning is not null) throw;
        }
    }

    private void WriteTable(Guid stepRunId, ResultTable result, string? publication = null, bool required = false)
    {
        var columns = publication is not null ? InstrumentResultTables.OrderedColumns(result) : result.Columns ?? [];
        var observations = string.Equals(result.Name, "Evaluated", StringComparison.OrdinalIgnoreCase)
            || string.Equals(result.Name, "Scalar", StringComparison.OrdinalIgnoreCase);
        var verdict = observations ? columns.FirstOrDefault(column => column.Name == "Verdict") : null;
        var alternate = observations ? columns.FirstOrDefault(column => column.Name == "RowVerdict") : null;
        static bool IsSkip(ResultColumn? column, int row)
        {
            return column is not null && row < column.Data.Length
            && ObservationVerdict.IsSkipped(FormatCell(column.Data.GetValue(row)));
        }

        bool Skipped(int row)
        {
            return IsSkip(verdict, row) || IsSkip(alternate, row);
        }

        var observationCount = Math.Max(verdict?.Data.Length ?? 0, alternate?.Data.Length ?? 0);
        if (observationCount > 0 && !columns.Any(column => column.Name == "Value")
            && Enumerable.Range(0, observationCount).Any(Skipped))
        {
            columns = [.. columns, new ResultColumn("Value", new string[observationCount])];
        }

        var workflow = WorkflowObservationTables.HasWorkflowFields(result);
        var exportName = workflow ? "Sample.Workflow.v1"
            : string.Equals(result.Name, "Sample.Workflow.v1", StringComparison.OrdinalIgnoreCase) ? "Custom.Sample.Workflow.v1" : result.Name;
        var identity = workflow ? "workflow-v1" : (publication is not null ? "typed:" : "legacy:") + result.Name;
        var csv = GetOrCreateWriter(exportName, columns.Select(column => column.Name), publication is not null, identity);
        if (csv is null)
        {
            if (required) throw new IOException("Cannot write commissioned instrument results.");
            return;
        }

        // Same column set in another order must still follow the original header.
        columns = [.. csv.Columns.Select(name => columns.Single(column => column.Name == name))];
        var writer = csv.Stream;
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
            writer.Flush();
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
            var skipped = Skipped(row);
            foreach (var column in columns)
            {
                writer.Write(',');
                if (skipped && column.Name is "Value" or "LimitLow" or "LimitHigh")
                {
                    writer.Write("—");
                    continue;
                }
                if (skipped && (column == verdict || column == alternate) && IsSkip(column, row))
                {
                    writer.Write(ObservationVerdict.Skipped);
                    continue;
                }
                var rawValue = column.Data is not null && row < column.Data.Length
                    ? column.Data.GetValue(row)
                    : null;
                writer.Write(Escape(FormatCell(rawValue), neutralizeFormula: !IsNumericCell(rawValue)));
            }

            writer.WriteLine();
        }
        writer.Flush();
    }

    private CsvWriter? GetOrCreateWriter(string tableName, IEnumerable<string> columns, bool typed = false, string? identity = null)
    {
        try
        {
            var names = columns.ToArray();
            if (names.Distinct(StringComparer.Ordinal).Count() != names.Length) throw new InvalidDataException("CSV column names must be unique.");
            var signature = SHA256.HashData(Encoding.UTF8.GetBytes((typed ? "typed:" : "legacy:") + JsonSerializer.Serialize([.. names.Order(StringComparer.Ordinal)], InstrumentExportJson.Default.StringArray)));
            var shape = Convert.ToHexString(signature).ToLowerInvariant();
            identity ??= (typed ? "typed:" : "legacy:") + tableName;
            var key = identity + ":" + shape;
            if (_writers.TryGetValue(key, out var existing)) return existing;
            _ = Directory.CreateDirectory(_outputDirectory);
            if (!_firstShape.TryGetValue(identity, out var first)) { first = shape; _firstShape.Add(identity, shape); }
            var fileName = SanitizeFileName(tableName) + (first == shape ? "" : "." + shape) + ".csv";
            if (!_paths.Add(fileName))
            {
                // A user table can choose any literal display name, including a
                // reserved alias. Keep source identity separate from that name.
                // Ordinary sanitized names cannot select a child directory.
                var disambiguator = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key))).ToLowerInvariant();
                fileName = Path.Combine("DistinctTables", SanitizeFileName(tableName) + "." + disambiguator + ".csv");
                if (!_paths.Add(fileName)) throw new InvalidDataException("Distinct CSV source identities have the same bounded export path.");
                _ = Directory.CreateDirectory(Path.Combine(_outputDirectory, "DistinctTables"));
            }
            var path = Path.Combine(_outputDirectory, fileName);
            // Flush at table and index boundaries. Large tables can fill the buffer mid-write.
            var writer = new StreamWriter(OpenStream(path), Encoding.UTF8);
            var csv = new CsvWriter(writer, names); _writers.Add(key, csv);
            writer.Write(typed ? "StepRunId,PublicationId" : "StepRunId");
            foreach (var column in names) { writer.Write(','); writer.Write(Escape(column)); }
            writer.WriteLine();
            return csv;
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
                    writer.Stream.Dispose();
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

    private static string Escape(string value) => Escape(value, neutralizeFormula: true);

    private static string Escape(string value, bool neutralizeFormula)
    {
        if (neutralizeFormula && StartsWithSpreadsheetFormula(value)) value = "'" + value;

        if (value.IndexOfAny([',', '"', '\r', '\n']) < 0)
        {
            return value;
        }

        return "\"" + value.Replace("\"", "\"\"") + "\"";
    }

    private static bool StartsWithSpreadsheetFormula(string value)
    {
        foreach (var character in value)
        {
            if (char.IsWhiteSpace(character)) continue;
            return character is '=' or '+' or '-' or '@';
        }

        return false;
    }

    private static bool IsNumericCell(object? value)
    {
        if (value is Half or Int128 or UInt128 or IntPtr or UIntPtr or System.Numerics.BigInteger) return true;

        return value is not null && Type.GetTypeCode(value.GetType()) is
            TypeCode.SByte or TypeCode.Byte or TypeCode.Int16 or TypeCode.UInt16
            or TypeCode.Int32 or TypeCode.UInt32 or TypeCode.Int64 or TypeCode.UInt64
            or TypeCode.Single or TypeCode.Double or TypeCode.Decimal;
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
[JsonSerializable(typeof(string[]))]
internal partial class InstrumentExportJson : JsonSerializerContext;
