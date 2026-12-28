using System.IO.Compression;
using System.Xml.Linq;
using HardwareTest.OpenTap.Host;
using HardwareTest.OpenTap.Plugins.Instruments;
using InstrumentComponents.Drivers;
using InstrumentComponents.Drivers.Catalog;
using InstrumentComponents.Drivers.Keysight;
using InstrumentComponents.Scpi;
using OpenTap;
using Xunit;

namespace HardwareTest.Authoring.Tests;

[Collection("AuthoringOpenTap")]
public sealed class AlphaDeviceWorkflowTests : IDisposable
{
    [Theory]
    [InlineData("keysight.e3631a", "psu:2")]
    [InlineData("keysight.n6705c", "psu:2")]
    public void Scalar_series_palette_uses_confirmed_channel_two_and_real_quantity_unit(string driver, string outputs)
    {
        var home = Home(); _ = AuthoringInstrumentCatalog.Discover(home);
        var instrument = new InstrumentRef("supply", DeviceDriverCatalog.RegisteredTypeId, "MOCK::scalar-two")
        {
            Settings = new Dictionary<string, string> { ["DriverId"] = driver, ["Channels"] = "2", ["Outputs"] = outputs, ["ExecutionPolicy"] = "OwnedWorkflows" }
        };
        var initial = new AuthoringPlanInitializer().Construct(new("scalar-two") { Home = home, Instruments = [instrument], IncludeSafeShutdown = false }).Draft;
        var draft = AuthoringRecipeCatalog.Apply(initial, "workflow:ScalarSeries", "supply");
        var metric = AuthoringRecipeCatalog.EnumerateMetrics(draft.Measure).Single();
        var source = Assert.IsType<MeasureSource>(metric.Source);
        var request = DeviceOperationRequests.Create(source.Settings["Operation"], source.Settings["Arguments"]);
        Assert.Contains("channel=2", source.Settings["Arguments"]);
        DeviceDriverCatalog.ValidateRequest(new(driver, instrument.VisaAddress, "2", outputs), request);
        Assert.True(Enum.TryParse<Unit>(source.Settings["Unit"], out var unit));
        Assert.True(ContractValidation.PhysicalUnitMatches(request.Result.Unit, unit));
        var compiler = new PlanCompiler(selectedHome: home); var path = Path.Combine(_root, "scalar-two.TapPlan");
        compiler.Save(draft, path);
        var reloaded = Assert.IsType<MeasureSource>(AuthoringRecipeCatalog.EnumerateMetrics(compiler.Load(path).Measure).Single().Source);
        Assert.Equal(source.Settings["Operation"], reloaded.Settings["Operation"]);
        Assert.Equal(source.Settings["Arguments"], reloaded.Settings["Arguments"]);
    }

