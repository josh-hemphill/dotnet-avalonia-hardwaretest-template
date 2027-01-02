namespace HardwareTest.Core.Serialization;

/// Current schema version per persisted document type (greppable; bump deliberately).
public static class SchemaVersions
{
    public const int AppSettings = 1;
    public const int UiState = 1;
    public const int TestRunRecord = 11;
    public const int TimedWaits = 11;
    public const int PreFrequencyModeTestRunRecord = 9;
    public const int SkippedObservations = 9;
    public const int PlotDefaultsTestRunRecord = 8;
    public const int WorkerLossTestRunRecord = 7;
    public const int PreDiagnosticTestRunRecord = 5;
    public const int SuiteRunRecord = 1;
    public const int CrashReport = 1;
    public const int StationHealthRecord = 1;
    public const int BenchReferenceProfile = 1;
    public const int BenchReferenceRetirement = 1;
}

/// Stable document-type keys for schema validation and diagnostics.
public static class SchemaDocumentTypes
{
    public const string AppSettings = "AppSettings";
    public const string UiState = "UiState";
    public const string TestRunRecord = "TestRunRecord";
    public const string SuiteRunRecord = "SuiteRunRecord";
    public const string CrashReport = "CrashReport";
    public const string StationHealthRecord = "StationHealthRecord";
    public const string BenchReferenceProfile = "BenchReferenceProfile";
    public const string BenchReferenceRetirement = "BenchReferenceRetirement";
}
