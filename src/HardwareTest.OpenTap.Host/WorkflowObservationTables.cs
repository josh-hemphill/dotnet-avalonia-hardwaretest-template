using OpenTap;

namespace HardwareTest.OpenTap.Host;

/// Checked producer contract for the optional workflow fields on established Sample rows.
internal static class WorkflowObservationTables
{
    private static readonly string[] Fields = ["Channel", "Index", "Value", "Unit", "ElapsedMs", "HostStartMs", "RecipeId", "BindingId", "TimingBasis"];
    internal static bool HasWorkflowFields(ResultTable table)
        => table.Parameters.Any(parameter => parameter.Name == HardwareTest.OpenTap.Plugins.Instruments.DeviceWorkflowStep.ObservationVersionParameter);
    internal static ResultTable Snapshot(ResultTable table)
    {
        if (table.Name != "Sample") throw Invalid();
        var owned = InstrumentResultTables.SnapshotWorkflow(table);
        if (owned.Parameters[HardwareTest.OpenTap.Plugins.Instruments.DeviceWorkflowStep.ObservationVersionParameter] is not int version || version != 1) throw Invalid();
        if (owned.Columns.Length != Fields.Length || Fields.Any(name => owned.Columns.All(column => column.Name != name))) throw Invalid();
        T[] Column<T>(string name)
        {
            return owned.Columns.Single(column => column.Name == name).Data is T[] values ? values : throw Invalid();
        }

        var channels = Column<string>("Channel"); var indices = Column<int>("Index"); var values = Column<double>("Value"); var units = Column<string>("Unit");
        var ends = Column<double>("ElapsedMs"); var starts = Column<double>("HostStartMs"); var recipes = Column<string>("RecipeId");
        var bindings = Column<string>("BindingId"); var bases = Column<string>("TimingBasis");
        for (int i = 0; i < owned.Rows; i++)
        {
            if (string.IsNullOrWhiteSpace(channels[i]) || channels[i].Length > 1024 || indices[i] is < 0 or >= 1000000 || !double.IsFinite(values[i])
                || string.IsNullOrWhiteSpace(units[i]) || units[i].Length > 128 || !double.IsFinite(starts[i]) || !double.IsFinite(ends[i]) || starts[i] < 0 || ends[i] < starts[i]
                || !Guid.TryParseExact(recipes[i], "D", out var recipe) || recipe == Guid.Empty || !Guid.TryParseExact(bindings[i], "D", out var binding) || binding == Guid.Empty
                || bases[i] != "HostMonotonicBracket")
            {
                throw Invalid();
            }
        }

        return owned;
    }
    private static InvalidDataException Invalid() => new("Invalid workflow observation publication.");
}
