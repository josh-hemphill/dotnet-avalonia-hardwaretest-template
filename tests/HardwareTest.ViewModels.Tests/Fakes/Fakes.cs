using System.ComponentModel;
using HardwareTest.Core.Credentials;
using HardwareTest.Core.Engine;
using HardwareTest.Core.Hardware;
using HardwareTest.Core.Reporting;
using HardwareTest.Core.Runs;
using HardwareTest.Core.Settings;
using HardwareTest.Core.StationHealth;
using HardwareTest.OpenTap.Host;
using HardwareTest.OpenTap.Host.Worker;
using HardwareTest.OpenTap.Plugins.Basic;

namespace HardwareTest.ViewModels.Tests.Fakes;

public sealed class FakeOpenTapSession : IOpenTapSession, IOpenTapAdmissionSession
{
    private readonly OpenTapRunControlState _runControl = new();
    private readonly HashSet<string> _simulatedInteractions = [];
    private int _runGate;

    public event PropertyChangedEventHandler? PropertyChanged;

    public FakeOpenTapSession()
        : this(preloadSample: true)
    {
    }

    /// Creates an unloaded session (empty tree) for contract initial-state tests.
    public FakeOpenTapSession(bool preloadSample)
    {
        _runControl.OperatorStateChanged += OnRunControlOperatorStateChanged;
        if (preloadSample)
        {
            LoadedPlanPath = SampleProgramFactory.EmbeddedName;
            LoadedPlanName = "Sample Hardware Suite";
            Tree.Add(BuildSampleTree());
            Slots.Add(new OpenTapInstrumentSlot
            {
                Name = "DMM",
                TypeName = "MockDmmInstrument",
                RoleHint = "dmm",
                ResourceName = "MOCK::INSTR0",
            });
        }
    }

    public string? LoadedPlanPath { get; set; }
    public string? LoadedPlanName { get; private set; }
    public OpenTapProgramArtifactIdentity? LoadedProgramArtifactIdentity { get; private set; }
    public string? LoadedPlanSha256 => LoadedProgramArtifactIdentity?.PlanSha256;
    public string? LoadedProgramSidecarSha256 => LoadedProgramArtifactIdentity?.ProgramSidecarSha256;
    public List<OpenTapStepNode> Tree { get; } = [];

    public List<OpenTapInstrumentSlot> Slots { get; } = [];

    public IReadOnlyList<OpenTapStepNode> StepTree => Tree;
    public IReadOnlyList<OpenTapInstrumentSlot> InstrumentSlots => Slots;
    public bool SimulateExecuting { get; set; }
    public bool IsExecuting => SimulateExecuting || Volatile.Read(ref _runGate) != 0;
    public bool IsAwaitingOperator
    {
        get => _runControl.IsAwaitingOperator;
        set
        {
            if (_runControl.IsAwaitingOperator == value)
            {
                return;
            }

            _runControl.IsAwaitingOperator = value;
            OnRunControlOperatorStateChanged();
        }
    }
    public string? OperatorPromptMessage
    {
        get => _runControl.OperatorPromptMessage;
        set => _runControl.OperatorPromptMessage = value;
    }
    public OperatorInteractionRequest? PendingInteraction
        => _runControl.PendingInteraction is { } open && open.Id != _closedWait ? open : null;
    private string? _closedWait;
    public OperatorInteractionResponse? LastInteractionResponse => _runControl.LastInteractionResponse;
    public Queue<OperatorInteractionResponse> InteractionResponses { get; } = new();
    public Dictionary<string, string> ParameterValues { get; } = new(StringComparer.OrdinalIgnoreCase);
    public List<OpenTapParameterInfo> ParameterCatalog { get; } = [];

    public TimeSpan Delay { get; set; } = TimeSpan.FromMilliseconds(30);
    public bool EmitLoopProgress { get; set; }
    /// When true, all Load* methods throw to simulate a load failure.
    public bool ThrowOnLoad { get; set; }
    /// When true, <see cref="RunAsync"/> raises one confirm interaction and waits for Resume.
    public bool EmitOperatorInteractionDuringRun { get; set; }
    public OperatorInteractionRequest? RunInteraction { get; set; }
    public RunResult CompletionResult { get; set; } = RunResult.Passed;
    public Func<string, OpenTapRunSummary>? RunResponse { get; set; }
    public Exception? TerminalDeliveryFailure { get; set; }
    /// When true, <see cref="LoadSampleProgramAsync"/> (and other Load*) yield so
    /// <c>ConfigureAwait(false)</c> continuations leave the caller thread.
    public bool YieldOnLoad { get; set; }
    public int RunCount { get; private set; }
    public int SelectionRunCount { get; private set; }
    public bool ReportSamples { get; set; } = true;
    /// When set, replaces the default VDC summary samples on RunAsync.
    public List<StoredSample>? SummarySamples { get; set; }
    /// Optional deterministic samples bounded by the exact fake execution interval.
    public Func<DateTimeOffset, DateTimeOffset, List<StoredSample>>? SummarySamplesFactory { get; set; }
    /// When true with ReportSamples, also emits a scalar presentation Sample for gauge tiles.
    public bool ReportPresentationMetrics { get; set; } = true;
    public DutIdentity? LastDut { get; private set; }
    public StationProfile? LastStation { get; private set; }
    public string? LastSelectionPath { get; private set; }
    public bool? LastSelectionIncludeCleanup { get; private set; }

    public async Task LoadPlanAsync(string tapPlanPath, CancellationToken cancellationToken = default)
    {
        await YieldIfRequestedAsync().ConfigureAwait(false);
        LoadedPlanPath = tapPlanPath;
        LoadedPlanName = Path.GetFileNameWithoutExtension(tapPlanPath);
        var planSource = await File.ReadAllBytesAsync(tapPlanPath, cancellationToken);
        var sidecarPath = Path.ChangeExtension(tapPlanPath, ".program.json");
        var sidecarSource = File.Exists(sidecarPath)
            ? await File.ReadAllBytesAsync(sidecarPath, cancellationToken) : null;
        LoadedProgramArtifactIdentity = new(
            BenchProgramHandoff.Hash(planSource),
            sidecarSource is null ? null : BenchProgramHandoff.Hash(sidecarSource));
    }

    public Func<OpenTapStepNode>? SampleTreeFactory { get; init; }

    public async Task LoadSampleProgramAsync(CancellationToken cancellationToken = default)
    {
        if (ThrowOnLoad)
        {
            throw new InvalidOperationException("Simulated load failure");
        }

        await YieldIfRequestedAsync().ConfigureAwait(false);
        LoadedPlanPath = SampleProgramFactory.EmbeddedName;
        LoadedPlanName = "Sample Hardware Suite";
        ClearLoadedArtifactIdentity();
        Tree.Clear();
        Tree.Add(SampleTreeFactory?.Invoke() ?? BuildSampleTree());
        EnsureDefaultSlot();
    }

    public async Task LoadBoardDemoProgramAsync(CancellationToken cancellationToken = default)
    {
        await YieldIfRequestedAsync().ConfigureAwait(false);
        LoadedPlanPath = BoardDemoProgramFactory.EmbeddedName;
        LoadedPlanName = BoardDemoProgramFactory.DisplayName;
        ClearLoadedArtifactIdentity();
        Tree.Clear();
        Tree.Add(BuildBoardDemoTree());
        EnsureDefaultSlot();
    }

    public async Task LoadSweepDemoProgramAsync(CancellationToken cancellationToken = default)
    {
        await YieldIfRequestedAsync().ConfigureAwait(false);
        LoadedPlanPath = SweepDemoProgramFactory.EmbeddedName;
        LoadedPlanName = SweepDemoProgramFactory.DisplayName;
        ClearLoadedArtifactIdentity();
        Tree.Clear();
        foreach (var node in BuildSweepDemoTrees())
        {
            Tree.Add(node);
        }

        EnsureDefaultSlot();
    }

    public async Task LoadTimingDemoProgramAsync(CancellationToken cancellationToken = default)
    {
        await YieldIfRequestedAsync().ConfigureAwait(false);
        LoadedPlanPath = TimingDemoProgramFactory.EmbeddedName;
        LoadedPlanName = TimingDemoProgramFactory.DisplayName;
        ClearLoadedArtifactIdentity();
        Tree.Clear();
        foreach (var node in BuildTimingDemoTrees())
        {
            Tree.Add(node);
        }

        EnsureDefaultSlot();
    }

    public async Task LoadEnvelopeSweepDemoProgramAsync(CancellationToken cancellationToken = default)
    {
        await YieldIfRequestedAsync().ConfigureAwait(false);
        LoadedPlanPath = EnvelopeSweepDemoProgramFactory.EmbeddedName;
        LoadedPlanName = EnvelopeSweepDemoProgramFactory.DisplayName;
        ClearLoadedArtifactIdentity();
        Tree.Clear();
        foreach (var node in BuildEnvelopeSweepDemoTrees())
        {
            Tree.Add(node);
        }

        EnsureDefaultSlot();
    }

