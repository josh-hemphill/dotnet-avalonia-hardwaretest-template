using HardwareTest.Core.Runs;
using HardwareTest.Core.Settings;
using HardwareTest.OpenTap.Host;
using HardwareTest.OpenTap.Host.Worker;
using HardwareTest.OpenTap.Plugins.Basic;
using HardwareTest.OpenTap.Plugins.Instruments;
using HardwareTest.Tests.Fixtures;
using OpenTap;
using Xunit;
using FixtureCleanupStep = HardwareTest.Tests.OpenTap.SpectrumFrequencySessionTests.FixtureCleanupStep;

namespace HardwareTest.Tests.OpenTap;

[Collection("OpenTapSerial")]
public sealed class RunGuardEditTests
{
    public RunGuardEditTests() => _ = PublishedLibraryMetadataFixture.Assembly;

    public sealed class MeasurementSettings
    {
        public byte Channel { get; set; }
        public short Offset { get; set; }
        public int Count { get; set; }
        public long Pulses { get; set; }
        public float Gain { get; set; }
        public double? Limit { get; set; }
        public decimal Scale { get; set; }
    }

    [Fact]
    public void Basic_series_measurements_reject_invalid_counts_timing_and_unknown_compliance_modes()
    {
        var bits = new BitSweepAcquireStep();
        Assert.False(OpenTapParameterBridge.TrySet(bits, "BitCount", "0", out _));
        Assert.True(OpenTapParameterBridge.TrySet(bits, "BitCount", "1", out _));
        foreach (var step in new TestStep[] { bits, new AcquireVoltageStep(), new PublishSeriesComplianceStep() })
        {
            Assert.False(OpenTapParameterBridge.TrySet(step, "IntervalMs", "-1", out _));
            Assert.True(OpenTapParameterBridge.TrySet(step, "IntervalMs", "0", out _));
            if (step is PublishSeriesComplianceStep) continue;
            Assert.False(OpenTapParameterBridge.TrySet(step, "DwellLimitMs", "-0.5", out _));
            Assert.True(OpenTapParameterBridge.TrySet(step, "DwellLimitMs", "0", out _));
            Assert.True(OpenTapParameterBridge.TrySet(step, "SeriesCompliance", "allSamples", out _));
            Assert.False(OpenTapParameterBridge.TrySet(step, "SeriesCompliance", "allSample", out _));
            Assert.True(OpenTapParameterBridge.TryGet(step, "SeriesCompliance", out var mode));
            Assert.Equal("allSamples", mode);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Reject_zero_samples_before_a_step_can_pass_without_any_voltage_readings(bool isolated)
    {
        using var root = new TempDataDirectory();
        var settings = new AppSettings { DataDirectory = root.Path, UseMockVisa = true, IsEngineerDebugMode = true, CrashEnabled = false };
        using var worker = isolated ? new OpenTapWorkerClient(settings) : null;
        IOpenTapSession session = isolated ? worker! : new OpenTapSession(settings);
        await session.LoadSampleProgramAsync();
        var acquire = OpenTapStepTree.FindNode(session.StepTree, SampleProgramFactory.AcquireStepId.ToString())!;
        var key = OpenTapParameterInfo.FormatStepMemberKey(acquire.Id, nameof(AcquireVoltageStep.SampleCount));
        Assert.True(session.TrySetParameter(key, "1"));
        var zeroAccepted = session.TrySetParameter(key, "0");
        var result = await session.RunSelectionAsync(acquire.Path);
        var readings = result.Samples.Count(sample => sample.MetricKey == "VDC");
        Assert.True(!zeroAccepted && result.Result == RunResult.Passed && readings == 1,
            $"Zero accepted={zeroAccepted}, verdict={result.Result}, voltage readings={readings}. {result.ErrorMessage}");
        Assert.False(session.TrySetAcquireSettings(acquire.Path, 0, 3));
        Assert.False(session.TrySetAcquireSettings(acquire.Path, 2, -1));
        Assert.True(session.TryGetParameter(key, out var count));
        Assert.Equal("1", count);
        Assert.True(session.TrySetAcquireSettings(acquire.Path, 1, 0));
    }

    [Fact]
    public void Validate_counts_on_all_targets_before_writing_a_nested_plan_parameter()
    {
        var plan = new TestPlan();
        var group = new TestGroupStep();
        plan.ChildTestSteps.Add(group);
        var mean = new MeanGteStep { SampleCount = 5 };
        var acquisition = new AcquireVoltageStep { SampleCount = 5 };
        group.ChildTestSteps.Add(mean);
        group.ChildTestSteps.Add(acquisition);
        var nested = TypeData.GetTypeData(mean).GetMember("SampleCount")
            .Parameterize(target: group, source: mean, name: "PerStep");
        _ = TypeData.GetTypeData(acquisition).GetMember("SampleCount")
            .Parameterize(target: group, source: acquisition, name: "PerStep");
        _ = nested.Parameterize(target: plan, source: group, name: "Readings");
        Assert.False(OpenTapParameterBridge.TrySet(plan, "Readings", "0", out _));
        Assert.False(OpenTapParameterBridge.TrySet(mean, "SampleCount", "-1", out _));
        Assert.Equal(5, acquisition.SampleCount);
        Assert.Equal(5, mean.SampleCount);
        Assert.True(OpenTapParameterBridge.TrySet(plan, "Readings", "1", out _));
        Assert.Equal(1, acquisition.SampleCount);
        Assert.Equal(1, mean.SampleCount);
    }

    [Theory]
    [InlineData("Channel", "255", "256")]
    [InlineData("Offset", "-32768", "-32769")]
    [InlineData("Count", "24.0", "24.9")]
    [InlineData("Count", "24", "24\0")]
    [InlineData("Pulses", "9223372036854775807", "9223372036854775808")]
    [InlineData("Pulses", "9007199254740993", "9007199254740992.5")]
    [InlineData("Gain", "1.25", "3.5e38")]
    [InlineData("Gain", "1.25", "-Infinity")]
    [InlineData("Limit", "-1.25", "NaN")]
    [InlineData("Scale", "1.25", "1e31")]
    public void Measurement_numbers_are_finite_and_exact_in_the_declared_type(string key, string valid, string invalid)
    {
        var owner = new MeasurementSettings();
        Assert.True(OpenTapParameterBridge.TrySet(owner, key, valid, out _));
        Assert.False(OpenTapParameterBridge.TrySet(owner, key, invalid, out _));
        Assert.True(OpenTapParameterBridge.TryGet(owner, key, out var actual));
        Assert.Equal(valid == "24.0" ? "24" : valid, actual);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Measurement_controls_follow_step_types_across_snapshots(bool isolated)
    {
        using var temp = new TempDataDirectory();
        var settings = new AppSettings { DataDirectory = temp.Path, UseMockVisa = true, CrashEnabled = false };
        using var worker = isolated ? new OpenTapWorkerClient(settings) : null;
        IOpenTapSession session = isolated ? worker! : new OpenTapSession(settings);
        await session.LoadSampleProgramAsync();
        foreach (var (id, kind) in new[] { (SampleProgramFactory.AcquireStepId, DebugMeasurementSettings.Acquisition),
                                         (SampleProgramFactory.MeanGteStepId, DebugMeasurementSettings.MeanThreshold) })
        {
            var node = OpenTapStepTree.FindNode(session.StepTree, id.ToString())!;
            Assert.Equal(kind, node.MeasurementSettings);
            Assert.True(session.TrySetStepEnabled(node.Path, true));
            Assert.Equal(kind, OpenTapStepNode.Resolve(session.StepTree, node.Path)!.MeasurementSettings);
        }
    }

    [Theory]
    [InlineData(false, "rename")]
    [InlineData(true, "rename")]
    [InlineData(false, "collision")]
    [InlineData(true, "collision")]
    [InlineData(false, "exchange")]
    [InlineData(true, "exchange")]
    [InlineData(false, "literal-edit")]
    [InlineData(true, "literal-edit")]
    [InlineData(false, "literal-run")]
    [InlineData(true, "literal-run")]
    public async Task Forwarded_names_resolve_only_current_step_identities(bool isolated, string change)
    {
        using var temp = new TempDataDirectory();
        var plan = new TestPlan();
        var group = new TestGroupStep { Name = "Group" };
        plan.ChildTestSteps.Add(group);
        foreach (var name in new[] { "A", "B" })
        {
            var child = new TestGroupStep { Name = name };
            group.ChildTestSteps.Add(child);
            child.ChildTestSteps.Add(new TestGroupStep { Name = "Inner" });
            _ = TypeData.GetTypeData(child).GetMember(nameof(ITestStep.Name))
                .Parameterize(target: plan, source: child, name: "Rename" + name);
        }
        if (change.StartsWith("literal-", StringComparison.Ordinal))
        {
            var other = new TestGroupStep { Name = "Other" };
            other.ChildTestSteps.Add(new TestGroupStep { Name = "Group/A" });
            plan.ChildTestSteps.Add(other);
        }
        var path = Path.Combine(temp.Path, "renamed.TapPlan");
        plan.Save(path);
        var settings = new AppSettings { DataDirectory = temp.Path, UseMockVisa = true, CrashEnabled = false };
        using var worker = isolated ? new OpenTapWorkerClient(settings) : null;
        IOpenTapSession session = isolated ? worker! : new OpenTapSession(settings);
        await session.LoadPlanAsync(path);
        var first = group.ChildTestSteps[0].Id.ToString();
        var second = group.ChildTestSteps[1].Id.ToString();
        void Rename(string key, string value)
            => Assert.True(session.TrySetParameter(OpenTapParameterBridge.FormatPlanMemberKey("Rename" + key), value));
        Rename("A", change == "collision" ? "b" : "Temp");
        if (change.StartsWith("literal-", StringComparison.Ordinal))
        {
            const string stale = "Group/A";
            const string current = "Other/Group/A";
            if (change == "literal-run")
                await Assert.ThrowsAsync<InvalidOperationException>(() => session.RunSelectionAsync(stale));
            else
                Assert.False(session.TrySetStepEnabled(stale, false));
            Assert.Null(OpenTapStepNode.Resolve(session.StepTree, stale));
            Assert.True(Assert.Single(session.StepTree[1].Children).Enabled);
            Assert.True(session.TrySetStepEnabled(current, false));
            Assert.False(Assert.Single(session.StepTree[1].Children).Enabled);
            Assert.True(session.TrySetStepEnabled("Group/Temp", false));
        }
        else if (change == "collision")
        {
            Assert.False(session.TrySetStepEnabled("Group/B", false));
            Assert.False(session.TrySetStepEnabled("B", false));
            Assert.False(session.TrySetStepEnabled("Group/b/Inner", false));
            Assert.All(session.StepTree[0].Children, node => Assert.True(node.Enabled && node.Children[0].Enabled));
        }
        else if (change == "exchange")
        {
            Rename("B", "A");
            Rename("A", "B");
            Assert.True(session.TrySetStepEnabled("A", false));
            Assert.Equal(second, Assert.Single(session.StepTree[0].Children, node => !node.Enabled).Id);
            Assert.Equal(first, OpenTapStepNode.Resolve(session.StepTree, "Group/B")?.Id);
        }
        else
        {
            Assert.False(session.TrySetStepEnabled("Group/A/Inner", false));
            Assert.True(session.TrySetStepEnabled("Group/Temp/Inner", false));
            var target = Assert.Single(session.StepTree[0].Children, node => node.Id == first);
            Assert.Equal("Temp", target.Name);
            Assert.Equal(DebugMeasurementSettings.None, target.MeasurementSettings);
            Assert.Equal(DebugMeasurementSettings.None, Assert.Single(target.Children).MeasurementSettings);
            Assert.Equal("Group/Temp/Inner", Assert.Single(target.Children).Path);
            Assert.False(target.Children[0].Enabled);
        }
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task Renamed_root_never_redirects_a_request_to_a_nested_step(bool isolated, bool run)
    {
        using var temp = new TempDataDirectory();
        var plan = new TestPlan();
        var root = new TestGroupStep { Name = "A" };
        var other = new TestGroupStep { Name = "Other" };
        other.ChildTestSteps.Add(new TestGroupStep { Name = "A" });
        other.ChildTestSteps.Add(new TestGroupStep { Name = "Intermediate" });
        other.ChildTestSteps.Add(new TestGroupStep { Name = "Unrelated" });
        plan.ChildTestSteps.Add(root);
        plan.ChildTestSteps.Add(other);
        _ = TypeData.GetTypeData(root).GetMember(nameof(ITestStep.Name))
            .Parameterize(target: plan, source: root, name: "RenameRoot");
        var key = OpenTapParameterBridge.FormatPlanMemberKey("RenameRoot");
        var path = Path.Combine(temp.Path, "root.TapPlan");
        plan.Save(path);
        var settings = new AppSettings { DataDirectory = temp.Path, UseMockVisa = true, CrashEnabled = false };
        using var worker = isolated ? new OpenTapWorkerClient(settings) : null;
        IOpenTapSession session = isolated ? worker! : new OpenTapSession(settings);
        await session.LoadPlanAsync(path);
        Assert.Equal(root.Id.ToString(), OpenTapStepNode.Resolve(session.StepTree, "A")?.Id);
        Assert.True(session.TrySetParameter(key, "Intermediate"));
        Assert.True(session.TrySetParameter(key, "Temp"));
        var progress = new TraceProgress();
        foreach (var stale in new[] { "a", "INTERMEDIATE" })
        {
            if (run)
                await Assert.ThrowsAsync<InvalidOperationException>(() => session.RunSelectionAsync(stale, progress));
            else
                Assert.False(session.TrySetStepEnabled(stale, false));
            Assert.Null(OpenTapStepNode.Resolve(session.StepTree, stale));
        }
        Assert.Equal(0, progress.Count);
        Assert.All(session.StepTree[1].Children, node => Assert.True(node.Enabled));
        Assert.True(session.TrySetStepEnabled("Other/A", false));
        Assert.False(session.StepTree[1].Children[0].Enabled);
        Assert.True(session.TrySetStepEnabled("Unrelated", false));
        Assert.False(session.StepTree[1].Children[2].Enabled);
        Assert.True(session.TrySetStepEnabled("Temp", false));
        Assert.False(session.StepTree[0].Enabled);

        await session.LoadPlanAsync(path);
        Assert.True(session.TrySetStepEnabled("Intermediate", false));
        Assert.False(session.StepTree[1].Children[1].Enabled);
        Assert.True(session.TrySetStepEnabled("A", false));
        Assert.False(session.StepTree[0].Enabled);
        Assert.True(session.StepTree[1].Children[0].Enabled);
    }

    [Fact]
    public void Retired_root_names_apply_to_earlier_siblings_and_excessive_renames_require_full_paths()
    {
        var plan = new TestPlan();
        var first = new TestGroupStep { Name = "First" };
        first.ChildTestSteps.Add(new TestGroupStep { Name = "Target" });
        first.ChildTestSteps.Add(new TestGroupStep { Name = "Unrelated" });
        plan.ChildTestSteps.Add(first);
        var last = new TestGroupStep { Name = "Target" };
        plan.ChildTestSteps.Add(last);
        var tree = OpenTapStepTree.Build(plan);
        var history = new OpenTapStepTree.RootPathHistory();
        last.Name = "Moved";
        OpenTapStepTree.RefreshSettings(plan, tree, history);
        Assert.Null(OpenTapStepNode.Resolve(tree, "Target"));
        Assert.Same(tree[0].Children[1], OpenTapStepNode.Resolve(tree, "Unrelated"));

        for (var i = 0; i < 1024; i++)
        {
            last.Name = $"Rename {i}";
            OpenTapStepTree.RefreshSettings(plan, tree, history);
        }
        Assert.Null(OpenTapStepNode.Resolve(tree, "Unrelated"));
        Assert.Same(tree[0].Children[1], OpenTapStepNode.Resolve(tree, "First/Unrelated"));
        Assert.Same(tree[1], OpenTapStepNode.Resolve(tree, last.Name));
    }

    private sealed class TraceProgress : IProgress<OpenTapProgress>
    {
        public int Count { get; private set; }
        public void Report(OpenTapProgress value) => Count++;
    }

    [Fact]
    public async Task Forwarded_name_cannot_rename_a_guard_group()
    {
        using var temp = new TempDataDirectory();
        var plan = StationHealthDemoProgramFactory.Create();
        var group = plan.ChildTestSteps[0].ChildTestSteps[1];
        _ = TypeData.GetTypeData(group).GetMember(nameof(ITestStep.Name))
            .Parameterize(target: plan, source: group, name: "GuardName");
        var path = Path.Combine(temp.Path, "guard-name.TapPlan");
        plan.Save(path);
        var session = new OpenTapSession(new AppSettings { DataDirectory = temp.Path, UseMockVisa = true });
        await session.LoadPlanAsync(path);
        var key = OpenTapParameterBridge.FormatPlanMemberKey("GuardName");
        Assert.True(session.TryGetParameter(key, out var before));
        Assert.Equal(group.Name, before);
        Assert.False(session.TrySetParameter(key, "Different name"));
        Assert.True(session.TryGetParameter(key, out var after));
        Assert.Equal(before, after);
    }

    [Fact]
    public async Task Ambiguous_paths_or_names_do_not_target_the_first_step()
    {
        using var temp = new TempDataDirectory();
        var plan = new TestPlan();
        foreach (var name in new[] { "Group A", "Group B" })
        {
            var group = new TestGroupStep { Name = name };
            group.ChildTestSteps.Add(new TestGroupStep { Name = "Shared" });
            group.ChildTestSteps.Add(new TestGroupStep { Name = "Duplicate" });
            group.ChildTestSteps.Add(new TestGroupStep { Name = "duplicate" });
            plan.ChildTestSteps.Add(group);
        }
        var path = Path.Combine(temp.Path, "ambiguous.TapPlan");
        plan.Save(path);
        var session = new OpenTapSession(new AppSettings { DataDirectory = temp.Path, UseMockVisa = true });
        await session.LoadPlanAsync(path);

        Assert.False(session.TrySetStepEnabled("Shared", false));
        Assert.False(session.TrySetStepEnabled("Group A/duplicate", false));
        Assert.All(session.StepTree.SelectMany(n => n.Children), child => Assert.True(child.Enabled));
        Assert.True(session.TrySetStepEnabled("GROUP B/shared", false));
        Assert.True(session.StepTree[0].Children[0].Enabled);
        Assert.False(session.StepTree[1].Children[0].Enabled);
    }

    [Fact]
    public async Task Guard_edits_cannot_enable_an_authored_disabled_subtree()
    {
        using var temp = new TempDataDirectory();
        var plan = new TestPlan();
        var group = new TestGroupStep { Name = "Inactive", Enabled = false };
        group.ChildTestSteps.Add(new FixtureCleanupStep());
        plan.ChildTestSteps.Add(group);
        var path = Path.Combine(temp.Path, "inactive.TapPlan");
        plan.Save(path);
        var session = new OpenTapSession(new AppSettings { DataDirectory = temp.Path, UseMockVisa = true });
        await session.LoadPlanAsync(path);
        var node = Assert.Single(session.StepTree);
        Assert.False(session.TrySetStepEnabled(node.Path, true));
        Assert.False(session.TrySetParameter(OpenTapParameterBridge.FormatStepMemberKey(node.Id, "Enabled"), "true"));
        Assert.False(node.Enabled);
    }

    [Fact]
    public async Task Existing_true_overrides_do_not_block_an_unchanged_program()
    {
        using var temp = new TempDataDirectory();
        using var client = new OpenTapWorkerClient(new AppSettings { DataDirectory = temp.Path, UseMockVisa = true, CrashEnabled = false });
        await client.LoadStationHealthDemoProgramAsync();
        var safety = Assert.Single(client.StepTree).Children[1];
        var child = Assert.Single(safety.Children);
        foreach (var node in new[] { safety, child })
        {
            var key = OpenTapParameterBridge.FormatStepMemberKey(node.Id, "Enabled");
            Assert.True(await client.TrySetParameterAsync(key, "True"));
            Assert.False(await client.TrySetParameterAsync(key, "false"));
            Assert.True(client.TryGetParameter(key, out var enabled));
            Assert.Equal("true", enabled);
        }
        var outcome = await client.RunAsync();
        Assert.Equal(RunResult.Passed, outcome.Result);
        Assert.Contains(outcome.Steps, step => step.StepId == child.Id && step.Passed);
    }

    [Theory]
    [InlineData("Shutdown", "Cleanup")]
    [InlineData("Shutdown", "Custom teardown")]
    [InlineData("QueryIdentity", "Setup")]
    public async Task Registered_guard_cannot_be_reprogrammed_or_bypassed(string operation, string groupName)
    {
        using var root = new TempDataDirectory();
        var plan = new TestPlan();
        var group = new TestGroupStep { Name = groupName };
        var device = new RegisteredInstrument { Name = "Generator", DriverId = "siglent.sdg2042x", VisaAddress = "MOCK::GEN", Outputs = "fgen" };
        var step = new DeviceOperationStep { Name = "Device guard", Instrument = device, Operation = operation };
        group.ChildTestSteps.Add(step);
        plan.ChildTestSteps.Add(group);
        var member = TypeData.GetTypeData(step).GetMember(nameof(DeviceOperationStep.Operation));
        _ = member.Parameterize(target: plan, source: step, name: "GuardOperation");
        var path = Path.Combine(root.Path, "guard-operation.TapPlan");
        plan.Save(path);
        var session = new OpenTapSession(new AppSettings { DataDirectory = root.Path, UseMockVisa = true });
        await session.LoadPlanAsync(path);
        var parent = Assert.Single(session.StepTree);
        var leaf = Assert.Single(parent.Children);
        var key = OpenTapParameterBridge.FormatStepMemberKey(leaf.Id, nameof(DeviceOperationStep.Operation));
        Assert.True(session.TryGetParameter(key, out var before));
        Assert.Equal(operation, before);
        Assert.True(session.TrySetParameter(key, operation));
        Assert.False(session.TrySetParameter(key, "DmmMeasureVoltageDc"));
        Assert.False(session.TrySetParameter(OpenTapParameterBridge.FormatPlanMemberKey("GuardOperation"), "DmmMeasureVoltageDc"));
        Assert.False(session.TrySetStepEnabled(leaf.Path, false));
        Assert.False(session.TrySetStepEnabled(parent.Path, false));
        Assert.True(session.TryGetParameter(key, out var after));
        Assert.Equal(operation, after);
    }

    [Fact]
    public async Task Physical_intervention_and_its_parent_cannot_be_masked()
    {
        using var directory = new TempDataDirectory();
        var plan = new TestPlan();
        var group = new TestGroupStep { Name = "Fixture" };
        group.ChildTestSteps.Add(new PhysicalInterventionStep { Name = "Interlock", Message = "Isolate", RestorationActionId = "connect", RestorationInstructions = "Reconnect" });
        plan.ChildTestSteps.Add(group);
        var path = Path.Combine(directory.Path, "guard-intervention.TapPlan");
        plan.Save(path);
        var session = new OpenTapSession(new AppSettings { DataDirectory = directory.Path, UseMockVisa = true });
        await session.LoadPlanAsync(path);
        var parent = Assert.Single(session.StepTree);
        var leaf = Assert.Single(parent.Children);
        Assert.False(session.TrySetStepEnabled(leaf.Path, false));
        Assert.False(session.TrySetParameter(OpenTapParameterBridge.FormatStepMemberKey(parent.Id, "Enabled"), "false"));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task Debug_edit_must_preserve_an_enabled_cleanup(bool ancestor, bool parameter)
    {
        using var root = new TempDataDirectory();
        var plan = new TestPlan();
        var group = new TestGroupStep { Name = "Guard parent" };
        var cleanup = new FixtureCleanupStep { Name = "Required cleanup" };
        group.ChildTestSteps.Add(cleanup);
        plan.ChildTestSteps.Add(new PublishBandScalarStep { MetricName = "test.metric", Value = 1, Unit = "V" });
        plan.ChildTestSteps.Add(group);
        var path = Path.Combine(root.Path, "guard-mask.TapPlan");
        plan.Save(path);
        var session = new OpenTapSession(new AppSettings { DataDirectory = root.Path, UseMockVisa = true });
        await session.LoadPlanAsync(path);
        var control = await session.RunAsync();
        Assert.Equal(RunResult.Passed, control.Result);
        Assert.Contains(control.Steps, step => step.StepId == cleanup.Id.ToString() && step.Passed);
        var node = ancestor ? session.StepTree[1] : Assert.Single(session.StepTree[1].Children);
        var applied = parameter ? session.TrySetParameter(OpenTapParameterBridge.FormatStepMemberKey(node.Id, "Enabled"), "false")
            : session.TrySetStepEnabled(node.Path, false);
        var outcome = await session.RunAsync();
        var ran = outcome.Steps.Any(step => step.StepId == cleanup.Id.ToString() && step.Passed);
        Assert.True(!applied && ran, $"admitted={applied} cleanupRan={ran} result={outcome.Result}");
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task External_parameter_cannot_disable_cleanup_or_reference_guard(bool ancestor, bool reference)
    {
        using var root = new TempDataDirectory();
        var plan = new TestPlan();
        var group = new TestGroupStep { Name = "Guard parent" };
        ITestStep guard = reference ? new RequireOperatorReferenceAcceptanceStep() : new FixtureCleanupStep();
        group.ChildTestSteps.Add(guard);
        plan.ChildTestSteps.Add(group);
        var ordinary = new TestGroupStep { Name = "Ordinary" };
        plan.ChildTestSteps.Add(ordinary);
        ITestStep target = ancestor ? group : guard;
        var member = TypeData.GetTypeData(target).GetMember("Enabled");
        _ = member.Parameterize(target: plan, source: target, name: "GuardToggle");
        _ = TypeData.GetTypeData(ordinary).GetMember("Enabled").Parameterize(target: plan, source: ordinary, name: "OrdinaryToggle");
        var path = Path.Combine(root.Path, "guard-parameter.TapPlan");
        plan.Save(path);
        var session = new OpenTapSession(new AppSettings { DataDirectory = root.Path, UseMockVisa = true });
        await session.LoadPlanAsync(path);
        Assert.True(session.TrySetParameter(OpenTapParameterBridge.FormatPlanMemberKey("OrdinaryToggle"), "false"));
        Assert.False(session.StepTree[1].Enabled);
        Assert.True(session.TrySetParameter(OpenTapParameterBridge.FormatPlanMemberKey("OrdinaryToggle"), "true"));
        Assert.True(session.StepTree[1].Enabled);
        var protectedKey = OpenTapParameterBridge.FormatStepMemberKey(target.Id.ToString(), "Enabled");
        Assert.True(session.TryGetParameter(protectedKey, out var before));
        Assert.Equal("true", before);
        Assert.False(session.TrySetStepEnabled(ancestor ? session.StepTree[0].Path : session.StepTree[0].Children[0].Path, false));
        Assert.False(session.TrySetParameter(protectedKey, "false"));
        var editable = session.EnumerateParameters(OpenTapParameterScope.Plan);
        Assert.DoesNotContain(editable, p => p.MemberKey == OpenTapParameterBridge.FormatPlanMemberKey("GuardToggle"));
        Assert.Contains(editable, p => p.MemberKey == OpenTapParameterBridge.FormatPlanMemberKey("OrdinaryToggle"));
        var applied = session.TrySetParameter(OpenTapParameterBridge.FormatPlanMemberKey("GuardToggle"), "false");
        Assert.True(session.TryGetParameter(protectedKey, out var after));
        Assert.True(!applied && before == after, $"aliasApplied={applied} guardEnabled={after}");
    }

    [Theory]
    [InlineData("step")]
    [InlineData("parent")]
    [InlineData("member")]
    [InlineData("group-member")]
    [InlineData("linked")]
    [InlineData("nested")]
    public async Task Isolated_session_cannot_remove_station_cleanup(string edit)
    {
        using var temp = new TempDataDirectory();
        var plan = StationHealthDemoProgramFactory.Create();
        var root = plan.ChildTestSteps[0];
        var measurement = root.ChildTestSteps[0];
        var safety = root.ChildTestSteps[1];
        var shutdown = safety.ChildTestSteps[0];
        if (edit == "linked")
        {
            _ = TypeData.GetTypeData(measurement).GetMember("Enabled").Parameterize(target: plan, source: measurement, name: "ToggleDuty");
            _ = TypeData.GetTypeData(shutdown).GetMember("Enabled").Parameterize(target: plan, source: shutdown, name: "ToggleDuty");
        }
        else if (edit == "nested")
        {
            var nested = TypeData.GetTypeData(shutdown).GetMember("Enabled").Parameterize(target: safety, source: shutdown, name: "SwitchNested");
            _ = nested.Parameterize(target: plan, source: safety, name: "ToggleDuty");
        }
        var path = Path.Combine(temp.Path, "protected.TapPlan");
        plan.Save(path);
        using var client = new OpenTapWorkerClient(new AppSettings
        {
            DataDirectory = temp.Path, UseMockVisa = true, CrashEnabled = false
        });
        await client.LoadPlanAsync(path);
        var safetyNode = Assert.Single(client.StepTree).Children[1];
        var leaf = Assert.Single(safetyNode.Children);
        Assert.True(leaf.Enabled && safetyNode.Enabled);
        var key = OpenTapParameterBridge.FormatPlanMemberKey("ToggleDuty");
        if (edit is "linked" or "nested")
        {
            Assert.True(client.TryGetParameter(key, out var enabled));
            Assert.Equal("true", enabled);
        }
        var changed = edit switch
        {
            "step" => client.TrySetStepEnabled(leaf.Path, false),
            "parent" => client.TrySetStepEnabled(safetyNode.Path, false),
            "member" => client.TrySetParameter(OpenTapParameterBridge.FormatStepMemberKey(leaf.Id, "Enabled"), "false"),
            "group-member" => await client.TrySetParameterAsync(OpenTapParameterBridge.FormatStepMemberKey(safetyNode.Id, "Enabled"), "false"),
            _ => await client.TrySetParameterAsync(key, "false")
        };
        var verdict = await client.RunAsync();
        var cleanupRan = verdict.Steps.Any(s => s.StepId == leaf.Id && s.Passed);
        var reported = verdict.Steps.Any(s => s.StepId == measurement.ChildTestSteps[0].Id.ToString() && s.Passed);
        Assert.True(!changed && cleanupRan && reported && verdict.Result == RunResult.Passed,
            $"edit={edit} changed={changed} cleanupRan={cleanupRan} reported={reported} result={verdict.Result}");
    }
}
