using System.Globalization;
using InstrumentComponents.Drivers.Catalog;
using InstrumentComponents.Drivers.Keysight;
using InstrumentComponents.Drivers.Tektronix;
using InstrumentComponents.Scpi;

namespace HardwareTest.OpenTap.Plugins.Instruments;

public static partial class DeviceDriverCatalog
{
    private static ScpiProfile BoundProfile(DeviceBinding binding)
    {
        var profile = Profiles().Single(profile => profile.Id == binding.DriverId);
        if (UsesLegacySourceProfile(binding))
        {
            // Preserve the 0.3 passive read on existing stations. Programming still requires the guarded factory.
            profile = new(profile.Id, profile.ChannelIds, profile.OutputChannelIds,
                [.. profile.OperationPlans, new(CatalogOperation.FunctionGeneratorReadFrequency, [new(":SOUR:FREQ?", ResponseRole.Value)])]);
        }
        var channels = ParseChannels(binding.Channels);
        var outputs = ParseOutputs(binding.Outputs);
        if (channels is null && outputs is null) return profile;
        var inventory = new InventoryBinding(channels ?? profile.ChannelIds, outputs ?? profile.OutputChannelIds);
        var shutdown = profile.OperationPlans.FirstOrDefault(plan => plan.Operation == CatalogOperation.Shutdown)?.Steps ?? [];
        return binding.DriverId.Split('.')[0] switch
        {
            "keysight" => InstrumentComponents.Drivers.Keysight.Drivers.BindProfile(profile, inventory, shutdown),
            "keithley" => InstrumentComponents.Drivers.Keithley.Drivers.BindProfile(profile, inventory, shutdown),
            "rigol" => InstrumentComponents.Drivers.Rigol.Drivers.BindProfile(profile, inventory, shutdown),
            "siglent" => InstrumentComponents.Drivers.Siglent.Drivers.BindProfile(profile, inventory, shutdown),
            _ => InstrumentComponents.Drivers.Tektronix.Drivers.BindProfile(profile, inventory, shutdown)
        };
    }

    private static ScpiProfile? GenericProfile(DeviceBinding binding)
        => Find(binding.DriverId).Commissioning.Length == 0 || UsesLegacySourceProfile(binding) ? BoundProfile(binding) : null;

    /// <summary>Confirmed logical channel keys from the exact configured inventory, never a live probe.
    /// Null means unknown. This describes host commissioning, not observed physical installation.</summary>
    public static IReadOnlyList<uint>? ConfirmedChannelInventory(DeviceBinding binding)
    {
        DeviceBindingSettings.Validate(binding);
        if (InspectConfiguredOperations(binding) is null) return null;
        var metadata = string.IsNullOrWhiteSpace(binding.Address) ? binding with { Address = "UNBOUND" } : binding;
        var factory = CreateFactory(metadata, new PassiveConnector());
        if (factory is not IScpiFactoryInspection inspection) return null;
        var context = new InstrumentComponents.Drivers.DriverOpenContext(new(new(Find(binding.DriverId).EndpointScheme, metadata.Address), new()),
            InstrumentComponents.Drivers.ConnectionOwnership.Owned);
        var inventory = inspection.InspectNumericChannels(context, new MessageCapabilities(BoundedQueries: true));
        return inventory is null ? null : Array.AsReadOnly(inventory.Channels.Order().ToArray());
    }

    internal static void ValidateScopeChannels(DeviceBinding binding, InstrumentComponents.Workflows.ScopeCapturePlan plan)
    {
        var known = ConfirmedChannelInventory(binding);
        if (known is not null && plan.Channels.Concat(plan.HostDeclaredAvailableChannels).Except(known).Any())
            throw new ArgumentException("The capture's selected or declared numeric channels exceed the configured factory inventory.");
    }