    public async Task LoadStationHealthDemoProgramAsync(CancellationToken cancellationToken = default)
    {
        await YieldIfRequestedAsync().ConfigureAwait(false);
        LoadedPlanPath = StationHealthDemoProgramFactory.EmbeddedName;
        LoadedPlanName = StationHealthDemoProgramFactory.DisplayName;
        ClearLoadedArtifactIdentity();
        Tree.Clear();
        foreach (var node in BuildStationHealthDemoTrees())
        {
            Tree.Add(node);
        }

        EnsureDefaultSlot();
    }

    private async Task YieldIfRequestedAsync()
    {
        if (YieldOnLoad)
        {
            await Task.Yield();
        }
    }

    private void ClearLoadedArtifactIdentity() => LoadedProgramArtifactIdentity = null;

    private void EnsureDefaultSlot()
    {
        if (Slots.Count > 0)
        {
            return;
        }

        Slots.Add(new OpenTapInstrumentSlot
        {
            Name = "DMM",
            TypeName = "MockDmmInstrument",
            RoleHint = "dmm",
            ResourceName = "MOCK::INSTR0",
        });
    }

    public Task LoadPlanShapeAsync(string fixtureFileName)
    {
        LoadedPlanPath = fixtureFileName;
        LoadedPlanName = Path.GetFileNameWithoutExtension(fixtureFileName);
        ClearLoadedArtifactIdentity();
        Tree.Clear();
        foreach (var root in BuildPlanShapeTrees(fixtureFileName))
        {
            Tree.Add(root);
        }

        EnsureDefaultSlot();
        return Task.CompletedTask;
    }

    /// Replace the in-memory tree (for UI/board tests without OpenTAP).
    public void LoadTreeFromNodes(params OpenTapStepNode[] roots)
    {
        Tree.Clear();
        Tree.AddRange(roots);
    }

    /// Apply a checked-in progress/summary cassette to the current tree.
    public OpenTapRunSummary ReplayRecording(string directory, string baseName)
    {
        var recording = OpenTapRunRecordingStore.LoadBeside(directory, baseName);
        LastReplayedRecording = recording;
        ApplySummaryToTree(recording.Summary);
        return recording.Summary.ToSummary();
    }

    public OpenTapRunRecording? LastReplayedRecording { get; private set; }

    private void ApplySummaryToTree(OpenTapRunSummaryDto summary)
    {
        foreach (var node in Flatten(Tree))
        {
            node.StatusText = "Pending";
            node.Verdict = "NotSet";
        }

        foreach (var step in summary.Steps)
        {
            var node = Flatten(Tree).FirstOrDefault(n =>
                (!string.IsNullOrWhiteSpace(step.StepPath)
                 && string.Equals(n.Path, step.StepPath, StringComparison.OrdinalIgnoreCase))
                || (!string.IsNullOrWhiteSpace(step.StepId)
                    && string.Equals(n.Id, step.StepId, StringComparison.OrdinalIgnoreCase)));
            if (node is null)
            {
                continue;
            }

            node.StatusText = step.Passed ? "Pass" : "Fail";
            node.Verdict = step.Passed ? "Pass" : "Fail";
            node.KeyValue = step.Message;
        }

        if (summary.Steps.Count == 0)
        {
            MarkTreeStatuses(summary.Result);
        }
    }

    private static IEnumerable<OpenTapStepNode> BuildPlanShapeTrees(string fixtureFileName)
    {
        if (!IsKnownPlanShape(fixtureFileName))
        {
            throw new ArgumentException($"Unknown plan-shape fixture '{fixtureFileName}'.", nameof(fixtureFileName));
        }

        return BuildPlanShapeTreesCore(fixtureFileName);
    }

    private static bool IsKnownPlanShape(string fixtureFileName)
        => string.Equals(fixtureFileName, PlanShapeFixtures.FlatLeavesName, StringComparison.OrdinalIgnoreCase)
           || string.Equals(fixtureFileName, PlanShapeFixtures.DeepNestName, StringComparison.OrdinalIgnoreCase)
           || string.Equals(fixtureFileName, PlanShapeFixtures.DuplicateNamesName, StringComparison.OrdinalIgnoreCase)
           || string.Equals(fixtureFileName, PlanShapeFixtures.EmptyGroupName, StringComparison.OrdinalIgnoreCase)
           || string.Equals(fixtureFileName, PlanShapeFixtures.NoSafeShutdownName, StringComparison.OrdinalIgnoreCase);

    private static IEnumerable<OpenTapStepNode> BuildPlanShapeTreesCore(string fixtureFileName)
    {
        static OpenTapStepNode Leaf(string id, string name, string path)
        {
            return new()
            {
                Id = id,
                Name = name,
                Path = path,
            };
        }

        static OpenTapStepNode Group(string id, string name, string path, params OpenTapStepNode[] children)
        {
            return new()
            {
                Id = id,
                Name = name,
                Path = path,
                IsStage = true,
                Children = [.. children],
            };
        }

        if (string.Equals(fixtureFileName, PlanShapeFixtures.FlatLeavesName, StringComparison.OrdinalIgnoreCase))
        {
            yield return Leaf("a", "Leaf A", "Leaf A");
            yield return Leaf("b", "Leaf B", "Leaf B");
            yield return Leaf("ss", "Safe Shutdown", "Safe Shutdown");
            yield break;
        }

        if (string.Equals(fixtureFileName, PlanShapeFixtures.DeepNestName, StringComparison.OrdinalIgnoreCase))
        {
            var leaf = Leaf("deep", "Deep Acquire", "Deep Nest Suite/Level1/Level2/Level3/Level4/Deep Acquire");
            var l4 = Group("l4", "Level4", "Deep Nest Suite/Level1/Level2/Level3/Level4", leaf);
            var l3 = Group("l3", "Level3", "Deep Nest Suite/Level1/Level2/Level3", l4);
            var l2 = Group("l2", "Level2", "Deep Nest Suite/Level1/Level2", l3);
            var l1 = Group("l1", "Level1", "Deep Nest Suite/Level1", l2);
            yield return Group(
                "deep-root",
                "Deep Nest Suite",
                "Deep Nest Suite",
                l1,
                Leaf("ss", "Safe Shutdown", "Deep Nest Suite/Safe Shutdown"));
            yield break;
        }

        if (string.Equals(fixtureFileName, PlanShapeFixtures.DuplicateNamesName, StringComparison.OrdinalIgnoreCase))
        {
            yield return Group(
                "dup",
                "Duplicate Names Suite",
                "Duplicate Names Suite",
                Group(
                    "ba",
                    "Bank A",
                    "Duplicate Names Suite/Bank A",
                    Leaf("a1", "Acquire", "Duplicate Names Suite/Bank A/Acquire")),
                Group(
                    "bb",
                    "Bank B",
                    "Duplicate Names Suite/Bank B",
                    Leaf("a2", "Acquire", "Duplicate Names Suite/Bank B/Acquire")),
                Leaf("ss", "Safe Shutdown", "Duplicate Names Suite/Safe Shutdown"));
            yield break;
        }

        if (string.Equals(fixtureFileName, PlanShapeFixtures.EmptyGroupName, StringComparison.OrdinalIgnoreCase))
        {
            yield return Group(
                "empty",
                "Empty Group Suite",
                "Empty Group Suite",
                Group("es", "Empty Section", "Empty Group Suite/Empty Section"),
                Group(
                    "ps",
                    "Populated Section",
                    "Empty Group Suite/Populated Section",
                    Leaf("id", "Identity Check", "Empty Group Suite/Populated Section/Identity Check")),
                Leaf("ss", "Safe Shutdown", "Empty Group Suite/Safe Shutdown"));
            yield break;
        }

        yield return Group(
            "nss",
            "No Safe Shutdown Suite",
            "No Safe Shutdown Suite",
            Leaf("acq", "Only Acquire", "No Safe Shutdown Suite/Only Acquire"));
    }

