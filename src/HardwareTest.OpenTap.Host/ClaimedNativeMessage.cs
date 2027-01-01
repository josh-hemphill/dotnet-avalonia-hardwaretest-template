using HardwareTest.Core.Hardware;
using InstrumentComponents.Drivers;
using InstrumentComponents.Scpi;

namespace HardwareTest.OpenTap.Host;

internal sealed class ClaimingNativeConnector(IScpiConnector inner, Func<string, Action?>? trackStop = null) : IScpiConnector
{
    public IMessageIo Open(DriverOpenContext context)
    {
        if (context.Ownership != ConnectionOwnership.Owned) throw new ArgumentException("The native host requires owned sessions.");
        return ClaimedNativeMessage.Open(context.Candidate.Endpoint.Address, () => inner.Open(context), trackStop);
    }
}

/// <summary>Claim lifetime follows actual message resource release, including factory/proxy paths.</summary>
internal sealed class ClaimedNativeMessage(IMessageIo inner, HostBusOwnership.HostSessionClaim claim, Action? releaseStop) : IMessageIo
{
    private readonly object _sync = new();
    private Task? _close;
    internal static IMessageIo Open(string address, Func<IMessageIo> open, Func<string, Action?>? trackStop = null)
    {
        var claim = HostBusOwnership.BeginNativeOpen(address);
        var trace = InstrumentIoTrace.Begin(claim.OpenAddress, "open");
        try
        {
            var message = open(); claim.MarkLive();
            var claimed = new ClaimedNativeMessage(message, claim, trackStop?.Invoke(address));
            trace.Complete();
            return claimed;
        }
        catch (Exception error) { claim.MarkUnresolved(); trace.Fail(error); throw; }
    }
    public MessageCapabilities Capabilities => inner.Capabilities;
    public ITransactionLease? BeginTransaction(bool recovery = false) => inner.BeginTransaction(recovery);
    public void Write(string message) => Traced("write", message, () => inner.Write(message));
    public string Query(string message) => TracedQuery(message, () => inner.Query(message));
    public string QueryBounded(string message, int maxBytes) => TracedQuery(message, () => inner.QueryBounded(message, maxBytes));
    public byte[] QueryBytes(string message, int maxBytes)
    {
        var trace = InstrumentIoTrace.Begin(claim.OpenAddress, "query", message);
        try { var response = inner.QueryBytes(message, maxBytes); trace.Complete(response); return response; }
        catch (Exception error) { trace.Fail(error); throw; }
    }
    // Status polls are not traced: a wait can issue thousands and push the useful messages out of the file.
    public byte ReadStatusByte(TimeSpan remaining) => inner.ReadStatusByte(remaining);
    public void DeviceClear() => Traced("device clear", null, inner.DeviceClear);
    public void Recover() => Traced("recover", null, inner.Recover);

    private void Traced(string operation, string? message, Action exchange)
    {
        var trace = InstrumentIoTrace.Begin(claim.OpenAddress, operation, message);
        try { exchange(); trace.Complete(); }
        catch (Exception error) { trace.Fail(error); throw; }
    }

    private string TracedQuery(string message, Func<string> exchange)
    {
        var trace = InstrumentIoTrace.Begin(claim.OpenAddress, "query", message);
        try { var response = exchange(); trace.Complete(response); return response; }
        catch (Exception error) { trace.Fail(error); throw; }
    }
    public void Release(bool closeResource)
    { if (closeResource) { Dispose(); } else { inner.Release(false); claim.MarkUnresolved(); } }
    public void Dispose()
    {
        TaskCompletionSource? start = null; Task terminal;
        lock (_sync)
        {
            if (_close is null) { start = new(TaskCreationOptions.RunContinuationsAsynchronously); _close = start.Task; }
            else if (!_close.IsCompleted)
            {
                throw new InvalidOperationException("Native resource close is still active; no second close or blocking callback join was admitted.");
            }

            terminal = _close;
        }
        if (start is not null)
        {
            var trace = InstrumentIoTrace.Begin(claim.OpenAddress, "close");
            try { releaseStop?.Invoke(); inner.Dispose(); claim.ReleaseAfterSuccessfulClose(); trace.Complete(); _ = start.TrySetResult(); }
            catch (Exception error) { claim.MarkUnresolved(); trace.Fail(error); _ = start.TrySetException(error); }
        }
        terminal.GetAwaiter().GetResult();
    }
}
