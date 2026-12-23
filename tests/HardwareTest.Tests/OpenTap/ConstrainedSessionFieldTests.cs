using System.Globalization;
using System.Text.Json;
using HardwareTest.Core.Runs;
using HardwareTest.Core.Settings;
using HardwareTest.OpenTap.Host;
using HardwareTest.Tests.Fixtures;
using OpenTap;
using Xunit;

namespace HardwareTest.Tests.OpenTap;

[Collection("OpenTapSerial")]
public sealed class ConstrainedSessionFieldTests
{
    private static readonly ProgramSessionField Frequency = new("f_ref", "Reference frequency", ProgramSessionField.Integer, true)
    {
        Minimum = 50,
        Maximum = 500,
        Unit = "Hz",
        Hint = "Check the DUT label.",
    };

    private static readonly ProgramSessionField WorkOrder = new("order", "Work order", ProgramSessionField.Text, true)
    {
        Pattern = "WO-[0-9]{5}|REWORK",
    };

    private static readonly ProgramSessionField Variant = new("variant", "Variant", ProgramSessionField.Text)
    {
        Choices = ["Standard", "Extended"],
    };

    [Fact]
    public void Invariant_inputs_apply_before_confirmation_and_freeze_as_typed_scalars()
    {
        var previous = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("fr-FR");
            var requirements = new ProgramRequirements
            {
                SessionFields = [Frequency, WorkOrder, Variant, new("trim", "Trim", "number") { Minimum = -1.5m, Maximum = 1.5m }],
            };
            var session = new OperatorSession();
            var inputs = new Dictionary<string, string> { ["f_ref"] = "50", ["order"] = "WO-00042", ["variant"] = " ", ["trim"] = "1.5" };
            foreach (var (id, bad) in new[] { ("f_ref", "49"), ("f_ref", "501"), ("f_ref", "100.5"), ("f_ref", "1e2"),
                ("f_ref", ""), ("order", "XWO-00042"), ("order", "REWORK-X"), ("variant", "extended"),
                ("variant", "Other"), ("trim", "1,5"), ("trim", "1.51"), ("trim", "1.50000000000000000000000000001"), ("trim", "NaN") })
            {
                var attempted = new Dictionary<string, string>(inputs) { [id] = bad };
                Assert.False(session.TryConfirm(requirements, "DUT-42", null, null, "Kim", "board", attempted, out _, out var invalid));
                Assert.Equal(id, invalid);
                Assert.False(session.CanRun);
                Assert.Empty(session.SessionFields);
            }

            foreach (var valid in new[] { 50, 500 })
            {
                inputs["f_ref"] = valid.ToString(CultureInfo.InvariantCulture);
                Assert.True(session.TryConfirm(requirements, "DUT-42", null, null, "Kim", "board", inputs, out var error, out _), error);
                var frozen = session.ToDutIdentity().SessionFields;
                Assert.Equal(valid, frozen["f_ref"].GetInt32());
                Assert.Equal("WO-00042", frozen["order"].GetString());
                Assert.False(frozen.ContainsKey("variant"));
                Assert.Equal(1.5m, frozen["trim"].GetDecimal());
            }

            var encoded = JsonSerializer.Serialize(new ProgramSidecar { SessionFields = [.. requirements.SessionFields] },
                ProgramCatalogJsonContext.Default.ProgramSidecar);
            var reloaded = JsonSerializer.Deserialize(encoded, ProgramCatalogJsonContext.Default.ProgramSidecar)!;
            session.ApplyProgramRequirements(ProgramRequirements.FromSidecar(reloaded, "board"));
            Assert.True(session.HasConfirmedSessionFields);
            reloaded.SessionFields![2] = Variant with { Choices = ["Standard", "Other"] };
            session.ApplyProgramRequirements(ProgramRequirements.FromSidecar(reloaded, "board"));
            Assert.False(session.CanRun);
        }
        finally { CultureInfo.CurrentCulture = previous; }
    }

    [Fact]
    public void Incompatible_constraints_and_unusable_patterns_are_rejected_at_declaration()
    {
        foreach (var invalid in new[]
        {
            Frequency with { Minimum = 501 }, Frequency with { Maximum = 75.5m }, Frequency with { Pattern = "x" },
            Frequency with { Choices = ["42"] }, Frequency with { Hint = new string('a', 241) },
            Frequency with { Unit = "Hz\n" }, Variant with { Choices = [] }, Variant with { Choices = ["A", "A"] },
            Variant with { Choices = [" A"] }, Variant with { Pattern = ".+" }, Variant with { Choices = null, Minimum = 0 },
            WorkOrder with { Pattern = "(a)\\1" }, WorkOrder with { Pattern = "(?=A)" }, WorkOrder with { Pattern = "(" },
            WorkOrder with { Pattern = "a{1000000}" }, WorkOrder with { Pattern = new string('a', 257) },
            new("flag", "Flag", "boolean") { Unit = "m" },
        })
        {
            Assert.NotNull(ProgramSessionField.DeclarationError([invalid]));
        }

        Assert.NotNull(ProgramSessionField.DeclarationError([Frequency, Frequency with { Id = "F_REF" }]));
        var bounded = WorkOrder with { Pattern = "(a+)+" };
        Assert.Null(ProgramSessionField.DeclarationError([bounded]));
        Assert.False(bounded.TryParse(new string('a', 1023) + "!", out _, out _));
        Assert.False(bounded.TryParse(new string('a', 1025), out _, out _));
    }

    [Theory]
    [InlineData("""{"version":3,"fields":[]}""")]
    [InlineData("""{"version":2,"fields":[{"id":"x","label":"X","kind":"integer","minimum":1e-999}]}""")]
    [InlineData("""{"version":2,"fields":[{"id":"x","label":"X","kind":"number","minimum":1e500}]}""")]
    [InlineData("""{"version":2,"fields":[{"id":"x","label":"X","kind":"string","pattern":"(?=A)"}]}""")]
    [InlineData("""{"version":2,"fields":[{"id":"x","label":"X","kind":"string","pattern":"A","pattern":"B"}]}""")]
    [InlineData("""{"version":2,"fields":[{"id":"x","label":"X","kind":"number","minimum":9,"maximum":2}]}""")]
    [InlineData("""{"version":2,"fields":[{"id":"x","label":"X","kind":"number","minimun":9}]}""")]
    [InlineData("""[{"id":"x","label":"X","kind":"number","minimum":9}]""")]
    [InlineData("""[{"id":"x","label":"X","kind":"integer"}]""")]
    public async Task Invalid_declarations_block_catalog_plan_checks_and_direct_load(string fields)
    {
        using var temp = new TempDataDirectory();
        var path = Path.Combine(temp.Path, "invalid-fields.TapPlan");
        SampleProgramFactory.Create().Save(path);
        File.WriteAllText(Path.ChangeExtension(path, ".program.json"), "{\"sessionFields\":" + fields + "}");
        var entry = ProgramCatalog.FromFile(path);
        Assert.NotNull(entry.SessionFieldDeclarationError ?? entry.ReferenceDeclarationError);
        var report = PlanContractValidator.ValidateFile(path, new PlanContractOptions { EnablePhysicalExecution = false });
        Assert.Contains(report.Findings, item => item.Severity == PlanContractSeverity.Error
            && item.Code is PlanContractValidator.Codes.SidecarRequiredFields or PlanContractValidator.Codes.SidecarInvalid);
        var session = new OpenTapSession(new AppSettings { UseMockVisa = true, DataDirectory = temp.Path });
        var error = await Record.ExceptionAsync(() => session.LoadPlanAsync(path));
        Assert.True(error is JsonException or InvalidDataException or InvalidOperationException, error?.ToString());
        Assert.Null(session.LoadedPlanPath);
    }

    [Fact]
    public async Task Direct_launch_rechecks_frozen_values_before_any_mock_resource_opens()
    {
        using var temp = new TempDataDirectory();
        var path = Path.Combine(temp.Path, "direct-fields.TapPlan");
        var plan = new TestPlan();
        plan.ChildTestSteps.Add(new PlanDeviceAdmissionTests.ReentrantStep());
        plan.Save(path);
        File.WriteAllText(Path.ChangeExtension(path, ".program.json"), JsonSerializer.Serialize(
            new ProgramSidecar { SessionFields = [Frequency, WorkOrder, Variant] }, ProgramCatalogJsonContext.Default.ProgramSidecar));

        var tracked = new PlanDeviceAdmissionTests.ReadOnlyResourceStep();
        var session = new OpenTapSession(new AppSettings { UseMockVisa = true, DataDirectory = temp.Path },
            null, null, null, false, null, null, bindFixtureDevices: loaded => loaded.ChildTestSteps.Add(tracked));
        await session.LoadPlanAsync(path);
        var station = new StationProfile(new Dictionary<string, string>());
        async Task Apply(object frequency, string order = "WO-00042", string variant = "Standard")
        {
            using var data = JsonDocument.Parse(JsonSerializer.Serialize(new { f_ref = frequency, order, variant }));
            await session.ApplyStationAndDutAsync(station, new DutIdentity("DUT-42")
            {
                SessionFields = data.RootElement.EnumerateObject().ToDictionary(item => item.Name, item => item.Value),
            });
        }
        _ = await Assert.ThrowsAsync<InvalidOperationException>(() => session.RunAsync());
        foreach (var bad in new object[] { 49, 501, 100.5, "100", true })
        {
            await Apply(bad);
            var error = await Assert.ThrowsAsync<InvalidOperationException>(() => session.RunAsync());
            Assert.Contains("f_ref", error.Message);
        }
        await Apply(100, order: "WO-4");
        _ = await Assert.ThrowsAsync<InvalidOperationException>(() => session.RunSelectionAsync(session.StepTree[^1].Path));
        await Apply(100, variant: "Unknown");
        _ = await Assert.ThrowsAsync<InvalidOperationException>(() => session.RunAsync());
        Assert.Empty(tracked.Resource.OpenedAddresses);
        await Apply(100);
        Assert.Equal(RunResult.Passed, (await session.RunAsync()).Result);
        _ = Assert.Single(tracked.Resource.OpenedAddresses);
        await session.LoadPlanAsync(path);
        _ = await Assert.ThrowsAsync<InvalidOperationException>(() => session.RunAsync());
        _ = Assert.Single(tracked.Resource.OpenedAddresses);
    }

    [Fact]
    public void V2_constrained_strings_fail_the_old_array_contract_while_basic_fields_still_round_trip()
    {
        static string Write(ProgramSessionField field)
        {
            return JsonSerializer.Serialize(
                new ProgramSidecar { SessionFields = [field] }, ProgramCatalogJsonContext.Default.ProgramSidecar);
        }

        var basic = Write(WorkOrder with { Pattern = null });
        Assert.Equal("order", Assert.Single(JsonSerializer.Deserialize<LegacySidecar>(basic)!.sessionFields).Id);
        var extended = Write(WorkOrder);
        _ = Assert.Throws<JsonException>(() => JsonSerializer.Deserialize<LegacySidecar>(extended));
        Assert.Equal(WorkOrder, Assert.Single(JsonSerializer.Deserialize(extended, ProgramCatalogJsonContext.Default.ProgramSidecar)!.SessionFields!));
    }

    private sealed record LegacySidecar(LegacyField[] sessionFields);
    private sealed record LegacyField([property: System.Text.Json.Serialization.JsonPropertyName("id")] string Id);
}
