using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using InstrumentComponents.Drivers;
using InstrumentComponents.Drivers.Keysight;
using InstrumentComponents.Drivers.Tektronix;
using InstrumentComponents.Scpi;

namespace HardwareTest.OpenTap.Plugins.Instruments;

public static partial class DeviceDriverCatalog
{
    private const string AfgCommissioningAssertion = nameof(AfgCommissioning.BasicContinuousOutputProgrammingAuthorized);
    private static string AfgCommissioningFor(AfgChannel channel) => $"{AfgCommissioningAssertion};{channel}";

    internal static bool IsHp3585ScalarCommissioning(string? driverId, string? commissioning)
        => driverId == "keysight.hp3585b" && Enum.TryParse<Hp3585Commissioning>(commissioning, out var mode)
           && mode == Hp3585Commissioning.QualifiedNativeScalarConfirmed;

    private static IEnumerable<DeviceDriverInfo> SpecializedCatalog()
    {
        var connector = new PassiveConnector();
        var endpoint = new Endpoint("hpib", "catalog-only");
        foreach (var model in Enum.GetValues<Source332xModel>())
        {
            yield return Info(new Source332xFactory(model, [new(CatalogEndpoint, Source332xCommissioning.NormalModeOutputProgrammingAuthorized)], connector).Descriptor)
                with
            { Commissioning = nameof(Source332xCommissioning.NormalModeOutputProgrammingAuthorized) };
        }
        foreach (var model in Enum.GetValues<AfgModel>())
        {
            var info = Info(new AfgFactory(model, [new(CatalogEndpoint, AfgChannel.Ch1, AfgCommissioning.BasicContinuousOutputProgrammingAuthorized)], connector).Descriptor);
            yield return info with
            {
                Commissioning = AfgCommissioningAssertion,
                ConfigurationExample = AfgCommissioningFor(AfgChannel.Ch1),
                CommissioningOptions =
                [
                    new(AfgCommissioningFor(AfgChannel.Ch1), "Continuous output on CH1",
                        "Confirm basic continuous output programming on CH1 and an exclusive, bounded SCPI session.", info.Operations),
                    new(AfgCommissioningFor(AfgChannel.Ch2), "Continuous output on CH2",
                        "Confirm basic continuous output programming on CH2 and an exclusive, bounded SCPI session.", info.Operations)
                ]
            };
        }
        foreach (var model in Enum.GetValues<Hp5334Model>())
        {
            yield return Info(new Hp5334Factory(model, Hp5334Commissioning.NativeInternalGatingConfirmed, connector).Descriptor)
                with
            { Commissioning = nameof(Hp5334Commissioning.NativeInternalGatingConfirmed), EndpointScheme = "hpib" };
        }

        var scalar = Hp3585Commissioning.QualifiedNativeScalarConfirmed;
        var trace = Hp3585Commissioning.QualifiedNativeTraceNormalModeConfirmed;
        var scalarDescriptor = new Hp3585Factory([new(endpoint, scalar)], connector).Descriptor;
        var traceDescriptor = new Hp3585Factory([new(endpoint, trace)], connector).Descriptor;
        var qualifiedDescriptor = new Hp3585Factory([new(endpoint, trace, UngatedZeroSpanConfirmed: true)], connector).Descriptor;
        yield return Info(qualifiedDescriptor) with
        {
            Commissioning = scalar.ToString(),
            EndpointScheme = "hpib",
            ConfigurationExample = trace.ToString(),
            SweepBindingOptions = new(1, 600_000, 60_000, Operations(qualifiedDescriptor.Operations.Except(traceDescriptor.Operations).ToHashSet())),
            CommissioningOptions =
            [
                new(scalar.ToString(), "Scalar and markers", "Confirm native HP-IB scalar commands and marker reads.",
                    Operations(scalarDescriptor.Operations)),
                new(trace.ToString(), "Scalar, markers and spectrum traces", "Confirm native HP-IB trace acquisition in normal mode. Ungated zero-span use needs separate confirmation.",
                    Operations(traceDescriptor.Operations))
            ]
        };
        var acquisition = new Hp3497Configuration(true, true, [new(1, 0, 0, Hp3497Module.Option010, Hp3497Compensation.None)]);
        yield return Info(new Hp3497Factory([new(endpoint, acquisition)], connector).Descriptor)
            with
        { Commissioning = "Confirmed Option001 and normal DVM routing; explicit module input inventory (JSON)", EndpointScheme = "hpib", ConfigurationExample = "{\"option001\":false,\"normalDvmRoutingConfirmed\":false,\"inputs\":[{\"channel\":1,\"slot\":0,\"local\":0,\"module\":\"Unknown\",\"compensation\":\"Unknown\"}]}" };
        var mainframe = new Hp34980Configuration(Hp34980Commissioning.NoAutonomousActionsConfirmed,
            [new(1, 1, 1, Hp34980Module.Hp34937A), new(2, 3, 1, Hp34980Module.Hp34922A)], [new(1, 2, 101, Hp34980Direction.Input), new(2, 2, 102, Hp34980Direction.Output)],
            [new(1, 2)], [new(1, 2, 301)], ChassisOpenAllAuthorized: true, ChassisAnalogBusOpenAllAuthorized: true);
        yield return Info(new Hp34980Factory([new(CatalogEndpoint, mainframe)], connector).Descriptor)
            with
        { Commissioning = "No autonomous actions; explicit 34937A/34922A switching, 34950A ports/clocks/counters and chassis authorization (JSON)", ConfigurationExample = "{\"commissioning\":\"Unknown\",\"switches\":[{\"channel\":1,\"slot\":1,\"local\":1,\"module\":\"Unknown\"}],\"ports\":[],\"clocks\":[],\"counters\":[],\"chassisOpenAllAuthorized\":false}" };
        foreach (var model in Enum.GetValues<HpRadioModel>())
        {
            var firmware = model == HpRadioModel.Hp8920B ? "B.06.00" : model == HpRadioModel.Hp8920A ? "A.18.00" : "A.15.00";
            var config = new HpRadioConfiguration(model, firmware, HpRadioAttenuator.Electronic, HpRadioInputPower.Standard,
                HpRadioSourcePort.RfInOut, HpRadioReceiverInput.RfInOut, HpRadioCommissioning.Confirmed);
            yield return Info(new HpRadioFactory(model, [new(endpoint, config)], connector).Descriptor)
                with
            { Commissioning = "Confirm native GPIB, initial Manual RX/TX, independent frequency display, inhibited external PTT, exclusive access and qualified carrier; exact firmware and RF inventory (JSON)", EndpointScheme = "hpib", ConfigurationExample = "{\"model\":\"" + model + "\",\"firmware\":\"ENTER ACTUAL FIRMWARE\",\"attenuator\":\"Unknown\",\"inputPower\":\"Unknown\",\"sourcePort\":\"Unknown\",\"receiverInput\":\"Unknown\",\"commissioning\":\"Unknown\"}" };
        }
    }

