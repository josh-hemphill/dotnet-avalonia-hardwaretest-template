using HardwareTest.Core.Credentials;
using HardwareTest.Core.Hardware;
using HardwareTest.Core.Reporting;
using HardwareTest.Core.Runs;
using HardwareTest.Core.Settings;
using HardwareTest.Core.StationHealth;
using HardwareTest.Features;
using HardwareTest.Features.Home;
using HardwareTest.Features.Inspect;
using HardwareTest.Features.Instruments;
using HardwareTest.Features.ReportPreview;
using HardwareTest.Features.Results;
using HardwareTest.Features.RunTest;
using HardwareTest.Features.Settings;
using HardwareTest.Features.Shell;
using HardwareTest.OpenTap.Host;
using HardwareTest.OpenTap.Plugins.Basic;
using HardwareTest.Reporting;
using HardwareTest.ViewModels.Tests.Fakes;
using HardwareTest.ViewModels.Tests.Time;
using Xunit;

namespace HardwareTest.ViewModels.Tests;

public sealed class MainWindowViewModelTests
{
    private static MainWindowViewModel CreateMain(
        FakeSettingsStore store,
        FakeOpenTapSession openTap,
        FakeRunControl runControl,
        RunTestViewModel? runTest = null,
        ResultsViewModel? results = null,
        IRunStore? runStore = null,
        SettingsViewModel? settings = null,
        IReadOnlyList<Shell.ShellPage>? extraPages = null,
        HomeViewModel? home = null,
        ReportPreviewViewModel? reportPreview = null,
        IOpenTapHostCatalog? instruments = null)
    {
        runStore ??= new FakeRunStore();
        runTest ??= new RunTestViewModel(
            openTap,
            openTap,
            openTap,
            new OperatorSession(),
            runControl,
            new FakeReportService(),
            runStore,
            new AppSettings());
        results ??= new ResultsViewModel(runStore, new FakeReportService());
        var inspect = new InspectViewModel(openTap);
        return new MainWindowViewModel(
            store,
            home ?? new HomeViewModel(),
            runTest,
            inspect,
            results,
            reportPreview ?? new ReportPreviewViewModel(runStore, new FakeReportService()),
            new InstrumentsViewModel(store, new FakeVisaDiscovery(), instruments ?? openTap, new MockVisaSessionFactory(new VisaSessionGate())),
            settings ?? new SettingsViewModel(store, openTap),
            runControl,
            openTap,
            extraPages: extraPages);
    }

    [Fact]
    public async Task Stop_reaches_a_running_identity_query()
    {
        var worker = new IdentityWorker();
        var vm = CreateMain(new FakeSettingsStore(), new FakeOpenTapSession(), new FakeRunControl(), instruments: worker);
        Assert.False(vm.CanSafetyStop);
        await vm.SafetyStopCommand.ExecuteAsync();
        Assert.Equal(0, worker.Stops);

        var changed = new List<string?>();
        vm.PropertyChanged += (_, args) => changed.Add(args.PropertyName);
        vm.Instruments.IsQueryingIdentity = true;
        Assert.True(vm.CanSafetyStop);
        Assert.Contains(nameof(vm.CanSafetyStop), changed);
        await vm.SafetyStopCommand.ExecuteAsync();

        Assert.Equal(1, worker.Stops);
        Assert.Contains("Stopping", vm.Instruments.Status);
        vm.Instruments.IsQueryingIdentity = false;
        Assert.False(vm.CanSafetyStop);
    }

    private sealed class IdentityWorker : IOpenTapHostCatalog, IOpenTapStationIdentity
    {
        public int Stops { get; private set; }
        public void StopStationIdentity() => Stops++;
        public Task QueryStationIdentityAsync(StationIdentityTarget target, DutIdentity dut,
            Func<StationIdentityReply, CancellationToken, Task> publish, CancellationToken cancellationToken) => throw new NotSupportedException();
        public IReadOnlyList<OpenTapPluginDirectoryInfo> ListPluginDirectories() => [];
        public IReadOnlyList<OpenTapPackageInfo> ListInstalledPackages() => [];
        public IReadOnlyList<OpenTapDiscoveredAddress> ListDiscoveredDeviceAddresses() => [];
    }

