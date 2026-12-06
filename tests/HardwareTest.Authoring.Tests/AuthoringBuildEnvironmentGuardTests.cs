using HardwareTest.Authoring;
using Xunit;

namespace HardwareTest.Authoring.Tests;

[Collection("AuthoringOpenTap")]
public sealed class AuthoringBuildEnvironmentGuardTests : IDisposable
{
    [Fact]
    public void Advisory_Java_desktop_variable_is_accepted_for_build_capture()
    {
        const string name = "_JAVA_AWT_WM_NONREPARENTING";
        var previous = Environment.GetEnvironmentVariable(name);
        try
        {
            Environment.SetEnvironmentVariable(name, "1");
            Assert.Equal("1", AuthoringBuildService.CaptureEnvironment()[name]);
        }
        finally { Environment.SetEnvironmentVariable(name, previous); }
    }

    public void Dispose() => AuthoringBuildSnapshotTests.CleanupOwnedFixtures();

    [Theory]
    [InlineData("__PSLockDownPolicy")]
    [InlineData("__pslockdownpolicy")]
    public void PowerShell_policy_is_preserved_and_included_in_the_build_identity(string name)
    {
        var previous = Environment.GetEnvironmentVariable(name);
        try
        {
            Environment.SetEnvironmentVariable(name, "4");
            var captured = AuthoringBuildService.CaptureEnvironment();
            var capturedName = captured.Keys.Single(key => key.Equals(name, StringComparison.OrdinalIgnoreCase));
            Assert.Equal("4", captured[capturedName]);
            var identity = AuthoringBuildService.EnvironmentIdentity(captured).Single(p => p.Name == capturedName);
            Assert.NotNull(identity.ValueSha256);
            Environment.SetEnvironmentVariable(name, "8");
            var changed = AuthoringBuildService.EnvironmentIdentity(AuthoringBuildService.CaptureEnvironment()).Single(p => p.Name == capturedName);
            Assert.NotEqual(identity.ValueSha256, changed.ValueSha256);
        }
        finally { Environment.SetEnvironmentVariable(name, previous); }
    }

    [Theory]
    [InlineData("OutputPath")]
    [InlineData("__PSLockDownPolicyCustom")]
    [InlineData("outputpath")]
    [InlineData("BaseOutputPath")]
    [InlineData("OutDir")]
    [InlineData("IntermediateOutputPath")]
    [InlineData("BaseIntermediateOutputPath")]
    [InlineData("MSBuildProjectExtensionsPath")]
    [InlineData("PublishDir")]
    [InlineData("CustomBeforeMicrosoftCommonTargets")]
    [InlineData("DirectoryBuildPropsPath")]
    [InlineData("DirectoryBuildTargetsPath")]
    [InlineData("DirectoryPackagesPropsPath")]
    [InlineData("RestorePackagesPath")]
    [InlineData("NuGetPackageRoot")]
    [InlineData("RestoreConfigFile")]
    [InlineData("RestoreSources")]
    [InlineData("RestoreFallbackFolders")]
    [InlineData("MSBuildUserExtensionsPath")]
    [InlineData("MSBuildStartupDirectory")]
    [InlineData("NUGET_HTTP_CACHE_PATH")]
    [InlineData("NUGET_SCRATCH")]
    [InlineData("MSBUILDTEMPPATH")]
    [InlineData("CscToolPath")]
    [InlineData("DocumentationFile")]
    [InlineData("AssemblyOriginatorKeyFile")]
    [InlineData("GeneratedAssemblyInfoFile")]
    [InlineData("GeneratedGlobalUsingsFile")]
    [InlineData("GeneratedMSBuildEditorConfigFile")]
    [InlineData("ErrorLog")]
    [InlineData("CompilerGeneratedFilesOutputPath")]
    [InlineData("TargetFrameworkMonikerAssemblyAttributesPath")]
    [InlineData("TargetRefPath")]
    [InlineData("ProjectDepsFilePath")]
    [InlineData("ProjectRuntimeConfigFilePath")]
    [InlineData("ProjectRuntimeConfigDevFilePath")]
    [InlineData("ResolveAssemblyReferencesStateFile")]
    [InlineData("ProjectAssetsCacheFile")]
    [InlineData("CleanFile")]
    [InlineData("MSBuildCopyMarkerName")]
    [InlineData("PackageOutputPath")]
    [InlineData("NuspecOutputPath")]
    [InlineData("ArtifactsPath")]
    [InlineData("ArtifactsBinOutputName")]
    [InlineData("ArtifactsProjectName")]
    [InlineData("ArtifactsPivots")]
    [InlineData("TargetName")]
    [InlineData("TargetExt")]
    [InlineData("TargetFileName")]
    [InlineData("_GenerateRuntimeConfigurationPropertyInputsCache")]
    [InlineData("_GeneratePublishDependencyFilePropertyInputsCache")]
    [InlineData("_GenerateSingleFileBundlePropertyInputsCache")]
    [InlineData("_UnknownFutureSdkOutput")]
    [InlineData("AssemblyName")]
    [InlineData("PackageId")]
    [InlineData("TargetFrameworkMoniker")]
    [InlineData("RuntimeIdentifier")]
    [InlineData("DefaultLanguageSourceExtension")]
    public void Inherited_redirect_properties_are_rejected_before_SDK_evaluation(string name)
    {
        var previous = Environment.GetEnvironmentVariable(name);
        try
        {
            Environment.SetEnvironmentVariable(name, Path.GetFullPath("redirected"));
            var error = Assert.Throws<AuthoringWorkspaceException>(AuthoringBuildService.CaptureEnvironment);
            Assert.Contains("BUILD_ENVIRONMENT", error.Message);
            Assert.Contains(name, error.Message);
        }
        finally { Environment.SetEnvironmentVariable(name, previous); }
    }

