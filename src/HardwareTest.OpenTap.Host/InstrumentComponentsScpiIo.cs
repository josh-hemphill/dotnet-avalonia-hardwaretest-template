using System.Reflection;
using HardwareTest.Core.Hardware;

namespace HardwareTest.OpenTap.Host;

/// Binds HardwareTest <see cref="IVisaBroker"/> onto InstrumentComponents.OpenTap without a compile-time package reference.
/// When the library pack is loaded, <c>OpenTapDevices.Provider</c> opens sessions through the process broker.
internal static class InstrumentComponentsScpiIo
{
    internal const string OpenTapScpiIoTypeName = "InstrumentComponents.OpenTap.OpenTapDevices";

    public static bool TryRegisterProvider(IVisaBroker broker) => TryRegisterTransport(broker, null);

    internal static bool TryRegisterTransport(IVisaBroker broker, NativeGpibTransport? nativeGpib)
    {
        ArgumentNullException.ThrowIfNull(broker);
        var openTapScpiIo = FindType(OpenTapScpiIoTypeName);
        if (openTapScpiIo is null)
        {
            return false;
        }

        var providerProperty = openTapScpiIo.GetProperty("Provider", BindingFlags.Public | BindingFlags.Static);
        if (providerProperty is null || !providerProperty.CanWrite)
        {
            return false;
        }

        if (nativeGpib is not null) NativeGpibAdapters.EnsureOpenTapProvider();
        var providerType = Nullable.GetUnderlyingType(providerProperty.PropertyType) ?? providerProperty.PropertyType;
        var provider = ScpiIoProviderProxy.Create(providerType, broker, nativeGpib);
        providerProperty.SetValue(null, provider);
        HardwareTest.OpenTap.Plugins.Instruments.RegisteredDevices.BindingResolver = nativeGpib is null ? null : nativeGpib.ResolveBinding;
        HardwareTest.OpenTap.Plugins.Instruments.RegisteredDevices.Connector = timeout =>
            nativeGpib?.RouteConnector(broker, timeout) ?? new BrokerDeviceConnector(broker, timeout);
        return true;
    }

    internal static object CreateIo(Type scpiIoType, IVisaSession session, TimeSpan timeout)
        => VisaBrokerScpiIoProxy.Create(scpiIoType, session, timeout);

    internal static object CreateProvider(Type providerType, IVisaBroker broker)
        => ScpiIoProviderProxy.Create(providerType, broker);

    private static Type? FindType(string fullName)
    {
        foreach (var assembly in AppDomain.CurrentDomain.GetAssemblies())
        {
            var type = assembly.GetType(fullName, throwOnError: false);
            if (type is not null)
            {
                return type;
            }
        }

        return null;
    }

    private static int ClampTimeout(TimeSpan timeout)
        => Math.Clamp(
            (int)Math.Round(timeout.TotalMilliseconds),
            IviVisaSessionFactory.MinIoTimeoutMilliseconds,
            IviVisaSessionFactory.MaxIoTimeoutMilliseconds);

    private class ScpiIoProviderProxy : DispatchProxy
    {
        private IVisaBroker _broker = null!;
        private NativeGpibTransport? _nativeGpib;

        public static object Create(Type providerType, IVisaBroker broker, NativeGpibTransport? nativeGpib = null)
        {
            var proxy = (ScpiIoProviderProxy)CreateProxy(providerType, typeof(ScpiIoProviderProxy));
            proxy._broker = HostBusOwnership.Guard(broker);
            proxy._nativeGpib = nativeGpib;
            return proxy;
        }

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            if (targetMethod is null)
            {
                return null;
            }

            if (targetMethod.Name == "Open" && args is { Length: 3 })
            {
                var selection = (InstrumentComponents.Runtime.DriverSelection)args[2]!;
                var timeout = (TimeSpan)args[1]!;
                var address = (string)args[0]!;
                return _nativeGpib?.OpenUpstreamDevice(address, timeout, selection)
                    ?? global::HardwareTest.OpenTap.Plugins.Instruments.DeviceDriverCatalog.Open(
                        new(selection.DriverId ?? string.Empty, address, TimeoutMilliseconds: ClampTimeout(timeout)),
                        new BrokerDeviceConnector(_broker, timeout));
            }
            if (targetMethod.Name == "Open" && args is { Length: 2 })
            {
                var address = args[0] as string
                              ?? throw new ArgumentException("VisaAddress is required.", targetMethod.Name);
                var timeout = args[1] is TimeSpan span ? span : TimeSpan.FromMilliseconds(5000);
                using var cts = CancellationTokenSource.CreateLinkedTokenSource(BrokerDeviceConnector.RunCancellation);
                cts.CancelAfter(ClampTimeout(timeout));
                cts.Token.ThrowIfCancellationRequested();
                var session = _broker.OpenAsync(address, cts.Token).GetAwaiter().GetResult();
                try
                {
                    return VisaBrokerScpiIoProxy.Create(targetMethod.ReturnType, session, timeout, cts.Token);
                }
                catch (Exception setupFailure)
                {
                    try { session.DisposeAsync().AsTask().GetAwaiter().GetResult(); }
                    catch (Exception releaseFailure) { throw new ResourceSetupException(setupFailure, releaseFailure); }
                    throw;
                }
            }

