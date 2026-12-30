using System.Globalization;
using HardwareTest.Deployment;
using HardwareTest.Features.RunTest;
using HardwareTest.Features.Shell;
using HardwareTest.OpenTap.Plugins.Basic;
using HardwareTest.ViewModels.Tests.Fakes;
using Xunit;

namespace HardwareTest.ViewModels.Tests;

/// Operator prompt layout contracts and interaction/session keyboard-wedge helpers.
public sealed class OperatorPromptChromeTests
{
    [Fact]
    public async Task Smoke_aborts_on_stale_acknowledgement_without_replaying_a_scripted_decision()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var step = Guid.NewGuid();
        var initial = OperatorInteractionRequest.ConfirmOnly("Check voltage") with
        {
            ProducerStepId = step,
            Severity = OperatorPromptSeverity.Safety,
            Readout = new("Voltage", "V") { LimitHigh = 1, RequireInRange = true },
        };
        var worker = new FakeOpenTapSession { EmitOperatorInteractionDuringRun = true, RunInteraction = initial };
        var smoke = new StationSmoke { Responses = [new([], step, "Safety")] };
        var attempts = 0;
        var sample = initial with { ReadoutSequence = 1, Readout = initial.Readout with { Value = 1 } };
        worker.AcknowledgeOperatorResponse = response =>
        {
            attempts++;
            Assert.Equal(1, response.ReadoutSequence);
            Assert.True(worker.UpdateReadout(sample with { ReadoutSequence = 2 }));
            return Task.FromResult(true);
        };
        var run = DeploymentSmokeCommand.RespondAsync(worker, smoke, timeout.Token);
        Assert.True(worker.UpdateReadout(sample));
        var error = await Assert.ThrowsAsync<InvalidDataException>(() => run);
        Assert.Contains("rejected", error.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(1, attempts);
        Assert.Equal(1, worker.AbortCount);
    }

