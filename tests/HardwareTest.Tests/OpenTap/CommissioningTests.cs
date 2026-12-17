using System.Text;
using System.Text.Json;
using HardwareTest.Core.Reporting;
using HardwareTest.Core.Runs;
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
            new TestPlan(), new FakeClock(now), export: export);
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
        Assert.Null(run.Samples[1].InstrumentResult!.Commissioning!.Definition);
        var store = new FileRunStore(temp.RunsDirectory);
        await store.SaveAsync(run);
        var saved = (await store.LoadAsync(run.RunId))!;
        var resolved = CommissioningKey.Resolve(saved.Samples);
        Assert.Equal(3, resolved.Count);
        var first = saved.Samples[0].InstrumentResult!;
        var entry = first.Commissioning!;
        Assert.Equal(original, resolved[entry.Key]);
        Assert.Equal(changed, resolved[saved.Samples[2].InstrumentResult!.Commissioning!.Key]);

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
            saved.Samples[0].InstrumentResult = first with { Commissioning = bad };
            _ = await Assert.ThrowsAsync<InvalidDataException>(() => store.SaveAsync(saved));
            _ = await Assert.ThrowsAsync<InvalidDataException>(() => reports.CompileReportAsync(saved, ReportKinds.Certification));
        }
        var path = Path.Combine(store.GetRunDirectory(run.RunId), "run.json");
        File.WriteAllText(path, File.ReadAllText(path).Replace("Hp34922A", "Hp34937A", StringComparison.Ordinal));
        _ = await Assert.ThrowsAsync<InvalidDataException>(() => store.LoadAsync(run.RunId));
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
