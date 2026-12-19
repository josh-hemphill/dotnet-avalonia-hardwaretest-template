namespace HardwareTest.Core.Engine;

/// <summary>
/// Station adapter boundary for physical enable. Implementations own persistent recovery
/// latching; application settings and the Worker initialization message cannot clear it.
/// </summary>
public interface IPhysicalRunInterlock : ISafetyController
{
    bool IsRecoveryConfirmed { get; }
    void InvalidateRecovery(string reason);
    IPhysicalRunLease Acquire(PhysicalRunChallenge challenge);
}

/// <summary>
/// Implemented by the one administrator-provisioned managed interlock module named by machine policy.
/// The factory receives policy identity, never mutable application settings.
/// </summary>
public interface IPhysicalRunInterlockFactory
{
    string Backend { get; }
    IPhysicalRunInterlock Create(MachineInterlockConfiguration configuration);
}

public sealed record MachineInterlockConfiguration(string StationId, long PolicyGeneration,
    string PolicyDigest, string ModulePath);

public sealed record PhysicalRunChallenge(string StationId, string Nonce,
    DateTimeOffset ExpiresAt, byte[] CanonicalBytes);

/// <summary>The parent retains this lease until matched terminal safe-state feedback.</summary>
public interface IPhysicalRunLease : IDisposable
{
    string SignerId { get; }
    byte[] Signature { get; }
    CancellationToken Withdrawal { get; }
    bool IsPhysicalEnableAsserted { get; }
    Task DisablePhysicalEnableAsync(CancellationToken cancellationToken);
    /// Completes only after independent matched terminal feedback; implementations must
    /// honor cancellation so the parent can bound uncertain station retirement.
    Task<bool> ConfirmTerminalSafeStateAsync(CancellationToken cancellationToken);
}
