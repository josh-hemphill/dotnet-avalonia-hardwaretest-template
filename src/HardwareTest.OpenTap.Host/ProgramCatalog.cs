using System.Text.Json;
using System.Text.Json.Serialization;
using HardwareTest.Core.BenchReferences;
using HardwareTest.Core.Reporting;
using HardwareTest.Core.Runs;
using HardwareTest.Core.Settings;
using HardwareTest.Core.Spectra;
using HardwareTest.Core.StationHealth;

namespace HardwareTest.OpenTap.Host;

public enum ProgramLoadKind
{
    FactorySample,
    FactoryBoardDemo,
    FactorySweepDemo,
    FactoryTimingDemo,
    FactoryEnvelopeSweepDemo,
    FactoryStationHealthDemo,
    TapPlanFile,
}

/// One runnable program shown on Run / Instruments.
public sealed class ProgramCatalogEntry
{
    public required string Id { get; init; }
    public required string DisplayName { get; init; }
    public required string Path { get; init; }
    public string DutFamily { get; init; } = "generic";
    public ProgramRequirements Requirements { get; init; } = ProgramRequirements.Sample;
    public ProgramLoadKind LoadKind { get; init; } = ProgramLoadKind.TapPlanFile;
    public bool IsBuiltIn { get; init; }
    /// Report kinds to generate after a run (default status only).
    public IReadOnlyList<string> ReportKinds { get; init; } = [HardwareTest.Core.Runs.ReportKinds.Status];
    /// Kind opened by Results double-click / primary open (default status).
    public string DefaultReportKind { get; init; } = HardwareTest.Core.Runs.ReportKinds.Status;
    public IReadOnlyDictionary<string, string> ReportTemplates { get; init; } = new Dictionary<string, string>();
    public ReportPlotDefaults? ReportPlotPolicy { get; init; }
    public string? ReportDeclarationError { get; init; }
    /// When true (default), Run Selected keeps SafeShutdown enabled. Set false only for software-only selection scopes.
    public bool SelectionIncludesCleanup { get; init; } = true;
    public string ProgramKind { get; init; } = ProgramKinds.Dut;
    public string StationHealthProfileId { get; init; } = FileStationHealthStore.DefaultProfileId;
    public bool RequireStationHealth { get; init; }
    public double? StationHealthMaxAgeHours { get; init; }
    public string? StationHealthGate { get; init; }
    public IReadOnlyList<BenchReferenceRule> ReferenceRules { get; init; } = [];
    public string? ReferenceDeclarationError { get; init; }
    public string? SessionFieldDeclarationError { get; init; }
    public string? PlanSha256 { get; init; }
    public string? SidecarSha256 { get; init; }
    public string? NativeGpibSimulationScenario { get; init; }
}

/// Optional sidecar beside a .TapPlan: `{planId}.program.json`.
public sealed class ProgramSidecar
{
    [JsonPropertyName("$schema")]
    public string? Schema { get; set; }

    public string? DisplayName { get; set; }
    public string? DutFamily { get; set; }
    public bool? RequireSerial { get; set; }
    public bool? RequirePartNumber { get; set; }
    public bool? RequireRevision { get; set; }
    public bool? RequireOperator { get; set; }
    public string[]? RequiredFields { get; set; }
    [JsonConverter(typeof(ProgramSessionFieldsConverter))]
    public ProgramSessionField[]? SessionFields { get; set; }
    public string[]? ReportKinds { get; set; }
    public string? DefaultReportKind { get; set; }
    public ReportPlotDefaults? ReportPlotPolicy
    {
        get;
        set
        {
            if (value is not null && (value == new ReportPlotDefaults() || value.TypedCap is < 0 or > ProgramReportContract.MaximumTypedCap))
                throw new InvalidDataException("Supply reportPlotPolicy settings with an optional typedCap from 0 to 64.");
            field = value;
        }
    }

    [JsonIgnore]
    public string RequiredOperatorCapability => ProgramReportContract.Capability(
        ReferenceRules is { Count: > 0 }, ReportPlotPolicy is not null, SessionFields?.Any(input => input.RequiresVersion2()) == true,
        SpectrumEnvelopes?.Any(envelope => envelope.FrequencyBinding?.Mode is not null) == true);

