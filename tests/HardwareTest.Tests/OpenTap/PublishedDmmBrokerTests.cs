using System.Reflection;
using HardwareTest.Core.Engine;
using HardwareTest.Core.Hardware;
using HardwareTest.Core.Settings;
using HardwareTest.OpenTap.Host;
using HardwareTest.OpenTap.Plugins.Instruments;
using HardwareTest.Tests.Fixtures;
using HardwareTest.Tests.Hardware;
using InstrumentComponents.Drivers;
using InstrumentComponents.Drivers.Catalog;
using OpenTap;
using Xunit;

namespace HardwareTest.Tests.OpenTap;

[Collection("OpenTapSerial")]
public sealed class PublishedDmmBrokerTests
{
    [Theory]
    [InlineData(null, 5000, true)]
    [InlineData(null, 30_000, false)]
    [InlineData(30_000, 30_000, true)]
    [InlineData(30_000, 5000, false)]
    [InlineData(1, 100, true)]
    [InlineData(1, 5000, false)]
    [InlineData(130_000, 120_000, true)]
    [InlineData(130_000, 5000, false)]
    public void Installed_preflight_matches_the_published_timeout_without_opening_a_device(int? authored, int station, bool valid)
    {
        using var root = new TempDataDirectory();
        var path = Path.Combine(root.Path, "published.TapPlan");
        var plan = new TestPlan();
        var meter = PublishedLibraryFixture.CreateDmm();
        meter.Name = "Meter";
        if (authored is int timeout) meter.GetType().GetProperty("IoTimeoutMilliseconds")!.SetValue(meter, timeout);
        var type = PublishedLibraryFixture.Assembly.GetType("InstrumentComponents.OpenTap.IdentityQueryStep", true)!;
        var step = (ITestStep)Activator.CreateInstance(type)!;
        type.GetProperty("Instrument")!.SetValue(step, meter);
        plan.ChildTestSteps.Add(step);
        plan.ChildTestSteps.Add(new HardwareTest.OpenTap.Plugins.Basic.SafeShutdownStep());
        plan.Save(path);

        var settings = new AppSettings
        {
            NativeGpibEndpoints = [new("GPIB246::7::INSTR", IoTimeoutMilliseconds: station)],
            PlanSlotOverrides = [new() { PlanId = "published", SlotName = "Meter", Resource = "GPIB246::7::INSTR" }],
        };
        var broker = new RecordingVisaBroker();
        var provider = PublishedLibraryFixture.ProviderProperty;
        var previous = provider.GetValue(null);
        try
        {
            Assert.True(InstrumentComponentsScpiIo.TryRegisterProvider(broker));
            var report = PlanContractValidator.ValidateFile(path, new() { Settings = settings, ValidateNativeInventory = true });
            var context = StationDeviceContext.ForDeployment("published", settings);
            var slot = Assert.Single(InstrumentSlotCollector.FromPlan(plan, context, "published"));
            var inventory = new StationSlotInventory(settings, useMockVisa: false);
            var saved = Assert.Single(inventory.Describe(plan, "published", settings.PlanSlotOverrides));
            Assert.Equal(slot.ConfigurationIssue, saved.Effective.ConfigurationIssue);
            var cleared = saved.Preview("");
            Assert.Equal("MOCK::INSTR0", cleared.ResourceName);
            Assert.Empty(cleared.ConfigurationIssue);
            var authoredSlot = Assert.Single(inventory.Describe(plan, "published", []));
            var edited = authoredSlot.Preview("GPIB246::7::INSTR");
            Assert.Equal("GPIB246::7::INSTR", edited.ResourceName);
            Assert.Equal(slot.ConfigurationIssue, edited.ConfigurationIssue);
            if (valid)
            {
                Assert.False(report.HasErrors, string.Join(" / ", report.Findings.Select(f => f.Message)));
                Assert.Empty(slot.ConfigurationIssue);
                Assert.Equal("GPIB246::7::INSTR", slot.ResourceName);
                using var overlay = PlanDeviceOverlay.Apply(plan, context);
            }
            else
            {
                Assert.Contains(report.Findings, f => f.Severity == PlanContractSeverity.Error && f.Message.Contains("I/O timeout", StringComparison.Ordinal));
                Assert.Contains("I/O timeout", slot.ConfigurationIssue, StringComparison.Ordinal);
                _ = Assert.Throws<ArgumentException>(() => PlanDeviceOverlay.Apply(plan, context));
            }
            Assert.Equal("MOCK::INSTR0", InstrumentResourceAccess.GetResource(meter));
            Assert.False(meter.IsConnected);
            Assert.Equal(0, broker.OpenCount);
        }
        finally { provider.SetValue(null, previous); }
    }

