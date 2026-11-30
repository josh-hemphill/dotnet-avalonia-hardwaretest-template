using System.Text.Json.Nodes;
using System.Xml.Linq;
using HardwareTest.OpenTap.Plugins.Basic;

namespace HardwareTest.Authoring;

public sealed partial class ProcedureEditorSession
{
    private sealed record DataEntry(ProcedureEditorItem Item, string Path, string Table, JsonObject Node,
        IReadOnlyList<ProcedureField> Fields, IReadOnlyList<string> Identity, DataEntry? Parent, ProcedureTableEditor? Schema = null);

    private IEnumerable<DataEntry> DataEntries()
    {
        foreach (var file in _files)
        {
            var root = _data[file.Path];
            var header = new DataEntry(new("file/" + file.Path, file.Label, "Data file", file.Path, 0, false), file.Path, "",
                root, file.HeaderFields, [], null);
            yield return header;
            foreach (var table in file.Tables)
                foreach (var entry in Entries(header, table)) yield return entry;
        }
    }

    private static IEnumerable<DataEntry> Entries(DataEntry parent, ProcedureTableEditor table)
    {
        var tableId = parent.Item.Id + "/#table/" + Uri.EscapeDataString(table.Key);
        var rows = parent.Node[table.Key] as JsonArray;
        var count = rows?.Count ?? 0;
        var summary = count switch { 0 => "No rows", 1 => "1 row", _ => $"{count} rows" };
        yield return new(new(tableId, table.Label, "Table", summary, parent.Item.Depth + 1, false)
        { ParentId = parent.Item.Id, IsTable = true }, parent.Path, table.Key, parent.Node, [], [], parent, table);
        if (rows is null) yield break;
        var index = 0;
        var existing = new HashSet<string>(StringComparer.Ordinal);
        foreach (var node in rows.OfType<JsonObject>())
        {
            var keys = table.IdentityFields.Select(field => Display(node[field])).ToArray();
            var identity = string.Join(" / ", keys);
            var key = parent.Item.Id + "/" + Uri.EscapeDataString(table.Key) + "/" + string.Join("/", keys.Select(Uri.EscapeDataString));
            if (!existing.Add(key)) key += "/#duplicate/" + index;
            var detail = string.Join(" · ", table.Fields.Where(field => !table.IdentityFields.Contains(field.Key))
                .Select(field => $"{field.Label} {Display(node[field.Key])}"));
            var row = new DataEntry(new(key, identity, table.Label, detail, parent.Item.Depth + 2, false) { ParentId = tableId }, parent.Path,
                table.Key, node, table.Fields, table.IdentityFields, parent);
            yield return row;
            foreach (var child in table.Children ?? [])
                foreach (var entry in Entries(row, child)) yield return entry;
            index++;
        }
    }

    private ProcedureEditorField ViewField(ProcedureField field, string value, bool readOnly)
    {
        var choices = field.Kind == ProcedureFieldKind.Instrument ? [.. HardwareChoices(field).Select(option => option.Id.ToString("D"))]
            : field.ReferenceTable switch
            {
                null => Array.Empty<string>(),
                "sections" => [.. Roots.SelectMany(root => PlanCompiler.ImportedSteps(root.Element("ChildTestSteps"))).Select(StepId)],
                var reference => [.. DataEntries().Where(entry => !entry.Item.IsTable && entry.Table == reference).Select(entry => entry.Item.Name).Distinct()]
            };
        return new(field, value, readOnly, choices);
    }

    public string ChoiceLabel(ProcedureEditorField field, string token)
        => field.Definition.Kind == ProcedureFieldKind.Instrument
            ? HardwareChoices(field.Definition).FirstOrDefault(item => item.Id.ToString("D") == token)?.Name ?? "Current inline settings"
            : field.Definition.ReferenceTable == "sections"
            ? Steps().FirstOrDefault(step => step.Id == token)?.Name ?? token : token;

    private static bool Refers(DataEntry from, DataEntry to) => !to.Item.IsTable && from.Fields.Any(field => field.ReferenceTable == to.Table
        && (from.Node[field.Key] is JsonArray values ? values.Any(value => Display(value) == to.Item.Name)
            : Display(from.Node[field.Key]) == to.Item.Name));

