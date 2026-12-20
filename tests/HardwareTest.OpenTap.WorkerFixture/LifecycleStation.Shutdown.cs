using HardwareTest.Core.Hardware;
using HardwareTest.OpenTap.Host;
using HardwareTest.OpenTap.Plugins.Basic;
using HardwareTest.OpenTap.Plugins.Instruments;
using InstrumentComponents.Drivers.Catalog;
using OpenTap;

internal sealed partial class LifecycleStation
{
    private string[]? ShutdownEndpoints => _scenario switch
    {
        "dc-parallel" or "dc-parallel-stop" or "dc-open" or "dc-quarantine" or "dc-off-error" or "dc-deadline" or "dc-early"
            => ["MOCK::main", "MOCK::aux"],
        _ when _scenario.StartsWith("dc-", StringComparison.Ordinal) => ["MOCK::main"],
        _ => null
    };

    private void BindShutdown(TestPlan plan, string[] endpoints)
    {
        ITestStepParent parent = plan;
        if (_scenario is "dc-parallel" or "dc-parallel-stop")
        {
            var type = PluginManager.GetPlugins<ITestStep>().Single(t => t.Name == "ParallelStep");
            var parallel = (ITestStep)Activator.CreateInstance(type)!;
            plan.ChildTestSteps.Add(parallel);
            parent = parallel;
        }
        foreach (var endpoint in endpoints)
        {
            var owner = new RegisteredInstrument
            {
                Name = endpoint[6..],
                DriverId = "keysight.e3631a",
                VisaAddress = endpoint,
                Outputs = "psu:1"
            };
            parent.ChildTestSteps.Add(new Drive { Name = owner.Name, Instrument = owner, Station = this });
            if (_scenario == "dc-resource-limit")
            {
                plan.ChildTestSteps.Add(new ScriptedStation.RecordingShutdown
                {
                    Name = "Independent cleanup",
                    Instrument = owner,
                    Trace = _directory
                });
            }
            if (_scenario is "dc-normal" or "dc-verified")
                plan.ChildTestSteps.Add(new DeviceOperationStep { Name = "Ordinary shutdown", Instrument = owner, Operation = "Shutdown" });
            if (_scenario == "dc-verified")
            {
                plan.ChildTestSteps.Add(new DeviceOperationStep
                {
                    Name = "Ordinary verification",
                    Instrument = owner,
                    Operation = "DcPowerSupplyOutputStateQuery",
                    Arguments = "channel=1"
                });
            }
        }
        if (_scenario == "dc-paused")
            plan.ChildTestSteps.Add(new PauseProbe { Name = "Ordinary work", Station = this });
        if (_scenario is "dc-lost" or "dc-decline" or "dc-hung" or "dc-paused-prompt")
        {
            plan.ChildTestSteps.Add(new PhysicalInterventionStep
            {
                Name = "Simulated prompt",
                Message = "Fixture only",
                RestorationActionId = "synthetic",
                RestorationInstructions = "Fixture only"
            });
        }
    }

    public sealed class PauseProbe : RuntimeAwareTestStep, IExecutionResourceCost
    {
        internal LifecycleStation Station { get; init; } = null!;
        public int MaximumHardwareOperations => 0;
        public int MaximumSafetyCleanupOperations => 0;

        public override void Run()
        {
            // The marker only orders the Pause RPC. The ordinary operation must
            // then wait on the same live gate as a registered device step.
            Station.Park("active", "release");
            var control = ((OpenTapRunContext)((IRuntimeAwareStep)this).Runtime!).Control;
            if (!control.IsPaused || control.WaitPauseGate(0))
                throw new InvalidOperationException("Expected a closed pause gate.");
            var wait = RegisteredDevices.WaitForExecution ?? throw new InvalidOperationException("Missing execution gate.");
            Station.Record("paused", Name);
            Station.Signal("paused");
            try { wait(); }
            catch (OperationCanceledException) when (control.IsCancellationRequested)
            {
                Station.Record("cancelled", Name);
                throw;
            }
            Station.Record("resumed", Name);
            UpgradeVerdict(Verdict.Pass);
        }
    }

    public sealed class Drive : RuntimeAwareTestStep, IRegisteredDeviceStep, IExecutionResourceCost
    {
        internal LifecycleStation Station { get; init; } = null!;
        public RegisteredInstrument Instrument { get; set; } = null!;
        public int MaximumHardwareOperations => 1;
        public int MaximumSafetyCleanupOperations => 0;

