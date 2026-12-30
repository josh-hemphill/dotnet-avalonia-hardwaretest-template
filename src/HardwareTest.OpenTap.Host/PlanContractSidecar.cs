using System.Text.Json;
using HardwareTest.Core.BenchReferences;
using HardwareTest.Core.Reporting;
using HardwareTest.Core.Runs;
using HardwareTest.Core.StationHealth;

namespace HardwareTest.OpenTap.Host;

/// Session/DUT/report sidecar checks for `{planId}.program.json`.
internal static class PlanContractSidecar
{
    public static readonly string[] KnownReportKinds =
    [
        ReportKinds.Status,
        ReportKinds.Certification,
    ];

    private static readonly HashSet<string> KnownProperties = new(StringComparer.Ordinal)
    {
        "$schema",
        "displayName",
        "dutFamily",
        "requireSerial",
        "requirePartNumber",
        "requireRevision",
        "requireOperator",
        "requiredFields",
        "sessionFields",
        "reportKinds",
        "reportTemplates",
        "reportPlotPolicy",
        "defaultReportKind",
        "selectionIncludesCleanup",
        "includeSafeShutdown",
        "cleanupInstrumentSlots",
        "includeMeasureSlots",
        "programKind",
        "requireStationHealth",
        "stationHealthMaxAgeHours",
        "stationHealthGate",
        "stationHealthProfileId",
        "expressionOnEnabled",
        "referenceRules",
        "spectrumEnvelopes",
        "nativeGpibSimulationScenario",
    };

    public static ProgramSidecar? Analyze(
        string sidecarPath,
        string planId,
        List<PlanContractFinding> findings)
    {
        string raw;
        try
        {
            raw = File.ReadAllText(sidecarPath);
        }
        catch (Exception ex)
        {
            findings.Add(Error(
                PlanContractValidator.Codes.SidecarInvalid,
                $"Invalid sidecar {planId}.program.json: {ex.Message}"));
            return null;
        }

        if (string.IsNullOrWhiteSpace(raw))
        {
            findings.Add(Error(
                PlanContractValidator.Codes.SidecarEmpty,
                $"Empty sidecar {planId}.program.json"));
            return null;
        }

        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(raw);
        }
        catch (Exception ex)
        {
            findings.Add(Error(
                PlanContractValidator.Codes.SidecarInvalid,
                $"Invalid sidecar {planId}.program.json: {ex.Message}"));
            return null;
        }

        using (document)
        {
            if (document.RootElement.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
            {
                findings.Add(Error(
                    PlanContractValidator.Codes.SidecarEmpty,
                    $"Empty sidecar {planId}.program.json"));
                return null;
            }

            if (document.RootElement.ValueKind != JsonValueKind.Object)
            {
                findings.Add(Error(
                    PlanContractValidator.Codes.SidecarInvalid,
                    $"Sidecar {planId}.program.json must be a JSON object."));
                return null;
            }

            AnalyzeMembers(document.RootElement, planId, findings);
        }

        ProgramSidecar? parsed;
        try
        {
            ProgramSidecar.RequireSupportedJson(raw);
            parsed = JsonSerializer.Deserialize(raw, ProgramCatalogJsonContext.Default.ProgramSidecar);
        }
        catch (Exception ex)
        {
            findings.Add(Error(
                PlanContractValidator.Codes.SidecarInvalid,
                $"Invalid sidecar {planId}.program.json: {ex.Message}"));
            return null;
        }

        if (parsed is null)
        {
            findings.Add(Error(
                PlanContractValidator.Codes.SidecarEmpty,
                $"Empty sidecar {planId}.program.json"));
            return null;
        }

        AnalyzeReportKinds(parsed, sidecarPath, planId, findings);
        AnalyzeRequiredFields(parsed, planId, findings);
        if (ProgramSessionField.DeclarationError(parsed.SessionFields) is { } sessionError)
            findings.Add(Error(PlanContractValidator.Codes.SidecarRequiredFields, $"Sidecar {planId}.program.json: {sessionError}"));
        if (ProgramSidecar.SpectrumDeclarationError(parsed.SpectrumEnvelopes, parsed.SessionFields) is { } spectrumError)
        {
            findings.Add(Error(PlanContractValidator.Codes.SidecarInvalid, $"Sidecar {planId}.program.json: {spectrumError}"));
        }
        AnalyzeStationHealth(parsed, planId, findings);
        if (!PlanExpressionChecks.IsKnownRule(parsed.ExpressionOnEnabled))
        {
            findings.Add(Error(PlanContractValidator.Codes.SidecarExpressionOnEnabled,
                $"Sidecar {planId}.program.json expressionOnEnabled '{parsed.ExpressionOnEnabled}' is unknown. Use warn or block."));
        }
        foreach (var error in BenchReferenceEvaluator.ValidateRules(parsed.ReferenceRules ?? []))
        {
            findings.Add(Error(PlanContractValidator.Codes.ReferenceRules,
                $"Sidecar {planId}.program.json has invalid reference acceptance: {error}"));
        }

        return parsed;
    }