    public static void ValidateRequest(DeviceBinding binding, CatalogRequest request)
    {
        request.Validate();
        if (!AvailableOperations(binding).Contains(request.Operation.ToString(), StringComparer.Ordinal))
            throw new ArgumentException($"{Find(binding.DriverId).DisplayName} does not advertise {request.Operation} for this inventory.");
        ValidateCommissionedRequest(binding.DriverId, request);
        if (binding.DriverId == "keysight.hp3497a" && request is DataAcquisitionMeasureVoltageDcRequest measurement
            && ConfirmedChannelInventory(binding)?.Contains(measurement.Channel) != true)
        {
            throw new ArgumentException($"Input {measurement.Channel} is unavailable in the commissioned HP 3497A inventory.");
        }
        if (binding.DriverId == "keysight.34980a")
            ValidateMainframeSelection(Configuration(binding.Commissioning, DeviceConfigurationJsonContext.Default.Hp34980Configuration), request);
        if (GenericProfile(binding) is not { } profile) return;
        var plan = profile.OperationPlans.Single(plan => plan.Operation == request.Operation);
        var tokens = plan.Tokens;
        if (plan.Choices is { Count: > 0 })
        {
            var choice = plan.Choices.SingleOrDefault(choice => choice.Presence.All(pair =>
                request.Arguments.TryGetValue(pair.Key, out var argument) && (argument.Number is not null) == pair.Value)) ?? throw new ArgumentException("This model does not support the selected combination of optional arguments. Review its range/resolution choices.");
            tokens = choice.Tokens;
        }
        foreach (var (name, argument) in request.Arguments)
        {
            if (argument.Kind == ArgumentKind.Channel && profile.ChannelIds?.Contains(argument.ChannelValue) != true)
                throw new ArgumentException($"{name}: choose a confirmed channel ({string.Join(", ", profile.ChannelIds ?? [])}).");
            if (tokens is null || !tokens.TryGetValue(name, out var choices)) continue;
            var value = argument.Kind == ArgumentKind.Boolean ? argument.Bool ? "true" : "false" : argument.Token;
            if (value is null || !choices.ContainsKey(value))
                throw new ArgumentException($"{name}: choose {string.Join(", ", choices.Keys)}.");
        }
    }

    // The factory advertises operations across the chassis. A particular switch,
    // counter, clock or port still has to exist in this station's frozen inventory.
    private static void ValidateMainframeSelection(Hp34980Configuration inventory, CatalogRequest request)
    {
        bool Switch(uint key)
        {
            return inventory.Switches.Any(item => item.Channel == key);
        }

        bool Counter(uint key)
        {
            return inventory.Counters?.Any(item => item.Channel == key) == true;
        }

        bool Clock(uint key)
        {
            return inventory.Clocks?.Any(item => item.Module == key) == true;
        }

        var valid = request switch
        {
            SwitchOpenChannelRequest p => Switch(p.Channel),
            SwitchCloseChannelRequest p => Switch(p.Channel),
            SwitchChannelIsClosedRequest p => Switch(p.Channel),
            SwitchOpenChannelsRequest p => p.Channels.Channels.All(Switch),
            SwitchCloseChannelsRequest p => p.Channels.Channels.All(Switch),
            SwitchChannelsAreClosedRequest p => p.Channels.Channels.All(Switch),
            DigitalIoReadByteRequest p => inventory.Ports.Any(item => item.Port == p.Port && item.Direction == Hp34980Direction.Input),
            DigitalIoWriteByteRequest p => inventory.Ports.Any(item => item.Port == p.Port && item.Direction == Hp34980Direction.Output),
            DigitalIoSetClockFrequencyRequest p => Clock(p.Module),
            DigitalIoProgramClockFrequencyRequest p => Clock(p.Module),
            DigitalIoReadClockFrequencyRequest p => Clock(p.Module),
            DigitalIoSetClockLevelRequest p => Clock(p.Module),
            DigitalIoReadClockLevelRequest p => Clock(p.Module),
            DigitalIoSetClockEnabledRequest p => Clock(p.Module),
            DigitalIoReadClockEnabledRequest p => Clock(p.Module),
            CounterMeasureFrequencyChannelRequest p => Counter(p.Channel),
            CounterMeasurePeriodChannelRequest p => Counter(p.Channel),
            CounterMeasurePulseWidthChannelRequest p => Counter(p.Channel),
            CounterMeasureDutyCycleChannelRequest p => Counter(p.Channel),
            CounterReadTotalizeChannelRequest p => Counter(p.Channel),
            CounterSetInputThresholdRequest p => Counter(p.Channel),
            _ => true,
        };
        if (!valid) throw new ArgumentException($"{request.Operation} selects an unavailable 34980A channel, port or module.");
    }