    private static OpenTapStepNode BuildSampleTree() => new()
    {
        Id = "root",
        MeasurementSettings = DebugMeasurementSettings.None,
        Name = "Sample Hardware Suite",
        Path = "Sample Hardware Suite",
        IsStage = true,
        Children =
        [
            new()
            {
                Id = "id",
                Name = "Identity",
                Path = "Sample Hardware Suite/Identity",
                IsStage = true,
                Children =
                [
                    new() { Id = "id-check", Name = "Identity Check", Path = "Sample Hardware Suite/Identity/Identity Check" },
                ],
            },
            new()
            {
                Id = "confirm-clear",
                Name = "Confirm Sweep Area Clear",
                Path = "Sample Hardware Suite/Confirm Sweep Area Clear",
            },
            new()
            {
                Id = "fixture",
                Name = "Install Sweep Fixture",
                Path = "Sample Hardware Suite/Install Sweep Fixture",
            },
            new()
            {
                Id = "sweep",
                MeasurementSettings = DebugMeasurementSettings.None,
                Name = "Voltage Sweep",
                Path = "Sample Hardware Suite/Voltage Sweep",
                IsStage = true,
                Children =
                [
                    new()
                    {
                        Id = SampleProgramFactory.AcquireStepId.ToString(),
                        MeasurementSettings = DebugMeasurementSettings.Acquisition,
                        Name = "Acquire VDC",
                        Path = "Sample Hardware Suite/Voltage Sweep/Acquire VDC",
                    },
                    new()
                    {
                        Id = SampleProgramFactory.MeanGteStepId.ToString(),
                        MeasurementSettings = DebugMeasurementSettings.MeanThreshold,
                        Name = "Mean GTE",
                        Path = "Sample Hardware Suite/Voltage Sweep/Mean GTE",
                    },
                ],
            },
            new()
            {
                Id = "safety",
                Name = "Safe Shutdown",
                Path = "Sample Hardware Suite/Safe Shutdown",
            },
        ],
    };

    private static OpenTapStepNode BuildBoardDemoTree()
    {
        static OpenTapStepNode Leaf(string id, string name, string path)
        {
            return new()
            {
                Id = id,
                Name = name,
                Path = path,
            };
        }

        static OpenTapStepNode Group(string id, string name, string path, params OpenTapStepNode[] children)
        {
            return new()
            {
                Id = id,
                Name = name,
                Path = path,
                IsStage = true,
                Children = [.. children],
            };
        }

        var root = BoardDemoProgramFactory.DisplayName;
        return Group(
            "demo-root",
            root,
            root,
            Group(
                "power",
                "Power Rails",
                $"{root}/Power Rails",
                Group(
                    "3v3",
                    "3V3 Rail",
                    $"{root}/Power Rails/3V3 Rail",
                    Leaf(BoardDemoProgramFactory.Acquire3V3StepId.ToString(), "Acquire 3V3", $"{root}/Power Rails/3V3 Rail/Acquire 3V3"),
                    Leaf(BoardDemoProgramFactory.MeanGte3V3StepId.ToString(), "Mean GTE 3V3", $"{root}/Power Rails/3V3 Rail/Mean GTE 3V3")),
                Group(
                    "5v",
                    "5V Rail",
                    $"{root}/Power Rails/5V Rail",
                    Leaf("acq-5v", "Acquire 5V", $"{root}/Power Rails/5V Rail/Acquire 5V"),
                    Leaf("mean-5v", "Mean GTE 5V", $"{root}/Power Rails/5V Rail/Mean GTE 5V"))),
            Group(
                "comms",
                "Communications",
                $"{root}/Communications",
                Group(
                    "id",
                    "Identity",
                    $"{root}/Communications/Identity",
                    Leaf("id-check", "Identity Check", $"{root}/Communications/Identity/Identity Check")),
                Group(
                    "bus",
                    "Bus Stress",
                    $"{root}/Communications/Bus Stress",
                    Leaf("long-acq", "Long Acquire VDC", $"{root}/Communications/Bus Stress/Long Acquire VDC"),
                    Leaf("mean-bus", "Mean GTE Bus", $"{root}/Communications/Bus Stress/Mean GTE Bus"))),
            Group(
                "op",
                "Operator",
                $"{root}/Operator",
                Leaf("prompt", "Seat Board Fixture", $"{root}/Operator/Seat Board Fixture"),
                Leaf("sticker", "Record Board Sticker", $"{root}/Operator/Record Board Sticker")),
            Group(
                "safe",
                "Safety",
                $"{root}/Safety",
                Leaf("shutdown", "Safe Shutdown", $"{root}/Safety/Safe Shutdown")));
    }

    private static IEnumerable<OpenTapStepNode> BuildSweepDemoTrees()
    {
        static OpenTapStepNode Leaf(string id, string name, string path)
        {
            return new()
            {
                Id = id,
                Name = name,
                Path = path,
            };
        }

        static OpenTapStepNode Group(string id, string name, string path, params OpenTapStepNode[] children)
        {
            return new()
            {
                Id = id,
                Name = name,
                Path = path,
                IsStage = true,
                Children = [.. children],
            };
        }

        yield return Group(
            "repeat",
            "Repeat Sweep",
            "Repeat Sweep",
            Leaf("acq", "Acquire VDC", "Repeat Sweep/Acquire VDC"));
        yield return Leaf("ss", "Safe Shutdown", "Safe Shutdown");
    }

    private static IEnumerable<OpenTapStepNode> BuildTimingDemoTrees()
    {
        static OpenTapStepNode Leaf(string id, string name, string path)
        {
            return new()
            {
                Id = id,
                Name = name,
                Path = path,
            };
        }

        static OpenTapStepNode Group(string id, string name, string path, params OpenTapStepNode[] children)
        {
            return new()
            {
                Id = id,
                Name = name,
                Path = path,
                IsStage = true,
                Children = [.. children],
            };
        }

        var root = TimingDemoProgramFactory.DisplayName;
        yield return Group(
            "timing-root",
            TimingDemoProgramFactory.DisplayName,
            root,
            Group(
                "bump",
                "Bump waveform",
                $"{root}/Bump waveform",
                Leaf("wave", "Simulate bump waveform", $"{root}/Bump waveform/Simulate bump waveform")),
            Group(
                "derived",
                "Derived timing checks",
                $"{root}/Derived timing checks",
                Leaf("rise", "Bump rise time (5–15 ms)", $"{root}/Derived timing checks/Bump rise time (5–15 ms)"),
                Leaf("ret", "Return low time (≤50 ms)", $"{root}/Derived timing checks/Return low time (≤50 ms)"),
                Leaf("env", "Envelope error (0–0.1 V)", $"{root}/Derived timing checks/Envelope error (0–0.1 V)"),
                Leaf("over", "Peak overshoot (Band only)", $"{root}/Derived timing checks/Peak overshoot (Band only)")),
            Group(
                "safe",
                "Safety",
                $"{root}/Safety",
                Leaf("ss", "Safe Shutdown", $"{root}/Safety/Safe Shutdown")));
    }

    private static IEnumerable<OpenTapStepNode> BuildEnvelopeSweepDemoTrees()
    {
        static OpenTapStepNode Leaf(string id, string name, string path)
        {
            return new()
            {
                Id = id,
                Name = name,
                Path = path,
            };
        }

        static OpenTapStepNode Group(string id, string name, string path, params OpenTapStepNode[] children)
        {
            return new()
            {
                Id = id,
                Name = name,
                Path = path,
                IsStage = true,
                Children = [.. children],
            };
        }

        var root = EnvelopeSweepDemoProgramFactory.DisplayName;
        yield return Group(
            "env-root",
            EnvelopeSweepDemoProgramFactory.DisplayName,
            root,
            Group(
                "walk",
                "Bit walk",
                $"{root}/Bit walk",
                Leaf("bits", "Bit walk Vout", $"{root}/Bit walk/Bit walk Vout"),
                Leaf("sum", "Series summaries", $"{root}/Bit walk/Series summaries"),
                Leaf("pct", "In-band percent", $"{root}/Bit walk/In-band percent")),
            Group(
                "safe",
                "Safety",
                $"{root}/Safety",
                Leaf("ss", "Safe Shutdown", $"{root}/Safety/Safe Shutdown")));
    }

    private static IEnumerable<OpenTapStepNode> BuildStationHealthDemoTrees()
    {
        static OpenTapStepNode Leaf(string id, string name, string path)
        {
            return new()
            {
                Id = id,
                Name = name,
                Path = path,
            };
        }

        static OpenTapStepNode Group(string id, string name, string path, params OpenTapStepNode[] children)
        {
            return new()
            {
                Id = id,
                Name = name,
                Path = path,
                IsStage = true,
                Children = [.. children],
            };
        }

        var root = StationHealthDemoProgramFactory.DisplayName;
        yield return Group(
            "health-root",
            StationHealthDemoProgramFactory.DisplayName,
            root,
            Group(
                "cal",
                "Station cal",
                $"{root}/Station cal",
                Leaf("report", "Report station cal", $"{root}/Station cal/Report station cal")),
            Group(
                "safe",
                "Safety",
                $"{root}/Safety",
                Leaf("ss", "Safe Shutdown", $"{root}/Safety/Safe Shutdown")));
    }

    public Func<CancellationToken, Task>? BeforeStationApply { get; set; }

    public async Task ApplyStationAndDutAsync(StationProfile station, DutIdentity dut, CancellationToken cancellationToken = default)
    {
        if (BeforeStationApply is not null) await BeforeStationApply(cancellationToken);
        if (IsExecuting)
        {
            throw new InvalidOperationException("Cannot apply station or DUT bindings while a run is in progress.");
        }

        LastStation = station;
        foreach (var slot in Slots)
        {
            if (station.SlotToResource.TryGetValue(slot.Name, out var resource))
            {
                _ = TryBindSlotResource(slot.Name, resource);
            }
        }
        LastDut = dut;
    }