    [Theory]
    [InlineData("ScalarSeries", "keysight.34461a", "")]
    [InlineData("DcPolling", "keysight.34401a", "GpibScpiConfirmed")]
    [InlineData("ScopeCapture", "tektronix.tds1002", "QualifiedGpibNormalModeConfirmed;Tds2Cm;X10;X1")]
    [InlineData("ZeroSpan", "keysight.hp3585b", "QualifiedNativeTraceNormalModeConfirmed")]
    public void All_composite_custom_settings_survive_actual_save_load_and_invalid_enum_is_rejected(string recipe, string driver, string commissioning)
    {
        var home = Home(); _ = AuthoringInstrumentCatalog.Discover(home);
        var instrument = new InstrumentRef("device", DeviceDriverCatalog.RegisteredTypeId, "GPIB247::7::INSTR")
        { Settings = new Dictionary<string, string> { { "DriverId", driver }, { "Commissioning", commissioning }, { "ExecutionPolicy", "OwnedWorkflows" }, { "UngatedZeroSpanNormalModeConfirmed", "True" } } };
        var settings = new Dictionary<string, string> { { "TimeoutMilliseconds", "12345" }, { "CleanupTimeoutMilliseconds", "2345" } };
        switch (recipe)
        {
            case "ScalarSeries": settings["Operation"] = "DmmMeasureVoltageDc"; settings["Arguments"] = "range=10"; settings["Unit"] = "Volt"; settings["Count"] = "3"; settings["DelayAfterCompletionMilliseconds"] = "7"; break;
            case "DcPolling": settings["Count"] = "3"; settings["DelayAfterCompletionMilliseconds"] = "7"; settings["ExclusiveControlConfirmed"] = "True"; settings["ZeroTriggerDelayAuthorized"] = "True"; break;
            case "ScopeCapture": settings["CaptureChannels"] = "2"; settings["HostDeclaredAvailableChannels"] = "1,2"; settings["RequiredRepresentation"] = "Samples"; settings["HostDeclaredRepresentation"] = "Samples"; settings["MaximumTotalVoltageValues"] = "12345"; break;
            case "ZeroSpan": settings["CarrierHz"] = "1000000"; settings["InputOhms"] = "1000000"; settings["AmplitudeUnit"] = "Dbv"; settings["ReferenceLevel"] = "-10"; settings["SweepSeconds"] = "0.025"; settings["ReadinessPollIntervalMilliseconds"] = "5"; settings["MaximumReadinessQueries"] = "100"; settings["SweepTimeToleranceSeconds"] = "0.0001"; settings["UngatedNormalModeConfirmed"] = "True"; break;
        }
        var initial = new AuthoringPlanInitializer().Construct(new("composite-roundtrip") { Home = home, Instruments = [instrument], IncludeSafeShutdown = false }).Draft;
        var metric = new MetricDraft("Composite", "capture", "timeseries", "", null, null, new MeasureSource("device", "Workflow." + recipe, settings));
        var draft = initial with { Measure = [new MetricNode(metric)] };
        var compiler = new PlanCompiler(selectedHome: home); var path = Path.Combine(_root, "composite-roundtrip.TapPlan"); compiler.Save(draft, path);
        var loaded = Assert.IsType<MeasureSource>(AuthoringRecipeCatalog.EnumerateMetrics(compiler.Load(path).Measure).Single().Source);
        Assert.Equal("Workflow." + recipe, loaded.FunctionId);
        foreach (var pair in settings) Assert.Equal(pair.Value, loaded.Settings[pair.Key]);
        if (recipe is "ScalarSeries" or "ScopeCapture" or "ZeroSpan")
        {
            var enumKey = recipe == "ScalarSeries" ? "Unit" : recipe == "ScopeCapture" ? "RequiredRepresentation" : "AmplitudeUnit";
            foreach (var invalid in new[] { "UnknownTypo", "2147483647" })
            {
                var bad = new Dictionary<string, string>(settings) { [enumKey] = invalid };
                var badDraft = draft with { Measure = [new MetricNode(metric with { Source = new MeasureSource("device", "Workflow." + recipe, bad) })] };
                _ = Assert.Throws<AuthoringWorkspaceException>(() => compiler.Save(badDraft, path));
            }
        }
    }

    private readonly string _root = Path.Combine(Path.GetTempPath(), "ht-alpha-" + Guid.NewGuid().ToString("N"));
    private OpenTapHome Home()
    {
        var root = Path.Combine(_root, "home");
        _ = Directory.CreateDirectory(root);
        using var stream = PublishedInstrumentComponents.OpenArchive();
        using var zip = new ZipArchive(stream, ZipArchiveMode.Read);
        zip.ExtractToDirectory(root);
        return new(root);
    }

