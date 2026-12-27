using System.ComponentModel;
using System.Globalization;
using System.Numerics;
using HardwareTest.OpenTap.Plugins.Basic;
using OpenTap;

namespace HardwareTest.OpenTap.Host;

/// TypeData-backed enumeration and get/set for plan/step settings (skip resources).
internal static class OpenTapParameterBridge
{
    private static readonly HashSet<string> SkippedMemberNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "Id",
        "Name",
        "TypeName",
        "ChildTestSteps",
        "Parent",
        "Results",
        "EnabledChildSteps",
        "Version",
        "PlanRun",
        "StepRun",
        "Rules",
        "Error",
        "BreakConditions",
        "ForwardedMembers",
        "OpenTap.Visibility",
        "OpenTap.Description",
        "IsReadOnly",
        "Verdict",
    };

    public static string FormatStepMemberKey(string stepId, string memberName)
        => OpenTapParameterInfo.FormatStepMemberKey(stepId, memberName);

    public static string FormatPlanMemberKey(string memberName)
        => OpenTapParameterInfo.FormatPlanMemberKey(memberName);

    public static bool TryParseMemberKey(string memberKey, out string ownerKey, out string memberName)
        => OpenTapParameterInfo.TryParseMemberKey(memberKey, out ownerKey, out memberName);

    public static IReadOnlyList<OpenTapParameterInfo> Enumerate(
        object owner,
        string memberKeyPrefix,
        string? stepId,
        string? stepPath,
        bool includeReadOnly,
        OpenTapParameterListing listing = OpenTapParameterListing.StationOverrides)
    {
        var typeData = TypeData.GetTypeData(owner);
        var list = new List<OpenTapParameterInfo>();
        foreach (var member in typeData.GetMembers())
        {
            if (!TryDescribe(member, owner, out var kind, out var displayName, out var group, out var isExternal, out var readOnly, out var isMixinEmbedded))
            {
                continue;
            }

            if (readOnly && !includeReadOnly)
            {
                continue;
            }

            var role = ClassifyRole(owner, member.Name);
            if (listing == OpenTapParameterListing.StationOverrides
                && role != OpenTapParameterRole.StationOverride)
            {
                continue;
            }

            object? raw = null;
            try
            {
                raw = member.Readable ? member.GetValue(owner) : null;
            }
            catch
            {
                continue;
            }

            list.Add(new OpenTapParameterInfo
            {
                MemberKey = $"{memberKeyPrefix}/{member.Name}",
                DisplayName = displayName,
                Group = group,
                Kind = kind,
                Value = FormatValue(raw, kind),
                IsExternal = isExternal,
                IsReadOnly = readOnly,
                IsMixinEmbedded = isMixinEmbedded,
                Role = role,
                StepId = stepId,
                StepPath = stepPath,
            });
        }

        return list
            .OrderBy(p => p.IsMixinEmbedded ? 1 : 0)
            .ThenBy(p => p.Group ?? string.Empty, StringComparer.OrdinalIgnoreCase)
            .ThenBy(p => p.DisplayName, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    /// Interaction steps collect values at run time via <see cref="IStepRuntime.RequestInteraction"/>;
    /// their Message/field-label properties are prompt schema, not station overrides.
    private static OpenTapParameterRole ClassifyRole(object owner, string memberName)
    {
        if (owner is not (OperatorInputStep or OperatorPromptStep or PhysicalInterventionStep or TimedWaitStep))
        {
            return OpenTapParameterRole.StationOverride;
        }

        return string.Equals(memberName, nameof(ITestStep.Enabled), StringComparison.OrdinalIgnoreCase)
            ? OpenTapParameterRole.StationOverride
            : OpenTapParameterRole.OperatorPromptSchema;
    }

    public static bool TryGet(object owner, string memberName, out string? value)
    {
        value = null;
        var member = TypeData.GetTypeData(owner).GetMember(memberName);
        if (member is null || !member.Readable)
        {
            return false;
        }

        if (!TryDescribe(member, owner, out var kind, out _, out _, out _, out _, out _))
        {
            return false;
        }

        try
        {
            value = FormatValue(member.GetValue(owner), kind);
            return true;
        }
        catch
        {
            return false;
        }
    }

    public static bool TrySet(object owner, string memberName, string value, out bool refreshTree)
    {
        refreshTree = false;
        var member = TypeData.GetTypeData(owner).GetMember(memberName);
        if (member is null || !member.Writable)
        {
            return false;
        }

        if (!TryDescribe(member, owner, out var kind, out _, out _, out _, out var readOnly, out _))
        {
            return false;
        }

        if (readOnly)
        {
            // Older stations saved every writable field, including unchanged
            // guard settings. Accept only direct no-ops, never a forwarded
            // value whose other targets might differ. Do not invoke a setter.
            if (member is IParameterMemberData) return false;
            return member.Name switch
            {
                nameof(ITestStep.Enabled) => owner is ITestStep step
                    && bool.TryParse(value, out var enabled) && enabled == step.Enabled,
                nameof(Plugins.Instruments.IRegisteredDeviceOperationStep.Operation) =>
                    owner is Plugins.Instruments.IRegisteredDeviceOperationStep operation && operation.Operation == value,
                _ => false
            };
        }

        // A station may leave a wait out, but not shorten or reword the one the author wrote. A
        // plan-level parameter is different: the author forwarded it on purpose.
        if (owner is TimedWaitStep && member is not IParameterMemberData
            && ClassifyRole(owner, member.Name) != OpenTapParameterRole.StationOverride)
        {
            return false;
        }

        if (!TryParseValue(value, kind, member.TypeDescriptor, out var parsed)
            || AnyTarget(owner, member, (source, target) => InvalidMeasurement(source, target.Name, parsed)))
        {
            return false;
        }

        try
        {
            // A forwarded edit can rename or toggle multiple steps. Even a
            // failing setter may already have changed an earlier target.
            refreshTree = member is IParameterMemberData || member.Name == nameof(ITestStep.Enabled);
            member.SetValue(owner, parsed);
            return true;
        }
        catch
        {
            return false;
        }
    }

    // Apply the Basic measurement constraints to the actual destination,
    // even if the operator sees a renamed or multiply forwarded parameter.
    private static bool InvalidMeasurement(object? source, string name, object? value)
        => (source, name) switch
        {
            (AcquireVoltageStep acquire, nameof(AcquireVoltageStep.SampleCount))
                => value is not int count || !BasicExecutionLimits.IsValidAcquisition(count, acquire.IntervalMs),
            (MeanGteStep, nameof(MeanGteStep.SampleCount))
                => value is not int count || !BasicExecutionLimits.IsValidSampleCount(count),
            (BitSweepAcquireStep sweep, nameof(BitSweepAcquireStep.BitCount))
                => value is not int count || !BasicExecutionLimits.IsValidAcquisition(count, sweep.IntervalMs),
            (AcquireVoltageStep acquire, nameof(AcquireVoltageStep.IntervalMs))
                => value is not int interval || !BasicExecutionLimits.IsValidAcquisition(acquire.SampleCount, interval),
            (BitSweepAcquireStep sweep, nameof(BitSweepAcquireStep.IntervalMs))
                => value is not int interval || !BasicExecutionLimits.IsValidAcquisition(sweep.BitCount, interval),
            (PublishSeriesComplianceStep, nameof(PublishSeriesComplianceStep.IntervalMs))
                => value is not int interval || !BasicExecutionLimits.IsValidInterval(interval),
            (TimedWaitStep, nameof(TimedWaitStep.DurationSeconds))
                => value is not double seconds || !BasicExecutionLimits.IsValidWait(seconds),
            (RepeatLoopStep, nameof(RepeatLoopStep.Count))
                => value is not int count || !BasicExecutionLimits.IsValidRepeatCount(count),
            (AcquireVoltageStep or BitSweepAcquireStep, nameof(AcquireVoltageStep.DwellLimitMs)) => value is not (double and >= 0),
            (AcquireVoltageStep or BitSweepAcquireStep, nameof(AcquireVoltageStep.SeriesCompliance))
                => value is not string mode || !SeriesComplianceModes.Choices.Contains(mode, StringComparer.OrdinalIgnoreCase),
            _ => false
        };

    private static bool IsGuard(object? source, IMemberData target)
        => source is ITestStep step && target.Name switch
        {
            nameof(ITestStep.Enabled) or nameof(ITestStep.Name) => OpenTapStepKinds.SupportsRunGuard(step),
            nameof(Plugins.Instruments.IRegisteredDeviceOperationStep.Operation) =>
                step is Plugins.Instruments.IRegisteredDeviceOperationStep && OpenTapStepKinds.IsRunGuard(step),
            _ => false
        };

    // Resolve every destination before a setter can mutate the first target.
    private static bool AnyTarget(object? owner, IMemberData member, Func<object?, IMemberData, bool> matches)
    {
        if (matches(owner, member)) return true;
        if (member is not IParameterMemberData root) return false;
        var visited = new HashSet<IParameterMemberData>(ReferenceEqualityComparer.Instance);
        var pending = new Stack<IParameterMemberData>();
        pending.Push(root);
        while (pending.TryPop(out var parameter))
        {
            if (!visited.Add(parameter)) continue;
            foreach (var (source, target) in parameter.ParameterizedMembers)
            {
                if (matches(source, target)) return true;
                if (target is IParameterMemberData next) pending.Push(next);
            }
        }
        return false;
    }

    private static bool TryDescribe(
        IMemberData member,
        object? owner,
        out OperatorInteractionFieldKind kind,
        out string displayName,
        out string? group,
        out bool isExternal,
        out bool readOnly,
        out bool isMixinEmbedded)
    {
        kind = OperatorInteractionFieldKind.String;
        displayName = member.Name;
        group = null;
        isExternal = member is IParameterMemberData;
        readOnly = !member.Writable;
        isMixinEmbedded = IsMixinEmbeddedMember(member, owner);

        if (string.IsNullOrWhiteSpace(member.Name) || SkippedMemberNames.Contains(member.Name))
        {
            return false;
        }

        // Skip the mixin container itself; EmbedProperties flattens child settings onto the owner.
        if (member is MixinMemberData)
        {
            return false;
        }

        if (!member.Readable)
        {
            return false;
        }

        foreach (var attr in member.Attributes)
        {
            var attrName = attr.GetType().Name;
            if (attrName is "AnnotationIgnoreAttribute" or "SettingsIgnoreAttribute")
            {
                return false;
            }

            switch (attr)
            {
                case BrowsableAttribute { Browsable: false }:
                    return false;
                case DisplayAttribute display:
                    if (!string.IsNullOrWhiteSpace(display.Name))
                    {
                        displayName = display.Name;
                    }

                    if (display.Group is { Length: > 0 })
                    {
                        group = string.Join(
                            " / ",
                            display.Group.Distinct(StringComparer.OrdinalIgnoreCase));
                    }

                    break;
            }
        }

        if (string.IsNullOrWhiteSpace(group) && isMixinEmbedded)
        {
            var dot = member.Name.IndexOf('.');
            group = dot > 0 ? member.Name[..dot] : "Mixin";
        }

        if (!TryMapKind(member.TypeDescriptor, out kind))
        {
            return false;
        }

        readOnly |= AnyTarget(owner, member, IsGuard);
        return true;
    }

    private static bool IsMixinEmbeddedMember(IMemberData member, object? owner)
    {
        if (member is MixinMemberData)
        {
            return true;
        }

        if (member.Name.Contains('.', StringComparison.Ordinal))
        {
            return true;
        }

        if (owner is null || member.DeclaringType is null)
        {
            return false;
        }

        var ownerType = TypeData.GetTypeData(owner);
        if (ReferenceEquals(member.DeclaringType, ownerType))
        {
            return false;
        }

        // Embedded mixin properties often declare on the mixin type, not the step CLR type.
        var ownerClr = (ownerType as TypeData)?.Load();
        var declaringClr = (member.DeclaringType as TypeData)?.Load();
        if (ownerClr is not null && declaringClr is not null && !ownerClr.IsAssignableFrom(declaringClr)
            && declaringClr != ownerClr)
        {
            return typeof(IMixin).IsAssignableFrom(declaringClr)
                   || declaringClr.Namespace?.Contains("Mixins", StringComparison.OrdinalIgnoreCase) == true
                   || member.Attributes.Any(a => a is EmbedPropertiesAttribute);
        }

        return false;
    }

    private static bool TryMapKind(ITypeData? typeDescriptor, out OperatorInteractionFieldKind kind)
    {
        kind = OperatorInteractionFieldKind.String;
        if (typeDescriptor is null)
        {
            return false;
        }

        var type = (typeDescriptor as TypeData)?.Load() ?? ResolveClrType(typeDescriptor.Name);
        if (type is null)
        {
            return false;
        }

        type = Nullable.GetUnderlyingType(type) ?? type;
        if (type == typeof(bool))
        {
            kind = OperatorInteractionFieldKind.Boolean;
            return true;
        }

        if (type == typeof(string))
        {
            kind = OperatorInteractionFieldKind.String;
            return true;
        }

        if (type == typeof(int) || type == typeof(long) || type == typeof(short) || type == typeof(byte)
            || type == typeof(float) || type == typeof(double) || type == typeof(decimal))
        {
            kind = OperatorInteractionFieldKind.Number;
            return true;
        }

        return false;
    }

    private static Type? ResolveClrType(string typeName)
    {
        if (string.IsNullOrWhiteSpace(typeName))
        {
            return null;
        }

        return Type.GetType(typeName, throwOnError: false)
               ?? Type.GetType($"System.{typeName}", throwOnError: false);
    }

    private static string FormatValue(object? value, OperatorInteractionFieldKind kind)
        => value switch
        {
            null => string.Empty,
            bool b => b ? "true" : "false",
            IFormattable f when kind == OperatorInteractionFieldKind.Number
                => f.ToString(null, CultureInfo.InvariantCulture) ?? string.Empty,
            _ => Convert.ToString(value, CultureInfo.InvariantCulture) ?? string.Empty,
        };

    private static bool TryParseValue(string text, OperatorInteractionFieldKind kind, ITypeData? typeDescriptor, out object? parsed)
    {
        parsed = null;
        var type = (typeDescriptor as TypeData)?.Load() ?? ResolveClrType(typeDescriptor?.Name ?? string.Empty);
        type = type is null ? null : Nullable.GetUnderlyingType(type) ?? type;

        switch (kind)
        {
            case OperatorInteractionFieldKind.Boolean:
                if (!bool.TryParse(text, out var b))
                {
                    return false;
                }

                parsed = b;
                return true;
            case OperatorInteractionFieldKind.Number:
                // Parse in the actual destination type. A double fallback can
                // truncate counts, overflow integers or install NaN as a limit.
                if (text.Contains('\0')) return false;
                if (type == typeof(byte)) return TryNumber<byte>(text, out parsed);
                if (type == typeof(short)) return TryNumber<short>(text, out parsed);
                if (type == typeof(int)) return TryNumber<int>(text, out parsed);
                if (type == typeof(long)) return TryNumber<long>(text, out parsed);
                if (type == typeof(float)) return TryNumber<float>(text, out parsed);
                if (type == typeof(double)) return TryNumber<double>(text, out parsed);
                return type == typeof(decimal) && TryNumber<decimal>(text, out parsed);
            default:
                parsed = text;
                return true;
        }
    }

    private static bool TryNumber<T>(string text, out object? parsed) where T : struct, INumberBase<T>
    {
        parsed = null;
        if (!T.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var number) || !T.IsFinite(number))
            return false;
        parsed = number;
        return true;
    }
}
