using Xunit;

namespace HardwareTest.Authoring.Tests;

[Collection("AuthoringOpenTap")]
public sealed class AuthoringDraftReviewRegressionTests
{
    [Fact]
    public void FailedSidecarExportLeavesDurableSourceMarkedUncompiledOnReopen()
    {
        var root = Workspace();
        var fail = false;
        var compiler = new PlanCompiler(null, (temporary, destination) =>
        {
            if (fail && destination.EndsWith(".program.json", StringComparison.Ordinal)) throw new IOException("sidecar export failed");
            File.Move(temporary, destination, true);
        });
        var vm = new AuthoringWorkspaceViewModel(compiler); vm.Open(root); vm.Apply();
        var id = vm.SelectedProgram!.PlanId;
        var path = vm.Workspace!.TapPlanPaths.Single(p => Path.GetFileNameWithoutExtension(p) == id);
        var original = File.ReadAllBytes(PlanCompiler.SidecarPath(path));
        vm.DisplayName = "Changed source sidecar"; fail = true;
        _ = Assert.Throws<IOException>(vm.SaveSidecar);
        Assert.Equal(original, File.ReadAllBytes(PlanCompiler.SidecarPath(path)));
        var store = new AuthoringDocumentStore(root);
        Assert.True(store.Load(id).Document!.RequiresCompilation);
        vm.StopRecovery();
        var reopened = new AuthoringWorkspaceViewModel(); reopened.Open(root); reopened.SelectProgram(id);
        Assert.Equal("Changed source sidecar", reopened.DisplayName);
        Assert.True(reopened.HasUncompiledSources);
        Assert.True(reopened.CanPack); // Saved complete source can be compiled by the isolated Build pipeline.
        _ = Assert.Throws<AuthoringWorkspaceException>(() => reopened.Validate());
        _ = Assert.Throws<AuthoringWorkspaceException>(() => AuthoringSourceExportGuard.EnsureCurrent(reopened.Workspace!));
        reopened.StopRecovery();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void FailedCatalogPublicationRestoresThePreviousConsistentCatalog(bool backupFailure)
    {
        var root = Workspace();
        var vm = new AuthoringWorkspaceViewModel(); vm.Open(root);
        vm.NewRequiredField = "first"; vm.AddRequiredField();
        Assert.True(vm.SaveAll().Succeeded);
        var store = new AuthoringDocumentStore(root);
        var sourcePath = store.GetWorkspacePath();
        var original = File.ReadAllBytes(sourcePath);
        vm.NewRequiredField = "second"; vm.AddRequiredField();
        if (backupFailure)
        {
            File.Delete(sourcePath + ".bak"); _ = Directory.CreateDirectory(sourcePath + ".bak");
        }
        else
        {
            vm.WorkspaceSourceReplacement = (_, _) => throw new IOException("workspace source replacement failed");
        }

        var result = vm.SaveAll();
        Assert.False(result.Succeeded);
        Assert.NotNull(result.WorkspaceCatalogFailure);
        Assert.True(vm.WorkspaceCatalogDirty);
        Assert.Equal(original, File.ReadAllBytes(sourcePath));
        Assert.DoesNotContain("second", AuthoringWorkspaceLoader.Load(root).Manifest.Catalogs!.RequiredFields);
        Assert.Contains("second", vm.Workspace!.Manifest.Catalogs!.RequiredFields);
        var manifestPath = Path.Combine(root, AuthoringWorkspaceLoader.ManifestFileName);
        var preservedFiles = new[] { manifestPath, sourcePath, manifestPath + ".bak", sourcePath + ".bak" }
            .Where(File.Exists).ToDictionary(path => path, File.ReadAllBytes);
        if (backupFailure) Assert.True(Directory.Exists(sourcePath + ".bak"));
        else Assert.Equal(original, File.ReadAllBytes(sourcePath + ".bak"));
        var reopened = new AuthoringWorkspaceViewModel();
        reopened.Open(root);
        Assert.Contains("first", reopened.Workspace!.Manifest.Catalogs!.RequiredFields);
        Assert.DoesNotContain("second", reopened.Workspace.Manifest.Catalogs.RequiredFields);
        reopened.StopRecovery();
        foreach (var (path, bytes) in preservedFiles) Assert.Equal(bytes, File.ReadAllBytes(path));
        if (backupFailure) Directory.Delete(sourcePath + ".bak");
        vm.WorkspaceSourceReplacement = null;
        Assert.True(vm.SaveAll().Succeeded);
        Assert.Contains("second", AuthoringWorkspaceLoader.Load(root).Manifest.Catalogs!.RequiredFields);
        vm.StopRecovery();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void CatalogPublicationLeavesIndependentEditsIntact(bool failReplacement)
    {
        var root = Workspace();
        var vm = new AuthoringWorkspaceViewModel();
        vm.Open(root);
        vm.NewRequiredField = "original"; vm.AddRequiredField();
        Assert.True(vm.SaveAll().Succeeded);
        var external = AuthoringWorkspaceLoader.Load(root).Manifest;
        external.Catalogs!.RequiredFields.Add("independent");
        vm.NewRequiredField = "pending"; vm.AddRequiredField();
        vm.WorkspaceSourceReplacement = (temporary, destination) =>
        {
            if (!failReplacement) File.Move(temporary, destination, overwrite: true);
            AuthoringWorkspaceLoader.SaveManifest(root, external);
            new AuthoringDocumentStore(root).SaveWorkspace(external);
            if (failReplacement) throw new IOException("workspace source replacement failed");
        };

        var result = vm.SaveAll();

        Assert.False(result.Succeeded);
        Assert.Contains("Newer files were retained", result.WorkspaceCatalogFailure, StringComparison.Ordinal);
        Assert.Contains("pending", vm.Workspace!.Manifest.Catalogs!.RequiredFields);
        Assert.True(vm.WorkspaceCatalogDirty);
        vm.WorkspaceSourceReplacement = null;
        Assert.False(vm.SaveAll().Succeeded);
        Assert.Contains("independent", AuthoringWorkspaceLoader.Load(root).Manifest.Catalogs!.RequiredFields);
        var reopened = new AuthoringWorkspaceViewModel();
        reopened.Open(root);
        Assert.Contains("independent", reopened.Workspace!.Manifest.Catalogs!.RequiredFields);
        Assert.DoesNotContain("pending", reopened.Workspace.Manifest.Catalogs.RequiredFields);
        reopened.StopRecovery();
        vm.StopRecovery();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task UndoToSavedBaselineCancelsPendingOrCommittedRecovery(bool waitForCheckpoint)
    {
        var root = Workspace();
        var vm = new AuthoringWorkspaceViewModel(); vm.Open(root); vm.Apply();
        var id = vm.SelectedProgram!.PlanId;
        var path = new AuthoringDocumentStore(root).GetRecoveryPath(id);
        vm.DisplayName = "Recoverable edit";
        if (waitForCheckpoint)
        {
            for (var i = 0; i < 100 && !File.Exists(path); i++) await Task.Delay(20);
            Assert.True(File.Exists(path));
        }
        vm.Undo();
        Assert.False(vm.HasUnsavedChanges);
        await Task.Delay(900);
        Assert.False(File.Exists(path));
        vm.StopRecovery();
        var reopened = new AuthoringWorkspaceViewModel(); reopened.Open(root);
        Assert.DoesNotContain(id, reopened.RecoverableProgramIds); reopened.StopRecovery();
    }

    private static string Workspace()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "dirs.proj"))) dir = dir.Parent;
        var root = Path.Combine(Path.GetTempPath(), "authoring-review-" + Guid.NewGuid().ToString("N"));
        _ = Directory.CreateDirectory(root);
        foreach (var file in Directory.EnumerateFiles(Path.Combine(dir!.FullName, "plans", "opentap")))
            File.Copy(file, Path.Combine(root, Path.GetFileName(file)));
        // Persistence regressions are independent of legacy section-layout migration.
        foreach (var path in Directory.EnumerateFiles(root, "*.TapPlan"))
        {
            var xml = System.Xml.Linq.XDocument.Load(path);
            xml.Root!.SetAttributeValue(AuthoringMeasureSections.CompiledLayoutAttribute, "true");
            xml.Save(path);
        }
        return root;
    }
}
