using HardwareTest.OpenTap.Host;
using Xunit;

namespace HardwareTest.Tests.OpenTap;

public sealed class CustomSessionFieldTests
{
    [Fact]
    public void Confirm_freezes_typed_values_and_program_changes_clear_the_previous_confirmation()
    {
        var requirements = new ProgramRequirements
        {
            SessionFields =
            [
                new("jobOrder", "Job order", ProgramSessionField.Text, true),
                new("lotSize", "Lot size", ProgramSessionField.Number, true),
                new("retest", "Retest", ProgramSessionField.Boolean, true),
                new("notes", "Notes", ProgramSessionField.Text),
            ],
        };
        var session = new OperatorSession();
        session.SelectProgram("first", "first.TapPlan", "First");
        session.ApplyProgramRequirements(requirements);
        var input = new Dictionary<string, string> { ["jobOrder"] = "00042", ["lotSize"] = "1,5", ["retest"] = "false" };
        Assert.False(session.TryConfirm(requirements, "DUT", null, null, "Operator", "demo", input, out _, out var invalid));
        Assert.Equal("lotSize", invalid);
        Assert.False(session.CanRun);

        input["lotSize"] = "1.5";
        Assert.True(session.TryConfirm(requirements, "DUT", null, null, "Operator", "demo", input, out _, out _));
        Assert.True(session.CanRun);
        var captured = session.ToDutIdentity().SessionFields;
        input["jobOrder"] = "changed";
        Assert.Equal("00042", captured["jobOrder"].GetString());
        Assert.Equal(1.5m, captured["lotSize"].GetDecimal());
        Assert.False(captured["retest"].GetBoolean());
        Assert.False(captured.ContainsKey("notes"));

        session.SelectProgram("second", "second.TapPlan", "Second");
        Assert.False(session.CanRun);
        Assert.Empty(session.ToDutIdentity().SessionFields);
        Assert.Equal("00042", captured["jobOrder"].GetString());
    }
}
