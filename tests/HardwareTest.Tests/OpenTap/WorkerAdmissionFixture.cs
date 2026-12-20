using HardwareTest.OpenTap.Host;
using HardwareTest.OpenTap.Host.Worker;
using Xunit;

namespace HardwareTest.Tests.OpenTap;

internal static class WorkerAdmissionFixture
{
    internal static async Task<WorkerRunRequest> RequestAsync(OpenTapWorkerProcess process)
        => FromSnapshot(await process.Request(WorkerProtocol.GetSnapshot, CancellationToken.None));

    internal static WorkerRunRequest FromSnapshot(WorkerEnvelope response)
    {
        Assert.True(response.Ok, response.Error);
        var snapshot = WorkerProtocol.ReadPayload(response, WorkerJsonContext.Default.WorkerSnapshot)!;
        return new WorkerRunRequest
        {
            Admission = OpenTapRunAdmission.Capture(snapshot.PlanLoadId!.Value, snapshot.LoadedProgramArtifactIdentity,
                snapshot.StepTree, snapshot.ReferenceAcquisition, null, true)
        };
    }
}
