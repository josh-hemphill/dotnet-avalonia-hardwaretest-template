using System.Text.Json;
using OpenTap;

namespace HardwareTest.OpenTap.Host;

/// Final Worker-owned policy for an external plan loaded from exact approved bytes.
internal sealed class ProgramExecutionAdmission
{
    private readonly TestPlan _loadedPlan;
    private readonly ProgramSidecar? _sidecar;
    private readonly ProgramRequirements _requirements;
    private readonly ProgramDeploymentApproval? _deploymentApproval;

    internal ProgramExecutionAdmission(
        TestPlan loadedPlan,
        ProgramSidecar? sidecar,
        ProgramRequirements requirements,
        ProgramDeploymentApproval? deploymentApproval)
    {
        _loadedPlan = loadedPlan;
        _sidecar = sidecar;
        _requirements = requirements;
        _deploymentApproval = deploymentApproval;
    }

    internal static ProgramExecutionAdmission Create(
        TestPlan loadedPlan,
        string planPath,
        ReadOnlySpan<byte> planBytes,
        string sidecarPath,
        byte[]? sidecarBytes,
        ProgramSidecar? sidecar,
        bool requireDeploymentApproval)
    {
        var planSha256 = BenchProgramHandoff.Hash(planBytes);
        var sidecarSha256 = sidecarBytes is null ? null : BenchProgramHandoff.Hash(sidecarBytes);
        ProgramDeploymentApproval? approval = null;
        if (requireDeploymentApproval)
        {
            if (sidecar is null || sidecarSha256 is null)
            {
                throw new InvalidOperationException(
                    "PROGRAM_APPROVAL_REQUIRED: Physical execution requires the approved plan and sidecar pair. Redeploy the station payload.");
            }

            approval = ProgramDeploymentApproval.Require(planPath, planSha256, sidecarPath, sidecarSha256);
        }

        var family = string.IsNullOrWhiteSpace(sidecar?.DutFamily) ? "generic" : sidecar.DutFamily.Trim();
        return new ProgramExecutionAdmission(
            loadedPlan,
            sidecar,
            ProgramCatalog.BuildRequirements(sidecar, family),
            approval);
    }

    /// Returns the cleanup policy after applying the deployment-owned physical boundary.
    internal bool RequireBeforeRun(
        TestPlan plan,
        DutIdentity? identity,
        bool requestedCleanup,
        bool requireDeploymentApproval)
    {
        RequireLoadedPlan(plan);
        if (!requireDeploymentApproval)
        {
            return requestedCleanup;
        }

        if (_deploymentApproval is null)
        {
            throw new InvalidOperationException(
                "PROGRAM_APPROVAL_REQUIRED: Reload the deployed program after switching the Worker to physical mode.");
        }

        _deploymentApproval.Revalidate();
        RequireIdentity(identity);
        var errors = PlanContractValidator.ValidateLoadedPlan(plan, _sidecar, includeCleanup: true)
            .Where(finding => finding.Severity == PlanContractSeverity.Error)
            .ToArray();
        if (errors.Length > 0)
        {
            throw new InvalidOperationException(
                "PLAN_EXECUTION_CONTRACT: " + string.Join("; ", errors.Select(error => $"{error.Code}: {error.Message}")));
        }

        // The client request and sidecar may only relax cleanup in mock/development mode.
        return true;
    }

    /// Rechecks the enabled execution shape after Run Selected masking and immediately before the sink.
    internal void RequireImmediatelyBeforeExecute(TestPlan plan, bool requireDeploymentApproval)
    {
        RequireLoadedPlan(plan);
        if (!requireDeploymentApproval)
        {
            return;
        }

        if (_deploymentApproval is null)
        {
            throw new InvalidOperationException(
                "PROGRAM_APPROVAL_REQUIRED: The final physical execution shape has no deployment approval.");
        }

        _deploymentApproval.Revalidate();
        if (!OpenTapStepTree.Flatten(plan)
                .Any(step => OpenTapStepKinds.IsSafeShutdown(step) && PlanDeviceOverlay.IsEnabled(step)))
        {
            throw new InvalidOperationException(
                "PLAN_EXECUTION_CONTRACT: Physical execution requires an enabled Safe Shutdown step in the final execution shape.");
        }
    }

    private void RequireIdentity(DutIdentity? identity)
    {
        if (identity is null
            || (_requirements.RequireSerial && string.IsNullOrWhiteSpace(identity.Serial))
            || (_requirements.RequirePartNumber && string.IsNullOrWhiteSpace(identity.PartNumber))
            || (_requirements.RequireRevision && string.IsNullOrWhiteSpace(identity.Revision))
            || (_requirements.RequireOperator && string.IsNullOrWhiteSpace(identity.OperatorName)))
        {
            throw new InvalidOperationException(
                "PLAN_EXECUTION_IDENTITY: Physical execution requires the deployment-mandated DUT and operator identity fields.");
        }

        foreach (var field in _requirements.SessionFields.Where(field => field.Required))
        {
            if (!identity.SessionFields.TryGetValue(field.Id, out var value) || Missing(value))
            {
                throw new InvalidOperationException(
                    $"PLAN_EXECUTION_IDENTITY: Physical execution requires session field '{field.Id}'.");
            }
        }
    }

    private void RequireLoadedPlan(TestPlan plan)
    {
        if (!ReferenceEquals(plan, _loadedPlan))
        {
            throw new InvalidOperationException("PLAN_EXECUTION_CONTRACT: The execution plan differs from the admitted loaded plan.");
        }
    }

    private static bool Missing(JsonElement value)
        => value.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null
           || value.ValueKind == JsonValueKind.String && string.IsNullOrWhiteSpace(value.GetString());
}
