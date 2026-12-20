using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Serialization;
using HardwareTest.Core.Hardware;
using HardwareTest.Core.Settings;
using HardwareTest.OpenTap.Host;
using HardwareTest.OpenTap.Host.Worker;
using HardwareTest.OpenTap.Plugins.Basic;
using HardwareTest.OpenTap.Plugins.Instruments;
using InstrumentComponents.Drivers;
using InstrumentComponents.Scpi;
using OpenTap;

// Run in a fresh isolated RPC worker. The engine owns Open/Close and step scheduling.
// No driver, discovery or native provider participates in the synthetic transfer.
internal sealed partial class LifecycleStation : IVisaSessionFactory, IVisaResourceDiscovery
{
    private static readonly JsonSerializerOptions TraceOptions = new() { DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull };
    private readonly object _log = new();
    private readonly string _directory;
    private readonly string _scenario;
    private bool Parallel => _scenario is "parallel-stop" or "parallel-normal" or "parallel-fault";

    internal LifecycleStation(AppSettings settings, string scenario)
    {
        if (!settings.UseMockVisa || settings.NativeGpibEndpoints.Count != 0 || settings.SerialEndpoints.Count != 0)
            throw new InvalidOperationException("Lifecycle runs require a mock station with no routes.");
        _directory = settings.DataDirectory;
        _scenario = scenario;
        // The RPC launcher clears the inherited environment. Keep OpenTAP library staging
        // in the parent-owned temporary station even if the worker is killed.
        foreach (var variable in new[] { "TMPDIR", "TMP", "TEMP" })
            Environment.SetEnvironmentVariable(variable, _directory);
    }

    internal WorkerTransportComposition Composition => new(
        (mock, _, _) => mock ? (this, this) : throw new InvalidOperationException("Mock only"),
        (_, _, _) => throw new InvalidOperationException("No native opens"),
        Bind, ShutdownEndpoints);

    private void Bind(TestPlan plan)
    {
        if (plan.ChildTestSteps.Count != 0) throw new InvalidDataException("Expected an empty lifecycle plan.");
        if (ShutdownEndpoints is { } endpoints) { BindShutdown(plan, endpoints); return; }
        var main = new Owner { Name = "main", Station = this };
        ITestStepParent parent = plan;
        if (Parallel)
        {
            var type = PluginManager.GetPlugins<ITestStep>().Single(t => t.Name == "ParallelStep");
            var parallel = (ITestStep)Activator.CreateInstance(type)!;
            plan.ChildTestSteps.Add(parallel);
            parent = parallel;
        }
        parent.ChildTestSteps.Add(new Measure { Name = "main", Instrument = main });
        if (Parallel || _scenario is "open" or "setup")
            parent.ChildTestSteps.Add(new Measure { Name = "aux", Instrument = new Owner { Name = "aux", Station = this } });
        if (_scenario is "decline" or "rejected" or "lost-ack")
        {
            var prompt = new PhysicalInterventionStep
            {
                Name = "Synthetic intervention",
                Message = "Fixture only",
                RestorationActionId = "synthetic",
                RestorationInstructions = "Fixture only"
            };
            BreakConditionProperty.SetBreakCondition(prompt, 0);
            plan.ChildTestSteps.Add(prompt);
        }
        plan.ChildTestSteps.Add(new Trailing { Name = "trailing", Instrument = main });
    }

    private void Record(string name, string owner, bool? open = null, bool? transferCancelled = null, bool? budget = null, int? timeout = null)
    {
        // Only serialize individual observations, never a callback or the transfer itself.
        lock (_log)
        {
            var row = new
            {
                Event = name,
                Owner = owner,
                Thread = Environment.CurrentManagedThreadId,
                Open = open,
                Tap = TapThread.Current.AbortToken.IsCancellationRequested,
                Run = RegisteredDevices.RunCancellation.IsCancellationRequested,
                Broker = BrokerDeviceConnector.RunCancellation.IsCancellationRequested,
                TransferCancelled = transferCancelled,
                Budget = budget,
                Timeout = timeout
            };
            File.AppendAllText(Path.Combine(_directory, "lifecycle.jsonl"), JsonSerializer.Serialize(row, TraceOptions) + "\n");
        }
    }

    private void Signal(string marker) => File.WriteAllText(Path.Combine(_directory, marker), "");

    private void Park(string marker, string release)
    {
        Signal(marker);
        var elapsed = Stopwatch.StartNew();
        while (!File.Exists(Path.Combine(_directory, release)))
        {
            if (elapsed.Elapsed > TimeSpan.FromSeconds(30)) throw new TimeoutException(release);
            Thread.Sleep(5);
        }
    }

    public Task<IReadOnlyList<VisaResourceInfo>> FindAsync(CancellationToken cancellationToken) =>
        Task.FromResult<IReadOnlyList<VisaResourceInfo>>([]);

