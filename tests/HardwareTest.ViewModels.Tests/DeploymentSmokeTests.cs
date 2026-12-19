using System.Text.Json;
using HardwareTest.Deployment;
using HardwareTest.Features.RunTest;
using HardwareTest.OpenTap.Host;
using Xunit;

namespace HardwareTest.ViewModels.Tests;

public sealed class DeploymentSmokeTests : IDisposable
{
    private const string Id = "smoke-fixture-06";
    private readonly DirectoryInfo _app = Directory.CreateTempSubdirectory("smoke-app-");
    private string Programs => Path.Combine(_app.FullName, "Programs");

    [Fact]
    public void Nested_health_resolves_by_id_and_keeps_deployment_identity_baseline()
    {
        var plan = WriteProgram("""{"programKind":"stationHealth","requireOperator":false,"requireSerial":false}""");
        var program = DeploymentSmokeCommand.ResolveInstalledProgram(_app.FullName, plan);
        Assert.Equal(Id, program.Id);
        Assert.True(program.Requirements.RequireOperator);
        Assert.True(program.Requirements.RequireSerial);
        var identity = DeploymentSmokeCommand.ConfirmSmokeSession(program, new StationSmoke { DutSerial = "HEALTH-06" });
        Assert.Equal("HEALTH-06", identity.Serial);
        Assert.Equal("Deployment smoke test", identity.OperatorName);
    }

    [Theory]
    [InlineData("""{"requirePartNumber":true,"requireRevision":true,"requireOperator":true}""")]
    [InlineData("""{"requiredFields":["serial","partNumber","revision","operator"]}""")]
    public void Smoke_uses_operator_confirmation_for_built_in_and_custom_requirements(string fields)
    {
        var plan = WriteProgram(fields[..^1] + """
            ,"dutFamily":"assembly","sessionFields":[{"id":"lot","label":"Lot","kind":"number","required":true}]}
            """);
        var program = DeploymentSmokeCommand.ResolveInstalledProgram(_app.FullName, plan);
        var smoke = JsonSerializer.Deserialize("""
            {"dutSerial":" S1 ","dutPartNumber":" P1 ","dutRevision":" B ","sessionFields":{"lot":"42"}}
            """, StationDeploymentJson.Default.StationSmoke)!;
        var identity = DeploymentSmokeCommand.ConfirmSmokeSession(program, smoke);
        Assert.Equal("S1", identity.Serial);
        Assert.Equal("P1", identity.PartNumber);
        Assert.Equal("B", identity.Revision);
        Assert.Equal("assembly", identity.Family);
        Assert.Equal(42, identity.SessionFields["lot"].GetDecimal());

        foreach (var invalid in new[]
        {
            smoke with { DutSerial = "" },
            smoke with { DutPartNumber = null },
            smoke with { DutRevision = " " },
            smoke with { SessionFields = [] },
            smoke with { SessionFields = new() { ["lot"] = "abc" } },
        })
        {
            var session = new OperatorSession();
            Assert.False(session.TryConfirm(program.Requirements, invalid.DutSerial, invalid.DutPartNumber,
                invalid.DutRevision, "Test", program.DutFamily, invalid.SessionFields, out var expected, out _));
            var error = Assert.Throws<InvalidDataException>(() => DeploymentSmokeCommand.ConfirmSmokeSession(program, invalid));
            Assert.Equal(expected, error.Message);
        }
    }

