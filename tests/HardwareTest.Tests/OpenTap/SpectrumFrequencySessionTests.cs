using System.Text.Json;
using HardwareTest.Core.Runs;
using HardwareTest.Core.Settings;
using HardwareTest.Core.Spectra;
using HardwareTest.OpenTap.Host;
using HardwareTest.OpenTap.Plugins.Basic;
using HardwareTest.Tests.Fixtures;
using OpenTap;
using Xunit;
using InstrumentEvidenceStep = HardwareTest.Examples.AdvancedProcedure.InstrumentEvidenceStep;

namespace HardwareTest.Tests.OpenTap;

[Collection("OpenTapSerial")]
public sealed class SpectrumFrequencySessionTests
{
    public SpectrumFrequencySessionTests() => _ = PublishedLibraryMetadataFixture.Assembly;

    [Theory]
    [InlineData(true, false)]
    [InlineData(true, true)]
    [InlineData(false, false)]
    [InlineData(false, true)]
    public async Task Only_disabled_bound_spectrum_producers_are_exempt_in_a_diagnostic_suite(bool bound, bool parent)
    {
        using var root = new TempDataDirectory();
        var producer = new VerdictNeutralStep { Name = "Expected signal" };
        var group = new TestGroupStep { Name = "Capture" };
        group.ChildTestSteps.Add(producer);
        var plan = new TestPlan();
        plan.ChildTestSteps.Add(group);
        plan.ChildTestSteps.Add(new PublishBandScalarStep { Name = "Enabled", MetricName = "fixture", Value = 1, Unit = "V" });
        var path = Path.Combine(root.Path, "disabled-signal.TapPlan");
        plan.Save(path);
        var profile = new SpectrumEnvelope("required", 1, "trace", "dBV", "Tests", DateTimeOffset.UnixEpoch,
            "Expected capture", [new(0, -5, -10, 0), new(1, -5, -10, 0)], [new("Sweep", 0, 1, 1, 1)])
        {
            CaptureProducerStepId = bound ? producer.Id : null
        };
        var sidecar = Path.ChangeExtension(path, ".program.json");
        Task Write(SpectrumEnvelope declaration)
        {
            return File.WriteAllTextAsync(sidecar,
            JsonSerializer.Serialize(new ProgramSidecar { SpectrumEnvelopes = [declaration] }, ProgramCatalogJsonContext.Default.ProgramSidecar));
        }

        var session = new OpenTapSession(new AppSettings { DataDirectory = root.Path, IsEngineerDebugMode = true });
        await Write(profile with { CaptureProducerStepId = Guid.NewGuid() });
        _ = await Assert.ThrowsAsync<InvalidOperationException>(() => session.LoadPlanAsync(path));
        await Write(profile);
        await session.LoadPlanAsync(path);
        var measure = Assert.Single(session.StepTree[0].Children);
        var outside = await session.RunSelectionAsync(["Enabled"]);
        Assert.Equal(RunResult.Passed, outside.Result);
        Assert.Empty(outside.SpectrumEnvelopeResults);
        var included = await session.RunSelectionAsync(["Enabled", measure.Path]);
        Assert.Equal(RunExecutionScopes.DiagnosticSelection, included.ExecutionScope);
        Assert.Equal(bound ? RunResult.Error : RunResult.Passed, included.Result);
        Assert.Equal(bound ? 1 : 0, included.SpectrumEnvelopeResults.Count);
        var target = parent ? session.StepTree[0] : measure;
        Assert.True(session.TrySetStepEnabled(target.Path, false));
        _ = await Assert.ThrowsAsync<InvalidOperationException>(() => session.RunSelectionAsync(measure.Path));
        var masked = await session.RunAsync();
        Assert.Equal(RunExecutionScopes.DiagnosticSelection, masked.ExecutionScope);
        Assert.Equal(bound ? RunResult.Passed : RunResult.Error, masked.Result);
        Assert.Equal(bound ? 0 : 1, masked.SpectrumEnvelopeResults.Count);
        Assert.True(session.TrySetStepEnabled(target.Path, true));
        var restored = await session.RunAsync();
        Assert.Equal(RunExecutionScopes.FullSuite, restored.ExecutionScope);
        Assert.Equal(RunResult.Error, restored.Result);
        Assert.Contains("Expected a dBV spectrum", Assert.Single(restored.SpectrumEnvelopeResults).Detail);
    }