    public Task<IVisaSession> OpenAsync(string resourceName, CancellationToken cancellationToken)
    {
        var owner = resourceName switch
        {
            "MOCK::main" => "main",
            "MOCK::aux" => "aux",
            _ => throw new InvalidOperationException("Unexpected fixture address")
        };
        if (ShutdownEndpoints is not null)
        {
            if (!ElectricalRecovery.IsPending(_directory)) throw new InvalidOperationException("Missing duty before open");
            if (owner == "aux" && _scenario == "dc-open")
            {
                Record("open-failed", owner);
                throw new IOException("Simulated open failure");
            }
            Record("open", owner);
            return Task.FromResult<IVisaSession>(new Supply(this, owner));
        }
        if (owner == "aux" && _scenario == "open")
        {
            Record("open-failed", owner);
            throw new IOException("Synthetic open failure");
        }
        Record("open", owner);
        return Task.FromResult<IVisaSession>(new Provider(this, owner));
    }

    private sealed class Provider(LifecycleStation station, string owner) : IVisaSession
    {
        public string ResourceName => "MOCK::" + owner;
        public int IoTimeoutMilliseconds { get; set; }
        public Task WriteAsync(string command, CancellationToken cancellationToken) => throw new InvalidOperationException("No writes");

        public Task<string> QueryAsync(string command, CancellationToken cancellationToken)
        {
            if (command != "fixture") throw new InvalidOperationException("Unexpected query");
            station.Record("enter", owner);
            try
            {
                if (station.Parallel || station._scenario is "stop" or "safety")
                    station.Park("entered-" + owner, "release-" + owner);
                cancellationToken.ThrowIfCancellationRequested();
                if (owner == "main" && station._scenario is "fault" or "parallel-fault")
                {
                    station.Record("fault", owner);
                    throw new IOException("Synthetic transfer failure");
                }
                return Task.FromResult("done");
            }
            finally { station.Record("drain", owner, transferCancelled: cancellationToken.IsCancellationRequested); }
        }

        public ValueTask DisposeAsync()
        {
            station.Record("close", owner);
            if (owner == "main") station.Park("closing-main", "release-close");
            station.Record("released", owner);
            return ValueTask.CompletedTask;
        }
    }

    public sealed class Owner : Instrument
    {
        internal LifecycleStation Station { get; init; } = null!;
        private IMessageIo? _message;
        public override void Open()
        {
            var connect = RegisteredDevices.Connector ?? throw new InvalidOperationException("Missing worker broker");
            var connector = connect(TimeSpan.FromSeconds(35));
            _message = connector.Open(new(new(new("scpi", "MOCK::" + Name), new()), ConnectionOwnership.Owned));
            base.Open();
        }
        internal void Transfer() => _ = _message!.Query("fixture");
        public override void Close()
        {
            Station.Record("owner-close", Name, IsConnected);
            _message?.Dispose();
            base.Close();
            Station.Record("owner-closed", Name, IsConnected);
        }
    }

    public abstract class Participant : RuntimeAwareTestStep, IExecutionResourceCost
    {
        public Owner Instrument { get; set; } = null!;
        public int MaximumHardwareOperations => this is Measure ? 1 : 0;
        public int MaximumSafetyCleanupOperations => this is Trailing ? 1 : 0;

        public override void PrePlanRun()
        {
            Instrument.Station.Record("pre", Name, Instrument.IsConnected);
            if (Name == "aux" && Instrument.Station._scenario == "setup")
            {
                Instrument.Station.Record("setup-failed", Name, Instrument.IsConnected);
                throw new InvalidOperationException("Synthetic setup failure");
            }
            base.PrePlanRun();
        }

        public override void PostPlanRun()
        {
            var station = Instrument.Station;
            station.Record("post-enter", Name, Instrument.IsConnected);
            if (Name == "main" && RegisteredDevices.RunCancellation.IsCancellationRequested)
            {
                var context = (OpenTapRunContext)((IRuntimeAwareStep)this).Runtime!;
                var watchdog = context.Control.StopWatchdog!;
                var confirmed = watchdog.Confirmation.WaitAsync(TimeSpan.FromSeconds(3)).GetAwaiter().GetResult();
                var decision = confirmed ? "receipt-confirmed" : "receipt-denied";
                station.Record(decision, Name, Instrument.IsConnected, budget: watchdog.Remaining > TimeSpan.Zero);
            }
            // Let the parent probe this exact attempt inside a real callback. No cleanup runs here.
            if (Name == "main") station.Park("post-main", "release-post");
            base.PostPlanRun();
            station.Record("post-exit", Name, Instrument.IsConnected);
        }
    }

    public sealed class Measure : Participant
    {
        public override void Run()
        {
            ReserveHardwareOperations(1);
            try
            {
                Instrument.Transfer();
                UpgradeVerdict(Verdict.Pass);
            }
            finally
            {
                Instrument.Station.Record("finally", Name, Instrument.IsConnected);
                if (Instrument.Station.Parallel && Name == "main") Instrument.Station.Signal("finally-main");
            }
        }
    }

    public sealed class Trailing : Participant, ISafeShutdownStep
    {
        public override void Run()
        {
            ReserveSafetyCleanupOperations(1);
            Instrument.Station.Record("trailing", Instrument.Name, Instrument.IsConnected);
            UpgradeVerdict(Verdict.Pass);
        }
    }
}
