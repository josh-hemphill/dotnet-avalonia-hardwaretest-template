using System.Collections.Generic;
using HardwareTest.Core.BenchReferences;
using HardwareTest.Core.Settings;
using HardwareTest.Core.StationHealth;
using HardwareTest.OpenTap.Host;
using ReactiveUI;

namespace HardwareTest.Features.RunTest;

/// One selectable program in the Run board catalog dropdown.
public partial class ProgramItemViewModel : ReactiveObject
{
    public required string Id { get; init; }
    public required string DisplayName { get; init; }
    public required string Path { get; init; }
    public string SelectionIdentity => $"{DisplayName} — {Id}";
    public string DetailsText => $"{DisplayName}\nProgram ID: {Id}\nDUT family: {DutFamily}\nSource: {Path}"
        + (PlanSha256 is null ? string.Empty : $"\nLoaded plan SHA-256: {PlanSha256}\nLoaded sidecar SHA-256: {SidecarSha256 ?? "Not recorded"}");
    public string DutFamily { get; init; } = "generic";
    public IReadOnlyList<BenchReferenceRule> ReferenceRules { get; init; } = [];
    public string? ReferenceDeclarationError { get; init; }
    public string? SessionFieldDeclarationError { get; init; }
    public string? PlanSha256 { get; init; }
    public string? SidecarSha256 { get; init; }
    public bool IsSample { get; init; }
    public ProgramLoadKind LoadKind { get; init; } = ProgramLoadKind.TapPlanFile;
    public ProgramRequirements Requirements { get; init; } = ProgramRequirements.Sample;
    public IReadOnlyList<string> ReportKinds { get; init; } = [HardwareTest.Core.Runs.ReportKinds.Status];
    public string DefaultReportKind { get; init; } = HardwareTest.Core.Runs.ReportKinds.Status;
    public IReadOnlyDictionary<string, string> ReportTemplates { get; init; } = new Dictionary<string, string>();
    public ReportPlotDefaults? ReportPlotPolicy { get; init; }
    public string? ReportDeclarationError { get; init; }
    /// When true (default), Run Selected keeps SafeShutdown enabled.
    public bool SelectionIncludesCleanup { get; init; } = true;
    public string ProgramKind { get; init; } = ProgramKinds.Dut;
    public string StationHealthProfileId { get; init; } = FileStationHealthStore.DefaultProfileId;
    public bool RequireStationHealth { get; init; }
    public double? StationHealthMaxAgeHours { get; init; }
    public string? StationHealthGate { get; init; }

    /// Catalog sidecar fields the station-health gate evaluates.
    public StationHealthGateRequest ToGateRequest()
        => new()
        {
            ProgramKind = ProgramKind,
            RequireStationHealth = RequireStationHealth,
            MaxAgeHours = StationHealthMaxAgeHours,
            Gate = StationHealthGate,
            ProfileId = StationHealthProfileId,
        };
}