    public Dictionary<string, string>? ReportTemplates { get; set; }
    /// When false, Run Selected excludes SafeShutdownStep (suite-scoped cleanup only). Default true.
    public bool? SelectionIncludesCleanup { get; set; }
    /// When true, Safe Shutdown is in the compiled plan. Distinct from which slots are explicit vs unioned.
    public bool? IncludeSafeShutdown { get; set; }
    /// Explicit cleanup checkboxes. Union-only slots stay off this list when includeMeasureSlots is true.
    public string[]? CleanupInstrumentSlots { get; set; }
    /// When true, Safe Shutdown also unions identity and measure instrument slots.
    public bool? IncludeMeasureSlots { get; set; }
    public string? ProgramKind { get; set; }
    public bool? RequireStationHealth { get; set; }
    public double? StationHealthMaxAgeHours { get; set; }
    public string? StationHealthGate { get; set; }
    public string? StationHealthProfileId { get; set; }
    /// Whether an OpenTAP expression may set `Enabled`, which can skip a check: "warn" (default) or "block".
    public string? ExpressionOnEnabled { get; set; }
    /// Additional operator acceptance criteria evaluated against explicitly selected bench references.
    public List<BenchReferenceRule>? ReferenceRules { get; set; }
    public string? NativeGpibSimulationScenario { get; set; }
    public SpectrumEnvelope[]? SpectrumEnvelopes { get; set; }

    public static void RequireSupportedJson(string json)
    {
        using var document = JsonDocument.Parse(json);
        ProgramReferenceDeclarations.RequireSupportedJson(document.RootElement);
        ProgramSpectrumDeclarations.RequireSupportedJson(document.RootElement);
        _ = ProgramReportContract.RequiredCapability(document.RootElement);
    }

    public string? SessionDeclarationError()
        => ProgramSessionField.DeclarationError(SessionFields) ?? SpectrumDeclarationError(SpectrumEnvelopes, SessionFields);

    public static string? SpectrumDeclarationError(IReadOnlyList<SpectrumEnvelope>? envelopes, IReadOnlyList<ProgramSessionField>? fields)
    {
        if (SpectrumEnvelopeEvaluator.DeclarationError(envelopes) is { } geometryError) return geometryError;

        foreach (var envelope in envelopes ?? [])
        {
            if (envelope.FrequencyBinding is not { ProducerStepId: null } input) continue;
            var field = fields?.FirstOrDefault(item => item is not null
                && string.Equals(item.Id, input.Key, StringComparison.OrdinalIgnoreCase));
            if (field is null || !field.IsNumeric())
                return $"Envelope '{envelope.Id}' needs a numeric session field named '{input.Key}'.";
            if (field.Unit is not null && field.Unit != input.Unit)
                return $"Envelope '{envelope.Id}' and session field '{input.Key}' must use the same frequency unit.";
        }
        return null;
    }

    public static string? SpectrumProducerError(IReadOnlyList<SpectrumEnvelope>? envelopes, Func<Guid, bool> containsProducer)
    {
        foreach (var envelope in envelopes ?? [])
        {
            if (envelope?.CaptureProducerStepId is { } capture && !containsProducer(capture))
                return $"Envelope '{envelope.Id}' needs a unique enabled capture producer step with ID '{capture}'.";
            if (envelope?.FrequencyBinding?.ProducerStepId is { } producer && !containsProducer(producer))
                return $"Envelope '{envelope.Id}' needs a unique enabled frequency producer step with ID '{producer}'.";
        }
        return null;
    }
}

[JsonSourceGenerationOptions(
    WriteIndented = true,
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(ProgramSidecar))]
[JsonSerializable(typeof(ProgramSessionField[]))]
[JsonSerializable(typeof(string))]
[JsonSerializable(typeof(decimal))]
[JsonSerializable(typeof(bool))]
public partial class ProgramCatalogJsonContext : JsonSerializerContext;

/// Discovers built-in factories and on-disk TapPlans for the shell.
public static class ProgramCatalog
{
    public static IReadOnlyList<ProgramCatalogEntry> Enumerate(IEnumerable<string>? extraDirectories = null)
        => EnumerateCore(extraDirectories, false);

    public static IReadOnlyList<ProgramCatalogEntry> EnumerateMockSmoke(IEnumerable<string> directories)
        => EnumerateCore(directories, true);

