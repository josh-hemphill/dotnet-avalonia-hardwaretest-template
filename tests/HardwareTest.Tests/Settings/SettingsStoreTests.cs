using System.Text.Json;
using HardwareTest.Core.Serialization;
using HardwareTest.Core.Settings;
using HardwareTest.Tests.Fixtures;
using Xunit;

namespace HardwareTest.Tests.Settings;

public sealed class SettingsStoreTests
{
    [Fact]
    public async Task First_load_uses_defaults_without_requiring_files()
    {
        using var temp = new TempDataDirectory();
        var store = new SettingsStore(temp.Path);
        await store.LoadAsync();

        Assert.False(File.Exists(Path.Combine(temp.Path, "settings.json")));
        Assert.True(store.AppSettings.UseMockVisa);
        Assert.Equal("test-report.typ", store.AppSettings.ReportTemplateName);

        await store.SaveAppSettingsAsync();
        await store.SaveUiStateAsync();
        Assert.True(File.Exists(Path.Combine(temp.Path, "settings.json")));
        Assert.True(File.Exists(Path.Combine(temp.Path, "ui-state.json")));
    }

    [Fact]
    public async Task Full_settings_and_ui_state_round_trip()
    {
        using var temp = new TempDataDirectory();
        var store = new SettingsStore(temp.Path);
        await store.LoadAsync();

        store.AppSettings.ReportTemplateName = "custom-report.typ";
        store.AppSettings.UseMockVisa = false;
        store.AppSettings.LogMinimumLevel = "Debug";
        store.AppSettings.EnableOsEventSink = true;
        store.AppSettings.EnableSyslogOnUnix = true;
        store.AppSettings.SyslogHost = "10.0.0.1";
        store.AppSettings.SyslogPort = 1514;
        store.AppSettings.PlotRefreshHz = 30;
        store.AppSettings.ThemePreference = "Dark";
        store.AppSettings.EmbedPlotsInReport = false;
        store.AppSettings.PlanSlotOverrides =
        [
            new PlanSlotOverride { PlanId = "sample", SlotName = "Meter", RoleHint = "dmm", Resource = "MOCK::A" },
        ];
        store.AppSettings.PlanParameterOverrides =
        [
            new PlanParameterOverride
            {
                PlanId = "sample",
                MemberKey = "acq/SampleCount",
                Value = "16",
            },
        ];
        store.AppSettings.OperatorSessionIdleMinutes = 37;
        store.AppSettings.OperatorSessionIdleWarnPercent = 90;
        store.UiState.SelectedPageId = "Results";
        store.UiState.Width = 1111;
        store.UiState.IsMaximized = true;
        store.UiState.MonitorDeviceName = "Secondary";
        await store.SaveAppSettingsAsync();
        await store.SaveUiStateAsync();

        var reload = new SettingsStore(temp.Path);
        await reload.LoadAsync();
        Assert.Equal("custom-report.typ", reload.AppSettings.ReportTemplateName);
        Assert.False(reload.AppSettings.UseMockVisa);
        Assert.Equal("Debug", reload.AppSettings.LogMinimumLevel);
        Assert.True(reload.AppSettings.EnableOsEventSink);
        Assert.Equal(1514, reload.AppSettings.SyslogPort);
        Assert.Equal(30, reload.AppSettings.PlotRefreshHz);
        Assert.Equal("Dark", reload.AppSettings.ThemePreference);
        Assert.False(reload.AppSettings.EmbedPlotsInReport);
        var slot = Assert.Single(reload.AppSettings.PlanSlotOverrides);
        Assert.Equal("sample", slot.PlanId);
        Assert.Equal("Meter", slot.SlotName);
        Assert.Equal("dmm", slot.RoleHint);
        Assert.Equal("MOCK::A", slot.Resource);
        Assert.Equal(37, reload.AppSettings.OperatorSessionIdleMinutes);
        Assert.Equal(90, reload.AppSettings.OperatorSessionIdleWarnPercent);
        _ = Assert.Single(reload.AppSettings.PlanParameterOverrides);
        Assert.Equal("16", reload.AppSettings.PlanParameterOverrides[0].Value);
        Assert.Equal("Results", reload.UiState.SelectedPageId);
        Assert.Equal(1111, reload.UiState.Width);
        Assert.True(reload.UiState.IsMaximized);
        Assert.Equal("Secondary", reload.UiState.MonitorDeviceName);
    }

