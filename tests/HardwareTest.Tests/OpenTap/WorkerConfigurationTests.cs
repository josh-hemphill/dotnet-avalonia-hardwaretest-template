using System.IO.Pipes;
using System.Text.Json;
using HardwareTest.Core.Engine;
using HardwareTest.Core.Hardware;
using HardwareTest.Core.Settings;
using HardwareTest.OpenTap.Host;
using HardwareTest.OpenTap.Host.Worker;
using HardwareTest.Tests.Fixtures;
using StreamJsonRpc;
using Xunit;

namespace HardwareTest.Tests.OpenTap;

[Collection("OpenTapSerial")]
public sealed class WorkerConfigurationTests
{
    private static WorkerTransportComposition NoHardware => new(
        (_, _, _) => (new NoVisaFactory(), new NoVisaDiscovery()),
        (_, _, _) => throw new InvalidOperationException("No test may open hardware."));

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Worker_refuses_diagnostic_scope_substitution_or_omission_even_if_the_parent_is_bypassed(bool engineer)
    {
        using var root = new TempDataDirectory();
        await using var host = await RpcHarness.Create(_ => NoHardware, acknowledgeProgress: true);
        var settings = new AppSettings { DataDirectory = root.Path, IsEngineerDebugMode = engineer, UseMockVisa = true };
        Assert.True((await host.Send(WorkerProtocol.Init, new WorkerInitRequest { Settings = settings }, WorkerJsonContext.Default.WorkerInitRequest)).Ok);
        Assert.True((await host.Send(WorkerProtocol.LoadPlanShape,
            new WorkerFixtureRequest { FixtureFileName = PlanShapeFixtures.FlatLeavesName }, WorkerJsonContext.Default.WorkerFixtureRequest)).Ok);
        async Task<WorkerSnapshot> Snapshot()
        {
            return WorkerProtocol.ReadPayload(await host.Send(WorkerProtocol.GetSnapshot),
            WorkerJsonContext.Default.WorkerSnapshot)!;
        }

        var fresh = await Snapshot();
        var full = OpenTapRunAdmission.Capture(fresh.PlanLoadId!.Value, fresh.LoadedProgramArtifactIdentity, fresh.StepTree, false, null, true);
        var edited = await host.Send(WorkerProtocol.TrySetStepEnabled,
            new WorkerSetEnabledRequest { StepPath = fresh.StepTree[0].Path, Enabled = false }, WorkerJsonContext.Default.WorkerSetEnabledRequest);
        Assert.True(edited.Ok, edited.Error);
        var changed = await Snapshot();
        Assert.False(changed.StepTree[0].Enabled);
        var diagnostic = OpenTapRunAdmission.Capture(changed.PlanLoadId!.Value, changed.LoadedProgramArtifactIdentity, changed.StepTree, false, null, true);
        var attempt = 0;
        Task<WorkerEnvelope> Run(OpenTapRunAdmission? admission)
        {
            return host.SendEnvelope(new()
            {
                Method = WorkerProtocol.Run,
                RunAttempt = (++attempt).ToString(System.Globalization.CultureInfo.InvariantCulture),
                Payload = WorkerProtocol.SerializePayload(new WorkerRunRequest { Admission = admission }, WorkerJsonContext.Default.WorkerRunRequest),
            });
        }

        foreach (var request in new OpenTapRunAdmission?[]
        {
            null, full, diagnostic with { LoadId = Guid.NewGuid() },
            diagnostic with { Evidence = diagnostic.Evidence with { ExecutionScope = full.Evidence.ExecutionScope } },
            diagnostic with { Evidence = diagnostic.Evidence with { ChangedStepIds = "" } },
            diagnostic with { Evidence = diagnostic.Evidence with { EffectiveMaskSha256 = full.Evidence.EffectiveMaskSha256 } },
        })
        {
            var denied = await Run(request);
            Assert.False(denied.Ok);
            Assert.Null(denied.Payload);
            Assert.All((await Snapshot()).StepTree, step => Assert.Equal("Pending", step.StatusText));
        }
        var valid = await Run(diagnostic);
        if (!engineer)
        {
            Assert.False(valid.Ok);
            Assert.Contains("Engineer", valid.Error);
            Assert.Null(valid.Payload);
            return;
        }
        Assert.True(valid.Ok, valid.Error);
        var summary = WorkerProtocol.ReadPayload(valid, WorkerJsonContext.Default.WorkerRunResult)!.Summary;
        Assert.Equal(diagnostic.Evidence, summary.Selection);
        Assert.DoesNotContain(summary.Steps, step => step.StepId == fresh.StepTree[0].Id);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Worker_requires_engineer_mode_and_matching_diagnostic_list_for_selected_dispatch(bool engineer)
    {
        using var root = new TempDataDirectory();
        await using var host = await RpcHarness.Create(_ => NoHardware, acknowledgeProgress: true);
        var settings = new AppSettings { DataDirectory = root.Path, IsEngineerDebugMode = engineer, UseMockVisa = true };
        Assert.True((await host.Send(WorkerProtocol.Init, new WorkerInitRequest { Settings = settings }, WorkerJsonContext.Default.WorkerInitRequest)).Ok);
        Assert.True((await host.Send(WorkerProtocol.LoadPlanShape,
            new WorkerFixtureRequest { FixtureFileName = PlanShapeFixtures.FlatLeavesName }, WorkerJsonContext.Default.WorkerFixtureRequest)).Ok);
        var plan = WorkerProtocol.ReadPayload(await host.Send(WorkerProtocol.GetSnapshot), WorkerJsonContext.Default.WorkerSnapshot)!;
        var paths = plan.StepTree.Take(2).Select(step => step.Path).ToArray();
        var admission = OpenTapRunAdmission.CaptureDiagnostic(plan.PlanLoadId!.Value, plan.LoadedProgramArtifactIdentity, plan.StepTree, false, paths);
        var verified = await host.Send(WorkerProtocol.VerifyRunSelection, admission, WorkerJsonContext.Default.OpenTapRunAdmission);
        Assert.Equal(engineer, verified.Ok);
        var attempt = 0;
        Task<WorkerEnvelope> Run(WorkerRunSelectionRequest request)
        {
            return host.SendEnvelope(new()
            {
                Method = WorkerProtocol.RunSelection,
                RunAttempt = (++attempt).ToString(System.Globalization.CultureInfo.InvariantCulture),
                Payload = WorkerProtocol.SerializePayload(request, WorkerJsonContext.Default.WorkerRunSelectionRequest),
            });
        }

        foreach (var request in new WorkerRunSelectionRequest[]
        {
            new() { Admission = admission, StepPaths = [] },
            new() { Admission = admission, StepPaths = paths, StepPath = paths[0] },
            new() { Admission = admission, StepPaths = [paths[0]] },
            new() { Admission = admission, StepPaths = paths, IncludeCleanup = false },
            new() { StepPaths = paths },
            new() { StepPaths = paths, Admission = admission with { Evidence = admission.Evidence with { ExecutionScope = "full-suite" } } },
        })
        {
            Assert.False((await Run(request)).Ok);
        }

        var actual = await Run(new() { Admission = admission, StepPaths = paths });
        Assert.Equal(engineer, actual.Ok);
        if (!engineer) Assert.Contains("Engineer", actual.Error);
        else Assert.Equal(admission.Evidence, WorkerProtocol.ReadPayload(actual, WorkerJsonContext.Default.WorkerRunResult)!.Summary.Selection);
    }

    [Fact]
    public void Prepared_init_owns_all_settings_and_canonical_identity_covers_every_route_field()
    {
        var route = new NativeGpibEndpoint("GPIB249::1::INSTR", DriverId: "keysight.34401a", Channels: "1", Commissioning: "GpibScpiConfirmed");
        var original = new AppSettings
        {
            UseMockVisa = true,
            NativeGpibEndpoints = [route, new("GPIB249::2::INSTR")],
            OpenTapPluginDirectories = ["first"],
        };
        var prepared = WorkerStartupConfiguration.Prepare(original);
        original.UseMockVisa = false; original.OpenTapPluginDirectories[0] = "changed"; original.NativeGpibEndpoints.Clear();
        var copy = prepared.CopySettings(); Assert.True(copy.UseMockVisa); Assert.Equal("first", copy.OpenTapPluginDirectories[0]); Assert.Equal(2, copy.NativeGpibEndpoints.Count);
        copy.NativeGpibEndpoints.Reverse(); Assert.Equal(prepared.Identity, WorkerStartupConfiguration.Prepare(copy).Identity);
        var changes = new[]{route with{AppendLineFeed=true},route with{RequireTrailingLineFeed=true},route with{MaxMessageBytes=100},
            route with{DriverId="keysight.53132a"},route with{Channels="2"},route with{Outputs="none"},route with{Commissioning="GpibScpiRevision2Confirmed"},
            route with{IoTimeoutMilliseconds=5000},route with{IoTimeoutMilliseconds=30000},route with{SweepTimeoutMilliseconds=600000},route with{UngatedZeroSpanNormalModeConfirmed=false}};
        foreach (var changed in changes)
        {
            var settings = prepared.CopySettings(); settings.NativeGpibEndpoints[0] = changed;
            var updated = WorkerStartupConfiguration.Prepare(settings);
            Assert.NotEqual(prepared.Identity, updated.Identity);
            Assert.False(WorkerStartupConfiguration.SameRoutes(prepared.CopySettings(), updated.CopySettings()));
            Assert.Equal(changed, updated.CopySettings().NativeGpibEndpoints[0]);
        }
        Assert.Equal("first", prepared.CopySettings().OpenTapPluginDirectories[0]);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Commissioned_controller_freezes_both_modes_and_same_mode_remains_idempotent(bool mock)
    {
        var gate = new VisaSessionGate(); var controller = new VisaModeController(mock, gate, new RunControl(gate), buildInners: NoHardware.Managed);
        _ = new OpenTapHostCatalog(new() { UseMockVisa = mock, NativeGpibEndpoints = [new("GPIB249::3::INSTR")] }, Serilog.Log.Logger, controller, enablePhysicalExecution: true);
        Assert.True(controller.TryApply(mock, out _)); Assert.False(controller.TryApply(!mock, out var reason)); Assert.Equal(mock, controller.EffectiveUseMockVisa); Assert.Contains("Worker", reason);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("{}")]
    [InlineData("{\"protocolVersion\":1}")]
    [InlineData("{\"protocolVersion\":2}")]
    [InlineData("{\"protocolVersion\":2147483647}")]
    [InlineData("{\"protocolVersion\":3}")]
    [InlineData("{\"protocolVersion\":4}")]
    [InlineData("{\"protocolVersion\":5}")]
    [InlineData("{\"protocolVersion\":6}")]
    [InlineData("{\"protocolVersion\":7}")]
    [InlineData("{\"protocolVersion\":8}")]
    [InlineData("{\"protocolVersion\":9}")]
    [InlineData("{\"protocolVersion\":10}")]
    [InlineData("{\"protocolVersion\":11}")]
    [InlineData("{\"protocolVersion\":12}")]
    [InlineData("{\"protocolVersion\":13}")]
    [InlineData("{\"protocolVersion\":14}")]
    [InlineData("{\"protocolVersion\":16}")]
    public async Task Init_refuses_unversioned_or_mismatched_parents_before_composing_transports(string? payload)
    {
        var calls = 0;
        await using var host = await RpcHarness.Create(configuration => { _ = Interlocked.Increment(ref calls); return NoHardware; });
        var reply = await host.SendEnvelope(new()
        {
            Method = WorkerProtocol.Init,
            Payload = payload is null ? null : JsonSerializer.Deserialize(payload, WorkerJsonContext.Default.JsonElement)
        });
        Assert.False(reply.Ok);
        Assert.Null(reply.Payload);
        Assert.False((await host.Send(WorkerProtocol.LoadSample)).Ok);
        Assert.Equal(0, Volatile.Read(ref calls));
    }

    [Fact]
    public async Task Matched_worker_preserves_the_station_timeout_across_initialization_and_settings_updates()
    {
        using var root = new TempDataDirectory();
        var settings = new AppSettings
        {
            UseMockVisa = true,
            DataDirectory = root.Path,
            NativeGpibEndpoints = [new("GPIB249::4::INSTR", IoTimeoutMilliseconds: 30_000)],
        };
        using var worker = new OpenTapWorkerProcess();
        await worker.StartAsync(settings, CancellationToken.None);
        async Task<bool> Apply()
        {
            var reply = await worker.Request(WorkerProtocol.ApplySettings, settings, WorkerJsonContext.Default.AppSettings, CancellationToken.None);
            Assert.True(reply.Ok, reply.Error);
            return WorkerProtocol.ReadPayload(reply, WorkerJsonContext.Default.WorkerSettingsApplyResult)!.Applied;
        }

        Assert.True(await Apply());
        settings.NativeGpibEndpoints[0] = settings.NativeGpibEndpoints[0] with { IoTimeoutMilliseconds = null };
        Assert.False(await Apply());
    }

    [Fact]
    public async Task In_process_server_cannot_claim_an_isolated_watchdog()
    {
        await using var host = await RpcHarness.Create(_ => NoHardware);
        var reply = await host.Send(WorkerProtocol.Init, new WorkerInitRequest(), WorkerJsonContext.Default.WorkerInitRequest);
        Assert.True(reply.Ok, reply.Error);
        var snapshot = WorkerProtocol.ReadPayload(reply, WorkerJsonContext.Default.WorkerSnapshot)!;
        Assert.Null(snapshot.IsolatedWatchdogVersion);
        _ = Assert.Throws<InvalidOperationException>(() => OpenTapWorkerProcess.RequireIsolatedWatchdog(reply));
        foreach (var version in new[] { 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14, WorkerProtocol.SchemaVersion + 1 })
        {
            snapshot.IsolatedWatchdogVersion = version;
            reply.Payload = WorkerProtocol.SerializePayload(snapshot, WorkerJsonContext.Default.WorkerSnapshot);
            _ = Assert.Throws<InvalidOperationException>(() => OpenTapWorkerProcess.RequireIsolatedWatchdog(reply));
        }
        reply.Payload = null;
        _ = Assert.Throws<InvalidOperationException>(() => OpenTapWorkerProcess.RequireIsolatedWatchdog(reply));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Init_is_one_shot_even_while_pending_and_failure_is_terminal(bool fail)
    {
        using var temp = new TempDataDirectory(); using var entered = new ManualResetEventSlim(); using var release = new ManualResetEventSlim(); var calls = 0;
        await using var host = await RpcHarness.Create(settings =>
        {
            _ = Interlocked.Increment(ref calls); entered.Set();
            if (!release.Wait(TimeSpan.FromSeconds(10))) throw new TimeoutException("Test did not release Init.");
            if (fail) throw new InvalidOperationException("Deliberate composition failure.");
            return NoHardware;
        });
        var init = host.Send(WorkerProtocol.Init, new WorkerInitRequest { Settings = new() { UseMockVisa = true, DataDirectory = temp.Path } }, WorkerJsonContext.Default.WorkerInitRequest);
        Assert.True(await Task.Run(() => entered.Wait(TimeSpan.FromSeconds(5))));
        try
        {
            var repeated = await host.Send(WorkerProtocol.Init, new WorkerInitRequest(), WorkerJsonContext.Default.WorkerInitRequest); Assert.False(repeated.Ok);
            var pending = await host.Send(WorkerProtocol.LoadSample); Assert.False(pending.Ok); Assert.Equal(1, Volatile.Read(ref calls));
        }
        finally { release.Set(); }
        var first = await init; Assert.Equal(!fail, first.Ok);
        if (fail) { Assert.Contains("Deliberate", first.Error); Assert.False((await host.Send(WorkerProtocol.LoadSample)).Ok); }
        Assert.False((await host.Send(WorkerProtocol.Init, new WorkerInitRequest(), WorkerJsonContext.Default.WorkerInitRequest)).Ok); Assert.Equal(1, calls);
    }

    [Fact]
    public async Task Route_and_mode_updates_are_refused_until_a_new_worker_generation()
    {
        using var temp = new TempDataDirectory(); await using var host = await RpcHarness.Create(_ => NoHardware);
        var settings = new AppSettings { DataDirectory = temp.Path, UseMockVisa = true, NativeGpibEndpoints = [new("GPIB249::4::INSTR")] };
        Assert.True((await host.Send(WorkerProtocol.Init, new WorkerInitRequest { Settings = settings }, WorkerJsonContext.Default.WorkerInitRequest)).Ok);
        foreach (var incoming in new[]{new AppSettings{DataDirectory=temp.Path,UseMockVisa=false,NativeGpibEndpoints=settings.NativeGpibEndpoints},
            new AppSettings{DataDirectory=temp.Path,UseMockVisa=true},new AppSettings{DataDirectory=temp.Path,UseMockVisa=true,NativeGpibEndpoints=[settings.NativeGpibEndpoints[0] with{AppendLineFeed=true}]},
            new AppSettings{DataDirectory=temp.Path,UseMockVisa=true,NativeGpibEndpoints=[settings.NativeGpibEndpoints[0] with{IoTimeoutMilliseconds=5000}]}})
        {
            var envelope = await host.Send(WorkerProtocol.ApplySettings, incoming, WorkerJsonContext.Default.AppSettings); Assert.True(envelope.Ok, envelope.Error);
            var result = WorkerProtocol.ReadPayload(envelope, WorkerJsonContext.Default.WorkerSettingsApplyResult)!;
            Assert.False(result.Applied); Assert.True(result.EffectiveUseMockVisa); Assert.True(result.Snapshot!.EffectiveUseMockVisa); Assert.NotEmpty(result.Reason!);
        }
        var same = WorkerProtocol.ReadPayload(await host.Send(WorkerProtocol.ApplySettings, settings, WorkerJsonContext.Default.AppSettings), WorkerJsonContext.Default.WorkerSettingsApplyResult)!;
        Assert.True(same.Applied); Assert.True(same.EffectiveUseMockVisa);
    }

    [Fact]
    public async Task Empty_route_generation_rejects_native_addition_and_mode_switch_without_reload()
    {
        using var temp = new TempDataDirectory(); await using var host = await RpcHarness.Create(_ => NoHardware);
        var settings = new AppSettings { UseMockVisa = true, DataDirectory = temp.Path }; Assert.True((await host.Send(WorkerProtocol.Init, new WorkerInitRequest { Settings = settings }, WorkerJsonContext.Default.WorkerInitRequest)).Ok);
        settings.UseMockVisa = false; settings.NativeGpibEndpoints.Add(new("GPIB249::5::INSTR"));
        var refused = WorkerProtocol.ReadPayload(await host.Send(WorkerProtocol.ApplySettings, settings, WorkerJsonContext.Default.AppSettings), WorkerJsonContext.Default.WorkerSettingsApplyResult)!;
        Assert.False(refused.Applied); Assert.True(refused.EffectiveUseMockVisa);
        settings.NativeGpibEndpoints.Clear();
        refused = WorkerProtocol.ReadPayload(await host.Send(WorkerProtocol.ApplySettings, settings, WorkerJsonContext.Default.AppSettings), WorkerJsonContext.Default.WorkerSettingsApplyResult)!;
        Assert.False(refused.Applied); Assert.True(refused.EffectiveUseMockVisa);
        settings.UseMockVisa = true; var applied = WorkerProtocol.ReadPayload(await host.Send(WorkerProtocol.ApplySettings, settings, WorkerJsonContext.Default.AppSettings), WorkerJsonContext.Default.WorkerSettingsApplyResult)!;
        Assert.True(applied.Applied); Assert.True(applied.EffectiveUseMockVisa);
    }

    [Fact]
    public async Task Malformed_run_releases_admission_instead_of_poisoning_future_settings()
    {
        await using var host = await RpcHarness.Create(_ => NoHardware); var settings = new AppSettings { UseMockVisa = true };
        Assert.True((await host.Send(WorkerProtocol.Init, new WorkerInitRequest { Settings = settings }, WorkerJsonContext.Default.WorkerInitRequest)).Ok);
        var bad = await host.SendEnvelope(new() { Method = WorkerProtocol.Run, RunAttempt = "1", Payload = JsonSerializer.SerializeToElement(new[] { "bad" }) }); Assert.False(bad.Ok);
        var result = WorkerProtocol.ReadPayload(await host.Send(WorkerProtocol.ApplySettings, settings, WorkerJsonContext.Default.AppSettings), WorkerJsonContext.Default.WorkerSettingsApplyResult)!;
        Assert.True(result.Applied, result.Reason);
    }

    [Fact]
    public async Task Refused_mode_switch_does_not_compose_physical_provider_and_preserves_next_transaction()
    {
        var physicalCompositions = 0;
        await using var host = await RpcHarness.Create(configuration => new WorkerTransportComposition((mock, gate, report) =>
        {
            if (!mock) _ = Interlocked.Increment(ref physicalCompositions);
            return NoHardware.Managed(mock, gate, report);
        }, NoHardware.OpenNative));
        var settings = new AppSettings { UseMockVisa = true };
        Assert.True((await host.Send(WorkerProtocol.Init, new WorkerInitRequest { Settings = settings }, WorkerJsonContext.Default.WorkerInitRequest)).Ok);
        settings.UseMockVisa = false;
        var refused = await host.Send(WorkerProtocol.ApplySettings, settings, WorkerJsonContext.Default.AppSettings);
        Assert.True(refused.Ok, refused.Error);
        var result = WorkerProtocol.ReadPayload(refused, WorkerJsonContext.Default.WorkerSettingsApplyResult)!;
        Assert.False(result.Applied); Assert.True(result.EffectiveUseMockVisa);
        Assert.Contains("generation-bound", result.Reason);
        Assert.Equal(0, Volatile.Read(ref physicalCompositions));
        Assert.True((await host.Send(WorkerProtocol.Ping)).Ok);
        settings.UseMockVisa = true;
        var retried = WorkerProtocol.ReadPayload(await host.Send(WorkerProtocol.ApplySettings, settings, WorkerJsonContext.Default.AppSettings), WorkerJsonContext.Default.WorkerSettingsApplyResult)!;
        Assert.True(retried.Applied, retried.Reason); Assert.True(retried.EffectiveUseMockVisa);
    }

    [Theory]
    [InlineData(WorkerProtocol.Run)]
    [InlineData(WorkerProtocol.RunSelection)]
    public async Task Deadline_launch_failure_refuses_admission_without_stranding_the_next_run(string method)
    {
        var launches = 0;
        var dispatches = 0;
        Thread? deadline = null;
        var cancelled = false;
        await using var host = await RpcHarness.Create(_ => NoHardware, control =>
        {
            _ = Interlocked.Increment(ref dispatches);
            control.Abort();
            cancelled = control.IsCancellationRequested;
        }, acknowledgeProgress: true, launchDeadline: thread =>
        {
            if (Interlocked.Increment(ref launches) != 2) throw new OutOfMemoryException("Injected thread limit");
            deadline = thread;
            thread.UnsafeStart();
        });
        Assert.True((await host.Send(WorkerProtocol.Init, new WorkerInitRequest { Settings = new() { UseMockVisa = true } },
            WorkerJsonContext.Default.WorkerInitRequest)).Ok);
        Assert.True((await host.Send(WorkerProtocol.LoadSample)).Ok);
        var refused = await host.SendEnvelope(new() { Method = method, RunAttempt = "1" });
        Assert.False(refused.Ok);
        Assert.Contains("watchdog", refused.Error, StringComparison.Ordinal);
        Assert.Null(refused.Payload);
        Assert.Equal(0, Volatile.Read(ref dispatches));
        foreach (var command in new[] { WorkerProtocol.Abort, WorkerProtocol.GetRunAttemptState })
            Assert.False((await host.SendEnvelope(new() { Method = command, RunAttempt = "1" })).Ok);

        var next = await host.SendEnvelope(new()
        {
            Method = WorkerProtocol.Run,
            RunAttempt = "1",
            Payload = WorkerProtocol.SerializePayload(WorkerAdmissionFixture.FromSnapshot(await host.Send(WorkerProtocol.GetSnapshot)), WorkerJsonContext.Default.WorkerRunRequest)
        });
        Assert.True(next.Ok, next.Error);
        Assert.True(cancelled);
        Assert.Equal(HardwareTest.Core.Runs.RunResult.Cancelled,
            WorkerProtocol.ReadPayload(next, WorkerJsonContext.Default.WorkerRunResult)!.Summary!.Result);
        Assert.Equal(1, dispatches);
        Assert.Equal(2, launches);
        Assert.NotNull(deadline);
        Assert.True(deadline.Join(TimeSpan.FromSeconds(3)));
    }

    [Fact]
    public async Task Expired_parent_stop_does_not_prevent_in_process_terminal_drain()
    {
        using var release = new ManualResetEventSlim();
        var entered = new TaskCompletionSource<OpenTapRunControlState>(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var host = await RpcHarness.Create(_ => NoHardware, control =>
        {
            entered.SetResult(control);
            Assert.True(release.Wait(TimeSpan.FromSeconds(10)));
        }, acknowledgeProgress: true);
        Assert.True((await host.Send(WorkerProtocol.Init, new WorkerInitRequest { Settings = new() { UseMockVisa = true } },
            WorkerJsonContext.Default.WorkerInitRequest)).Ok);
        Assert.True((await host.Send(WorkerProtocol.LoadSample)).Ok);
        var second = System.Diagnostics.Stopwatch.Frequency;
        var now = System.Diagnostics.Stopwatch.GetTimestamp();
        var run = host.SendEnvelope(new()
        {
            Method = WorkerProtocol.Run,
            RunAttempt = "1",
            WatchdogTicks = TimeSpan.TicksPerSecond,
            WatchdogAdmission = now - (10 * second),
            Payload = WorkerProtocol.SerializePayload(WorkerAdmissionFixture.FromSnapshot(await host.Send(WorkerProtocol.GetSnapshot)), WorkerJsonContext.Default.WorkerRunRequest)
        });
        var control = await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        try
        {
            var stop = await host.SendEnvelope(new()
            {
                Method = WorkerProtocol.Abort,
                RunAttempt = "1",
                Payload = WorkerProtocol.SerializePayload(new WorkerAbortRequest { WatchdogArmedAt = now - (7 * second) },
                    WorkerJsonContext.Default.WorkerAbortRequest)
            });
            Assert.True(stop.Ok, stop.Error);
            Assert.True(control.IsCancellationRequested);
            Assert.False(await control.StopWatchdog!.Confirmation.WaitAsync(TimeSpan.FromSeconds(3)));
            Assert.Equal(TimeSpan.Zero, control.StopWatchdog.Remaining);
        }
        finally { release.Set(); }

        var result = await run.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(result.Ok, result.Error);
        Assert.Equal(HardwareTest.Core.Runs.RunResult.Cancelled,
            WorkerProtocol.ReadPayload(result, WorkerJsonContext.Default.WorkerRunResult)!.Summary!.Result);
        var terminal = await host.SendEnvelope(new() { Method = WorkerProtocol.GetRunAttemptState, RunAttempt = "1" });
        Assert.True(terminal.Ok, terminal.Error);
        Assert.True(WorkerProtocol.ReadPayload(terminal, WorkerJsonContext.Default.WorkerBoolResult)!.Ok);
        Assert.True((await host.Send(WorkerProtocol.LoadSample)).Ok);
    }

    [Fact]
    public async Task Actual_run_terminal_precedes_accepted_abort_callback_drain()
    {
        using var dispatchEntered = new ManualResetEventSlim();
        using var dispatchRelease = new ManualResetEventSlim();
        using var abortEntered = new ManualResetEventSlim();
        using var abortRelease = new ManualResetEventSlim();
        CancellationTokenRegistration callback = default;
        await using var host = await RpcHarness.Create(_ => NoHardware, control =>
        {
            callback = control.Token.Register(() =>
            {
                abortEntered.Set();
                if (!abortRelease.Wait(TimeSpan.FromSeconds(10))) throw new TimeoutException("Abort fixture was not released.");
            });
            dispatchEntered.Set();
            if (!dispatchRelease.Wait(TimeSpan.FromSeconds(10))) throw new TimeoutException("Dispatch fixture was not released.");
        }, acknowledgeProgress: true);
        var settings = new AppSettings { UseMockVisa = true };
        Assert.True((await host.Send(WorkerProtocol.Init, new WorkerInitRequest { Settings = settings }, WorkerJsonContext.Default.WorkerInitRequest)).Ok);
        Assert.True((await host.SendEnvelope(new() { Method = WorkerProtocol.LoadSample })).Ok);
        var run = host.SendEnvelope(new() { Method = WorkerProtocol.Run, RunAttempt = "1", Payload = WorkerProtocol.SerializePayload(WorkerAdmissionFixture.FromSnapshot(await host.Send(WorkerProtocol.GetSnapshot)), WorkerJsonContext.Default.WorkerRunRequest) });
        Assert.True(dispatchEntered.Wait(TimeSpan.FromSeconds(5)));
        var abort = host.SendEnvelope(new() { Method = WorkerProtocol.Abort, RunAttempt = "1" });
        try
        {
            Assert.True(abortEntered.Wait(TimeSpan.FromSeconds(5)));
            dispatchRelease.Set();
            var terminal = false;
            using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(8));
            while (!terminal)
            {
                var state = await host.SendEnvelope(new() { Method = WorkerProtocol.GetRunAttemptState, RunAttempt = "1" }).WaitAsync(budget.Token);
                terminal = state.Ok && WorkerProtocol.ReadPayload(state, WorkerJsonContext.Default.WorkerBoolResult)?.Ok == true;
                if (!terminal) await Task.Yield();
            }
            Assert.False(run.IsCompleted);
            Assert.False(abort.IsCompleted);
            Assert.False((await host.SendEnvelope(new() { Method = WorkerProtocol.EnumerateParameters })).Ok);
            Assert.False((await host.SendEnvelope(new() { Method = WorkerProtocol.Run, RunAttempt = "2" })).Ok);
        }
        finally { dispatchRelease.Set(); abortRelease.Set(); }
        _ = await abort.WaitAsync(TimeSpan.FromSeconds(5));
        var response = await run.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(response.Ok, response.Error);
        Assert.Equal(HardwareTest.Core.Runs.RunResult.Cancelled, WorkerProtocol.ReadPayload(response, WorkerJsonContext.Default.WorkerRunResult)!.Summary!.Result);
        callback.Dispose();
    }

    [Fact]
    public async Task Controls_and_busy_settings_bind_to_admission_before_context_and_refuse_old_attempts()
    {
        using var entered = new SemaphoreSlim(0); using var release = new SemaphoreSlim(0); OpenTapRunControlState? current = null;
        await using var host = await RpcHarness.Create(_ => NoHardware, control =>
        { Volatile.Write(ref current, control); _ = entered.Release(); if (!release.Wait(TimeSpan.FromSeconds(10))) throw new TimeoutException("Test did not release dispatch."); });
        var settings = new AppSettings { UseMockVisa = true }; Assert.True((await host.Send(WorkerProtocol.Init, new WorkerInitRequest { Settings = settings }, WorkerJsonContext.Default.WorkerInitRequest)).Ok);
        foreach (var attempt in new[] { "1", "2" })
        {
            var run = host.SendEnvelope(new() { Method = WorkerProtocol.Run, RunAttempt = attempt, Payload = JsonSerializer.SerializeToElement(new[] { "malformed after barrier" }) });
            Assert.True(await entered.WaitAsync(TimeSpan.FromSeconds(5)));
            try
            {
                if (attempt == "2")
                {
                    var stale = await host.SendEnvelope(new() { Method = WorkerProtocol.Abort, RunAttempt = "1" }); Assert.False(stale.Ok); Assert.False(current!.IsCancellationRequested);
                }
                var busy = WorkerProtocol.ReadPayload(await host.Send(WorkerProtocol.ApplySettings, settings, WorkerJsonContext.Default.AppSettings), WorkerJsonContext.Default.WorkerSettingsApplyResult)!;
                Assert.False(busy.Applied); Assert.True(busy.EffectiveUseMockVisa);
                Assert.True((await host.SendEnvelope(new() { Method = WorkerProtocol.Pause, RunAttempt = attempt })).Ok); Assert.True(current!.IsPaused);
                Assert.True((await host.SendEnvelope(new()
                {
                    Method = WorkerProtocol.Resume,
                    RunAttempt = attempt,
                    Payload = WorkerProtocol.SerializePayload(new WorkerResumeRequest { TransportOnly = true }, WorkerJsonContext.Default.WorkerResumeRequest)
                })).Ok); Assert.False(current.IsPaused);
                Assert.True((await host.SendEnvelope(new() { Method = WorkerProtocol.Abort, RunAttempt = attempt })).Ok); Assert.True(current.IsCancellationRequested);
            }
            finally { _ = release.Release(); }
            Assert.False((await run).Ok);
        }
        Assert.True(WorkerProtocol.ReadPayload(await host.Send(WorkerProtocol.ApplySettings, settings, WorkerJsonContext.Default.AppSettings), WorkerJsonContext.Default.WorkerSettingsApplyResult)!.Applied);
    }

    [Fact]
    public async Task Private_attempts_are_bounded_monotone_and_required_for_every_active_control()
    {
        using var entered = new ManualResetEventSlim(); using var release = new ManualResetEventSlim();
        var dispatches = 0;
        await using var host = await RpcHarness.Create(_ => NoHardware, _ =>
        {
            if (Interlocked.Increment(ref dispatches) != 1) throw new InvalidOperationException("Unexpected second dispatch.");
            entered.Set();
            Assert.True(release.Wait(TimeSpan.FromSeconds(10)));
        });
        Assert.True((await host.Send(WorkerProtocol.Init, new WorkerInitRequest(), WorkerJsonContext.Default.WorkerInitRequest)).Ok);

        async Task AssertRefused(string? attempt, string reason, long? watchdog = null, long? admitted = null)
        {
            foreach (var method in new[] { WorkerProtocol.Run, WorkerProtocol.RunSelection })
            {
                var refused = await host.SendEnvelope(new() { Method = method, RunAttempt = attempt, WatchdogTicks = watchdog, WatchdogAdmission = admitted });
                Assert.False(refused.Ok);
                Assert.Null(refused.Payload);
                Assert.Contains(reason, refused.Error, StringComparison.Ordinal);
            }
        }

        foreach (var invalid in new string?[] { null, "", "0", "01", "-1", "x", "18446744073709551616", "1 ", "١" })
            await AssertRefused(invalid, "fresh monotone");
        foreach (var ticks in new[] { -1L, 0L, WorkerProtocol.MaxWatchdogTicks + 1, long.MaxValue })
            await AssertRefused("2", "watchdog duration", ticks);
        foreach (var origin in new long?[] { null, 0, -1, long.MaxValue })
            await AssertRefused("2", "watchdog admission", TimeSpan.TicksPerSecond, origin);
        Assert.Equal(0, Volatile.Read(ref dispatches));
        var run = host.SendEnvelope(new() { Method = WorkerProtocol.Run, RunAttempt = "2", Payload = JsonSerializer.SerializeToElement(new[] { "malformed" }) });
        Assert.True(entered.Wait(TimeSpan.FromSeconds(5)));
        try
        {
            await AssertRefused("3", "already in progress");
            Assert.Equal(1, Volatile.Read(ref dispatches));
            var state = await host.SendEnvelope(new() { Method = WorkerProtocol.GetRunAttemptState, RunAttempt = "2" });
            Assert.True(state.Ok); Assert.False(WorkerProtocol.ReadPayload(state, WorkerJsonContext.Default.WorkerBoolResult)!.Ok);
            foreach (var method in new[] { WorkerProtocol.Abort, WorkerProtocol.Pause, WorkerProtocol.Resume, WorkerProtocol.GetRunAttemptState })
            {
                foreach (var invalid in new string?[] { null, "", "1", "3" })
                    Assert.False((await host.SendEnvelope(new() { Method = method, RunAttempt = invalid })).Ok);
            }
        }
        finally { release.Set(); }
        Assert.False((await run).Ok);
        Assert.True(WorkerProtocol.ReadPayload(await host.SendEnvelope(new() { Method = WorkerProtocol.GetRunAttemptState, RunAttempt = "2" }), WorkerJsonContext.Default.WorkerBoolResult)!.Ok);
        foreach (var retired in new[] { "1", "2" })
            await AssertRefused(retired, "fresh monotone");
        Assert.Equal(1, Volatile.Read(ref dispatches));
    }

    [Fact]
    public async Task Disconnect_before_first_progress_requests_stop_and_joins_actual_dispatch()
    {
        using var entered = new ManualResetEventSlim(); using var stopped = new ManualResetEventSlim(); using var release = new ManualResetEventSlim();
        await using var host = await RpcHarness.Create(_ => NoHardware, control =>
        {
            entered.Set();
            Assert.True(SpinWait.SpinUntil(() => control.IsCancellationRequested, TimeSpan.FromSeconds(5)));
            stopped.Set(); Assert.True(release.Wait(TimeSpan.FromSeconds(10)));
        });
        Assert.True((await host.Send(WorkerProtocol.Init, new WorkerInitRequest(), WorkerJsonContext.Default.WorkerInitRequest)).Ok);
        var run = host.SendEnvelope(new() { Method = WorkerProtocol.Run, RunAttempt = "1" });
        Assert.True(entered.Wait(TimeSpan.FromSeconds(5)));
        try
        {
            host.DisconnectPeer();
            Assert.True(stopped.Wait(TimeSpan.FromSeconds(5)));
            Assert.False(host.ServerCompletion.IsCompleted);
        }
        finally { release.Set(); }
        _ = await Record.ExceptionAsync(async () => await run);
        // A failed dispatch may surface as the preserved disconnect cleanup failure.
        _ = await Record.ExceptionAsync(async () => await host.ServerCompletion.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.True(host.ServerCompletion.IsCompleted);
    }

    [Fact]
    public async Task An_admitted_paused_run_keeps_its_generation_across_route_edits_and_late_snapshots_are_ignored()
    {
        using var root = new TempDataDirectory(); var settings = new AppSettings
        {
            UseMockVisa = true,
            DataDirectory = root.Path,
            CrashEnabled = false,
            NativeGpibEndpoints = [new("GPIB249::6::INSTR")]
        }; var bench = new BenchOperationCoordinator();
        using var client = new OpenTapWorkerClient(settings, bench: bench);
        var planPath = Path.Combine(root.Path, "generation-identity.TapPlan");
        PlanShapeFixtures.All.Single(fixture => fixture.FileName == PlanShapeFixtures.FlatLeavesName).Create().Save(planPath);
        await File.WriteAllTextAsync(Path.ChangeExtension(planPath, ".program.json"), "{}");
        await client.LoadPlanAsync(planPath);
        var originalIdentity = Assert.IsType<OpenTapProgramArtifactIdentity>(client.LoadedProgramArtifactIdentity);
        var process = (OpenTapWorkerProcess)typeof(OpenTapWorkerClient).GetField("_process", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.GetValue(client)!;
        var original = process.Generation; client.Pause(); var run = client.RunAsync(runId: "public-reusable-id");
        Assert.Equal(BenchOperation.Run, bench.Current); Assert.False(client.IsExecuting); Assert.False(run.IsCompleted);
        settings.NativeGpibEndpoints = [new("GPIB249::7::INSTR")];
        _ = await client.EnumerateParametersAsync(OpenTapParameterScope.Plan, null, true, OpenTapParameterListing.StationOverrides);
        Assert.Equal(original, process.Generation); Assert.NotNull(client.LoadedPlanPath); Assert.False(run.IsCompleted);
        client.ResumeTransport(); Assert.Equal(HardwareTest.Core.Runs.RunResult.Passed, (await run.WaitAsync(TimeSpan.FromSeconds(15))).Result);
        await client.LoadPlanShapeAsync(PlanShapeFixtures.FlatLeavesName); Assert.NotEqual(original, process.Generation);
        Assert.Null(client.LoadedProgramArtifactIdentity);
        var current = client.LoadedPlanName; client.ApplySnapshot(new() { LoadedPlanName = "stale generation" }, expectedGeneration: original); Assert.Equal(current, client.LoadedPlanName);
        client.ApplySnapshot(new() { LoadedProgramArtifactIdentity = originalIdentity }, expectedGeneration: original);
        Assert.Null(client.LoadedProgramArtifactIdentity);
        Assert.False(process.StopGeneration(original)); Assert.True(process.IsAlive);
        _ = await Assert.ThrowsAsync<OpenTapWorkerProcessException>(() => process.RequestGeneration(original, WorkerProtocol.Ping, CancellationToken.None));
        Assert.True(process.IsAlive);
    }

    [Fact]
    public async Task Concurrent_parameter_refreshes_and_station_preparation_share_the_worker_plan_lane()
    {
        using var root = new TempDataDirectory();
        using var client = new OpenTapWorkerClient(new() { UseMockVisa = true, DataDirectory = root.Path, CrashEnabled = false });
        await client.LoadPlanShapeAsync(PlanShapeFixtures.FlatLeavesName);

        var requests = new List<Task>();
        for (var index = 0; index < 12; index++)
        {
            requests.Add(client.EnumerateParametersAsync(OpenTapParameterScope.Plan, null, true,
                OpenTapParameterListing.StationOverrides));
            requests.Add(client.ApplyStationAndDutAsync(new(new Dictionary<string, string>()), new("station-plan-lane")));
        }

        await Task.WhenAll(requests).WaitAsync(TimeSpan.FromSeconds(15));
        var result = await client.RunAsync().WaitAsync(TimeSpan.FromSeconds(15));
        Assert.Equal(HardwareTest.Core.Runs.RunResult.Passed, result.Result);
    }

    [Fact]
    public async Task Ready_generation_readonly_queries_do_not_emit_plan_change_events()
    {
        using var root = new TempDataDirectory(); using var client = new OpenTapWorkerClient(new() { UseMockVisa = true, DataDirectory = root.Path, CrashEnabled = false });
        await client.LoadPlanShapeAsync(PlanShapeFixtures.FlatLeavesName); var notifications = 0;
        client.PropertyChanged += (unusedSender, change) => { if (change.PropertyName == nameof(client.LoadedPlanName)) _ = Interlocked.Increment(ref notifications); };
        _ = await client.EnumerateParametersAsync(OpenTapParameterScope.Plan, null, true, OpenTapParameterListing.StationOverrides);
        _ = client.ListPluginDirectories(); Assert.Equal(0, Volatile.Read(ref notifications));
    }

    private sealed class NoVisaFactory : IVisaSessionFactory
    { public Task<IVisaSession> OpenAsync(string resourceName, CancellationToken cancellationToken = default) => throw new InvalidOperationException("No hardware in configuration tests."); }
    private sealed class NoVisaDiscovery : IVisaResourceDiscovery
    { public Task<IReadOnlyList<VisaResourceInfo>> FindAsync(CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyList<VisaResourceInfo>>([]); }

    private sealed class RpcHarness : IAsyncDisposable
    {
        private readonly NamedPipeServerStream _server;
        private readonly NamedPipeClientStream _client;
        private readonly JsonRpc _rpc;
        private long _next;
        private RpcHarness(NamedPipeServerStream server, NamedPipeClientStream client, JsonRpc rpc, Task completion)
        { _server = server; _client = client; _rpc = rpc; ServerCompletion = completion; }
        internal static async Task<RpcHarness> Create(Func<AppSettings, WorkerTransportComposition> compose, Action<OpenTapRunControlState>? beforeRun = null, bool acknowledgeProgress = false,
            Action<Thread>? launchDeadline = null)
        {
            var name = "helper-config-" + Guid.NewGuid().ToString("N"); var server = new NamedPipeServerStream(name, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
            var client = new NamedPipeClientStream(".", name, PipeDirection.InOut, PipeOptions.Asynchronous);
            var accepted = server.WaitForConnectionAsync(); await client.ConnectAsync(5000); await accepted;
            var completion = OpenTapWorkerServer.RunAsync(server, server, CancellationToken.None, compose, beforeRun, launchDeadline);
            var rpc = new JsonRpc(new HeaderDelimitedMessageHandler(client, client, WorkerProtocol.CreateFormatter()));
            if (acknowledgeProgress) rpc.AddLocalRpcTarget(new PositiveProgressAck());
            rpc.StartListening();
            return new(server, client, rpc, completion);
        }
        private sealed class PositiveProgressAck
        {
            [JsonRpcMethod("progress")]
            public WorkerEnvelope Progress(WorkerEnvelope request) => new() { Id = request.Id, Method = WorkerProtocol.Progress, Ok = true };
        }
        internal Task<WorkerEnvelope> Send(string method) => SendEnvelope(new() { Method = method });
        internal Task<WorkerEnvelope> Send<T>(string method, T value, System.Text.Json.Serialization.Metadata.JsonTypeInfo<T> type)
            => SendEnvelope(new() { Method = method, Payload = WorkerProtocol.SerializePayload(value, type) });
        internal Task<WorkerEnvelope> SendEnvelope(WorkerEnvelope envelope)
        { envelope.Id = Interlocked.Increment(ref _next); return _rpc.InvokeWithCancellationAsync<WorkerEnvelope>("invoke", [envelope], CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(15)); }
        internal Task ServerCompletion { get; }
        internal void DisconnectPeer() { _rpc.Dispose(); _client.Dispose(); }
        public async ValueTask DisposeAsync()
        {
            _rpc.Dispose(); _client.Dispose(); _server.Dispose();
            try { await ServerCompletion.WaitAsync(TimeSpan.FromSeconds(5)); } catch (Exception error) when (error is IOException or ObjectDisposedException or OperationCanceledException or InvalidOperationException or AggregateException) { }
        }
    }
}
