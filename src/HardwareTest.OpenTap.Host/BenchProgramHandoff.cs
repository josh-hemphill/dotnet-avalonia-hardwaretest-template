using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Xml.Linq;
using HardwareTest.Core.Settings;

namespace HardwareTest.OpenTap.Host;

/// Identifies the exact compiled pair published for a local bench handoff.
public sealed record BenchProgramReceipt
{
    public int SchemaVersion { get; init; } = 1;
    public string PlanId { get; init; } = string.Empty;
    public string ExportId { get; init; } = string.Empty;
    public DateTimeOffset ExportedAt { get; init; }
    public long? SourceRevision { get; init; }
    public string PlanSha256 { get; init; } = string.Empty;
    public string SidecarSha256 { get; init; } = string.Empty;
    public string RequiredOperatorCapability { get; init; } = string.Empty;
}

public static class BenchProgramHandoff
{
    public const string ReceiptFileName = "bench-program.json";

    public static string Hash(ReadOnlySpan<byte> bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));

    internal static string RequiredCapability(byte[] settings)
    {
        using var reader = new StreamReader(new MemoryStream(settings), new System.Text.UTF8Encoding(false, true));
        using var document = JsonDocument.Parse(reader.ReadToEnd());
        return ProgramReportContract.RequiredCapability(document.RootElement);
    }

    public static void RequireCustomPlanId(string id)
    {
        if (string.IsNullOrWhiteSpace(id) || id != Path.GetFileName(id) || id is "." or ".."
            || id.StartsWith('.') || id.IndexOfAny(['/', '\\', ':']) >= 0)
        {
            throw new InvalidOperationException("Choose a valid unique program ID before preparing bench files.");
        }

        if (id.Equals("sample", StringComparison.OrdinalIgnoreCase)
            || id.Equals("board-demo", StringComparison.OrdinalIgnoreCase)
            || id.Equals("sweep-demo", StringComparison.OrdinalIgnoreCase)
            || id.Equals("timing-demo", StringComparison.OrdinalIgnoreCase)
            || id.Equals("envelope-sweep-demo", StringComparison.OrdinalIgnoreCase)
            || id.Equals("station-health", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException($"Program ID '{id}' belongs to a built-in factory. Create a test plan with a unique ID to prepare a custom bench program.");
        }
    }

    public static IEnumerable<string> EnumeratePlanFiles(string root)
    {
        foreach (var file in Directory.EnumerateFiles(root, "*.TapPlan")) yield return file;
        foreach (var directory in Directory.EnumerateDirectories(root).Order(StringComparer.Ordinal))
        {
            var id = Path.GetFileName(directory);
            if (id.StartsWith('.') || File.GetAttributes(directory).HasFlag(FileAttributes.ReparsePoint)) continue;
            if (File.Exists(Path.Combine(directory, ReceiptFileName)))
            {
                foreach (var file in Directory.EnumerateFiles(directory, "*.TapPlan")) yield return file;
                continue;
            }

            // Workspace packs can retain a nested path. Only expose the enclosing program's ID
            // and only from a directory containing its own handoff receipt.
            foreach (var file in NestedPlans(directory, id)) yield return file;
        }
    }

    private static IEnumerable<string> NestedPlans(string root, string id)
    {
        var options = new EnumerationOptions
        {
            RecurseSubdirectories = true,
            AttributesToSkip = FileAttributes.ReparsePoint | FileAttributes.Hidden | FileAttributes.System,
        };
        foreach (var receipt in Directory.EnumerateFiles(root, ReceiptFileName, options).Order(StringComparer.Ordinal))
        {
            var plan = Path.Combine(Path.GetDirectoryName(receipt)!, id + ".TapPlan");
            if (File.Exists(plan) && !File.GetAttributes(plan).HasFlag(FileAttributes.ReparsePoint)) yield return plan;
        }
    }

    internal static BenchProgramReceipt? ReadReceipt(string planPath)
    {
        var path = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(planPath))!, ReceiptFileName);
        if (!File.Exists(path)) return null;
        var receipt = JsonSerializer.Deserialize(File.ReadAllText(path), BenchHandoffJsonContext.Default.BenchProgramReceipt)
            ?? throw new InvalidOperationException("The bench handoff receipt is empty. Prepare and copy the complete program again.");
        if (receipt.SchemaVersion != 1)
            throw new InvalidOperationException("This bench handoff receipt uses an unsupported version. Prepare the program with a supported authoring app.");
        if (receipt.RequiredOperatorCapability is not ("" or ProgramReportContract.References or ProgramReportContract.Plots
            or ProgramReportContract.Both or ProgramSessionFormat.Extended or ProgramSessionFormat.Both
            or ProgramReportContract.PlotsAndFields or ProgramReportContract.All))
        {
            throw new InvalidOperationException("This program requires operator features that this app does not support. Use the matching operator app and authoring build.");
        }

        RequireCustomPlanId(receipt.PlanId);
        if (receipt.PlanId != Path.GetFileNameWithoutExtension(planPath)
            || string.IsNullOrWhiteSpace(receipt.ExportId))
        {
            throw new InvalidOperationException("The bench handoff receipt belongs to another program. Copy the complete prepared program folder again.");
        }

        return receipt;
    }

    /// Legacy loose plans remain supported. A present receipt must match both files.
    public static BenchProgramReceipt? ValidateProgram(string planPath)
    {
        var receipt = ReadReceipt(planPath);
        if (receipt is null) return null;
        var sidecar = Path.ChangeExtension(planPath, ".program.json");
        var sidecarBytes = File.Exists(sidecar) ? File.ReadAllBytes(sidecar) : null;
        if (sidecarBytes is null || Hash(File.ReadAllBytes(planPath)) != receipt.PlanSha256
            || Hash(sidecarBytes) != receipt.SidecarSha256)
        {
            throw new InvalidOperationException("The compiled plan and operator settings do not match their bench receipt. Prepare and copy the complete program folder again.");
        }

        if (RequiredCapability(sidecarBytes) != receipt.RequiredOperatorCapability)
            throw new InvalidOperationException("The bench receipt does not declare the required Operator features. Prepare the complete program again.");

        if (receipt.RequiredOperatorCapability is ProgramReportContract.References or ProgramReportContract.Both
            or ProgramSessionFormat.Both or ProgramReportContract.All)
        {
            var guard = typeof(Plugins.Basic.RequireOperatorReferenceAcceptanceStep).FullName;
            var hasGuard = XDocument.Load(planPath).Descendants().Attributes()
                .Any(attribute => attribute.Name.LocalName == "type"
                    && attribute.Value.Split(',')[0].Trim().Replace("emb:", string.Empty, StringComparison.Ordinal) == guard);
            if (!hasGuard)
                throw new InvalidOperationException("The reference-dependent program has no runtime compatibility guard. Recompile it with the matching authoring app and prepare the complete bench copy again.");
        }
        return receipt;
    }

    private static string DescribeCapability(string capability) => capability switch
    {
        ProgramReportContract.References => "Golden-reference acceptance",
        ProgramReportContract.Plots => "Program report plot defaults",
        ProgramReportContract.Both => "Golden-reference acceptance and program report plot defaults",
        ProgramSessionFormat.Extended => "Constrained session fields (v2)",
        ProgramSessionFormat.Both => "Golden-reference acceptance and constrained session fields (v2)",
        ProgramReportContract.PlotsAndFields => "Program report plot defaults and constrained session fields (v2)",
        ProgramReportContract.All => "Golden-reference acceptance, program report plot defaults and constrained session fields (v2)",
        "" => "Standard program execution",
        _ => "Unsupported Operator feature",
    };

    public static string Describe(BenchProgramReceipt receipt)
        => $"Program: {receipt.PlanId}\nExport: {receipt.ExportId}\nPrepared: {receipt.ExportedAt:O}\n"
            + $"Source revision: {receipt.SourceRevision?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "Imported compiled files"}\n"
            + $"Required operator features: {DescribeCapability(receipt.RequiredOperatorCapability)}\n"
            + $"Plan SHA-256: {receipt.PlanSha256}\nSettings SHA-256: {receipt.SidecarSha256}";
}

[JsonSourceGenerationOptions(WriteIndented = true, PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(BenchProgramReceipt))]
public partial class BenchHandoffJsonContext : JsonSerializerContext;
