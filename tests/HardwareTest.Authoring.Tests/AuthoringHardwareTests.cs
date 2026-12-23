using HardwareTest.Authoring;
using HardwareTest.OpenTap.Host;
using Xunit;

namespace HardwareTest.Authoring.Tests;

[Collection("AuthoringOpenTap")]
public sealed class AuthoringHardwareTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "ht-hardware-" + Guid.NewGuid().ToString("N"));
    private readonly AuthoringWorkspaceViewModel _vm = new();
    private readonly List<AuthoringWorkspaceViewModel> _owned = [];

    public AuthoringHardwareTests()
    {
        _owned.Add(_vm);
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "dirs.proj"))) directory = directory.Parent;
        _ = Directory.CreateDirectory(_root);
        File.Copy(Path.Combine(directory!.FullName, "plans", "opentap", "authoring.json"), Path.Combine(_root, "authoring.json"));
        _vm.Open(_root); _vm.CreateDemoProgram("one"); _vm.CreateDemoProgram("two"); _vm.SelectProgram("one");
    }

    [Fact]
    public void SpectrumEnvelope_frequency_binding_and_mean_survive_workspace_save_and_reopen()
    {
        _vm.InsertRecipeAtSectionEnd(AuthoringRecipeIds.Acquire);
        _vm.BeginSpectrumEnvelope(create: true);
        var draft = Assert.IsType<SpectrumEnvelopeDraft>(_vm.SpectrumDraft);
        draft.Id = "tracking";
        draft.MetricKey = "trace";
        draft.EditedBy = "Author";
        draft.ChangeReason = "Bind a measured carrier";
        draft.Knots = "100,0,-1,1\n120,0,-1,1";
        draft.Bands = "Carrier,100,120,2,10,3,0.25,0.5";
        var measurement = AuthoringDependencyIndex.Build(_vm.SelectedProgram!).Nodes.First(node => node.ProducedChannel is not null);
        draft.FrequencyKey = measurement.ProducedChannel!;
        var producer = measurement.NodeId;
        draft.FrequencyProducer = producer.ToString();
        draft.FrequencyMaximum = "200";
        draft.FrequencyAnchor = "100";

        _vm.ApplySpectrumEnvelope();
        _ = Assert.Single(_vm.SpectrumEnvelopes);
        Assert.True(_vm.SaveAll().Succeeded);
        _vm.Open(_root);
        _vm.SelectProgram("one");
        var reopened = Assert.Single(_vm.SpectrumEnvelopes);
        Assert.Equal(producer, reopened.FrequencyBinding?.ProducerStepId);
        Assert.Equal(0.25, Assert.Single(reopened.Bands).MaximumMeanExcursionDb);
        Assert.Equal(0.5, Assert.Single(reopened.Bands).MaximumPeakExcursionDb);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Frequency_preview_and_export_require_a_numeric_field_and_enforce_its_constraints(bool proportional)
    {
        _vm.BeginSessionField(create: true);
        var field = Assert.IsType<SessionFieldDraft>(_vm.SessionDraft);
        field.Id = "f_ref";
        field.Label = "Reference frequency";
        field.Pattern = "[0-9]+";
        field.Example = "100";
        _vm.ApplySessionField(preview: true);
        Assert.Contains("\"100\"", _vm.SessionFieldFeedback);
        _vm.ApplySessionField();

        _vm.BeginSpectrumEnvelope(create: true);
        var draft = Assert.IsType<SpectrumEnvelopeDraft>(_vm.SpectrumDraft);
        draft.Id = "tracking";
        draft.MetricKey = "trace";
        draft.EditedBy = "Author";
        draft.ChangeReason = "Track the DUT reference";
        draft.Knots = "100,0,-1,1\n120,0,-1,1";
        draft.Bands = "Carrier,100,120,2,10,3";
        draft.FrequencyKey = "f_ref";
        if (proportional) draft.FrequencyMode = "proportional";
        draft.FrequencyMaximum = "1000";
        draft.FrequencyAnchor = "100";
        draft.FrequencyPreviewValue = "100";
        _vm.PreviewSpectrumFrequency();
        Assert.Contains("numeric session field", _vm.SpectrumEnvelopeFeedback);
        _vm.ApplySpectrumEnvelope();
        Assert.Empty(_vm.SpectrumEnvelopes);

        _vm.BeginSessionField(create: false);
        field = Assert.IsType<SessionFieldDraft>(_vm.SessionDraft);
        field.Kind = ProgramSessionField.Integer;
        field.Pattern = "";
        field.Minimum = "50";
        field.Maximum = "500";
        field.Unit = "kHz";
        _vm.ApplySessionField();
        _vm.PreviewSpectrumFrequency();
        Assert.Contains("same frequency unit", _vm.SpectrumEnvelopeFeedback);
        _vm.BeginSessionField(create: false);
        _vm.SessionDraft!.Unit = "Hz";
        _vm.ApplySessionField();
        foreach (var example in new[] { "49", "100.5", "501" })
        {
            draft.FrequencyPreviewValue = example;
            _vm.PreviewSpectrumFrequency();
            Assert.Contains("whole number", _vm.SpectrumEnvelopeFeedback);
        }
        draft.FrequencyPreviewValue = "150";
        _vm.PreviewSpectrumFrequency();
        Assert.Contains(proportional ? "Carrier: 150–180 Hz · maximum gap 15 Hz" : "Carrier: 150–170 Hz", _vm.SpectrumEnvelopeFeedback);
        _vm.ApplySpectrumEnvelope();
        _ = Assert.Single(_vm.SpectrumEnvelopes);
        _vm.RemoveSessionField(Assert.Single(_vm.SessionFields));
        Assert.Contains("numeric session field", _vm.SessionFieldFeedback);
        Assert.True(_vm.SaveAll().Succeeded);
        var result = BenchProgramExporter.Export(_vm.Workspace!, "one", Path.Combine(_root, "export"));
        Assert.Equal(proportional ? "session-fields-v2+spectrum-frequency-v2" : "session-fields-v2",
            BenchProgramHandoff.ValidateProgram(result.PlanPath)!.RequiredOperatorCapability);
        var reopened = new PlanCompiler().Load(result.PlanPath);
        Assert.Equal(proportional ? "proportional" : null, Assert.Single(reopened.Sidecar.SpectrumEnvelopes!).FrequencyBinding!.Mode);
        var program = ProgramCatalog.FromFile(result.PlanPath);
        Assert.Null(program.SessionFieldDeclarationError);
        Assert.Equal(ProgramSessionField.Integer, Assert.Single(program.Requirements.SessionFields).Kind);
        _vm.BeginSessionField(create: false);
        _vm.SelectProgram("two");
        Assert.Null(_vm.SessionDraft);
        Assert.Empty(_vm.SessionFields);
    }

    [Fact]
    public void Loading_a_template_or_reopening_workspace_invalidates_loaded_program_binding()
    {
        _vm.LoadHardwareEditor();
        _vm.NewInstrumentSlot = "Template";
        _vm.HardwareEditAddress = "MOCK::TEMPLATE";
        _vm.AddHardwareDefinition();
        Assert.True(_vm.CanReviewLoadedHardwareBinding);
        _vm.LoadHardwareDefinitionEditor();
        Assert.False(_vm.CanReviewLoadedHardwareBinding);
        Assert.Contains("Loaded workspace template: Template", _vm.HardwareEditorContext);
        Assert.Contains("Load the selected binding", Assert.Throws<AuthoringWorkspaceException>(_vm.PrepareHardwareEdit).Message);
        _vm.LoadHardwareEditor();
        Assert.True(_vm.CanReviewLoadedHardwareBinding);
        Assert.True(_vm.SaveAll().Succeeded);
        _vm.Open(_root); _vm.SelectProgram("one");
        Assert.False(_vm.CanReviewLoadedHardwareBinding);
        Assert.Contains("Load the selected binding", Assert.Throws<AuthoringWorkspaceException>(_vm.PrepareHardwareEdit).Message);
    }

    [Fact]
    public void Reviewed_edit_rejects_changed_document_and_preserves_unknown_usage()
    {
        _vm.InsertRecipeAtSectionEnd(AuthoringRecipeIds.Acquire); _vm.LoadHardwareEditor(); _vm.HardwareEditAddress = "MOCK::UPDATED";
        var review = _vm.PrepareHardwareEdit(); _vm.DisplayName = "changed";
        Assert.Contains("changed since review", Assert.Throws<AuthoringWorkspaceException>(() => _vm.ApplyHardwareEdit(review)).Message);
        _vm.ReplaceSelected(_vm.SelectedProgram! with { Measure = [new RawStepNode("unknown", "<step/>")] });
        Assert.Contains("unresolved", Assert.Throws<AuthoringWorkspaceException>(_vm.PrepareHardwareEdit).Message);
        Assert.DoesNotContain(_vm.SelectedProgram!.Instruments, i => i.VisaAddress == "MOCK::UPDATED");
    }

    [Fact]
    public void Adapter_type_and_configuration_rejection_preserves_atomic_manifest_and_membership()
    {
        _vm.LoadHardwareEditor(); _vm.HardwareEditType = null;
        _vm.HardwareEditAddress = "TCPIP::bench";
        Assert.Contains("registered adapter", Assert.Throws<AuthoringWorkspaceException>(_vm.PrepareHardwareEdit).Message);
        _vm.HardwareEditType = AuthoringInstrumentCatalog.All[0]; _vm.HardwareEditTimeout = "12";
        var before = AuthoringWorkspaceState.Capture(_vm.Workspace!.Manifest, _vm.Programs);
        _vm.NewInstrumentSlot = "BAD";
        Assert.Contains("does not support", Assert.Throws<AuthoringWorkspaceException>(_vm.AddHardwareDefinition).Message);
        Assert.True(before.ContentEquals(AuthoringWorkspaceState.Capture(_vm.Workspace.Manifest, _vm.Programs)));
    }

    [Fact]
    public void Catalog_review_names_default_report_fallback_and_program_kind_reset_then_history_restores_all()
    {
        _vm.NewReportKind = "trace"; _vm.AddWorkspaceReportKind();
        Assert.DoesNotContain("trace", _vm.IncludedReportKinds);
        _vm.SetReportKindIncluded("trace", true); _vm.DefaultReportKind = "trace";
        var review = _vm.PrepareReportKindDeletion("trace");
        var affected = Assert.Single(review.AffectedPrograms);
        Assert.Equal("one", affected.PlanId); Assert.Contains(affected.Nodes, node => node.Contains("trace → status", StringComparison.Ordinal));
        _vm.ApplyCatalogDeletion(review); Assert.Equal("status", _vm.DefaultReportKind);
        _vm.UndoWorkspace(); Assert.Equal("trace", _vm.DefaultReportKind); _vm.RedoWorkspace(); Assert.Equal("status", _vm.DefaultReportKind);
        _vm.NewProgramKind = "inspection"; _vm.AddWorkspaceProgramKind(); _vm.ProgramKind = "inspection";
        var kind = _vm.PrepareProgramKindDeletion("inspection"); Assert.Contains("resets to dut", Assert.Single(kind.AffectedPrograms).Nodes[0]);
        _vm.ApplyCatalogDeletion(kind); Assert.Equal("dut", _vm.ProgramKind); _vm.UndoWorkspace(); Assert.Equal("inspection", _vm.ProgramKind);
        Assert.Null(_vm.Programs.Single(p => p.PlanId == "two").Sidecar.ProgramKind);
    }

    [Fact]
    public void Stale_workspace_definition_removal_does_not_mutate_membership_or_catalog()
    {
        _vm.NewInstrumentSlot = "BENCH"; _vm.HardwareEditAddress = "MOCK::BENCH"; _vm.AddHardwareDefinition();
        var id = Assert.Single(_vm.HardwareDefinitions).Id;
        _vm.IncludeHardwareDefinition(); var review = _vm.PrepareHardwareDefinitionRemoval();
        Assert.Contains("existing 'BENCH' membership and binding remain", Assert.Single(review.ProgramConsequences));
        _vm.SelectProgram("two"); _vm.DisplayName = "changed";
        Assert.Contains("changed since review", Assert.Throws<AuthoringWorkspaceException>(() => _vm.ApplyHardwareDefinitionRemoval(review)).Message);
        Assert.Equal(id, Assert.Single(_vm.HardwareDefinitions).Id);
        Assert.Contains(_vm.Programs.Single(p => p.PlanId == "one").Instruments, i => i.SlotName == "BENCH");
    }

    [Fact]
    public void Definition_change_invalidates_prior_review_even_when_catalog_was_already_dirty_and_same_values_are_noop()
    {
        _vm.NewInstrumentSlot = "BENCH"; _vm.HardwareEditAddress = "MOCK::BEFORE"; _vm.AddHardwareDefinition();
        Assert.True(_vm.WorkspaceCatalogDirty);
        var review = _vm.PrepareHardwareDefinitionRemoval();
        _vm.HardwareEditAddress = "MOCK::AFTER"; _vm.UpdateHardwareDefinition();
        Assert.Contains("changed since review", Assert.Throws<AuthoringWorkspaceException>(() => _vm.ApplyHardwareDefinitionRemoval(review)).Message);
        _vm.UpdateHardwareDefinition(); // Same values must not add another history entry.
        _vm.UndoWorkspace(); Assert.Equal("MOCK::BEFORE", Assert.Single(_vm.HardwareDefinitions).Address);
        _vm.UndoWorkspace(); Assert.Empty(_vm.HardwareDefinitions);
    }

    [Fact]
    public void Empty_workspace_can_administer_global_definitions_without_a_selected_program()
    {
        var root = Path.Combine(_root, "empty"); _ = Directory.CreateDirectory(root);
        File.Copy(Path.Combine(_root, "authoring.json"), Path.Combine(root, "authoring.json"));
        var vm = new AuthoringWorkspaceViewModel(); _owned.Add(vm); vm.Open(root); Assert.Null(vm.SelectedProgram);
        vm.NewRequiredField = "fixtureId"; vm.AddWorkspaceRequiredField();
        vm.NewInstrumentSlot = "BENCH"; vm.HardwareEditAddress = "MOCK::EMPTY"; vm.AddHardwareDefinition();
        Assert.Empty(vm.Programs); _ = Assert.Single(vm.HardwareDefinitions);
        Assert.True(vm.SaveAll().Succeeded); vm.UndoWorkspace(); Assert.Empty(vm.HardwareDefinitions);
    }

    [Fact]
    public void Definition_fingerprint_tracks_identity_type_address_and_configuration_with_canonical_key_order()
    {
        _vm.NewInstrumentSlot = "BENCH"; _vm.HardwareEditAddress = "MOCK::BENCH"; _vm.AddHardwareDefinition();
        var definition = Assert.Single(_vm.HardwareDefinitions) with { Settings = new Dictionary<string, string> { ["B"] = "2", ["A"] = "1" } };
        _vm.Workspace!.Manifest.Catalogs!.Hardware[0] = definition;
        var review = _vm.PrepareHardwareDefinitionRemoval();
        _vm.Workspace.Manifest.Catalogs.Hardware[0] = definition with { Settings = new Dictionary<string, string> { ["A"] = "1", ["B"] = "2" } };
        Assert.Equal(review.ContentFingerprint, _vm.PrepareHardwareDefinitionRemoval().ContentFingerprint);
        _vm.Workspace.Manifest.Catalogs.Hardware[0] = definition with { Settings = new Dictionary<string, string> { ["A"] = "changed", ["B"] = "2" } };
        Assert.NotEqual(review.ContentFingerprint, _vm.PrepareHardwareDefinitionRemoval().ContentFingerprint);
        Assert.Contains("changed since review", Assert.Throws<AuthoringWorkspaceException>(() => _vm.ApplyHardwareDefinitionRemoval(review)).Message);
    }

    [Fact]
    public void Published_schema_covers_empty_and_populated_serialized_hardware_catalogs()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "dirs.proj"))) directory = directory.Parent;
        using var schema = System.Text.Json.JsonDocument.Parse(File.ReadAllText(
            Path.Combine(directory!.FullName, "plans", "opentap", "authoring.schema.json")));
        var catalogs = schema.RootElement.GetProperty("properties").GetProperty("catalogs");
        var catalogProperties = catalogs.GetProperty("properties");
        Assert.False(catalogs.GetProperty("additionalProperties").GetBoolean());
        var hardware = catalogProperties.GetProperty("hardware");
        Assert.Equal("array", hardware.GetProperty("type").GetString());
        Assert.False(catalogs.TryGetProperty("required", out var catalogRequired)
            && catalogRequired.EnumerateArray().Any(p => p.GetString() == "hardware"));
        var item = hardware.GetProperty("items");
        Assert.Equal("object", item.GetProperty("type").GetString());
        Assert.False(item.GetProperty("additionalProperties").GetBoolean());
        Assert.Equal(new[] { "address", "id", "name", "settings", "typeId" },
            item.GetProperty("required").EnumerateArray().Select(p => p.GetString()).Order());
        var itemProperties = item.GetProperty("properties");
        Assert.Equal("uuid", itemProperties.GetProperty("id").GetProperty("format").GetString());
        foreach (var property in new[] { "id", "name", "typeId", "address" })
            Assert.Equal("string", itemProperties.GetProperty(property).GetProperty("type").GetString());
        var settings = itemProperties.GetProperty("settings");
        Assert.Equal("object", settings.GetProperty("type").GetString());
        Assert.Equal("string", settings.GetProperty("additionalProperties").GetProperty("type").GetString());

        var manifest = new AuthoringManifest { SchemaVersion = AuthoringSchemaVersions.Manifest, Catalogs = new() };
        foreach (var populated in new[] { false, true })
        {
            if (populated)
            {
                manifest.Catalogs.Hardware.Add(new AuthoringHardwareDefinition(Guid.NewGuid(), "BENCH", "registered.Type", "TCPIP::bench",
                new Dictionary<string, string> { ["IoTimeoutMilliseconds"] = "1234" }));
            }

            using var serialized = System.Text.Json.JsonDocument.Parse(System.Text.Json.JsonSerializer.Serialize(
                manifest, AuthoringJsonContext.Default.AuthoringManifest));
            var serializedCatalogs = serialized.RootElement.GetProperty("catalogs");
            foreach (var property in serializedCatalogs.EnumerateObject())
                Assert.True(catalogProperties.TryGetProperty(property.Name, out _), $"Serialized catalog property {property.Name} must be declared in the closed schema.");
            var definitions = serializedCatalogs.GetProperty("hardware");
            Assert.Equal(populated ? 1 : 0, definitions.GetArrayLength());
            foreach (var definition in definitions.EnumerateArray())
            {
                foreach (var property in definition.EnumerateObject())
                    Assert.True(itemProperties.TryGetProperty(property.Name, out _), $"Serialized hardware property {property.Name} must be declared in the closed schema.");
                foreach (var required in item.GetProperty("required").EnumerateArray())
                    Assert.True(definition.TryGetProperty(required.GetString()!, out _));
                Assert.True(Guid.TryParse(definition.GetProperty("id").GetString(), out _));
                foreach (var property in new[] { "name", "typeId", "address" })
                    Assert.Equal(System.Text.Json.JsonValueKind.String, definition.GetProperty(property).ValueKind);
                foreach (var setting in definition.GetProperty("settings").EnumerateObject())
                    Assert.Equal(System.Text.Json.JsonValueKind.String, setting.Value.ValueKind);
            }
        }
    }

    public void Dispose()
    {
        foreach (var vm in _owned)
        {
            vm.StopOperationsAsync().GetAwaiter().GetResult();
            vm.StopRecoveryAsync().GetAwaiter().GetResult();
        }
        Directory.Delete(_root, recursive: true);
    }
}
