using HardwareTest.Core.Runs;
using HardwareTest.OpenTap.Host;
using HardwareTest.OpenTap.Plugins.Instruments;
using OpenTap;
using Xunit;

namespace HardwareTest.Tests.OpenTap;

public sealed class HelperCsvSchemaTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Unmarked_workflow_alias_and_literal_custom_name_keep_distinct_source_tables(bool reverse)
    {
        var path = Path.Combine(Path.GetTempPath(), "csv-source-identity-" + Guid.NewGuid().ToString("N"));
        try
        {
            var exporter = new OpenTapFileResultExporter(path); exporter.Start();
            var tables = new[] { new ResultTable("Sample.Workflow.v1", [new("Value", new[]{111})]),
                new ResultTable("Custom.Sample.Workflow.v1", [new("Value", new[]{222})]) };
            if (reverse) Array.Reverse(tables);
            foreach (var table in tables) exporter.WriteUntyped(Guid.NewGuid(), table);
            // Repeated writes return to their own writer; the display alias is
            // never used as a source identity, even when columns are identical.
            foreach (var table in tables) exporter.WriteUntyped(Guid.NewGuid(), table);
            exporter.Close();
            var files = Directory.GetFiles(path, "*.csv", SearchOption.AllDirectories);
            Assert.Equal(2, files.Length);
            var rows = files.Select(File.ReadAllLines).ToArray();
            Assert.All(rows, lines => Assert.Equal(3, lines.Length));
            _ = Assert.Single(rows, lines => lines.Skip(1).All(line => line.EndsWith(",111", StringComparison.Ordinal)));
            _ = Assert.Single(rows, lines => lines.Skip(1).All(line => line.EndsWith(",222", StringComparison.Ordinal)));
        }
        finally { if (Directory.Exists(path)) Directory.Delete(path, recursive: true); }
    }

    [Fact]
    public void Legacy_and_workflow_samples_export_to_stable_separate_schemas_and_permutations_follow_headers()
    {
        var path = Path.Combine(Path.GetTempPath(), "helper-csv-" + Guid.NewGuid().ToString("N"));
        try
        {
            var exporter = new OpenTapFileResultExporter(path); var run = Guid.NewGuid(); exporter.Start();
            exporter.WriteUntyped(run, new("Sample", [new("Channel", new[] { "legacy" }), new("Index", new[] { 0 }), new("Value", new[] { 5.0 }), new("Unit", new[] { "V" })]));
            exporter.WriteUntyped(run, new("Sample", [new("Unit", new[] { "A" }), new("Value", new[] { 6.0 }), new("Channel", new[] { "legacy-permuted" }), new("Index", new[] { 1 })]));
            exporter.WriteUntyped(run, new("Sample", [new("Channel", new[]{"workflow"}), new("Index", new[]{2}), new("Value", new[]{7.0}), new("Unit", new[]{"Hz"}), new("ElapsedMs", new[]{2.0}),
                new("HostStartMs", new[]{1.0}), new("RecipeId", new[]{Guid.NewGuid().ToString("D")}), new("BindingId", new[]{Guid.NewGuid().ToString("D")}), new("TimingBasis", new[]{"HostMonotonicBracket"})],
                [new ResultParameter(DeviceWorkflowStep.ObservationVersionParameter, 1)]));
            exporter.Close();
            var legacy = File.ReadAllLines(Path.Combine(path, "Sample.csv")); Assert.Equal(3, legacy.Length);
            Assert.Equal("StepRunId,Channel,Index,Value,Unit", legacy[0]); Assert.EndsWith(",legacy-permuted,1,6,A", legacy[2]);
            var workflow = File.ReadAllLines(Path.Combine(path, "Sample.Workflow.v1.csv")); Assert.Equal(2, workflow.Length);
            Assert.Equal("StepRunId,Channel,Index,Value,Unit,ElapsedMs,HostStartMs,RecipeId,BindingId,TimingBasis", workflow[0]);
            Assert.All(workflow, line => Assert.Equal(10, line.Split(',').Length));
        }
        finally { if (Directory.Exists(path)) Directory.Delete(path, recursive: true); }
    }
    [Fact]
    public void Typed_column_permutations_always_export_in_the_canonical_sdk_order()
    {
        var path = Path.Combine(Path.GetTempPath(), "typed-csv-" + Guid.NewGuid().ToString("N"));
        try
        {
            var exporter = new OpenTapFileResultExporter(path); var run = Guid.NewGuid(); exporter.Start();
            foreach (bool reverse in new[] { true, false })
            {
                ResultColumn[] columns = [new("Value", new[] { 1.0 }), new("Unit", new[] { "Volt" }), new("UnitSymbol", new[] { "V" }), new("Status", new[] { "Valid" })];
                if (reverse) Array.Reverse(columns);
                var id = Guid.NewGuid().ToString("D");
                var table = InstrumentResultTables.Snapshot(new(InstrumentResultTables.Quantity, columns, [new ResultParameter("PublicationId", id), new ResultParameter("SchemaVersion", 1), new ResultParameter("Operation", "DmmMeasureVoltageDc")]));
                var row = Assert.Single(InstrumentResultTables.Read(table, DateTimeOffset.UtcNow));
                exporter.WriteInstrumentPublication(run, table, row.Timestamp, Assert.IsType<InstrumentResultProvenance>(row.InstrumentResult));
            }
            exporter.Close();
            var lines = File.ReadAllLines(Path.Combine(path, "InstrumentComponents.Quantity.v1.csv")); Assert.Equal(3, lines.Length);
            Assert.Equal("StepRunId,PublicationId,Value,Unit,UnitSymbol,Status", lines[0]);
            Assert.All(lines.Skip(1), line => Assert.EndsWith(",1,Volt,V,Valid", line));
        }
        finally { if (Directory.Exists(path)) Directory.Delete(path, recursive: true); }
    }
    [Fact]
    public void An_ordinary_table_cannot_alias_the_reserved_workflow_CSV_identity_in_either_order()
    {
        foreach (bool customFirst in new[] { false, true })
        {
            var path = Path.Combine(Path.GetTempPath(), "workflow-collision-" + Guid.NewGuid().ToString("N"));
            try
            {
                var exporter = new OpenTapFileResultExporter(path); exporter.Start(); var id = Guid.NewGuid();
                static ResultColumn[] Columns(double value)
                {
                    return [new("Channel", new[]{"channel"}), new("Index", new[]{0}), new("Value", new[]{value}), new("Unit", new[]{"V"}), new("ElapsedMs", new[]{2d}),
                    new("HostStartMs", new[]{1d}), new("RecipeId", new[]{Guid.NewGuid().ToString("D")}), new("BindingId", new[]{Guid.NewGuid().ToString("D")}), new("TimingBasis", new[]{"HostMonotonicBracket"})];
                }

                var validated = new ResultTable("Sample", Columns(1), [new ResultParameter(DeviceWorkflowStep.ObservationVersionParameter, 1)]);
                var ordinary = new ResultTable("Sample.Workflow.v1", Columns(99));
                foreach (var table in customFirst ? new[] { ordinary, validated } : [validated, ordinary]) exporter.WriteUntyped(id, table);
                exporter.Close();
                var official = File.ReadAllLines(Path.Combine(path, "Sample.Workflow.v1.csv")); Assert.Equal(2, official.Length);
                Assert.DoesNotContain(official, line => line.Contains(",99,V,", StringComparison.Ordinal));
                Assert.Contains(",99,V,", File.ReadAllText(Path.Combine(path, "Custom.Sample.Workflow.v1.csv")));
            }
            finally { if (Directory.Exists(path)) Directory.Delete(path, recursive: true); }
        }
    }

}
