using System.Text.Json;
using System.Xml.Linq;
using HardwareTest.Core.Settings;
using HardwareTest.OpenTap.Host;
using HardwareTest.OpenTap.Plugins.Basic;
using HardwareTest.OpenTap.Plugins.Instruments;
using HardwareTest.Tests.Fixtures;
using OpenTap;
using Xunit;

namespace HardwareTest.Tests.OpenTap;

/// The plans carry the XML that OpenTAP Expressions 1.7.1 writes. The package itself is not installed here,
/// which is the case where OpenTAP drops the expressions on load without an error.
[Collection("OpenTapSerial")]
public sealed class PlanExpressionChecksTests
{
    private const string OnLimit = PlanContractValidator.Codes.ExpressionOnLimit;
    private const string OnSetting = PlanContractValidator.Codes.ExpressionOnSetting;

    [Theory]
    [InlineData("LimitHigh", OnLimit)]
    [InlineData("LimitLow", OnLimit)]
    [InlineData("FailWhenOutOfBand", OnLimit)]
    [InlineData("MaxAgeHours", OnLimit)]
    [InlineData("MaximumErrorSeconds", OnLimit)]
    [InlineData("SeriesCompliance", OnLimit)]
    [InlineData("Formula", OnLimit)]
    [InlineData("ReferenceTolerance", OnLimit)]
    [InlineData("Ripple threshold", OnLimit)]
    [InlineData("Value", OnSetting)]
    [InlineData("Name", OnSetting)]
    public void An_expression_is_an_error_only_where_it_decides_the_verdict(string member, string code)
    {
        using var plan = new ExpressionPlan();
        plan.Express(plan.Band.Id, member);
        var finding = Assert.Single(plan.Validate(), item => item.Code is OnLimit or OnSetting);
        Assert.Equal(code, finding.Code);
        Assert.Equal(code == OnLimit ? PlanContractSeverity.Error : PlanContractSeverity.Warning, finding.Severity);
        Assert.Contains(member, finding.Message, StringComparison.Ordinal);
        Assert.Equal("Group/Band", finding.Path);
        Assert.Equal(plan.Band.Id, finding.Target?.CompiledStepId);
    }

    /// Some programs choose their checks with an expression, so each program says whether that is allowed. An unknown answer counts as no.
    [Theory]
    [InlineData(null, true)]
    [InlineData("", true)]
    [InlineData("Warn", true)]
    [InlineData("block", false)]
    [InlineData(" Block ", false)]
    [InlineData("never", false)]
    public void The_program_decides_whether_an_expression_may_switch_a_step_off(string? rule, bool allowed)
    {
        const string OnEnabled = PlanContractValidator.Codes.ExpressionOnEnabled;
        foreach (var throughGroup in new[] { false, true })
        {
            using var plan = new ExpressionPlan((plan, group, band) =>
            {
                if (throughGroup) _ = TypeData.GetTypeData(band).GetMember("Enabled").Parameterize(group, band, "Check rail 1");
            }, rule: rule);
            plan.Express(throughGroup ? plan.Group.Id : plan.Band.Id, throughGroup ? "Check rail 1" : "Enabled");
            var findings = plan.Validate();
            var finding = Assert.Single(findings, item => item.Code is OnLimit or OnSetting or OnEnabled);
            Assert.Equal((OnEnabled, allowed ? PlanContractSeverity.Warning : PlanContractSeverity.Error), (finding.Code, finding.Severity));
            Assert.Equal(throughGroup, finding.Message.Contains("'Check rail 1'", StringComparison.Ordinal));
            Assert.Equal(rule is "never", findings.Any(item => item.Code == PlanContractValidator.Codes.SidecarExpressionOnEnabled && item.Severity == PlanContractSeverity.Error));
            Assert.DoesNotContain(findings, item => item.Code == PlanContractValidator.Codes.SidecarUnknownProperty);
            Assert.Equal(allowed, !plan.AdmissionFailure()!.Contains(OnEnabled, StringComparison.Ordinal));
            Assert.Null(plan.AdmissionFailure(mock: true));
        }
    }

