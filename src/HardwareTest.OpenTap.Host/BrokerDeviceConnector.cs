using HardwareTest.Core.Hardware;
using InstrumentComponents.Drivers;
using InstrumentComponents.Scpi;

namespace HardwareTest.OpenTap.Host;

/// Adapts complete SCPI message bodies onto the process-owned broker; no vendor resource manager.
internal sealed class BrokerDeviceConnector(IVisaBroker broker, TimeSpan timeout, ShutdownTransport? shutdown = null) : IScpiConnector
{
    private readonly IVisaBroker _broker = HostBusOwnership.Guard(broker);
    private static readonly global::OpenTap.SessionLocal<CancellationToken> Cancellation = new(CancellationToken.None, autoDispose: false);
    private static readonly global::OpenTap.SessionLocal<Action<string>?> DeviceFailure = new(null, autoDispose: false);
    internal static Action<string>? OnDeviceFailure { get => DeviceFailure.Value; set => DeviceFailure.Value = value; }
    internal static CancellationToken RunCancellation { get => Cancellation.Value; set => Cancellation.Value = value; }
    private int TimeoutMilliseconds => Math.Clamp((int)timeout.TotalMilliseconds,
        IviVisaSessionFactory.MinIoTimeoutMilliseconds, IviVisaSessionFactory.MaxIoTimeoutMilliseconds);

    public IMessageIo Open(DriverOpenContext context)
    {
        if (context.Ownership != ConnectionOwnership.Owned)
            throw new ArgumentException("The HardwareTest broker connector requires an owned lease.");
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(RunCancellation);
        cancellation.CancelAfter(TimeoutMilliseconds);
        IVisaSession session;
        try { session = _broker.OpenAsync(context.Candidate.Endpoint.Address, cancellation.Token).GetAwaiter().GetResult(); }
        catch (Exception error) { ReportFailure(context.Candidate.Endpoint.Address, "open", error, RunCancellation, TimeoutMilliseconds); throw; }
        try
        {
            session.ConfigureTimeoutAsync(TimeoutMilliseconds, cancellation.Token).GetAwaiter().GetResult();
            cancellation.Token.ThrowIfCancellationRequested();
            return new Message(session, context.Candidate.Endpoint.Address, TimeoutMilliseconds, RunCancellation, shutdown);
        }
        catch (Exception error)
        {
            ReportFailure(context.Candidate.Endpoint.Address, "configure timeout", error, RunCancellation, TimeoutMilliseconds);
            try { session.DisposeAsync().AsTask().GetAwaiter().GetResult(); }
            catch (Exception releaseFailure)
            {
                var failure = new ResourceSetupException(error, releaseFailure);
                ReportFailure(context.Candidate.Endpoint.Address, "release after failed setup", failure, CancellationToken.None, TimeoutMilliseconds);
                throw failure;
            }
            throw;
        }
    }

    private static void ReportFailure(string resource, string operation, Exception error, CancellationToken runCancellation, int timeoutMilliseconds)
    {
        if (error is OperationCanceledException && runCancellation.IsCancellationRequested) return;
        var reason = error is OperationCanceledException ? $"timed out after {timeoutMilliseconds} ms" : error.Message;
        try
        {
            var diagnostic = $"{resource} ({operation}): {reason}";
            if (operation is "query" or "bounded query" or "write"
                && DeviceOperationJournal.ObserveTransfer(resource, error, diagnostic))
            {
                return;
            }

            if (operation is "open" or "configure timeout" or "release after failed setup" or "close"
                && global::HardwareTest.OpenTap.Plugins.Instruments.RegisteredDevices.Journal is DeviceOperationJournal journal)
            {
                journal.BrokerLifecycle(error, diagnostic);
                return;
            }
            OnDeviceFailure?.Invoke(diagnostic);
        }
        catch { /* A diagnostic sink must not replace the actual provider failure. */ }
    }

    private sealed class Message(IVisaSession session, string resourceName, int timeoutMilliseconds, CancellationToken runCancellation, ShutdownTransport? shutdown) : IMessageIo
    {
        private int _disposed;
        private readonly object _closeSync = new();
        private Task? _close;
        public MessageCapabilities Capabilities => new(BoundedQueries: session is IBoundedVisaQuery { SupportsBoundedQuery: true });

        private CancellationTokenSource BeginTransfer()
        {
            if (shutdown is not null && shutdown.OnOwnerThread)
                return shutdown.BeginTransfer(session, timeoutMilliseconds);
            var cancellation = CancellationTokenSource.CreateLinkedTokenSource(runCancellation);
            cancellation.CancelAfter(timeoutMilliseconds);
            return cancellation;
        }

        public string QueryBounded(string message, int maxBytes)
        {
            if (maxBytes <= 0) throw new ArgumentOutOfRangeException(nameof(maxBytes));
            if (session is not IBoundedVisaQuery { SupportsBoundedQuery: true } bounded)
            {
                if (maxBytes < Capabilities.MaxBodyBytes) throw new DriverException(DriverErrorKind.UnsupportedOperation, "The session cannot enforce the requested response bound.");
                var body = Query(message);
                return body.Length <= maxBytes ? body : throw new DriverException(DriverErrorKind.Parse, "Response exceeds operation bound.");
            }
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            using var cancellation = BeginTransfer();
            try { return bounded.QueryBoundedAsync(message, maxBytes, cancellation.Token).GetAwaiter().GetResult(); }
            catch (Exception error) { ReportFailure(resourceName, "bounded query", error, runCancellation, timeoutMilliseconds); throw; }
        }

        public ITransactionLease? BeginTransaction(bool recovery = false)
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            using var cancellation = BeginTransfer();
            return (session as IVisaOperationScope)?.BeginOperation(cancellation.Token) is { } scope ? new Transaction(scope) : null;
        }

        public void Write(string message)
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            using var cancellation = BeginTransfer();
            try { session.WriteAsync(message, cancellation.Token).GetAwaiter().GetResult(); }
            catch (Exception error) { ReportFailure(resourceName, "write", error, runCancellation, timeoutMilliseconds); throw; }
        }
        public string Query(string message)
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            using var cancellation = BeginTransfer();
            try { return session.QueryAsync(message, cancellation.Token).GetAwaiter().GetResult(); }
            catch (Exception error) { ReportFailure(resourceName, "query", error, runCancellation, timeoutMilliseconds); throw; }
        }
        public void Dispose()
        {
            TaskCompletionSource? start = null; Task terminal;
            lock (_closeSync)
            {
                if (_close is null) { start = new(TaskCreationOptions.RunContinuationsAsynchronously); _close = start.Task; Volatile.Write(ref _disposed, 1); }
                else if (!_close.IsCompleted)
                {
                    throw new InvalidOperationException("Broker resource close is still active; no second close or blocking callback join was admitted.");
                }

                terminal = _close;
            }
            if (start is not null)
            {
                try { session.DisposeAsync().AsTask().GetAwaiter().GetResult(); _ = start.TrySetResult(); }
                catch (Exception error)
                {
                    _ = start.TrySetException(error);
                    try { ReportFailure(resourceName, "close", error, CancellationToken.None, timeoutMilliseconds); }
                    catch { /* Preserve the actual close failure even when a host diagnostic sink fails. */ }
                }
            }
            terminal.GetAwaiter().GetResult();
        }
    }

    private sealed class Transaction(IDisposable scope) : ITransactionLease
    {
        public void Complete() { }
        public void Dispose() => scope.Dispose();
    }
}
