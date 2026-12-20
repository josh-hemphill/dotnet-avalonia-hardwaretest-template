using System.Text.Json;
using HardwareTest.Core.Engine;
using HardwareTest.Core.Hardware;
using HardwareTest.Core.Runs;
using HardwareTest.Core.Settings;
using HardwareTest.OpenTap.Host;
using HardwareTest.OpenTap.Host.Worker;
using HardwareTest.Tests.Fixtures;
using Xunit;

namespace HardwareTest.Tests.OpenTap;

[Collection("OpenTapSerial")]
public sealed class WorkerOutcomeTests
{
    public enum SnapshotMode { Normal, CaptureFailure, EncodingFailure }

    [Theory]
    [InlineData(false, SnapshotMode.Normal)]
    [InlineData(true, SnapshotMode.Normal)]
    [InlineData(false, SnapshotMode.CaptureFailure)]
    [InlineData(true, SnapshotMode.CaptureFailure)]
    [InlineData(false, SnapshotMode.EncodingFailure)]
    [InlineData(true, SnapshotMode.EncodingFailure)]
    public async Task Settings_emit_one_payload_preserving_the_mode_decision(bool reject, SnapshotMode mode)
    {
        using var temp = new TempDataDirectory();
        var settings = new AppSettings { UseMockVisa = true, DataDirectory = temp.Path };
        var incoming = new AppSettings { UseMockVisa = false, DataDirectory = temp.Path };
        if (reject) incoming.NativeGpibEndpoints.Add(new("GPIB249::1::INSTR"));
        var gate = new VisaSessionGate();
        var controller = new VisaModeController(true, gate, new RunControl(gate),
            buildInners: (_, _, _) => (new MockVisaSessionFactory(gate), new MockVisaResourceDiscovery()));
        var request = new WorkerEnvelope
        {
            Method = WorkerProtocol.ApplySettings,
            Payload = WorkerProtocol.SerializePayload(incoming, WorkerJsonContext.Default.AppSettings)
        };

        var (response, error) = await Dispatch(request, mode, settings, controller);

        Assert.Null(error);
        var result = WorkerProtocol.ReadPayload(response, WorkerJsonContext.Default.WorkerSettingsApplyResult)!;
        Assert.False(result.Applied);
        Assert.True(controller.EffectiveUseMockVisa);
        Assert.True(result.EffectiveUseMockVisa);
        if (reject) Assert.StartsWith("Native route declarations changed.", result.Reason);
        else Assert.Contains("generation-bound", result.Reason);
        if (mode == SnapshotMode.Normal)
        {
            Assert.True(result.Snapshot!.EffectiveUseMockVisa);
        }
        else
        {
            Assert.Null(result.Snapshot);
            Assert.Contains("Snapshot unavailable:", result.Reason);
        }
    }

