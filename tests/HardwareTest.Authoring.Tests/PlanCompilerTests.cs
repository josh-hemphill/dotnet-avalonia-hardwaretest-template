using HardwareTest.Authoring;
using HardwareTest.OpenTap.Host;
using HardwareTest.OpenTap.Plugins.Basic;
using HardwareTest.OpenTap.Plugins.Mixins;
using OpenTap;
using Xunit;

namespace HardwareTest.Authoring.Tests;

[CollectionDefinition("AuthoringOpenTap", DisableParallelization = true)]
public sealed class AuthoringOpenTapCollection;

[Collection("AuthoringOpenTap")]
public sealed class PlanCompilerTests
{
    [Fact]
    public void Contained_nested_workspace_packs_from_captured_staging()
    {
        var root = NestedPackWorkspace();
        var workspace = AuthoringWorkspaceLoader.Load(root);
        var output = AuthoringBuildSnapshotTests.Temp();

        var manifest = WorkspacePacker.Pack(workspace, output,
            new PackOptions { Home = AuthoringBuildSnapshotTests.Home(workspace), Offline = true });

        Assert.Equal("HardwareTest Template Program", manifest.PackageName);
        Assert.True(File.Exists(Path.Combine(output, AuthoringBuildService.ReceiptFileName)));
        Assert.Contains(Directory.EnumerateFiles(output), path => path.EndsWith(".TapPackage", StringComparison.OrdinalIgnoreCase));
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    [InlineData(false, true)]
    public void Anchored_capture_refuses_redirection_and_returns_original_bytes_or_reports_unlink(
        bool materialize, bool replaceAfterOpen)
    {
        if (OperatingSystem.IsWindows()) return;
        var root = NewTempDir();
        var outside = NewTempDir();
        var input = Path.Combine(root, "input.bin");
        var external = Path.Combine(outside, "outside.bin");
        var original = System.Text.Encoding.UTF8.GetBytes("original-contained-bytes");
        File.WriteAllBytes(input, original);
        File.WriteAllText(external, "outside-bytes");
        var replaced = false;
        Action<AuthoringCaptureBoundary> boundary = current =>
        {
            var expected = replaceAfterOpen ? AuthoringCaptureStages.FileOpened : AuthoringCaptureStages.BeforeFileOpen;
            if (replaced || current.Stage != expected || current.RelativePath != "input.bin") return;
            replaced = true;
            File.Delete(input);
            _ = File.CreateSymbolicLink(input, external);
        };

        if (!replaceAfterOpen)
        {
            var error = Assert.Throws<AuthoringWorkspaceException>(() =>
                AuthoringBuildService.CaptureTree(root, "test", false, materialize: materialize, boundary: boundary));
            Assert.Contains("BUILD_CONTAINMENT", error.Message, StringComparison.Ordinal);
            return;
        }

        try
        {
            var tree = AuthoringBuildService.CaptureTree(root, "test", false,
                materialize: materialize, boundary: boundary);
            var captured = Assert.Single(tree.Files);
            Assert.Equal(AuthoringBuildService.Hash(original), captured.Hash);
            Assert.Equal(materialize ? original : Array.Empty<byte>(), captured.Bytes);
        }
        catch (AuthoringWorkspaceException error)
        {
            // Unlink updates the opened inode's change time on Linux.
            Assert.Contains("BUILD_INPUT_CHANGED", error.Message, StringComparison.Ordinal);
        }
        Assert.True(replaced);
        Assert.Equal("outside-bytes", File.ReadAllText(external));
        Assert.Contains("BUILD_CONTAINMENT", Assert.Throws<AuthoringWorkspaceException>(() =>
            AuthoringBuildService.CaptureTree(root, "test", false, materialize: materialize)).Message,
            StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Concurrent_unlink_returns_opened_bytes_or_specific_change_refusal(bool materialize)
    {
        var root = NewTempDir();
        var input = Path.Combine(root, "input.bin");
        var original = System.Text.Encoding.UTF8.GetBytes("opened-contained-bytes");
        File.WriteAllBytes(input, original);
        var unlinked = false;

        try
        {
            var tree = AuthoringBuildService.CaptureTree(root, "test", false, materialize: materialize,
                boundary: current =>
                {
                    if (unlinked || current.Stage != AuthoringCaptureStages.FileOpened
                        || current.RelativePath != "input.bin") return;
                    unlinked = true;
                    File.Delete(input);
                });
            var captured = Assert.Single(tree.Files);
            Assert.Equal(AuthoringBuildService.Hash(original), captured.Hash);
            Assert.Equal(materialize ? original : Array.Empty<byte>(), captured.Bytes);
        }
        catch (AuthoringWorkspaceException error)
        {
            Assert.Contains("BUILD_INPUT_CHANGED", error.ToString(), StringComparison.Ordinal);
        }

        Assert.True(unlinked);
        Assert.False(File.Exists(input));
    }

    [Fact]
    public void Manifest_change_after_load_stops_before_publication()
    {
        var root = NestedPackWorkspace();
        var workspace = AuthoringWorkspaceLoader.Load(root);
        var output = AuthoringBuildSnapshotTests.Temp();
        var previous = Path.Combine(output, "previous.TapPackage");
        File.WriteAllText(previous, "previous");
        var changed = false;
        var options = new PackOptions
        {
            Home = AuthoringBuildSnapshotTests.Home(workspace),
            Offline = true,
            CaptureBoundary = boundary =>
            {
                if (changed || boundary.Stage != AuthoringCaptureStages.WorkspaceLoaded) return;
                changed = true;
                var manifest = AuthoringWorkspaceLoader.Load(root).Manifest;
                manifest.PlansDirectory = Path.Combine("..", "outside");
                AuthoringWorkspaceLoader.SaveManifest(root, manifest);
            },
        };

        var error = Assert.Throws<AuthoringWorkspaceException>(() => WorkspacePacker.Pack(workspace, output, options));

        Assert.True(changed);
        Assert.Contains("BUILD_INPUT_CHANGED", error.Message, StringComparison.Ordinal);
        Assert.Equal("previous", File.ReadAllText(previous));
        Assert.Equal([previous], Directory.GetFiles(output));
    }

    [Fact]
    public void Replaced_workspace_root_after_capture_cannot_prepare_or_disturb_output()
    {
        var root = NestedPackWorkspace();
        var workspace = AuthoringWorkspaceLoader.Load(root);
        var request = AuthoringBuildService.CaptureSaved(workspace,
            new PackOptions { Home = AuthoringBuildSnapshotTests.Home(workspace), Offline = true });
        var staging = Path.Combine(AuthoringBuildSnapshotTests.Temp(), "owned-staging");
        var output = AuthoringBuildSnapshotTests.Temp();
        var previous = Path.Combine(output, "previous.TapPackage");
        File.WriteAllText(previous, "previous");
        var retained = root + "-retained";
        try { Directory.Move(root, retained); }
        catch (IOException renameError) when (OperatingSystem.IsWindows() && (renameError.HResult & 0xffff) is 5 or 32)
        {
            // Windows can pin the directory itself while a descendant is open.
            // Verify the failed rename and still exercise the stale-manifest path.
            Assert.True(Directory.Exists(root));
            Assert.False(Directory.Exists(retained));
        }
        _ = Directory.CreateDirectory(root);
        AuthoringWorkspaceLoader.SaveManifest(root, new AuthoringManifest
        {
            SchemaVersion = AuthoringSchemaVersions.Manifest,
            PlansDirectory = ".",
        });

        var error = Assert.Throws<AuthoringWorkspaceException>(() =>
            AuthoringBuildService.PrepareOwned(request, staging));

        Assert.Contains("BUILD_INPUT_CHANGED", error.ToString(), StringComparison.Ordinal);
        Assert.Equal("previous", File.ReadAllText(previous));
        Assert.Equal([previous], Directory.GetFiles(output));
        Assert.False(Directory.Exists(staging));
        if (Directory.Exists(retained))
        {
            Directory.Delete(root, recursive: true);
            Directory.Move(retained, root);
        }
    }

    [Fact]
    public void Replaced_workspace_root_after_preparation_cannot_publish_and_staging_is_removed()
    {
        var root = NestedPackWorkspace();
        var workspace = AuthoringWorkspaceLoader.Load(root);
        var request = AuthoringBuildService.CaptureSaved(workspace,
            new PackOptions { Home = AuthoringBuildSnapshotTests.Home(workspace), Offline = true });
        var staging = Path.Combine(AuthoringBuildSnapshotTests.Temp(), "owned-staging");
        var output = AuthoringBuildSnapshotTests.Temp();
        var previous = Path.Combine(output, "previous.TapPackage");
        File.WriteAllText(previous, "previous");
        var retained = root + "-retained";

        using (var prepared = AuthoringBuildService.PrepareOwned(request, staging))
        {
            try { Directory.Move(root, retained); }
            catch (IOException renameError) when (OperatingSystem.IsWindows() && (renameError.HResult & 0xffff) is 5 or 32)
            {
                // Windows can pin the directory itself while a descendant is open.
                // Verify the failed rename and still exercise the stale-manifest path.
                Assert.True(Directory.Exists(root));
                Assert.False(Directory.Exists(retained));
            }
            _ = Directory.CreateDirectory(root);
            AuthoringWorkspaceLoader.SaveManifest(root, new AuthoringManifest
            {
                SchemaVersion = AuthoringSchemaVersions.Manifest,
                PlansDirectory = ".",
            });

            var error = Assert.Throws<AuthoringWorkspaceException>(() =>
                AuthoringBuildService.Publish(prepared, output));
            Assert.Contains("BUILD_INPUT_CHANGED", error.ToString(), StringComparison.Ordinal);
            Assert.Equal("previous", File.ReadAllText(previous));
            Assert.Equal([previous], Directory.GetFiles(output));
        }

        Assert.False(Directory.Exists(staging));
        if (Directory.Exists(retained))
        {
            Directory.Delete(root, recursive: true);
            Directory.Move(retained, root);
        }
    }

    [Fact]
    public void Plugin_search_adds_current_basic_and_mixin_directories()
    {
        AuthoringPluginSearch.Search();
        Assert.Contains(Path.GetDirectoryName(typeof(MockDmmInstrument).Assembly.Location), PluginManager.DirectoriesToSearch);
        Assert.Contains(Path.GetDirectoryName(typeof(AnnotationMixinBuilder).Assembly.Location), PluginManager.DirectoriesToSearch);
    }

    [Fact]
    public void Compile_sample_equivalent_passes_contract_without_missing_limits()
    {
        var dir = NewTempDir();
        var path = Path.Combine(dir, "sample.TapPlan");
        new PlanCompiler().Save(SampleEquivalentDraft("sample"), path);

        var report = PlanContractValidator.ValidateFile(
            path,
            new PlanContractOptions { EnablePhysicalExecution = false });
        Assert.False(report.HasErrors, string.Join("; ", report.Findings.Select(f => $"{f.Code}: {f.Message}")));
        Assert.DoesNotContain(report.Findings, f => f.Code == PlanContractValidator.Codes.MissingLimits);
        Assert.DoesNotContain(File.ReadAllText(path), "DialogStep", StringComparison.OrdinalIgnoreCase);
    }

    /// A condition takes no limits, so advice to add one would break a valid check.
    [Theory]
    [InlineData("max(VDC) < 5", null)]
    [InlineData("max(VDC)", 5d)]
    public void A_complete_formula_check_is_not_told_to_add_limits(string formula, double? high)
    {
        var path = Path.Combine(NewTempDir(), "sample.TapPlan");
        var draft = SampleEquivalentDraft("sample");
        var check = new MetricNode(new MetricDraft("Check", "check", PresentationRoles.Scalar, "V", high is null ? null : new LimitSpec(null, high, null), null,
            new ExpressionAlgorithm(["VDC"], formula)));
        new PlanCompiler().Save(draft with { Measure = [.. draft.Measure, check] }, path);
        Assert.DoesNotContain(PlanContractValidator.ValidateFile(path).Findings, f => f.Code == PlanContractValidator.Codes.MissingLimits);

        var plan = TestPlan.Load(path);
        var step = PlanCompiler.FlattenSteps(plan).OfType<FormulaCheckStep>().Single();
        (step.Formula, step.LimitHigh) = ("max(VDC)", null);
        plan.Save(path);
        var finding = Assert.Single(PlanContractValidator.ValidateFile(path).Findings, f => f.Code == PlanContractValidator.Codes.MissingLimits);
        Assert.Contains("needs a lower or upper limit", finding.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Physical_intervention_round_trips_as_a_distinct_required_step()
    {
        var path = Path.Combine(NewTempDir(), "restore.TapPlan");
        var compiler = new PlanCompiler();
        var handoff = new OperatorPromptSetup("J9", "Install plug")
        {
            RestorationActionId = "remove-j9",
            RestorationInstructions = "Remove plug and fit cover",
        };
        var draft = SampleEquivalentDraft("restore") with { Setup = [new IdentitySetup("DMM"), handoff] };
        compiler.Save(draft, path);
        var original = File.ReadAllText(path);
        Assert.Contains("PhysicalInterventionStep", original, StringComparison.Ordinal);
        var loaded = compiler.Load(path);
        Assert.Equal(handoff, Assert.Single(loaded.Setup.OfType<OperatorPromptSetup>()));
        var damaged = draft with { Setup = [handoff with { RestorationInstructions = "" }] };
        Assert.Contains(AuthoringIssueService.GetIssues(damaged),
            finding => finding.Code == PlanContractValidator.Codes.Restoration && finding.NodeId == handoff.NodeId);
        _ = Assert.Throws<InvalidDataException>(() => compiler.Save(damaged, path));
        Assert.Equal(original, File.ReadAllText(path));
    }

    [Fact]
    public void Timed_wait_keeps_its_place_and_settings_through_authoring()
    {
        var path = Path.Combine(NewTempDir(), "wait.TapPlan");
        var compiler = new PlanCompiler();
        compiler.Save(SampleEquivalentDraft("wait"), path);
        var plan = global::OpenTap.TestPlan.Load(path);
        var measure = plan.ChildTestSteps.OfType<TestGroupStep>().First(group => group.ChildTestSteps.OfType<AcquireVoltageStep>().Any());
        var wait = new TimedWaitStep { Name = "Settle", Message = "Supply settling", DurationSeconds = 12.5, Skip = WaitSkipPolicy.WhileWaiting, Pause = WaitPausePolicy.AfterWait };
        measure.ChildTestSteps.Insert(1, wait);
        plan.Save(path);

        var draft = compiler.Load(path);
        Assert.Equal(new TimedWaitDraft("Settle", "Supply settling", 12.5, WaitSkipPolicy.WhileWaiting, WaitPausePolicy.AfterWait),
            Assert.Single(draft.Measure.OfType<WaitNode>()).Wait);
        compiler.Save(draft, path);

        var saved = global::OpenTap.TestPlan.Load(path).ChildTestSteps.OfType<TestGroupStep>()
            .Single(group => group.ChildTestSteps.OfType<TimedWaitStep>().Any());
        var kept = Assert.IsType<TimedWaitStep>(saved.ChildTestSteps[1]);
        Assert.Equal((wait.Id, "Settle", "Supply settling", 12.5, WaitSkipPolicy.WhileWaiting, WaitPausePolicy.AfterWait),
            (kept.Id, kept.Name, kept.Message, kept.DurationSeconds, kept.Skip, kept.Pause));
        Assert.DoesNotContain(PlanContractValidator.ValidateFile(path).Findings, finding => finding.Message.Contains("Settle", StringComparison.Ordinal));
    }

    [Fact]
    public void Save_leaves_existing_files_when_sidecar_temp_cannot_be_written()
    {
        var dir = NewTempDir();
        var path = Path.Combine(dir, "atomic.TapPlan");
        var compiler = new PlanCompiler();
        var original = SampleEquivalentDraft("atomic");
        compiler.Save(original, path);
        var tapBytes = File.ReadAllBytes(path);
        var sidecarPath = PlanCompiler.SidecarPath(path);
        var sidecarBytes = File.ReadAllBytes(sidecarPath);
        _ = Directory.CreateDirectory(sidecarPath + ".saving");
        var mutated = original with { Sidecar = PlanCompiler.CloneSidecar(original.Sidecar) };
        mutated.Sidecar.DisplayName = "should-not-land";
        _ = Assert.ThrowsAny<Exception>(() => compiler.Save(mutated, path));
        Assert.Equal(tapBytes, File.ReadAllBytes(path));
        Assert.Equal(sidecarBytes, File.ReadAllBytes(sidecarPath));
        Assert.DoesNotContain("should-not-land", File.ReadAllText(sidecarPath), StringComparison.Ordinal);
        Assert.False(File.Exists(path + ".saving"));
    }

    [Fact]
    public void Decompile_sample_tap_plan_exposes_vdc_channel_keys()
    {
        var path = Path.Combine(FindRepoRoot(), "plans", "opentap", "sample.TapPlan");
        var draft = new PlanCompiler().Load(path);

        var keys = EnumerateChannelKeys(draft.Measure).ToArray();
        Assert.Contains("VDC", keys);
        Assert.Contains("VDC.mean", keys);
        Assert.Contains(draft.Setup, s => s is IdentitySetup);
        Assert.Contains(draft.Setup, s => s is OperatorPromptSetup);
        Assert.Contains(draft.Setup, s => s is OperatorInputSetup);
        Assert.True(draft.Cleanup.IncludeSafeShutdown);
        Assert.Contains(
            draft.Instruments,
            i => i.TypeId.Contains("MockDmm", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void Compile_writes_safe_shutdown_for_each_cleanup_slot()
    {
        var dir = NewTempDir();
        var path = Path.Combine(dir, "multi-cleanup.TapPlan");
        var created = MockDmmDraftFixture.Create("multi-cleanup");
        var typeId = created.Instruments[0].TypeId;
        var draft = created with
        {
            Instruments =
            [
                created.Instruments[0],
                new InstrumentRef("SCOPE", typeId, "MOCK::INSTR1"),
            ],
            Cleanup = new CleanupPolicy(true, ["DMM", "SCOPE"]),
        };
        new PlanCompiler().Save(draft, path);
        var loaded = new PlanCompiler().Load(path);
        Assert.True(loaded.Cleanup.IncludeSafeShutdown);
        Assert.Equal(["DMM", "SCOPE"], loaded.Cleanup.InstrumentSlots);
        var xml = File.ReadAllText(path);
        Assert.Contains("Safe Shutdown · DMM", xml, StringComparison.Ordinal);
        Assert.Contains("Safe Shutdown · SCOPE", xml, StringComparison.Ordinal);
    }

    [Fact]
    public void Compile_preserves_include_measure_slots_on_sidecar()
    {
        var dir = NewTempDir();
        var path = Path.Combine(dir, "measure-cleanup.TapPlan");
        var created = MockDmmDraftFixture.Create("measure-cleanup");
        var typeId = created.Instruments[0].TypeId;
        var applied = AuthoringRecipeCatalog.Apply(created, AuthoringRecipeIds.Acquire);
        var metric = Assert.IsType<MetricNode>(Assert.Single(applied.Measure)).Metric;
        var measure = Assert.IsType<MeasureSource>(metric.Source);
        var draft = applied with
        {
            Instruments =
            [
                created.Instruments[0],
                new InstrumentRef("SCOPE", typeId, "MOCK::INSTR1"),
            ],
            Measure = [new MetricNode(metric with { Source = measure with { InstrumentSlot = "SCOPE" } })],
            Cleanup = new CleanupPolicy(true, ["DMM"], true),
        };
        Assert.Equal(["DMM"], draft.Cleanup.InstrumentSlots);
        Assert.Equal(["DMM", "SCOPE"], AuthoringCleanup.ResolveSlots(draft));
        new PlanCompiler().Save(draft, path);
        var loaded = new PlanCompiler().Load(path);
        Assert.True(loaded.Cleanup.IncludeMeasureSlots);
        Assert.True(loaded.Sidecar.IncludeMeasureSlots);
        Assert.Equal(["DMM"], loaded.Cleanup.InstrumentSlots);
        Assert.Equal(["DMM", "SCOPE"], AuthoringCleanup.ResolveSlots(loaded));
        Assert.Equal(["DMM"], loaded.Sidecar.CleanupInstrumentSlots ?? []);
        var xml = File.ReadAllText(path);
        Assert.Contains("Safe Shutdown · DMM", xml, StringComparison.Ordinal);
        Assert.Contains("Safe Shutdown · SCOPE", xml, StringComparison.Ordinal);
        var sidecar = File.ReadAllText(Path.Combine(dir, "measure-cleanup.program.json"));
        Assert.Contains("includeMeasureSlots", sidecar, StringComparison.Ordinal);
        Assert.Contains("cleanupInstrumentSlots", sidecar, StringComparison.Ordinal);
    }

    [Fact]
    public void Compile_keeps_identity_only_union_slot_off_explicit_checkboxes()
    {
        var dir = NewTempDir();
        var path = Path.Combine(dir, "identity-cleanup.TapPlan");
        var created = MockDmmDraftFixture.Create("identity-cleanup");
        var typeId = created.Instruments[0].TypeId;
        var draft = created with
        {
            Instruments =
            [
                created.Instruments[0],
                new InstrumentRef("PSU", typeId, "MOCK::INSTR1"),
            ],
            Setup = [new IdentitySetup("PSU")],
            Cleanup = new CleanupPolicy(true, ["DMM"], true),
        };
        Assert.Equal(["DMM"], draft.Cleanup.InstrumentSlots);
        Assert.Equal(["DMM", "PSU"], AuthoringCleanup.ResolveSlots(draft));
        new PlanCompiler().Save(draft, path);
        var loaded = new PlanCompiler().Load(path);
        Assert.Equal(["DMM"], loaded.Cleanup.InstrumentSlots);
        Assert.Equal(["DMM", "PSU"], AuthoringCleanup.ResolveSlots(loaded));
        Assert.DoesNotContain("PSU", loaded.Cleanup.InstrumentSlots);
        var xml = File.ReadAllText(path);
        Assert.Contains("Safe Shutdown · DMM", xml, StringComparison.Ordinal);
        Assert.Contains("Safe Shutdown · PSU", xml, StringComparison.Ordinal);
    }

    [Fact]
    public void Compile_does_not_fallback_to_first_instrument_when_no_slots_are_selected()
    {
        var dir = NewTempDir();
        var path = Path.Combine(dir, "empty-cleanup.TapPlan");
        var draft = MockDmmDraftFixture.Create("empty-cleanup") with
        {
            Cleanup = new CleanupPolicy(true, [], false),
        };
        Assert.Empty(AuthoringCleanup.ResolveSlots(draft));
        new PlanCompiler().Save(draft, path);
        var loaded = new PlanCompiler().Load(path);
        Assert.True(loaded.Cleanup.IncludeSafeShutdown);
        Assert.Empty(loaded.Cleanup.InstrumentSlots);
        Assert.Empty(AuthoringCleanup.ResolveSlots(loaded));
        Assert.DoesNotContain("Safe Shutdown ·", File.ReadAllText(path), StringComparison.Ordinal);
    }

    [Fact]
    public void Load_without_sidecar_slots_still_copies_compiled_shutdown_steps()
    {
        var dir = NewTempDir();
        var path = Path.Combine(dir, "legacy-cleanup.TapPlan");
        var created = MockDmmDraftFixture.Create("legacy-cleanup");
        var typeId = created.Instruments[0].TypeId;
        var draft = created with
        {
            Instruments =
            [
                created.Instruments[0],
                new InstrumentRef("SCOPE", typeId, "MOCK::INSTR1"),
            ],
            Cleanup = new CleanupPolicy(true, ["DMM", "SCOPE"]),
        };
        new PlanCompiler().Save(draft, path);
        var sidecarPath = Path.Combine(dir, "legacy-cleanup.program.json");
        var sidecar = File.ReadAllText(sidecarPath);
        using var doc = System.Text.Json.JsonDocument.Parse(sidecar);
        var stripped = new ProgramSidecar
        {
            DisplayName = draft.Sidecar.DisplayName,
            IncludeMeasureSlots = true,
        };
        File.WriteAllText(
            sidecarPath,
            System.Text.Json.JsonSerializer.Serialize(stripped, ProgramCatalogJsonContext.Default.ProgramSidecar));
        var loaded = new PlanCompiler().Load(path);
        Assert.Equal(["DMM", "SCOPE"], loaded.Cleanup.InstrumentSlots);
        Assert.True(loaded.Cleanup.IncludeSafeShutdown);
    }

    [Fact]
    public void Compile_decompile_preserves_channel_role_limits_and_history()
    {
        var dir = NewTempDir();
        var path = Path.Combine(dir, "roundtrip.TapPlan");
        var original = SampleEquivalentDraft("roundtrip");
        new PlanCompiler().Save(original, path);
        var loaded = new PlanCompiler().Load(path);

        var mean = loaded.Measure.OfType<MetricNode>()
            .Select(n => n.Metric)
            .Single(m => m.ChannelKey == "VDC.mean");
        Assert.Equal(PresentationDisplayRoles.Scalar, mean.DisplayRole);
        Assert.Equal("V", mean.YUnit);
        Assert.NotNull(mean.Limits);
        Assert.Equal(1.2, mean.Limits.Threshold);
        Assert.NotNull(mean.History);
        Assert.True(mean.History.Enabled);
        Assert.Equal(5, mean.History.WatchPercent);
        Assert.Equal(10, mean.History.AlertPercent);

        var acquire = loaded.Measure.OfType<MetricNode>()
            .Select(n => n.Metric)
            .Single(m => m.ChannelKey == "VDC");
        Assert.Equal(PresentationDisplayRoles.Timeseries, acquire.DisplayRole);
    }

    [Fact]
    public void Compile_passband_with_limits_has_no_missing_limits_warning()
    {
        var dir = NewTempDir();
        var path = Path.Combine(dir, "passband.TapPlan");
        var draft = MinimalDraft(
            "passband",
            [
                new MetricNode(new MetricDraft(
                    "Band",
                    "rail.mean",
                    PresentationDisplayRoles.Passband,
                    "V",
                    new LimitSpec(1.1, 1.4, null),
                    null,
                    new AlgorithmSource(
                        AuthoringFunctionIds.BasicPublishBandScalar,
                        [],
                        new Dictionary<string, string>
                        {
                            ["MetricName"] = "rail.mean",
                            ["Value"] = "1.25",
                            ["Unit"] = "V",
                        }))),
            ]);
        new PlanCompiler().Save(draft, path);

        var report = PlanContractValidator.ValidateFile(
            path,
            new PlanContractOptions { EnablePhysicalExecution = false });
        Assert.DoesNotContain(report.Findings, f => f.Code == PlanContractValidator.Codes.MissingLimits);
        Assert.False(report.HasErrors, string.Join("; ", report.Findings.Select(f => $"{f.Code}: {f.Message}")));
    }

    [Fact]
    public void Compile_repeat_wrapping_metric_round_trips_count_and_channel()
    {
        var dir = NewTempDir();
        var path = Path.Combine(dir, "repeat.TapPlan");
        var draft = MinimalDraft(
            "repeat",
            [
                new RepeatNode(
                    3,
                    [
                        new MetricNode(new MetricDraft(
                            "Acquire VDC",
                            "VDC",
                            PresentationDisplayRoles.Timeseries,
                            "V",
                            null,
                            null,
                            new MeasureSource(
                                "DMM",
                                AuthoringFunctionIds.BasicAcquireVoltage,
                                new Dictionary<string, string>
                                {
                                    ["SampleCount"] = "4",
                                    ["Channel"] = "VDC",
                                }))),
                    ]),
            ]);
        new PlanCompiler().Save(draft, path);
        var loaded = new PlanCompiler().Load(path);
        var repeat = Assert.Single(loaded.Measure.OfType<RepeatNode>());
        Assert.Equal(3, repeat.Count);
        var metric = Assert.Single(repeat.Children.OfType<MetricNode>());
        Assert.Equal("VDC", metric.Metric.ChannelKey);
    }

    [Fact]
    public void Duplicate_channel_key_fails_before_save()
    {
        var dir = NewTempDir();
        var path = Path.Combine(dir, "dup.TapPlan");
        var metric = new MetricDraft(
            "A",
            "dup",
            PresentationDisplayRoles.Timeseries,
            "V",
            null,
            null,
            new MeasureSource("DMM", AuthoringFunctionIds.BasicAcquireVoltage, new Dictionary<string, string>()));
        var draft = MinimalDraft("dup", [new MetricNode(metric), new MetricNode(metric with { Name = "B" })]);

        var ex = Assert.Throws<AuthoringWorkspaceException>(() => new PlanCompiler().Save(draft, path));
        Assert.Contains(AuthoringCompileCodes.DuplicateChannelKey, ex.Message, StringComparison.Ordinal);
        Assert.False(File.Exists(path));
    }

    [Fact]
    public void Raw_hang_forever_round_trips_as_raw_step()
    {
        AuthoringPluginSearch.Search();
        var hang = new HangForeverStep { Name = "Hang Forever" };
        var tmp = Path.Combine(NewTempDir(), "hang-src.TapPlan");
        var source = new TestPlan();
        source.ChildTestSteps.Add(hang);
        source.Save(tmp);
        var xml = System.Xml.Linq.XDocument.Load(tmp)
            .Descendants()
            .First(e => e.Name.LocalName == "TestStep")
            .ToString(System.Xml.Linq.SaveOptions.DisableFormatting);

        var dir = NewTempDir();
        var path = Path.Combine(dir, "raw.TapPlan");
        var draft = MinimalDraft(
            "raw",
            [new RawStepNode(typeof(HangForeverStep).FullName!, xml)]);
        new PlanCompiler().Save(draft, path);
        var loaded = new PlanCompiler().Load(path);
        var raw = Assert.Single(loaded.Measure.OfType<RawStepNode>());
        Assert.Contains("HangForeverStep", raw.TypeName, StringComparison.Ordinal);
        Assert.Contains("HangForeverStep", File.ReadAllText(path), StringComparison.Ordinal);
        Assert.DoesNotContain("DialogStep", File.ReadAllText(path), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void LoadAll_template_workspace_includes_sample()
    {
        var workspace = AuthoringWorkspaceLoader.Load(Path.Combine(FindRepoRoot(), "plans", "opentap"));
        var drafts = new PlanCompiler().LoadAll(workspace);
        Assert.Contains(drafts.Programs, p => p.PlanId == "sample");
        var sample = drafts.Programs.Single(p => p.PlanId == "sample");
        Assert.Contains("VDC", EnumerateChannelKeys(sample.Measure));
    }

    [Fact]
    public void Mean_formula_lowers_to_channel_average()
    {
        var dir = NewTempDir();
        var path = Path.Combine(dir, "formula.TapPlan");
        var draft = MinimalDraft(
            "formula",
            [
                new MetricNode(new MetricDraft(
                    "Acquire VDC",
                    "VDC",
                    PresentationDisplayRoles.Timeseries,
                    "V",
                    null,
                    null,
                    new MeasureSource(
                        "DMM",
                        AuthoringFunctionIds.BasicAcquireVoltage,
                        new Dictionary<string, string> { ["Channel"] = "VDC" }))),
                new MetricNode(new MetricDraft(
                    "Formula",
                    "VDC.mean",
                    PresentationDisplayRoles.Scalar,
                    "V",
                    new LimitSpec(null, null, 1.2),
                    null,
                    new ExpressionAlgorithm(["VDC"], "mean(VDC)"))),
            ]);
        new PlanCompiler().Save(draft, path);
        var loaded = new PlanCompiler().Load(path);
        var mean = loaded.Measure.OfType<MetricNode>().Select(n => n.Metric)
            .Single(m => m.ChannelKey == "VDC.mean");
        var algorithm = Assert.IsType<AlgorithmSource>(mean.Source);
        Assert.Equal(AuthoringFunctionIds.BasicChannelAverage, algorithm.AlgorithmId);
        var xml = File.ReadAllText(path);
        Assert.Contains("ChannelAverageStep", xml, StringComparison.Ordinal);
        Assert.DoesNotContain("DialogStep", xml, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData("abs(VDC)")]
    [InlineData("1.3")]
    [InlineData("mean(VDC)+abs(VDC)")]
    public void Unlowerable_formula_save_fails_closed(string source)
    {
        var dir = NewTempDir();
        var path = Path.Combine(dir, "formula.TapPlan");
        var draft = MinimalDraft(
            "formula",
            [
                new MetricNode(new MetricDraft(
                    "Formula",
                    "VDC.mean",
                    PresentationDisplayRoles.Scalar,
                    "V",
                    new LimitSpec(null, null, 1.2),
                    null,
                    new ExpressionAlgorithm(["VDC"], source))),
            ]);
        var ex = Assert.Throws<AuthoringWorkspaceException>(() => new PlanCompiler().Save(draft, path));
        Assert.Contains(AuthoringCompileCodes.FormulaNoLower, ex.Message, StringComparison.Ordinal);
        Assert.False(File.Exists(path));
    }

    [Fact]
    public void Transfer_function_save_emits_apply_step_and_round_trips()
    {
        var dir = NewTempDir();
        var path = Path.Combine(dir, "tf.TapPlan");
        var draft = MinimalDraft(
            "tf",
            [
                new MetricNode(new MetricDraft(
                    "Acquire VDC",
                    "VDC",
                    PresentationDisplayRoles.Timeseries,
                    "V",
                    null,
                    null,
                    new MeasureSource(
                        "DMM",
                        AuthoringFunctionIds.BasicAcquireVoltage,
                        new Dictionary<string, string>
                        {
                            ["SampleCount"] = "8",
                            ["IntervalMs"] = "5",
                            ["Channel"] = "VDC",
                        }))),
                new MetricNode(new MetricDraft(
                    "Filter",
                    "VDC.filt",
                    PresentationDisplayRoles.Timeseries,
                    "V",
                    null,
                    null,
                    new TransferFunctionAlgorithm("VDC", [0.5, 0.5], [1], 0.005, "filter"))),
            ]);
        new PlanCompiler().Save(draft, path);
        var xml = File.ReadAllText(path);
        Assert.Contains("ApplyTransferFunctionStep", xml, StringComparison.Ordinal);
        Assert.DoesNotContain("DialogStep", xml, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("Expressions", xml, StringComparison.OrdinalIgnoreCase);
        AssertFiltfiltIsSibling(xml);

        var loaded = new PlanCompiler().Load(path);
        var tf = Assert.IsType<TransferFunctionAlgorithm>(
            loaded.Measure.OfType<MetricNode>().Select(n => n.Metric)
                .Single(m => m.ChannelKey == "VDC.filt").Source);
        Assert.Equal("VDC", tf.InputChannelKey);
        Assert.Equal([0.5, 0.5], tf.Numerator);
        Assert.Equal([1d], tf.Denominator);
        Assert.Equal(0.005, tf.TsSeconds);
        Assert.Equal("filter", tf.Method);
        Assert.Null(loaded.Measure.OfType<MetricNode>().Select(n => n.Metric)
            .Single(m => m.ChannelKey == "VDC.filt").Limits);
    }

    [Fact]
    public void Filter_formula_save_emits_apply_step()
    {
        var dir = NewTempDir();
        var path = Path.Combine(dir, "formula-tf.TapPlan");
        var draft = MinimalDraft(
            "formula-tf",
            [
                new MetricNode(new MetricDraft(
                    "Acquire VDC",
                    "VDC",
                    PresentationDisplayRoles.Timeseries,
                    "V",
                    null,
                    null,
                    new MeasureSource(
                        "DMM",
                        AuthoringFunctionIds.BasicAcquireVoltage,
                        new Dictionary<string, string> { ["Channel"] = "VDC" }))),
                new MetricNode(new MetricDraft(
                    "Filter",
                    "VDC.filt",
                    PresentationDisplayRoles.Timeseries,
                    "V",
                    null,
                    null,
                    new ExpressionAlgorithm(["VDC"], "filter([0.5 0.5],[1],VDC)"))),
            ]);
        new PlanCompiler().Save(draft, path);
        Assert.Contains("ApplyTransferFunctionStep", File.ReadAllText(path), StringComparison.Ordinal);
    }

    [Fact]
    public void Filtfilt_save_is_sibling_analyze_not_nested_in_acquire()
    {
        var dir = NewTempDir();
        var path = Path.Combine(dir, "filtfilt.TapPlan");
        var draft = MinimalDraft(
            "filtfilt",
            [
                new MetricNode(new MetricDraft(
                    "Acquire VDC",
                    "VDC",
                    PresentationDisplayRoles.Timeseries,
                    "V",
                    null,
                    null,
                    new MeasureSource(
                        "DMM",
                        AuthoringFunctionIds.BasicAcquireVoltage,
                        new Dictionary<string, string> { ["Channel"] = "VDC" }))),
                new MetricNode(new MetricDraft(
                    "FiltFilt",
                    "VDC.filt",
                    PresentationDisplayRoles.Timeseries,
                    "V",
                    null,
                    null,
                    new TransferFunctionAlgorithm("VDC", [0.5, 0.5], [1], 0.005, "filtfilt"))),
            ]);
        new PlanCompiler().Save(draft, path);
        var xml = File.ReadAllText(path);
        Assert.Contains("ApplyTransferFunctionStep", xml, StringComparison.Ordinal);
        AssertFiltfiltIsSibling(xml);
        var loaded = new PlanCompiler().Load(path);
        var tf = Assert.IsType<TransferFunctionAlgorithm>(
            loaded.Measure.OfType<MetricNode>().Select(n => n.Metric)
                .Single(m => m.ChannelKey == "VDC.filt").Source);
        Assert.Equal("filtfilt", tf.Method);
    }

    [Fact]
    public void Publish_timed_sample_without_elapsed_fails_tf_save()
    {
        var dir = NewTempDir();
        var path = Path.Combine(dir, "timed.TapPlan");
        var draft = MinimalDraft(
            "timed",
            [
                new MetricNode(new MetricDraft(
                    "Timed",
                    "VDC",
                    PresentationDisplayRoles.Timeseries,
                    "V",
                    null,
                    null,
                    new MeasureSource(
                        string.Empty,
                        AuthoringFunctionIds.BasicPublishTimedSample,
                        new Dictionary<string, string> { ["Channel"] = "VDC", ["Value"] = "1" }))),
                new MetricNode(new MetricDraft(
                    "Filter",
                    "VDC.filt",
                    PresentationDisplayRoles.Timeseries,
                    "V",
                    null,
                    null,
                    new TransferFunctionAlgorithm("VDC", [1], [1], 0.005, "filter"))),
            ]);
        var ex = Assert.Throws<AuthoringWorkspaceException>(() => new PlanCompiler().Save(draft, path));
        Assert.Contains(AuthoringCompileCodes.TfMissingElapsed, ex.Message, StringComparison.Ordinal);
        Assert.False(File.Exists(path));
        Assert.False(File.Exists(PlanCompiler.SidecarPath(path)));
    }

    [Fact]
    public void Chained_filter_formula_save_treats_lowered_sibling_as_elapsed_source()
    {
        var dir = NewTempDir();
        var path = Path.Combine(dir, "chain-tf.TapPlan");
        var draft = MinimalDraft(
            "chain-tf",
            [
                new MetricNode(new MetricDraft(
                    "Acquire VDC",
                    "VDC",
                    PresentationDisplayRoles.Timeseries,
                    "V",
                    null,
                    null,
                    new MeasureSource(
                        "DMM",
                        AuthoringFunctionIds.BasicAcquireVoltage,
                        new Dictionary<string, string> { ["Channel"] = "VDC" }))),
                new MetricNode(new MetricDraft(
                    "Filter",
                    "VDC.filt",
                    PresentationDisplayRoles.Timeseries,
                    "V",
                    null,
                    null,
                    new ExpressionAlgorithm(["VDC"], "filter([0.5 0.5],[1],VDC)"))),
                new MetricNode(new MetricDraft(
                    "Filter again",
                    "VDC.filt2",
                    PresentationDisplayRoles.Timeseries,
                    "V",
                    null,
                    null,
                    new ExpressionAlgorithm(["VDC.filt"], "filtfilt([1],[1],VDC.filt)"))),
            ]);
        new PlanCompiler().Save(draft, path);
        var xml = File.ReadAllText(path);
        Assert.Equal(2, xml.Split("ApplyTransferFunctionStep", StringSplitOptions.None).Length - 1);
        var loaded = new PlanCompiler().Load(path);
        var second = Assert.IsType<TransferFunctionAlgorithm>(
            loaded.Measure.OfType<MetricNode>().Select(n => n.Metric)
                .Single(m => m.ChannelKey == "VDC.filt2").Source);
        Assert.Equal("VDC.filt", second.InputChannelKey);
        Assert.Equal("filtfilt", second.Method);
    }

    [Fact]
    public void Mean_formula_sibling_does_not_satisfy_tf_elapsed()
    {
        var dir = NewTempDir();
        var path = Path.Combine(dir, "mean-tf.TapPlan");
        var draft = MinimalDraft(
            "mean-tf",
            [
                new MetricNode(new MetricDraft(
                    "Acquire VDC",
                    "VDC",
                    PresentationDisplayRoles.Timeseries,
                    "V",
                    null,
                    null,
                    new MeasureSource(
                        "DMM",
                        AuthoringFunctionIds.BasicAcquireVoltage,
                        new Dictionary<string, string> { ["Channel"] = "VDC" }))),
                new MetricNode(new MetricDraft(
                    "Mean",
                    "VDC.mean",
                    PresentationDisplayRoles.Scalar,
                    "V",
                    new LimitSpec(null, null, 1.2),
                    null,
                    new ExpressionAlgorithm(["VDC"], "mean(VDC)"))),
                new MetricNode(new MetricDraft(
                    "Filter",
                    "VDC.filt",
                    PresentationDisplayRoles.Timeseries,
                    "V",
                    null,
                    null,
                    new TransferFunctionAlgorithm("VDC.mean", [1], [1], 0.005, "filter"))),
            ]);
        var ex = Assert.Throws<AuthoringWorkspaceException>(() => new PlanCompiler().Save(draft, path));
        Assert.Contains(AuthoringCompileCodes.TfMissingElapsed, ex.Message, StringComparison.Ordinal);
        Assert.False(File.Exists(path));
    }

    [Fact]
    public void Transfer_function_save_does_not_add_limit_properties()
    {
        var dir = NewTempDir();
        var path = Path.Combine(dir, "tf-nolo.TapPlan");
        var draft = MinimalDraft(
            "tf-nolo",
            [
                new MetricNode(new MetricDraft("Acquire", "VDC", PresentationDisplayRoles.Timeseries, "V", null, null,
                    new MeasureSource("DMM", AuthoringFunctionIds.BasicAcquireVoltage, new Dictionary<string, string>()))),
                new MetricNode(new MetricDraft(
                    "Filter",
                    "VDC.filt",
                    PresentationDisplayRoles.Timeseries,
                    "V",
                    null,
                    null,
                    new TransferFunctionAlgorithm("VDC", [0.5, 0.5], [1], 0.005, "filter"))),
            ]);
        new PlanCompiler().Save(draft, path);
        var xml = File.ReadAllText(path);
        Assert.Contains("ApplyTransferFunctionStep", xml, StringComparison.Ordinal);
        var filterXml = System.Xml.Linq.XDocument.Parse(xml).Descendants().Single(element =>
            element.Name.LocalName == "TestStep" && ((string?)element.Attribute("type"))?.Contains("ApplyTransferFunctionStep", StringComparison.Ordinal) == true);
        Assert.DoesNotContain(filterXml.Descendants(), element => element.Name.LocalName is "LimitLow" or "LimitHigh");
    }

    private static void AssertFiltfiltIsSibling(string xml)
    {
        var document = System.Xml.Linq.XDocument.Parse(xml);
        var tf = document.Descendants()
            .FirstOrDefault(e =>
                e.Name.LocalName == "TestStep"
                && ((string?)e.Attribute("type") ?? string.Empty)
                    .Contains("ApplyTransferFunctionStep", StringComparison.Ordinal));
        Assert.NotNull(tf);
        foreach (var ancestor in tf.Ancestors())
        {
            if (ancestor.Name.LocalName != "TestStep")
            {
                continue;
            }

            var type = (string?)ancestor.Attribute("type") ?? string.Empty;
            Assert.DoesNotContain("AcquireVoltageStep", type, StringComparison.Ordinal);
            Assert.DoesNotContain("BitSweepAcquireStep", type, StringComparison.Ordinal);
        }
    }

    private static ProgramDraft SampleEquivalentDraft(string planId)
    {
        var settingsAcquire = new Dictionary<string, string>
        {
            ["SampleCount"] = "32",
            ["IntervalMs"] = "5",
            ["Channel"] = "VDC",
        };
        var settingsMean = new Dictionary<string, string>
        {
            ["SampleCount"] = "8",
            ["Threshold"] = "1.2",
        };

        return new ProgramDraft(
            planId,
            new ProgramSidecar
            {
                DisplayName = "Sample Hardware Suite (Demo)",
                DutFamily = "demo",
                RequireSerial = true,
                RequireOperator = true,
                RequirePartNumber = false,
                RequireRevision = false,
                ReportKinds = ["status", "certification"],
                DefaultReportKind = "status",
                SelectionIncludesCleanup = true,
            },
            [new InstrumentRef("DMM", typeof(MockDmmInstrument).FullName!, "MOCK::INSTR0")],
            [
                new IdentitySetup("DMM"),
                new OperatorPromptSetup(
                    "Confirm Sweep Area Clear",
                    "Confirm the sweep area is clear of tools, then Continue."),
                new OperatorInputSetup(
                    "Install Sweep Fixture",
                    "Install Sweep Fixture",
                    "Install the voltage-sweep fixture, enter the fixture id and optional torque, then Continue.",
                    "fixtureId",
                    "fixtureTorqueNm"),
            ],
            [
                new MetricNode(new MetricDraft(
                    "Acquire VDC",
                    "VDC",
                    PresentationDisplayRoles.Timeseries,
                    "V",
                    null,
                    null,
                    new MeasureSource("DMM", AuthoringFunctionIds.BasicAcquireVoltage, settingsAcquire))),
                new MetricNode(new MetricDraft(
                    "Mean GTE",
                    "VDC.mean",
                    PresentationDisplayRoles.Scalar,
                    "V",
                    new LimitSpec(null, null, 1.2),
                    new HistorySpec(true, 5, 10),
                    new AlgorithmSource(AuthoringFunctionIds.BasicMeanGte, ["VDC"], settingsMean) { InstrumentSlot = "DMM" })),
            ],
            new CleanupPolicy(true, "DMM"));
    }

    private static ProgramDraft MinimalDraft(string planId, IReadOnlyList<MeasureNode> measure)
        => new(
            planId,
            new ProgramSidecar
            {
                DisplayName = planId,
                DutFamily = "demo",
                RequireSerial = true,
                ReportKinds = ["status"],
                DefaultReportKind = "status",
                SelectionIncludesCleanup = true,
            },
            [new InstrumentRef("DMM", typeof(MockDmmInstrument).FullName!, "MOCK::INSTR0")],
            [new IdentitySetup("DMM")],
            measure,
            new CleanupPolicy(true, "DMM"));

    private static IEnumerable<string> EnumerateChannelKeys(IReadOnlyList<MeasureNode> nodes)
    {
        foreach (var node in nodes)
        {
            switch (node)
            {
                case MetricNode metric:
                    yield return metric.Metric.ChannelKey;
                    break;
                case RepeatNode repeat:
                    foreach (var nested in EnumerateChannelKeys(repeat.Children))
                    {
                        yield return nested;
                    }

                    break;
            }
        }
    }

    private static string NewTempDir()
    {
        var dir = Path.Combine(Path.GetTempPath(), "ht-plancompiler-" + Guid.NewGuid().ToString("N"));
        _ = Directory.CreateDirectory(dir);
        return dir;
    }

    private static string NestedPackWorkspace()
    {
        var root = AuthoringBuildSnapshotTests.Workspace();
        var plans = Path.Combine(root, "plans", "nested");
        _ = Directory.CreateDirectory(plans);
        foreach (var path in Directory.EnumerateFiles(root)
            .Where(path => Path.GetFileName(path) != AuthoringWorkspaceLoader.ManifestFileName))
        {
            File.Move(path, Path.Combine(plans, Path.GetFileName(path)));
        }
        var manifest = AuthoringWorkspaceLoader.Load(root).Manifest;
        manifest.PlansDirectory = Path.Combine("plans", "nested");
        AuthoringWorkspaceLoader.SaveManifest(root, manifest);
        return root;
    }

    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            if (dir.EnumerateFiles("dirs.proj").Any())
            {
                return dir.FullName;
            }

            dir = dir.Parent;
        }

        throw new InvalidOperationException(
            $"Could not locate dirs.proj above '{AppContext.BaseDirectory}'.");
    }
}
