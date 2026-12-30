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
            Generation = 3,
            StationId = "site-a",
            StationMode = "production",
            InstallationDirectory = temp.Path,
            StationReceiptSha256 = station ? digest : null,
            OfflineLockSha256 = station ? null : digest,
        };
        var pins = new MachinePolicyV1
        {
            ReleasePins = station ? [new MachineReleasePin { ReceiptSha256 = digest }] : [],
            OfflineBundlePins = station ? [] : [new MachineOfflineBundlePin { ManifestSha256 = digest }],
        };
        var envelope = new StationMachinePolicyV1
        {
            Generation = 3,
            StationId = "site-a",
            Mode = "production",
            Packages = pins,
            PhysicalAdmission = JsonSerializer.SerializeToElement(document, PhysicalPolicyJsonContext.Default.MachinePolicyDocument),
        };
        var bytes = JsonSerializer.SerializeToUtf8Bytes(envelope, MachinePolicyJsonContext.Default.StationMachinePolicyV1);
        var packages = new MachinePolicySnapshot(path, bytes, pins);
        var policy = MachinePolicyFixture.Policy() with
        {
            PolicyPath = path,
            PolicySha256 = packages.Sha256,
            StationId = "site-a",
            Generation = 3,
        };
        var approved = PhysicalAdmissionPolicy.ReadPhysicalSection(policy, packages, temp.Path);
        Assert.Equal(digest, station ? approved.StationReceiptSha256 : approved.OfflineLockSha256);
        foreach (var changed in new[] { policy with { StationId = "site-b" }, policy with { Generation = 4 },
                     policy with { Mode = "maintenance" }, policy with { PolicySha256 = new string('C', 64) } })
        {
            _ = Assert.Throws<InvalidDataException>(() => PhysicalAdmissionPolicy.ReadPhysicalSection(changed, packages, temp.Path));
        }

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
        _ = Assert.Throws<InvalidDataException>(() => PhysicalAdmissionPolicy.LoadForTests(fixture.PolicyPath, root.Path));

        File.WriteAllText(fixture.PolicyPath, JsonSerializer.Serialize(document with
        {
            Programs = [.. document.Programs, document.Programs.Single()],
        }, PhysicalPolicyJsonContext.Default.MachinePolicyDocument));
        _ = Assert.Throws<InvalidDataException>(() => PhysicalAdmissionPolicy.LoadForTests(fixture.PolicyPath, root.Path));

        var canonical = JsonSerializer.Serialize(document, PhysicalPolicyJsonContext.Default.MachinePolicyDocument);
        File.WriteAllText(fixture.PolicyPath, canonical.Replace("\"generation\":1",
            "\"generation\":1,\"Generation\":2", StringComparison.Ordinal));
        _ = Assert.Throws<InvalidDataException>(() => PhysicalAdmissionPolicy.LoadForTests(fixture.PolicyPath, root.Path));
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

    private sealed class RecordedMeter(string slot, List<string> calls) : HardwareDmm
    {
        public string ResourceName { get; set; } = "MOCK::" + slot;
        public override string QueryIdn() { calls.Add(slot + ".id"); return slot; }
        public override void ConfigureDcVolts() => calls.Add(slot + ".configure");
        public override double ReadVoltage() { calls.Add(slot + ".read"); return 1; }
        public override void OutputOff() => calls.Add(slot + ".off");
        public override void Reset() => calls.Add(slot + ".reset");
    }

    [Fact]
    public void Recorded_paths_reject_duplicate_step_ids_with_reload_guidance()
    {
        var plan = new TestPlan();
        var first = new AcquireVoltageStep { Name = "First" };
        var second = new AcquireVoltageStep { Name = "Second" };
        plan.ChildTestSteps.Add(first);
        plan.ChildTestSteps.Add(second);
        second.Id = first.Id;

        var error = Assert.Throws<InvalidOperationException>(() => OpenTapStepTree.CapturePaths(plan));
        Assert.Contains("Duplicate step ID", error.Message);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    [InlineData(false, false, "valid")]
    [InlineData(true, true, "valid")]
    [InlineData(false, false, "missing")]
    [InlineData(false, false, "duplicate")]
    [InlineData(false, false, "mismatch")]
    [InlineData(false, false, "wrong-plan")]
    [InlineData(false, false, "no-plan")]
    [InlineData(false, true, null, true)]
    public async Task Two_device_physical_admission_orders_real_cleanup_on_full_and_selected_runs(
        bool serialOnly, bool selected, string? receipt = null, bool replaceDisplayRow = false)
    {
        using var root = new TempDataDirectory();
        var app = Directory.CreateDirectory(Path.Combine(root.Path, "app")).FullName;
        var path = Path.Combine(Directory.CreateDirectory(Path.Combine(app, "Programs")).FullName, "meters.TapPlan");
        var sidecar = Path.ChangeExtension(path, ".program.json");
        var plan = new TestPlan();
        var first = new MockDmmInstrument { Name = "first", ResourceName = "MOCK::first" };
        var second = new MockDmmInstrument { Name = "second", ResourceName = "MOCK::second" };
        plan.ChildTestSteps.Add(new IdentityCheckStep { Name = "Identity", Instrument = first, Dut = new HardwareDut() });
        plan.ChildTestSteps.Add(new AcquireVoltageStep { Name = "Read first", Instrument = first, SampleCount = 1, IntervalMs = 0 });
        plan.ChildTestSteps.Add(new AcquireVoltageStep { Name = "Read second", Instrument = second, SampleCount = 1, IntervalMs = 0 });
        plan.ChildTestSteps.Add(new SafeShutdownStep { Name = "First idle", Instrument = first });
        plan.ChildTestSteps.Add(new SafeShutdownStep { Name = "Second idle", Instrument = second });
        plan.Save(path);
        File.WriteAllText(sidecar, "{}");
        using var station = PhysicalAdmissionFixture.Create(app, path, sidecar);
        void PublishReceipt(string variant)
        {
            static string Hash(string file)
            {
                return Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(file)));
            }

            const string planPath = "app/Programs/meters.TapPlan";
            const string sidecarPath = "app/Programs/meters.program.json";
            const string handoffPath = "app/Programs/bench-program.json";
            var handoff = Path.Combine(root.Path, handoffPath);
            File.WriteAllText(handoff, "{}");
            var program = new
            {
                programId = "meters",
                planPath,
                sidecarPath,
                handoffPath,
                planSha256 = Hash(path),
                sidecarSha256 = Hash(sidecar),
                handoffSha256 = Hash(handoff)
            };
            var files = new[] { new { path = planPath, sha256 = program.planSha256 },
                new { path = sidecarPath, sha256 = program.sidecarSha256 },
                new { path = handoffPath, sha256 = program.handoffSha256 } }.ToList();
            if (variant == "missing") files.RemoveAt(1);
            if (variant == "duplicate") files.Add(files[0]);
            if (variant == "mismatch") files[1] = new { path = sidecarPath, sha256 = program.planSha256 };
            var data = new Dictionary<string, object> { ["program"] = program, ["files"] = files };
            if (variant != "no-plan") data["plan"] = variant == "wrong-plan" ? sidecarPath : planPath;
            var file = Path.Combine(root.Path, "station-receipt.json");
            File.WriteAllText(file, JsonSerializer.Serialize(data));
            var context = PhysicalPolicyJsonContext.Default.MachinePolicyDocument;
            var policy = JsonSerializer.Deserialize(File.ReadAllBytes(station.PolicyPath), context)!;
            File.WriteAllBytes(station.PolicyPath, JsonSerializer.SerializeToUtf8Bytes(
                policy with { OfflineLockSha256 = null, StationReceiptSha256 = Hash(file) }, context));
        }
        if (receipt is not null) PublishReceipt("valid");
        var calls = new List<string>();
        var meters = new[] { "first", "second" }.ToDictionary(slot => slot, slot => new RecordedMeter(slot, calls) { Name = slot });
        void BindMeters(TestPlan loaded)
        {
            foreach (var step in OpenTapStepTree.Flatten(loaded))
            {
                switch (step)
                {
                    case IdentityCheckStep id: id.Instrument = meters[id.Instrument.Name]; break;
                    case AcquireVoltageStep read: read.Instrument = meters[read.Instrument.Name]; break;
                    case SafeShutdownStep idle: idle.Instrument = meters[idle.Instrument.Name]; break;
                }
            }
        }
        var settings = new AppSettings
        {
            DataDirectory = root.Path,
            UseMockVisa = serialOnly,
            SerialEndpoints = serialOnly ? [new("serial", "COM9")] : []
        };
        var session = new OpenTapSession(settings, null, null, null, true, null, null,
            () => PhysicalAdmissionPolicy.LoadForTests(station.PolicyPath, app), bindFixtureDevices: BindMeters);
        await session.LoadPlanAsync(path);
        var stationSettings = new StationProfile(new Dictionary<string, string>());
        var target = selected ? session.StepTree.Single(s => s.Name == "Read second").Path : null;
        _ = Assert.Throws<InvalidOperationException>(() => session.PrepareRunChallenge("1", target, true));
        Assert.Empty(calls);
        await session.ApplyStationAndDutAsync(stationSettings, new DutIdentity("DUT") { OperatorName = "Operator" });
        if (replaceDisplayRow)
        {
            var rows = Assert.IsAssignableFrom<IList<OpenTapStepNode>>(session.StepTree);
            var row = rows.Single(item => item.Path == target);
            var other = rows.Single(item => item.Name == "Read first");
            rows[rows.IndexOf(row)] = new OpenTapStepNode { Name = row.Name, Path = row.Path, Id = other.Id };
        }
        var challenge = session.PrepareRunChallenge("1", target, true).Challenge!;
        using var control = new OpenTapRunControlState();
        control.BeginRun(CancellationToken.None);
        if (receipt is not null and not "valid")
        {
            PublishReceipt(receipt);
            _ = await Assert.ThrowsAsync<InvalidDataException>(() =>
                session.RunWorkerAsync(new Progress<OpenTapProgress>(), control, "1", target, true, Sign(station, challenge)));
            Assert.Empty(calls);
            return;
        }
        var result = await session.RunWorkerAsync(new Progress<OpenTapProgress>(), control, "1", target, true, Sign(station, challenge));
        Assert.True(result.Result == HardwareTest.Core.Runs.RunResult.Passed, result.ErrorMessage);
        Assert.Equal(!selected, calls.Contains("first.read"));
        Assert.Contains("second.read", calls);
        foreach (var slot in meters.Keys)
        {
            Assert.Equal(1, calls.Count(item => item == slot + ".off"));
            Assert.Equal(1, calls.Count(item => item == slot + ".reset"));
            Assert.True(calls.IndexOf(slot + ".off") > calls.LastIndexOf(slot + ".read"));
            Assert.True(calls.IndexOf(slot + ".reset") > calls.IndexOf(slot + ".off"));
        }
    }

    [Theory]
    [InlineData(1)]
    [InlineData(64)]
    [InlineData(1, "different list")]
    [InlineData(1, "whole program")]
    public async Task Diagnostic_request_round_trips_through_station_readiness_and_runs_only_selected_measurements(
        int count, string? selectionChange = null)
    {
        using var root = new TempDataDirectory();
        var app = Directory.CreateDirectory(Path.Combine(root.Path, "app")).FullName;
        var path = Path.Combine(Directory.CreateDirectory(Path.Combine(app, "Programs")).FullName, "diagnostic.TapPlan");
        var sidecar = Path.ChangeExtension(path, ".program.json");
        var plan = new TestPlan();
        var meter = new MockDmmInstrument { Name = "meter", ResourceName = "MOCK::first" };
        plan.ChildTestSteps.Add(new IdentityCheckStep { Name = "Identity", Instrument = meter, Dut = new HardwareDut() });
        // The upper bound is 8192 UTF-16 code units, with six-byte JSON escapes.
        var paths = Enumerable.Range(0, count).Select(i => $"{i:D2}".PadRight(128, '測')).ToArray();
        foreach (var name in paths.Append("Unselected"))
            plan.ChildTestSteps.Add(new AcquireVoltageStep { Name = name, Instrument = meter, SampleCount = 1, IntervalMs = 0 });
        plan.ChildTestSteps.Add(new SafeShutdownStep { Name = "Idle", Instrument = meter });
        plan.ChildTestSteps.Add(new SafeShutdownStep { Name = "Disabled", Instrument = meter, Enabled = false });
        plan.Save(path);
        File.WriteAllText(sidecar, "{}");
        using var station = PhysicalAdmissionFixture.Create(app, path, sidecar);
        var calls = new List<string>();
        var recorded = new RecordedMeter("meter", calls) { Name = "meter" };
        void BindMeter(TestPlan loaded)
        {
            foreach (var step in OpenTapStepTree.Flatten(loaded))
            {
                switch (step)
                {
                    case IdentityCheckStep id: id.Instrument = recorded; break;
                    case AcquireVoltageStep read: read.Instrument = recorded; break;
                    case SafeShutdownStep idle: idle.Instrument = recorded; break;
                }
            }
        }
        var settings = new AppSettings { DataDirectory = root.Path, IsEngineerDebugMode = true, UseMockVisa = false };
        var session = new OpenTapSession(settings, null, null, null, true, null, null,
            () => PhysicalAdmissionPolicy.LoadForTests(station.PolicyPath, app), bindFixtureDevices: BindMeter);
        await session.LoadPlanAsync(path);
        await session.ApplyStationAndDutAsync(new StationProfile(new Dictionary<string, string>()),
            new DutIdentity("DUT") { OperatorName = "Operator" });
        var selected = await session.PrepareDiagnosticAsync(paths, default);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var pipe = new PhysicalReadinessChannel();
        // The Worker starts without TMPDIR, so a bare name would send it to another folder on Unix.
        Assert.Equal(!OperatingSystem.IsWindows(), Path.IsPathRooted(pipe.Address));
        var listening = PhysicalReadinessChannel.ServeAsync(pipe.Address, () => session, deadline.Token);
        WorkerPrepareRunResult response;
        try
        {
            response = await pipe.ExchangeAsync(new WorkerPrepareRunRequest { RunId = "1", StepPaths = paths }, deadline.Token);
        }
        finally
        {
            await deadline.CancelAsync();
            await listening.WaitAsync(TimeSpan.FromSeconds(5));
        }
        Assert.True(response.Required, response.Error);
        var challenge = Assert.IsType<WorkerRunChallenge>(response.Challenge);
        Assert.Equal("diagnostic:" + selected.Evidence.EffectiveMaskSha256, challenge.Intent);
        Assert.Empty(calls);
        using var control = new OpenTapRunControlState();
        control.BeginRun(CancellationToken.None);
        if (selectionChange is not null)
        {
            // Choosing another scope after preparation requires fresh station readiness.
            string[]? next = selectionChange == "different list" ? ["Unselected"] : null;
            var changed = next is null
                ? await session.PrepareRunAsync(null, true, default)
                : await session.PrepareDiagnosticAsync(next, default);
            var refused = await Assert.ThrowsAsync<InvalidOperationException>(() =>
                session.RunWorkerAsync(new Progress<OpenTapProgress>(), control, "1",
                    permit: Sign(station, challenge), expected: changed, stepPaths: next));
            Assert.Contains("another run selection", refused.Message);
            Assert.Empty(calls);
            return;
        }
        var result = await session.RunWorkerAsync(new Progress<OpenTapProgress>(), control, "1",
            permit: Sign(station, challenge), expected: selected, stepPaths: paths);
        Assert.True(result.Result == HardwareTest.Core.Runs.RunResult.Passed, result.ErrorMessage);
        Assert.Equal(selected.Evidence, result.Selection);
        Assert.Equal(paths, result.Samples.Select(item => item.StepPath));
        Assert.Equal(count, calls.Count(item => item == "meter.read"));
        Assert.Equal(1, calls.Count(item => item == "meter.off"));
        Assert.True(calls.IndexOf("meter.off") > calls.LastIndexOf("meter.read"));
        Assert.Contains(result.Steps, step => step.StepPath == "Idle");
        Assert.DoesNotContain(result.Steps, step => step.StepPath is "Disabled" or "Unselected");
    }

    private static void BindSampleDevice(TestPlan plan)
    {
        var steps = OpenTapStepTree.Flatten(plan).ToArray();
        var common = steps.OfType<SafeShutdownStep>().Single().Instrument;
        steps.OfType<AcquireVoltageStep>().Single().Instrument = common;
        steps.OfType<MeanGteStep>().Single().Instrument = common;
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
            () => station.Policy, bindFixtureDevices: BindSampleDevice);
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
            null, null, null, true, null, null, () => station.Policy, bindFixtureDevices: BindSampleDevice);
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

    [AllowAnyChild]
    public sealed class ConditionalFixtureStep : TestStep
    {
        public override void Run() { } // This parent can complete without running its children.
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Physical_admission_requires_proven_serial_ancestors_even_on_recording_stations(bool wrapCleanup)
    {
        using var root = new TempDataDirectory();
        var device = new MockDmmInstrument { Name = "fixture" };
        var plan = new TestPlan();
        var group = new ConditionalFixtureStep { Name = "Conditional branch" };
        var operation = new AcquireVoltageStep { Name = "Operation", Instrument = device };
        var cleanup = new SafeShutdownStep { Name = "Shutdown", Instrument = device };
        if (wrapCleanup)
        {
            plan.ChildTestSteps.Add(operation);
            group.ChildTestSteps.Add(cleanup);
            plan.ChildTestSteps.Add(group);
        }
        else
        {
            group.ChildTestSteps.Add(operation);
            plan.ChildTestSteps.Add(group);
            plan.ChildTestSteps.Add(cleanup);
        }
        var findings = PlanContractValidator.ValidateExecution(plan, new ProgramSidecar());
        Assert.Contains(findings, f => f.Code == PlanContractValidator.Codes.UnprovenShutdownSequence);
        var path = Path.Combine(root.Path, "program.TapPlan");
        var sidecar = Path.ChangeExtension(path, ".program.json");
        plan.Save(path);
        File.WriteAllText(sidecar, "{}");
        using var station = PhysicalAdmissionFixture.Create(root.Path, path, sidecar);
        var admission = PlanExecutionAdmission.ForFile(path, File.ReadAllBytes(path),
            File.ReadAllBytes(sidecar), new ProgramSidecar(), plan);
        admission.BindGeneration(plan, 1);
        {
            var failure = Assert.Throws<InvalidOperationException>(() => admission.ValidateBeforeExecution(
                plan, new AppSettings { UseMockVisa = false }, new DutIdentity("DUT") { OperatorName = "Operator" },
                station.Policy, 1, 1, PlanExecutionAdmission.SelectionDigest(plan)));
            Assert.Contains(PlanContractValidator.Codes.UnprovenShutdownSequence, failure.Message);
        }
    }

    [Fact]
    public void Serial_group_with_a_positive_repeat_preserves_proven_cleanup_order()
    {
        var instrument = new MockDmmInstrument();
        var plan = new TestPlan();
        var group = new TestGroupStep();
        var repeat = new RepeatLoopStep { Count = 2 };
        repeat.ChildTestSteps.Add(new AcquireVoltageStep { Instrument = instrument });
        group.ChildTestSteps.Add(repeat);
        group.ChildTestSteps.Add(new SafeShutdownStep { Instrument = instrument });
        plan.ChildTestSteps.Add(group);
        var findings = PlanContractValidator.ValidateExecution(plan, new ProgramSidecar());
        Assert.DoesNotContain(findings, f => f.Code is PlanContractValidator.Codes.UnprovenShutdownSequence
            or PlanContractValidator.Codes.UnsafeShutdownOrder or PlanContractValidator.Codes.MissingSafeShutdown);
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
        using var lease = station.Interlock.Acquire(new Core.Engine.PhysicalRunChallenge(
            challenge.StationId, challenge.Nonce,
            DateTimeOffset.FromUnixTimeMilliseconds(challenge.ExpiresAtUnixMilliseconds), challenge.CanonicalBytes()));
        return new WorkerRunPermit { Challenge = challenge, SignerId = lease.SignerId, Signature = [.. lease.Signature] };
    }

    private static IEnumerable<OpenTapStepNode> Flatten(IEnumerable<OpenTapStepNode> nodes)
        => nodes.SelectMany(node => new[] { node }.Concat(Flatten(node.Children)));
}
