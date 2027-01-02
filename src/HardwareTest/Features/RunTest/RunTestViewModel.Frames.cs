using System.Collections.Generic;
using HardwareTest.OpenTap.Host;
using HardwareTest.OpenTap.Plugins.Basic;

namespace HardwareTest.Features.RunTest;

/// What the progress pump hands to the UI thread.
public partial class RunTestViewModel
{
    private sealed record StepUpdate(string? Id, string? Path, string? Status, string? Verdict, string? KeyValue)
    {
        public StepUpdate WithFallback(StepUpdate earlier) => new(
            Id ?? earlier.Id, Path ?? earlier.Path, Status ?? earlier.Status,
            Verdict ?? earlier.Verdict, KeyValue ?? earlier.KeyValue);
    }

    /// One coalesced progress snapshot handed from the ingest lock to the UI thread.
    private sealed class PendingFrame
    {
        public string? Status { get; init; }
        public double Percent { get; init; }
        public MeasurementSampleEvent? Sample { get; init; }
        public string? SampleStepPath { get; init; }
        public MeasurementSampleEvent[] CaptureSamples { get; init; } = [];
        public (MeasurementSampleEvent Sample, string? Path)[] Bands { get; init; } = [];
        public List<MeasurementEventMark>? Events { get; init; }
        public bool Force { get; init; }
        public bool Awaiting { get; init; }
        public string? Prompt { get; init; }
        public OperatorInteractionRequest? InteractionRequest { get; init; }
        public List<string>? Details { get; init; }
        public StepUpdate[] StepUpdates { get; init; } = [];
        public string? StepPath { get; init; }
        public string? StepName { get; init; }
        public string? IterationText { get; init; }
        public bool Readout { get; init; }
        public bool Progress { get; init; }
    }
}