    [Theory]
    [InlineData("Results")]
    [InlineData("ReportPreview")]
    [InlineData("divert")]
    [InlineData("failed")]
    public async Task Certified_print_handoff_survives_navigation_and_consumes_exact_revision(string scenario)
    {
        var root = Directory.CreateTempSubdirectory("main-certified-print-");
        try
        {
            var runStore = new FileRunStore(root.FullName);
            var pdf = Path.Combine(runStore.GetRunDirectory("handoff"), "certification.pdf");
            _ = Directory.CreateDirectory(Path.GetDirectoryName(pdf)!);
            await File.WriteAllTextAsync(pdf, "%PDF typed handoff");
            var run = new TestRunRecord
            {
                RunId = "handoff",
                Result = RunResult.Passed,
                Reports = [new RunReportArtifact { Kind = ReportKinds.Certification, PdfPath = pdf }],
            };
            await runStore.SaveAsync(run);
            var appSettings = new AppSettings { RequireAttestationBeforeExport = true };
            var attestation = new FixtureReportAttestationService(
                new MockOperatorCredentialBroker(), runStore, appSettings);
            Assert.True((await attestation.AttestAsync(run, ReportKinds.Certification)).Succeeded);
            var printer = new AuthorizedPrinter();
            var preview = new ReportPreviewViewModel(
                runStore, new FakeReportService(), attestation: attestation, printer: printer, settings: appSettings)
            { UiScheduler = action => action(), PreviewRenderer = _ => [] };
            var results = new ResultsViewModel(
                runStore, new FakeReportService(), attestation: attestation, settings: appSettings)
            { UiScheduler = action => action(), OpenedRun = run };
            var main = CreateMain(
                new FakeSettingsStore(), new FakeOpenTapSession(), new FakeRunControl(),
                results: results, runStore: runStore, reportPreview: preview);

            main.NavigateToPageId(scenario == "ReportPreview" ? ShellNavigationPolicy.ReportPreview : ShellNavigationPolicy.Results);
            results.OpenedRun = run;
            var rendering = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            using var resume = new ManualResetEventSlim();
            preview.PreviewRenderer = _ =>
            {
                if (scenario == "failed") throw new InvalidDataException("Fixture render failed");
                if (scenario == "divert")
                {
                    rendering.TrySetResult();
                    if (!resume.Wait(TimeSpan.FromSeconds(10))) throw new TimeoutException();
                }
                return [];
            };
            await results.RequestCertifiedPrintAsync(pdf);
            if (scenario == "divert")
            {
                await rendering.Task.WaitAsync(TimeSpan.FromSeconds(5));
                main.NavigateToPageId(ShellNavigationPolicy.Home);
                resume.Set();
            }
            await main.PendingCertifiedPrint.WaitAsync(TimeSpan.FromSeconds(10));
            if (scenario is "divert" or "failed")
            {
                Assert.False(printer.Printed.Task.IsCompleted);
                return;
            }
            var printed = await printer.Printed.Task.WaitAsync(TimeSpan.FromSeconds(5));

            var issued = ReportAttestationService.ResolveIssuedPdfPath(run, ReportKinds.Certification)!;
            Assert.False(ReportAttestationService.PathEquals(issued, printed.Path));
            Assert.Equal(await File.ReadAllBytesAsync(issued), printed.Bytes);
            Assert.Same(preview, main.CurrentPage);
        }
        finally { root.Delete(recursive: true); }
    }

    private sealed class AuthorizedPrinter : IReportPrintService
    {
        public TaskCompletionSource<(string Path, byte[] Bytes)> Printed { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task<string> PrintAsync(string pdfPath, CancellationToken cancellationToken = default)
            => throw new InvalidOperationException("Certified printing must use typed authorization.");
        public Task<string> PrintAsync(
            string pdfPath,
            ReportActionAuthorization? authorization,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Assert.NotNull(authorization);
            authorization.Consume(new ReportActionSubmission(pdfPath));
            _ = Printed.TrySetResult((pdfPath, File.ReadAllBytes(pdfPath)));
            return Task.FromResult("Submitted to printer.");
        }
    }

    [Fact]
    public void NavigateToPageId_updates_ui_state()
    {
        var store = new FakeSettingsStore();
        store.UiState.SelectedPageId = "Home";

        var openTap = new FakeOpenTapSession();
        var runControl = new FakeRunControl();
        var results = new ResultsViewModel(new FakeRunStore(), new FakeReportService());
        var vm = CreateMain(store, openTap, runControl, results: results);

        vm.NavigateToPageId("Results");

        Assert.Equal("Results", store.UiState.SelectedPageId);
        Assert.Same(results, vm.CurrentPage);
        Assert.Equal("Results", vm.SelectedItem?.Id);
    }

    [Fact]
    public void Operator_navigation_hides_engineer_pages()
    {
        var store = new FakeSettingsStore();
        var vm = CreateMain(store, new FakeOpenTapSession(), new FakeRunControl());
        Assert.Equal(4, vm.NavigationItems.Count);
        Assert.DoesNotContain(vm.NavigationItems, i => i.Id == ShellNavigationPolicy.Inspect);
        Assert.DoesNotContain(vm.NavigationItems, i => i.Id == ShellNavigationPolicy.Instruments);
        Assert.DoesNotContain(vm.NavigationItems, i => i.Id == ShellNavigationPolicy.ReportPreview);
        Assert.Contains(vm.NavigationItems, i => i.Id == ShellNavigationPolicy.Home);
        Assert.Contains(vm.NavigationItems, i => i.Id == ShellNavigationPolicy.RunTest);
        Assert.Contains(vm.NavigationItems, i => i.Id == ShellNavigationPolicy.Results);
        Assert.Contains(vm.NavigationItems, i => i.Id == ShellNavigationPolicy.Settings);
    }

