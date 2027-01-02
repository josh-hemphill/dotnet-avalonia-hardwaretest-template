using System.Text.Json;
using HardwareTest.Core.IO;
using HardwareTest.Core.Serialization;
using HardwareTest.MachinePolicy;

namespace HardwareTest.Core.Settings;

public interface ISettingsStore
{
    AppSettings AppSettings { get; }
    UiState UiState { get; }
    string RootDirectory { get; }
    string RunsDirectory { get; }
    string SettingsPath { get; }
    IReadOnlyList<SettingProvenance> Provenance { get; }
    bool IsSettingsWritable { get; }
    string? LastPersistenceError { get; }
    string? SettingsSchemaWarning { get; }
    bool IsOverridden(string key);
    Task LoadAsync(CancellationToken cancellationToken = default);
    Task LoadAsync(
        IReadOnlyDictionary<string, string>? environmentOverlays,
        IReadOnlyDictionary<string, string>? commandLineOverlays,
        Action<string>? warn = null,
        CancellationToken cancellationToken = default);
    Task SaveAppSettingsAsync(CancellationToken cancellationToken = default);
    Task SaveUiStateAsync(CancellationToken cancellationToken = default);
    /// Raised after a successful settings.json write (and overlay reapply).
    event EventHandler? AppSettingsSaved;
}

/// Loads and saves settings.json / ui-state.json with STJ source generation.
/// Effective values = defaults → settings.json → environment → command line.
public sealed class SettingsStore : ISettingsStore
{
    private readonly string _uiStatePath;
    private AppSettings _fileBaseline;
    private List<SettingProvenance> _provenance = [];
    private IReadOnlyDictionary<string, string> _environmentOverlays =
        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
    private IReadOnlyDictionary<string, string> _commandLineOverlays =
        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
    private bool _settingsWriteBlocked;
    private bool _uiStateWriteBlocked;
    private EffectiveMachinePolicy? _machinePolicy;

