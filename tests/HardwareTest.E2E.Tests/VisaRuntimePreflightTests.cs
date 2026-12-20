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
                return VisaRuntimeInventory.Inspect(expected, () => false, _ => []);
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
            saved.NativeGpibSimulation = null;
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
