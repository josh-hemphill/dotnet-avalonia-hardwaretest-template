namespace HardwareTest.Core.Runs;

/// Effective simulation evidence from station admission and the Worker.
public sealed record RunSimulationEvidence(string Mode, string Digest, string? Scenario = null);