    [Fact]
    public async Task Direct_launch_refuses_zero_even_when_the_field_range_permits_it_before_opening_resources()
    {
        using var root = new TempDataDirectory();
        var path = Path.Combine(root.Path, "positive-reference.TapPlan");
        var plan = new TestPlan();
        plan.ChildTestSteps.Add(new PlanDeviceAdmissionTests.ReentrantStep());
        plan.Save(path);
        var profile = new SpectrumEnvelope("harmonic", 1, "trace", "dBV", "Tests", DateTimeOffset.UnixEpoch,
            "Positive inputs only", [new(100, 0, -1, 1), new(200, 0, -1, 1)], [new("Band", 100, 200, 1, 2)])
        {
            FrequencyBinding = new("f_ref", "Hz", 0, 500, 100) { Mode = "proportional" },
        };
        var sidecar = new ProgramSidecar
        {
            SpectrumEnvelopes = [profile],
            SessionFields = [new("f_ref", "Reference", ProgramSessionField.Integer, true) { Minimum = 0, Unit = "Hz" }],
        };
        await File.WriteAllTextAsync(Path.ChangeExtension(path, ".program.json"),
            JsonSerializer.Serialize(sidecar, ProgramCatalogJsonContext.Default.ProgramSidecar));
        var tracked = new PlanDeviceAdmissionTests.ReadOnlyResourceStep();
        var session = new OpenTapSession(new AppSettings { UseMockVisa = true, DataDirectory = root.Path },
            null, null, null, false, null, null, bindFixtureDevices: loaded => loaded.ChildTestSteps.Add(tracked));
        await session.LoadPlanAsync(path);
        await session.ApplyStationAndDutAsync(new StationProfile(new Dictionary<string, string>()), new DutIdentity("DUT-42")
        {
            SessionFields = new Dictionary<string, JsonElement> { ["f_ref"] = JsonSerializer.SerializeToElement(0) },
        });
        var result = await session.RunAsync();
        Assert.Equal(RunResult.Error, result.Result);
        Assert.Contains("positive finite reference", result.ErrorMessage);
        Assert.Empty(tracked.Resource.OpenedAddresses);
        Assert.Empty(result.Steps);
    }

    [Display("Declined check")]
    public sealed class DeclinedCheckStep : TestStep
    {
        public override void Run() => Results.PublishTable("Evaluated", ["Name", "Verdict", "SkipReason"],
            new[] { "9.1" }, new[] { "Skipped" }, new[] { "Not fitted" });
    }

    [Display("Rejected carrier")]
    public sealed class RejectedCarrierStep : TestStep
    {
        public Verdict Outcome { get; set; } = Verdict.Pass;
        public override void Run()
        {
            Results.PublishTable("Scalar", ["Name", "Value", "Unit", "Verdict"],
                new[] { "carrier" }, new[] { 10.0 }, new[] { "kHz" }, new[] { "Fail" });
            UpgradeVerdict(Outcome);
        }
    }