    [Fact]
    public void Published_alpha_catalog_includes_every_vendor_and_shared_multifunction_capabilities_without_IO()
    {
        Assert.Equal("0.4.0-alpha.5", PublishedInstrumentComponents.Version);
        Assert.Equal(PublishedInstrumentComponents.Version, DeviceDriverCatalog.Version);
        var scope = DeviceDriverCatalog.Find("tektronix.tds1002");
        Assert.DoesNotContain(nameof(CatalogOperation.OscilloscopePollSingle), scope.Operations);
        Assert.DoesNotContain(nameof(CatalogOperation.OscilloscopeAbortAcquisition), scope.Operations);
        Assert.DoesNotContain(nameof(CatalogOperation.OscilloscopeConfigurePulseWidthTrigger), scope.Operations);
        var home = Home();
        var adapters = AuthoringInstrumentCatalog.Discover(home);
        Assert.True(adapters.Count > 0, AuthoringInstrumentCatalog.LibraryReadiness(home).Reason);
        Assert.Contains(adapters, adapter => adapter.TypeId == DeviceDriverCatalog.RegisteredTypeId);
        Assert.Equal(59, DeviceDriverCatalog.All.Count);
        Assert.Equal(5, DeviceDriverCatalog.All.Select(info => info.Package).Distinct().Count());
        foreach (var info in DeviceDriverCatalog.All)
        {
            Assert.NotEmpty(info.Operations);
            Assert.Equal(info.Operations.Count, info.Operations.Distinct().Count());
            foreach (var name in info.Operations)
            {
                Assert.True(Enum.TryParse<CatalogOperation>(name, out _));
                Assert.True(AuthoringFunctionCatalog.TryGet("Device." + name, out _));
            }
        }
        var multifunction = DeviceDriverCatalog.Find("keithley.2602b");
        Assert.Contains("DmmMeasureVoltageDc", multifunction.Operations);
        Assert.Contains("DcPowerSupplyReadVoltage", multifunction.Operations);
    }

    [Theory]
    [InlineData("keysight.33210a")]
    [InlineData("keysight.33220a")]
    public void Commissioned_sources_accept_and_explain_the_high_impedance_load(string driverId)
    {
        const string operation = nameof(CatalogOperation.FunctionGeneratorSetLoad);
        var binding = new DeviceBinding(driverId, "MOCK::SOURCE",
            Commissioning: nameof(Source332xCommissioning.NormalModeOutputProgrammingAuthorized));
        var request = Assert.IsType<FunctionGeneratorSetLoadRequest>(DeviceOperationRequests.Create(operation, "ohms=9.9e37"));
        Assert.Equal(Source332xFactory.HighImpedanceLoadOhms, request.Ohms);
        DeviceDriverCatalog.ValidateRequest(binding, request);
        Assert.Contains("voltage scaling", DeviceDriverCatalog.ArgumentHelp(binding, operation), StringComparison.Ordinal);
        _ = Assert.Throws<ArgumentException>(() =>
            DeviceDriverCatalog.ValidateRequest(binding, new FunctionGeneratorSetLoadRequest(10001)));
    }