    /// When this fails, a shipped step has a new setting. If it decides pass or fail, the rule in
    /// PlanExpressionChecks must recognize its name; otherwise add the name to the second list.
    [Fact]
    public void Every_setting_of_the_shipped_steps_is_known_to_decide_the_verdict_or_not()
    {
        _ = ExecutionInstrumentLibrary.EnsureLoaded([]);
        var settings = ShippedSteps().SelectMany(type => type.GetProperties())
            .Where(property => property.SetMethod?.IsPublic == true && property.DeclaringType!.Assembly != typeof(TestStep).Assembly)
            .Select(property => property.Name).Distinct().Order(StringComparer.Ordinal).ToLookup(PlanExpressionChecks.DecidesVerdict);
        Assert.Equal(
        [
            "DwellLimitMs", "FailWhenOutOfBand", "Formula", "LimitHigh", "LimitLow", "MarkerLimitUnit", "MaxAgeHours", "OffsetLimitHigh", "OffsetLimitLow",
            "RefuseOtherPublishers", "SeriesCompliance", "SweepTimeToleranceSeconds", "Threshold"
        ], settings[true]);
        Assert.Equal(
        [
            "AgeHours", "AmplitudeUnit", "Arguments", "AuthoringSection", "BitCount", "CaptureChannels", "CarrierHz", "Channel",
            "CleanupTimeoutMilliseconds", "Count", "DelayAfterCompletionMilliseconds", "Denominator", "DurationSeconds", "Dut", "ElapsedMs", "EventLabel", "EventName",
            "EventValue", "ExclusiveControlConfirmed", "HostDeclaredAvailableChannels", "HostDeclaredDbmCalibrationImpedanceOhms",
            "HostDeclaredRepresentation", "Index", "InputChannel", "InputOhms", "Instrument", "IntervalMs", "MaximumReadinessQueries",
            "MaximumTotalVoltageValues", "Message", "Method", "MetricName", "MockCalPath", "NumberFieldId", "NumberFieldLabel",
            "NumberFieldRequired", "Numerator", "OffsetVolts", "Operation", "Pause", "ProducerStepId", "PublicationPolicy", "PublishSummaries",
            "ReadinessPollIntervalMilliseconds", "ReferenceLevel", "RequiredRepresentation", "RestorationActionId", "RestorationInstructions",
            "ResultSource", "SampleCount", "ScriptedValues", "Skip", "StringFieldDefault", "StringFieldId", "StringFieldLabel", "StringFieldRequired",
            "SweepSeconds", "TimeoutMilliseconds", "Title", "TsSeconds", "UngatedNormalModeConfirmed", "Unit", "Value", "Values",
            "ZeroTriggerDelayAuthorized"
        ], settings[false]);
    }

    /// The device steps need the execution library, which must be loaded before this method is compiled.
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private static IEnumerable<Type> ShippedSteps() =>
        new[] { typeof(FormulaCheckStep), typeof(DeviceOperationStep) }.SelectMany(step => step.Assembly.GetTypes())
            .Where(type => typeof(ITestStep).IsAssignableFrom(type) && !type.IsAbstract);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_group_or_plan_parameter_that_feeds_a_limit_counts_as_that_limit(bool throughPlan)
    {
        using var plan = new ExpressionPlan((plan, group, band) =>
        {
            _ = TypeData.GetTypeData(band).GetMember("LimitHigh").Parameterize(group, band, @"Rail 1 \ Upper (V)");
            if (throughPlan) _ = TypeData.GetTypeData(group).GetMember(@"Rail 1 \ Upper (V)").Parameterize(plan, group, "Ceiling");
        });
        plan.Express(throughPlan ? null : plan.Group.Id, throughPlan ? "Ceiling" : @"Rail 1 \ Upper (V)");
        var finding = Assert.Single(plan.Validate(), item => item.Code is OnLimit or OnSetting);
        Assert.Equal(OnLimit, finding.Code);
        Assert.Contains("'LimitHigh'", finding.Message, StringComparison.Ordinal);
    }

    /// OpenTAP also reads the attribute that its older versions wrote for a plan parameter.
    [Fact]
    public void A_plan_parameter_written_by_an_older_OpenTAP_counts_as_that_limit()
    {
        using var plan = new ExpressionPlan((plan, group, band) => TypeData.GetTypeData(band).GetMember("LimitHigh").Parameterize(plan, band, "Ceiling"));
        plan.Express(null, "Ceiling");
        var text = File.ReadAllText(plan.Path);
        Assert.Contains(" Parameter=\"Ceiling\"", text, StringComparison.Ordinal);
        File.WriteAllText(plan.Path, text.Replace(" Parameter=\"Ceiling\"", " external=\"Ceiling\"", StringComparison.Ordinal));
        Assert.Equal(OnLimit, Assert.Single(plan.Validate(), item => item.Code is OnLimit or OnSetting).Code);
    }

