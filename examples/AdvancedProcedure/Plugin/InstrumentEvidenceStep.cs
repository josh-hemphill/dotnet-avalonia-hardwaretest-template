using System.ComponentModel;
using System.Xml.Serialization;
using HardwareTest.OpenTap.Plugins.Instruments;
using InstrumentComponents.Drivers;
using InstrumentComponents.Drivers.Catalog;
using InstrumentComponents.Drivers.Keysight;
using InstrumentComponents.OpenTap;
using InstrumentComponents.Scpi;
using OpenTap;

namespace HardwareTest.Examples.AdvancedProcedure;

[Display("Typed instrument evidence (simulation)", Groups: ["HardwareTest Examples"],
    Description: "Exercises Instrument Components publications with a scripted source and synthetic acquisition data.")]
public sealed class InstrumentEvidenceStep : TestStep
{
    [Browsable(false), XmlIgnore, MetaData(Group = "HardwareTest")]
    public bool HardwareTestSimulation => true;

    public override void Run()
    {
        PublishProgrammedAmplitude();

        var time = Enumerable.Range(0, 2500).Select(index => index * 2e-7).ToArray();
        var waveform = time.Select(seconds => 0.9 * Math.Sin(Math.Tau * 10000 * seconds)).ToArray();
        var scope = new OscilloscopeCaptureWaveformRequest(1);
        TypedResults.PublishWaveform(Results, new(time, waveform, WaveformRepresentation.Samples), scope.Channel, request: scope);

        var envelope = new OscilloscopeCaptureWaveformRequest(2);
        var bounds = waveform.Chunk(2).SelectMany(pair => new[] { pair.Min(), pair.Max() }).ToArray();
        TypedResults.PublishWaveform(Results, new(time.Where((_, index) => index % 2 == 0).ToArray(), bounds,
            WaveformRepresentation.MinMaxEnvelope, 4e-7), envelope.Channel, request: envelope);

        var frequencies = Enumerable.Range(0, 1001).Select(index => (double)(9500 + index)).ToArray();
        var bins = frequencies.Select(hz => -18 - (5 * Math.Log10(1 + Math.Pow((hz - 10000) / 2, 2)))).ToArray();
        TypedResults.PublishSpectrum(Results, new(frequencies, bins, frequencies[0], frequencies[^1], 10, null, null,
            0, 10, SpectrumRepresentation.PeakBins, 1, 50, 50), request: new SpectrumAnalyzerFetchTraceRequest());
        var dbvOffset = 10 * Math.Log10(50.0 / 1000);
        var dbvBins = bins.Select(dbm => dbm + dbvOffset).ToArray();
        TypedResults.PublishSpectrumCapture(Results, new(frequencies, dbvBins, frequencies[0], frequencies[^1],
            10, null, null, -20, 10, SpectrumAmplitudeUnit.Dbv, SpectrumRepresentation.PeakBins,
            BinWidthHz: 1, InputImpedanceOhms: 50, ReportedSweepTimeSeconds: 2),
            request: new SpectrumAnalyzerFetchSpectrumRequest());

        var read = new DmmReadRequest();
        TypedResults.PublishQuantity(Results, read.Operation.ToString(), new(1.25, Unit.Volt), request: read);
        var count = new CounterReadTotalizeChannelRequest(1, false);
        TypedResults.PublishCount(Results, count.Operation.ToString(), uint.MaxValue, request: count);
        var routes = new SwitchChannelsAreClosedRequest(new ChannelSelection([911, 2001, 2002, 2003]));
        TypedResults.PublishBoolean(Results, routes.Operation.ToString(), true, request: routes);
        UpgradeVerdict(Verdict.Pass);
    }

    private void PublishProgrammedAmplitude()
    {
        // The real vendor factory sees only an in-memory transcript. It cannot open a physical port.
        var connector = new SourceTranscript();
        var binding = new DeviceBinding("keysight.33220a", "MOCK::FIXTURE-SOURCE",
            Commissioning: "NormalModeOutputProgrammingAuthorized");
        using var handle = DeviceDriverCatalog.Open(binding, connector);
        var source = new FunctionGeneratorInstrument { VisaAddress = binding.Address, DriverId = binding.DriverId };
        source.AttachDevice(handle, ownsHandle: false);
        source.AttachPresentation(new OpenTapDevicePresentation(hostClaims: new Dictionary<string, string>
        {
            ["Commissioning"] = binding.Commissioning,
            ["Transport"] = "Scripted simulation"
        }));
        source.Open();
        try
        {
            _ = source.ExecuteForResult(new FunctionGeneratorSetLoadRequest(Source332xFactory.HighImpedanceLoadOhms));
            var request = new FunctionGeneratorProgramAmplitudeRequest(0.5, AmplitudeUnit.Vrms, 0.01);
            var execution = source.ExecuteForResult(request);
            TypedResults.PublishAmplitude(Results, request.Operation.ToString(), execution.Reply.IntoAmplitude(), source,
                request.Value, request.MaximumError, request, execution.Context);
            if (!connector.Programmed) throw new InvalidOperationException("The simulated source never received the amplitude setting.");
        }
        finally { source.Close(); }
    }

    private sealed class SourceTranscript : IScpiConnector, IMessageIo
    {
        private bool _highImpedance;
        public bool Programmed { get; private set; }
        public MessageCapabilities Capabilities { get; } = new(ExclusiveSession: true);
        public IMessageIo Open(DriverOpenContext context) => this;
        public void Dispose() { }
        public void Write(string message)
        {
            if (!_highImpedance && message == ":OUTP:LOAD INF")
            {
                _highImpedance = true;
                return;
            }
            if (!_highImpedance || Programmed || message != ":VOLT 5.0000000000000000E-01 VRMS")
                throw new InvalidOperationException($"Unexpected simulated source write '{message}'.");
            Programmed = true;
        }

        public string Query(string message) => message switch
        {
            "*STB?" or ":VOLT:OFFS?" => "0",
            ":FUNC?" => "SIN",
            ":OUTP:LOAD?" when _highImpedance => "+9.900000E+37",
            ":VOLT:UNIT?" => "VRMS",
            ":VOLT? MIN" => "0.01",
            ":VOLT? MAX" => "2.0",
            ":VOLT?" when Programmed => "0.501",
            _ => throw new InvalidOperationException($"Unexpected simulated source query '{message}'.")
        };
    }
}
