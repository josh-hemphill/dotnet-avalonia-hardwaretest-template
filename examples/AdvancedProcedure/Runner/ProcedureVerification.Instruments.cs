using HardwareTest.OpenTap.Host;

internal static partial class ProcedureVerification
{
    private static void VerifyInstrumentResults(OpenTapRunSummary run, List<MeasurementSampleEvent> liveCapture)
    {
        var captures = run.Samples.Where(sample => sample.CaptureCoordinateBasis?.StartsWith("InstrumentComponents ", StringComparison.Ordinal) == true).ToArray();
        var publications = run.Samples.Where(sample => sample.InstrumentResult is not null)
            .ToDictionary(sample => sample.InstrumentResult!.Table, StringComparer.Ordinal);
        Check(publications.Values.All(sample => sample.InstrumentResult!.Parameters.GetValueOrDefault("HardwareTestSimulation") == "True"),
            "Typed publications lost their simulation marker.");
        Check(publications.Count == 8, "Expected all eight typed Instrument Components result schemas.");
        Check(captures.Count(sample => sample.CaptureCoordinateBasis == "InstrumentComponents Samples") == 2500
            && captures.Count(sample => sample.CaptureCoordinateBasis == "InstrumentComponents MinMaxEnvelope") == 1250
            && captures.Count(sample => sample.CaptureCoordinateBasis == "InstrumentComponents PeakBins" && sample.Unit == "dBm") == 1001
            && captures.Count(sample => sample.CaptureCoordinateBasis == "InstrumentComponents PeakBins" && sample.Unit == "dBV") == 1001,
            "Typed capture rows were dropped or recategorized.");
        Check(captures.Where(sample => sample.CaptureCoordinateBasis == "InstrumentComponents MinMaxEnvelope").All(sample =>
                sample.CaptureMaximum >= sample.Value && sample.CaptureCoordinate == sample.CaptureIntervalStart
                && sample.CaptureCoordinateEnd > sample.CaptureIntervalStart && sample.CaptureCoordinateUnit == "s")
            && captures.Where(sample => sample.CaptureCoordinateBasis == "InstrumentComponents PeakBins").All(sample =>
                sample.CaptureCoordinate is >= 9500 and <= 10500 && sample.CaptureIntervalStart is null
                && sample.CaptureCoordinateEnd is null && sample.CaptureCoordinateUnit == "Hz"),
            "Typed intervals or nominal spectrum coordinates changed.");
        Check(liveCapture.Where(sample => sample.CaptureCoordinateBasis?.StartsWith("InstrumentComponents ", StringComparison.Ordinal) == true)
            .Select(sample => (sample.CaptureId, sample.Unit, sample.CaptureCoordinate, sample.CaptureIntervalStart, sample.CaptureCoordinateEnd, sample.CaptureMaximum))
            .SequenceEqual(captures.Select(sample => (sample.CaptureId, sample.Unit, sample.CaptureCoordinate, sample.CaptureIntervalStart,
                sample.CaptureCoordinateEnd, sample.CaptureMaximum))), "Live result projection changed interval geometry or provenance.");
        var spectrum = publications["InstrumentComponents.Spectrum.v2"];
        Check(spectrum.Unit == "dBV" && spectrum.InstrumentResult!.Parameters["AmplitudeUnit"] == "dBV"
            && spectrum.InstrumentResult.Parameters["BinWidthHz"] == "1"
            && spectrum.InstrumentResult.Parameters["ReportedSweepTimeSeconds"] == "2"
            && spectrum.InstrumentResult.Parameters["ReferenceLevel"] == "-20",
            "The unit-aware spectrum lost its reported unit, sweep time or reference level.");
        var amplitude = publications["InstrumentComponents.Amplitude.v1"];
        var parameters = amplitude.InstrumentResult!.Parameters;
        Check(amplitude.Value == 0.501 && amplitude.Unit == "Vrms" && parameters["RequestedValue"] == "0.5"
            && parameters["SelectedDriverId"] == "keysight.33220a" && parameters["MeasuredElectricalAccuracyClaim"] == "False"
            && parameters["HostDeclaredCommissioning"].Contains("NormalModeOutputProgrammingAuthorized", StringComparison.Ordinal),
            "Simulated source program readback did not distinguish setting, request and electrical accuracy.");
        Check(publications["InstrumentComponents.Count.v1"].InstrumentCount == uint.MaxValue
            && publications["InstrumentComponents.Boolean.v1"].InstrumentBoolean == true
            && publications["InstrumentComponents.Quantity.v1"].InstrumentStatus == "Valid", "Native scalar values or status were lost.");
    }
}