    [Theory]
    [InlineData("a step", "LimitHigh", OnLimit, "Shared/Group/Band")]
    [InlineData("a step", "Value", OnSetting, "Shared/Group/Band")]
    [InlineData("its plan", "Ceiling", OnLimit, "Shared")]
    [InlineData("the reference", "Ceiling", OnLimit, "Shared")]
    [InlineData("a plan that it refers to", "LimitHigh", OnLimit, "Shared/Inner/Group/Band")]
    public void Expressions_of_a_referenced_plan_count_like_those_of_the_plan(string on, string member, string code, string path)
    {
        using var shared = new ExpressionPlan((plan, group, band) =>
        {
            if (member == "Ceiling") _ = TypeData.GetTypeData(band).GetMember("LimitHigh").Parameterize(plan, band, "Ceiling");
        }, shutdown: false);
        if (on != "the reference") shared.Express(on == "its plan" ? null : shared.Band.Id, member);
        using var middle = new ExpressionPlan((plan, _, _) => plan.ChildTestSteps.Insert(0, Reference("Inner", shared.Path)), shutdown: false);
        using var plan = new ExpressionPlan((plan, _, _) => plan.ChildTestSteps.Insert(0, Reference("Shared", on == "a plan that it refers to" ? middle.Path : shared.Path)));
        if (on == "the reference") plan.Express(TestPlan.Load(plan.Path).ChildTestSteps[0].Id, member);

        var finding = Assert.Single(plan.Validate(), item => item.Code is OnLimit or OnSetting);
        Assert.Equal((code, path), (finding.Code, finding.Path));
        Assert.Contains(code == OnLimit ? OnLimit : PlanContractValidator.Codes.ExpressionsNotLoaded, plan.AdmissionFailure(), StringComparison.Ordinal);
        Assert.Null(plan.AdmissionFailure(mock: true));
    }

    [Fact]
    public void A_referenced_plan_without_expressions_can_run()
    {
        using var shared = new ExpressionPlan(shutdown: false);
        using var plan = new ExpressionPlan((plan, _, _) => plan.ChildTestSteps.Insert(0, Reference("Shared", shared.Path)));
        Assert.DoesNotContain(plan.Validate(), item => item.Code.StartsWith("EXPRESSION", StringComparison.Ordinal));
        Assert.Null(plan.AdmissionFailure());
    }

    /// OpenTAP gives the steps of a referenced plan new IDs when the plan already has theirs, so the file of that plan names other ones.
    [Theory]
    [InlineData("a second reference", "First/Group", "Second/Group")]
    [InlineData("a copy of the group after it", "First/Group")]
    [InlineData("a copy of the group before it", "First/Group")]
    public void An_expression_in_a_referenced_plan_is_found_when_its_steps_got_new_ids(string other, params string[] expected)
    {
        using var shared = new ExpressionPlan((_, group, band) => TypeData.GetTypeData(band).GetMember("LimitHigh").Parameterize(group, band, "Ceiling"), shutdown: false);
        shared.Express(shared.Group.Id, "Ceiling");
        using var plan = new ExpressionPlan((plan, group, _) =>
        {
            plan.ChildTestSteps.Insert(other == "a copy of the group before it" ? 1 : 0, Reference("First", shared.Path));
            if (other == "a second reference") plan.ChildTestSteps.Insert(1, Reference("Second", shared.Path));
            else group.Id = shared.Group.Id; // The copy has no expression.
        });

        var findings = plan.Validate().Where(item => item.Code is OnLimit or OnSetting).ToArray();
        Assert.Equal(expected.Select(path => (OnLimit, (string?)path)), findings.Select(item => (item.Code, item.Path)));
        Assert.All(findings, item => Assert.Contains("'LimitHigh'", item.Message, StringComparison.Ordinal));
        Assert.Contains(OnLimit, plan.AdmissionFailure(), StringComparison.Ordinal);

        // The finding must name the step that was loaded, or the editor cannot go to it.
        var loaded = TestPlan.Load(plan.Path);
        var paths = OpenTapStepTree.CapturePaths(loaded);
        var found = new List<PlanContractFinding>();
        using (var file = File.OpenRead(plan.Path)) PlanExpressionChecks.Analyze(file, loaded, program: null, executing: false, found);
        Assert.Equal(expected, found.Where(item => item.Code == OnLimit).Select(item => paths[item.Target!.CompiledStepId!.Value.ToString()]));
    }

