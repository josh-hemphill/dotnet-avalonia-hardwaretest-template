namespace HardwareTest.Core.Engine;

/// <summary>
/// Station adapter boundary for physical enable. Implementations own persistent recovery
/// latching; application settings and the Worker initialization message cannot clear it.
/// </summary>
public interface IPhysicalRunInterlock : ISafetyController
{
    /// Sample independent station feedback for this attempt, including after app or Worker restart.
    /// A stale observation or unresolved persistent latch must return Safe=false.
    Task<PhysicalRecoveryFeedback> ConfirmRecoveryAsync(PhysicalRecoveryChallenge challenge, CancellationToken token);
    void InvalidateRecovery(string reason);
    /// Persist a pending-use latch before asserting enable. Cancellation must withdraw enable.
    /// Release the latch only after matched safe terminal feedback or independent station recovery.
    Task<IPhysicalRunLease> AcquireAsync(PhysicalRunChallenge challenge, CancellationToken token);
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

public sealed record PhysicalRecoveryChallenge(string StationId, string SessionGeneration, string PolicyDigest,
    string Nonce, DateTimeOffset ExpiresAt);
public sealed record PhysicalRecoveryFeedback(PhysicalRecoveryChallenge Challenge, bool Safe);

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
