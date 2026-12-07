namespace HardwareTest.StandaloneVisa.Tests;

public sealed partial class StandaloneBoundaryTests
{
    private sealed class RejectionWorkingDirectory : IDisposable
    {
        internal string DirectoryPath { get; } = Directory.CreateTempSubdirectory("ht-standalone-rejection-").FullName;
        private bool _retained;

        internal RejectionWorkingDirectory()
        {
            try
            {
                // SessionLogs also writes its recent-log index beside OpenTap.dll.
                // Use a known clean graph, never traverse the intentionally unsafe home.
                CopyTree(Path.Combine(AppContext.BaseDirectory, "BoundaryFixture"), DirectoryPath);
                RemoveBaseFromFixture(DirectoryPath);
            }
            catch
            {
                RemoveOwnedDirectory(DirectoryPath);
                throw;
            }
        }

        internal void Retain() => _retained = true;

        public void Dispose()
        {
            if (!_retained) RemoveOwnedDirectory(DirectoryPath);
        }
    }
}
