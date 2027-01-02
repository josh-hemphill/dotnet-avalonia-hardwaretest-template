using System.Text;
using HardwareTest.Core.Runs;
using HardwareTest.OpenTap.Host;
using HardwareTest.OpenTap.Host.Worker;
using HardwareTest.OpenTap.Plugins.Basic;
using StreamJsonRpc;

// Test-only peer. Exercise real callback admission, framing, watchdog, EOF and
// response delivery without a plan, device, driver, or hardware transport.
internal sealed class WorkerLossFixture(JsonRpc rpc, Stream output, string scenario, int traceLength)
{
    private readonly WorkerSnapshot _snapshot = new()
    {
        IsolatedWatchdogVersion = WorkerProtocol.SchemaVersion,
        PlanLoadId = Guid.NewGuid(),
        LoadedPlanName = "Worker loss fixture",
        LoadedPlanPath = SampleProgramFactory.EmbeddedName,
        StepTree = scenario is "skipped" or "skipped-crash" or "guarded-crash"
            ? [new() { Id = "scope", Name = "Scope", Path = "Scope" }, new() { Id = "extra", Name = "Extra", Path = "Extra" }]
            : [new() { Id = "scope", Name = "Scope", Path = "Scope" }],
    };
    private long _previousId;

    internal static async Task RunAsync(string scenario)
    {
        var output = Console.OpenStandardOutput();
        using var rpc = new JsonRpc(new HeaderDelimitedMessageHandler(output, Console.OpenStandardInput(), WorkerProtocol.CreateFormatter()));
        const string prefix = "dense-";
        var dense = scenario.StartsWith(prefix, StringComparison.Ordinal);
        rpc.AddLocalRpcTarget(new WorkerLossFixture(rpc, output, dense ? scenario[prefix.Length..] : scenario, dense ? 1001 : 130));
        rpc.StartListening();
        await rpc.Completion;
    }

