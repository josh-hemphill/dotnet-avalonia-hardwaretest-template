using HardwareTest.OpenTap.Plugins.Instruments;
using Xunit;

namespace HardwareTest.Authoring.Tests;

[Collection("AuthoringOpenTap")]
public sealed class WorkflowDraftAuthorityTests
{
    private static InstrumentRef Draft(string? authority = null)
    {
        var settings = new Dictionary<string, string> { ["DriverId"] = "keysight.hp3585b", ["Commissioning"] = "QualifiedNativeTraceNormalModeConfirmed", ["ExecutionPolicy"] = "OwnedWorkflows" };
        if (authority is not null) settings["UngatedZeroSpanNormalModeConfirmed"] = authority;
        return new("analyzer", DeviceDriverCatalog.RegisteredTypeId, "GPIB234::10::INSTR") { Settings = settings };
    }
    [Fact]
    public void Omitted_draft_authority_is_editable_while_explicit_false_remains_a_denial()
    {
        var draft = Draft();
        AuthoringInstrumentCatalog.ValidateRegisteredCompatibility(draft, AuthoringFunctionIds.WorkflowZeroSpan);
        Assert.False(draft.Settings.ContainsKey("UngatedZeroSpanNormalModeConfirmed"));
        _ = Assert.Throws<AuthoringWorkspaceException>(() => AuthoringInstrumentCatalog.ValidateRegisteredCompatibility(Draft("False"), AuthoringFunctionIds.WorkflowZeroSpan));
        AuthoringInstrumentCatalog.ValidateRegisteredCompatibility(Draft("True"), AuthoringFunctionIds.WorkflowZeroSpan);
    }
    [Fact]
    public void Known_station_authority_is_resolved_without_mutating_the_saved_draft()
    {
        var draft = Draft();
        DeviceBinding? effective = null;
        AuthoringInstrumentCatalog.ValidateRegisteredCompatibility(draft, AuthoringFunctionIds.WorkflowZeroSpan, raw => effective = DeviceBindingSettings.Merge(raw, new("", raw.Address, SweepTimeoutMilliseconds: 600000, UngatedZeroSpanNormalModeConfirmed: true)));
        Assert.True(effective!.UngatedZeroSpanNormalModeConfirmed); Assert.Equal(BindingSettingSource.Station, effective.UngatedZeroSpanSource);
        Assert.Equal(600000, effective.SweepTimeoutMilliseconds); Assert.False(draft.Settings.ContainsKey("UngatedZeroSpanNormalModeConfirmed"));
        Assert.False(draft.Settings.ContainsKey("SweepTimeoutMilliseconds"));
        _ = Assert.Throws<AuthoringWorkspaceException>(() => AuthoringInstrumentCatalog.ValidateRegisteredCompatibility(Draft("False"), AuthoringFunctionIds.WorkflowZeroSpan,
            raw => DeviceBindingSettings.Merge(raw, new("", raw.Address, UngatedZeroSpanNormalModeConfirmed: true))));
    }
    [Fact]
    public void Declared_false_station_and_invalid_nullable_budget_remain_blocking()
    {
        _ = Assert.Throws<AuthoringWorkspaceException>(() => AuthoringInstrumentCatalog.ValidateRegisteredCompatibility(Draft(), AuthoringFunctionIds.WorkflowZeroSpan,
            raw => DeviceBindingSettings.Merge(raw, new("", raw.Address, UngatedZeroSpanNormalModeConfirmed: false))));
        var draft = Draft(); var settings = new Dictionary<string, string>(draft.Settings) { ["SweepTimeoutMilliseconds"] = "600001" };
        _ = Assert.Throws<AuthoringWorkspaceException>(() => AuthoringInstrumentCatalog.ValidateRegisteredCompatibility(draft with { Settings = settings }, AuthoringFunctionIds.WorkflowZeroSpan));
    }
}
