using System.Text.Json;

namespace HardwareTest.OpenTap.Host;

/// Deployment-owned approval for the exact external program bytes admitted by a physical Worker.
internal sealed class ProgramDeploymentApproval
{
    private const string ReceiptFileName = "station-receipt.json";
    private const long MaxReceiptBytes = 4 * 1024 * 1024;
    private readonly string _receiptPath;
    private readonly string _planInventoryPath;
    private readonly string _sidecarInventoryPath;
    private readonly string _planSha256;
    private readonly string _sidecarSha256;

    private ProgramDeploymentApproval(
        string receiptPath,
        string planInventoryPath,
        string sidecarInventoryPath,
        string planSha256,
        string sidecarSha256)
    {
        _receiptPath = receiptPath;
        _planInventoryPath = planInventoryPath;
        _sidecarInventoryPath = sidecarInventoryPath;
        _planSha256 = planSha256;
        _sidecarSha256 = sidecarSha256;
    }

    internal static ProgramDeploymentApproval Require(
        string planPath,
        string planSha256,
        string sidecarPath,
        string sidecarSha256,
        string? installationRoot = null)
    {
        var root = Path.GetFullPath(installationRoot
            ?? Path.Combine(AppContext.BaseDirectory, ".."));
        var fullPlanPath = RequireRegularFile(planPath, "compiled plan");
        var fullSidecarPath = RequireRegularFile(sidecarPath, "program sidecar");
        var planInventoryPath = InventoryPath(root, fullPlanPath);
        var sidecarInventoryPath = InventoryPath(root, fullSidecarPath);
        if (!planInventoryPath.StartsWith("app/Programs/", StringComparison.Ordinal)
            || !sidecarInventoryPath.StartsWith("app/Programs/", StringComparison.Ordinal))
        {
            throw ApprovalError("Physical programs must be installed below the deployment's app/Programs directory.");
        }

        var receiptPath = RequireRegularFile(Path.Combine(root, ReceiptFileName), "station deployment receipt");
        ValidateReceipt(receiptPath, planInventoryPath, planSha256, sidecarInventoryPath, sidecarSha256);
        return new ProgramDeploymentApproval(
            receiptPath,
            planInventoryPath,
            sidecarInventoryPath,
            planSha256,
            sidecarSha256);
    }

    internal void Revalidate()
        => ValidateReceipt(_receiptPath, _planInventoryPath, _planSha256, _sidecarInventoryPath, _sidecarSha256);

    private static void ValidateReceipt(
        string receiptPath,
        string planInventoryPath,
        string planSha256,
        string sidecarInventoryPath,
        string sidecarSha256)
    {
        if (!IsSha256(planSha256) || !IsSha256(sidecarSha256))
        {
            throw ApprovalError("The loaded program does not have complete SHA-256 identities.");
        }

        try
        {
            var receipt = new FileInfo(RequireRegularFile(receiptPath, "station deployment receipt"));
            if (receipt.Length > MaxReceiptBytes)
            {
                throw ApprovalError("The station deployment receipt is unexpectedly large.");
            }

            using var document = JsonDocument.Parse(File.ReadAllBytes(receipt.FullName), new JsonDocumentOptions { MaxDepth = 32 });
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object
                || !root.TryGetProperty("schemaVersion", out var schema)
                || !schema.TryGetInt32(out var schemaVersion)
                || schemaVersion != 1
                || !root.TryGetProperty("plan", out var approvedPlan)
                || approvedPlan.ValueKind != JsonValueKind.String
                || !string.Equals(approvedPlan.GetString(), planInventoryPath, StringComparison.Ordinal)
                || !root.TryGetProperty("files", out var files)
                || files.ValueKind != JsonValueKind.Array)
            {
                throw ApprovalError("The station deployment receipt does not approve this program path.");
            }

            string? approvedPlanSha256 = null;
            string? approvedSidecarSha256 = null;
            foreach (var file in files.EnumerateArray())
            {
                if (file.ValueKind != JsonValueKind.Object
                    || !file.TryGetProperty("path", out var pathProperty)
                    || pathProperty.ValueKind != JsonValueKind.String
                    || !file.TryGetProperty("sha256", out var hashProperty)
                    || hashProperty.ValueKind != JsonValueKind.String)
                {
                    continue;
                }

                var path = pathProperty.GetString();
                var hash = hashProperty.GetString();
                if (string.Equals(path, planInventoryPath, StringComparison.Ordinal))
                {
                    if (approvedPlanSha256 is not null) throw ApprovalError("The station deployment receipt lists the plan more than once.");
                    approvedPlanSha256 = hash;
                }
                else if (string.Equals(path, sidecarInventoryPath, StringComparison.Ordinal))
                {
                    if (approvedSidecarSha256 is not null) throw ApprovalError("The station deployment receipt lists the sidecar more than once.");
                    approvedSidecarSha256 = hash;
                }
            }

            if (!HashEquals(approvedPlanSha256, planSha256)
                || !HashEquals(approvedSidecarSha256, sidecarSha256))
            {
                throw ApprovalError("The loaded plan and sidecar bytes do not match the station deployment inventory.");
            }
        }
        catch (InvalidOperationException error) when (error.Message.StartsWith("PROGRAM_APPROVAL_REQUIRED:", StringComparison.Ordinal))
        {
            throw;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException or ArgumentException)
        {
            throw ApprovalError("The station deployment receipt could not be validated.", error);
        }
    }

    private static string RequireRegularFile(string path, string description)
    {
        var fullPath = Path.GetFullPath(path);
        if (!File.Exists(fullPath) || File.GetAttributes(fullPath).HasFlag(FileAttributes.ReparsePoint))
        {
            throw ApprovalError($"The {description} is missing or is not a regular deployment file.");
        }

        return fullPath;
    }

    private static string InventoryPath(string root, string path)
    {
        var relative = Path.GetRelativePath(root, path);
        if (Path.IsPathRooted(relative) || relative == ".."
            || relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal)
            || relative.StartsWith(".." + Path.AltDirectorySeparatorChar, StringComparison.Ordinal))
        {
            throw ApprovalError("The program is outside the approved station installation.");
        }

        return relative.Replace(Path.DirectorySeparatorChar, '/');
    }

    private static bool HashEquals(string? expected, string actual)
        => IsSha256(expected) && string.Equals(expected, actual, StringComparison.OrdinalIgnoreCase);

    private static bool IsSha256(string? value)
        => value is { Length: 64 } && value.All(Uri.IsHexDigit);

    private static InvalidOperationException ApprovalError(string message, Exception? inner = null)
        => new($"PROGRAM_APPROVAL_REQUIRED: {message} Redeploy the approved station payload before physical execution.", inner);
}
