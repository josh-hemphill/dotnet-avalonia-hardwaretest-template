using System.Text.Json;
using HardwareTest.Core.Runs;
using HardwareTest.Core.Serialization;
using HardwareTest.Core.Spectra;
using HardwareTest.OpenTap.Host;
using HardwareTest.OpenTap.Host.Worker;
using HardwareTest.Tests.Fixtures;
using Xunit;

namespace HardwareTest.Tests.Spectra;

public sealed class ProportionalFrequencyTests
{
    private static SpectrumFrequencyBinding Binding => new("f_ref", "Hz", 0, 500, 100) { Mode = "proportional" };

    private static SpectrumEnvelope Profile => new("harmonic", 1, "trace", "dBV", "Bench engineering",
        DateTimeOffset.UnixEpoch, "Track the second harmonic",
        [new(196, 0, -1, 1), new(200, 2, 1, 3)], [new("Second", 196, 200, 1, 2)])
    { FrequencyBinding = Binding };

    private static StoredSample[] Capture(double end, double gap, string basis = "PointSamples")
    {
        var execution = Guid.NewGuid();
        return [Point(end - (2 * gap), 0), Point(end - gap, 1), Point(end, 2)];

        StoredSample Point(double hz, double value)
        {
            return new()
            {
                IsCapture = true,
                CaptureId = "trace",
                StepRunId = execution,
                CaptureCoordinateUnit = "Hz",
                CaptureCoordinateBasis = basis,
                CaptureCoordinate = hz,
                MetricKey = "trace",
                Unit = "dBV",
                Value = value,
            };
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_fractional_gap_exactly_at_the_maximum_is_allowed_and_the_next_larger_one_is_not(bool peaks)
    {
        // 100.98 - 99.96 is a little more than 1.02 in binary.
        var profile = Profile with { ScoringBasis = peaks ? SpectrumEnvelope.PublishedPeakBins : null };
        var samples = Capture(102, 1.02, peaks ? "PeakBins" : "PointSamples");
        samples[0].CaptureCoordinate = 99.96;
        samples[1].CaptureCoordinate = 100.98;
        var fields = new Dictionary<string, JsonElement> { ["f_ref"] = JsonSerializer.SerializeToElement(51) };
        var result = SpectrumEnvelopeEvaluator.Evaluate(profile, samples, fields);
        Assert.Equal(1.02, Assert.Single(result.ResolvedFrequency!.Bands).MaximumGapHz);
        Assert.Equal("Pass", result.Verdict);
        foreach (var beside in new[] { Math.BitIncrement(100.98), Math.BitDecrement(100.98) })
        {
            samples[1].CaptureCoordinate = beside;
            Assert.Equal("Error", SpectrumEnvelopeEvaluator.Evaluate(profile, samples, fields).Verdict);
        }
    }

    [Theory]
    [InlineData(50, 100, 1, false)]
    [InlineData(300, 600, 6, false)]
    [InlineData(50, 100, 1, true)]
    [InlineData(300, 600, 6, true)]
    public void Harmonic_limits_and_maximum_gap_follow_reference_in_physical_hz(int input, int end, int gap, bool peaks)
    {
        var profile = Profile with { ScoringBasis = peaks ? SpectrumEnvelope.PublishedPeakBins : null };
        var samples = Capture(end, gap, peaks ? "PeakBins" : "PointSamples");
        var fields = new Dictionary<string, JsonElement> { ["F_REF"] = JsonSerializer.SerializeToElement(input) };
        var result = SpectrumEnvelopeEvaluator.Evaluate(profile, samples, fields);
        Assert.Equal("Pass", result.Verdict);
        var resolved = Assert.IsType<SpectrumResolvedFrequency>(result.ResolvedFrequency);
        Assert.Equal("proportional", resolved.Mode);
        Assert.Equal(input, resolved.ReferenceHz);
        Assert.Equal(end, resolved.Knots[^1].Hz);
        var band = Assert.Single(resolved.Bands);
        Assert.Equal(end - (2 * gap), band.StartHz);
        Assert.Equal(end, band.EndHz);
        Assert.Equal(gap, band.MaximumGapHz);
        Assert.Equal(0, samples[1].LimitLow);
        Assert.Equal(2, samples[1].LimitHigh);
        Assert.Equal(2, profile.Bands[0].MaximumGapHz);
        Assert.Equal(200, profile.Knots[^1].Hz);

        samples[1].CaptureCoordinate = Math.BitIncrement(end - gap);
        Assert.Equal("Error", SpectrumEnvelopeEvaluator.Evaluate(profile, samples, fields).Verdict);
        Assert.Equal("Error", SpectrumEnvelopeEvaluator.Evaluate(profile, samples, null).Verdict);
    }

    [Theory]
    [InlineData(100, 150, 110)]
    [InlineData(50, 100, 110)]
    [InlineData(100, 300, 110)]
    [InlineData(100, 300, 333)]
    [InlineData(110, 130, 100)]
    [InlineData(110, 130, 50)]
    [InlineData(103, 171, 401)]
    public void A_failing_reading_on_any_limit_is_always_judged(int start, int end, int input)
    {
        var width = (end - start) / 2;
        var profile = Profile with
        {
            Knots = [new(start, 0, -1, 1), new(end, 0, -1, 1)],
            Bands = [new("Range", start, end, 1, width + 1)],
        };
        // Both 100 * (110 / 100.0) and 110 / 100.0 * 100 are slightly more than 110, and a limit
        // placed there skips the reading.
        var fields = new Dictionary<string, JsonElement> { ["f_ref"] = JsonSerializer.SerializeToElement(input) };
        foreach (var failing in new[] { start, end })
        {
            var samples = new[] { start, start + width, end, end + width }.Select((hz, index) =>
            {
                var row = Capture(1000, 1)[0];
                (row.StepRunId, row.CaptureCoordinate, row.Value) = (new Guid(1, 2, 3, [4, 5, 6, 7, 8, 9, 10, 11]), hz * input / 100.0, hz == failing ? 9 : 0);
                return row;
            }).ToArray();
            var result = SpectrumEnvelopeEvaluator.Evaluate(profile, samples, fields);
            Assert.True(result.Verdict == "Fail", result.Detail);
            Assert.Equal(3, Assert.Single(result.Bands).Points);
        }
    }

    [Theory]
    [InlineData("kHz", 1.001, 1001)]
    [InlineData("MHz", 0.0011, 1100)]
    [InlineData("GHz", 1.1e-6, 1100)]
    [InlineData("kHz", 0.057, 57)]
    public void An_input_in_a_larger_unit_places_limits_on_the_exact_frequency(string unit, double input, double hz)
    {
        var profile = Profile with { FrequencyBinding = Binding with { Unit = unit } };
        var resolved = SpectrumEnvelopeEvaluator.PreviewFrequency(profile, input);
        Assert.Equal(hz, resolved.ReferenceHz);
        Assert.Equal([hz * 196 / 100, hz * 2], resolved.Knots.Select(knot => knot.Hz));
        Assert.Equal(hz * 2 / 100, resolved.Bands[0].MaximumGapHz);
    }

    [Fact]
    public void Geometry_saved_with_the_earlier_rounding_stays_readable_but_a_changed_limit_does_not()
    {
        var samples = Capture(600, 6);
        var fields = new Dictionary<string, JsonElement> { ["f_ref"] = JsonSerializer.SerializeToElement(300) };
        var result = SpectrumEnvelopeEvaluator.Evaluate(Profile, samples, fields);
        var geometry = result.ResolvedFrequency!;
        TestRunRecord Saved(Func<double, double> hz, double golden = 0)
        {
            var saved = geometry with
            {
                ReferenceHz = hz(geometry.ReferenceHz),
                Knots = [.. geometry.Knots.Select(knot => knot with { Hz = hz(knot.Hz), Golden = knot.Golden + golden })],
                Bands = [.. geometry.Bands.Select(band => band with { StartHz = hz(band.StartHz), EndHz = hz(band.EndHz) })],
            };
            return new()
            {
                Samples = [.. samples],
                SessionFields = fields,
                SpectrumEnvelopes = [new("plan", Profile, "digest", DateTimeOffset.UnixEpoch)],
                SpectrumEnvelopeResults = [result with { ResolvedFrequency = saved }],
            };
        }

        RunExecutionScopes.RequireConsistentEvidence(Saved(Math.BitIncrement));
        _ = Assert.Throws<InvalidDataException>(() => RunExecutionScopes.RequireConsistentEvidence(Saved(hz => hz * (1 + 1e-12))));
        _ = Assert.Throws<InvalidDataException>(() => RunExecutionScopes.RequireConsistentEvidence(Saved(hz => hz, 1e-9)));
        _ = Assert.Throws<InvalidDataException>(() => RunExecutionScopes.RequireConsistentEvidence(Saved(_ => double.PositiveInfinity)));
    }

    [Fact]
    public void Saved_geometry_within_rounding_still_has_to_be_in_order()
    {
        var profile = Profile with { Knots = [Profile.Knots[0], new(Math.BitDecrement(200), 2, 1, 3), Profile.Knots[1]] };
        var samples = Capture(600, 6);
        var fields = new Dictionary<string, JsonElement> { ["f_ref"] = JsonSerializer.SerializeToElement(300) };
        var result = SpectrumEnvelopeEvaluator.Evaluate(profile, samples, fields);
        var geometry = result.ResolvedFrequency!;
        void Read(SpectrumResolvedFrequency saved)
        {
            RunExecutionScopes.RequireConsistentEvidence(new()
            {
                Samples = [.. samples],
                SessionFields = fields,
                SpectrumEnvelopes = [new("plan", profile, "digest", DateTimeOffset.UnixEpoch)],
                SpectrumEnvelopeResults = [result with { ResolvedFrequency = saved }],
            });
        }

        Read(geometry);
        // Each is as close to the exact position as the earlier rounding.
        _ = Assert.Throws<InvalidDataException>(() => Read(geometry with { Bands = [geometry.Bands[0] with { EndHz = geometry.Knots[1].Hz }] }));
        _ = Assert.Throws<InvalidDataException>(() => Read(geometry with { Bands = [geometry.Bands[0] with { EndHz = Math.BitIncrement(600d) }] }));
        _ = Assert.Throws<InvalidDataException>(() => Read(geometry with { Knots = [geometry.Knots[0], geometry.Knots[1] with { Hz = 600 }, geometry.Knots[2]] }));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Earlier_rounding_must_preserve_whether_two_bands_touch(bool touching)
    {
        var profile = Profile with
        {
            Bands = [new("Lower", 196, 198, 1, 2), new("Upper", touching ? 198 : Math.BitIncrement(198), 200, 1, 2)],
        };
        var samples = Capture(600, 6);
        var fields = new Dictionary<string, JsonElement> { ["f_ref"] = JsonSerializer.SerializeToElement(300) };
        var result = SpectrumEnvelopeEvaluator.Evaluate(profile, samples, fields);
        var geometry = result.ResolvedFrequency!;
        void Read(double start)
        {
            var saved = geometry with { Bands = [geometry.Bands[0], geometry.Bands[1] with { StartHz = start }] };
            RunExecutionScopes.RequireConsistentEvidence(new()
            {
                Samples = [.. samples],
                SessionFields = fields,
                SpectrumEnvelopes = [new("plan", profile, "digest", DateTimeOffset.UnixEpoch)],
                SpectrumEnvelopeResults = [result with { ResolvedFrequency = saved }],
            });
        }

        Read(geometry.Bands[1].StartHz);
        var end = geometry.Bands[0].EndHz;
        _ = Assert.Throws<InvalidDataException>(() => Read(touching ? Math.BitIncrement(end) : end));
    }

    [Fact]
    public void Measured_khz_input_requires_the_earlier_execution_in_the_same_iteration()
    {
        var producer = new StoredSample
        {
            ProducerStepId = Guid.NewGuid(),
            StepRunId = Guid.NewGuid(),
            MetricKey = "f_ref",
            DisplayRole = "scalar",
            Unit = "kHz",
            Value = 0.3,
            Timestamp = DateTimeOffset.UnixEpoch,
            LoopRunId = Guid.NewGuid(),
            IterationIndex = 2,
        };
        var profile = Profile with { FrequencyBinding = Binding with { ProducerStepId = producer.ProducerStepId, Unit = "kHz" } };
        var samples = Capture(600, 6);
        foreach (var row in samples)
        {
            row.LoopRunId = producer.LoopRunId;
            row.IterationIndex = 2;
            row.Timestamp = producer.Timestamp.AddSeconds(1);
        }
        SpectrumEnvelopeResult Evaluate()
        {
            return SpectrumEnvelopeEvaluator.Evaluate(profile, [producer, .. samples]);
        }

        var result = Evaluate();
        Assert.Equal("Pass", result.Verdict);
        var resolved = Assert.IsType<SpectrumResolvedFrequency>(result.ResolvedFrequency);
        Assert.Equal(producer.StepRunId, resolved.SourceStepRunId);
        Assert.Equal(producer.LoopRunId, resolved.SourceLoopRunId);
        Assert.Equal(2, resolved.SourceIterationIndex);
        Assert.Equal(300, resolved.ReferenceHz);
        Assert.Equal(600, resolved.Knots[^1].Hz);
        var run = new TestRunRecord
        {
            Samples = [producer, .. samples],
            SpectrumEnvelopes = [new("plan", profile, "digest", DateTimeOffset.UnixEpoch)],
            SpectrumEnvelopeResults = [result],
        };
        RunExecutionScopes.RequireConsistentEvidence(run);
        run.SpectrumEnvelopeResults = [result with { CaptureId = "missing" }];
        _ = Assert.Throws<InvalidDataException>(() => RunExecutionScopes.RequireConsistentEvidence(run));
        run.SpectrumEnvelopeResults = [result with { StepRunId = Guid.NewGuid() }];
        _ = Assert.Throws<InvalidDataException>(() => RunExecutionScopes.RequireConsistentEvidence(run));
        run.SpectrumEnvelopeResults = [result];
        Assert.Equal("Error", SpectrumEnvelopeEvaluator.Evaluate(profile, samples).Verdict);
        Assert.Equal("Error", SpectrumEnvelopeEvaluator.Evaluate(profile, [.. samples, producer]).Verdict);
        Assert.Equal("Error", SpectrumEnvelopeEvaluator.Evaluate(profile, [producer, producer, .. samples]).Verdict);
        producer.IterationIndex = 3;
        _ = Assert.Throws<InvalidDataException>(() => RunExecutionScopes.RequireConsistentEvidence(run));
        Assert.Equal("Error", Evaluate().Verdict);
        producer.IterationIndex = 2;
        producer.Unit = "MHz";
        Assert.Equal("Error", Evaluate().Verdict);
        producer.Unit = "kHz";
        producer.Value = 0;
        Assert.Equal("Error", Evaluate().Verdict);
        producer.Value = 0.3;
        producer.StepRunId = samples[0].StepRunId;
        Assert.Equal("Error", Evaluate().Verdict);
    }

    [Fact]
    public void Incompatible_modes_units_bounds_and_numbers_cannot_resolve()
    {
        foreach (var binding in new[]
        {
            Binding with { Mode = "Proportional" }, Binding with { Mode = "unknown" }, Binding with { Unit = "kHz/s" },
            Binding with { AnchorHz = 0 }, Binding with { AnchorHz = double.NaN }, Binding with { Maximum = 0 },
            Binding with { Scale = 2 }, Binding with { ReferenceMultiplier = 0.5 }, Binding with { ProducerStepId = Guid.Empty },
            Binding with { Maximum = double.MaxValue, Unit = "GHz" },
        })
        {
            Assert.NotNull(SpectrumEnvelopeEvaluator.DeclarationError([Profile with { FrequencyBinding = binding }]));
        }

        foreach (var input in new[] { 0, -1, double.NaN, double.PositiveInfinity, double.Epsilon, 501 })
            _ = Assert.Throws<InvalidDataException>(() => SpectrumEnvelopeEvaluator.PreviewFrequency(Profile, input));
        Assert.Null(SpectrumEnvelopeEvaluator.DeclarationError([Profile with { FrequencyBinding = Binding with { ReferenceMultiplier = 1 } }]));
        var quoted = new Dictionary<string, JsonElement> { ["f_ref"] = JsonSerializer.SerializeToElement("50") };
        Assert.NotNull(SpectrumEnvelopeEvaluator.SessionFrequencyError(Profile, quoted));
        Assert.NotNull(ProgramSidecar.SpectrumDeclarationError([Profile], [new("f_ref", "Reference", "string")]));
        Assert.NotNull(ProgramSidecar.SpectrumDeclarationError([Profile], [new("f_ref", "Reference", "integer") { Unit = "MHz" }]));
    }

    [Fact]
    public void A_valid_dc_knot_stays_at_zero_but_underflow_overflow_and_collapsing_positions_are_rejected()
    {
        var dc = Profile with { Knots = [new(0, 0, -1, 1), .. Profile.Knots] };
        Assert.Equal(0, SpectrumEnvelopeEvaluator.PreviewFrequency(dc, 50).Knots[0].Hz);
        void Invalid(SpectrumEnvelope profile, double input)
        {
            Assert.Null(SpectrumEnvelopeEvaluator.DeclarationError([profile]));
            _ = Assert.Throws<InvalidDataException>(() => SpectrumEnvelopeEvaluator.PreviewFrequency(profile, input));
        }
        Invalid(Profile with { FrequencyBinding = Binding with { AnchorHz = double.Epsilon } }, 50);
        Invalid(Profile with { FrequencyBinding = Binding with { AnchorHz = double.MaxValue } }, double.Epsilon);
        Invalid(Profile with { Knots = [new(double.Epsilon, 0, -1, 1), .. Profile.Knots] }, 50);
        Invalid(Profile with { Knots = [.. Profile.Knots, new(double.MaxValue, 0, -1, 1)] }, 300);
        Invalid(Profile with { Bands = [Profile.Bands[0] with { MaximumGapHz = double.MaxValue }] }, 300);
        Invalid(Profile with { Bands = [Profile.Bands[0] with { MaximumGapHz = double.Epsilon }] }, 50);
        // At x3 these two adjacent doubles round to the same physical coordinate.
        var lower = Math.BitIncrement(1.5);
        var upper = Math.BitIncrement(lower);
        Invalid(dc with { Knots = [dc.Knots[0], new(lower, 0, -1, 1), new(upper, 0, -1, 1), .. Profile.Knots] }, 300);
        Invalid(dc with
        {
            Knots = [dc.Knots[0], new(lower, 0, -1, 1), .. Profile.Knots],
            Bands = [Profile.Bands[0] with { StartHz = upper }]
        }, 300);
    }

    [Fact]
    public async Task Worker_and_saved_run_preserve_the_audited_mode_and_reject_downgrade_or_inconsistent_geometry()
    {
        using var temp = new TempDataDirectory();
        var store = new FileRunStore(temp.RunsDirectory);
        var profile = Profile;
        var uses = await SpectrumEnvelopeAudit.FreezeAsync(temp.Path, "plan", [profile], DateTimeOffset.UnixEpoch, default);
        var fields = new Dictionary<string, JsonElement> { ["f_ref"] = JsonSerializer.SerializeToElement(300) };
        var samples = Capture(600, 6);
        var summary = new OpenTapRunSummary
        {
            RunId = "run",
            PlanName = "plan",
            Result = RunResult.Passed,
            SpectrumEnvelopes = uses,
            SpectrumEnvelopeResults = [SpectrumEnvelopeEvaluator.Evaluate(profile, samples, fields)],
            Samples = [.. samples],
        };
        var wire = WorkerProtocol.SerializePayload(new WorkerRunResult { Summary = summary }, WorkerJsonContext.Default.WorkerRunResult);
        var received = WorkerProtocol.ReadPayload(new WorkerEnvelope { Payload = wire }, WorkerJsonContext.Default.WorkerRunResult)!.Summary;
        var run = new TestRunRecord
        {
            RunId = received.RunId,
            PlanId = received.PlanName,
            Result = received.Result,
            Samples = received.Samples,
            SpectrumEnvelopes = received.SpectrumEnvelopes,
            SpectrumEnvelopeResults = received.SpectrumEnvelopeResults,
            SessionFields = fields,
        };
        await store.SaveAsync(run);
        var loaded = (await store.LoadAsync(run.RunId))!;
        Assert.Equal("proportional", Assert.Single(loaded.SpectrumEnvelopes).Envelope.FrequencyBinding?.Mode);
        var resolved = Assert.Single(loaded.SpectrumEnvelopeResults).ResolvedFrequency!;
        Assert.Equal("proportional", resolved.Mode);
        Assert.Equal(6, resolved.Bands[0].MaximumGapHz);
        Assert.Equal(600, resolved.Knots[^1].Hz);
        var path = Path.Combine(store.GetRunDirectory(run.RunId), "run.json");
        var data = await File.ReadAllBytesAsync(path);
        foreach (var version in new[] { 5, 6, 7, 8, 9 })
        {
            _ = Assert.Throws<SchemaReadOnlyException>(() => DocumentSchemaGate.RequireCurrentHeader(data, SchemaDocumentTypes.TestRunRecord, version));
            run.SchemaVersion = version;
            _ = await Assert.ThrowsAsync<InvalidDataException>(() => store.SaveAsync(run));
            Assert.Equal(data, await File.ReadAllBytesAsync(path));
        }
        foreach (var sample in loaded.Samples) sample.MetricKey = "other";
        _ = await Assert.ThrowsAsync<InvalidDataException>(() => store.SaveAsync(loaded));
        foreach (var sample in loaded.Samples) sample.MetricKey = profile.MetricKey;
        loaded.SessionFields["f_ref"] = JsonSerializer.SerializeToElement(50);
        _ = await Assert.ThrowsAsync<InvalidDataException>(() => store.SaveAsync(loaded));
        loaded.SessionFields["f_ref"] = JsonSerializer.SerializeToElement(300);
        // A pass needs one passing outcome per declared mode. Interrupted runs can have none.
        var accepted = loaded.SpectrumEnvelopeResults[0];
        foreach (var outcomes in new SpectrumEnvelopeResult[][] { [], [accepted, accepted], [accepted with { Verdict = "Fail" }],
            [accepted with { Verdict = "Error", ResolvedFrequency = null }] })
        {
            loaded.SpectrumEnvelopeResults = outcomes;
            loaded.Result = RunResult.Passed;
            _ = await Assert.ThrowsAsync<InvalidDataException>(() => store.SaveAsync(loaded));
            foreach (var result in new[] { RunResult.Failed, RunResult.Error, RunResult.Cancelled, RunResult.Unknown })
            {
                loaded.Result = result;
                RunExecutionScopes.RequireConsistentEvidence(loaded);
            }
        }
        loaded.Result = RunResult.Passed;
        loaded.SpectrumEnvelopeResults = [accepted];
        RunExecutionScopes.RequireConsistentEvidence(loaded);
        resolved.Bands[0] = resolved.Bands[0] with { MaximumGapHz = 2 };
        _ = await Assert.ThrowsAsync<InvalidDataException>(() => store.SaveAsync(loaded));
        Assert.Equal(data, await File.ReadAllBytesAsync(path));
    }

    [Fact]
    public async Task A_saved_explicit_offset_keeps_the_positions_it_was_judged_at()
    {
        using var temp = new TempDataDirectory();
        var store = new FileRunStore(temp.RunsDirectory);
        var profile = Profile with { FrequencyBinding = Binding with { Mode = "offset" } };
        var fields = new Dictionary<string, JsonElement> { ["f_ref"] = JsonSerializer.SerializeToElement(100) };
        var samples = Capture(200, 2);
        var outcome = SpectrumEnvelopeEvaluator.Evaluate(profile, samples, fields);
        Assert.Equal("Pass", outcome.Verdict);
        var run = new TestRunRecord
        {
            RunId = "run",
            PlanId = "plan",
            Result = RunResult.Passed,
            Samples = [.. samples],
            SpectrumEnvelopes = await SpectrumEnvelopeAudit.FreezeAsync(temp.Path, "plan", [profile], DateTimeOffset.UnixEpoch, default),
            SpectrumEnvelopeResults = [outcome],
            SessionFields = fields,
        };
        await store.SaveAsync(run);
        var path = Path.Combine(store.GetRunDirectory(run.RunId), "run.json");
        var data = await File.ReadAllBytesAsync(path);
        var resolved = outcome.ResolvedFrequency!;
        foreach (var changed in new[] { resolved with { Knots = [], Bands = [] }, resolved with { Bands = [] },
            resolved with { Knots = [.. resolved.Knots.Select(knot => knot with { Hz = knot.Hz + 1 })] }, resolved with { InputValue = 101 } })
        {
            run.SpectrumEnvelopeResults = [outcome with { ResolvedFrequency = changed }];
            _ = await Assert.ThrowsAsync<InvalidDataException>(() => store.SaveAsync(run));
            Assert.Equal(data, await File.ReadAllBytesAsync(path));
        }
    }

    [Fact]
    public async Task Unspecified_mode_keeps_the_offset_contract_and_accepted_revision_identity()
    {
        using var temp = new TempDataDirectory();
        var binding = Binding with { Mode = null, Scale = 2, ReferenceMultiplier = 0.8 };
        var legacy = Profile with { FrequencyBinding = binding };
        var json = JsonSerializer.Serialize(legacy, AppJsonContext.Default.SpectrumEnvelope);
        Assert.DoesNotContain("\"mode\"", json);
        // Serialized by the previous reader, with line endings normalized for Windows.
        Assert.Equal("fd0c6671ef73b80e178b919366e3a0f26477eba834376feaca062c61e2a0cfa6",
            BenchProgramHandoff.Hash(System.Text.Encoding.UTF8.GetBytes(json.ReplaceLineEndings("\n"))));
        var original = SpectrumEnvelopeEvaluator.PreviewFrequency(legacy, 300);
        var explicitOffset = SpectrumEnvelopeEvaluator.PreviewFrequency(legacy with
        { FrequencyBinding = binding with { Mode = "offset" } }, 300);
        Assert.Equal(original.Knots, explicitOffset.Knots);
        Assert.Equal(original.Bands, explicitOffset.Bands);
        Assert.Equal(440, original.Knots[^1].Hz);
        Assert.Equal(2, original.Bands[0].MaximumGapHz);
        var unscaled = Profile with { FrequencyBinding = Binding with { Mode = null } };
        _ = await SpectrumEnvelopeAudit.FreezeAsync(temp.Path, "plan", [unscaled], DateTimeOffset.UnixEpoch, default);
        _ = await Assert.ThrowsAsync<InvalidDataException>(() =>
            SpectrumEnvelopeAudit.FreezeAsync(temp.Path, "plan", [Profile], DateTimeOffset.UnixEpoch, default));
    }
}
