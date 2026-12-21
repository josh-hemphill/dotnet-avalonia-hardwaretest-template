using System.Text.Json;
using Avalonia.Headless.XUnit;
using HardwareTest.Core.BenchReferences;
using HardwareTest.Core.Engine;
using HardwareTest.Core.Hardware;
using HardwareTest.Core.Reporting;
using HardwareTest.Core.Runs;
using HardwareTest.Core.Settings;
using HardwareTest.Features.Instruments;
using HardwareTest.Features.RunTest;
using HardwareTest.OpenTap.Host;
using HardwareTest.OpenTap.Plugins.Basic;
using HardwareTest.OpenTap.Plugins.Instruments;
using OpenTap;
using Xunit;

namespace HardwareTest.E2E.Tests;

[Collection("E2E")]
public sealed class OperatorSavedBindingTests
{
    private const string Driver = "keysight.34401a";
    private const string Authored = "GPIB235::4::INSTR";
    private const string Alternate = "GPIB235::5::INSTR";
    private const string Conflict = "GPIB235::6::INSTR";

    private const string AlternateAlias = "station-reference-meter-235";
    private const string DemoAlias = "station-demo-meter-235";
    private const string Demo = "MOCK::REFERENCE-METER-235";

    [System.Runtime.CompilerServices.ModuleInitializer]
    internal static void RegisterReferenceAlias()
    {
        HostBusOwnership.RegisterAlias(AlternateAlias, Alternate);
        HostBusOwnership.RegisterAlias(DemoAlias, Demo);
    }

    [AvaloniaFact]
    public async Task Full_run_rechecks_the_unbound_authored_slot_after_a_temporary_debug_binding()
    {
        var root = Directory.CreateTempSubdirectory();
        var session = new OperatorSession();
        try
        {
            const string id = "temporary-binding";
            var path = Path.Combine(root.FullName, id + ".TapPlan");
            var plan = new TestPlan();
            var acquire = new AcquireVoltageStep
            {
                Name = "Acquire",
                Instrument = new MockDmmInstrument { Name = "Meter", ResourceName = string.Empty },
            };
            plan.ChildTestSteps.Add(acquire);
            plan.ChildTestSteps.Add(new SafeShutdownStep());
            plan.Save(path);

            var settings = new AppSettings { DataDirectory = root.FullName, UseMockVisa = true, IsEngineerDebugMode = true };
            var host = new OpenTapSession(settings);
            var execution = new RecordingExecution(host);
            var runs = new FileRunStore(Path.Combine(root.FullName, "runs"));
            using var reports = new TypstReportService(runs, settings);
            var board = new RunTestViewModel(host, execution, host, session, new RunControl(new VisaSessionGate()),
                reports, runs, settings);
            board.ProgramSelection.RequestPlanFilePath = _ => Task.FromResult<string?>(path);
            await board.ProgramSelection.OpenPlanFileCommand.ExecuteAsync();
            Assert.True(board.IsSelectedProgramReady, board.ProgramDetailsText);
            Assert.Empty(Assert.Single(host.InstrumentSlots).ResourceName);

            board.ApplySelectionFromInspect(Assert.Single(host.StepTree, step => step.Id == acquire.Id.ToString()).Path);
            board.StationOverrides.DebugSlotName = "Meter";
            board.StationOverrides.DebugResource = "MOCK::TEMPORARY";
            await board.StationOverrides.ApplyDebugPatchCommand.ExecuteAsync();
            var temporary = Assert.Single(host.InstrumentSlots);
            Assert.Equal("MOCK::TEMPORARY", temporary.ProjectedOverride);
            Assert.Equal("MOCK::TEMPORARY", temporary.ResourceName);
            Assert.Empty(board.StationOverrides.BuildStationProfile().SlotToResource);

            var requests = new List<StationBindRequestedEventArgs>();
            board.NavigateToInstrumentsRequested += (_, request) => requests.Add(request);
            board.SessionPanel.DutSerialInput = "BINDING-TEST";
            board.SessionPanel.OperatorInput = "Fixture operator";
            await board.SessionPanel.ConfirmSessionCommand.ExecuteAsync();
            Assert.True(board.CanStartRun, board.CanStartRunTip);
            await board.Run.RunCommand.ExecuteAsync();

            Assert.Contains("unbound", board.Status, StringComparison.OrdinalIgnoreCase);
            var request = Assert.Single(requests);
            Assert.Equal(id, request.PlanId);
            Assert.Equal("Meter", Assert.Single(request.SlotNames));
            Assert.Empty(execution.Resources);
            Assert.Null(board.LastRunId);
            Assert.Empty(await runs.ListAsync());
        }
        finally
        {
            session.ChangeSession();
            root.Delete(recursive: true);
        }
    }