    [Theory]
    [InlineData("MSBuildToolsPath")]
    [InlineData("MSBuildSDKsPath")]
    [InlineData("RoslynTargetsPath")]
    [InlineData("DOTNET_MSBUILD_SDK_RESOLVER_CLI_DIR")]
    [InlineData("DOTNET_MSBUILD_SDK_RESOLVER_SDKS_DIR")]
    public void SDK_environment_bindings_must_resolve_inside_declared_SDK(string name)
    {
        var previous = Environment.GetEnvironmentVariable(name);
        try
        {
            Environment.SetEnvironmentVariable(name, AuthoringBuildSnapshotTests.Temp());
            Assert.Contains("BUILD_CONTAINMENT", Assert.Throws<AuthoringWorkspaceException>(AuthoringBuildService.CaptureEnvironment).Message);
            Environment.SetEnvironmentVariable(name, Environment.GetEnvironmentVariable("DOTNET_ROOT"));
            Assert.Contains(name, AuthoringBuildService.CaptureEnvironment().Keys);
        }
        finally { Environment.SetEnvironmentVariable(name, previous); }
    }

    [Fact]
    [Trait("Category", "AuthoringIntegration")]
    public void SDK_output_redirect_cannot_touch_previous_outputs_during_capture_or_prepare()
    {
        var projectRoot = AuthoringBuildSnapshotTests.Temp();
        var project = Path.Combine(projectRoot, "Shell.csproj");
        File.WriteAllText(project, "<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><TargetFramework>net10.0</TargetFramework><OutputType>Exe</OutputType></PropertyGroup></Project>");
        File.WriteAllText(Path.Combine(projectRoot, "Program.cs"), "System.Console.WriteLine(\"saved\");");
        var workspace = AuthoringWorkspaceLoader.Load(AuthoringBuildSnapshotTests.Workspace());
        workspace.Manifest.ShellAppProjects.Add(project);
        AuthoringWorkspaceLoader.SaveManifest(workspace.Root, workspace.Manifest);
        var home = AuthoringBuildSnapshotTests.Home(workspace);
        var output = AuthoringBuildSnapshotTests.Temp();
        _ = Directory.CreateDirectory(Path.Combine(output, "net10.0"));
        var previousDll = Path.Combine(output, "net10.0", "Shell.dll");
        File.WriteAllText(previousDll, "previous final output");
        var before = Directory.GetFiles(output, "*", SearchOption.AllDirectories).Select(p => (p, File.ReadAllBytes(p))).ToArray();
        var previous = Environment.GetEnvironmentVariable("OutputPath");
        try
        {
            Environment.SetEnvironmentVariable("OutputPath", null);
            var request = AuthoringBuildService.CaptureSaved(workspace, new PackOptions { Home = home, Offline = true });
            Environment.SetEnvironmentVariable("OutputPath", output + Path.DirectorySeparatorChar);
            Assert.Contains("BUILD_ENVIRONMENT", Assert.Throws<AuthoringWorkspaceException>(() =>
                AuthoringBuildService.CaptureSaved(workspace, new PackOptions { Home = home, Offline = true })).Message);
            Assert.Contains("BUILD_ENVIRONMENT", Assert.Throws<AuthoringWorkspaceException>(() =>
                AuthoringBuildService.Prepare(request)).Message);
            Assert.Equal(before.Select(f => f.p), Directory.GetFiles(output, "*", SearchOption.AllDirectories));
            foreach (var file in before) Assert.Equal(file.Item2, File.ReadAllBytes(file.p));
            Assert.False(Directory.Exists(Path.Combine(projectRoot, "obj")));
            Assert.False(Directory.Exists(Path.Combine(projectRoot, "bin")));
        }
        finally { Environment.SetEnvironmentVariable("OutputPath", previous); }
    }

