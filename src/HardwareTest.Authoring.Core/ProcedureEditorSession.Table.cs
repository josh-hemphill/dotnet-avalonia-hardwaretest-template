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

    private void WriteDataFields(string path, IEnumerable<(DataEntry Row, ProcedureField Definition, JsonNode? Value)> changes)
    {
        foreach (var (row, field, value) in changes) row.Node[field.Key] = value;
        DataChanged(path);
    }
}
