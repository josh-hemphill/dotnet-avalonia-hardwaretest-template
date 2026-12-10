namespace HardwareTest.Core.Settings;

/// Station-approved data-only native GPIB simulation transcript.
public sealed record NativeGpibSimulationProfile(string Path, string Sha256)
{
    public const string StagedFileName = NativeGpibSimulationContract.StagedFileName;
    public const int MaximumTranscriptBytes = NativeGpibSimulationContract.MaximumTranscriptBytes;

    public NativeGpibSimulationProfile Resolve(string stationDirectory)
    {
        if (!NativeGpibSimulationContract.IsDigest(Sha256))
            throw new InvalidDataException("Native GPIB simulation requires an approved SHA-256 digest.");
        if (Path == StagedFileName && System.IO.Path.IsPathFullyQualified(stationDirectory))
            return this with { Path = System.IO.Path.Combine(stationDirectory, Path) };
        if (!System.IO.Path.IsPathFullyQualified(Path))
            throw new InvalidDataException($"Use an absolute transcript path or the installed '{StagedFileName}'.");

        return this;
    }
}