    private readonly Guid _loadId = Guid.NewGuid();

    public Task<OpenTapRunAdmission> PrepareRunAsync(string? stepPath, bool includeCleanup, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult(OpenTapRunAdmission.Capture(_loadId, LoadedProgramArtifactIdentity, Tree,
            LastStation?.ReferenceAcquisition == true, stepPath, includeCleanup));
    }

    public Task<OpenTapRunAdmission> PrepareDiagnosticAsync(IReadOnlyList<string> stepPaths, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult(OpenTapRunAdmission.CaptureDiagnostic(_loadId, LoadedProgramArtifactIdentity, Tree,
            LastStation?.ReferenceAcquisition == true, stepPaths));
    }

    public async Task<OpenTapRunSummary> RunVerifiedAsync(OpenTapRunAdmission admission, IProgress<OpenTapProgress> progress,
        CancellationToken cancellationToken, string runId)
    {
        var selection = admission.Evidence;
        admission.RequireMatch(selection.Roots is { } roots
            ? await PrepareDiagnosticAsync(roots.Paths(), cancellationToken)
            : await PrepareRunAsync(selection.StepPath, selection.IncludeCleanup, cancellationToken));
        var result = selection.StepPath is null
            ? await RunAsync(progress, cancellationToken, runId)
            : await RunSelectionAsync(selection.StepPath, progress, cancellationToken, runId, selection.IncludeCleanup);
        var terminal = result with { Selection = result.Selection ?? selection };
        if (TerminalDeliveryFailure is { } failure) throw new OpenTapWorkerRunException(terminal, failure);
        return terminal;
    }

    public async Task<OpenTapRunSummary> RunAsync(
        IProgress<OpenTapProgress>? progress = null,
        CancellationToken cancellationToken = default,
        string? runId = null)
    {
        EnterRunGate();
        try
        {
            return await RunAsyncUnguarded(progress, cancellationToken, runId).ConfigureAwait(false);
        }
        finally
        {
            ExitRunGate();
        }
    }

    private async Task<OpenTapRunSummary> RunAsyncUnguarded(
        IProgress<OpenTapProgress>? progress,
        CancellationToken cancellationToken,
        string? runId)
    {
        RunCount++;
        if (RunResponse is not null) return RunResponse(runId ?? string.Empty);
        _runControl.BeginRun(cancellationToken);
        progress?.Report(new OpenTapProgress { Message = "Started", OverallPercent = 0 });
        runId = string.IsNullOrWhiteSpace(runId) ? Guid.NewGuid().ToString("N") : runId.Trim();
        if (EmitLoopProgress)
        {
            for (var i = 1; i <= 3; i++)
            {
                progress?.Report(new OpenTapProgress
                {
                    Message = $"Loop body {i}/3",
                    StepName = "Acquire VDC",
                    StatusText = "Running",
                    OverallPercent = i * 20,
                    IterationIndex = i,
                    IterationTotal = 3,
                    IterationText = $"{i}/3",
                });
            }
        }

        if (ReportSamples)
        {
            var acquirePath = Flatten(Tree).FirstOrDefault(n =>
                n.Name.Contains("Acquire", StringComparison.OrdinalIgnoreCase))?.Path
                ?? Flatten(Tree).FirstOrDefault(n => n.Children.Count == 0)?.Path;
            var meanPath = Flatten(Tree).FirstOrDefault(n =>
                n.Name.Contains("Mean", StringComparison.OrdinalIgnoreCase))?.Path
                ?? acquirePath;

            progress?.Report(new OpenTapProgress
            {
                Message = "Sample",
                StepPath = acquirePath,
                StepName = "Acquire VDC",
                Sample = new MeasurementSampleEvent(
                    "VDC",
                    0,
                    1.25,
                    DateTimeOffset.UtcNow,
                    MetricKey: "VDC",
                    DisplayRole: "timeseries",
                    Unit: "V"),
                OverallPercent = 40,
            });

            if (ReportPresentationMetrics)
            {
                progress?.Report(new OpenTapProgress
                {
                    Message = "VDC.mean [scalar] 1.25 V",
                    StepPath = meanPath,
                    StepName = "Mean GTE",
                    KeyValue = "VDC.mean [scalar] 1.25 V",
                    StatusText = "scalar",
                    Sample = new MeasurementSampleEvent(
                        "Mean",
                        0,
                        1.25,
                        DateTimeOffset.UtcNow,
                        MetricKey: "VDC.mean",
                        DisplayRole: "scalar",
                        Unit: "V",
                        LimitLow: 0),
                    OverallPercent = 70,
                });
            }
        }

        try
        {
            if (EmitOperatorInteractionDuringRun)
            {
                await EmitAndWaitForInteractionAsync(progress, _runControl.Token);
            }

            await DelayWithPauseAsync(_runControl.Token);
        }
        catch (OperationCanceledException)
        {
            MarkTreeStatuses(RunResult.Cancelled);
            ClearInteractionState();
            var cancelled = new OpenTapRunSummary
            {
                RunId = runId,
                PlanName = LoadedPlanName ?? "plan",
                Result = RunResult.Cancelled,
                DutSerial = LastDut?.Serial,
                DutPartNumber = LastDut?.PartNumber,
                DutRevision = LastDut?.Revision,
                StartedAt = DateTimeOffset.UtcNow,
                CompletedAt = DateTimeOffset.UtcNow,
            };
            progress?.Report(new OpenTapProgress
            {
                Message = "Cancelled",
                OverallPercent = 100,
                IsCompleted = true,
                Result = RunResult.Cancelled,
            });
            return cancelled;
        }
        finally
        {
            _runControl.EndRun();
        }

        MarkTreeStatuses(CompletionResult);
        var leaf = Flatten(Tree).FirstOrDefault(n => n.Children.Count == 0);
        var fixtureCompletedAt = DateTimeOffset.UtcNow;
        var fixtureStartedAt = fixtureCompletedAt.AddSeconds(-1);
        var summary = new OpenTapRunSummary
        {
            RunId = runId,
            PlanName = LoadedPlanName ?? "plan",
            Result = CompletionResult,
            DutSerial = LastDut?.Serial,
            DutPartNumber = LastDut?.PartNumber,
            DutRevision = LastDut?.Revision,
            StartedAt = fixtureStartedAt,
            CompletedAt = fixtureCompletedAt,
            Samples = SummarySamplesFactory?.Invoke(fixtureStartedAt, fixtureCompletedAt) ?? SummarySamples ??
            [
                new StoredSample
                {
                    Channel = "VDC",
                    MetricKey = "VDC",
                    DisplayRole = "timeseries",
                    Unit = "V",
                    Timestamp = DateTimeOffset.UtcNow,
                    Value = 1.25,
                },
                new StoredSample
                {
                    Channel = "Mean",
                    MetricKey = "VDC.mean",
                    DisplayRole = "scalar",
                    Unit = "V",
                    LimitLow = 0,
                    Timestamp = DateTimeOffset.UtcNow,
                    Value = 1.25,
                },
            ],
            Steps = [.. Flatten(Tree)
                .Where(n => n.Children.Count == 0)
                .Select(n => new StepResultRecord
                {
                    StepId = n.Id,
                    StepType = n.Name,
                    StepPath = n.Path,
                    Passed = CompletionResult == RunResult.Passed,
                    Message = CompletionResult == RunResult.Passed ? "Pass" : "Fail",
                    StartedAt = DateTimeOffset.UtcNow.AddSeconds(-1),
                    CompletedAt = DateTimeOffset.UtcNow,
                })
                .DefaultIfEmpty(new StepResultRecord
                {
                    StepId = leaf?.Id ?? "Identity Check",
                    StepType = leaf?.Name ?? "Identity Check",
                    StepPath = leaf?.Path ?? "Sample Hardware Suite/Identity/Identity Check",
                    Passed = CompletionResult == RunResult.Passed,
                    Message = CompletionResult == RunResult.Passed ? "Pass" : "Fail",
                    StartedAt = DateTimeOffset.UtcNow.AddSeconds(-1),
                    CompletedAt = DateTimeOffset.UtcNow,
                })],
        };
        progress?.Report(new OpenTapProgress
        {
            Message = $"Completed: {summary.Result}",
            OverallPercent = 100,
            IsCompleted = true,
            Result = summary.Result,
            StepId = leaf?.Id,
            StepPath = leaf?.Path,
            StatusText = CompletionResult == RunResult.Passed ? "Pass" : "Fail",
            Verdict = CompletionResult == RunResult.Passed ? "Pass" : "Fail",
        });
        return summary;
    }

