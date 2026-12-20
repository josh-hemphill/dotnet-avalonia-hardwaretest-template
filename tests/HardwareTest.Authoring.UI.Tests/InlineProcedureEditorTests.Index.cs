using System.Text.Json.Nodes;
using Avalonia.Headless.XUnit;
using HardwareTest.OpenTap.Plugins.Basic;
using Xunit;

namespace HardwareTest.Authoring.UI.Tests;

public sealed partial class InlineProcedureEditorTests
{
    [AvaloniaFact]
    public void Large_procedure_index_matches_fresh_loads_through_edits_history_and_publication()
    {
        using var fixture = new AuthoringUiFixture();
        InstallLargeProcedure(fixture.WorkspaceRoot);
        var workspace = fixture.ViewModel;
        workspace.Open(fixture.WorkspaceRoot);
        var original = workspace.SelectedProgram!;
        var session = workspace.OpenProcedureEditor();
        Assert.True(session.CanEdit, session.InspectionReason);
        Assert.Equal(0, session.IndexBuildCount);
        var suites = session.Items(false, "Suite ");
        Assert.Equal(35, suites.Count);
        var criteria = session.Items(true, "limit-");
        Assert.Equal(800, criteria.Count);
        var last = criteria[^1];
        var root = session.Steps()[0];
        var lastCase = session.Items(true, "").Single(item => item.Name == "case-34");
        var route = session.Items(true, "").Single(item => item.Name == "rail/A");
        var routes = session.FindItem(route.ParentId!)!;
        var calibration = session.Items(true, "").Single(item => item.Name == "rail/A / 50");
        Assert.Equal(calibration, session.Related(lastCase).Last(item => !item.IsStep));
        Assert.Equal(suites[^1], session.Related(lastCase)[^1]);
        Assert.Contains(suites[^1], session.Related(calibration));
        var references = session.Fields(lastCase).Single(field => field.Definition.Key == "routes");
        Assert.Equal(["rail/A"], references.Choices);
        var recording = new RunDataset("recording", new()
        {
            RunId = "test",
            Samples = [new() { MetricKey = "case-34.limit-799", Unit = "V", Value = 2, RowVerdict = "Pass" }]
        });
        Assert.Contains("[0, 3] Pass", session.RecordedResults(last, recording), StringComparison.Ordinal);
        for (var i = 0; i < 10; i++)
        {
            Assert.Same(last, Assert.Single(session.Items(true, " LIMIT-799 ")));
            Assert.Same(references.Choices, session.Fields(lastCase).Single(field => field.Definition.Key == "routes").Choices);
            Assert.Contains(last, session.Related(suites[^1]));
            Assert.Contains(suites[^1], session.Related(last));
            Assert.True(session.CanMoveData(last, -1));
            Assert.False(session.CanMoveData(last, 1));
            Assert.True(session.CanDuplicateData(last));
        }
        Assert.Equal(1, session.IndexBuildCount);
        var generation = 1;

        _ = Assert.Throws<AuthoringWorkspaceException>(() => session.SetFields(root,
            new Dictionary<string, string> { ["Name"] = "Partially edited", ["Station"] = "unavailable" }));
        Assert.Equal(root.Name, session.Fields(root).Single(field => field.Definition.Key == "Name").Value);
        _ = Assert.Throws<InvalidDataException>(() => session.SetFields(last, new Dictionary<string, string> { ["low"] = "1", ["high"] = "bad" }));
        _ = Assert.Throws<InvalidDataException>(() => session.AddData(routes, new Dictionary<string, string> { ["id"] = " rail/A " }));
        _ = Assert.Throws<InvalidDataException>(() => session.DuplicateData(route, "rail/A"));
        _ = Assert.Throws<InvalidDataException>(() => session.RemoveData(route));
        session.SetFields(last, new Dictionary<string, string> { ["id"] = "renamed", ["high"] = "3" });
        Assert.False(session.HasChanges);
        CheckAgainstFreshLoad(session, generation);

        session.SetFields(last, new Dictionary<string, string> { ["high"] = "1.5" });
        CheckAgainstFreshLoad(session, ++generation);
        Assert.Contains("[0, 1.5] Fail", session.RecordedResults(last, recording), StringComparison.Ordinal);
        Assert.Equal(last.Id, Assert.Single(session.Items(true, "High 1.5")).Id);
        Assert.Contains("High 1.5", session.Describe(last), StringComparison.Ordinal);
        var newId = session.AddData(routes, new Dictionary<string, string> { ["id"] = "rail/B" });
        CheckAgainstFreshLoad(session, ++generation);
        Assert.EndsWith("/rail%2FB", newId, StringComparison.Ordinal);
        Assert.Equal(["rail/A", "rail/B"], session.Fields(lastCase).Single(field => field.Definition.Key == "routes").Choices);
        session.SetFields(lastCase, new Dictionary<string, string> { ["routes"] = "rail/B" });
        CheckAgainstFreshLoad(session, ++generation);
        Assert.DoesNotContain(lastCase.Id, session.Related(route).Select(item => item.Id));
        Assert.DoesNotContain(calibration, session.Related(lastCase));
        Assert.DoesNotContain(suites[^1], session.Related(calibration));
        Assert.Contains(lastCase.Id, session.Related(session.FindItem(newId)!).Select(item => item.Id));
        session.MoveData(session.FindItem(newId)!, -1);
        CheckAgainstFreshLoad(session, ++generation);
        Assert.Equal(newId, session.FirstChild(routes.Id)?.Id);
        var copy = session.DuplicateData(lastCase, "copy");
        CheckAgainstFreshLoad(session, ++generation);
        Assert.Equal(2, session.Items(true, "limit-799").Count);
        _ = session.RemoveData(session.FindItem(copy)!);
        CheckAgainstFreshLoad(session, ++generation);
        Assert.Null(session.FindItem(copy));

        session.SetFields(suites[^1], new Dictionary<string, string> { ["Name"] = "Updated suite" });
        CheckAgainstFreshLoad(session, ++generation);
        var added = session.AddChild(root, Assert.Single(session.AddableChildren(root)));
        CheckAgainstFreshLoad(session, ++generation);
        session.Move(session.FindItem(added)!, -1);
        CheckAgainstFreshLoad(session, ++generation);
        session.Reparent(session.FindItem(added)!, suites[0]);
        CheckAgainstFreshLoad(session, ++generation);
        _ = session.RemoveStep(session.FindItem(added)!);
        CheckAgainstFreshLoad(session, ++generation);
        Assert.Contains(session.ReviewChanges(), change => change.Contains("1.5", StringComparison.Ordinal));
        Assert.Equal(generation, session.IndexBuildCount);

        workspace.ApplyProcedureEdit(original, session.Complete());
        workspace.Undo();
        var undone = workspace.OpenProcedureEditor();
        CheckAgainstFreshLoad(undone, 1);
        Assert.Equal(criteria, undone.Items(true, "limit-"));
        Assert.Null(undone.FindItem(newId));
        workspace.Redo();
        var redone = workspace.OpenProcedureEditor();
        CheckAgainstFreshLoad(redone, 1);
        Assert.Equal(session.Items(true, ""), redone.Items(true, ""));
        Assert.True(workspace.SaveAll().Succeeded);
        workspace.Open(fixture.WorkspaceRoot);
        var saved = workspace.OpenProcedureEditor();
        CheckAgainstFreshLoad(saved, 1);
        Assert.Equal(session.Steps(), saved.Steps());
        Assert.Equal(session.Items(true, ""), saved.Items(true, ""));
        Assert.Contains("[0, 1.5] Fail", saved.RecordedResults(last, recording), StringComparison.Ordinal);
        _ = saved.RemoveData(last);
        Assert.Null(saved.RecordedResults(last, recording));

        void CheckAgainstFreshLoad(ProcedureEditorSession current, int expectedBuilds)
        {
            var fresh = new ProcedureEditorSession(current.Complete(validate: false),
                Path.Combine(fixture.WorkspaceRoot, "inline-fixture.TapPlan"), workspace.Workspace!.Manifest);
            Assert.True(fresh.CanEdit, fresh.InspectionReason);
            Assert.Equal(fresh.Steps(), current.Steps());
            Assert.Equal(fresh.Items(true, ""), current.Items(true, ""));
            foreach (var item in fresh.Steps().Concat(fresh.Items(true, "")))
            {
                Assert.Equal(item, current.FindItem(item.Id));
                Assert.Equal(fresh.FirstChild(item.Id), current.FirstChild(item.Id));
                var actual = item.IsTable ? current.NewDataFields(item) : current.Fields(item);
                var expected = item.IsTable ? fresh.NewDataFields(item) : fresh.Fields(item);
                Assert.Equal(expected.Count, actual.Count);
                for (var i = 0; i < expected.Count; i++)
                {
                    Assert.Equal(expected[i].Definition, actual[i].Definition);
                    Assert.Equal(expected[i].Value, actual[i].Value);
                    Assert.Equal(expected[i].ReadOnly, actual[i].ReadOnly);
                    Assert.Equal(expected[i].Choices, actual[i].Choices);
                }
            }
            foreach (var item in new[] { last, lastCase, route, calibration, suites[^1] })
                Assert.Equal(fresh.Related(item), current.Related(item));
            Assert.Equal(fresh.RecordedResults(last, recording), current.RecordedResults(last, recording));
            Assert.Equal(expectedBuilds, current.IndexBuildCount);
        }
    }

