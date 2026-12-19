using HardwareTest.OpenTap.Host;
using HardwareTest.Session.Contracts;
using Xunit;

namespace HardwareTest.Tests.OpenTap;

[Collection("OpenTapSerial")]
public sealed class RealOpenTapSessionContractTests : OpenTapSessionContractTests
{
    [Fact]
    public async Task External_identity_survives_failed_load_and_built_in_load_clears_it()
    {
        var root = Directory.CreateTempSubdirectory("real-plan-identity-");
        try
        {
            var path = Path.Combine(root.FullName, "external.TapPlan");
            var sidecarPath = Path.ChangeExtension(path, ".program.json");
            SampleProgramFactory.Create().Save(path);
            await File.WriteAllTextAsync(sidecarPath, "{}");
            var expected = new OpenTapProgramArtifactIdentity(
                BenchProgramHandoff.Hash(await File.ReadAllBytesAsync(path)),
                BenchProgramHandoff.Hash(await File.ReadAllBytesAsync(sidecarPath)));
            var session = new OpenTapSession();

            await session.LoadPlanAsync(path);
            Assert.Equal(expected, session.LoadedProgramArtifactIdentity);
            _ = await Assert.ThrowsAsync<FileNotFoundException>(() =>
                session.LoadPlanAsync(Path.Combine(root.FullName, "missing.TapPlan")));
            Assert.Equal(expected, session.LoadedProgramArtifactIdentity);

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
        => Task.FromResult<IOpenTapSession>(new OpenTapSession());

    protected override async Task<IOpenTapSession> CreateLoadedSessionAsync(ContractPlan plan)
    {
        var session = new OpenTapSession();
        if (ReferenceEquals(plan, ContractPlan.Simple))
        {
            await session.LoadPlanShapeAsync(PlanShapeFixtures.FlatLeavesName);
        }
        else if (ReferenceEquals(plan, ContractPlan.WithLoop))
        {
            await session.LoadSweepDemoProgramAsync();
        }
        else if (ReferenceEquals(plan, ContractPlan.WithInteraction))
        {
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
            new StationProfile(session.InstrumentSlots.ToDictionary(slot => slot.Name, _ => "MOCK::INSTR0", StringComparer.OrdinalIgnoreCase)),
            new DutIdentity("DUT-CONTRACT-REAL", Family: "demo"));
}
