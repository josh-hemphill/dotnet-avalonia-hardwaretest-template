using HardwareTest.Core.Credentials;
using HardwareTest.Core.Reporting;
using HardwareTest.Core.Runs;
using HardwareTest.Core.Settings;
using HardwareTest.Features.ReportPreview;
using HardwareTest.ViewModels.Tests.Fakes;
using MiPdf;
using MiPdf.Text;
using Xunit;

namespace HardwareTest.ViewModels.Tests;

public sealed partial class ReportActionTests
{
    [Theory]
    [InlineData("sign", "before", false)]
    [InlineData("save", "before", true)]
    [InlineData("print", "prompt", false)]
    [InlineData("sign", "prompt", true)]
    [InlineData("save", "pin", false)]
    [InlineData("print", "pin", true)]
    [InlineData("sign", "read-pin", false)]
    [InlineData("sign", "rotate-before", false)]
    [InlineData("save", "rotate-pin", false)]
    [InlineData("save", "rotate-edit", false)]
    [InlineData("print", "rotate-revert", false)]
    [InlineData("sign", "capture", false)]
    [InlineData("save", "signing", false)]
    [InlineData("print", "signing", true)]
    [InlineData("presence", "prompt", false)]
    public async Task Changed_working_revision_requires_new_review_and_fresh_capture(
        string action, string stage, bool changeRunOnly)
    {
        var store = new FileRunStore(_root);
        var run = await SeedAsync(store, "review");
        var settings = new AppSettings { RequireAttestationBeforeExport = true, AllowPresenceInLieuOfSigning = true, DataDirectory = _root };
        using var reports = new TypstReportService(store, settings);
        var rotate = stage is "rotate-before" or "rotate-pin" or "rotate-edit" or "rotate-revert";
        var expectedPlan = stage switch
        {
            "rotate-edit" => "FinalPlan",
            "rotate-revert" => "OriginalPlan",
            _ => "UpdatedPlan",
        };
        var before = stage is "before" or "rotate-before";
        var pin = stage is "pin" or "rotate-pin" or "read-pin" or "rotate-edit" or "rotate-revert";
        var realPdf = rotate || changeRunOnly;
        if (realPdf)
        {
            var directory = Directory.CreateDirectory(Path.Combine(_root, "reports"));
            await File.WriteAllTextAsync(Path.Combine(directory.FullName, "certification-report.typ"),
                "#sys.inputs.planName\n#pagebreak()\nSecond page");
            run.PlanName = "OriginalPlan";
            await store.SaveAsync(run);
            _ = await reports.GenerateReportsAsync(run, [ReportKinds.Certification]);
        }
        var path = ReportAttestationService.ResolveWorkingPdfPath(run, ReportKinds.Certification)!;
        var original = await File.ReadAllBytesAsync(path);
        if (realPdf) Assert.Contains("OriginalPlan", Text(original));
        var broker = new ReviewBroker { AskForPin = pin };
        var interrupt = new InterruptedReviewStore(store);
        var service = new NotifyingAttestation(new FixtureReportAttestationService(broker,
            stage == "read-pin" ? interrupt : store, settings));
        var actions = new Actions(Path.Combine(_root, "copy.pdf"));
        byte[]? displayed = null;
        using var vm = new ReportPreviewViewModel(store, reports, attestation: service,
            printer: actions, desktop: actions, settings: settings)
        {
            UiScheduler = callback => callback(),
            EncodedPreviewRenderer = (snapshot, _, _) =>
            {
                displayed = File.ReadAllBytes(snapshot);
                return (3, TinyPage());
            },
            PreviewBitmapDecoder = _ => TinyBitmap(),
        };
        await vm.LoadFromPathAsync(path);
        await vm.NextPageCommand.ExecuteAsync();
        Assert.Equal(2, vm.CurrentPage);
        Assert.Equal(original, displayed);

        var request = action switch
        {
            "sign" => vm.SignCommand,
            "print" => vm.PrintCommand,
            _ => vm.SaveCopyCommand,
        };
        var complete = action == "presence" ? vm.UsePresenceCommand : vm.SignAndContinueCommand;
        if (before) await ChangeAsync();
        await request.ExecuteAsync();
        if (!before)
        {
            Assert.True(vm.ShowSigningPrompt, vm.Status);
            if (pin)
            {
                await complete.ExecuteAsync();
                Assert.True(vm.ShowSigningPin, vm.Status);
                vm.SigningPin = "test";
            }
            if (stage == "capture") broker.DuringCapture = ChangeAsync;
            else if (stage == "signing") broker.DuringSigning = ChangeAsync;
            else await ChangeAsync();
            interrupt.FailNextRead = stage == "read-pin";
            await complete.ExecuteAsync();
        }

        Assert.False(interrupt.FailNextRead);
        Assert.Contains("Review it again", vm.Status);
        Assert.Equal(1, vm.CurrentPage);
        Assert.Equal(await File.ReadAllBytesAsync(vm.PdfPath!), displayed);
        if (stage != "rotate-revert") Assert.NotEqual(original, displayed);
        if (realPdf)
        {
            Assert.NotEqual(path, vm.PdfPath);
            var previewText = Text(displayed!);
            Assert.Contains(expectedPlan, previewText);
            if (expectedPlan != "OriginalPlan") Assert.DoesNotContain("OriginalPlan", previewText);
            if (expectedPlan != "UpdatedPlan") Assert.DoesNotContain("UpdatedPlan", previewText);
        }
        Assert.False(vm.ShowSigningPrompt);
        Assert.False(vm.ShowSigningPin);
        Assert.Empty(vm.SigningPin);
        Assert.Null(service.LastAuthorization);
        Assert.Empty(actions.Saves);
        Assert.Empty(actions.Prints);
        var saved = (await store.LoadAsync(run.RunId))!;
        Assert.Empty(saved.Attestations);
        Assert.True(ReportArtifactRoles.IsWorking(Assert.Single(saved.Reports).Role));
        Assert.Equal(pin || stage is "capture" or "signing" ? 1 : 0, broker.Captures);
        Assert.Equal(stage == "signing" ? 1 : 0, broker.Signatures);
        var calls = service.Calls;
        await complete.ExecuteAsync();
        Assert.Equal(calls, service.Calls);

        // Only a new request after the refresh may issue and resume the action.
        var captures = broker.Captures;
        await request.ExecuteAsync();
        Assert.True(vm.ShowSigningPrompt, vm.Status);
        await complete.ExecuteAsync();
        if (pin)
        {
            Assert.True(vm.ShowSigningPin, vm.Status);
            vm.SigningPin = "test";
            await complete.ExecuteAsync();
        }
        Assert.Equal(captures + 1, broker.Captures);
        Assert.False(vm.ShowSigningPrompt, vm.Status);
        var updated = (await store.LoadAsync(run.RunId))!;
        var issued = Assert.Single(updated.Reports, r => ReportArtifactRoles.IsIssued(r.Role));
        Assert.Equal(Assert.Single(updated.Attestations).RevisionId, issued.RevisionId);
        Assert.Equal(issued.PdfPath, vm.PdfPath);
        if (realPdf) Assert.Contains(expectedPlan, Text(await File.ReadAllBytesAsync(issued.PdfPath)));
        if (action == "print") Assert.Equal(await File.ReadAllBytesAsync(issued.PdfPath), Assert.Single(actions.PrintBytes));
        else Assert.Empty(actions.Prints);
        if (action is "save" or "presence") Assert.Equal(await File.ReadAllBytesAsync(issued.PdfPath), Assert.Single(actions.SaveBytes));
        else Assert.Empty(actions.Saves);

        static string Text(byte[] bytes)
        {
            using var document = PdfDocument.Open(bytes);
            return PdfTextExtractor.ExtractText(document);
        }

        async Task ChangeAsync()
        {
            if (realPdf)
            {
                run.PlanName = "UpdatedPlan";
                await store.SaveAsync(run);
                Assert.Equal(original, await File.ReadAllBytesAsync(path));
                if (rotate)
                {
                    _ = await reports.GenerateReportsAsync(run, [ReportKinds.Certification]);
                    var rotated = ReportAttestationService.ResolveWorkingPdfPath(run, ReportKinds.Certification)!;
                    Assert.NotEqual(path, rotated);
                    if (stage is "rotate-edit" or "rotate-revert")
                    {
                        run.PlanName = expectedPlan;
                        await store.SaveAsync(run);
                        Assert.Equal(rotated, ReportAttestationService.ResolveWorkingPdfPath(run, ReportKinds.Certification));
                        Assert.Contains("UpdatedPlan", Text(await File.ReadAllBytesAsync(rotated)));
                    }
                }
            }
            else
            {
                var replacement = original.ToArray();
                replacement[^1] ^= 1;
                await File.WriteAllBytesAsync(path, replacement);
            }
        }
    }