    [Theory]
    [InlineData(WorkerProtocol.Run, SnapshotMode.Normal)]
    [InlineData(WorkerProtocol.RunSelection, SnapshotMode.Normal)]
    [InlineData(WorkerProtocol.Run, SnapshotMode.CaptureFailure)]
    [InlineData(WorkerProtocol.RunSelection, SnapshotMode.CaptureFailure)]
    [InlineData(WorkerProtocol.Run, SnapshotMode.EncodingFailure)]
    [InlineData(WorkerProtocol.RunSelection, SnapshotMode.EncodingFailure)]
    public async Task Run_emits_one_payload_and_keeps_completed_measurements_on_snapshot_failure(
        string method, SnapshotMode mode)
    {
        using var temp = new TempDataDirectory();
        var settings = new AppSettings { UseMockVisa = true, DataDirectory = temp.Path };
        var session = new OpenTapSession(settings);
        await session.LoadPlanShapeAsync(PlanShapeFixtures.FlatLeavesName);
        var selected = method == WorkerProtocol.RunSelection;
        var admission = await session.PrepareRunAsync(selected ? session.StepTree[0].Path : null, true, CancellationToken.None);
        var request = new WorkerEnvelope
        {
            Method = method,
            Payload = selected
                ? WorkerProtocol.SerializePayload(new WorkerRunSelectionRequest
                {
                    Admission = admission,
                    StepPath = session.StepTree[0].Path,
                    RunId = "retained-run"
                }, WorkerJsonContext.Default.WorkerRunSelectionRequest)
                : WorkerProtocol.SerializePayload(new WorkerRunRequest { RunId = "retained-run", Admission = admission }, WorkerJsonContext.Default.WorkerRunRequest)
        };

        var (response, error) = await Dispatch(request, mode, settings, session: session);

        var result = WorkerProtocol.ReadPayload(response, WorkerJsonContext.Default.WorkerRunResult)!;
        Assert.Equal("retained-run", result.Summary.RunId);
        Assert.Equal(RunResult.Passed, result.Summary.Result);
        Assert.Equal(selected ? 4 : 8, result.Summary.Samples.Count);
        Assert.False(session.IsExecuting);
        if (mode == SnapshotMode.Normal)
        {
            Assert.Null(error);
            Assert.Equal(session.LoadedPlanName, result.Snapshot.LoadedPlanName);
            Assert.NotEmpty(result.Snapshot.StepTree);
            OpenTapWorkerClient.ThrowIfFailed(response);
        }
        else
        {
            if (mode == SnapshotMode.CaptureFailure) _ = Assert.IsType<IOException>(error);
            else Assert.True(error is InvalidOperationException or JsonException, error?.ToString());
            Assert.Empty(result.Snapshot.StepTree);
            var failure = Assert.Throws<OpenTapWorkerRunException>(() => OpenTapWorkerClient.ThrowIfFailed(response));
            Assert.Contains(error!.Message, failure.Message);
            Assert.Equal(result.Summary.RunId, failure.Summary.RunId);
            Assert.Equal(result.Summary.Samples.Select(sample => sample.Value), failure.Summary.Samples.Select(sample => sample.Value));
        }
    }

    // Observe materialized JSON at the dispatcher boundary. Counting JSON-RPC replies would miss
    // the regression because the outer RPC target replaces the first payload with the second.
    private static async Task<(WorkerEnvelope Reply, Exception? Error)> Dispatch(WorkerEnvelope request,
        SnapshotMode mode, AppSettings settings, VisaModeController? controller = null, OpenTapSession? session = null)
    {
        var replies = new List<WorkerEnvelope>();
        var captures = 0;
        var terminals = 0;
        WorkerSnapshot Capture()
        {
            captures++;
            if (mode == SnapshotMode.CaptureFailure) throw new IOException("Snapshot fixture");
            var snapshot = session is null ? new WorkerSnapshot() : WorkerSnapshot.Capture(session);
            if (mode == SnapshotMode.EncodingFailure)
            {
                var node = new OpenTapStepNode { Id = "cycle", Name = "cycle", Path = "cycle" };
                node.Children.Add(node);
                snapshot.StepTree.Add(node);
            }
            return snapshot;
        }

        using var control = new OpenTapRunControlState();
        control.BeginRun(CancellationToken.None);
        var error = await Record.ExceptionAsync(() => OpenTapWorkerServer.DispatchAsync(
            request, _ => throw new InvalidOperationException(), () => controller, _ => throw new InvalidOperationException(),
            () => settings, _ => throw new InvalidOperationException(), Serilog.Log.Logger,
            (id, method, payload) => replies.Add(new() { Id = id, Method = method, Payload = payload }),
            (_, _, message) => throw new InvalidOperationException(message),
            (_, _, progress) => { if (progress.IsCompleted) terminals++; },
            () => session!, Capture, control, null));
        Assert.Equal(1, captures);
        Assert.Equal(session is null ? 0 : 1, terminals);
        var response = Assert.Single(replies);
        Assert.Equal(request.Method, response.Method);
        // Match RpcTarget's error envelope, which keeps the last payload when dispatch throws.
        if (error is not null)
        {
            response.Ok = false;
            response.Error = error.ToString();
        }
        return (response, error);
    }
}
