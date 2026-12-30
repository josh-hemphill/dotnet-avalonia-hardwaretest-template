using System.Text.Json;
using HardwareTest.OpenTap.Host;
using OpenTap;

namespace HardwareTest.Authoring;

public interface IPlanCompiler
{
    void Save(ProgramDraft draft, string tapPlanPath);
    ProgramDraft Load(string tapPlanPath);
    DraftWorkspace LoadAll(AuthoringWorkspace workspace);
    void SaveSidecar(string tapPlanPath, ProgramSidecar sidecar);
}

/// Compiles ProgramDraft to TapPlan + sidecar and decompiles the same files.
public sealed partial class PlanCompiler : IPlanCompiler
{
    public const string SetupGroupName = "Setup";
    public const string CleanupGroupName = "Cleanup";
    /// A program can itself be called "Setup". This id then tells its measurements from the Setup phase.
    private static readonly Guid MeasureGroupNamedSetup = new("5e7a9b1c-0d42-4f6e-8a35-c1d2e3f40516");

    private readonly string[] _extraPluginDirectories;
    private readonly OpenTapHome? _selectedHome;
    private readonly Func<OpenTapHome?>? _libraryHomeProvider;
    private OpenTapHome? LibraryHome => _selectedHome ?? _libraryHomeProvider?.Invoke();
    private readonly Action<string, string> _replaceFile;
    private readonly StationDeviceContext? _stationContext;

    public PlanCompiler(IEnumerable<string>? extraPluginDirectories = null, OpenTapHome? selectedHome = null, Func<OpenTapHome?>? libraryHomeProvider = null,
        StationDeviceContext? stationContext = null)
        : this(extraPluginDirectories, (source, destination) => File.Move(source, destination, overwrite: true))
    {
        _selectedHome = selectedHome;
        _libraryHomeProvider = libraryHomeProvider; _stationContext = stationContext;
    }

    internal PlanCompiler(IEnumerable<string>? extraPluginDirectories, Action<string, string> replaceFile)
    {
        ArgumentNullException.ThrowIfNull(replaceFile);
        _replaceFile = replaceFile;
        _extraPluginDirectories = extraPluginDirectories is null
            ? []
            : [.. extraPluginDirectories.Where(dir => !string.IsNullOrWhiteSpace(dir))];
    }

    public void Save(ProgramDraft draft, string tapPlanPath) => Save(draft, tapPlanPath, preparePeers: null);

    internal void Save(ProgramDraft draft, string tapPlanPath, Func<SharedProcedurePeer[]>? preparePeers)
    {
        ArgumentNullException.ThrowIfNull(draft);
        ArgumentException.ThrowIfNullOrWhiteSpace(tapPlanPath);

        var planId = Path.GetFileNameWithoutExtension(tapPlanPath);
        if (!string.Equals(draft.PlanId, planId, StringComparison.Ordinal))
        {
            throw new AuthoringWorkspaceException(
                $"{AuthoringCompileCodes.PlanIdMismatch}: draft '{draft.PlanId}' does not match '{planId}'.");
        }

        if (_stationContext is not null && !StringComparer.Ordinal.Equals(_stationContext.PlanId, draft.PlanId))
            throw new AuthoringWorkspaceException("Selected station context belongs to another plan.");
        if (draft.Sidecar.SessionDeclarationError() is { } sessionError) throw new AuthoringWorkspaceException(sessionError);
        if (draft.ImportedPlanXml is { } imported)
        {
            SaveImported(draft, imported, tapPlanPath, preparePeers);
            return;
        }

        if (File.Exists(tapPlanPath) && PlanExpressionChecks.UsesExpressions(tapPlanPath))
            throw new AuthoringWorkspaceException($"{AuthoringCompileCodes.ExpressionsNotKept}: '{Path.GetFileName(tapPlanPath)}' uses OpenTAP expressions, which this editor cannot save. The file was not changed. Edit it in an OpenTAP editor, or remove the expressions there (use a Formula Check step for limits) and reopen it here.");

        draft = AuthoringFormulaDeployment.Project(draft);
        if (draft.AuthoringState.IncompleteNumericText.Count != 0)
            throw new AuthoringWorkspaceException("BUILD_INCOMPLETE: Deployment source contains incomplete numeric input.");
        EnsureUniqueChannelKeys(draft.Measure);
        AuthoringReferenceRules.RequireValid(draft);
        AuthoringRecipeCatalog.EnsureScalarLimits(draft);
        var directory = Path.GetDirectoryName(Path.GetFullPath(tapPlanPath));
        if (!string.IsNullOrWhiteSpace(directory))
        {
            _ = Directory.CreateDirectory(directory);
        }

        var libraryHome = LibraryHome;
        if (libraryHome is not null) _ = AuthoringInstrumentCatalog.Discover(libraryHome);
        AuthoringPluginSearch.Search(_extraPluginDirectories);
        var plan = BuildPlan(draft, libraryHome);
        AssertNoDialog(plan);
        var sidecar = CloneSidecar(draft.Sidecar);
        AuthoringCleanup.SyncSidecar(sidecar, draft.Cleanup);
        WritePlanAndSidecar(stream =>
        {
            using var serialized = new MemoryStream();
            plan.Save(serialized);
            AuthoringMeasureSections.WriteCompiledLayout(serialized, stream);
        }, tapPlanPath, sidecar);
    }