    [AvaloniaTheory]
    [InlineData(Alternate, DemoAlias, Authored)]
    [InlineData(Conflict, AlternateAlias, Authored)]
    [InlineData(Conflict, Alternate, Authored)]
    [InlineData(Conflict, null, Authored)]
    [InlineData(Alternate, null, Authored)]
    [InlineData(Alternate, null, "")]
    public async Task Saving_in_Instruments_refreshes_the_loaded_program_before_readiness_and_reference_freeze(
        string initial, string? replacement, string authored)
    {
        var root = Directory.CreateTempSubdirectory();
        var id = "saved-binding-" + Guid.NewGuid().ToString("N");
        var path = Path.Combine(AppContext.BaseDirectory, "Programs", id + ".TapPlan");
        var previous = RegisteredDevices.Connector;
        var session = new OperatorSession();
        try
        {
            var visa = new RefusingVisa();
            RegisteredDevices.Connector = _ => throw visa.UnexpectedOpen();
            WriteReferenceProgram(path, authored);
            var store = new SettingsStore(root.FullName);
            await store.LoadAsync();
            var settings = store.AppSettings;
            settings.UseMockVisa = false;
            settings.IsEngineerDebugMode = true;
            settings.NativeGpibEndpoints =
            [
                new(Authored, DriverId: Driver, Commissioning: "GpibScpiConfirmed"),
                new(Alternate, DriverId: Driver, Commissioning: "GpibScpiConfirmed"),
                new(Conflict, DriverId: "keysight.34461a"),
            ];
            settings.PlanSlotOverrides = [new() { PlanId = id.ToUpperInvariant(), SlotName = "METER", Resource = initial }];
            await store.SaveAppSettingsAsync();

            var host = new OpenTapSession(settings, null, visa, null, false, null, (_, _, _) => throw visa.UnexpectedOpen());
            var execution = new RecordingExecution(host);
            var runs = new FileRunStore(Path.Combine(root.FullName, "runs"));
            using var reports = new TypstReportService(runs, settings);
            var board = new RunTestViewModel(host, execution, host, session, new RunControl(new VisaSessionGate()),
                reports, runs, settings, store);
            board.ProgramSelection.RequestPlanFilePath = _ => Task.FromResult<string?>(path);
            await board.ProgramSelection.OpenPlanFileCommand.ExecuteAsync();
            Assert.True(board.IsSelectedProgramReady, board.ProgramDetailsText);
            var program = Assert.IsType<ProgramItemViewModel>(board.ProgramSelection.SelectedProgram);
            var firstLoad = host.PlanLoadId;
            var before = Assert.Single(host.InstrumentSlots);
            Assert.Equal(initial, before.ResourceName);
            Assert.Contains(initial, board.StationOverrides.StationSlotSummary, StringComparison.Ordinal);

            var instruments = new InstrumentsViewModel(store, new MockVisaResourceDiscovery(), host, visa, session);
            var requests = new List<StationBindRequestedEventArgs>();
            board.NavigateToInstrumentsRequested += (_, request) => requests.Add(request);
            if (initial == Conflict)
            {
                Assert.Contains("disagree", before.ConfigurationIssue, StringComparison.Ordinal);
                await ConfirmAndRun();
                AssertBlocked();
                var request = Assert.Single(requests);
                instruments.FocusProgram(request.PlanId, Assert.Single(request.SlotNames));
                requests.Clear();
            }
            else
            {
                Assert.Empty(before.ConfigurationIssue);
                instruments.FocusProgram(id, "Meter");
            }

            var row = Assert.IsType<SlotOverrideItemViewModel>(instruments.SelectedSlot);
            Assert.Equal(initial, row.OverrideResource);
            Assert.Equal(authored, row.PlanDefaultResource);
            Assert.Equal(before.ConfigurationIssue, row.ConfigurationIssue);

            // Saving another program also rebuilds the settings list and normalizes the spelling of this slot.
            var other = Assert.Single(instruments.SlotOverrides, item => item.PlanId == "sample" && item.SlotName == "DMM");
            other.OverrideResource = "MOCK::OTHER";
            await Save();
            Assert.Equal(firstLoad, host.PlanLoadId);

            if (replacement is null) await instruments.ClearOverrideCommand.ExecuteAsync();
            else row.OverrideResource = replacement;
            var expected = replacement switch
            {
                AlternateAlias => Alternate,
                DemoAlias => Demo,
                _ => replacement ?? authored,
            };
            Assert.Equal(expected, row.EffectiveResource);
            Assert.Equal(initial, Assert.Single(host.InstrumentSlots).ResourceName);
            await Save();

            // Assert the idle projection before any Run preparation can apply a station profile.
            Assert.Same(program, board.ProgramSelection.SelectedProgram);
            if (replacement is not null)
                Assert.Equal(replacement, board.StationOverrides.BuildStationProfile().SlotToResource["Meter"]);
            var current = Assert.Single(host.InstrumentSlots);
            Assert.Equal(expected, current.ResourceName);
            Assert.Empty(current.ConfigurationIssue);
            Assert.NotEqual(firstLoad, host.PlanLoadId);
            Assert.Equal($"Station: Meter→{expected}", board.StationOverrides.StationSlotSummary);
            Assert.Equal(0, visa.Opens);
            await ConfirmAndRun();
            Assert.Equal(0, visa.Opens);
            if (replacement == DemoAlias)
            {
                AssertBlocked();
                Assert.Equal(StationSlotReadinessKind.DemoOnly, row.Readiness.Kind);
                Assert.Contains("mock VISA is off", instruments.ReadinessSummary, StringComparison.OrdinalIgnoreCase);
                Assert.Equal(instruments.ReadinessSummary, board.Status);
                return;
            }
            if (expected.Length == 0)
            {
                AssertBlocked();
                Assert.Contains("unbound", board.Status, StringComparison.OrdinalIgnoreCase);
                return;
            }

            Assert.Empty(requests);
            Assert.Equal(expected, Assert.Single(execution.Resources));
            Assert.False(string.IsNullOrEmpty(board.LastRunId), board.Status);
            var record = Assert.IsType<TestRunRecord>(await runs.LoadAsync(board.LastRunId!));
            Assert.Equal(RunResult.Passed, record.Result);
            Assert.Equal(RunExecutionScopes.ReferenceAcquisition, record.ExecutionScope);
            var context = Assert.IsType<BenchReferenceContext>(record.ReferenceContext);
            Assert.Equal(BenchReferenceIdentity.ConfigurationHash([
                new("visa-mode", BenchReferenceVisaModes.Physical),
                new("engine-build", OpenTapBuildInfo.ExecutionEngineIdentity),
                new("slot:meter:type", current.TypeName),
                new("slot:meter:resource", expected),
                new("temporary-overlay", "not-applied-to-reference-program"),
            ]), context.ConfigurationSha256);

            async Task Save()
            {
                await instruments.SaveCommand.ExecuteAsync();
                Assert.StartsWith("Saved ", instruments.Status, StringComparison.Ordinal);
                await E2EHarness.PumpUiAsync();
                await E2EHarness.WaitUntilAsync(() => !board.IsProgramLoading && !board.References.IsBusy);
                Assert.True(board.IsSelectedProgramReady, board.ProgramDetailsText);
            }

            async Task ConfirmAndRun()
            {
                board.References.IsAcquisition = true;
                board.SessionPanel.DutSerialInput = "BINDING-TEST";
                board.SessionPanel.OperatorInput = "Fixture operator";
                await board.SessionPanel.ConfirmSessionCommand.ExecuteAsync();
                Assert.True(board.CanStartRun, board.CanStartRunTip);
                await board.Run.RunCommand.ExecuteAsync();
            }

            void AssertBlocked()
            {
                var request = Assert.Single(requests);
                Assert.Equal(id, request.PlanId);
                Assert.Equal("Meter", Assert.Single(request.SlotNames));
                Assert.Empty(execution.Resources);
                Assert.Null(board.LastRunId);
                Assert.Equal(0, visa.Opens);
            }
        }
        finally
        {
            session.ChangeSession();
            RegisteredDevices.Connector = previous;
            File.Delete(path);
            File.Delete(Path.ChangeExtension(path, ".program.json"));
            root.Delete(recursive: true);
        }
    }

