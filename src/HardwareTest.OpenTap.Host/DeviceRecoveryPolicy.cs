using System.Text.Json;
using HardwareTest.Core.Settings;
using InstrumentComponents.Drivers.Catalog;
using InstrumentComponents.Workflows;

namespace HardwareTest.OpenTap.Host;

/// <summary>Site authority is supplied to the executing host, never by a step or an editable plan.</summary>
internal sealed class DeviceRecoveryPolicy
{
    internal const string Variable = "HARDWARETEST_ADDRESSED_RECOVERY";
    private readonly HashSet<(string Endpoint, string Driver, CatalogOperation Operation)> _grants = [];

    internal static DeviceRecoveryPolicy Read(string? value, Serilog.ILogger logger)
    {
        var policy = new DeviceRecoveryPolicy();
        if (string.IsNullOrWhiteSpace(value)) return policy;
        if (value.Length > 32768) return Invalid();
        try
        {
            using var document = JsonDocument.Parse(value, new() { MaxDepth = 2 });
            var grants = document.RootElement;
            if (grants.ValueKind != JsonValueKind.Array || grants.GetArrayLength() > 256) return Invalid();
            foreach (var rule in grants.EnumerateArray())
            {
                if (rule.ValueKind != JsonValueKind.Array || rule.GetArrayLength() != 3
                    || rule[0].GetString() is not { } address || !NativeGpibEndpoint.TryParseAddress(address, out _, out _, out _)
                    || rule[1].GetString() is not { Length: > 0 } driver
                    || rule[2].GetString() is not { } name || !Enum.TryParse<CatalogOperation>(name, out var operation)
                    || !Enum.IsDefined(operation) || operation.ToString() != name || !CanRetry(operation)
                    || !policy._grants.Add((address, driver, operation)))
                    return Invalid();
            }
        }
        catch (Exception error) when (error is JsonException or InvalidOperationException or ArgumentException) { return Invalid(); }
        return policy;

        DeviceRecoveryPolicy Invalid()
        {
            logger.Warning("Invalid {Variable}. Addressed recovery is disabled for this attempt. Check the list of endpoint, driver and operation triples.", Variable);
            return new();
        }
    }

    internal bool Allows(string address, string driver, CatalogOperation operation)
        => _grants.Contains((address, driver, operation));

    // Only self-contained requests. Even an Atomic SDK operation may depend on
    // earlier configuration (DmmRead), consume a capture or energize an output.
    private static bool CanRetry(CatalogOperation operation)
        => CatalogLifecycles.Role(operation) == CatalogLifecycleRole.Atomic
        && operation is CatalogOperation.DmmMeasureVoltageDc or CatalogOperation.DmmMeasureVoltageAc
            or CatalogOperation.DmmMeasureCurrentDc or CatalogOperation.DmmMeasureCurrentAc
            or CatalogOperation.DmmMeasureResistance or CatalogOperation.DmmMeasureResistance2Wire
            or CatalogOperation.DmmMeasureResistance4Wire or CatalogOperation.SwitchChannelIsClosed
            or CatalogOperation.SwitchOpenChannel or CatalogOperation.SwitchCloseChannel;
}
