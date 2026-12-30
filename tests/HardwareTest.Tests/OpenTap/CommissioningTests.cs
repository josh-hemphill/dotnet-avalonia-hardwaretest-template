using System.Text;
using System.Text.Json;
using HardwareTest.Core.Reporting;
using HardwareTest.Core.Runs;
using HardwareTest.Core.Serialization;
using HardwareTest.Core.Settings;
using HardwareTest.OpenTap.Host;
using HardwareTest.OpenTap.Plugins.Basic;
using HardwareTest.OpenTap.Plugins.Instruments;
using HardwareTest.OpenTap.Plugins.Mixins;
using HardwareTest.Tests.Fixtures;
using HardwareTest.Tests.Time;
using OpenTap;
using Xunit;

namespace HardwareTest.Tests.OpenTap;

[Collection("OpenTapSerial")]
public sealed class CommissioningTests
{
    private const string Address = "GPIB0::7::INSTR";
    private const string Driver = "keysight.34980a";
    public CommissioningTests() => _ = PublishedLibraryMetadataFixture.Assembly;

    [Fact]
    public void Native_preflight_checks_unused_routes_without_enabled_steps_or_transport()
    {
        using var temp = new TempDataDirectory();
        var path = Path.Combine(temp.Path, "empty.TapPlan");
        new TestPlan().Save(path);
        var settings = new AppSettings();
        PlanContractReport Validate(NativeGpibEndpoint item)
        {
            settings.NativeGpibEndpoints = [new("GPIB0::8::INSTR"), item];
            return PlanContractValidator.ValidateFile(path, new() { Settings = settings, ValidateNativeInventory = true });
        }

        var route = new NativeGpibEndpoint(Address, DriverId: Driver, Commissioning: StationPilotHelperTests.LargeInventory());
        Assert.DoesNotContain(Validate(route).Findings, f => f.Code is "NATIVE_INVENTORY" or "PLAN_LOAD_FAILED");
        foreach (var invalid in new[] { route with { Commissioning = "{" }, route with { DriverId = "" }, route with { Commissioning = "" },
            route with { DriverId = "unknown" }, route with { Address = "GPIB0::8::INSTR" }, route with { MaxMessageBytes = 0 } })
        {
            Assert.Contains(Validate(invalid).Findings, f => f.Code == "NATIVE_INVENTORY" && f.Severity == PlanContractSeverity.Error);
        }
    }

    [Fact]
    public void Native_preflight_composes_selected_program_and_checks_channel_membership_without_opening()
    {
        using var temp = new TempDataDirectory();
        var path = Path.Combine(temp.Path, "router.TapPlan");
        var plan = new TestPlan();
        var step = new DeviceOperationStep
        {
            Instrument = new RegisteredInstrument { Name = "Mux", DriverId = Driver, VisaAddress = "GPIB0::5::INSTR" },
            Operation = "SwitchChannelIsClosed",
            Arguments = "channel=300",
        };
        _ = OpenTapMixinAttach.AttachPresentation(step, "Mux", PresentationDisplayRoles.Scalar, "");
        plan.ChildTestSteps.Add(step);
        plan.ChildTestSteps.Add(new SafeShutdownStep());
        plan.Save(path);
        var settings = new AppSettings
        {
            PlanSlotOverrides =
            [
                new() { PlanId = "other", SlotName = "Mux", Resource = "GPIB0::6::INSTR" },
                new() { PlanId = "ROUTER", SlotName = "Mux", Resource = Address },
            ],
            NativeGpibEndpoints = [new(Address, DriverId: Driver, Commissioning: StationPilotHelperTests.LargeInventory())],
        };
        PlanContractReport Validate(bool native = true)
        {
            return PlanContractValidator.ValidateFile(path, new PlanContractOptions
            {
                Settings = settings,
                ValidateNativeInventory = native,
                LoadInstrumentLibrary = true,
            });
        }

        var previous = RegisteredDevices.Connector;
        var calls = 0;
        RegisteredDevices.Connector = _ => { calls++; throw new InvalidOperationException("Physical connector invoked during preflight."); };
        try
        {
            var valid = Validate();
            Assert.False(valid.HasErrors, string.Join(" / ", valid.Findings.Select(f => f.Message)));
            Assert.DoesNotContain(valid.Findings, f => f.Code == "DEVICE_STATION_UNRESOLVED");
            Assert.Contains(Validate(false).Findings, f => f.Code == "DEVICE_STATION_UNRESOLVED" && f.Severity == PlanContractSeverity.Warning);
            step.Arguments = "channel=301";
            plan.Save(path);
            Assert.Contains(Validate().Findings, f => f.Code == "DEVICE_CONFIGURATION" && f.Message.Contains("34980A", StringComparison.Ordinal));
            settings.NativeGpibEndpoints = [new(Address)];
            Assert.Contains(Validate().Findings, f => f.Code == "DEVICE_STATION_UNRESOLVED" && f.Severity == PlanContractSeverity.Error);
            settings.PlanSlotOverrides.Clear();
            Assert.Contains(Validate().Findings, f => f.Code == "DEVICE_CONFIGURATION");
            Assert.Equal(0, calls);
        }
        finally { RegisteredDevices.Connector = previous; }
    }