    [Fact]
    public async Task Failed_stale_refresh_cannot_reactivate_review_when_the_old_pdf_returns()
    {
        var store = new FileRunStore(_root);
        var run = await SeedAsync(store, "failed-refresh");
        var path = run.Reports[0].PdfPath;
        var original = await File.ReadAllBytesAsync(path);
        var broker = new ReviewBroker();
        var service = new FixtureReportAttestationService(broker, store, new AppSettings());
        var fail = false;
        using var vm = new ReportPreviewViewModel(store, new FakeReportService(), attestation: service)
        {
            UiScheduler = callback => callback(),
            EncodedPreviewRenderer = (_, _, _) => fail ? throw new InvalidDataException("Cannot render.") : (3, TinyPage()),
            PreviewBitmapDecoder = _ => TinyBitmap(),
        };
        await vm.LoadFromPathAsync(path);
        await vm.NextPageCommand.ExecuteAsync();
        await vm.SignCommand.ExecuteAsync();
        Assert.True(vm.ShowSigningPrompt);
        fail = true;
        await File.WriteAllTextAsync(path, "changed");
        await vm.SignAndContinueCommand.ExecuteAsync();
        Assert.Contains("Cannot render", vm.Status);
        Assert.False(vm.ShowSigningPrompt);
        Assert.Equal(2, vm.CurrentPage);
        fail = false;
        await File.WriteAllBytesAsync(path, original);
        await vm.SignCommand.ExecuteAsync();
        Assert.Equal(1, vm.CurrentPage);
        Assert.False(vm.ShowSigningPrompt);
        Assert.Equal(0, broker.Captures);
        Assert.Empty((await store.LoadAsync(run.RunId))!.Attestations);
    }

