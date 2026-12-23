using System.ComponentModel;
using System.Text.Json;
using HardwareTest.Core.Settings;

namespace HardwareTest.Deployment;

public sealed partial class StationDeployment
{
    public static Task<StationSmokeReceipt> SmokeAsync(string installation, string evidenceDirectory, CancellationToken cancellationToken = default)
        => SmokeProgramsAsync(installation, evidenceDirectory, null, cancellationToken);

    public static async Task<StationSmokeReceipt> SmokeProgramsAsync(string installation, string evidenceDirectory,
        IReadOnlyList<string>? programs, CancellationToken cancellationToken = default)
    {
        installation = Path.GetFullPath(installation);
        evidenceDirectory = Path.GetFullPath(evidenceDirectory);
        RequireSeparateOutput(installation, evidenceDirectory);
        var receipt = await VerifyAsync(installation, cancellationToken).ConfigureAwait(false);
        var selected = SelectPrograms(receipt.Programs, programs);
        if (receipt.SchemaVersion == 1)
            return await SmokeOneAsync(installation, evidenceDirectory, receipt, receipt.Programs[0], cancellationToken).ConfigureAwait(false);

        return await SmokeBatchAsync(receipt.Programs, selected, evidenceDirectory,
            (entry, folder) => SmokeOneAsync(installation, folder, receipt, entry, cancellationToken), cancellationToken).ConfigureAwait(false);
    }

    internal static HashSet<string> SelectPrograms(StationProgramReceipt[] entries, IReadOnlyList<string>? requested)
    {
        var available = entries.Select(entry => entry.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (requested is null) return available;
        var selected = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var id in requested)
        {
            if (!available.Contains(id) || !selected.Add(id))
                throw new InvalidDataException($"Unknown or duplicate smoke program '{id}'. Check the installed receipt.");
        }

        if (selected.Count == 0) throw new InvalidDataException("Specify at least one installed program or test the complete station.");
        return selected;
    }

    internal static async Task<StationSmokeReceipt> SmokeBatchAsync(StationProgramReceipt[] entries, HashSet<string> selected,
        string directory, Func<StationProgramReceipt, string, Task<StationSmokeReceipt>> run, CancellationToken token)
    {
        DeploymentFiles.RequireRegular(directory);
        if (Path.Exists(directory)) throw new IOException("Choose a new smoke evidence directory.");
        _ = Directory.CreateDirectory(directory);
        using var lease = File.Open(Path.Combine(directory, ".smoke"), FileMode.CreateNew, FileAccess.Write);
        var outcomes = new List<StationSmokeOutcome>();
        var reports = new List<string>();
        var samples = 0;
        var rows = 0;
        foreach (var entry in entries)
        {
            token.ThrowIfCancellationRequested();
            if (!selected.Contains(entry.Id))
            {
                outcomes.Add(new(entry.Id, "Omitted", null, null));
                continue;
            }
            var folder = DeploymentFiles.Under(directory, entry.Id);
            string? runId = null;
            try
            {
                var child = await run(entry, folder).ConfigureAwait(false);
                runId = ChildRunId(child, entry.Simulation);
                if (child.Simulation != entry.Simulation)
                    throw new InvalidDataException("The smoke result does not match the approved program, scenario and digest.");
                if (child.Result != "Passed" || runId is null || child.Reports is null || child.Reports.Any(string.IsNullOrWhiteSpace)
                    || child.Samples < 0 || child.EvaluatedRows < 0)
                {
                    throw new InvalidDataException("The program did not return a passing smoke receipt.");
                }

                if (child.Samples > int.MaxValue - samples || child.EvaluatedRows > int.MaxValue - rows)
                    throw new InvalidDataException("This program would exceed the station smoke count limit.");

                var paths = child.Reports.Select(file => DeploymentFiles.Under(folder, file.Replace(Path.DirectorySeparatorChar, '/'))).ToArray();
                if (!paths.All(File.Exists)) throw new InvalidDataException("A smoke report is missing.");
                reports.AddRange(paths.Select(file => DeploymentFiles.Relative(directory, file)));
                samples = checked(samples + child.Samples);
                rows = checked(rows + child.EvaluatedRows);
                outcomes.Add(new(entry.Id, "Passed", runId, null) { Simulation = child.Simulation });
            }
            catch (Exception error) when (!token.IsCancellationRequested
                && error is IOException or InvalidDataException or JsonException or UnauthorizedAccessException or OperationCanceledException or Win32Exception)
            {
                var message = error is OperationCanceledException ? "Smoke timed out." : error.Message;
                if (message.Length > 1024) message = message[..1023] + "…";
                runId ??= SavedRunId(folder, entry.Simulation);
                outcomes.Add(new(entry.Id, "Failed", runId, message) { Simulation = runId is null ? null : entry.Simulation });
            }
        }

        token.ThrowIfCancellationRequested();
        var failed = outcomes.Where(item => item.Result == "Failed").Select(item => item.Id).ToArray();
        var batch = StationSmokeReceipt.Batch(Guid.NewGuid().ToString("N"), [.. outcomes], samples, rows, [.. reports]);
        var manifest = Path.Combine(directory, SmokeReceiptName);
        DeploymentFiles.Write(manifest, batch, StationDeploymentJson.Default.StationSmokeReceipt);
        if (failed.Length > 0)
            throw new InvalidDataException($"Station smoke failed for {string.Join(", ", failed)}. Review {manifest}.");
        return batch;
    }