    private void MarkTreeStatuses(RunResult result, Func<OpenTapStepNode, bool>? include = null)
    {
        var status = result switch
        {
            RunResult.Passed => "Pass",
            RunResult.Cancelled => "Cancelled",
            _ => "Fail",
        };
        foreach (var node in Flatten(Tree))
        {
            if (include is not null && !include(node))
            {
                continue;
            }

            node.StatusText = status;
            node.Verdict = status;
        }
    }

    private static IEnumerable<OpenTapStepNode> Flatten(IEnumerable<OpenTapStepNode> roots)
    {
        foreach (var node in roots)
        {
            yield return node;
            foreach (var child in Flatten(node.Children))
            {
                yield return child;
            }
        }
    }

    private static OpenTapStepNode? FindNode(IEnumerable<OpenTapStepNode> roots, string stepPath)
        => Flatten(roots).FirstOrDefault(n =>
            string.Equals(n.Path, stepPath, StringComparison.OrdinalIgnoreCase));

    private static bool IsNodeInSelectionScope(OpenTapStepNode node, string selectionPath, bool includeCleanup)
    {
        if (string.Equals(node.Path, selectionPath, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        var prefix = selectionPath.TrimEnd('/') + "/";
        if (node.Path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        // SafeShutdown stays enabled on real selection runs unless the plan opts out.
        return includeCleanup
               && node.Name.Contains("Safe Shutdown", StringComparison.OrdinalIgnoreCase);
    }

    public async Task<OpenTapRunSummary> RunSelectionAsync(
        string stepPath,
        IProgress<OpenTapProgress>? progress = null,
        CancellationToken cancellationToken = default,
        string? runId = null,
        bool includeCleanup = true)
    {
        EnterRunGate();
        try
        {
            return await RunSelectionUnguarded(
                    stepPath,
                    progress,
                    cancellationToken,
                    runId,
                    includeCleanup)
                .ConfigureAwait(false);
        }
        finally
        {
            ExitRunGate();
        }
    }

    private async Task<OpenTapRunSummary> RunSelectionUnguarded(
        string stepPath,
        IProgress<OpenTapProgress>? progress,
        CancellationToken cancellationToken,
        string? runId,
        bool includeCleanup)
    {
        SelectionRunCount++;
        LastSelectionPath = stepPath;
        LastSelectionIncludeCleanup = includeCleanup;
        runId = string.IsNullOrWhiteSpace(runId) ? Guid.NewGuid().ToString("N") : runId.Trim();

        _runControl.BeginRun(cancellationToken);
        progress?.Report(new OpenTapProgress { Message = "Started selection", OverallPercent = 0 });

        try
        {
            await Task.Delay(Delay, _runControl.Token);
        }
        catch (OperationCanceledException)
        {
            MarkTreeStatuses(RunResult.Cancelled, n => IsNodeInSelectionScope(n, stepPath, includeCleanup));
            var cancelled = new OpenTapRunSummary
            {
                RunId = runId,
                PlanName = LoadedPlanName ?? "plan",
                Result = RunResult.Cancelled,
                DutSerial = LastDut?.Serial,
                DutPartNumber = LastDut?.PartNumber,
                DutRevision = LastDut?.Revision,
                StartedAt = DateTimeOffset.UtcNow,
                CompletedAt = DateTimeOffset.UtcNow,
            };
            progress?.Report(new OpenTapProgress
            {
                Message = "Cancelled",
                OverallPercent = 100,
                IsCompleted = true,
                Result = RunResult.Cancelled,
            });
            return cancelled;
        }
        finally
        {
            _runControl.EndRun();
        }

        // Reset then mark only the selection scope so siblings keep prior live status.
        foreach (var node in Flatten(Tree).Where(n => IsNodeInSelectionScope(n, stepPath, includeCleanup)))
        {
            node.StatusText = "Pending";
            node.Verdict = "NotSet";
            node.KeyValue = null;
        }

        MarkTreeStatuses(CompletionResult, n => IsNodeInSelectionScope(n, stepPath, includeCleanup));

        var scopeLeaves = Flatten(Tree)
            .Where(n => n.Children.Count == 0 && IsNodeInSelectionScope(n, stepPath, includeCleanup))
            .ToList();
        var leaf = scopeLeaves.FirstOrDefault()
                   ?? Flatten(Tree).FirstOrDefault(n => n.Children.Count == 0);

        var fixtureCompletedAt = DateTimeOffset.UtcNow;
        var fixtureStartedAt = fixtureCompletedAt.AddSeconds(-1);
        var summary = new OpenTapRunSummary
        {
            RunId = runId,
            PlanName = LoadedPlanName ?? "plan",
            Result = CompletionResult,
            DutSerial = LastDut?.Serial,
            DutPartNumber = LastDut?.PartNumber,
            DutRevision = LastDut?.Revision,
            StartedAt = fixtureStartedAt,
            CompletedAt = fixtureCompletedAt,
            Samples = SummarySamplesFactory?.Invoke(fixtureStartedAt, fixtureCompletedAt) ??
            [
                new StoredSample { Channel = "VDC", Timestamp = DateTimeOffset.UtcNow, Value = 1.25, StepPath = leaf?.Path ?? stepPath },
            ],
            Steps = [.. scopeLeaves
                .Select(n => new StepResultRecord
                {
                    StepId = n.Id,
                    StepType = n.Name,
                    StepPath = n.Path,
                    Passed = CompletionResult == RunResult.Passed,
                    Message = CompletionResult == RunResult.Passed ? "Pass" : "Fail",
                    StartedAt = DateTimeOffset.UtcNow.AddSeconds(-1),
                    CompletedAt = DateTimeOffset.UtcNow,
                })
                .DefaultIfEmpty(new StepResultRecord
                {
                    StepId = leaf?.Id ?? "Identity Check",
                    StepType = leaf?.Name ?? "Identity Check",
                    StepPath = leaf?.Path ?? stepPath,
                    Passed = CompletionResult == RunResult.Passed,
                    Message = CompletionResult == RunResult.Passed ? "Pass" : "Fail",
                    StartedAt = DateTimeOffset.UtcNow.AddSeconds(-1),
                    CompletedAt = DateTimeOffset.UtcNow,
                })],
        };
        progress?.Report(new OpenTapProgress
        {
            Message = $"Completed: {summary.Result}",
            OverallPercent = 100,
            IsCompleted = true,
            Result = summary.Result,
            StepId = leaf?.Id,
            StepPath = leaf?.Path,
            StatusText = CompletionResult == RunResult.Passed ? "Pass" : "Fail",
            Verdict = CompletionResult == RunResult.Passed ? "Pass" : "Fail",
        });
        return summary;
    }

    public void Pause() => _runControl.Pause();

    public void Resume(OperatorInteractionResponse? response = null)
    {
        var requestId = _runControl.PendingInteraction?.Id;
        if (response is null && _runControl.PendingInteraction is not null && InteractionResponses.Count > 0)
        {
            response = InteractionResponses.Dequeue();
        }

        _runControl.Resume(response);
        if (_runControl.PendingInteraction?.Id != requestId)
            ConsumeSimulatedInteraction(requestId);
    }

    public void ResumeTransport() => _runControl.Resume(transportOnly: true);

    public Func<OperatorInteractionResponse, Task<bool>>? AcknowledgeOperatorResponse { get; set; }

    public bool UpdateReadout(OperatorInteractionRequest update) => _runControl.UpdatePendingReadout(update);

    public async Task<bool> SubmitOperatorResponseAsync(OperatorInteractionResponse response)
    {
        if (AcknowledgeOperatorResponse is not null && !await AcknowledgeOperatorResponse(response)) return false;
        Resume(response);
        return PendingInteraction?.Id != response.RequestId;
    }

    /// Simulates a step requesting interaction (for ViewModel tests without OpenTAP).
    public void BeginInteraction(OperatorInteractionRequest request)
    {
        _ = _simulatedInteractions.Add(request.Id);
        _runControl.BeginPendingInteraction(request);
        if (InteractionResponses.Count > 0)
        {
            Resume(InteractionResponses.Dequeue());
        }
    }

    /// The host ends a wait by itself, before it tells the client.
    public OpenTapProgress CloseWait(OperatorInteractionRequest wait)
    {
        _closedWait = wait.Id;
        return new OpenTapProgress { Message = string.Empty, ClosedInteractionId = wait.Id };
    }

    public int AbortCount { get; private set; }

    public void Abort(bool safetyStop = false)
    {
        AbortCount++;
        var requestId = _runControl.PendingInteraction?.Id;
        _runControl.Abort();
        ConsumeSimulatedInteraction(requestId);
    }

    private void ConsumeSimulatedInteraction(string? requestId)
    {
        // Direct UI simulations have no running step to consume the response.
        // Real fake runs consume it in EmitAndWaitForInteractionAsync instead.
        if (requestId is not null && _simulatedInteractions.Remove(requestId))
            _ = _runControl.WaitForInteractionResponse(requestId);
    }

    private void EnterRunGate()
    {
        if (Interlocked.CompareExchange(ref _runGate, 1, 0) != 0)
        {
            throw new InvalidOperationException("A run is already in progress.");
        }

        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsExecuting)));
    }