    private sealed class InterruptedReviewStore(FileRunStore inner) : IRunStore
    {
        public bool FailNextRead { get; set; }
        public Task<RunEvidenceSnapshot?> LoadEvidenceSnapshotAsync(string runId, CancellationToken cancellationToken = default)
        {
            if (!FailNextRead) return inner.LoadEvidenceSnapshotAsync(runId, cancellationToken);
            FailNextRead = false;
            throw new IOException("Interrupted evidence read.");
        }
        public string GetRunDirectory(string runId) => inner.GetRunDirectory(runId);
        public Task<TestRunRecord?> LoadAsync(string runId, CancellationToken cancellationToken = default)
            => inner.LoadAsync(runId, cancellationToken);
        public Task<IReadOnlyList<TestRunSummary>> ListAsync(CancellationToken cancellationToken = default)
            => inner.ListAsync(cancellationToken);
        public Task SaveAsync(TestRunRecord run, CancellationToken cancellationToken = default)
            => inner.SaveAsync(run, cancellationToken);
        public Task PublishReportEvidenceAsync(TestRunRecord run, RunEvidenceSnapshot? baseline,
            IReadOnlyList<string> workingKinds, CancellationToken cancellationToken = default)
            => inner.PublishReportEvidenceAsync(run, baseline, workingKinds, cancellationToken);
    }

    private sealed class ReviewBroker : IOperatorCredentialBroker
    {
        private readonly MockOperatorCredentialBroker _mock = new();
        public bool AskForPin { get; init; }
        public Func<Task>? DuringCapture { get; set; }
        public int Signatures { get; private set; }
        public Func<Task>? DuringSigning { get; set; }
        public int Captures { get; private set; }
        public bool IsMock => true;
        public bool CanSign => true;
        public string? SigningAlgorithm => _mock.SigningAlgorithm;
        public string StatusText => _mock.StatusText;

        public async Task<CredentialCaptureResult> WaitForPresenceAsync(TimeSpan timeout, CancellationToken cancellationToken = default)
        {
            Captures++;
            if (DuringCapture is { } change)
            {
                DuringCapture = null;
                await change();
            }
            return await _mock.WaitForPresenceAsync(timeout, cancellationToken);
        }

        public Task<CredentialPreparationResult> PrepareSigningAsync(
            OperatorCredential credential, string? pin = null, CancellationToken cancellationToken = default)
            => AskForPin && pin is null
                ? Task.FromResult(CredentialPreparationResult.Failed(CredentialSignResult.NeedPin("Enter test PIN.")))
                : CredentialPreparationResult.PrepareMockAsync(this, credential, pin, cancellationToken);

        public async Task<CredentialSignResult> TrySignPayloadAsync(byte[] payload, OperatorCredential credential,
            string? pin = null, CancellationToken cancellationToken = default)
        {
            var result = await _mock.TrySignPayloadAsync(payload, credential, pin, cancellationToken);
            if (payload.AsSpan().SequenceEqual("mock-preparation"u8)) return result;
            Signatures++;
            if (DuringSigning is { } change)
            {
                DuringSigning = null;
                await change();
            }
            return result;
        }
    }
}
