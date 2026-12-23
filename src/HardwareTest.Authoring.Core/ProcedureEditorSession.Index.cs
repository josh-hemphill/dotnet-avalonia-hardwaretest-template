using System.Diagnostics.CodeAnalysis;
using System.Text.Json.Nodes;
using System.Xml.Linq;
using HardwareTest.OpenTap.Plugins.Basic;

namespace HardwareTest.Authoring;

public sealed partial class ProcedureEditorSession
{
    // A session owns one isolated draft. Discard, reload and history restore open a new
    // session. Within it, replace the entire index on the first read after an edit.
    [AllowNull]
    private DocumentIndex Index { get => field ??= new DocumentIndex(this); set; }
    internal int IndexBuildCount { get; private set; }

    // Validate the schema while the constructor can still fall back to inspection.
    // Empty tables may acquire rows later, so check their children too.
    private static void ValidateTableKeys(ProcedureDataEditor file)
    {
        var headers = new HashSet<string>(StringComparer.Ordinal);
        foreach (var header in file.HeaderFields)
        {
            if (!headers.Add(header.Key))
            {
                throw new AuthoringWorkspaceException(
                    $"Duplicate header field key '{header.Key}' in the editor profile for '{file.Path}'. Correct the plugin and reopen the workspace.");
            }
        }
        foreach (var table in file.Tables)
        {
            if (headers.Contains(table.Key))
            {
                throw new AuthoringWorkspaceException(
                    $"Root table key '{table.Key}' conflicts with a header field key in the editor profile for '{file.Path}'. Correct the plugin and reopen the workspace.");
            }
        }
        var pending = new Stack<IReadOnlyList<ProcedureTableEditor>>();
        var visited = new HashSet<IReadOnlyList<ProcedureTableEditor>>(ReferenceEqualityComparer.Instance);
        pending.Push(file.Tables);
        while (pending.TryPop(out var siblings))
        {
            if (!visited.Add(siblings)) continue;
            var keys = new HashSet<string>(StringComparer.Ordinal);
            foreach (var table in siblings)
            {
                if (!keys.Add(table.Key))
                {
                    throw new AuthoringWorkspaceException(
                        $"Duplicate table key '{table.Key}' in the editor profile for '{file.Path}'. Correct the plugin and reopen the workspace.");
                }
                var identities = new HashSet<string>(StringComparer.Ordinal);
                foreach (var identity in table.IdentityFields)
                {
                    if (!identities.Add(identity))
                    {
                        throw new AuthoringWorkspaceException(
                            $"Duplicate identity key '{identity}' in table '{table.Key}' of the editor profile for '{file.Path}'. Correct the plugin and reopen the workspace.");
                    }
                }
                var fields = new HashSet<string>(StringComparer.Ordinal);
                foreach (var field in table.Fields)
                {
                    if (!fields.Add(field.Key))
                    {
                        throw new AuthoringWorkspaceException(
                            $"Duplicate field key '{field.Key}' in table '{table.Key}' of the editor profile for '{file.Path}'. Correct the plugin and reopen the workspace.");
                    }
                }
                if (table.Children is { Count: > 0 } children)
                {
                    foreach (var child in children)
                    {
                        if (fields.Contains(child.Key) || identities.Contains(child.Key))
                        {
                            throw new AuthoringWorkspaceException(
                                $"Child table key '{child.Key}' conflicts with a field or identity key in table '{table.Key}' of the editor profile for '{file.Path}'. Correct the plugin and reopen the workspace.");
                        }
                    }
                    pending.Push(children);
                }
            }
        }
    }

    private void DataChanged(string path)
    {
        _ = _changedData.Add(path);
        Index = null;
    }

    private void PlanChanged()
    {
        _changedPlan = true;
        Index = null;
    }

    private sealed class DocumentIndex
    {
        private readonly DataEntry[] _entries;
        private readonly Dictionary<string, int> _positions = new(StringComparer.Ordinal);

        public DocumentIndex(ProcedureEditorSession session)
        {
            session.IndexBuildCount++;
            Steps = Array.AsReadOnly(session.Roots.SelectMany(root => session.DescribeSteps(root, 0, null)).ToArray());
            StepNodes = session._xml.Descendants("TestStep").ToLookup(StepId, StringComparer.Ordinal);
            StepItems = Steps.ToLookup(item => item.Id, StringComparer.Ordinal);
            Sections = Array.AsReadOnly(Steps.Where(item => item.Depth == 1).Select(item => item.Id).ToArray());

            _entries = [.. session.DataEntries()];
            DataItems = Array.AsReadOnly(_entries.Select(entry => entry.Item).ToArray());
            Children = Steps.Concat(DataItems).Where(item => item.ParentId is not null)
                .ToLookup(item => item.ParentId!, StringComparer.Ordinal);
            for (var i = 0; i < _entries.Length; i++)
            {
                var entry = _entries[i];
                if (!_positions.TryAdd(entry.Item.Id, i))
                    throw new InvalidDataException($"Duplicate procedure item ID '{entry.Item.Id}'.");
                // Table headings share the JSON object of their owner.
                if (!entry.Item.IsTable) ByNode.Add(entry.Node, entry);
            }
            ByTable = Rows.ToLookup(entry => entry.Table, StringComparer.Ordinal);
            // Names can repeat under different parents. Keep every target and source
            // in document order, even when a picker displays a name just once.
            Targets = Rows.ToLookup(row => (row.Table, row.Item.Name));
            Referrers = Rows.SelectMany(References, (row, key) => (row, key))
                .ToLookup(link => link.key, link => link.row);
            foreach (var group in ByTable)
                Choices.Add(group.Key, Array.AsReadOnly(group.Select(entry => entry.Item.Name).Distinct(StringComparer.Ordinal).ToArray()));
        }

        public IReadOnlyList<ProcedureEditorItem> Steps { get; }
        public ILookup<string, XElement> StepNodes { get; }
        public ILookup<string, ProcedureEditorItem> StepItems { get; }
        public IReadOnlyList<string> Sections { get; }
        public IReadOnlyList<ProcedureEditorItem> DataItems { get; }
        public ILookup<string, ProcedureEditorItem> Children { get; }
        public Dictionary<JsonObject, DataEntry> ByNode { get; } = new(ReferenceEqualityComparer.Instance);
        public IEnumerable<DataEntry> Rows => _entries.Where(entry => !entry.Item.IsTable);
        public ILookup<(string Table, string Name), DataEntry> Targets { get; }
        public ILookup<(string Table, string Name), DataEntry> Referrers { get; }
        public ILookup<string, DataEntry> ByTable { get; }
        public Dictionary<string, IReadOnlyList<string>> Choices { get; } = new(StringComparer.Ordinal);

        public DataEntry? ById(string id) => _positions.TryGetValue(id, out var i) ? _entries[i] : null;
        public int Position(DataEntry row) => _positions[row.Item.Id];
    }

    public ProcedureEditorItem? FindItem(string id) => Index.ById(id)?.Item ?? Index.StepItems[id].SingleOrDefault();

    public ProcedureEditorItem? FirstChild(string id) => Index.Children[id].FirstOrDefault();

    private DataEntry FindData(string id) => Index.ById(id)
        ?? throw new InvalidDataException("Select a procedure data item.");

    private IEnumerable<DataEntry> Subtree(DataEntry row)
    {
        yield return row;
        foreach (var child in Index.Children[row.Item.Id])
            foreach (var nested in Subtree(FindData(child.Id))) yield return nested;
    }
}