    [Fact]
    public void Legacy_visa_slots_must_also_resolve_on_a_commissioned_board()
    {
        using var temp = new TempDataDirectory();
        var path = Path.Combine(temp.Path, "legacy.TapPlan");
        var plan = new TestPlan();
        var dmm = new MockDmmInstrument { Name = "Dmm", VisaAddress = "GPIB0::6::INSTR" };
        plan.ChildTestSteps.Add(new IdentityCheckStep { Instrument = dmm });
        plan.ChildTestSteps.Add(new SafeShutdownStep { Instrument = dmm });
        plan.Save(path);
        var settings = new AppSettings { NativeGpibEndpoints = [new(Address)] };
        var options = new PlanContractOptions { Settings = settings, ValidateNativeInventory = true };
        Assert.Contains(PlanContractValidator.ValidateFile(path, options).Findings, f => f.Code == "DEVICE_STATION_BINDING");
        settings.PlanSlotOverrides.Add(new() { PlanId = "legacy", SlotName = "Dmm", Resource = Address });
        Assert.DoesNotContain(PlanContractValidator.ValidateFile(path, options).Findings, f => f.Code is "DEVICE_STATION_BINDING" or "PLAN_LOAD_FAILED");
    }

    [Theory]
    [InlineData(null)]
    [InlineData(5000)]
    [InlineData(30000)]
    public void Legacy_visa_slots_cannot_silently_drop_a_station_io_timeout(int? timeout)
    {
        using var temp = new TempDataDirectory();
        var path = Path.Combine(temp.Path, "legacy.TapPlan");
        var plan = new TestPlan();
        const string authored = "GPIB0::6::INSTR";
        var meter = new MockDmmInstrument { Name = "Dmm", VisaAddress = authored };
        plan.ChildTestSteps.Add(new IdentityCheckStep { Instrument = meter });
        plan.ChildTestSteps.Add(new SafeShutdownStep { Instrument = meter });
        plan.Save(path);
        var settings = new AppSettings
        {
            NativeGpibEndpoints = [new(Address, IoTimeoutMilliseconds: timeout)],
            PlanSlotOverrides = [new() { PlanId = "legacy", SlotName = "Dmm", Resource = Address }],
        };
        var context = StationDeviceContext.ForDeployment("legacy", settings);
        var result = PlanContractValidator.ValidateFile(path, new() { Settings = settings, ValidateNativeInventory = true });
        var slot = Assert.Single(InstrumentSlotCollector.FromPlan(plan, context, "legacy"));
        Assert.False(meter.IsConnected);
        Assert.Equal(authored, meter.VisaAddress);
        if (timeout is null)
        {
            Assert.DoesNotContain(result.Findings, f => f.Code is "DEVICE_STATION_BINDING" or "PLAN_LOAD_FAILED");
            Assert.Empty(slot.ConfigurationIssue);
            Assert.Equal(Address, slot.ResourceName);
            using var applied = PlanDeviceOverlay.Apply(plan, context);
            Assert.Equal(Address, meter.VisaAddress);
        }
        else
        {
            var error = Assert.Throws<ArgumentException>(() => PlanDeviceOverlay.Apply(plan, context));
            Assert.Contains("Dmm", error.Message, StringComparison.Ordinal);
            Assert.Contains("ioTimeoutMilliseconds", error.Message, StringComparison.Ordinal);
            Assert.Equal(error.Message, slot.ConfigurationIssue);
            Assert.Contains(result.Findings, f => f.Code == "DEVICE_STATION_BINDING"
                && f.Severity == PlanContractSeverity.Error && f.Message == error.Message);
        }
        Assert.False(meter.IsConnected);
        Assert.Equal(authored, meter.VisaAddress);
    }

