using System.Text;
using System.Text.Json;
using HardwareTest.Core.IO;
using HardwareTest.Core.Runs;
using HardwareTest.Core.Serialization;

namespace HardwareTest.Authoring;

/// Operator run.json golden bound to an on-disk path.
public sealed record RunDataset(string Path, TestRunRecord Run)
{
    // Captured during ingest, before the mutable compatibility Run is exposed. UI
    // preview workers consume this owned immutable source rather than a live DTO.
    internal AuthoringRecordingSnapshot? RecordingSnapshot { get; init; }
    public RecordingIdentity? Identity { get; init; }
}

/// Small immutable display metadata captured before the compatibility DTO is exposed.
public sealed record RecordingIdentity(string RunId, string? DutSerial, DateTimeOffset StartedAt, int SampleCount)
{
    public bool IsDiagnosticSelection { get; init; }
    public string DisplayDetails => $"Run: {(string.IsNullOrWhiteSpace(RunId) ? "Not recorded" : RunId)}\n"
        + $"Device: {(string.IsNullOrWhiteSpace(DutSerial) ? "Not recorded" : DutSerial)}\n"
        + $"Started: {(StartedAt == default ? "Not recorded" : StartedAt.ToString("yyyy-MM-dd HH:mm:ss zzz", System.Globalization.CultureInfo.InvariantCulture))}\n"
        + $"Samples: {SampleCount.ToString(System.Globalization.CultureInfo.InvariantCulture)}"
        + (IsDiagnosticSelection ? "\nDiagnostic selection · preview only" : string.Empty);
}

internal sealed record AuthoringRecordingSnapshot(string Json, int StoredVersion, bool IsReadOnly)
{
    internal TestRunRecord Restore()
    {
        var run = JsonSerializer.Deserialize(Json, AppJsonContext.Default.TestRunRecord)
            ?? throw new AuthoringWorkspaceException("Recording snapshot is empty.");
        run.StoredSchemaVersion = StoredVersion;
        run.IsSchemaReadOnly = IsReadOnly;
        return run;
    }
}

/// Discovers and loads operator run.json goldens. OpenTAP-free ingest via Core.
public static class RunDatasetCatalog
{
    internal static string SchemaNotice(TestRunRecord run) => run.IsSchemaReadOnly
        ? run.StoredSchemaVersion == 4
            ? "Historical schema 4 recording · read-only sample preview. Original bytes are preserved; golden-reference qualification requires a current recording."
            : "Unsupported recording schema · read-only. Original bytes are preserved."
        : string.Empty;

    /// Lists `{recordingsDirectory}/**/run.json` excluding worker failures. Missing folders are empty.
    /// A file that cannot be read is left out; pass <paramref name="unreadable"/> to report the reason instead of ignoring it.
    public static IReadOnlyList<RunDataset> List(AuthoringWorkspace workspace, Action<string>? unreadable = null)
    {
        ArgumentNullException.ThrowIfNull(workspace);
        var root = ResolveRecordingsRoot(workspace);
        if (!Directory.Exists(root))
        {
            return [];
        }

        var datasets = new List<RunDataset>();
        foreach (var path in Directory.EnumerateFiles(root, "run.json", SearchOption.AllDirectories)
                     .Where(path => !Path.GetRelativePath(root, path).Split(Path.DirectorySeparatorChar).Any(segment => segment.StartsWith(".import-", StringComparison.Ordinal)))
                     .OrderBy(p => p, StringComparer.OrdinalIgnoreCase))
        {
            try
            {
                var dataset = Load(path);
                if (!dataset.Run.HasWorkerLoss) datasets.Add(dataset);
            }
            catch (Exception ex) when (ex is AuthoringWorkspaceException or JsonException or IOException)
            {
                unreadable?.Invoke(ex.Message);
            }
        }

        return datasets;
    }

