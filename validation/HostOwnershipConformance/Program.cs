using System.Diagnostics;
using HardwareTest.Core.Engine;
using HardwareTest.Core.Hardware;

// Each scenario owns a process: unresolved claims must never be reset by a test
// backdoor that could also release a real application's unknown resource owner.
string[] scenarios = ["managed-first", "pending-open", "uncertain-open", "failed-close", "active-close", "aliases", "unknown-address", "optional-interfaces", "serial-tombstone"];
if (args is ["--scenario", var scenario] && scenarios.Contains(scenario, StringComparer.Ordinal))
{
    await Scenarios.Run(scenario); Console.WriteLine($"PASS host ownership {scenario}; synthetic providers only, no hardware");
}
else if (args.Length == 0)
{
    foreach (var scenarioName in scenarios)
    {
        var start = new ProcessStartInfo(Environment.ProcessPath ?? throw new InvalidOperationException("No executable path")) { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true };
        start.ArgumentList.Add("--scenario"); start.ArgumentList.Add(scenarioName);
        using var child = Process.Start(start) ?? throw new InvalidOperationException("Could not start isolated scenario");
        var stdout = child.StandardOutput.ReadToEndAsync(); var stderr = child.StandardError.ReadToEndAsync();
        try { await child.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(30)); }
        catch { child.Kill(entireProcessTree: true); await child.WaitForExitAsync(); throw; }
        Console.Write(await stdout); Console.Error.Write(await stderr);
        if (child.ExitCode != 0) throw new InvalidOperationException($"Ownership scenario {scenarioName} failed with {child.ExitCode}");
    }
}
else
{
    throw new ArgumentException("Supply no arguments or one known --scenario value.");
}

