using System.Security.Cryptography;
using System.Text;
using HardwareTest.Core.Runs;
using HardwareTest.MachinePolicy;
using HardwareTest.OpenTap.Host.Worker;
using HardwareTest.OpenTap.Plugins.Basic;
using OpenTap;

namespace HardwareTest.OpenTap.Host;

public sealed partial class OpenTapSession
{
    private readonly string _physicalSessionGeneration = Guid.NewGuid().ToString("N");
    private WorkerRunChallenge? _pendingPhysicalChallenge;
    private WorkerRunPermit? _controlPermit;

    internal void ReceiveControlPermit(WorkerRunPermit permit)
    {
        lock (_sync)
        {
            if (_controlPermit is not null || _pendingPhysicalChallenge is not { } pending ||
                permit.Challenge?.Nonce != pending.Nonce || permit.Challenge.SessionGeneration != _physicalSessionGeneration ||
                pending.ExpiresAtUnixMilliseconds <= _clock.UtcNow.ToUnixTimeMilliseconds())
            {
                throw new InvalidOperationException("A current single-use readiness challenge is required.");
            }

            _controlPermit = permit;
        }
    }

    internal WorkerPrepareRunResult PrepareRunChallenge(string runId, string? selectionPath, bool includeCleanup,
        IReadOnlyList<string>? stepPaths = null)
    {
        if (!PlanExecutionAdmission.RequiresPhysicalAdmission(_settings))
            return new() { Required = false };
        if (string.IsNullOrWhiteSpace(runId)) throw new InvalidDataException("Physical run challenge requires a run ID.");

        lock (_sync)
        {
            if (_runGate != 0 || _editingPlan) throw new InvalidOperationException("Cannot prepare physical enable during a run or plan edit.");
            var plan = _plan ?? throw new InvalidOperationException("Load a plan before preparing physical enable.");
            var admission = _executionAdmission ?? throw new InvalidOperationException("Reload the plan before preparing physical enable.");
            var policy = _machinePolicy();
            OpenTapDiagnosticSelection? diagnostic = null;
            var diagnosticDigest = stepPaths is null ? null
                : DescribeRun(selectionPath, includeCleanup, stepPaths, out diagnostic).Evidence.EffectiveMaskSha256;
            var intent = RunIntent(selectionPath, includeCleanup, diagnosticDigest);
            var selectionDigest = diagnostic is null ? EffectiveSelectionDigest(plan, selectionPath, includeCleanup)
                : PlanExecutionAdmission.SelectionDigest(plan, step => diagnostic.EnabledIds.Contains(step.Id.ToString()));
            var current = admission.ValidateBeforeExecution(plan, _settings, _dutIdentity, policy,
                _planGeneration, _stationGeneration, selectionDigest);
            var now = _clock.UtcNow;
            var challenge = new WorkerRunChallenge
            {
                SessionGeneration = _physicalSessionGeneration,
                RunId = runId,
                Intent = intent,
                Nonce = Convert.ToHexString(RandomNumberGenerator.GetBytes(32)),
                IssuedAtUnixMilliseconds = now.ToUnixTimeMilliseconds(),
                ExpiresAtUnixMilliseconds = now.AddSeconds(15).ToUnixTimeMilliseconds(),
                StationId = policy.Policy.StationId,
                PolicyDigest = current.PolicyDigest,
                BindingDigest = PhysicalBindingDigest(current, intent),
            };
            _controlPermit = null;
            _pendingPhysicalChallenge = challenge; // Replacement revokes the previous nonce.
            return new() { Required = true, Challenge = challenge };
        }
    }

    private void ConsumeRunPermit(FinalPlanAdmission admission, string runId, RunSelectionEvidence selection, WorkerRunPermit? permit)
    {
        if (!PlanExecutionAdmission.RequiresPhysicalAdmission(_settings))
        {
            if (permit is not null) throw new InvalidOperationException("Mock-only execution cannot consume a physical permit.");
            return;
        }

        permit ??= Interlocked.Exchange(ref _controlPermit, null);
        var pending = Interlocked.Exchange(ref _pendingPhysicalChallenge, null)
            ?? throw new InvalidOperationException("Physical execution requires a fresh single-use readiness challenge.");
        if (permit?.Challenge is null || permit.Signature.Length == 0)
            throw new InvalidOperationException("Physical execution requires signed current safe-state feedback.");
        var supplied = permit.Challenge;
        var now = _clock.UtcNow.ToUnixTimeMilliseconds();
        var intent = RunIntent(selection.StepPath, selection.IncludeCleanup,
            selection.Roots is null ? null : selection.EffectiveMaskSha256);
        if (now < pending.IssuedAtUnixMilliseconds || now > pending.ExpiresAtUnixMilliseconds
            || pending.ExpiresAtUnixMilliseconds - pending.IssuedAtUnixMilliseconds > 15_000
            || runId != pending.RunId || intent != pending.Intent
            || !pending.CanonicalBytes().AsSpan().SequenceEqual(supplied.CanonicalBytes()))
        {
            throw new InvalidOperationException("Physical readiness permit is expired, replaced, or bound to another run selection.");
        }

        var expectedBinding = PhysicalBindingDigest(admission, intent);
        if (!FixedAscii(expectedBinding, pending.BindingDigest))
            throw new InvalidOperationException("Physical readiness permit does not match current plan, station, DUT, identity, or policy state.");

        var policy = _machinePolicy();
        policy = policy.Revalidate();
        if (!FixedAscii(policy.Digest, pending.PolicyDigest) || pending.StationId != policy.Policy.StationId)
            throw new InvalidOperationException("Physical readiness permit names a stale or different machine policy.");
        var signer = policy.Policy.Signers.SingleOrDefault(item => !item.Revoked
            && string.Equals(item.Id, permit.SignerId, StringComparison.Ordinal))
            ?? throw new InvalidOperationException("Physical readiness permit signer is not currently approved.");
        try
        {
            using var key = ECDsa.Create();
            key.ImportSubjectPublicKeyInfo(Convert.FromBase64String(signer.PublicKey), out _);
            if (!key.VerifyData(pending.CanonicalBytes(), permit.Signature, HashAlgorithmName.SHA256))
                throw new InvalidOperationException("Physical readiness permit signature is invalid.");
        }
        catch (Exception error) when (error is FormatException or CryptographicException)
        { throw new InvalidOperationException("Physical readiness permit signer key is invalid.", error); }
    }

