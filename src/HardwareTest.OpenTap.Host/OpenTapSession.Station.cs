using System.Globalization;
using HardwareTest.OpenTap.Plugins.Basic;
using OpenTap;

namespace HardwareTest.OpenTap.Host;

public sealed partial class OpenTapSession
{
    public bool TrySetStepEnabled(string stepPath, bool enabled)
    {
        lock (_sync)
        {
            if (IsExecuting || _editingPlan) return false;
            using var edit = EnterPlanEdit_NoLock();

            var step = FindStepByPath(stepPath);
            if (step is null) return false;
            if (OpenTapStepKinds.SupportsRunGuard(step))
            {
                if (!enabled || !step.Enabled) return false;
            }
            else
            {
                step.Enabled = enabled;
                _planGeneration = checked(_planGeneration + 1);
                InvalidateRunChallenge();
            }
            ClearReferencePreparation();
            RefreshTreeSettings();
            return true;
        }
    }

    public bool TrySetAcquireSettings(string stepPath, int? sampleCount, int? intervalMs)
    {
        lock (_sync)
        {
            if (IsExecuting || _editingPlan) return false;
            using var edit = EnterPlanEdit_NoLock();

            if (FindStepByPath(stepPath) is not AcquireVoltageStep acquire
                || !BasicExecutionLimits.IsValidAcquisition(
                    sampleCount ?? acquire.SampleCount,
                    intervalMs ?? acquire.IntervalMs))
            {
                return false;
            }

            var ok = true;
            if (sampleCount.HasValue)
            {
                ok &= TrySetParameterForStepPath(stepPath, nameof(AcquireVoltageStep.SampleCount), sampleCount.Value.ToString(CultureInfo.InvariantCulture), currentEdit: true);
            }

            if (intervalMs.HasValue)
            {
                ok &= TrySetParameterForStepPath(stepPath, nameof(AcquireVoltageStep.IntervalMs), intervalMs.Value.ToString(CultureInfo.InvariantCulture), currentEdit: true);
            }

            return ok;
        }
    }

    public bool TrySetMeanGteThreshold(string stepPath, double threshold)
    {
        lock (_sync)
        {
            if (IsExecuting || _editingPlan) return false;
            using var edit = EnterPlanEdit_NoLock();
            if (FindStepByPath(stepPath) is not MeanGteStep) return false;
            return TrySetParameterForStepPath(stepPath, nameof(MeanGteStep.Threshold), threshold.ToString(CultureInfo.InvariantCulture), currentEdit: true);
        }
    }

    public IReadOnlyList<OpenTapParameterInfo> EnumerateParameters(
        OpenTapParameterScope scope,
        string? stepPath = null,
        bool includeReadOnly = false,
        OpenTapParameterListing listing = OpenTapParameterListing.StationOverrides)
    {
        using var read = TryEnterPlanRead() ?? throw new InvalidOperationException("The plan is owned by an execution, read or edit.");
        if (_plan is null)
        {
            return [];
        }

        if (scope == OpenTapParameterScope.Plan)
        {
            return OpenTapParameterBridge.Enumerate(
                _plan,
                "plan",
                stepId: null,
                stepPath: null,
                includeReadOnly,
                listing);
        }

        var step = FindStepByPath(stepPath ?? string.Empty);
        if (step is null)
        {
            return [];
        }

        var node = OpenTapStepTree.FindNode(_stepTree, step.Id.ToString());
        return OpenTapParameterBridge.Enumerate(
            step,
            step.Id.ToString(),
            step.Id.ToString(),
            node?.Path ?? stepPath,
            includeReadOnly,
            listing);
    }

    public bool TryGetParameter(string memberKey, out string? value)
    {
        value = null;
        using var read = TryEnterPlanRead();
        if (read is null) return false;
        if (!TryResolveOwner(memberKey, out var owner, out var memberName))
        {
            return false;
        }

        return OpenTapParameterBridge.TryGet(owner, memberName, out value);
    }

    public bool TrySetParameter(string memberKey, string value)
    {
        lock (_sync)
        {
            if (IsExecuting || _editingPlan) return false;
            using var edit = EnterPlanEdit_NoLock();
            return TrySetParameterUnderEdit(memberKey, value);
        }
    }
    private bool TrySetParameterUnderEdit(string memberKey, string value)
    {
        if (!TryResolveOwner(memberKey, out var owner, out var memberName))
        {
            return false;
        }

        var ok = OpenTapParameterBridge.TrySet(owner, memberName, value, out var refreshTree);
        if (ok)
        {
            _planGeneration = checked(_planGeneration + 1);
            InvalidateRunChallenge();
        }
        if (ok || refreshTree) ClearReferencePreparation();
        if (refreshTree) RefreshTreeSettings();
        return ok;
    }

