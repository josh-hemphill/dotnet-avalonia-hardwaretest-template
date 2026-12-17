using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace HardwareTest.Core.Runs;

/// One exact UTF-8 commissioning declaration at one endpoint. The digest is over the original
/// text without JSON normalization. The run keeps definitions independently of sample rows.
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

    /// Validate all definitions and usage links, including legacy scalars and commands
    /// without samples. Pre-manifest records with inline commissioning remain readable.
    public static IReadOnlyDictionary<CommissioningKey, string> Resolve(TestRunRecord run)
    {
        if (run.Samples is null || run.Steps is null || run.Commissioning is null || run.CommissioningUses is null)
        {
            throw new InvalidDataException("Missing commissioning evidence collection.");
        }
        var definitions = new Dictionary<CommissioningKey, string>();
        foreach (var entry in run.Commissioning)
        {
            if (entry is not { Version: 1, Definition.Length: > 0, Key: { } key }
                || string.IsNullOrWhiteSpace(key.DriverId) || string.IsNullOrWhiteSpace(key.Endpoint)
                || Digest(entry.Definition) != key.Sha256 || !definitions.TryAdd(key, entry.Definition))
            {
                throw new InvalidDataException("Invalid or duplicate commissioning definition.");
            }
        }
        var required = new HashSet<CommissioningKey>();
        var publications = new Dictionary<string, CommissioningUse>(StringComparer.Ordinal);
        var steps = new Dictionary<Guid, CommissioningUse>();
        foreach (var use in run.CommissioningUses)
        {
            if (use?.Key is not { } key || !definitions.ContainsKey(key) || use.StepRunId == Guid.Empty
                || !(use.PublicationId is { } id ? publications.TryAdd(id, use) : steps.TryAdd(use.StepRunId, use)))
            {
                throw new InvalidDataException("Missing or conflicting commissioning evidence.");
            }
            _ = required.Add(key);
        }
        if (required.Count != definitions.Count) throw new InvalidDataException("Unreferenced commissioning definition.");
        foreach (var step in run.Steps)
        {
            if (step?.Commissioning is not { } reference) continue;
            if (!Guid.TryParse(step.StepId, out var owner) || owner == Guid.Empty || reference.StepId != owner
                || steps.GetValueOrDefault(reference.StepRunId) != reference)
            {
                throw new InvalidDataException("Missing or mismatched step commissioning evidence.");
            }
        }
        foreach (var sample in run.Samples)
        {
            if (sample?.StepRunId is { } execution && steps.TryGetValue(execution, out var source)
                && sample.ProducerStepId != source.StepId)
            {
                throw new InvalidDataException("Mismatched commissioning sample owner.");
            }
            if (sample?.InstrumentResult is not { } publication) continue;
            if (publication.Parameters is null) throw new InvalidDataException("Missing instrument publication parameters.");
            var key = FromClaims(publication.Parameters);
            if (key is null && publication.Commissioning is null) continue;
            if (key is null || publication.Commissioning != key || !publications.Remove(publication.PublicationId, out var use)
                || use.Key != key || use.StepId != sample.ProducerStepId
                || ((use.StepId.HasValue || sample.StepRunId.HasValue) && sample.StepRunId != use.StepRunId)
                || (steps.TryGetValue(use.StepRunId, out var step) && (step.Key != key || step.StepId != use.StepId)))
            {
                throw new InvalidDataException("Invalid commissioning publication reference.");
            }
        }
        if (publications.Count != 0) throw new InvalidDataException("Missing commissioned instrument publication.");
        return definitions;
    }
}

public sealed record CommissioningUse(CommissioningKey Key, Guid StepRunId, Guid? StepId, string? PublicationId);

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
