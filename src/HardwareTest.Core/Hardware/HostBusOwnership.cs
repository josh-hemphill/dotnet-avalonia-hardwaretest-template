using System.Collections.Frozen;
using System.Globalization;

namespace HardwareTest.Core.Hardware;

/// <summary>Process-local admission for managed VISA opens and declared native GPIB boards.
/// Claims precede provider access and survive uncertain opens or failed closes.
/// This is not an operating-system or electrical exclusivity guarantee.</summary>
public static class HostBusOwnership
{
    private static readonly object Sync = new();
    private static bool _configurationSealed;
    private static readonly HashSet<uint> NativeBoards = [];
    private static readonly Dictionary<Guid, Claim> Managed = [];
    private static readonly Dictionary<Guid, Claim> Native = [];
    private static readonly Dictionary<string, Guid> Endpoints = new(StringComparer.Ordinal);
    private static readonly Dictionary<string, string> Aliases = new(StringComparer.OrdinalIgnoreCase);
    private sealed record Claim(uint? Board, bool Unclassified, string Address, string Canonical, string State);

    /// <summary>Declare a host-approved alias before any session is pending/live/unresolved.</summary>
    public static void RegisterAlias(string alias, string canonicalAddress)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(alias);
        ArgumentException.ThrowIfNullOrWhiteSpace(canonicalAddress);
        if (alias.Length > 1024 || canonicalAddress.Length > 1024 || alias != alias.Trim() || alias.StartsWith("GPIB", StringComparison.OrdinalIgnoreCase) || !Classify(alias).Unclassified)
            throw new ArgumentException("Aliases must be bounded names that do not shadow physical VISA addresses.", nameof(alias));
        var (Board, Unclassified) = Classify(canonicalAddress);
        if (Unclassified) throw new ArgumentException("The alias target must be a classified VISA address.", nameof(canonicalAddress));
        // Only GPIB has a fully parsed normalization here. USB serials and other
        // resource components can be case sensitive: forward their approved spelling.
        var openAddress = Board.HasValue ? CanonicalEndpoint(canonicalAddress) : canonicalAddress;
        lock (Sync)
        {
            if (_configurationSealed || Managed.Count != 0 || NativeBoards.Count != 0)
                throw new InvalidOperationException("Register address aliases before declaring native boards or opening sessions.");
            if (Aliases.TryGetValue(alias, out var old) && !StringComparer.Ordinal.Equals(old, openAddress))
                throw new InvalidOperationException("The alias already has another target.");
            if (Aliases.Count >= 1024 && !Aliases.ContainsKey(alias)) throw new InvalidOperationException("Approved alias bound reached.");
            Aliases[alias] = openAddress;
        }
    }

    /// <summary>Owned declaration snapshot for station composition; no provider access.</summary>
    public static IReadOnlyDictionary<string, string> SnapshotApprovedAliases()
    { lock (Sync) return Aliases.ToFrozenDictionary(StringComparer.OrdinalIgnoreCase); }

    /// <summary>Atomically freeze alias declarations for actual run composition.</summary>
    public static IReadOnlyDictionary<string, string> SealApprovedAliases()
    { lock (Sync) { _configurationSealed = true; return Aliases.ToFrozenDictionary(StringComparer.OrdinalIgnoreCase); } }

    /// <summary>Atomically declares the full board set, or declares none. Declarations persist for this process.</summary>
    public static void DeclareNativeBoards(IEnumerable<uint> boards)
    {
        ArgumentNullException.ThrowIfNull(boards);
        var copy = boards.Take(257).ToArray();
        if (copy.Length > 256) throw new ArgumentException("At most 256 native boards may be declared.", nameof(boards));
        lock (Sync)
        {
            if (copy.Length != 0 && Managed.Values.Any(c => c.Unclassified || (c.Board is { } b && copy.Contains(b))))
                throw new InvalidOperationException("A managed VISA open is pending, live or unresolved on a requested native board or unclassified alias.");
            if (NativeBoards.Union(copy).Take(257).Count() > 256) throw new InvalidOperationException("Native board declaration bound reached.");
            NativeBoards.UnionWith(copy);
            if (copy.Length != 0) _configurationSealed = true;
        }
    }

    public static IVisaBroker Guard(IVisaBroker broker)
    { ArgumentNullException.ThrowIfNull(broker); return broker is IHostClaimedVisaBroker ? broker : new GuardedVisaBroker(broker); }

    public static IVisaBroker RestrictToExplicitMock(IVisaBroker broker)
        => new ExplicitMockBroker(Guard(broker));

    private sealed class ExplicitMockBroker(IVisaBroker broker) : IVisaBroker, IHostClaimedVisaBroker
    {
        public Task<IVisaSession> OpenAsync(string resourceName, CancellationToken cancellationToken = default)
        {
            var address = ResolveOpenAddress(resourceName);
            if (!address.StartsWith("MOCK::", StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException($"Scripted execution requires an approved native route or an explicit MOCK resource. Unconfigured address '{address}'.");
            return broker.OpenAsync(address, cancellationToken);
        }
    }

    public static HostSessionClaim BeginManagedOpen(string address)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(address);
        if (address.Length > 1024) throw new ArgumentException("VISA address exceeds 1024 characters.", nameof(address));
        lock (Sync)
        {
            var target = Aliases.GetValueOrDefault(address, address);
            var (Board, Unclassified) = Classify(target);
            if ((Board is { } board && NativeBoards.Contains(board))
                || (Unclassified && NativeBoards.Count != 0))
            {
                throw new InvalidOperationException("Managed VISA cannot bypass a native-owned GPIB board; commission a canonical native route or an independent classified address.");
            }

            return Acquire(Managed, Board, Unclassified, target, native: false);
        }
    }

    public static HostSessionClaim BeginNativeOpen(string address)
    {
        lock (Sync)
        {
            address = ResolveOpenAddress(address);
            var (Board, Unclassified) = Classify(address);
            if (Board is not { } board || !NativeBoards.Contains(board))
                throw new InvalidOperationException("Native opens require a declared canonical GPIB board.");
            return Acquire(Native, board, false, address, native: true);
        }
    }
    private static HostSessionClaim Acquire(Dictionary<Guid, Claim> claims, uint? board, bool unclassified, string address, bool native)
    {
        var endpoint = CanonicalEndpoint(address);
        if (Endpoints.Count >= 4096) throw new InvalidOperationException("Host endpoint claim bound reached; resolve retained owners before opening more sessions.");
        if (Endpoints.ContainsKey(endpoint)) throw new InvalidOperationException("This physical endpoint already has a pending, live or unresolved owner.");
        var id = Guid.NewGuid(); Endpoints.Add(endpoint, id); _configurationSealed = true;
        claims.Add(id, new(board, unclassified, address, endpoint, "Pending"));
        return new(id, native, address);
    }

    /// <summary>Resolve only explicit host-approved aliases; other caller spelling is preserved for strict route validation.</summary>
    public static string ResolveOpenAddress(string address)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(address);
        if (address.Length > 1024) throw new ArgumentException("VISA address exceeds 1024 characters.", nameof(address));
        lock (Sync) return Aliases.GetValueOrDefault(address, address);
    }

    public static string CanonicalEndpoint(string address)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(address);
        if (address.Length > 1024) throw new ArgumentException("VISA address exceeds 1024 characters.", nameof(address));
        lock (Sync)
        {
            address = Aliases.GetValueOrDefault(address, address);
            return CanonicalDeclaredEndpoint(address);
        }
    }
    /// <summary>Pure physical key after explicit alias resolution. No global state.</summary>
    public static string CanonicalDeclaredEndpoint(string address)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(address);
        if (address.Length > 1024) throw new ArgumentException("VISA address exceeds 1024 characters.", nameof(address));
        var parts = address.Split("::", StringSplitOptions.None);
        if (TryGpib(parts, out var board, out var primary, out var secondary))
            return string.Create(CultureInfo.InvariantCulture, $"GPIB{board}::{primary}{(secondary is { } s ? "::" + s.ToString(CultureInfo.InvariantCulture) : "")}::INSTR");
        return address;
    }
    public static bool IsClassifiedDeclaredAddress(string address) => !Classify(address).Unclassified;

    private static (uint? Board, bool Unclassified) Classify(string address)
    {
        var parts = address.Split("::", StringSplitOptions.None);
        if (TryGpib(parts, out var board, out _, out _)) return (board, false);
        var prefix = parts[0];
        // Malformed GPIB-like spellings are never reclassified as a harmless non-GPIB resource.
        if (prefix.StartsWith("GPIB", StringComparison.OrdinalIgnoreCase)) return (null, true);
        foreach (var kind in new[] { "TCPIP", "USB", "ASRL", "VXI", "PXI", "MOCK" })
        {
            if (prefix.StartsWith(kind, StringComparison.OrdinalIgnoreCase)
                && prefix.AsSpan(kind.Length).IndexOfAnyExceptInRange('0', '9') < 0 && parts.Length >= 2)
            {
                return (null, false);
            }
        }

        return (null, true);
    }
    private static bool TryGpib(string[] parts, out uint board, out byte primary, out byte? secondary)
    {
        board = 0; primary = 0; secondary = null;
        if (parts.Length is not (3 or 4) || !parts[^1].Equals("INSTR", StringComparison.OrdinalIgnoreCase)
            || !parts[0].StartsWith("GPIB", StringComparison.OrdinalIgnoreCase)
            || !uint.TryParse(parts[0].AsSpan(4), NumberStyles.None, CultureInfo.InvariantCulture, out board)
            || !byte.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out primary) || primary > 30)
        {
            return false;
        }

        if (parts.Length == 4)
        {
            if (!byte.TryParse(parts[2], NumberStyles.None, CultureInfo.InvariantCulture, out var s) || s > 30) return false;
            secondary = s;
        }
        return true;
    }

    public sealed class HostSessionClaim
    {
        private readonly Guid _id; private readonly bool _native;
        internal HostSessionClaim(Guid id, bool native, string openAddress) { _id = id; _native = native; OpenAddress = openAddress; }
        /// <summary>The endpoint approved atomically with this claim; pass this exact address to the provider.</summary>
        public string OpenAddress { get; }
        private Dictionary<Guid, Claim> Claims => _native ? Native : Managed;
        public void MarkLive() => SetState("Live");
        public void MarkUnresolved() => SetState("Unresolved");
        private void SetState(string state)
        { lock (Sync) { if (Claims.TryGetValue(_id, out var claim)) Claims[_id] = claim with { State = state }; } }
        /// <summary>Call only after the underlying provider's actual close completed successfully.</summary>
        public void ReleaseAfterSuccessfulClose()
        {
            lock (Sync)
            {
                if (Claims.Remove(_id, out var claim) && Endpoints.GetValueOrDefault(claim.Canonical) == _id)
                    _ = Endpoints.Remove(claim.Canonical);
            }
        }
    }
}

internal interface IHostClaimedVisaBroker;
internal sealed class GuardedVisaBroker(IVisaBroker inner) : IVisaBroker, IHostClaimedVisaBroker
{
    public async Task<IVisaSession> OpenAsync(string resourceName, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var claim = HostBusOwnership.BeginManagedOpen(resourceName);
        try
        {
            var session = await inner.OpenAsync(claim.OpenAddress, cancellationToken).ConfigureAwait(false);
            claim.MarkLive();
            if (cancellationToken.IsCancellationRequested)
            {
                await session.DisposeAsync().ConfigureAwait(false); claim.ReleaseAfterSuccessfulClose();
                cancellationToken.ThrowIfCancellationRequested();
            }
            return VisaModeController.TrackSession(session, static () => { }, claim);
        }
        catch { claim.MarkUnresolved(); throw; }
    }
}
