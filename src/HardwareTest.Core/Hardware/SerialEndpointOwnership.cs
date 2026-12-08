using System.Globalization;

namespace HardwareTest.Core.Hardware;

/// <summary>Process-local serial ownership. An OS close does not establish a new peer framing boundary.</summary>
public sealed record SerialPeerBoundaryConfirmation(Guid ConfirmationId, string Endpoint, Guid FailedGeneration, DateTimeOffset HostConfirmedAtUtc);

public static class SerialEndpointOwnership
{
    private static readonly object Sync = new();
    private sealed class Entry(Guid generation)
    {
        internal readonly Guid Generation = generation;
        internal bool Active = true, Terminal, Released, Uncertain, Confirming;
    }
    private static readonly Dictionary<string, Entry> Entries = new(StringComparer.Ordinal);
    private static readonly Queue<SerialPeerBoundaryConfirmation> Confirmations = [];
    /// <summary>Bounded volatile audit history. The host should persist returned confirmation receipts in its station audit log.</summary>
    public static IReadOnlyList<SerialPeerBoundaryConfirmation> PeerBoundaryConfirmations
    { get { lock (Sync) return Array.AsReadOnly(Confirmations.ToArray()); } }
    public static string CanonicalEndpoint(string address)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(address);
        if (address.Length > 256) throw new ArgumentException("Serial endpoint exceeds 256 characters.", nameof(address));
        if (address.StartsWith("COM", StringComparison.OrdinalIgnoreCase)
            && uint.TryParse(address.AsSpan(3), NumberStyles.None, CultureInfo.InvariantCulture, out var n) && n > 0
            && address[3..] == n.ToString(CultureInfo.InvariantCulture))
        {
            return "COM" + n.ToString(CultureInfo.InvariantCulture);
        }

        if (address.StartsWith("/dev/tty", StringComparison.Ordinal) && address.Length > 8
            && address[8..].All(char.IsAsciiLetterOrDigit))
        {
            return address;
        }

        throw new ArgumentException("Use an explicit COM<n> or /dev/tty endpoint; unresolved physical aliases are not accepted.", nameof(address));
    }
    public static Claim Acquire(string address)
    {
        var canonical = CanonicalEndpoint(address);
        lock (Sync)
        {
            if (Entries.ContainsKey(canonical)) throw new InvalidOperationException("The serial endpoint is owned or its peer boundary is unresolved.");
            if (Entries.Count >= 4096) throw new InvalidOperationException("Serial owner/tombstone bound reached.");
            var entry = new Entry(Guid.NewGuid()); Entries.Add(canonical, entry); return new(canonical, entry.Generation);
        }
    }
    /// <summary>Explicit host/supervisor assertion only. It requires the matching failed generation and proven actual release.</summary>
    public static SerialPeerBoundaryConfirmation ConfirmPeerBoundary(string address, Guid failedGeneration, bool supervisorConfirmed, ISerialBoundaryAudit audit)
    {
        ArgumentNullException.ThrowIfNull(audit); var canonical = CanonicalEndpoint(address);
        SerialPeerBoundaryConfirmation confirmation;
        lock (Sync)
        {
            if (!supervisorConfirmed || !Entries.TryGetValue(canonical, out var entry) || entry.Generation != failedGeneration
                || entry.Active || !entry.Terminal || !entry.Released || !entry.Uncertain || entry.Confirming)
            {
                throw new InvalidOperationException("Peer-boundary confirmation needs a released failed generation and explicit supervisor assertion.");
            }

            entry.Confirming = true;
            confirmation = new(Guid.NewGuid(), canonical, failedGeneration, DateTimeOffset.UtcNow);
        }
        try { audit.Record(confirmation); } // Foreign/file work never executes under the owner registry mutex.
        catch
        {
            lock (Sync) { if (Entries.TryGetValue(canonical, out var retained) && retained.Generation == failedGeneration) retained.Confirming = false; }
            throw; // Audit failure retains the tombstone and cannot authorize another owner.
        }
        lock (Sync)
        {
            if (!Entries.TryGetValue(canonical, out var entry) || entry.Generation != failedGeneration || !entry.Confirming
                || entry.Active || !entry.Terminal || !entry.Released)
            {
                throw new InvalidOperationException("Boundary confirmation ownership changed.");
            }

            _ = Entries.Remove(canonical); Confirmations.Enqueue(confirmation);
            while (Confirmations.Count > 256) _ = Confirmations.Dequeue();
            return confirmation;
        }
    }

    public sealed class Claim
    {
        private readonly string _endpoint; public Guid Generation { get; }
        internal Claim(string endpoint, Guid generation) { _endpoint = endpoint; Generation = generation; }
        public void MarkUncertain()
        { lock (Sync) { if (Entries.TryGetValue(_endpoint, out var entry) && entry.Generation == Generation) entry.Uncertain = true; } }
        public void RecordCloseTerminal(bool released)
        {
            lock (Sync)
            {
                if (!Entries.TryGetValue(_endpoint, out var entry) || entry.Generation != Generation) return;
                entry.Terminal = true; entry.Released = released; entry.Active = false;
                if (!released) entry.Uncertain = true;
                if (released && !entry.Uncertain) _ = Entries.Remove(_endpoint);
            }
        }
    }
}
