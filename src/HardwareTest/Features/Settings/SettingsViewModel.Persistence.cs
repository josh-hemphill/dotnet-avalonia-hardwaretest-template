using System;
using System.Globalization;
using System.Threading.Tasks;
using HardwareTest.Core.Hardware;
using HardwareTest.Core.Settings;
using HardwareTest.Core.StationHealth;
using HardwareTest.Core.Time;
using HardwareTest.UiThreading;

namespace HardwareTest.Features.Settings;

public partial class SettingsViewModel
{
    private async Task SaveAsync(bool saveNativeGpibEndpoints = false)
    {
        var started = false;
        List<NativeGpibEndpoint>? nativeEndpoints = null;
        ReportPlotPolicy? plotPolicy = null;
        List<StationSerialEndpoint>? serial = null;
        await UiDispatch.RunAsync(() =>
        {
            if (IsBusy) return;
            if (saveNativeGpibEndpoints && CanEditNativeGpibEndpoints)
            {
                var endpoints = NativeGpibEndpoints.Select(endpoint => endpoint.ToEndpoint()).ToList();
                try
                {
                    OpenTap.Host.OpenTapHostCatalog.ValidateNativeGpibEndpoints(endpoints);
                }
                catch (Exception error) when (error is ArgumentException or InvalidDataException)
                {
                    Status = error.Message;
                    return;
                }

                if (!_settingsStore.AppSettings.NativeGpibEndpoints.SequenceEqual(endpoints))
                    nativeEndpoints = endpoints;
            }
            if (saveNativeGpibEndpoints && CanEditSerialEndpoints)
            {
                try
                {
                    var endpoints = StationSerialEndpoint.Canonicalize(SerialEndpoints.Select(row => row.ToEndpoint()),
                        allowMock: UseMockVisa && HasApprovedNativeGpibSimulation);
                    if (!(_settingsStore.AppSettings.SerialEndpoints ?? []).SequenceEqual(endpoints)) serial = [.. endpoints];
                }
                catch (Exception error) when (error is ArgumentException or InvalidDataException)
                {
                    Status = error.Message;
                    return;
                }
            }
            if (saveNativeGpibEndpoints && _settingsStore.SettingsSchemaWarning is null)
            {
                var settings = _settingsStore.AppSettings;
                var plotCap = settings.ReportTypedPlotCap;
                if (CanEditReportTypedPlotCap && !TryReadTypedPlotCap(out plotCap))
                {
                    Status = $"Enter a report plot limit between 0 and {ReportPlotPolicy.MaximumTypedCap}.";
                    return;
                }
                plotPolicy = new(EmbedPlotsInReportReadOnly ? settings.EmbedPlotsInReport : EmbedPlotsInReport, plotCap,
                    CanEditReportLogFrequency ? ReportLogFrequency : settings.ReportLogFrequency,
                    CanEditAcceptancePlotPriority ? PrioritizeAcceptanceReportPlots : settings.PrioritizeAcceptanceReportPlots);
            }
            IsBusy = true;
            started = true;
        }, UiScheduler).ConfigureAwait(false);
        if (!started) return;
        try
        {
            await SaveCoreAsync(nativeEndpoints, plotPolicy, serial);
        }
        finally
        {
            await UiDispatch.RunAsync(() => IsBusy = false, UiScheduler).ConfigureAwait(false);
        }
    }