internal static class Scenarios
{
    private static ISerialBoundaryAudit Audit() => new MemoryAudit();
    private sealed class MemoryAudit : ISerialBoundaryAudit
    { public void Record(SerialPeerBoundaryConfirmation confirmation) { if (confirmation.ConfirmationId == Guid.Empty) throw new InvalidOperationException("Missing assertion identity"); } }
    private const uint Board = 81;
    private const string Address = "GPIB81::7::INSTR";
    private static void Check(bool value) { if (!value) throw new InvalidOperationException("Ownership assertion failed"); }
    private static void Refused(Action action)
    { try { action(); } catch (InvalidOperationException) { return; } throw new InvalidOperationException("Expected ownership refusal"); }
    private static async Task RefusedAsync(Func<Task> action)
    { try { await action(); } catch (InvalidOperationException) { return; } throw new InvalidOperationException("Expected ownership refusal"); }
    private static VisaModeController Controller(Factory factory)
    {
        var gate = new VisaSessionGate();
        return new(true, gate, new RunControl(gate), buildInners: (_, _, _) => (factory, new Discovery()));
    }
    public static async Task Run(string scenario)
    {
        switch (scenario)
        {
            case "managed-first":
                {
                    var factory = new Factory(); var controller = Controller(factory);
                    IVisaSessionFactory directFactory = controller; IVisaBroker broker = controller;
                    var first = await directFactory.OpenAsync(Address);
                    Refused(() => HostBusOwnership.DeclareNativeBoards([Board]));
                    await RefusedAsync(() => broker.OpenAsync("gpib081::07::instr")); Check(factory.Opens == 1);
                    var other = Controller(new Factory()); await RefusedAsync(() => other.OpenAsync(Address));
                    Check(!controller.TryApply(false, out _)); await first.DisposeAsync();
                    Refused(() => HostBusOwnership.RegisterAlias("TOO_LATE", "TCPIP0::device.example::mixedCase::INSTR"));
                    HostBusOwnership.DeclareNativeBoards([Board]); await RefusedAsync(() => broker.OpenAsync(Address));
                    await using var independent = await broker.OpenAsync("GPIB82::7::INSTR"); Check(factory.Opens == 2);
                    break;
                }
            case "pending-open":
                {
                    var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                    var release = new TaskCompletionSource<IVisaSession>(TaskCreationOptions.RunContinuationsAsynchronously);
                    var factory = new Factory { OpenAction = (_, _) => { _ = entered.TrySetResult(); return release.Task; } }; var controller = Controller(factory);
                    var opening = controller.OpenAsync(Address); await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
                    Refused(() => HostBusOwnership.DeclareNativeBoards([Board])); Check(!controller.TryApply(false, out _));
                    release.SetResult(new Session()); var session = await opening;
                    Refused(() => HostBusOwnership.DeclareNativeBoards([Board])); await session.DisposeAsync();
                    HostBusOwnership.DeclareNativeBoards([Board]); Check(!controller.HasOpenSessions);
                    break;
                }
            case "uncertain-open":
                {
                    var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                    var factory = new Factory { OpenAction = async (address, stop) => { _ = entered.TrySetResult(); await Task.Delay(Timeout.InfiniteTimeSpan, stop); throw new InvalidOperationException("Unreachable"); } }; var controller = Controller(factory);
                    using var stop = new CancellationTokenSource(); var opening = controller.OpenAsync(Address, stop.Token);
                    await entered.Task.WaitAsync(TimeSpan.FromSeconds(5)); stop.Cancel();
                    try { _ = await opening; throw new InvalidOperationException("Expected stopped open"); } catch (OperationCanceledException) { }
                    Refused(() => HostBusOwnership.DeclareNativeBoards([Board])); await RefusedAsync(() => controller.OpenAsync(Address));
                    Check(factory.Opens == 1 && controller.HasOpenSessions && !controller.TryApply(false, out _));
                    HostBusOwnership.DeclareNativeBoards([Board + 1]); // Known independent board may progress.
                    break;
                }
            case "failed-close":
                {
                    var actual = new Session { FailClose = true }; var factory = new Factory { OpenAction = (_, _) => Task.FromResult<IVisaSession>(actual) }; var controller = Controller(factory);
                    var tracked = await controller.OpenAsync(Address);
                    for (int i = 0; i < 2; i++)
                    { try { await tracked.DisposeAsync(); throw new InvalidOperationException("Expected actual close failure"); } catch (IOException) { } }
                    Check(actual.Closes == 1 && controller.HasOpenSessions && !controller.TryApply(false, out _));
                    Refused(() => HostBusOwnership.DeclareNativeBoards([Board])); await RefusedAsync(() => controller.OpenAsync(Address));
                    break;
                }
            case "active-close":
                {
                    var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously); IVisaSession? tracked = null;
                    var actual = new Session { CloseAction = async () => { await RefusedAsync(() => tracked!.DisposeAsync().AsTask()); await release.Task; } };
                    var controller = Controller(new Factory { OpenAction = (_, _) => Task.FromResult<IVisaSession>(actual) }); tracked = await controller.OpenAsync(Address);
                    var primary = tracked.DisposeAsync().AsTask(); Check(!primary.IsCompleted);
                    await RefusedAsync(() => tracked.DisposeAsync().AsTask()); Refused(() => HostBusOwnership.DeclareNativeBoards([Board]));
                    release.SetResult(); await primary.WaitAsync(TimeSpan.FromSeconds(5)); await tracked.DisposeAsync();
                    Check(actual.Closes == 1 && !controller.HasOpenSessions); HostBusOwnership.DeclareNativeBoards([Board]);
                    break;
                }
            case "aliases":
                {
                    try { HostBusOwnership.RegisterAlias(Address, "GPIB82::7::INSTR"); throw new Exception("Canonical alias shadow accepted"); }
                    catch (ArgumentException) { }
                    HostBusOwnership.RegisterAlias("MY_SCOPE", Address);
                    HostBusOwnership.RegisterAlias("MY_USB", "USB0::Vendor::MixedCaseSerial::INSTR");
                    var factory = new Factory { OpenAction = (actualAddress, _) => { Check(actualAddress is Address or "USB0::Vendor::MixedCaseSerial::INSTR"); return Task.FromResult<IVisaSession>(new Session()); } }; var controller = Controller(factory);
                    var session = await controller.OpenAsync("my_scope");
                    Refused(() => HostBusOwnership.DeclareNativeBoards([Board])); await RefusedAsync(() => controller.OpenAsync("GpIb0081::007::INSTR"));
                    Check(HostBusOwnership.CanonicalEndpoint("MY_SCOPE") == Address && factory.Opens == 1);
                    await session.DisposeAsync(); HostBusOwnership.DeclareNativeBoards([Board]);
                    await RefusedAsync(() => controller.OpenAsync("MY_SCOPE")); Check(factory.Opens == 1);
                    await using var usb = await controller.OpenAsync("MY_USB"); Check(factory.Opens == 2);
                    break;
                }
            case "unknown-address":
                {
                    var factory = new Factory(); var broker = HostBusOwnership.Guard(factory);
                    var session = await broker.OpenAsync("UNCLASSIFIED_SUPPLY"); Refused(() => HostBusOwnership.DeclareNativeBoards([Board]));
                    await session.DisposeAsync(); HostBusOwnership.DeclareNativeBoards([Board]);
                    await RefusedAsync(() => broker.OpenAsync("ANOTHER_ALIAS")); Check(factory.Opens == 1);
                    await using var independent = await broker.OpenAsync("TCPIP0::example.invalid::INSTR"); Check(factory.Opens == 2);
                    break;
                }
            case "optional-interfaces":
                {
                    for (int kind = 0; kind < 4; kind++)
                    {
                        Session actual = kind switch { 1 => new Scoped(), 2 => new Bounded(), 3 => new Full(), _ => new Session() };
                        var factory = new Factory { OpenAction = (_, _) => Task.FromResult<IVisaSession>(actual) };
                        await using var tracked = await Controller(factory).OpenAsync($"MOCK::{kind}");
                        Check((tracked is IVisaOperationScope) == (actual is IVisaOperationScope));
                        Check((tracked is IBoundedVisaQuery) == (actual is IBoundedVisaQuery));
                        if (tracked is IBoundedVisaQuery bounded) Check(bounded.SupportsBoundedQuery && await bounded.QueryBoundedAsync("Q?", 3, default) == "ok");
                        if (tracked is IVisaOperationScope scoped) using (scoped.BeginOperation(default)) Check(actual.Scopes == 1);
                        await tracked.ConfigureTimeoutAsync(1234); Check(actual.IoTimeoutMilliseconds == 1234);
                    }
                    break;
                }
            case "serial-tombstone":
                {
                    var claim = SerialEndpointOwnership.Acquire("COM123"); Refused(() => SerialEndpointOwnership.Acquire("com123"));
                    claim.MarkUncertain(); Refused(() => SerialEndpointOwnership.ConfirmPeerBoundary("COM123", claim.Generation, true, Audit()));
                    claim.RecordCloseTerminal(true); Refused(() => SerialEndpointOwnership.Acquire("COM123"));
                    Refused(() => SerialEndpointOwnership.ConfirmPeerBoundary("COM123", Guid.NewGuid(), true, Audit()));
                    _ = SerialEndpointOwnership.ConfirmPeerBoundary("COM123", claim.Generation, true, Audit());
                    var replacement = SerialEndpointOwnership.Acquire("COM123"); replacement.RecordCloseTerminal(true);
                    break;
                }
        }
    }
    private sealed class Discovery : IVisaResourceDiscovery
    { public Task<IReadOnlyList<VisaResourceInfo>> FindAsync(CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyList<VisaResourceInfo>>([]); }
    private sealed class Factory : IVisaSessionFactory, IVisaBroker
    {
        internal int Opens;
        internal Func<string, CancellationToken, Task<IVisaSession>> OpenAction = (_, _) => Task.FromResult<IVisaSession>(new Session());
        public Task<IVisaSession> OpenAsync(string resourceName, CancellationToken cancellationToken = default)
        { Opens++; return OpenAction(resourceName, cancellationToken); }
    }
    private class Session : IVisaSession
    {
        internal int Closes, Scopes; internal bool FailClose; internal Func<Task>? CloseAction;
        public string ResourceName => "synthetic-owned-session";
        public int IoTimeoutMilliseconds { get; set; } = 1000;
        public Task WriteAsync(string command, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task<string> QueryAsync(string command, CancellationToken cancellationToken = default) => Task.FromResult("ok");
        public ValueTask DisposeAsync()
        { Closes++; if (FailClose) throw new IOException("Synthetic actual close failed"); return CloseAction is null ? ValueTask.CompletedTask : new(CloseAction()); }
    }
    private sealed class Scoped : Session, IVisaOperationScope
    { public IDisposable? BeginOperation(CancellationToken cancellationToken) { Scopes++; return null; } }
    private sealed class Bounded : Session, IBoundedVisaQuery
    { public bool SupportsBoundedQuery => true; public Task<string> QueryBoundedAsync(string command, int maxBytes, CancellationToken stop) => Task.FromResult("ok"); }
    private sealed class Full : Session, IVisaOperationScope, IBoundedVisaQuery
    {
        public bool SupportsBoundedQuery => true;
        public IDisposable? BeginOperation(CancellationToken cancellationToken) { Scopes++; return null; }
        public Task<string> QueryBoundedAsync(string command, int maxBytes, CancellationToken stop) => Task.FromResult("ok");
    }
}