    /// Loads one run.json through Core's JSON context and schema gate. Does not overwrite.
    public static RunDataset Load(string runJsonPath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(runJsonPath);
        var fullPath = Path.GetFullPath(runJsonPath);
        if (!File.Exists(fullPath))
        {
            throw new AuthoringWorkspaceException($"run.json not found: {fullPath}");
        }

        string raw;
        try
        {
            raw = File.ReadAllText(fullPath);
        }
        catch (Exception ex)
        {
            throw new AuthoringWorkspaceException($"Failed to read {fullPath}.", ex);
        }

        TestRunRecord? run;
        DocumentSchemaStatus status;
        try
        {
            status = DocumentSchemaGate.ReadHeader(Encoding.UTF8.GetBytes(raw), SchemaDocumentTypes.TestRunRecord, SchemaVersions.TestRunRecord, fullPath);
            RequireSampleValues(raw);
            run = JsonSerializer.Deserialize(raw, AppJsonContext.Default.TestRunRecord);
            if (run is not null) RunExecutionScopes.RequireConsistentEvidence(run);
        }
        catch (Exception ex)
        {
            throw new AuthoringWorkspaceException($"Invalid run.json at {fullPath}: {ex.Message}", ex);
        }

        if (run is null)
        {
            throw new AuthoringWorkspaceException($"Empty run.json at {fullPath}.");
        }

        if (run.Samples is null || run.Samples.Any(sample => sample is null))
            throw new AuthoringWorkspaceException($"Invalid run.json at {fullPath}: samples must be an array without null entries.");
        if (run.Events is null || run.Events.Any(mark => mark is null))
            throw new AuthoringWorkspaceException($"Invalid run.json at {fullPath}: events must be an array without null entries.");
        if (run.Steps is null || run.Steps.Any(step => step is null))
            throw new AuthoringWorkspaceException($"Invalid run.json at {fullPath}: steps must be an array without null entries.");
        if (run.ReferenceRules is null || run.ReferenceUses is null || run.ReferenceEvaluations is null
            || run.ReferenceRules.Any(rule => rule is null)
            || run.ReferenceUses.Any(use => use is null || use.Rule is null || use.ReferenceValue is null || use.Context is null)
            || run.ReferenceEvaluations.Any(evaluation => evaluation is null))
        {
            throw new AuthoringWorkspaceException($"Invalid run.json at {fullPath}: recorded reference inputs are incomplete.");
        }

        run.StoredSchemaVersion = status.StoredVersion;
        run.IsSchemaReadOnly = status.IsReadOnly;
        return new RunDataset(fullPath, run)
        {
            RecordingSnapshot = new(raw, status.StoredVersion, status.IsReadOnly),
            Identity = new(run.RunId, run.DutSerial, run.StartedAt, run.Samples.Count) { IsDiagnosticSelection = run.IsDiagnosticSelection }
        };
    }

    /// A sample without a value would otherwise be read as a measured zero.
    private static void RequireSampleValues(string json)
    {
        using var document = JsonDocument.Parse(json);
        if (document.RootElement.TryGetProperty("samples", out var samples) && samples.ValueKind == JsonValueKind.Array
            && samples.EnumerateArray().Any(sample => sample.ValueKind == JsonValueKind.Object && !sample.TryGetProperty("value", out _)))
            throw new InvalidDataException("a sample has no value.");
    }

    public static string ResolveRecordingsRoot(AuthoringWorkspace workspace)
    {
        var relative = string.IsNullOrWhiteSpace(workspace.Manifest.RecordingsDirectory)
            ? "recordings"
            : workspace.Manifest.RecordingsDirectory.Trim();
        if (Path.IsPathRooted(relative))
        {
            return Path.GetFullPath(relative);
        }

        try
        {
            return PathContainment.CombineUnderRoot(workspace.Root, relative);
        }
        catch (InvalidOperationException ex)
        {
            throw new AuthoringWorkspaceException(
                $"recordingsDirectory '{relative}' escapes workspace '{workspace.Root}'.",
                ex);
        }
    }

    /// Validate before copying, then publish a new contained directory atomically.
    public static RunDataset Import(AuthoringWorkspace workspace, string sourcePath, string destinationName, string expectedPlanId)
        => Import(workspace, sourcePath, destinationName, expectedPlanId, beforeCopy: null);

