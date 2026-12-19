using System.Security.Cryptography;
using System.Text.Json;
using HardwareTest.Core.Engine;
using HardwareTest.MachinePolicy;
using HardwareTest.OpenTap.Host;
using HardwareTest.OpenTap.Host.Worker;

namespace HardwareTest.Tests.OpenTap;

internal sealed class PhysicalAdmissionFixture : IDisposable
{
    private readonly ECDsa _signer = ECDsa.Create(ECCurve.NamedCurves.nistP256);

    private PhysicalAdmissionFixture(string root, string planPath, string sidecarPath)
    {
        var module = Path.Combine(root, "recording-interlock.module");
        var offlineLock = Path.Combine(root, "offline-bench-lock.json");
        File.WriteAllText(module, "recording station adapter fixture");
        File.WriteAllText(offlineLock, JsonSerializer.Serialize(new
        {
            files = new[]
            {
                new { path = Path.GetRelativePath(root, planPath).Replace('\\', '/'), sha256 = Hash(planPath) },
                new { path = Path.GetRelativePath(root, sidecarPath).Replace('\\', '/'), sha256 = Hash(sidecarPath) },
            },
        }));
        var document = new MachinePolicyDocument
        {
            Generation = 1,
            StationId = "fixture-station",
            StationMode = "mock-qualified",
            Backend = "recording-adapter",
            InstallationDirectory = Path.GetFullPath(root),
            ModulePath = Path.GetRelativePath(root, module),
            ModuleSha256 = Hash(module),
            OfflineLockSha256 = Hash(offlineLock),
            Signers =
            [
                new MachinePolicySigner
                {
                    Id = "fixture-signer",
                    Algorithm = "ECDSA-P256-SHA256",
                    PublicKey = Convert.ToBase64String(_signer.ExportSubjectPublicKeyInfo()),
                },
            ],
            Programs =
            [
                new MachineProgramApproval
                {
                    ProgramId = Path.GetFileNameWithoutExtension(planPath),
                    PlanPath = Path.GetRelativePath(root, planPath),
                    PlanSha256 = Hash(planPath),
                    SidecarSha256 = Hash(sidecarPath),
                },
            ],
        };
        PolicyPath = Path.Combine(root, OpenTapWorkerServer.FixtureMachinePolicyFileName);
        File.WriteAllText(PolicyPath,
            JsonSerializer.Serialize(document, PhysicalPolicyJsonContext.Default.MachinePolicyDocument));
        Policy = PhysicalAdmissionPolicy.LoadForTests(PolicyPath, root);
        Interlock = new RecordingInterlock(_signer);
    }

    internal string PolicyPath { get; }
    internal PhysicalPolicySnapshot Policy { get; }
    internal RecordingInterlock Interlock { get; }

    internal static PhysicalAdmissionFixture Create(string root, string planPath, string sidecarPath)
        => new(root, planPath, sidecarPath);

    public void Dispose() => _signer.Dispose();

    private static string Hash(string path)
        => Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path)));

    internal sealed class RecordingInterlock(ECDsa signer) : IPhysicalRunInterlock
    {
        private int _dispatches;
        private int _fallbacks;
        internal int Dispatches => Volatile.Read(ref _dispatches);
        internal int Fallbacks => Volatile.Read(ref _fallbacks);
        public bool IsArmed { get; set; } = true;
        public bool IsRecoveryConfirmed { get; set; } = true;
        internal bool TerminalSafe { get; set; } = true;
        internal bool WithdrawOnAcquire { get; set; }
        internal string? RecoveryInvalidation { get; private set; }
        public string StatusText => IsArmed ? "Recording adapter armed" : "Recording adapter unavailable";
        public IReadOnlyList<string> Channels { get; } = ["fixture-physical-enable"];
        public void SafeIdle() => _ = Interlocked.Increment(ref _fallbacks);
        public void InvalidateRecovery(string reason)
        {
            if (FailInvalidation) throw new InvalidOperationException("Fixture invalidation failed.");
            IsRecoveryConfirmed = false;
            RecoveryInvalidation = reason;
        }
        internal PhysicalRecoveryFeedback? LastFeedback { get; private set; }
        internal bool ReplayFeedback { get; set; }
        internal bool StallRecovery { get; set; }
        internal bool FailInvalidation { get; set; }
        public async Task<PhysicalRecoveryFeedback> ConfirmRecoveryAsync(PhysicalRecoveryChallenge challenge, CancellationToken token)
        {
            if (StallRecovery) await Task.Delay(Timeout.InfiniteTimeSpan, token);
            if (ReplayFeedback && LastFeedback is not null) return LastFeedback;
            return LastFeedback = new PhysicalRecoveryFeedback(challenge, IsRecoveryConfirmed);
        }
        public Task<IPhysicalRunLease> AcquireAsync(PhysicalRunChallenge challenge, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            return Task.FromResult(Acquire(challenge));
        }
        public IPhysicalRunLease Acquire(PhysicalRunChallenge challenge)
        {
            if (!IsArmed || !IsRecoveryConfirmed) throw new InvalidOperationException("Fixture adapter is not safe.");
            _ = Interlocked.Increment(ref _dispatches);
            return new Lease(this, signer.SignData(challenge.CanonicalBytes, HashAlgorithmName.SHA256), WithdrawOnAcquire);
        }

        private sealed class Lease(RecordingInterlock owner, byte[] signature, bool withdraw) : IPhysicalRunLease
        {
            private readonly CancellationTokenSource _withdrawal = CreateWithdrawal(withdraw);
            private bool _enabled = true;
            private static CancellationTokenSource CreateWithdrawal(bool withdraw)
            {
                var source = new CancellationTokenSource();
                if (withdraw) source.Cancel();
                return source;
            }
            public string SignerId => "fixture-signer";
            public byte[] Signature { get; } = signature;
            public CancellationToken Withdrawal => _withdrawal.Token;
            public bool IsPhysicalEnableAsserted => _enabled;
            public Task DisablePhysicalEnableAsync(CancellationToken cancellationToken)
            {
                cancellationToken.ThrowIfCancellationRequested();
                _enabled = false;
                return Task.CompletedTask;
            }
            public Task<bool> ConfirmTerminalSafeStateAsync(CancellationToken cancellationToken)
            {
                cancellationToken.ThrowIfCancellationRequested();
                _enabled = false;
                return Task.FromResult(owner.TerminalSafe);
            }
            public void Dispose() { _enabled = false; _withdrawal.Dispose(); }
        }
    }
}