    private static IDriverFactory? SpecializedFactory(DeviceBinding binding, IScpiConnector connector)
    {
        if (UsesLegacySourceProfile(binding)) return null;
        var endpoint = new Endpoint(Find(binding.DriverId).EndpointScheme, binding.Address);
        switch (binding.DriverId)
        {
            case "tektronix.afg3022b":
            case "tektronix.afg31022":
                if (!string.IsNullOrWhiteSpace(binding.Channels) || !string.IsNullOrWhiteSpace(binding.Outputs))
                    throw new ArgumentException("Select the single AFG output channel in Commissioning and leave the generic channel and output inventories blank.");
                var channel = binding.Commissioning switch
                {
                    AfgCommissioningAssertion + ";Ch1" => AfgChannel.Ch1,
                    AfgCommissioningAssertion + ";Ch2" => AfgChannel.Ch2,
                    _ => throw new ArgumentException("Confirm basic continuous output programming for CH1 or CH2 (BasicContinuousOutputProgrammingAuthorized;Ch1 or ;Ch2).")
                };
                var afg = binding.DriverId == "tektronix.afg3022b" ? AfgModel.Afg3022B : AfgModel.Afg31022;
                return new AfgFactory(afg, [new(endpoint, channel, AfgCommissioning.BasicContinuousOutputProgrammingAuthorized)], connector);
            case "keysight.33210a":
            case "keysight.33220a":
                if (binding.Commissioning != nameof(Source332xCommissioning.NormalModeOutputProgrammingAuthorized))
                    throw new ArgumentException("Confirm normal mode and authorization to program source output settings.");
                var source = binding.DriverId == "keysight.33210a" ? Source332xModel.Agilent33210A : Source332xModel.Agilent33220A;
                return new Source332xFactory(source, [new(endpoint, Source332xCommissioning.NormalModeOutputProgrammingAuthorized)], connector);
            case "keysight.hp5334a":
            case "keysight.hp5334b":
                if (binding.Commissioning != nameof(Hp5334Commissioning.NativeInternalGatingConfirmed))
                    throw new ArgumentException("Confirm native language, internal gating and exclusive REMOTE commissioning: NativeInternalGatingConfirmed.");
                return new Hp5334Factory(binding.DriverId.EndsWith('a') ? Hp5334Model.Hp5334A : Hp5334Model.Hp5334B, Hp5334Commissioning.NativeInternalGatingConfirmed, connector);
            case "keysight.hp3585b":
                if (!Enum.TryParse<Hp3585Commissioning>(binding.Commissioning, out var spectrum)
                    || spectrum is not (Hp3585Commissioning.QualifiedNativeScalarConfirmed or Hp3585Commissioning.QualifiedNativeTraceNormalModeConfirmed))
                {
                    throw new ArgumentException("Confirm native scalar or normal-mode trace commissioning.");
                }
                return new Hp3585Factory([new(endpoint, spectrum, binding.SweepTimeoutMilliseconds is { } sweep ? TimeSpan.FromMilliseconds(sweep) : null, binding.UngatedZeroSpanNormalModeConfirmed ?? false)], connector);
            case "keysight.hp3497a":
                return new Hp3497Factory([new(endpoint, Configuration(binding.Commissioning, DeviceConfigurationJsonContext.Default.Hp3497Configuration))], connector);
            case "keysight.34980a":
                return new Hp34980Factory([new(endpoint, Configuration(binding.Commissioning, DeviceConfigurationJsonContext.Default.Hp34980Configuration))], connector);
            case "keysight.hp8920a":
            case "keysight.hp8920b":
            case "keysight.hp8921a":
                var config = Configuration(binding.Commissioning, DeviceConfigurationJsonContext.Default.HpRadioConfiguration);
                var model = binding.DriverId switch { "keysight.hp8920a" => HpRadioModel.Hp8920A, "keysight.hp8920b" => HpRadioModel.Hp8920B, _ => HpRadioModel.Hp8921A };
                return new HpRadioFactory(model, [new(endpoint, config)], connector);
            default: return null;
        }
    }

    private static T Configuration<T>(string text, JsonTypeInfo<T> type)
    {
        try { return JsonSerializer.Deserialize(text, type) ?? throw new ArgumentException("Enter the complete confirmed device inventory JSON."); }
        catch (JsonException error) { throw new ArgumentException("Invalid device inventory JSON: " + error.Message, error); }
    }
}

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, UseStringEnumConverter = true, UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow, RespectRequiredConstructorParameters = true, RespectNullableAnnotations = true)]
[JsonSerializable(typeof(Hp3497Configuration))]
[JsonSerializable(typeof(Hp34980Configuration))]
[JsonSerializable(typeof(HpRadioConfiguration))]
internal partial class DeviceConfigurationJsonContext : JsonSerializerContext;