    // Narrow filesystem boundary seam permits deterministic source-replacement regression checks.
    internal static RunDataset Import(AuthoringWorkspace workspace, string sourcePath, string destinationName, string expectedPlanId, Action? beforeCopy)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(expectedPlanId);
        var source = Load(sourcePath);
        RequireNoWorkerLoss(source.Run);
        RequireExpectedPlan(source.Run, expectedPlanId);
        if (!CanPreviewSamples(source.Run)) throw new AuthoringWorkspaceException("Unsupported recording schema cannot be imported.");
        if (string.IsNullOrWhiteSpace(source.Run.PlanId) || !HasImportableSamples(source.Run))
            throw new AuthoringWorkspaceException("Recording requires a plan id, named observations and finite values for all measurements.");
        if (string.IsNullOrWhiteSpace(destinationName) || destinationName.StartsWith(".import-", StringComparison.Ordinal) || destinationName != Path.GetFileName(destinationName)
            || destinationName is "." or ".." || destinationName.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
        {
            throw new AuthoringWorkspaceException("Recording destination must be a single folder name.");
        }

        var root = ResolveRecordingsRoot(workspace);
        if (!PathContainment.IsUnderRoot(workspace.Root, root))
            throw new AuthoringWorkspaceException("Recording imports must remain inside the workspace.");
        for (var directory = new DirectoryInfo(root); directory is not null && PathContainment.IsUnderRoot(workspace.Root, directory.FullName); directory = directory.Parent)
            if (directory.Exists && directory.LinkTarget is not null) throw new AuthoringWorkspaceException("Recording imports cannot traverse linked folders.");
        var destination = PathContainment.CombineUnderRoot(root, destinationName);
        _ = Directory.CreateDirectory(root);
        if (Directory.Exists(destination) || File.Exists(destination))
            throw new AuthoringWorkspaceException($"Recording destination already exists: {destinationName}");
        var temporary = Path.Combine(root, ".import-" + Guid.NewGuid().ToString("N"));
        try
        {
            _ = Directory.CreateDirectory(temporary);
            beforeCopy?.Invoke();
            File.Copy(source.Path, Path.Combine(temporary, "run.json"));
            var validated = Load(Path.Combine(temporary, "run.json"));
            RequireExpectedPlan(validated.Run, expectedPlanId);
            if (validated.Run.PlanId != source.Run.PlanId || !CanPreviewSamples(validated.Run)
                || validated.RecordingSnapshot?.Json != source.RecordingSnapshot?.Json
                || !HasImportableSamples(validated.Run))
            {
                throw new AuthoringWorkspaceException("Recording changed during import; retry.");
            }

            Directory.Move(temporary, destination);
            return validated with { Path = Path.Combine(destination, "run.json") };
        }
        finally
        {
            if (Directory.Exists(temporary)) Directory.Delete(temporary, true);
        }
    }

    // Explicit skips carry a named NaN placeholder on disk. Keep the original
    // bytes for replay while excluding those observations from formula inputs.
    private static bool HasImportableSamples(TestRunRecord run) => run.Samples.All(sample =>
        !string.IsNullOrWhiteSpace(sample.EffectiveMetricKey)
        && (double.IsFinite(sample.Value)
            || (run.SchemaVersion >= SchemaVersions.SkippedObservations && sample.IsSkipped
                && !string.IsNullOrWhiteSpace(sample.SkipReason) && double.IsNaN(sample.Value))));

    private static void RequireExpectedPlan(TestRunRecord run, string expectedPlanId)
    {
        if (!string.Equals(run.PlanId, expectedPlanId, StringComparison.OrdinalIgnoreCase))
            throw new AuthoringWorkspaceException("Recording plan id does not match the selected program.");
    }

    internal static bool CanPreviewSamples(TestRunRecord run)
        => !run.HasWorkerLoss && (!run.IsSchemaReadOnly || run.StoredSchemaVersion == 4);

    internal static void RequireNoWorkerLoss(TestRunRecord run)
    {
        if (run.HasWorkerLoss)
            throw new AuthoringWorkspaceException("Cannot use recordings from runs with a worker failure.");
    }

    internal static void RequirePreviewSamples(TestRunRecord run)
    {
        if (CanPreviewSamples(run)) return;
        RequireNoWorkerLoss(run);
        throw new AuthoringWorkspaceException($"Unsupported recording schema {run.StoredSchemaVersion}.");
    }
}