    [Theory]
    [InlineData("GeneratedAssemblyInfoFile")]
    [InlineData("GeneratedGlobalUsingsFile")]
    [InlineData("GeneratedMSBuildEditorConfigFile")]
    [InlineData("TargetFrameworkMonikerAssemblyAttributesPath")]
    [InlineData("TargetRefPath")]
    [InlineData("ProjectDepsFilePath")]
    [InlineData("ProjectRuntimeConfigFilePath")]
    [InlineData("ProjectRuntimeConfigDevFilePath")]
    [Trait("Category", "AuthoringIntegration")]
    public void SDK_generated_output_overrides_cannot_touch_external_sentinel(string name)
    {
        var projectRoot = AuthoringBuildSnapshotTests.Temp();
        var project = Path.Combine(projectRoot, "Shell.csproj");
        File.WriteAllText(project, "<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><TargetFramework>net10.0</TargetFramework><OutputType>Exe</OutputType><ImplicitUsings>enable</ImplicitUsings><GenerateRuntimeConfigDevFile>true</GenerateRuntimeConfigDevFile></PropertyGroup></Project>");
        File.WriteAllText(Path.Combine(projectRoot, "Program.cs"), "System.Console.WriteLine(\"saved\");");
        var workspace = AuthoringWorkspaceLoader.Load(AuthoringBuildSnapshotTests.Workspace());
        workspace.Manifest.ShellAppProjects.Add(project);
        AuthoringWorkspaceLoader.SaveManifest(workspace.Root, workspace.Manifest);
        var home = AuthoringBuildSnapshotTests.Home(workspace);
        var external = Path.Combine(AuthoringBuildSnapshotTests.Temp(), "sentinel");
        File.WriteAllText(external, "previous bytes");
        var previous = Environment.GetEnvironmentVariable(name);
        try
        {
            Environment.SetEnvironmentVariable(name, null);
            var request = AuthoringBuildService.CaptureSaved(workspace, new PackOptions { Home = home, Offline = true });
            Environment.SetEnvironmentVariable(name, external);
            Assert.Contains(name, Assert.Throws<AuthoringWorkspaceException>(() =>
                AuthoringBuildService.CaptureSaved(workspace, new PackOptions { Home = home, Offline = true })).Message);
            Assert.Contains(name, Assert.Throws<AuthoringWorkspaceException>(() => AuthoringBuildService.Prepare(request)).Message);
            Assert.Equal("previous bytes", File.ReadAllText(external));
            Assert.False(Directory.Exists(Path.Combine(projectRoot, "obj")));
            Assert.False(Directory.Exists(Path.Combine(projectRoot, "bin")));
        }
        finally { Environment.SetEnvironmentVariable(name, previous); }
    }
}
