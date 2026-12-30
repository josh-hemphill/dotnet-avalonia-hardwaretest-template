using HardwareTest.Core.Credentials;
using HardwareTest.Core.Diagnostics;
using HardwareTest.Core.Runs;
using HardwareTest.Core.Settings;
using HardwareTest.Core.StationHealth;
using HardwareTest.Core.Time;
using HardwareTest.Features.RunTest;
using HardwareTest.OpenTap.Host;
using HardwareTest.OpenTap.Plugins.Basic;
using HardwareTest.ViewModels.Tests.Fakes;
using HardwareTest.ViewModels.Tests.Time;
using Xunit;

namespace HardwareTest.ViewModels.Tests;

/// Phase 9 guard: every run-board child must be constructible and exercisable without RunTestViewModel.
public sealed class RunBoardChildViewModelTests
{
    private static OpenTapStepNode SampleTree() => new()
    {
        Id = "root",
        Name = "Suite",
        Path = "Suite",
        IsStage = true,
        Children =
        [
            new() { Id = "a", Name = "Identity", Path = "Suite/Identity" },
            new() { Id = "b", Name = "Acquire VDC", Path = "Suite/Acquire VDC" },
        ],
    };

    private static OpenTapStepNode HierarchicalStatusTree() => new()
    {
        Id = "root",
        Name = "Suite",
        Path = "Suite",
        IsStage = true,
        Children =
        [
            new()
            {
                Id = "identity",
                Name = "Identity",
                Path = "Suite/Identity",
                IsStage = true,
                StatusText = "Pass",
                Verdict = "Pass",
                Children =
                [
                    new()
                    {
                        Id = "read-id",
                        Name = "Read ID",
                        Path = "Suite/Identity/Read ID",
                        StatusText = "Pass",
                        Verdict = "Pass",
                    },
                ],
            },
            new()
            {
                Id = "sweep",
                Name = "Voltage Sweep",
                Path = "Suite/Voltage Sweep",
                IsStage = true,
                Children =
                [
                    new()
                    {
                        Id = "acquire-5v",
                        Name = "Acquire 5V",
                        Path = "Suite/Voltage Sweep/Acquire 5V",
                    },
                    new()
                    {
                        Id = "acquire-12v",
                        Name = "Acquire 12V",
                        Path = "Suite/Voltage Sweep/Acquire 12V",
                        StatusText = "Fail",
                        Verdict = "Fail",
                    },
                ],
            },
        ],
    };

    private static HierarchyStepViewModel Leaf(string name = "Acquire VDC")
        => new(new OpenTapStepNode { Id = "leaf", Name = name, Path = $"Suite/{name}", MeasurementSettings = DebugMeasurementSettings.Acquisition });

