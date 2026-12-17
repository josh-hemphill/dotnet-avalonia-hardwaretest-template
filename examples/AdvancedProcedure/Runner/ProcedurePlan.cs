using System.Security.Cryptography;
using System.Text;
using HardwareTest.Core.Settings;
using HardwareTest.Examples.AdvancedProcedure;
using HardwareTest.OpenTap.Host;
using HardwareTest.OpenTap.Plugins.Basic;
using OpenTap;

internal static class ProcedurePlan
{
    public const string PlanId = "advanced-procedure";
    public const string PlanName = PlanId + ".TapPlan";

    public static TestPlan Create(bool product = false)
    {
        new OpenTapHostCatalog(new AppSettings { UseMockVisa = true }, Serilog.Log.Logger).EnsurePlugins();
        var meter = new MockDmmInstrument { Name = "Simulated Fixture DMM", ResourceName = "MOCK::INSTR0" };
        var root = Key(new FixtureProcedureStep
        {
            Name = "Advanced Fixture Procedure",
            Serial = new SerialDutPort { Name = "Simulated DUT Serial" },
        }, "procedure");
        var lowPower = Key(Suite("Low-Power and Data Rails",
            Measure<RailBringUpStep>("Enable and verify logic rail", "rail-logic"),
            Measure<RailBringUpStep>("Enable and verify data rail", "rail-data")), "low-power");
        var analogSupply = Key(Suite("Analog Supply",
            Measure<RailBringUpStep>("Enable and verify analog rail", "rail-analog")), "analog-supply");
        var loopback = Key(Change("Install self-test loopback",
            "Simulated supplies are off. Leave the DUT disconnected, install the station loopback on J9 and check the J1 power and data harnesses. Continue when the fixture is in self-test mode."), "loopback-prompt");
        var harness = Key(Suite("Harness Integrity", loopback,
            Measure<HarnessResistanceStep>("Measure power harness continuity", "harness-power"),
            Measure<HarnessResistanceStep>("Measure data harness continuity", "harness-data"),
            Measure<HarnessResistanceStep>("Measure shield isolation", "harness-isolation")), "harness");
        var setup = Key(Section("Station Bring-Up and Self-Test", gate: true, lowPower, analogSupply, harness), "station");

        var connect = Key(Change("Connect the DUT",
            "Simulated supplies are off. Remove the J9 self-test loopback. Connect the DUT power, data, and serial leads at J1–J3. Continue when the DUT is seated.",
            enableSupply: true), "dut-prompt");
        var identity = Key(new IdentityCheckStep
        {
            Name = "Record session DUT identity",
            Instrument = meter,
            Dut = new HardwareDut { Name = "Signal Board", Family = "demo" },
        }, "session-identity");
        var link = Key(Suite("DUT Connection", connect, identity,
            Measure<DutCommunicationsStep>("Check serial identity, ping and status", "dut-commands")), "dut-connection");
        var signals = Key(Suite("Idle Digital Signals",
            Measure<DutSignalsStep>("Check clock waveform and data levels", "dut-clock")), "dut-signals");
        var dut = Key(Section("DUT Connection and Basic Checks", gate: true, link, signals), "dut");
        var ladder = Measure<DifferentialProfileStep>("Measure settled unloaded and loaded ladder", "diff-response");
        if (product)
        {
            var analysis = Key(Section("Differential and Loaded Analog", false,
                Key(Suite("Waveform and curve results", ladder), "waveform-results")), "analog");
            var shutdown = Key(new FixtureShutdownStep { Name = "Safe Shutdown" }, "shutdown");
            var final = Key(Section("Cleanup", false, Key(Suite("Return Fixture to Idle", shutdown), "idle")), "cleanup");
            AddChildren(root, [setup, dut, analysis, final]);
            var exercise = new TestPlan();
            exercise.ChildTestSteps.Add(root);
            return exercise;
        }
        var waveformResults = Suite("Waveform and curve results",
            ladder,
            Measure<DifferentialProfileStep>("Score curve against margin reference", "diff-margin"));
        waveformResults.ContinueAfterMeasurementFailure = true;
        var differential = Section("Differential and Loaded Analog",
            false,
            Suite("Differential Spectrum", waveformResults),
            Suite("Load Clamp", Measure<ClampAndSensorStep>("Measure clamp, reclamp, and DUT sensor agreement", "clamp-load")));
        var ac = Section("AC Equalization and Attenuation", false,
            Suite("Reciprocal Paths",
                Measure<ReciprocalAcStep>("Measure calibrated attenuation at two impedances", "ac-reciprocal")));
        var digital = Section("Counters and Embedded Digital", false,
            Suite("Trigger Counts", Measure<CounterTriggerStep>("Check relative, cumulative and serial counter values", "counter-relative")),
            Suite("Pulse Decoder", Measure<DecodePulseWidthStep>("Decode dual-generator digitizer capture", "pulse-decoder")));
        var ordered = new FixtureConfigurationsStep { Name = "Run Remaining Configurations" };
        AddChildren(ordered, [
            Measure<ConfigurationMeasurementStep>("Loopback", "config-loopback"),
            Measure<ConfigurationMeasurementStep>("Terminated", "config-terminated"),
            Measure<ConfigurationMeasurementStep>("Crossed", "config-crossed"),
        ]);
        var configurations = Section("Operator-Selected Configurations", false, ordered);
        var cleanup = Section("Cleanup", false, Suite("Return Fixture to Idle",
            new FixtureShutdownStep { Name = "Safe Shutdown" }));

        var evidence = new InstrumentEvidenceStep { Name = "Verify typed instrument evidence" };
        var presentation = OpenTapMixinAttach.AttachPresentation(evidence, "instrument-evidence", "timeseries", string.Empty);
        if (presentation.GetValue(evidence) is HardwareTest.OpenTap.Plugins.Mixins.PresentationMixin hints)
            hints.HistoryEnabled = false;
        var instruments = Section("Instrument Components Results (Simulation)", false,
            Suite("Typed acquisition and programming", evidence));
        AddChildren(root, [setup, dut, differential, ac, digital, instruments, configurations, cleanup]);
        var plan = new TestPlan();
        plan.ChildTestSteps.Add(root);
        AssignIds(root, PlanId);
        return plan;
    }