    private static void WriteReferenceProgram(string path, string authored)
    {
        _ = Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var plan = new TestPlan();
        var measure = new DeviceOperationStep
        {
            Instrument = new RegisteredInstrument { Name = "Meter", DriverId = Driver, VisaAddress = authored },
            Operation = "DmmMeasureVoltageDc",
            Channel = "VDC",
        };
        plan.ChildTestSteps.Add(new RequireOperatorReferenceAcceptanceStep());
        plan.ChildTestSteps.Add(measure);
        plan.ChildTestSteps.Add(new SafeShutdownStep());
        plan.Save(path);
        File.WriteAllText(Path.ChangeExtension(path, ".program.json"), JsonSerializer.Serialize(new ProgramSidecar
        {
            ReferenceRules = [new()
            {
                RuleId = "voltage", MetricKey = "VDC", ProducerStepId = measure.Id,
                ReferenceKey = "nominal-voltage", Unit = "V", Tolerance = 0.01,
            }],
        }, ProgramCatalogJsonContext.Default.ProgramSidecar));
    }

    // Keep plan loading, station application and run preparation real. Record dispatch without executing hardware.
    private sealed class RecordingExecution(OpenTapSession host) : ReactiveUI.ReactiveObject, IOpenTapRunSession, IOpenTapAdmissionSession
    {
        public List<string> Resources { get; } = [];
        public Task<OpenTapRunAdmission> PrepareRunAsync(string? stepPath, bool includeCleanup, CancellationToken cancellationToken)
            => host.PrepareRunAsync(stepPath, includeCleanup, cancellationToken);

