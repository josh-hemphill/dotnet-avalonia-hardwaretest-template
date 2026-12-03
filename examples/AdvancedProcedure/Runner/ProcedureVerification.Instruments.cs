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
        Check(publications.Count == 7, "Expected all seven typed Instrument Components result schemas.");
        Check(captures.Count(sample => sample.CaptureCoordinateBasis == "InstrumentComponents Samples") == 2500
            && captures.Count(sample => sample.CaptureCoordinateBasis == "InstrumentComponents MinMaxEnvelope") == 1250
            && captures.Count(sample => sample.CaptureCoordinateBasis == "InstrumentComponents PeakBins") == 1001,
            "Typed capture rows were dropped or recategorized.");
        Check(captures.Where(sample => sample.CaptureCoordinateBasis == "InstrumentComponents MinMaxEnvelope").All(sample =>
                sample.CaptureMaximum >= sample.Value && sample.CaptureCoordinate == sample.CaptureIntervalStart
                && sample.CaptureCoordinateEnd > sample.CaptureIntervalStart && sample.CaptureCoordinateUnit == "s")
            && captures.Where(sample => sample.CaptureCoordinateBasis == "InstrumentComponents PeakBins").All(sample =>
                sample.CaptureCoordinate == sample.CaptureIntervalStart && sample.CaptureCoordinateEnd > sample.CaptureCoordinate
                && sample.CaptureCoordinateUnit == "Hz" && sample.Unit == "dBm"), "Typed intervals or spectrum units were lost.");
        Check(liveCapture.Where(sample => sample.CaptureCoordinateBasis?.StartsWith("InstrumentComponents ", StringComparison.Ordinal) == true)
            .Select(sample => (sample.CaptureId, sample.CaptureCoordinate, sample.CaptureIntervalStart, sample.CaptureCoordinateEnd, sample.CaptureMaximum))
            .SequenceEqual(captures.Select(sample => (sample.CaptureId, sample.CaptureCoordinate, sample.CaptureIntervalStart,
                sample.CaptureCoordinateEnd, sample.CaptureMaximum))), "Live result projection changed interval geometry or provenance.");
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