    [Fact]
    public async Task Removed_registry_hours_and_global_resource_fields_do_not_populate_current_settings()
    {
        using var temp = new TempDataDirectory();
        var store = new SettingsStore(temp.Path);
        await File.WriteAllTextAsync(store.SettingsPath,
            $$"""{"schemaVersion":{{SchemaVersions.AppSettings}},"instruments":[{"id":"meter","resource":"MOCK::OLD"}],"stationBindings":[{"role":"dmm","instrumentId":"meter"}],"operatorSessionIdleHours":12,"defaultVisaResource":"MOCK::OLD"}""");

        await store.LoadAsync();

        Assert.Empty(store.AppSettings.PlanSlotOverrides);
        Assert.Empty(store.AppSettings.PlanParameterOverrides);
        Assert.Equal(OperatorSessionIdle.DefaultMinutes, store.AppSettings.OperatorSessionIdleMinutes);
        await store.SaveAppSettingsAsync();
        var saved = await File.ReadAllTextAsync(store.SettingsPath);
        Assert.DoesNotContain("instruments", saved, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("stationBindings", saved, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("operatorSessionIdleHours", saved, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("defaultVisaResource", saved, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData(0, 10, OperatorSessionIdle.MinMinutes, OperatorSessionIdle.MinWarnPercent)]
    [InlineData(20000, 100, OperatorSessionIdle.MaxMinutes, OperatorSessionIdle.MaxWarnPercent)]
    public async Task File_minutes_and_warning_threshold_are_normalized(
        int minutes, int warnPercent, int expectedMinutes, int expectedWarnPercent)
    {
        using var temp = new TempDataDirectory();
        var store = new SettingsStore(temp.Path);
        await File.WriteAllTextAsync(store.SettingsPath,
            $"{{\"schemaVersion\":{SchemaVersions.AppSettings},\"operatorSessionIdleMinutes\":{minutes},\"operatorSessionIdleWarnPercent\":{warnPercent}}}");

        await store.LoadAsync();

        Assert.Equal(expectedMinutes, store.AppSettings.OperatorSessionIdleMinutes);
        Assert.Equal(expectedWarnPercent, store.AppSettings.OperatorSessionIdleWarnPercent);
        Assert.Equal(expectedMinutes.ToString(), store.Provenance.Single(
            row => row.Key == nameof(AppSettings.OperatorSessionIdleMinutes)).EffectiveValue);
    }
    [Theory]
    [InlineData("{}")]
    [InlineData("{\"schemaVersion\":0,\"operatorSessionIdleMinutes\":1}")]
    [InlineData("{\"schemaVersion\":-1}")]
    [InlineData("{\"schemaVersion\":999,\"themePreference\":\"Light\"}")]
    public async Task Unsupported_or_future_settings_preserve_primary_and_block_autosave(string json)
    {
        using var temp = new TempDataDirectory();
        var store = new SettingsStore(temp.Path);
        var identity = store.AppSettings;
        await File.WriteAllTextAsync(store.SettingsPath, json);
        await File.WriteAllTextAsync(store.SettingsPath + ".bak",
            JsonSerializer.Serialize(new AppSettings { ThemePreference = "Dark" }, AppJsonContext.Default.AppSettings));
        var before = await File.ReadAllBytesAsync(store.SettingsPath);
        var backup = await File.ReadAllBytesAsync(store.SettingsPath + ".bak");
        var warnings = new List<string>();
        await store.LoadAsync(null, new Dictionary<string, string> { [nameof(AppSettings.PlotRefreshHz)] = "30" }, warnings.Add);
        Assert.Same(identity, store.AppSettings);
        Assert.False(store.IsSettingsWritable);
        Assert.NotEmpty(warnings);
        Assert.NotNull(store.SettingsSchemaWarning);
        Assert.Equal(30, store.AppSettings.PlotRefreshHz);
        store.AppSettings.ThemePreference = "Dark";
        await store.SaveAppSettingsAsync();
        Assert.NotNull(store.LastPersistenceError);
        Assert.Equal(before, await File.ReadAllBytesAsync(store.SettingsPath));
        Assert.Equal(backup, await File.ReadAllBytesAsync(store.SettingsPath + ".bak"));
        Assert.DoesNotContain(store.Provenance, row => row.Source == SettingSource.SettingsFile && row.Key == nameof(AppSettings.PlotRefreshHz));
    }

    [Fact]
    public async Task Current_reload_clears_blocked_state_and_keeps_injected_identity()
    {
        using var temp = new TempDataDirectory();
        var store = new SettingsStore(temp.Path);
        var identity = store.AppSettings;
        await File.WriteAllTextAsync(store.SettingsPath, "{}");
        await store.LoadAsync();
        Assert.False(store.IsSettingsWritable);
        await File.WriteAllTextAsync(store.SettingsPath, JsonSerializer.Serialize(
            new AppSettings { ThemePreference = "Dark", OperatorSessionIdleMinutes = 0 }, AppJsonContext.Default.AppSettings));
        await store.LoadAsync();
        Assert.Same(identity, store.AppSettings);
        Assert.True(store.IsSettingsWritable);
        Assert.Null(store.LastPersistenceError);
        Assert.Null(store.SettingsSchemaWarning);
        Assert.Equal(OperatorSessionIdle.MinMinutes, store.AppSettings.OperatorSessionIdleMinutes);
        await store.SaveAppSettingsAsync();
        Assert.True(store.IsSettingsWritable);
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("{\"schemaVersion\":0}")]
    [InlineData("{\"schemaVersion\":999}")]
    public async Task Ui_state_unsupported_and_future_bytes_are_preserved(string json)
    {
        using var temp = new TempDataDirectory();
        var path = Path.Combine(temp.Path, "ui-state.json");
        await File.WriteAllTextAsync(path, json);
        var before = await File.ReadAllBytesAsync(path);
        var store = new SettingsStore(temp.Path);
        await store.LoadAsync();
        Assert.NotNull(store.UiStateSchemaWarning);
        store.UiState.SelectedPageId = "Results";
        await store.SaveUiStateAsync();
        Assert.NotNull(store.LastPersistenceError);
        Assert.Equal(before, await File.ReadAllBytesAsync(path));
        await File.WriteAllTextAsync(path, JsonSerializer.Serialize(new UiState(), AppJsonContext.Default.UiState));
        await store.LoadAsync();
        Assert.Null(store.UiStateSchemaWarning);
        Assert.Null(store.LastPersistenceError);
        store.UiState.SelectedPageId = "Results";
        await store.SaveUiStateAsync();
        Assert.Contains("Results", await File.ReadAllTextAsync(path), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Corrupt_settings_recovers_only_current_backup_then_reapplies_overlays()
    {
        using var temp = new TempDataDirectory();
        var store = new SettingsStore(temp.Path);
        store.AppSettings.ThemePreference = "Light";
        await store.SaveAppSettingsAsync();
        store.AppSettings.ThemePreference = "Dark";
        await store.SaveAppSettingsAsync();
        var backup = await File.ReadAllBytesAsync(store.SettingsPath + ".bak");
        await File.WriteAllTextAsync(store.SettingsPath, "{");
        await store.LoadAsync(new Dictionary<string, string> { [nameof(AppSettings.PlotRefreshHz)] = "30" }, null);
        Assert.True(store.IsSettingsWritable);
        Assert.Equal("Light", store.AppSettings.ThemePreference);
        Assert.Equal(30, store.AppSettings.PlotRefreshHz);
        Assert.Equal(backup, await File.ReadAllBytesAsync(store.SettingsPath));
        await store.SaveAppSettingsAsync();
        var loaded = JsonSerializer.Deserialize(await File.ReadAllTextAsync(store.SettingsPath), AppJsonContext.Default.AppSettings)!;
        Assert.Equal(20, loaded.PlotRefreshHz);
    }

    [Theory]
    [InlineData("MAP1,MAP2", false)]
    [InlineData("MAP2,MAP1", false)]
    [InlineData("MAP1,MAP1", false)]
    [InlineData("MAP1,\"NativeGpibSimulation\":null", false)]
    [InlineData("\"nativeGpibSimulation\":{\"version\":2,\"scenarios\":[],\"scenarios\":[ONE]}", false)]
    [InlineData("\"nativeGpibSimulation\":{\"version\":2,\"scenarios\":[{\"programId\":\"b\",\"programId\":\"a\",\"scenario\":\"s\",\"sha256\":\"SHA1\"}]}", false)]
    [InlineData("\"nativeGpibSimulation\":{\"path\":\"/srv/a.json\",\"sha256\":\"SHA1\",\"nativeGpibSimulations\":[ONE]}", false)]
    [InlineData("\"nativeGpibSimulation\":{\"path\":\"/srv/a.json\",\"sha256\":\"SHA1\",\"nativeGpibSimulations\":[ONE]}", true)]
    [InlineData("\"nativeGpibSimulation\":{\"version\":2,\"scenarios\":[ONE],\"station\":{\"NativeGpibSimulation\":null}}", false)]
    [InlineData("MAP1,MAP2", true)]
    public async Task A_script_that_is_declared_twice_is_never_reduced_to_the_last_one(string scripts, bool onlyBackup)
    {
        const string one = "{\"programId\":\"a\",\"scenario\":\"s\",\"sha256\":\"SHA1\"}";
        const string map = "\"nativeGpibSimulation\":{\"version\":2,\"scenarios\":[ONE]}";
        using var temp = new TempDataDirectory();
        var store = new SettingsStore(temp.Path);
        store.AppSettings.NativeGpibSimulation = new("native-gpib-simulation.json", new string('a', 64));
        await store.SaveAppSettingsAsync();
        static string Settings(string entries)
        {
            return $$"""{"schemaVersion":{{SchemaVersions.AppSettings}},"useMockVisa":true,"nativeGpibEndpoints":[{"address":"GPIB0::7::INSTR"}],{{entries}}}"""
                .Replace("MAP1", map, StringComparison.Ordinal).Replace("MAP2", map.Replace("ONE", one.Replace("SHA1", "SHA2", StringComparison.Ordinal), StringComparison.Ordinal), StringComparison.Ordinal)
                .Replace("ONE", one, StringComparison.Ordinal)
                .Replace("SHA1", new string('1', 64), StringComparison.Ordinal).Replace("SHA2", new string('2', 64), StringComparison.Ordinal);
        }
        await File.WriteAllTextAsync(store.SettingsPath, Settings("MAP1"));
        await new SettingsStore(temp.Path).LoadAsync();

        // A readable scripted backup does not decide which of the two was approved.
        File.Copy(store.SettingsPath, store.SettingsPath + ".bak", overwrite: true);
        await File.WriteAllTextAsync(store.SettingsPath + (onlyBackup ? ".bak" : ""), Settings(scripts));
        if (onlyBackup) File.Delete(store.SettingsPath);
        var error = await Assert.ThrowsAsync<InvalidDataException>(() => new SettingsStore(temp.Path).LoadAsync());
        Assert.Contains("more than once", error.Message, StringComparison.Ordinal);
        Assert.Equal(!onlyBackup, File.Exists(store.SettingsPath));
        var saved = System.Text.Encoding.UTF8.GetBytes(Settings(scripts));
        _ = Assert.Throws<JsonException>(() => NativeGpibSimulationProfile.RequireScript(saved,
            JsonSerializer.Deserialize(saved, AppJsonContext.Default.AppSettings)));
    }

    [Theory]
    [InlineData("utf-16", false)]
    [InlineData("utf-16", true)]
    [InlineData("utf-16BE", false)]
    [InlineData("utf-16BE", true)]
    public async Task A_scripted_station_saved_in_another_encoding_is_refused_and_kept(string encoding, bool backup)
    {
        using var temp = new TempDataDirectory();
        var store = new SettingsStore(temp.Path);
        if (backup)
        {
            await store.SaveAppSettingsAsync();
            File.Copy(store.SettingsPath, store.SettingsPath + ".bak", overwrite: true);
        }
        await File.WriteAllTextAsync(store.SettingsPath, """{"useMockVisa":true,"nativeGpibSimulation":{"path":"a.json","sha256":"x"}}""",
            System.Text.Encoding.GetEncoding(encoding));
        var saved = await File.ReadAllBytesAsync(store.SettingsPath);
        var error = await Assert.ThrowsAsync<InvalidDataException>(() => new SettingsStore(temp.Path).LoadAsync());
        Assert.Contains("scripted station", error.Message, StringComparison.Ordinal);
        Assert.Equal(saved, await File.ReadAllBytesAsync(store.SettingsPath));
    }

    [Theory]
    [InlineData("{", null)]
    [InlineData("{", false)]
    [InlineData("{", true)]
    [InlineData("""{"useMockVisa":false,"planSlotOverrides":[{"planId":"scenario-a","slotName":"scenario","resource":"sha256-meter""", false)]
    [InlineData("""{"useMockVisa":false,"planSlotOverrides":[{"planId":"gpib-simulator-check","slotName":"scenario-a",""", false)]
    [InlineData("""{"useMockVisa":false,"planSlotOverrides":[{"planId":"GpibSimulatorCheck","slotName":"scenario-a", """, false)]
    [InlineData("""{"useMockVisa":false,"planSlotOverrides":[{"slotName":"scenario-a","planId":"nativeGpibSimulation","resource": """, false)]
    [InlineData("""{"useMockVisa":false,"planSlotOverrides":[{"slotName":"scenario-a","planId":"GpibSimulation """, false)]
    [InlineData("""{"useMockVisa":false,"planSlotOverrides":[{"slotName":"scenario-a","planId":"scenario" """, false)]
    [InlineData("""{"useMockVisa":false,"openTapPluginDirectories":["C:\\scenario-a\\GpibSimulation"],"planSlotOverrides":[ """, false)]
    [InlineData("""{"useMockVisa":false,"reportTemplates":{"GpibSimulatorCheck":"scenario-a","GpibSimulationCheck":"C:\\GpibSimulation\\"}, """, false)]
    [InlineData("""{"useMockVisa":true,"nativeGpibSimulation":"script.json"}""", null)]
    [InlineData("""{"useMockVisa":true,"nativeGpibSimulation":"script.json"}""", false)]
    [InlineData("""{"useMockVisa":"yes","nativeGpibSimulation":{"path":"a.json"}}""", false)]
    [InlineData("""{"useMockVisa":true,"nativeGpibSimulation":{"path":"a.json","sha256":"x","version":2,"scenarios":[{"unknown":1}]}}""", false)]
    [InlineData("""{"schemaVersion":SCHEMA,"useMockVisa":false,"NativeGpibSimulation":{"path":"a.json","sha256":"x"}}""", null)]
    [InlineData("""{"schemaVersion":SCHEMA,"useMockVisa":false,"NativeGpibSimulation":{"path":"a.json","sha256":"x"}}""", false)]
    [InlineData("""{"schemaVersion":SCHEMA,"useMockVisa":false,"nativeGpibSimulation":{"path":"a.json"},"nativeGpibSimulation":null}""", false)]
    [InlineData("""{"schemaVersion":SCHEMA,"useMockVisa":false,"nativeGpibSimulations":[{"programId":"a","scenario":"b","source":"a.json"}]}""", null)]
    [InlineData("""{"schemaVersion":SCHEMA,"useMockVisa":false,"nativeGpibSimulations":[{"programId":"a","scenario":"b","source":"a.json"}]}""", false)]
    [InlineData("""{"schemaVersion":SCHEMA,"useMockVisa":false,"nativeGpibSimulaton":{"path":"a.json"}}""", false)]
    [InlineData("""{}{"nativeGpibSimulation":{"path":"a.json"}}""", null)]
    [InlineData("""{}{"nativeGpibSimulation":{"path":"a.json"}}""", false)]
    [InlineData("""{"useMockVisa":true,"nativeGpibSimulation":{"path":"a.json",""", null)]
    [InlineData("""{"useMockVisa":true,"nativeGpibSimulation":{"path":"a.json",""", false)]
    [InlineData("""{"useMockVisa":true,"nativeGpibSimulation":{"path":"a.json",""", true)]
    [InlineData("""[{"schemaVersion":SCHEMA,"useMockVisa":true,"nativeGpibSimulation":{"path":"a.json","sha256":"x"}}]""", null)]
    [InlineData("""[{"schemaVersion":SCHEMA,"useMockVisa":true,"nativeGpibSimulation":{"path":"a.json","sha256":"x"}}]""", false)]
    [InlineData("""[{"schemaVersion":SCHEMA,"useMockVisa":true,"nativeGpibSimulation":{"path":"a.json","sha256":"x"}}]""", true)]
    [InlineData("""{"schemaVersion":SCHEMA,"settings":{"useMockVisa":true,"nativeGpibSimulation":{"path":"a.json","sha256":"x"}}}""", null)]
    [InlineData("""{"schemaVersion":SCHEMA,"settings":{"useMockVisa":true,"nativeGpibSimulation":{"path":"a.json","sha256":"x"}}}""", false)]
    [InlineData(""" "{\"useMockVisa\":true,\"nativeGpibSimulation\":{\"path\":\"a.json\"}}" """, false)]
    [InlineData("""{"useMockVisa":true,"\u006eativeGpib\u0053imulation":{"path":"a.json",""", null)]
    [InlineData("""{"useMockVisa":true,"\u006eativeGpib\u0053imulation":{"path":"a.json",""", false)]
    [InlineData("""{"\ud800":1,"nativeGpibSimulation":{"path":"a.json"}}""", false)]
    [InlineData("""{"settings":"{\"nativeGpibSimulation\":{\"path\":\"a.json\"}}",""", false)]
    [InlineData("""{"settings":"{\u0022nativeGpibSimulation\u0022:{\u0022path\u0022:\u0022a.json\u0022}}",""", false)]
    [InlineData("""{"useMockVisa":"nativeGpibSimulation":{"path":"a.json"}}""", false)]
    [InlineData("""{"useMockVisa":true,"nativeGpibSimulation",{"path":"a.json"}}""", false)]
    [InlineData("""{"useMockVisa":true,nativeGpibSimulation":{"path":"a.json"}}""", null)]
    [InlineData("""{"useMockVisa":true,nativeGpibSimulation":{"path":"a.json"}}""", false)]
    [InlineData("""{"useMockVisa":true,nativeGpibSimulation:{"path":"a.json"}}""", false)]
    [InlineData("""{"useMockVisa":true,"n"ativeGpibSimulation":{"path":"a.json"}}""", false)]
    [InlineData("""{"useMockVisa":true,"nat{"path":"native-gpib-simulation.json","sha256":"x"}}""", false)]
    [InlineData("""{"useMockVisa":true,"nat{"path":"/srv/bench/a.json","sha256":"x"}}""", false)]
    [InlineData("""{"useMockVisa":true,"nat{"version":2,"scenarios":[{"programId":"a",""", null)]
    [InlineData("""{"useMockVisa":true,"nat{"version":2,"scenarios":[{"programId":"a",""", false)]
    public async Task An_unreadable_scripted_station_never_opens_with_ordinary_settings(string damaged, bool? scriptedBackup)
    {
        using var temp = new TempDataDirectory();
        var store = new SettingsStore(temp.Path);
        if (scriptedBackup is { } scripted)
        {
            store.AppSettings.UseMockVisa = scripted;
            store.AppSettings.ThemePreference = "Light";
            if (scripted) store.AppSettings.NativeGpibSimulation = new("native-gpib-simulation.json", new string('a', 64));
            await store.SaveAppSettingsAsync();
            File.Copy(store.SettingsPath, store.SettingsPath + ".bak", overwrite: true);
        }
        damaged = damaged.Replace("SCHEMA", SchemaVersions.AppSettings.ToString(System.Globalization.CultureInfo.InvariantCulture), StringComparison.Ordinal);
        await File.WriteAllTextAsync(store.SettingsPath, damaged);
        // Every other case has a script entry.
        if (damaged != "{" && !damaged.Contains("scenario-a", StringComparison.Ordinal) && scriptedBackup != true)
        {
            for (var start = 0; start < 2; start++)
            {
                var error = await Assert.ThrowsAsync<InvalidDataException>(() => new SettingsStore(temp.Path).LoadAsync());
                Assert.Contains("scripted station", error.Message, StringComparison.Ordinal);
                Assert.Equal(damaged, await File.ReadAllTextAsync(store.SettingsPath));
            }
            return;
        }
        store = new SettingsStore(temp.Path);
        // Any other damaged file follows the ordinary recovery.
        await store.LoadAsync();
        Assert.Equal(scriptedBackup == true, store.AppSettings.NativeGpibSimulation is not null);
        if (scriptedBackup is not null) Assert.Equal("Light", store.AppSettings.ThemePreference);
    }

    [Theory]
    [InlineData(null, "damaged")]
    [InlineData("{", "damaged")]
    [InlineData("""{"schemaVersion":""", "damaged")]
    [InlineData("""{"schemaVersion":"1","nativeGpibSimulation":{"path":"a.json"}}""", "ordinary")]
    [InlineData("""{"schemaVersion":0,"nativeGpibSimulation":{"path":"a.json"}}""", "ordinary")]
    public async Task A_station_whose_only_script_is_unreadable_does_not_open(string? primary, string backup)
    {
        using var temp = new TempDataDirectory();
        var store = new SettingsStore(temp.Path);
        await store.SaveAppSettingsAsync();
        var saved = backup == "ordinary" ? await File.ReadAllTextAsync(store.SettingsPath)
            : """{"schemaVersion":1,"useMockVisa":true,"nativeGpibSimulation":{"path":"a.json",""";
        await File.WriteAllTextAsync(store.SettingsPath + ".bak", saved);
        if (primary is null) File.Delete(store.SettingsPath);
        else await File.WriteAllTextAsync(store.SettingsPath, primary);
        foreach (var overlay in new[] { null, new Dictionary<string, string> { [nameof(AppSettings.UseMockVisa)] = "false" } })
        {
            // A second start must refuse as well, so recovery cannot have replaced the file.
            var error = await Assert.ThrowsAsync<InvalidDataException>(() => new SettingsStore(temp.Path).LoadAsync(overlay, null));
            Assert.Contains("scripted station", error.Message, StringComparison.Ordinal);
        }
        Assert.Equal(primary, File.Exists(store.SettingsPath) ? await File.ReadAllTextAsync(store.SettingsPath) : null);
        Assert.Equal(saved, await File.ReadAllTextAsync(store.SettingsPath + ".bak"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_missing_settings_file_is_restored_from_its_backup(bool scripted)
    {
        using var temp = new TempDataDirectory();
        var store = new SettingsStore(temp.Path);
        store.AppSettings.ThemePreference = "Light";
        if (scripted) store.AppSettings.NativeGpibSimulation = new("native-gpib-simulation.json", new string('a', 64));
        await store.SaveAppSettingsAsync();
        File.Move(store.SettingsPath, store.SettingsPath + ".bak", overwrite: true);
        store = new SettingsStore(temp.Path);
        await store.LoadAsync();
        Assert.True(store.IsSettingsWritable);
        Assert.Equal("Light", store.AppSettings.ThemePreference);
        Assert.Equal(scripted, store.AppSettings.NativeGpibSimulation is not null);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_locked_file_cannot_hide_a_scripted_station(bool backup)
    {
        using var temp = new TempDataDirectory();
        var store = new SettingsStore(temp.Path);
        store.AppSettings.NativeGpibSimulation = new("native-gpib-simulation.json", new string('a', 64));
        await store.SaveAppSettingsAsync();
        File.Copy(store.SettingsPath, store.SettingsPath + ".bak", overwrite: true);
        if (backup) await File.WriteAllTextAsync(store.SettingsPath, """{"useMockVisa":true,"nativeGpibSimulation":{"path":""");
        var before = await File.ReadAllBytesAsync(store.SettingsPath);
        store = new SettingsStore(temp.Path);
        var physical = new Dictionary<string, string> { [nameof(AppSettings.UseMockVisa)] = "false" };
        using (File.Open(store.SettingsPath + (backup ? ".bak" : ""), FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            var error = await Assert.ThrowsAsync<InvalidDataException>(() => store.LoadAsync(physical, null));
            Assert.Contains("scripted station", error.Message, StringComparison.Ordinal);
        }
        Assert.Equal(before, await File.ReadAllBytesAsync(store.SettingsPath));
    }

    [Fact]
    public async Task An_ordinary_backup_that_cannot_be_written_back_does_not_stop_the_application()
    {
        using var temp = new TempDataDirectory();
        var store = new SettingsStore(temp.Path);
        await store.SaveAppSettingsAsync();
        File.Move(store.SettingsPath, store.SettingsPath + ".bak");
        // Restoring the backup fails, as it would on a full or read-only disk.
        _ = Directory.CreateDirectory(store.SettingsPath);
        store = new SettingsStore(temp.Path);
        await store.LoadAsync();
        Assert.False(store.IsSettingsWritable);
        Assert.NotNull(store.SettingsSchemaWarning);
        Assert.Null(store.AppSettings.NativeGpibSimulation);
    }

    [Theory]
    [InlineData("", true)]
    [InlineData("", false)]
    [InlineData(".bak", true)]
    public async Task A_locked_settings_file_without_another_copy_does_not_open_as_an_ordinary_station(string suffix, bool scripted)
    {
        using var temp = new TempDataDirectory();
        var store = new SettingsStore(temp.Path);
        if (scripted) store.AppSettings.NativeGpibSimulation = new("native-gpib-simulation.json", new string('a', 64));
        await store.SaveAppSettingsAsync();
        var path = store.SettingsPath + suffix;
        if (suffix.Length > 0) File.Move(store.SettingsPath, path);
        var before = await File.ReadAllBytesAsync(path);
        var physical = new Dictionary<string, string> { [nameof(AppSettings.UseMockVisa)] = "false" };
        using (File.Open(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            var error = await Assert.ThrowsAsync<InvalidDataException>(() => new SettingsStore(temp.Path).LoadAsync(physical, null));
            Assert.Contains("unknown whether this station is scripted", error.Message, StringComparison.Ordinal);
        }
        Assert.Equal(before, await File.ReadAllBytesAsync(path));
        store = new SettingsStore(temp.Path);
        await store.LoadAsync();
        Assert.Equal(scripted, store.AppSettings.NativeGpibSimulation is not null);
    }

    [Theory]
    [InlineData(false, "MOCK::SERIAL", false)]
    [InlineData(true, "COM3", false)]
    [InlineData(true, "MOCK::SERIAL", true)]
    public async Task A_scripted_station_in_the_first_format_refuses_physical_equipment(bool mock, string serial, bool allowed)
    {
        using var temp = new TempDataDirectory();
        var saved = new AppSettings
        {
            UseMockVisa = mock,
            NativeGpibSimulation = new("native-gpib-simulation.json", new string('a', 64)),
            NativeGpibEndpoints = [new("GPIB0::18::INSTR")],
            SerialEndpoints = [new("Fixture serial", serial)],
        };
        await File.WriteAllTextAsync(Path.Combine(temp.Path, "settings.json"), JsonSerializer.Serialize(saved, AppJsonContext.Default.AppSettings));
        var store = new SettingsStore(temp.Path);
        if (allowed) await store.LoadAsync();
        else _ = await Assert.ThrowsAsync<InvalidDataException>(() => store.LoadAsync());
    }

    [Fact]
    public async Task Save_rechecks_destination_and_candidate_versions_without_a_load()
    {
        using var temp = new TempDataDirectory();
        var store = new SettingsStore(temp.Path);
        await File.WriteAllTextAsync(store.SettingsPath, "{}");
        await store.SaveAppSettingsAsync();
        Assert.False(store.IsSettingsWritable);
        Assert.Equal("{}", await File.ReadAllTextAsync(store.SettingsPath));
        File.Delete(store.SettingsPath);
        store.AppSettings.SchemaVersion = 0;
        await store.SaveAppSettingsAsync();
        Assert.False(store.IsSettingsWritable);
        Assert.False(File.Exists(store.SettingsPath));
    }

}