    [Fact]
    public void Alpha4_authoring_round_trips_afg_channel_and_marker_limit_unit()
    {
        const string marker = "Device.SpectrumAnalyzerMarkerY";
        var home = Home();
        var sourceCommissioning = DeviceDriverCatalog.Find("tektronix.afg31022").CommissioningOptions.Single(option => option.Label.EndsWith("CH2", StringComparison.Ordinal));
        var source = new InstrumentRef("Source", DeviceDriverCatalog.RegisteredTypeId, "GPIB0::6::INSTR")
        {
            Settings = new Dictionary<string, string> { ["DriverId"] = "tektronix.afg31022", ["Commissioning"] = sourceCommissioning.Value }
        };
        var analyzer = new InstrumentRef("Analyzer", DeviceDriverCatalog.RegisteredTypeId, "GPIB0::7::INSTR")
        {
            Settings = new Dictionary<string, string> { ["DriverId"] = "keysight.hp3585b", ["Commissioning"] = "QualifiedNativeTraceNormalModeConfirmed" }
        };
        var initial = new AuthoringPlanInitializer().Construct(new("alpha4") { Home = home, Instruments = [source, analyzer], IncludeSafeShutdown = false });
        var draft = AuthoringRecipeCatalog.Apply(initial.Draft, "device:FunctionGeneratorSetLoad", source.SlotName);
        var sourceMetric = Assert.Single(AuthoringRecipeCatalog.EnumerateMetrics(draft.Measure));
        Assert.Equal("ohms=50", Assert.IsType<MeasureSource>(sourceMetric.Source).Settings["Arguments"]);
        var markerMetric = new MetricDraft("Marker", "marker", "scalar", "", new LimitSpec(-50, -20, null), null,
            new MeasureSource(analyzer.SlotName, marker, new Dictionary<string, string> { ["MarkerLimitUnit"] = "dBV" }));
        var compiler = new PlanCompiler(selectedHome: home);
        var path = Path.Combine(_root, "alpha4.TapPlan");
        compiler.Save(draft with { Measure = [.. draft.Measure, new MetricNode(markerMetric)] }, path);
        var loaded = compiler.Load(path);
        Assert.Equal(sourceCommissioning.Value, loaded.Instruments.Single(slot => slot.SlotName == source.SlotName).Settings["Commissioning"]);
        var readMarker = AuthoringRecipeCatalog.EnumerateMetrics(loaded.Measure).Single(metric => metric.ChannelKey == "marker");
        Assert.Equal("dBV", Assert.IsType<MeasureSource>(readMarker.Source).Settings["MarkerLimitUnit"]);
        Assert.Equal(markerMetric.Limits, readMarker.Limits);
        Assert.Equal(new[] { "", "dBm", "dBV" }, AuthoringMetricSettingCatalog.Resolve(marker, "MarkerLimitUnit").StaticChoices);
    }

    [Fact]
    public void Commissioned_33120a_keeps_the_fixed_live_output_contract()
    {
        var binding = new DeviceBinding("keysight.33120a", "MOCK::33120A",
            Commissioning: nameof(QualifiedScpiCommissioning.ContinuousSine50OhmVppOutputChangesAuthorized));
        var operations = DeviceDriverCatalog.AvailableOperations(binding);
        Assert.Contains(nameof(CatalogOperation.FunctionGeneratorSetFrequency), operations);
        Assert.DoesNotContain(nameof(CatalogOperation.FunctionGeneratorSetLoad), operations);
        Assert.DoesNotContain(nameof(CatalogOperation.FunctionGeneratorOutputEnable), operations);
        Assert.DoesNotContain(nameof(CatalogOperation.Shutdown), operations);
    }

    [Fact]
    public void Extended_operations_validate_commissioning_ranges_and_transport_before_dispatch()
    {
        var request = Assert.IsType<SwitchChannelsAreClosedRequest>(DeviceOperationRequests.Create("SwitchChannelsAreClosed", "channels=911,2001-2003"));
        Assert.Equal([911u, 2001u, 2002u, 2003u], request.Channels.Channels);
        _ = Assert.ThrowsAny<Exception>(() => DeviceOperationRequests.Create("SwitchChannelsAreClosed", "channels=911,911"));
        _ = Assert.ThrowsAny<Exception>(() => DeviceOperationRequests.Create("SwitchChannelsAreClosed", "channels=s911"));
        var driver = new DeviceBinding("keysight.33220a", "MOCK::SOURCE", Commissioning: "NormalModeOutputProgrammingAuthorized");
        Assert.Contains("FunctionGeneratorProgramAmplitude", DeviceDriverCatalog.AvailableOperations(driver));
        var connector = new StrictConnector();
        using var handle = DeviceDriverCatalog.Open(driver, connector);
        var error = Assert.Throws<DriverException>(() => handle.Invoke(new FunctionGeneratorProgramAmplitudeRequest(0.5, AmplitudeUnit.Vrms, 0.01)));
        Assert.Equal(DriverErrorKind.UnsupportedOperation, error.Kind);
    }