    private static IEnumerable<ProcedureEditorItem> RelatedData(DataEntry source, DataEntry[] entries)
    {
        var direct = entries.Where(entry => !entry.Item.IsTable && entry != source && (Refers(source, entry) || Refers(entry, source) || entry.Parent == source || entry == source.Parent));
        foreach (var entry in direct) yield return entry.Item;
        var routes = entries.Where(route => route.Table == "routes" && Refers(source, route));
        foreach (var calibration in entries.Where(entry => entry.Table == "calibrations" && routes.Any(route => Refers(entry, route))))
            yield return calibration.Item;
    }

    private static IEnumerable<string> AffectedCases(DataEntry source, DataEntry[] entries)
    {
        var route = source.Table == "calibrations" ? Display(source.Node["route"]) : null;
        return entries.Where(entry => !entry.Item.IsTable && entry.Table == "cases" && (entry == source || entry == source.Parent || Refers(entry, source)
            || (route is not null && entry.Node["routes"] is JsonArray choices && choices.Any(choice => Display(choice) == route))))
            .Select(entry => entry.Item.Name);
    }

    public IReadOnlyList<ProcedureEditorField> NewDataFields(ProcedureEditorItem table)
    {
        if (!table.IsTable || !CanEdit) return [];
        var schema = FindDataTable(table).Schema!;
        return schema.Fields.Concat(schema.IdentityFields.Where(key => schema.Fields.All(field => field.Key != key))
            .Select(key => new ProcedureField(key, key))).Select(field => ViewField(field, Default(field), false)).ToArray();
    }

    public string AddData(ProcedureEditorItem table, IReadOnlyDictionary<string, string> values)
    {
        EnsureEditable();
        var entry = FindDataTable(table);
        var schema = entry.Schema!;
        var node = new JsonObject();
        var fields = NewDataFields(table);
        foreach (var field in fields)
        {
            var value = values.GetValueOrDefault(field.Definition.Key) ?? field.Value;
            var identity = schema.IdentityFields.Contains(field.Definition.Key);
            if (value.Length == 0 && field.Definition.Optional && field.Definition.Kind != ProcedureFieldKind.Text && !identity) continue;
            node[field.Definition.Key] = Parse(field.Definition, identity ? value.Trim() : value);
        }
        foreach (var child in schema.Children ?? []) node[child.Key] = new JsonArray();
        var stored = entry.Node[schema.Key];
        if (stored is not (null or JsonArray))
            throw new InvalidDataException($"{schema.Label} must be stored as a JSON array.");
        var rows = stored as JsonArray;
        var identityFields = fields.Select(field => field.Definition).Where(field => schema.IdentityFields.Contains(field.Key)).ToArray();
        if (schema.IdentityFields.Any(key => string.IsNullOrWhiteSpace(Display(node[key]))))
            throw new InvalidDataException($"Enter every identity field for {schema.Label}.");
        if (rows?.OfType<JsonObject>().Any(row => identityFields.All(field => DataIdentityEquals(field.Kind, row[field.Key], node[field.Key]))) == true)
            throw new InvalidDataException($"{schema.Label} already contains a row with that identity.");
        if (rows is null)
        {
            rows = [];
            entry.Node[schema.Key] = rows;
        }
        rows.Add(node);
        _ = _changedData.Add(entry.Path);
        return DataEntries().Single(row => ReferenceEquals(row.Node, node) && !row.Item.IsTable).Item.Id;
    }

    private static bool DataIdentityEquals(ProcedureFieldKind kind, JsonNode? existing, JsonNode? added)
        => (kind, existing, added) switch
        {
            (ProcedureFieldKind.Number, JsonValue left, JsonValue right)
                when left.TryGetValue<double>(out var existingNumber) && right.TryGetValue<double>(out var addedNumber)
                => existingNumber == addedNumber,
            (ProcedureFieldKind.Integer, JsonValue left, JsonValue right)
                when left.TryGetValue<int>(out var existingInteger) && right.TryGetValue<int>(out var addedInteger)
                => existingInteger == addedInteger,
            _ => Display(existing) == Display(added)
        };

    private DataEntry FindDataTable(ProcedureEditorItem item) => DataEntries().FirstOrDefault(entry => entry.Item.Id == item.Id && entry.Schema is not null)
        ?? throw new InvalidDataException("Select a data table.");

