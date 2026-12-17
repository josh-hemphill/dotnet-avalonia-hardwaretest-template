using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace HardwareTest.Core.Runs;

/// One exact UTF-8 commissioning declaration at one endpoint. The digest is over the original
/// text, without JSON normalization. Schema 1 stores its text on the first referencing publication.
public sealed record CommissioningKey(string Endpoint, string DriverId, string Sha256)
{
    public const string Prefix = "sha256:";
    public const string DigestClaim = "CommissioningSha256";
    public static string Digest(string text) => Convert.ToHexStringLower(SHA256.HashData(new UTF8Encoding(false, true).GetBytes(text)));

    public static string Reference(string? text) => string.IsNullOrEmpty(text) ? string.Empty : Prefix + Digest(text);

    public static CommissioningKey? FromClaims(IReadOnlyDictionary<string, string> parameters)
    {
        var step = parameters.GetValueOrDefault("HardwareTestHostCommissioning");
        var claims = parameters.GetValueOrDefault("HostDeclaredCommissioning");
        using var document = string.IsNullOrEmpty(claims) ? null : JsonDocument.Parse(claims);
        if (document?.RootElement is not { ValueKind: JsonValueKind.Object } root
            || !root.TryGetProperty(DigestClaim, out _))
        {
            if (step?.StartsWith(Prefix, StringComparison.Ordinal) == true)
                throw new InvalidDataException("Missing instrument commissioning claims.");
            return null;
        }

        var key = new CommissioningKey(Field("Endpoint"), Field("DriverId"), Field(DigestClaim));
        if (root.EnumerateObject().GroupBy(property => property.Name, StringComparer.Ordinal).Any(group => group.Count() > 1)
            || root.TryGetProperty("Commissioning", out _) || key.Sha256.Length != 64
            || key.Sha256.Any(ch => !char.IsAsciiHexDigitLower(ch))
            || (step is not null && step != Prefix + key.Sha256)
            || (parameters.GetValueOrDefault("HardwareTestDriverId") is { Length: > 0 } driver && driver != key.DriverId)
            || (parameters.GetValueOrDefault("SelectedDriverId") is { Length: > 0 } selected && selected != key.DriverId)
            || (parameters.GetValueOrDefault("EndpointAddress") is { Length: > 0 } address && address != "Unreported" && address != key.Endpoint))
        {
            throw new InvalidDataException("Mismatched commissioning declarations.");
        }

        return key;

        string Field(string name)
        {
            if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty(name, out var field)
                || field.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(field.GetString()))
            {
                throw new InvalidDataException($"Missing instrument commissioning {name}.");
            }

            return field.GetString()!;
        }
    }

    /// Reconstruct the manifest for readers of run.json and report snapshots. Legacy inline
    /// commissioning has no digest reference and is left intact.
    public static IReadOnlyDictionary<CommissioningKey, string> Resolve(IEnumerable<StoredSample> samples)
    {
        if (samples is null) throw new InvalidDataException("Missing sample collection.");
        var definitions = new Dictionary<CommissioningKey, string>();
        var required = new HashSet<CommissioningKey>();
        foreach (var sample in samples)
        {
            if (sample?.InstrumentResult is not { } publication) continue;
            if (publication.Parameters is null) throw new InvalidDataException("Missing instrument publication parameters.");
            var key = FromClaims(publication.Parameters);
            if (key is null && publication.Commissioning is null) continue;
            if (key is null || publication.Commissioning is not { Version: 1 } entry || entry.Key != key)
                throw new InvalidDataException("Invalid commissioning evidence reference.");
            _ = required.Add(key);
            if (entry.Definition is not { } text) continue;
            if (Digest(text) != key.Sha256) throw new InvalidDataException("Commissioning evidence digest mismatch.");
            definitions[key] = text;
        }
        if (required.Count != definitions.Count) throw new InvalidDataException("Missing referenced commissioning evidence.");
        return definitions;
    }
}

public sealed record CommissioningEvidence(int Version, CommissioningKey Key, string? Definition)
{
    /// Decode a parsed InstrumentComponents.Commissioning.csv row before indexing it by Key.
    public static CommissioningEvidence FromCsv(string version, string endpoint, string driverId, string sha256, string definitionUtf8Base64)
    {
        if (version != "1" || string.IsNullOrWhiteSpace(endpoint) || string.IsNullOrWhiteSpace(driverId))
            throw new InvalidDataException("Invalid commissioning export key or version.");
        try
        {
            var text = new UTF8Encoding(false, true).GetString(Convert.FromBase64String(definitionUtf8Base64));
            if (CommissioningKey.Digest(text) != sha256) throw new InvalidDataException("Commissioning export digest mismatch.");
            return new(1, new(endpoint, driverId, sha256), text);
        }
        catch (Exception error) when (error is FormatException or DecoderFallbackException)
        {
            throw new InvalidDataException("Invalid commissioning export encoding.", error);
        }
    }
}
