using System.Text.Json;
using HardwareTest.Core.Credentials;
using HardwareTest.Core.Reporting;
using HardwareTest.Core.Runs;
using HardwareTest.Core.Serialization;
using HardwareTest.Core.Settings;
using HardwareTest.Reporting.Pdf;
using HardwareTest.Tests.Fixtures;
using MiPdf;
using MiPdf.Text;
using Xunit;

namespace HardwareTest.Tests.Reporting;

public sealed class TemplateInputTests
{
    private static TestRunRecord Example() => new()
    {
        RunId = "template-inputs",
        PlanName = "Input fixture",
        Result = RunResult.Passed,
        Attestations =
        [
            new() { ReportKind = "STATUS", DisplayName = "Prior working party" },
            new() { ReportKind = "certification", DisplayName = "Previous certifier" },
            new() { ReportKind = "Status", DisplayName = "Another working party" },
            new() { ReportKind = "job", DisplayName = "Job inspector" },
        ],
        Reports =
        [
            new() { Kind = "status", Title = "Status history" },
            new() { Kind = "certification", Title = "Issued history", Role = ReportArtifactRoles.Issued },
        ],
        Samples = [new() { Channel = "Waveform", Value = double.NaN, CaptureId = "trace", SampleIndex = 1 }],
        Steps = [new() { StepId = "measure", StepPath = "group/measure", Passed = true }],
        SessionFields = new() { ["job"] = JsonSerializer.SerializeToElement("00123") },
    };

    [Theory]
    [InlineData(ReportKinds.Status)]
    [InlineData(ReportKinds.Certification)]
    [InlineData("job")]
    public void Filtered_JSON_matches_the_previous_round_trip_without_mutating_the_input(string kind)
    {
        var run = Example();
        var before = JsonSerializer.Serialize(run, AppJsonContext.Default.TestRunRecord);
        var clone = JsonSerializer.Deserialize(before, AppJsonContext.Default.TestRunRecord)!;
        _ = clone.Attestations.RemoveAll(a => string.Equals(a.ReportKind, kind, StringComparison.OrdinalIgnoreCase));
        var expected = JsonSerializer.Serialize(clone, AppJsonContext.Default.TestRunRecord);

        var actual = run.SerializeForTemplate(kind);

        Assert.Equal(expected, actual);
        Assert.Equal(before, JsonSerializer.Serialize(run, AppJsonContext.Default.TestRunRecord));
    }

    [Theory]
    [InlineData(ReportKinds.Status, "", false)]
    [InlineData(ReportKinds.Certification, "// HardwareTest: run.json-only v10\n", false)]
    [InlineData(ReportKinds.Status, "// first\n// HardwareTest: run.json-only v1\n", false)]
    [InlineData(ReportKinds.Certification, "// HardwareTest: run.json-only v1\r\n", true)]
    [InlineData(ReportKinds.Status, "// HardwareTest: run.json-only v1\n", true)]
    public async Task Frozen_entries_choose_the_input_contract_before_overlay_and_proof_adaptation(
        string kind, string header, bool fileOnly)
    {
        using var temp = new TempDataDirectory();
        var store = new FileRunStore(temp.RunsDirectory);
        var settings = new AppSettings { DataDirectory = temp.Path, ReportTemplates = new() { [kind] = "entry.typ" } };
        var run = Example();
        var directory = Directory.CreateDirectory(Path.Combine(temp.Path, "reports", "lib"));
        File.WriteAllText(Path.Combine(directory.FullName, "reader.typ"), fileOnly
            ? "#let check() = assert(not ((\"run\" + \"Json\") in sys.inputs))"
            : "#let check() = assert(sys.inputs.at(\"run\" + \"Json\") == read(\"/run.json\"))");
        var entry = Path.Combine(directory.Parent!.FullName, "entry.typ");
        File.WriteAllText(entry, header + """
            #import "lib/reader.typ": check
            #check()
            #let run = json("run.json")
            #for report in run.reports [#report.title #linebreak()]
            #for stamp in run.attestations [#stamp.displayName #linebreak()]
            #sys.inputs.attestationDetail
            Cryptographic proof, when used, is the detached attestation sidecar hashed to this PDF.
            """);
        run.ReportTemplates = ReportTemplateSnapshot.Capture(store.GetRunDirectory(run.RunId), [kind],
            new Dictionary<string, string>(), null, settings);
        File.WriteAllText(entry, "Replacement station template");
        using var reports = new TypstReportService(store, settings);
        var overlay = new ReportAttestation { ReportKind = kind, DisplayName = "Current inspector", Kind = AttestationKind.Presence };

        var text = ReadText(await reports.CompileReportAsync(run, kind, compileIdentity: overlay));

        Assert.Contains("Status history", text, StringComparison.Ordinal);
        Assert.Contains("Issued history", text, StringComparison.Ordinal);
        Assert.Contains("Job inspector", text, StringComparison.Ordinal);
        Assert.Contains("Current inspector", text, StringComparison.Ordinal);
        Assert.Contains("Badge presence only", text, StringComparison.Ordinal);
        Assert.Equal(kind != ReportKinds.Status, text.Contains("Prior working party", StringComparison.Ordinal));
        Assert.Equal(kind != ReportKinds.Status, text.Contains("Another working party", StringComparison.Ordinal));
        Assert.Equal(kind != ReportKinds.Certification, text.Contains("Previous certifier", StringComparison.Ordinal));
        Assert.Equal(4, run.Attestations.Count);
    }

