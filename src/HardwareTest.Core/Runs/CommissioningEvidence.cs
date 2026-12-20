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

    internal static void RequireCollections(TestRunRecord run)
    {
        if (run.Samples is null || run.Steps is null || run.Commissioning is null || run.CommissioningUses is null)
        {
            throw new InvalidDataException("Missing commissioning evidence collection.");
        }
    }

    /// Validate all definitions and usage links, including legacy scalars and commands
    /// without samples. Pre-manifest records with inline commissioning remain readable.
    public static IReadOnlyDictionary<CommissioningKey, string> Resolve(TestRunRecord run)
    {
        RequireCollections(run);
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
        if (run.SuiteCommissioningScopes is not { } scopes)
        {
            ValidateLinks(run.CommissioningUses, run.Steps, run.Samples, required);
        }
        else
        {
            var children = new HashSet<string>(StringComparer.Ordinal);
            var uses = 0;
            var steps = 0;
            var samples = 0;
            foreach (var scope in scopes)
            {
                if (scope is not { Uses: >= 0, Steps: >= 0, Samples: >= 0 }
                    || string.IsNullOrWhiteSpace(scope.RunId) || !children.Add(scope.RunId)
                    || scope.Uses > run.CommissioningUses.Count - uses || scope.Steps > run.Steps.Count - steps
                    || scope.Samples > run.Samples.Count - samples)
                {
                    throw new InvalidDataException("Invalid suite commissioning scope.");
                }
                ValidateLinks(run.CommissioningUses.Skip(uses).Take(scope.Uses), run.Steps.Skip(steps).Take(scope.Steps),
                    run.Samples.Skip(samples).Take(scope.Samples), required);
                uses += scope.Uses;
                steps += scope.Steps;
                samples += scope.Samples;
            }
            if (uses != run.CommissioningUses.Count || steps != run.Steps.Count || samples != run.Samples.Count)
                throw new InvalidDataException("Incomplete suite commissioning scopes.");
        }
        if (!required.SetEquals(definitions.Keys)) throw new InvalidDataException("Missing or unreferenced commissioning definition.");
        return definitions;
    }

    private static void ValidateLinks(IEnumerable<CommissioningUse> uses, IEnumerable<StepResultRecord> results,
        IEnumerable<StoredSample> samples, HashSet<CommissioningKey> required)
    {
        var publications = new Dictionary<string, CommissioningUse>(StringComparer.Ordinal);
        var steps = new Dictionary<Guid, CommissioningUse>();
        var producers = new HashSet<Guid>();
        foreach (var use in uses)
        {
            if (use?.Key is not { } key || use.StepRunId == Guid.Empty
                || !(use.PublicationId is { } id ? publications.TryAdd(id, use) : steps.TryAdd(use.StepRunId, use)))
            {
                throw new InvalidDataException("Missing or conflicting commissioning evidence.");
            }
            if (use.PublicationId is null)
            {
                if (use.StepId is not { } owner || owner == Guid.Empty) throw new InvalidDataException("Missing commissioned step owner.");
                _ = producers.Add(owner);
            }
            _ = required.Add(key);
        }
        // The summary can omit earlier loop attempts. Use the complete execution ledger
        // to check both directions, including legacy readings without typed metadata.
        var linked = new HashSet<Guid>();
        foreach (var step in results)
        {
            var commissioned = Guid.TryParse(step?.StepId, out var owner) && producers.Contains(owner);
            if (!commissioned && step?.Commissioning is null) continue;
            if (step?.Commissioning is not { } reference || !commissioned || reference.StepId != owner
                || steps.GetValueOrDefault(reference.StepRunId) != reference || !linked.Add(reference.StepRunId))
            {
                throw new InvalidDataException("Missing or mismatched step commissioning evidence.");
            }
        }
        foreach (var sample in samples)
        {
            if (sample?.StepRunId is { } execution && steps.TryGetValue(execution, out var source))
            {
                if (sample.ProducerStepId != source.StepId) throw new InvalidDataException("Mismatched commissioning sample owner.");
            }
            else if (sample?.ProducerStepId is { } producer && producers.Contains(producer))
            {
                throw new InvalidDataException("Missing commissioned sample execution.");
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
    }
}

/// The order and counts follow the concatenated child lists in a saved suite report.
public sealed record SuiteCommissioningScope(string RunId, int Uses, int Steps, int Samples);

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