    [Theory]
    [InlineData(4.0, "Target 4.500 V")]
    [InlineData(null, "Target 4,500 V")]
    public void A_target_keeps_its_decimal_sign_when_the_first_reading_arrives(double? limit, string expected)
    {
        var before = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = new("de-DE");
            var request = OperatorInteractionRequest.ConfirmOnly("Align") with
            {
                ReadoutSequence = 1,
                Readout = new("Output", "V", null) { Target = 4.5, LimitLow = limit, Format = "F3" },
            };
            var host = new InteractionHostViewModel();
            host.Apply(request, null);
            Assert.Contains(expected + " · unavailable", host.ReadoutText, StringComparison.Ordinal);
            host.Apply(request with { ReadoutSequence = 2, Readout = request.Readout with { Value = 4.25 } }, null);
            Assert.Contains(expected, host.ReadoutText, StringComparison.Ordinal);
            Assert.DoesNotContain("unavailable", host.ReadoutText, StringComparison.Ordinal);
        }
        finally { CultureInfo.CurrentCulture = before; }
    }

    [Fact]
    public void Advisory_limits_do_not_block_and_required_readouts_need_explicit_smoke_step()
    {
        var step = Guid.NewGuid();
        var request = OperatorInteractionRequest.ConfirmOnly("Align") with
        {
            ProducerStepId = step,
            Readout = new("Output", "V", 4.0) { LimitLow = 5.0 },
        };
        var host = new InteractionHostViewModel();
        host.Apply(request, null);
        Assert.True(host.TryCollectResponse(request, out _));
        Assert.Contains("Out of range", host.ReadoutText, StringComparison.Ordinal);
        Assert.Equal("—", host.ReadoutGauge?.Upper);
        var guarded = request with { Readout = request.Readout with { RequireInRange = true } };
        Assert.False(DeploymentSmokeCommand.CanAutoConfirm(guarded, new() { ConfirmPrompts = true }));
        Assert.False(DeploymentSmokeCommand.Matches(guarded, new([])));
        Assert.False(DeploymentSmokeCommand.Matches(guarded, new([], Guid.NewGuid())));
        Assert.True(DeploymentSmokeCommand.Matches(guarded, new([], step)));
    }

    [Fact]
    public void Deployment_smoke_requires_a_step_and_severity_for_safety_even_without_fields()
    {
        var step = Guid.NewGuid();
        var safety = OperatorInteractionRequest.ConfirmOnly("Change fixture") with
        {
            ProducerStepId = step,
            Severity = OperatorPromptSeverity.Safety,
        };
        var smoke = new StationSmoke { ConfirmPrompts = true };
        Assert.False(DeploymentSmokeCommand.CanAutoConfirm(safety, smoke));
        Assert.False(DeploymentSmokeCommand.Matches(safety, new([])));
        Assert.False(DeploymentSmokeCommand.Matches(safety, new([], step)));
        Assert.False(DeploymentSmokeCommand.Matches(safety, new([], null, "Safety")));
        Assert.False(DeploymentSmokeCommand.Matches(safety, new([], Guid.NewGuid(), "Safety")));
        Assert.False(DeploymentSmokeCommand.Matches(safety, new([], step, "Caution")));
        Assert.True(DeploymentSmokeCommand.Matches(safety, new([], step, "Safety")));
        Assert.False(DeploymentSmokeCommand.Matches(safety with { Restoration = new("j9", "Restore plug") },
            new([], step, "Safety")));
        var input = safety with { Fields = [new() { Id = "asset", Label = "Asset", Required = true }] };
        Assert.False(DeploymentSmokeCommand.Matches(input, new([], step, "Safety")));
        Assert.True(DeploymentSmokeCommand.Matches(input, new(new() { ["asset"] = "A" }, step, "Safety")));
        foreach (var severity in new[] { OperatorPromptSeverity.Caution, OperatorPromptSeverity.Normal })
        {
            var prompt = safety with { Severity = severity };
            Assert.True(DeploymentSmokeCommand.CanAutoConfirm(prompt, smoke));
            Assert.False(DeploymentSmokeCommand.Matches(prompt, new([], step, "Safety")));
        }
    }

    [Fact]
    public void Deployment_smoke_starts_an_offered_wait_only_when_prompts_are_confirmed()
    {
        var offer = OperatorInteractionRequest.ForWait("Warm up", "Warm up", 30, canSkip: true, running: false);
        var running = OperatorInteractionRequest.ForWait("Warm up", "Warm up", 30, canSkip: true, running: true);
        Assert.True(DeploymentSmokeCommand.CanAutoConfirm(offer, new StationSmoke { ConfirmPrompts = true }));
        Assert.False(DeploymentSmokeCommand.CanAutoConfirm(offer, new StationSmoke()));
        Assert.True(DeploymentSmokeCommand.Matches(offer, new([])));
        Assert.False(DeploymentSmokeCommand.CanAutoConfirm(running, new StationSmoke { ConfirmPrompts = true }));
    }

    [Fact]
    public void InteractionHostView_pins_continue_outside_the_body_scroller()
    {
        var axaml = File.ReadAllText(FindRepoFile("src/HardwareTest/Features/RunTest/InteractionHostView.axaml"));
        Assert.Contains("PromptBodyScroller", axaml, StringComparison.Ordinal);
        Assert.Contains("ContinueButton", axaml, StringComparison.Ordinal);
        Assert.Contains("DockPanel.Dock=\"Bottom\"", axaml, StringComparison.Ordinal);
        Assert.Contains("Value, Mode=TwoWay, UpdateSourceTrigger=PropertyChanged", axaml, StringComparison.Ordinal);

        var continueIndex = axaml.IndexOf("x:Name=\"ContinueButton\"", StringComparison.Ordinal);
        var showStepIndex = axaml.IndexOf("x:Name=\"ShowThisStepButton\"", StringComparison.Ordinal);
        var scrollerIndex = axaml.IndexOf("x:Name=\"PromptBodyScroller\"", StringComparison.Ordinal);
        Assert.True(continueIndex >= 0 && scrollerIndex >= 0, "Continue and body scroller must be named.");
        Assert.True(
            continueIndex < scrollerIndex,
            "Continue must be declared in the docked footer before the scrollable prompt body.");
        Assert.True(
            showStepIndex >= 0 && showStepIndex < scrollerIndex,
            "Show this step must stay outside the scrollable prompt body.");
        Assert.Contains("IsDefault=\"{Binding !Interaction.RequiresDeliberateConfirmation}\"", axaml, StringComparison.Ordinal);
        var titleIndex = axaml.IndexOf("Text=\"{Binding Interaction.InteractionTitle}\"", StringComparison.Ordinal);
        Assert.True(titleIndex >= 0, "Prompt title must be bound.");
        var titleClose = axaml.IndexOf("/>", titleIndex, StringComparison.Ordinal);
        Assert.True(titleClose > titleIndex);
        var titleBlock = axaml[titleIndex..titleClose];
        Assert.Contains("TextWrapping=\"Wrap\"", titleBlock, StringComparison.Ordinal);
    }

    [Fact]
    public void Interaction_and_run_board_share_stop_run_copy()
    {
        var header = File.ReadAllText(FindRepoFile("src/HardwareTest/Features/RunTest/RunHeaderView.axaml"));
        var prep = File.ReadAllText(FindRepoFile("src/HardwareTest/Features/RunTest/RunPreparationView.axaml"));
        var runAxaml = File.ReadAllText(FindRepoFile("src/HardwareTest/Features/RunTest/RunTestView.axaml"));
        Assert.Contains("HeaderStopTip", header, StringComparison.Ordinal);
        Assert.Contains("HeaderStopLabel", header, StringComparison.Ordinal);
        Assert.DoesNotContain("Blocking instrument I/O may continue", header, StringComparison.Ordinal);
        Assert.Contains("<vm:InteractionHostView", runAxaml, StringComparison.Ordinal);
        Assert.Contains("x:Name=\"DutSerialBox\"", prep, StringComparison.Ordinal);
        Assert.Contains("OnSessionFieldKeyDown", prep, StringComparison.Ordinal);
        Assert.Contains("Tap or insert", prep, StringComparison.Ordinal);
        Assert.Contains("ShowHeaderChangeSession", header, StringComparison.Ordinal);
        Assert.Contains("SessionPanel.PromptTitle", prep, StringComparison.Ordinal);
        Assert.Contains("SessionPanel.ShowSameDutPrompt", prep, StringComparison.Ordinal);
        Assert.Contains("NextIncompleteSessionField", File.ReadAllText(FindRepoFile("src/HardwareTest/Features/RunTest/RunPreparationView.axaml.cs")), StringComparison.Ordinal);
    }

    [Fact]
    public void InteractionHostViewModel_rejects_non_numeric_number_field()
    {
        var host = new InteractionHostViewModel();
        var request = new OperatorInteractionRequest
        {
            Id = "req-num",
            Title = "Torque",
            Message = "Enter torque",
            Fields =
            [
                new OperatorInteractionField
                {
                    Id = "fixtureTorqueNm",
                    Label = "Fixture torque (N·m)",
                    Kind = OperatorInteractionFieldKind.Number,
                    Required = true,
                },
            ],
        };

        host.Apply(request, fallbackMessage: null);
        host.InteractionFields[0].Value = "not-a-number";
        Assert.False(host.TryCollectResponse(request, out _));
        Assert.Contains("must be a number", host.InteractionValidationError, StringComparison.OrdinalIgnoreCase);

        host.InteractionFields[0].Value = "3.5";
        Assert.True(host.TryCollectResponse(request, out var values));
        Assert.Equal("3.5", values["fixtureTorqueNm"]);
    }

    [Fact]
    public void InteractionHostViewModel_rejects_invalid_optional_number_and_required_boolean()
    {
        var host = new InteractionHostViewModel();
        var request = new OperatorInteractionRequest
        {
            Id = "req-optional",
            Title = "Confirm fixture",
            Message = "Optional torque and required confirm",
            Fields =
            [
                new OperatorInteractionField
                {
                    Id = "fixtureTorqueNm",
                    Label = "Fixture torque (N·m)",
                    Kind = OperatorInteractionFieldKind.Number,
                    Required = false,
                },
                new OperatorInteractionField
                {
                    Id = "fixtureSeated",
                    Label = "Fixture seated",
                    Kind = OperatorInteractionFieldKind.Boolean,
                    Required = true,
                },
            ],
        };

        host.Apply(request, fallbackMessage: null);
        host.InteractionFields[0].Value = "not-a-number";
        host.InteractionFields[1].BoolValue = true;
        Assert.False(host.TryCollectResponse(request, out _));
        Assert.Contains("must be a number", host.InteractionValidationError, StringComparison.OrdinalIgnoreCase);

        host.InteractionFields[0].Value = "  ";
        host.InteractionFields[1].BoolValue = false;
        Assert.False(host.TryCollectResponse(request, out _));
        Assert.Contains("required", host.InteractionValidationError, StringComparison.OrdinalIgnoreCase);

        host.InteractionFields[1].BoolValue = true;
        Assert.True(host.TryCollectResponse(request, out var values));
        Assert.Equal(string.Empty, values["fixtureTorqueNm"]);
        Assert.Equal("true", values["fixtureSeated"]);
    }

    [Fact]
    public void Choice_requests_keep_drafts_and_reject_a_stale_continue()
    {
        var first = new OperatorInteractionRequest
        {
            Id = "first",
            Message = "Choose an option.",
            Fields = [new() { Id = "fixture", Label = "Fixture", Required = true, Choices = ["Crossed", "Loopback"] }],
        };
        var next = new OperatorInteractionRequest
        {
            Id = "next",
            Message = "Choose the remaining option.",
            Fields = [new() { Id = "fixture", Label = "Fixture", Required = true, Choices = ["Loopback"] }],
        };
        var host = new InteractionHostViewModel();
        host.Apply(first, fallbackMessage: null);
        Assert.False(host.TryCollectResponse(first, out _));
        host.InteractionFields.Single().SelectedChoice = "Crossed";
        Assert.Null(host.InteractionValidationError);
        host.Apply(first, fallbackMessage: null);
        Assert.Equal("Crossed", host.InteractionFields.Single().SelectedChoice);

        Assert.False(host.TryCollectResponse(next, out var staleValues));
        Assert.Empty(staleValues);
        Assert.Contains("prompt changed", host.InteractionValidationError, StringComparison.OrdinalIgnoreCase);
        Assert.Null(host.InteractionFields.Single().SelectedChoice);
        host.InteractionFields.Single().SelectedChoice = "Crossed";
        Assert.False(host.TryCollectResponse(next, out _));
        host.InteractionFields.Single().SelectedChoice = "Loopback";
        Assert.Null(host.InteractionValidationError);
        Assert.True(host.TryCollectResponse(next, out var currentValues));
        Assert.Equal("Loopback", currentValues["fixture"]);
    }

    [Fact]
    public void InteractionHostViewModel_apply_requests_focus_on_first_field()
    {
        var host = new InteractionHostViewModel();
        var focused = 0;
        host.RequestFocusFirstField += (_, _) => focused++;
        host.Apply(
            new OperatorInteractionRequest
            {
                Id = "req-focus",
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
            },
            fallbackMessage: null);
        Assert.Equal(1, focused);
    }

    [Fact]
    public void InteractionField_display_label_marks_required()
    {
        var required = new InteractionFieldViewModel(new OperatorInteractionField
        {
            Id = "fixtureId",
            Label = "Fixture id",
            Kind = OperatorInteractionFieldKind.String,
            Required = true,
        });
        Assert.Equal("Fixture id *", required.DisplayLabel);
        Assert.Equal("Fixture id *", required.AutomationName);

        var optional = new InteractionFieldViewModel(new OperatorInteractionField
        {
            Id = "torque",
            Label = "Fixture torque (N·m)",
            Kind = OperatorInteractionFieldKind.Number,
        });
        Assert.Equal("Fixture torque (N·m)", optional.DisplayLabel);
    }

    [Fact]
    public async Task Session_confirm_trims_scanner_suffixes_and_change_requests_focus()
    {
        var focused = 0;
        var panel = new OperatorSessionPanelViewModel(
            new OpenTap.Host.OperatorSession(),
            new Core.Settings.AppSettings(),
            _ => { });
        panel.RequestFocusDutSerial += (_, _) => focused++;

        panel.DutSerialInput = "  DUT-SCAN-1\r\n";
        panel.OperatorInput = "  Tech\t";
        await panel.ConfirmSessionCommand.ExecuteAsync();

        Assert.False(panel.SessionBlocked);
        Assert.Equal("DUT-SCAN-1", panel.Session.DutSerial);
        Assert.Equal("Tech", panel.Session.OperatorName);
        Assert.Equal("DUT-SCAN-1", panel.DutSerialInput);
        Assert.Equal("Tech", panel.OperatorInput);

        await panel.ChangeSessionCommand.ExecuteAsync();
        Assert.True(panel.NeedsDutConfirm);
        Assert.Equal(1, focused);
    }

    [Fact]
    public void NormalizeScan_strips_wedge_terminators()
    {
        Assert.Equal("SN-1", OperatorSessionPanelViewModel.NormalizeScan("  SN-1 \r\n"));
        Assert.Equal(string.Empty, OperatorSessionPanelViewModel.NormalizeScan("   "));
    }

    [Fact]
    public void OperatorTouchDensity_includes_interaction_host_caps()
    {
        Assert.Equal(280, OperatorTouchDensity.InteractionHostMaxHeight);
        Assert.Equal(180, OperatorTouchDensity.InteractionHostBodyMaxHeight);
        Assert.True(OperatorTouchDensity.InteractionHostBodyMaxHeight < OperatorTouchDensity.InteractionHostMaxHeight);
    }

    [Fact]
    public void InteractionHostView_is_a_capped_card_and_show_this_step_reveals_the_row()
    {
        var host = File.ReadAllText(FindRepoFile("src/HardwareTest/Features/RunTest/InteractionHostView.axaml"));
        var run = File.ReadAllText(FindRepoFile("src/HardwareTest/Features/RunTest/RunTestView.axaml"));
        Assert.Contains("OperatorTouchDensity.InteractionHostMaxHeight", host, StringComparison.Ordinal);
        Assert.Contains("OperatorTouchDensity.InteractionHostBodyMaxHeight", host, StringComparison.Ordinal);
        Assert.Contains("VerticalAlignment=\"Top\"", host, StringComparison.Ordinal);
        Assert.DoesNotContain("VerticalAlignment=\"Stretch\"", host, StringComparison.Ordinal);
        Assert.Contains("ShowCurrentStepCommand", host, StringComparison.Ordinal);
        Assert.Contains("x:Name=\"ShowThisStepButton\"", host, StringComparison.Ordinal);
        Assert.Contains("AutomationProperties.Name=\"Show this step\"", host, StringComparison.Ordinal);
        Assert.Contains("IsDefault=\"{Binding !Interaction.RequiresDeliberateConfirmation}\"", host, StringComparison.Ordinal);
        Assert.Contains("CheckBox", host, StringComparison.Ordinal);
        Assert.Contains("OperatorTouchDensity.OperatorControlMinHeight", host, StringComparison.Ordinal);
        Assert.Contains("<vm:InteractionHostView DockPanel.Dock=\"Top\"", run, StringComparison.Ordinal);
        Assert.DoesNotContain("<vm:InteractionHostView IsVisible", run, StringComparison.Ordinal);

        var steps = File.ReadAllText(FindRepoFile("src/HardwareTest/Features/RunTest/RunStepsWorkspaceView.axaml"));
        Assert.Contains("JumpToCurrentCommand", steps, StringComparison.Ordinal);
        Assert.Contains("Header=\"Jump to current\"", steps, StringComparison.Ordinal);

        var codeBehind = File.ReadAllText(FindRepoFile("src/HardwareTest/Features/RunTest/InteractionHostView.axaml.cs"));
        Assert.Contains("ContinueButton.Focus(NavigationMethod.Tab)", codeBehind, StringComparison.Ordinal);
        Assert.Contains("CanExecute", codeBehind, StringComparison.Ordinal);

        var keys = File.ReadAllText(FindRepoFile("src/HardwareTest/Features/RunTest/RunTestView.axaml.cs"));
        Assert.Contains("Key.Escape", keys, StringComparison.Ordinal);
        Assert.Contains("ShowCurrentStepCommand", keys, StringComparison.Ordinal);
    }

    private static string FindRepoFile(string relativePath)
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            var candidate = Path.Combine(dir.FullName, relativePath);
            if (File.Exists(candidate))
            {
                return candidate;
            }

            dir = dir.Parent;
        }

        throw new FileNotFoundException($"Could not locate {relativePath} from {AppContext.BaseDirectory}");
    }
}