    [Fact]
    public async Task Stale_debug_step_must_leave_the_resource_and_view_unchanged()
    {
        var settings = new AppSettings { UseMockVisa = true };
        var session = new OpenTapSession(settings);
        await session.LoadSampleProgramAsync();
        var slot = session.InstrumentSlots.First(item => string.IsNullOrEmpty(item.StationSerialSlot));
        var original = slot.ResourceName;
        var step = Leaf("Missing after reload");
        Assert.True(step.Enabled);
        Assert.False(session.TrySetStepEnabled(step.Path, false));
        string? status = null;
        var overlay = new StationOverridesViewModel(session, session, settings, null, text => status = text,
            isEngineerDebugMode: () => true, getSelectedStep: () => step);
        overlay.RefreshStationSlotSummary();
        overlay.DebugSlotName = slot.Name;
        overlay.DebugResource = "MOCK::STALE";
        overlay.DebugStepEnabled = false;
        var applied = overlay.TryApplyDebugPatchForRunPreparation();
        var after = session.InstrumentSlots.Single(item => item.Name == slot.Name).ResourceName;
        Assert.True(!applied && step.Enabled && after == original,
            $"Rejected by host, overlay applied={applied}, view enabled={step.Enabled}, before={original}, after={after}, status={status}");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Guarded_debug_edit_must_leave_the_slot_and_step_intact(bool parent)
    {
        var settings = new AppSettings { UseMockVisa = true };
        var session = new OpenTapSession(settings);
        await session.LoadStationHealthDemoProgramAsync();
        var slot = Assert.Single(session.InstrumentSlots);
        var safety = Assert.Single(session.StepTree).Children[1];
        var step = new HierarchyStepViewModel(parent ? safety : Assert.Single(safety.Children));
        string? status = null;
        var overlay = new StationOverridesViewModel(session, session, settings, null, text => status = text,
            isEngineerDebugMode: () => true, getSelectedStep: () => step);
        overlay.RefreshStationSlotSummary();
        overlay.DebugSlotName = slot.Name;
        overlay.DebugResource = "MOCK::STALE";
        overlay.DebugStepEnabled = false;
        overlay.ApplyDebugPatch();
        Assert.Contains("protected", status);
        Assert.True(step.Enabled);
        Assert.Equal(slot.ResourceName, Assert.Single(session.InstrumentSlots).ResourceName);
    }

    [Fact]
    public void StepDetail_show_populates_key_values_and_chip()
    {
        var detail = new StepDetailViewModel();
        var step = Leaf();
        step.StatusText = "Fail";
        step.KeyValue = "mean=0.1";

        detail.Show(step, [], ledger: null, conditionSummary: "Samples=32", revealDetail: true);

        Assert.True(detail.ShowDetailRegion);
        Assert.Equal("Fail", detail.DetailChipText);
        Assert.Equal("mean=0.1", detail.DetailPrimaryLine);
        Assert.Equal("Samples=32", detail.ConditionSummary);
        Assert.Contains(detail.DetailKeyValues, l => l == "Path: Suite/Acquire VDC");
        Assert.Same(step, detail.DetailStep);
    }

    [Fact]
    public void StepDetail_append_respects_batch_limit_and_close_hides_region()
    {
        var detail = new StepDetailViewModel();
        var lines = Enumerable.Range(0, 40).Select(i => $"line {i}").ToList();

        Assert.Equal(8, detail.AppendDetailLines(lines, 8));
        Assert.Equal(8, detail.DetailLines.Count);
        Assert.Equal("line 7", detail.DetailLines[^1]);

        _ = detail.CloseDetailCommand.Execute().Subscribe();
        Assert.False(detail.ShowDetailRegion);
    }

    [Fact]
    public void StepDetail_open_command_delegates_to_coordinator_hook()
    {
        var opened = 0;
        var detail = new StepDetailViewModel(() => opened++);
        _ = detail.OpenStepDetailCommand.Execute().Subscribe();
        Assert.Equal(1, opened);
    }

    [Fact]
    public void Interaction_apply_builds_fields_and_blocks_missing_required_value()
    {
        var host = new InteractionHostViewModel();
        var request = new OperatorInteractionRequest
        {
            Id = "req-1",
            Title = "Install fixture",
            Message = "Enter fixture id",
            Fields =
            [
                new OperatorInteractionField
                {
                    Id = "fixtureId",
                    Label = "Fixture id",
                    Kind = OperatorInteractionFieldKind.String,
                    Required = true,
                },
            ],
        };

        host.Apply(request, fallbackMessage: null);

        Assert.True(host.HasInteractionFields);
        Assert.Equal("Install fixture", host.InteractionTitle);
        Assert.False(host.TryCollectResponse(request, out _));
        Assert.Contains("required", host.InteractionValidationError, StringComparison.OrdinalIgnoreCase);

        host.InteractionFields[0].Value = "FIXTURE-9";
        Assert.True(host.TryCollectResponse(request, out var values));
        Assert.Equal("FIXTURE-9", values["fixtureId"]);

        host.Clear();
        Assert.False(host.HasInteractionFields);
    }

    [Fact]
    public void SessionPanel_confirm_unblocks_and_change_session_reblocks()
    {
        var statuses = new List<string>();
        var panel = new OperatorSessionPanelViewModel(
            new OperatorSession(),
            new AppSettings(),
            statuses.Add);

        panel.RefreshSessionSummary();
        Assert.True(panel.SessionBlocked);
        Assert.True(panel.NeedsDutConfirm);

        panel.DutSerialInput = "SN-CHILD";
        panel.OperatorInput = "Tech";
        _ = panel.ConfirmSessionCommand.Execute().Subscribe();

        Assert.False(panel.SessionBlocked);
        Assert.Contains("SN-CHILD", panel.SessionSummary, StringComparison.Ordinal);

        _ = panel.ChangeSessionCommand.Execute().Subscribe();
        Assert.True(panel.SessionBlocked);
        Assert.Equal(string.Empty, panel.DutSerialInput);
        Assert.NotEmpty(statuses);
    }

    [Fact]
    public async Task SessionPanel_tap_fills_technician_and_required_badge_blocks_confirm()
    {
        var session = new OperatorSession();
        var settings = new AppSettings { RequireCredentialForOperator = true };
        var panel = new OperatorSessionPanelViewModel(
            session,
            settings,
            _ => { },
            getSelectedProgram: () => null,
            credentialBroker: new MockOperatorCredentialBroker());
        panel.RefreshRequirementFlags();
        panel.DutSerialInput = "SN-BADGE";
        _ = panel.ConfirmSessionCommand.Execute().Subscribe();
        Assert.True(panel.SessionBlocked);
        Assert.Contains("badge", panel.OperatorError, StringComparison.OrdinalIgnoreCase);

        await panel.CaptureCredentialCommand.ExecuteAsync();
        Assert.Equal(MockOperatorCredentialBroker.MockDisplayName, panel.OperatorInput);
        Assert.Equal(MockOperatorCredentialBroker.MockSerial, session.OperatorCredentialSerial);
        _ = panel.ConfirmSessionCommand.Execute().Subscribe();
        Assert.False(panel.SessionBlocked);
        Assert.Equal(MockOperatorCredentialBroker.MockDisplayName, session.OperatorName);
    }

    [Fact]
    public async Task SessionPanel_technician_focus_probes_when_setting_on_and_empty()
    {
        var session = new OperatorSession();
        var panel = new OperatorSessionPanelViewModel(
            session,
            new AppSettings { ProbeBadgeWhenTechnicianFocused = true },
            _ => { },
            credentialBroker: new MockOperatorCredentialBroker());

        panel.OnTechnicianFocused();
        await WaitUntilAsync(() => !panel.IsCapturingCredential && panel.OperatorInput.Length > 0);

        Assert.Equal(MockOperatorCredentialBroker.MockDisplayName, panel.OperatorInput);
        Assert.Equal(MockOperatorCredentialBroker.MockSerial, session.OperatorCredentialSerial);
    }

    [Fact]
    public void SessionPanel_technician_focus_does_not_probe_when_setting_off()
    {
        var panel = new OperatorSessionPanelViewModel(
            new OperatorSession(),
            new AppSettings(),
            _ => { },
            credentialBroker: new MockOperatorCredentialBroker());

        panel.OnTechnicianFocused();

        Assert.Equal(string.Empty, panel.OperatorInput);
        Assert.False(panel.IsCapturingCredential);
    }

    [Fact]
    public void SessionPanel_technician_focus_does_not_probe_when_technician_is_filled()
    {
        var panel = new OperatorSessionPanelViewModel(
            new OperatorSession(),
            new AppSettings { ProbeBadgeWhenTechnicianFocused = true },
            _ => { },
            credentialBroker: new MockOperatorCredentialBroker())
        {
            OperatorInput = "Existing Tech",
        };

        panel.OnTechnicianFocused();

        Assert.Equal("Existing Tech", panel.OperatorInput);
        Assert.False(panel.IsCapturingCredential);
    }

    [Fact]
    public void SessionPanel_technician_focus_does_not_probe_without_broker()
    {
        var panel = new OperatorSessionPanelViewModel(
            new OperatorSession(),
            new AppSettings { ProbeBadgeWhenTechnicianFocused = true },
            _ => { });

        panel.OnTechnicianFocused();

        Assert.Equal(string.Empty, panel.OperatorInput);
        Assert.False(panel.ShowCredentialCapture);
    }

    [Fact]
    public async Task SessionPanel_technician_focus_does_not_start_second_probe_while_capturing()
    {
        var broker = new GateableCredentialBroker();
        var panel = new OperatorSessionPanelViewModel(
            new OperatorSession(),
            new AppSettings { ProbeBadgeWhenTechnicianFocused = true },
            _ => { },
            credentialBroker: broker);

        panel.OnTechnicianFocused();
        await WaitUntilAsync(() => panel.IsCapturingCredential);
        Assert.Equal(1, broker.WaitCount);

        panel.OnTechnicianFocused();
        Assert.Equal(1, broker.WaitCount);

        broker.CompletePresence();
        await WaitUntilAsync(() => !panel.IsCapturingCredential);

        Assert.Equal(MockOperatorCredentialBroker.MockDisplayName, panel.OperatorInput);
        Assert.Equal(1, broker.WaitCount);
    }

    [Fact]
    public async Task SessionPanel_technician_focus_records_failure_instead_of_faulting()
    {
        var broker = new GateableCredentialBroker();
        var panel = new OperatorSessionPanelViewModel(
            new OperatorSession(),
            new AppSettings { ProbeBadgeWhenTechnicianFocused = true },
            _ => { },
            credentialBroker: broker);

        panel.OnTechnicianFocused();
        await WaitUntilAsync(() => panel.IsCapturingCredential);
        broker.FailPresence(new InvalidOperationException("reader unplugged"));
        await WaitUntilAsync(() => !panel.IsCapturingCredential);

        Assert.Equal("Badge capture failed.", panel.CredentialStatus);
        Assert.Equal(string.Empty, panel.OperatorInput);
        Assert.False(panel.IsCapturingCredential);
    }

    [Fact]
    public void SessionPanel_same_dut_without_require_operator_allows_empty_tech()
    {
        var session = new OperatorSession();
        session.ConfirmDut("SN-1");
        session.MarkStale();
        var panel = new OperatorSessionPanelViewModel(
            session,
            new AppSettings(),
            _ => { },
            () => new ProgramItemViewModel
            {
                Id = "sample",
                DisplayName = "Sample",
                Path = "sample",
                DutFamily = "demo",
                Requirements = new ProgramRequirements { RequireSerial = true, RequireOperator = false },
            });

        panel.RefreshRequirementFlags();
        Assert.False(panel.RequireOperator);
        Assert.Equal("Technician", panel.TechnicianPlaceholder);
        _ = panel.ConfirmSameDutCommand.Execute().Subscribe();
        Assert.True(session.CanRun);
        Assert.False(panel.SessionBlocked);
    }

    [Fact]
    public void SessionPanel_same_dut_require_operator_shows_stale_tech_field()
    {
        var session = new OperatorSession();
        session.ConfirmDut("SN-1");
        session.OperatorName = null;
        session.MarkStale();
        var panel = new OperatorSessionPanelViewModel(
            session,
            new AppSettings(),
            status => { },
            () => new ProgramItemViewModel
            {
                Id = "sample",
                DisplayName = "Sample",
                Path = "sample",
                DutFamily = "demo",
                Requirements = new ProgramRequirements { RequireSerial = true, RequireOperator = true },
            });

        panel.RefreshRequirementFlags();
        panel.RefreshSessionSummary();
        Assert.True(panel.ShowStaleTechnicianField);
        _ = panel.ConfirmSameDutCommand.Execute().Subscribe();
        Assert.False(session.CanRun);

        panel.OperatorInput = "Tech";
        _ = panel.ConfirmSameDutCommand.Execute().Subscribe();
        Assert.True(session.CanRun);
        Assert.Equal("Tech", session.OperatorName);
    }

    [Fact]
    public async Task SessionPanel_same_dut_requires_badge_when_policy_is_on()
    {
        var session = new OperatorSession();
        session.ConfirmDut("SN-1");
        session.OperatorName = MockOperatorCredentialBroker.MockDisplayName;
        var confirmedSession = session.SessionId;
        session.MarkStale();
        var settings = new AppSettings { RequireCredentialForOperator = true };
        var panel = new OperatorSessionPanelViewModel(
            session,
            settings,
            _ => { },
            () => new ProgramItemViewModel
            {
                Id = "sample",
                DisplayName = "Sample",
                Path = "sample",
                DutFamily = "demo",
                Requirements = new ProgramRequirements { RequireSerial = true, RequireOperator = true },
            },
            credentialBroker: new MockOperatorCredentialBroker());

        panel.RefreshRequirementFlags();
        _ = panel.ConfirmSameDutCommand.Execute().Subscribe();
        Assert.True(panel.SessionBlocked);
        Assert.Contains("badge", panel.OperatorError, StringComparison.OrdinalIgnoreCase);

        await panel.CaptureCredentialCommand.ExecuteAsync();
        Assert.Equal(MockOperatorCredentialBroker.MockSerial, session.OperatorCredentialSerial);
        Assert.Equal(confirmedSession, session.SessionId);
        _ = panel.ConfirmSameDutCommand.Execute().Subscribe();
        Assert.False(panel.SessionBlocked);
        Assert.True(session.CanRun);
        Assert.Equal(confirmedSession, session.SessionId);
    }

    [Fact]
    public void SessionPanel_ignores_idle_and_change_session_while_running()
    {
        var running = false;
        var clock = new FakeClock(new DateTimeOffset(2026, 5, 1, 9, 0, 0, TimeSpan.Zero));
        var session = new OperatorSession(clock);
        session.ConfirmDut("SN-RUN");
        session.OperatorName = "Tech";
        var settings = new AppSettings
        {
            OperatorSessionIdleMinutes = 10,
            OperatorSessionIdleWarnPercent = 80,
        };
        var panel = new OperatorSessionPanelViewModel(
            session,
            settings,
            _ => { },
            clock: clock,
            isRunning: () => running);

        running = true;
        clock.Advance(TimeSpan.FromMinutes(9));
        panel.ApplyIdleStaleCheck();
        panel.RefreshSessionSummary();
        Assert.False(session.IsIdleWarning);
        Assert.False(panel.IsIdleWarningPrompt);
        Assert.False(panel.SessionBlocked);

        _ = panel.ChangeSessionCommand.Execute().Subscribe();
        Assert.Equal("SN-RUN", session.DutSerial);
        Assert.Equal(OperatorSessionState.Active, session.State);

        running = false;
        panel.ApplyIdleStaleCheck();
        panel.RefreshSessionSummary();
        Assert.False(session.IsIdleWarning);
        Assert.False(panel.IsIdleWarningPrompt);
        Assert.True(session.CanRun);
    }

    [Fact]
    public void SessionPanel_next_incomplete_field_skips_filled_serial()
    {
        var panel = new OperatorSessionPanelViewModel(
            new OperatorSession(),
            new AppSettings(),
            _ => { },
            () => new ProgramItemViewModel
            {
                Id = "sample",
                DisplayName = "Sample",
                Path = "sample",
                DutFamily = "demo",
                Requirements = new ProgramRequirements { RequireSerial = true, RequireOperator = true },
            });
        panel.RefreshRequirementFlags();
        Assert.Equal(OperatorSessionPanelViewModel.SessionFieldDutSerial, panel.NextIncompleteSessionField());

        panel.DutSerialInput = "SN-1";
        Assert.Equal(OperatorSessionPanelViewModel.SessionFieldTechnician, panel.NextIncompleteSessionField());

        panel.OperatorInput = "Tech";
        Assert.Null(panel.NextIncompleteSessionField());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Switching_between_station_health_and_dut_starts_a_fresh_session(bool healthFirst)
    {
        static ProgramItemViewModel Program(string id, bool health)
        {
            return new()
            {
                Id = id,
                DisplayName = id,
                Path = id,
                ProgramKind = health ? ProgramKinds.StationHealth : ProgramKinds.Dut,
            };
        }

        var session = new OperatorSession();
        ProgramItemViewModel? selected = Program("initial", healthFirst);
        var panel = new OperatorSessionPanelViewModel(session, new AppSettings(), _ => { }, () => selected);
        panel.RefreshRequirementFlags();
        panel.DutSerialInput = healthFirst ? "CAL-REF-9" : "UNIT-42";
        panel.DutPartInput = "board";
        panel.DutRevisionInput = "B";
        panel.OperatorInput = "Morgan";
        _ = panel.ConfirmSessionCommand.Execute().Subscribe();
        var initial = session.SessionId;

        selected = Program("same kind", healthFirst);
        panel.RefreshRequirementFlags();
        Assert.Equal(initial, session.SessionId);
        Assert.True(session.CanRun);
        selected = null;
        panel.RefreshRequirementFlags();
        selected = Program("same kind", !healthFirst);
        panel.RefreshRequirementFlags();

        Assert.NotEqual(initial, session.SessionId);
        Assert.True(panel.SessionBlocked);
        Assert.Empty(panel.DutSerialInput);
        Assert.Empty(panel.DutPartInput);
        Assert.Empty(panel.DutRevisionInput);
        Assert.Empty(panel.OperatorInput);
        _ = panel.ConfirmSameDutCommand.Execute().Subscribe();
        Assert.False(session.CanRun);
    }

    [Fact]
    public void Full_confirmation_points_to_the_empty_technician_field_even_with_a_previous_operator()
    {
        var session = new OperatorSession { OperatorName = "Morgan" };
        var panel = new OperatorSessionPanelViewModel(session, new AppSettings(), _ => { });
        panel.RefreshRequirementFlags();
        panel.DutSerialInput = "SN-2";
        panel.OperatorInput = "  ";
        string? focused = null;
        panel.RequestFocusSessionField += field => focused = field;

        Assert.Equal(OperatorSessionPanelViewModel.SessionFieldTechnician, panel.NextIncompleteSessionField());
        _ = panel.ConfirmSessionCommand.Execute().Subscribe();
        Assert.Equal(OperatorSessionPanelViewModel.SessionFieldTechnician, focused);
        Assert.True(panel.HasOperatorError);
        Assert.False(panel.HasDutSerialError);
        Assert.True(panel.SessionBlocked);
        panel.OperatorInput = "Quinn";
        _ = panel.ConfirmSessionCommand.Execute().Subscribe();
        Assert.False(panel.SessionBlocked);
        Assert.False(panel.HasOperatorError);
        Assert.Equal("Quinn", session.OperatorName);
    }

    [Fact]
    public void SessionPanel_idle_soft_warn_blocks_until_same_dut()
    {
        var session = new OperatorSession();
        session.ConfirmDut("SN-1");
        session.OperatorName = "Tech";
        var settings = new AppSettings
        {
            OperatorSessionIdleMinutes = 100,
            OperatorSessionIdleWarnPercent = 80,
        };
        var panel = new OperatorSessionPanelViewModel(session, settings, _ => { });
        session.EvaluateIdle(TimeSpan.FromMinutes(100), 80, session.LastActivityAt!.Value.AddMinutes(80));
        panel.RefreshSessionSummary();
        Assert.True(panel.IsIdleWarningPrompt);
        Assert.True(panel.SessionBlocked);

        _ = panel.ConfirmSameDutCommand.Execute().Subscribe();
        Assert.False(panel.IsIdleWarningPrompt);
        Assert.True(session.CanRun);
    }

    [Fact]
    public void SessionPanel_idle_stale_uses_injected_clock()
    {
        var clock = new FakeClock(new DateTimeOffset(2026, 5, 1, 9, 0, 0, TimeSpan.Zero));
        var session = new OperatorSession(clock);
        session.ConfirmDut("SN-1");
        session.OperatorName = "Tech";
        var settings = new AppSettings
        {
            OperatorSessionIdleMinutes = 60,
            OperatorSessionIdleWarnPercent = 80,
        };
        var panel = new OperatorSessionPanelViewModel(session, settings, _ => { }, clock: clock);

        clock.Advance(TimeSpan.FromMinutes(48));
        session.EvaluateIdle(TimeSpan.FromMinutes(60), 80);
        panel.RefreshSessionSummary();
        Assert.True(panel.IsIdleWarningPrompt);

        clock.Advance(TimeSpan.FromMinutes(15));
        session.EvaluateIdle(TimeSpan.FromMinutes(60), 80);
        panel.RefreshSessionSummary();
        Assert.Equal(OperatorSessionState.Stale, session.State);
        Assert.True(panel.SessionBlocked);
    }

    [Fact]
    public async Task ProgramSelection_refresh_fills_catalog_and_loads_selection()
    {
        var loads = 0;
        var programs = new ProgramSelectionViewModel(
            _ => { },
            loadSelectedProgramAsync: _ =>
            {
                loads++;
                return Task.CompletedTask;
            });

        await programs.RefreshProgramsAsync();

        Assert.NotEmpty(programs.Programs);
        Assert.NotNull(programs.SelectedProgram);
        Assert.Equal(1, loads);

        var first = programs.SelectedProgram;
        await programs.RefreshProgramsAsync();
        Assert.Equal(first.Id, programs.SelectedProgram.Id);
        Assert.Contains(programs.SelectedProgram, programs.Programs);
        Assert.False(ReferenceEquals(first, programs.SelectedProgram));
        Assert.Equal(2, loads);
    }

    [Fact]
    public async Task ProgramSelection_starts_with_a_program_the_station_approves()
    {
        var approved = "";
        var programs = new ProgramSelectionViewModel(_ => { }, isApprovedForStation: id => id == approved);
        await programs.RefreshProgramsAsync();
        Assert.Same(programs.Programs[0], programs.SelectedProgram);
        var other = programs.Programs[^1].Id;
        Assert.NotEqual(programs.Programs[0].Id, other);

        approved = other;
        var fresh = new ProgramSelectionViewModel(_ => { }, isApprovedForStation: id => id == approved);
        await fresh.RefreshProgramsAsync();
        Assert.Equal(other, fresh.SelectedProgram?.Id);

        // A later refresh keeps what the operator chose.
        fresh.SelectedProgram = fresh.Programs[0];
        await fresh.RefreshProgramsAsync();
        Assert.Equal(fresh.Programs[0].Id, fresh.SelectedProgram?.Id);
    }

    [Fact]
    public async Task ProgramSelection_refresh_skips_load_when_token_is_already_cancelled()
    {
        var loads = 0;
        var programs = new ProgramSelectionViewModel(
            _ => { },
            loadSelectedProgramAsync: _ =>
            {
                loads++;
                return Task.CompletedTask;
            });

        _ = await Assert.ThrowsAsync<OperationCanceledException>(
            () => programs.RefreshProgramsAsync(new CancellationToken(canceled: true)));

        Assert.Equal(0, loads);
        Assert.Empty(programs.Programs);
        Assert.False(programs.IsBusy);
    }

    [Fact]
    public async Task ProgramSelection_refresh_cancels_in_flight_load_and_clears_busy()
    {
        using var cts = new CancellationTokenSource();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var programs = new ProgramSelectionViewModel(
            _ => { },
            loadSelectedProgramAsync: async token =>
            {
                started.SetResult();
                await Task.Delay(Timeout.Infinite, token);
            });

        var refresh = programs.RefreshProgramsAsync(cts.Token);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await cts.CancelAsync();

        _ = await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => refresh.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.NotEmpty(programs.Programs);
        Assert.False(programs.IsBusy);
    }

    [Fact]
    public async Task ProgramSelection_open_plan_file_loads_selection()
    {
        using var plan = new TemporaryCatalogPlan("demo");
        var loads = 0;
        var programs = new ProgramSelectionViewModel(
            _ => { },
            isEngineerDebugMode: () => true,
            loadSelectedProgramAsync: _ =>
            {
                loads++;
                return Task.CompletedTask;
            })
        {
            RequestPlanFilePath = _ => Task.FromResult<string?>(plan.Path),
        };

        await programs.OpenPlanFileCommand.ExecuteAsync();

        Assert.Equal(1, loads);
        Assert.Equal("demo", programs.SelectedProgram?.Id);
        Assert.Equal(BenchProgramHandoff.Hash(File.ReadAllBytes(plan.Path)), programs.SelectedProgram!.PlanSha256);
        Assert.False(programs.IsBusy);
    }

    [Fact]
    public async Task ProgramSelection_missing_plan_keeps_existing_selection_and_explains_recovery()
    {
        using var plan = new TemporaryCatalogPlan("existing-fixture");
        var loads = 0;
        var status = string.Empty;
        var programs = new ProgramSelectionViewModel(value => status = value, () => true,
            _ => { loads++; return Task.CompletedTask; })
        { RequestPlanFilePath = _ => Task.FromResult<string?>(plan.Path) };
        await programs.OpenPlanFileCommand.ExecuteAsync();
        var existing = programs.SelectedProgram;
        programs.RequestPlanFilePath = _ => Task.FromResult<string?>(Path.Combine(Path.GetDirectoryName(plan.Path)!, "missing.TapPlan"));
        await programs.OpenPlanFileCommand.ExecuteAsync();
        Assert.Equal(1, loads);
        Assert.Same(existing, programs.SelectedProgram);
        _ = Assert.Single(programs.Programs);
        Assert.Contains("Cannot open this program", status, StringComparison.Ordinal);
        Assert.Contains("Restore the complete compiled plan and sidecar", status, StringComparison.Ordinal);
        Assert.False(programs.IsBusy);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Stale_or_ambiguous_path_does_not_retarget_a_debug_edit(bool ambiguous)
    {
        var step = Leaf();
        var openTap = new FakeOpenTapSession();
        if (ambiguous) openTap.Tree.Add(step.Node);
        openTap.Tree.Add(new OpenTapStepNode { Id = "replacement", Name = step.Name, Path = step.Path });
        string? status = null;
        var overlay = new StationOverridesViewModel(openTap, openTap, new AppSettings(), null,
            text => status = text, isEngineerDebugMode: () => true, getSelectedStep: () => step)
        {
            DebugSlotName = "DMM",
            DebugResource = "MOCK::STALE",
            DebugStepEnabled = false,
        };
        Assert.False(overlay.TryApplyDebugPatchForRunPreparation());
        Assert.Contains("ambiguous", status);
        Assert.Null(openTap.LastStepEnabledPatch);
        Assert.Equal("MOCK::INSTR0", Assert.Single(openTap.Slots).ResourceName);
    }

    [Fact]
    public void Refused_slot_restores_the_session_setting_even_with_an_outdated_view()
    {
        var step = Leaf();
        var openTap = new FakeOpenTapSession { RejectSlotEdit = true };
        openTap.Tree.Add(new OpenTapStepNode { Id = step.Id, Name = step.Name, Path = step.Path, Enabled = false, MeasurementSettings = DebugMeasurementSettings.Acquisition });
        var overlay = new StationOverridesViewModel(openTap, openTap, new AppSettings(), null,
            _ => { }, isEngineerDebugMode: () => true, getSelectedStep: () => step)
        {
            DebugSlotName = "DMM",
            DebugResource = "MOCK::REFUSED",
            DebugStepEnabled = true,
        };
        Assert.False(overlay.TryApplyDebugPatchForRunPreparation());
        Assert.Equal((step.Path, false), openTap.LastStepEnabledPatch);
        Assert.False(openTap.Tree[^1].Enabled);
    }

    [Theory]
    [InlineData(DebugMeasurementSettings.Unknown, false)]
    [InlineData((DebugMeasurementSettings)99, false)]
    [InlineData(DebugMeasurementSettings.None, true)]
    [InlineData(DebugMeasurementSettings.MeanThreshold, true)]
    public void Apply_checks_measurement_support_before_editing_and_never_guesses_from_the_name(
        DebugMeasurementSettings kind, bool supported)
    {
        var session = new FakeOpenTapSession();
        var node = new OpenTapStepNode { Id = "leaf", Name = "Acquire VDC", Path = "Suite/Acquire VDC", MeasurementSettings = kind };
        session.Tree.Add(node);
        var step = new HierarchyStepViewModel(node);
        var overlay = new StationOverridesViewModel(session, session, new AppSettings(), null,
            _ => { }, isEngineerDebugMode: () => true, getSelectedStep: () => step)
        {
            DebugSlotName = "DMM",
            DebugResource = "MOCK::CHOSEN",
            DebugThreshold = 1.5,
        };
        if (kind == DebugMeasurementSettings.MeanThreshold)
        {
            overlay.DebugThreshold = double.NaN;
            Assert.False(overlay.TryApplyDebugPatchForRunPreparation());
            Assert.Null(session.LastStepEnabledPatch);
            overlay.DebugThreshold = 1.5;
        }
        Assert.Equal(supported, overlay.TryApplyDebugPatchForRunPreparation());
        Assert.Equal(supported, session.LastStepEnabledPatch is not null);
        Assert.Equal(supported ? "MOCK::CHOSEN" : "MOCK::INSTR0", Assert.Single(session.Slots).ResourceName);
        Assert.Null(session.LastAcquirePatch);
        if (kind == DebugMeasurementSettings.MeanThreshold) Assert.Equal((node.Path, 1.5), session.LastThresholdPatch);
        else Assert.Null(session.LastThresholdPatch);
    }

    [Fact]
    public void StationOverrides_apply_debug_patch_clamps_knobs()
    {
        var step = Leaf();
        var openTap = new FakeOpenTapSession();
        openTap.Tree.Add(step.Node);
        var overrides = new StationOverridesViewModel(
            openTap,
            openTap,
            new AppSettings { IsEngineerDebugMode = true },
            settingsStore: null,
            setStatus: _ => { },
            isEngineerDebugMode: () => true,
            getSelectedStep: () => step)
        {
            DebugSlotName = "DMM",
            DebugSampleCount = 50_000,
            DebugIntervalMs = 0,
        };

        overrides.ApplyDebugPatch();

        Assert.Equal(4096, overrides.DebugSampleCount);
        Assert.Equal(1, overrides.DebugIntervalMs);
    }

    [Theory]
    [InlineData(null, "MOCK::changed")]
    [InlineData("unknown", "MOCK::changed")]
    [InlineData("DMM-B", " ")]
    public void StationOverrides_debug_patch_rejects_missing_unknown_slot_or_blank_resource_before_mutations(string? slotName, string resource)
    {
        var step = Leaf();
        var openTap = new FakeOpenTapSession();
        openTap.Tree.Add(step.Node);
        openTap.Slots.Clear();
        openTap.Slots.Add(new OpenTapInstrumentSlot { Name = "DMM-A", TypeName = "MockDmmInstrument", RoleHint = "dmm", ResourceName = "MOCK::A" });
        openTap.Slots.Add(new OpenTapInstrumentSlot { Name = "DMM-B", TypeName = "MockDmmInstrument", RoleHint = "dmm", ResourceName = "MOCK::B" });
        string? status = null;
        var overrides = new StationOverridesViewModel(openTap, openTap, new AppSettings(), null,
            setStatus: value => status = value, isEngineerDebugMode: () => true, getSelectedStep: () => step)
        {
            DebugSlotName = slotName,
            DebugResource = resource,
            DebugStepEnabled = !step.Enabled,
            DebugSampleCount = 50_000,
            DebugIntervalMs = 0,
        };
        var enabled = step.Enabled;
        overrides.ApplyDebugPatch();
        Assert.Equal(enabled, step.Enabled);
        Assert.Equal(50_000, overrides.DebugSampleCount);
        Assert.Equal(0, overrides.DebugIntervalMs);
        Assert.Equal("MOCK::A", openTap.Slots[0].ResourceName);
        Assert.Equal("MOCK::B", openTap.Slots[1].ResourceName);
        Assert.Contains("before applying", status);
    }

    [Fact]
    public void StationOverrides_debug_patch_leaves_mapped_serial_and_step_settings_under_station_control()
    {
        var step = Leaf();
        var openTap = new FakeOpenTapSession();
        openTap.Tree.Add(step.Node);
        openTap.Slots.Clear();
        openTap.Slots.Add(new OpenTapInstrumentSlot { Name = "DUT", TypeName = "Serial DUT", RoleHint = "serial", ResourceName = "MOCK::SERIAL", StationSerialSlot = "fixture" });
        string? status = null;
        var overrides = new StationOverridesViewModel(openTap, openTap, new AppSettings(), null,
            setStatus: text => status = text, isEngineerDebugMode: () => true, getSelectedStep: () => step);
        overrides.RefreshStationSlotSummary();
        Assert.Empty(overrides.DebugSlotNames);
        Assert.False(overrides.AllowsTemporaryDebugOverlay);
        Assert.Contains("Station Settings", overrides.TemporaryDebugOverlayHint);

        openTap.Slots.Add(new OpenTapInstrumentSlot { Name = "DMM", TypeName = "MockDmmInstrument", RoleHint = "dmm", ResourceName = "MOCK::A" });
        overrides.DebugSlotName = "DUT";
        overrides.RefreshStationSlotSummary();
        Assert.True(overrides.AllowsTemporaryDebugOverlay);
        Assert.Equal("DMM", Assert.Single(overrides.DebugSlotNames));
        Assert.Null(overrides.DebugSlotName);
        overrides.DebugSlotName = "dut";
        overrides.DebugResource = "COM147";
        overrides.DebugStepEnabled = false;
        overrides.ApplyDebugPatch();
        Assert.False(overrides.TryApplyDebugPatchForRunPreparation());
        Assert.Contains("Station Settings", status);
        Assert.True(step.Enabled);
        Assert.Equal("MOCK::SERIAL", openTap.Slots[0].ResourceName);
        overrides.DebugSlotName = "DMM";
        overrides.DebugResource = "MOCK::B";
        Assert.True(overrides.TryApplyDebugPatchForRunPreparation());
        Assert.False(step.Enabled);
        Assert.Equal("MOCK::B", openTap.Slots[1].ResourceName);
    }

    [Fact]
    public void StationOverrides_debug_patch_requires_user_selection_and_changes_only_that_slot()
    {
        var step = Leaf();
        var openTap = new FakeOpenTapSession();
        openTap.Tree.Add(step.Node);
        openTap.Slots.Clear();
        openTap.Slots.Add(new OpenTapInstrumentSlot { Name = "DMM-A", TypeName = "MockDmmInstrument", RoleHint = "dmm", ResourceName = "MOCK::A" });
        openTap.Slots.Add(new OpenTapInstrumentSlot { Name = "DMM-B", TypeName = "MockDmmInstrument", RoleHint = "dmm", ResourceName = "MOCK::B" });
        var overrides = new StationOverridesViewModel(openTap, openTap, new AppSettings(), null,
            setStatus: _ => { }, isEngineerDebugMode: () => true, getSelectedStep: () => step);
        overrides.RefreshStationSlotSummary();
        Assert.Equal(new[] { "DMM-A", "DMM-B" }, overrides.DebugSlotNames);
        Assert.Null(overrides.DebugSlotName);
        overrides.DebugSlotName = "DMM-B";
        overrides.RefreshStationSlotSummary();
        Assert.Equal("DMM-B", overrides.DebugSlotName);
        overrides.DebugResource = "MOCK::selected";
        overrides.DebugStepEnabled = false;
        overrides.ApplyDebugPatch();
        Assert.False(step.Enabled);
        Assert.Equal("MOCK::A", openTap.Slots[0].ResourceName);
        Assert.Equal("MOCK::selected", openTap.Slots[1].ResourceName);
    }

    [Fact]
    public void StationOverrides_profile_requires_selected_plan_and_explicit_slot_names()
    {
        var openTap = new FakeOpenTapSession();
        var settings = new AppSettings
        {
            PlanSlotOverrides =
            [
                new() { PlanId = "fixture", SlotName = "DMM-B", RoleHint = "dmm", Resource = "MOCK::explicit" },
                new() { PlanId = "fixture", RoleHint = "dmm", Resource = "MOCK::role-only" },
                new() { PlanId = "fixture", SlotName = "DMM-A", Resource = " " },
            ],
        };
        ProgramItemViewModel? selected = null;
        var overrides = new StationOverridesViewModel(openTap, openTap, settings, null, _ => { },
            getSelectedProgram: () => selected);
        Assert.Empty(overrides.BuildStationProfile().SlotToResource);
        selected = new ProgramItemViewModel { Id = " ", DisplayName = "Blank", Path = "fixture.TapPlan" };
        Assert.Empty(overrides.BuildStationProfile().SlotToResource);
        selected = new ProgramItemViewModel { Id = "other", DisplayName = "Other", Path = "fixture.TapPlan" };
        Assert.Empty(overrides.BuildStationProfile().SlotToResource);
        selected = new ProgramItemViewModel { Id = "fixture", DisplayName = "Fixture", Path = "fixture.TapPlan" };
        var entry = Assert.Single(overrides.BuildStationProfile().SlotToResource);
        Assert.Equal("DMM-B", entry.Key);
        Assert.Equal("MOCK::explicit", entry.Value);
        settings.PlanSlotOverrides.Add(new() { PlanId = "fixture", SlotName = "DMM-A", RoleHint = "dmm", Resource = "MOCK::independent" });
        var resources = overrides.BuildStationProfile().SlotToResource;
        Assert.Equal(2, resources.Count);
        Assert.Equal("MOCK::independent", resources["DMM-A"]);
        Assert.Equal("MOCK::explicit", resources["DMM-B"]);
        settings.PlanSlotOverrides.Clear();
        Assert.Empty(overrides.BuildStationProfile().SlotToResource);
    }

    [Fact]
    public void Live_apply_sample_publishes_plot_and_reset_clears_it()
    {
        var live = new LivePresentationViewModel();
        var step = Leaf();
        var frames = 0;
        live.PlotDataChanged += (_, _) => frames++;

        var plotted = live.ApplySample(
            new MeasurementSampleEvent("VDC", 0, 1.23, DateTimeOffset.UtcNow),
            step.Path,
            fallbackStepPath: null,
            selectedStep: step);

        Assert.True(plotted);
        Assert.True(live.HasPlotData);
        Assert.True(live.HasChartData);
        Assert.True(live.OfferOpenChart);
        Assert.Equal(1, live.PlotYsLength);
        Assert.True(frames >= 1);

        live.ResetForRun();

        Assert.False(live.HasPlotData);
        Assert.False(live.HasChartData);
        Assert.False(live.OfferOpenChart);
        Assert.Empty(live.AvailableSeries);
        Assert.Null(live.SelectedSeries);
        Assert.Empty(live.FocusTrendTip);
        Assert.Equal(0, live.PlotYsLength);
    }

    [Fact]
    public void Selecting_a_group_exposes_its_descendant_captures()
    {
        var live = new LivePresentationViewModel();
        var group = new HierarchyStepViewModel(new OpenTapStepNode
        {
            Id = "group",
            Name = "Group",
            Path = "Fixture/Group",
            Children = [new() { Id = "scope", Name = "Scope", Path = "Fixture/Group/Scope" }],
        });
        var waveform = new MeasurementSampleEvent("VDC", 0, 1.23, DateTimeOffset.UtcNow) { SampleIndex = 0 };
        _ = live.ApplySample(waveform, "Fixture/Group/Scope", null, group);
        _ = live.ApplySample(waveform, "Fixture/Group Other/Scope", null, group);
        _ = live.ApplySample(waveform with { SampleIndex = null }, "Fixture/Group/Scope", null, group);

        var trace = Assert.Single(live.AvailableSeries);
        Assert.True(trace.Key.IsCapture);
        Assert.Equal("Fixture/Group/Scope", trace.Key.StepPath);
        Assert.True(live.HasChartData);
    }

    [Fact]
    public void StepTree_rebuild_exposes_rows_and_search_narrows_them()
    {
        var tree = new StepTreeViewModel(() => [SampleTree()]);
        tree.RebuildFromHost();

        Assert.NotEmpty(tree.Hierarchy);
        Assert.Equal(2, tree.StepRows.Count);

        tree.StepSearchText = "Acquire";
        _ = Assert.Single(tree.StepRows);
        Assert.Equal("Acquire VDC", tree.StepRows[0].Name);

        tree.StepSearchText = string.Empty;
        Assert.Equal(2, tree.SuitePendingCount);
    }

    [Fact]
    public void JumpToCurrent_clears_search_when_the_waiting_row_is_hidden()
    {
        var tree = new StepTreeViewModel(
            () => [SampleTree()],
            getCurrentStepPath: () => "Suite/Acquire VDC");
        tree.RebuildFromHost();
        tree.StepSearchText = "Identity";
        Assert.DoesNotContain(tree.StepRows, r => r.Name == "Acquire VDC");

        tree.JumpToCurrent(changeScope: true);

        Assert.Equal(string.Empty, tree.StepSearchText);
        Assert.Equal("Acquire VDC", tree.SelectedStep?.Name);
        Assert.Contains(tree.StepRows, r => r.Name == "Acquire VDC");
    }

    [Fact]
    public void Overview_suite_chips_filter_the_whole_plan()
    {
        var tree = new StepTreeViewModel(() => [HierarchicalStatusTree()]);
        tree.RebuildFromHost();

        Assert.Equal(1, tree.SuitePassedCount);
        Assert.Equal(1, tree.SuiteFailedCount);
        Assert.Equal(1, tree.SuitePendingCount);

        var identity = tree.Stages.First(s => s.DisplayName == "Identity");
        tree.SelectedStage = identity;
        Assert.NotNull(identity.Step);
        _ = tree.SetStepFilterCommand.Execute(StepStatusFilter.Pending).Subscribe();
        Assert.Empty(tree.StepRows);
        Assert.Equal(1, tree.SuitePendingCount);

        _ = tree.SetSuiteFilterCommand.Execute(StepStatusFilter.Pending).Subscribe();
        Assert.True(tree.SelectedStage?.Step is null);
        Assert.True(tree.IsFilterPending);
        Assert.True(tree.IsStatusFilterActive);
        Assert.Equal("Showing pending", tree.StatusFilterBannerText);
        Assert.Equal(tree.SuitePendingCount, tree.StepRows.Count);
        Assert.Equal("Acquire 5V", tree.StepRows[0].Name);

        _ = tree.SetSuiteFilterCommand.Execute(StepStatusFilter.Pass).Subscribe();
        Assert.True(tree.IsFilterPass);
        Assert.False(tree.IsFilterAll);
        Assert.Equal(tree.SuitePassedCount, tree.StepRows.Count);
        Assert.Equal("Read ID", tree.StepRows[0].Name);
        Assert.DoesNotContain(tree.StepRows, r => r.Name == "Acquire 5V");
        Assert.DoesNotContain(tree.StepRows, r => r.Name == "Acquire 12V");

        _ = tree.SetSuiteFilterCommand.Execute(StepStatusFilter.Fail).Subscribe();
        Assert.True(tree.IsFilterFail);
        Assert.Equal(tree.SuiteFailedCount, tree.StepRows.Count);
        Assert.Equal("Acquire 12V", tree.StepRows[0].Name);
        Assert.True(tree.IsStatusFilterActive);
        Assert.Equal("Showing fails", tree.StatusFilterBannerText);

        _ = tree.SetSuiteFilterCommand.Execute(StepStatusFilter.Fail).Subscribe();
        Assert.True(tree.IsFilterAll);
        Assert.False(tree.IsStatusFilterActive);
        Assert.Equal(string.Empty, tree.StatusFilterBannerText);

        _ = tree.SetSuiteFilterCommand.Execute(StepStatusFilter.Pass).Subscribe();
        Assert.Equal("Showing passed", tree.StatusFilterBannerText);
        _ = tree.ClearStatusFilterCommand.Execute().Subscribe();
        Assert.True(tree.IsFilterAll);
        Assert.Equal(string.Empty, tree.StatusFilterBannerText);
    }

    [Fact]
    public void FilterFail_after_entire_fail_filter_does_not_toggle_off()
    {
        var tree = new StepTreeViewModel(() => [HierarchicalStatusTree()]);
        tree.RebuildFromHost();
        _ = tree.SetSuiteFilterCommand.Execute(StepStatusFilter.Fail).Subscribe();
        Assert.True(tree.IsFilterFail);

        _ = tree.FilterFailCommand.Execute().Subscribe();

        Assert.True(tree.IsFilterFail);
        Assert.Equal("Showing fails", tree.StatusFilterBannerText);
    }

    [Fact]
    public void ClearScope_returns_to_entire_program()
    {
        var tree = new StepTreeViewModel(() => [HierarchicalStatusTree()]);
        tree.RebuildFromHost();
        Assert.Empty(tree.ScopeAncestors);
        Assert.Equal("Entire program", tree.CurrentScopeName);

        var identity = tree.Stages.First(s => s.DisplayName == "Identity");
        tree.SelectedStage = identity;
        Assert.Equal("Identity", tree.CurrentScopeName);
        Assert.Contains(tree.ScopeAncestors, link => link.Step is null && link.Label == "Entire program");

        _ = tree.ClearScopeCommand.Execute().Subscribe();
        Assert.True(tree.SelectedStage?.Step is null);
        Assert.Empty(tree.ScopeAncestors);
        Assert.Equal("Entire program", tree.CurrentScopeName);
    }

    [Fact]
    public void StepTree_drills_past_third_group_and_preserves_leaf_on_return()
    {
        const string path = "Fixture/Stage/Suite/Capture/Result group";
        var scope = new OpenTapStepNode
        {
            Id = "Result group",
            Name = "Result group",
            Path = path,
            IsStage = true,
            Children =
            [
                new() { Id = "low", Name = "Low", Path = $"{path}/Low" },
                new() { Id = "high", Name = "High", Path = $"{path}/High" },
            ],
        };
        foreach (var parent in new[] { "Fixture/Stage/Suite/Capture", "Fixture/Stage/Suite", "Fixture/Stage", "Fixture" })
        {
            var name = parent.Split('/')[^1];
            scope = new OpenTapStepNode { Id = name, Name = name, Path = parent, IsStage = true, Children = [scope] };
        }
        var tree = new StepTreeViewModel(() => [scope]);
        tree.RebuildFromHost();
        var group = tree.StepListItems.Single(row => row.Step?.Id == "Result group");
        Assert.Equal(4, group.Depth);
        tree.OpenScope(group.Step);
        Assert.Equal("Result group", tree.CurrentScopeName);
        Assert.Equal(["low", "high"], tree.StepRows.Select(step => step.Id));
        Assert.True(tree.StepListItems[0].IsCurrentScope);
        tree.SelectedStepListItem = tree.StepListItems.Single(row => row.Step?.Id == "high");
        tree.OpenScope(tree.ScopeAncestors[^1].Step);
        Assert.Equal("Capture", tree.CurrentScopeName);
        Assert.DoesNotContain(tree.StepListItems, row => row.IsCurrentScope);
        Assert.True(tree.ShowGroupSelector);
        Assert.Equal("high", tree.SelectedStep?.Id);
        _ = tree.SelectCurrentGroupCommand.Execute().Subscribe();
        Assert.True(tree.CurrentGroupSelected);
        Assert.True(tree.IsSelectedStepVisible());
        tree.SelectedStepListItem = tree.StepListItems.Single(row => row.Step?.Id == "high");
        tree.OpenScope(tree.ScopeAncestors[0].Step);
        Assert.Equal("Entire program", tree.CurrentScopeName);
        Assert.Equal("high", tree.SelectedStep?.Id);
    }

    [Fact]
    public void Overview_changes_between_child_only_and_mixed_groups_without_empty_rows()
    {
        OpenTapStepNode Group(string name, string path, params OpenTapStepNode[] children)
        {
            return new() { Id = name, Name = name, Path = path, IsStage = true, Children = [.. children] };
        }

        OpenTapStepNode Test(string name, string path)
        {
            return new() { Id = name, Name = name, Path = path };
        }
        var tree = new StepTreeViewModel(() =>
        [
            Group("Fixture", "Fixture",
                Group("Supplies", "Fixture/Supplies",
                    Group("Low Power", "Fixture/Supplies/Low Power",
                        Test("Measure bias", "Fixture/Supplies/Low Power/Measure bias"))),
                Group("Outputs", "Fixture/Outputs",
                    Test("Confirm signal", "Fixture/Outputs/Confirm signal"),
                    Group("Differential", "Fixture/Outputs/Differential",
                        Test("Capture waveform", "Fixture/Outputs/Differential/Capture waveform")))),
        ]);
        tree.RebuildFromHost();

        tree.SelectedStage = tree.Stages.Single(stage => stage.DisplayName == "Supplies");
        Assert.Equal("Supplies", tree.CurrentScopeName);
        Assert.Equal("Low Power", tree.StepListItems[0].DisplayName);
        Assert.True(tree.ShowGroupSelector);
        var outputs = tree.Stages.Single(stage => stage.DisplayName == "Outputs");
        tree.SelectedStage = outputs;
        Assert.True(tree.StepListItems[0].IsCurrentScope);
        Assert.Equal("Confirm signal", tree.StepListItems[1].DisplayName);
        Assert.Contains(tree.StepListItems, row => row.IsHeader && row.DisplayName == "Differential");

        tree.StepSearchText = "Capture waveform";
        Assert.Same(outputs, tree.SelectedStage);
        Assert.Equal("Outputs", tree.CurrentScopeName);
        Assert.DoesNotContain(tree.StepListItems, row => row.IsCurrentScope);
        Assert.Equal("Differential", tree.StepListItems[0].DisplayName);
        Assert.True(tree.ShowGroupSelector);
    }

    [Fact]
    public void StepTree_next_fail_selects_failed_leaf_and_opens_detail()
    {
        var opened = 0;
        var tree = new StepTreeViewModel(() => [SampleTree()], openSelectedDetail: () => opened++);
        tree.RebuildFromHost();

        var failing = tree.StepRows.First(r => r.Name == "Acquire VDC");
        failing.StatusText = "Fail";
        failing.Verdict = "Fail";

        _ = tree.NextFailCommand.Execute().Subscribe();

        Assert.Same(failing, tree.SelectedStep);
        Assert.Equal(1, opened);
    }

    [Fact]
    public void NextFail_reveals_a_fail_hidden_by_stage_scope_and_search()
    {
        var opened = 0;
        var scrolled = 0;
        var tree = new StepTreeViewModel(
            () => [HierarchicalStatusTree()],
            openSelectedDetail: () => opened++);
        tree.RebuildFromHost();
        tree.RequestScrollToSelectedStep += (_, _) => scrolled++;

        var identity = tree.Stages.First(s => s.DisplayName == "Identity");
        tree.SelectedStage = identity;
        tree.StepSearchText = "Read";
        Assert.DoesNotContain(tree.StepRows, r => r.Name == "Acquire 12V");

        _ = tree.NextFailCommand.Execute().Subscribe();

        Assert.Equal("Acquire 12V", tree.SelectedStep?.Name);
        Assert.Equal("Voltage Sweep", tree.SelectedStage?.DisplayName);
        Assert.Same(tree.SelectedStep, tree.SelectedStepListItem?.Step);
        Assert.Equal(string.Empty, tree.StepSearchText);
        Assert.Contains(tree.StepRows, r => r.Name == "Acquire 12V");
        Assert.Equal(1, opened);
        Assert.True(scrolled >= 1);
    }

    [Fact]
    public void MaybeAutoFocusFail_reveals_and_scrolls_the_first_fail()
    {
        var scrolled = 0;
        var tree = new StepTreeViewModel(() => [HierarchicalStatusTree()]);
        tree.RebuildFromHost();
        tree.RequestScrollToSelectedStep += (_, _) => scrolled++;
        var identity = tree.Stages.First(s => s.DisplayName == "Identity");
        tree.SelectedStage = identity;
        tree.StepSearchText = "Read";
        Assert.DoesNotContain(tree.StepRows, r => r.Name == "Acquire 12V");

        tree.MaybeAutoFocusFail();

        Assert.Equal("Acquire 12V", tree.SelectedStep?.Name);
        Assert.Equal("Voltage Sweep", tree.SelectedStage?.DisplayName);
        Assert.Same(tree.SelectedStep, tree.SelectedStepListItem?.Step);
        Assert.Equal(string.Empty, tree.StepSearchText);
        Assert.Contains(tree.StepRows, r => r.Name == "Acquire 12V");
        Assert.True(scrolled >= 1);
    }

    [Fact]
    public void NextFail_and_PrevFail_clear_a_hiding_status_filter()
    {
        var opened = 0;
        var scrolled = 0;
        var tree = new StepTreeViewModel(
            () => [HierarchicalStatusTree()],
            openSelectedDetail: () => opened++);
        tree.RebuildFromHost();
        tree.RequestScrollToSelectedStep += (_, _) => scrolled++;
        tree.StepStatusFilter = StepStatusFilter.Pass;
        Assert.DoesNotContain(tree.StepRows, r => r.Name == "Acquire 12V");

        _ = tree.NextFailCommand.Execute().Subscribe();

        Assert.Equal("Acquire 12V", tree.SelectedStep?.Name);
        Assert.Same(tree.SelectedStep, tree.SelectedStepListItem?.Step);
        Assert.True(tree.IsFilterAll);
        Assert.Contains(tree.StepRows, r => r.Name == "Acquire 12V");
        Assert.Equal(1, opened);
        Assert.True(scrolled >= 1);

        tree.StepStatusFilter = StepStatusFilter.Pass;
        Assert.DoesNotContain(tree.StepRows, r => r.Name == "Acquire 12V");
        scrolled = 0;
        _ = tree.PrevFailCommand.Execute().Subscribe();

        Assert.Equal("Acquire 12V", tree.SelectedStep?.Name);
        Assert.Same(tree.SelectedStep, tree.SelectedStepListItem?.Step);
        Assert.True(tree.IsFilterAll);
        Assert.Contains(tree.StepRows, r => r.Name == "Acquire 12V");
        Assert.Equal(2, opened);
        Assert.True(scrolled >= 1);
    }

    [Fact]
    public void Hidden_selection_clears_the_stale_list_highlight()
    {
        var tree = new StepTreeViewModel(() => [SampleTree()]);
        tree.RebuildFromHost();
        var leaf = tree.StepRows[0];
        tree.SelectedStep = leaf;
        Assert.NotNull(tree.SelectedStepListItem);

        tree.StepSearchText = "zzz-no-match";

        Assert.Same(leaf, tree.SelectedStep);
        Assert.Null(tree.SelectedStepListItem);
        Assert.False(tree.IsSelectedStepVisible());
    }

    [Fact]
    public void Fail_filter_after_auto_focus_still_scrolls_the_selected_fail()
    {
        var scrolled = 0;
        var tree = new StepTreeViewModel(() => [HierarchicalStatusTree()]);
        tree.RebuildFromHost();
        tree.RequestScrollToSelectedStep += (_, _) => scrolled++;
        tree.StepStatusFilter = StepStatusFilter.Pass;
        tree.MaybeAutoFocusFail();
        Assert.True(tree.IsFilterAll);
        Assert.Equal("Acquire 12V", tree.SelectedStep?.Name);

        scrolled = 0;
        tree.StepStatusFilter = StepStatusFilter.Fail;
        tree.MaybeAutoFocusFail();

        Assert.True(tree.IsFilterFail);
        Assert.Equal("Acquire 12V", tree.SelectedStep?.Name);
        Assert.Same(tree.SelectedStep, tree.SelectedStepListItem?.Step);
        Assert.Contains(tree.StepRows, r => r.Name == "Acquire 12V");
        Assert.True(scrolled >= 1);
    }

    [Fact]
    public void ApplyStepResults_does_not_steal_stage_or_selection()
    {
        var scrolled = 0;
        var tree = new StepTreeViewModel(() => [HierarchicalStatusTree()]);
        tree.RebuildFromHost();
        tree.RequestScrollToSelectedStep += (_, _) => scrolled++;
        var identity = tree.Stages.First(s => s.DisplayName == "Identity");
        tree.SelectedStage = identity;
        var identityLeaf = tree.StepRows[0];
        tree.SelectedStep = identityLeaf;

        tree.ApplyStepResults([]);

        Assert.Equal("Identity", tree.SelectedStage?.DisplayName);
        Assert.Same(identityLeaf, tree.SelectedStep);
        Assert.Equal(0, scrolled);
    }

    [Fact]
    public void Reveal_clears_search_before_dropping_a_fail_filter()
    {
        var tree = new StepTreeViewModel(() => [HierarchicalStatusTree()]);
        tree.RebuildFromHost();
        tree.StepStatusFilter = StepStatusFilter.Fail;
        tree.StepSearchText = "zzz-no-match";
        Assert.DoesNotContain(tree.StepRows, r => r.Name == "Acquire 12V");

        tree.MaybeAutoFocusFail();

        Assert.True(tree.IsFilterFail);
        Assert.Equal(string.Empty, tree.StepSearchText);
        Assert.Equal("Acquire 12V", tree.SelectedStep?.Name);
        Assert.Contains(tree.StepRows, r => r.Name == "Acquire 12V");
        Assert.Same(tree.SelectedStep, tree.SelectedStepListItem?.Step);
    }

    [Fact]
    public async Task RunExecution_refuses_to_start_without_a_confirmed_session()
    {
        var openTap = new FakeOpenTapSession();
        var host = new StubRunBoardHost();
        var run = BuildRunExecution(openTap, host, new OperatorSession());

        await run.RunCommand.ExecuteAsync();

        Assert.Equal(0, openTap.RunCount);
        Assert.Contains("Confirm DUT", host.Status, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task RunExecution_persists_a_record_once_the_session_is_confirmed()
    {
        var openTap = new FakeOpenTapSession();
        var store = new FakeRunStore();
        var session = new OperatorSession();
        session.ConfirmDut("SN-CHILD-RUN");
        session.OperatorName = "Tech";
        var host = new StubRunBoardHost();
        var run = BuildRunExecution(openTap, host, session, store);

        await run.RunCommand.ExecuteAsync();

        Assert.Equal(1, openTap.RunCount);
        Assert.False(string.IsNullOrWhiteSpace(host.LastRunId));
        var saved = await store.LoadAsync(host.LastRunId!);
        Assert.Equal("SN-CHILD-RUN", saved!.DutSerial);
    }

    [Fact]
    public void SessionPanel_health_program_allows_confirm_without_serial()
    {
        var session = new OperatorSession();
        var panel = new OperatorSessionPanelViewModel(
            session,
            new AppSettings(),
            _ => { },
            () => HealthProgram());

        panel.RefreshRequirementFlags();
        Assert.False(panel.RequireSerial);
        Assert.Equal("DUT serial", panel.DutSerialPlaceholder);
        panel.DutSerialInput = string.Empty;
        _ = panel.ConfirmSessionCommand.Execute().Subscribe();

        Assert.True(session.CanRun);
        Assert.False(panel.SessionBlocked);
        Assert.Equal(string.Empty, session.DutSerial);
    }

    [Fact]
    public async Task RunExecution_persists_station_health_after_empty_serial_confirm()
    {
        var openTap = new FakeOpenTapSession { SummarySamples = HealthCalSamples() };
        var healthStore = new FakeStationHealthStore();
        var session = new OperatorSession();
        session.ApplyProgramRequirements(HealthRequirements);
        session.ConfirmDut(string.Empty);
        Assert.True(session.CanRun);

        var host = new StubRunBoardHost();
        var run = BuildRunExecution(
            openTap,
            host,
            session,
            program: HealthProgram(),
            stationHealthStore: healthStore);

        await run.RunCommand.ExecuteAsync();

        Assert.Equal(1, openTap.RunCount);
        Assert.Empty(healthStore.Written);
        var record = Assert.Single(healthStore.Training.Written);
        Assert.Equal("station-health", record.ProgramId);
        Assert.Equal(StationHealthVerdicts.Pass, record.Verdict);
        Assert.Contains(record.Metrics, m => m.Name == StationHealthRecorder.OffsetMetric);
        Assert.Contains(record.Metrics, m => m.Name == StationHealthRecorder.AgeMetric);
    }

    [Fact]
    public async Task RunExecution_skips_station_health_persist_without_cal_scalars()
    {
        var openTap = new FakeOpenTapSession
        {
            SummarySamples =
            [
                new StoredSample
                {
                    Channel = "VDC",
                    MetricKey = "VDC",
                    Value = 1.25,
                    Timestamp = DateTimeOffset.UnixEpoch,
                },
            ],
        };
        var healthStore = new FakeStationHealthStore();
        var session = new OperatorSession();
        session.ApplyProgramRequirements(HealthRequirements);
        session.ConfirmDut(string.Empty);

        var host = new StubRunBoardHost();
        var run = BuildRunExecution(
            openTap,
            host,
            session,
            program: HealthProgram(),
            stationHealthStore: healthStore);

        await run.RunCommand.ExecuteAsync();

        Assert.Equal(1, openTap.RunCount);
        Assert.Empty(healthStore.Written);
        Assert.Empty(healthStore.Training.Written);
    }

    [Fact]
    public async Task RunExecution_blocks_stale_station_health_when_sidecar_blocks()
    {
        var openTap = new FakeOpenTapSession();
        var healthStore = new FakeStationHealthStore();
        var settings = new AppSettings();
        var clock = new FakeClock(new DateTimeOffset(2026, 9, 10, 12, 0, 0, TimeSpan.Zero));
        var session = ConfirmedSession();
        var host = new StubRunBoardHost();
        var run = BuildRunExecution(
            openTap,
            host,
            session,
            program: GatedDutProgram(StationHealthGates.Block),
            stationHealthStore: healthStore,
            stationHealthGate: new StationHealthGate(healthStore, settings),
            clock: clock,
            settings: settings);

        await run.RunCommand.ExecuteAsync();

        Assert.Equal(0, openTap.RunCount);
        Assert.Equal(RunBannerSeverity.Error, host.BannerSeverity);
        Assert.Contains("missing", host.BannerMessage, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task RunExecution_warns_and_runs_when_sidecar_warns()
    {
        var openTap = new FakeOpenTapSession();
        var healthStore = new FakeStationHealthStore();
        var settings = new AppSettings();
        var clock = new FakeClock(new DateTimeOffset(2026, 9, 10, 12, 0, 0, TimeSpan.Zero));
        var host = new StubRunBoardHost();
        var run = BuildRunExecution(
            openTap,
            host,
            ConfirmedSession(),
            program: GatedDutProgram(StationHealthGates.Warn),
            stationHealthStore: healthStore,
            stationHealthGate: new StationHealthGate(healthStore, settings),
            clock: clock,
            settings: settings);

        await run.RunCommand.ExecuteAsync();

        Assert.Equal(1, openTap.RunCount);
        Assert.Contains(
            host.Banners,
            b => b.Severity == RunBannerSeverity.Warning
                 && b.Message.Contains("missing", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task RunExecution_override_off_ignores_sidecar_block()
    {
        var openTap = new FakeOpenTapSession();
        var healthStore = new FakeStationHealthStore();
        var settings = new AppSettings { StationHealthGateOverride = StationHealthGateOverrides.Off };
        var host = new StubRunBoardHost();
        var run = BuildRunExecution(
            openTap,
            host,
            ConfirmedSession(),
            program: GatedDutProgram(StationHealthGates.Block),
            stationHealthStore: healthStore,
            stationHealthGate: new StationHealthGate(healthStore, settings),
            clock: new FakeClock(new DateTimeOffset(2026, 9, 10, 12, 0, 0, TimeSpan.Zero)),
            settings: settings);

        await run.RunCommand.ExecuteAsync();

        Assert.Equal(1, openTap.RunCount);
        Assert.DoesNotContain(
            host.Banners,
            b => b.Severity == RunBannerSeverity.Error
                 && b.Message.Contains("health", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task RunExecution_health_program_is_not_gated()
    {
        var openTap = new FakeOpenTapSession { SummarySamples = HealthCalSamples() };
        var healthStore = new FakeStationHealthStore();
        var settings = new AppSettings();
        var host = new StubRunBoardHost();
        var run = BuildRunExecution(
            openTap,
            host,
            ConfirmedSession(),
            program: new ProgramItemViewModel
            {
                Id = "station-health",
                DisplayName = StationHealthDemoProgramFactory.DisplayName,
                Path = StationHealthDemoProgramFactory.EmbeddedName,
                DutFamily = "demo",
                LoadKind = ProgramLoadKind.FactoryStationHealthDemo,
                Requirements = HealthRequirements,
                ProgramKind = ProgramKinds.StationHealth,
                RequireStationHealth = true,
                StationHealthGate = StationHealthGates.Block,
            },
            stationHealthStore: healthStore,
            stationHealthGate: new StationHealthGate(healthStore, settings),
            clock: new FakeClock(new DateTimeOffset(2026, 9, 10, 12, 0, 0, TimeSpan.Zero)),
            settings: settings);

        await run.RunCommand.ExecuteAsync();

        Assert.Equal(1, openTap.RunCount);
        Assert.False(string.Equals(host.BannerSeverity.ToString(), "Error", StringComparison.Ordinal)
                     && host.BannerMessage.Contains("health", StringComparison.OrdinalIgnoreCase));
    }

    [Theory]
    [InlineData(StationHealthGates.Block)]
    [InlineData(StationHealthGates.Warn)]
    public async Task Expired_health_requires_a_new_approval_for_each_run_and_rechecks_before_dispatch(string policy)
    {
        var tap = new FakeOpenTapSession(preloadSample: false);
        var health = new FakeStationHealthStore();
        var settings = new AppSettings { UseMockVisa = false };
        var clock = new FakeClock(new DateTimeOffset(2026, 9, 10, 12, 0, 0, TimeSpan.Zero));
        var source = new StationHealthRecord
        {
            MeasuredAt = clock.UtcNow.AddDays(-2),
            ProgramId = "health",
            RunId = "expired",
            Source = StationHealthSources.Recalled,
            ExpiresAt = clock.UtcNow.AddHours(-1),
        };
        await health.WriteAsync(source);
        var host = new StubRunBoardHost();
        using var store = new FakeRunStore();
        var run = BuildRunExecution(tap, host, ConfirmedSession(), store, GatedDutProgram(policy), health,
            new StationHealthGate(health, settings), clock, settings);
        await run.RunCommand.ExecuteAsync();
        Assert.Equal(0, tap.RunCount);
        run.RequestHealthApproval = (_, _) => Task.FromResult<StationHealthApproval?>(null);
        await run.RunCommand.ExecuteAsync();
        Assert.Equal(0, tap.RunCount);
        run.RequestHealthApproval = (evidence, identity) =>
        {
            Assert.Equal("expired", evidence.RunId);
            return Task.FromResult<StationHealthApproval?>(new(identity!, "QA-128"));
        };
        await run.RunCommand.ExecuteAsync();
        Assert.Equal(1, tap.RunCount);
        var saved = await store.LoadAsync(host.LastRunId!);
        Assert.Equal("Tech", saved!.StationHealth!.ApprovedBy);
        Assert.Equal(clock.UtcNow, saved.StationHealth.ApprovedAt);
        Assert.Equal("QA-128", saved.StationHealth.Reason);
        Assert.True(saved.StationHealth.VariancePending);
        Assert.Equal(clock.UtcNow.AddDays(-2), source.MeasuredAt);
        run.RequestHealthApproval = (_, _) => Task.FromResult<StationHealthApproval?>(null);
        await run.RunCommand.ExecuteAsync();
        Assert.Equal(1, tap.RunCount);
        run.RequestHealthApproval = (_, _) =>
        {
            source.Verdict = StationHealthVerdicts.Fail;
            return Task.FromResult<StationHealthApproval?>(new("Tech", "old check"));
        };
        await run.RunCommand.ExecuteAsync();
        Assert.Equal(1, tap.RunCount);
        Assert.Contains("changed", host.BannerMessage, StringComparison.Ordinal);

        source.Verdict = StationHealthVerdicts.Pass;
        run.RequestHealthApproval = (_, _) => Task.FromResult<StationHealthApproval?>(new("Tech", "QA-129"));
        store.AfterProvisionalSave = () => source.Verdict = StationHealthVerdicts.Fail;
        await run.RunCommand.ExecuteAsync();
        Assert.Equal(1, tap.RunCount);
        var interrupted = await store.LoadAsync(host.LastRunId!);
        Assert.Equal(RunResult.Error, interrupted!.Result);
        Assert.Contains("changed", interrupted.ErrorMessage, StringComparison.Ordinal);
    }

    private static OperatorSession ConfirmedSession()
    {
        var session = new OperatorSession();
        session.ConfirmDut("SN-GATE");
        session.OperatorName = "Tech";
        return session;
    }

    private static ProgramItemViewModel GatedDutProgram(string gate) => new()
    {
        Id = "dut-gated",
        DisplayName = "DUT gated",
        Path = SampleProgramFactory.EmbeddedName,
        DutFamily = "generic",
        LoadKind = ProgramLoadKind.FactorySample,
        Requirements = ProgramRequirements.Sample,
        RequireStationHealth = true,
        StationHealthGate = gate,
        StationHealthMaxAgeHours = 24,
    };

    private static ProgramRequirements HealthRequirements { get; } = new()
    {
        RequireSerial = false,
        RequireOperator = false,
    };

    private static ProgramItemViewModel HealthProgram() => new()
    {
        Id = "station-health",
        DisplayName = StationHealthDemoProgramFactory.DisplayName,
        Path = StationHealthDemoProgramFactory.EmbeddedName,
        DutFamily = "demo",
        LoadKind = ProgramLoadKind.FactoryStationHealthDemo,
        Requirements = HealthRequirements,
        ProgramKind = ProgramKinds.StationHealth,
    };

    private static List<StoredSample> HealthCalSamples() =>
    [
        new()
        {
            CalibrationScalar = StationHealthRecorder.OffsetMetric,
            MetricKey = StationHealthRecorder.OffsetMetric,
            Value = 0.002,
            Unit = "V",
            LimitLow = -0.01,
            LimitHigh = 0.01,
            ResultSource = SampleResultSources.Measured,
            Timestamp = DateTimeOffset.UnixEpoch,
        },
        new()
        {
            CalibrationScalar = StationHealthRecorder.AgeMetric,
            MetricKey = StationHealthRecorder.AgeMetric,
            Value = 1.5,
            Unit = "h",
            LimitHigh = 24,
            ResultSource = SampleResultSources.Measured,
            Timestamp = DateTimeOffset.UnixEpoch,
        },
    ];

    private static RunExecutionViewModel BuildRunExecution(
        FakeOpenTapSession openTap,
        IRunBoardHost host,
        OperatorSession session,
        FakeRunStore? store = null,
        ProgramItemViewModel? program = null,
        IStationHealthStore? stationHealthStore = null,
        IStationHealthGate? stationHealthGate = null,
        IClock? clock = null,
        AppSettings? settings = null)
    {
        settings ??= new AppSettings();
        var programs = new ProgramSelectionViewModel(_ => { });
        programs.Programs.Add(program ?? new ProgramItemViewModel
        {
            Id = "sample",
            DisplayName = "Sample Hardware Suite",
            Path = SampleProgramFactory.EmbeddedName,
            DutFamily = "generic",
            LoadKind = ProgramLoadKind.FactorySample,
            Requirements = ProgramRequirements.Sample,
        });
        programs.SelectedProgram = programs.Programs[0];

        return new RunExecutionViewModel(
            host,
            openTap,
            openTap,
            openTap,
            session,
            new FakeRunControl(),
            new FakeReportService(),
            store ?? new FakeRunStore(),
            settings,
            dutHistory: null,
            BuildInfo.FromAssembly(typeof(RunExecutionViewModel).Assembly),
            new NoopProgress(),
            programs,
            new OperatorSessionPanelViewModel(session, settings, _ => { }),
            new StationOverridesViewModel(openTap, openTap, settings, settingsStore: null, setStatus: _ => { }),
            new StepTreeViewModel(() => openTap.StepTree),
            new StepDetailViewModel(),
            new InteractionHostViewModel(),
            new LivePresentationViewModel(),
            clock: clock,
            stationHealthStore: stationHealthStore,
            stationHealthGate: stationHealthGate);
    }

    private sealed class NoopProgress : IProgress<OpenTapProgress>
    {
        public void Report(OpenTapProgress value)
        {
        }
    }

    /// Minimal coordinator stand-in: records shared state and runs UI work inline.
    private sealed class StubRunBoardHost : IRunBoardHost
    {
        public string Status { get; set; } = string.Empty;
        public bool IsRunning { get; set; }
        public double OverallPercent { get; set; }
        public string? LastRunId { get; set; }
        public string HistoryBanner { get; set; } = string.Empty;
        public string IterationText { get; set; } = string.Empty;
        public bool IsEngineerDebugMode => false;
        public bool HasBanner { get; set; }
        public RunBannerSeverity BannerSeverity { get; set; }
        public string BannerMessage { get; set; } = string.Empty;

        public List<(RunBannerSeverity Severity, string Message)> Banners { get; } = [];

        public void SetBanner(RunBannerSeverity severity, string message)
        {
            BannerSeverity = severity;
            BannerMessage = message;
            HasBanner = true;
            Banners.Add((severity, message));
        }

        public Task RunOnUiAsync(Action action)
        {
            action();
            return Task.CompletedTask;
        }

        public Task WaitForPendingFlushesAsync() => Task.CompletedTask;

        public void ForceUiFlush()
        {
        }

        public void ResetPumpForRun()
        {
        }

        public Task LoadSelectedProgramAsync(string? preserveStagePath = null, string? preserveStepPath = null, CancellationToken cancellationToken = default)
            => Task.CompletedTask;

        public void SyncHierarchyLive()
        {
        }

        public void OpenSelectedDetail(bool revealDetail)
        {
        }

        public void RefreshHero()
        {
        }
    }

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow.AddSeconds(2);
        while (!condition() && DateTime.UtcNow < deadline)
        {
            await Task.Delay(10);
        }

        Assert.True(condition());
    }

    private sealed class GateableCredentialBroker : IOperatorCredentialBroker
    {
        private readonly TaskCompletionSource<CredentialCaptureResult> _presence =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public int WaitCount { get; private set; }
        public bool IsMock => true;
        public bool CanSign => false;
        public string? SigningAlgorithm => null;
        public string StatusText => "gated";

        public Task<CredentialCaptureResult> WaitForPresenceAsync(
            TimeSpan timeout,
            CancellationToken cancellationToken = default)
        {
            WaitCount++;
            _ = timeout;
            return _presence.Task.WaitAsync(cancellationToken);
        }

        public Task<CredentialSignResult> TrySignPayloadAsync(
            byte[] payload,
            OperatorCredential credential,
            string? pin = null,
            CancellationToken cancellationToken = default)
        {
            _ = payload;
            _ = credential;
            _ = pin;
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult(CredentialSignResult.Failed("unused"));
        }

        public void CompletePresence()
        {
            _ = _presence.TrySetResult(new CredentialCaptureResult
            {
                Credential = new OperatorCredential
                {
                    DisplayName = MockOperatorCredentialBroker.MockDisplayName,
                    Serial = MockOperatorCredentialBroker.MockSerial,
                    Transport = CredentialTransport.Contactless,
                    ReaderName = "GATE",
                    CapturedAt = DateTimeOffset.UtcNow,
                },
            });
        }

        public void FailPresence(Exception error) => _presence.TrySetException(error);
    }
}