    [Theory]
    [InlineData(null, 5000)]
    [InlineData(100, 100)]
    [InlineData(30_000, 30_000)]
    [InlineData(120_000, 120_000)]
    public void Managed_registered_device_configures_the_broker_before_the_measurement(int? plan, int expected)
    {
        _ = PublishedLibraryFixture.Assembly;
        var broker = new RecordingVisaBroker();
        var device = new RegisteredInstrument { DriverId = "keysight.34461a", VisaAddress = "MOCK::meter", IoTimeoutMilliseconds = plan };
        var previous = RegisteredDevices.Connector;
        var resolver = RegisteredDevices.BindingResolver;
        try
        {
            RegisteredDevices.BindingResolver = null;
            RegisteredDevices.Connector = timeout => new BrokerDeviceConnector(broker, timeout);
            device.Open();
            try
            {
                Assert.Equal(1.25, device.Invoke(new DmmMeasureVoltageDcRequest(null)).IntoQuantity().Value);
                Assert.Equal(expected, broker.LastSession!.QueryTimeout);
            }
            finally { device.Close(); }
            Assert.True(broker.LastSession!.Disposed);
        }
        finally { RegisteredDevices.Connector = previous; RegisteredDevices.BindingResolver = resolver; }
    }

    [Fact]
    public async Task Managed_Gpib_transaction_holds_the_broker_gate_against_a_second_session()
    {
        var gate = new VisaSessionGate();
        var broker = new VisaModeController(true, gate, new RunControl(gate));
        // Native declarations persist for the process. Keep this managed-only
        // fixture on a dedicated board with two distinct physical endpoints.
        await using var diagnostics = await broker.OpenAsync("GPIB230::22::INSTR");
        var connector = new BrokerDeviceConnector(broker, TimeSpan.FromSeconds(5));
        using var device = connector.Open(new(new(new("scpi", "GPIB230::23::INSTR"), new()), ConnectionOwnership.Owned));
        using var queued = new ManualResetEventSlim();
        using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        Task<string>? pending = null;
        Task<string> diagnostic;
        using (var operation = device.BeginTransaction())
        {
            Assert.NotNull(operation);
            device.Write("CONF:VOLT:DC");
            diagnostic = Task.Run(async () =>
            {
                pending = diagnostics.QueryAsync("*IDN?", cancellation.Token);
                queued.Set();
                return await pending;
            });
            Assert.True(queued.Wait(TimeSpan.FromSeconds(5)));
            Assert.False(pending!.IsCompleted);
            Assert.Equal("1", device.Query(":VOLT:DC:NPLC?"));
            operation.Complete();
        }

        Assert.Contains("HardwareTestDemo", await diagnostic.WaitAsync(TimeSpan.FromSeconds(5)), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Managed_Gpib_open_budget_also_covers_registered_device_timeout_configuration()
    {
        var gate = new VisaSessionGate();
        var native = VisaCompleteMessageTests.SessionProxy.Create("1.25", Ivi.Visa.ReadStatus.EndReceived);
        var proxy = (VisaCompleteMessageTests.SessionProxy)(object)native;
        var timeoutWrites = 0;
        proxy.OnTimeoutAccess = () => timeoutWrites++;
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var configurationFailure = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        Task? competing = null;
        proxy.OnResourceName = () => competing = gate.RunAsync(_ => release.Task, CancellationToken.None);
        var broker = new VisaModeController(false, gate, new RunControl(gate),
            buildInners: (_, sharedGate, _) => (new IviVisaSessionFactory(sharedGate, _ => native), new MockVisaResourceDiscovery()));
        var connector = new BrokerDeviceConnector(broker, TimeSpan.FromSeconds(1));

        var opening = Task.Run(() =>
        {
            var previous = BrokerDeviceConnector.OnDeviceFailure;
            BrokerDeviceConnector.OnDeviceFailure = failure => configurationFailure.TrySetResult(failure);
            try
            {
                using var device = connector.Open(new(new(new("scpi", "GPIB230::22::INSTR"), new()), ConnectionOwnership.Owned));
            }
            finally
            {
                BrokerDeviceConnector.OnDeviceFailure = previous;
            }
        });
        try
        {
            var failure = await configurationFailure.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Contains("(configure timeout): timed out after 1000 ms", failure, StringComparison.Ordinal);
            Assert.Equal(1, timeoutWrites);
            Assert.False(proxy.Closed);
            Assert.False(opening.IsCompleted);
        }
        finally
        {
            release.SetResult();
        }

        _ = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => opening.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.NotNull(competing);
        await competing;
        Assert.True(proxy.Closed);
        Assert.False(broker.HasOpenSessions);
        Assert.False(gate.IsBusy);
    }

    [Fact]
    public void Canceled_registered_Gpib_open_closes_after_the_admitted_timeout_configuration_returns()
    {
        var gate = new VisaSessionGate();
        using var cancellation = new CancellationTokenSource();
        var native = VisaCompleteMessageTests.SessionProxy.Create("1.25", Ivi.Visa.ReadStatus.EndReceived);
        var proxy = (VisaCompleteMessageTests.SessionProxy)(object)native;
        var timeoutWrites = 0;
        proxy.OnTimeoutAccess = () =>
        {
            if (++timeoutWrites == 2) cancellation.Cancel();
        };
        var broker = new VisaModeController(false, gate, new RunControl(gate),
            buildInners: (_, sharedGate, _) => (new IviVisaSessionFactory(sharedGate, _ => native), new MockVisaResourceDiscovery()));
        var connector = new BrokerDeviceConnector(broker, TimeSpan.FromSeconds(5));
        var previous = BrokerDeviceConnector.RunCancellation;
        try
        {
            BrokerDeviceConnector.RunCancellation = cancellation.Token;
            _ = Assert.ThrowsAny<OperationCanceledException>(
                () => connector.Open(new(new(new("scpi", "GPIB230::22::INSTR"), new()), ConnectionOwnership.Owned)));
        }
        finally
        {
            BrokerDeviceConnector.RunCancellation = previous;
        }

        Assert.Equal(2, timeoutWrites);
        Assert.True(proxy.Closed);
        Assert.False(broker.HasOpenSessions);
        Assert.False(gate.IsBusy);
    }

    [Fact]
    public void Published_dmm_identity_measurement_reset_and_close_use_current_broker_bridge()
    {
        var broker = new RecordingVisaBroker();
        var dmm = PublishedLibraryFixture.CreateDmm();
        var providerProperty = PublishedLibraryFixture.ProviderProperty;
        var previous = providerProperty.GetValue(null);
        try
        {
            Assert.True(InstrumentComponentsScpiIo.TryRegisterProvider(broker));
            dmm.Open();
            Assert.Equal("MOCK::INSTR0", broker.LastOpened);
            Assert.Equal(1, broker.OpenCount);
            var identity = PublishedLibraryFixture.Call(dmm, "QueryIdentity")!;
            Assert.Equal("FAKE", identity.GetType().GetProperty("Manufacturer")!.GetValue(identity));
            Assert.Equal("Broker", identity.GetType().GetProperty("Model")!.GetValue(identity));
            Assert.Equal("SN-1", identity.GetType().GetProperty("Serial")!.GetValue(identity));
            Assert.Equal("0", identity.GetType().GetProperty("Revision")!.GetValue(identity));
            var view = dmm.GetType().GetProperty("Dmm")!.GetValue(dmm)!;
            var voltage = PublishedLibraryFixture.Call(view, "MeasureVoltageDc", [null])!;
            Assert.Equal(1.25, voltage.GetType().GetProperty("Value")!.GetValue(voltage));
            _ = PublishedLibraryFixture.Call(dmm, "Reset");
            Assert.Contains("*IDN?", broker.LastSession!.Queries);
            Assert.Contains(broker.LastSession.Queries, command => command.Contains("MEAS", StringComparison.OrdinalIgnoreCase));
            Assert.Contains("*RST", broker.LastSession.Writes);
            Assert.DoesNotContain("*OPC?", broker.LastSession.Queries);
            dmm.Close();
            Assert.True(broker.LastSession.Disposed);
        }
        finally
        {
            dmm.Close();
            providerProperty.SetValue(null, previous);
        }
    }

    [Theory]
    [InlineData(30_000, 30_000)]
    [InlineData(1, IviVisaSessionFactory.MinIoTimeoutMilliseconds)]
    [InlineData(int.MaxValue, IviVisaSessionFactory.MaxIoTimeoutMilliseconds)]
    public void Published_dmm_applies_and_clamps_timeout_to_broker_session(int requested, int expected)
    {
        var broker = new RecordingVisaBroker();
        var dmm = PublishedLibraryFixture.CreateDmm();
        dmm.GetType().GetProperty("IoTimeoutMilliseconds")!.SetValue(dmm, requested);
        var property = PublishedLibraryFixture.ProviderProperty;
        var previous = property.GetValue(null);
        try
        {
            Assert.True(InstrumentComponentsScpiIo.TryRegisterProvider(broker));
            dmm.Open();
            Assert.Equal(expected, broker.LastSession!.IoTimeoutMilliseconds);
            _ = PublishedLibraryFixture.Call(dmm, "QueryIdentity");
            Assert.Equal(expected, broker.LastSession.IoTimeoutMilliseconds);
            dmm.Close();
            Assert.True(broker.LastSession.Disposed);
        }
        finally
        {
            dmm.Close();
            property.SetValue(null, previous);
        }
    }

    [Fact]
    public void Published_dmm_without_provider_fails_closed()
    {
        var dmm = PublishedLibraryFixture.CreateDmm();
        var property = PublishedLibraryFixture.ProviderProperty;
        var previous = property.GetValue(null);
        try
        {
            property.SetValue(null, null);
            var error = Assert.Throws<InvalidOperationException>(dmm.Open);
            Assert.Contains("Provider", error.Message, StringComparison.Ordinal);
        }
        finally { property.SetValue(null, previous); }
    }

    [Fact]
    public void Published_dmm_blank_resource_fails_before_broker_open()
    {
        var broker = new RecordingVisaBroker();
        var dmm = PublishedLibraryFixture.CreateDmm();
        Assert.True(InstrumentResourceAccess.TrySetResource(dmm, "  "));
        var property = PublishedLibraryFixture.ProviderProperty;
        var previous = property.GetValue(null);
        try
        {
            Assert.True(InstrumentComponentsScpiIo.TryRegisterProvider(broker));
            _ = Assert.Throws<InvalidOperationException>(dmm.Open);
            Assert.Equal(0, broker.OpenCount);
            dmm.Close();
        }
        finally { property.SetValue(null, previous); }
    }
}

internal static class PublishedLibraryFixture
{
    internal static Assembly Assembly => PublishedLibraryMetadataFixture.Assembly;

    internal static PropertyInfo ProviderProperty => Assembly.GetType("InstrumentComponents.OpenTap.OpenTapDevices", true)!.GetProperty("Provider")!;

    internal static Instrument CreateDmm()
    {
        var instrument = (Instrument)Activator.CreateInstance(Assembly.GetType("InstrumentComponents.OpenTap.DmmInstrument", true)!)!;
        Assert.True(InstrumentResourceAccess.TrySetResource(instrument, "MOCK::INSTR0"));
        instrument.GetType().GetProperty("DriverId")!.SetValue(instrument, "keysight.34461a");
        return instrument;
    }

    internal static object? Call(object target, string name, params object?[] arguments)
        => target.GetType().GetMethod(name)!.Invoke(target, arguments);
}

file sealed class RecordingVisaBroker : IVisaBroker
{
    public string? LastOpened { get; private set; }
    public int OpenCount { get; private set; }
    public RecordingVisaSession? LastSession { get; private set; }

    public Task<IVisaSession> OpenAsync(string resourceName, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        LastOpened = resourceName;
        OpenCount++;
        LastSession = new RecordingVisaSession(resourceName);
        return Task.FromResult<IVisaSession>(LastSession);
    }
}

file sealed class RecordingVisaSession(string resourceName) : IVisaSession
{
    public string ResourceName { get; } = resourceName;
    public int IoTimeoutMilliseconds { get; set; } = IviVisaSessionFactory.DefaultIoTimeoutMilliseconds;
    public int QueryTimeout { get; private set; }
    public List<string> Queries { get; } = [];
    public List<string> Writes { get; } = [];
    public bool Disposed { get; private set; }

    public Task WriteAsync(string command, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Writes.Add(command);
        return Task.CompletedTask;
    }

    public Task<string> QueryAsync(string command, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        QueryTimeout = IoTimeoutMilliseconds;
        Queries.Add(command);
        if (command.Trim().Equals("*IDN?", StringComparison.OrdinalIgnoreCase))
        {
            return Task.FromResult("FAKE,Broker,SN-1,0");
        }

        if (command.Trim().Equals("*OPC?", StringComparison.OrdinalIgnoreCase))
        {
            return Task.FromResult("1");
        }

        if (command.Contains("MEAS", StringComparison.OrdinalIgnoreCase))
        {
            return Task.FromResult("1.25");
        }

        return Task.FromResult(string.Empty);
    }

    public ValueTask DisposeAsync()
    {
        Disposed = true;
        return ValueTask.CompletedTask;
    }
}
