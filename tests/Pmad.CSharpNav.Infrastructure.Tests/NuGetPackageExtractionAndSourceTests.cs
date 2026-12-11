using System.Globalization;
using System.IO.Compression;
using System.Net;
using System.Net.Sockets;
using System.Text;
using AwesomeAssertions;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using NuGet.Frameworks;
using Pmad.CSharpNav.Application.Exceptions;
using Pmad.CSharpNav.Application.Ports;
using Pmad.CSharpNav.Contracts;
using Pmad.CSharpNav.Infrastructure.Adapters;
using Pmad.CSharpNav.Infrastructure.Workspace;

namespace Pmad.CSharpNav.Infrastructure.Tests;

public sealed class NuGetPackageExtractionAndSourceTests : IDisposable
{
    private readonly string _tempRoot;
    private readonly string _feedDir;
    private readonly string _cacheDir;
    private readonly string _nugetPackagesDir;
    private readonly NuGetPackageResolver _resolver;

    public NuGetPackageExtractionAndSourceTests()
    {
        RoslynLocator.EnsureRegistered();
        _tempRoot = Path.Combine(Path.GetTempPath(), "csnav_review_fixes_" + Guid.NewGuid().ToString("N"));
        _feedDir = Path.Combine(_tempRoot, "feed");
        _cacheDir = Path.Combine(_tempRoot, "cache");
        _nugetPackagesDir = Path.Combine(_tempRoot, "nuget_packages");
        Directory.CreateDirectory(_feedDir);
        Directory.CreateDirectory(_cacheDir);
        Directory.CreateDirectory(_nugetPackagesDir);

        _resolver = new NuGetPackageResolver(
            packagesDirectoryProvider: () => _cacheDir,
            globalPackagesFolderProvider: () => _nugetPackagesDir);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempRoot))
            {
                Directory.Delete(_tempRoot, recursive: true);
            }
        }
        catch
        {
            // Best effort cleanup
        }
    }

    private static (byte[] DllBytes, byte[] XmlBytes) CompileAssembly(
        string assemblyName,
        string version,
        string sourceCode,
        IReadOnlyList<byte[]>? extraAssemblyBytes = null)
    {
        var parseOptions = new CSharpParseOptions(LanguageVersion.Latest, DocumentationMode.Parse);
        var references = new List<MetadataReference>();
        var trustedAssemblies = (AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES") as string)?.Split(Path.PathSeparator) ?? [];
        foreach (var path in trustedAssemblies)
        {
            var fileName = Path.GetFileName(path);
            if (fileName is "System.Runtime.dll" or "System.Private.CoreLib.dll" or "netstandard.dll")
            {
                references.Add(MetadataReference.CreateFromFile(path));
            }
        }

        if (extraAssemblyBytes != null)
        {
            foreach (var extra in extraAssemblyBytes)
            {
                references.Add(MetadataReference.CreateFromImage(extra));
            }
        }

        var tree = CSharpSyntaxTree.ParseText(sourceCode, parseOptions);
        var asmAttrTree = CSharpSyntaxTree.ParseText($"[assembly: System.Reflection.AssemblyVersion(\"{version.Split('-')[0]}.0\")]", parseOptions);
        var compilation = CSharpCompilation.Create(
            assemblyName,
            [tree, asmAttrTree],
            references,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));

        using var dllMs = new MemoryStream();
        using var xmlMs = new MemoryStream();
        var emitResult = compilation.Emit(dllMs, xmlDocumentationStream: xmlMs);
        emitResult.Success.Should().BeTrue(string.Join("\n", emitResult.Diagnostics.Select(d => d.ToString())));
        return (dllMs.ToArray(), xmlMs.ToArray());
    }

    private static byte[] BuildNupkgBytes(
        string id,
        string version,
        string description,
        string? projectUrl,
        string? readmeContent,
        string? readmePathInNupkg,
        Dictionary<string, IReadOnlyList<(string EntryPath, byte[] Bytes)>> extraEntries,
        Dictionary<string, IReadOnlyList<(string Id, string Range)>>? depsByTfm = null)
    {
        using var ms = new MemoryStream();
        using (var archive = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
        {
            var sb = new StringBuilder();
            sb.AppendLine("<?xml version=\"1.0\" encoding=\"utf-8\"?>");
            sb.AppendLine("<package xmlns=\"http://schemas.microsoft.com/packaging/2013/05/nuspec.xsd\">");
            sb.AppendLine("  <metadata>");
            sb.AppendLine(CultureInfo.InvariantCulture, $"    <id>{id}</id>");
            sb.AppendLine(CultureInfo.InvariantCulture, $"    <version>{version}</version>");
            sb.AppendLine("    <authors>TestAuthor</authors>");
            sb.AppendLine(CultureInfo.InvariantCulture, $"    <description>{System.Security.SecurityElement.Escape(description)}</description>");
            if (!string.IsNullOrWhiteSpace(projectUrl))
            {
                sb.AppendLine(CultureInfo.InvariantCulture, $"    <projectUrl>{projectUrl}</projectUrl>");
            }
            if (!string.IsNullOrWhiteSpace(readmePathInNupkg))
            {
                sb.AppendLine(CultureInfo.InvariantCulture, $"    <readme>{readmePathInNupkg}</readme>");
            }
            if (depsByTfm is { Count: > 0 })
            {
                sb.AppendLine("    <dependencies>");
                foreach (var (tfm, deps) in depsByTfm)
                {
                    sb.AppendLine(CultureInfo.InvariantCulture, $"      <group targetFramework=\"{tfm}\">");
                    foreach (var (depId, range) in deps)
                    {
                        sb.AppendLine(CultureInfo.InvariantCulture, $"        <dependency id=\"{depId}\" version=\"{range}\" />");
                    }
                    sb.AppendLine("      </group>");
                }
                sb.AppendLine("    </dependencies>");
            }
            sb.AppendLine("  </metadata>");
            sb.AppendLine("</package>");

            var nuspecEntry = archive.CreateEntry($"{id}.nuspec");
            using (var w = new StreamWriter(nuspecEntry.Open(), new UTF8Encoding(false))) w.Write(sb.ToString());

            if (readmeContent != null && !string.IsNullOrWhiteSpace(readmePathInNupkg))
            {
                var readmeArchivePath = readmePathInNupkg.TrimStart('.', '/');
                var rEntry = archive.CreateEntry(readmeArchivePath);
                using var w = new StreamWriter(rEntry.Open(), new UTF8Encoding(false));
                w.Write(readmeContent);
            }

            foreach (var (_, items) in extraEntries)
            {
                foreach (var (entryPath, bytes) in items)
                {
                    var e = archive.CreateEntry(entryPath);
                    using var s = e.Open();
                    s.Write(bytes, 0, bytes.Length);
                }
            }
        }
        return ms.ToArray();
    }

    [Fact]
    public void ExpandReadmeTemplateUri_HandlesPercentEncodedBraces_AndRejectsNonHttpSchemes()
    {
        var template = new Uri("https://api.nuget.org/v3-flatcontainer/{lower_id}/{lower_version}/readme");
        template.AbsoluteUri.Should().Contain("%7Blower_id%7D");

        var expanded = NuGetPackageResolver.ExpandReadmeTemplateUri(template, "polly", "8.4.2");
        expanded.Should().Be("https://api.nuget.org/v3-flatcontainer/polly/8.4.2/readme");

        var fileTemplate = new Uri("file:///C:/temp/{lower_id}/{lower_version}/readme");
        NuGetPackageResolver.ExpandReadmeTemplateUri(fileTemplate, "polly", "8.4.2").Should().BeNull();
    }

    [Fact]
    public async Task V3HttpReadmeUriTemplate_ExpandsUrl_PersistsSidecar_RejectsHtml_AndFallsBackAcrossFeeds()
    {
        var (dll, _) = CompileAssembly("V3Demo", "1.0.0", "namespace V3Demo { public class Demo {} }");
        var nupkg = BuildNupkgBytes(
            "V3Demo",
            "1.0.0",
            "V3 demo pkg",
            "https://example.org/v3demo",
            "# Nupkg Fallback Readme",
            "README.md",
            new() { ["net8.0"] = [("lib/net8.0/V3Demo.dll", dll)] });

        var requestedPaths = new List<string>();
        var returnHtmlOnReadme = false;
        var hostV3Demo = true;

        using var server = new LoopbackHttpServer((path, _) =>
        {
            lock (requestedPaths)
            {
                requestedPaths.Add(path);
            }

            if (path == "/v3/index.json")
            {
                return (200, "application/json", Encoding.UTF8.GetBytes($$"""
                    {
                      "version": "3.0.0",
                      "resources": [
                        { "@id": "http://127.0.0.1:__PORT__/v3/flatcontainer/", "@type": "PackageBaseAddress/3.0.0" },
                        { "@id": "http://127.0.0.1:__PORT__/v3/reg/", "@type": "RegistrationsBaseUrl/3.6.0" },
                        { "@id": "http://127.0.0.1:__PORT__/v3/readme/{lower_id}/{lower_version}/readme", "@type": "ReadmeUriTemplate/6.13.0" }
                      ]
                    }
                    """));
            }

            if (path == "/v3/flatcontainer/v3demo/index.json" && hostV3Demo)
            {
                return (200, "application/json", Encoding.UTF8.GetBytes("{\"versions\":[\"1.0.0\"]}"));
            }

            if (path == "/v3/flatcontainer/v3demo/1.0.0/v3demo.1.0.0.nupkg" && hostV3Demo)
            {
                return (200, "application/octet-stream", nupkg);
            }

            if (path == "/v3/reg/v3demo/index.json" && hostV3Demo)
            {
                return (200, "application/json", Encoding.UTF8.GetBytes("""
                    {
                      "count": 1,
                      "items": [{
                        "@id": "http://127.0.0.1:__PORT__/v3/reg/v3demo/page.json",
                        "count": 1,
                        "lower": "1.0.0",
                        "upper": "1.0.0",
                        "items": [{
                          "@id": "http://127.0.0.1:__PORT__/v3/reg/v3demo/1.0.0.json",
                          "catalogEntry": {
                            "id": "V3Demo",
                            "version": "1.0.0",
                            "description": "V3 demo pkg",
                            "projectUrl": "https://example.org/v3demo"
                          }
                        }]
                      }]
                    }
                    """));
            }

            if (path == "/v3/readme/v3demo/1.0.0/readme" && hostV3Demo)
            {
                if (returnHtmlOnReadme)
                {
                    return (200, "text/html", Encoding.UTF8.GetBytes("<html><body>SSO Login</body></html>"));
                }
                return (200, "text/markdown", Encoding.UTF8.GetBytes("# V3 Template README"));
            }

            return (404, "text/plain", Encoding.UTF8.GetBytes("Not Found"));
        });

        // 1. V3 ReadmeUriTemplate succeeds and persists readme.meta.json preserving PackageId & ProjectUrl on 2nd call
        var first = await _resolver.GetPackageReadmeAsync(new PackageReadmeRequest("v3demo@1.0.0", NuGetSource: server.IndexUrl));
        first.Found.Should().BeTrue();
        first.Content.Should().Be("# V3 Template README");
        first.PackageId.Should().Be("V3Demo");
        first.ProjectUrl.Should().Be("https://example.org/v3demo");
        requestedPaths.Should().Contain("/v3/readme/v3demo/1.0.0/readme");

        var second = await _resolver.GetPackageReadmeAsync(new PackageReadmeRequest("v3demo@1.0.0", NuGetSource: server.IndexUrl));
        second.Found.Should().BeTrue();
        second.PackageId.Should().Be("V3Demo");
        second.ProjectUrl.Should().Be("https://example.org/v3demo");

        // 2. HTML 200 OK SSO page must NOT be cached; must fall back to .nupkg extraction
        Directory.Delete(_cacheDir, recursive: true);
        Directory.CreateDirectory(_cacheDir);
        returnHtmlOnReadme = true;
        var htmlFallback = await _resolver.GetPackageReadmeAsync(new PackageReadmeRequest("V3Demo@1.0.0", NuGetSource: server.IndexUrl));
        htmlFallback.Found.Should().BeTrue();
        htmlFallback.Content.Should().Be("# Nupkg Fallback Readme");

        // 3. Multi-feed: feed #1 (HTTP) returns 404 for unknown pkg -> falls through to feed #2 (local folder)
        Directory.Delete(_cacheDir, recursive: true);
        Directory.CreateDirectory(_cacheDir);
        hostV3Demo = false;
        var (otherDll, _) = CompileAssembly("OnlyLocal", "1.0.0", "namespace OnlyLocal { public class X {} }");
        var otherNupkg = BuildNupkgBytes(
            "OnlyLocal",
            "1.0.0",
            "Local only",
            null,
            "# Local Feed Readme",
            "README.md",
            new() { ["net8.0"] = [("lib/net8.0/OnlyLocal.dll", otherDll)] });
        await File.WriteAllBytesAsync(Path.Combine(_feedDir, "OnlyLocal.1.0.0.nupkg"), otherNupkg);

        var configDir = Path.Combine(_tempRoot, "multi_feed_ws");
        Directory.CreateDirectory(configDir);
        await File.WriteAllTextAsync(Path.Combine(configDir, "nuget.config"), $"""
            <configuration>
              <packageSources>
                <clear />
                <add key="HttpPrimary" value="{server.IndexUrl}" />
                <add key="LocalSecondary" value="{_feedDir}" />
              </packageSources>
            </configuration>
            """);

        var multiRes = await _resolver.GetPackageReadmeAsync(new PackageReadmeRequest("OnlyLocal@1.0.0", WorkingDirectory: configDir));
        multiRes.Found.Should().BeTrue();
        multiRes.Content.Should().Be("# Local Feed Readme");
    }

    [Fact]
    public async Task Security_DependencyPathTraversal_ReadmeTraversal_DotSlashReadme_AndCorruptNupkg()
    {
        // 1. Malicious <dependency id="../../escape" /> must be skipped and sibling dir untouched
        var siblingDir = Path.Combine(_tempRoot, "escape", "1.0.0");
        Directory.CreateDirectory(siblingDir);
        var sentinelFile = Path.Combine(siblingDir, "keep.txt");
        await File.WriteAllTextAsync(sentinelFile, "do-not-delete");

        var (mainDll, _) = CompileAssembly("SafeMain", "1.0.0", "namespace SafeMain { public class MainType {} }");
        var maliciousDepsNupkg = BuildNupkgBytes(
            "SafeMain",
            "1.0.0",
            "Pkg with traversal dep",
            null,
            "# SafeMain",
            "./docs/README.md",
            new() { ["net8.0"] = [("lib/net8.0/SafeMain.dll", mainDll)] },
            depsByTfm: new() { ["net8.0"] = [("../../escape", "1.0.0")] });
        await File.WriteAllBytesAsync(Path.Combine(_feedDir, "SafeMain.1.0.0.nupkg"), maliciousDepsNupkg);

        var resolvedSafe = await _resolver.ResolvePackageAsync("SafeMain@1.0.0", "net8.0", _feedDir);
        resolvedSafe.AssemblyPaths.Should().ContainSingle();
        File.Exists(sentinelFile).Should().BeTrue();

        // ./docs/README.md was extracted despite leading ./
        var readmeRes = await _resolver.GetPackageReadmeAsync(new PackageReadmeRequest("SafeMain@1.0.0", NuGetSource: _feedDir));
        readmeRes.Found.Should().BeTrue();
        readmeRes.Content.Should().Be("# SafeMain");

        // 2. Malicious <readme>../secret.txt</readme> in global NUGET_PACKAGES must NOT be read
        var secretPath = Path.Combine(_nugetPackagesDir, "evilreadme", "secret.txt");
        Directory.CreateDirectory(Path.GetDirectoryName(secretPath)!);
        await File.WriteAllTextAsync(secretPath, "TOP_SECRET_DATA");
        var evilPkgDir = Path.Combine(_nugetPackagesDir, "evilreadme", "1.0.0");
        Directory.CreateDirectory(Path.Combine(evilPkgDir, "lib", "net8.0"));
        await File.WriteAllBytesAsync(Path.Combine(evilPkgDir, "lib", "net8.0", "EvilReadme.dll"), mainDll);
        await File.WriteAllTextAsync(Path.Combine(evilPkgDir, "evilreadme.nuspec"), """
            <?xml version="1.0"?>
            <package xmlns="http://schemas.microsoft.com/packaging/2013/05/nuspec.xsd">
              <metadata>
                <id>EvilReadme</id>
                <version>1.0.0</version>
                <authors>X</authors>
                <description>Evil</description>
                <readme>../secret.txt</readme>
              </metadata>
            </package>
            """);

        var evilReadmeRes = await _resolver.GetPackageReadmeAsync(new PackageReadmeRequest("EvilReadme@1.0.0"));
        evilReadmeRes.Found.Should().BeFalse();
        evilReadmeRes.Content.Should().BeNull();

        // 3. Offline fallback traversal probe returns empty
        var traversalFallback = await _resolver.ResolveFallbackPackagesOfflineAsync("../../escape", "../../escape.Foo");
        traversalFallback.Should().BeEmpty();

        // 4. Corrupt .nupkg throws PACKAGE_CORRUPT and leaves no staging directory
        await File.WriteAllBytesAsync(Path.Combine(_feedDir, "BrokenPkg.1.0.0.nupkg"), [1, 2, 3, 4, 5]);
        var act = () => _resolver.ResolvePackageAsync("BrokenPkg@1.0.0", "net8.0", _feedDir);
        (await act.Should().ThrowAsync<NavException>()).Which.Code.Should().Be("PACKAGE_CORRUPT");
        Directory.EnumerateDirectories(_cacheDir, "*.staging.*", SearchOption.TopDirectoryOnly).Should().BeEmpty();
    }

    [Fact]
    public async Task RuntimeOverlappingAssembly_And_NativeDll_WorkAcrossFactoryExplorerSearchAndDecompiler()
    {
        // Package named System.Text.Json (collides with host runtime assembly!) with custom type + native DLL
        var (stjDll, stjXml) = CompileAssembly("System.Text.Json", "8.0.0", """
            namespace System.Text.Json
            {
                /// <summary>Custom marker type inside package System.Text.Json.</summary>
                public class CustomReviewMarker
                {
                    public string Ping() => "pkg-stj";
                }
            }
            """);

        var pkgDir = Path.Combine(_nugetPackagesDir, "system.text.json", "8.0.0", "lib", "net8.0");
        Directory.CreateDirectory(pkgDir);
        await File.WriteAllBytesAsync(Path.Combine(pkgDir, "System.Text.Json.dll"), stjDll);
        await File.WriteAllBytesAsync(Path.Combine(pkgDir, "System.Text.Json.xml"), stjXml);
        await File.WriteAllBytesAsync(Path.Combine(pkgDir, "native_stub.dll"), Encoding.ASCII.GetBytes("NOT_A_MANAGED_PE_IMAGE"));
        await File.WriteAllTextAsync(Path.Combine(_nugetPackagesDir, "system.text.json", "8.0.0", "system.text.json.nuspec"),
            "<?xml version=\"1.0\"?><package><metadata><id>System.Text.Json</id><version>8.0.0</version><authors>T</authors><description>D</description></metadata></package>");

        var resolved = await _resolver.ResolvePackageAsync("System.Text.Json@8.0.0", "net8.0");

        var explorer = new RoslynTypeExplorer();
        var explored = await explorer.ExploreTypeInPackageAsync(resolved, "System.Text.Json.CustomReviewMarker", new ExploreOptions(NoInherited: true));
        explored.Should().NotBeNull();
        explored!.Summary.Should().Contain("Custom marker type");

        var apiSearch = new RoslynApiSearchEngine(Path.Combine(_tempRoot, "api_cache_stj"));
        var searched = await apiSearch.SearchPackageAsync(resolved, new ApiSearchCriteria(Pattern: "*CustomReviewMarker*"));
        searched.Should().ContainSingle(r => r.Name == "System.Text.Json.CustomReviewMarker");

        // ILSpyDecompiler skips native_stub.dll and decompiles CustomReviewMarker
        var decompiler = new ILSpyDecompiler();
        var decompiled = await decompiler.DecompileAsync(null, new DecompileCriteria(Type: "System.Text.Json.CustomReviewMarker", Package: resolved));
        decompiled.Should().NotBeNull();
        decompiled!.Source.Should().Contain("pkg-stj");
    }

    [Fact]
    public async Task TfmSelection_SuppressionMarker_RefBeforeIncompatibleLib_Net48Dep_InvalidTfm_And_VersionRanges()
    {
        var (dll, _) = CompileAssembly("TfmLib", "1.0.0", "namespace TfmLib { public class T {} }");
        var (depDll, _) = CompileAssembly("TfmDep", "1.2.0", "namespace TfmDep { public class D {} }");

        // 1. lib/net462 + ref/net8.0 -> prefers compatible ref/net8.0 for net10.0
        var pkg1 = Path.Combine(_tempRoot, "tfm_ref_vs_old_lib");
        Directory.CreateDirectory(Path.Combine(pkg1, "lib", "net462"));
        Directory.CreateDirectory(Path.Combine(pkg1, "ref", "net8.0"));
        await File.WriteAllBytesAsync(Path.Combine(pkg1, "lib", "net462", "TfmLib.dll"), dll);
        await File.WriteAllBytesAsync(Path.Combine(pkg1, "ref", "net8.0", "TfmLib.dll"), dll);

        var sel1 = NuGetPackageResolver.SelectTargetFrameworkAssemblies(pkg1, NuGetFramework.ParseFolder("net10.0"), allowFallbackToHighest: true);
        sel1.SelectedTfm.Should().Be("net8.0");
        sel1.IsRefOnly.Should().BeTrue();

        // 2. lib/netstandard2.0 + lib/net8.0/_._ -> suppresses netstandard2.0
        var pkg2 = Path.Combine(_tempRoot, "tfm_suppression");
        Directory.CreateDirectory(Path.Combine(pkg2, "lib", "netstandard2.0"));
        Directory.CreateDirectory(Path.Combine(pkg2, "lib", "net8.0"));
        await File.WriteAllBytesAsync(Path.Combine(pkg2, "lib", "netstandard2.0", "TfmLib.dll"), dll);
        await File.WriteAllBytesAsync(Path.Combine(pkg2, "lib", "net8.0", "_._"), []);

        var sel2 = NuGetPackageResolver.SelectTargetFrameworkAssemblies(pkg2, NuGetFramework.ParseFolder("net10.0"), allowFallbackToHighest: true);
        sel2.Assemblies.Should().BeEmpty();

        // 3. Invalid explicit --framework throws INVALID_REQUEST
        var invalidTfmAct = () => _resolver.ResolvePackageAsync("TestMissing@1.0.0", targetFramework: "not-a-tfm-xyz", nugetSource: _feedDir);
        (await invalidTfmAct.Should().ThrowAsync<NavException>()).Which.Code.Should().Be("INVALID_REQUEST");

        // 4. net48-only package with net48 dependency group + exclusive (1.0.0, 2.0.0) dependency range
        var depV1Nupkg = BuildNupkgBytes("TfmDep", "1.0.0", "Dep v1", null, null, null,
            new() { ["net48"] = [("lib/net48/TfmDep.dll", depDll)] });
        var depV12Nupkg = BuildNupkgBytes("TfmDep", "1.2.0", "Dep v1.2", null, null, null,
            new() { ["net48"] = [("lib/net48/TfmDep.dll", depDll)] });
        var mainNet48Nupkg = BuildNupkgBytes("Net48Pkg", "1.0.0", "Net48 main", null, null, null,
            new() { ["net48"] = [("lib/net48/TfmLib.dll", dll)] },
            depsByTfm: new() { ["net48"] = [("TfmDep", "(1.0.0, 2.0.0)")] });

        await File.WriteAllBytesAsync(Path.Combine(_feedDir, "TfmDep.1.0.0.nupkg"), depV1Nupkg);
        await File.WriteAllBytesAsync(Path.Combine(_feedDir, "TfmDep.1.2.0.nupkg"), depV12Nupkg);
        await File.WriteAllBytesAsync(Path.Combine(_feedDir, "Net48Pkg.1.0.0.nupkg"), mainNet48Nupkg);

        var resolvedNet48 = await _resolver.ResolvePackageAsync("Net48Pkg@1.0.0", targetFramework: null, nugetSource: _feedDir);
        resolvedNet48.TargetFramework.Should().Be("net48");
        resolvedNet48.DependencyAssemblyPaths.Should().NotBeNull();
        resolvedNet48.DependencyAssemblyPaths!.Should().ContainSingle(p => p.Contains("1.2.0"));

        // 5. Floating 1.* in unrestored .csproj resolves 1.2.0 (not 1.0.0 or missing)
        var floatingProjDir = Path.Combine(_tempRoot, "FloatingApp");
        Directory.CreateDirectory(floatingProjDir);
        var floatingCsproj = Path.Combine(floatingProjDir, "FloatingApp.csproj");
        await File.WriteAllTextAsync(floatingCsproj, """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup><TargetFramework>net8.0</TargetFramework></PropertyGroup>
              <ItemGroup><PackageReference Include="FloatPkg" Version="1.*" /></ItemGroup>
            </Project>
            """);
        var floatNupkg = BuildNupkgBytes("FloatPkg", "1.2.0", "Float", null, null, null,
            new() { ["net8.0"] = [("lib/net8.0/FloatPkg.dll", dll)] });
        await File.WriteAllBytesAsync(Path.Combine(_feedDir, "FloatPkg.1.2.0.nupkg"), floatNupkg);

        var resolvedFloat = await _resolver.ResolvePackageAsync("FloatPkg", nugetSource: _feedDir, workspaceDirectory: floatingProjDir);
        resolvedFloat.Version.Should().Be("1.2.0");
    }

    [Fact]
    public async Task OfflineFallback_NamespacePrefixProbeRunsEvenWhenOtherCpmPackagesAreCached()
    {
        var (unrelatedDll, _) = CompileAssembly("Unrelated.Pkg", "1.0.0", "namespace Unrelated.Pkg { public class U {} }");
        var (nsDll, _) = CompileAssembly("OtherLib", "1.0.0", "namespace OtherLib { public class Widget {} }");

        foreach (var (id, dllBytes) in new[] { ("unrelated.pkg", unrelatedDll), ("otherlib", nsDll) })
        {
            var dir = Path.Combine(_nugetPackagesDir, id, "1.0.0", "lib", "net8.0");
            Directory.CreateDirectory(dir);
            await File.WriteAllBytesAsync(Path.Combine(dir, $"{id}.dll"), dllBytes);
            await File.WriteAllTextAsync(Path.Combine(_nugetPackagesDir, id, "1.0.0", $"{id}.nuspec"),
                $"<?xml version=\"1.0\"?><package><metadata><id>{id}</id><version>1.0.0</version><authors>T</authors><description>D</description></metadata></package>");
        }

        var wsDir = Path.Combine(_tempRoot, "cpm_ns_ws");
        Directory.CreateDirectory(wsDir);
        await File.WriteAllTextAsync(Path.Combine(wsDir, "Directory.Packages.props"), """
            <Project>
              <PropertyGroup><ManagePackageVersionsCentrally>true</ManagePackageVersionsCentrally></PropertyGroup>
              <ItemGroup><PackageVersion Include="Unrelated.Pkg" Version="1.0.0" /></ItemGroup>
            </Project>
            """);
        await File.WriteAllTextAsync(Path.Combine(wsDir, "App.csproj"), """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup><TargetFramework>net8.0</TargetFramework></PropertyGroup>
              <ItemGroup><PackageReference Include="Unrelated.Pkg" /></ItemGroup>
            </Project>
            """);

        var candidates = await _resolver.ResolveFallbackPackagesOfflineAsync(null, "OtherLib.Widget", "net8.0", wsDir);
        candidates.Should().Contain(c => c.PackageId.Equals("otherlib", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task ILSpyDecompiler_And_RoslynTypeExplorer_And_ApiSearch_HandleIsolationGenericsOverloadsAndConcurrency()
    {
        var richSource = """
            using System;

            namespace RichPkg
            {
                public class Outer<T>
                {
                    public class Inner<U>
                    {
                        public string Describe() => typeof(T).Name + ":" + typeof(U).Name;
                    }
                }

                public class Result { public int Code { get; set; } }
                public class Result<T> { public T? Value { get; set; } }
                public class Result<T, TError> { public TError? Error { get; set; } }

                internal class Config { public int Secret => 1; }
                public class ConfigHelper
                {
                    public class Config { public int PublicVal => 2; }
                }

                public class OverloadDemo : IDisposable
                {
                    public string Parse(string s) => "one:" + s;
                    public string Parse(string s, int radix) => "two:" + s + radix;
                    public T Parse<T>(string s) => default!;
                    public string this[int index] => "idx:" + index;
                    void IDisposable.Dispose() { int disposed = 42; _ = disposed; }
                }
            }
            """;

        var (richDll, richXml) = CompileAssembly("RichPkg", "1.0.0", richSource);
        var (depDll, _) = CompileAssembly("RichPkg.Extra", "1.0.0", "namespace RichPkg.Extra { public class ExtraType { public int X => 1; } }");

        var pkg = new ResolvedNuGetPackage(
            "RichPkg",
            "1.0.0",
            "net8.0",
            [Path.Combine(_tempRoot, "rich", "RichPkg.dll")],
            false,
            DependencyAssemblyPaths: [Path.Combine(_tempRoot, "rich", "RichPkg.Extra.dll")]);
        Directory.CreateDirectory(Path.Combine(_tempRoot, "rich"));
        await File.WriteAllBytesAsync(pkg.AssemblyPaths[0], richDll);
        await File.WriteAllBytesAsync(Path.ChangeExtension(pkg.AssemblyPaths[0], ".xml"), richXml);
        await File.WriteAllBytesAsync(pkg.DependencyAssemblyPaths![0], depDll);

        var decompiler = new ILSpyDecompiler();

        // Package isolation: System.Uri must NOT leak in --package mode; --assembly RichPkg must NOT return ExtraType
        (await decompiler.DecompileAsync(null, new DecompileCriteria(Type: "System.Uri", Package: pkg))).Should().BeNull();
        (await decompiler.DecompileAsync(null, new DecompileCriteria(Assembly: "RichPkg", Type: "RichPkg.Extra.ExtraType", Package: pkg))).Should().BeNull();

        // Nested generics & unqualified generic
        var nestedDec = await decompiler.DecompileAsync(null, new DecompileCriteria(Type: "RichPkg.Outer<T>.Inner<U>", Package: pkg));
        nestedDec.Should().NotBeNull();
        nestedDec!.Source.Should().Contain("Describe");

        var unqualGenDec = await decompiler.DecompileAsync(null, new DecompileCriteria(Type: "Result<T, TError>", Package: pkg));
        unqualGenDec.Should().NotBeNull();
        unqualGenDec!.Type.Should().Contain("Result");
        unqualGenDec.Source.Should().Contain("Error");

        // Overloads, generic overload, explicit interface impl, and indexer
        var secondOverload = await decompiler.DecompileAsync(null, new DecompileCriteria(Symbol: "RichPkg.OverloadDemo.Parse(string, int)", Package: pkg));
        secondOverload.Should().NotBeNull();
        secondOverload!.Source.Should().Contain("two:");

        var genericOverload = await decompiler.DecompileAsync(null, new DecompileCriteria(Type: "RichPkg.OverloadDemo", Member: "Parse<T>(string)", Package: pkg));
        genericOverload.Should().NotBeNull();
        genericOverload!.Source.Should().Contain("Parse<T>");

        var explicitIface = await decompiler.DecompileAsync(null, new DecompileCriteria(Symbol: "M:RichPkg.OverloadDemo.System#IDisposable#Dispose", Package: pkg));
        explicitIface.Should().NotBeNull();
        explicitIface!.Source.Should().Contain("IDisposable.Dispose").And.Contain("42");

        var indexer = await decompiler.DecompileAsync(null, new DecompileCriteria(Type: "RichPkg.OverloadDemo", Member: "this[]", Package: pkg));
        indexer.Should().NotBeNull();
        indexer!.Source.Should().Contain("idx:");

        // RoslynTypeExplorer fixes
        var explorer = new RoslynTypeExplorer();
        (await explorer.ExploreTypeInRuntimeAsync("NonExistent.Action", new ExploreOptions())).Should().BeNull();
        (await explorer.ExploreTypeInRuntimeAsync("System.Environment.SpecialFolder", new ExploreOptions())).Should().NotBeNull();
        (await explorer.ExploreTypeInRuntimeAsync("List<T>", new ExploreOptions())).Should().NotBeNull();
        (await explorer.ExploreTypeInRuntimeAsync("System.Collections.Generic.List<T>.Enumerator", new ExploreOptions())).Should().NotBeNull()
            .And.Subject.As<TypeExplorationResult>().FullName.Should().Contain("Enumerator");

        var arity2 = await explorer.ExploreTypeInPackageAsync(pkg, "Result<T, TError>", new ExploreOptions(NoInherited: true));
        arity2.Should().NotBeNull();
        arity2!.Members.Should().Contain(p => p.Name == "Error");

        var plusNested = await explorer.ExploreTypeInPackageAsync(pkg, "ConfigHelper+Config", new ExploreOptions(NoInherited: true));
        plusNested.Should().NotBeNull();
        plusNested!.Members.Should().Contain(p => p.Name == "PublicVal");

        // RoslynApiSearchEngine: .dll filter normalization + concurrent writes
        var searchCacheDir = Path.Combine(_tempRoot, "concurrent_api_cache");
        var searchEngine = new RoslynApiSearchEngine(searchCacheDir);
        var concurrentTasks = Enumerable.Range(0, 8)
            .Select(_ => searchEngine.SearchPackageAsync(pkg, new ApiSearchCriteria(Pattern: "*OverloadDemo*", Assembly: "RichPkg.dll")));
        var allRuns = await Task.WhenAll(concurrentTasks);
        allRuns.Should().AllSatisfy(r => r.Should().Contain(x => x.Name == "RichPkg.OverloadDemo"));
    }

    [Fact]
    public async Task WorkspaceProjectInspector_RoslynLocator_And_NullSolutionWorkspace_Fixes()
    {
        var repo = Path.Combine(_tempRoot, "msbuild_repo");
        var subDir = Path.Combine(repo, "src", "DemoA");
        var dupDir = Path.Combine(repo, "samples", "DemoA");
        Directory.CreateDirectory(subDir);
        Directory.CreateDirectory(dupDir);

        await File.WriteAllTextAsync(Path.Combine(repo, "Versions.props"), """
            <Project>
              <PropertyGroup>
                <DemoPkgVer>2.5.0</DemoPkgVer>
              </PropertyGroup>
            </Project>
            """);

        await File.WriteAllTextAsync(Path.Combine(repo, "Directory.Build.props"), """
            <Project>
              <Import Project="Versions.props" />
              <PropertyGroup>
                <TargetFrameworks>net8.0</TargetFrameworks>
                <UseArtifactsOutput>true</UseArtifactsOutput>
                <FallbackVer>3.0.0</FallbackVer>
                <FallbackVer Condition="'$(FallbackVer)' == ''">1.0.0</FallbackVer>
              </PropertyGroup>
              <PropertyGroup Condition="false">
                <TargetFrameworks>net472</TargetFrameworks>
              </PropertyGroup>
              <ItemGroup>
                <PackageReference Include="RemovedPkg" Version="1.0.0" />
                <PackageReference Update="UnreferencedUpdatePkg" Version="9.9.9" />
              </ItemGroup>
            </Project>
            """);

        await File.WriteAllTextAsync(Path.Combine(subDir, "Directory.Build.props"), """
            <Project>
              <Import Project="$([MSBuild]::GetPathOfFileAbove($(MSBuildThisFile), $(MSBuildThisFileDirectory)..))" />
              <PropertyGroup>
                <TargetFrameworks>$(TargetFrameworks);net10.0</TargetFrameworks>
              </PropertyGroup>
            </Project>
            """);

        await File.WriteAllTextAsync(Path.Combine(repo, "Directory.Packages.props"), """
            <Project>
              <PropertyGroup><ManagePackageVersionsCentrally>true</ManagePackageVersionsCentrally></PropertyGroup>
              <ItemGroup>
                <PackageVersion Include="DemoPkg" Version="$(DemoPkgVer)" />
                <GlobalPackageReference Include="GlobalAnalyzer" Version="4.0.0" />
              </ItemGroup>
            </Project>
            """);

        await File.WriteAllTextAsync(Path.Combine(subDir, "DemoA.csproj"), """
            <Project Sdk="Microsoft.NET.Sdk">
              <ItemGroup>
                <PackageReference Include="DemoPkg" />
                <PackageReference Include="FallbackPkg" Version="$(FallbackVer)" />
                <PackageReference Remove="RemovedPkg" />
              </ItemGroup>
            </Project>
            """);

        await File.WriteAllTextAsync(Path.Combine(dupDir, "DemoA.csproj"), """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <ManagePackageVersionsCentrally>false</ManagePackageVersionsCentrally>
                <UseArtifactsOutput>false</UseArtifactsOutput>
                <TargetFramework>net9.0</TargetFramework>
              </PropertyGroup>
              <ItemGroup>
                <PackageReference Include="LocalOnlyPkg" Version="1.2.3" />
              </ItemGroup>
            </Project>
            """);

        var slnxPath = Path.Combine(repo, "App.slnx");
        await File.WriteAllTextAsync(slnxPath, """
            <Solution>
              <Project Path="src/DemoA/DemoA.csproj" />
              <Project Path="samples/DemoA/DemoA.csproj" />
            </Solution>
            """);

        // Restore ONLY src/DemoA via UseArtifactsOutput path; leave samples/DemoA unrestored
        var artifactsObj = Path.Combine(repo, "artifacts", "obj", "DemoA");
        Directory.CreateDirectory(artifactsObj);
        await File.WriteAllTextAsync(Path.Combine(artifactsObj, "project.assets.json"), "{\"version\":3,\"libraries\":{}}");

        var meta = WorkspaceProjectInspector.Inspect(slnxPath, repo);
        meta.TargetFrameworks.Should().Contain(["net8.0", "net10.0", "net9.0"]).And.NotContain("net472");
        meta.PackageReferences.Should().Contain(p => p.PackageId == "DemoPkg" && p.Version == "2.5.0");
        meta.PackageReferences.Should().Contain(p => p.PackageId == "FallbackPkg" && p.Version == "3.0.0");
        meta.PackageReferences.Should().Contain(p => p.PackageId == "GlobalAnalyzer" && p.Version == "4.0.0");
        meta.PackageReferences.Should().Contain(p => p.PackageId == "LocalOnlyPkg" && p.Version == "1.2.3");
        meta.PackageReferences.Should().ContainSingle(p => p.PackageId == "RemovedPkg");
        WorkspaceProjectInspector.Inspect(Path.Combine(subDir, "DemoA.csproj"), subDir)
            .PackageReferences.Should().NotContain(p => p.PackageId == "RemovedPkg");
        meta.PackageReferences.Should().NotContain(p => p.PackageId == "UnreferencedUpdatePkg");
        meta.RestoreInfo.TotalProjectCount.Should().Be(2);
        meta.RestoreInfo.UnrestoredProjectCount.Should().Be(1);

        // When BOTH duplicate-named projects are unrestored, UnrestoredProjectCount must be 2
        Directory.Delete(Path.Combine(repo, "artifacts"), recursive: true);
        var bothUnrestored = WorkspaceProjectInspector.Inspect(slnxPath, repo);
        bothUnrestored.RestoreInfo.UnrestoredProjectCount.Should().Be(2);

        // Standalone Directory.Build.props TFM extraction
        var standalonePropsDir = Path.Combine(_tempRoot, "standalone_props");
        Directory.CreateDirectory(standalonePropsDir);
        await File.WriteAllTextAsync(Path.Combine(standalonePropsDir, "Directory.Build.props"),
            "<Project><PropertyGroup><TargetFramework>net8.0</TargetFramework></PropertyGroup></Project>");
        WorkspaceProjectInspector.Inspect(null, standalonePropsDir).TargetFrameworks.Should().Equal(["net8.0"]);

        // RoslynLocator numeric SDK version ordering (10.0.100 before 9.0.200)
        var sdkRoot = Path.Combine(_tempRoot, "sdk");
        var orderedSdks = RoslynLocator.OrderSdkVersionDirectories(
            [
                Path.Combine(sdkRoot, "8.0.400"),
                Path.Combine(sdkRoot, "9.0.200"),
                Path.Combine(sdkRoot, "10.0.100-rc.1"),
                Path.Combine(sdkRoot, "10.0.100")
            ],
            preferredMajor: 10).ToList();
        Path.GetFileName(orderedSdks[0]).Should().Be("10.0.100");
        Path.GetFileName(orderedSdks[1]).Should().Be("10.0.100-rc.1");
        Path.GetFileName(orderedSdks[2]).Should().Be("9.0.200");

        // NullSolutionWorkspace returns faulted Task instead of throwing synchronously
        var nullWs = new NullSolutionWorkspace();
        var task = nullWs.GetCurrentSnapshotAsync();
        task.IsFaulted.Should().BeTrue();
        Func<Task> nullAct = () => task;
        (await nullAct.Should().ThrowAsync<NavException>()).Which.Code.Should().Be("SOLUTION_REQUIRED");
    }

    [Fact]
    public void Packaging_ShipsNuGetFrameworks_AndExcludesMicrosoftBuildFramework()
    {
        File.Exists(Path.Combine(AppContext.BaseDirectory, "NuGet.Frameworks.dll")).Should().BeTrue();
        File.Exists(Path.Combine(AppContext.BaseDirectory, "Microsoft.Build.Framework.dll")).Should().BeFalse();
    }

    [Fact]
    public async Task NuGetPackageResolver_SecurityAndEdgeCases_ReviewFixes()
    {
        // 1. Intra-staging Zip path traversal throws PACKAGE_CORRUPT
        var evilNupkgPath = Path.Combine(_feedDir, "EvilTraversal.1.0.0.nupkg");
        using (var fs = File.Create(evilNupkgPath))
        using (var archive = new ZipArchive(fs, ZipArchiveMode.Create))
        {
            var nuspec = archive.CreateEntry("EvilTraversal.nuspec");
            using (var w = new StreamWriter(nuspec.Open(), new UTF8Encoding(false)))
            {
                w.Write("<?xml version=\"1.0\"?><package><metadata><id>EvilTraversal</id><version>1.0.0</version><authors>T</authors><description>D</description></metadata></package>");
            }
            var evil = archive.CreateEntry("lib/../package.nuspec");
            using (var w = new StreamWriter(evil.Open(), new UTF8Encoding(false)))
            {
                w.Write("evil");
            }
        }
        Func<Task> evilAct = () => _resolver.ResolvePackageAsync("EvilTraversal@1.0.0", nugetSource: _feedDir);
        (await evilAct.Should().ThrowAsync<NavException>()).Which.Code.Should().Be("PACKAGE_CORRUPT");

        // 2. Backslash directory entries on Linux/Windows are skipped cleanly
        var (bsDll, _) = CompileAssembly("BackslashDirPkg", "1.0.0", "namespace BackslashDirPkg { public class Sample {} }");
        var bsNupkgPath = Path.Combine(_feedDir, "BackslashDirPkg.1.0.0.nupkg");
        using (var fs = File.Create(bsNupkgPath))
        using (var archive = new ZipArchive(fs, ZipArchiveMode.Create))
        {
            var nuspec = archive.CreateEntry("BackslashDirPkg.nuspec");
            using (var w = new StreamWriter(nuspec.Open(), new UTF8Encoding(false)))
            {
                w.Write("<?xml version=\"1.0\"?><package><metadata><id>BackslashDirPkg</id><version>1.0.0</version><authors>T</authors><description>D</description></metadata></package>");
            }
            _ = archive.CreateEntry("lib\\net8.0\\");
            var dllEntry = archive.CreateEntry("lib/net8.0/BackslashDirPkg.dll");
            using var s = dllEntry.Open();
            s.Write(bsDll, 0, bsDll.Length);
        }
        var bsResolved = await _resolver.ResolvePackageAsync("BackslashDirPkg@1.0.0", nugetSource: _feedDir);
        bsResolved.AssemblyPaths.Should().ContainSingle(p => p.EndsWith("BackslashDirPkg.dll", StringComparison.OrdinalIgnoreCase));

        // 3. Floating version range (12.*) matches 12.0.3 and excludes 13.0.3
        var floatRange = NuGet.Versioning.VersionRange.Parse("12.*");
        NuGetPackageResolver.SatisfiesVersionRange(floatRange, NuGet.Versioning.NuGetVersion.Parse("12.0.3")).Should().BeTrue();
        NuGetPackageResolver.SatisfiesVersionRange(floatRange, NuGet.Versioning.NuGetVersion.Parse("13.0.3")).Should().BeFalse();

        var (f12Dll, _) = CompileAssembly("FloatPkg", "12.0.3", "namespace FloatPkg { public class V12 {} }");
        var (f13Dll, _) = CompileAssembly("FloatPkg", "13.0.3", "namespace FloatPkg { public class V13 {} }");
        foreach (var (ver, dllBytes) in new[] { ("12.0.3", f12Dll), ("13.0.3", f13Dll) })
        {
            var dir = Path.Combine(_nugetPackagesDir, "floatpkg", ver, "lib", "net8.0");
            Directory.CreateDirectory(dir);
            await File.WriteAllBytesAsync(Path.Combine(dir, "FloatPkg.dll"), dllBytes);
            await File.WriteAllTextAsync(Path.Combine(_nugetPackagesDir, "floatpkg", ver, "floatpkg.nuspec"),
                $"<?xml version=\"1.0\"?><package><metadata><id>FloatPkg</id><version>{ver}</version><authors>T</authors><description>D</description></metadata></package>");
        }
        var floatProjDir = Path.Combine(_tempRoot, "float_proj");
        Directory.CreateDirectory(floatProjDir);
        await File.WriteAllTextAsync(Path.Combine(floatProjDir, "FloatApp.csproj"), """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup><TargetFramework>net8.0</TargetFramework></PropertyGroup>
              <ItemGroup><PackageReference Include="FloatPkg" Version="12.*" /></ItemGroup>
            </Project>
            """);
        var resolvedFloat = await _resolver.ResolvePackageAsync("FloatPkg", workspaceDirectory: floatProjDir);
        resolvedFloat.Version.Should().Be("12.0.3");

        // 4. RID-split lib/net8.0/_._ + ref/net8.0/RidPkg.dll resolves ref instead of PACKAGE_TFM_NOT_FOUND
        var (ridRefDll, _) = CompileAssembly("RidPkg", "1.0.0", "namespace RidPkg { public class Client {} }");
        var ridNupkg = BuildNupkgBytes(
            "RidPkg",
            "1.0.0",
            "RID split package",
            null,
            null,
            null,
            new()
            {
                ["net8.0"] =
                [
                    ("lib/net8.0/_._", []),
                    ("ref/net8.0/RidPkg.dll", ridRefDll)
                ]
            });
        await File.WriteAllBytesAsync(Path.Combine(_feedDir, "RidPkg.1.0.0.nupkg"), ridNupkg);
        var ridResolved = await _resolver.ResolvePackageAsync("RidPkg@1.0.0", targetFramework: "net8.0", nugetSource: _feedDir);
        ridResolved.IsReferenceAssemblyOnly.Should().BeTrue();
        ridResolved.AssemblyPaths.Should().ContainSingle(p => p.EndsWith("RidPkg.dll", StringComparison.OrdinalIgnoreCase));

        // 5. ShouldSkipDependency keeps out-of-band System.* packages while skipping inbox/legacy facades
        var net8Tfm = NuGetFramework.ParseFolder("net8.0");
        NuGetPackageResolver.ShouldSkipDependency("System.ClientModel", "Azure.AI.OpenAI", net8Tfm).Should().BeFalse();
        NuGetPackageResolver.ShouldSkipDependency("System.Reactive", "ReactiveUI", net8Tfm).Should().BeFalse();
        NuGetPackageResolver.ShouldSkipDependency("System.Runtime", "Demo", net8Tfm).Should().BeTrue();
        NuGetPackageResolver.ShouldSkipDependency("Microsoft.NETCore.Platforms", "Demo", net8Tfm).Should().BeTrue();

        // 6. Leading-slash <readme>/docs/README.md</readme> in global NuGet cache
        var slashReadmeDir = Path.Combine(_nugetPackagesDir, "slashreadme", "1.0.0");
        Directory.CreateDirectory(Path.Combine(slashReadmeDir, "docs"));
        await File.WriteAllTextAsync(Path.Combine(slashReadmeDir, "docs", "README.md"), "# Slash Readme");
        await File.WriteAllTextAsync(Path.Combine(slashReadmeDir, "slashreadme.nuspec"), """
            <?xml version="1.0"?><package><metadata><id>SlashReadme</id><version>1.0.0</version><authors>T</authors><description>D</description><readme>/docs/README.md</readme></metadata></package>
            """);
        var slashReadmeRes = await _resolver.GetPackageReadmeAsync(new PackageReadmeRequest("SlashReadme@1.0.0"));
        slashReadmeRes.Found.Should().BeTrue();
        slashReadmeRes.Content.Should().Contain("# Slash Readme");

        // 7. All-disabled nuget.config does not silently fall back to nuget.org
        var disabledCfgDir = Path.Combine(_tempRoot, "disabled_sources_cfg");
        Directory.CreateDirectory(disabledCfgDir);
        await File.WriteAllTextAsync(Path.Combine(disabledCfgDir, "nuget.config"), """
            <?xml version="1.0" encoding="utf-8"?>
            <configuration>
              <packageSources>
                <clear />
                <add key="local" value="./feed" />
              </packageSources>
              <disabledPackageSources>
                <add key="local" value="true" />
              </disabledPackageSources>
            </configuration>
            """);
        Func<Task> disabledAct = () => _resolver.SearchPackagesAsync(new PackageSearchRequest("polly", WorkingDirectory: disabledCfgDir));
        (await disabledAct.Should().ThrowAsync<NavException>()).Which.Code.Should().Be("NUGET_SOURCE_UNAVAILABLE");

        // 8. ExpandReadmeTemplateUri rejects HTTPS -> HTTP downgrade; SanitizeErrorMessage strips creds & query strings
        NuGetPackageResolver.ExpandReadmeTemplateUri(
            new Uri("http://cdn.example.org/{lower_id}/{lower_version}/readme"),
            "polly",
            "8.4.2",
            new Uri("https://pkgs.example.org/v3/index.json")).Should().BeNull();
        var scrubbed = NuGetPackageResolver.SanitizeErrorMessage("Failed GET https://user:secret@pkgs.example.org/feed/index.json?api-key=secret123");
        scrubbed.Should().NotContain("user").And.NotContain("secret").And.NotContain("api-key");
        scrubbed.Should().Contain("https://pkgs.example.org/feed/index.json");
    }

    [Fact]
    public async Task ILSpyDecompiler_And_RoslynApiSearch_ReviewFixes()
    {
        var source = """
            using System.Collections.Generic;

            namespace OverloadSuite
            {
                public class Outer
                {
                    public class Inner<T>
                    {
                        public T? Value { get; set; }
                    }
                }

                public class Ops
                {
                    public bool TryParse(string s, out int result)
                    {
                        result = s.Length;
                        return true;
                    }

                    public bool TryParse(string s, out long result)
                    {
                        result = s.Length * 10L;
                        return true;
                    }

                    public int Process(IEnumerable<string> items) => 111;
                    public int Process(IEnumerable<int> items) => 222;

                    public int Sum(int[] values) => 333;
                    public int Sum(long[] values) => 444;

                    public string this[int index] => "int-idx:" + index;
                    public string this[string key] => "str-idx:" + key;
                }
            }
            """;

        var (opsDll, _) = CompileAssembly("OverloadSuite", "1.0.0", source);
        var opsDir = Path.Combine(_tempRoot, "ops_pkg");
        Directory.CreateDirectory(opsDir);
        var opsDllPath = Path.Combine(opsDir, "OverloadSuite.dll");
        await File.WriteAllBytesAsync(opsDllPath, opsDll);

        var pkg = new ResolvedNuGetPackage("OverloadSuite", "1.0.0", "net8.0", [opsDllPath], false);
        var decompiler = new ILSpyDecompiler();

        // ref/out parameter overload
        var outLong = await decompiler.DecompileAsync(null, new DecompileCriteria(Type: "OverloadSuite.Ops", Member: "TryParse(string, out long)", Package: pkg));
        outLong.Should().NotBeNull();
        outLong!.Source.Should().Contain("10L");

        // Generic parameter overload
        var genInt = await decompiler.DecompileAsync(null, new DecompileCriteria(Type: "OverloadSuite.Ops", Member: "Process(IEnumerable<int>)", Package: pkg));
        genInt.Should().NotBeNull();
        genInt!.Source.Should().Contain("222");

        // Primitive array overload
        var arrLong = await decompiler.DecompileAsync(null, new DecompileCriteria(Type: "OverloadSuite.Ops", Member: "Sum(long[])", Package: pkg));
        arrLong.Should().NotBeNull();
        arrLong!.Source.Should().Contain("444");

        // Parameterized indexer this[string]
        var strIdx = await decompiler.DecompileAsync(null, new DecompileCriteria(Type: "OverloadSuite.Ops", Member: "this[string]", Package: pkg));
        strIdx.Should().NotBeNull();
        strIdx!.Source.Should().Contain("str-idx:");

        // Nested generic inside non-generic outer type via dot syntax
        var nestedGen = await decompiler.DecompileAsync(null, new DecompileCriteria(Type: "OverloadSuite.Outer.Inner<T>", Package: pkg));
        nestedGen.Should().NotBeNull();
        nestedGen!.Source.Should().Contain("Value");

        // Combined --type and --symbol extracts member rather than whole type
        var combined = await decompiler.DecompileAsync(null, new DecompileCriteria(Type: "OverloadSuite.Ops", Symbol: "OverloadSuite.Ops.Sum(int[])", Package: pkg));
        combined.Should().NotBeNull();
        combined!.Member.Should().Be("Sum");
        combined.Source.Should().Contain("333").And.NotContain("444");

        // MapToImplementationAssembly only replaces the last /ref/ segment
        var refRoot = Path.Combine(_tempRoot, "ref", "pkg", "1.0.0");
        var libDir = Path.Combine(refRoot, "lib", "net8.0");
        var refDir = Path.Combine(refRoot, "ref", "net8.0");
        Directory.CreateDirectory(libDir);
        Directory.CreateDirectory(refDir);
        var libFile = Path.Combine(libDir, "Sample.dll");
        var refFile = Path.Combine(refDir, "Sample.dll");
        await File.WriteAllBytesAsync(libFile, opsDll);
        await File.WriteAllBytesAsync(refFile, opsDll);
        var (mappedPath, mappedRefOnly) = ILSpyDecompiler.MapToImplementationAssemblyForTesting(refFile);
        mappedRefOnly.Should().BeFalse();
        Path.GetFullPath(mappedPath).Should().Be(Path.GetFullPath(libFile));

        // Type-forwarding facade package search returns forwarded public types
        var targetSource = """
            namespace ForwardedNs
            {
                public class ForwardedService
                {
                    public string Ping() => "pong";
                }
            }
            """;
        var (targetDll, _) = CompileAssembly("ForwardedTarget", "1.0.0", targetSource);
        var facadeTree = CSharpSyntaxTree.ParseText("[assembly: System.Runtime.CompilerServices.TypeForwardedTo(typeof(ForwardedNs.ForwardedService))]");
        var facadeComp = CSharpCompilation.Create(
            "FacadePkg",
            [facadeTree],
            [
                MetadataReference.CreateFromFile(typeof(object).Assembly.Location),
                MetadataReference.CreateFromImage(targetDll)
            ],
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        using var facadeMs = new MemoryStream();
        facadeComp.Emit(facadeMs).Success.Should().BeTrue();

        var facadeDir = Path.Combine(_tempRoot, "facade_pkg");
        Directory.CreateDirectory(facadeDir);
        var facadeDllPath = Path.Combine(facadeDir, "FacadePkg.dll");
        var targetDllPath = Path.Combine(facadeDir, "ForwardedTarget.dll");
        await File.WriteAllBytesAsync(facadeDllPath, facadeMs.ToArray());
        await File.WriteAllBytesAsync(targetDllPath, targetDll);

        var facadePkg = new ResolvedNuGetPackage(
            "FacadePkg",
            "1.0.0",
            "net8.0",
            [facadeDllPath],
            false,
            DependencyAssemblyPaths: [targetDllPath]);
        var searchEngine = new RoslynApiSearchEngine(Path.Combine(_tempRoot, "facade_search_cache"));
        var facadeHits = await searchEngine.SearchPackageAsync(facadePkg, new ApiSearchCriteria(Pattern: "*ForwardedService*"));
        facadeHits.Should().Contain(h => h.Name.Contains("ForwardedService"));
    }

    [Fact]
    public async Task WorkspaceProjectInspector_ReviewFixes()
    {
        var repo = Path.Combine(_tempRoot, "inspector_fixes");
        Directory.CreateDirectory(repo);

        // 1. Multi-TFM conditional PackageReference + .csproj property consumed by Directory.Packages.props
        //    + standalone ArtifactsPath (without UseArtifactsOutput) + CollectEffectiveTfms partial $(...)
        var projDir = Path.Combine(repo, "MultiApp");
        Directory.CreateDirectory(projDir);
        await File.WriteAllTextAsync(Path.Combine(repo, "Directory.Packages.props"), """
            <Project>
              <PropertyGroup><ManagePackageVersionsCentrally>true</ManagePackageVersionsCentrally></PropertyGroup>
              <ItemGroup Condition="'$(CustomProp)' == 'enabled'">
                <PackageVersion Include="CondCpmPkg" Version="4.5.6" />
              </ItemGroup>
            </Project>
            """);

        await File.WriteAllTextAsync(Path.Combine(projDir, "MultiApp.csproj"), """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <TargetFrameworks>$(UndefinedExtra);net8.0;net10.0</TargetFrameworks>
                <CustomProp>enabled</CustomProp>
                <ArtifactsPath>../custom_artifacts</ArtifactsPath>
              </PropertyGroup>
              <ItemGroup Condition="'$(TargetFramework)' == 'net8.0'">
                <PackageReference Include="Net8OnlyPkg" Version="1.0.0" />
              </ItemGroup>
              <ItemGroup Condition="'$(TargetFramework)' == 'net7.0'">
                <PackageReference Include="Net7ExcludedPkg" Version="1.0.0" />
              </ItemGroup>
              <ItemGroup>
                <PackageReference Include="CondCpmPkg" />
              </ItemGroup>
            </Project>
            """);

        var artifactsObj = Path.Combine(projDir, "..", "custom_artifacts", "obj", "MultiApp");
        Directory.CreateDirectory(artifactsObj);
        await File.WriteAllTextAsync(Path.Combine(artifactsObj, "project.assets.json"), "{\"version\":3,\"libraries\":{}}");

        var meta = WorkspaceProjectInspector.Inspect(Path.Combine(projDir, "MultiApp.csproj"), projDir);
        meta.TargetFrameworks.Should().Equal(["net8.0", "net10.0"]);
        meta.PackageReferences.Should().Contain(p => p.PackageId == "Net8OnlyPkg" && p.Version == "1.0.0");
        meta.PackageReferences.Should().NotContain(p => p.PackageId == "Net7ExcludedPkg");
        meta.PackageReferences.Should().Contain(p => p.PackageId == "CondCpmPkg" && p.Version == "4.5.6");
        meta.RestoreInfo.IsRestored.Should().BeTrue();

        // 2. ManagePackageVersionsCentrally=false in standalone props dir disables CPM
        var noCpmDir = Path.Combine(_tempRoot, "standalone_no_cpm");
        Directory.CreateDirectory(noCpmDir);
        await File.WriteAllTextAsync(Path.Combine(noCpmDir, "Directory.Build.props"),
            "<Project><PropertyGroup><ManagePackageVersionsCentrally>false</ManagePackageVersionsCentrally></PropertyGroup></Project>");
        await File.WriteAllTextAsync(Path.Combine(noCpmDir, "Directory.Packages.props"),
            "<Project><ItemGroup><PackageVersion Include=\"IgnoredCpm\" Version=\"1.0.0\" /></ItemGroup></Project>");
        var noCpmMeta = WorkspaceProjectInspector.Inspect(null, noCpmDir);
        noCpmMeta.CentralPackageVersions.Should().NotContainKey("IgnoredCpm");
    }

    private sealed class LoopbackHttpServer : IDisposable
    {
        private readonly TcpListener _listener;
        private readonly Func<string, int, (int Status, string ContentType, byte[] Body)> _handler;
        private readonly CancellationTokenSource _cts = new();
        private readonly Task _acceptLoop;

        public int Port { get; }
        public string IndexUrl => $"http://127.0.0.1:{Port}/v3/index.json";

        public LoopbackHttpServer(Func<string, int, (int Status, string ContentType, byte[] Body)> handler)
        {
            _handler = handler;
            _listener = new TcpListener(IPAddress.Loopback, 0);
            _listener.Start();
            Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
            _acceptLoop = Task.Run(AcceptLoopAsync);
        }

        private async Task AcceptLoopAsync()
        {
            while (!_cts.IsCancellationRequested)
            {
                try
                {
                    var client = await _listener.AcceptTcpClientAsync(_cts.Token);
                    _ = Task.Run(() => HandleClientAsync(client), _cts.Token);
                }
                catch
                {
                    break;
                }
            }
        }

        private async Task HandleClientAsync(TcpClient client)
        {
            using (client)
            using (var stream = client.GetStream())
            {
                var buffer = new byte[8192];
                var sb = new StringBuilder();
                while (!sb.ToString().Contains("\r\n\r\n", StringComparison.Ordinal))
                {
                    var read = await stream.ReadAsync(buffer);
                    if (read <= 0) return;
                    sb.Append(Encoding.ASCII.GetString(buffer, 0, read));
                }

                var firstLine = sb.ToString().Split("\r\n")[0];
                var parts = firstLine.Split(' ');
                var rawTarget = parts.Length >= 2 ? parts[1] : "/";
                var path = rawTarget.Split('?')[0];

                var (status, contentType, body) = _handler(path, Port);
                if (contentType == "application/json")
                {
                    var text = Encoding.UTF8.GetString(body).Replace("__PORT__", Port.ToString(CultureInfo.InvariantCulture), StringComparison.Ordinal);
                    body = Encoding.UTF8.GetBytes(text);
                }

                var statusText = status == 200 ? "OK" : "Not Found";
                var headers = $"HTTP/1.1 {status} {statusText}\r\nContent-Type: {contentType}\r\nContent-Length: {body.Length}\r\nConnection: close\r\n\r\n";
                var headerBytes = Encoding.ASCII.GetBytes(headers);
                await stream.WriteAsync(headerBytes);
                await stream.WriteAsync(body);
            }
        }

        public void Dispose()
        {
            _cts.Cancel();
            try { _listener.Stop(); } catch { }
            try { _acceptLoop.Wait(500); } catch { }
            _cts.Dispose();
        }
    }
}
