using System.Text.Json;
using HardwareTest.OpenTap.Host;
using HardwareTest.Tests.Fixtures;
using OpenTap;
using Xunit;

namespace HardwareTest.Tests.OpenTap;

[Collection("OpenTapSerial")]
public sealed class ProgramExecutionAdmissionTests
{
    [Fact]
    public void Deployment_approval_requires_the_exact_manifest_pair()
    {
        using var root = new TempDataDirectory();
        var directory = Directory.CreateDirectory(Path.Combine(root.Path, "app", "Programs", "approved")).FullName;
        var planPath = Path.Combine(directory, "approved.TapPlan");
        var sidecarPath = Path.ChangeExtension(planPath, ".program.json");
        File.WriteAllText(planPath, "<TestPlan />");
        File.WriteAllText(sidecarPath, "{}");
        var planHash = BenchProgramHandoff.Hash(File.ReadAllBytes(planPath));
        var sidecarHash = BenchProgramHandoff.Hash(File.ReadAllBytes(sidecarPath));

        var missing = Assert.Throws<InvalidOperationException>(() => ProgramDeploymentApproval.Require(
            planPath, planHash, sidecarPath, sidecarHash, root.Path));
        Assert.StartsWith("PROGRAM_APPROVAL_REQUIRED:", missing.Message, StringComparison.Ordinal);

        WriteStationReceipt(root.Path, "approved", planHash, sidecarHash);
        var approval = ProgramDeploymentApproval.Require(planPath, planHash, sidecarPath, sidecarHash, root.Path);
        approval.Revalidate();

        WriteStationReceipt(root.Path, "approved", planHash, new string('0', 64));
        var changed = Assert.Throws<InvalidOperationException>(approval.Revalidate);
        Assert.Contains("do not match", changed.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Physical_admission_enforces_contract_identity_and_cleanup()
    {
        using var root = new TempDataDirectory();
        var plan = SampleProgramFactory.Create();
        var sidecar = new ProgramSidecar
        {
            RequiredFields = [],
            RequireSerial = false,
            RequireOperator = false,
            SelectionIncludesCleanup = false,
        };
        var approval = SaveApproved(root.Path, "physical", plan, sidecar);
        var requirements = ProgramCatalog.BuildRequirements(sidecar, "generic");
        var admission = new ProgramExecutionAdmission(plan, sidecar, requirements, approval);

        Assert.True(requirements.RequireSerial);
        Assert.True(requirements.RequireOperator);
        var missingOperator = Assert.Throws<InvalidOperationException>(() => admission.RequireBeforeRun(
            plan,
            new DutIdentity("DUT-06"),
            requestedCleanup: false,
            requireDeploymentApproval: true));
        Assert.StartsWith("PLAN_EXECUTION_IDENTITY:", missingOperator.Message, StringComparison.Ordinal);

        var identity = new DutIdentity("DUT-06") { OperatorName = "operator-06" };
        Assert.True(admission.RequireBeforeRun(
            plan,
            identity,
            requestedCleanup: false,
            requireDeploymentApproval: true));
        var shutdown = OpenTapStepTree.Flatten(plan).Single(OpenTapStepKinds.IsSafeShutdown);
        shutdown.Enabled = false;
        var disabled = Assert.Throws<InvalidOperationException>(() => admission.RequireImmediatelyBeforeExecute(
            plan,
            requireDeploymentApproval: true));
        Assert.Contains("enabled Safe Shutdown", disabled.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Physical_admission_ignores_sidecar_cleanup_opt_out()
    {
        using var root = new TempDataDirectory();
        var plan = PlanShapeFixtures.CreateNoSafeShutdown();
        var sidecar = new ProgramSidecar { SelectionIncludesCleanup = false };
        var approval = SaveApproved(root.Path, "unsafe", plan, sidecar);
        var admission = new ProgramExecutionAdmission(
            plan,
            sidecar,
            ProgramCatalog.BuildRequirements(sidecar, "generic"),
            approval);

        var error = Assert.Throws<InvalidOperationException>(() => admission.RequireBeforeRun(
            plan,
            new DutIdentity("DUT-06") { OperatorName = "operator-06" },
            requestedCleanup: false,
            requireDeploymentApproval: true));
        Assert.Contains(PlanContractValidator.Codes.MissingSafeShutdown, error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Mock_loaded_plan_must_be_reloaded_before_physical_execution()
    {
        var plan = SampleProgramFactory.Create();
        var admission = new ProgramExecutionAdmission(
            loadedPlan: plan,
            sidecar: null,
            requirements: ProgramRequirements.Sample,
            deploymentApproval: null);

        Assert.False(admission.RequireBeforeRun(
            plan,
            identity: null,
            requestedCleanup: false,
            requireDeploymentApproval: false));
        var switched = Assert.Throws<InvalidOperationException>(() => admission.RequireBeforeRun(
            plan,
            new DutIdentity("DUT-06") { OperatorName = "operator-06" },
            requestedCleanup: true,
            requireDeploymentApproval: true));
        Assert.StartsWith("PROGRAM_APPROVAL_REQUIRED:", switched.Message, StringComparison.Ordinal);
    }

    private static ProgramDeploymentApproval SaveApproved(
        string root,
        string id,
        TestPlan plan,
        ProgramSidecar sidecar)
    {
        var directory = Directory.CreateDirectory(Path.Combine(root, "app", "Programs", id)).FullName;
        var planPath = Path.Combine(directory, id + ".TapPlan");
        var sidecarPath = Path.ChangeExtension(planPath, ".program.json");
        plan.Save(planPath);
        File.WriteAllText(sidecarPath, JsonSerializer.Serialize(sidecar, ProgramCatalogJsonContext.Default.ProgramSidecar));
        var planHash = BenchProgramHandoff.Hash(File.ReadAllBytes(planPath));
        var sidecarHash = BenchProgramHandoff.Hash(File.ReadAllBytes(sidecarPath));
        WriteStationReceipt(root, id, planHash, sidecarHash);
        return ProgramDeploymentApproval.Require(planPath, planHash, sidecarPath, sidecarHash, root);
    }

    private static void WriteStationReceipt(string root, string id, string planHash, string sidecarHash)
    {
        var plan = $"app/Programs/{id}/{id}.TapPlan";
        var sidecar = $"app/Programs/{id}/{id}.program.json";
        File.WriteAllText(
            Path.Combine(root, "station-receipt.json"),
            JsonSerializer.Serialize(new
            {
                schemaVersion = 1,
                plan,
                files = new[]
                {
                    new { path = plan, sha256 = planHash },
                    new { path = sidecar, sha256 = sidecarHash },
                },
            }));
    }
}
