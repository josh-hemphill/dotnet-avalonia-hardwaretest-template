namespace HardwareTest.Core.Runs;

/// Effective simulation evidence from station admission and the Worker.
public sealed record RunSimulationEvidence(string Mode, string Digest, string? Scenario = null)
{
    public static string RunsDirectory(string dataDirectory, bool scripted)
        => Path.Combine(dataDirectory, scripted ? "training-runs" : "runs");
}