    public SettingsStore(string? rootDirectory = null, string? settingsFilePath = null)
    {
        RootDirectory = rootDirectory
            ?? Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                "HardwareTest");
        _ = Directory.CreateDirectory(RootDirectory);
        SettingsPath = string.IsNullOrWhiteSpace(settingsFilePath)
            ? Path.Combine(RootDirectory, "settings.json")
            : Path.GetFullPath(settingsFilePath);
        _uiStatePath = Path.Combine(RootDirectory, "ui-state.json");
        _fileBaseline = CreateDefaultAppSettings(RootDirectory);
        AppSettings = CloneSettings(_fileBaseline);
        UiState = new UiState { SchemaVersion = SchemaVersions.UiState };
        SeedDefaultProvenance();
        IsSettingsWritable = true;
    }

    public AppSettings AppSettings { get; private set; }
    public UiState UiState { get; private set; }
    public string RootDirectory { get; }
    public string RunsDirectory => Runs.RunSimulationEvidence.RunsDirectory(RootDirectory, AppSettings.NativeGpibSimulation is not null);
    public string SettingsPath { get; }
    public IReadOnlyList<SettingProvenance> Provenance => _provenance;
    public bool IsSettingsWritable { get; private set; }
    public string? LastPersistenceError { get; private set; }
    /// In-panel warning when settings.json cannot be written.
    public string? SettingsSchemaWarning { get; private set; }
    /// In-panel warning when ui-state.json cannot be written.
    public string? UiStateSchemaWarning { get; private set; }

    public bool IsOverridden(string key)
        => AppSettingsEnvironmentBinder.IsOverridden(_provenance, key)
           || AppSettingsEnvironmentBinder.IsListOverridden(_provenance, key);

    public Task LoadAsync(CancellationToken cancellationToken = default)
        => LoadAsync(null, null, null, cancellationToken);

    public async Task LoadAsync(
        IReadOnlyDictionary<string, string>? environmentOverlays,
        IReadOnlyDictionary<string, string>? commandLineOverlays,
        Action<string>? warn = null,
        CancellationToken cancellationToken = default)
    {
        _environmentOverlays = environmentOverlays
            ?? new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        _commandLineOverlays = commandLineOverlays
            ?? new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        _ = Directory.CreateDirectory(RunsDirectory);

        _settingsWriteBlocked = false;
        _uiStateWriteBlocked = false;
        SettingsSchemaWarning = null;
        UiStateSchemaWarning = null;
        CopyOnto(new UiState(), UiState);
        LastPersistenceError = null;
        IsSettingsWritable = true;
        _fileBaseline = CreateDefaultAppSettings(RootDirectory);
        var provenance = new List<SettingProvenance>();
        SeedDefaultProvenance(provenance, _fileBaseline);

        var scripted = false;
        try
        {
            // Set this before any other file access, so that no later failure can drop it.
            scripted = await DescribesScriptAsync(cancellationToken).ConfigureAwait(false);
            var (loaded, status) = await CurrentDocumentFile.ReadAsync(SettingsPath, AppJsonContext.Default.AppSettings,
                SchemaDocumentTypes.AppSettings, SchemaVersions.AppSettings, cancellationToken).ConfigureAwait(false);
            if (scripted && loaded?.NativeGpibSimulation is null)
                throw new JsonException(NativeGpibSimulationProfile.Unusable);
            if (loaded is not null)
            {
                if (!HasReadableReferenceSelections(loaded))
                    throw new JsonException("Saved golden-reference choices are malformed. Preserve settings.json, correct its benchReferenceSelections and reload settings. No saved choices were restored.");
                _settingsWriteBlocked = status.IsReadOnly;
                SettingsSchemaWarning = status.IsReadOnly ? status.FormatOperatorWarning() : null;
                if (status.IsReadOnly)
                {
                    IsSettingsWritable = false;
                    warn?.Invoke(SettingsSchemaWarning!);
                }
                else
                {
                    if (string.IsNullOrWhiteSpace(loaded.DataDirectory)) loaded.DataDirectory = RootDirectory;
                    OperatorSessionIdle.Normalize(loaded);
                }
                ResetMachineOwnedSigningSettings(loaded);
                _fileBaseline = loaded;
                MarkFileProvenance(provenance, _fileBaseline);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException
                                   or UnsupportedDocumentSchemaException or SchemaReadOnlyException)
        {
            if (scripted) throw new InvalidDataException(UnreadableScript + ex.Message, ex);
            // The check above could read the file, so this is an ordinary station. A backup that
            // cannot be written back, for example, must not stop Operator.
            _settingsWriteBlocked = true;
            IsSettingsWritable = false;
            SettingsSchemaWarning = ex.Message;
            LastPersistenceError = ex.Message;
            warn?.Invoke($"Failed to read settings.json ({ex.Message}); using defaults. Saving is blocked.");
        }

        // Rebuild effective settings into a temp instance, then copy onto the stable identity
        // so DI-injected AppSettings consumers stay live across Load / Save.
        var next = CloneSettings(_fileBaseline);
        AppSettingsEnvironmentBinder.Apply(
            next,
            provenance,
            SettingSource.Environment,
            _environmentOverlays,
            warn);
        AppSettingsEnvironmentBinder.Apply(
            next,
            provenance,
            SettingSource.CommandLine,
            _commandLineOverlays,
            warn);
        NativeGpibSimulationProfile.ValidateStation(next);
        OperatorSessionIdle.Normalize(next);
        CopyOnto(next, AppSettings);
        MachineSigningPolicyProjection.Apply(AppSettings, _machinePolicy);
        _provenance = provenance;

        try
        {
            var (loaded, status) = await CurrentDocumentFile.ReadAsync(_uiStatePath, AppJsonContext.Default.UiState,
                SchemaDocumentTypes.UiState, SchemaVersions.UiState, cancellationToken).ConfigureAwait(false);
            if (loaded is not null)
            {
                _uiStateWriteBlocked = status.IsReadOnly;
                UiStateSchemaWarning = status.IsReadOnly ? status.FormatOperatorWarning() : null;
                if (status.IsReadOnly) warn?.Invoke(UiStateSchemaWarning!);
                CopyOnto(loaded, UiState);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException
                                   or UnsupportedDocumentSchemaException or SchemaReadOnlyException)
        {
            _uiStateWriteBlocked = true;
            UiStateSchemaWarning = ex.Message;
            LastPersistenceError = ex.Message;
            warn?.Invoke($"Failed to read ui-state.json ({ex.Message}); saving is blocked.");
        }
    }

    private const string UnreadableScript = "settings.json describes a scripted station but cannot be read. ";

    private const string UnknownStation = "settings.json cannot be opened, so it is unknown whether this station is scripted. Close the program that uses it, then start again. ";

    // Whether settings.json, or the backup that would replace it, describes a scripted station.
    // Defaults and an ordinary backup both lose the script, and with it the rule that this station
    // uses no physical equipment. Refuse here, before recovery can write such a backup over it.
    private async Task<bool> DescribesScriptAsync(CancellationToken cancellationToken)
    {
        var declared = false;
        Exception? unreadable = null;
        Exception? unopened = null;
        foreach (var path in new[] { SettingsPath, SettingsPath + ".bak" })
        {
            if (!File.Exists(path)) continue;
            try
            {
                var bytes = await File.ReadAllBytesAsync(path, cancellationToken).ConfigureAwait(false);
                declared |= NativeGpibSimulationProfile.IsDeclared(bytes, out var repeated);
                // Nobody can tell which one was approved. A scripted backup is no answer either.
                if (repeated) throw new InvalidDataException(UnreadableScript + NativeGpibSimulationProfile.Repeated);
                _ = DocumentSchemaGate.ReadHeader(bytes, SchemaDocumentTypes.AppSettings, SchemaVersions.AppSettings, path);
                // Reading it in full also shows whether recovery will turn to the backup.
                if (JsonSerializer.Deserialize(bytes, AppJsonContext.Default.AppSettings)?.NativeGpibSimulation is not null) return true;
                if (!declared && unopened is null) return false;
                unreadable ??= new JsonException(NativeGpibSimulationProfile.Unusable);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException
                                          or UnsupportedDocumentSchemaException)
            {
                unreadable ??= error;
                if (error is IOException or UnauthorizedAccessException) unopened ??= error;
            }
        }
        if (declared) throw new InvalidDataException(UnreadableScript + unreadable?.Message, unreadable);
        return unopened is null ? false : throw new InvalidDataException(UnknownStation + unopened.Message, unopened);
    }

    public event EventHandler? AppSettingsSaved;

    /// Applies the authenticated machine policy as a read-only effective projection.
    public void ApplyMachinePolicy(EffectiveMachinePolicy? policy)
    {
        _machinePolicy = policy;
        MachineSigningPolicyProjection.Apply(AppSettings, policy);
    }

    public async Task SaveAppSettingsAsync(CancellationToken cancellationToken = default)
    {
        if (_settingsWriteBlocked)
        {
            IsSettingsWritable = false;
            LastPersistenceError = SettingsSchemaWarning
                ?? "settings.json document cannot be written; refusing to overwrite.";
            return;
        }

        if (!HasReadableReferenceSelections(AppSettings))
        {
            IsSettingsWritable = false;
            LastPersistenceError = "Golden-reference choices are malformed. Correct the choices before saving; the saved settings were preserved.";
            return;
        }

        // Write-back: persist only keys not overridden by env/CLI.
        OperatorSessionIdle.Normalize(AppSettings);
        var toWrite = CloneSettings(_fileBaseline);
        CopyNonOverridden(AppSettings, toWrite);
        // DataDirectory in the file should stay the root we manage unless overridden.
        if (!IsOverridden(nameof(AppSettings.DataDirectory)))
        {
            toWrite.DataDirectory = AppSettings.DataDirectory;
        }

        try
        {
            NativeGpibSimulationProfile.ValidateStation(toWrite);
            DocumentSchemaGate.RequireWritable(SchemaDocumentTypes.AppSettings, AppSettings.SchemaVersion, SchemaVersions.AppSettings, SettingsPath);
            var directory = Path.GetDirectoryName(SettingsPath);
            if (!string.IsNullOrWhiteSpace(directory))
            {
                _ = Directory.CreateDirectory(directory);
            }

            await CurrentDocumentFile.WriteAsync(
                    SettingsPath, toWrite, AppJsonContext.Default.AppSettings,
                    SchemaDocumentTypes.AppSettings, toWrite.SchemaVersion, SchemaVersions.AppSettings, cancellationToken)
                .ConfigureAwait(false);
            _fileBaseline = CloneSettings(toWrite);
            IsSettingsWritable = true;
            LastPersistenceError = null;
            ReapplyOverlays();
            AppSettingsSaved?.Invoke(this, EventArgs.Empty);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException
                                   or UnsupportedDocumentSchemaException or SchemaReadOnlyException or InvalidDataException)
        {
            IsSettingsWritable = false;
            LastPersistenceError = ex.Message;
        }
    }

    private static bool HasReadableReferenceSelections(AppSettings settings)
        => settings.BenchReferenceSelections is not null && settings.BenchReferenceSelections.All(choice => choice is not null);

    public async Task SaveUiStateAsync(CancellationToken cancellationToken = default)
    {
        if (_uiStateWriteBlocked)
        {
            LastPersistenceError = UiStateSchemaWarning
                ?? "ui-state.json document cannot be written; refusing to overwrite.";
            return;
        }

        try
        {
            await CurrentDocumentFile.WriteAsync(
                    _uiStatePath, UiState, AppJsonContext.Default.UiState,
                    SchemaDocumentTypes.UiState, UiState.SchemaVersion, SchemaVersions.UiState, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException
                                   or UnsupportedDocumentSchemaException or SchemaReadOnlyException)
        {
            LastPersistenceError = ex.Message;
        }
    }

    private void ReapplyOverlays()
    {
        // Rebuild into a temp instance, then copy onto the existing AppSettings identity so
        // DI-injected consumers (retention, export, reports, OpenTAP) see live values.
        var next = CloneSettings(_fileBaseline);
        var provenance = new List<SettingProvenance>();
        SeedDefaultProvenance(provenance, _fileBaseline);
        MarkFileProvenance(provenance, _fileBaseline);
        AppSettingsEnvironmentBinder.Apply(
            next,
            provenance,
            SettingSource.Environment,
            _environmentOverlays);
        AppSettingsEnvironmentBinder.Apply(
            next,
            provenance,
            SettingSource.CommandLine,
            _commandLineOverlays);
        NativeGpibSimulationProfile.ValidateStation(next);
        OperatorSessionIdle.Normalize(next);
        CopyOnto(next, AppSettings);
        MachineSigningPolicyProjection.Apply(AppSettings, _machinePolicy);
        _provenance = provenance;
    }

    private void CopyNonOverridden(AppSettings from, AppSettings to)
    {
        to.BenchReferenceSelections = CloneList(from.BenchReferenceSelections, static choice => new BenchReferenceSelectionSetting
        {
            PlanId = choice.PlanId,
            RuleId = choice.RuleId,
            ReferenceId = choice.ReferenceId,
        });
        var plots = from.PlotOverrides;
        var baseline = to.PlotOverrides;
        to.PlotOverrides = new(
            IsOverridden(nameof(AppSettings.EmbedPlotsInReport)) ? baseline.EmbedPlots : plots.EmbedPlots,
            IsOverridden(nameof(AppSettings.ReportTypedPlotCap)) ? baseline.TypedCap
                : plots.TypedCap is { } cap ? ReportPlotPolicy.ClampTypedCap(cap) : null,
            IsOverridden(nameof(AppSettings.ReportLogFrequency)) ? baseline.LogFrequency : plots.LogFrequency,
            IsOverridden(nameof(AppSettings.PrioritizeAcceptanceReportPlots)) ? baseline.PrioritizeAcceptance : plots.PrioritizeAcceptance);
        foreach (var binding in AppSettingsEnvironmentBinder.Bindings)
        {
            if (IsOverridden(binding.Key) || plots.IsExplicit(binding.Key) is not null)
            {
                continue;
            }

            // Re-apply formatted value through the binder for a consistent copy.
            _ = binding.TryApply(to, binding.Format(from), out _, out _);
        }

        if (!IsOverridden(nameof(AppSettings.SerialEndpoints)))
        {
            to.SerialEndpoints = CloneList(from.SerialEndpoints ?? [], static endpoint => endpoint);
        }

        if (!IsOverridden(nameof(AppSettings.NativeGpibSimulation)))
        {
            to.NativeGpibSimulation = from.NativeGpibSimulation;
        }

        if (!IsOverridden(nameof(AppSettings.NativeGpibEndpoints)))
        {
            to.NativeGpibEndpoints = CloneList(from.NativeGpibEndpoints, static endpoint => endpoint);
        }

        if (!IsOverridden("PlanSlotOverrides")
            && !AppSettingsEnvironmentBinder.IsListOverridden(_provenance, "PlanSlotOverrides"))
        {
            to.PlanSlotOverrides = CloneList(from.PlanSlotOverrides, static o => new PlanSlotOverride
            {
                PlanId = o.PlanId,
                SlotName = o.SlotName,
                RoleHint = o.RoleHint,
                Resource = o.Resource,
            });
        }

        if (!IsOverridden("PlanParameterOverrides")
            && !AppSettingsEnvironmentBinder.IsListOverridden(_provenance, "PlanParameterOverrides"))
        {
            to.PlanParameterOverrides = CloneList(from.PlanParameterOverrides, static o => new PlanParameterOverride
            {
                PlanId = o.PlanId,
                MemberKey = o.MemberKey,
                Value = o.Value,
            });
        }
    }

    private void SeedDefaultProvenance()
        => SeedDefaultProvenance(_provenance = [], AppSettings);

    private static void SeedDefaultProvenance(List<SettingProvenance> provenance, AppSettings settings)
    {
        provenance.Clear();
        foreach (var binding in AppSettingsEnvironmentBinder.Bindings)
        {
            provenance.Add(new SettingProvenance
            {
                Key = binding.Key,
                EffectiveValue = binding.Format(settings),
                Source = SettingSource.Default,
                RawValue = null,
                SourceDetail = "built-in default",
            });
        }
    }

    private void MarkFileProvenance(List<SettingProvenance> provenance, AppSettings file)
    {
        foreach (var binding in AppSettingsEnvironmentBinder.Bindings)
        {
            var effective = binding.Format(file);
            var defaults = CreateDefaultAppSettings(RootDirectory);
            var defaultValue = binding.Format(defaults);
            if (string.Equals(effective, defaultValue, StringComparison.Ordinal) && file.PlotOverrides.IsExplicit(binding.Key) is not true)
            {
                continue;
            }

            Upsert(provenance, new SettingProvenance
            {
                Key = binding.Key,
                EffectiveValue = effective,
                Source = SettingSource.SettingsFile,
                RawValue = effective,
                SourceDetail = SettingsPath,
            });
        }
    }

    private static void Upsert(List<SettingProvenance> provenance, SettingProvenance row)
    {
        for (var i = 0; i < provenance.Count; i++)
        {
            if (!string.Equals(provenance[i].Key, row.Key, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            provenance[i] = row;
            return;
        }

        provenance.Add(row);
    }

    private static AppSettings CreateDefaultAppSettings(string root)
    {
        return new AppSettings
        {
            SchemaVersion = SchemaVersions.AppSettings,
            DataDirectory = root,
            UseMockVisa = true,
            ThemePreference = "System",
        };
    }

    private static void ResetMachineOwnedSigningSettings(AppSettings settings)
    {
        MachineSigningPolicyProjection.Apply(settings, null);
    }

    private static AppSettings CloneSettings(AppSettings source)
    {
        // Round-trip through STJ context to deep-clone without reflection.
        var json = JsonSerializer.Serialize(source, AppJsonContext.Default.AppSettings);
        return JsonSerializer.Deserialize(json, AppJsonContext.Default.AppSettings)
               ?? CreateDefaultAppSettings(source.DataDirectory);
    }

    /// Copies all settings fields onto <paramref name="target"/> without replacing its identity.
    private static void CopyOnto(AppSettings source, AppSettings target)
    {
        target.SchemaVersion = source.SchemaVersion;
        target.BenchReferenceSelections = CloneList(source.BenchReferenceSelections, static choice => new BenchReferenceSelectionSetting
        {
            PlanId = choice.PlanId,
            RuleId = choice.RuleId,
            ReferenceId = choice.ReferenceId,
        });
        target.DataDirectory = source.DataDirectory;
        target.UseMockVisa = source.UseMockVisa;
        target.NativeGpibSimulation = source.NativeGpibSimulation;
        target.SerialEndpoints = CloneList(source.SerialEndpoints ?? [], static endpoint => endpoint);
        target.NativeGpibEndpoints = CloneList(source.NativeGpibEndpoints ?? [], static endpoint => endpoint);
        target.LogMinimumLevel = source.LogMinimumLevel;
        target.EnableOsEventSink = source.EnableOsEventSink;
        target.EnableSyslogOnUnix = source.EnableSyslogOnUnix;
        target.SyslogHost = source.SyslogHost;
        target.SyslogPort = source.SyslogPort;
        target.PlotRefreshHz = source.PlotRefreshHz;
        target.ThemePreference = source.ThemePreference;
        target.PlotOverrides = source.PlotOverrides;
        target.ExportOpenTapResults = source.ExportOpenTapResults;
        target.TraceInstrumentIo = source.TraceInstrumentIo;
        target.ShowDutHistoryOnRun = source.ShowDutHistoryOnRun;
        target.OperatorSessionIdleMinutes = source.OperatorSessionIdleMinutes;
        target.OperatorSessionIdleWarnPercent = source.OperatorSessionIdleWarnPercent;
        target.RequireDutConfirmEveryRun = source.RequireDutConfirmEveryRun;
        target.IsEngineerDebugMode = source.IsEngineerDebugMode;
        target.OpenTapPluginDirectories = CloneList(source.OpenTapPluginDirectories, static s => s);
        target.ReportTemplateName = source.ReportTemplateName;
        target.ReportTemplates = source.ReportTemplates is null ? new(StringComparer.OrdinalIgnoreCase)
            : new(source.ReportTemplates, StringComparer.Ordinal);
        target.PlanSlotOverrides = CloneList(source.PlanSlotOverrides, static o => new PlanSlotOverride
        {
            PlanId = o.PlanId,
            SlotName = o.SlotName,
            RoleHint = o.RoleHint,
            Resource = o.Resource,
        });
        target.PlanParameterOverrides = CloneList(source.PlanParameterOverrides, static o => new PlanParameterOverride
        {
            PlanId = o.PlanId,
            MemberKey = o.MemberKey,
            Value = o.Value,
        });
        target.CrashEnabled = source.CrashEnabled;
        target.CrashDirectory = source.CrashDirectory;
        target.CrashRetentionCount = source.CrashRetentionCount;
        target.RedactIdentifiersInDiagnostics = source.RedactIdentifiersInDiagnostics;
        target.ExportDirectory = source.ExportDirectory;
        target.PreferRemovableExport = source.PreferRemovableExport;
        target.RunRetentionDays = source.RunRetentionDays;
        target.RunRetentionMaxRuns = source.RunRetentionMaxRuns;
        target.DataFreeSpaceWarnBytes = source.DataFreeSpaceWarnBytes;
        target.DataFreeSpaceCriticalBytes = source.DataFreeSpaceCriticalBytes;
        target.AllowOsFolderBrowse = source.AllowOsFolderBrowse;
        target.OpenTapWorkerKillTimeoutMilliseconds = source.OpenTapWorkerKillTimeoutMilliseconds;
        target.ClockSkewWarnThresholdMinutes = source.ClockSkewWarnThresholdMinutes;
        target.NtpHost = source.NtpHost;
        target.StationHealthProfileId = source.StationHealthProfileId;
        target.StationHealthGateOverride = source.StationHealthGateOverride;
        target.UseMockOperatorCredential = source.UseMockOperatorCredential;
        target.Pkcs11LibraryPath = source.Pkcs11LibraryPath;
        target.Pkcs11LibrarySha256 = source.Pkcs11LibrarySha256;
        target.MachinePolicyIdentity = source.MachinePolicyIdentity;
        target.MachinePolicyGeneration = source.MachinePolicyGeneration;
        target.MachinePolicyInstallationPath = source.MachinePolicyInstallationPath;
        target.PhysicalSigningBackend = source.PhysicalSigningBackend;
        target.RequireCredentialForOperator = source.RequireCredentialForOperator;
        target.RequireAttestationBeforeExport = source.RequireAttestationBeforeExport;
        target.AllowPresenceInLieuOfSigning = source.AllowPresenceInLieuOfSigning;
        target.ProbeBadgeWhenTechnicianFocused = source.ProbeBadgeWhenTechnicianFocused;
    }

    /// Copies UI state fields onto <paramref name="target"/> without replacing its identity.
    private static void CopyOnto(UiState source, UiState target)
    {
        target.SchemaVersion = source.SchemaVersion;
        target.X = source.X;
        target.Y = source.Y;
        target.Width = source.Width;
        target.Height = source.Height;
        target.NormalX = source.NormalX;
        target.NormalY = source.NormalY;
        target.NormalWidth = source.NormalWidth;
        target.NormalHeight = source.NormalHeight;
        target.IsMaximized = source.IsMaximized;
        target.SelectedPageId = source.SelectedPageId;
        target.MonitorDeviceName = source.MonitorDeviceName;
        target.CompactStepRows = source.CompactStepRows;
    }

    private static List<T> CloneList<T>(IEnumerable<T> source, Func<T, T> clone)
        => [.. source.Select(clone)];
}
