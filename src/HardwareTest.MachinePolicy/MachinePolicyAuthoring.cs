namespace HardwareTest.MachinePolicy;

/// <summary>Validates every executable input to a production authoring stage against one protected policy snapshot.</summary>
public static class MachinePolicyAuthoring
{
    public static MachinePolicySnapshot Require(string releaseSha256, string runtimeIdentifier,
        string buildHost, string tool, string runtime, string home,
        CancellationToken cancellationToken = default, MachinePolicySnapshot? approvalPolicy = null)
    {
        if (!MachinePolicyStore.IsSha256(releaseSha256) || string.IsNullOrWhiteSpace(runtimeIdentifier))
            throw new InvalidDataException("Production authoring requires a release digest and runtime identifier.");
        cancellationToken.ThrowIfCancellationRequested();
        var stage = Path.GetDirectoryName(Path.GetFullPath(runtime))!;
        var relativeTool = Path.GetRelativePath(stage, Path.GetFullPath(tool));
        if (runtimeIdentifier != System.Runtime.InteropServices.RuntimeInformation.RuntimeIdentifier
            || Path.IsPathRooted(relativeTool) || relativeTool == ".."
            || relativeTool.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal))
            throw new InvalidDataException("The authoring tool and runtime must belong to the same native release stage.");
        var policy = approvalPolicy ?? MachinePolicyStore.LoadRequired(cancellationToken);
        _ = policy.RequireAuthoring(releaseSha256, runtimeIdentifier,
            MachinePolicyInventory.HashFile(buildHost, cancellationToken),
            MachinePolicyInventory.HashFile(tool, cancellationToken),
            MachinePolicyInventory.HashFile(runtime, cancellationToken),
            MachinePolicyInventory.HashStage(stage, cancellationToken),
            MachinePolicyInventory.HashHome(home, cancellationToken));
        return policy;
    }
}