    private void ExitRunGate()
    {
        _ = Interlocked.Exchange(ref _runGate, 0);
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsExecuting)));
    }

    private void OnRunControlOperatorStateChanged()
    {
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsAwaitingOperator)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(OperatorPromptMessage)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(PendingInteraction)));
    }

    private void ClearInteractionState()
    {
        var simulated = _simulatedInteractions.ToArray();
        _runControl.CompleteRun();
        foreach (var requestId in simulated) ConsumeSimulatedInteraction(requestId);
    }

    private async Task EmitAndWaitForInteractionAsync(
        IProgress<OpenTapProgress>? progress,
        CancellationToken cancellationToken)
    {
        var request = RunInteraction ?? OperatorInteractionRequest.ConfirmOnly("Contract operator confirm");
        _runControl.BeginPendingInteraction(request);
        progress?.Report(new OpenTapProgress
        {
            Message = request.Message,
            AwaitingOperator = true,
            InteractionRequest = request,
            OverallPercent = 10,
        });

        _ = await Task.Run(() => _runControl.WaitForInteractionResponse(request.Id));
        cancellationToken.ThrowIfCancellationRequested();
    }

    private async Task DelayWithPauseAsync(CancellationToken cancellationToken)
    {
        var remaining = Delay;
        var slice = TimeSpan.FromMilliseconds(25);
        while (remaining > TimeSpan.Zero)
        {
            cancellationToken.ThrowIfCancellationRequested();
            while (_runControl.IsPaused)
            {
                cancellationToken.ThrowIfCancellationRequested();
                _ = await Task.Run(() => _runControl.WaitPauseGate(50), cancellationToken);
            }

            var step = remaining < slice ? remaining : slice;
            await Task.Delay(step, cancellationToken);
            remaining -= step;
        }
    }

    public (string StepPath, bool Enabled)? LastStepEnabledPatch { get; private set; }
    public (string StepPath, int? SampleCount, int? IntervalMs)? LastAcquirePatch { get; private set; }
    public (string StepPath, double Threshold)? LastThresholdPatch { get; private set; }

    public bool LoseMeasurementReply { get; set; }
    public bool RejectStepEdit { get; set; }
    public bool RejectSlotEdit { get; set; }
    public bool RejectStepRestore { get; set; }

    public bool TrySetStepEnabled(string stepPath, bool enabled)
    {
        if (IsExecuting || RejectStepEdit || (RejectStepRestore && LastStepEnabledPatch is not null)) return false;
        LastStepEnabledPatch = (stepPath, enabled);
        var node = FindNode(Tree, stepPath);
        _ = (node?.Enabled = enabled);
        return true;
    }

    public bool TrySetAcquireSettings(string stepPath, int? sampleCount, int? intervalMs)
    {
        if (IsExecuting) return false;
        LastAcquirePatch = (stepPath, sampleCount, intervalMs);
        return !LoseMeasurementReply;
    }

    public bool TrySetMeanGteThreshold(string stepPath, double threshold)
    {
        if (IsExecuting) return false;
        LastThresholdPatch = (stepPath, threshold);
        return !LoseMeasurementReply;
    }

    public bool TryGetStepConditionSummary(string stepPath, out string? summary)
    {
        var node = FindNode(Tree, stepPath);
        if (node is null)
        {
            summary = null;
            return false;
        }

        if (node.Name.Contains("Acquire", StringComparison.OrdinalIgnoreCase))
        {
            summary = "Samples=32, IntervalMs=5, Enabled=True";
            return true;
        }

        if (node.Name.Contains("Mean", StringComparison.OrdinalIgnoreCase)
            || node.Name.Contains("Check", StringComparison.OrdinalIgnoreCase))
        {
            summary = "Mean ≥ 0, Enabled=True";
            return true;
        }

        summary = $"Enabled={node.Enabled}";
        return true;
    }

    public bool TryBindSlotResource(string slotName, string resource)
    {
        if (IsExecuting || RejectSlotEdit || string.IsNullOrWhiteSpace(slotName) || string.IsNullOrWhiteSpace(resource))
        {
            return false;
        }
        var slot = Slots.FirstOrDefault(s => string.Equals(s.Name, slotName, StringComparison.OrdinalIgnoreCase));
        if (slot is null)
        {
            return false;
        }

        slot.ResourceName = resource.Trim();
        return true;
    }

    public IReadOnlyList<OpenTapParameterInfo> EnumerateParameters(
        OpenTapParameterScope scope,
        string? stepPath = null,
        bool includeReadOnly = false,
        OpenTapParameterListing listing = OpenTapParameterListing.StationOverrides)
    {
        if (ParameterCatalog.Count > 0)
        {
            return ParameterCatalog
                .Where(p =>
                {
                    if (scope == OpenTapParameterScope.Plan)
                    {
                        return p.MemberKey.StartsWith("plan/", StringComparison.OrdinalIgnoreCase);
                    }

                    return string.IsNullOrWhiteSpace(stepPath)
                           || string.Equals(p.StepPath, stepPath, StringComparison.OrdinalIgnoreCase);
                })
                .Where(p => includeReadOnly || !p.IsReadOnly)
                .Where(p => listing != OpenTapParameterListing.StationOverrides
                            || p.Role == OpenTapParameterRole.StationOverride)
                .Select(CloneWithLiveValue)
                .ToList();
        }

        if (scope != OpenTapParameterScope.Step || string.IsNullOrWhiteSpace(stepPath))
        {
            return [];
        }

        var node = FindNode(Tree, stepPath);
        if (node is null)
        {
            return [];
        }

        var list = new List<OpenTapParameterInfo>();
        var isPromptStep = node.Name.Contains("Install", StringComparison.OrdinalIgnoreCase)
                           || node.Name.Contains("Prompt", StringComparison.OrdinalIgnoreCase)
                           || node.Name.Contains("Fixture", StringComparison.OrdinalIgnoreCase);

        if (!isPromptStep && node.Name.Contains("Acquire", StringComparison.OrdinalIgnoreCase))
        {
            list.Add(MakeParam(node, "SampleCount", "Sample Count", OperatorInteractionFieldKind.Number, "32"));
            list.Add(MakeParam(node, "IntervalMs", "Interval Ms", OperatorInteractionFieldKind.Number, "5"));
            list.Add(MakeParam(node, "Channel", "Channel", OperatorInteractionFieldKind.String, "VDC"));
            list.Add(MakeParam(
                node,
                "ChannelKey",
                "Channel key",
                OperatorInteractionFieldKind.String,
                "VDC",
                group: "Presentation",
                isMixinEmbedded: true));
            list.Add(MakeParam(
                node,
                "DisplayRole",
                "Display role",
                OperatorInteractionFieldKind.String,
                "timeseries",
                group: "Presentation",
                isMixinEmbedded: true));
            list.Add(MakeParam(
                node,
                "YUnit",
                "Y unit",
                OperatorInteractionFieldKind.String,
                "V",
                group: "Presentation",
                isMixinEmbedded: true));
        }

        if (!isPromptStep && node.Name.Contains("Mean", StringComparison.OrdinalIgnoreCase))
        {
            list.Add(MakeParam(node, "SampleCount", "Sample Count", OperatorInteractionFieldKind.Number, "8"));
            list.Add(MakeParam(node, "Threshold", "Threshold", OperatorInteractionFieldKind.Number, "0"));
            list.Add(MakeParam(
                node,
                "ChannelKey",
                "Channel key",
                OperatorInteractionFieldKind.String,
                "VDC.mean",
                group: "Presentation",
                isMixinEmbedded: true));
            list.Add(MakeParam(
                node,
                "DisplayRole",
                "Display role",
                OperatorInteractionFieldKind.String,
                "scalar",
                group: "Presentation",
                isMixinEmbedded: true));
            list.Add(MakeParam(
                node,
                "YUnit",
                "Y unit",
                OperatorInteractionFieldKind.String,
                "V",
                group: "Presentation",
                isMixinEmbedded: true));
        }

        if (node.Name.Contains("Identity", StringComparison.OrdinalIgnoreCase))
        {
            list.Add(MakeParam(
                node,
                "Note",
                "Note",
                OperatorInteractionFieldKind.String,
                string.Empty,
                group: "Annotation",
                isMixinEmbedded: true));
            list.Add(MakeParam(
                node,
                "IncludeInReport",
                "Include in report",
                OperatorInteractionFieldKind.Boolean,
                "false",
                group: "Annotation",
                isMixinEmbedded: true));
        }

        if (isPromptStep && listing == OpenTapParameterListing.AllEditable)
        {
            list.Add(MakeParam(
                node,
                "Message",
                "Message",
                OperatorInteractionFieldKind.String,
                "Paused for operator",
                OpenTapParameterRole.OperatorPromptSchema));
        }

        list.Add(MakeParam(node, "Enabled", "Enabled", OperatorInteractionFieldKind.Boolean, node.Enabled ? "true" : "false"));
        return list
            .Where(p => includeReadOnly || !p.IsReadOnly)
            .Where(p => listing != OpenTapParameterListing.StationOverrides
                        || p.Role == OpenTapParameterRole.StationOverride)
            .Select(CloneWithLiveValue)
            .ToList();
    }

    public bool TryGetParameter(string memberKey, out string? value)
    {
        if (ParameterValues.TryGetValue(memberKey, out var stored))
        {
            value = stored;
            return true;
        }

        if (!OpenTapParameterInfo.TryParseMemberKey(memberKey, out _, out _))
        {
            value = null;
            return false;
        }

        var match = EnumerateKnownParameters()
            .FirstOrDefault(p => string.Equals(p.MemberKey, memberKey, StringComparison.OrdinalIgnoreCase));
        if (match is null)
        {
            value = null;
            return false;
        }

        value = match.Value;
        return true;
    }

    public bool LoseEnabledReply { get; set; }
    public Func<CancellationToken, Task>? BeforeParameterOverride { get; set; }

    public async Task<bool> TrySetParameterAsync(string memberKey, string value, CancellationToken cancellationToken = default)
    {
        if (BeforeParameterOverride is not null) await BeforeParameterOverride(cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        return TrySetParameter(memberKey, value);
    }

    public bool TrySetParameter(string memberKey, string value)
    {
        if (IsExecuting)
        {
            return false;
        }

        if (!OpenTapParameterInfo.TryParseMemberKey(memberKey, out var ownerKey, out var memberName))
        {
            return false;
        }

        var known = EnumerateKnownParameters()
            .Any(p => string.Equals(p.MemberKey, memberKey, StringComparison.OrdinalIgnoreCase));
        if (!known && ParameterCatalog.Count > 0)
        {
            known = ParameterCatalog.Any(p =>
                string.Equals(p.MemberKey, memberKey, StringComparison.OrdinalIgnoreCase));
        }

        if (!known)
        {
            // Match real session: unresolved keys return false rather than throwing.
            return false;
        }

        ParameterValues[memberKey] = value;
        if (string.Equals(memberName, "Enabled", StringComparison.OrdinalIgnoreCase)
            && bool.TryParse(value, out var enabled))
        {
            var node = Flatten(Tree).FirstOrDefault(n =>
                string.Equals(n.Id, ownerKey, StringComparison.OrdinalIgnoreCase));
            _ = (node?.Enabled = enabled);
            if (LoseEnabledReply) return false;
        }

        return true;
    }

    private IEnumerable<OpenTapParameterInfo> EnumerateKnownParameters()
    {
        foreach (var node in Flatten(Tree))
        {
            foreach (var p in EnumerateParameters(
                         OpenTapParameterScope.Step,
                         node.Path,
                         includeReadOnly: true,
                         listing: OpenTapParameterListing.AllEditable))
            {
                yield return p;
            }
        }

        foreach (var p in EnumerateParameters(
                     OpenTapParameterScope.Plan,
                     includeReadOnly: true,
                     listing: OpenTapParameterListing.AllEditable))
        {
            yield return p;
        }
    }

    public List<OpenTapPluginDirectoryInfo> PluginDirectories { get; } =
    [
        new() { Path = @"C:\Plugins\Basic", Source = "Basic" },
        new() { Path = @"C:\Plugins\Extra", Source = "Settings" },
    ];

    public List<OpenTapPackageInfo> InstalledPackages { get; } =
    [
        new() { Name = "OpenTAP", Version = "9.32.2", Path = @"C:\OpenTAP\Packages\OpenTAP" },
        new() { Name = "HardwareTest.Basic", Version = "1.0.0", Path = @"C:\Plugins\Basic" },
    ];

    public IReadOnlyList<OpenTapPluginDirectoryInfo> ListPluginDirectories() => PluginDirectories;

    public IReadOnlyList<OpenTapPackageInfo> ListInstalledPackages() => InstalledPackages;

    public List<OpenTapDiscoveredAddress> OpenTapDiscoveredAddresses { get; } =
    [
        new()
        {
            Address = "MOCK::OPENTAP0",
            Source = "FakeDeviceDiscovery",
            Kind = "VisaAddress",
            Interface = "MOCK",
            Detail = "OPENTAP0",
            SupportsMessageQuery = true,
        },
        new()
        {
            Address = "TCPIP0::FAKE::INSTR",
            Source = "FakeDeviceDiscovery",
            Kind = "VisaAddress",
            Interface = "TCPIP",
            Detail = "FAKE",
            SupportsMessageQuery = true,
        },
    ];

    public IReadOnlyList<OpenTapDiscoveredAddress> ListDiscoveredDeviceAddresses() => OpenTapDiscoveredAddresses;

    private OpenTapParameterInfo CloneWithLiveValue(OpenTapParameterInfo info)
    {
        var value = ParameterValues.TryGetValue(info.MemberKey, out var stored) ? stored : info.Value;
        return new OpenTapParameterInfo
        {
            MemberKey = info.MemberKey,
            DisplayName = info.DisplayName,
            Group = info.Group,
            Kind = info.Kind,
            Value = value,
            IsExternal = info.IsExternal,
            IsReadOnly = info.IsReadOnly,
            IsMixinEmbedded = info.IsMixinEmbedded,
            Role = info.Role,
            StepId = info.StepId,
            StepPath = info.StepPath,
        };
    }

    private static OpenTapParameterInfo MakeParam(
        OpenTapStepNode node,
        string memberName,
        string displayName,
        OperatorInteractionFieldKind kind,
        string defaultValue,
        OpenTapParameterRole role = OpenTapParameterRole.StationOverride,
        string? group = null,
        bool isMixinEmbedded = false)
        => new()
        {
            MemberKey = OpenTapParameterInfo.FormatStepMemberKey(node.Id, memberName),
            DisplayName = displayName,
            Group = group,
            Kind = kind,
            Value = defaultValue,
            Role = role,
            IsMixinEmbedded = isMixinEmbedded,
            StepId = node.Id,
            StepPath = node.Path,
        };
}

