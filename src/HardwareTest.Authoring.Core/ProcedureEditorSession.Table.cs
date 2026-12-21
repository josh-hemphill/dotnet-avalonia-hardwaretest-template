using System.Text.Json.Nodes;
using HardwareTest.OpenTap.Plugins.Basic;

namespace HardwareTest.Authoring;

public sealed class ProcedureCellException(string rowId, string key, string message, Exception cause)
    : AuthoringWorkspaceException(message, cause)
{
    public string RowId { get; } = rowId;
    public string Key { get; } = key;
}

public sealed partial class ProcedureEditorSession
{
    public IReadOnlyList<ProcedureEditorItem> TableRows(ProcedureEditorItem table)
        => Index.Children[FindDataTable(table).Item.Id].ToArray();

    // Identity keys are not required to appear in Fields. Show each component,
    // including implicit ones, without changing the single-row editor contract.
    public IReadOnlyList<ProcedureEditorField> TableFields(ProcedureEditorItem table, ProcedureEditorItem? row = null)
    {
        var schema = FindDataTable(table).Schema!;
        var entry = row is null ? null : FindTableRow(table, row.Id);
        var identities = schema.IdentityFields.Select(key => schema.Fields.FirstOrDefault(field => field.Key == key) ?? new(key, key));
        return identities.Concat(schema.Fields.Where(field => !schema.IdentityFields.Contains(field.Key)))
            .Select(field => ViewField(field, Display(entry?.Node[field.Key]), schema.IdentityFields.Contains(field.Key))).ToArray();
    }

    private DataEntry FindTableRow(ProcedureEditorItem table, string id)
    {
        var row = FindData(id);
        return row.Item.ParentId == table.Id && !row.Item.IsTable ? row
            : throw new InvalidDataException("Select a row in this table.");
    }

    public void SetTableFields(ProcedureEditorItem table, IReadOnlyDictionary<(string RowId, string Key), string> edits)
    {
        EnsureEditable();
        var entry = FindDataTable(table);
        var columns = TableFields(table).ToDictionary(field => field.Definition.Key, StringComparer.Ordinal);
        // Parse the entire batch before writing any JSON, even for off-screen rows.
        var changes = new List<(DataEntry Row, ProcedureField Definition, JsonNode? Value)>();
        foreach (var ((id, key), value) in edits)
        {
            var row = FindTableRow(table, id);
            if (!columns.TryGetValue(key, out var column) || column.ReadOnly)
                throw new InvalidDataException("Only editable table fields can be changed.");
            if (Display(row.Node[key]) == value) continue;
            var field = column.Definition;
            try
            {
                if (value.IndexOfAny(['\r', '\n', '\t']) >= 0)
                    throw new InvalidDataException($"Enter one cell for {field.Label} without line breaks or tabs (use the single-row form for multi-line values).");
                var parsed = Parse(field, value);
                EnsureLosslessReferenceList(column, row.Node[key], parsed, value);
                if (field.ReferenceTable is not null && parsed is not null)
                {
                    IEnumerable<string> tokens = parsed is JsonArray list ? list.Select(Display) : [Display(parsed)];
                    foreach (var token in tokens)
                    {
                        if (!column.Choices.Contains(token))
                            throw new InvalidDataException($"Unknown {field.Label} reference '{token}'.");
                    }
                }
                changes.Add((row, field, parsed));
            }
            catch (InvalidDataException error)
            {
                throw new ProcedureCellException(id, key, $"{row.Item.Name} · {error.Message}", error);
            }
        }
        if (changes.Count > 0) WriteDataFields(entry.Path, changes);
    }

    private static bool HasListDelimiterOrEdgeWhitespace(string token)
        => token.Contains(',', StringComparison.Ordinal) || token.Length != token.Trim().Length;

    private static bool ContainsSubsequence(IReadOnlyList<string> tokens, string[] parts)
    {
        if (parts.Length == 0 || parts.Length > tokens.Count) return false;
        for (var i = 0; i <= tokens.Count - parts.Length; i++)
        {
            var matched = true;
            for (var j = 0; j < parts.Length; j++)
            {
                if (!string.Equals(tokens[i + j], parts[j], StringComparison.Ordinal))
                {
                    matched = false;
                    break;
                }
            }
            if (matched) return true;
        }
        return false;
    }

    private static void EnsureLosslessReferenceList(ProcedureEditorField column, JsonNode? currentValue, JsonNode? parsed, string rawValue)
    {
        var field = column.Definition;
        if (field.Kind != ProcedureFieldKind.TextList || field.ReferenceTable is null) return;
        if (currentValue is JsonArray existing && existing.Select(Display).Any(HasListDelimiterOrEdgeWhitespace))
        {
            throw new InvalidDataException(
                $"Cannot edit {field.Label} as a comma-separated list because an existing reference ID contains a comma or leading/trailing whitespace. Rename the reference ID or edit the JSON file directly.");
        }
        if (parsed is not JsonArray list) return;
        var tokens = list.Select(Display).ToArray();
        var hasEmptySegment = rawValue.Split(',').Any(string.IsNullOrWhiteSpace);
        foreach (var choice in column.Choices)
        {
            if (!HasListDelimiterOrEdgeWhitespace(choice)) continue;
            var parts = choice.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            var conflicts = parts.Length == 0
                ? hasEmptySegment
                : parts.Length == 1
                    ? tokens.Contains(parts[0], StringComparer.Ordinal)
                    : ContainsSubsequence(tokens, parts)
                        || parts.Any(part => tokens.Contains(part, StringComparer.Ordinal) && !column.Choices.Contains(part));
            if (conflicts)
            {
                throw new InvalidDataException(
                    $"Cannot edit {field.Label} as a comma-separated list because reference ID '{choice}' in '{field.ReferenceTable}' contains a comma or leading/trailing whitespace. Rename the reference ID or edit the JSON file directly.");
            }
        }
    }

    private void WriteDataFields(string path, IEnumerable<(DataEntry Row, ProcedureField Definition, JsonNode? Value)> changes)
    {
        foreach (var (row, field, value) in changes) row.Node[field.Key] = value;
        DataChanged(path);
    }
}