    private bool TrySetParameterForStepPath(string stepPath, string memberName, string value, bool currentEdit = false)
    {
        var step = FindStepByPath(stepPath);
        if (step is null)
        {
            return false;
        }

        return currentEdit ? TrySetParameterUnderEdit(OpenTapParameterBridge.FormatStepMemberKey(step.Id.ToString(), memberName), value)
            : TrySetParameter(OpenTapParameterBridge.FormatStepMemberKey(step.Id.ToString(), memberName), value);
    }

    private bool TryResolveOwner(string memberKey, out object owner, out string memberName)
    {
        owner = null!;
        memberName = string.Empty;
        if (_plan is null || !OpenTapParameterBridge.TryParseMemberKey(memberKey, out var ownerKey, out memberName))
        {
            return false;
        }

        if (string.Equals(ownerKey, "plan", StringComparison.OrdinalIgnoreCase))
        {
            owner = _plan;
            return true;
        }

        var step = OpenTapStepTree.Flatten(_plan).FirstOrDefault(s =>
            string.Equals(s.Id.ToString(), ownerKey, StringComparison.OrdinalIgnoreCase));
        if (step is null)
        {
            return false;
        }

        owner = step;
        return true;
    }

    public bool TryGetStepConditionSummary(string stepPath, out string? summary)
    {
        using var read = TryEnterPlanRead();
        if (read is null) { summary = null; return false; }
        summary = null;
        var step = FindStepByPath(stepPath);
        if (step is null)
        {
            return false;
        }

        var parts = new List<string>();
        switch (step)
        {
            case MeanGteStep mean:
                parts.Add($"Mean ≥ {mean.Threshold}");
                parts.Add($"Samples={mean.SampleCount}");
                parts.Add($"Enabled={mean.Enabled}");
                break;
            case AcquireVoltageStep acquire:
                parts.Add($"Samples={acquire.SampleCount}");
                parts.Add($"IntervalMs={acquire.IntervalMs}");
                parts.Add($"Enabled={acquire.Enabled}");
                break;
            default:
                parts.Add($"Enabled={step.Enabled}");
                break;
        }

        summary = string.Join(", ", parts);
        return true;
    }

    public bool TryBindSlotResource(string slotName, string resource)
    {
        if (IsExecuting)
        {
            return false;
        }

        lock (_sync)
        {
            if (IsExecuting || _editingPlan) return false;
            using var edit = EnterPlanEdit_NoLock();
            var bound = TryBindSlotResource_NoLock(slotName, resource);
            if (bound)
            {
                _stationGeneration = checked(_stationGeneration + 1);
                InvalidateRunChallenge();
                ClearReferencePreparation();
            }
            return bound;
        }
    }

    private bool TryBindSlotResource_NoLock(string slotName, string resource)
    {
        if (string.IsNullOrWhiteSpace(slotName) || string.IsNullOrWhiteSpace(resource))
        {
            return false;
        }

        var slot = _slots.FirstOrDefault(s => string.Equals(s.Name, slotName, StringComparison.OrdinalIgnoreCase));
        var instr = _instruments.FirstOrDefault(i =>
                        string.Equals(string.IsNullOrWhiteSpace(i.Name) ? i.GetType().Name : i.Name, slotName, StringComparison.OrdinalIgnoreCase));
        if (slot is null || instr is null || !string.IsNullOrEmpty(slot.StationSerialSlot))
        {
            return false;
        }

        var trimmed = resource.Trim();
        var overrides = new Dictionary<string, string>(_stationSlotAddresses, StringComparer.OrdinalIgnoreCase) { [slotName] = trimmed };
        List<OpenTapInstrumentSlot> slots;
        try { slots = DescribeStationSlots_NoLock(overrides); }
        catch (ArgumentException) { return false; }
        // Description can succeed with a blocking issue, for example a
        // read-only address. Never publish a binding we already know will fail.
        var candidates = slots.Where(item => string.Equals(item.Name, slotName, StringComparison.OrdinalIgnoreCase))
            .Take(2).ToArray();
        if (candidates.Length != 1 || !string.IsNullOrWhiteSpace(candidates[0].ConfigurationIssue)) return false;
        _stationSlotAddresses = System.Collections.Frozen.FrozenDictionary.ToFrozenDictionary(overrides, StringComparer.OrdinalIgnoreCase);
        _slots = slots;
        Raise(nameof(InstrumentSlots));

        return true;
    }

}
