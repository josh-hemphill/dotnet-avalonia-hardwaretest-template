using System.Collections;
using System.Globalization;
using System.Reflection;
using System.Text;
using Microsoft.Extensions.Configuration;

namespace HardwareTest.Core.Settings;

/// Hand-written env/CLI binder for AppSettings (no Microsoft.Extensions.Configuration).
/// Precedence is applied by the caller: defaults → file → Environment → CommandLine.
public static class AppSettingsEnvironmentBinder
{
    private const int MaxIndexedListEntries = 1024;
    public const string EnvPrefix = "HARDWARETEST_";
    public const string OpenTapPluginDirectoriesEnv = "HARDWARETEST_OPEN_TAP_PLUGIN_DIRECTORIES";

    public static IReadOnlyList<SettingBinding> Bindings { get; } = BuildBindings();

    public static IReadOnlyDictionary<string, string> ReadEnvironment(IDictionary? env = null)
    {
        env ??= Environment.GetEnvironmentVariables();
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (SettingBinding binding in Bindings)
        {
            if (binding.EnvNames.Count == 0)
            {
                continue;
            }

            foreach (var envName in binding.EnvNames)
            {
                var raw = GetEnv(env, envName);
                if (raw is null)
                {
                    continue;
                }

                map[binding.Key] = raw;
                break;
            }
        }

        // Indexed current station-overlay and plugin-directory overrides.
        foreach (DictionaryEntry entry in env)
        {
            var name = entry.Key?.ToString();
            if (name is null
                || !name.StartsWith(EnvPrefix, StringComparison.OrdinalIgnoreCase)
                || entry.Value is null)
            {
                continue;
            }

            if (TryMapIndexedEnv(name, out var key))
            {
                map[key] = Convert.ToString(entry.Value, CultureInfo.InvariantCulture) ?? string.Empty;
            }
        }

        return map;
    }

    public static void Apply(
        AppSettings settings,
        IList<SettingProvenance> provenance,
        SettingSource source,
        IReadOnlyDictionary<string, string> values,
        Action<string>? warn = null)
    {
        foreach (var binding in Bindings)
        {
            if (!values.TryGetValue(binding.Key, out var raw) || raw is null)
            {
                continue;
            }

            if (!binding.TryApply(settings, raw, out var effective, out var error))
            {
                warn?.Invoke(
                    $"Ignoring {source} value for '{binding.Key}' from {Describe(source, binding)}: {error}");
                continue;
            }

            UpsertProvenance(
                provenance,
                binding.Key,
                effective,
                source,
                raw,
                Describe(source, binding));
        }

        ApplyIndexedLists(settings, provenance, source, values, warn);
    }

    public static string FormatEffective(AppSettings settings, string key)
    {
        var binding = Bindings.FirstOrDefault(b => string.Equals(b.Key, key, StringComparison.OrdinalIgnoreCase));
        return binding?.Format(settings) ?? string.Empty;
    }

    public static bool IsOverridden(IReadOnlyList<SettingProvenance> provenance, string key)
        => provenance.Any(p =>
            string.Equals(p.Key, key, StringComparison.OrdinalIgnoreCase)
            && p.Source is SettingSource.Environment or SettingSource.CommandLine);

    public static bool IsListOverridden(IReadOnlyList<SettingProvenance> provenance, string listKey)
        => provenance.Any(p =>
            (string.Equals(p.Key, listKey, StringComparison.OrdinalIgnoreCase)
             || p.Key.StartsWith(listKey + "[", StringComparison.OrdinalIgnoreCase)
             || p.Key.StartsWith(listKey + ".", StringComparison.OrdinalIgnoreCase))
            && p.Source is SettingSource.Environment or SettingSource.CommandLine);

    private static string Describe(SettingSource source, SettingBinding binding)
        => source switch
        {
            SettingSource.Environment => binding.EnvNames.FirstOrDefault() ?? binding.Key,
            SettingSource.CommandLine => binding.CliNames.FirstOrDefault() ?? binding.Key,
            SettingSource.SettingsFile => "settings.json",
            _ => "default",
        };

