using HardwareTest.Core.Hardware;
using HardwareTest.Tests.Fixtures;
using Xunit;

namespace HardwareTest.Tests.Hardware;

public sealed class StationRecordPathTests
{
    [Fact]
    public void Windows_move_extends_each_long_name_once_including_network_shares()
    {
        const string file = @"C:\station\";
        var shortPath = file.PadRight(259, 'a');
        var longPath = shortPath + "b";
        Assert.Equal(shortPath, SerialRecoveryReceipt.WindowsMovePath(shortPath));
        Assert.Equal(@"\\?\" + longPath, SerialRecoveryReceipt.WindowsMovePath(longPath));
        Assert.Equal(@"\\?\" + longPath, SerialRecoveryReceipt.WindowsMovePath(@"\\?\" + longPath));
        Assert.Equal(@"\\.\" + longPath, SerialRecoveryReceipt.WindowsMovePath(@"\\.\" + longPath));

        var share = @"\\server\station\" + longPath[file.Length..];
        var extended = @"\\?\UNC\" + share[2..];
        Assert.Equal(extended, SerialRecoveryReceipt.WindowsMovePath(share));
        Assert.Equal(extended, SerialRecoveryReceipt.WindowsMovePath(extended));
    }

    [Fact]
    public void Only_the_pending_observation_needs_an_extended_name_on_a_typical_Windows_runner()
    {
        var station = @"C:\Users\runneradmin\AppData\Local\Temp\HardwareTestTests\" + Guid.NewGuid().ToString("N");
        var folder = station + @"\electrical-shutdown-audit\" + Guid.NewGuid().ToString("N");
        var destination = folder + @"\" + new string('a', 64) + ".observation";
        var pending = destination + ".pending-" + Guid.NewGuid().ToString("N");
        Assert.True(destination.Length < 260 && pending.Length >= 260);
        Assert.Equal(destination, SerialRecoveryReceipt.WindowsMovePath(destination));
        Assert.Equal(@"\\?\" + pending, SerialRecoveryReceipt.WindowsMovePath(pending));
    }

    [Fact]
    public void Long_station_path_preserves_observations_and_rejects_duplicate_publication()
    {
        using var temp = new TempDataDirectory();
        var segment = new string('s', 80);
        var station = Path.Combine(temp.Path, segment, segment, segment);
        Assert.True(station.Length >= 260);
        using var owner = RestorationAttempt.Admit(station)!;
        var action = new ElectricalAction("MOCK::supply", "test.supply", "off", "Verify the simulated output.");
        var duty = owner.RequireShutdown("run", new string('0', 64), [action], DateTimeOffset.UnixEpoch);
        owner.RecordShutdown(action.ActionId, true, "Output off.", DateTimeOffset.UnixEpoch);
        var inspection = RestorationAttempt.Inspection(station)!;
        Assert.Equal("Output off.", Assert.Single(inspection.Observations).Detail);
        Assert.False(inspection.ObservationInterrupted);
        owner.ReleaseVerifiedShutdown();
        Assert.Null(RestorationAttempt.InspectElectrical(station));

        var name = duty.AttemptId.ToString("N") + ".verified";
        var path = Path.Combine(station, "electrical-shutdown-audit", name);
        var original = File.ReadAllBytes(path);
        _ = Assert.Throws<IOException>(() => SerialRecoveryReceipt.PublishNew(station, "electrical-shutdown-audit", name, [42]));
        Assert.Equal(original, File.ReadAllBytes(path));
        Assert.Empty(Directory.EnumerateFiles(station, "*.pending-*", SearchOption.AllDirectories));
    }
}