    [AvaloniaFact]
    public void Describe_uses_current_data_until_the_row_is_removed()
    {
        using var fixture = new AuthoringUiFixture();
        InstallFixture(fixture.WorkspaceRoot);
        fixture.ViewModel.Open(fixture.WorkspaceRoot);
        var session = fixture.ViewModel.OpenProcedureEditor();
        var row = Assert.Single(session.Items(true, "rail-logic"));

        session.SetFields(row, new Dictionary<string, string> { ["nominal"] = "2" });
        Assert.Equal("Nominal 2", session.Describe(row));
        _ = session.RemoveData(row);
        Assert.Null(session.FindItem(row.Id));
        Assert.Equal(row.Detail, session.Describe(row));
        _ = Assert.Throws<InvalidDataException>(() => session.Fields(row));
    }

    [AvaloniaFact]
    public void Duplicate_source_rows_are_addressable_and_duplicate_inserts_still_fail()
    {
        using var fixture = new AuthoringUiFixture();
        InstallFixture(fixture.WorkspaceRoot);
        File.WriteAllText(Path.Combine(fixture.WorkspaceRoot, "tables", "routes.json"),
            """{"routes":[{"id":"same","nominal":1},{"id":"same","nominal":2}]}""");
        fixture.ViewModel.Open(fixture.WorkspaceRoot);
        var session = fixture.ViewModel.OpenProcedureEditor();
        var duplicates = session.Items(true, "same");
        Assert.Equal(2, duplicates.Count);
        Assert.EndsWith("/#duplicate/1", duplicates[1].Id, StringComparison.Ordinal);
        Assert.Equal("1", Assert.Single(session.Fields(duplicates[0])).Value);
        Assert.Equal("2", Assert.Single(session.Fields(duplicates[1])).Value);
        var error = Assert.Throws<InvalidDataException>(() => session.DuplicateData(duplicates[1], "same"));
        Assert.Contains("already contains", error.Message, StringComparison.Ordinal);
        Assert.False(session.HasChanges);
        Assert.Equal(1, session.IndexBuildCount);
    }