    public bool CanMoveData(ProcedureEditorItem item, int offset)
    {
        if (item.IsStep || item.IsTable || !CanEdit || offset is not (-1 or 1)) return false;
        var row = DataEntries().FirstOrDefault(entry => entry.Item.Id == item.Id && entry.Parent is not null);
        if (row?.Parent?.Node[row.Table] is not JsonArray rows) return false;
        var index = rows.IndexOf(row.Node) + offset;
        return index >= 0 && index < rows.Count && rows[index] is JsonObject;
    }

    public void MoveData(ProcedureEditorItem item, int offset)
    {
        EnsureEditable();
        if (!CanMoveData(item, offset)) throw new InvalidDataException("That row is already at the end of its table.");
        var row = DataEntries().Single(entry => entry.Item.Id == item.Id);
        var rows = row.Parent!.Node[row.Table]!.AsArray();
        var index = rows.IndexOf(row.Node);
        rows.RemoveAt(index);
        rows.Insert(index + offset, row.Node);
        _ = _changedData.Add(row.Path);
    }

    private bool StepRefersTo(XElement step, DataEntry row)
    {
        if (row.Table == "cases" && step.Element("CaseId")?.Value == row.Item.Name) return true;
        var profile = _steps.GetValueOrDefault(PlanCompiler.SerializedStepType(step));
        return profile?.Fields.Any(field => field.ReferenceTable == row.Table
            && (field.Kind == ProcedureFieldKind.TextList
                ? XmlFieldValue(step, field).Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries).Contains(row.Item.Name)
                : XmlFieldValue(step, field) == row.Item.Name)) == true;
    }

    public bool CanDuplicateData(ProcedureEditorItem item) => !item.IsStep && CanEdit
        && DataEntries().Any(row => row.Item.Id == item.Id && row.Parent is not null && row.Identity.SequenceEqual(["id"]));

    public string DuplicateData(ProcedureEditorItem item, string id)
    {
        EnsureEditable();
        if (!CanDuplicateData(item) || string.IsNullOrWhiteSpace(id)) throw new InvalidDataException("Enter a new row ID.");
        var row = DataEntries().Single(entry => entry.Item.Id == item.Id);
        var rows = row.Parent!.Node[row.Table]!.AsArray();
        id = id.Trim();
        if (rows.OfType<JsonObject>().Any(candidate => Display(candidate["id"]) == id))
            throw new InvalidDataException($"{row.Item.Kind} already contains '{id}'.");
        var copy = row.Node.DeepClone().AsObject();
        copy["id"] = id;
        rows.Add(copy);
        _ = _changedData.Add(row.Path);
        return DataEntries().Single(entry => ReferenceEquals(entry.Node, copy) && !entry.Item.IsTable).Item.Id;
    }

    public bool CanRemoveData(ProcedureEditorItem item) => !item.IsStep && CanEdit
        && DataEntries().Any(row => row.Item.Id == item.Id && !row.Item.IsTable && row.Parent is not null);

    public string RemoveData(ProcedureEditorItem item)
    {
        EnsureEditable();
        if (!CanRemoveData(item)) throw new InvalidDataException("Select a data row to remove.");
        var source = DataEntries().Single(row => row.Item.Id == item.Id);
        var data = DataEntries().ToArray();
        var removed = data.Where(row => row == source || row.Item.Id.StartsWith(source.Item.Id + "/", StringComparison.Ordinal)).ToArray();
        var references = data.Where(row => !removed.Contains(row) && removed.Any(target => Refers(row, target)))
            .Select(row => row.Item.Name)
            .Concat(_xml.Descendants("TestStep").Where(step => removed.Any(row => !row.Item.IsTable && StepRefersTo(step, row)))
                .Select(step => step.Element("Name")?.Value ?? StepId(step)))
            .Distinct().ToArray();
        if (references.Length > 0)
            throw new InvalidDataException($"'{item.Name}' is used by {string.Join(", ", references)}. Update those references before removing the row.");
        _ = source.Parent!.Node[source.Table]!.AsArray().Remove(source.Node);
        _ = _changedData.Add(source.Path);
        return source.Item.ParentId!;
    }

}
