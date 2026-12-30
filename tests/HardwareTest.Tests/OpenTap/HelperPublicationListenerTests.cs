using HardwareTest.Core.Runs;
using HardwareTest.Core.Time;
using HardwareTest.OpenTap.Host;
using OpenTap;
using Xunit;

namespace HardwareTest.Tests.OpenTap;

[Collection("OpenTapSerial")]
public sealed class HelperPublicationListenerTests
{
    [Theory]
    [InlineData("InstrumentComponents.Future.v99")]
    [InlineData("instrumentcomponents.quantity.v1")]
    [InlineData("InstrumentComponents.Quantity.v1")]
    public void Corrupt_reserved_publication_latches_error_immediately_without_store_or_export(string name)
    {
        var path = Path.Combine(Path.GetTempPath(), "helper-publication-" + Guid.NewGuid().ToString("N"));
        _ = Directory.CreateDirectory(path);
        try
        {
            var stored = new List<StoredSample>(); var failures = new List<string>();
            var exporter = new OpenTapFileResultExporter(path); exporter.Start();
            var listener = new ProgressResultListener(null, stored, [], [], [], (_, _, _, _, _) => { }, (_, _) => "test", new TestPlan(), SystemClock.Instance,
                isCancellationRequested: () => true, export: exporter, instrumentPublicationFailure: failures.Add);
            listener.OnResultPublished(Guid.NewGuid(), new(name, [new("Value", new[] { 123.0 })]));
            exporter.Close();
            Assert.Empty(stored); _ = Assert.Single(failures); Assert.NotNull(listener.InstrumentPublicationError); Assert.Empty(Directory.GetFiles(path));
        }
        finally { Directory.Delete(path, recursive: true); }
    }
    [Fact]
    public void Workflow_samples_keep_actual_unit_order_binding_and_host_bracket_through_live_and_json()
    {
        var stored = new List<StoredSample>(); var listener = new ProgressResultListener(null, stored, [], [], [], (_, _, _, _, _) => { }, (_, _) => "test", new TestPlan(), SystemClock.Instance);
        var recipe = Guid.NewGuid(); var binding = Guid.NewGuid();
        double[] values = [2.0];
        listener.OnResultPublished(Guid.NewGuid(), Sample(values, recipe, binding)); values[0] = 999;
        var row = Assert.Single(stored); Assert.Equal(2.0, row.Value); Assert.Equal("Hz", row.Unit); Assert.Equal(7, row.SampleIndex);
        var provenance = Assert.IsType<WorkflowObservationProvenance>(row.WorkflowObservation);
        Assert.Equal(recipe, provenance.RecipeId); Assert.Equal(binding, provenance.BindingId); Assert.Equal(1.5, provenance.HostStartMilliseconds); Assert.Equal(2.5, provenance.HostEndMilliseconds);
        Assert.Equal("HostMonotonicBracket", provenance.TimingBasis); Assert.True(row.TimestampIsHostReceipt);
        var live = MeasurementSampleEvent.FromStored(row); Assert.Equal(provenance, live.WorkflowObservation); Assert.Equal(7, live.SampleIndex);
        var json = System.Text.Json.JsonSerializer.Serialize(row);
        var restored = System.Text.Json.JsonSerializer.Deserialize<StoredSample>(json)!;
        Assert.Equal(provenance, restored.WorkflowObservation); Assert.Equal("Hz", restored.Unit); Assert.Equal(7, restored.SampleIndex);
    }
    [Fact]
    public void Corrupt_workflow_extension_is_rejected_before_any_row_or_export()
    {
        var stored = new List<StoredSample>(); var failures = new List<string>();
        var listener = new ProgressResultListener(null, stored, [], [], [], (_, _, _, _, _) => { }, (_, _) => "test", new TestPlan(), SystemClock.Instance,
            instrumentPublicationFailure: failures.Add);
        listener.OnResultPublished(Guid.NewGuid(), Sample([double.NaN], Guid.NewGuid(), Guid.NewGuid()));
        Assert.Empty(stored); _ = Assert.Single(failures);
    }
    [Fact]
    public void Ordinary_legacy_rows_with_custom_recipe_columns_do_not_opt_into_workflow_validation()
    {
        var stored = new List<StoredSample>(); var events = new List<StoredEvent>();
        var listener = new ProgressResultListener(null, stored, events, [], [], (_, _, _, _, _) => { }, (_, _) => "test", new TestPlan(), SystemClock.Instance);
        listener.OnResultPublished(Guid.NewGuid(), new("Sample", [new("Channel", new[] { "legacy" }), new("Value", new[] { 1.0 }), new("RecipeId", new[] { "custom-product-value" })]));
        listener.OnResultPublished(Guid.NewGuid(), new("CustomEvent", [new("RecipeId", new[] { "custom-product-value" })]));
        Assert.Null(listener.InstrumentPublicationError); Assert.Null(Assert.Single(stored).WorkflowObservation);
    }
    /// Reports and history keep showing the sample as VDC, but a check over the recording must not read it as that channel.
    [Theory]
    [InlineData("Sample", null, "VDC", true)]
    [InlineData("Sample", "", "", true)]
    [InlineData("Sample", "VDC", "VDC", false)]
    [InlineData("Capture", null, "VDC", false)]
    public void A_sample_without_a_channel_name_is_marked(string table, string? channel, string shown, bool unnamed)
    {
        var stored = new List<StoredSample>();
        var listener = new ProgressResultListener(null, stored, [], [], [], (_, _, _, _, _) => { }, (_, _) => "test", new TestPlan(), SystemClock.Instance);
        ResultColumn value = new("Value", new[] { 1.0 });
        listener.OnResultPublished(Guid.NewGuid(), new(table, channel is null ? [value] : [new("Channel", new[] { channel }), value]));
        var row = Assert.Single(stored);
        Assert.Equal((shown, shown, unnamed), (row.Channel, row.EffectiveMetricKey, row.IsUnnamed));
        Assert.Equal(unnamed, System.Text.Json.JsonSerializer.Serialize(row).Contains(nameof(StoredSample.IsUnnamed), StringComparison.Ordinal));
    }
    /// A check on the bench reads Sample tables only, so a recording has to tell the other results apart.
    [Theory]
    [InlineData("Sample", false)]
    [InlineData("Scalar", true)]
    [InlineData("Evaluated", true)]
    [InlineData("Capture", false)]
    public void A_result_that_is_no_sample_is_marked(string table, bool scalar)
    {
        var stored = new List<StoredSample>();
        var listener = new ProgressResultListener(null, stored, [], [], [], (_, _, _, _, _) => { }, (_, _) => "test", new TestPlan(), SystemClock.Instance);
        listener.OnResultPublished(Guid.NewGuid(), new(table, [new("Channel", new[] { "V" }), new("Name", new[] { "V" }), new("Value", new[] { 1.0 })]));
        var row = Assert.Single(stored);
        Assert.Equal(scalar, row.IsScalar);
        Assert.Equal(scalar, System.Text.Json.JsonSerializer.Serialize(row).Contains(nameof(StoredSample.IsScalar), StringComparison.Ordinal));
    }
    [Fact]
    public void Workflow_marker_is_read_once_then_validated_on_the_owned_snapshot()
    {
        var marker = new ChangingMarker(); var valid = Sample([2.0], Guid.NewGuid(), Guid.NewGuid());
        var owned = WorkflowObservationTables.Snapshot(new("Sample", valid.Columns, [marker]));
        Assert.Equal(1, marker.Reads);
        Assert.Equal(1, Assert.IsType<int>(owned.Parameters[HardwareTest.OpenTap.Plugins.Instruments.DeviceWorkflowStep.ObservationVersionParameter]));
    }
    private sealed class ChangingMarker : IParameter
    {
        public string Name => HardwareTest.OpenTap.Plugins.Instruments.DeviceWorkflowStep.ObservationVersionParameter;
        public string Group => ""; public string ObjectType => nameof(ChangingMarker);
        public IConvertible Value => ++Reads; public int Reads;
    }
    private static ResultTable Sample(double[] values, Guid recipe, Guid binding)
        => new("Sample", [new("Channel", new[]{"frequency"}), new("Index", new[]{7}), new("Value", values), new("Unit", new[]{"Hz"}),
            new("ElapsedMs", new[]{2.5}), new("HostStartMs", new[]{1.5}), new("RecipeId", new[]{recipe.ToString("D")}), new("BindingId", new[]{binding.ToString("D")}), new("TimingBasis", new[]{"HostMonotonicBracket"})],
            [new ResultParameter(HardwareTest.OpenTap.Plugins.Instruments.DeviceWorkflowStep.ObservationVersionParameter, 1)]);
}