    private static void InstallLargeProcedure(string workspace)
    {
        InstallFixture(workspace);
        var root = new IndexedProcedureStep { Name = "Procedure" };
        var plan = new global::OpenTap.TestPlan();
        var cases = new JsonArray();
        var next = 0;
        for (var i = 0; i < 35; i++)
        {
            var id = $"case-{i}";
            root.ChildTestSteps.Add(new IndexedSuiteStep { Name = $"Suite {i}", CaseId = id });
            var criteria = new JsonArray();
            for (var j = 0; j < 23 && next < 800; j++, next++)
                criteria.Add(new JsonObject { ["id"] = $"limit-{next}", ["low"] = 0, ["high"] = 3, ["unit"] = "V" });
            cases.Add(new JsonObject { ["id"] = id, ["routes"] = new JsonArray("rail/A"), ["criteria"] = criteria });
        }
        plan.ChildTestSteps.Add(root);
        plan.Save(Path.Combine(workspace, "inline-fixture.TapPlan"));
        var data = new JsonObject
        {
            ["routes"] = new JsonArray(new JsonObject { ["id"] = "rail/A" }),
            ["calibrations"] = new JsonArray(new JsonObject { ["route"] = "rail/A", ["ohms"] = 50 }),
            ["cases"] = cases
        };
        File.WriteAllText(Path.Combine(workspace, "tables", "routes.json"), data.ToJsonString());
    }
}

[global::OpenTap.AllowAnyChild]
public sealed class IndexedProcedureStep : global::OpenTap.TestStep, IProcedureAuthoring
{
    ProcedureEditorProfile IProcedureAuthoring.EditorProfile => new(1,
        [
            new(typeof(IndexedProcedureStep).FullName!, "Procedure",
                [new("Station", "Station", ProcedureFieldKind.Instrument, "test-station", Optional: true)], [typeof(IndexedSuiteStep).FullName!]),
            new(typeof(IndexedSuiteStep).FullName!, "Suite", [new("CaseId", "Case", ReferenceTable: "cases"),
                new("PrerequisiteIds", "Requirements", ProcedureFieldKind.TextList, "sections", Optional: true)],
                [typeof(IndexedSuiteStep).FullName!], true)
        ],
        [new("tables/routes.json", "Configuration",
            [
                new("routes", "Routes", ["id"], [new("id", "Route ID")]),
                new("calibrations", "Corrections", ["route", "ohms"],
                    [new("route", "Route", ReferenceTable: "routes"), new("ohms", "Ohms", ProcedureFieldKind.Number)]),
                new("cases", "Cases", ["id"], [new("id", "Case ID"), new("routes", "Routes", ProcedureFieldKind.TextList, "routes")],
                    [new("criteria", "Criteria", ["id"], [new("id", "Criterion ID"), new("low", "Low", ProcedureFieldKind.Number),
                        new("high", "High", ProcedureFieldKind.Number), new("unit", "Unit")])])
            ], [])]);

    public void ValidateAuthoring() { }
    public override void Run() { }
}

[global::OpenTap.AllowAnyChild]
public sealed class IndexedSuiteStep : global::OpenTap.TestStep
{
    public string CaseId { get; set; } = "";
    public string PrerequisiteIds { get; set; } = "";
    public override void Run() { }
}