    [JsonRpcMethod("invoke")]
    public async Task<WorkerEnvelope> Invoke(WorkerEnvelope request)
    {
        var response = new WorkerEnvelope { Id = request.Id, Method = request.Method };
        switch (request.Method)
        {
            case WorkerProtocol.Init:
                var settings = WorkerProtocol.ReadPayload(request, WorkerJsonContext.Default.WorkerInitRequest)!.Settings;
                if (settings.NativeGpibSimulation?.Scenarios is [{ } selected])
                {
                    _snapshot.EffectiveUseMockVisa = true;
                    _snapshot.EffectiveNativeGpibInterfaceClear = false;
                    _snapshot.EffectiveNativeGpibSimulationScenario = selected.Scenario;
                    _snapshot.EffectiveNativeGpibSimulationDigest = selected.Sha256;
                }
                goto case WorkerProtocol.LoadSample;
            case WorkerProtocol.LoadPlan:
                _snapshot.LoadedPlanPath = WorkerProtocol.ReadPayload(request, WorkerJsonContext.Default.WorkerPlanLoadRequest)!.Path;
                goto case WorkerProtocol.LoadSample;
            case WorkerProtocol.LoadSample:
            case WorkerProtocol.LoadBoardDemo:
            case WorkerProtocol.ApplyStationAndDut:
                response.Payload = WorkerProtocol.SerializePayload(_snapshot, WorkerJsonContext.Default.WorkerSnapshot);
                return response;
            case WorkerProtocol.VerifyRunSelection:
                response.Payload = request.Payload;
                return response;
            case WorkerProtocol.Abort:
            case WorkerProtocol.GetRunAttemptState:
                response.Payload = WorkerProtocol.SerializePayload(new WorkerBoolResult(), WorkerJsonContext.Default.WorkerBoolResult);
                return response;
            case WorkerProtocol.Run:
            case WorkerProtocol.RunSelection:
                break;
            default:
                throw new InvalidOperationException(request.Method);
        }

        WorkerRunRequest run;
        if (request.Method == WorkerProtocol.RunSelection)
        {
            var list = WorkerProtocol.ReadPayload(request, WorkerJsonContext.Default.WorkerRunSelectionRequest)!;
            if (list.StepPath is not null || list.StepPaths is not ["Scope", "Extra"] || !list.IncludeCleanup)
                throw new InvalidOperationException("Unexpected diagnostic roots.");
            run = new() { Admission = list.Admission, RunId = list.RunId };
        }
        else
        {
            run = WorkerProtocol.ReadPayload(request, WorkerJsonContext.Default.WorkerRunRequest)!;
        }

        var serial = request.RunAttempt;
        async Task Send(OpenTapProgress progress, long? oldId = null, bool staleAttempt = false)
        {
            var frame = new WorkerEnvelope
            {
                Id = oldId ?? request.Id,
                Method = WorkerProtocol.Progress,
                RunAttempt = staleAttempt ? "stale" : serial,
                Payload = WorkerProtocol.SerializePayload(progress, WorkerJsonContext.Default.OpenTapProgress),
            };
            var ack = await rpc.InvokeAsync<WorkerEnvelope>("progress", frame);
            if (ack.Ok != (oldId is null && !staleAttempt))
                throw new InvalidOperationException(ack.Error ?? "Stale progress was accepted.");
        }

        var instant = DateTimeOffset.UnixEpoch.AddYears(55);
        if (_previousId != 0)
        {
            await Send(new() { Message = "late by id" }, _previousId);
            await Send(new() { Message = "late by attempt" }, staleAttempt: true);
            await Send(new() { Message = "fresh" });
            Environment.Exit(43);
        }
        _previousId = request.Id;
        await Send(new() { Message = "starting", StepId = "scope", StepPath = "Scope", StatusText = "Running" });
        if (scenario == "guarded-crash")
        {
            var prompt = OperatorInteractionRequest.ConfirmOnly("Check simulated alignment") with
            {
                Readout = new("Meter", "V") { Target = 1, LimitLow = 0.95, LimitHigh = 1.05, RequireInRange = true },
            };
            await Send(new()
            {
                Message = prompt.Message,
                AwaitingOperator = true,
                InteractionRequest = prompt,
                OperatorPromptMessage = prompt.Message,
                StatusText = "Awaiting operator",
            });
            await Send(new()
            {
                Message = "",
                AwaitingOperator = true,
                IsInteractionUpdate = true,
                OperatorPromptMessage = prompt.Message,
                KeyValue = "live voltage",
                InteractionRequest = prompt with { Readout = prompt.Readout! with { Value = 1 }, ReadoutSequence = 1 },
            });
            Environment.Exit(42);
        }
        if (scenario is "skipped" or "skipped-crash")
        {
            var skipped = new StoredSample
            {
                StepRunId = Guid.NewGuid(),
                StepPath = "Scope",
                Timestamp = instant,
                MetricKey = "12.4",
                MetricDisplayName = "Memory",
                Channel = "Erase",
                Value = double.NaN,
                RowVerdict = "Skipped",
                SkipReason = "Refurbished unit",
            };
            await Send(new() { Message = "Observation", Sample = MeasurementSampleEvent.FromStored(skipped) });
            if (scenario == "skipped-crash") Environment.Exit(42);
            await Send(new() { Message = "Completed", IsCompleted = true, Result = RunResult.Skipped });
            response.Payload = WorkerProtocol.SerializePayload(new WorkerRunResult
            {
                Summary = new()
                {
                    RunId = run.RunId!,
                    PlanName = "Skipped",
                    Result = RunResult.Skipped,
                    Verdict = "Skipped",
                    Selection = run.Admission!.Evidence,
                    StartedAt = instant,
                    CompletedAt = instant.AddMinutes(1),
                    Samples = [skipped],
                    Simulation = _snapshot.EffectiveNativeGpibSimulationDigest is { } digest
                        ? new("native-gpib", digest, _snapshot.EffectiveNativeGpibSimulationScenario) : null,
                },
            }, WorkerJsonContext.Default.WorkerRunResult);
            return response;
        }
        for (var i = 0; i < 600; i++)
        {
            await Send(new()
            {
                Message = "Reading",
                StepId = "scope",
                StepPath = "Scope",
                IterationIndex = i + 1,
                Sample = new("Voltage", i, i + 0.25, instant.AddSeconds(i), Unit: "V", StepPath: "Scope"),
            });
        }
        await Send(new() { Message = "Overload, no valid measurement", StepPath = "Scope" });
        await Send(new() { Message = "trigger", Event = new("trigger", 6000, "armed", 1, "Scope") });
        for (var capture = 0; capture < 6; capture++)
        {
            foreach (var batch in Enumerable.Range(0, traceLength).Chunk(128))
            {
                if (scenario == "mid-batch" && capture == 5 && batch[0] == 128)
                {
                    // EOF within the next RPC message, before a complete frame exists.
                    await output.WriteAsync(Encoding.ASCII.GetBytes("Content-Length: 4096\r\n\r\n{\"jsonrpc\":\"2.0\",\"method\":\"progress\","));
                    await output.FlushAsync();
                    Environment.Exit(42);
                }
                await Send(new()
                {
                    Message = "Trace",
                    StepId = "scope",
                    CaptureSamples = [.. batch.Select(index => new MeasurementSampleEvent("Power", index, -index, instant, Unit: "dBm")
                    {
                        IsCapture = true, SampleIndex = index, CaptureId = $"trace-{capture}",
                        CaptureCoordinate = 1000 + index, CaptureCoordinateUnit = "Hz", CaptureCoordinateBasis = "frequency",
                        CaptureIntervalStart = 999 + index, CaptureCoordinateEnd = 1001 + index, CaptureMaximum = -index + 1,
                        TimestampIsHostReceipt = true,
                    })],
                });
            }
        }
        if (scenario is "inconclusive" or "inconclusive-delivery")
        {
            response.Ok = scenario == "inconclusive";
            if (!response.Ok) response.Error = "fixture terminal delivery failed";
            response.Payload = WorkerProtocol.SerializePayload(new WorkerRunResult
            {
                Summary = new()
                {
                    RunId = run.RunId!,
                    PlanName = "Terminal",
                    Selection = run.Admission!.Evidence,
                    Result = RunResult.Unknown,
                    Verdict = "Inconclusive",
                    StartedAt = instant,
                    CompletedAt = instant.AddMinutes(1),
                    Samples = [new() { Channel = "inconclusive", MetricKey = "cal.test", RowVerdict = "Pass", Value = 42, Timestamp = instant }],
                },
            }, WorkerJsonContext.Default.WorkerRunResult);
            return response;
        }
        if (scenario == "hang") await Task.Delay(TimeSpan.FromSeconds(45));
        if (scenario is "terminal" or "delivery" or "mismatch")
            await Send(new() { Message = "Completed", IsCompleted = true, Result = RunResult.Passed });
        if (scenario is "delivery" or "mismatch")
        {
            response.Ok = false;
            response.Error = "fixture failed after terminal delivery";
            response.Payload = WorkerProtocol.SerializePayload(new WorkerRunResult
            {
                Summary = new()
                {
                    RunId = scenario == "mismatch" ? "other" : run.RunId!,
                    PlanName = "Terminal",
                    Result = RunResult.Passed,
                    Selection = run.Admission!.Evidence,
                    StartedAt = instant,
                    CompletedAt = instant.AddMinutes(1),
                    Samples = [new() { Channel = "authoritative", Value = 42, Timestamp = instant }],
                },
            }, WorkerJsonContext.Default.WorkerRunResult);
            return response;
        }
        await Console.Error.WriteLineAsync("fixture process fault");
        Environment.Exit(42);
        return response;
    }
}