    [Fact]
    public void Engineer_navigation_includes_inspect_and_instruments()
    {
        var store = new FakeSettingsStore();
        store.AppSettings.IsEngineerDebugMode = true;
        var vm = CreateMain(store, new FakeOpenTapSession(), new FakeRunControl());
        Assert.Contains(vm.NavigationItems, i => i.Id == ShellNavigationPolicy.Inspect);
        Assert.Contains(vm.NavigationItems, i => i.Id == ShellNavigationPolicy.Instruments);
        Assert.DoesNotContain(vm.NavigationItems, i => i.Id == ShellNavigationPolicy.ReportPreview);
    }

    [Fact]
    public void ApplyNavigationPolicy_refreshes_engineer_home_tiles_without_save()
    {
        var store = new FakeSettingsStore();
        var home = new HomeViewModel(
            store,
            guestTiles:
            [
                new Shell.ShellHomeTile
                {
                    Title = "Notes",
                    Body = "Engineer notes",
                    ActionLabel = "Open Notes →",
                    NavigatePageId = "hardwaretest.notes",
                    Placement = HardwareTest.Shell.ShellPagePlacement.Engineer,
                },
            ]);
        var vm = CreateMain(store, new FakeOpenTapSession(), new FakeRunControl(), home: home);
        Assert.False(Assert.Single(home.GuestTiles).IsVisible);

        store.AppSettings.IsEngineerDebugMode = true;
        vm.ApplyNavigationPolicy();
        Assert.True(Assert.Single(home.GuestTiles).IsVisible);
        Assert.Same(home, vm.Home);
    }

    [Fact]
    public async Task Guest_engineer_page_stays_off_operator_nav_until_engineer_mode()
    {
        var extraVm = new object();
        var extra = new Shell.ShellPage
        {
            Descriptor = new Shell.ShellPageDescriptor
            {
                Id = "vendor.planning",
                Title = "Plan",
                SymbolName = "Document",
                ViewModelType = extraVm.GetType(),
                Placement = HardwareTest.Shell.ShellPagePlacement.Engineer,
                Order = 60,
            },
            ViewModel = extraVm,
        };
        var store = new FakeSettingsStore();
        var vm = CreateMain(store, new FakeOpenTapSession(), new FakeRunControl(), extraPages: [extra]);
        Assert.Equal(4, vm.NavigationItems.Count);
        Assert.DoesNotContain(vm.NavigationItems, i => i.Id == "vendor.planning");

        store.AppSettings.IsEngineerDebugMode = true;
        await store.SaveAppSettingsAsync();
        Assert.Contains(vm.NavigationItems, i => i.Id == "vendor.planning");
        var guestIndex = vm.NavigationItems.ToList().FindIndex(i => i.Id == "vendor.planning");
        var settingsIndex = vm.NavigationItems.ToList().FindIndex(i => i.Id == ShellNavigationPolicy.Settings);
        Assert.InRange(guestIndex, 0, settingsIndex - 1);
        vm.NavigateToPageId("vendor.planning");
        Assert.Same(extraVm, vm.CurrentPage);
    }

    [Fact]
    public async Task Saving_engineer_mode_rebuilds_nav_and_report_preview_stays_reachable()
    {
        var store = new FakeSettingsStore();
        var vm = CreateMain(store, new FakeOpenTapSession(), new FakeRunControl());
        Assert.DoesNotContain(vm.NavigationItems, i => i.Id == ShellNavigationPolicy.Inspect);

        store.AppSettings.IsEngineerDebugMode = true;
        await store.SaveAppSettingsAsync();
        Assert.Contains(vm.NavigationItems, i => i.Id == ShellNavigationPolicy.Inspect);

        vm.NavigateToPageId(ShellNavigationPolicy.ReportPreview);
        Assert.Same(vm.ReportPreview, vm.CurrentPage);
        Assert.Equal(ShellNavigationPolicy.Results, vm.SelectedItem?.Id);
    }