    [Fact]
    public async Task Generating_two_kinds_filters_each_independently_without_removing_any_report_history()
    {
        using var temp = new TempDataDirectory();
        var files = new FileRunStore(temp.RunsDirectory);
        var run = new TestRunRecord { RunId = "batch" };
        var issued = Directory.CreateDirectory(Path.Combine(files.GetRunDirectory(run.RunId), ReportArtifactRoles.DirectoryName));
        var templates = Directory.CreateDirectory(Path.Combine(temp.Path, "reports"));
        foreach (var kind in new[] { ReportKinds.Status, ReportKinds.Certification })
        {
            var pdf = Path.Combine(issued.FullName, kind + ".pdf");
            var sidecar = Path.ChangeExtension(pdf, ".attestation.json");
            File.WriteAllText(pdf, "%PDF-existing");
            File.WriteAllText(sidecar, "{}");
            run.Reports.Add(new() { Kind = kind, Role = ReportArtifactRoles.Issued, PdfPath = pdf });
            run.Attestations.Add(new() { ReportKind = kind, SidecarPath = sidecar, DisplayName = kind });
            var name = kind == ReportKinds.Status ? "test-report.typ" : "certification-report.typ";
            File.WriteAllText(Path.Combine(templates.FullName, name), """
                // HardwareTest: run.json-only v1
                #assert(not ("runJson" in sys.inputs))
                #let run = json("run.json")
                #assert(run.reports.len() == 2)
                #assert(run.attestations.len() == 1)
                Remaining #run.attestations.first().displayName
                """);
        }
        await files.SaveAsync(run);
        using var service = new TypstReportService(files, new AppSettings { DataDirectory = temp.Path });

        var working = await service.GenerateReportsAsync(run, [ReportKinds.Status, ReportKinds.Certification]);

        Assert.Contains("Remaining certification", ReadText(File.ReadAllBytes(working[0].PdfPath)), StringComparison.Ordinal);
        Assert.Contains("Remaining status", ReadText(File.ReadAllBytes(working[1].PdfPath)), StringComparison.Ordinal);
        Assert.Equal(4, run.Reports.Count);
        Assert.Equal(2, run.Attestations.Count);
    }

