namespace HardwareTest.Core.Runs;

/// Effective simulation evidence from station admission and the Worker.
public sealed record RunSimulationEvidence(string Mode, string Digest, string? Scenario = null)
{
    internal static void RequireMode(TestRunRecord run, bool scripted)
    {
        if (scripted != (run.Simulation is not null))
            throw new InvalidDataException("This evidence belongs to a different execution mode. Open the station with the matching production or scripted profile.");
    }

    public static string RunsDirectory(string dataDirectory, bool scripted)
        => Path.Combine(dataDirectory, scripted ? "training-runs" : "runs");
}
