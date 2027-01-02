using HardwareTest.Core.Diagnostics;
using HardwareTest.Core.Hardware;
using HardwareTest.Core.Settings;
using HardwareTest.Core.StationHealth;
using HardwareTest.Features.Settings;
using HardwareTest.OpenTap.Host;
using HardwareTest.Shell;
using HardwareTest.ViewModels.Tests.Fakes;
using HardwareTest.ViewModels.Tests.Time;
using Xunit;

namespace HardwareTest.ViewModels.Tests;

public sealed class SettingsViewModelTests
{
    [Theory]
    [InlineData("COM4", true)]
    [InlineData("MOCK::BENCH", false)]
    [InlineData("MOCK::BENCH", true)]
    public async Task A_scripted_station_refuses_physical_settings_and_changes_nothing(string address, bool mock)
    {
        var root = Directory.CreateTempSubdirectory("scripted-settings-");
        try
        {
            var store = new SettingsStore(root.FullName);
            await store.LoadAsync();
            store.AppSettings.UseMockVisa = true;
            store.AppSettings.NativeGpibEndpoints = [new("GPIB0::7::INSTR")];
            store.AppSettings.NativeGpibSimulation = new() { Version = 2, Scenarios = [new("meter", "pass", new string('a', 64))] };
            await store.SaveAppSettingsAsync();
            Assert.Null(store.LastPersistenceError);
            var saved = await File.ReadAllTextAsync(store.SettingsPath);
            var vm = new SettingsViewModel(store, new FakeOpenTapSession()) { UiScheduler = action => action() };
            await vm.AddSerialEndpointCommand.ExecuteAsync();
            var row = Assert.Single(vm.SerialEndpoints);
            (row.Slot, row.Address) = ("fixture", address);
            vm.UseMockVisa = mock;
            await vm.SaveCommand.ExecuteAsync();

            var accepted = mock && address != "COM4";
            Assert.Equal(accepted ? 1 : 0, store.AppSettings.SerialEndpoints.Count);
            Assert.True(store.AppSettings.UseMockVisa);
            if (accepted) return;
            Assert.Contains("approved", vm.Status);
            Assert.Equal(saved, await File.ReadAllTextAsync(store.SettingsPath));

            // The store refuses it as well, without throwing at whoever saved.
            store.AppSettings.SerialEndpoints = [new("fixture", "COM4")];
            await store.SaveAppSettingsAsync();
            Assert.Contains("mock-only", store.LastPersistenceError);
            Assert.Equal(saved, await File.ReadAllTextAsync(store.SettingsPath));
        }
        finally { root.Delete(recursive: true); }
    }

    [Fact]
    public void An_unavailable_package_list_gives_its_reason_and_is_retried()
    {
        var catalog = new PackageCatalog { Failure = new InvalidOperationException("Worker did not start.") };
        var vm = new SettingsViewModel(new FakeSettingsStore(), catalog);
        vm.EnsurePackagesLoaded();
        Assert.Empty(vm.Packages);
        Assert.Equal("Instrument package list unavailable. Worker did not start.", vm.Status);

        catalog.Failure = null;
        vm.EnsurePackagesLoaded();
        Assert.Equal("Instrument package list refreshed.", vm.Status);
        catalog.Failure = new InvalidOperationException("Not asked again.");
        vm.EnsurePackagesLoaded();
        Assert.Equal("Instrument package list refreshed.", vm.Status);
    }

    private sealed class PackageCatalog : IOpenTapHostCatalog
    {
        public Exception? Failure { get; set; }
        public IReadOnlyList<OpenTapPluginDirectoryInfo> ListPluginDirectories() => [];
        public IReadOnlyList<OpenTapPackageInfo> ListInstalledPackages() => Failure is null ? [] : throw Failure;
        public IReadOnlyList<OpenTapDiscoveredAddress> ListDiscoveredDeviceAddresses() => [];
    }

