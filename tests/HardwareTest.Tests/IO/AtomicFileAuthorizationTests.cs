using Xunit;
using HardwareTest.Core.Credentials;
using HardwareTest.Core.IO;

namespace HardwareTest.Tests.IO;

public sealed class AtomicFileAuthorizationTests
{
    [Fact]
    public async Task Save_authorization_is_consumed_after_staging_and_before_commit()
    {
        var directory = Directory.CreateTempSubdirectory("atomic-authorized-save-");
        try
        {
            var destination = Path.Combine(directory.FullName, "report.pdf");
            await File.WriteAllTextAsync(destination, "prior output");
            var consumed = 0;
            var authorization = new ReportActionAuthorization(
                Guid.NewGuid(), ReportActionKind.SaveCopy, "run", "revision", "certification", "source.pdf",
                submission =>
                {
                    Assert.True(File.Exists(submission.Path));
                    Assert.Equal("new output", File.ReadAllText(submission.Path));
                    Assert.Equal("prior output", File.ReadAllText(destination));
                    Interlocked.Increment(ref consumed);
                    throw new InvalidOperationException("policy changed at commit");
                },
                _ => { });
            Assert.True(authorization.TryAdopt(
                authorization.TransitionId, "run", "revision", "certification", "source.pdf"));

            _ = await Assert.ThrowsAsync<InvalidOperationException>(() => AtomicFile.WriteAllBytesAsync(
                destination, "new output"u8.ToArray(), authorization));

            Assert.Equal(1, consumed);
            Assert.Equal("prior output", await File.ReadAllTextAsync(destination));
            Assert.Empty(directory.GetFiles("*.tmp-*"));
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }
}