    private async Task SaveCoreAsync(List<NativeGpibEndpoint>? nativeEndpoints, ReportPlotPolicy? plotPolicy, List<StationSerialEndpoint>? serial)
    {
        var s = _settingsStore.AppSettings;
        string? visaApplyStatus = null;
        var visaRefused = false;
        await UiDispatch.RunAsync(() =>
        {
            _operatorSession?.TouchActivity();
            if (!UseMockVisaReadOnly)
            {
                if (_visaModeController is not null && UseMockVisa != _visaModeController.EffectiveUseMockVisa)
                {
                    if (_visaModeController.TryApply(UseMockVisa, out var applyMsg))
                    {
                        visaApplyStatus = applyMsg;
                        s.UseMockVisa = UseMockVisa;
                    }
                    else
                    {
                        visaRefused = true;
                        visaApplyStatus = applyMsg;
                        var effective = _visaModeController.EffectiveUseMockVisa;
                        s.UseMockVisa = effective;
                        UseMockVisa = effective;
                    }
                }
                else
                {
                    s.UseMockVisa = UseMockVisa;
                }
            }

            if (!LogMinimumLevelReadOnly)
            {
                s.LogMinimumLevel = NormalizeLogLevel(LogMinimumLevel);
            }

            if (!EnableOsEventSinkReadOnly)
            {
                s.EnableOsEventSink = EnableOsEventSink;
            }

            if (!EnableSyslogOnUnixReadOnly)
            {
                s.EnableSyslogOnUnix = EnableSyslogOnUnix;
            }

            if (!SyslogHostReadOnly)
            {
                s.SyslogHost = SyslogHost;
            }

            if (!SyslogPortReadOnly)
            {
                s.SyslogPort = SyslogPort;
            }

            if (!PlotRefreshHzReadOnly)
            {
                s.PlotRefreshHz = PlotRefreshHz;
            }

            if (!ThemePreferenceReadOnly)
            {
                s.ThemePreference = ThemePreference;
            }

            if (plotPolicy is null && !EmbedPlotsInReportReadOnly && s.EmbedPlotsInReport != EmbedPlotsInReport)
            {
                s.EmbedPlotsInReport = EmbedPlotsInReport;
            }

            if (!ExportOpenTapResultsReadOnly)
            {
                s.ExportOpenTapResults = ExportOpenTapResults;
            }

            if (!ShowDutHistoryOnRunReadOnly)
            {
                s.ShowDutHistoryOnRun = ShowDutHistoryOnRun;
            }

            if (!IsEngineerDebugModeReadOnly)
            {
                s.IsEngineerDebugMode = IsEngineerDebugMode;
            }

            if (!OperatorSessionIdleMinutesReadOnly)
            {
                s.OperatorSessionIdleMinutes = OperatorSessionIdle.ClampMinutes(OperatorSessionIdleMinutes);
            }

            if (!OperatorSessionIdleWarnPercentReadOnly)
            {
                s.OperatorSessionIdleWarnPercent =
                    OperatorSessionIdle.ClampWarnPercent(OperatorSessionIdleWarnPercent);
            }

            if (!RequireDutConfirmEveryRunReadOnly)
            {
                s.RequireDutConfirmEveryRun = RequireDutConfirmEveryRun;
            }

            if (!RunRetentionDaysReadOnly)
            {
                s.RunRetentionDays = Math.Max(0, RunRetentionDays);
            }

            if (!RunRetentionMaxRunsReadOnly)
            {
                s.RunRetentionMaxRuns = Math.Max(0, RunRetentionMaxRuns);
            }

            if (!ClockSkewWarnThresholdMinutesReadOnly)
            {
                s.ClockSkewWarnThresholdMinutes = ClockSkew.ClampThresholdMinutes(ClockSkewWarnThresholdMinutes);
            }

            if (!NtpHostReadOnly)
            {
                s.NtpHost = NtpHost?.Trim() ?? string.Empty;
            }

            if (!StationHealthGateOverrideReadOnly)
            {
                var pin = StationHealthGateOverride?.Trim() ?? string.Empty;
                s.StationHealthGateOverride = StationHealthGateOverrides.IsKnown(pin) ? pin : string.Empty;
            }

            if (!ExportDirectoryReadOnly)
            {
                s.ExportDirectory = ExportDirectory?.Trim() ?? string.Empty;
            }

            if (!PreferRemovableExportReadOnly)
            {
                s.PreferRemovableExport = PreferRemovableExport;
            }

            if (!DataFreeSpaceWarnGbReadOnly)
            {
                s.DataFreeSpaceWarnBytes = GbToBytes(DataFreeSpaceWarnGb);
            }

            if (!DataFreeSpaceCriticalGbReadOnly)
            {
                s.DataFreeSpaceCriticalBytes = GbToBytes(DataFreeSpaceCriticalGb);
            }

            ApplyCredentialSettings(s);
        }, UiScheduler).ConfigureAwait(false);

        var previousEndpoints = s.NativeGpibEndpoints;
        var previousSerial = s.SerialEndpoints;
        if (serial is not null) s.SerialEndpoints = serial;
        var previousPlotPolicy = s.PlotOverrides;
        if (plotPolicy is not null) ApplyReportPlotPolicy(s, plotPolicy);
        if (nativeEndpoints is not null) s.NativeGpibEndpoints = nativeEndpoints;
        var persisted = false;
        try
        {
            await _settingsStore.SaveAppSettingsAsync().ConfigureAwait(false);
            persisted = _settingsStore.IsSettingsWritable;
        }
        finally
        {
            if (nativeEndpoints is not null && !persisted) s.NativeGpibEndpoints = previousEndpoints;
            if (serial is not null && !persisted) s.SerialEndpoints = previousSerial;
            if (plotPolicy is not null && !persisted) s.PlotOverrides = previousPlotPolicy;
        }
        await UiDispatch.RunAsync(() =>
        {
            ThemeApplier.Apply(s);
            AllowOsFolderBrowse = s.AllowOsFolderBrowse || s.IsEngineerDebugMode;
            RefreshProvenance();
            if (!_settingsStore.IsSettingsWritable)
            {
                Status = $"Could not write settings.json ({_settingsStore.LastPersistenceError}). Continuing in memory.";
                return;
            }

            Status = visaRefused && visaApplyStatus is not null
                ? visaApplyStatus
                : visaApplyStatus is not null
                    ? $"Saved at {FormatSavedAt()}. {visaApplyStatus}"
                    : $"Saved at {FormatSavedAt()}. Restart may be required for logging sink changes.";
            if (nativeEndpoints is not null || serial is not null) Status += " Restart Operator to apply station endpoint changes.";
        }, UiScheduler).ConfigureAwait(false);
    }

