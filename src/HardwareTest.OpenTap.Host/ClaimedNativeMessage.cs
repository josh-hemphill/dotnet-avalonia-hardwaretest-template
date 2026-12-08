using HardwareTest.Core.Hardware;
using InstrumentComponents.Drivers;
using InstrumentComponents.Scpi;

namespace HardwareTest.OpenTap.Host;

internal sealed class ClaimingNativeConnector(IScpiConnector inner) : IScpiConnector
{
    public IMessageIo Open(DriverOpenContext context)
    {
        if (context.Ownership != ConnectionOwnership.Owned) throw new ArgumentException("The native host requires owned sessions.");
        return ClaimedNativeMessage.Open(context.Candidate.Endpoint.Address, () => inner.Open(context));
    }
}

/// <summary>Claim lifetime follows actual message resource release, including factory/proxy paths.</summary>
internal sealed class ClaimedNativeMessage(IMessageIo inner, HostBusOwnership.HostSessionClaim claim) : IMessageIo
{
    private readonly object _sync = new();
    private Task? _close;
    internal static IMessageIo Open(string address, Func<IMessageIo> open)
    {
        var claim = HostBusOwnership.BeginNativeOpen(address);
        try { var message = open(); claim.MarkLive(); return new ClaimedNativeMessage(message, claim); }
        catch { claim.MarkUnresolved(); throw; }
    }
    public MessageCapabilities Capabilities => inner.Capabilities;
    public ITransactionLease? BeginTransaction(bool recovery = false) => inner.BeginTransaction(recovery);
    public void Write(string message) => inner.Write(message);
    public string Query(string message) => inner.Query(message);
    public string QueryBounded(string message, int maxBytes) => inner.QueryBounded(message, maxBytes);
    public byte[] QueryBytes(string message, int maxBytes) => inner.QueryBytes(message, maxBytes);
    public byte ReadStatusByte(TimeSpan remaining) => inner.ReadStatusByte(remaining);
    public void DeviceClear() => inner.DeviceClear();
    public void Recover() => inner.Recover();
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
            try { inner.Dispose(); claim.ReleaseAfterSuccessfulClose(); _ = start.TrySetResult(); }
            catch (Exception error) { claim.MarkUnresolved(); _ = start.TrySetException(error); }
        }
        terminal.GetAwaiter().GetResult();
    }
}