    [Fact]
    public void Alpha2_counter_and_spectrum_recipes_use_advertised_operations_and_keep_station_guards()
    {
        var counter = new DeviceBinding("keysight.53132a", "GPIB0::3::INSTR", Commissioning: "GpibScpiConfirmed");
        var analyzer = new DeviceBinding("keysight.hp3585b", "GPIB0::4::INSTR", Commissioning: "QualifiedNativeTraceNormalModeConfirmed");
        const string stopDelay = nameof(CatalogOperation.CounterSetTimeIntervalStopDelay);
        const string setReference = nameof(CatalogOperation.SpectrumAnalyzerSetReferenceLevel);
        const string capture = nameof(CatalogOperation.SpectrumAnalyzerFetchSpectrum);
        Assert.Null(Assert.IsType<CounterSetTimeIntervalStopDelayRequest>(DeviceOperationRequests.Create(stopDelay, "")).Seconds);
        Assert.Equal(0.002, Assert.IsType<CounterSetTimeIntervalStopDelayRequest>(DeviceOperationRequests.Create(stopDelay, "seconds=0.002")).Seconds);
        Assert.Contains("restore immediate", DeviceDriverCatalog.ArgumentHelp(counter, stopDelay));

        var template = DeviceDriverCatalog.ArgumentTemplate(analyzer, setReference);
        Assert.Equal(SpectrumAmplitudeUnit.Dbm, Assert.IsType<SpectrumAnalyzerSetReferenceLevelRequest>(
            DeviceOperationRequests.Create(setReference, template)).AmplitudeUnit);
        Assert.Equal(SpectrumAmplitudeUnit.Dbv, Assert.IsType<SpectrumAnalyzerSetReferenceLevelRequest>(
            DeviceOperationRequests.Create(setReference, "level=-20; amplitude_unit=Dbv")).AmplitudeUnit);
        Assert.Contains("reported unit", DeviceDriverCatalog.ArgumentHelp(analyzer, capture));
        foreach (var (binding, operation) in new[] { (counter, stopDelay), (analyzer, setReference), (analyzer, capture) })
        {
            Assert.Contains(operation, DeviceDriverCatalog.AvailableOperations(binding));
            Assert.DoesNotContain(operation, Assert.IsAssignableFrom<IReadOnlyList<string>>(DeviceDriverCatalog.ManagedTextOperations(binding)));
        }

        var home = Home();
        var slot = new InstrumentRef("Analyzer", DeviceDriverCatalog.RegisteredTypeId, analyzer.Address)
        {
            Settings = new Dictionary<string, string> { ["DriverId"] = analyzer.DriverId, ["Commissioning"] = analyzer.Commissioning }
        };
        var initial = new AuthoringPlanInitializer().Construct(new("spectrum-alpha2") { Home = home, Instruments = [slot], IncludeSafeShutdown = false });
        var draft = AuthoringRecipeCatalog.Apply(initial.Draft, "device:" + capture, slot.SlotName);
        var path = Path.Combine(_root, "spectrum-alpha2.TapPlan");
        var compiler = new PlanCompiler(selectedHome: home);
        compiler.Save(draft, path);
        var metric = Assert.Single(AuthoringRecipeCatalog.EnumerateMetrics(compiler.Load(path).Measure));
        Assert.Equal("Device." + capture, Assert.IsType<MeasureSource>(metric.Source).FunctionId);
        Assert.Equal("timeseries", metric.DisplayRole);

        var previous = File.ReadAllBytes(path);
        foreach (var limits in new[] { new LimitSpec(-40, 0, null), new LimitSpec(null, null, -20) })
        {
            var bounded = draft with { Measure = [new MetricNode(metric with { Limits = limits })] };
            var error = Assert.Throws<AuthoringWorkspaceException>(() => compiler.Save(bounded, path));
            Assert.Contains("separate analysis", error.Message);
            Assert.Equal(previous, File.ReadAllBytes(path));
        }
    }