    /// OpenTAP finds the referenced plan next to the plan or in the working folder, so these checks must read the same file.
    [Theory]
    [InlineData("<TestPlanDir>/")]
    [InlineData("")]
    public void A_referenced_plan_with_a_relative_path_is_read_too(string prefix)
    {
        using var shared = new ExpressionPlan(shutdown: false);
        shared.Express(shared.Band.Id, "LimitHigh");
        using var plan = new ExpressionPlan((plan, _, _) => plan.ChildTestSteps.Insert(0, Reference("Shared", shared.Path)));
        var name = $"shared-{Guid.NewGuid():N}.TapPlan";
        var beside = Path.Combine(prefix.Length == 0 ? Environment.CurrentDirectory : Path.GetDirectoryName(plan.Path)!, name);
        File.Copy(shared.Path, beside);
        try
        {
            File.WriteAllText(plan.Path, File.ReadAllText(plan.Path).Replace(shared.Path, new XText(prefix + name).ToString(), StringComparison.Ordinal));
            Assert.Contains(name, File.ReadAllText(plan.Path), StringComparison.Ordinal);
            Assert.Equal((OnLimit, "Shared/Group/Band"), plan.Validate().Where(item => item.Code is OnLimit or OnSetting).Select(item => (item.Code, item.Path!)).Single());
        }
        finally { File.Delete(beside); }
    }

    /// OpenTAP gives the steps new IDs when two steps refer to the same plan. The package lists its expressions in a
    /// setting that it adds to the loaded step, which this test does in its place.
    [Fact]
    public void Expressions_that_were_loaded_are_not_reported_as_ignored()
    {
        using var shared = new ExpressionPlan(shutdown: false);
        shared.Express(shared.Band.Id, "LimitHigh");
        using var plan = new ExpressionPlan((plan, _, _) =>
        {
            plan.ChildTestSteps.Insert(0, Reference("First", shared.Path));
            plan.ChildTestSteps.Insert(1, Reference("Second", shared.Path));
        });
        Assert.Contains(PlanContractValidator.Codes.ExpressionsNotLoaded, plan.AdmissionFailure(), StringComparison.Ordinal);

        var loaded = TestPlan.Load(plan.Path);
        var bands = loaded.ChildTestSteps.Take(2).Select(reference => reference.ChildTestSteps[0].ChildTestSteps[0]).ToArray();
        Assert.NotEqual(bands[0].Id, bands[1].Id);
        foreach (var band in bands) AddLoaded(band, "LimitHigh");
        Assert.Equal([(OnLimit, "First/Group/Band"), (OnLimit, "Second/Group/Band")], Analyze(plan.Path, loaded));
    }

    /// The package decides how it writes its expressions, so what it loaded counts too.
    [Fact]
    public void A_loaded_expression_that_the_file_does_not_show_is_judged()
    {
        using var plan = new ExpressionPlan();
        var loaded = TestPlan.Load(plan.Path);
        AddLoaded(loaded.ChildTestSteps[0].ChildTestSteps[0], "LimitHigh");
        Assert.Equal([(OnLimit, "Group/Band")], Analyze(plan.Path, loaded));
    }

    private static void AddLoaded(ITestStep step, string member)
    {
        var list = new DynamicMember { Name = "OpenTap.Expressions", TypeDescriptor = TypeData.FromType(typeof(object)), DeclaringType = TypeData.FromType(typeof(PublishBandScalarStep)), Readable = true, Writable = true };
        DynamicMember.AddDynamicMember(step, list);
        list.SetValue(step, new[] { new LoadedExpression(member) });
    }

    private static IEnumerable<(string, string?)> Analyze(string path, TestPlan loaded)
    {
        var findings = new List<PlanContractFinding>();
        using (var file = File.OpenRead(path)) PlanExpressionChecks.Analyze(file, loaded, program: null, executing: true, findings);
        return findings.Select(finding => (finding.Code, finding.Path));
    }

    [Fact]
    public void Same_parameter_name_in_another_scope_is_not_confused_with_a_limit()
    {
        using var plan = new ExpressionPlan((plan, group, band) =>
        {
            _ = TypeData.GetTypeData(band).GetMember("Value").Parameterize(group, band, "Reading");
            _ = TypeData.GetTypeData(band).GetMember("LimitHigh").Parameterize(plan, band, "Reading");
        });
        plan.Express(plan.Group.Id, "Reading");
        Assert.Equal(OnSetting, Assert.Single(plan.Validate(), item => item.Code is OnLimit or OnSetting).Code);
    }