    [Theory]
    [InlineData(true, Verdict.Pass)]
    [InlineData(false, Verdict.Pass)]
    [InlineData(true, Verdict.Fail)]
    public async Task A_failed_frequency_row_beside_a_skip_is_not_used_and_the_run_is_saved(bool skipFirst, Verdict outcome)
    {
        using var root = new TempDataDirectory();
        var producer = new RejectedCarrierStep { Outcome = outcome };
        var captureStep = new InstrumentEvidenceStep { Name = "Acquire spectrum" };
        var plan = new TestPlan();
        if (skipFirst) plan.ChildTestSteps.Add(new DeclinedCheckStep());
        plan.ChildTestSteps.Add(producer);
        plan.ChildTestSteps.Add(captureStep);
        if (!skipFirst) plan.ChildTestSteps.Add(new DeclinedCheckStep());
        var path = Path.Combine(root.Path, "rejected-carrier.TapPlan");
        plan.Save(path);
        var session = new OpenTapSession(new AppSettings { DataDirectory = root.Path, IsEngineerDebugMode = true });
        await session.LoadPlanAsync(path);
        var capture = (await session.RunAsync()).Samples.First(row => row.IsCapture && row.CaptureCoordinateUnit == "Hz" && row.Unit == "dBV");
        var sidecar = new ProgramSidecar
        {
            SpectrumEnvelopes = [new("tracking", 1, capture.EffectiveMetricKey, "dBV", "Tests", DateTimeOffset.UnixEpoch, "Verify carrier",
                [new(4750, -30, -100, 100), new(5250, -30, -100, 100)], [new("Sweep", 4750, 5250, 100, 5)])
            {
                CaptureProducerStepId = captureStep.Id,
                ScoringBasis = SpectrumEnvelope.PublishedPeakBins,
                FrequencyBinding = new("carrier", "kHz", 9, 10, 5000, ProducerStepId: producer.Id) { Mode = "proportional" },
            }],
        };
        await File.WriteAllTextAsync(Path.ChangeExtension(path, ".program.json"),
            JsonSerializer.Serialize(sidecar, ProgramCatalogJsonContext.Default.ProgramSidecar));
        await session.LoadPlanAsync(path);
        var result = await session.RunAsync();
        Assert.Equal(RunResult.Error, result.Result);
        Assert.Contains("valid earlier 'carrier' input", result.ErrorMessage, StringComparison.Ordinal);
        Assert.Null(Assert.Single(result.SpectrumEnvelopeResults).ResolvedFrequency);

        var store = new FileRunStore(root.RunsDirectory);
        await store.SaveAsync(new TestRunRecord
        {
            RunId = result.RunId,
            PlanName = result.PlanName,
            Result = result.Result,
            Steps = result.Steps,
            Samples = result.Samples,
            SpectrumEnvelopes = result.SpectrumEnvelopes,
            SpectrumEnvelopeResults = result.SpectrumEnvelopeResults,
            StartedAt = result.StartedAt,
            CompletedAt = result.CompletedAt,
        });
        var saved = (await store.LoadAsync(result.RunId))!;
        Assert.Equal(RunResult.Error, saved.Result);
        Assert.Equal("Fail", Assert.Single(saved.Samples, row => row.EffectiveMetricKey == "carrier").RowVerdict);
    }

