using System.Text.Json.Serialization;
using HardwareTest.Core.IO;
using HardwareTest.Core.Settings;

namespace HardwareTest.Core.Runs;

// Read only ownership fields, without restoring unrelated backups, binding
// evidence, creating run directories, or materializing samples and reports.
[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(SuiteMembership))]
internal partial class MembershipContext : JsonSerializerContext;

internal sealed record SuiteMembership(List<SuiteMemberId>? PlanRuns)
{
    // RenderSuiteAsync always persists this aggregate-only field, even as
    // an empty map. Implicit reports have no suite-run.json to identify them.
    internal static bool IsAggregate(TestRunRecord run) => run.SuiteHealthVariances is not null;

    internal static bool HasDocument(string path) => Exists(path) || Exists(path + ".bak");

    // File.Exists and Directory.Exists also return false on access and I/O errors.
    // Only a confirmed missing name is safe to treat as an empty reservation.
    internal static bool Exists(string path)
    {
        try { _ = File.GetAttributes(path); return true; }
        catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException)
        {
            return false;
        }
    }

    internal static void RequireMatchingSchema(int version, int embeddedVersion)
    {
        if (version != embeddedVersion)
            throw new InvalidOperationException("The run schema differs from a saved suite member. Reload the original suite.");
    }

    internal static async Task RequireAvailableAsync(IRunStore store, string root, IEnumerable<TestRunRecord> runs,
        string? aggregate, bool checkMembers, CancellationToken token, Dictionary<string, int>? existingMembers = null)
    {
        var names = new Dictionary<string, (string Directory, TestRunRecord? Run)>(StringComparer.OrdinalIgnoreCase);
        foreach (var run in runs) Add(run.RunId, run);
        if (aggregate is not null) Add(aggregate, null);

        // A genuinely absent destination can be created after ownership is
        // settled. If a path already resolves it must have the exact spelling,
        // even when it is an empty folder on a case-preserving volume.
        var missing = store is FileRunStore
            ? names.Values.Select(item => item.Directory).ToHashSet(StringComparer.Ordinal) : null;
        RunEvidenceFiles.RequireOrdinaryDirectory(root);
        foreach (var directory in Directory.EnumerateDirectories(root))
        {
            token.ThrowIfCancellationRequested();
            _ = missing?.Remove(Path.GetFileName(directory));
            CheckAlias(directory, "run.json");
        }
        if (missing is not null && missing.Any(name => Exists(Path.Combine(root, name)))) throw FolderMismatch();

        var suites = Path.Combine(root, "suites");
        var suiteFolder = aggregate is null ? null : PortableFileNames.Sanitize(aggregate);
        var cache = (store as FileRunStore)?.Memberships ?? new(MembershipContext.Default.SuiteMembership);
        if (!Exists(suites))
        {
            cache.Trim(0);
            return;
        }
        RunEvidenceFiles.RequireOrdinaryDirectory(suites);
        var observed = 0;
        foreach (var directory in Directory.EnumerateDirectories(suites))
        {
            token.ThrowIfCancellationRequested();
            if (Path.GetFileName(directory) == suiteFolder) suiteFolder = null;
            CheckAlias(directory, "suite-run.json");
            if (!checkMembers) continue;

            // Retention may remove a run while a suite still embeds its ID.
            var path = Path.Combine(directory, "suite-run.json");
            // A small projection can parse a primary whose full header or
            // body would trigger recovery. Reserve names in both revisions.
            CheckMembers(await TryReadAsync(path).ConfigureAwait(false));
            CheckMembers(await TryReadAsync(path + ".bak").ConfigureAwait(false));

            void CheckMembers(SuiteMembership? saved)
            {
                if (saved?.PlanRuns is null) return;
                foreach (var member in saved.PlanRuns)
                {
                    if (member?.PortableName is null || !names.TryGetValue(member.PortableName, out var requested)) continue;
                    if (requested.Run is null || requested.Run.RunId != member.RunId)
                        throw new InvalidDataException("A saved suite member already uses this directory. Choose a unique ID.");
                    if (requested.Run.HasWorkerLoss)
                        throw new InvalidOperationException("Partial worker diagnostics cannot replace a saved suite member.");
                    if (IsAggregate(requested.Run))
                        throw new InvalidOperationException("A saved suite member cannot become a suite aggregate.");
                    RunSimulationEvidence.RequireMode(requested.Run, member.Simulation is not null);
                    if (requested.Run.InitialPlotPolicy != member.InitialPlotPolicy)
                        throw new InvalidOperationException("Reload the original run to preserve its saved plot policy.");
                    if (requested.Run.Selection != member.Selection)
                        throw new InvalidOperationException("Reload the original run to preserve its saved step selection.");
                    if (requested.Run.IsDiagnosticSelection != (member.ExecutionScope == RunExecutionScopes.DiagnosticSelection))
                        throw new InvalidOperationException("The saved diagnostic scope cannot be changed. Reload the original run.");
                    // Suite saves reconcile a fresh DTO with its stored run before
                    // comparing versions. A direct first write has no separate run.
                    if (existingMembers is null)
                        RequireMatchingSchema(requested.Run.SchemaVersion, member.SchemaVersion);
                    else if (!existingMembers.TryAdd(requested.Run.RunId, member.SchemaVersion))
                        RequireMatchingSchema(existingMembers[requested.Run.RunId], member.SchemaVersion);
                }
            }

            async ValueTask<SuiteMembership?> TryReadAsync(string document)
            {
                try
                {
                    if (!Exists(document)) return null;
                    observed++;
                    return await cache.ReadAsync(directory, document, token).ConfigureAwait(false);
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException)
                {
                    // DocumentCache already handles malformed JSON. An interrupted
                    // read can hide the only copy of a retained member.
                    throw new IOException("Cannot confirm saved suite membership. Restore access to the suite files and retry.", error);
                }
            }
        }

        if (suiteFolder is not null && Exists(Path.Combine(suites, suiteFolder))) throw FolderMismatch();
        if (checkMembers) cache.Trim(observed);

        static InvalidDataException FolderMismatch()
        {
            return new(
                "A destination folder is missing or its spelling differs from the requested ID. Check the folder names and retry with a fresh ID.");
        }

        static string Key(string name)
        {
            return name.TrimEnd('.', ' ');
        }

        void Add(string id, TestRunRecord? run)
        {
            var name = PortableFileNames.Sanitize(id);
            if (OperatingSystem.IsWindows() && name != Key(name)) throw FolderMismatch();
            names.Add(Key(name), (name, run));
        }

        void CheckAlias(string directory, string document)
        {
            var name = Path.GetFileName(directory);
            if (names.TryGetValue(Key(name), out var requested) && name != requested.Directory
                && HasDocument(Path.Combine(directory, document)))
            {
                throw new InvalidDataException("A different saved run or suite already uses this portable directory name.");
            }
        }
    }
}

internal sealed record SuiteMemberId(string? RunId, string? ExecutionScope, int SchemaVersion,
    RunSimulationEvidence? Simulation, RunSelectionEvidence? Selection, ReportPlotPolicy? InitialPlotPolicy)
{
    internal string? PortableName { get; } = string.IsNullOrWhiteSpace(RunId)
        ? null : PortableFileNames.Sanitize(RunId).TrimEnd('.', ' ');
}