    [Fact]
    public void Required_scanner_values_use_the_same_suffix_handling_as_operator()
    {
        var plan = WriteProgram("""{"requiredFields":["serial","partNumber","revision"]}""");
        var program = DeploymentSmokeCommand.ResolveInstalledProgram(_app.FullName, plan);
        var smoke = JsonSerializer.Deserialize("""
            {"dutSerial":"S06\u0000\r\n","dutPartNumber":"P06\u0000","dutRevision":"B\u0000"}
            """, StationDeploymentJson.Default.StationSmoke)!;
        var dut = DeploymentSmokeCommand.ConfirmSmokeSession(program, smoke);
        Assert.Equal(OperatorSessionPanelViewModel.NormalizeScan(smoke.DutSerial), dut.Serial);
        Assert.Equal(OperatorSessionPanelViewModel.NormalizeScan(smoke.DutPartNumber!), dut.PartNumber);
        Assert.Equal(OperatorSessionPanelViewModel.NormalizeScan(smoke.DutRevision!), dut.Revision);
        Assert.Empty(OperatorSessionPanelViewModel.NormalizeScan("\0"));
        _ = Assert.Throws<InvalidDataException>(() => DeploymentSmokeCommand.ConfirmSmokeSession(program, smoke with { DutSerial = "\0" }));
        _ = Assert.Throws<InvalidDataException>(() => DeploymentSmokeCommand.ConfirmSmokeSession(program, smoke with { DutPartNumber = "\0" }));
        _ = Assert.Throws<InvalidDataException>(() => DeploymentSmokeCommand.ConfirmSmokeSession(program, smoke with { DutRevision = "\0" }));
    }

    [Fact]
    public void A_path_is_insufficient_when_the_catalog_entry_is_missing_shadowed_or_stale()
    {
        var plan = WriteProgram("{}");
        var loose = Path.Combine(Programs, Id + ".TapPlan");
        File.Copy(plan, loose);
        _ = Assert.Throws<InvalidDataException>(() => DeploymentSmokeCommand.ResolveInstalledProgram(_app.FullName, plan));
        File.Delete(loose);
        File.AppendAllText(plan, " ");
        _ = Assert.Throws<InvalidOperationException>(() => DeploymentSmokeCommand.ResolveInstalledProgram(_app.FullName, plan));
        File.Delete(Path.Combine(Path.GetDirectoryName(plan)!, BenchProgramHandoff.ReceiptFileName));
        _ = Assert.Throws<InvalidDataException>(() => DeploymentSmokeCommand.ResolveInstalledProgram(_app.FullName, plan));
        File.Copy(plan, loose);
        _ = Assert.Throws<InvalidDataException>(() => DeploymentSmokeCommand.ResolveInstalledProgram(_app.FullName, plan));
        File.WriteAllText(Path.ChangeExtension(loose, ".program.json"), "{}");
        Assert.Equal(loose, DeploymentSmokeCommand.ResolveInstalledProgram(_app.FullName, loose).Path);
    }

    [Fact]
    public void Factory_ids_and_unreadable_sidecars_cannot_fall_back_to_defaults()
    {
        var plan = WriteProgram("invalid");
        _ = Assert.Throws<InvalidDataException>(() => DeploymentSmokeCommand.ResolveInstalledProgram(_app.FullName, plan));
        var builtIn = Path.Combine(Programs, "sample.TapPlan");
        File.Copy(plan, builtIn);
        _ = Assert.Throws<InvalidOperationException>(() => DeploymentSmokeCommand.ResolveInstalledProgram(_app.FullName, builtIn));
    }

    private string WriteProgram(string sidecar)
    {
        var folder = Directory.CreateDirectory(Path.Combine(Programs, Id, "nested")).FullName;
        var plan = Path.Combine(folder, Id + ".TapPlan");
        var settings = Path.ChangeExtension(plan, ".program.json");
        File.WriteAllText(plan, "<TestPlan/>");
        File.WriteAllText(settings, sidecar);
        var receipt = new BenchProgramReceipt
        {
            PlanId = Id,
            ExportId = "smoke-test",
            ExportedAt = DateTimeOffset.UtcNow,
            PlanSha256 = BenchProgramHandoff.Hash(File.ReadAllBytes(plan)),
            SidecarSha256 = BenchProgramHandoff.Hash(File.ReadAllBytes(settings)),
        };
        File.WriteAllText(Path.Combine(folder, BenchProgramHandoff.ReceiptFileName),
            JsonSerializer.Serialize(receipt, BenchHandoffJsonContext.Default.BenchProgramReceipt));
        return plan;
    }

    public void Dispose() => _app.Delete(recursive: true);
}
