using System.Runtime.InteropServices;
using System.Text.Json;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.VisualTree;
using HardwareTest.Core.Hardware;
using HardwareTest.Core.Serialization;
using HardwareTest.Core.Settings;
using HardwareTest.Features.Instruments;
using HardwareTest.OpenTap.Host;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace HardwareTest.E2E.Tests;

[Collection("E2E")]
public sealed class VisaRuntimePreflightTests : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("visa-runtime-");

    [Fact]
    public void Runtime_inventory_differentiates_missing_disabled_incompatible_and_unknown_providers()
    {
        string[] interfaces = ["GPIB3::INTFC"];
        static IEnumerable<string> NoFind(string _)
        {
            throw new InvalidOperationException("Unexpected inventory");
        }

        var missing = VisaRuntimeInventory.Inspect(interfaces, () => false, NoFind);
        Assert.Equal(VisaRuntimeStatus.MissingProvider, missing.Status);
        Assert.Contains("install", missing.Message, StringComparison.OrdinalIgnoreCase);
        foreach (var failure in new Exception[]
        {
            new DllNotFoundException(),
            new BadImageFormatException(),
            new TypeInitializationException("Provider", new FileLoadException()),
            new EntryPointNotFoundException(),
        })
        {
            var result = VisaRuntimeInventory.Inspect(interfaces, () => throw failure, NoFind);
            Assert.Equal(VisaRuntimeStatus.LoadFailure, result.Status);
            Assert.Contains("x64", result.Message, StringComparison.Ordinal);
        }
        Assert.Equal(VisaRuntimeStatus.Unverified, VisaRuntimeInventory.Inspect(interfaces, () => true,
            _ => throw new NotSupportedException()).Status);
        Assert.Equal(VisaRuntimeStatus.Unverified, VisaRuntimeInventory.Inspect([], () => true, NoFind).Status);
        Assert.Equal(VisaRuntimeStatus.Unverified, VisaRuntimeInventory.CheckPlatform(false, Architecture.X64, Architecture.X64)?.Status);
        Assert.Equal(VisaRuntimeStatus.Unverified, VisaRuntimeInventory.CheckPlatform(true, Architecture.Arm64, Architecture.X64)?.Status);
        Assert.Equal(VisaRuntimeStatus.LoadFailure, VisaRuntimeInventory.CheckPlatform(true, Architecture.X64, Architecture.X86)?.Status);
        Assert.Null(VisaRuntimeInventory.CheckPlatform(true, Architecture.X64, Architecture.X64));
    }

    [Fact]
    public void Absent_or_rejected_station_approval_prevents_inventory()
    {
        var policyChecks = 0;
        var providerCalls = 0;
        var settings = Station();
        VisaRuntimeResult Check()
        {
            return VisaRuntimeInventory.ProbeStation(settings,
                () => { policyChecks++; throw new InvalidDataException(); },
                () => { providerCalls++; return true; }, _ => []);
        }

        Assert.Equal(VisaRuntimeStatus.Unverified, VisaRuntimeInventory.CheckMode(settings, null)?.Status);
        settings.UseMockVisa = true;
        Assert.Equal(VisaRuntimeStatus.Unverified, Check().Status);
        settings.UseMockVisa = false;
        settings.NativeGpibSimulation = new("script", "unused");
        Assert.Equal(VisaRuntimeStatus.Unverified, Check().Status);
        settings.NativeGpibSimulation = null;
        Assert.Equal(0, policyChecks);
        var refused = Check();
        Assert.Equal(VisaRuntimeStatus.Unverified, refused.Status);
        Assert.Contains("policy", refused.Message, StringComparison.Ordinal);
        Assert.Equal(1, policyChecks);
        Assert.Equal(0, providerCalls);
    }

    [Fact]
    public void Only_expected_interfaces_count_even_if_an_instrument_has_the_same_board_number()
    {
        var expected = VisaRuntimeInventory.Controllers(Station());
        Assert.Equal(["GPIB2::INTFC", "GPIB3::INTFC"], expected);
        var result = VisaRuntimeInventory.Inspect(expected, () => true, pattern =>
        {
            Assert.Equal("GPIB?*::INTFC", pattern);
            return ["gpib2::intfc", "GPIB3::7::INSTR", "GPIB30::INTFC"];
        });
        Assert.Equal(VisaRuntimeStatus.ControllerUnavailable, result.Status);
        Assert.Contains("GPIB3::INTFC", result.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("GPIB2", result.Message, StringComparison.Ordinal);
        Assert.Contains("driver", result.Message, StringComparison.Ordinal);
        Assert.Equal(VisaRuntimeStatus.Available, VisaRuntimeInventory.Inspect(expected, () => true, _ => expected).Status);
        Assert.Equal(VisaRuntimeStatus.ControllerUnavailable, VisaRuntimeInventory.Inspect(expected, () => true, _ => []).Status);
    }

    [AvaloniaFact]
    public async Task Bound_check_is_explicit_exclusive_and_never_opens_or_runs_discovery()
    {
        var app = E2EHarness.RequireApp();
        using var shown = E2EHarness.ShowMainWindow();
        var store = new SettingsStore(_root.FullName);
        store.AppSettings.UseMockVisa = false;
        store.AppSettings.NativeGpibEndpoints = Station().NativeGpibEndpoints;
        var bench = new BenchOperationCoordinator();
        var guard = new NoIo();
        var calls = 0;
        var vm = new InstrumentsViewModel(store, guard, app.Services.GetRequiredService<IOpenTapHostCatalog>(), guard,
            visaModeController: guard, bench: bench)
        {
            CheckRuntime = expected =>
            {
                Assert.Equal(BenchOperation.VisaPreflight, bench.Current);
                calls++;
                return new(VisaRuntimeInventory.Inspect(expected, () => false, _ => []));
            },
        };
        shown.Main.NavigateToPageId("Instruments");
        shown.Main.CurrentPage = vm;
        await vm.RefreshSlotsCommand.ExecuteAsync();
        await E2EHarness.PumpUiAsync();
        var button = Assert.Single(shown.Window.GetVisualDescendants().OfType<Button>(),
            control => AutomationProperties.GetName(control) == "Check VISA runtime" && control.IsEffectivelyVisible);
        var status = Assert.Single(shown.Window.GetVisualDescendants().OfType<TextBlock>(),
            control => AutomationProperties.GetName(control) == "Instrument setup status" && control.IsEffectivelyVisible);
        Assert.Same(vm.CheckVisaRuntimeCommand, button.Command);
        Assert.Equal(0, calls);

        Assert.True(bench.TryEnter(BenchOperation.Run, out var lease, out _));
        using (lease)
        {
            await vm.CheckVisaRuntimeCommand.ExecuteAsync();
            Assert.Contains("busy", vm.Status, StringComparison.OrdinalIgnoreCase);
        }
        guard.EffectiveUseMockVisa = true;
        await vm.CheckVisaRuntimeCommand.ExecuteAsync();
        Assert.Contains("Mock", vm.Status, StringComparison.Ordinal);
        guard.EffectiveUseMockVisa = false;
        store.AppSettings.NativeGpibSimulation = new("example", "unused");
        await vm.CheckVisaRuntimeCommand.ExecuteAsync();
        Assert.Contains("scripted", vm.Status, StringComparison.Ordinal);
        store.AppSettings.NativeGpibSimulation = null;
        store.AppSettings.UseMockVisa = true;
        await vm.CheckVisaRuntimeCommand.ExecuteAsync();
        Assert.Contains("Mock", vm.Status, StringComparison.Ordinal);
        Assert.Equal(0, calls);

        store.AppSettings.UseMockVisa = false;
        OperatorWorkflowUiTests.Click(button);
        await E2EHarness.WaitUntilAsync(() => !vm.IsBusy && status.Text?.Contains("No enabled IVI", StringComparison.Ordinal) == true);
        Assert.Equal(1, calls);
        Assert.Equal(0, guard.Calls);
        Assert.Null(bench.Current);
        Assert.Empty(vm.DiscoveredVisa);
    }

    [AvaloniaFact]
    public async Task Changing_saved_controllers_invalidates_only_the_displayed_inventory()
    {
        var app = E2EHarness.RequireApp();
        using var shown = E2EHarness.ShowMainWindow();
        var store = new SettingsStore(_root.FullName);
        store.AppSettings.UseMockVisa = false;
        store.AppSettings.NativeGpibEndpoints = [new("GPIB8::1::INSTR")];
        var guard = new NoIo();
        var vm = new InstrumentsViewModel(store, guard, app.Services.GetRequiredService<IOpenTapHostCatalog>(), guard,
            visaModeController: guard, bench: new BenchOperationCoordinator())
        {
            CheckRuntime = expected => new(VisaRuntimeInventory.Inspect(expected, () => true, _ => expected)),
        };
        shown.Main.NavigateToPageId("Instruments");
        shown.Main.CurrentPage = vm;
        await vm.RefreshSlotsCommand.ExecuteAsync();
        await E2EHarness.PumpUiAsync();
        await vm.CheckVisaRuntimeCommand.ExecuteAsync();
        var success = vm.Status;
        Assert.Contains("VISA lists", success, StringComparison.Ordinal);

        shown.Main.NavigateToPageId("RunTest");
        await SaveEndpoint("GPIB8::4::INSTR");
        Assert.Equal(success, vm.Status);
        await SaveEndpoint("GPIB9::4::INSTR");
        shown.Main.NavigateToPageId("Instruments");
        shown.Main.CurrentPage = vm;
        await E2EHarness.PumpUiAsync();
        Assert.Contains("Station configuration changed", vm.Status, StringComparison.Ordinal);
        var status = Assert.Single(shown.Window.GetVisualDescendants().OfType<TextBlock>(),
            control => AutomationProperties.GetName(control) == "Instrument setup status" && control.IsEffectivelyVisible);
        Assert.Equal(vm.Status, status.Text);

        await vm.CheckVisaRuntimeCommand.ExecuteAsync();
        Assert.Equal(success, vm.Status);
        vm.FocusProgram("other-program");
        var navigation = vm.Status;
        Assert.Contains("was not found", navigation, StringComparison.Ordinal);
        await SaveEndpoint("GPIB10::4::INSTR");
        Assert.Equal(navigation, vm.Status);
        Assert.Equal(0, guard.Calls);

        async Task SaveEndpoint(string endpoint)
        {
            store.AppSettings.NativeGpibEndpoints = [new(endpoint)];
            await store.SaveAppSettingsAsync();
            await E2EHarness.PumpUiAsync();
        }
    }

    [AvaloniaFact]
    public async Task Program_navigation_during_a_check_keeps_its_guidance()
    {
        var app = E2EHarness.RequireApp();
        var store = new SettingsStore(_root.FullName);
        store.AppSettings.UseMockVisa = false;
        store.AppSettings.NativeGpibEndpoints = Station().NativeGpibEndpoints;
        var guard = new NoIo();
        using var started = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        var vm = new InstrumentsViewModel(store, guard, app.Services.GetRequiredService<IOpenTapHostCatalog>(), guard,
            visaModeController: guard, bench: new BenchOperationCoordinator())
        {
            CheckRuntime = expected =>
            {
                started.Set();
                Assert.True(release.Wait(TimeSpan.FromSeconds(10)));
                return new(VisaRuntimeInventory.Inspect(expected, () => true, _ => expected));
            },
        };

        var check = vm.CheckVisaRuntimeCommand.ExecuteAsync();
        await E2EHarness.WaitUntilAsync(() => started.IsSet);
        vm.FocusProgram("missing");
        var guidance = vm.Status;
        Assert.Contains("was not found", guidance, StringComparison.Ordinal);
        release.Set();
        await check.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(guidance, vm.Status);
        Assert.False(vm.IsBusy);

        await vm.CheckVisaRuntimeCommand.ExecuteAsync();
        Assert.Contains("VISA lists", vm.Status, StringComparison.Ordinal);
        Assert.Equal(0, guard.Calls);
    }

    [AvaloniaTheory]
    [InlineData("kill-failed")]
    [InlineData("exit-delayed")]
    [InlineData("wait-failed")]
    public async Task Inventory_retains_the_bench_until_helper_exit(string failure)
    {
        var app = E2EHarness.RequireApp();
        var store = new SettingsStore(_root.FullName);
        store.AppSettings.UseMockVisa = false;
        store.AppSettings.NativeGpibEndpoints = Station().NativeGpibEndpoints;
        var bench = new BenchOperationCoordinator();
        var guard = new NoIo();
        using var helper = new InventoryHelper(failure);
        var vm = new InstrumentsViewModel(store, guard, app.Services.GetRequiredService<IOpenTapHostCatalog>(), guard,
            visaModeController: guard, bench: bench)
        {
            CheckRuntime = _ => VisaPreflightCommand.CheckHelper(helper),
        };

        var check = vm.CheckVisaRuntimeCommand.ExecuteAsync();
        try
        {
            await E2EHarness.WaitUntilAsync(() => vm.Status.Contains("exit is unconfirmed", StringComparison.Ordinal));
            await E2EHarness.WaitUntilAsync(() => helper.Rechecked);
            Assert.True(vm.IsBusy);
            var warning = vm.Status;
            vm.FocusProgram("unbound", "meter");
            Assert.Equal(warning, vm.Status);
            Assert.Contains("Keep the station idle", vm.Status, StringComparison.Ordinal);
            // Another command cannot end the busy state this check still owns.
            await vm.QuerySelectedIdnCommand.ExecuteAsync();
            await vm.CheckVisaRuntimeCommand.ExecuteAsync();
            await vm.RefreshVisaDiscoverCommand.ExecuteAsync();
            await vm.RefreshOpenTapDiscoverCommand.ExecuteAsync();
            Assert.True(vm.IsBusy);
            Assert.Equal(warning, vm.Status);
            Assert.False(helper.Disposed);
            Assert.False(check.IsCompleted);
            Assert.Equal(1, helper.Kills);
            Assert.Equal(BenchOperation.VisaPreflight, bench.Current);
            Assert.False(bench.TryEnter(BenchOperation.Run, out _, out _));
            Assert.False(bench.TryEnter(BenchOperation.ModeSwap, out _, out _));
        }
        finally
        {
            helper.Exited = true;
            await check.WaitAsync(TimeSpan.FromSeconds(5));
        }

        Assert.True(helper.Disposed);
        Assert.False(vm.IsBusy);
        Assert.Contains("has exited", vm.Status, StringComparison.Ordinal);
        vm.FocusProgram("missing");
        Assert.Contains("was not found", vm.Status, StringComparison.Ordinal);
        Assert.Equal(0, guard.Calls);
        foreach (var operation in new[] { BenchOperation.Run, BenchOperation.ModeSwap })
        {
            Assert.True(bench.TryEnter(operation, out var lease, out _));
            lease!.Dispose();
        }
    }

    [Fact]
    public void Confirmed_termination_does_not_delay_retry()
    {
        using var helper = new InventoryHelper("timeout");
        var attempt = VisaPreflightCommand.CheckHelper(helper);
        Assert.Equal(VisaRuntimeStatus.Unverified, attempt.Result.Status);
        Assert.Contains("timed out", attempt.Result.Message, StringComparison.Ordinal);
        Assert.Null(attempt.PendingExit);
        Assert.True(helper.Disposed);
        Assert.Equal(1, helper.Kills);
        Assert.Equal(2000, helper.LastWait);
    }

    [Fact]
    public void Confirmed_normal_exit_preserves_the_result()
    {
        using var helper = new InventoryHelper("success");
        var attempt = VisaPreflightCommand.CheckHelper(helper);
        Assert.Equal(VisaRuntimeStatus.Available, attempt.Result.Status);
        Assert.Null(attempt.PendingExit);
        Assert.True(helper.Disposed);
        Assert.Equal(0, helper.Kills);
    }

    [Fact]
    public void Inventory_requires_an_explicit_status_and_nonblank_message()
    {
        foreach (var text in new[]
        {
            """{"Message":"No status supplied"}""",
            """{"Status":0}""",
            """{"Status":0,"Message":null}""",
            """{"Status":0,"Message":"   "}""",
            """{"Status":42,"Message":"Unexpected status"}""",
            """{"Status":1,"Status":0,"Message":"Duplicate status"}""",
            "null",
            "{",
        })
        {
            var result = VisaPreflightCommand.FromWorkerOutput(0, text);
            Assert.Equal(VisaRuntimeStatus.Unverified, result.Status);
            Assert.Equal(2, VisaPreflightCommand.ExitCode(result));
        }

        foreach (var status in Enum.GetValues<VisaRuntimeStatus>())
        {
            var expected = new VisaRuntimeResult(status, "Controller inventory");
            var output = JsonSerializer.Serialize(expected, VisaInventoryJson.Default.VisaRuntimeResult);
            Assert.Equal(expected, VisaPreflightCommand.FromWorkerOutput(0, output));
            Assert.Equal(VisaRuntimeStatus.Unverified, VisaPreflightCommand.FromWorkerOutput(1, output).Status);
        }
    }

    private sealed class InventoryHelper(string failure) : IVisaInventoryHelper
    {
        internal volatile bool Exited;
        internal volatile bool Rechecked;
        internal bool Disposed { get; private set; }
        internal int Kills { get; private set; }
        internal int LastWait { get; private set; }

        public VisaRuntimeResult ReadAfterExit(CancellationToken token) => failure switch
        {
            "success" => new(VisaRuntimeStatus.Available, "Controller available"),
            "wait-failed" => throw new IOException(),
            _ => throw new OperationCanceledException(token),
        };

        public bool WaitForExit(int milliseconds)
        {
            LastWait = milliseconds;
            if (Kills != 0 && milliseconds == 0) Rechecked = true;
            if (failure == "wait-failed" && Kills != 0 && !Exited) throw new IOException();
            return Exited;
        }

        public void Kill()
        {
            Kills++;
            if (failure == "kill-failed") throw new InvalidOperationException();
            if (failure == "timeout") Exited = true;
        }

        public void Dispose() => Disposed = true;
    }

    [Fact]
    public void Native_validation_uses_real_installed_mode_only_after_passive_seed_validation()
    {
        var app = _root.CreateSubdirectory("app").FullName;
        var programs = _root.CreateSubdirectory("app/Programs").FullName;
        var seed = _root.CreateSubdirectory("seed").FullName;
        var data = _root.CreateSubdirectory("data").FullName;
        var plugins = _root.CreateSubdirectory("seed/plugins/inventory").FullName;
        using var fixture = new OperatorReviewPlanFixture();
        var plan = Path.Combine(programs, "visa-" + Path.GetFileName(fixture.PlanPath));
        File.Copy(fixture.PlanPath, plan);
        File.Copy(fixture.SidecarPath, Path.ChangeExtension(plan, ".program.json"));
        var saved = Station();
        Write(seed, new AppSettings { UseMockVisa = false, NativeGpibEndpoints = [new("GPIB5::7::INSTR")] });
        Write(data, saved);
        var calls = 0;
        var provider = false;
        var savedEnvironment = Environment.GetEnvironmentVariable("HARDWARETEST_USE_MOCK_VISA");
        try
        {
            Environment.SetEnvironmentVariable("HARDWARETEST_USE_MOCK_VISA", null);
            Validate(0, null, "--deployment-validate", plan, plugins);
            Validate(0, null, "--deployment-validate-native", plan, plugins);
            Assert.Equal(0, calls);
            Validate(1, "MissingProvider", "--deployment-validate-native", plan, plugins, "--visa-preflight");
            provider = true;
            Validate(0, "Available", "--deployment-validate-native", plan, "--visa-preflight");
            Assert.Equal(2, calls);

            Environment.SetEnvironmentVariable("HARDWARETEST_USE_MOCK_VISA", "true");
            Validate(2, "Unverified", "--deployment-validate-native", plan, "--visa-preflight");
            Environment.SetEnvironmentVariable("HARDWARETEST_USE_MOCK_VISA", "false");
            saved.UseMockVisa = true;
            Write(data, saved);
            Validate(2, "Unverified", "--deployment-validate-native", plan, "--visa-preflight");
            saved.UseMockVisa = false;
            saved.NativeGpibSimulation = new("script", "unused");
            Write(data, saved);
            Validate(2, "Unverified", "--deployment-validate-native", plan, "--visa-preflight");
            // Operator refuses a misspelled or repeated script, so no provider may be asked either.
            var script = """ "nativeGpibSimulation":{"path":"script","sha256":"unused"}""";
            foreach (var damaged in new[] { script.Replace("nativeGpib", "NativeGpib", StringComparison.Ordinal), script + ""","nativeGpibSimulation":null""",
                script.Replace("Simulation", "Simulations", StringComparison.Ordinal) })
            {
                saved.NativeGpibSimulation = null;
                Write(data, saved);
                var file = Path.Combine(data, "settings.json");
                var text = File.ReadAllText(file);
                File.WriteAllText(file, text[..text.LastIndexOf('}')] + "," + damaged + "}");
                Validate(2, "Unverified", "--deployment-validate-native", plan, "--visa-preflight");
            }
            Write(data, saved);
            saved.UseMockVisa = true;
            Write(seed, saved);
            Validate(2, "Unverified", "--deployment-validate-native", plan, "--visa-preflight");
            Write(seed, new AppSettings());
            Validate(1, "NATIVE_INVENTORY", "--deployment-validate-native", plan, "--visa-preflight");
            Assert.Equal(2, calls);
        }
        finally { Environment.SetEnvironmentVariable("HARDWARETEST_USE_MOCK_VISA", savedEnvironment); }

        void Validate(int code, string? diagnostic, params string[] args)
        {
            using var output = new StringWriter();
            Assert.True(DeploymentSmokeCommand.TryRun(args, app, out var actual, output, expected =>
            {
                calls++;
                return VisaRuntimeInventory.Inspect(expected, () => provider, _ => ["GPIB2::INTFC", "GPIB3::INTFC"]);
            }));
            Assert.True(actual == code, output.ToString());
            if (diagnostic is not null) Assert.Contains(diagnostic, output.ToString(), StringComparison.Ordinal);
            else Assert.DoesNotContain("VISA preflight", output.ToString(), StringComparison.Ordinal);
        }
    }

    [Fact]
    public void Isolated_helper_rechecks_the_installed_mode_and_controller_snapshot_before_any_ivi_call()
    {
        var app = _root.CreateSubdirectory("app").FullName;
        var data = _root.CreateSubdirectory("data").FullName;
        var saved = Station();
        Assert.Contains("settings.json", Check().Message, StringComparison.Ordinal);
        Write(data, saved);
        // A mismatched request cannot enumerate any provider, even on a Windows test host.
        var previous = Environment.GetEnvironmentVariable("HARDWARETEST_USE_MOCK_VISA");
        try
        {
            Environment.SetEnvironmentVariable("HARDWARETEST_USE_MOCK_VISA", null);
            Assert.Contains("changed", Check().Message, StringComparison.Ordinal);
        }
        finally { Environment.SetEnvironmentVariable("HARDWARETEST_USE_MOCK_VISA", previous); }
        saved.UseMockVisa = true;
        Write(data, saved);
        Assert.Contains("Mock", Check().Message, StringComparison.Ordinal);
        saved.UseMockVisa = false;
        saved.NativeGpibSimulation = new("script", "unused");
        Write(data, saved);
        Assert.Contains("scripted", Check().Message, StringComparison.Ordinal);

        VisaRuntimeResult Check()
        {
            using var output = new StringWriter();
            Assert.Equal(0, VisaPreflightCommand.RunWorker(app, "GPIB10::INTFC", output));
            var result = JsonSerializer.Deserialize(output.ToString(), VisaInventoryJson.Default.VisaRuntimeResult);
            Assert.NotNull(result);
            Assert.Equal(VisaRuntimeStatus.Unverified, result.Status);
            return result;
        }
    }

    private static AppSettings Station() => new()
    {
        UseMockVisa = false,
        NativeGpibEndpoints = [new("GPIB2::1::INSTR"), new("GPIB2::2::5::INSTR"), new("GPIB3::7::INSTR")],
    };

    private static void Write(string root, AppSettings settings) =>
        File.WriteAllBytes(Path.Combine(root, "settings.json"), JsonSerializer.SerializeToUtf8Bytes(settings, AppJsonContext.Default.AppSettings));

    private sealed class NoIo : IVisaModeController, IVisaResourceDiscovery, IVisaSessionFactory
    {
        internal int Calls { get; private set; }
        public bool EffectiveUseMockVisa { get; set; }
        public event EventHandler? ModeApplied { add { } remove { } }
        public bool TryApply(bool wantMock, out string statusMessage) => throw new NotSupportedException();
        public Task<IReadOnlyList<VisaResourceInfo>> FindAsync(CancellationToken cancellationToken = default)
        { Calls++; throw new NotSupportedException(); }
        public Task<IVisaSession> OpenAsync(string resourceName, CancellationToken cancellationToken = default)
        { Calls++; throw new NotSupportedException(); }
    }

    public void Dispose() => _root.Delete(recursive: true);
}
