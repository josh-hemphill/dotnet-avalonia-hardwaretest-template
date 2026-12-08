using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO.Compression;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using System.Xml.Linq;
using HardwareTest.Authoring;
using HardwareTest.OpenTap.Host;
using Xunit;

namespace HardwareTest.StandaloneVisa.Tests;

public sealed partial class StandaloneBoundaryTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "ht-standalone-test-" + Guid.NewGuid().ToString("N"));
    private bool _retainFixtureDirectory;
    public StandaloneBoundaryTests() => Directory.CreateDirectory(_root);
    public void Dispose()
    {
        if (!_retainFixtureDirectory) RemoveOwnedDirectory(_root);
    }

    private static void RemoveOwnedDirectory(string directory)
    {
        // Child exit is awaited before cleanup, but Windows can briefly retain a
        // mapped DLL handle. Keep persistent access failures visible to the test.
        var elapsed = Stopwatch.StartNew();
        while (true)
        {
            try { Directory.Delete(directory, recursive: true); return; }
            catch (DirectoryNotFoundException) { return; }
            catch (Exception error) when (OperatingSystem.IsWindows()
                && error is IOException or UnauthorizedAccessException
                && elapsed.Elapsed < TimeSpan.FromSeconds(10))
            { Thread.Sleep(25); }
        }
    }

    [Fact]
    public async Task Genuine_installed_home_actual_wrapper_dispatch_registers_and_preserves_provider_and_exit_code()
    {
        var home = InstalledHome(minimal: true);
        var (Code, Output) = await Run(home, StandaloneVisaPackage.WrapperFileName, "visa-boundary");
        Assert.Equal(17, Code);
        Assert.Contains("standalone-registered-before-dispatch-existing-provider-preserved", Output);
        Assert.Contains("standalone-published-instrument-opened-with-explicit-driver-and-closed", Output);
    }

    [Fact]
    public async Task Actual_published_interface_uses_broker_and_closes_failed_acquired_lease()
    {
        var home = InstalledHome();
        var (Code, Output) = await Run(home, "HardwareTest.StandaloneVisa.ProcessFixture.dll", home);
        Assert.Equal(0, Code);
        Assert.Contains("managed-broker-bound-and-cleaned", Output);
        Assert.Contains("published-instrument-broker-measured-voltage-dc-1.25", Output);
        Assert.Contains("published-instrument-opened-with-explicit-driver-and-closed", Output);
    }

    [Fact]
    public async Task Cold_managed_fallback_stages_the_genuine_bundled_payload_before_typed_calls()
    {
        var home = InstalledHome();
        RemoveBaseFromFixture(home);
        var (Code, Output) = await Run(home, "HardwareTest.StandaloneVisa.ProcessFixture.dll", "fallback");
        Assert.Equal(0, Code);
        Assert.Contains("managed-broker-bound-and-cleaned", Output);
        Assert.Contains("published-instrument-broker-measured-voltage-dc-1.25", Output);
    }

    [Fact]
    public async Task Cold_process_reuses_already_loaded_genuine_library_without_a_configured_selection()
    {
        var home = InstalledHome();
        var (Code, Output) = await Run(home, "HardwareTest.StandaloneVisa.ProcessFixture.dll", home, "--loaded");
        Assert.Equal(0, Code);
        Assert.Contains("already-loaded-library-reused", Output);
        Assert.Contains("managed-broker-bound-and-cleaned", Output);
    }

    [Fact]
    public async Task Externally_preloaded_library_with_same_mvid_replaced_origin_has_no_verified_provenance()
    {
        var home = InstalledHome();
        var (Code, Output) = await Run(home, "HardwareTest.StandaloneVisa.ProcessFixture.dll", home, "--external-same-mvid-update");
        Assert.Equal(0, Code);
        Assert.Contains("unverified-preloaded-library-refused", Output);
    }

    [Fact]
    public async Task Current_custom_selected_owned_payload_is_reused()
    {
        var home = InstalledHome();
        var metadata = Path.Combine(home, "Packages", PublishedInstrumentComponents.PackageName, "package.xml");
        var document = XDocument.Load(metadata);
        foreach (var file in new[] { "InstrumentComponents.dll", "InstrumentComponents.OpenTap.dll" })
        {
            var path = Path.Combine(home, file);
            byte[] bytes = [.. File.ReadAllBytes(path), 1];
            File.WriteAllBytes(path, bytes);
            document.Descendants().Single(element => element.Name.LocalName == "File" && (string?)element.Attribute("Path") == file)
                .Elements().Single(element => element.Name.LocalName == "Hash").Value = Convert.ToHexString(SHA1.HashData(bytes));
        }
        document.Save(metadata);
        var (Code, Output) = await Run(home, "HardwareTest.StandaloneVisa.ProcessFixture.dll", home, "--managed-custom-reuse");
        Assert.Equal(0, Code);
        Assert.Contains("current-custom-owned-library-reused", Output);
        Assert.Contains("managed-broker-bound-and-cleaned", Output);
    }

    [Fact]
    public async Task Selected_additional_declared_payload_cannot_escape_through_a_link_before_library_loading()
    {
        if (OperatingSystem.IsWindows()) return;
        var home = InstalledHome();
        var outside = Path.Combine(_root, "outside-payload.txt");
        File.WriteAllText(outside, "external-library-payload");
        var linked = Path.Combine(home, "additional.txt");
        _ = File.CreateSymbolicLink(linked, outside);
        var metadata = Path.Combine(home, "Packages", PublishedInstrumentComponents.PackageName, "package.xml");
        var document = XDocument.Load(metadata);
        document.Root!.Elements().Single(element => element.Name.LocalName == "Files")
            .Add(new XElement("File", new XAttribute("Path", "additional.txt"),
                new XElement("Hash", Convert.ToHexString(SHA1.HashData(File.ReadAllBytes(outside))))));
        document.Save(metadata);
        var originalMetadata = File.ReadAllBytes(metadata);
        var (Code, Output) = await Run(home, "HardwareTest.StandaloneVisa.ProcessFixture.dll", home, "--invalid-selected-metadata", allowFailure: true);
        Assert.Equal(0, Code);
        Assert.Contains("selected-metadata-refused-before-library-load", Output);
        Assert.Contains("resolves outside its root", Output);
        Assert.Equal(outside, new FileInfo(linked).LinkTarget);
        Assert.Equal(originalMetadata, File.ReadAllBytes(metadata));
        Assert.Equal("external-library-payload", File.ReadAllText(outside));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Selected_execution_accepts_optional_hashes_and_contained_additional_declared_payload(bool omitHashes)
    {
        var home = InstalledHome();
        var metadata = Path.Combine(home, "Packages", PublishedInstrumentComponents.PackageName, "package.xml");
        var document = XDocument.Load(metadata);
        if (omitHashes)
            document.Descendants().Where(element => element.Name.LocalName == "Hash").Remove();
        var additional = Path.Combine(home, "Documentation", "library.txt");
        _ = Directory.CreateDirectory(Path.GetDirectoryName(additional)!);
        File.WriteAllText(additional, "selected-library-documentation");
        document.Root!.Elements().Single(element => element.Name.LocalName == "Files")
            .Add(new XElement("File", new XAttribute("Path", "Documentation/library.txt"),
                new XElement("Hash", Convert.ToHexString(SHA1.HashData(File.ReadAllBytes(additional))))));
        document.Save(metadata);
        var (Code, Output) = await Run(home, "HardwareTest.StandaloneVisa.ProcessFixture.dll", home);
        Assert.Equal(0, Code);
        Assert.Contains("managed-broker-bound-and-cleaned", Output);
    }

    [Theory]
    [InlineData("stale-contract")]
    [InlineData("stale-provider")]
    [InlineData("malformed-hash")]
    [InlineData("nested-hash")]
    [InlineData("nested-hash-content")]
    [InlineData("duplicate-hash")]
    [InlineData("missing-contract-declaration")]
    [InlineData("missing-provider-declaration")]
    [InlineData("nested-file")]
    [InlineData("duplicate-file")]
    [InlineData("missing-extra-payload")]
    [InlineData("unsafe-extra-payload")]
    public async Task Invalid_selected_metadata_is_refused_before_either_library_load_without_fallback_or_home_changes(string defect)
    {
        var home = InstalledHome();
        var metadata = Path.Combine(home, "Packages", PublishedInstrumentComponents.PackageName, "package.xml");
        var document = XDocument.Load(metadata);
        var files = document.Root!.Elements().Single(element => element.Name.LocalName == "Files");
        var contract = files.Elements().Single(element => (string?)element.Attribute("Path") == "InstrumentComponents.dll");
        var provider = files.Elements().Single(element => (string?)element.Attribute("Path") == "InstrumentComponents.OpenTap.dll");
        var hash = provider.Elements().Single(element => element.Name.LocalName == "Hash");
        switch (defect)
        {
            case "stale-contract":
            case "stale-provider":
                var path = Path.Combine(home, defect == "stale-contract" ? "InstrumentComponents.dll" : "InstrumentComponents.OpenTap.dll");
                File.WriteAllBytes(path, [.. File.ReadAllBytes(path), 1]);
                break;
            case "malformed-hash": hash.Value = "not-a-sha1"; break;
            case "nested-hash": hash.ReplaceWith(new XElement("Nested", new XElement(hash))); break;
            case "nested-hash-content": hash.Add(new XElement("Value", hash.Value)); break;
            case "duplicate-hash": provider.Add(new XElement(hash)); break;
            case "missing-contract-declaration": contract.Remove(); break;
            case "missing-provider-declaration": provider.Remove(); break;
            case "nested-file": provider.ReplaceWith(new XElement("Nested", new XElement(provider))); break;
            case "duplicate-file": files.Add(new XElement(provider)); break;
            case "missing-extra-payload": files.Add(new XElement("File", new XAttribute("Path", "missing.txt"))); break;
            case "unsafe-extra-payload": files.Add(new XElement("File", new XAttribute("Path", "../outside.txt"))); break;
            default: throw new InvalidOperationException(defect);
        }
        document.Save(metadata);
        var before = Directory.EnumerateFiles(home, "*", SearchOption.AllDirectories)
            .ToDictionary(path => Path.GetRelativePath(home, path), File.ReadAllBytes);
        var (Code, Output) = await Run(home, "HardwareTest.StandaloneVisa.ProcessFixture.dll", home, "--invalid-selected-metadata", allowFailure: true);
        Assert.Equal(0, Code);
        Assert.Contains("selected-metadata-refused-before-library-load", Output);
        Assert.DoesNotContain("managed-broker-bound-and-cleaned", Output);
        var after = Directory.EnumerateFiles(home, "*", SearchOption.AllDirectories)
            .ToDictionary(path => Path.GetRelativePath(home, path), File.ReadAllBytes);
        Assert.Equal(before.Keys.Order(StringComparer.Ordinal), after.Keys.Order(StringComparer.Ordinal));
        foreach (var (path, bytes) in before) Assert.Equal(bytes, after[path]);
    }

    [Fact]
    public async Task Already_loaded_library_without_the_current_provider_contract_is_refused()
    {
        var home = InstalledHome();
        File.Copy(Path.Combine(AppContext.BaseDirectory, "RebuiltFixture", "InstrumentComponents.OpenTap.dll"), Path.Combine(home, "replacement.dll"));
        var (Code, Output) = await Run(home, "HardwareTest.StandaloneVisa.ProcessFixture.dll", home, "--loaded-unsupported");
        Assert.Equal(0, Code);
        Assert.Contains("unsupported-loaded-library-refused", Output);
    }

    [Fact]
    public async Task Explicit_trusted_custom_payload_mismatch_is_not_replaced_by_bundled_fallback()
    {
        var home = InstalledHome();
        var custom = Path.Combine(_root, "custom");
        _ = Directory.CreateDirectory(custom);
        foreach (var name in HardwareTest.Authoring.Tests.PublishedLibraryFixture.PayloadFiles)
            File.Copy(Path.Combine(AppContext.BaseDirectory, "BoundaryFixture", name), Path.Combine(custom, name));
        CopyTree(Path.Combine(home, "Packages", PublishedInstrumentComponents.PackageName), Path.Combine(custom, "Packages", PublishedInstrumentComponents.PackageName));
        // Candidate NuGet and TAP payloads can be byte-identical. Create an
        // explicit valid PE overlay so this fixture always tests a mismatch.
        using (var changed = new FileStream(Path.Combine(custom, "InstrumentComponents.OpenTap.dll"), FileMode.Append)) changed.WriteByte(0x42);
        var customMetadata = Path.Combine(custom, "Packages", PublishedInstrumentComponents.PackageName, "package.xml");
        var document = XDocument.Load(customMetadata);
        foreach (var declaration in document.Descendants().Where(element => element.Name.LocalName == "File"))
            declaration.Elements().Single(element => element.Name.LocalName == "Hash").Value = Convert.ToHexString(SHA1.HashData(File.ReadAllBytes(Path.Combine(custom, (string)declaration.Attribute("Path")!))));
        document.Save(customMetadata);
        var (Code, Output) = await Run(home, "HardwareTest.StandaloneVisa.ProcessFixture.dll", custom, "--custom-mismatch", allowFailure: true);
        Assert.NotEqual(0, Code);
        Assert.Contains("differs from the loaded execution library", Output);
    }

    [Fact]
    public async Task Previously_loaded_library_with_atomically_replaced_origin_is_refused()
    {
        var home = InstalledHome();
        File.Copy(Path.Combine(AppContext.BaseDirectory, "RebuiltFixture", "InstrumentComponents.OpenTap.dll"), Path.Combine(home, "replacement.dll"));
        var (Code, Output) = await Run(home, "HardwareTest.StandaloneVisa.ProcessFixture.dll", home, "--selected-update");
        Assert.Equal(0, Code);
        Assert.Contains("selected-origin-replacement-refused", Output);
    }

    [Theory]
    [InlineData("--loaded-update")]
    [InlineData("--loaded-update-after-reuse")]
    public async Task Unselected_loaded_library_with_atomically_replaced_origin_is_refused(string mode)
    {
        var home = InstalledHome();
        File.Copy(Path.Combine(AppContext.BaseDirectory, "RebuiltFixture", "InstrumentComponents.OpenTap.dll"), Path.Combine(home, "replacement.dll"));
        var (Code, Output) = await Run(home, "HardwareTest.StandaloneVisa.ProcessFixture.dll", home, mode);
        Assert.Equal(0, Code);
        Assert.Contains("unselected-loaded-origin-replacement-refused", Output);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Explicit_package_directory_is_rejected_as_an_installed_execution_home(bool withPayload)
    {
        var home = InstalledHome();
        var selected = Path.Combine(home, "Packages", PublishedInstrumentComponents.PackageName);
        if (withPayload)
        {
            foreach (var file in new[] { "InstrumentComponents.dll", "InstrumentComponents.OpenTap.dll" })
                File.Copy(Path.Combine(home, file), Path.Combine(selected, file));
        }

        var (Code, Output) = await Run(home, "HardwareTest.StandaloneVisa.ProcessFixture.dll", selected, allowFailure: true);
        Assert.NotEqual(0, Code);
        Assert.Contains("requires an installed home root", Output);
        Assert.DoesNotContain("managed-broker-bound-and-cleaned", Output);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Installed_package_directory_payload_is_rejected_even_with_valid_root_payload(bool retainRootPayload)
    {
        var home = InstalledHome();
        var package = Path.Combine(home, "Packages", PublishedInstrumentComponents.PackageName);
        foreach (var file in new[] { "InstrumentComponents.dll", "InstrumentComponents.OpenTap.dll" })
        {
            File.Copy(Path.Combine(home, file), Path.Combine(package, file));
            if (!retainRootPayload) File.Delete(Path.Combine(home, file));
        }
        var (Code, Output) = await Run(home, "HardwareTest.StandaloneVisa.ProcessFixture.dll", home, allowFailure: true);
        Assert.NotEqual(0, Code);
        Assert.Contains("cannot use obsolete package-directory library DLLs", Output);
        Assert.DoesNotContain("managed-broker-bound-and-cleaned", Output);
    }

    [Fact]
    public async Task Alias_package_directory_payload_without_root_dlls_or_canonical_metadata_is_rejected()
    {
        var home = InstalledHome();
        var alias = Path.Combine(home, "Packages", "Alias");
        _ = Directory.CreateDirectory(alias);
        foreach (var file in new[] { "InstrumentComponents.dll", "InstrumentComponents.OpenTap.dll" })
            File.Move(Path.Combine(home, file), Path.Combine(alias, file));
        File.Delete(Path.Combine(home, "Packages", PublishedInstrumentComponents.PackageName, "package.xml"));
        var (Code, Output) = await Run(home, "HardwareTest.StandaloneVisa.ProcessFixture.dll", home, allowFailure: true);
        Assert.NotEqual(0, Code);
        Assert.Contains("cannot use obsolete package-directory library DLLs", Output);
        Assert.DoesNotContain("managed-broker-bound-and-cleaned", Output);
    }

    [Theory]
    [InlineData("dll")]
    [InlineData("metadata")]
    [InlineData("package-directory")]
    [InlineData("packages")]
    public async Task Selected_execution_home_cannot_borrow_payload_or_metadata_through_outside_links(string linked)
    {
        if (OperatingSystem.IsWindows()) return; // Windows link creation requires an elevated test process.
        var home = InstalledHome();
        var outside = Path.Combine(_root, "outside-" + Guid.NewGuid().ToString("N"));
        _ = Directory.CreateDirectory(outside);
        var metadata = Path.Combine(home, "Packages", PublishedInstrumentComponents.PackageName, "package.xml");
        if (linked is "dll" or "metadata")
        {
            var path = linked == "dll" ? Path.Combine(home, "InstrumentComponents.OpenTap.dll") : metadata;
            var target = Path.Combine(outside, Path.GetFileName(path));
            File.Move(path, target);
            _ = File.CreateSymbolicLink(path, target);
        }
        else
        {
            var path = linked == "packages" ? Path.Combine(home, "Packages") : Path.GetDirectoryName(metadata)!;
            var target = Path.Combine(outside, Path.GetFileName(path));
            Directory.Move(path, target);
            _ = Directory.CreateSymbolicLink(path, target);
        }
        var (Code, Output) = await Run(home, "HardwareTest.StandaloneVisa.ProcessFixture.dll", home, allowFailure: true);
        Assert.NotEqual(0, Code);
        Assert.Contains("resolves outside its root", Output);
        Assert.DoesNotContain("managed-broker-bound-and-cleaned", Output);
    }

    [Theory]
    [InlineData(false, "Alias")]
    [InlineData(true, "Alias")]
    [InlineData(false, "instrumentcomponents.opentap")]
    [InlineData(true, "instrumentcomponents.opentap")]
    public async Task Metadata_only_alias_cannot_grant_bundled_fallback_or_join_canonical_execution_home(bool canonical, string aliasName)
    {
        if (OperatingSystem.IsWindows() && aliasName.Equals(PublishedInstrumentComponents.PackageName, StringComparison.OrdinalIgnoreCase)) return;
        var home = InstalledHome();
        if (!canonical)
        {
            File.Delete(Path.Combine(home, "InstrumentComponents.dll"));
            File.Delete(Path.Combine(home, "InstrumentComponents.OpenTap.dll"));
            File.Delete(Path.Combine(home, "Packages", PublishedInstrumentComponents.PackageName, "package.xml"));
        }
        var alias = Path.Combine(home, "Packages", aliasName);
        _ = Directory.CreateDirectory(alias);
        File.WriteAllText(Path.Combine(alias, "package.xml"), "<Package Name=\" instrumentcomponents.opentap \" Version=\"0.4.0-alpha.2\"/>");
        var (Code, Output) = await Run(home, "HardwareTest.StandaloneVisa.ProcessFixture.dll", home, allowFailure: true);
        Assert.NotEqual(0, Code);
        Assert.Contains("noncanonical or duplicate installed package identities", Output);
        Assert.DoesNotContain("managed-broker-bound-and-cleaned", Output);
    }

    [Fact]
    public async Task Case_variant_home_root_package_metadata_is_rejected()
    {
        var home = InstalledHome();
        File.Copy(Path.Combine(home, "Packages", PublishedInstrumentComponents.PackageName, "package.xml"), Path.Combine(home, "Package.XML"));
        var (Code, Output) = await Run(home, "HardwareTest.StandaloneVisa.ProcessFixture.dll", home, allowFailure: true);
        Assert.NotEqual(0, Code);
        Assert.Contains("requires an installed home root", Output);
    }

    [Fact]
    public async Task Package_directory_cycle_is_rejected_before_plugin_search()
    {
        if (OperatingSystem.IsWindows()) return;
        var home = InstalledHome();
        _ = Directory.CreateSymbolicLink(Path.Combine(home, "Packages", "Cycle"), Path.Combine(home, "Packages"));
        var (Code, Output) = await Run(home, "HardwareTest.StandaloneVisa.ProcessFixture.dll", home, allowFailure: true);
        Assert.NotEqual(0, Code);
        Assert.Contains("link cycle", Output);
        Assert.DoesNotContain("managed-broker-bound-and-cleaned", Output);
    }

    [Fact]
    public async Task Explicit_home_root_link_keeps_its_own_resolved_boundary()
    {
        if (OperatingSystem.IsWindows()) return;
        var home = InstalledHome();
        var selected = Path.Combine(_root, "selected-link");
        _ = Directory.CreateSymbolicLink(selected, home);
        var (Code, Output) = await Run(home, "HardwareTest.StandaloneVisa.ProcessFixture.dll", selected);
        Assert.Equal(0, Code);
        Assert.Contains("managed-broker-bound-and-cleaned", Output);
    }

    [Theory]
    [InlineData("no-broker")]
    [InlineData("physical-disabled")]
    public async Task Metadata_and_explicitly_disabled_physical_execution_do_not_acquire_execution_library(string gate)
    {
        var home = InstalledHome();
        RemoveBaseFromFixture(home);
        var (Code, Output) = await Run(home, "HardwareTest.StandaloneVisa.ProcessFixture.dll", gate, "--metadata");
        Assert.Equal(0, Code);
        Assert.Contains("metadata-boundary-isolated", Output);
    }

    private static void RemoveBaseFromFixture(string home)
    {
        File.Delete(Path.Combine(home, "InstrumentComponents.dll"));
        File.Delete(Path.Combine(home, "InstrumentComponents.OpenTap.dll"));
        RemoveBaseRuntimeBindings(home);
    }

    private static void RemoveBaseRuntimeBindings(string home)
    {
        // The managed Host excludes the library's NuGet runtime assets. Keep typed
        // compile references in the probe, but give its process the same runtime graph.
        var deps = Path.Combine(home, "HardwareTest.StandaloneVisa.ProcessFixture.deps.json");
        var graph = JsonNode.Parse(File.ReadAllText(deps))!;
        foreach (var target in graph["targets"]!.AsObject())
        {
            foreach (var dependency in target.Value!.AsObject())
            {
                if (dependency.Key.StartsWith("InstrumentComponents/", StringComparison.Ordinal)
                    || dependency.Key.StartsWith("InstrumentComponents.OpenTap/", StringComparison.Ordinal))
                {
                    _ = dependency.Value!.AsObject().Remove("runtime");
                }
            }
        }

        File.WriteAllText(deps, graph.ToJsonString());
    }

    [Fact]
    public void Counterpart_archive_has_complete_managed_graph_and_no_competing_base_and_fixed_timestamps()
    {
        using var stream = StandaloneVisaPackage.OpenArchive();
        using var zip = new ZipArchive(stream, ZipArchiveMode.Read);
        var files = zip.Entries.Select(entry => entry.FullName).ToArray();
        Assert.Contains(StandaloneVisaPackage.WrapperFileName, files);
        Assert.Contains("HardwareTest.OpenTap.StandaloneVisa.deps.json", files);
        Assert.Contains("HardwareTest.OpenTap.StandaloneVisa.runtimeconfig.json", files);
        Assert.Contains("InstrumentComponents.OpenTap.Visa.dll", files);
        Assert.Contains("InstrumentComponents.Visa.dll", files);
        Assert.Contains("Ivi.Visa.dll", files);
        Assert.DoesNotContain("InstrumentComponents.dll", files);
        Assert.DoesNotContain("InstrumentComponents.OpenTap.dll", files);
        Assert.DoesNotContain("OpenTap.dll", files);
        Assert.Equal(files.Order(StringComparer.Ordinal), files);
        Assert.Equal(files.Length, files.Distinct(StringComparer.Ordinal).Count());
        // ZIP stores local clock fields without an offset. Check every field,
        // independently of the timezone of the machine reading the archive.
        Assert.All(zip.Entries, entry => Assert.Equal(new DateTime(2000, 1, 1, 0, 0, 0), entry.LastWriteTime.DateTime));
        using (var runtime = zip.GetEntry("HardwareTest.OpenTap.StandaloneVisa.runtimeconfig.json")!.Open())
        {
            var options = JsonNode.Parse(runtime)!["runtimeOptions"]!;
            Assert.Equal("Microsoft.NETCore.App", (string?)options["framework"]?["name"]);
            Assert.Null(options["includedFrameworks"]);
            Assert.True((bool?)options["configProperties"]?["System.Text.Json.JsonSerializer.IsReflectionEnabledByDefault"]);
        }
        using var metadata = zip.GetEntry("Packages/HardwareTest Standalone VISA/package.xml")!.Open();
        var document = XDocument.Load(metadata);
        var dependencies = document.Descendants().Where(element => element.Name.LocalName == "PackageDependency").ToArray();
        Assert.Contains(dependencies, dependency => (string?)dependency.Attribute("Package") == PublishedInstrumentComponents.PackageName && (string?)dependency.Attribute("Version") == PublishedInstrumentComponents.BundledVersion);
        Assert.Contains(dependencies, dependency => (string?)dependency.Attribute("Package") == "OpenTAP" && (string?)dependency.Attribute("Version") == "9.35.0");
    }

    [Fact]
    public void Standalone_readiness_rejects_substituted_or_missing_provider_and_unsupported_dependencies()
    {
        var home = InstalledHome();
        Assert.True(StandaloneVisaReadiness.Assess(new(home)).Available);
        var provider = Path.Combine(home, "InstrumentComponents.OpenTap.Visa.dll");
        var original = File.ReadAllBytes(provider);
        File.WriteAllText(provider, "substituted");
        Assert.False(StandaloneVisaReadiness.Assess(new(home)).Available);
        File.Delete(provider);
        Assert.False(StandaloneVisaReadiness.Assess(new(home)).Available);
        File.WriteAllBytes(provider, original);
        var baseLibrary = Path.Combine(home, "InstrumentComponents.OpenTap.dll");
        var genuineBase = File.ReadAllBytes(baseLibrary);
        File.WriteAllText(baseLibrary, "damaged base");
        Assert.False(StandaloneVisaReadiness.Assess(new(home)).Available);
        File.WriteAllBytes(baseLibrary, genuineBase);
        var metadata = Path.Combine(home, "Packages", PublishedInstrumentComponents.PackageName, "package.xml");
        File.WriteAllText(metadata, File.ReadAllText(metadata).Replace($"Version=\"{PublishedInstrumentComponents.BundledVersion}\"", "Version=\"0.1.0\"", StringComparison.Ordinal));
        Assert.Contains("unsupported", StandaloneVisaReadiness.Assess(new(home)).Reason);
        Assert.Equal(original, File.ReadAllBytes(provider));
    }

    [Theory]
    [InlineData("InstrumentComponents.dll")]
    [InlineData("InstrumentComponents.OpenTap.dll")]
    public async Task Current_package_metadata_with_older_assembly_version_is_unavailable_for_readiness_and_execution(string file)
    {
        var home = InstalledHome();
        var path = Path.Combine(home, file);
        var bytes = File.ReadAllBytes(path);
        int versionOffset;
        using (var stream = new MemoryStream(bytes, writable: false))
        using (var pe = new PEReader(stream))
            versionOffset = pe.PEHeaders.MetadataStartOffset + pe.GetMetadataReader().GetTableMetadataOffset(TableIndex.Assembly) + sizeof(uint);
        // Assembly table stores Major, Minor, Build, Revision as little-endian UInt16.
        bytes[versionOffset + 2] = 1;
        bytes[versionOffset + 3] = 0;
        File.WriteAllBytes(path, bytes);
        Assert.Equal(new Version(0, 1, 0, 0), System.Reflection.AssemblyName.GetAssemblyName(path).Version);
        var metadata = Path.Combine(home, "Packages", PublishedInstrumentComponents.PackageName, "package.xml");
        var document = XDocument.Load(metadata);
        document.Descendants().Single(element => element.Name.LocalName == "File" && (string?)element.Attribute("Path") == file)
            .Elements().Single(element => element.Name.LocalName == "Hash").Value = Convert.ToHexString(SHA1.HashData(bytes));
        document.Save(metadata);
        Assert.False(StandaloneVisaReadiness.Assess(new(home)).Available);
        var (Code, Output) = await Run(home, "HardwareTest.StandaloneVisa.ProcessFixture.dll", home, allowFailure: true);
        Assert.NotEqual(0, Code);
        Assert.Contains($"requires current {PublishedInstrumentComponents.BundledVersion} library assemblies", Output);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Launcher_selects_wrapper_for_library_home_and_retains_literal_arguments(bool declaredLibrary)
    {
        var home = InstalledHome();
        var plan = Path.Combine(_root, "R&D %PATH% plan.TapPlan");
        File.WriteAllText(plan, "fixture");
        var start = AuthoringExternalTuiLauncher.WindowsStartInfo("dotnet", home, plan, requiresInstrumentLibrary: declaredLibrary);
        Assert.True(start.UseShellExecute);
        Assert.Equal(["--roll-forward", "Major", Path.Combine(home, StandaloneVisaPackage.WrapperFileName), "tui", plan], start.ArgumentList);
        File.Delete(Path.Combine(home, "InstrumentComponents.OpenTap.Visa.dll"));
        Assert.Contains("counterpart", AuthoringExternalTuiLauncher.Prerequisite(home, plan, requiresInstrumentLibrary: declaredLibrary));
    }

    private string InstalledHome(bool minimal = false)
    {
        var home = Path.Combine(_root, Guid.NewGuid().ToString("N"));
        var fixture = Path.Combine(AppContext.BaseDirectory, "BoundaryFixture");
        if (!minimal)
        {
            CopyTree(fixture, home);
        }
        else
        {
            CopyTree(Path.Combine(fixture, "Packages", "OpenTAP"), Path.Combine(home, "Packages", "OpenTAP"));
            CopyTree(Path.Combine(fixture, "Dependencies"), Path.Combine(home, "Dependencies"));
            foreach (var name in new[] { "OpenTap.dll", "OpenTap.Package.dll", "tap.dll", "tap.runtimeconfig.json" })
                File.Copy(Path.Combine(fixture, name), Path.Combine(home, name));
            File.Copy(Path.Combine(AppContext.BaseDirectory, "CliFixture", "HardwareTest.StandaloneVisa.CliFixture.dll"), Path.Combine(home, "HardwareTest.StandaloneVisa.CliFixture.dll"));
        }
        // Only the genuine TAP bytes are present at process startup, never both bases.
        using (var baseArchive = PublishedInstrumentComponents.OpenArchive()) Extract(baseArchive, home);
        using (var counterpart = StandaloneVisaPackage.OpenArchive()) Extract(counterpart, home);
        if (!minimal) RemoveBaseRuntimeBindings(home);
        return home;
    }

    private static void Extract(Stream archive, string home)
    {
        using var zip = new ZipArchive(archive, ZipArchiveMode.Read);
        foreach (var entry in zip.Entries)
        {
            var path = Path.Combine(home, entry.FullName);
            _ = Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            using var source = entry.Open();
            using var target = File.Create(path);
            source.CopyTo(target);
        }
    }

    private static void CopyTree(string source, string target)
    {
        foreach (var file in Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories))
        {
            var path = Path.Combine(target, Path.GetRelativePath(source, file));
            _ = Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.Copy(file, path);
        }
    }

    private async Task<(int Code, string Output)> Run(string home, string assembly, string argument, string mode = "--managed", bool allowFailure = false)
    {
        using var rejectionDirectory = mode is "--invalid-selected-metadata" or "--invalid-multiple-roots" or "--replace-approved-contract" or "--replace-approved-provider"
            ? new RejectionWorkingDirectory() : null;
        var start = new ProcessStartInfo(Path.Combine(Environment.GetEnvironmentVariable("DOTNET_ROOT")!, OperatingSystem.IsWindows() ? "dotnet.exe" : "dotnet"))
        {
            // OpenTAP initialization logs must stay outside every selected root and
            // fixture tree captured by the rejection tests, including their parents.
            WorkingDirectory = rejectionDirectory?.DirectoryPath ?? home,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false
        };
        start.ArgumentList.Add(Path.Combine(rejectionDirectory?.DirectoryPath ?? home, assembly));
        if (assembly != StandaloneVisaPackage.WrapperFileName) start.ArgumentList.Add(mode);
        start.ArgumentList.Add(argument);
        var elapsed = Stopwatch.StartNew();
        using var childLifetime = new FixtureChildLifetime(Process.Start(start)!);
        var child = childLifetime.Child;
        var childId = child.Id;
        var stdoutReader = child.StandardOutput;
        var stderrReader = child.StandardError;
        using var drainStop = new CancellationTokenSource();
        var stdout = new FixtureOutput();
        var stderr = new FixtureOutput();
        var stdoutRead = stdout.ReadAsync(stdoutReader, drainStop.Token);
        var stderrRead = stderr.ReadAsync(stderrReader, drainStop.Token);
        var drain = Task.WhenAll(stdoutRead, stderrRead);
        var exit = child.WaitForExitAsync();
        var phase = "waiting for child exit";
        try
        {
            await exit.WaitAsync(TimeSpan.FromSeconds(30));
            phase = "draining redirected output after child exit";
            await drain.WaitAsync(TimeSpan.FromSeconds(10));
        }
        catch (Exception primary)
        {
            var failedAt = elapsed.Elapsed;
            var statesAtFailure = $"Exit task {exit.Status}, stdout {stdoutRead.Status}, stderr {stderrRead.Status}.";
            var failures = new List<Exception> { primary };
            if (!exit.IsCompletedSuccessfully)
            {
                try { if (!child.HasExited) child.Kill(entireProcessTree: true); }
                catch (Exception cleanup) { failures.Add(cleanup); }
                try { await exit.WaitAsync(TimeSpan.FromSeconds(10)); }
                catch (Exception cleanup) { failures.Add(cleanup); }
            }
            // Disposal requests release of each reader. An entered anonymous
            // pipe read can still be pending, so report the observed outcome.
            try { drainStop.Cancel(); }
            catch (Exception cleanup) { failures.Add(cleanup); }
            try { stdoutReader.Dispose(); }
            catch (Exception cleanup) { failures.Add(cleanup); }
            try { stderrReader.Dispose(); }
            catch (Exception cleanup) { failures.Add(cleanup); }
            bool drainSettled = await Task.WhenAny(drain, Task.Delay(TimeSpan.FromSeconds(5))) == drain;
            foreach (var read in new[] { stdoutRead, stderrRead })
            {
                if (read.Exception is { } readFailure)
                {
                    foreach (var error in readFailure.InnerExceptions)
                        if (!ReferenceEquals(error, primary)) failures.Add(error);
                }
            }
            // Observe the aggregate as well as the individual reader results.
            _ = drain.ContinueWith(static task => _ = task.Exception, CancellationToken.None,
                TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            if (!exit.IsCompletedSuccessfully) childLifetime.Retain(exit);
            if (!exit.IsCompletedSuccessfully || !drainSettled)
            {
                _retainFixtureDirectory = true;
                rejectionDirectory?.Retain();
            }
            string rejectionLog = string.Empty;
            if (rejectionDirectory is not null && exit.IsCompletedSuccessfully)
            {
                try { rejectionLog = ReadRejectionTail(rejectionDirectory.DirectoryPath); }
                catch (Exception cleanup) { failures.Add(cleanup); }
            }
            throw new InvalidOperationException(
                $"Standalone VISA fixture {mode} ({assembly}, PID {childId}) failed while {phase} after {failedAt.TotalSeconds:F1}s. "
                + statesAtFailure + " "
                + $"Exit observed after cleanup: {exit.IsCompletedSuccessfully}. Reader tasks settled: {drainSettled} "
                + $"(stdout {stdoutRead.Status}, stderr {stderrRead.Status}). "
                + $"Working directory: {start.WorkingDirectory}.\n"
                + $"stdout tail:\n{stdout.Tail}\nstderr tail:\n{stderr.Tail}\nrejection log tail:\n{rejectionLog}",
                new AggregateException(failures));
        }
        var output = stdout.Text + stderr.Text;
        try { stdoutReader.Dispose(); }
        finally { stderrReader.Dispose(); }
        if (!allowFailure) Assert.True(child.ExitCode is 0 or 17, output);
        return (child.ExitCode, output);
    }

    private static string ReadRejectionTail(string directory)
    {
        var path = Path.Combine(directory, "rejection.log");
        if (!File.Exists(path)) return string.Empty;
        using var stream = File.OpenRead(path);
        _ = stream.Seek(Math.Max(0, stream.Length - FixtureOutput.TailSize), SeekOrigin.Begin);
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }

    private sealed class FixtureChildLifetime(Process child) : IDisposable
    {
        private static readonly ConcurrentDictionary<Process, Task> UnconfirmedChildren = new();
        private bool _retained;
        internal Process Child { get; } = child;

        internal void Retain(Task exit)
        {
            // Preserve Process's original watcher. Disposing it on failure can
            // unregister the only observation of an eventual child exit.
            _retained = true;
            UnconfirmedChildren[Child] = exit;
            _ = exit.ContinueWith(observed =>
            {
                if (!observed.IsCompletedSuccessfully)
                {
                    _ = observed.Exception;
                    return;
                }
                try
                {
                    Child.Dispose();
                    _ = UnconfirmedChildren.TryRemove(Child, out _);
                }
                catch (Exception cleanup)
                {
                    // Keep the exact owner and the release error in a failed
                    // test process until the enclosing runner retires it.
                    UnconfirmedChildren[Child] = Task.FromException(cleanup);
                    _ = UnconfirmedChildren[Child].Exception;
                }
            }, CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.Default);
        }

        public void Dispose()
        {
            if (!_retained) Child.Dispose();
        }
    }

    private sealed class FixtureOutput
    {
        internal const int TailSize = 8 * 1024;
        private readonly StringBuilder _captured = new();
        internal string Text => _captured.ToString();
        internal string Tail
        {
            get
            {
                lock (_captured)
                    return _captured.ToString(Math.Max(0, _captured.Length - TailSize), Math.Min(_captured.Length, TailSize));
            }
        }

        internal async Task ReadAsync(StreamReader reader, CancellationToken cancellationToken)
        {
            var buffer = new char[2048];
            while (await reader.ReadAsync(buffer.AsMemory(), cancellationToken) is > 0 and var count)
            {
                lock (_captured) _ = _captured.Append(buffer, 0, count);
            }
        }
    }
}
