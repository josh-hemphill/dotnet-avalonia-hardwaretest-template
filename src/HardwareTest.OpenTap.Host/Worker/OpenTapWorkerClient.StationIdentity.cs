using HardwareTest.Core.Hardware;
using HardwareTest.Core.Runs;

namespace HardwareTest.OpenTap.Host.Worker;

public sealed partial class OpenTapWorkerClient : IOpenTapStationIdentity
{
    public async Task QueryStationIdentityAsync(StationIdentityTarget target, DutIdentity dut,
        Func<StationIdentityReply, Task> publish, CancellationToken cancellationToken)
    {
        if (_bench is null) throw new InvalidOperationException("Identity queries require exclusive bench ownership.");
        if (!_bench.TryEnter(BenchOperation.IdQuery, out var lease, out var busy)) throw new InvalidOperationException(busy);
        using var ownership = lease;
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _shutdownToken);
        var token = stop.Token;
        token.ThrowIfCancellationRequested();
        var settings = WorkerStartupConfiguration.CloneSettings(_settings);
        target.RequireCurrent(settings);
        var startup = WorkerStartupConfiguration.PrepareForPlan(settings, TestMachinePolicy, target.PlanPath, verifyFile: true);
        void RequireCurrent()
        {
            token.ThrowIfCancellationRequested();
            target.RequireCurrent(_settings);
            if (WorkerStartupConfiguration.PrepareForPlan(_settings, TestMachinePolicy, target.PlanPath, verifyFile: true).Identity != startup.Identity)
                throw new InvalidOperationException(StationIdentityTarget.Changed);
        }

        // A commissioning attempt must never replace the Run page's loaded plan, selection or DUT.
        // The parent holds the bench through retirement. The private Worker uses the ordinary
        // run admission, physical readiness, stop watchdog and terminal feedback paths.
        StationIdentityReply reply;
        using (var worker = new OpenTapWorkerClient(settings, _logger, _safety, crashWriter: _crashWriter,
            buildInfo: _buildInfo, killTimeout: _killTimeout, executablePath: _process.ExecutablePath, clock: _clock)
        { TestMachinePolicy = TestMachinePolicy, PhysicalState = PhysicalState })
        {
            await worker.LoadPlanAsync(target.PlanPath, token).ConfigureAwait(false);
            if (worker.LoadedProgramArtifactIdentity != target.Artifacts || worker.LoadedPlanPath != target.PlanPath)
                throw new InvalidOperationException(StationIdentityTarget.Changed);
            var addresses = new Dictionary<string, string>(StationDeviceContext.SavedSlotAddresses(
                target.PlanId, settings.PlanSlotOverrides), StringComparer.OrdinalIgnoreCase)
            {
                [target.SlotName] = target.Route.Address,
            };
            await worker.ApplyStationAndDutAsync(new StationProfile(addresses), dut, token).ConfigureAwait(false);
            var admission = await worker.PrepareRunAsync(null, true, token).ConfigureAwait(false);
            RequireCurrent();
            var id = Guid.NewGuid().ToString("N");
            var summary = await worker.RunCoreAsync(WorkerProtocol.QueryStationIdentity,
                new WorkerRunRequest { RunId = id, Admission = admission, IdentityTarget = target },
                WorkerJsonContext.Default.WorkerRunRequest, null, token, id).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            if (summary.RunId != id || summary.Result != RunResult.Passed || summary.StationIdentity is not { } result
                || result.Target != target || string.IsNullOrWhiteSpace(result.Identity))
            {
                throw new InvalidOperationException(summary.ErrorMessage ?? "Worker did not confirm this instrument identity.");
            }
            reply = result;
        }

        RequireCurrent();
        await publish(reply).ConfigureAwait(false);
    }
}
