using System.Text.Json;
using HardwareTest.Core.Settings;
using HardwareTest.MachinePolicy;
using HardwareTest.OpenTap.Host;
using HardwareTest.OpenTap.Host.Worker;
using HardwareTest.OpenTap.Plugins.Basic;
using HardwareTest.Tests.Fixtures;
using OpenTap;
using Xunit;

namespace HardwareTest.Tests.OpenTap;

[Collection("OpenTapSerial")]
public sealed class ProgramExecutionAdmissionTests
{
    [Fact]
    public void Production_policy_resolution_never_accepts_a_temp_root_fixture()
    {
        using var root = new TempDataDirectory();
        var planPath = Path.Combine(root.Path, "approved.TapPlan");
        var sidecarPath = Path.ChangeExtension(planPath, ".program.json");
        SampleProgramFactory.Create().Save(planPath); File.WriteAllText(sidecarPath, "{}");
        using var fixture = PhysicalAdmissionFixture.Create(root.Path, planPath, sidecarPath);

        var error = Record.Exception(() => PhysicalAdmissionPolicy.LoadInstalled(root.Path));

        Assert.NotNull(error);
        Assert.NotEqual(Path.GetFullPath(fixture.PolicyPath), Path.GetFullPath(PhysicalAdmissionPolicy.PlatformPolicyPath()));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Protected_physical_section_requires_same_station_generation_and_independent_pin(bool station)
    {
        using var temp = new TempDataDirectory();
        var path = Path.Combine(temp.Path, "policy.json");
        var digest = new string('A', 64);
        var document = new MachinePolicyDocument
        {
            Generation = 3, StationId = "site-a", StationMode = "production", InstallationDirectory = temp.Path,
            StationReceiptSha256 = station ? digest : null, OfflineLockSha256 = station ? null : digest,
        };
        var pins = new MachinePolicyV1
        {
            ReleasePins = station ? [new MachineReleasePin { ReceiptSha256 = digest }] : [],
            OfflineBundlePins = station ? [] : [new MachineOfflineBundlePin { ManifestSha256 = digest }],
        };
        var envelope = new StationMachinePolicyV1
        {
            Generation = 3, StationId = "site-a", Mode = "production", Packages = pins,
            PhysicalAdmission = JsonSerializer.SerializeToElement(document, PhysicalPolicyJsonContext.Default.MachinePolicyDocument),
        };
        var bytes = JsonSerializer.SerializeToUtf8Bytes(envelope, MachinePolicyJsonContext.Default.StationMachinePolicyV1);
        var packages = new MachinePolicySnapshot(path, bytes, pins);
        var policy = MachinePolicyFixture.Policy() with
        {
            PolicyPath = path, PolicySha256 = packages.Sha256, StationId = "site-a", Generation = 3,
        };
        var approved = PhysicalAdmissionPolicy.ReadPhysicalSection(policy, packages, temp.Path);
        Assert.Equal(digest, station ? approved.StationReceiptSha256 : approved.OfflineLockSha256);
        foreach (var changed in new[] { policy with { StationId = "site-b" }, policy with { Generation = 4 },
                     policy with { Mode = "maintenance" }, policy with { PolicySha256 = new string('C', 64) } })
            _ = Assert.Throws<InvalidDataException>(() => PhysicalAdmissionPolicy.ReadPhysicalSection(changed, packages, temp.Path));
        var missing = new MachinePolicySnapshot(path, bytes, new MachinePolicyV1());
        _ = Assert.Throws<InvalidDataException>(() => PhysicalAdmissionPolicy.ReadPhysicalSection(policy, missing, temp.Path));
    }

    [Fact]
    public void Revoked_and_ambiguous_machine_policy_cannot_approve_program_bytes()
    {
        using var root = new TempDataDirectory();
        var planPath = Path.Combine(root.Path, "approved.TapPlan");
        var sidecarPath = Path.ChangeExtension(planPath, ".program.json");
        SampleProgramFactory.Create().Save(planPath); File.WriteAllText(sidecarPath, "{}");
        using var fixture = PhysicalAdmissionFixture.Create(root.Path, planPath, sidecarPath);
        var document = JsonSerializer.Deserialize(File.ReadAllText(fixture.PolicyPath),
            PhysicalPolicyJsonContext.Default.MachinePolicyDocument)!;

        File.WriteAllText(fixture.PolicyPath, JsonSerializer.Serialize(document with { Revoked = true },
            PhysicalPolicyJsonContext.Default.MachinePolicyDocument));
        Assert.Throws<InvalidDataException>(() => PhysicalAdmissionPolicy.LoadForTests(fixture.PolicyPath, root.Path));

        File.WriteAllText(fixture.PolicyPath, JsonSerializer.Serialize(document with
        {
            Programs = [.. document.Programs, document.Programs.Single()],
        }, PhysicalPolicyJsonContext.Default.MachinePolicyDocument));
        Assert.Throws<InvalidDataException>(() => PhysicalAdmissionPolicy.LoadForTests(fixture.PolicyPath, root.Path));

        var canonical = JsonSerializer.Serialize(document, PhysicalPolicyJsonContext.Default.MachinePolicyDocument);
        File.WriteAllText(fixture.PolicyPath, canonical.Replace("\"generation\":1",
            "\"generation\":1,\"Generation\":2", StringComparison.Ordinal));
        Assert.Throws<InvalidDataException>(() => PhysicalAdmissionPolicy.LoadForTests(fixture.PolicyPath, root.Path));
    }

    [Fact]
    public void Physical_file_admission_binds_exact_policy_pair_instance_and_generation()
    {
        using var root = new TempDataDirectory();
        var plan = SampleProgramFactory.Create();
        var planPath = Path.Combine(root.Path, "approved.TapPlan");
        var sidecarPath = Path.ChangeExtension(planPath, ".program.json");
        plan.Save(planPath); File.WriteAllText(sidecarPath, "{}");
        var loaded = TestPlan.Load(planPath);
        // OpenTAP expands embedded mock resources per step. Bind this single fixture slot
        // to the same object before testing device-specific shutdown and generation ownership.
        var steps = OpenTapStepTree.Flatten(loaded).ToList();
        var instrument = steps.OfType<SafeShutdownStep>().Single().Instrument;
        steps.OfType<AcquireVoltageStep>().Single().Instrument = instrument;
        steps.OfType<MeanGteStep>().Single().Instrument = instrument;
        var admission = PlanExecutionAdmission.ForFile(planPath, File.ReadAllBytes(planPath),
            File.ReadAllBytes(sidecarPath), new ProgramSidecar(), loaded);
        admission.BindGeneration(loaded, 7);
        using var station = PhysicalAdmissionFixture.Create(root.Path, planPath, sidecarPath);

        var final = admission.ValidateBeforeExecution(loaded, new AppSettings { UseMockVisa = false },
            new DutIdentity("DUT-1") { OperatorName = "Operator" }, station.Policy, 7, 3,
            PlanExecutionAdmission.SelectionDigest(loaded));
        Assert.Equal(admission.PlanSha256, final.PlanSha256);

        _ = Assert.Throws<InvalidOperationException>(() => admission.ValidateBeforeExecution(
            SampleProgramFactory.Create(), new AppSettings { UseMockVisa = false },
            new DutIdentity("DUT-1") { OperatorName = "Operator" }, station.Policy, 8, 3, "changed"));
    }

    [Fact]
    public void Changed_approved_bytes_are_rejected_at_final_owner()
    {
        using var root = new TempDataDirectory();
        var planPath = Path.Combine(root.Path, "approved.TapPlan");
        var sidecarPath = Path.ChangeExtension(planPath, ".program.json");
        var loaded = SampleProgramFactory.Create(); loaded.Save(planPath); File.WriteAllText(sidecarPath, "{}");
        var admission = PlanExecutionAdmission.ForFile(planPath, File.ReadAllBytes(planPath),
            File.ReadAllBytes(sidecarPath), new ProgramSidecar(), loaded); admission.BindGeneration(loaded, 1);
        using var station = PhysicalAdmissionFixture.Create(root.Path, planPath, sidecarPath);
        File.AppendAllText(sidecarPath, " ");

        _ = Assert.Throws<InvalidDataException>(() => admission.ValidateBeforeExecution(loaded,
            new AppSettings { UseMockVisa = false }, new DutIdentity("DUT") { OperatorName = "Operator" },
            station.Policy, 1, 1, PlanExecutionAdmission.SelectionDigest(loaded)));
    }

    [Fact]
    public async Task Replaced_readiness_challenge_cannot_dispatch_the_same_approved_plan()
    {
        using var root = new TempDataDirectory();
        var planPath = Path.Combine(root.Path, "approved.TapPlan");
        var sidecarPath = Path.ChangeExtension(planPath, ".program.json");
        SampleProgramFactory.Create().Save(planPath); File.WriteAllText(sidecarPath, "{}");
        using var station = PhysicalAdmissionFixture.Create(root.Path, planPath, sidecarPath);
        var settings = new AppSettings { UseMockVisa = false, DataDirectory = root.Path };
        var session = new OpenTapSession(settings, null, null, null, true, null, null,
            () => station.Policy, qualificationFixture: true);
        await session.LoadPlanAsync(planPath);
        await session.ApplyStationAndDutAsync(new StationProfile(new Dictionary<string, string>()),
            new DutIdentity("DUT") { OperatorName = "Operator" });
        var first = session.PrepareRunChallenge("1", null, true).Challenge!;
        var permit = Sign(station, first);
        _ = session.PrepareRunChallenge("1", null, true);
        using var control = new OpenTapRunControlState(); control.BeginRun(CancellationToken.None);

        _ = await Assert.ThrowsAsync<InvalidOperationException>(() => session.RunWorkerAsync(
            new Progress<OpenTapProgress>(), control, "1", permit: permit));
    }

    [Fact]
    public async Task Plan_edit_after_challenge_invalidates_permit_before_dispatch()
    {
        using var root = new TempDataDirectory();
        var planPath = Path.Combine(root.Path, "approved.TapPlan");
        var sidecarPath = Path.ChangeExtension(planPath, ".program.json");
        SampleProgramFactory.Create().Save(planPath); File.WriteAllText(sidecarPath, "{}");
        using var station = PhysicalAdmissionFixture.Create(root.Path, planPath, sidecarPath);
        var session = new OpenTapSession(new AppSettings { UseMockVisa = false, DataDirectory = root.Path },
            null, null, null, true, null, null, () => station.Policy, qualificationFixture: true);
        await session.LoadPlanAsync(planPath);
        await session.ApplyStationAndDutAsync(new StationProfile(new Dictionary<string, string>()),
            new DutIdentity("DUT") { OperatorName = "Operator" });
        var challenge = session.PrepareRunChallenge("1", null, true).Challenge!;
        var permit = Sign(station, challenge);
        var acquire = Flatten(session.StepTree).Single(node => node.Name == "Acquire VDC");
        Assert.True(session.TrySetStepEnabled(acquire.Path, false));
        using var control = new OpenTapRunControlState(); control.BeginRun(CancellationToken.None);

        _ = await Assert.ThrowsAsync<InvalidOperationException>(() => session.RunWorkerAsync(
            new Progress<OpenTapProgress>(), control, "1", permit: permit));
    }

    [Fact]
    public void Sidecar_fields_add_to_the_identity_baseline_and_keep_types()
    {
        var requirements = ProgramRequirements.FromSidecar(new ProgramSidecar
        {
            RequireOperator = false,
            RequiredFields = [RequiredFieldIds.Revision],
            SessionFields = [new("voltage", "Voltage", ProgramSessionField.Number, Required: true)],
        }, "generic");
        Assert.True(requirements.RequireSerial);
        Assert.True(requirements.RequireOperator);
        Assert.True(requirements.RequireRevision);
        Assert.Equal(ProgramSessionField.Number, Assert.Single(requirements.SessionFields).Kind);
    }

    [Fact]
    public void Physical_selection_always_includes_cleanup_for_real_visa_or_serial()
    {
        Assert.True(PlanExecutionAdmission.IncludeCleanup(false, new AppSettings { UseMockVisa = false }));
        Assert.True(PlanExecutionAdmission.IncludeCleanup(false, new AppSettings
        {
            UseMockVisa = true,
            SerialEndpoints = [new("dut", "COM9")],
        }));
        Assert.False(PlanExecutionAdmission.IncludeCleanup(false, new AppSettings { UseMockVisa = true }));
    }

    [Fact]
    public void Execution_contract_rejects_early_disabled_and_per_device_missing_shutdown()
    {
        var first = new MockDmmInstrument { Name = "first" };
        var second = new MockDmmInstrument { Name = "second" };
        var plan = new TestPlan();
        plan.ChildTestSteps.Add(new SafeShutdownStep { Name = "Early", Instrument = first });
        plan.ChildTestSteps.Add(new AcquireVoltageStep { Name = "First operation", Instrument = first });
        plan.ChildTestSteps.Add(new AcquireVoltageStep { Name = "Second operation", Instrument = second });
        plan.ChildTestSteps.Add(new SafeShutdownStep { Name = "Disabled second shutdown", Instrument = second, Enabled = false });

        var findings = PlanContractValidator.ValidateExecution(plan,
            new ProgramSidecar { SelectionIncludesCleanup = false });
        Assert.Equal(2, findings.Count(finding => finding.Code == PlanContractValidator.Codes.UnsafeShutdownOrder));
    }

    [Fact]
    public void Physical_admission_rejects_missing_operator_serial_and_invalid_custom_type()
    {
        var requirements = new ProgramRequirements
        {
            RequireSerial = true,
            RequireOperator = true,
            SessionFields = [new("fixture", "Fixture", ProgramSessionField.Number, true)],
        };
        var admission = PlanExecutionAdmission.ForBuiltIn("sample", requirements);
        var plan = SampleProgramFactory.Create(); admission.BindGeneration(plan, 1);
        var fields = new Dictionary<string, JsonElement>
        {
            ["fixture"] = JsonSerializer.SerializeToElement("not-a-number"),
        };
        var error = Assert.Throws<InvalidOperationException>(() => admission.ValidateBeforeExecution(plan,
            new AppSettings { UseMockVisa = false }, new DutIdentity(string.Empty) { SessionFields = fields },
            policy: null, 1, 1, PlanExecutionAdmission.SelectionDigest(plan)));
        Assert.Contains("DUT serial", error.Message);
        Assert.Contains("operator name", error.Message);
        Assert.Contains("typed session field", error.Message);
    }

    [Fact]
    public async Task Physical_run_context_rejects_direct_execution_without_final_permit_admission()
    {
        using var context = new OpenTapRunContext(new AppSettings { UseMockVisa = false }, Serilog.Log.Logger);
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => context.ExecuteAsync(
            new TestPlan(), "direct", new DutIdentity("DUT-4") { OperatorName = "Operator" }, null,
            null, CancellationToken.None, "direct-physical", (_, _, _, _, _) => { }, (_, _) => null,
            null, null, null));
        Assert.Contains("worker-owned plan admission", error.Message, StringComparison.Ordinal);
    }

    private static WorkerRunPermit Sign(PhysicalAdmissionFixture station, WorkerRunChallenge challenge)
    {
        using var lease = station.Interlock.Acquire(new HardwareTest.Core.Engine.PhysicalRunChallenge(
            challenge.StationId, challenge.Nonce,
            DateTimeOffset.FromUnixTimeMilliseconds(challenge.ExpiresAtUnixMilliseconds), challenge.CanonicalBytes()));
        return new WorkerRunPermit { Challenge = challenge, SignerId = lease.SignerId, Signature = [.. lease.Signature] };
    }

    private static IEnumerable<OpenTapStepNode> Flatten(IEnumerable<OpenTapStepNode> nodes)
        => nodes.SelectMany(node => new[] { node }.Concat(Flatten(node.Children)));
}
