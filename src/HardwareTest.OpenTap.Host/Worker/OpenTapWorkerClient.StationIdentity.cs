using HardwareTest.Core.Hardware;
using HardwareTest.Core.Runs;

namespace HardwareTest.OpenTap.Host.Worker;

public sealed partial class OpenTapWorkerClient : IOpenTapStationIdentity
{
    // The query runs in its own Worker, which can hold the physical enable. Stop must reach
    // that Worker because this client has no run of its own to stop.
    private Action? _stopIdentity;

    /// Lets a test press Stop after the reply, while the private Worker shuts down.
    internal Action? IdentityWorkerRetiring { get; set; }

    public void StopStationIdentity() => Volatile.Read(ref _stopIdentity)?.Invoke();

    public async Task QueryStationIdentityAsync(StationIdentityTarget target, DutIdentity dut,
        Func<StationIdentityReply, CancellationToken, Task> publish, CancellationToken cancellationToken)
    {
        if (_bench is null) throw new InvalidOperationException("Identity queries require exclusive bench ownership.");
        if (!_bench.TryEnter(BenchOperation.IdQuery, out var lease, out var busy)) throw new InvalidOperationException(busy);
        using var ownership = lease;
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _shutdownToken);
        var token = stop.Token;
        token.ThrowIfCancellationRequested();
        void Cancel()
        {
            try { stop.Cancel(); }
            catch (ObjectDisposedException) { /* The query ended first. */ }
        }
        var failures = Volatile.Read(ref PhysicalState.Failures);
        Volatile.Write(ref _stopIdentity, Cancel);
        try { await QueryIdentityInOwnWorkerAsync(target, dut, publish, Cancel, token).ConfigureAwait(false); }
        catch (Exception error) when (Volatile.Read(ref PhysicalState.Failures) != failures)
        {
            // Whoever asked or pressed Stop has to know that the instrument may still be driven.
            throw new InvalidOperationException((error is OperationCanceledException ? "The query was stopped." : error.Message)
                + Environment.NewLine + "The station did not confirm its safe state. Physical runs stay unavailable until its recovery is confirmed.", error);
        }
        finally { Volatile.Write(ref _stopIdentity, null); }
    }

    private async Task QueryIdentityInOwnWorkerAsync(StationIdentityTarget target, DutIdentity dut,
        Func<StationIdentityReply, CancellationToken, Task> publish, Action cancel, CancellationToken token)
    {
        var settings = WorkerStartupConfiguration.CloneSettings(_settings);
        // This loads the plan, so keep it off the caller's UI thread. Loading it in the Worker
        // below checks the transcript itself, which can be large.
        var startup = await Task.Run(() =>
        {
            target.RequireCurrent(settings);
            return WorkerStartupConfiguration.PrepareForPlan(settings, TestMachinePolicy, target.PlanPath, verifyFile: false);
        }, token).ConfigureAwait(false);
        void RequireCurrent(bool verifyFile)
        {
            token.ThrowIfCancellationRequested();
            if (WorkerStartupConfiguration.PrepareForPlan(_settings, TestMachinePolicy, target.PlanPath, verifyFile).Identity != startup.Identity)
                throw new InvalidOperationException(StationIdentityTarget.Changed);
            target.RequireCurrent(_settings);
        }

        // A commissioning attempt must never replace the Run page's loaded plan, selection or DUT.
        // The parent holds the bench through retirement. The private Worker uses the ordinary
        // run admission, physical readiness, stop watchdog and terminal feedback paths.
        StationIdentityReply reply;
        using (var worker = new OpenTapWorkerClient(settings, _logger, _safety, crashWriter: _crashWriter,
            buildInfo: _buildInfo, killTimeout: _killTimeout, executablePath: _process.ExecutablePath, clock: _clock)
        { TestMachinePolicy = TestMachinePolicy, PhysicalState = PhysicalState })
        {
            Volatile.Write(ref _stopIdentity, () =>
            {
                try
                {
                    // Until the Worker executes, no instrument is open and cancelling withdraws the
                    // station's enable. If the enable was granted already, physical runs then stay
                    // unavailable until recovery is confirmed, as they do when a run stops there.
                    if (worker.IsExecuting) worker.Abort(safetyStop: true);
                }
                catch (ObjectDisposedException) { /* The query ended first. */ }
                cancel();
            });
            try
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
                // The Worker reads and checks the transcript itself before it opens anything.
                RequireCurrent(verifyFile: false);
                var id = Guid.NewGuid().ToString("N");
                var summary = await worker.RunCoreAsync(WorkerProtocol.QueryStationIdentity,
                    new WorkerRunRequest { RunId = id, Admission = admission, IdentityTarget = target, TraceInstrumentIo = false },
                    WorkerJsonContext.Default.WorkerRunRequest, null, token, id).ConfigureAwait(false);
                token.ThrowIfCancellationRequested();
                if (summary.RunId != id || summary.Result != RunResult.Passed || summary.StationIdentity is not { } result
                    || result.Target != target || string.IsNullOrWhiteSpace(result.Identity))
                {
                    throw new InvalidOperationException(summary.ErrorMessage ?? "Worker did not confirm this instrument identity.");
                }
                reply = result;
            }
            catch (InvalidOperationException error) when (token.IsCancellationRequested)
            {
                // The stopped Worker reports its interrupted I/O as a failed run.
                throw new OperationCanceledException(error.Message, error, token);
            }
            finally
            {
                // The instrument is closed now. Stop can still refuse the result.
                Volatile.Write(ref _stopIdentity, cancel);
                IdentityWorkerRetiring?.Invoke();
            }
        }

        // Checking the files again takes time, so Stop has to work until the reply is recorded.
        RequireCurrent(verifyFile: true);
        await publish(reply, token).ConfigureAwait(false);
    }
}