    [Theory]
    [InlineData("reports")]
    [InlineData("reports/lib")]
    public async Task A_station_library_override_can_read_the_legacy_input_from_a_bundled_entry(string relative)
    {
        using var temp = new TempDataDirectory();
        Assert.True(TypstReportAssets.Load("test-report.typ", temp.Path).IsBundled);
        Assert.True(TypstReportAssets.Load("certification-report.typ", temp.Path).IsBundled);
        var library = Directory.CreateDirectory(Path.Combine(temp.Path, relative));
        File.WriteAllText(Path.Combine(library.FullName, "spectrum-acceptance.typ"), """
            #let spectrum-acceptance(run) = {
              assert(sys.inputs.at("run" + "Json") == read("/run.json"))
              [Station library loaded]
            }
            """);
        using var reports = new TypstReportService(new FileRunStore(temp.RunsDirectory), new AppSettings { DataDirectory = temp.Path });
        var text = ReadText(await reports.CompileTemplateAsync(new TestRunRecord { RunId = "legacy-library" }));
        Assert.Contains("Station library loaded", text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Queued_preview_freezes_nested_data_and_overlay_before_the_caller_can_reuse_them()
    {
        using var temp = new TempDataDirectory();
        var run = Example();
        var overlay = new ReportAttestation { ReportKind = ReportKinds.Status, DisplayName = "Requested party" };
        var directory = Directory.CreateDirectory(Path.Combine(temp.Path, "reports"));
        File.WriteAllText(Path.Combine(directory.FullName, "test-report.typ"), """
            #let run = json("run.json")
            #run.samples.first().channel #run.reports.last().title
            #sys.inputs.attestationDetail
            """);
        var store = new DuringPreview(new FileRunStore(temp.RunsDirectory), () =>
        {
            run.Samples.Clear();
            run.Reports[^1].Title = "Replaced";
            overlay.DisplayName = "Replaced";
            return Task.CompletedTask;
        });
        using var reports = new TypstReportService(store, new AppSettings { DataDirectory = temp.Path });

        var text = ReadText(await reports.CompileReportAsync(run, ReportKinds.Status, compileIdentity: overlay));

        Assert.Empty(run.Samples);
        Assert.Contains("Waveform", text, StringComparison.Ordinal);
        Assert.Contains("Issued history", text, StringComparison.Ordinal);
        Assert.Contains("Requested party", text, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_changed_or_newly_saved_revision_rejects_the_in_flight_preview(bool saved)
    {
        using var temp = new TempDataDirectory();
        var files = new FileRunStore(temp.RunsDirectory);
        var run = new TestRunRecord { RunId = "revision", PlanName = "First" };
        if (saved) await files.SaveAsync(run);
        var store = new DuringPreview(files, () => files.SaveAsync(new TestRunRecord
        {
            RunId = run.RunId,
            PlanName = "Other",
        }));
        using var reports = new TypstReportService(store, new AppSettings { DataDirectory = temp.Path });

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => reports.CompileTemplateAsync(run));
        Assert.Contains("saved run changed", error.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal("Other", (await files.LoadAsync(run.RunId))!.PlanName);
        Assert.Empty(run.Reports);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_save_before_the_queued_store_read_rejects_the_captured_preview(bool saved)
    {
        using var temp = new TempDataDirectory();
        var files = new FileRunStore(temp.RunsDirectory);
        var run = new TestRunRecord { RunId = "revision", PlanName = "First" };
        if (saved) await files.SaveAsync(run);
        var store = new DuringPreview(files, () => files.SaveAsync(new TestRunRecord
        {
            RunId = run.RunId,
            PlanName = "Other",
            Result = RunResult.Failed,
        }), beforeRead: true);
        using var reports = new TypstReportService(store, new AppSettings { DataDirectory = temp.Path });

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => reports.CompileTemplateAsync(run));
        Assert.Contains("saved run changed", error.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal("Other", (await files.LoadAsync(run.RunId))!.PlanName);
        Assert.Empty(run.Reports);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task An_identical_ordinary_save_keeps_the_captured_preview(bool beforeRead)
    {
        using var temp = new TempDataDirectory();
        var files = new FileRunStore(temp.RunsDirectory);
        var run = new TestRunRecord { RunId = "revision", PlanName = "Unchanged" };
        await files.SaveAsync(run);
        var saved = Assert.IsType<RunEvidenceSnapshot>(await files.LoadEvidenceSnapshotAsync(run.RunId));
        var store = new DuringPreview(files, async () =>
        {
            await files.SaveAsync(saved.Run);
            var current = Assert.IsType<RunEvidenceSnapshot>(await files.LoadEvidenceSnapshotAsync(run.RunId));
            Assert.Equal(saved.Json, current.Json);
            var backup = Path.Combine(files.GetRunDirectory(run.RunId), "run.json.bak");
            Assert.Equal(saved.Json, await File.ReadAllBytesAsync(backup));
        }, beforeRead);
        using var reports = new TypstReportService(store, new AppSettings { DataDirectory = temp.Path });

        Assert.NotEmpty(await reports.CompileTemplateAsync(run));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Retention_during_render_rejects_the_preview_without_recreating_evidence(bool wholeDirectory)
    {
        using var temp = new TempDataDirectory();
        var files = new FileRunStore(temp.RunsDirectory);
        var run = new TestRunRecord { RunId = "retired", PlanName = new string('x', 20_000) };
        await files.SaveAsync(run);
        var source = new RunEvidenceFiles.PreviewSource(files, run.RunId);
        var snapshot = Assert.IsType<RunEvidenceSnapshot>(await files.LoadEvidenceSnapshotAsync(run.RunId));
        await source.ConfirmAsync(snapshot.Json, CancellationToken.None);
        var mismatch = snapshot.Json.ToArray();
        mismatch[^1] ^= 1;
        source.RequireUnchanged();
        var changed = await Assert.ThrowsAsync<InvalidOperationException>(
            () => source.ConfirmAsync(mismatch, CancellationToken.None));
        Assert.Contains("saved run changed", changed.Message, StringComparison.OrdinalIgnoreCase);
        source.RequireUnchanged();
        await source.ConfirmAsync(snapshot.Json, CancellationToken.None);
        var directory = files.GetRunDirectory(run.RunId);

        var path = Path.Combine(directory, "run.json");
        if (wholeDirectory) Directory.Delete(directory, recursive: true);
        else File.Delete(path);
        var error = await Assert.ThrowsAsync<InvalidOperationException>(
            () => source.ConfirmAsync(snapshot.Json, CancellationToken.None));

        Assert.Contains("saved run changed", error.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(!wholeDirectory, Directory.Exists(directory));
        Assert.False(File.Exists(path));
    }

    [Fact]
    public async Task A_same_length_replacement_during_render_rejects_the_preview()
    {
        using var temp = new TempDataDirectory();
        var files = new FileRunStore(temp.RunsDirectory);
        var run = new TestRunRecord { RunId = "revision", PlanName = "First" };
        await files.SaveAsync(run);
        var source = new RunEvidenceFiles.PreviewSource(files, run.RunId);
        var snapshot = Assert.IsType<RunEvidenceSnapshot>(await files.LoadEvidenceSnapshotAsync(run.RunId));
        var path = Path.Combine(files.GetRunDirectory(run.RunId), "run.json");
        var modified = File.GetLastWriteTimeUtc(path);
        run.PlanName = "Other";
        await files.SaveAsync(run);
        File.SetLastWriteTimeUtc(path, modified);
        Assert.Equal(snapshot.Json.LongLength, new FileInfo(path).Length);

        var error = await Assert.ThrowsAsync<InvalidOperationException>(
            () => source.ConfirmAsync(snapshot.Json, CancellationToken.None));
        Assert.Contains("saved run changed", error.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Restoring_a_backup_requires_a_fresh_preview()
    {
        using var temp = new TempDataDirectory();
        var files = new FileRunStore(temp.RunsDirectory);
        var run = new TestRunRecord { RunId = "restored", PlanName = "Original" };
        await files.SaveAsync(run);
        var path = Path.Combine(files.GetRunDirectory(run.RunId), "run.json");
        File.Move(path, path + ".bak");
        using var reports = new TypstReportService(files, new AppSettings { DataDirectory = temp.Path });

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => reports.CompileTemplateAsync(run));
        Assert.Contains("saved run changed", error.Message, StringComparison.OrdinalIgnoreCase);
        Assert.True(File.Exists(path));
        var restored = Assert.IsType<TestRunRecord>(await files.LoadAsync(run.RunId));
        Assert.NotEmpty(await reports.CompileTemplateAsync(restored));
    }

    [Fact]
    public async Task Previewing_unsaved_input_does_not_create_a_run_directory()
    {
        using var temp = new TempDataDirectory();
        var files = new FileRunStore(temp.RunsDirectory);
        var run = new TestRunRecord { RunId = "transient", PlanName = "Draft" };
        using var reports = new TypstReportService(files, new AppSettings { DataDirectory = temp.Path });

        Assert.NotEmpty(await reports.CompileTemplateAsync(run));
        Assert.False(Directory.Exists(Path.Combine(temp.RunsDirectory, run.RunId)));
    }

    private sealed class DuringPreview(FileRunStore store, Func<Task> change, bool beforeRead = false) : IRunStore
    {
        private bool _changed;
        public async Task<RunEvidenceSnapshot?> LoadEvidenceSnapshotAsync(string id, CancellationToken token = default)
        {
            var first = !_changed;
            _changed = true;
            if (first && beforeRead) await change();
            var snapshot = await store.LoadEvidenceSnapshotAsync(id, token);
            if (first && !beforeRead) await change();
            return snapshot;
        }

        public string GetRunDirectory(string id) => store.GetRunDirectory(id);
        public Task<TestRunRecord?> LoadAsync(string id, CancellationToken token = default) => store.LoadAsync(id, token);
        public Task SaveAsync(TestRunRecord run, CancellationToken token = default) => store.SaveAsync(run, token);
        public Task<IReadOnlyList<TestRunSummary>> ListAsync(CancellationToken token = default) => store.ListAsync(token);
    }

    private static string ReadText(byte[] bytes)
    {
        using var pdf = PdfDocument.Open(bytes);
        return PdfTextExtractor.ExtractText(pdf);
    }
}
