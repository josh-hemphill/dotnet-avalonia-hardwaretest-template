using InstrumentComponents.Drivers.Catalog;
using InstrumentComponents.OpenTap;
using OpenTap;

namespace HardwareTest.OpenTap.Plugins.Instruments;

public sealed partial class DeviceOperationStep
{
    private bool PublishExtended(CatalogRequest request, CatalogReply reply)
    {
        // The exact pinned cohort appends its extended operations after the legacy Abort operation.
        if (request.Operation <= CatalogOperation.Abort || reply is CatalogReply.Empty) return false;
        Results.AddParameter(new ResultParameter("HardwareTestChannel", Channel));
        Results.AddParameter(new ResultParameter("HardwareTestDriverId", Instrument.DriverId));
        Results.AddParameter(new ResultParameter("HardwareTestHostCommissioning", Instrument.Commissioning));
        if (LimitLow is { } low) Results.AddParameter(new ResultParameter("HardwareTestLimitLow", low));
        if (LimitHigh is { } high) Results.AddParameter(new ResultParameter("HardwareTestLimitHigh", high));
        switch (reply)
        {
            case CatalogReply.Waveform waveform when request is OscilloscopeCaptureWaveformRequest capture:
                TypedResults.PublishWaveform(Results, waveform.Value, capture.Channel, request: request);
                return true;
            case CatalogReply.Spectrum spectrum:
                TypedResults.PublishSpectrum(Results, spectrum.Value, request: request);
                return true;
            case CatalogReply.Amplitude amplitude:
                var programming = request as FunctionGeneratorProgramAmplitudeRequest;
                TypedResults.PublishAmplitude(Results, Operation, amplitude.Value,
                    requestedValue: programming?.Value, maximumError: programming?.MaximumError, request: request);
                return true;
            case CatalogReply.Numeric numeric:
                TypedResults.PublishQuantity(Results, Operation, numeric.Value, request: request);
                return true;
            case CatalogReply.Count count:
                TypedResults.PublishCount(Results, Operation, count.Value, request: request);
                return true;
            case CatalogReply.State state:
                TypedResults.PublishBoolean(Results, Operation, state.Value, request: request);
                return true;
            default:
                throw new InvalidDataException($"No typed OpenTAP result publisher for {request.Operation}.");
        }
    }
}
