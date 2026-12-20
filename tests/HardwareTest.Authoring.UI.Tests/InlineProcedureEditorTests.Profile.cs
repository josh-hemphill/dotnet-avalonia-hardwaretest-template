using System.Xml.Linq;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using HardwareTest.OpenTap.Plugins.Basic;
using Xunit;

namespace HardwareTest.Authoring.UI.Tests;

public sealed partial class InlineProcedureEditorTests
{
    [AvaloniaTheory]
    [InlineData("root", "routes")]
    [InlineData("nested", "pins")]
    public void Duplicate_table_keys_preserve_step_inspection(string level, string key)
    {
        using var fixture = new AuthoringUiFixture();
        _ = InstallProfile(fixture, level);
        var session = fixture.ViewModel.OpenProcedureEditor();
        var editor = new ProcedureEditorView(_ => { }, () => { });
        editor.LoadSession(session, null, true);
        Assert.False(session.CanEdit);
        Assert.Contains($"Duplicate table key '{key}'", session.InspectionReason, StringComparison.Ordinal);
        Assert.Contains("tables/routes.json", session.InspectionReason, StringComparison.Ordinal);
        Assert.False(editor.FindControl<Button>("ApplyProcedure")!.IsVisible);
        Assert.Equal(["Bench", "Reading"], session.Steps().Select(step => step.Name));
        Assert.Empty(session.Items(true, ""));
        Assert.False(session.HasChanges);
    }

    [AvaloniaFact]
    public void Staged_station_binding_preserves_step_identity_and_reopens_with_saved_values()
    {
        using var fixture = new AuthoringUiFixture();
        var path = InstallProfile(fixture, "");
        var workspace = fixture.ViewModel;
        var source = workspace.SelectedProgram!;
        var profile = new AuthoringHardwareDefinition(Guid.NewGuid(), "Probe B", typeof(EditorStation).FullName!,
            "mock://B", new Dictionary<string, string>());
        var manifest = workspace.Workspace!.Manifest;
        manifest.Catalogs ??= new();
        manifest.Catalogs.Hardware.Add(profile);
        var session = workspace.OpenProcedureEditor();
        var before = session.Steps()[0];
        session.SetFields(before, new Dictionary<string, string> { ["Station"] = profile.Id.ToString("D"), ["Name"] = "Bound" });
        var after = session.Steps()[0];
        Assert.Equal(before.Id, after.Id);
        Assert.Equal("Bound", after.Name);
        Assert.Equal(2, session.IndexBuildCount);
        Assert.Equal(profile.Id.ToString("D"), session.Fields(before).Single(field => field.Definition.Key == "Station").Value);
        workspace.ApplyProcedureEdit(source, session.Complete());
        Assert.True(workspace.SaveAll().Succeeded);
        var station = Assert.Single(XDocument.Load(path).Descendants("Station"));
        Assert.Equal(profile.Name, station.Element("Name")?.Value);
        Assert.Equal(profile.Address, station.Element("Address")?.Value);
        workspace.Open(fixture.WorkspaceRoot);
        var reopened = new ProcedureEditorSession(workspace.SelectedProgram!, path, manifest);
        Assert.Equal(after, reopened.Steps()[0]);
        Assert.Equal(profile.Id.ToString("D"), reopened.Fields(after).Single(field => field.Definition.Key == "Station").Value);
    }

    private static string InstallProfile(AuthoringUiFixture fixture, string duplicate)
    {
        InstallFixture(fixture.WorkspaceRoot);
        var path = Path.Combine(fixture.WorkspaceRoot, "inline-fixture.TapPlan");
        var plan = new global::OpenTap.TestPlan();
        var root = new ProfileProcedureStep { Name = "Bench", Duplicate = duplicate };
        root.ChildTestSteps.Add(new IndexedSuiteStep { Name = "Reading" });
        plan.ChildTestSteps.Add(root);
        plan.Save(path);
        fixture.ViewModel.Open(fixture.WorkspaceRoot);
        return path;
    }
}

public sealed class EditorStation
{
    public string Name { get; set; } = "Probe A";
    public string Address { get; set; } = "mock://A";
}

[global::OpenTap.AllowAnyChild]
public sealed class ProfileProcedureStep : global::OpenTap.TestStep, IProcedureAuthoring
{
    public object Station { get; set; } = new EditorStation();
    public string Duplicate { get; set; } = "";

    ProcedureEditorProfile IProcedureAuthoring.EditorProfile
    {
        get
        {
            var pin = new ProcedureTableEditor("pins", "Pins", ["id"], [new("id", "ID")]);
            var route = new ProcedureTableEditor("routes", "Routes", ["id"], [new("id", "ID")],
                Duplicate == "nested" ? [pin, pin] : [pin]);
            return new(1, [new(typeof(ProfileProcedureStep).FullName!, "Bench",
                [new("Station", "Station", ProcedureFieldKind.Instrument, typeof(EditorStation).FullName!)], [])],
                [new("tables/routes.json", "Routes", Duplicate == "root" ? [route, route] : [route], [])]);
        }
    }

    public void ValidateAuthoring() { }
    public override void Run() { }
}