    private static void ValidateCommissionedRequest(string driverId, CatalogRequest request)
    {
        if (driverId is "tektronix.afg3022b" or "tektronix.afg31022")
        {
            switch (request)
            {
                case FunctionGeneratorSetWaveformRequest { Waveform: not (Waveform.Sine or Waveform.Square or Waveform.Ramp) }:
                    throw new ArgumentException("Choose Sine, Square or Ramp for the commissioned AFG output.");
                case FunctionGeneratorSetAmplitudeUnitRequest { AmplitudeUnit: not AmplitudeUnit.Vpp }
                    or FunctionGeneratorProgramAmplitudeRequest { AmplitudeUnit: not AmplitudeUnit.Vpp }:
                    throw new ArgumentException("Choose Vpp for commissioned AFG amplitude programming.");
                case FunctionGeneratorSetLoadRequest { Ohms: not (50 or AfgFactory.HighImpedanceLoadOhms) }:
                    throw new ArgumentException("Choose 50 Ω or 9.9e37 for high-impedance voltage scaling.");
            }
        }

        if (driverId is "keysight.33210a" or "keysight.33220a"
            && request is FunctionGeneratorSetLoadRequest { Ohms: var ohms }
            && (ohms is < 1 or > 10000) && ohms != Source332xFactory.HighImpedanceLoadOhms)
        {
            throw new ArgumentException("ohms must be between 1 and 10000 Ω or 9.9e37 for high-impedance voltage scaling.");
        }

        if (driverId == "keysight.53132a" && request is CounterSetTimeIntervalStopDelayRequest { Seconds: { } seconds })
        {
            // Match the pinned driver's representable stop-arm intervals without opening a session.
            var ticks = Math.Round(seconds * 100_000, MidpointRounding.AwayFromZero);
            if (seconds is < 0.001 or > 10 || seconds != ticks / 100_000.0 || (ticks >= 10_000 && ticks % 100 != 0))
                throw new ArgumentException("seconds must be 1 ms to 10 s, in 10 µs steps below 100 ms and 1 ms steps from 100 ms.");
        }

        if (driverId == "keysight.hp3585b" && request is SpectrumAnalyzerSetReferenceLevelRequest { Level: var level }
            && (level is < -160 or > 60 || level != Math.Round(level * 10) / 10
                || (Math.Abs(level) >= 100 && level != Math.Truncate(level))))
        {
            throw new ArgumentException("level must be between -160 and 60 and representable in the HP 3585B three-digit remote format.");
        }
    }

    public static string ArgumentTemplate(DeviceBinding binding, string operation)
    {
        if (operation == nameof(CatalogOperation.FunctionGeneratorSetLoad) && binding.DriverId is "tektronix.afg3022b" or "tektronix.afg31022")
            return "ohms=50";
        var template = DeviceOperationRequests.Template(operation);
        if (GenericProfile(binding) is not { } profile) return template;
        var plan = profile.OperationPlans.FirstOrDefault(plan => plan.Operation.ToString() == operation);
        var metadata = Enum.Parse<CatalogOperation>(operation).Describe();
        return string.Join("; ", template.Split(';', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries).Select(pair =>
        {
            var key = pair.Split('=', 2)[0];
            if (metadata.Parameters.Any(parameter => parameter.Name == key && parameter.Kind == ParameterKind.Channel)
                && profile.ChannelIds is { Count: > 0 } channels)
            {
                return key + "=" + channels[0].ToString(CultureInfo.InvariantCulture);
            }

            return plan?.Tokens is { } mappings && mappings.TryGetValue(key, out var tokens) && pair.EndsWith("=EDIT", StringComparison.Ordinal)
                ? key + "=" + tokens.Keys.First() : pair;
        }));
    }