        public override void Run()
        {
            try
            {
                if (Station._scenario is "dc-detached" or "dc-busy")
                {
                    // A provider remains inside ExecuteTracked when the step
                    // returns. The engine may close before this call drains.
                    var parent = TapThread.Current;
                    var dispatch = Task.Run(() => TapThread.WithNewContext(
                        () => Instrument.Invoke(new DcPowerSupplyOutputEnableRequest(1, true)).IntoUnit(), parent));
                    if (!SpinWait.SpinUntil(() => dispatch.IsCompleted || File.Exists(Path.Combine(Station._directory, "inside")),
                        TimeSpan.FromSeconds(5)))
                    {
                        throw new TimeoutException("Transfer never entered.");
                    }

                    if (dispatch.IsCompleted) dispatch.GetAwaiter().GetResult();
                }
                else
                {
                    Instrument.Invoke(new DcPowerSupplyOutputEnableRequest(1, true)).IntoUnit();
                }

                if (Station._scenario is "dc-stop" or "dc-safety" or "dc-expired" or "dc-no-ack")
                    Station.Park("active", "release");
                // Force a runtime overrun after ON without issuing another transfer.
                if (Station._scenario == "dc-resource-limit") ReserveHardwareOperations(int.MaxValue);
                if (Station._scenario == "dc-fault") throw new IOException("Synthetic step failure");
                UpgradeVerdict(Verdict.Pass);
            }
            finally
            {
                if (Station._scenario is "dc-stop" or "dc-safety" or "dc-early")
                {
                    Instrument.RequestShutdownOnRelease();
                    Instrument.RequestShutdownOnRelease();
                    Instrument.Close();
                }
                Station.Record("finally", Name, Instrument.IsConnected);
                if (Station._scenario is "dc-parallel" or "dc-parallel-stop")
                    Station.Signal("finally-" + Name);
            }
        }
    }

    private sealed class Supply(LifecycleStation station, string owner) : IVisaSession
    {
        public string ResourceName => "MOCK::" + owner;
        public int IoTimeoutMilliseconds { get; set; }
        private bool _on;

        private void Transfer(string name, CancellationToken token)
        {
            station.Record(name, owner, transferCancelled: token.IsCancellationRequested,
                budget: token.CanBeCanceled, timeout: IoTimeoutMilliseconds);
            token.ThrowIfCancellationRequested();
        }

        public Task WriteAsync(string command, CancellationToken token)
        {
            switch (command)
            {
                case ":OUTP1 ON":
                    Transfer("on", token);
                    _on = true;
                    try
                    {
                        if (station._scenario is "dc-detached" or "dc-busy") station.Park("inside", "release");
                        if (station._scenario is "dc-parallel" or "dc-parallel-stop")
                            station.Park("active-" + owner, "release-" + owner);
                        if (station._scenario == "dc-quarantine" && owner == "main")
                            throw new IOException("Simulated transfer fault");
                    }
                    finally { station.Record("drain", owner); }
                    break;
                case ":OUTP1 OFF":
                    Transfer("off", token);
                    if (station._scenario == "dc-hung") station.Park("hung", "never");
                    if (station._scenario == "dc-off-error" && owner == "main")
                        throw new IOException("Simulated shutdown failure");
                    if (station._scenario == "dc-deadline")
                    {
                        if (!token.WaitHandle.WaitOne(TimeSpan.FromSeconds(3))) throw new TimeoutException("Missing I/O deadline");
                        station.Record("deadline", owner);
                        token.ThrowIfCancellationRequested();
                    }
                    _on = station._scenario == "dc-still-on";
                    break;
                default: throw new InvalidOperationException("Unexpected simulated write " + command);
            }
            return Task.CompletedTask;
        }

        public Task<string> QueryAsync(string command, CancellationToken token)
        {
            if (command != ":OUTP1?") throw new InvalidOperationException("Unexpected simulated query " + command);
            Transfer("verify", token);
            return Task.FromResult(_on ? "1" : "0");
        }

        public ValueTask DisposeAsync()
        {
            station.Record("close", owner, budget: ElectricalRecovery.IsPending(station._directory));
            if (station._scenario is "dc-stop" or "dc-no-ack" or "dc-paused-prompt") station.Park("closing", "release-close");
            if (station._scenario == "dc-close") throw new IOException("Simulated close failure");
            station.Record("released", owner);
            return ValueTask.CompletedTask;
        }
    }
}