    private static IReadOnlyList<ProgramCatalogEntry> EnumerateCore(IEnumerable<string>? extraDirectories, bool mockSmoke)
    {
        var byId = new Dictionary<string, ProgramCatalogEntry>(StringComparer.OrdinalIgnoreCase);

        foreach (var builtIn in BuiltIns())
        {
            byId[builtIn.Id] = builtIn;
        }

        foreach (var dir in EnumerateDirectories(extraDirectories))
        {
            if (!Directory.Exists(dir))
            {
                continue;
            }

            foreach (var file in BenchProgramHandoff.EnumeratePlanFiles(dir))
            {
                var id = Path.GetFileNameWithoutExtension(file);
                if (byId.ContainsKey(id))
                {
                    continue;
                }

                byId[id] = FromTapPlanFile(file, id, mockSmoke);
            }
        }

        return byId.Values
            .OrderBy(CatalogSortKey)
            .ThenBy(e => e.DisplayName, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    /// Warns on disk TapPlans with missing or invalid `{id}.program.json` sidecars.
    public static IReadOnlyList<string> SelfCheck(IEnumerable<string>? extraDirectories = null)
    {
        var builtInIds = BuiltIns().Select(e => e.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var warnings = new List<string>();
        foreach (var dir in EnumerateDirectories(extraDirectories))
        {
            if (!Directory.Exists(dir))
            {
                continue;
            }

            foreach (var file in BenchProgramHandoff.EnumeratePlanFiles(dir))
            {
                var id = Path.GetFileNameWithoutExtension(file);
                var sidecarPath = Path.Combine(Path.GetDirectoryName(file) ?? string.Empty, $"{id}.program.json");
                if (!File.Exists(sidecarPath))
                {
                    if (builtInIds.Contains(id))
                    {
                        continue;
                    }

                    warnings.Add($"Missing sidecar {id}.program.json beside {Path.GetFileName(file)}");
                    continue;
                }

                try
                {
                    _ = BenchProgramHandoff.ValidateProgram(file);
                    var raw = File.ReadAllText(sidecarPath);
                    ProgramSidecar.RequireSupportedJson(raw);
                    var parsed = JsonSerializer.Deserialize(raw, ProgramCatalogJsonContext.Default.ProgramSidecar);
                    if (parsed?.SessionDeclarationError() is { } error)
                        warnings.Add($"Invalid sidecar {id}.program.json: {error}");
                    if (parsed is null)
                    {
                        warnings.Add($"Empty sidecar {id}.program.json");
                    }
                }
                catch (Exception ex)
                {
                    warnings.Add($"Invalid sidecar {id}.program.json: {ex.Message}");
                }
            }
        }

        return warnings;
    }

    /// Resolve report kinds for a plan id (catalog entry or default status).
    public static IReadOnlyList<string> ResolveReportKinds(string? planId, IEnumerable<string>? extraDirectories = null)
    {
        if (string.IsNullOrWhiteSpace(planId))
        {
            return [HardwareTest.Core.Runs.ReportKinds.Status];
        }

        var entry = Enumerate(extraDirectories)
            .FirstOrDefault(e => string.Equals(e.Id, planId, StringComparison.OrdinalIgnoreCase));
        if (entry?.ReportKinds is { Count: > 0 })
        {
            return entry.ReportKinds;
        }

        return [HardwareTest.Core.Runs.ReportKinds.Status];
    }

    /// Resolve which report kind Results should open on double-click.
    public static string ResolveDefaultReportKind(string? planId, IEnumerable<string>? extraDirectories = null)
    {
        if (string.IsNullOrWhiteSpace(planId))
        {
            return HardwareTest.Core.Runs.ReportKinds.Status;
        }

        var entry = Enumerate(extraDirectories)
            .FirstOrDefault(e => string.Equals(e.Id, planId, StringComparison.OrdinalIgnoreCase));
        if (entry is null)
        {
            return HardwareTest.Core.Runs.ReportKinds.Status;
        }

        if (!string.IsNullOrWhiteSpace(entry.DefaultReportKind))
        {
            return entry.DefaultReportKind.Trim();
        }

        return entry.ReportKinds.FirstOrDefault() ?? HardwareTest.Core.Runs.ReportKinds.Status;
    }

    private static int CatalogSortKey(ProgramCatalogEntry entry)
        => entry.Id switch
        {
            "sample" => 0,
            "board-demo" => 1,
            "sweep-demo" => 2,
            "timing-demo" => 3,
            "envelope-sweep-demo" => 4,
            "station-health" => 5,
            _ => entry.IsBuiltIn ? 6 : 7,
        };

    public static IEnumerable<string> EnumerateDirectories(IEnumerable<string>? extraDirectories = null)
    {
        yield return Path.Combine(AppContext.BaseDirectory, "Programs");
        var repoPlans = Path.GetFullPath(Path.Combine(
            AppContext.BaseDirectory, "..", "..", "..", "..", "..", "plans", "opentap"));
        if (Directory.Exists(repoPlans))
        {
            yield return repoPlans;
        }

        if (extraDirectories is null)
        {
            yield break;
        }

        foreach (var dir in extraDirectories)
        {
            if (!string.IsNullOrWhiteSpace(dir))
            {
                yield return dir;
            }
        }
    }

    private static IEnumerable<ProgramCatalogEntry> BuiltIns()
    {
        yield return new ProgramCatalogEntry
        {
            Id = "sample",
            DisplayName = "Sample Hardware Suite (Demo)",
            Path = SampleProgramFactory.EmbeddedName,
            DutFamily = "demo",
            Requirements = ProgramRequirements.Sample,
            LoadKind = ProgramLoadKind.FactorySample,
            IsBuiltIn = true,
            ReportKinds = [HardwareTest.Core.Runs.ReportKinds.Status, HardwareTest.Core.Runs.ReportKinds.Certification],
        };
        yield return new ProgramCatalogEntry
        {
            Id = "board-demo",
            DisplayName = BoardDemoProgramFactory.DisplayName,
            Path = BoardDemoProgramFactory.EmbeddedName,
            DutFamily = "demo",
            Requirements = ProgramRequirements.Sample,
            LoadKind = ProgramLoadKind.FactoryBoardDemo,
            IsBuiltIn = true,
            ReportKinds = [HardwareTest.Core.Runs.ReportKinds.Status, HardwareTest.Core.Runs.ReportKinds.Certification],
        };
        yield return new ProgramCatalogEntry
        {
            Id = "sweep-demo",
            DisplayName = SweepDemoProgramFactory.DisplayName,
            Path = SweepDemoProgramFactory.EmbeddedName,
            DutFamily = "demo",
            Requirements = ProgramRequirements.Sample,
            LoadKind = ProgramLoadKind.FactorySweepDemo,
            IsBuiltIn = true,
            ReportKinds = [HardwareTest.Core.Runs.ReportKinds.Status],
        };
        yield return new ProgramCatalogEntry
        {
            Id = "timing-demo",
            DisplayName = TimingDemoProgramFactory.DisplayName,
            Path = TimingDemoProgramFactory.EmbeddedName,
            DutFamily = "demo",
            Requirements = ProgramRequirements.Sample,
            LoadKind = ProgramLoadKind.FactoryTimingDemo,
            IsBuiltIn = true,
            ReportKinds = [HardwareTest.Core.Runs.ReportKinds.Status],
        };
        yield return new ProgramCatalogEntry
        {
            Id = "envelope-sweep-demo",
            DisplayName = EnvelopeSweepDemoProgramFactory.DisplayName,
            Path = EnvelopeSweepDemoProgramFactory.EmbeddedName,
            DutFamily = "demo",
            Requirements = ProgramRequirements.Sample,
            LoadKind = ProgramLoadKind.FactoryEnvelopeSweepDemo,
            IsBuiltIn = true,
            ReportKinds = [HardwareTest.Core.Runs.ReportKinds.Status],
        };
        yield return new ProgramCatalogEntry
        {
            Id = StationHealthDemoProgramFactory.CatalogId,
            DisplayName = StationHealthDemoProgramFactory.DisplayName,
            Path = StationHealthDemoProgramFactory.EmbeddedName,
            DutFamily = "demo",
            Requirements = new ProgramRequirements { RequireSerial = false, RequireOperator = false },
            LoadKind = ProgramLoadKind.FactoryStationHealthDemo,
            IsBuiltIn = true,
            ReportKinds = [HardwareTest.Core.Runs.ReportKinds.Status],
            ProgramKind = ProgramKinds.StationHealth,
            StationHealthProfileId = FileStationHealthStore.DefaultProfileId,
        };
    }

    public static ProgramCatalogEntry FromFile(string file)
        => FromTapPlanFile(Path.GetFullPath(file), Path.GetFileNameWithoutExtension(file));

    private static ProgramCatalogEntry FromTapPlanFile(string file, string id, bool mockSmoke = false)
    {
        var planHash = BenchProgramHandoff.Hash(File.ReadAllBytes(file));
        var sidecar = TryLoadSidecar(file, id, out var declarationError, out var sidecarHash);
        var family = string.IsNullOrWhiteSpace(sidecar?.DutFamily) ? "generic" : sidecar.DutFamily.Trim();
        var requirements = ProgramRequirements.FromSidecar(sidecar, family,
            mockSmoke && ResolveProgramKind(sidecar) == ProgramKinds.StationHealth);
        var kinds = sidecar?.ReportKinds is { Length: > 0 }
            ? (IReadOnlyList<string>)sidecar.ReportKinds
            : [HardwareTest.Core.Runs.ReportKinds.Status];
        var defaultKind = string.IsNullOrWhiteSpace(sidecar?.DefaultReportKind)
            ? kinds[0]
            : sidecar.DefaultReportKind.Trim();
        return new ProgramCatalogEntry
        {
            Id = id,
            DisplayName = string.IsNullOrWhiteSpace(sidecar?.DisplayName) ? id : sidecar.DisplayName.Trim(),
            Path = file,
            DutFamily = family,
            Requirements = requirements,
            LoadKind = ProgramLoadKind.TapPlanFile,
            IsBuiltIn = false,
            ReportKinds = kinds,
            DefaultReportKind = defaultKind,
            ReportTemplates = sidecar?.ReportTemplates ?? [],
            ReportPlotPolicy = sidecar?.ReportPlotPolicy,
            ReportDeclarationError = sidecar is null ? null : PlanContractSidecar.ReportDeclarationError(sidecar),
            SelectionIncludesCleanup = sidecar?.SelectionIncludesCleanup ?? true,
            ProgramKind = ResolveProgramKind(sidecar),
            StationHealthProfileId = string.IsNullOrWhiteSpace(sidecar?.StationHealthProfileId)
                ? FileStationHealthStore.DefaultProfileId
                : sidecar.StationHealthProfileId.Trim(),
            RequireStationHealth = sidecar?.RequireStationHealth ?? false,
            StationHealthMaxAgeHours = sidecar?.StationHealthMaxAgeHours,
            StationHealthGate = sidecar?.StationHealthGate,
            ReferenceRules = sidecar?.ReferenceRules?.ToArray() ?? [],
            ReferenceDeclarationError = declarationError,
            SessionFieldDeclarationError = sidecar?.SessionDeclarationError(),
            PlanSha256 = planHash,
            SidecarSha256 = sidecarHash,
            NativeGpibSimulationScenario = sidecar?.NativeGpibSimulationScenario,
        };
    }

    private static string ResolveProgramKind(ProgramSidecar? sidecar)
        => string.IsNullOrWhiteSpace(sidecar?.ProgramKind)
            ? ProgramKinds.Dut
            : sidecar.ProgramKind.Trim();

    private static ProgramSidecar? TryLoadSidecar(string tapPlanPath, string id, out string? declarationError, out string? sidecarHash)
    {
        declarationError = null;
        sidecarHash = null;
        var sidecarPath = Path.Combine(Path.GetDirectoryName(tapPlanPath) ?? string.Empty, $"{id}.program.json");
        if (!File.Exists(sidecarPath))
        {
            return null;
        }

        try
        {
            var bytes = File.ReadAllBytes(sidecarPath);
            sidecarHash = BenchProgramHandoff.Hash(bytes);
            using var stream = new MemoryStream(bytes, writable: false);
            using var reader = new StreamReader(stream, new System.Text.UTF8Encoding(false, true), detectEncodingFromByteOrderMarks: true);
            var raw = reader.ReadToEnd();
            ProgramSidecar.RequireSupportedJson(raw);
            var sidecar = JsonSerializer.Deserialize(raw, ProgramCatalogJsonContext.Default.ProgramSidecar)
                ?? throw new InvalidDataException("The program sidecar is empty.");
            if (BenchProgramHandoff.ReadReceipt(tapPlanPath) is { } receipt
                && receipt.RequiredOperatorCapability != BenchProgramHandoff.RequiredCapability(bytes))
            {
                throw new InvalidDataException("The bench receipt does not declare the required Operator features.");
            }

            var errors = BenchReferenceEvaluator.ValidateRules(sidecar.ReferenceRules ?? []);
            if (errors.Count > 0)
                declarationError = "This program has invalid reference requirements: " + string.Join(" ", errors);
            return sidecar;
        }
        catch (Exception error) when (error is JsonException or IOException or InvalidDataException or UnauthorizedAccessException or ArgumentException or InvalidOperationException)
        {
            declarationError = $"Cannot read this program's sidecar: {error.Message} Restore its supported compiled sidecar and reload programs.";
            return null;
        }
    }
}
