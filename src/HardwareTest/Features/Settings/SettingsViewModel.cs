using System;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using HardwareTest.Core.Diagnostics;
using HardwareTest.Core.Engine;
using HardwareTest.Core.Hardware;
using HardwareTest.Core.Settings;
using HardwareTest.Core.StationHealth;
using HardwareTest.Core.Time;
using HardwareTest.OpenTap.Host;
using HardwareTest.Shell;
using HardwareTest.UiThreading;
using ReactiveUI;
using ReactiveUI.SourceGenerators;

namespace HardwareTest.Features.Settings;

public sealed class SettingProvenanceRow
{
    public required string Key { get; init; }
    public required string EffectiveValue { get; init; }
    public required string Source { get; init; }
    public required string SourceDetail { get; init; }
}

public partial class SettingsViewModel : ReactiveObject
{
    private readonly ISettingsStore _settingsStore;
    private readonly IOpenTapHostCatalog _hostCatalog;
    private readonly BuildInfo _buildInfo;
    private readonly OperatorSession? _operatorSession;
    private readonly IVisaModeController? _visaModeController;
    private readonly ISafetyController? _safety;
    private readonly System.Timers.Timer _debounce;
    private bool _packagesLoaded;

    /// Test seam: routes debounce UI work synchronously instead of through the Avalonia dispatcher.
    public Action<Action>? UiScheduler { get; set; }

    private readonly IStationIdnStore? _identities;