    [Fact]
    public void Passive_preflight_rejects_unbound_hp3497a_inputs()
    {
        using var temp = new TempDataDirectory();
        var path = Path.Combine(temp.Path, "inputs.TapPlan");
        var plan = new TestPlan();
        var step = new DeviceOperationStep
        {
            Instrument = new RegisteredInstrument { Name = "Input", DriverId = "keysight.hp3497a", VisaAddress = Address },
            Operation = "DataAcquisitionMeasureVoltageDc",
            Arguments = "channel=1",
        };
        plan.ChildTestSteps.Add(step);
        const string inventory = """{"option001":true,"normalDvmRoutingConfirmed":true,"inputs":[{"channel":1,"slot":0,"local":0,"module":"Option010","compensation":"None"}]}""";
        var settings = new AppSettings { NativeGpibEndpoints = [new(Address, DriverId: "keysight.hp3497a", Commissioning: inventory)] };
        var options = new PlanContractOptions { Settings = settings, ValidateNativeInventory = true };
        plan.Save(path);
        Assert.DoesNotContain(PlanContractValidator.ValidateFile(path, options).Findings,
            f => f.Code is "DEVICE_CONFIGURATION" or "DEVICE_STATION_UNRESOLVED" or "NATIVE_INVENTORY" or "PLAN_LOAD_FAILED");
        step.Arguments = "channel=2";
        plan.Save(path);
        Assert.Contains(PlanContractValidator.ValidateFile(path, options).Findings,
            f => f.Code == "DEVICE_CONFIGURATION" && f.Message.Contains("HP 3497A", StringComparison.Ordinal));
    }

    private static ResultTable Publication(CommissioningKey key, bool marker = false)
    {
        var claims = JsonSerializer.Serialize(new Dictionary<string, string>
        {
            ["Endpoint"] = key.Endpoint,
            ["DriverId"] = key.DriverId,
            [CommissioningKey.DigestClaim] = key.Sha256,
        });
        return new(marker ? InstrumentResultTables.Quantity : InstrumentResultTables.Boolean,
            marker ? [new("Value", new[] { -42.75 }), new("Unit", new[] { "Dbv" }), new("UnitSymbol", new[] { "dBV" }), new("Status", new[] { "Valid" })]
                : [new("Value", new[] { true })],
            [new ResultParameter("SchemaVersion", 1), new ResultParameter("PublicationId", Guid.NewGuid().ToString("D")),
                new ResultParameter("Operation", marker ? "SpectrumAnalyzerMarkerY" : "SwitchChannelIsClosed"),
                new ResultParameter("HardwareTestDriverId", key.DriverId), new ResultParameter("EndpointAddress", key.Endpoint),
                new ResultParameter("HostDeclaredCommissioning", claims), new ResultParameter("HardwareTestHostCommissioning", CommissioningKey.Prefix + key.Sha256)]);
    }

