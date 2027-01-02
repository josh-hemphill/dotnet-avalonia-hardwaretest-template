using System.Text.Json.Serialization;
using HardwareTest.Core.BenchReferences;
using HardwareTest.Core.Crash;
using HardwareTest.Core.Credentials;
using HardwareTest.Core.Hardware;
using HardwareTest.Core.Runs;
using HardwareTest.Core.Settings;
using HardwareTest.Core.StationHealth;
using HardwareTest.Core.Time;

namespace HardwareTest.Core.Serialization;

[JsonSourceGenerationOptions(
    WriteIndented = true,
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    UseStringEnumConverter = true)]
[JsonSerializable(typeof(RestorationNotice))]
[JsonSerializable(typeof(ElectricalDuty))]
[JsonSerializable(typeof(ShutdownObservation))]
[JsonSerializable(typeof(ElectricalInspection))]
[JsonSerializable(typeof(AppSettings))]
[JsonSerializable(typeof(ReportPlotDefaults))]
[JsonSerializable(typeof(PhysicalSigningBackend))]
[JsonSerializable(typeof(UiState))]
[JsonSerializable(typeof(PlanSlotOverride))]
[JsonSerializable(typeof(List<PlanSlotOverride>))]
[JsonSerializable(typeof(PlanParameterOverride))]
[JsonSerializable(typeof(List<PlanParameterOverride>))]
[JsonSerializable(typeof(TestRunRecord))]
[JsonSerializable(typeof(Spectra.SpectrumEnvelope))]
[JsonSerializable(typeof(Spectra.SpectrumEnvelopeUse))]
[JsonSerializable(typeof(SuiteRunRecord))]
[JsonSerializable(typeof(StepResultRecord))]
[JsonSerializable(typeof(StepAttemptSummary))]
[JsonSerializable(typeof(StoredSample))]
[JsonSerializable(typeof(StoredEvent))]
[JsonSerializable(typeof(RunReportArtifact))]
[JsonSerializable(typeof(List<TestRunRecord>))]
[JsonSerializable(typeof(List<StepResultRecord>))]
[JsonSerializable(typeof(List<StepAttemptSummary>))]
[JsonSerializable(typeof(List<StoredSample>))]
[JsonSerializable(typeof(List<StoredEvent>))]
[JsonSerializable(typeof(List<RunReportArtifact>))]
[JsonSerializable(typeof(ReportAttestation))]
[JsonSerializable(typeof(List<ReportAttestation>))]
[JsonSerializable(typeof(ReportAttestationSidecar))]
[JsonSerializable(typeof(List<string>))]
[JsonSerializable(typeof(Dictionary<string, string>))]
[JsonSerializable(typeof(CrashReportDocument))]
[JsonSerializable(typeof(CrashExceptionFrame))]
[JsonSerializable(typeof(List<CrashExceptionFrame>))]
[JsonSerializable(typeof(CrashSessionSnapshot))]
[JsonSerializable(typeof(CrashConfigSnapshot))]
[JsonSerializable(typeof(CrashConfigProvenanceRow))]
[JsonSerializable(typeof(List<CrashConfigProvenanceRow>))]
[JsonSerializable(typeof(ClockLastGoodRecord))]
[JsonSerializable(typeof(StationIdnDocument))]
[JsonSerializable(typeof(StationIdnRecord))]
[JsonSerializable(typeof(List<StationIdnRecord>))]
[JsonSerializable(typeof(StationHealthRecord))]
[JsonSerializable(typeof(BenchReferenceProfile))]
[JsonSerializable(typeof(BenchReferenceRetirement))]
[JsonSerializable(typeof(BenchReferenceRule))]
[JsonSerializable(typeof(BenchReferenceUse))]
[JsonSerializable(typeof(BenchReferenceEvaluation))]
[JsonSerializable(typeof(BenchReferenceContext))]
[JsonSerializable(typeof(BenchReferenceValue))]
[JsonSerializable(typeof(List<BenchReferenceRule>))]
[JsonSerializable(typeof(List<BenchReferenceUse>))]
[JsonSerializable(typeof(List<BenchReferenceEvaluation>))]
[JsonSerializable(typeof(StationHealthMetric))]
[JsonSerializable(typeof(List<StationHealthMetric>))]
public partial class AppJsonContext : JsonSerializerContext;