    [Fact]
    public void Report_preview_survives_nav_selection_echo_from_results_parent()
    {
        var store = new FakeSettingsStore();
        var vm = CreateMain(store, new FakeOpenTapSession(), new FakeRunControl());
        vm.NavigateToPageId(ShellNavigationPolicy.Home);
        vm.PropertyChanged += (_, args) =>
        {
            if (args.PropertyName == nameof(MainWindowViewModel.SelectedItem) && vm.SelectedItem is { } item)
            {
                vm.NavigateTo(item);
            }
        };

        vm.NavigateToPageId(ShellNavigationPolicy.ReportPreview);

        Assert.Same(vm.ReportPreview, vm.CurrentPage);
        Assert.Equal(ShellNavigationPolicy.Results, vm.SelectedItem?.Id);
        Assert.Equal(ShellNavigationPolicy.ReportPreview, store.UiState.SelectedPageId);
    }

    [Fact]
    public void Startup_on_hidden_engineer_page_falls_back_to_home()
    {
        var store = new FakeSettingsStore();
        store.UiState.SelectedPageId = ShellNavigationPolicy.Inspect;
        var vm = CreateMain(store, new FakeOpenTapSession(), new FakeRunControl());
        Assert.Equal(ShellNavigationPolicy.Home, vm.SelectedItem?.Id);
    }

    [Fact]
    public void Startup_on_instruments_stays_for_operator_commissioning()
    {
        var store = new FakeSettingsStore();
        store.UiState.SelectedPageId = ShellNavigationPolicy.Instruments;
        var vm = CreateMain(store, new FakeOpenTapSession(), new FakeRunControl());
        Assert.Same(vm.Instruments, vm.CurrentPage);
        Assert.DoesNotContain(vm.NavigationItems, i => i.Id == ShellNavigationPolicy.Instruments);
    }

    [Fact]
    public async Task Operator_instruments_deep_link_survives_settings_save()
    {
        var store = new FakeSettingsStore();
        var vm = CreateMain(store, new FakeOpenTapSession(), new FakeRunControl());
        vm.NavigateToPageId(ShellNavigationPolicy.Instruments);
        Assert.Same(vm.Instruments, vm.CurrentPage);

        await store.SaveAppSettingsAsync();

        Assert.Same(vm.Instruments, vm.CurrentPage);
        Assert.DoesNotContain(vm.NavigationItems, i => i.Id == ShellNavigationPolicy.Instruments);
    }

    [Fact]
    public async Task Station_not_ready_navigates_to_instruments_and_focuses_program()
    {
        var store = new FakeSettingsStore();
        var openTap = new FakeOpenTapSession();
        var runControl = new FakeRunControl();
        var runTest = new RunTestViewModel(
            openTap,
            openTap,
            openTap,
            new OperatorSession(),
            runControl,
            new FakeReportService(),
            new FakeRunStore(),
            new AppSettings { UseMockVisa = false });
        var vm = CreateMain(store, openTap, runControl, runTest: runTest);
        vm.NavigateToPageId(ShellNavigationPolicy.RunTest);
        await runTest.ProgramSelection.RefreshProgramsCommand.ExecuteAsync();
        runTest.SessionPanel.DutSerialInput = "SN-BIND";
        runTest.SessionPanel.OperatorInput = "Tech";
        await runTest.SessionPanel.ConfirmSessionCommand.ExecuteAsync();

        await runTest.Run.RunCommand.ExecuteAsync();

        Assert.Same(vm.Instruments, vm.CurrentPage);
        Assert.NotEqual(InstrumentsViewModel.AllPlanFilter, vm.Instruments.PlanFilter);
        Assert.Equal("DMM", vm.Instruments.SelectedSlot?.SlotName);
    }

    [Fact]
    public void NavigationItems_include_Inspect()
    {
        var store = new FakeSettingsStore();
        store.AppSettings.IsEngineerDebugMode = true;
        var openTap = new FakeOpenTapSession();
        var vm = CreateMain(store, openTap, new FakeRunControl());
        Assert.Contains(vm.NavigationItems, i => i.Id == "Inspect");
    }

