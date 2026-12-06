namespace HardwareTest.OpenTap.Host;

/// <summary>An opened resource failed setup and its release also failed.
/// Neither failure proves that the provider has released the resource.</summary>
public sealed class ResourceSetupException : Exception
{
    public Exception SetupFailure { get; }
    public Exception ReleaseFailure { get; }

    internal ResourceSetupException(Exception setupFailure, Exception releaseFailure)
        : base("Resource setup failed and the subsequent release failed; ownership remains unresolved.",
            new AggregateException(setupFailure, releaseFailure))
    {
        SetupFailure = setupFailure;
        ReleaseFailure = releaseFailure;
    }
}
