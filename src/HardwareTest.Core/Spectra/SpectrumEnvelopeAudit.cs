using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using HardwareTest.Core.IO;
using HardwareTest.Core.Serialization;

namespace HardwareTest.Core.Spectra;

/// Append-only accepted revisions. The authored editor identity and reason remain part of each digest.
public static class SpectrumEnvelopeAudit
{
    public static async Task<IReadOnlyList<SpectrumEnvelopeUse>> FreezeAsync(string dataDirectory, string planId,
        IReadOnlyList<SpectrumEnvelope> envelopes, DateTimeOffset now, CancellationToken token)
    {
        if (SpectrumEnvelopeEvaluator.DeclarationError(envelopes) is { } error) throw new InvalidDataException(error);
        if (envelopes.Count == 0) return [];
        if (string.IsNullOrWhiteSpace(dataDirectory)) throw new InvalidDataException("Configure a station data directory to record spectrum revisions.");
        var root = Directory.CreateDirectory(Path.Combine(dataDirectory, "spectrum-envelopes", Key(planId))).FullName;
        using var lease = File.Open(Path.Combine(root, ".revision.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        var captured = new List<SpectrumEnvelopeUse>();
        var writes = new List<(string Path, SpectrumEnvelopeUse Use)>();
        foreach (var envelope in envelopes)
        {
            token.ThrowIfCancellationRequested();
            var directory = Directory.CreateDirectory(Path.Combine(root, Key(envelope.Id))).FullName;
            var path = Path.Combine(directory, envelope.Revision.ToString("D10", CultureInfo.InvariantCulture) + ".json");
            var digest = Digest(envelope);
            if (File.Exists(path))
            {
                var prior = JsonSerializer.Deserialize(await File.ReadAllBytesAsync(path, token).ConfigureAwait(false),
                    AppJsonContext.Default.SpectrumEnvelopeUse);
                if (prior is null || prior.ContentSha256 != digest || Digest(prior.Envelope) != digest || prior.PlanId != planId)
                {
                    throw new InvalidDataException($"Spectrum envelope '{envelope.Id}' revision {envelope.Revision} differs from the station audit. Publish a new revision for edited limits.");
                }
                captured.Add(prior);
                continue;
            }
            var highest = Directory.EnumerateFiles(directory, "*.json")
                .Select(file => int.Parse(Path.GetFileNameWithoutExtension(file), CultureInfo.InvariantCulture)).DefaultIfEmpty(0).Max();
            if (envelope.Revision <= highest)
            {
                throw new InvalidDataException($"Spectrum envelope '{envelope.Id}' revision must advance past {highest}.");
            }
            var accepted = new SpectrumEnvelopeUse(planId, envelope, digest, now);
            captured.Add(accepted);
            writes.Add((path, accepted));
        }
        foreach (var (path, use) in writes)
            await AtomicFile.WriteJsonAsync(path, use, AppJsonContext.Default.SpectrumEnvelopeUse, token).ConfigureAwait(false);
        return captured;
    }

    private static string Key(string value)
        => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(value.ToUpperInvariant())));

    private static string Digest(SpectrumEnvelope envelope)
        => Convert.ToHexStringLower(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(envelope, AppJsonContext.Default.SpectrumEnvelope)));
}