    [Theory]
    [InlineData(null, true)]
    [InlineData(0.0005, false)]
    [InlineData(0.001, true)]
    [InlineData(0.001001, false)]
    [InlineData(0.09999, true)]
    [InlineData(0.10001, false)]
    [InlineData(10.0, true)]
    [InlineData(10.001, false)]
    public void Authoring_checks_commissioned_counter_stop_delay_before_execution(double? seconds, bool accepted)
    {
        var binding = new DeviceBinding("keysight.53132a", "GPIB0::3::INSTR", Commissioning: "GpibScpiConfirmed");
        var request = new CounterSetTimeIntervalStopDelayRequest(seconds);
        if (accepted)
            DeviceDriverCatalog.ValidateRequest(binding, request);
        else
            Assert.Contains("1 ms to 10 s", Assert.Throws<ArgumentException>(() => DeviceDriverCatalog.ValidateRequest(binding, request)).Message);
    }

    [Theory]
    [InlineData(-138.0, true)]
    [InlineData(-137.9, false)]
    [InlineData(-99.9, true)]
    [InlineData(60.0, true)]
    [InlineData(60.1, false)]
    public void Authoring_checks_reference_level_remote_format_before_execution(double level, bool accepted)
    {
        var binding = new DeviceBinding("keysight.hp3585b", "GPIB0::4::INSTR", Commissioning: "QualifiedNativeTraceNormalModeConfirmed");
        var request = new SpectrumAnalyzerSetReferenceLevelRequest(level, SpectrumAmplitudeUnit.Dbv);
        if (accepted)
            DeviceDriverCatalog.ValidateRequest(binding, request);
        else
            Assert.Contains("three-digit remote format", Assert.Throws<ArgumentException>(() => DeviceDriverCatalog.ValidateRequest(binding, request)).Message);
    }

    [Theory]
    [InlineData("keysight.34461a", "DmmMeasureVoltageDc", "range=10", ":MEAS:VOLT:DC? 1e1", "1.25", Unit.Volt, 1.25)]
    [InlineData("keithley.2602b", "DcPowerSupplyReadVoltage", "channel=1", ":MEAS:VOLT? 1", "2.5", Unit.Volt, 2.5)]
    [InlineData("rigol.ds1054z", "OscilloscopeMeasureVpp", "channel=1", ":MEASure:VPP? CHAN1", "3.3", Unit.Volt, 3.3)]
    [InlineData("siglent.sdg2042x", "FunctionGeneratorReadFrequency", "", ":SOUR:FREQ?", "1000", Unit.Hertz, 1000)]
    [InlineData("tektronix.fca3100", "CounterMeasureFrequency", "", ":MEASure:FREQuency?", "1000000", Unit.Hertz, 1000000)]
    public void Public_vendor_transcripts_preserve_arguments_values_units_and_single_close(string id, string operation, string args, string command, string reply, Unit unit, double expected)
    {
        var connector = new StrictConnector((command, reply));
        using (var handle = DeviceDriverCatalog.Open(new(id, "MOCK::" + id), connector))
        {
            var value = handle.Invoke(DeviceOperationRequests.Create(operation, args)).IntoQuantity();
            Assert.Equal(expected, value.Value);
            Assert.Equal(unit, value.Unit);
            Assert.Equal(1, connector.Opens);
        }
        connector.AssertComplete();
    }

    [Fact]
    public void Multifunction_views_share_one_session_and_unsupported_requests_fail_before_connection()
    {
        var connector = new StrictConnector((":MEAS:VOLT:DC?", "1.25"), (":MEAS:VOLT? 1", "2.5"));
        using (var handle = DeviceDriverCatalog.Open(new("keithley.2602b", "MOCK::SMU"), connector))
        {
            Assert.Equal(1.25, handle.Invoke(new DmmMeasureVoltageDcRequest(null)).IntoQuantity().Value);
            Assert.Equal(2.5, handle.Invoke(new DcPowerSupplyReadVoltageRequest(1)).IntoQuantity().Value);
        }
        connector.AssertComplete();
        var unopened = new StrictConnector();
        _ = Assert.Throws<DriverException>(() => DeviceDriverCatalog.Open(new("keysight.34461a", "MOCK::DMM"), unopened,
            new HashSet<Operation> { Operation.CatalogDcPowerSupplyReadVoltage }));
        Assert.Equal(0, unopened.Opens);
        _ = Assert.Throws<ArgumentException>(() => DeviceDriverCatalog.Open(new("keysight.34401a", "GPIB0::22::INSTR"), unopened));
        Assert.Equal(0, unopened.Opens);
    }

