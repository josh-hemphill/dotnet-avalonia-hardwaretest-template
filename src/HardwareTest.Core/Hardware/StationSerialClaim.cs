using System.Security.Cryptography;
using System.Text;

namespace HardwareTest.Core.Hardware;

/// Station-owned fence for a configured serial endpoint. A process loss or declared
/// framing fault leaves the marker in place for qualified station recovery.
public sealed class StationSerialClaim
{
    private readonly string _path;
    private readonly string _generation;
    private readonly object _gate = new();
    private bool _retired;

    private StationSerialClaim(string path, Guid generation)
    {
        _path = path;
        _generation = generation.ToString("D");
    }

    public static StationSerialClaim Begin(string dataDirectory, string address, Guid generation)
    {
        if (!Path.IsPathFullyQualified(dataDirectory) || generation == Guid.Empty)
            throw new ArgumentException("A serial station claim requires an absolute station data directory and owner generation.");

        var endpoint = SerialEndpointOwnership.CanonicalEndpoint(address);
        var key = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(endpoint)));
        var path = Path.Combine(Directory.CreateDirectory(Path.Combine(dataDirectory, "serial-claims")).FullName, key + ".claim");
        FileStream stream;
        try { stream = File.Open(path, FileMode.CreateNew, FileAccess.Write, FileShare.Read); }
        catch (IOException error) when (File.Exists(path))
        {
            throw new InvalidOperationException($"Serial port '{endpoint}' already has an active or unresolved station claim. Contact station support.", error);
        }
        using (stream)
        {
            var evidence = FormattableString.Invariant($"{endpoint}\n{generation:D}\n{DateTimeOffset.UtcNow:O}\n");
            stream.Write(Encoding.UTF8.GetBytes(evidence));
            stream.Flush(flushToDisk: true);
        }
        return new(path, generation);
    }

    /// Called by the live owner after observed resource close and known stable framing.
    public void CloseCleanly()
    {
        lock (_gate)
        {
            if (_retired) return;
            using (var stream = File.OpenRead(_path))
            {
                if (stream.Length > 1024) throw new InvalidDataException("The serial station claim was changed.");
                using var reader = new StreamReader(stream);
                _ = reader.ReadLine();
                if (reader.ReadLine() != _generation)
                    throw new InvalidDataException("The serial station claim generation changed.");
            }
            File.Delete(_path);
            _retired = true;
        }
    }
}
