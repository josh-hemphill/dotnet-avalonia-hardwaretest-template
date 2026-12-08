using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Xunit;

namespace HardwareTest.Authoring.UI.Tests;

public sealed class AuthoringWorkspaceImportUiTests
{
    [AvaloniaTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Cancelled_import_preserves_the_draft_and_can_retry_after_cleanup(bool failReap)
    {
        using var fixture = new AuthoringUiFixture(rememberWorkspace: true);
        var destination = NewWorkspace(fixture);
        try
        {
            var window = fixture.Show();
            fixture.OpenRememberedWorkspace();
            var vm = fixture.ViewModel;
            var previous = vm.WorkspaceSessionId;
            vm.DisplayName = "Unsaved name";
            fixture.Interaction.Choice = UnsavedChangesChoice.Discard;
            var fixtureHost = "HardwareTest.Authoring.ProcessFixture" + (OperatingSystem.IsWindows() ? ".exe" : string.Empty);
            var runner = new AuthoringChildProcessRunner(Path.Combine(AppContext.BaseDirectory, fixtureHost))
            {
                BeforeExitVerification = () =>
                {
                    if (failReap) throw new IOException("Fixture cannot verify the import process exit.");
                }
            };
            vm.ConfigureWorkspaceImport(runner);

            var open = window.OpenWorkspaceAsync(destination.FullName);
            await WaitForChildAsync(destination);
            AuthoringUiFixture.Click(fixture.Control<Button>("Cancel workspace import"));
            Assert.False(await open.WaitAsync(TimeSpan.FromSeconds(15)));
            Assert.Equal(previous, vm.WorkspaceSessionId);
            Assert.Equal("Unsaved name", vm.DisplayName);
            Assert.True(vm.HasUnsavedChanges);
            Assert.Equal(failReap, vm.OperationCleanupPending);
            if (failReap)
            {
                Assert.Contains("cannot verify", vm.Error, StringComparison.Ordinal);
                failReap = false;
            }

            File.Delete(Path.Combine(destination.FullName, "fixture-wait"));
            Assert.True(await window.OpenWorkspaceAsync(destination.FullName).WaitAsync(TimeSpan.FromSeconds(30)), vm.Error);
            Assert.Equal(destination.FullName, vm.Workspace?.Root);
            Assert.False(vm.OperationCleanupPending);
            Assert.NotEqual(previous, vm.WorkspaceSessionId);
        }
        finally
        {
            failReap = false;
            destination.Delete(recursive: true);
        }
    }

    [AvaloniaFact]
    public async Task Closing_during_import_reaps_the_child_without_publishing_its_workspace()
    {
        using var fixture = new AuthoringUiFixture(rememberWorkspace: true);
        var destination = NewWorkspace(fixture);
        try
        {
            var window = fixture.Show();
            fixture.OpenRememberedWorkspace();
            var vm = fixture.ViewModel;
            var previous = vm.WorkspaceSessionId;
            vm.ConfigureWorkspaceImport(AuthoringChildProcessRunner.ForExecutable(
                Path.Combine(AppContext.BaseDirectory, "HardwareTest.Authoring.ProcessFixture.dll")));

            var open = window.OpenWorkspaceAsync(destination.FullName);
            await WaitForChildAsync(destination);
            var marker = File.ReadAllLines(Path.Combine(destination.FullName, "fixture-child.json"));
            window.Close();
            Assert.False(await open.WaitAsync(TimeSpan.FromSeconds(15)));
            AuthoringUiFixture.Drain();
            Assert.False(window.IsVisible);
            Assert.Equal(previous, vm.WorkspaceSessionId);
            Assert.False(Directory.Exists(marker[1]));
        }
        finally
        {
            destination.Delete(recursive: true);
        }
    }

    private static DirectoryInfo NewWorkspace(AuthoringUiFixture fixture)
    {
        var root = Directory.CreateTempSubdirectory("ht-cancellable-import-");
        foreach (var path in Directory.EnumerateFiles(fixture.WorkspaceRoot))
            File.Copy(path, Path.Combine(root.FullName, Path.GetFileName(path)));
        File.WriteAllText(Path.Combine(root.FullName, "fixture-wait"), string.Empty);
        return root;
    }

    private static async Task WaitForChildAsync(DirectoryInfo directory)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var marker = Path.Combine(directory.FullName, "fixture-child.json");
        while (!File.Exists(marker)) await Task.Delay(20, deadline.Token);
    }
}