    [Fact]
    public async Task Native_GPIB_settings_reject_invalid_routes_and_persist_accepted_changes()
    {
        var root = Directory.CreateTempSubdirectory();
        try
        {
            var store = new SettingsStore(root.FullName);
            await store.LoadAsync();
            var vm = new SettingsViewModel(store, new FakeOpenTapSession());
            await vm.AddNativeGpibEndpointCommand.ExecuteAsync();
            var row = Assert.Single(vm.NativeGpibEndpoints);
            row.Address = "GPIB0::07::INSTR";
            await vm.SaveCommand.ExecuteAsync();
            Assert.Contains("canonical", vm.Status);
            Assert.Empty(store.AppSettings.NativeGpibEndpoints);

            row.Address = "GPIB0::7::2::INSTR";
            row.MaxMessageBytes = "70000";
            row.RequireTrailingLineFeed = true;
            row.DriverId = "keysight.hp3585b";
            row.Commissioning = "QualifiedNativeTraceNormalModeConfirmed";
            row.SweepTimeoutMilliseconds = "75000";
            row.UngatedZeroSpanNormalModeConfirmed = false;
            await vm.SaveCommand.ExecuteAsync();
            Assert.Contains("Restart Operator", vm.Status);
            var reopened = new SettingsStore(root.FullName);
            await reopened.LoadAsync();
            Assert.Equal(new NativeGpibEndpoint(row.Address, RequireTrailingLineFeed: true, MaxMessageBytes: 70_000,
                DriverId: row.DriverId, Commissioning: row.Commissioning, SweepTimeoutMilliseconds: 75_000,
                UngatedZeroSpanNormalModeConfirmed: false), Assert.Single(reopened.AppSettings.NativeGpibEndpoints));

            await row.RemoveCommand.ExecuteAsync();
            await vm.SaveCommand.ExecuteAsync();
            await reopened.LoadAsync();
            Assert.Empty(reopened.AppSettings.NativeGpibEndpoints);
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task Native_io_timeout_changes_alone_require_restart_and_blank_restores_inheritance()
    {
        var root = Directory.CreateTempSubdirectory();
        try
        {
            var store = new SettingsStore(root.FullName);
            await store.LoadAsync();
            store.AppSettings.NativeGpibEndpoints = [new("GPIB0::7::INSTR")];
            var vm = new SettingsViewModel(store, new FakeOpenTapSession());
            var row = Assert.Single(vm.NativeGpibEndpoints);
            Assert.Null(row.IoTimeoutMilliseconds);
            foreach (var bad in new[] { "99", "120001", "1.5", "later" })
            {
                row.IoTimeoutMilliseconds = bad;
                await vm.SaveCommand.ExecuteAsync();
                Assert.Contains("I/O timeout", vm.Status);
                Assert.Null(Assert.Single(store.AppSettings.NativeGpibEndpoints).IoTimeoutMilliseconds);
            }
            foreach (var text in new[] { "100", "5000", "30000", "120000", "" })
            {
                row.IoTimeoutMilliseconds = text;
                await vm.SaveCommand.ExecuteAsync();
                Assert.Contains("Restart Operator", vm.Status);
                var reopened = new SettingsStore(root.FullName);
                await reopened.LoadAsync();
                var reloaded = new SettingsViewModel(reopened, new FakeOpenTapSession());
                Assert.Equal(text, Assert.Single(reloaded.NativeGpibEndpoints).IoTimeoutMilliseconds ?? "");
                await reloaded.SaveCommand.ExecuteAsync();
                Assert.DoesNotContain("Restart Operator", reloaded.Status);
            }
        }
        finally { root.Delete(recursive: true); }
    }

    [Fact]
    public async Task Hp_preset_and_serial_mappings_are_staged_then_persisted_without_authorizing_hardware()
    {
        var root = Directory.CreateTempSubdirectory();
        try
        {
            var store = new SettingsStore(root.FullName);
            await store.LoadAsync();
            var vm = new SettingsViewModel(store, new FakeOpenTapSession()) { NativeGpibPresetAddress = "GPIB0::18::INSTR" };
            await vm.StageHp3585PresetCommand.ExecuteAsync();
            await vm.StageHp3585PresetCommand.ExecuteAsync();
            _ = Assert.Single(vm.NativeGpibEndpoints);
            Assert.Empty(store.AppSettings.NativeGpibEndpoints);

            await vm.AddSerialEndpointCommand.ExecuteAsync();
            var serial = Assert.Single(vm.SerialEndpoints);
            serial.Slot = "Fixture serial";
            serial.Address = "com3";
            vm.ReportTypedPlotCap = "12";
            vm.ReportLogFrequency = true;
            await vm.SaveCommand.ExecuteAsync();

            var reopened = new SettingsStore(root.FullName);
            await reopened.LoadAsync();
            var preset = Assert.Single(reopened.AppSettings.NativeGpibEndpoints);
            Assert.Equal("hp3585b-v1", preset.Preset);
            Assert.Equal("keysight.hp3585b", preset.DriverId);
            Assert.Empty(preset.Commissioning);
            Assert.Null(preset.UngatedZeroSpanNormalModeConfirmed);
            Assert.Equal(new StationSerialEndpoint("Fixture serial", "COM3"), Assert.Single(reopened.AppSettings.SerialEndpoints));
            Assert.Equal(12, reopened.AppSettings.ReportTypedPlotCap);
            Assert.True(reopened.AppSettings.ReportLogFrequency);
            Assert.Equal(new ReportPlotDefaults(TypedCap: 12, LogFrequency: true), reopened.AppSettings.PlotOverrides);
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task Failed_settings_write_rolls_back_unapplied_endpoint_and_plot_changes()
    {
        var store = new FakeSettingsStore { IsSettingsWritable = false, LastPersistenceError = "fixture write failure" };
        var vm = new SettingsViewModel(store, new FakeOpenTapSession())
        {
            NativeGpibPresetAddress = "GPIB0::18::INSTR",
            ReportTypedPlotCap = "12",
            EmbedPlotsInReport = false,
        };
        await vm.StageHp3585PresetCommand.ExecuteAsync();
        await vm.AddSerialEndpointCommand.ExecuteAsync();
        var serial = Assert.Single(vm.SerialEndpoints);
        serial.Slot = "Fixture serial";
        serial.Address = "COM3";

        await vm.SaveCommand.ExecuteAsync();

        Assert.Contains("fixture write failure", vm.Status, StringComparison.Ordinal);
        Assert.Empty(store.AppSettings.NativeGpibEndpoints);
        Assert.Empty(store.AppSettings.SerialEndpoints);
        Assert.Equal(ReportPlotPolicy.DefaultTypedCap, store.AppSettings.ReportTypedPlotCap);
        Assert.True(store.AppSettings.EmbedPlotsInReport);
        Assert.Equal(new ReportPlotDefaults(), store.AppSettings.PlotOverrides);
        _ = Assert.Single(vm.NativeGpibEndpoints);
        _ = Assert.Single(vm.SerialEndpoints);
    }

    [Fact]
    public async Task Approved_profile_locks_mock_mode_and_preserves_the_exact_route_set()
    {
        var store = new FakeSettingsStore();
        store.AppSettings.NativeGpibSimulation = new("native-gpib-simulation.json", new string('a', 64));
        var approved = new NativeGpibEndpoint[] { new("GPIB0::18::INSTR"), new("GPIB0::7::INSTR") };
        store.AppSettings.NativeGpibEndpoints = [.. approved];
        var vm = new SettingsViewModel(store, new FakeOpenTapSession());
        Assert.True(vm.UseMockVisaReadOnly);
        Assert.False(vm.CanEditNativeGpibEndpoints);
        await vm.NativeGpibEndpoints[0].RemoveCommand.ExecuteAsync();
        await vm.AddNativeGpibEndpointCommand.ExecuteAsync();
        Assert.Equal(2, vm.NativeGpibEndpoints.Count);
        vm.NativeGpibEndpoints[0].Address = "GPIB0::9::INSTR";
        vm.UseMockVisa = false;
        await vm.SaveCommand.ExecuteAsync();
        Assert.Contains("Nothing was saved", vm.Status, StringComparison.Ordinal);
        Assert.True(store.AppSettings.UseMockVisa);
        vm.UseMockVisa = true;
        await vm.AddSerialEndpointCommand.ExecuteAsync();
        var serial = Assert.Single(vm.SerialEndpoints);
        serial.Slot = "Fixture serial";
        serial.Address = "COM3";
        await vm.SaveCommand.ExecuteAsync();
        Assert.Contains("Nothing was saved", vm.Status, StringComparison.Ordinal);
        Assert.Equal(0, store.SaveAppCount);
        serial.Address = "MOCK::SERIAL";
        await vm.SaveCommand.ExecuteAsync();
        Assert.Contains("Saved at", vm.Status, StringComparison.Ordinal);
        Assert.True(store.AppSettings.UseMockVisa);
        Assert.Equal(approved, store.AppSettings.NativeGpibEndpoints);
    }

    [Fact]
    public async Task Changing_a_native_driver_forgets_its_identity_even_after_the_driver_is_restored()
    {
        var folder = Directory.CreateTempSubdirectory();
        try
        {
            var meter = new NativeGpibEndpoint("GPIB0::18::INSTR", DriverId: "keysight.34461a");
            var other = new NativeGpibEndpoint("GPIB0::7::INSTR", DriverId: "keysight.34461a");
            var identities = new FileStationIdnStore(folder.FullName);
            identities.Upsert(new() { PlanId = "a", SlotName = "Meter", Resource = meter.Address, NativeRoute = meter, IdnRaw = "A,B,C,D", IdnSummary = "A B" });
            identities.Upsert(new() { PlanId = "a", SlotName = "Other", Resource = other.Address, NativeRoute = other, IdnRaw = "A,B,C,D", IdnSummary = "A B" });
            identities.Upsert(new() { PlanId = "a", SlotName = "Mock", Resource = "MOCK::DMM", IdnRaw = "A,B,C,D", IdnSummary = "A B" });
            identities.Upsert(new() { PlanId = "b", SlotName = "Mock", Resource = other.Address, UseMockVisa = true, IdnRaw = "A,B,C,D", IdnSummary = "A B" });
            identities.Upsert(new() { PlanId = "b", SlotName = "Ordinary", Resource = other.Address, UseMockVisa = false, IdnRaw = "A,B,C,D", IdnSummary = "A B" });
            var store = new FakeSettingsStore();
            store.AppSettings.NativeGpibEndpoints = [meter, other];
            var vm = new SettingsViewModel(store, new FakeOpenTapSession(), identities: identities);

            store.IsSettingsWritable = false;
            vm.NativeGpibEndpoints[0].DriverId = "hp.3458a";
            await vm.SaveCommand.ExecuteAsync();
            Assert.Equal(5, identities.List().Count);

            store.IsSettingsWritable = true;
            await vm.SaveCommand.ExecuteAsync();
            Assert.Equal("hp.3458a", store.AppSettings.NativeGpibEndpoints[0].DriverId);
            Assert.Equal(["Mock", "Mock", "Other"], identities.List().Select(item => item.SlotName).Order());
            vm.NativeGpibEndpoints[0].DriverId = meter.DriverId;
            await vm.SaveCommand.ExecuteAsync();
            Assert.Equal(meter, store.AppSettings.NativeGpibEndpoints[0]);
            Assert.Equal(["Mock", "Mock", "Other"], identities.List().Select(item => item.SlotName).Order());
        }
        finally { folder.Delete(recursive: true); }
    }

    [Theory]
    [InlineData(FileShare.Read)]
    [InlineData(FileShare.None)]
    public async Task A_locked_identity_file_is_reported_and_its_identities_do_not_return(FileShare share)
    {
        var folder = Directory.CreateTempSubdirectory();
        try
        {
            var meter = new NativeGpibEndpoint("GPIB0::18::INSTR", DriverId: "keysight.34461a");
            var identities = new FileStationIdnStore(folder.FullName);
            identities.Upsert(new() { PlanId = "a", SlotName = "Meter", Resource = meter.Address, NativeRoute = meter, IdnRaw = "A,B,C,D", IdnSummary = "A B" });
            var store = new FakeSettingsStore();
            store.AppSettings.NativeGpibEndpoints = [meter];
            var vm = new SettingsViewModel(store, new FakeOpenTapSession(), identities: identities);
            vm.NativeGpibEndpoints[0].DriverId = "hp.3458a";
            using (File.Open(Path.Combine(folder.FullName, FileStationIdnStore.FileName), FileMode.Open, FileAccess.Read, share))
            {
                await vm.SaveCommand.ExecuteAsync();
            }
            Assert.Equal("hp.3458a", store.AppSettings.NativeGpibEndpoints[0].DriverId);
            Assert.Contains("Saved at", vm.Status, StringComparison.Ordinal);
            // Only Windows refuses to replace a file that another program is reading.
            if (share == FileShare.None || OperatingSystem.IsWindows())
                Assert.Contains("identities could not be updated", vm.Status, StringComparison.Ordinal);
            // The first connection comes back, here and after a restart. Its identity must not.
            identities = new FileStationIdnStore(folder.FullName);
            Assert.Null(identities.ForgetChangedRoutes([meter]));
            Assert.Empty(identities.List());
            identities.Upsert(new() { PlanId = "a", SlotName = "Meter", Resource = meter.Address, NativeRoute = meter, IdnRaw = "A,B,C,D", IdnSummary = "A B" });
            Assert.Equal("Meter", Assert.Single(new FileStationIdnStore(folder.FullName).List()).SlotName);
        }
        finally { folder.Delete(recursive: true); }
    }

    [Fact]
    public async Task Machine_owned_signing_settings_are_read_only_and_not_saved()
    {
        var store = new FakeSettingsStore();
        store.AppSettings.PhysicalSigningBackend = PhysicalSigningBackend.Windows;
        store.AppSettings.Pkcs11LibraryPath = "approved-module";
        var vm = new SettingsViewModel(store, new FakeOpenTapSession())
        { PhysicalSigningBackend = PhysicalSigningBackend.Pkcs11, Pkcs11LibraryPath = "operator-module" };
        Assert.True(vm.PhysicalSigningBackendReadOnly);
        Assert.True(vm.Pkcs11LibraryPathReadOnly);
        await vm.SaveCommand.ExecuteAsync();
        Assert.Equal(PhysicalSigningBackend.Windows, store.AppSettings.PhysicalSigningBackend);
        Assert.Equal("approved-module", store.AppSettings.Pkcs11LibraryPath);
    }

    [Fact]
    public async Task Signing_setup_check_reports_configuration_without_card_authentication()
    {
        var vm = new SettingsViewModel(new FakeSettingsStore(), new FakeOpenTapSession())
        { Pkcs11LibraryPath = "missing-module-for-diagnostics" };
        await vm.CheckSigningSetupCommand.ExecuteAsync();
        Assert.Contains("machine-policy", vm.SigningSetupStatus);
        Assert.Contains("policy", vm.SigningSetupStatus, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("Disabled", vm.SigningSetupStatus);
        Assert.DoesNotContain("serial", vm.SigningSetupStatus, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Save_maps_fields_to_store()
    {
        var store = new FakeSettingsStore();
        var vm = new SettingsViewModel(store, new FakeOpenTapSession())
        {
            UseMockVisa = false,
            LogMinimumLevel = "Warning",
            PlotRefreshHz = 12,
            TraceInstrumentIo = true,
        };

        await vm.SaveCommand.ExecuteAsync();

        Assert.False(store.AppSettings.UseMockVisa);
        Assert.Equal("Warning", store.AppSettings.LogMinimumLevel);
        Assert.Equal(12, store.AppSettings.PlotRefreshHz);
        Assert.True(store.AppSettings.TraceInstrumentIo);
        Assert.True(store.SaveAppCount >= 1);
        Assert.Contains("Saved", vm.Status, StringComparison.OrdinalIgnoreCase);
        Assert.Contains(vm.LogLevelOptions, l => l == "Information");
    }

    [Fact]
    public async Task Save_maps_operator_credential_flags()
    {
        var store = new FakeSettingsStore();
        var vm = new SettingsViewModel(store, new FakeOpenTapSession())
        {
            UseMockOperatorCredential = false,
            RequireCredentialForOperator = true,
            RequireAttestationBeforeExport = true,
            AllowPresenceInLieuOfSigning = false,
            ProbeBadgeWhenTechnicianFocused = true,
        };

        await vm.SaveCommand.ExecuteAsync();

        Assert.False(store.AppSettings.UseMockOperatorCredential);
        Assert.True(store.AppSettings.RequireCredentialForOperator);
        Assert.True(store.AppSettings.RequireAttestationBeforeExport);
        Assert.False(store.AppSettings.AllowPresenceInLieuOfSigning);
        Assert.True(store.AppSettings.ProbeBadgeWhenTechnicianFocused);
    }

    [Fact]
    public async Task Save_maps_prefer_removable_export()
    {
        var store = new FakeSettingsStore();
        var vm = new SettingsViewModel(store, new FakeOpenTapSession());
        Assert.True(vm.PreferRemovableExport);

        vm.PreferRemovableExport = false;
        await vm.SaveCommand.ExecuteAsync();

        Assert.False(store.AppSettings.PreferRemovableExport);
        Assert.True(store.SaveAppCount >= 1);
    }

    [Fact]
    public void Constructor_loads_persisted_prefer_removable_false()
    {
        var store = new FakeSettingsStore();
        store.AppSettings.PreferRemovableExport = false;
        var vm = new SettingsViewModel(store, new FakeOpenTapSession());
        Assert.False(vm.PreferRemovableExport);
    }

    [Fact]
    public void Refresh_loads_packages_and_plugin_directories_from_session()
    {
        var openTap = new FakeOpenTapSession();
        openTap.InstalledPackages.Clear();
        openTap.InstalledPackages.Add(new() { Name = "DemoPkg", Version = "2.0.0", Path = "/tmp/DemoPkg" });
        openTap.PluginDirectories.Clear();
        openTap.PluginDirectories.Add(new() { Path = "/tmp/plugins", Source = "Settings" });

        var vm = new SettingsViewModel(new FakeSettingsStore(), openTap);
        vm.EnsurePackagesLoaded();

        _ = Assert.Single(vm.Packages);
        Assert.Equal("DemoPkg", vm.Packages[0].Name);
        _ = Assert.Single(vm.PluginDirectories);
        Assert.Equal("/tmp/plugins", vm.PluginDirectories[0].Path);
        Assert.Equal("Instrument package list refreshed.", vm.Status);
    }

    [Fact]
    public async Task Copy_path_uses_selected_package_and_clipboard_hook()
    {
        var openTap = new FakeOpenTapSession();
        var vm = new SettingsViewModel(new FakeSettingsStore(), openTap);
        vm.EnsurePackagesLoaded();
        string? copied = null;
        vm.CopyTextAsync = text =>
        {
            copied = text;
            return Task.CompletedTask;
        };
        vm.SelectedPackage = vm.Packages[0];

        await vm.CopyPathCommand.ExecuteAsync();

        Assert.Equal(vm.Packages[0].Path, copied);
        Assert.Contains("Copied path", vm.Status, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Save_skips_env_overridden_fields()
    {
        var store = new FakeSettingsStore
        {
            Provenance =
            [
                new SettingProvenance
                {
                    Key = "UseMockVisa",
                    EffectiveValue = "false",
                    Source = SettingSource.Environment,
                    SourceDetail = "HARDWARETEST_USE_MOCK_VISA",
                },
            ],
        };
        store.AppSettings.UseMockVisa = false;
        var vm = new SettingsViewModel(store, new FakeOpenTapSession())
        {
            UseMockVisa = true,
            ThemePreference = "Dark",
        };

        Assert.True(vm.UseMockVisaReadOnly);
        await vm.SaveCommand.ExecuteAsync();
        Assert.False(store.AppSettings.UseMockVisa);
        Assert.Equal("Dark", store.AppSettings.ThemePreference);
    }

    [Fact]
    public void Diagnostics_lists_provenance_rows()
    {
        var store = new FakeSettingsStore
        {
            Provenance =
            [
                new SettingProvenance
                {
                    Key = "LogMinimumLevel",
                    EffectiveValue = "Debug",
                    Source = SettingSource.CommandLine,
                    SourceDetail = "--log-level",
                },
            ],
        };
        var vm = new SettingsViewModel(store, new FakeOpenTapSession());
        Assert.Contains(vm.ProvenanceRows, r => r.Key == "LogMinimumLevel" && r.Source == "CommandLine");
    }

    [Fact]
    public async Task Copy_diagnostics_includes_build_support_block()
    {
        var buildInfo = BuildInfo.FromAssembly(typeof(SettingsViewModel).Assembly)
            .WithOpenTapEngineVersion("1.2.3");
        var store = new FakeSettingsStore
        {
            Provenance =
            [
                new SettingProvenance
                {
                    Key = "ThemePreference",
                    EffectiveValue = "Dark",
                    Source = SettingSource.SettingsFile,
                    SourceDetail = "settings.json",
                },
            ],
        };
        var vm = new SettingsViewModel(store, new FakeOpenTapSession(), buildInfo);
        string? copied = null;
        vm.CopyTextAsync = text =>
        {
            copied = text;
            return Task.CompletedTask;
        };

        await vm.CopyDiagnosticsCommand.ExecuteAsync();

        Assert.NotNull(copied);
        Assert.Contains("HardwareTest diagnostics", copied, StringComparison.Ordinal);
        Assert.Contains(buildInfo.InformationalVersion, copied, StringComparison.Ordinal);
        Assert.Contains("OpenTAP: 1.2.3", copied, StringComparison.Ordinal);
        Assert.Contains("Hardware interlock: Not wired", copied, StringComparison.Ordinal);
        Assert.Contains("OpenTAP worker: killable child process", copied, StringComparison.Ordinal);
        Assert.DoesNotContain("Shell applications:", copied, StringComparison.Ordinal);
        Assert.Contains("Catalog self-check: ok", copied, StringComparison.Ordinal);
        Assert.Contains("ThemePreference", copied, StringComparison.Ordinal);
        Assert.Contains("Copied diagnostics", vm.Status, StringComparison.OrdinalIgnoreCase);
        Assert.False(string.IsNullOrWhiteSpace(vm.AboutVersion));
        Assert.Equal(buildInfo.Version, vm.AboutVersion);
        Assert.Equal("1.2.3", vm.AboutOpenTapEngine);
    }

    [Fact]
    public void Debounced_save_fault_surfaces_on_Status()
    {
        var vm = new SettingsViewModel(new FakeSettingsStore(), new FakeOpenTapSession())
        {
            UiScheduler = action => action(),
        };

        vm.ObserveDebouncedSave(Task.FromException(new IOException("disk full")));

        Assert.Contains("disk full", vm.Status, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("Could not save settings", vm.Status, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void FormatSavedAt_is_whole_seconds_without_fraction()
    {
        var stamp = SettingsViewModel.FormatSavedAt(new DateTimeOffset(2026, 8, 14, 5, 4, 32, 847, TimeSpan.Zero));
        Assert.Equal("05:04:32", stamp);
        Assert.DoesNotContain('.', stamp);
    }

    [Fact]
    public async Task Save_status_uses_whole_seconds_not_milliseconds()
    {
        var vm = new SettingsViewModel(new FakeSettingsStore(), new FakeOpenTapSession());
        await vm.SaveCommand.ExecuteAsync();

        Assert.Matches(@"Saved at \d{2}:\d{2}:\d{2}\.", vm.Status);
        Assert.DoesNotMatch(@"Saved at \d{2}:\d{2}:\d{2}\.\d", vm.Status);
    }

    [Fact]
    public async Task Save_does_not_retrigger_debounce_from_IsBusy()
    {
        var store = new FakeSettingsStore();
        var vm = new SettingsViewModel(store, new FakeOpenTapSession())
        {
            UiScheduler = action => action(),
        };

        await vm.SaveCommand.ExecuteAsync();
        var count = store.SaveAppCount;
        Assert.True(count >= 1);

        await Task.Delay(700);

        Assert.Equal(count, store.SaveAppCount);
        Assert.False(vm.IsBusy);
    }

    [Fact]
    public void Hardware_interlock_status_is_not_wired_for_no_op()
    {
        var vm = new SettingsViewModel(new FakeSettingsStore(), new FakeOpenTapSession());
        Assert.Equal("Not wired", vm.SafetyInterlockStatus);
        Assert.DoesNotContain("armed", vm.SafetyInterlockStatus, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Station_health_one_liner_uses_clock_and_store()
    {
        var settings = new FakeSettingsStore();
        var health = new FakeStationHealthStore();
        var clock = new FakeClock(new DateTimeOffset(2026, 9, 10, 16, 0, 0, TimeSpan.Zero));
        await health.Training.WriteAsync(new StationHealthRecord
        {
            ProfileId = FileStationHealthStore.DefaultProfileId,
            MeasuredAt = clock.UtcNow.AddHours(-4),
            Verdict = StationHealthVerdicts.Pass,
        });

        var vm = new SettingsViewModel(
            settings,
            new FakeOpenTapSession(),
            stationHealthStore: health,
            clock: clock);

        Assert.True(vm.ShowStationHealthSummary);
        Assert.Contains("Pass", vm.StationHealthSummary, StringComparison.Ordinal);
        Assert.Contains("4 h ago", vm.StationHealthSummary, StringComparison.Ordinal);
    }

    [Fact]
    public async Task RefreshStationHealthSummary_does_not_debounce_save()
    {
        var store = new FakeSettingsStore();
        var health = new FakeStationHealthStore();
        var clock = new FakeClock(new DateTimeOffset(2026, 9, 10, 16, 0, 0, TimeSpan.Zero));
        var vm = new SettingsViewModel(
            store,
            new FakeOpenTapSession(),
            stationHealthStore: health,
            clock: clock)
        {
            UiScheduler = action => action(),
        };

        await Task.Delay(700);
        var count = store.SaveAppCount;
        await health.Training.WriteAsync(new StationHealthRecord
        {
            ProfileId = FileStationHealthStore.DefaultProfileId,
            MeasuredAt = clock.UtcNow.AddHours(-2),
            Verdict = StationHealthVerdicts.Pass,
        });
        vm.RefreshStationHealthSummary();
        await Task.Delay(700);

        Assert.Equal(count, store.SaveAppCount);
        Assert.Contains("Pass", vm.StationHealthSummary, StringComparison.Ordinal);
    }

    [Fact]
    public void Shell_app_summaries_list_title_and_version()
    {
        var app = new SummaryShellApplication();
        var vm = new SettingsViewModel(
            new FakeSettingsStore(),
            new FakeOpenTapSession(),
            shellApplications: [app]);

        Assert.True(vm.HasShellApps);
        Assert.Equal(["Station notes 1.0.0"], vm.ShellAppSummaries);
    }

    [Fact]
    public async Task Copy_diagnostics_includes_shell_app_summaries()
    {
        var vm = new SettingsViewModel(
            new FakeSettingsStore(),
            new FakeOpenTapSession(),
            shellApplications: [new SummaryShellApplication()]);
        string? copied = null;
        vm.CopyTextAsync = text =>
        {
            copied = text;
            return Task.CompletedTask;
        };

        await vm.CopyDiagnosticsCommand.ExecuteAsync();

        Assert.NotNull(copied);
        Assert.Contains("Shell applications:", copied, StringComparison.Ordinal);
        Assert.Contains("Station notes 1.0.0", copied, StringComparison.Ordinal);
    }

    [Fact]
    public void Empty_shell_apps_hides_summaries()
    {
        var vm = new SettingsViewModel(new FakeSettingsStore(), new FakeOpenTapSession());
        Assert.False(vm.HasShellApps);
        Assert.Empty(vm.ShellAppSummaries);
    }

    private sealed class SummaryShellApplication : IShellApplication
    {
        public string Id => "hardwaretest.notes";
        public string Title => "Station notes";
        public string Version => "1.0.0";
        public int MinHostAbi => ShellHostAbi.Current;
        public void Configure(Microsoft.Extensions.DependencyInjection.IServiceCollection services)
            => _ = services;

        public IReadOnlyList<ShellPageRegistration> Pages => [];
    }
}