    [Fact]
    public void Commissioned_34401A_uses_released_request_and_no_implicit_identity_reset_or_shutdown()
    {
        var connector = new StrictConnector((":MEAS:VOLT:DC? DEF,DEF", "+1.25000000E+00"));
        using (var handle = DeviceDriverCatalog.Open(new("keysight.34401a", "GPIB0::22::INSTR", Commissioning: "GpibScpiConfirmed"), connector))
        {
            Assert.Equal(1.25, handle.Invoke(new DmmMeasureVoltageDcRequest(null)).IntoQuantity().Value);
            Assert.DoesNotContain(CatalogOperation.QueryIdentity.Runtime(), handle.Operations);
            Assert.DoesNotContain(Operation.Shutdown, handle.Operations);
        }
        connector.AssertComplete();
    }

    [Theory]
    [InlineData(null)]
    [InlineData("5000")]
    [InlineData("30000")]
    public void Authoring_preserves_io_timeout_presence_across_compile_import_and_resave(string? timeout)
    {
        var home = Home();
        _ = AuthoringInstrumentCatalog.Discover(home);
        var settings = new Dictionary<string, string> { ["DriverId"] = "keysight.34461a" };
        if (timeout is not null) settings["IoTimeoutMilliseconds"] = timeout;
        var slot = new InstrumentRef("Meter", DeviceDriverCatalog.RegisteredTypeId, "GPIB246::7::INSTR") { Settings = settings };
        var initial = new AuthoringPlanInitializer().Construct(new("timeouts") { Home = home, Instruments = [slot], IncludeSafeShutdown = false });
        var draft = AuthoringRecipeCatalog.Apply(initial.Draft, "device:DmmMeasureVoltageDc", slot.SlotName);
        var station = new StationDeviceContext("timeouts", [new(slot.VisaAddress, IoTimeoutMilliseconds: 30_000)]);
        var compiler = new PlanCompiler(selectedHome: home, stationContext: timeout == "5000" ? null : station);
        var path = Path.Combine(_root, "timeouts.TapPlan");
        for (var pass = 0; pass < 2; pass++)
        {
            compiler.Save(draft, path);
            var xml = XDocument.Load(path);
            var declarations = xml.Descendants("IoTimeoutMilliseconds").ToArray();
            if (timeout is null)
            {
                Assert.All(declarations, element => Assert.Empty(element.Value));
            }
            else
            {
                Assert.NotEmpty(declarations);
                Assert.All(declarations, element => Assert.Equal(timeout, element.Value));
            }
            if (pass == 0)
            {
                // Exercise the old non-nullable XML spelling and actual omission, independent of serializer type hints.
                foreach (var element in declarations)
                {
                    if (timeout is null) element.Remove();
                    else element.RemoveAttributes();
                }
                xml.Save(path);
            }
            draft = compiler.Load(path);
            var restored = Assert.Single(draft.Instruments);
            Assert.Equal(timeout, restored.Settings.GetValueOrDefault("IoTimeoutMilliseconds"));
            void CheckStation()
            {
                AuthoringInstrumentCatalog.ValidateRegisteredCompatibility(restored, "Device.DmmMeasureVoltageDc",
                    raw => station.Resolve("timeouts", slot.SlotName, raw));
            }
            if (timeout == "5000") Assert.Contains("I/O timeout", Assert.Throws<AuthoringWorkspaceException>(CheckStation).Message);
            else CheckStation();
        }
    }