    public static string ArgumentHelp(DeviceBinding binding, string operation)
    {
        var metadata = Enum.Parse<CatalogOperation>(operation).Describe();
        var profile = GenericProfile(binding);
        var plan = profile?.OperationPlans.FirstOrDefault(plan => plan.Operation.ToString() == operation);
        var arguments = string.Join("; ", metadata.Parameters.Select(parameter =>
        {
            var choices = plan?.Tokens?.GetValueOrDefault(parameter.Name)?.Keys;
            var detail = choices is not null ? string.Join(", ", choices) : parameter.Kind == ParameterKind.Channel && profile?.ChannelIds is { } channels
                ? string.Join(", ", channels.Select(channel => channel.ToString(CultureInfo.InvariantCulture))) : parameter.Constraint;
            return parameter.Name + (parameter.Kind == ParameterKind.OptionalNumber ? " (optional" : " (required")
                + (string.IsNullOrWhiteSpace(detail) ? ")" : ": " + detail + ")");
        }));
        var declaredOperations = InspectConfiguredOperations(binding) is null ? null : ManagedTextOperations(binding);
        var transport = declaredOperations is null ? "Transport requirements are unknown until the configured resource opens."
            : declaredOperations.Contains(operation, StringComparer.Ordinal) ? string.Empty
            : "Requires a commissioned station connector with capabilities beyond the built-in managed VISA text session.";
        var guidance = operation switch
        {
            nameof(CatalogOperation.FunctionGeneratorSetLoad) when binding.DriverId is "keysight.33210a" or "keysight.33220a"
                => "Enter 1 to 10000 Ω or ohms=9.9e37 to select high-impedance voltage scaling. The output impedance remains 50 Ω.",
            nameof(CatalogOperation.FunctionGeneratorSetLoad) when binding.DriverId is "tektronix.afg3022b" or "tektronix.afg31022"
                => "Use ohms=50 or ohms=9.9e37 for high-impedance voltage scaling. Disable the commissioned output before changing load scaling.",
            nameof(CatalogOperation.FunctionGeneratorSetWaveform) when binding.DriverId is "tektronix.afg3022b" or "tektronix.afg31022"
                => "Select Sine, Square or Ramp. Both outputs must be off before waveform or frequency changes.",
            nameof(CatalogOperation.FunctionGeneratorProgramAmplitude) or nameof(CatalogOperation.FunctionGeneratorSetAmplitudeUnit)
                when binding.DriverId is "tektronix.afg3022b" or "tektronix.afg31022"
                => "Use Vpp for programming and disable the commissioned output before changes.",
            nameof(CatalogOperation.CounterSetTimeIntervalStopDelay) => "HP 53132A ignores stop events for 1 ms to 10 s after the start event. Use 10 µs steps below 100 ms and 1 ms steps from 100 ms. Omit seconds to restore immediate stop arming. This setting is independent of gate time and the transfer timeout.",
            nameof(CatalogOperation.SpectrumAnalyzerSetReferenceLevel) => "Use Dbm or Dbv for amplitude_unit. The HP 3585B accepts only values representable in its native remote format and range.",
            nameof(CatalogOperation.SpectrumAnalyzerFetchSpectrum) => "The capture reports dBm or dBV with its native peak bins and reported sweep time, when available. Use a separate analysis for limits in the reported unit.",
            nameof(CatalogOperation.SpectrumAnalyzerMarkerY) => "Reads absolute dBm or dBV. For limits, choose the expected unit. Saved limits without a unit remain dBm.",
            _ => string.Empty
        };
        return string.Join("  ", new[] { arguments, guidance, transport }.Where(text => text.Length > 0));
    }
}