    [Fact]
    public async Task Publication_round_trips_exact_inventory_once_per_key_in_saved_run_report_and_csv()
    {
        using var temp = new TempDataDirectory();
        var now = DateTimeOffset.UtcNow;
        var run = new TestRunRecord { RunId = "large", PlanName = "Router", StartedAt = now, CompletedAt = now, Result = RunResult.Passed };
        var export = new OpenTapFileResultExporter(temp.Path);
        var listener = new ProgressResultListener(null, run.Samples, [], [], [], (_, _, _, _, _) => { }, (_, _) => null,
            new TestPlan(), new FakeClock(now), export: export, definitions: run.Commissioning, uses: run.CommissioningUses);
        var original = StationPilotHelperTests.LargeInventory();
        var changed = original + "\r\n  ";
        export.Start();
        try
        {
            foreach (var (endpoint, text) in new[] { (Address, original), (Address, original), (Address, changed), ("GPIB0::9::INSTR", original) })
            {
                var key = new CommissioningKey(endpoint, Driver, CommissioningKey.Digest(text));
                listener.RegisterCommissioning(key, text);
                listener.OnResultPublished(Guid.NewGuid(), Publication(key));
            }
        }
        finally { export.Close(); }
        Assert.Null(listener.InstrumentPublicationError);
        Assert.Equal(4, run.Samples.Count);
        Assert.All(run.Samples, sample => Assert.True(sample.IsScalar));
        Assert.Equal(3, run.Commissioning.Count);
        Assert.Equal(4, run.CommissioningUses.Count);
        var store = new FileRunStore(temp.RunsDirectory);
        await store.SaveAsync(run);
        var saved = (await store.LoadAsync(run.RunId))!;
        var resolved = CommissioningKey.Resolve(saved);
        Assert.Equal(3, resolved.Count);
        var entry = saved.Commissioning[0];
        Assert.Equal(original, resolved[entry.Key]);
        Assert.Equal(changed, resolved[saved.Samples[2].InstrumentResult!.Commissioning!]);

        var index = File.ReadAllLines(Path.Combine(temp.Path, "InstrumentComponents.Commissioning.csv"));
        Assert.Equal(4, index.Length);
        foreach (var row in index.Skip(1))
        {
            var fields = row.Split(',');
            var definition = CommissioningEvidence.FromCsv(fields[1], fields[2], fields[3], fields[4], fields[5]);
            Assert.Equal(resolved[definition.Key], definition.Definition);
            Assert.Equal(Encoding.UTF8.GetBytes(resolved[definition.Key]), Convert.FromBase64String(fields[5]));
            _ = Assert.Throws<InvalidDataException>(() => CommissioningEvidence.FromCsv(fields[1], fields[2], fields[3], fields[4], "YQ=="));
        }
        var csv = File.ReadAllText(Path.Combine(temp.Path, "InstrumentComponents.Publications.csv"));
        Assert.Contains(entry.Key.Sha256, csv, StringComparison.Ordinal);
        Assert.DoesNotContain("Hp34922A", csv, StringComparison.Ordinal);

        using var reports = new TypstReportService(store, new AppSettings { EmbedPlotsInReport = false });
        Assert.NotEmpty(await reports.CompileReportAsync(saved, ReportKinds.Status));
        foreach (var bad in new CommissioningEvidence?[] { null, entry with { Definition = null }, entry with { Definition = changed },
            entry with { Version = 2 }, entry with { Key = entry.Key with { Endpoint = "other" } } })
        {
            saved.Commissioning[0] = bad!;
            _ = await Assert.ThrowsAsync<InvalidDataException>(() => store.SaveAsync(saved));
            _ = await Assert.ThrowsAsync<InvalidDataException>(() => reports.CompileReportAsync(saved, ReportKinds.Certification));
        }
        saved.Commissioning[0] = entry;
        var path = Path.Combine(store.GetRunDirectory(run.RunId), "run.json");
        var originalJson = File.ReadAllText(path);
        foreach (var sample in saved.Samples.Take(2))
        {
            var previous = sample.InstrumentResult;
            sample.InstrumentResult = null;
            _ = await Assert.ThrowsAsync<InvalidDataException>(() => reports.CompileReportAsync(saved, ReportKinds.Certification));
            sample.InstrumentResult = previous;
        }
        var damaged = System.Text.Json.Nodes.JsonNode.Parse(originalJson)!;
        Assert.True(damaged["samples"]![0]!.AsObject().Remove("instrumentResult"));
        File.WriteAllText(path, damaged.ToJsonString());
        _ = await Assert.ThrowsAsync<InvalidDataException>(() => store.LoadAsync(run.RunId));
        File.WriteAllText(path, originalJson.Replace("Hp34922A", "Hp34937A", StringComparison.Ordinal));
        _ = await Assert.ThrowsAsync<InvalidDataException>(() => store.LoadAsync(run.RunId));
    }