    [Fact]
    public void A_plan_without_expressions_has_no_expression_findings()
    {
        using var plan = new ExpressionPlan();
        Assert.DoesNotContain(plan.Validate(), item => item.Code.StartsWith("EXPRESSION", StringComparison.Ordinal));
        Assert.Null(plan.AdmissionFailure());
    }

    [Theory]
    [InlineData("LimitHigh", OnLimit)]
    // Without the package the stored value would be used for every run, so even a harmless setting is refused.
    [InlineData("Value", PlanContractValidator.Codes.ExpressionsNotLoaded)]
    public void A_physical_run_is_refused_before_it_starts(string member, string code)
    {
        using var plan = new ExpressionPlan();
        plan.Express(plan.Band.Id, member);
        // OpenTAP itself loads and passes this plan with the stored value.
        Assert.Equal(Verdict.Pass, TestPlan.Load(plan.Path).Execute().Verdict);
        Assert.Contains(code, plan.AdmissionFailure(), StringComparison.Ordinal);
        Assert.Null(plan.AdmissionFailure(mock: true));
        Assert.Contains(plan.Validate(), item => item.Code == PlanContractValidator.Codes.ExpressionsNotLoaded
            && item.Severity == PlanContractSeverity.Warning);
    }

    private sealed record LoadedExpression(string Member);

    private static ITestStep Reference(string name, string planPath)
    {
        OpenTapPluginSearch.SearchSerialized();
        var step = (ITestStep)TypeData.GetTypeData("OpenTap.Plugins.BasicSteps.TestPlanReference").CreateInstance([]);
        step.Name = name;
        var file = TypeData.GetTypeData(step).GetMember("Filepath");
        var path = (MacroString)file.GetValue(step);
        path.Text = planPath;
        file.SetValue(step, path);
        return step;
    }

    private sealed class ExpressionPlan : IDisposable
    {
        private readonly TempDataDirectory _root = new();
        public PublishBandScalarStep Band { get; } = new() { Name = "Band", Value = 5, LimitLow = 1, LimitHigh = 9 };
        public TestGroupStep Group { get; } = new() { Name = "Group" };
        public string Path { get; }

        private readonly ProgramSidecar _program;

        public ExpressionPlan(Action<TestPlan, TestGroupStep, PublishBandScalarStep>? edit = null, bool shutdown = true, string? rule = null)
        {
            _program = new() { ExpressionOnEnabled = rule };
            Path = System.IO.Path.Combine(_root.Path, "expressions.TapPlan");
            var instrument = new MockDmmInstrument { Name = "DMM" };
            var plan = new TestPlan();
            plan.ChildTestSteps.Add(Group);
            Group.ChildTestSteps.Add(Band);
            if (shutdown) plan.ChildTestSteps.Add(new SafeShutdownStep { Name = "Shutdown", Instrument = instrument });
            edit?.Invoke(plan, Group, Band);
            plan.Save(Path);
            File.WriteAllText(System.IO.Path.ChangeExtension(Path, ".program.json"), JsonSerializer.Serialize(_program, ProgramCatalogJsonContext.Default.ProgramSidecar));
        }

        public void Express(Guid? owner, string member)
        {
            var document = XDocument.Load(Path);
            var target = owner is null ? document.Root! : document.Descendants("TestStep").Single(step => (Guid?)step.Attribute("Id") == owner);
            target.Add(new XElement("OpenTap.Expressions", new XElement("ExpressionObject", new XElement("Member", member), new XElement("Expression", "4 + 1"))));
            document.Save(Path);
        }

        public IReadOnlyList<PlanContractFinding> Validate() => PlanContractValidator.ValidateFile(Path).Findings;

        public string? AdmissionFailure(bool mock = false)
        {
            var sidecar = System.IO.Path.ChangeExtension(Path, ".program.json");
            var loaded = TestPlan.Load(Path);
            var admission = PlanExecutionAdmission.ForFile(Path, File.ReadAllBytes(Path), File.ReadAllBytes(sidecar), _program, loaded);
            admission.BindGeneration(loaded, 1);
            using var station = PhysicalAdmissionFixture.Create(_root.Path, Path, sidecar);
            return Record.Exception(() => admission.ValidateBeforeExecution(loaded, new AppSettings { UseMockVisa = mock },
                new DutIdentity("DUT") { OperatorName = "Operator" }, station.Policy, 1, 1, PlanExecutionAdmission.SelectionDigest(loaded)))?.Message;
        }

        public void Dispose() => _root.Dispose();
    }
}