    [Theory]
    [InlineData(false, "carrier", "kHz", true)]
    [InlineData(false, "f_ref", "kHz", true)]
    [InlineData(true, "carrier", "kHz", true)]
    [InlineData(true, "carrier", "Hz", false)]
    [InlineData(true, "different.metric", "kHz", false)]
    [InlineData(false, "f_ref", "Hz", true, true)]
    [InlineData(true, "carrier", "kHz", true, true)]
    public async Task Host_resolves_frequency_from_a_confirmed_field_or_the_actual_scalar_publication(
        bool relative, string sourceKey, string sourceUnit, bool acceptedInput, bool proportional = false)
    {
        using var root = new TempDataDirectory();
        var integer = sourceKey == "f_ref";
        var producer = new PublishBandScalarStep { MetricName = sourceKey, Value = 10, Unit = sourceUnit };
        var plan = new TestPlan();
        var suite = new TestGroupStep { Name = "Spectrum suite" };
        var captureStep = new InstrumentEvidenceStep { Name = "Acquire spectrum" };
        suite.ChildTestSteps.Add(producer);
        suite.ChildTestSteps.Add(captureStep);
        // A skipped check beside the spectrum must neither hide its result nor stand in for it.
        if (proportional) suite.ChildTestSteps.Add(new DeclinedCheckStep { Name = "Optional check" });
        plan.ChildTestSteps.Add(suite);
        plan.ChildTestSteps.Add(new TimeCaptureWithSpectrumMetricStep { Name = "Unrelated suite" });
        var path = Path.Combine(root.Path, "dynamic-spectrum.TapPlan");
        plan.Save(path);
        var session = new OpenTapSession(new AppSettings { DataDirectory = root.Path, IsEngineerDebugMode = true });
        await session.LoadPlanAsync(path);
        var unscored = await session.RunAsync();
        Assert.True(unscored.Result == RunResult.Passed, unscored.ErrorMessage);
        var capture = unscored.Samples.First(row => row.IsCapture && row.CaptureCoordinateUnit == "Hz" && row.Unit == "dBV");
        var profile = new SpectrumEnvelope("tracking", 1, capture.EffectiveMetricKey, "dBV", "Tests",
            DateTimeOffset.UnixEpoch, "Verify dynamic carrier",
            [new(8000, -30, -100, 100), new(9000, -30, -100, 100)],
            [new("Sweep", 8000, 9000, 100, 10)])
        {
            CaptureProducerStepId = captureStep.Id,
            ScoringBasis = SpectrumEnvelope.PublishedPeakBins,
            FrequencyBinding = integer
                ? new("f_ref", "Hz", 50, 500, 8000) { ReferenceMultiplier = 38 }
                : new("carrier", "kHz", 9, 10, 8000, ProducerStepId: relative ? producer.Id : null)
                {
                    ReferenceMultiplier = 0.95,
                },
        };
        if (proportional)
        {
            profile = profile with
            {
                Knots = [new(4750, -30, -100, 100), new(5250, -30, -100, 100)],
                Bands = [new("Sweep", 4750, 5250, 100, 5)],
                FrequencyBinding = profile.FrequencyBinding! with
                {
                    Mode = "proportional",
                    AnchorHz = integer ? 125 : 5000,
                    ReferenceMultiplier = null,
                },
            };
        }
        ProgramSessionField field = integer
            ? new("f_ref", "Reference frequency", ProgramSessionField.Integer, true) { Minimum = 50, Maximum = 500, Unit = "Hz" }
            : new("carrier", "Carrier (kHz)", ProgramSessionField.Number);
        var sidecar = new ProgramSidecar { SessionFields = [field], SpectrumEnvelopes = [profile] };
        await File.WriteAllTextAsync(Path.ChangeExtension(path, ".program.json"),
            JsonSerializer.Serialize(sidecar, ProgramCatalogJsonContext.Default.ProgramSidecar));
        await session.LoadPlanAsync(path);
        var confirmed = new OperatorSession();
        Assert.True(confirmed.TryConfirm(ProgramRequirements.FromSidecar(sidecar, "board"), "DUT-42", null, null, "Kim", "board",
            new Dictionary<string, string> { [field.Id] = integer ? "250" : "10" }, out var error, out _), error);
        Assert.Equal(JsonValueKind.Number, confirmed.SessionFields[field.Id].ValueKind);
        await session.ApplyStationAndDutAsync(new StationProfile(new Dictionary<string, string>()), confirmed.ToDutIdentity());

        var result = await session.RunAsync();
        if (!acceptedInput)
        {
            var rejected = Assert.Single(result.SpectrumEnvelopeResults);
            Assert.Equal(RunResult.Error, result.Result);
            Assert.Equal("Error", rejected.Verdict);
            Assert.Null(rejected.ResolvedFrequency);
            Assert.Contains("valid earlier 'carrier' input in kHz", rejected.Detail, StringComparison.Ordinal);
            return;
        }
        Assert.True(result.Result == RunResult.Passed, result.ErrorMessage);
        var accepted = Assert.Single(result.SpectrumEnvelopeResults);
        Assert.Equal("Pass", accepted.Verdict);
        var geometry = Assert.IsType<SpectrumResolvedFrequency>(accepted.ResolvedFrequency);
        Assert.Equal(integer ? 250 : 10_000, geometry.ReferenceHz);
        Assert.Equal(proportional ? "proportional" : null, geometry.Mode);
        Assert.Equal(proportional ? 1 : 0, result.Samples.Count(row => row.SkipReason == "Not fitted"));
        Assert.Equal(10, geometry.Bands[0].MaximumGapHz);
        Assert.Equal(9500, geometry.Knots[0].Hz);
        Assert.Equal(10_500, geometry.Knots[^1].Hz);
        Assert.Equal(relative ? Assert.Single(result.Samples, row => row.EffectiveMetricKey == "carrier").StepRunId : null,
            geometry.SourceStepRunId);

        var selected = await session.RunSelectionAsync(Assert.Single(session.StepTree, step => step.Name == suite.Name).Path);
        Assert.True(selected.Result == RunResult.Passed, selected.ErrorMessage);
        var selectedAcceptance = Assert.Single(selected.SpectrumEnvelopeResults);
        Assert.NotEqual(accepted.StepRunId, selectedAcceptance.StepRunId);
        Assert.Equal(geometry.Knots, selectedAcceptance.ResolvedFrequency!.Knots);
        _ = Assert.Single(selected.SpectrumEnvelopes);

        var unrelated = await session.RunSelectionAsync(Assert.Single(session.StepTree, step => step.Name == "Unrelated suite").Path);
        Assert.True(unrelated.Result == RunResult.Passed, unrelated.ErrorMessage);
        Assert.Empty(unrelated.SpectrumEnvelopes);
        Assert.Empty(unrelated.SpectrumEnvelopeResults);
        if (relative)
        {
            var isolated = await session.RunSelectionAsync(Assert.Single(session.StepTree.SelectMany(step => step.Children),
                step => step.Name == captureStep.Name).Path);
            Assert.Equal(RunResult.Error, isolated.Result);
            Assert.Contains("earlier frequency producer", isolated.ErrorMessage, StringComparison.Ordinal);
            var frequency = session.StepTree.SelectMany(step => step.Children).Single(step => step.Id == producer.Id.ToString());
            var signal = session.StepTree.SelectMany(step => step.Children).Single(step => step.Id == captureStep.Id.ToString());
            var missing = await session.RunSelectionAsync(["Unrelated suite", signal.Path]);
            Assert.Equal(RunResult.Error, missing.Result);
            Assert.Contains("earlier frequency producer", missing.ErrorMessage);
            Assert.Empty(missing.Samples);
            var complete = await session.RunSelectionAsync([signal.Path, frequency.Path]);
            Assert.Equal(RunResult.Passed, complete.Result);
            Assert.Equal("Pass", Assert.Single(complete.SpectrumEnvelopeResults).Verdict);
            Assert.True(session.TrySetStepEnabled(frequency.Path, false));
            var diagnostic = await session.RunAsync();
            Assert.Equal(RunExecutionScopes.DiagnosticSelection, diagnostic.ExecutionScope);
            Assert.Equal(RunResult.Error, diagnostic.Result);
            Assert.Contains("earlier frequency producer", diagnostic.ErrorMessage);
            Assert.Empty(diagnostic.Samples);

        }
    }