    [Fact]
    public void Mixed_vendor_authoring_roundtrip_preserves_resources_settings_and_operation_identity()
    {
        var home = Home();
        Assert.NotEmpty(AuthoringInstrumentCatalog.Discover(home));
        var slots = new[] { "keysight.34461a", "keithley.2602b", "rigol.ds1054z", "siglent.sdg2042x", "tektronix.fca3100" }
            .Select((id, i) => new InstrumentRef("Slot " + i, DeviceDriverCatalog.RegisteredTypeId, "MOCK::" + i)
            { Settings = new Dictionary<string, string> { ["DriverId"] = id, ["IoTimeoutMilliseconds"] = "8123" } }).ToArray();
        var result = new AuthoringPlanInitializer().Construct(new("mixed-alpha") { Home = home, Instruments = slots, IncludeSafeShutdown = false });
        var draft = result.Draft;
        var operations = new[] { "DmmMeasureVoltageDc", "DcPowerSupplyReadVoltage", "OscilloscopeMeasureVpp", "FunctionGeneratorReadFrequency", "CounterMeasureFrequency" };
        for (var i = 0; i < slots.Length; i++) draft = AuthoringRecipeCatalog.Apply(draft, "device:" + operations[i], slots[i].SlotName);
        var compiler = new PlanCompiler(selectedHome: home);
        var path = Path.Combine(_root, "mixed-alpha.TapPlan");
        compiler.Save(draft, path);
        var reopened = compiler.Load(path);
        Assert.Equal(slots.Length, reopened.Instruments.Count);
        foreach (var slot in slots)
        {
            var restored = reopened.Instruments.Single(item => item.SlotName == slot.SlotName);
            Assert.Equal(slot.TypeId, restored.TypeId);
            Assert.Equal(slot.VisaAddress, restored.VisaAddress);
            Assert.Equal(slot.Settings["DriverId"], restored.Settings["DriverId"]);
            Assert.Equal("8123", restored.Settings["IoTimeoutMilliseconds"]);
        }
        var metrics = AuthoringRecipeCatalog.EnumerateMetrics(reopened.Measure).ToArray();
        Assert.Equal(5, metrics.Length);
        Assert.Equal(operations.Select(name => "Device." + name), metrics.Select(metric => ((MeasureSource)metric.Source).FunctionId));
        Assert.Equal(5, InstrumentSlotCollector.FromPlan(TestPlan.Load(path)).Count);
    }

    [Fact]
    public void Arguments_reject_duplicates_unknown_names_and_nonfinite_values()
    {
        _ = Assert.Throws<ArgumentException>(() => DeviceOperationRequests.Create("DmmMeasureVoltageDc", "range=1;Range=2"));
        _ = Assert.Throws<ArgumentException>(() => DeviceOperationRequests.Create("DmmMeasureVoltageDc", "unexpected=1"));
        _ = Assert.Throws<DriverException>(() => DeviceOperationRequests.Create("DmmMeasureVoltageDc", "range=NaN"));
        Assert.Null(((DmmMeasureVoltageDcRequest)DeviceOperationRequests.Create("DmmMeasureVoltageDc", "")).Range);
    }

    private sealed class StrictConnector(params (string Command, string Reply)[] script) : IScpiConnector
    {
        private readonly Queue<(string Command, string Reply)> _script = new(script);
        public int Opens { get; private set; }
        public int Closes { get; private set; }
        public IMessageIo Open(DriverOpenContext context) { Opens++; return new Message(this); }
        public void AssertComplete() { Assert.Empty(_script); Assert.Equal(1, Opens); Assert.Equal(1, Closes); }
        private sealed class Message(StrictConnector owner) : IMessageIo
        {
            public void Write(string message) => throw new InvalidOperationException("Unexpected write: " + message);
            public string Query(string message)
            {
                Assert.NotEmpty(owner._script);
                var (Command, Reply) = owner._script.Dequeue();
                Assert.Equal(Command, message);
                return Reply;
            }
            public void Dispose() => owner.Closes++;
        }
    }

    public void Dispose() { if (Directory.Exists(_root)) Directory.Delete(_root, true); }
}
