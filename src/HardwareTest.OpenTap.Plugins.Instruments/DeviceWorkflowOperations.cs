using InstrumentComponents.Drivers.Catalog;

namespace HardwareTest.OpenTap.Plugins.Instruments;

/// <summary>Operations admitted together by each finite composite. Metadata only.</summary>
public static class DeviceWorkflowOperations
{
    public static IReadOnlyList<string> DcPolling { get; } = Array.AsReadOnly(new[]
    {
        nameof(CatalogOperation.DmmBeginVoltageDcPolling), nameof(CatalogOperation.DmmPollVoltageDc), nameof(CatalogOperation.DmmEndVoltageDcPolling)
    });
    public static IReadOnlyList<string> ScopeCapture { get; } = Array.AsReadOnly(new[]
    {
        nameof(CatalogOperation.OscilloscopeSingle), nameof(CatalogOperation.OscilloscopeWaitSingle), nameof(CatalogOperation.OscilloscopeCaptureWaveform)
    });
    public static IReadOnlyList<string> ZeroSpan { get; } = Array.AsReadOnly(new[]
    {
        nameof(CatalogOperation.SpectrumAnalyzerSetReferenceLevel), nameof(CatalogOperation.SpectrumAnalyzerSetInputImpedance),
        nameof(CatalogOperation.SpectrumAnalyzerSetCenterFrequency), nameof(CatalogOperation.SpectrumAnalyzerSetSpan),
        nameof(CatalogOperation.SpectrumAnalyzerSetSweepTime), nameof(CatalogOperation.SpectrumAnalyzerSingleSweep),
        nameof(CatalogOperation.SpectrumAnalyzerReadSweepComplete), nameof(CatalogOperation.SpectrumAnalyzerFetchCompletedTimeTrace)
    });
}