            throw new NotImplementedException(
                $"InstrumentComponents SCPI provider proxy does not implement '{targetMethod.DeclaringType?.FullName}.{targetMethod.Name}'.");
        }
    }

    private class VisaBrokerScpiIoProxy : DispatchProxy
    {
        private IVisaSession _session = null!;
        private TimeSpan _timeout;
        private CancellationToken _runCancellation;

        public static object Create(Type scpiIoType, IVisaSession session, TimeSpan timeout, CancellationToken cancellationToken = default)
        {
            var proxy = (VisaBrokerScpiIoProxy)CreateProxy(scpiIoType, typeof(VisaBrokerScpiIoProxy));
            proxy._session = session;
            proxy._timeout = timeout;
            proxy._runCancellation = BrokerDeviceConnector.RunCancellation;
            session.ConfigureTimeoutAsync(ClampTimeout(timeout), cancellationToken).GetAwaiter().GetResult();
            cancellationToken.ThrowIfCancellationRequested();
            return proxy;
        }

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            if (targetMethod is null)
            {
                return null;
            }

            switch (targetMethod.Name)
            {
                case "get_IoTimeout":
                    return _timeout;
                case "set_IoTimeout":
                    var timeout = args is { Length: > 0 } && args[0] is TimeSpan span
                        ? span
                        : _timeout;
                    var timeoutMilliseconds = ClampTimeout(timeout);
                    using (var cts = CancellationTokenSource.CreateLinkedTokenSource(_runCancellation))
                    {
                        cts.CancelAfter(timeoutMilliseconds); cts.Token.ThrowIfCancellationRequested();
                        _session.ConfigureTimeoutAsync(timeoutMilliseconds, cts.Token).GetAwaiter().GetResult();
                    }
                    _timeout = timeout;
                    return null;
                case "Write":
                    Write((string)args![0]!);
                    return null;
                case "Query":
                    return Query((string)args![0]!);
                case nameof(IDisposable.Dispose):
                    // Library IScpiIo is IDisposable only. Session close is IVisaSession.DisposeAsync;
                    // GetAwaiter().GetResult() is the host-side sync adapter (same as IviVisaSession).
                    _session.DisposeAsync().AsTask().GetAwaiter().GetResult();
                    return null;
                default:
                    throw new NotImplementedException(
                        $"InstrumentComponents SCPI proxy does not implement '{targetMethod.DeclaringType?.FullName}.{targetMethod.Name}'.");
            }
        }

        private void Write(string command)
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(_runCancellation);
            cts.CancelAfter(ClampTimeout(_timeout)); cts.Token.ThrowIfCancellationRequested();
            _session.WriteAsync(command, cts.Token).GetAwaiter().GetResult();
            cts.Token.ThrowIfCancellationRequested();
        }

        private string Query(string command)
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(_runCancellation);
            cts.CancelAfter(ClampTimeout(_timeout)); cts.Token.ThrowIfCancellationRequested();
            var result = _session.QueryAsync(command, cts.Token).GetAwaiter().GetResult();
            cts.Token.ThrowIfCancellationRequested(); return result;
        }
    }

    private static object CreateProxy(Type interfaceType, Type proxyType)
    {
        var create = typeof(DispatchProxy).GetMethods(BindingFlags.Public | BindingFlags.Static)
            .Single(m => m.Name == nameof(DispatchProxy.Create)
                         && m.IsGenericMethodDefinition
                         && m.GetGenericArguments().Length == 2
                         && m.GetParameters().Length == 0);
        return create.MakeGenericMethod(interfaceType, proxyType).Invoke(null, null)
               ?? throw new InvalidOperationException($"Could not create proxy for '{interfaceType.FullName}'.");
    }
}
