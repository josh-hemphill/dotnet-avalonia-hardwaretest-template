using HardwareTest.Core.Settings;
using HardwareTest.Features.RunTest;
using HardwareTest.OpenTap.Host;
using Xunit;

namespace HardwareTest.ViewModels.Tests;

public sealed class PathScopedSessionTests
{
    [Fact]
    public async Task Same_DUT_during_full_confirmation_marks_the_missing_fixture_without_blaming_the_serial()
    {
        var program = new ProgramItemViewModel
        {
            Id = "check",
            DisplayName = "Check",
            Path = "check.TapPlan",
            Requirements = new ProgramRequirements
            {
                RequireSerial = true,
                RequireOperator = true,
                SessionFields = [new("fixtureId", "Fixture", "string", true)],
            },
        };
        var session = new OperatorSession();
        var status = string.Empty;
        var panel = new OperatorSessionPanelViewModel(session, new AppSettings(), value => status = value, () => program)
        {
            DutSerialInput = "DUT-42",
            OperatorInput = "Riley",
        };
        panel.RefreshRequirementFlags();
        Assert.True(panel.NeedsDutConfirm);
        var fixture = Assert.Single(panel.CustomSessionFields);
        var focus = new List<string>();
        panel.RequestFocusSessionField += focus.Add;

        await panel.ConfirmSameDutCommand.ExecuteAsync();

        Assert.True(panel.SessionBlocked);
        Assert.Null(session.ConfirmedAt);
        Assert.Equal("custom:fixtureId", Assert.Single(focus));
        Assert.Empty(panel.DutSerialError);
        Assert.Equal("Fixture is required.", fixture.ValidationError);
        Assert.Equal(fixture.ValidationError, status);

        fixture.Value = "FX-7";
        Assert.Empty(fixture.ValidationError);
        await panel.ConfirmSameDutCommand.ExecuteAsync();
        Assert.True(panel.SessionBlocked);
        await panel.ConfirmSessionCommand.ExecuteAsync();
        Assert.False(panel.SessionBlocked);
        Assert.Equal("DUT-42", session.DutSerial);
        Assert.Equal("FX-7", session.SessionFields["fixtureId"].GetString());
    }

    [Fact]
    public async Task Opening_another_plan_with_the_same_filename_clears_the_confirmed_and_editable_fields()
    {
        static ProgramItemViewModel Program(string folder)
        {
            return new()
            {
                Id = "check",
                DisplayName = "Check",
                Path = Path.Combine(folder, "check.TapPlan"),
                Requirements = new ProgramRequirements
                {
                    RequireOperator = true,
                    SessionFields =
                    [
                        new("stationId", "Station", "string") { Choices = ["West", "East"] },
                        new("fixtureId", "Fixture", "string"),
                        new("f_ref", "Frequency", "integer", true) { Minimum = 50, Maximum = 500 },
                    ],
                },
            };
        }

        var selected = Program("assembly");
        var session = new OperatorSession();
        var panel = new OperatorSessionPanelViewModel(session, new AppSettings(), _ => { }, () => selected);
        void Open(string folder)
        {
            selected = Program(folder);
            panel.RefreshRequirementFlags();
            session.SelectProgram(selected.Id, selected.Path, selected.DisplayName);
            panel.RefreshSessionSummary();
        }

        Open("assembly");
        panel.DutSerialInput = "DUT-42";
        panel.OperatorInput = "Riley";
        panel.CustomSessionFields[0].SelectedChoice = "East";
        panel.CustomSessionFields[1].Value = "FX-7";
        panel.CustomSessionFields[2].Value = "50";
        await panel.ConfirmSessionCommand.ExecuteAsync();
        var original = session.ToDutIdentity();
        Open("assembly");
        Assert.False(panel.SessionBlocked);
        Assert.Equal(50, session.SessionFields["f_ref"].GetInt32());
        Assert.Equal("East", panel.CustomSessionFields[0].SelectedChoice);

        Open("repair");
        Assert.True(panel.SessionBlocked);
        Assert.Empty(session.SessionFields);
        Assert.All(panel.CustomSessionFields, field => Assert.Empty(field.ToResponseValue()));
        Assert.Equal("DUT-42", panel.DutSerialInput);
        Assert.Equal("Riley", panel.OperatorInput);
        Assert.Equal("FX-7", original.SessionFields["fixtureId"].GetString());
    }
}