    private static void UpsertProvenance(
        IList<SettingProvenance> provenance,
        string key,
        string effective,
        SettingSource source,
        string? raw,
        string? detail)
    {
        for (var i = 0; i < provenance.Count; i++)
        {
            if (!string.Equals(provenance[i].Key, key, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            provenance[i] = new SettingProvenance
            {
                Key = key,
                EffectiveValue = effective,
                Source = source,
                RawValue = raw,
                SourceDetail = detail,
            };
            return;
        }

        provenance.Add(new SettingProvenance
        {
            Key = key,
            EffectiveValue = effective,
            Source = source,
            RawValue = raw,
            SourceDetail = detail,
        });
    }

    private static string? GetEnv(IDictionary env, string name)
    {
        foreach (DictionaryEntry entry in env)
        {
            if (entry.Key is string key
                && string.Equals(key, name, StringComparison.OrdinalIgnoreCase)
                && entry.Value is not null)
            {
                return Convert.ToString(entry.Value, CultureInfo.InvariantCulture);
            }
        }

        return null;
    }

    private static bool TryMapIndexedEnv(string envName, out string key)
    {
        key = string.Empty;
        // HARDWARETEST_PLAN_SLOT_OVERRIDES__0__SLOT_NAME → PlanSlotOverrides[0].SlotName
        var body = envName[EnvPrefix.Length..];
        var parts = body.Split("__", StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (parts.Length < 2 || !int.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out _))
        {
            return false;
        }

        var list = SnakeToPascal(parts[0]);
        if (list is not ("PlanSlotOverrides" or "PlanParameterOverrides"
            or "OpenTapPluginDirectories"))
        {
            return false;
        }

        if (list == "OpenTapPluginDirectories" && parts.Length == 2)
        {
            key = $"OpenTapPluginDirectories[{parts[1]}]";
            return true;
        }

        if (parts.Length < 3)
        {
            return false;
        }

        key = $"{list}[{parts[1]}].{SnakeToPascal(parts[2])}";
        return true;
    }

    private static string SnakeToPascal(string snake)
    {
        var parts = snake.Split('_', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var sb = new StringBuilder();
        foreach (var part in parts)
        {
            if (part.Length == 0)
            {
                continue;
            }

            _ = sb.Append(char.ToUpperInvariant(part[0]));
            if (part.Length > 1)
            {
                _ = sb.Append(part[1..].ToLowerInvariant());
            }
        }

        return sb.ToString();
    }

    private static void ApplyIndexedLists(
        AppSettings settings,
        IList<SettingProvenance> provenance,
        SettingSource source,
        IReadOnlyDictionary<string, string> values,
        Action<string>? warn)
    {
        foreach (var (mapKey, raw) in values)
        {
            var open = mapKey.IndexOf('[');
            var close = mapKey.IndexOf(']');
            var dot = mapKey.IndexOf('.', close + 1);
            if (open <= 0 || close <= open
                || !int.TryParse(mapKey[(open + 1)..close], NumberStyles.Integer, CultureInfo.InvariantCulture, out var index))
            {
                continue;
            }

            if (index is < 0 or >= MaxIndexedListEntries)
            {
                warn?.Invoke($"Ignoring {source} value for '{mapKey}': list index is out of range.");
                continue;
            }

            var listName = mapKey[..open];
            var listProperty = typeof(AppSettings).GetProperty(
                listName,
                BindingFlags.Instance | BindingFlags.Public | BindingFlags.IgnoreCase);
            if (listProperty?.GetValue(settings) is not IList target
                || !listProperty.PropertyType.IsGenericType)
            {
                continue;
            }

            var itemType = listProperty.PropertyType.GetGenericArguments()[0];
            while (target.Count <= index)
            {
                _ = target.Add(itemType == typeof(string) ? string.Empty : Activator.CreateInstance(itemType));
            }

            try
            {
                if (itemType == typeof(string) && dot < 0)
                {
                    target[index] = raw;
                }
                else
                {
                    if (dot <= close || target[index] is not { } item)
                    {
                        continue;
                    }

                    var propertyName = mapKey[(dot + 1)..];
                    var property = itemType.GetProperty(
                        propertyName,
                        BindingFlags.Instance | BindingFlags.Public | BindingFlags.IgnoreCase);
                    if (property is null || !property.CanWrite)
                    {
                        warn?.Invoke($"Ignoring {source} value for '{mapKey}': unknown setting path.");
                        continue;
                    }

                    property.SetValue(item, SettingBinding.ConvertValue(property.PropertyType, raw));
                }

                UpsertProvenance(provenance, mapKey, raw, source, raw, mapKey);
            }
            catch (InvalidOperationException)
            {
                warn?.Invoke($"Ignoring {source} value for '{mapKey}': could not parse '{raw}'.");
            }
        }
    }

    private static IReadOnlyList<SettingBinding> BuildBindings()
        =>
        [
            SettingBinding.String(
                "DataDirectory",
                s => s.DataDirectory,
                (s, v) => s.DataDirectory = v,
                env: ["HARDWARETEST_DATA_DIRECTORY"],
                cli: ["--data-directory"]),
            SettingBinding.Bool(
                "UseMockVisa",
                s => s.UseMockVisa,
                (s, v) => s.UseMockVisa = v,
                env: ["HARDWARETEST_USE_MOCK_VISA"],
                cli: ["--mock-visa"]),
            SettingBinding.String(
                "LogMinimumLevel",
                s => s.LogMinimumLevel,
                (s, v) => s.LogMinimumLevel = v,
                env: ["HARDWARETEST_LOG_MINIMUM_LEVEL"],
                cli: ["--log-level"]),
            SettingBinding.Bool(
                "EnableOsEventSink",
                s => s.EnableOsEventSink,
                (s, v) => s.EnableOsEventSink = v,
                env: ["HARDWARETEST_ENABLE_OS_EVENT_SINK"],
                cli: ["--enable-os-event-sink"]),
            SettingBinding.Bool(
                "EnableSyslogOnUnix",
                s => s.EnableSyslogOnUnix,
                (s, v) => s.EnableSyslogOnUnix = v,
                env: ["HARDWARETEST_ENABLE_SYSLOG_ON_UNIX"],
                cli: ["--enable-syslog"]),
            SettingBinding.String(
                "SyslogHost",
                s => s.SyslogHost ?? string.Empty,
                (s, v) => s.SyslogHost = v,
                env: ["HARDWARETEST_SYSLOG_HOST"],
                cli: ["--syslog-host"]),
            SettingBinding.Int(
                "SyslogPort",
                s => s.SyslogPort,
                (s, v) => s.SyslogPort = v,
                env: ["HARDWARETEST_SYSLOG_PORT"],
                cli: ["--syslog-port"]),
            SettingBinding.Int(
                "PlotRefreshHz",
                s => s.PlotRefreshHz,
                (s, v) => s.PlotRefreshHz = v,
                env: ["HARDWARETEST_PLOT_REFRESH_HZ"],
                cli: ["--plot-refresh-hz"]),
            SettingBinding.String(
                "ThemePreference",
                s => s.ThemePreference,
                (s, v) => s.ThemePreference = v,
                env: ["HARDWARETEST_THEME_PREFERENCE"],
                cli: ["--theme"]),
            SettingBinding.Bool(
                "EmbedPlotsInReport",
                s => s.EmbedPlotsInReport,
                (s, v) => s.EmbedPlotsInReport = v,
                env: ["HARDWARETEST_EMBED_PLOTS_IN_REPORT"],
                cli: ["--embed-plots"]),
            SettingBinding.Int(
                nameof(AppSettings.ReportTypedPlotCap),
                s => s.ReportTypedPlotCap,
                (s, value) => s.ReportTypedPlotCap = ReportPlotPolicy.ClampTypedCap(value),
                env: ["HARDWARETEST_REPORT_TYPED_PLOT_CAP"],
                cli: ["--report-typed-plot-cap"]),
            SettingBinding.Bool(
                nameof(AppSettings.ReportLogFrequency),
                s => s.ReportLogFrequency,
                (s, value) => s.ReportLogFrequency = value,
                env: ["HARDWARETEST_REPORT_LOG_FREQUENCY"],
                cli: ["--report-log-frequency"]),
            SettingBinding.Bool(
                nameof(AppSettings.PrioritizeAcceptanceReportPlots),
                s => s.PrioritizeAcceptanceReportPlots,
                (s, value) => s.PrioritizeAcceptanceReportPlots = value,
                env: ["HARDWARETEST_PRIORITIZE_ACCEPTANCE_REPORT_PLOTS"],
                cli: ["--prioritize-acceptance-report-plots"]),
            SettingBinding.Bool(
                "ExportOpenTapResults",
                s => s.ExportOpenTapResults,
                (s, v) => s.ExportOpenTapResults = v,
                env: ["HARDWARETEST_EXPORT_OPENTAP_RESULTS"],
                cli: ["--export-opentap-results"]),
            SettingBinding.Bool(
                "ShowDutHistoryOnRun",
                s => s.ShowDutHistoryOnRun,
                (s, v) => s.ShowDutHistoryOnRun = v,
                env: ["HARDWARETEST_SHOW_DUT_HISTORY_ON_RUN"],
                cli: ["--show-dut-history-on-run"]),
            SettingBinding.Int(
                "OperatorSessionIdleMinutes",
                s => s.OperatorSessionIdleMinutes,
                (s, v) => s.OperatorSessionIdleMinutes = OperatorSessionIdle.ClampMinutes(v),
                env: ["HARDWARETEST_OPERATOR_SESSION_IDLE_MINUTES"],
                cli: ["--session-idle-minutes"]),
            SettingBinding.Int(
                "OperatorSessionIdleWarnPercent",
                s => s.OperatorSessionIdleWarnPercent,
                (s, v) => s.OperatorSessionIdleWarnPercent = OperatorSessionIdle.ClampWarnPercent(v),
                env: ["HARDWARETEST_OPERATOR_SESSION_IDLE_WARN_PERCENT"],
                cli: ["--session-idle-warn-percent"]),
            SettingBinding.Bool(
                "RequireDutConfirmEveryRun",
                s => s.RequireDutConfirmEveryRun,
                (s, v) => s.RequireDutConfirmEveryRun = v,
                env: ["HARDWARETEST_REQUIRE_DUT_CONFIRM_EVERY_RUN"],
                cli: ["--require-dut-confirm-every-run"]),
            SettingBinding.Bool(
                "UseMockOperatorCredential",
                s => s.UseMockOperatorCredential,
                (s, v) => s.UseMockOperatorCredential = v,
                env: ["HARDWARETEST_USE_MOCK_OPERATOR_CREDENTIAL"],
                cli: ["--mock-operator-credential"]),
            SettingBinding.PhysicalBackend(
                "PhysicalSigningBackend",
                env: ["HARDWARETEST_PHYSICAL_SIGNING_BACKEND"],
                cli: ["--physical-signing-backend"]),
            SettingBinding.String(
                "Pkcs11LibraryPath",
                s => s.Pkcs11LibraryPath,
                (s, v) => s.Pkcs11LibraryPath = v,
                env: ["HARDWARETEST_PKCS11_LIBRARY"],
                cli: ["--pkcs11-library"]),
            SettingBinding.Bool(
                "RequireCredentialForOperator",
                s => s.RequireCredentialForOperator,
                (s, v) => s.RequireCredentialForOperator = v,
                env: ["HARDWARETEST_REQUIRE_CREDENTIAL_FOR_OPERATOR"],
                cli: ["--require-credential-for-operator"]),
            SettingBinding.Bool(
                "RequireAttestationBeforeExport",
                s => s.RequireAttestationBeforeExport,
                (s, v) => s.RequireAttestationBeforeExport = v,
                env: ["HARDWARETEST_REQUIRE_ATTESTATION_BEFORE_EXPORT"],
                cli: ["--require-attestation-before-export"]),
            SettingBinding.StringList(
                "ApprovedReportSignerThumbprints",
                s => s.ApprovedReportSignerThumbprints ?? [],
                (s, v) => s.ApprovedReportSignerThumbprints = v,
                env: ["HARDWARETEST_APPROVED_REPORT_SIGNER_THUMBPRINTS"],
                cli: ["--approved-report-signer-thumbprints"],
                usePathSeparator: false),
            SettingBinding.Bool(
                "AllowPresenceInLieuOfSigning",
                s => s.AllowPresenceInLieuOfSigning,
                (s, v) => s.AllowPresenceInLieuOfSigning = v,
                env: ["HARDWARETEST_ALLOW_PRESENCE_IN_LIEU_OF_SIGNING"],
                cli: ["--allow-presence-in-lieu-of-signing"]),
            SettingBinding.Bool(
                "ProbeBadgeWhenTechnicianFocused",
                s => s.ProbeBadgeWhenTechnicianFocused,
                (s, v) => s.ProbeBadgeWhenTechnicianFocused = v,
                env: ["HARDWARETEST_PROBE_BADGE_WHEN_TECHNICIAN_FOCUSED"],
                cli: ["--probe-badge-when-technician-focused"]),
            SettingBinding.Bool(
                "IsEngineerDebugMode",
                s => s.IsEngineerDebugMode,
                (s, v) => s.IsEngineerDebugMode = v,
                env: ["HARDWARETEST_ENGINEER_DEBUG"],
                cli: ["--engineer-debug"]),
            SettingBinding.StringList(
                "OpenTapPluginDirectories",
                s => s.OpenTapPluginDirectories,
                (s, v) => s.OpenTapPluginDirectories = v,
                env: [OpenTapPluginDirectoriesEnv],
                cli: ["--opentap-plugin-dirs"]),
            SettingBinding.String(
                "ReportTemplateName",
                s => s.ReportTemplateName,
                (s, v) => s.ReportTemplateName = v,
                env: ["HARDWARETEST_REPORT_TEMPLATE_NAME"],
                cli: ["--report-template"]),
            SettingBinding.Bool(
                "CrashEnabled",
                s => s.CrashEnabled,
                (s, v) => s.CrashEnabled = v,
                env: ["HARDWARETEST_CRASH_ENABLED"],
                cli: ["--crash-enabled"]),
            SettingBinding.String(
                "CrashDirectory",
                s => s.CrashDirectory,
                (s, v) => s.CrashDirectory = v,
                env: ["HARDWARETEST_CRASH_DIRECTORY"],
                cli: ["--crash-directory"]),
            SettingBinding.Int(
                "CrashRetentionCount",
                s => s.CrashRetentionCount,
                (s, v) => s.CrashRetentionCount = v,
                env: ["HARDWARETEST_CRASH_RETENTION_COUNT"],
                cli: ["--crash-retention"]),
            SettingBinding.Bool(
                "RedactIdentifiersInDiagnostics",
                s => s.RedactIdentifiersInDiagnostics,
                (s, v) => s.RedactIdentifiersInDiagnostics = v,
                env: ["HARDWARETEST_REDACT_IDENTIFIERS"],
                cli: ["--redact-identifiers"]),
            SettingBinding.String(
                "ExportDirectory",
                s => s.ExportDirectory,
                (s, v) => s.ExportDirectory = v,
                env: ["HARDWARETEST_EXPORT_DIRECTORY"],
                cli: ["--export-directory"]),
            SettingBinding.Bool(
                "PreferRemovableExport",
                s => s.PreferRemovableExport,
                (s, v) => s.PreferRemovableExport = v,
                env: ["HARDWARETEST_PREFER_REMOVABLE_EXPORT"],
                cli: ["--prefer-removable-export"]),
            SettingBinding.Int(
                "RunRetentionDays",
                s => s.RunRetentionDays,
                (s, v) => s.RunRetentionDays = v,
                env: ["HARDWARETEST_RUN_RETENTION_DAYS"],
                cli: ["--run-retention-days"]),
            SettingBinding.Int(
                "RunRetentionMaxRuns",
                s => s.RunRetentionMaxRuns,
                (s, v) => s.RunRetentionMaxRuns = v,
                env: ["HARDWARETEST_RUN_RETENTION_MAX_RUNS"],
                cli: ["--run-retention-max-runs"]),
            SettingBinding.Long(
                "DataFreeSpaceWarnBytes",
                s => s.DataFreeSpaceWarnBytes,
                (s, v) => s.DataFreeSpaceWarnBytes = v,
                env: ["HARDWARETEST_DATA_FREE_SPACE_WARN_BYTES"],
                cli: ["--data-free-space-warn-bytes"]),
            SettingBinding.Long(
                "DataFreeSpaceCriticalBytes",
                s => s.DataFreeSpaceCriticalBytes,
                (s, v) => s.DataFreeSpaceCriticalBytes = v,
                env: ["HARDWARETEST_DATA_FREE_SPACE_CRITICAL_BYTES"],
                cli: ["--data-free-space-critical-bytes"]),
            SettingBinding.Bool(
                "AllowOsFolderBrowse",
                s => s.AllowOsFolderBrowse,
                (s, v) => s.AllowOsFolderBrowse = v,
                env: ["HARDWARETEST_ALLOW_OS_FOLDER_BROWSE"],
                cli: ["--allow-os-folder-browse"]),
            SettingBinding.Int(
                "OpenTapWorkerKillTimeoutMilliseconds",
                s => s.OpenTapWorkerKillTimeoutMilliseconds,
                (s, v) => s.OpenTapWorkerKillTimeoutMilliseconds = Math.Clamp(
                    v,
                    AppSettings.MinOpenTapWorkerKillTimeoutMilliseconds,
                    AppSettings.MaxOpenTapWorkerKillTimeoutMilliseconds),
                env: ["HARDWARETEST_OPENTAP_WORKER_KILL_TIMEOUT_MS"],
                cli: ["--opentap-worker-kill-timeout-ms"]),
            SettingBinding.Int(
                "ClockSkewWarnThresholdMinutes",
                s => s.ClockSkewWarnThresholdMinutes,
                (s, v) => s.ClockSkewWarnThresholdMinutes = Math.Clamp(
                    v,
                    AppSettings.MinClockSkewWarnThresholdMinutes,
                    AppSettings.MaxClockSkewWarnThresholdMinutes),
                env: ["HARDWARETEST_CLOCK_SKEW_WARN_THRESHOLD_MINUTES"],
                cli: ["--clock-skew-warn-threshold-minutes"]),
            SettingBinding.String(
                "NtpHost",
                s => s.NtpHost,
                (s, v) => s.NtpHost = v.Trim(),
                env: ["HARDWARETEST_NTP_HOST"],
                cli: ["--ntp-host"]),
            SettingBinding.String(
                "StationHealthProfileId",
                s => s.StationHealthProfileId,
                (s, v) => s.StationHealthProfileId = string.IsNullOrWhiteSpace(v)
                    ? "default"
                    : v.Trim(),
                env: ["HARDWARETEST_STATION_HEALTH_PROFILE_ID"],
                cli: ["--station-health-profile-id"]),
            SettingBinding.String(
                "StationHealthGateOverride",
                s => s.StationHealthGateOverride,
                (s, v) =>
                {
                    var trimmed = v.Trim();
                    s.StationHealthGateOverride = HardwareTest.Core.StationHealth.StationHealthGateOverrides.IsKnown(trimmed)
                        ? trimmed
                        : s.StationHealthGateOverride;
                },
                env: ["HARDWARETEST_STATION_HEALTH_GATE"],
                cli: ["--station-health-gate"]),
        ];
}

/// One overridable scalar/list setting entry.
public sealed class SettingBinding
{
    private readonly Func<AppSettings, string> _format;
    private readonly Func<AppSettings, string, (bool Ok, string Effective, string? Error)> _apply;

    private SettingBinding(
        string key,
        IReadOnlyList<string> envNames,
        IReadOnlyList<string> cliNames,
        Func<AppSettings, string> format,
        Func<AppSettings, string, (bool, string, string?)> apply)
    {
        Key = key;
        EnvNames = envNames;
        CliNames = cliNames;
        _format = format;
        _apply = apply;
    }

    public string Key { get; }
    public IReadOnlyList<string> EnvNames { get; }
    public IReadOnlyList<string> CliNames { get; }

    public string Format(AppSettings settings) => _format(settings);

    public bool TryApply(AppSettings settings, string raw, out string effective, out string? error)
    {
        var (ok, eff, err) = _apply(settings, raw);
        effective = eff;
        error = err;
        return ok;
    }

    public static SettingBinding String(
        string key,
        Func<AppSettings, string> get,
        Action<AppSettings, string> set,
        string[] env,
        string[] cli)
        => Scalar(key, get, set, env, cli);

    public static SettingBinding PhysicalBackend(string key, string[] env, string[] cli)
        => new(key, env, cli, s => s.PhysicalSigningBackend.ToString(), (s, raw) =>
        {
            var text = raw.Trim();
            if (!Enum.GetNames<PhysicalSigningBackend>().Any(name => string.Equals(name, text, StringComparison.OrdinalIgnoreCase))
                || !Enum.TryParse<PhysicalSigningBackend>(text, true, out var backend))
            {
                return (false, s.PhysicalSigningBackend.ToString(), "expected Pkcs11 or Windows");
            }

            s.PhysicalSigningBackend = backend;
            return (true, backend.ToString(), null);
        });

    public static SettingBinding Bool(
        string key,
        Func<AppSettings, bool> get,
        Action<AppSettings, bool> set,
        string[] env,
        string[] cli)
        => Scalar(key, get, set, env, cli, NormalizeBooleanInput);

    public static SettingBinding Int(
        string key,
        Func<AppSettings, int> get,
        Action<AppSettings, int> set,
        string[] env,
        string[] cli)
        => Scalar(key, get, set, env, cli);

    public static SettingBinding Long(
        string key,
        Func<AppSettings, long> get,
        Action<AppSettings, long> set,
        string[] env,
        string[] cli)
        => Scalar(key, get, set, env, cli);

    public static SettingBinding StringList(
        string key,
        Func<AppSettings, List<string>> get,
        Action<AppSettings, List<string>> set,
        string[] env,
        string[] cli,
        bool usePathSeparator = true)
    {
        var separator = usePathSeparator ? Path.PathSeparator : ';';
        return new(
            key,
            env,
            cli,
            s => string.Join(separator, get(s)),
            (s, raw) =>
            {
                var parts = raw
                    .Split([separator, ';'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                    .ToList();
                set(s, parts);
                return (true, string.Join(separator, parts), null);
            });
    }

    internal static object? ConvertValue(Type type, string raw)
    {
        if (type == typeof(bool))
        {
            raw = NormalizeBooleanInput(raw);
        }

        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["Value"] = raw })
            .Build();
        return configuration.GetValue(type, "Value");
    }

    private static SettingBinding Scalar<T>(
        string key,
        Func<AppSettings, T> get,
        Action<AppSettings, T> set,
        string[] env,
        string[] cli,
        Func<string, string>? normalize = null)
        => new(
            key,
            env,
            cli,
            settings => FormatValue(get(settings)),
            (settings, raw) =>
            {
                try
                {
                    var converted = ConvertValue(typeof(T), normalize?.Invoke(raw) ?? raw);
                    if (converted is not T value)
                    {
                        return (false, FormatValue(get(settings)), $"could not convert '{raw}'");
                    }

                    set(settings, value);
                    return (true, FormatValue(get(settings)), null);
                }
                catch (InvalidOperationException ex)
                {
                    return (false, FormatValue(get(settings)), ex.Message);
                }
            });

    private static string NormalizeBooleanInput(string raw)
        => raw.Trim().ToLowerInvariant() switch
        {
            "1" or "yes" or "on" => bool.TrueString,
            "0" or "no" or "off" => bool.FalseString,
            _ => raw,
        };

    private static string FormatValue<T>(T value)
        => value switch
        {
            bool flag => flag ? "true" : "false",
            null => string.Empty,
            _ => Convert.ToString(value, CultureInfo.InvariantCulture) ?? string.Empty,
        };
}
