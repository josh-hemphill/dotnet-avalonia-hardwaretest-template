using HardwareTest.Core;
using HardwareTest.Core.Credentials;
using HardwareTest.Core.Engine;
using HardwareTest.Core.Hardware;
using HardwareTest.Core.Reporting;
using HardwareTest.Core.Runs;
using HardwareTest.Core.Settings;
using HardwareTest.Core.StationHealth;
using HardwareTest.Reporting;
using HardwareTest.Tests.Fixtures;
using Microsoft.Extensions.DependencyInjection;
using Serilog;
using Xunit;

namespace HardwareTest.Tests.Di;

public sealed class CoreCompositionTests
{
    [Fact]
    public async Task Core_and_reporting_composition_resolves_required_services()
    {
        Log.Logger = new LoggerConfiguration().CreateLogger();
        using var temp = new TempDataDirectory();
        var store = new SettingsStore(temp.Path);
        await store.LoadAsync();
        store.AppSettings.UseMockVisa = true;

        var services = new ServiceCollection();
        _ = services.AddHardwareTestCore(store);
        await using (var core = services.BuildServiceProvider())
        {
            Assert.Null(core.GetService<IReportService>());
            Assert.Null(core.GetService<IReportAttestationService>());
            store.AppSettings.UseMockOperatorCredential = false;
            var physical = core.GetRequiredService<IOperatorCredentialBroker>();
            Assert.False(physical.CanSignPdf);
        }

        _ = services.AddHardwareTestReporting();
        await using var sp = services.BuildServiceProvider();

        Assert.NotNull(sp.GetRequiredService<IVisaSessionFactory>());
        Assert.NotNull(sp.GetRequiredService<IRunStore>());
        Assert.NotNull(sp.GetRequiredService<IRunComparisonService>());
        _ = Assert.IsType<RunComparisonService>(sp.GetRequiredService<IRunComparisonService>());
        Assert.NotNull(sp.GetRequiredService<IReportService>());
        Assert.NotNull(sp.GetRequiredService<ISuiteRunStore>());
        Assert.NotNull(sp.GetRequiredService<IVisaResourceDiscovery>());
        Assert.NotNull(sp.GetRequiredService<VisaSessionGate>());
        Assert.NotNull(sp.GetRequiredService<IRunControl>());
        Assert.NotNull(sp.GetRequiredService<MeasurementAcquisition>());
        Assert.NotNull(sp.GetRequiredService<IDutHistoryService>());
        Assert.NotNull(sp.GetRequiredService<IStationIdnStore>());
        _ = Assert.IsType<FileStationIdnStore>(sp.GetRequiredService<IStationIdnStore>());
        _ = Assert.IsType<FileStationHealthStore>(sp.GetRequiredService<IStationHealthStore>());
        _ = Assert.IsType<StationHealthGate>(sp.GetRequiredService<IStationHealthGate>());
        Assert.NotNull(sp.GetRequiredService<ISafetyController>());
        _ = Assert.IsType<NoOpSafetyController>(sp.GetRequiredService<ISafetyController>());
        Assert.False(sp.GetRequiredService<ISafetyController>().IsArmed);
        _ = Assert.IsType<PcscOperatorCredentialBroker>(
            sp.GetRequiredService<IOperatorCredentialPresenceBroker>());
        _ = Assert.IsType<SettingsBackedCredentialBroker>(
            sp.GetRequiredService<IOperatorCredentialBroker>());
        Assert.True(sp.GetRequiredService<IOperatorCredentialBroker>().CanSignPdf);
        Assert.NotNull(sp.GetRequiredService<IReportAttestationService>());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Start_forgets_identities_of_connections_that_changed_outside_the_application(bool unreadable)
    {
        using var temp = new TempDataDirectory();
        var route = new NativeGpibEndpoint("GPIB0::18::INSTR", DriverId: "keysight.34461a");
        var kept = route with { Address = "GPIB0::7::INSTR" };
        var before = new FileStationIdnStore(temp.Path);
        before.Upsert(new() { PlanId = "a", SlotName = "Meter", Resource = route.Address, NativeRoute = route });
        before.Upsert(new() { PlanId = "a", SlotName = "Other", Resource = kept.Address, NativeRoute = kept });
        var store = new SettingsStore(temp.Path);
        store.AppSettings.NativeGpibEndpoints = [route with { DriverId = "hp.3458a" }, kept];
        await store.SaveAppSettingsAsync();
        if (unreadable) await File.WriteAllTextAsync(store.SettingsPath, "{}");
        store = new SettingsStore(temp.Path);
        await store.LoadAsync();
        var services = new ServiceCollection();
        _ = services.AddHardwareTestCore(store);
        await using var provider = services.BuildServiceProvider();
        var identities = provider.GetRequiredService<IStationIdnStore>().List();
        if (unreadable) Assert.Equal(2, identities.Count);
        else Assert.Equal("Other", Assert.Single(identities).SlotName);
    }

    [Fact]
    public async Task A_locked_identity_file_does_not_stop_the_application_from_starting()
    {
        using var temp = new TempDataDirectory();
        var route = new NativeGpibEndpoint("GPIB0::18::INSTR", DriverId: "keysight.34461a");
        new FileStationIdnStore(temp.Path).Upsert(new() { PlanId = "a", SlotName = "Meter", Resource = route.Address, NativeRoute = route });
        var store = new SettingsStore(temp.Path);
        await store.LoadAsync();
        var services = new ServiceCollection();
        _ = services.AddHardwareTestCore(store);
        await using var provider = services.BuildServiceProvider();
        // Another program reads the file, so it cannot be replaced now.
        using var held = File.Open(Path.Combine(temp.Path, FileStationIdnStore.FileName), FileMode.Open, FileAccess.Read, FileShare.Read);
        Assert.Empty(provider.GetRequiredService<IStationIdnStore>().List());
    }

    // The second program lets others read. Only Windows then refuses the write.
    [Theory]
    [InlineData(FileAccess.ReadWrite, FileShare.None)]
    [InlineData(FileAccess.Read, FileShare.Read)]
    public async Task A_short_lock_on_the_identity_file_keeps_its_identities(FileAccess access, FileShare share)
    {
        using var temp = new TempDataDirectory();
        var identities = new FileStationIdnStore(temp.Path);
        identities.Upsert(new() { PlanId = "a", SlotName = "Meter" });
        identities.Upsert(new() { PlanId = "a", SlotName = "Source", NativeRoute = new("GPIB0::9::INSTR") });
        var path = Path.Combine(temp.Path, FileStationIdnStore.FileName);
        var held = File.Open(path, FileMode.Open, access, share);
        var release = Task.Run(async () => { await Task.Delay(30); await held.DisposeAsync(); });
        Assert.Null(identities.ForgetChangedRoutes([]));
        await release;
        Assert.Equal("Meter", Assert.Single(identities.List()).SlotName);

        held = File.Open(path, FileMode.Open, access, share);
        release = Task.Run(async () => { await Task.Delay(30); await held.DisposeAsync(); });
        identities.Upsert(new() { PlanId = "a", SlotName = "Load" });
        await release;
        Assert.Equal(["Meter", "Load"], identities.List().Select(record => record.SlotName));

        held = File.Open(path, FileMode.Open, access, share);
        release = Task.Run(async () => { await Task.Delay(30); await held.DisposeAsync(); });
        Assert.Equal(["Meter", "Load"], identities.List().Select(record => record.SlotName));
        await release;
    }

    [Fact]
    public async Task Outdated_identities_stay_hidden_when_the_marker_cannot_be_written()
    {
        using var temp = new TempDataDirectory();
        var identities = new FileStationIdnStore(temp.Path);
        identities.Upsert(new() { PlanId = "a", SlotName = "Meter" });
        var path = Path.Combine(temp.Path, FileStationIdnStore.FileName);
        _ = Directory.CreateDirectory(path + ".outdated");
        await using (File.Open(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            Assert.NotNull(identities.ForgetChangedRoutes([]));
        Assert.Empty(identities.List());
    }

    [Theory]
    [InlineData("""{"records":[null]}""")]
    [InlineData("""{"records":null}""")]
    [InlineData("""{"records":[{"planId":null,"slotName":"Meter"}]}""")]
    [InlineData("""{"records":[{"planId":"a","slotName":null}]}""")]
    [InlineData("""{"records":[{"planId":"a","slotName":"Meter","resource":null}]}""")]
    [InlineData("null")]
    [InlineData("{}")]
    [InlineData("{")]
    public async Task A_damaged_identity_file_is_kept_and_does_not_stop_the_application_from_starting(string damaged)
    {
        using var temp = new TempDataDirectory();
        var path = Path.Combine(temp.Path, FileStationIdnStore.FileName);
        await File.WriteAllTextAsync(path, damaged);
        var store = new SettingsStore(temp.Path);
        await store.LoadAsync();
        var services = new ServiceCollection();
        _ = services.AddHardwareTestCore(store);
        await using var provider = services.BuildServiceProvider();
        var identities = provider.GetRequiredService<IStationIdnStore>();
        Assert.Empty(identities.List());
        Assert.Null(identities.Find("a", "Meter"));
        Assert.Equal(damaged, await File.ReadAllTextAsync(path));
        identities.Upsert(new() { PlanId = "a", SlotName = "Meter" });
        Assert.Equal("Meter", Assert.Single(identities.List()).SlotName);
        Assert.Equal(damaged, await File.ReadAllTextAsync(path + ".damaged"));
    }
}