    public ProgramDraft Load(string tapPlanPath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(tapPlanPath);
        if (!File.Exists(tapPlanPath))
        {
            throw new AuthoringWorkspaceException($"Test plan not found: {tapPlanPath}");
        }

        var libraryHome = LibraryHome;
        var availableLibraryTypes = libraryHome is null ? new HashSet<string>(StringComparer.Ordinal)
            : AuthoringInstrumentCatalog.Discover(libraryHome).Select(a => a.TypeId).ToHashSet(StringComparer.Ordinal);
        AuthoringPluginSearch.Search(_extraPluginDirectories);
        if (TryLoadImported(tapPlanPath) is { } imported) return imported;
        var plan = LoadPlanWithOpaqueResources(tapPlanPath, availableLibraryTypes);
        var xmlById = IndexStepXml(tapPlanPath);
        var sidecar = ReadSidecar(tapPlanPath);
        return Decompile(Path.GetFileNameWithoutExtension(tapPlanPath), plan, sidecar, xmlById, availableLibraryTypes);
    }

    public DraftWorkspace LoadAll(AuthoringWorkspace workspace)
    {
        ArgumentNullException.ThrowIfNull(workspace);
        var programs = new List<ProgramDraft>(workspace.TapPlanPaths.Count);
        foreach (var path in workspace.TapPlanPaths)
        {
            programs.Add(Load(path));
        }

        return new DraftWorkspace(workspace, programs);
    }