    private static string? ChildRunId(StationSmokeReceipt child, StationScenario? expected)
        => child.Programs is null && child.Simulation == expected && StationSmokeOutcome.ValidRunId(child.RunId)
            ? child.RunId : null;

    private static StationSmokeReceipt ReadChildReceipt(string folder)
    {
        using var input = ReadStationDocument(Path.Combine(folder, SmokeReceiptName));
        return JsonSerializer.Deserialize(input, StationDeploymentJson.Default.StationSmokeReceipt)
            ?? throw new InvalidDataException("The Operator returned an empty smoke receipt.");
    }

    // The Operator can save a failed measurement and its receipt before exiting nonzero.
    private static string? SavedRunId(string folder, StationScenario? expected)
    {
        try
        {
            return ChildRunId(ReadChildReceipt(folder), expected);
        }
        catch (Exception error) when (error is IOException or InvalidDataException or JsonException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static async Task<StationSmokeReceipt> SmokeOneAsync(string installation, string evidenceDirectory,
        StationReceipt receipt, StationProgramReceipt entry, CancellationToken cancellationToken)
    {
        var smoke = entry.Smoke ?? throw new InvalidDataException("The station recipe has no smoke test.");
        var app = Path.Combine(installation, "app");
        var data = Path.Combine(installation, "data");
        if (!Directory.Exists(data)) throw new DirectoryNotFoundException("Install the station payload before smoke testing.");
        if (smoke.UseApprovedNativeGpibSimulation)
        {
            foreach (var name in new[] { "settings.json", entry.Simulation?.FileName ?? NativeGpibSimulationContract.StagedFileName })
            {
                var expected = receipt.Files.SingleOrDefault(file => file.Path == "seed/" + name)
                    ?? throw new InvalidDataException($"The station receipt does not contain the approved smoke input '{name}'.");
                var installed = DeploymentFiles.Under(data, name);
                if (await DeploymentFiles.HashAsync(installed, cancellationToken).ConfigureAwait(false) != expected.Sha256)
                    throw new InvalidDataException($"Installed smoke input '{name}' differs from its approved seed.");
            }
        }
        var evidence = Path.GetDirectoryName(evidenceDirectory) ?? throw new IOException("Choose a new evidence directory below a parent directory.");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(smoke.TimeoutSeconds + 15));
        var request = new StationSmokeRequest(DeploymentFiles.Under(installation, entry.Plan), evidenceDirectory,
            [.. receipt.PluginDirectories.Select(path => DeploymentFiles.Under(data, path))], smoke)
        { Simulation = entry.Simulation };
        DeploymentFiles.RequireRegular(evidenceDirectory);
        _ = Directory.CreateDirectory(evidence);
        var requestPath = Path.Combine(evidence, $".smoke-{Guid.NewGuid():N}.json");
        try
        {
            DeploymentFiles.Write(requestPath, request, StationDeploymentJson.Default.StationSmokeRequest);
            _ = await DeploymentProcess.RunAsync(Executable(app, "HardwareTest"), ["--deployment-smoke", requestPath], evidence, timeout.Token).ConfigureAwait(false);
            return ReadChildReceipt(evidenceDirectory);
        }
        finally { File.Delete(requestPath); }
    }
}