    private static T Measure<T>(string name, string id) where T : FixtureMeasurementStep, new()
    {
        var step = new T { Name = name, CaseId = id };
        _ = OpenTapMixinAttach.AttachPresentation(step, id, "timeseries", string.Empty);
        return Key(step, "case/" + id);
    }

    private static FixtureChangeStep Change(string name, string message, bool enableSupply = false)
    {
        var step = new FixtureChangeStep
        {
            Name = name,
            Message = message,
            EnableSupplyAfterConfirmation = enableSupply,
            ShowFixtureDiagram = true,
            ShowSimulatedAlignment = enableSupply,
        };
        _ = OpenTapMixinAttach.AttachPresentation(step, name.Replace(' ', '-').ToLowerInvariant(), "timeseries", string.Empty);
        return step;
    }

    private static FixtureSectionStep Section(string name, bool gate, params ITestStep[] suites)
    {
        var section = new FixtureSectionStep { Name = name, GatesRemainingSections = gate };
        AddChildren(section, suites);
        return section;
    }

    private static FixtureSuiteStep Suite(string name, params ITestStep[] steps)
    {
        var suite = new FixtureSuiteStep { Name = name };
        AddChildren(suite, steps);
        return suite;
    }

    private static void AddChildren(ITestStepParent parent, IEnumerable<ITestStep> children)
    {
        foreach (var child in children)
            parent.ChildTestSteps.Add(child);
    }

    // The product exercise owns immutable logical keys. Moving or renaming a step
    // leaves prerequisites, saved evidence and authored selectors attached to it.
    private static T Key<T>(T step, string key) where T : ITestStep
    {
        step.Id = ProductStepId(key);
        return step;
    }

    internal static Guid ProductStepId(string key)
        => new(SHA256.HashData(Encoding.UTF8.GetBytes($"{PlanId}/product/{key}")).AsSpan(0, 16));

    private static void AssignIds(ITestStep step, string parent)
    {
        var path = $"{parent}/{step.Name}";
        step.Id = new Guid(SHA256.HashData(Encoding.UTF8.GetBytes(path)).AsSpan(0, 16));
        foreach (var child in step.ChildTestSteps)
            AssignIds(child, path);
    }
}