    public void SaveSidecar(string tapPlanPath, ProgramSidecar sidecar)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(tapPlanPath);
        ArgumentNullException.ThrowIfNull(sidecar);
        if (sidecar.SessionDeclarationError() is { } sessionError) throw new AuthoringWorkspaceException(sessionError);
        if (HasCompiledReferenceGuard(tapPlanPath) != (sidecar.ReferenceRules is { Count: > 0 }))
            throw new AuthoringWorkspaceException("REFERENCE_GUARD: Save draft / compile the whole plan when adding or removing golden-reference requirements. The previous compiled files were preserved.");
        if (sidecar.ReferenceRules is { Count: > 0 })
        {
            var compiled = Load(tapPlanPath);
            AuthoringReferenceRules.RequireValid(compiled with { Sidecar = sidecar });
        }
        WriteSidecar(tapPlanPath, sidecar);
    }

    internal static string SidecarPath(string tapPlanPath)
    {
        var id = Path.GetFileNameWithoutExtension(tapPlanPath);
        var dir = Path.GetDirectoryName(tapPlanPath) ?? string.Empty;
        return Path.Combine(dir, $"{id}.program.json");
    }

    internal static ProgramSidecar CloneSidecar(ProgramSidecar sidecar)
    {
        ArgumentNullException.ThrowIfNull(sidecar);
        var json = JsonSerializer.Serialize(sidecar, ProgramCatalogJsonContext.Default.ProgramSidecar);
        return JsonSerializer.Deserialize(json, ProgramCatalogJsonContext.Default.ProgramSidecar)
               ?? throw new AuthoringWorkspaceException("Failed to clone program sidecar.");
    }

    private static ProgramSidecar ReadSidecar(string tapPlanPath)
    {
        var path = SidecarPath(tapPlanPath);
        if (!File.Exists(path))
        {
            return new ProgramSidecar();
        }

        var raw = File.ReadAllText(path);
        if (string.IsNullOrWhiteSpace(raw))
        {
            return new ProgramSidecar();
        }

        _ = ProgramSidecar.RequireSupportedJson(raw);
        var sidecar = JsonSerializer.Deserialize(raw, ProgramCatalogJsonContext.Default.ProgramSidecar)
               ?? new ProgramSidecar();
        if (sidecar.SessionDeclarationError() is { } error) throw new AuthoringWorkspaceException(error);
        return sidecar;
    }

    private static void EnsureUniqueChannelKeys(IReadOnlyList<MeasureNode> nodes)
    {
        if (RepeatedChannelKeys(nodes).FirstOrDefault() is { } key) throw new AuthoringWorkspaceException(DuplicateChannelKey(key));
    }

    /// Channels that more than one step publishes. A plan with such a channel is not saved.
    internal static IReadOnlySet<string> RepeatedChannelKeys(IReadOnlyList<MeasureNode> nodes)
        => EnumerateChannelKeys(nodes).GroupBy(key => key, StringComparer.OrdinalIgnoreCase).Where(group => group.Skip(1).Any())
            .Select(group => group.Key).ToHashSet(StringComparer.OrdinalIgnoreCase);

    internal static string DuplicateChannelKey(string key)
        => $"{AuthoringCompileCodes.DuplicateChannelKey}: ChannelKey '{key}' is used more than once. Give each step its own.";

    private static IEnumerable<string> EnumerateChannelKeys(IReadOnlyList<MeasureNode> nodes)
    {
        foreach (var node in nodes)
        {
            switch (node)
            {
                case MetricNode metric when !string.IsNullOrWhiteSpace(metric.Metric.ChannelKey):
                    yield return metric.Metric.ChannelKey.Trim();
                    break;
                case SectionNode section:
                    foreach (var nested in EnumerateChannelKeys(section.Children)) yield return nested;
                    break;
                case RepeatNode repeat:
                    foreach (var nested in EnumerateChannelKeys(repeat.Children))
                    {
                        yield return nested;
                    }

                    break;
            }
        }
    }

    private static void AssertNoDialog(TestPlan plan)
    {
        foreach (var step in FlattenSteps(plan))
        {
            if (!LooksLikeDialog(step))
            {
                continue;
            }

            throw new AuthoringWorkspaceException(
                $"{AuthoringCompileCodes.DialogStep}: step '{step.Name}' looks like an OpenTAP/OS dialog.");
        }
    }

    internal static bool LooksLikeDialog(ITestStep step)
    {
        var type = step.GetType();
        var name = type.Name;
        var full = type.FullName ?? string.Empty;
        return name.Equals("DialogStep", StringComparison.OrdinalIgnoreCase)
               || name.Contains("MessageBox", StringComparison.OrdinalIgnoreCase)
               || full.Contains("System.Windows.Forms", StringComparison.OrdinalIgnoreCase)
               || full.Contains("OpenTap.Wpf", StringComparison.OrdinalIgnoreCase);
    }

    internal static IEnumerable<ITestStep> FlattenSteps(ITestStepParent parent)
    {
        foreach (var child in parent.ChildTestSteps)
        {
            yield return child;
            foreach (var nested in FlattenSteps(child))
            {
                yield return nested;
            }
        }
    }
}