public sealed class FakeRunControl : IRunControl
{
    private readonly ManualResetEventSlim _pauseEvent = new(true);
    private CancellationTokenSource? _runCts;

    public bool IsRunning { get; private set; }
    public bool IsPaused { get; private set; }
    public bool IsSafetyStopping { get; private set; }
    public bool WasSafetyStopRequested { get; private set; }
    public bool WasCancelSafetyShutdownRequested { get; private set; }
    public CancellationToken SafetyShutdownToken => CancellationToken.None;

    public event PropertyChangedEventHandler? PropertyChanged;

    public void AttachRun(CancellationTokenSource runCts)
    {
        _runCts = runCts;
        IsRunning = true;
        IsPaused = false;
        IsSafetyStopping = false;
        WasSafetyStopRequested = false;
        WasCancelSafetyShutdownRequested = false;
        _pauseEvent.Set();
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsRunning)));
    }

    public void DetachRun()
    {
        _runCts = null;
        IsRunning = false;
        IsPaused = false;
        IsSafetyStopping = false;
        _pauseEvent.Set();
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsRunning)));
    }

    public void Pause()
    {
        if (!IsRunning)
        {
            return;
        }

        IsPaused = true;
        _pauseEvent.Reset();
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsPaused)));
    }

    public void Resume()
    {
        IsPaused = false;
        _pauseEvent.Set();
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsPaused)));
    }

    public void RequestCancel()
    {
        Resume();
        _runCts?.Cancel();
    }

    public void RequestSafetyStop()
    {
        WasSafetyStopRequested = true;
        IsSafetyStopping = true;
        Resume();
        _runCts?.Cancel();
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsSafetyStopping)));
    }

    public void CancelSafetyShutdown()
    {
        WasCancelSafetyShutdownRequested = true;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsSafetyStopping)));
    }

    public Task WaitIfPausedAsync(CancellationToken cancellationToken = default)
    {
        while (!_pauseEvent.IsSet)
        {
            cancellationToken.ThrowIfCancellationRequested();
            _ = _pauseEvent.Wait(50);
        }

        return Task.CompletedTask;
    }
}

public sealed class FakeReportService : IReportService
{
    public int GenerateCount { get; private set; }
    public string PdfPath { get; set; } = Path.GetTempFileName();
    public IReadOnlyList<string>? LastKinds { get; private set; }
    public ReportAttestation? LastCompileIdentity { get; private set; }

    public async Task<string> GeneratePdfAsync(TestRunRecord run, CancellationToken cancellationToken = default)
    {
        var artifacts = await GenerateReportsAsync(run, [ReportKinds.Status], null, cancellationToken);
        return artifacts.FirstOrDefault()?.PdfPath ?? PdfPath;
    }

