using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using HardwareTest.Core.Settings;
using HardwareTest.MachinePolicy;
using OpenTap;

namespace HardwareTest.OpenTap.Host;

/// <summary>Immutable worker-side provenance for one loaded plan object and artifact snapshot.</summary>
internal sealed class PlanExecutionAdmission
{
    private readonly TestPlan? _loadedPlan;
    private long _loadedGeneration = -1;

    private PlanExecutionAdmission(string programId, string? planPath, string? planSha256,
        string? sidecarSha256, ProgramSidecar? sidecar, ProgramRequirements requirements,
        bool trustedBuiltIn, TestPlan? loadedPlan)
    {
        ProgramId = programId;
        PlanPath = planPath;
        PlanSha256 = planSha256;
        SidecarSha256 = sidecarSha256;
        Sidecar = sidecar;
        Requirements = requirements;
        TrustedBuiltIn = trustedBuiltIn;
        _loadedPlan = loadedPlan;
    }

    internal string ProgramId { get; }
    internal string? PlanPath { get; }
    internal string? PlanSha256 { get; }
    internal string? SidecarSha256 { get; }
    internal ProgramSidecar? Sidecar { get; }
    internal ProgramRequirements Requirements { get; }
    internal bool TrustedBuiltIn { get; }

    internal static PlanExecutionAdmission ForBuiltIn(string programId, ProgramRequirements requirements)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(programId);
        ArgumentNullException.ThrowIfNull(requirements);
        return new(programId, null, null, null, null, requirements, trustedBuiltIn: true, loadedPlan: null);
    }

    internal static PlanExecutionAdmission ForFile(string planPath, ReadOnlySpan<byte> planBytes,
        byte[]? sidecarBytes, ProgramSidecar? sidecar, TestPlan loadedPlan)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(planPath);
        ArgumentNullException.ThrowIfNull(loadedPlan);
        var programId = Path.GetFileNameWithoutExtension(planPath);
        var family = string.IsNullOrWhiteSpace(sidecar?.DutFamily) ? "generic" : sidecar.DutFamily.Trim();
        return new(programId, Path.GetFullPath(planPath), BenchProgramHandoff.Hash(planBytes),
            sidecarBytes is null ? null : BenchProgramHandoff.Hash(sidecarBytes), sidecar,
            ProgramRequirements.FromSidecar(sidecar, family), trustedBuiltIn: false, loadedPlan);
    }

    internal static (byte[] Plan, byte[]? Sidecar) ReadArtifactPair(string planPath)
    {
        planPath = Path.GetFullPath(planPath);
        var sidecarPath = Path.ChangeExtension(planPath, ".program.json");
        RejectLinks(planPath);
        var hadSidecar = File.Exists(sidecarPath);
        if (hadSidecar) RejectLinks(sidecarPath);
        var plan = ReadStable(planPath);
        var sidecar = hadSidecar ? ReadStable(sidecarPath) : null;
        // The optional-member decision and both stable reads belong to one pair snapshot.
        if (File.Exists(sidecarPath) != hadSidecar)
            throw new InvalidDataException("The plan/sidecar pair changed while it was being loaded.");
        if (!File.Exists(planPath)) throw new InvalidDataException("The plan changed while it was being loaded.");
        return (plan, sidecar);
    }

    private static byte[] ReadStable(string path)
    {
        var before = new FileInfo(path);
        if (!before.Exists || before.Length is < 1 or > 64 * 1024 * 1024)
            throw new InvalidDataException($"Plan artifact has an unsupported size: {Path.GetFileName(path)}.");
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read,
            bufferSize: 64 * 1024, FileOptions.SequentialScan);
        var bytes = new byte[checked((int)stream.Length)];
        stream.ReadExactly(bytes);
        if (stream.ReadByte() != -1) throw new InvalidDataException("Plan artifact grew while it was being loaded.");
        var after = new FileInfo(path);
        if (!after.Exists || before.Length != after.Length || before.LastWriteTimeUtc != after.LastWriteTimeUtc
            || after.Length != bytes.LongLength)
            throw new InvalidDataException("Plan artifact changed while it was being loaded.");
        RejectLinks(path);
        return bytes;
    }

    private static void RejectLinks(string path)
    {
        var root = Path.GetPathRoot(path)!;
        for (var current = Path.GetFullPath(path); !string.Equals(current, root,
                 OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);
             current = Path.GetDirectoryName(current)!)
        {
            var info = Directory.Exists(current) ? (FileSystemInfo)new DirectoryInfo(current) : new FileInfo(current);
            if ((info.Attributes & FileAttributes.ReparsePoint) != 0 || info.LinkTarget is not null)
                throw new InvalidDataException($"Plan artifacts and ancestors cannot be links: {current}");
        }
    }

    internal void BindGeneration(TestPlan plan, long generation)
    {
        if (_loadedGeneration >= 0 || _loadedPlan is not null && !ReferenceEquals(_loadedPlan, plan))
            throw new InvalidOperationException("Plan admission can bind only its exact loaded plan instance once.");
        _loadedGeneration = generation;
    }

    internal static bool RequiresPhysicalAdmission(AppSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        if (!settings.UseMockVisa) return true;
        return (settings.SerialEndpoints ?? []).Any(endpoint => endpoint is not null
            && !StationSerialEndpoint.IsMockAddress(endpoint.Address));
    }

    /// Plan metadata cannot suppress cleanup for real VISA or a physical serial endpoint.
    internal static bool IncludeCleanup(bool requested, AppSettings settings)
        => RequiresPhysicalAdmission(settings) || requested;

    internal FinalPlanAdmission ValidateBeforeExecution(TestPlan plan, AppSettings settings,
        DutIdentity? identity, PhysicalPolicySnapshot? policy, long planGeneration,
        long stationGeneration, string selectionDigest, bool qualificationFixture = false)
    {
        ArgumentNullException.ThrowIfNull(plan);
        ArgumentNullException.ThrowIfNull(settings);
        if (!RequiresPhysicalAdmission(settings))
            return new FinalPlanAdmission(ProgramId, "mock", planGeneration, stationGeneration, selectionDigest,
                PlanSha256, SidecarSha256, TrustedBuiltIn);

        if (_loadedPlan is not null && (!ReferenceEquals(_loadedPlan, plan) || _loadedGeneration != planGeneration))
            throw new InvalidOperationException("The loaded plan was edited or replaced after artifact approval; reload its exact approved bytes.");

        RequireIdentity(identity);
        var findings = PlanContractValidator.ValidateExecution(plan, Sidecar);
        // The separately built Worker fixture replaces every transport and proves terminal
        // state through its recording adapter. This cannot be enabled by production settings,
        // policy, CLI, or plan metadata; production always requires plan-owned shutdown order.
        if (qualificationFixture && policy?.Policy.StationMode == "mock-qualified")
        {
            findings = findings.Where(finding => finding.Code is not
                (PlanContractValidator.Codes.MissingSafeShutdown or PlanContractValidator.Codes.UnsafeShutdownOrder)).ToArray();
        }
        if (findings.Count > 0)
            throw new InvalidOperationException("Physical plan admission failed: "
                + string.Join("; ", findings.Select(finding => $"{finding.Code}: {finding.Message}")));

        string policyDigest;
        if (TrustedBuiltIn)
        {
            // Built-ins are compiled into the independently pinned Operator/Worker release. They still
            // pass identity, contract, cleanup, and interlock admission, but have no loose artifact pair.
            if (policy is null)
                throw new InvalidOperationException("Physical built-in execution requires the independently pinned machine release policy.");
            policyDigest = policy.Revalidate().Digest;
        }
        else
        {
            if (policy is null || PlanPath is null || PlanSha256 is null || SidecarSha256 is null)
                throw new InvalidOperationException("Physical external execution requires an independently provisioned machine policy and complete approved plan/sidecar pair.");
            var current = policy.Revalidate();
            _ = current.RequireProgram(ProgramId, PlanPath, PlanSha256, SidecarSha256);
            policyDigest = current.Digest;
        }

        return new FinalPlanAdmission(ProgramId, policyDigest, planGeneration, stationGeneration,
            selectionDigest, PlanSha256, SidecarSha256, TrustedBuiltIn);
    }

    private void RequireIdentity(DutIdentity? identity)
    {
        if (ProgramSessionField.DeclarationError(Requirements.SessionFields) is { } declarationError)
            throw new InvalidOperationException("Physical execution has invalid typed session-field requirements: " + declarationError);
        if (Sidecar?.RequiredFields is { } requiredFields && requiredFields.Any(raw =>
                string.IsNullOrWhiteSpace(raw) || !RequiredFieldIds.IsKnown(raw)
                && !Requirements.SessionFields.Any(field => field.Required
                    && string.Equals(field.Id, raw.Trim(), StringComparison.OrdinalIgnoreCase))))
        {
            throw new InvalidOperationException("Physical execution has an unsupported requiredFields declaration; define custom required evidence as typed sessionFields.");
        }
        if (identity is null) throw new InvalidOperationException("Physical execution requires confirmed operator and DUT evidence.");
        var missing = new List<string>();
        // Deployment baseline is mandatory for every external physical plan regardless of sidecar metadata.
        if ((!TrustedBuiltIn || Requirements.RequireSerial) && string.IsNullOrWhiteSpace(identity.Serial)) missing.Add("DUT serial");
        if (Requirements.RequirePartNumber && string.IsNullOrWhiteSpace(identity.PartNumber)) missing.Add("DUT part number");
        if (Requirements.RequireRevision && string.IsNullOrWhiteSpace(identity.Revision)) missing.Add("DUT revision");
        if ((!TrustedBuiltIn || Requirements.RequireOperator) && string.IsNullOrWhiteSpace(identity.OperatorName)) missing.Add("operator name");
        foreach (var field in Requirements.SessionFields)
        {
            if (!identity.SessionFields.TryGetValue(field.Id, out var value))
            {
                if (field.Required) missing.Add($"session field '{field.Id}'");
                continue;
            }
            var expected = field.Kind switch
            {
                ProgramSessionField.Text => JsonValueKind.String,
                ProgramSessionField.Number => JsonValueKind.Number,
                ProgramSessionField.Boolean => JsonValueKind.True,
                _ => JsonValueKind.Undefined,
            };
            var valid = field.Kind == ProgramSessionField.Boolean
                ? value.ValueKind is JsonValueKind.True or JsonValueKind.False
                : value.ValueKind == expected;
            if (!valid || field.Kind == ProgramSessionField.Text && string.IsNullOrWhiteSpace(value.GetString()))
                missing.Add($"typed session field '{field.Id}'");
        }
        if (missing.Count > 0)
            throw new InvalidOperationException("Physical execution requires confirmed " + string.Join(", ", missing) + ".");
    }

    internal static string SelectionDigest(TestPlan plan, Func<ITestStep, bool>? enabled = null)
    {
        ArgumentNullException.ThrowIfNull(plan);
        var text = string.Join("\n", OpenTapStepTree.Flatten(plan).Select(step =>
            $"{step.Id:N}:{((enabled?.Invoke(step) ?? PlanDeviceOverlay.IsEnabled(step)) ? 1 : 0)}"));
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text)));
    }
}

internal sealed record FinalPlanAdmission(string ProgramId, string PolicyDigest, long PlanGeneration,
    long StationGeneration, string SelectionDigest, string? PlanSha256, string? SidecarSha256,
    bool TrustedBuiltIn);
