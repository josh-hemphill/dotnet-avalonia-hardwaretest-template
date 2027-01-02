using System.Text.Json;
using System.Text.Json.Serialization;

namespace HardwareTest.Core.Settings;

/// Application preferences persisted to settings.json.
public sealed class AppSettings
{
    /// Persisted document schema version (see SchemaVersions.AppSettings).
    public int SchemaVersion { get; set; } = HardwareTest.Core.Serialization.SchemaVersions.AppSettings;
    public string DataDirectory { get; set; } = string.Empty;
    public bool UseMockVisa { get; set; } = true;
    public List<NativeGpibEndpoint> NativeGpibEndpoints { get; set; } = [];
    public NativeGpibSimulationProfile? NativeGpibSimulation { get; set; }
    public List<StationSerialEndpoint> SerialEndpoints { get; set; } = [];
    public string LogMinimumLevel { get; set; } = "Information";
    public bool EnableOsEventSink { get; set; } = false;
    public bool EnableSyslogOnUnix { get; set; } = false;
    public string? SyslogHost { get; set; } = "127.0.0.1";
    public int SyslogPort { get; set; } = 514;
    public int PlotRefreshHz { get; set; } = 20;
    /// System, Light, or Dark.
    public string ThemePreference { get; set; } = "System";

    // Only configured keys go on disk. An omitted key inherits, while a supplied
    // value (including true, false or 4) is an explicit station choice.
    [JsonIgnore]
    public ReportPlotDefaults PlotOverrides { get; set; } = new();

    [JsonInclude, JsonPropertyName("embedPlotsInReport")]
    internal bool? ConfiguredEmbedPlots
    {
        get => PlotOverrides.EmbedPlots;
        set => EmbedPlotsInReport = value ?? throw new JsonException("embedPlotsInReport cannot be null.");
    }

    [JsonIgnore]
    public bool EmbedPlotsInReport
    {
        get => PlotOverrides.EmbedPlots ?? ReportPlotPolicy.Default.EmbedPlots;
        set => PlotOverrides = PlotOverrides with { EmbedPlots = value };
    }

    [JsonInclude, JsonPropertyName("reportTypedPlotCap")]
    internal int? ConfiguredTypedCap
    {
        get => PlotOverrides.TypedCap;
        set => ReportTypedPlotCap = value ?? throw new JsonException("reportTypedPlotCap cannot be null.");
    }

    [JsonIgnore]
    public int ReportTypedPlotCap
    {
        get => PlotOverrides.TypedCap ?? ReportPlotPolicy.Default.TypedCap;
        set => PlotOverrides = PlotOverrides with { TypedCap = value };
    }

    [JsonInclude, JsonPropertyName("reportLogFrequency")]
    internal bool? ConfiguredLogFrequency
    {
        get => PlotOverrides.LogFrequency;
        set => ReportLogFrequency = value ?? throw new JsonException("reportLogFrequency cannot be null.");
    }

    [JsonIgnore]
    public bool ReportLogFrequency
    {
        get => PlotOverrides.LogFrequency ?? ReportPlotPolicy.Default.LogFrequency;
        set => PlotOverrides = PlotOverrides with { LogFrequency = value };
    }

    [JsonInclude, JsonPropertyName("prioritizeAcceptanceReportPlots")]
    internal bool? ConfiguredPrioritizeAcceptance
    {
        get => PlotOverrides.PrioritizeAcceptance;
        set => PrioritizeAcceptanceReportPlots = value ?? throw new JsonException("prioritizeAcceptanceReportPlots cannot be null.");
    }

    [JsonIgnore]
    public bool PrioritizeAcceptanceReportPlots
    {
        get => PlotOverrides.PrioritizeAcceptance ?? ReportPlotPolicy.Default.PrioritizeAcceptance;
        set => PlotOverrides = PlotOverrides with { PrioritizeAcceptance = value };
    }