    [Theory]
    [InlineData("step")]
    [InlineData("publication")]
    [InlineData("producer")]
    [InlineData("legacy")]
    [InlineData("missing-execution")]
    [InlineData("unknown-execution")]
    [InlineData("missing-owner")]
    [InlineData("missing-command")]
    [InlineData("missing-link")]
    public async Task Commissioning_cannot_be_reassigned_to_another_step_during_load_or_certification(string mismatch)
    {
        using var temp = new TempDataDirectory();
        var now = DateTimeOffset.UtcNow;
        var run = new TestRunRecord { RunId = "ownership", PlanName = "Router", StartedAt = now, CompletedAt = now, Result = RunResult.Passed };
        var listener = new ProgressResultListener(null, run.Samples, [], [], [], (_, _, _, _, _) => { }, (_, _) => null,
            new TestPlan(), new FakeClock(now), definitions: run.Commissioning, uses: run.CommissioningUses);
        var first = Guid.NewGuid();
        var second = Guid.NewGuid();
        var text = StationPilotHelperTests.LargeInventory();
        var key = new CommissioningKey(Address, Driver, CommissioningKey.Digest(text));
        var read = new CommissioningUse(key, Guid.NewGuid(), first, null);
        var command = new CommissioningUse(key with { Endpoint = "GPIB0::9::INSTR" }, Guid.NewGuid(), second, null);
        listener.RegisterCommissioning(key, text);
        listener.OnResultPublished(read.StepRunId, Publication(key));
        var row = Assert.Single(run.Samples);
        row.StepRunId = read.StepRunId;
        row.ProducerStepId = first;
        run.CommissioningUses[0] = run.CommissioningUses[0] with { StepId = first };
        run.Commissioning.Add(new(1, command.Key, text));
        run.CommissioningUses.AddRange([read, command]);
        run.Steps.Add(new() { StepId = first.ToString(), Commissioning = read });
        run.Steps.Add(new() { StepId = second.ToString(), Commissioning = command });
        run.Samples.Add(new() { StepRunId = command.StepRunId, ProducerStepId = second });

        var store = new FileRunStore(temp.RunsDirectory);
        await store.SaveAsync(run);
        var saved = (await store.LoadAsync(run.RunId))!;
        switch (mismatch)
        {
            case "step": saved.Steps[0].Commissioning = saved.Steps[1].Commissioning; break;
            case "publication": saved.CommissioningUses[0] = saved.CommissioningUses[0] with { StepId = second }; break;
            case "producer": saved.Samples[0].ProducerStepId = second; break;
            case "legacy": saved.Samples[1].ProducerStepId = first; break;
            case "missing-execution": saved.Samples[1].StepRunId = null; break;
            case "unknown-execution": saved.Samples[1].StepRunId = Guid.NewGuid(); break;
            case "missing-owner": saved.Samples[1].ProducerStepId = null; break;
            case "missing-command": saved.CommissioningUses[2] = command with { StepId = null }; break;
            case "missing-link": saved.Steps[1].Commissioning = null; break;
        }
        using var reports = new TypstReportService(store, new AppSettings());
        _ = await Assert.ThrowsAsync<InvalidDataException>(() => reports.CompileReportAsync(saved, ReportKinds.Certification));
        var path = Path.Combine(store.GetRunDirectory(run.RunId), "run.json");
        File.WriteAllText(path, JsonSerializer.Serialize(saved, AppJsonContext.Default.TestRunRecord));
        _ = await Assert.ThrowsAsync<InvalidDataException>(() => store.LoadAsync(run.RunId));
    }

    [Fact]
    public async Task Suite_regeneration_preserves_child_boundaries_for_reused_step_ids_and_repeated_attempts()
    {
        using var temp = new TempDataDirectory();
        var now = DateTimeOffset.UtcNow;
        var producer = Guid.NewGuid();
        var text = StationPilotHelperTests.LargeInventory();
        var key = new CommissioningKey(Address, Driver, CommissioningKey.Digest(text));
        var first = new CommissioningUse(key, Guid.NewGuid(), producer, null);
        var last = first with { StepRunId = Guid.NewGuid() };
        var commissioned = new TestRunRecord
        {
            RunId = "switch",
            PlanName = "Switch",
            StartedAt = now,
            CompletedAt = now,
            Result = RunResult.Passed,
            Commissioning = [new(1, key, text)],
            CommissioningUses = [first, last],
            Steps = [new() { StepId = producer.ToString(), Commissioning = last }],
            Samples = [new() { StepRunId = first.StepRunId, ProducerStepId = producer }, new() { StepRunId = last.StepRunId, ProducerStepId = producer }],
        };
        var historical = new TestRunRecord
        {
            RunId = "old",
            PlanName = "Old plan",
            StartedAt = now,
            CompletedAt = now,
            Result = RunResult.Passed,
            Steps = [new() { StepId = producer.ToString() }],
            Samples = [new() { ProducerStepId = producer }],
        };
        var suite = new SuiteRunRecord
        {
            SuiteRunId = "switch-suite",
            SuiteName = "Fixture",
            StartedAt = now,
            CompletedAt = now,
            Result = RunResult.Passed,
            PlanRuns = [historical, commissioned],
        };
        var store = new FileRunStore(temp.RunsDirectory);
        using var reports = new TypstReportService(store, new AppSettings { EmbedPlotsInReport = false });
        Assert.True(File.Exists(await reports.GenerateSuitePdfAsync(suite)));
        var saved = (await store.LoadAsync(suite.SuiteRunId))!;
        Assert.NotEmpty(await reports.CompileReportAsync(saved, ReportKinds.Certification));
        var scopes = saved.SuiteCommissioningScopes!;
        Assert.Equal(2, scopes.Count);
        var original = scopes[0];
        scopes[0] = original with { RunId = scopes[1].RunId };
        _ = Assert.Throws<InvalidDataException>(() => CommissioningKey.Resolve(saved));
        foreach (var count in new[] { -1, 0, int.MaxValue })
        {
            scopes[0] = original with { Samples = count };
            _ = Assert.Throws<InvalidDataException>(() => CommissioningKey.Resolve(saved));
        }
        commissioned.Samples[0].StepRunId = null;
        _ = await Assert.ThrowsAsync<InvalidDataException>(() => reports.GenerateSuitePdfAsync(suite));
    }