    private static void ApplyReportPlotPolicy(AppSettings settings, ReportPlotPolicy policy)
    {
        if (settings.EmbedPlotsInReport != policy.EmbedPlots) settings.EmbedPlotsInReport = policy.EmbedPlots;
        if (settings.ReportTypedPlotCap != policy.TypedCap) settings.ReportTypedPlotCap = policy.TypedCap;
        if (settings.ReportLogFrequency != policy.LogFrequency) settings.ReportLogFrequency = policy.LogFrequency;
        if (settings.PrioritizeAcceptanceReportPlots != policy.PrioritizeAcceptance) settings.PrioritizeAcceptanceReportPlots = policy.PrioritizeAcceptance;
    }

    /// Whole seconds only — culture `T` can include fractional seconds and reflow the sticky Save row.
    internal static string FormatSavedAt(DateTimeOffset? now = null)
        => (now ?? DateTimeOffset.Now).ToString("HH:mm:ss", CultureInfo.InvariantCulture);

    private static double BytesToGb(long bytes)
        => Math.Round(bytes / (1024d * 1024d * 1024d), 2, MidpointRounding.AwayFromZero);

    private static long GbToBytes(double gb)
        => (long)Math.Round(Math.Max(0, gb) * 1024d * 1024d * 1024d, MidpointRounding.AwayFromZero);

    private bool IsPropertyOverridden(string? propertyName)
        => propertyName switch
        {
            nameof(UseMockVisa) => UseMockVisaReadOnly,
            nameof(LogMinimumLevel) => LogMinimumLevelReadOnly,
            nameof(EnableOsEventSink) => EnableOsEventSinkReadOnly,
            nameof(EnableSyslogOnUnix) => EnableSyslogOnUnixReadOnly,
            nameof(SyslogHost) => SyslogHostReadOnly,
            nameof(SyslogPort) => SyslogPortReadOnly,
            nameof(PlotRefreshHz) => PlotRefreshHzReadOnly,
            nameof(ThemePreference) => ThemePreferenceReadOnly,
            nameof(EmbedPlotsInReport) => EmbedPlotsInReportReadOnly,
            nameof(ExportOpenTapResults) => ExportOpenTapResultsReadOnly,
            nameof(ShowDutHistoryOnRun) => ShowDutHistoryOnRunReadOnly,
            nameof(IsEngineerDebugMode) => IsEngineerDebugModeReadOnly,
            nameof(OperatorSessionIdleMinutes) => OperatorSessionIdleMinutesReadOnly,
            nameof(OperatorSessionIdleWarnPercent) => OperatorSessionIdleWarnPercentReadOnly,
            nameof(RequireDutConfirmEveryRun) => RequireDutConfirmEveryRunReadOnly,
            nameof(RunRetentionDays) => RunRetentionDaysReadOnly,
            nameof(RunRetentionMaxRuns) => RunRetentionMaxRunsReadOnly,
            nameof(ClockSkewWarnThresholdMinutes) => ClockSkewWarnThresholdMinutesReadOnly,
            nameof(NtpHost) => NtpHostReadOnly,
            nameof(StationHealthGateOverride) => StationHealthGateOverrideReadOnly,
            nameof(ExportDirectory) => ExportDirectoryReadOnly,
            nameof(PreferRemovableExport) => PreferRemovableExportReadOnly,
            nameof(DataFreeSpaceWarnGb) => DataFreeSpaceWarnGbReadOnly,
            nameof(DataFreeSpaceCriticalGb) => DataFreeSpaceCriticalGbReadOnly,
            nameof(UseMockOperatorCredential) => UseMockOperatorCredentialReadOnly,
            nameof(RequireCredentialForOperator) => RequireCredentialForOperatorReadOnly,
            nameof(RequireAttestationBeforeExport) => RequireAttestationBeforeExportReadOnly,
            nameof(AllowPresenceInLieuOfSigning) => AllowPresenceInLieuOfSigningReadOnly,
            nameof(ProbeBadgeWhenTechnicianFocused) => ProbeBadgeWhenTechnicianFocusedReadOnly,
            _ => false,
        };

    private static string NormalizeLogLevel(string? level)
    {
        var value = string.IsNullOrWhiteSpace(level) ? "Information" : level.Trim();
        return value switch
        {
            "Verbose" or "Debug" or "Information" or "Warning" or "Error" or "Fatal" => value,
            _ => "Information",
        };
    }
}