    [Fact]
    public async Task NavigateTo_Results_loads_runs()
    {
        var store = new FakeSettingsStore();
        store.UiState.SelectedPageId = "Home";
        var runStore = new FakeRunStore();
        await runStore.SaveAsync(new Core.Runs.TestRunRecord
        {
            RunId = "run-nav-1",
            PlanId = "sample",
            PlanName = "Sample",
            DutSerial = "SN-1",
            StartedAt = DateTimeOffset.UtcNow,
            Result = HardwareTest.Core.Runs.RunResult.Passed,
        });

        var openTap = new FakeOpenTapSession();
        var runControl = new FakeRunControl();
        var results = new ResultsViewModel(runStore, new FakeReportService());
        var vm = CreateMain(store, openTap, runControl, results: results, runStore: runStore);

        Assert.Empty(results.Runs);
        vm.NavigateToPageId("Results");
        await Task.Delay(100);
        Assert.NotEmpty(results.Runs);
        Assert.Contains("Loaded", results.Status, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task NavigateTo_Settings_refreshes_station_health_one_liner()
    {
        var store = new FakeSettingsStore();
        store.UiState.SelectedPageId = "Home";
        var health = new FakeStationHealthStore();
        var clock = new FakeClock(new DateTimeOffset(2026, 9, 10, 16, 0, 0, TimeSpan.Zero));
        var settings = new SettingsViewModel(
            store,
            new FakeOpenTapSession(),
            stationHealthStore: health,
            clock: clock);
        var vm = CreateMain(store, new FakeOpenTapSession(), new FakeRunControl(), settings: settings);

        Assert.Equal("No station-health result is stored.", settings.StationHealthSummary);
        await health.Training.WriteAsync(new StationHealthRecord
        {
            ProfileId = FileStationHealthStore.DefaultProfileId,
            MeasuredAt = clock.UtcNow.AddHours(-2),
            Verdict = StationHealthVerdicts.Pass,
        });
        Assert.Equal("No station-health result is stored.", settings.StationHealthSummary);

        vm.NavigateToPageId(ShellNavigationPolicy.Settings);
        Assert.Contains("Pass", settings.StationHealthSummary, StringComparison.Ordinal);
        Assert.Contains("2 h ago", settings.StationHealthSummary, StringComparison.Ordinal);
    }

    [Fact]
    public async Task PauseResume_toggles_based_on_paused_state()
    {
        var store = new FakeSettingsStore();
        var openTap = new FakeOpenTapSession();
        var runControl = new FakeRunControl();
        var vm = CreateMain(store, openTap, runControl);

        var preparing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        openTap.BeforeStationApply = token =>
        {
            _ = preparing.TrySetResult();
            return release.Task.WaitAsync(token);
        };
        vm.RunTest.UiScheduler = action => action();
        vm.NavigateToPageId(ShellNavigationPolicy.RunTest);
        await vm.RunTest.ProgramSelection.RefreshProgramsCommand.ExecuteAsync();
        vm.RunTest.SessionPanel.DutSerialInput = "SN-PAUSE";
        vm.RunTest.SessionPanel.OperatorInput = "Tech";
        await vm.RunTest.SessionPanel.ConfirmSessionCommand.ExecuteAsync();
        var run = vm.RunTest.Run.RunCommand.ExecuteAsync();
        try
        {
            await preparing.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal("Pause", vm.PauseResumeLabel);
            Assert.True(vm.ShowPauseIcon);
            Assert.Equal(FluentAvalonia.UI.Controls.FASymbol.PauseFilled, vm.PauseResumeSymbol);

            await vm.PauseResumeCommand.ExecuteAsync();
            Assert.True(runControl.IsPaused);
            Assert.Equal("Resume", vm.PauseResumeLabel);
            Assert.False(vm.ShowPauseIcon);
            Assert.True(vm.ShowResumeIcon);
            Assert.Equal(FluentAvalonia.UI.Controls.FASymbol.PlayFilled, vm.PauseResumeSymbol);

            await vm.PauseResumeCommand.ExecuteAsync();
            Assert.False(runControl.IsPaused);
            Assert.Equal("Pause", vm.PauseResumeLabel);
            Assert.Equal(FluentAvalonia.UI.Controls.FASymbol.PauseFilled, vm.PauseResumeSymbol);
        }
        finally { _ = release.TrySetResult(); }
        await run.WaitAsync(TimeSpan.FromSeconds(5));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Resume_is_offered_when_a_pause_crosses_a_live_reading_prompt(bool guarded)
    {
        var store = new FakeSettingsStore();
        var openTap = new FakeOpenTapSession();
        var runControl = new FakeRunControl();
        var vm = CreateMain(store, openTap, runControl);
        vm.NavigateToPageId(ShellNavigationPolicy.RunTest);
        using var cts = new CancellationTokenSource();
        runControl.AttachRun(cts);
        openTap.BeginInteraction(OperatorInteractionRequest.ConfirmOnly("Adjust") with
        { Readout = new("Meter", "V") { LimitLow = 0, LimitHigh = 2, RequireInRange = guarded } });
        Assert.Equal("Continue", vm.PauseResumeLabel);
        runControl.Pause();
        openTap.Pause();

        Assert.Equal("Resume", vm.PauseResumeLabel);
        Assert.True(vm.ShowResumeIcon);
        Assert.False(vm.ShowContinueIcon);
        Assert.Equal(FluentAvalonia.UI.Controls.FASymbol.PlayFilled, vm.PauseResumeSymbol);
        if (guarded)
        {
            await vm.RunTest.ContinueOperatorAttentionAsync();
            Assert.Contains("Select Resume", vm.RunTest.Status);
        }

        await vm.PauseResumeCommand.ExecuteAsync();
        Assert.False(runControl.IsPaused);
        Assert.True(openTap.IsAwaitingOperator);
        Assert.Equal("Continue", vm.PauseResumeLabel);
        openTap.Abort();
    }

    [Fact]
    public async Task PauseResume_from_another_page_reveals_the_prompt_before_continuing()
    {
        var store = new FakeSettingsStore();
        var openTap = new FakeOpenTapSession();
        var runControl = new FakeRunControl();
        var runTest = new RunTestViewModel(
            openTap,
            openTap,
            openTap,
            new OperatorSession(),
            runControl,
            new FakeReportService(),
            new FakeRunStore(),
            new AppSettings());
        var vm = CreateMain(store, openTap, runControl, runTest: runTest);

        using var cts = new CancellationTokenSource();
        runControl.AttachRun(cts);
        openTap.BeginInteraction(OperatorInteractionRequest.ConfirmOnly("Install fixture"));

        Assert.Equal("Review prompt", vm.PauseResumeLabel);
        openTap.BeginInteraction(OperatorInteractionRequest.ForWait("Soak", "Soak", 90, canSkip: true, running: false));
        Assert.Equal(("Review wait", "Review the timed wait on Run"), (vm.PauseResumeLabel, vm.PauseResumeTip));
        openTap.Resume(OperatorInteractionResponse.Skip(openTap.PendingInteraction!.Id));
        Assert.Equal("Review prompt", vm.PauseResumeLabel);
        Assert.True(vm.ShowContinueIcon);
        Assert.False(vm.ShowPauseIcon);
        Assert.False(vm.ShowResumeIcon);
        Assert.Equal(FluentAvalonia.UI.Controls.FASymbol.Accept, vm.PauseResumeSymbol);
        Assert.Contains("Install fixture", vm.ControlStatus, StringComparison.OrdinalIgnoreCase);

        await vm.PauseResumeCommand.ExecuteAsync();
        Assert.True(openTap.IsAwaitingOperator);
        Assert.True(runTest.Interaction.IsAwaitingOperator);
        Assert.Equal("Continue", vm.PauseResumeLabel);

        await vm.PauseResumeCommand.ExecuteAsync();
        Assert.False(openTap.IsAwaitingOperator);
        Assert.Equal("RunTest", vm.SelectedItem?.Id);
    }

    [Theory]
    [InlineData(WaitPausePolicy.AfterWait, "Pausing after wait", "Don't pause")]
    [InlineData(WaitPausePolicy.FreezeCountdown, "Countdown paused", "Resume")]
    [InlineData(WaitPausePolicy.Never, null, null)]
    public async Task PauseResume_pauses_a_running_wait_only_when_the_plan_allows_it(WaitPausePolicy policy, string? pausedStatus, string? undoLabel)
    {
        var openTap = new FakeOpenTapSession();
        var runControl = new FakeRunControl();
        var runTest = new RunTestViewModel(openTap, openTap, openTap, new OperatorSession(), runControl,
            new FakeReportService(), new FakeRunStore(), new AppSettings());
        var vm = CreateMain(new FakeSettingsStore(), openTap, runControl, runTest: runTest);
        using var cts = new CancellationTokenSource();
        runControl.AttachRun(cts);
        openTap.BeginInteraction(OperatorInteractionRequest.ForWait("Soak", "Soak", 60, canSkip: false, running: true, policy));

        if (pausedStatus is null)
        {
            Assert.Equal("View wait", vm.PauseResumeLabel);
            Assert.False(vm.ShowContinueIcon); // Showing the wait is not an acknowledgement.
            await vm.PauseResumeCommand.ExecuteAsync();
            Assert.False(runControl.IsPaused);
            Assert.Equal("RunTest", vm.SelectedItem?.Id);
            // On Run, the button brings focus to the card.
            var focused = 0;
            runTest.Interaction.RequestFocusFirstField += (_, _) => focused++;
            await vm.PauseResumeCommand.ExecuteAsync();
            Assert.Equal(1, focused);
            // A pause clicked just before the wait opened still holds the program, so show it and let it be withdrawn.
            runControl.Pause();
            Assert.Equal(("Pausing after wait", "Don't pause"), (vm.ControlStatus, vm.PauseResumeLabel));
            await vm.PauseResumeCommand.ExecuteAsync();
            Assert.False(runControl.IsPaused);
            Assert.Equal("View wait", vm.PauseResumeLabel);
            openTap.Abort();
            return;
        }

        Assert.Equal(policy == WaitPausePolicy.AfterWait ? "Pause after wait" : "Pause", vm.PauseResumeLabel);
        Assert.StartsWith(vm.PauseResumeLabel, vm.PauseResumeTip, StringComparison.Ordinal);
        Assert.True(vm.ShowPauseIcon);
        await vm.PauseResumeCommand.ExecuteAsync();
        Assert.True(runControl.IsPaused);
        Assert.StartsWith(vm.PauseResumeLabel, vm.PauseResumeTip, StringComparison.Ordinal);
        Assert.True(openTap.IsAwaitingOperator);
        Assert.Equal(undoLabel, vm.PauseResumeLabel);
        Assert.Equal(pausedStatus, vm.ControlStatus);
        Assert.Equal(policy == WaitPausePolicy.AfterWait ? FluentAvalonia.UI.Controls.FASymbol.Undo : FluentAvalonia.UI.Controls.FASymbol.PlayFilled, vm.PauseResumeSymbol);
        await vm.PauseResumeCommand.ExecuteAsync();
        Assert.False(runControl.IsPaused);
        Assert.True(openTap.IsAwaitingOperator);
        openTap.Abort();
    }

    [Theory]
    [InlineData(OperatorPromptSeverity.Normal, "Continue")]
    [InlineData(OperatorPromptSeverity.Safety, "Review prompt")]
    public async Task PauseResume_resumes_a_paused_reading_before_the_prompt_can_continue(OperatorPromptSeverity severity, string label)
    {
        var openTap = new FakeOpenTapSession();
        var runControl = new FakeRunControl();
        var runTest = new RunTestViewModel(openTap, openTap, openTap, new OperatorSession(), runControl,
            new FakeReportService(), new FakeRunStore(), new AppSettings());
        var vm = CreateMain(new FakeSettingsStore(), openTap, runControl, runTest: runTest);
        using var cts = new CancellationTokenSource();
        runControl.AttachRun(cts);
        vm.NavigateToPageId("RunTest");
        openTap.BeginInteraction(OperatorInteractionRequest.ForWait("Soak", "Soak", 60, canSkip: false, running: true, WaitPausePolicy.FreezeCountdown));
        await vm.PauseResumeCommand.ExecuteAsync();
        var guarded = OperatorInteractionRequest.ConfirmOnly("Adjust") with { Severity = severity, Readout = new("Meter", "V") { LimitLow = 1, RequireInRange = true } };
        openTap.BeginInteraction(guarded);

        Assert.Equal(("Resume", "Resume the run", "Paused", "Paused"), (vm.PauseResumeLabel, vm.PauseResumeTip, vm.ControlStatus, vm.CompactControlStatus));
        Assert.Equal((true, false, FluentAvalonia.UI.Controls.FASymbol.PlayFilled), (vm.ShowResumeIcon, vm.ShowContinueIcon, vm.PauseResumeSymbol));
        await vm.PauseResumeCommand.ExecuteAsync();
        Assert.False(runControl.IsPaused);
        Assert.Equal(guarded.Id, openTap.PendingInteraction?.Id);
        Assert.Equal((label, "Adjust"), (vm.PauseResumeLabel, vm.ControlStatus));
        openTap.Abort();
    }

    [Fact]
    public async Task PauseResume_when_awaiting_without_a_run_requires_review_then_continue()
    {
        var store = new FakeSettingsStore();
        var openTap = new FakeOpenTapSession();
        var runControl = new FakeRunControl();
        var runTest = new RunTestViewModel(
            openTap,
            openTap,
            openTap,
            new OperatorSession(),
            runControl,
            new FakeReportService(),
            new FakeRunStore(),
            new AppSettings());
        var vm = CreateMain(store, openTap, runControl, runTest: runTest);

        openTap.BeginInteraction(OperatorInteractionRequest.ConfirmOnly("Install fixture"));
        Assert.False(vm.IsRunning);
        Assert.True(vm.CanPauseResume);
        Assert.True(vm.CanSafetyStop);

        await vm.PauseResumeCommand.ExecuteAsync();
        Assert.True(openTap.IsAwaitingOperator);
        Assert.True(runTest.Interaction.IsAwaitingOperator);
        Assert.Equal("Continue", vm.PauseResumeLabel);

        await vm.PauseResumeCommand.ExecuteAsync();
        Assert.False(openTap.IsAwaitingOperator);
    }

    [Fact]
    public async Task SafetyStop_when_awaiting_without_a_run_cancels_the_prompt()
    {
        var store = new FakeSettingsStore();
        var openTap = new FakeOpenTapSession();
        var runControl = new FakeRunControl();
        var runTest = new RunTestViewModel(
            openTap,
            openTap,
            openTap,
            new OperatorSession(),
            runControl,
            new FakeReportService(),
            new FakeRunStore(),
            new AppSettings());
        var vm = CreateMain(store, openTap, runControl, runTest: runTest);

        openTap.BeginInteraction(OperatorInteractionRequest.ConfirmOnly("Install fixture"));
        Assert.False(vm.IsRunning);
        Assert.True(vm.CanSafetyStop);

        await vm.SafetyStopCommand.ExecuteAsync();

        Assert.False(openTap.IsAwaitingOperator);
        Assert.False(runControl.IsSafetyStopping);
        Assert.False(runControl.WasSafetyStopRequested);
        Assert.Equal("Idle", vm.ControlStatus);
        Assert.Equal(Avalonia.Automation.AutomationLiveSetting.Polite, vm.ControlStatusLiveSetting);
        Assert.False(vm.CanPauseResume);
        Assert.False(vm.CanSafetyStop);
    }

    [Fact]
    public async Task Header_Cancel_when_awaiting_without_a_run_cancels_the_prompt()
    {
        var store = new FakeSettingsStore();
        var openTap = new FakeOpenTapSession();
        var runControl = new FakeRunControl();
        var runTest = new RunTestViewModel(
            openTap,
            openTap,
            openTap,
            new OperatorSession(),
            runControl,
            new FakeReportService(),
            new FakeRunStore(),
            new AppSettings());
        var vm = CreateMain(store, openTap, runControl, runTest: runTest);

        openTap.BeginInteraction(OperatorInteractionRequest.ConfirmOnly("Install fixture"));
        Assert.False(vm.IsRunning);
        Assert.Equal(StopRunCopy.Label, runTest.HeaderStopLabel);

        await runTest.Run.CancelCommand.ExecuteAsync();

        Assert.False(openTap.IsAwaitingOperator);
        Assert.False(runControl.IsSafetyStopping);
        Assert.False(runControl.WasSafetyStopRequested);
        Assert.Equal("Idle", vm.ControlStatus);
    }

    [Fact]
    public async Task Header_Cancel_while_stopping_cancels_shutdown_instead_of_aborting_again()
    {
        var store = new FakeSettingsStore();
        var openTap = new FakeOpenTapSession();
        var runControl = new FakeRunControl();
        var runTest = new RunTestViewModel(
            openTap,
            openTap,
            openTap,
            new OperatorSession(),
            runControl,
            new FakeReportService(),
            new FakeRunStore(),
            new AppSettings());
        var vm = CreateMain(store, openTap, runControl, runTest: runTest);

        using var cts = new CancellationTokenSource();
        runControl.AttachRun(cts);
        runControl.RequestSafetyStop();
        Assert.True(vm.IsSafetyStopping);
        Assert.Equal("Cancel shutdown", runTest.HeaderStopLabel);
        Assert.Equal(StopRunCopy.CancelShutdownTip, runTest.HeaderStopTip);

        await runTest.Run.CancelCommand.ExecuteAsync();

        Assert.True(runControl.WasCancelSafetyShutdownRequested);
        Assert.True(runControl.IsSafetyStopping);
        Assert.False(openTap.IsAwaitingOperator);
        Assert.Equal(0, openTap.AbortCount);
    }

    [Fact]
    public async Task Footer_SafetyStop_while_stopping_cancels_shutdown_instead_of_aborting_again()
    {
        var store = new FakeSettingsStore();
        var openTap = new FakeOpenTapSession();
        var runControl = new FakeRunControl();
        var vm = CreateMain(store, openTap, runControl);

        using var cts = new CancellationTokenSource();
        runControl.AttachRun(cts);
        runControl.RequestSafetyStop();
        Assert.True(vm.IsSafetyStopping);

        await vm.SafetyStopCommand.ExecuteAsync();

        Assert.True(runControl.WasCancelSafetyShutdownRequested);
        Assert.True(runControl.IsSafetyStopping);
        Assert.Equal(0, openTap.AbortCount);
    }

    [Fact]
    public async Task PauseResume_is_a_no_op_while_stopping()
    {
        var store = new FakeSettingsStore();
        var openTap = new FakeOpenTapSession();
        var runControl = new FakeRunControl();
        var vm = CreateMain(store, openTap, runControl);

        using var cts = new CancellationTokenSource();
        runControl.AttachRun(cts);
        runControl.RequestSafetyStop();
        Assert.False(vm.CanPauseResume);
        Assert.False(runControl.IsPaused);

        await vm.PauseResumeCommand.ExecuteAsync();
        Assert.False(runControl.IsPaused);
        Assert.True(runControl.IsSafetyStopping);
        Assert.True(runControl.IsRunning);
    }

    [Fact]
    public void SafetyStopTip_matches_shared_stop_run_copy()
    {
        var vm = CreateMain(new FakeSettingsStore(), new FakeOpenTapSession(), new FakeRunControl());
        Assert.Equal(StopRunCopy.Label, vm.SafetyStopLabel);
        Assert.Equal(StopRunCopy.CooperativeTip, vm.SafetyStopTip);
        Assert.Contains("Not a hardware interlock", vm.SafetyStopTip, StringComparison.Ordinal);
    }
}