    private string PhysicalBindingDigest(FinalPlanAdmission admission, string intent)
    {
        var identity = _dutIdentity;
        var station = string.Join("\n", _stationSlotAddresses.OrderBy(item => item.Key, StringComparer.OrdinalIgnoreCase)
            .Select(item => item.Key.ToUpperInvariant() + "=" + item.Value));
        var fields = identity is null ? string.Empty : string.Join("\n", identity.SessionFields
            .OrderBy(item => item.Key, StringComparer.OrdinalIgnoreCase)
            .Select(item => item.Key.ToUpperInvariant() + "=" + item.Value.GetRawText()));
        var text = string.Join("\n", admission.ProgramId, admission.PlanSha256 ?? "built-in",
            admission.SidecarSha256 ?? "built-in", admission.PolicyDigest,
            admission.PlanGeneration, admission.StationGeneration, admission.SelectionDigest, intent, station,
            identity?.Serial ?? string.Empty, identity?.PartNumber ?? string.Empty,
            identity?.Revision ?? string.Empty, identity?.Family ?? string.Empty,
            identity?.OperatorName ?? string.Empty, fields);
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text)));
    }

    private static string RunIntent(string? selectionPath, bool includeCleanup, string? diagnosticDigest)
        => diagnosticDigest is not null ? $"diagnostic:{diagnosticDigest}"
            : selectionPath is null ? "full" : $"selected:{selectionPath}:{(includeCleanup ? 1 : 0)}";

    private string EffectiveSelectionDigest(TestPlan plan, string? selectionPath, bool includeCleanup)
    {
        if (selectionPath is null) return PlanExecutionAdmission.SelectionDigest(plan);
        // Use the same plan identity as dispatch, even if a display row has been replaced.
        var id = DescribeRun(selectionPath, includeCleanup, null, out _).Evidence.StepId;
        var selected = id is null ? null : FindStepById(id);
        if (selected is null || !PlanDeviceOverlay.IsEnabled(selected))
            throw new InvalidOperationException($"Enabled step not found: {selectionPath}");
        var steps = OpenTapStepTree.Flatten(plan).ToArray();
        var effective = steps.ToDictionary(step => step, PlanDeviceOverlay.IsEnabled, (IEqualityComparer<ITestStep>)ReferenceEqualityComparer.Instance);
        var cleanup = PlanExecutionAdmission.IncludeCleanup(includeCleanup, _settings)
            ? steps.Where(step => OpenTapStepKinds.IsSafeShutdown(step) && effective[step]).ToArray()
            : [];
        var guards = steps.OfType<RequireOperatorReferenceAcceptanceStep>().ToArray();
        return PlanExecutionAdmission.SelectionDigest(plan, step =>
            (effective[step] && (OpenTapStepTree.IsInSubtree(step, selected)
                || OpenTapStepTree.IsAncestorOf(step, selected)))
            || cleanup.Any(candidate => ReferenceEquals(step, candidate) || OpenTapStepTree.IsAncestorOf(step, candidate))
            || guards.Any(guard => ReferenceEquals(step, guard) || OpenTapStepTree.IsAncestorOf(step, guard)));
    }

    private static bool FixedAscii(string left, string right)
        => left.Length == right.Length && CryptographicOperations.FixedTimeEquals(
            Encoding.ASCII.GetBytes(left.ToUpperInvariant()), Encoding.ASCII.GetBytes(right.ToUpperInvariant()));

    private void InvalidateRunChallenge()
    {
        _ = Interlocked.Exchange(ref _pendingPhysicalChallenge, null);
        _ = Interlocked.Exchange(ref _controlPermit, null);
    }

    internal void InvalidatePreparedRun() => InvalidateRunChallenge();
}
