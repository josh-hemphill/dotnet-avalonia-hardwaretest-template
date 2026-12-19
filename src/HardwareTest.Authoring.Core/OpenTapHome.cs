namespace HardwareTest.Authoring;

public sealed record OpenTapHome(string Root);

public sealed class BootstrapOptions
{
    public string? HomeDirectory { get; init; }

    public string? InstrumentComponentsPackagePath { get; init; }

    public string? TuiPackagePath { get; init; }

    public bool Offline { get; init; } = true;

    public string? PackageRepositoryUrl { get; init; }

    public Action<string>? Progress { get; init; }

    public string? OfflinePackagePath { get; init; }

    public CancellationToken CancellationToken { get; init; }

    internal AuthoringArchiveSnapshot? OfflinePackageSnapshot { get; init; }
    /// <summary>Allows unsigned inputs only when protected machine policy also selects an isolated development root.</summary>
    public bool AllowUnsignedDevelopmentPackages { get; init; }

    internal IReadOnlyList<string> LocalPackages { get; init; } = [];

    internal bool RequireFreshHome { get; init; }

}

public static class AuthoringBootstrapCodes
{
    public const string InstrumentComponentsPackageMissing = "INSTRUMENT_COMPONENTS_PACKAGE_MISSING";
}

public sealed record AuthoringInstalledPackage(string Name, string Version, string Path);

public interface IOpenTapHomeBootstrapper
{
    OpenTapHome Bootstrap(AuthoringWorkspace workspace, BootstrapOptions options);
}