        public Task<OpenTapRunSummary> RunVerifiedAsync(OpenTapRunAdmission admission, IProgress<OpenTapProgress> progress,
            CancellationToken cancellationToken, string runId)
        {
            Resources.Add(host.InstrumentSlots.Single().ResourceName);
            return Task.FromResult(new OpenTapRunSummary
            {
                RunId = runId,
                PlanName = "Binding fixture",
                Selection = admission.Evidence,
                StartedAt = DateTimeOffset.UtcNow,
                CompletedAt = DateTimeOffset.UtcNow,
                Result = RunResult.Passed,
            });
        }

        public bool IsExecuting => false;
        public bool IsAwaitingOperator => false;
        public string? OperatorPromptMessage => null;
        public OperatorInteractionRequest? PendingInteraction => null;
        public Task<OpenTapRunSummary> RunAsync(IProgress<OpenTapProgress>? progress = null,
            CancellationToken cancellationToken = default, string? runId = null) => throw new NotSupportedException();
        public Task<OpenTapRunSummary> RunSelectionAsync(string stepPath, IProgress<OpenTapProgress>? progress = null,
            CancellationToken cancellationToken = default, string? runId = null, bool includeCleanup = true) => throw new NotSupportedException();
        public void Pause() => throw new NotSupportedException();
        public void Resume(OperatorInteractionResponse? response = null) { }
        public void Abort(bool safetyStop = false) => throw new NotSupportedException();
    }

    private sealed class RefusingVisa : IVisaSessionFactory, IVisaBroker
    {
        public int Opens { get; private set; }
        public InvalidOperationException UnexpectedOpen()
        {
            Opens++;
            return new InvalidOperationException("Unexpected device open.");
        }

        public Task<IVisaSession> OpenAsync(string resourceName, CancellationToken cancellationToken = default)
            => throw UnexpectedOpen();
    }
}