    public SettingsViewModel(
        ISettingsStore settingsStore,
        IOpenTapHostCatalog hostCatalog,
        BuildInfo? buildInfo = null,
        OperatorSession? operatorSession = null,
        IVisaModeController? visaModeController = null,
        ISafetyController? safety = null,
        IStationHealthStore? stationHealthStore = null,
        IClock? clock = null,
        IEnumerable<IShellApplication>? shellApplications = null,
        SerialFenceRecovery? serialRecovery = null,
        RestorationRecovery? restorationRecovery = null,
        ElectricalRecovery? electricalRecovery = null,
        IStationIdnStore? identities = null)
    {
        _settingsStore = settingsStore;
        _identities = identities;
        _hostCatalog = hostCatalog;
        _operatorSession = operatorSession;
        _visaModeController = visaModeController;
        _safety = safety;
        _serialRecovery = serialRecovery;
        _restorationRecovery = restorationRecovery;
        ElectricalShutdown = new(settingsStore, electricalRecovery);
        ElectricalShutdown.ClearanceAttempted += RefreshStationHealthSummary;
        _buildInfo = buildInfo ?? BuildInfo.FromAssembly(typeof(SettingsViewModel).Assembly);
        var s = settingsStore.AppSettings;
        // Prefer the live factory mode so the checkbox never claims a mode the DI façade is not using.
        UseMockVisa = visaModeController?.EffectiveUseMockVisa ?? s.UseMockVisa;
        LogMinimumLevel = NormalizeLogLevel(s.LogMinimumLevel);
        EnableOsEventSink = s.EnableOsEventSink;
        EnableSyslogOnUnix = s.EnableSyslogOnUnix;
        SyslogHost = s.SyslogHost ?? "127.0.0.1";
        SyslogPort = s.SyslogPort;
        PlotRefreshHz = s.PlotRefreshHz;
        ThemePreference = string.IsNullOrWhiteSpace(s.ThemePreference) ? "System" : s.ThemePreference;
        EmbedPlotsInReport = s.EmbedPlotsInReport;
        LoadReportPlotSettings(s);
        ExportOpenTapResults = s.ExportOpenTapResults;
        TraceInstrumentIo = s.TraceInstrumentIo;
        ShowDutHistoryOnRun = s.ShowDutHistoryOnRun;
        IsEngineerDebugMode = s.IsEngineerDebugMode;
        OperatorSessionIdleMinutes = OperatorSessionIdle.ClampMinutes(s.OperatorSessionIdleMinutes);
        OperatorSessionIdleWarnPercent = OperatorSessionIdle.ClampWarnPercent(s.OperatorSessionIdleWarnPercent);
        RequireDutConfirmEveryRun = s.RequireDutConfirmEveryRun;
        RunRetentionDays = s.RunRetentionDays;
        RunRetentionMaxRuns = s.RunRetentionMaxRuns;
        ClockSkewWarnThresholdMinutes = ClockSkew.ClampThresholdMinutes(
            s.ClockSkewWarnThresholdMinutes > 0
                ? s.ClockSkewWarnThresholdMinutes
                : AppSettings.DefaultClockSkewWarnThresholdMinutes);
        NtpHost = s.NtpHost ?? string.Empty;
        StationHealthGateOverride = s.StationHealthGateOverride ?? string.Empty;
        ExportDirectory = s.ExportDirectory ?? string.Empty;
        PreferRemovableExport = s.PreferRemovableExport;
        DataFreeSpaceWarnGb = BytesToGb(s.DataFreeSpaceWarnBytes);
        DataFreeSpaceCriticalGb = BytesToGb(s.DataFreeSpaceCriticalBytes);
        DataDirectory = settingsStore.RootDirectory;
        AllowOsFolderBrowse = s.AllowOsFolderBrowse || s.IsEngineerDebugMode;
        Status = settingsStore.IsSettingsWritable
            ? "Changes save automatically. Station-managed settings remain read-only."
            : $"Settings file not writable: {settingsStore.LastPersistenceError}";
        if (!string.IsNullOrWhiteSpace(settingsStore.SettingsSchemaWarning))
        {
            Status = settingsStore.SettingsSchemaWarning;
        }
        ThemeOptions = ["System", "Light", "Dark"];
        LogLevelOptions = ["Verbose", "Debug", "Information", "Warning", "Error", "Fatal"];
        ShowEventLogOptions = OperatingSystem.IsWindows();
        ShowSyslogOptions = !OperatingSystem.IsWindows();
        Packages = [];
        PluginDirectories = [];
        ProvenanceRows = [];
        ShellAppSummaries = (shellApplications ?? [])
            .Select(app => $"{app.Title} {app.Version}")
            .ToArray();

        UseMockVisaReadOnly = s.NativeGpibSimulation is not null || settingsStore.IsOverridden(nameof(AppSettings.UseMockVisa));
        LogMinimumLevelReadOnly = settingsStore.IsOverridden(nameof(AppSettings.LogMinimumLevel));
        EnableOsEventSinkReadOnly = settingsStore.IsOverridden(nameof(AppSettings.EnableOsEventSink));
        EnableSyslogOnUnixReadOnly = settingsStore.IsOverridden(nameof(AppSettings.EnableSyslogOnUnix));
        SyslogHostReadOnly = settingsStore.IsOverridden(nameof(AppSettings.SyslogHost));
        SyslogPortReadOnly = settingsStore.IsOverridden(nameof(AppSettings.SyslogPort));
        PlotRefreshHzReadOnly = settingsStore.IsOverridden(nameof(AppSettings.PlotRefreshHz));
        ThemePreferenceReadOnly = settingsStore.IsOverridden(nameof(AppSettings.ThemePreference));
        EmbedPlotsInReportReadOnly = settingsStore.IsOverridden(nameof(AppSettings.EmbedPlotsInReport));
        ExportOpenTapResultsReadOnly = settingsStore.IsOverridden(nameof(AppSettings.ExportOpenTapResults));
        TraceInstrumentIoReadOnly = settingsStore.IsOverridden(nameof(AppSettings.TraceInstrumentIo));
        ShowDutHistoryOnRunReadOnly = settingsStore.IsOverridden(nameof(AppSettings.ShowDutHistoryOnRun));
        IsEngineerDebugModeReadOnly = settingsStore.IsOverridden(nameof(AppSettings.IsEngineerDebugMode));
        OperatorSessionIdleMinutesReadOnly =
            settingsStore.IsOverridden(nameof(AppSettings.OperatorSessionIdleMinutes));
        OperatorSessionIdleWarnPercentReadOnly =
            settingsStore.IsOverridden(nameof(AppSettings.OperatorSessionIdleWarnPercent));
        RequireDutConfirmEveryRunReadOnly =
            settingsStore.IsOverridden(nameof(AppSettings.RequireDutConfirmEveryRun));
        RunRetentionDaysReadOnly = settingsStore.IsOverridden(nameof(AppSettings.RunRetentionDays));
        RunRetentionMaxRunsReadOnly = settingsStore.IsOverridden(nameof(AppSettings.RunRetentionMaxRuns));
        ClockSkewWarnThresholdMinutesReadOnly =
            settingsStore.IsOverridden(nameof(AppSettings.ClockSkewWarnThresholdMinutes));
        NtpHostReadOnly = settingsStore.IsOverridden(nameof(AppSettings.NtpHost));
        StationHealthGateOverrideReadOnly =
            settingsStore.IsOverridden(nameof(AppSettings.StationHealthGateOverride));
        ExportDirectoryReadOnly = settingsStore.IsOverridden(nameof(AppSettings.ExportDirectory));
        PreferRemovableExportReadOnly = settingsStore.IsOverridden(nameof(AppSettings.PreferRemovableExport));
        DataFreeSpaceWarnGbReadOnly = settingsStore.IsOverridden(nameof(AppSettings.DataFreeSpaceWarnBytes));
        DataFreeSpaceCriticalGbReadOnly = settingsStore.IsOverridden(nameof(AppSettings.DataFreeSpaceCriticalBytes));
        InitCredentialSettings(settingsStore);

        foreach (var endpoint in s.NativeGpibEndpoints)
            AddNativeGpibDraft(endpoint ?? new(string.Empty));
        foreach (var endpoint in s.SerialEndpoints ?? [])
            if (endpoint is not null) AddSerialDraft(endpoint);
        SaveCommand = ReactiveCommand.CreateFromTask(() => SaveAsync(saveNativeGpibEndpoints: true));
        RefreshPackagesCommand = ReactiveCommand.Create(RefreshPackages);
        CopyPathCommand = ReactiveCommand.CreateFromTask(CopySelectedPathAsync);
        OpenFolderCommand = ReactiveCommand.Create(OpenSelectedFolder);
        OpenCrashesFolderCommand = ReactiveCommand.Create(OpenCrashesFolder);
        CopyDiagnosticsCommand = ReactiveCommand.CreateFromTask(CopyDiagnosticsAsync);
        CopyStationHealthPathCommand = ReactiveCommand.CreateFromTask(CopyStationHealthPathAsync);
        InitStationHealthChrome(stationHealthStore, clock ?? SystemClock.Instance);
        InitOfflineBundles();

        _debounce = new System.Timers.Timer(400) { AutoReset = false };
        _debounce.Elapsed += (_, _) =>
        {
            try
            {
                UiDispatch.Post(
                    () => ObserveDebouncedSave(SaveAsync()),
                    UiScheduler);
            }
            catch
            {
                // ignore debounce errors
            }
        };

        PropertyChanged += (_, args) =>
        {
            // Inheritance choices are drafts until Save all settings, like the numeric limit.
            if (args.PropertyName is nameof(UseProgramEmbedding) or nameof(UseProgramPlotCap)
                or nameof(UseProgramLogFrequency) or nameof(UseProgramAcceptancePriority))
            {
                return;
            }

            if (args.PropertyName == nameof(EmbedPlotsInReport) && !EmbedPlotsInReportReadOnly)
            {
                UseProgramEmbedding = false;
            }

            // Checklist selection, approval and PIN entry are transient, never station edits.
            if (args.PropertyName is nameof(ShowRestoration) or nameof(PhysicallyRestored) or nameof(RestorationBusy)
                or nameof(RestorationStatus) or nameof(RestorationPin) or nameof(RestorationReason)
                or nameof(SelectedRestoration) or nameof(CanSignRestoration) or nameof(RestorationDetail)
                or nameof(RestorationKey) or nameof(ReasonPrompt))
            {
                return;
            }

            if (IsOfflineBundleProperty(args.PropertyName) || args.PropertyName is nameof(CanEditNativeGpibEndpoints) or nameof(CanEditSerialEndpoints)) return;
            if (args.PropertyName == nameof(IsBusy))
            {
                this.RaisePropertyChanged(nameof(CanEditNativeGpibEndpoints));
                this.RaisePropertyChanged(nameof(CanEditSerialEndpoints));
            }
            if (args.PropertyName == nameof(SelectedPackage) && SelectedPackage is not null)
            {
                SelectedPluginDirectory = null;
                return;
            }

            if (args.PropertyName == nameof(SelectedPluginDirectory) && SelectedPluginDirectory is not null)
            {
                SelectedPackage = null;
                return;
            }

            if (args.PropertyName is nameof(Status) or nameof(DataDirectory)
                or nameof(IsBusy) or nameof(AllowOsFolderBrowse)
                or nameof(ShowEventLogOptions) or nameof(ShowSyslogOptions)
                or nameof(SelectedPackage) or nameof(SelectedPluginDirectory)
                or nameof(Packages) or nameof(PluginDirectories)
                or nameof(ProvenanceRows)
                or nameof(AboutVersion) or nameof(AboutCommit) or nameof(AboutBuildTimestamp)
                or nameof(AboutRuntime) or nameof(AboutRuntimeIdentifier) or nameof(AboutOpenTapEngine)
                or nameof(UseMockVisaReadOnly) or nameof(LogMinimumLevelReadOnly)
                or nameof(EnableOsEventSinkReadOnly) or nameof(EnableSyslogOnUnixReadOnly)
                or nameof(SyslogHostReadOnly) or nameof(SyslogPortReadOnly)
                or nameof(PlotRefreshHzReadOnly) or nameof(ThemePreferenceReadOnly)
                or nameof(EmbedPlotsInReportReadOnly) or nameof(ExportOpenTapResultsReadOnly)
                or nameof(TraceInstrumentIoReadOnly)
                or nameof(ShowDutHistoryOnRunReadOnly) or nameof(IsEngineerDebugModeReadOnly)
                or nameof(OperatorSessionIdleMinutesReadOnly)
                or nameof(OperatorSessionIdleWarnPercentReadOnly)
                or nameof(RequireDutConfirmEveryRunReadOnly)
                or nameof(RunRetentionDaysReadOnly) or nameof(RunRetentionMaxRunsReadOnly)
                or nameof(ClockSkewWarnThresholdMinutesReadOnly) or nameof(NtpHostReadOnly)
                or nameof(StationHealthGateOverrideReadOnly)
                or nameof(StationHealthSummary) or nameof(ShowStationHealthSummary)
                or nameof(StationHealthNextStep)
                or nameof(StationHealthStorePath)
                or nameof(ExportDirectoryReadOnly)
                or nameof(PreferRemovableExportReadOnly)
                or nameof(DataFreeSpaceWarnGbReadOnly) or nameof(DataFreeSpaceCriticalGbReadOnly)
                or nameof(SigningSetupStatus) or nameof(PhysicalSigningBackendReadOnly) or nameof(Pkcs11LibraryPathReadOnly)
                or nameof(UseMockOperatorCredentialReadOnly)
                or nameof(RequireCredentialForOperatorReadOnly)
                or nameof(RequireAttestationBeforeExportReadOnly)
                or nameof(AllowPresenceInLieuOfSigningReadOnly)
                or nameof(ProbeBadgeWhenTechnicianFocusedReadOnly))
            {
                return;
            }

            if (IsPropertyOverridden(args.PropertyName) || IsCredentialPropertyOverridden(args.PropertyName))
            {
                return;
            }

            _debounce.Stop();
            _debounce.Start();
        };

        RefreshProvenance();
    }