    /// When true, attach a ResultListener that writes OpenTAP tables as CSV under runs/{runId}/opentap-results/.
    public bool ExportOpenTapResults { get; set; }
    /// When true, the Worker records instrument messages under runs/{runId}/instrument-io.txt.
    public bool TraceInstrumentIo { get; set; }
    /// When true, show DUT history summary on the Run board after Pass/Fail (default off; use Results).
    public bool ShowDutHistoryOnRun { get; set; }
    /// Canonical idle window in minutes before Operator Session becomes Stale (default 240 = 4h).
    public int OperatorSessionIdleMinutes { get; set; } = 240;
    /// Soft-warn when idle elapsed reaches this percent of the idle window (50–95, default 80).
    public int OperatorSessionIdleWarnPercent { get; set; } = 80;
    /// When true, each terminal run marks the session Stale so the next Run requires Same DUT / Change Session.
    public bool RequireDutConfirmEveryRun { get; set; }
    /// When true, Run page exposes constrained on-bench debug edits.
    public bool IsEngineerDebugMode { get; set; }
    /// Extra OpenTAP plugin search directories (Basic plugins are always included).
    public List<string> OpenTapPluginDirectories { get; set; } = [];
    /// Embedded Typst template file name (override via DataDirectory/reports/{name}).
    public string ReportTemplateName { get; set; } = "test-report.typ";
    /// Typst entries for explicitly requested report kinds, relative to DataDirectory/reports.
    public Dictionary<string, string> ReportTemplates { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    /// Per-plan OpenTAP slot → VISA resource overrides (station overlay).
    public List<PlanSlotOverride> PlanSlotOverrides { get; set; } = [];
    /// Per-plan OpenTAP parameter overrides (station overlay; does not mutate TapPlan files).
    public List<PlanParameterOverride> PlanParameterOverrides { get; set; } = [];
    /// Last explicit per-rule golden-reference choices; never substitute another profile.
    public List<BenchReferenceSelectionSetting> BenchReferenceSelections { get; set; } = [];
    /// When false, no crash dossiers are written. The safe stop and the fatal log entry still happen.
    public bool CrashEnabled { get; set; } = true;
    /// Crash dossier root; empty means {DataDirectory}/crashes.
    public string CrashDirectory { get; set; } = string.Empty;
    /// Max retained crash dossiers (newest kept).
    public int CrashRetentionCount { get; set; } = 20;
    /// When true, DUT serial / operator names are hashed in diagnostics and crash dossiers.
    public bool RedactIdentifiersInDiagnostics { get; set; } = true;
    /// Fixed share / docked export path (empty = none). Prefer removable when PreferRemovableExport.
    public string ExportDirectory { get; set; } = string.Empty;
    /// When true, list detected removable roots ahead of ExportDirectory.
    public bool PreferRemovableExport { get; set; } = true;
    /// Delete completed run folders older than N days (0 = age retention off).
    public int RunRetentionDays { get; set; } = 30;
    /// Keep at most N newest completed run folders (0 = count retention off).
    public int RunRetentionMaxRuns { get; set; } = 500;
    /// Soft-warn free space on DataDirectory volume before Run (bytes).
    public long DataFreeSpaceWarnBytes { get; set; } = 2L * 1024 * 1024 * 1024;
    /// Block new Run when free space is at or below this (bytes).
    public long DataFreeSpaceCriticalBytes { get; set; } = 512L * 1024 * 1024;
    /// When true, Settings/Home may open OS folders (Explorer). Appliance profiles set false.
    public bool AllowOsFolderBrowse { get; set; } = true;
    /// Milliseconds to wait after Abort before killing the OpenTAP worker (clamped 1000–120000).
    public int OpenTapWorkerKillTimeoutMilliseconds { get; set; } = DefaultOpenTapWorkerKillTimeoutMilliseconds;
    /// Soft-warn when |local − NTP| or a backward last-known-good jump exceeds this many minutes.
    public int ClockSkewWarnThresholdMinutes { get; set; } = DefaultClockSkewWarnThresholdMinutes;
    /// Optional local NTP / domain time host. Empty skips the NTP query (last-known-good only).
    public string NtpHost { get; set; } = string.Empty;
    /// Default store key when a sidecar omits stationHealthProfileId.
    public string StationHealthProfileId { get; set; } = "default";
    /// Empty follows the DUT sidecar. `off` disables the gate; `warn` / `block` pin enforcement.
    public string StationHealthGateOverride { get; set; } = string.Empty;
    /// When true, chip/tap uses the in-process mock (CI / no reader).
    public bool UseMockOperatorCredential { get; set; } = true;
    /// Read-only projection of machine policy; never accepted from settings, CLI, or environment.
    [JsonIgnore]
    public string Pkcs11LibraryPath { get; set; } = string.Empty;
    /// Machine-policy SHA-256 identity for the configured PKCS#11 module; never persisted.
    internal string Pkcs11LibrarySha256 { get; set; } = string.Empty;
    internal string MachinePolicyIdentity { get; set; } = string.Empty;
    internal long MachinePolicyGeneration { get; set; }
    internal string MachinePolicyInstallationPath { get; set; } = string.Empty;
    [JsonIgnore]
    public PhysicalSigningBackend PhysicalSigningBackend { get; set; } = PhysicalSigningBackend.Disabled;
    /// When true, confirming a session that requires an operator also requires a chip or tap.
    public bool RequireCredentialForOperator { get; set; }
    /// When true, exporting or printing a certification PDF requires a badge attestation.
    /// Opening and previewing the unsigned report stay available so the operator can review first.
    public bool RequireAttestationBeforeExport { get; set; }
    /// Station-managed PIV 9C certificate thumbprints allowed to certify report PDFs.
    /// Keep this policy outside run directories; an empty list rejects embedded signatures.
    [JsonIgnore]
    public IReadOnlyList<string> ApprovedReportSignerThumbprints { get; internal set; } = [];
    [JsonIgnore]
    internal Func<MachinePolicy.EffectiveMachinePolicy?> ReadSigningPolicy { get; set; } = MachineSigningPolicyProjection.TryLoadCurrent;
    /// When true, a presence stamp is accepted only as a site-policy fallback if on-card signing cannot be used.
    public bool AllowPresenceInLieuOfSigning { get; set; } = true;
    /// When true, focusing an empty technician field starts waiting for a chip insert or tap.
    public bool ProbeBadgeWhenTechnicianFocused { get; set; }

    public const int DefaultOpenTapWorkerKillTimeoutMilliseconds = 8000;
    public const int MinOpenTapWorkerKillTimeoutMilliseconds = 1000;
    public const int MaxOpenTapWorkerKillTimeoutMilliseconds = 120_000;
    public const int DefaultClockSkewWarnThresholdMinutes = 5;
    public const int MinClockSkewWarnThresholdMinutes = 1;
    public const int MaxClockSkewWarnThresholdMinutes = 1440;
}

/// Overrides an OpenTAP instrument slot resource for a specific plan on this station.
public sealed class PlanSlotOverride
{
    public string PlanId { get; set; } = string.Empty;
    public string SlotName { get; set; } = string.Empty;
    public string RoleHint { get; set; } = string.Empty;
    public string Resource { get; set; } = string.Empty;
}

/// Overrides an OpenTAP plan/step parameter for a specific plan on this station.
public sealed class PlanParameterOverride
{
    public string PlanId { get; set; } = string.Empty;
    public string MemberKey { get; set; } = string.Empty;
    public string Value { get; set; } = string.Empty;
}

/// Window and navigation state persisted to ui-state.json.
public sealed class UiState
{
    /// Persisted document schema version (see SchemaVersions.UiState).
    public int SchemaVersion { get; set; } = HardwareTest.Core.Serialization.SchemaVersions.UiState;
    public double X { get; set; } = 100;
    public double Y { get; set; } = 100;
    public double Width { get; set; } = 1280;
    public double Height { get; set; } = 800;
    public double NormalX { get; set; } = 100;
    public double NormalY { get; set; } = 100;
    public double NormalWidth { get; set; } = 1280;
    public double NormalHeight { get; set; } = 800;
    public bool IsMaximized { get; set; }
    public string SelectedPageId { get; set; } = "Home";
    /// Avalonia screen DeviceName last used for this window.
    public string? MonitorDeviceName { get; set; }
    public bool CompactStepRows { get; set; }
}