    public Task<IReadOnlyList<RunReportArtifact>> GenerateReportsAsync(
        TestRunRecord run,
        IReadOnlyList<string> kinds,
        DutHistoryReport? history = null,
        CancellationToken cancellationToken = default,
        ReportAttestation? compileIdentity = null)
    {
        GenerateCount++;
        LastKinds = kinds.ToArray();
        LastCompileIdentity = compileIdentity;
        var requested = kinds.Count == 0 ? [ReportKinds.Status] : kinds;
        var artifacts = requested
            .Select(k =>
            {
                var existing = run.Reports.FirstOrDefault(r =>
                    string.Equals(r.Kind, k, StringComparison.OrdinalIgnoreCase)
                    && ReportArtifactRoles.IsWorking(r.Role));
                return new RunReportArtifact
                {
                    Kind = k,
                    Title = string.IsNullOrWhiteSpace(existing?.Title) ? k : existing.Title,
                    PdfPath = ResolveArtifactPath(existing, k),
                    GeneratedAt = DateTimeOffset.UtcNow,
                    Role = ReportArtifactRoles.Working,
                };
            })
            .ToList();

        var merged = run.Reports
            .Where(existing => !ReportArtifactRoles.IsWorking(existing.Role) || artifacts.TrueForAll(a =>
                !string.Equals(a.Kind, existing.Kind, StringComparison.OrdinalIgnoreCase)))
            .ToList();
        merged.AddRange(artifacts);
        run.Reports = merged;
        return Task.FromResult((IReadOnlyList<RunReportArtifact>)artifacts);
    }

    private string ResolveArtifactPath(RunReportArtifact? existing, string kind)
    {
        if (existing is not null && !string.IsNullOrWhiteSpace(existing.PdfPath))
        {
            return existing.PdfPath;
        }

        return string.Equals(kind, ReportKinds.Status, StringComparison.OrdinalIgnoreCase)
            ? PdfPath
            : PdfPath + "." + kind + ".pdf";
    }

    public Task<string> GenerateSuitePdfAsync(SuiteRunRecord suiteRun, CancellationToken cancellationToken = default)
    {
        GenerateCount++;
        suiteRun.ReportPdfPath = PdfPath;
        return Task.FromResult(PdfPath);
    }

    public Task<byte[]> CompileTemplateAsync(TestRunRecord run, CancellationToken cancellationToken = default)
        => Task.FromResult("%PDF-fake"u8.ToArray());

    public Task<byte[]> CompileReportAsync(
        TestRunRecord run,
        string kind,
        CancellationToken cancellationToken = default,
        ReportAttestation? compileIdentity = null)
    {
        _ = run;
        _ = cancellationToken;
        GenerateCount++;
        LastKinds = [kind];
        LastCompileIdentity = compileIdentity;
        var stamp = compileIdentity?.DisplayName ?? "unsigned";
        return Task.FromResult(System.Text.Encoding.UTF8.GetBytes("%PDF-1.4 " + stamp));
    }
}

public sealed class FakeRunStore : IRunStore, IDisposable
{
    private readonly Dictionary<string, TestRunRecord> _runs = new(StringComparer.Ordinal);
    private readonly string _root = Path.Combine(Path.GetTempPath(), "fake-runs-" + Guid.NewGuid().ToString("N"));

    public void Seed(TestRunRecord run) => _runs[run.RunId] = run;

    public Action? AfterProvisionalSave { get; set; }
    public Func<Task>? BeforeTerminalSave { get; set; }

    public async Task SaveAsync(TestRunRecord run, CancellationToken cancellationToken = default)
    {
        if (run.IsSchemaReadOnly)
        {
            throw new Core.Serialization.SchemaReadOnlyException(
                HardwareTest.Core.Serialization.DocumentSchemaGate.Evaluate(
                    HardwareTest.Core.Serialization.SchemaDocumentTypes.TestRunRecord,
                    run.StoredSchemaVersion > 0 ? run.StoredSchemaVersion : run.SchemaVersion,
                    HardwareTest.Core.Serialization.SchemaVersions.TestRunRecord,
                    run.AppVersion));
        }

        HardwareTest.Core.Serialization.DocumentSchemaGate.RequireWritable(
            HardwareTest.Core.Serialization.SchemaDocumentTypes.TestRunRecord, run.SchemaVersion,
            HardwareTest.Core.Serialization.SchemaVersions.TestRunRecord);
        if (run.Result != RunResult.Unknown && BeforeTerminalSave is not null) await BeforeTerminalSave();
        _runs[run.RunId] = run;
        if (run.Result == RunResult.Unknown) AfterProvisionalSave?.Invoke();
    }

    public Task<TestRunRecord?> LoadAsync(string runId, CancellationToken cancellationToken = default)
        => Task.FromResult(_runs.TryGetValue(runId, out var r) ? r : null);

    public Task<IReadOnlyList<TestRunSummary>> ListAsync(CancellationToken cancellationToken = default)
    {
        IReadOnlyList<TestRunSummary> list = _runs.Values
            .OrderByDescending(r => r.StartedAt)
            .Select(r => new TestRunSummary
            {
                RunId = r.RunId,
                PlanName = r.PlanName,
                PlanId = r.PlanId,
                ExecutionScope = r.ExecutionScope,
                SelectedStepPath = r.SelectedStepPath,
                StartedAt = r.StartedAt,
                Result = r.Result,
                DutSerial = r.DutSerial,
                DutPartNumber = r.DutPartNumber,
                SessionId = r.SessionId,
                OperatorName = r.OperatorName,
                IsSchemaReadOnly = r.IsSchemaReadOnly,
                SchemaVersion = r.StoredSchemaVersion > 0 ? r.StoredSchemaVersion : r.SchemaVersion,
            })
            .ToArray();
        return Task.FromResult(list);
    }

    public string GetRunDirectory(string runId)
        => Path.Combine(_root, runId);

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }
}

public sealed class FakeStationHealthStore : IStationHealthStore
{
    public FakeStationHealthStore Training => field ??= new FakeStationHealthStore();
    IStationHealthStore IStationHealthStore.Training => Training;
    public List<StationHealthRecord> Written { get; } = [];

    public StationHealthRecord? TryRead(string profileId)
        => Written.LastOrDefault(r =>
            string.Equals(r.ProfileId, profileId, StringComparison.OrdinalIgnoreCase));

    public Task WriteAsync(StationHealthRecord record, CancellationToken cancellationToken = default)
    {
        Written.Add(record);
        return Task.CompletedTask;
    }
}

public sealed class FakeSettingsStore : ISettingsStore
{
    public FakeSettingsStore(string? rootDirectory = null)
    {
        AppSettings = new AppSettings { UseMockVisa = true };
        UiState = new UiState { SelectedPageId = "Home" };
        RootDirectory = rootDirectory ?? Path.Combine(Path.GetTempPath(), "fake-settings");
        RunsDirectory = Path.Combine(RootDirectory, "runs");
        SettingsPath = Path.Combine(RootDirectory, "settings.json");
        Provenance = [];
        IsSettingsWritable = true;
    }

    public AppSettings AppSettings { get; }
    public UiState UiState { get; }
    public string RootDirectory { get; }
    public string RunsDirectory { get; }
    public string SettingsPath { get; }
    public IReadOnlyList<SettingProvenance> Provenance { get; set; }
    public bool IsSettingsWritable { get; set; }
    public string? LastPersistenceError { get; set; }
    public string? SettingsSchemaWarning { get; set; }
    public int SaveAppCount { get; private set; }
    public int SaveUiCount { get; private set; }

    public bool IsOverridden(string key)
        => Provenance.Any(p =>
            string.Equals(p.Key, key, StringComparison.OrdinalIgnoreCase)
            && p.Source is SettingSource.Environment or SettingSource.CommandLine);

    public Task LoadAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;

    public Task LoadAsync(
        IReadOnlyDictionary<string, string>? environmentOverlays,
        IReadOnlyDictionary<string, string>? commandLineOverlays,
        Action<string>? warn = null,
        CancellationToken cancellationToken = default)
        => Task.CompletedTask;

    public event EventHandler? AppSettingsSaved;

    public Task SaveAppSettingsAsync(CancellationToken cancellationToken = default)
    {
        SaveAppCount++;
        AppSettingsSaved?.Invoke(this, EventArgs.Empty);
        return Task.CompletedTask;
    }

    public Task SaveUiStateAsync(CancellationToken cancellationToken = default)
    {
        SaveUiCount++;
        return Task.CompletedTask;
    }
}

public sealed class FakeVisaDiscovery : IVisaResourceDiscovery
{
    public Task<IReadOnlyList<VisaResourceInfo>> FindAsync(CancellationToken cancellationToken = default)
        => Task.FromResult(MockVisaResourceDiscovery.Catalog);
}
