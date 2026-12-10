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
    [InlineData(false, "carrier", "kHz", true)]
    [InlineData(true, "carrier", "kHz", true)]
    [InlineData(true, "carrier", "Hz", false)]
    [InlineData(true, "different.metric", "kHz", false)]
    public async Task Host_resolves_frequency_from_a_confirmed_field_or_the_actual_scalar_publication(
        bool relative, string sourceKey, string sourceUnit, bool acceptedInput)
    {
        using var root = new TempDataDirectory();
        var producer = new PublishBandScalarStep { MetricName = sourceKey, Value = 10, Unit = sourceUnit };
        var plan = new TestPlan();
        plan.ChildTestSteps.Add(producer);
        plan.ChildTestSteps.Add(new InstrumentEvidenceStep());
        var path = Path.Combine(root.Path, "dynamic-spectrum.TapPlan");
        plan.Save(path);
        var session = new OpenTapSession(new AppSettings { DataDirectory = root.Path });
        await session.LoadPlanAsync(path);
        var unscored = await session.RunAsync();
        Assert.True(unscored.Result == RunResult.Passed, unscored.ErrorMessage);
        var capture = unscored.Samples.First(row => row.IsCapture && row.CaptureCoordinateUnit == "Hz" && row.Unit == "dBV");
        var profile = new SpectrumEnvelope("tracking", 1, capture.EffectiveMetricKey, "dBV", "Tests",
            DateTimeOffset.UnixEpoch, "Verify dynamic carrier",
            [new(8000, -30, -100, 100), new(9000, -30, -100, 100)],
            [new("Sweep", 8000, 9000, 100, 10)])
        {
            FrequencyBinding = new("carrier", "kHz", 9, 10, 8000, ProducerStepId: relative ? producer.Id : null)
            {
                ReferenceMultiplier = 0.95,
            },
        };
        await File.WriteAllTextAsync(Path.ChangeExtension(path, ".program.json"), JsonSerializer.Serialize(new ProgramSidecar
        {
            SessionFields = [new ProgramSessionField("carrier", "Carrier (kHz)", ProgramSessionField.Number)],
            SpectrumEnvelopes = [profile],
        }, ProgramCatalogJsonContext.Default.ProgramSidecar));
        await session.LoadPlanAsync(path);
        using var value = JsonDocument.Parse("10");
        await session.ApplyStationAndDutAsync(new StationProfile(new Dictionary<string, string>()), new DutIdentity("fixture")
        {
            SessionFields = new Dictionary<string, JsonElement> { ["carrier"] = value.RootElement },
        });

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
        Assert.Equal(10_000, geometry.ReferenceHz);
        Assert.Equal(9500, geometry.Knots[0].Hz);
        Assert.Equal(10_500, geometry.Knots[^1].Hz);
        Assert.Equal(relative ? Assert.Single(result.Samples, row => row.EffectiveMetricKey == "carrier").StepRunId : null,
            geometry.SourceStepRunId);
    }

    [Theory]
    [InlineData("\"spectrumenvelopes\": []", "spectrumEnvelopes")]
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
}