    /// Observes a fire-and-forget save (debounce) and surfaces faults on Status.
    internal void ObserveDebouncedSave(Task save)
    {
        _ = save.ContinueWith(
            t =>
            {
                var message = t.Exception?.GetBaseException().Message ?? "Debounced save failed.";
                UiDispatch.Post(
                    () => Status = $"Could not save settings: {message}",
                    UiScheduler);
            },
            CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
    }

    /// Scans OpenTAP packages once Settings is opened (avoids blocking first paint).
    public void EnsurePackagesLoaded()
    {
        if (_packagesLoaded)
        {
            return;
        }

        RefreshPackages();
    }

    public ReactiveCommand<ReactiveUI.Primitives.RxVoid, ReactiveUI.Primitives.RxVoid> SaveCommand { get; }
    public ReactiveCommand<ReactiveUI.Primitives.RxVoid, ReactiveUI.Primitives.RxVoid> RefreshPackagesCommand { get; }
    public ReactiveCommand<ReactiveUI.Primitives.RxVoid, ReactiveUI.Primitives.RxVoid> CopyPathCommand { get; }
    public ReactiveCommand<ReactiveUI.Primitives.RxVoid, ReactiveUI.Primitives.RxVoid> OpenFolderCommand { get; }
    public ReactiveCommand<ReactiveUI.Primitives.RxVoid, ReactiveUI.Primitives.RxVoid> OpenCrashesFolderCommand { get; }
    public ReactiveCommand<ReactiveUI.Primitives.RxVoid, ReactiveUI.Primitives.RxVoid> CopyDiagnosticsCommand { get; }
    public ObservableCollection<string> ThemeOptions { get; }
    public ObservableCollection<string> LogLevelOptions { get; }
    public ObservableCollection<OpenTapPackageInfo> Packages { get; }
    public ObservableCollection<OpenTapPluginDirectoryInfo> PluginDirectories { get; }
    public ObservableCollection<SettingProvenanceRow> ProvenanceRows { get; }
    public bool ShowEventLogOptions { get; }
    public bool ShowSyslogOptions { get; }

    public string AboutVersion => _buildInfo.Version;
    public string AboutCommit => _buildInfo.CommitSha;
    public string AboutBuildTimestamp =>
        _buildInfo.BuildTimestampUtc?.ToString("u", CultureInfo.InvariantCulture) ?? "unknown";
    public string AboutRuntime => _buildInfo.RuntimeVersion;
    public string AboutRuntimeIdentifier => _buildInfo.RuntimeIdentifier;
    public string AboutOpenTapEngine => _buildInfo.OpenTapEngineVersion ?? "n/a";
    public IReadOnlyList<string> ShellAppSummaries { get; }
    public bool HasShellApps => ShellAppSummaries.Count > 0;
    public string SafetyInterlockStatus => _safety?.StatusText ?? NoOpSafetyController.NotWiredStatus;

    /// Optional clipboard hook (wired from the view); null means Copy shows a status message.
    public Func<string, Task>? CopyTextAsync { get; set; }

    [Reactive] private bool _useMockVisa;
    [Reactive] private string _logMinimumLevel = "Information";
    [Reactive] private bool _enableOsEventSink;
    [Reactive] private bool _enableSyslogOnUnix;
    [Reactive] private string _syslogHost = "127.0.0.1";
    [Reactive] private int _syslogPort = 514;
    [Reactive] private int _plotRefreshHz = 20;
    [Reactive] private string _themePreference = "System";
    [Reactive] private bool _embedPlotsInReport = true;
    [Reactive] private bool _exportOpenTapResults;
    [Reactive] private bool _traceInstrumentIo;
    [Reactive] private bool _showDutHistoryOnRun;
    [Reactive] private bool _isEngineerDebugMode;
    [Reactive] private bool _allowOsFolderBrowse;
    [Reactive] private int _operatorSessionIdleMinutes = 240;
    [Reactive] private int _operatorSessionIdleWarnPercent = 80;
    [Reactive] private bool _requireDutConfirmEveryRun;
    [Reactive] private int _runRetentionDays = 30;
    [Reactive] private int _runRetentionMaxRuns = 500;
    [Reactive] private int _clockSkewWarnThresholdMinutes = AppSettings.DefaultClockSkewWarnThresholdMinutes;
    [Reactive] private string _ntpHost = string.Empty;
    [Reactive] private string _exportDirectory = string.Empty;
    [Reactive] private bool _preferRemovableExport = true;
    [Reactive] private double _dataFreeSpaceWarnGb = 2;
    [Reactive] private double _dataFreeSpaceCriticalGb = 0.5;
    [Reactive] private string _dataDirectory = string.Empty;
    [Reactive] private string _status = string.Empty;
    [Reactive] private bool _isBusy;
    [Reactive] private OpenTapPackageInfo? _selectedPackage;
    [Reactive] private OpenTapPluginDirectoryInfo? _selectedPluginDirectory;
    [Reactive] private bool _useMockVisaReadOnly;
    [Reactive] private bool _logMinimumLevelReadOnly;
    [Reactive] private bool _enableOsEventSinkReadOnly;
    [Reactive] private bool _enableSyslogOnUnixReadOnly;
    [Reactive] private bool _syslogHostReadOnly;
    [Reactive] private bool _syslogPortReadOnly;
    [Reactive] private bool _plotRefreshHzReadOnly;
    [Reactive] private bool _themePreferenceReadOnly;
    [Reactive] private bool _embedPlotsInReportReadOnly;
    [Reactive] private bool _exportOpenTapResultsReadOnly;
    [Reactive] private bool _traceInstrumentIoReadOnly;
    [Reactive] private bool _showDutHistoryOnRunReadOnly;
    [Reactive] private bool _isEngineerDebugModeReadOnly;
    [Reactive] private bool _operatorSessionIdleMinutesReadOnly;
    [Reactive] private bool _operatorSessionIdleWarnPercentReadOnly;
    [Reactive] private bool _requireDutConfirmEveryRunReadOnly;
    [Reactive] private bool _runRetentionDaysReadOnly;
    [Reactive] private bool _runRetentionMaxRunsReadOnly;
    [Reactive] private bool _clockSkewWarnThresholdMinutesReadOnly;
    [Reactive] private bool _ntpHostReadOnly;
    [Reactive] private bool _exportDirectoryReadOnly;
    [Reactive] private bool _preferRemovableExportReadOnly;
    [Reactive] private bool _dataFreeSpaceWarnGbReadOnly;
    [Reactive] private bool _dataFreeSpaceCriticalGbReadOnly;

    private void RefreshProvenance()
    {
        ProvenanceRows.Clear();
        foreach (var row in _settingsStore.Provenance.OrderBy(p => p.Key, StringComparer.OrdinalIgnoreCase))
        {
            ProvenanceRows.Add(new SettingProvenanceRow
            {
                Key = row.Key,
                EffectiveValue = row.EffectiveValue,
                Source = row.Source.ToString(),
                SourceDetail = row.SourceDetail ?? string.Empty,
            });
        }
    }

    private void RefreshPackages()
    {
        Packages.Clear();
        PluginDirectories.Clear();
        try
        {
            foreach (var pkg in _hostCatalog.ListInstalledPackages()) Packages.Add(pkg);
            foreach (var dir in _hostCatalog.ListPluginDirectories()) PluginDirectories.Add(dir);
        }
        catch (Exception error)
        {
            // Not loaded: opening Settings again retries.
            _packagesLoaded = false;
            Packages.Clear();
            Status = "Instrument package list unavailable. " + error.Message;
            return;
        }

        _packagesLoaded = true;
        Status = "Instrument package list refreshed.";
    }

    private async Task CopySelectedPathAsync()
    {
        var path = ResolveSelectedPath();
        if (string.IsNullOrWhiteSpace(path))
        {
            Status = "Select a package or plugin directory first.";
            return;
        }

        if (CopyTextAsync is null)
        {
            Status = "Clipboard is not available in this host.";
            return;
        }

        try
        {
            await CopyTextAsync(path);
            Status = $"Copied path: {path}";
        }
        catch (Exception ex)
        {
            Status = $"Copy failed: {ex.Message}";
        }
    }

    private async Task CopyDiagnosticsAsync()
    {
        if (CopyTextAsync is null)
        {
            Status = "Clipboard is not available in this host.";
            return;
        }

        var sb = new StringBuilder();
        _ = sb.AppendLine(_buildInfo.FormatSupportBlock(DataDirectory));
        _ = sb.AppendLine($"Hardware interlock: {SafetyInterlockStatus}");
        _ = sb.AppendLine("OpenTAP worker: killable child process");
        if (ShellAppSummaries.Count > 0)
        {
            _ = sb.AppendLine("Shell applications:");
            foreach (var summary in ShellAppSummaries)
            {
                _ = sb.AppendLine(summary);
            }
        }
        _ = sb.AppendLine();
        var catalog = ProgramCatalog.SelfCheck();
        if (catalog.Count == 0)
        {
            _ = sb.AppendLine("Catalog self-check: ok");
        }
        else
        {
            _ = sb.AppendLine("Program catalog:");
            foreach (var warning in catalog)
            {
                _ = sb.AppendLine(warning);
            }
        }

        _ = sb.AppendLine();
        _ = sb.AppendLine("Key\tEffectiveValue\tSource\tSourceDetail");
        foreach (var row in ProvenanceRows)
        {
            _ = sb.Append(row.Key).Append('\t')
                .Append(row.EffectiveValue).Append('\t')
                .Append(row.Source).Append('\t')
                .Append(row.SourceDetail).AppendLine();
        }

        try
        {
            await CopyTextAsync(sb.ToString());
            Status = "Copied diagnostics support block.";
        }
        catch (Exception ex)
        {
            Status = $"Copy failed: {ex.Message}";
        }
    }

    private void OpenSelectedFolder()
    {
        if (!AllowOsFolderBrowse)
        {
            Status = "Open folder is disabled. Enable AllowOsFolderBrowse or Engineer debug, or use Copy path.";
            return;
        }

        var path = ResolveSelectedPath();
        if (string.IsNullOrWhiteSpace(path))
        {
            Status = "Select a package or plugin directory first.";
            return;
        }

        try
        {
            OpenFolder(path);
            Status = $"Opened: {path}";
        }
        catch (Exception ex)
        {
            Status = $"Open folder failed (locked appliance?): {ex.Message}";
        }
    }

    private void OpenCrashesFolder()
    {
        if (!AllowOsFolderBrowse)
        {
            Status = "Open folder is disabled. Use Copy path or export a support bundle from Home.";
            return;
        }

        try
        {
            var root = string.IsNullOrWhiteSpace(_settingsStore.AppSettings.CrashDirectory)
                ? Path.Combine(_settingsStore.RootDirectory, "crashes")
                : _settingsStore.AppSettings.CrashDirectory;
            _ = Directory.CreateDirectory(root);
            OpenFolder(root);
            Status = $"Opened crashes: {root}";
        }
        catch (Exception ex)
        {
            Status = $"Open crashes folder failed: {ex.Message}";
        }
    }

    private string? ResolveSelectedPath()
        => SelectedPackage?.Path ?? SelectedPluginDirectory?.Path;

    private static void OpenFolder(string path)
    {
        _ = Process.Start(new ProcessStartInfo
        {
            FileName = path,
            UseShellExecute = true,
        });
    }

    public ElectricalShutdownViewModel ElectricalShutdown { get; }
}
