using HardwareTest.OpenTap.Plugins.Instruments;

namespace HardwareTest.OpenTap.Host;

/// <summary>Application callbacks are outside the execution owner's instrument
/// scope. Delivery stays synchronous so publication errors and backpressure are
/// observed by the actual run, without granting resource ownership to observers.</summary>
internal static class HardwareObserverContext
{
    internal static void Invoke(Action observer) => RegisteredDevices.InvokeObserver(observer);
    internal static IProgress<T>? Wrap<T>(IProgress<T>? observer)
        => observer is null or Observer<T> ? observer : new Observer<T>(observer);
    private sealed class Observer<T>(IProgress<T> observer) : IProgress<T>
    { public void Report(T value) => Invoke(() => observer.Report(value)); }
}
