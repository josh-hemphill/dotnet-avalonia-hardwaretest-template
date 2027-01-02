using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using HardwareTest.OpenTap.Host;
using Xunit;

namespace HardwareTest.Authoring.UI.Tests;

public sealed class SessionFieldEditorTests
{
    [AvaloniaFact]
    public void Edit_preview_save_export_and_reopen_program_specific_fields()
    {
        using var fixture = new AuthoringUiFixture(rememberWorkspace: true);
        _ = fixture.Show(960, 640);
        fixture.OpenRememberedWorkspace();
        var vm = fixture.ViewModel;
        const string id = "session-fields";
        vm.CreateDemoProgram(id);
        vm.Apply();
        fixture.NavigateTask(1);
        fixture.Control<Expander>("Session fields").IsExpanded = true;
        AuthoringUiFixture.Drain();

        void Click(string name)
        {
            AuthoringUiFixture.Click(fixture.Control<Button>(name));
        }

        void Set(string name, string value)
        {
            fixture.Control<TextBox>("Session field " + name).Text = value;
        }

        Click("Add session field");
        Set("ID", "f_ref");
        Set("label", "Reference frequency");
        fixture.Control<ComboBox>("Session field type").SelectedItem = "integer";
        fixture.Control<CheckBox>("Session field required").IsChecked = true;
        Set("minimum", "50");
        Set("maximum", "49");
        Set("unit", "Hz");
        Set("hint", "Read the DUT label.");
        AuthoringUiFixture.Drain();
        Click("Apply session field");
        Assert.Contains("minimum", vm.SessionFieldFeedback);
        Assert.Empty(vm.SessionFields);
        Set("maximum", "500");
        Set("example", "100.5");
        AuthoringUiFixture.Drain();
        Click("Check session field example");
        Assert.Contains("whole number", vm.SessionFieldFeedback);
        Set("example", "50");
        AuthoringUiFixture.Drain();
        Click("Check session field example");
        Assert.Contains("value is 50.", vm.SessionFieldFeedback);
        Assert.Empty(vm.SessionFields);
        Click("Apply session field");
        Assert.True(Assert.Single(vm.SessionFields).Required);

        Click("Add session field");
        Set("ID", "F_REF");
        Set("label", "Station ID");
        Set("choices", "Bench A\nBench B");
        AuthoringUiFixture.Drain();
        Click("Apply session field");
        Assert.Contains("unique", vm.SessionFieldFeedback);
        Set("ID", "stationId");
        AuthoringUiFixture.Drain();
        Click("Apply session field");
        Click("Edit session field");
        Assert.True(fixture.Control<TextBox>("Session field ID").IsReadOnly);
        Set("choices", "Bench A\nBench B\nBench C");
        AuthoringUiFixture.Drain();
        Click("Apply session field");
        Click("Save all");
        Assert.False(vm.HasUnsavedChanges, vm.Error);

        var result = BenchProgramExporter.Export(vm.Workspace!, id, Path.Combine(fixture.WorkspaceRoot, "export"));
        Assert.Equal("session-fields-v2", BenchProgramHandoff.ValidateProgram(result.PlanPath)!.RequiredOperatorCapability);
        var reopened = new PlanCompiler().Load(result.PlanPath);
        Assert.Equal(vm.SessionFields, reopened.Sidecar.SessionFields);
        Assert.Equal(vm.SessionFields, ProgramCatalog.FromFile(result.PlanPath).Requirements.SessionFields);
        Assert.Equal(["Bench A", "Bench B", "Bench C"], reopened.Sidecar.SessionFields![1].Choices);
        Assert.Equal("Read the DUT label.", reopened.Sidecar.SessionFields[0].Hint);
        var source = new AuthoringDocumentStore(fixture.WorkspaceRoot).Load(id);
        Assert.True(source.IsSuccess, source.Error);
        Assert.Equal(vm.SessionFields, source.Document!.Sidecar.SessionFields);
    }
}