    [Theory]
    [InlineData(false, false, false)]
    [InlineData(true, false, false)]
    [InlineData(false, true, false)]
    [InlineData(false, false, true)]
    public async Task Selected_runs_score_fresh_evidence_and_fail_for_missing_or_conflicting_spectra(bool bound, bool conflicting, bool mixed)
    {
        using var root = new TempDataDirectory();
        var capture = new InstrumentEvidenceStep { Name = "Evidence" };
        var unrelated = new TimeCaptureWithSpectrumMetricStep { Name = "Time capture", MixedUnits = mixed };
        if (conflicting) unrelated.Basis = "PointSamples";
        var plan = new TestPlan();
        plan.ChildTestSteps.Add(capture);
        plan.ChildTestSteps.Add(unrelated);
        var alternateProducer = new VerdictNeutralStep();
        if (mixed) plan.ChildTestSteps.Add(alternateProducer);
        var path = Path.Combine(root.Path, "selection.TapPlan");
        plan.Save(path);
        var profile = new SpectrumEnvelope("selected", 1, "SpectrumAnalyzerFetchSpectrum", "dBV", "Test",
            DateTimeOffset.UnixEpoch, "Scope coverage", [new(9500, -30, -100, 0), new(10500, -30, -100, 0)],
            [new("Band", 9500, 10500, 100, 1)])
        {
            CaptureProducerStepId = bound ? unrelated.Id : null,
            ScoringBasis = SpectrumEnvelope.PublishedPeakBins,
        };
        await File.WriteAllTextAsync(Path.ChangeExtension(path, ".program.json"), JsonSerializer.Serialize(new ProgramSidecar
        {
            SpectrumEnvelopes = mixed
                ? [profile, profile with { Id = "other-unit", Unit = "dBm", CaptureProducerStepId = alternateProducer.Id }]
                : [profile],
        }, ProgramCatalogJsonContext.Default.ProgramSidecar));
        var session = new OpenTapSession(new AppSettings { DataDirectory = root.Path });
        await session.LoadPlanAsync(path);
        var first = await session.RunSelectionAsync(Assert.Single(session.StepTree, step => step.Name == capture.Name).Path);
        Assert.True(first.Result == RunResult.Passed, first.ErrorMessage);
        if (bound) Assert.Empty(first.SpectrumEnvelopeResults);
        else Assert.Equal("Pass", Assert.Single(first.SpectrumEnvelopeResults).Verdict);

        var second = await session.RunSelectionAsync(Assert.Single(session.StepTree, step => step.Name == unrelated.Name).Path);
        Assert.DoesNotContain(second.Samples, sample => sample.IsCapture && sample.CaptureCoordinateUnit == "Hz" && sample.Unit == "dBV");
        Assert.NotEmpty(second.Samples);
        if (bound || conflicting || mixed)
        {
            Assert.Equal(RunResult.Error, second.Result);
            Assert.Equal("Error", Assert.Single(second.SpectrumEnvelopeResults).Verdict);
            Assert.Contains(bound ? "Expected a dBV spectrum" : "incompatible spectrum rows", second.ErrorMessage, StringComparison.Ordinal);
        }
        else
        {
            Assert.True(second.Result == RunResult.Passed, second.ErrorMessage);
            Assert.Empty(second.SpectrumEnvelopeResults);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Missing_bound_spectrum_fails_even_when_the_producer_returns_without_a_verdict(bool selected)
    {
        using var root = new TempDataDirectory();
        var producer = new VerdictNeutralStep();
        var plan = new TestPlan();
        plan.ChildTestSteps.Add(producer);
        var path = Path.Combine(root.Path, "required.TapPlan");
        plan.Save(path);
        var profile = new SpectrumEnvelope("required", 1, "trace", "dBV", "Tests", DateTimeOffset.UnixEpoch,
            "Expected capture", [new(0, -5, -10, 0), new(1, -5, -10, 0)], [new("Sweep", 0, 1, 1, 1)])
        {
            CaptureProducerStepId = producer.Id,
        };
        await File.WriteAllTextAsync(Path.ChangeExtension(path, ".program.json"),
            JsonSerializer.Serialize(new ProgramSidecar { SpectrumEnvelopes = [profile] }, ProgramCatalogJsonContext.Default.ProgramSidecar));
        var session = new OpenTapSession(new AppSettings { DataDirectory = root.Path });
        await session.LoadPlanAsync(path);
        var run = selected ? await session.RunSelectionAsync(Assert.Single(session.StepTree).Path) : await session.RunAsync();
        Assert.Equal(RunResult.Error, run.Result);
        Assert.Contains("Expected a dBV spectrum", Assert.Single(run.SpectrumEnvelopeResults).Detail, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Custom_capture_interval_columns_reach_spectrum_acceptance(bool overlapping)
    {
        using var root = new TempDataDirectory();
        var plan = new TestPlan();
        var producer = new TimeCaptureWithSpectrumMetricStep
        {
            Basis = "PeakBins",
            CoordinateUnit = "Hz",
            FirstEnd = overlapping ? 1.5 : 1,
        };
        plan.ChildTestSteps.Add(producer);
        var path = Path.Combine(root.Path, "custom-peaks.TapPlan");
        plan.Save(path);
        var profile = new SpectrumEnvelope("custom", 1, "SpectrumAnalyzerFetchSpectrum", "dBV", "Tests",
            DateTimeOffset.UnixEpoch, "Custom peak intervals", [new(0, -5, -10, 0), new(1, -5, -10, 0)],
            [new SpectrumBand("Sweep", 0, 1, null, 1) { MaximumMeanExcursionDb = 0 }])
        {
            CaptureProducerStepId = producer.Id,
            ScoringBasis = SpectrumEnvelope.PublishedPeakBins,
        };
        await File.WriteAllTextAsync(Path.ChangeExtension(path, ".program.json"),
            JsonSerializer.Serialize(new ProgramSidecar { SpectrumEnvelopes = [profile] }, ProgramCatalogJsonContext.Default.ProgramSidecar));
        var session = new OpenTapSession(new AppSettings { DataDirectory = root.Path });
        await session.LoadPlanAsync(path);
        var result = await session.RunSelectionAsync(Assert.Single(session.StepTree).Path);
        Assert.Equal(overlapping ? RunResult.Error : RunResult.Passed, result.Result);
        Assert.Equal(overlapping ? "Error" : "Pass", Assert.Single(result.SpectrumEnvelopeResults).Verdict);
        Assert.Equal(new double?[] { 0, 1 }, result.Samples.Select(row => row.CaptureIntervalStart));
        Assert.Equal(new double?[] { producer.FirstEnd, 2 }, result.Samples.Select(row => row.CaptureCoordinateEnd));
    }

    [Fact]
    public async Task Retaining_cleanup_does_not_enable_ordinary_children_of_an_authored_disabled_group()
    {
        using var root = new TempDataDirectory();
        var plan = new TestPlan();
        var suite = new TestGroupStep { Name = "Selected suite" };
        var disabled = new TestGroupStep { Name = "Disabled branch", Enabled = false };
        var ordinary = new PublishBandScalarStep { MetricName = "disabled.metric", Value = 1, Unit = "V" };
        var cleanup = new FixtureCleanupStep();
        disabled.ChildTestSteps.Add(ordinary);
        disabled.ChildTestSteps.Add(cleanup);
        suite.ChildTestSteps.Add(disabled);
        plan.ChildTestSteps.Add(suite);
        var path = Path.Combine(root.Path, "disabled-cleanup.TapPlan");
        plan.Save(path);
        var session = new OpenTapSession(new AppSettings { DataDirectory = root.Path, IsEngineerDebugMode = true });
        await session.LoadPlanAsync(path);
        var result = await session.RunSelectionAsync(Assert.Single(session.StepTree).Path);
        Assert.True(result.Result == RunResult.Passed, result.ErrorMessage);
        Assert.Contains(result.Steps, step => step.StepId == cleanup.Id.ToString() && step.Passed);
        var diagnostic = await session.RunSelectionAsync([suite.Name]);
        Assert.Contains(diagnostic.Steps, step => step.StepId == cleanup.Id.ToString() && step.Passed);
        Assert.DoesNotContain(diagnostic.Samples, sample => sample.EffectiveMetricKey == "disabled.metric");
        Assert.DoesNotContain(result.Samples, sample => sample.EffectiveMetricKey == "disabled.metric");
        Assert.False(Assert.Single(Assert.Single(session.StepTree).Children).Enabled);
    }

    public sealed class FixtureCleanupStep : TestStep, ISafeShutdownStep, IExecutionResourceCost
    {
        public int MaximumHardwareOperations => 0;
        public int MaximumSafetyCleanupOperations => 0;
        public override void Run() => UpgradeVerdict(Verdict.Pass);
    }

    public sealed class VerdictNeutralStep : TestStep
    {
        public override void Run() { }
    }

    [Theory]
    [InlineData("\"spectrumenvelopes\": []", "spectrumEnvelopes")]
    [InlineData("\"spectrumEnvelopes\":[{\"frequencyBinding\":{\"mode\":null}}]", "mode")]
    [InlineData("\"spectrumEnvelopes\":[{\"frequencyBinding\":{\"mode\":\"invalid\"}}]", "mode")]
    [InlineData("\"spectrumEnvelopes\":[{\"frequencyBinding\":{\"mode\":\"offset\",\"mode\":\"proportional\"}}]", "mode")]
    [InlineData("\"nativeGpibSimulationscenario\": \"training\"", "nativeGpibSimulationScenario")]
    [InlineData("\"spectrumEnvelopes\": [{\"bands\":[{\"maximumPeakExcursionDB\":1}]}]", "maximumPeakExcursionDB")]
    [InlineData("\"spectrumEnvelopes\": [{\"bands\":[{\"maximumPeakExcursionDb\":1,\"maximumPeakExcursionDb\":2}]}]", "maximumPeakExcursionDb")]
    public async Task Load_and_plan_validation_refuse_ambiguous_spectrum_or_training_declarations(string declaration, string key)
    {
        using var root = new TempDataDirectory();
        var plan = new TestPlan();
        plan.ChildTestSteps.Add(new PublishBandScalarStep());
        var path = Path.Combine(root.Path, "invalid-sidecar.TapPlan");
        plan.Save(path);
        await File.WriteAllTextAsync(Path.ChangeExtension(path, ".program.json"), "{" + declaration + "}");

        var session = new OpenTapSession(new AppSettings { DataDirectory = root.Path, UseMockVisa = true });
        var error = await Assert.ThrowsAsync<InvalidDataException>(() => session.LoadPlanAsync(path));
        Assert.Contains(key, error.Message, StringComparison.Ordinal);
        Assert.Contains(PlanContractValidator.ValidateFile(path).Findings,
            finding => finding.Code == PlanContractValidator.Codes.SidecarInvalid && finding.Message.Contains(key, StringComparison.Ordinal));
    }

    public sealed class TimeCaptureWithSpectrumMetricStep : TestStep
    {
        public string Basis { get; set; } = "InstrumentComponents NominalSweepPositions PeakBins";
        public string CoordinateUnit { get; set; } = "s";
        public double FirstEnd { get; set; }
        public bool MixedUnits { get; set; }

        public override void Run()
        {
            var id = Guid.NewGuid().ToString("D");
            List<string> columns = ["Channel", "Value", "Unit", "CaptureId", "Coordinate", "CoordinateUnit", "CoordinateBasis"];
            Array[] data =
            [
                new[] { "SpectrumAnalyzerFetchSpectrum", "SpectrumAnalyzerFetchSpectrum" },
                new[] { -5.0, -6.0 }, new[] { "dBV", MixedUnits ? "dBm" : "dBV" }, new[] { id, id }, new[] { 0d, 1d },
                new[] { CoordinateUnit, MixedUnits ? "Hz" : CoordinateUnit }, new[] { Basis, Basis },
            ];
            if (FirstEnd > 0)
            {
                columns.AddRange(["IntervalStart", "CoordinateEnd"]);
                data = [.. data, new[] { 0d, 1d }, new[] { FirstEnd, 2d }];
            }
            Results.PublishTable("Capture", columns, data);
            UpgradeVerdict(Verdict.Pass);
        }
    }
}
