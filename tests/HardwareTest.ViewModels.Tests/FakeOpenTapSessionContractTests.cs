using HardwareTest.OpenTap.Host;
using HardwareTest.Session.Contracts;
using HardwareTest.ViewModels.Tests.Fakes;
using Xunit;

namespace HardwareTest.ViewModels.Tests;

public sealed class FakeOpenTapSessionContractTests : OpenTapSessionContractTests
{
    [Fact]
    public async Task External_identity_survives_failed_load_and_built_in_load_clears_it()
    {
        var root = Directory.CreateTempSubdirectory("fake-plan-identity-");
        try
        {
            var path = Path.Combine(root.FullName, "external.TapPlan");
            var sidecarPath = Path.ChangeExtension(path, ".program.json");
            await File.WriteAllBytesAsync(path, "fake plan bytes"u8.ToArray());
            await File.WriteAllBytesAsync(sidecarPath, "fake sidecar bytes"u8.ToArray());
            var expected = new OpenTapProgramArtifactIdentity(
                BenchProgramHandoff.Hash(await File.ReadAllBytesAsync(path)),
                BenchProgramHandoff.Hash(await File.ReadAllBytesAsync(sidecarPath)));
            var session = new FakeOpenTapSession(preloadSample: false);

            await session.LoadPlanAsync(path);
            Assert.Equal(expected, session.LoadedProgramArtifactIdentity);
            session.ThrowOnLoad = true;
            _ = await Assert.ThrowsAsync<InvalidOperationException>(() => session.LoadSampleProgramAsync());
            Assert.Equal(expected, session.LoadedProgramArtifactIdentity);

            session.ThrowOnLoad = false;
            await session.LoadSampleProgramAsync();
            Assert.Null(session.LoadedProgramArtifactIdentity);
            Assert.Null(session.LoadedPlanSha256);
            Assert.Null(session.LoadedProgramSidecarSha256);
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    protected override Task<IOpenTapSession> CreateUnloadedSessionAsync()
        => Task.FromResult<IOpenTapSession>(new FakeOpenTapSession(preloadSample: false));

    protected override async Task<IOpenTapSession> CreateLoadedSessionAsync(ContractPlan plan)
    {
        var session = new FakeOpenTapSession(preloadSample: false)
        {
            Delay = TimeSpan.FromMilliseconds(400),
        };

        if (ReferenceEquals(plan, ContractPlan.Simple))
        {
            await session.LoadPlanShapeAsync(PlanShapeFixtures.FlatLeavesName);
        }
        else if (ReferenceEquals(plan, ContractPlan.WithLoop))
        {
            session.EmitLoopProgress = true;
            await session.LoadSweepDemoProgramAsync();
        }
        else if (ReferenceEquals(plan, ContractPlan.WithInteraction))
        {
            session.EmitOperatorInteractionDuringRun = true;
            await session.LoadSampleProgramAsync();
        }
        else
        {
            throw new ArgumentOutOfRangeException(nameof(plan), plan.Id, "Unknown contract plan.");
        }

        return session;
    }

    protected override Task ApplyDefaultStationAsync(IOpenTapSession session)
        => session.ApplyStationAndDutAsync(
            new StationProfile(new Dictionary<string, string> { ["dmm"] = "MOCK::INSTR0" }),
            new DutIdentity("DUT-CONTRACT-FAKE", Family: "demo"));
}