    private static void AnalyzeRequiredFields(ProgramSidecar parsed, string planId, List<PlanContractFinding> findings)
    {
        if (parsed.RequiredFields is null)
        {
            return;
        }

        foreach (var raw in parsed.RequiredFields)
        {
            if (string.IsNullOrWhiteSpace(raw))
            {
                findings.Add(Error(
                    PlanContractValidator.Codes.SidecarRequiredFields,
                    $"Sidecar {planId}.program.json requiredFields must not contain empty ids."));
                continue;
            }

            if (!RequiredFieldIds.IsKnown(raw) && !(parsed.SessionFields?.Any(field => field is not null
                    && string.Equals(field.Id, raw.Trim(), StringComparison.OrdinalIgnoreCase) && field.Required) ?? false))
            {
                findings.Add(Warning(
                    PlanContractValidator.Codes.SidecarRequiredFields,
                    $"Sidecar {planId}.program.json requiredFields contains '{raw.Trim()}'. Use sessionFields to define custom Operator entries."));
            }
        }
    }

    private static void AnalyzeMembers(JsonElement root, string planId, List<PlanContractFinding> findings)
    {
        foreach (var property in root.EnumerateObject())
        {
            if (!KnownProperties.Contains(property.Name))
            {
                findings.Add(Warning(
                    PlanContractValidator.Codes.SidecarUnknownProperty,
                    $"Sidecar {planId}.program.json has unknown property '{property.Name}'. Instrument requirements belong in package Dependencies, not the sidecar."));
            }
        }
    }

    public static string? ReportDeclarationError(ProgramSidecar sidecar)
    {
        var kinds = sidecar.ReportKinds ?? [ReportKinds.Status];
        if (kinds.Length == 0 || kinds.Any(kind => !ReportTemplateRules.IsKindId(kind))
            || kinds.Distinct(StringComparer.OrdinalIgnoreCase).Count() != kinds.Length)
        {
            return "reportKinds must list unique IDs using letters, digits, hyphens or underscores.";
        }

        if (sidecar.ReportTemplates is not { } templates) return null;
        if (templates.Keys.Distinct(StringComparer.OrdinalIgnoreCase).Count() != templates.Count)
            return "reportTemplates cannot declare the same kind twice.";
        foreach (var (kind, path) in templates)
        {
            if (!kinds.Contains(kind, StringComparer.OrdinalIgnoreCase))
                return $"reportTemplates kind '{kind}' must be listed in reportKinds.";
            if (!ReportTemplateRules.IsTemplatePath(path) || !path.StartsWith("reports/", StringComparison.Ordinal))
                return $"reportTemplates kind '{kind}' must name a plan-relative .typ file under reports/.";
        }
        return null;
    }

    private static void AnalyzeReportKinds(ProgramSidecar parsed, string sidecarPath, string planId, List<PlanContractFinding> findings)
    {
        if (ReportDeclarationError(parsed) is { } error)
        {
            findings.Add(Error(PlanContractValidator.Codes.SidecarReportKinds, $"Sidecar {planId}.program.json: {error}"));
            return;
        }

        var kinds = parsed.ReportKinds ?? [ReportKinds.Status];
        var templates = parsed.ReportTemplates ?? [];
        foreach (var (kind, path) in templates)
        {
            if (!File.Exists(Path.Combine(Path.GetDirectoryName(sidecarPath)!, path)))
            {
                findings.Add(Error(PlanContractValidator.Codes.SidecarReportKinds,
                    $"Sidecar {planId}.program.json report kind '{kind}' is missing its template '{path}'."));
            }
        }

        foreach (var kind in kinds.Where(kind => !IsKnownReportKind(kind)
                     && !templates.Keys.Contains(kind, StringComparer.OrdinalIgnoreCase)))
        {
            findings.Add(Warning(PlanContractValidator.Codes.SidecarReportKinds,
                $"Sidecar {planId}.program.json report kind '{kind}' requires a station reportTemplates mapping."));
        }

        if (!string.IsNullOrWhiteSpace(parsed.DefaultReportKind)
            && !kinds.Contains(parsed.DefaultReportKind, StringComparer.OrdinalIgnoreCase))
        {
            findings.Add(Error(PlanContractValidator.Codes.SidecarDefaultReportKind,
                $"Sidecar {planId}.program.json defaultReportKind '{parsed.DefaultReportKind}' must be listed in reportKinds."));
        }
    }

    private static void AnalyzeStationHealth(ProgramSidecar parsed, string planId, List<PlanContractFinding> findings)
    {
        if (!string.IsNullOrWhiteSpace(parsed.ProgramKind) && !ProgramKinds.IsKnown(parsed.ProgramKind))
        {
            findings.Add(Warning(
                PlanContractValidator.Codes.SidecarProgramKind,
                $"Sidecar {planId}.program.json programKind '{parsed.ProgramKind}' is outside dut/stationHealth. Station-health gating still keys off stationHealth."));
        }

        if (!StationHealthGates.IsKnown(parsed.StationHealthGate))
        {
            findings.Add(Error(
                PlanContractValidator.Codes.SidecarStationHealthGate,
                $"Sidecar {planId}.program.json stationHealthGate '{parsed.StationHealthGate}' is unknown. Use warn or block."));
        }

        if (parsed.RequireStationHealth is true && ProgramKinds.IsStationHealth(parsed.ProgramKind))
        {
            findings.Add(Warning(
                PlanContractValidator.Codes.SidecarStationHealthRequire,
                $"Sidecar {planId}.program.json requireStationHealth on a stationHealth program is ignored."));
        }
    }

    public static bool IsKnownReportKind(string? kind)
        => !string.IsNullOrWhiteSpace(kind)
           && KnownReportKinds.Any(k => string.Equals(k, kind, StringComparison.OrdinalIgnoreCase));

    private static PlanContractFinding Error(string code, string message)
        => new(PlanContractSeverity.Error, code, message);

    private static PlanContractFinding Warning(string code, string message)
        => new(PlanContractSeverity.Warning, code, message);
}