    internal static async Task VerifyCompositeAsync(TempDataDirectory temp, OpenTapRunSummary summary, string declaration)
    {
        var record = new TestRunRecord
        {
            RunId = summary.RunId,
            PlanName = summary.PlanName,
            Result = summary.Result,
            Steps = summary.Steps,
            Samples = summary.Samples,
            StartedAt = summary.StartedAt,
            CompletedAt = summary.CompletedAt,
            Commissioning = summary.Commissioning,
            CommissioningUses = summary.CommissioningUses,
        };
        var store = new FileRunStore(temp.RunsDirectory);
        await store.SaveAsync(record);
        var saved = (await store.LoadAsync(record.RunId))!;
        var entry = Assert.Single(CommissioningKey.Resolve(saved));
        Assert.Equal(declaration, entry.Value);
        var capture = Assert.Single(saved.Samples.Where(row => row.IsCapture).Select(row => row.StepRunId).Distinct());
        var use = Assert.Single(saved.CommissioningUses, use => use.StepRunId == capture && use.PublicationId is null);
        Assert.Equal(entry.Key, use.Key);
        var directory = Path.Combine(store.GetRunDirectory(record.RunId), "opentap-results");
        var fields = Assert.Single(File.ReadAllLines(Path.Combine(directory, "InstrumentComponents.Commissioning.csv")).Skip(1)).Split(',');
        Assert.Equal(declaration, CommissioningEvidence.FromCsv(fields[1], fields[2], fields[3], fields[4], fields[5]).Definition);
        var links = File.ReadAllLines(Path.Combine(directory, "InstrumentComponents.CommissioningUses.csv"));
        Assert.Contains(links, link => link.StartsWith($"{capture:D},", StringComparison.Ordinal) && link.EndsWith(entry.Key.Sha256, StringComparison.Ordinal));
        using var reports = new TypstReportService(store, new AppSettings { EmbedPlotsInReport = false });
        Assert.NotEmpty(await reports.CompileReportAsync(saved, ReportKinds.Status));
    }

    [Fact]
    public void Unknown_commissioning_is_rejected_and_scalar_hp3585_cannot_publish_dbv()
    {
        var now = DateTimeOffset.UtcNow;
        const string scalar = "QualifiedNativeScalarConfirmed";
        var key = new CommissioningKey(Address, "keysight.hp3585b", CommissioningKey.Digest(scalar));
        var listener = new ProgressResultListener(null, [], [], [], [], (_, _, _, _, _) => { }, (_, _) => null, new TestPlan(), new FakeClock(now));
        listener.OnResultPublished(Guid.NewGuid(), Publication(key));
        Assert.NotNull(listener.InstrumentPublicationError);
        var resolved = false;
        _ = Assert.Throws<InvalidDataException>(() => InstrumentResultTables.Read(Publication(key, true), now,
            resolve: reference => { resolved = true; return new(1, reference, scalar); }));
        Assert.True(resolved);
        Assert.Null(CommissioningKey.FromClaims(new Dictionary<string, string>
        {
            ["HardwareTestHostCommissioning"] = scalar,
            ["HostDeclaredCommissioning"] = """{"Commissioning":"legacy CommissioningSha256"}""",
        }));
    }
}
