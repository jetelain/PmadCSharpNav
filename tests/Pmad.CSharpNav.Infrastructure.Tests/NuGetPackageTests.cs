using System.Globalization;
using System.IO.Compression;
using System.Text;
using AwesomeAssertions;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Pmad.CSharpNav.Application.Exceptions;
using Pmad.CSharpNav.Application.Ports;
using Pmad.CSharpNav.Contracts;
using Pmad.CSharpNav.Infrastructure.Adapters;
using Pmad.CSharpNav.Infrastructure.Workspace;

namespace Pmad.CSharpNav.Infrastructure.Tests;

public sealed class NuGetPackageTests : IDisposable
{
    private readonly string _tempRoot;
    private readonly string _feedDir;
    private readonly string _cacheDir;
    private readonly NuGetPackageResolver _resolver;

    public NuGetPackageTests()
    {
        RoslynLocator.EnsureRegistered();
        _tempRoot = Path.Combine(Path.GetTempPath(), "csnav_nuget_tests_" + Guid.NewGuid().ToString("N"));
        _feedDir = Path.Combine(_tempRoot, "feed");
        _cacheDir = Path.Combine(_tempRoot, "cache");
        Directory.CreateDirectory(_feedDir);
        Directory.CreateDirectory(_cacheDir);

        _resolver = new NuGetPackageResolver(() => _cacheDir);
        BuildSyntheticFeed();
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

    private void BuildSyntheticFeed()
    {
        var coreSource = """
            namespace TestLib.Core
            {
                /// <summary>
                /// Core pipeline execution entry point.
                /// </summary>
                public class CorePipeline
                {
                    /// <summary>
                    /// Executes the core resilience pipeline.
                    /// </summary>
                    public string ExecuteCore(string input) => "core:" + input;

                    public class NestedCoreOptions
                    {
                        public int MaxRetries { get; set; } = 3;
                    }
                }

                /// <summary>
                /// Generic validator base class in TestLib.Core.
                /// </summary>
                public abstract class CoreValidator<T>
                {
                    public virtual bool Validate(T item) => item != null;
                }
            }
            """;

        var (coreDll, coreXml) = CompileAssembly("TestLib.Core", "1.0.0", coreSource);
        WriteNupkg(
            id: "TestLib.Core",
            version: "1.0.0",
            description: "Core abstractions for TestLib.",
            projectUrl: "https://example.org/testlib-core",
            readmeContent: "# TestLib.Core\n\nNested README content.",
            readmePathInNupkg: "docs/README.md",
            assembliesByTfm: new Dictionary<string, (string DllName, byte[] DllBytes, byte[]? XmlBytes)>
            {
                ["net8.0"] = ("TestLib.Core.dll", coreDll, coreXml)
            });

        var v1Source = """
            using TestLib.Core;

            namespace TestLib
            {
                /// <summary>
                /// Primary facade for TestLib v1.
                /// </summary>
                public class TestClient
                {
                    public CorePipeline Pipeline { get; } = new CorePipeline();

                    /// <summary>
                    /// Runs v1 client workflow.
                    /// </summary>
                    public string RunV1(string name) => Pipeline.ExecuteCore(name);
                }
            }
            """;

        var (v1Net8Dll, v1Net8Xml) = CompileAssembly("TestLib", "1.0.0", v1Source, extraAssemblyBytes: [coreDll]);
        var (v1Ns2Dll, v1Ns2Xml) = CompileAssembly("TestLib", "1.0.0", v1Source, extraAssemblyBytes: [coreDll]);
        WriteNupkg(
            id: "TestLib",
            version: "1.0.0",
            description: "TestLib package v1.",
            projectUrl: "https://example.org/testlib",
            readmeContent: "# TestLib 1.0.0\n\nRoot README content.",
            readmePathInNupkg: "README.md",
            assembliesByTfm: new Dictionary<string, (string DllName, byte[] DllBytes, byte[]? XmlBytes)>
            {
                ["net8.0"] = ("TestLib.dll", v1Net8Dll, v1Net8Xml),
                ["netstandard2.0"] = ("TestLib.dll", v1Ns2Dll, v1Ns2Xml)
            },
            dependenciesByTfm: new Dictionary<string, IReadOnlyList<(string Id, string VersionRange)>>
            {
                ["net8.0"] = [("TestLib.Core", "[1.0.0, )")],
                ["netstandard2.0"] = [("TestLib.Core", "[1.0.0, )")]
            });

        var v2Source = """
            using TestLib.Core;

            namespace TestLib
            {
                /// <summary>
                /// Primary facade for TestLib v2.
                /// </summary>
                public class TestClient
                {
                    public CorePipeline Pipeline { get; } = new CorePipeline();

                    /// <summary>
                    /// Runs v2 client workflow with enhanced retry.
                    /// </summary>
                    public string NewV2Method(string name) => Pipeline.ExecuteCore(name);
                }
            }
            """;

        var (v2Dll, v2Xml) = CompileAssembly("TestLib", "2.0.0", v2Source, extraAssemblyBytes: [coreDll]);
        WriteNupkg(
            id: "TestLib",
            version: "2.0.0",
            description: "TestLib package v2.",
            projectUrl: "https://example.org/testlib",
            readmeContent: "# TestLib 2.0.0\n\nUpdated README.",
            readmePathInNupkg: "README.md",
            assembliesByTfm: new Dictionary<string, (string DllName, byte[] DllBytes, byte[]? XmlBytes)>
            {
                ["net8.0"] = ("TestLib.dll", v2Dll, v2Xml)
            },
            dependenciesByTfm: new Dictionary<string, IReadOnlyList<(string Id, string VersionRange)>>
            {
                ["net8.0"] = [("TestLib.Core", "[1.0.0, )")]
            });

        var (betaDll, betaXml) = CompileAssembly("TestLib", "2.1.0-beta.1", v2Source, extraAssemblyBytes: [coreDll]);
        WriteNupkg(
            id: "TestLib",
            version: "2.1.0-beta.1",
            description: "TestLib prerelease package.",
            projectUrl: "https://example.org/testlib",
            readmeContent: "# TestLib 2.1.0-beta.1",
            readmePathInNupkg: "README.md",
            assembliesByTfm: new Dictionary<string, (string DllName, byte[] DllBytes, byte[]? XmlBytes)>
            {
                ["net8.0"] = ("TestLib.dll", betaDll, betaXml)
            },
            dependenciesByTfm: new Dictionary<string, IReadOnlyList<(string Id, string VersionRange)>>
            {
                ["net8.0"] = [("TestLib.Core", "[1.0.0, )")]
            });

        WriteNupkg(
            id: "TestMeta",
            version: "1.0.0",
            description: "Pure metapackage depending on TestLib.Core.",
            projectUrl: "https://example.org/testmeta",
            readmeContent: null,
            readmePathInNupkg: null,
            assembliesByTfm: new Dictionary<string, (string DllName, byte[] DllBytes, byte[]? XmlBytes)>(),
            dependenciesByTfm: new Dictionary<string, IReadOnlyList<(string Id, string VersionRange)>>
            {
                ["net8.0"] = [("TestLib.Core", "[1.0.0, )")]
            });

        var legacySource = "namespace LegacyNoReadme { public class LegacyHelper { public int Ping() => 42; } }";
        var (legacyDll, legacyXml) = CompileAssembly("LegacyNoReadme", "1.0.0", legacySource);
        WriteNupkg(
            id: "LegacyNoReadme",
            version: "1.0.0",
            description: "Legacy package without embedded README.",
            projectUrl: "https://example.org/legacy",
            readmeContent: null,
            readmePathInNupkg: null,
            assembliesByTfm: new Dictionary<string, (string DllName, byte[] DllBytes, byte[]? XmlBytes)>
            {
                ["netstandard2.0"] = ("LegacyNoReadme.dll", legacyDll, legacyXml)
            });

        WriteNupkg(
            id: "EmptyNoTfm",
            version: "1.0.0",
            description: "Package with no managed assemblies.",
            projectUrl: null,
            readmeContent: null,
            readmePathInNupkg: null,
            assembliesByTfm: new Dictionary<string, (string DllName, byte[] DllBytes, byte[]? XmlBytes)>());
    }

    private static (byte[] DllBytes, byte[] XmlBytes) CompileAssembly(
        string assemblyName,
        string version,
        string sourceCode,
        IReadOnlyList<byte[]>? extraAssemblyBytes = null)
    {
        var parseOptions = new CSharpParseOptions(LanguageVersion.Latest, DocumentationMode.Parse);
        var tree = CSharpSyntaxTree.ParseText(sourceCode, parseOptions);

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

        var fullSource = sourceCode;
        tree = CSharpSyntaxTree.ParseText(fullSource, parseOptions);
        var asmAttrTree = CSharpSyntaxTree.ParseText($"[assembly: System.Reflection.AssemblyVersion(\"{version.Split('-')[0]}.0\")]", parseOptions);

        var compilation = CSharpCompilation.Create(
            assemblyName,
            [tree, asmAttrTree],
            references,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));

        using var dllStream = new MemoryStream();
        using var xmlStream = new MemoryStream();
        var emitResult = compilation.Emit(dllStream, xmlDocumentationStream: xmlStream);
        emitResult.Success.Should().BeTrue(string.Join("\n", emitResult.Diagnostics.Select(d => d.ToString())));

        return (dllStream.ToArray(), xmlStream.ToArray());
    }

    private void WriteNupkg(
        string id,
        string version,
        string description,
        string? projectUrl,
        string? readmeContent,
        string? readmePathInNupkg,
        Dictionary<string, (string DllName, byte[] DllBytes, byte[]? XmlBytes)> assembliesByTfm,
        Dictionary<string, IReadOnlyList<(string Id, string VersionRange)>>? dependenciesByTfm = null)
    {
        var nupkgPath = Path.Combine(_feedDir, $"{id}.{version}.nupkg");
        using var fs = File.Create(nupkgPath);
        using var archive = new ZipArchive(fs, ZipArchiveMode.Create);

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
        if (dependenciesByTfm is { Count: > 0 })
        {
            sb.AppendLine("    <dependencies>");
            foreach (var (tfm, deps) in dependenciesByTfm)
            {
                sb.AppendLine(CultureInfo.InvariantCulture, $"      <group targetFramework=\"{tfm}\">");
                foreach (var (depId, depRange) in deps)
                {
                    sb.AppendLine(CultureInfo.InvariantCulture, $"        <dependency id=\"{depId}\" version=\"{depRange}\" />");
                }
                sb.AppendLine("      </group>");
            }
            sb.AppendLine("    </dependencies>");
        }
        sb.AppendLine("  </metadata>");
        sb.AppendLine("</package>");

        WriteZipTextEntry(archive, $"{id}.nuspec", sb.ToString());
        WriteZipTextEntry(archive, "[Content_Types].xml",
            "<?xml version=\"1.0\" encoding=\"utf-8\"?><Types xmlns=\"http://schemas.openxmlformats.org/package/2006/content-types\"><Default Extension=\"rels\" ContentType=\"application/vnd.openxmlformats-package.relationships+xml\" /><Default Extension=\"nuspec\" ContentType=\"application/octet\" /><Default Extension=\"dll\" ContentType=\"application/octet\" /><Default Extension=\"xml\" ContentType=\"application/octet\" /><Default Extension=\"md\" ContentType=\"text/markdown\" /></Types>");

        if (readmeContent != null && !string.IsNullOrWhiteSpace(readmePathInNupkg))
        {
            WriteZipTextEntry(archive, readmePathInNupkg, readmeContent);
        }

        foreach (var (tfm, item) in assembliesByTfm)
        {
            WriteZipBytesEntry(archive, $"lib/{tfm}/{item.DllName}", item.DllBytes);
            if (item.XmlBytes != null)
            {
                var xmlName = Path.ChangeExtension(item.DllName, ".xml");
                WriteZipBytesEntry(archive, $"lib/{tfm}/{xmlName}", item.XmlBytes);
            }
        }
    }

    private static void WriteZipTextEntry(ZipArchive archive, string path, string content)
    {
        var entry = archive.CreateEntry(path);
        using var writer = new StreamWriter(entry.Open(), new UTF8Encoding(false));
        writer.Write(content);
    }

    private static void WriteZipBytesEntry(ZipArchive archive, string path, byte[] bytes)
    {
        var entry = archive.CreateEntry(path);
        using var stream = entry.Open();
        stream.Write(bytes, 0, bytes.Length);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("../Evil")]
    [InlineData("Polly\\1.0.0")]
    [InlineData("C:Polly")]
    [InlineData("Polly@1.0@2.0")]
    [InlineData("Polly@")]
    [InlineData("@1.0.0")]
    [InlineData("Polly@notaversion")]
    [InlineData(".Polly")]
    [InlineData("Polly Space")]
    public async Task ParsePackageSpec_InvalidInputs_ThrowsInvalidPackageSpec(string spec)
    {
        var act = () => _resolver.ResolvePackageAsync(spec, nugetSource: _feedDir);
        (await act.Should().ThrowAsync<NavException>()).Which.Code.Should().Be("INVALID_PACKAGE_SPEC");
    }

    [Fact]
    public async Task ParsePackageSpec_ConflictingOverrideVersion_ThrowsInvalidPackageSpec()
    {
        var act = () => _resolver.GetPackageReadmeAsync(new PackageReadmeRequest("Polly@8.4.2", Version: "8.4.1", NuGetSource: _feedDir));
        (await act.Should().ThrowAsync<NavException>()).Which.Code.Should().Be("INVALID_PACKAGE_SPEC");
    }

    [Fact]
    public async Task SearchPackagesAsync_SupportsExactMatch_Prerelease_AndSorting()
    {
        var stableAll = await _resolver.SearchPackagesAsync(new PackageSearchRequest(
            Query: "TestLib",
            Prerelease: false,
            SortBy: "name",
            NuGetSource: _feedDir));

        stableAll.Results.Should().Contain(r => r.Id == "TestLib" && r.Version == "2.0.0");
        stableAll.Results.Should().Contain(r => r.Id == "TestLib.Core");

        var prereleaseExact = await _resolver.SearchPackagesAsync(new PackageSearchRequest(
            Query: "TestLib",
            Prerelease: true,
            ExactMatch: true,
            NuGetSource: _feedDir));

        prereleaseExact.Results.Should().ContainSingle();
        prereleaseExact.Results[0].Id.Should().Be("TestLib");
        prereleaseExact.Results[0].Version.Should().Be("2.1.0-beta.1");
    }

    [Fact]
    public async Task GetPackageReadmeAsync_ExtractsRootAndNestedReadmes_AndHandlesLegacyFallback()
    {
        var rootReadme = await _resolver.GetPackageReadmeAsync(new PackageReadmeRequest(
            Package: "TestLib@2.0.0",
            NuGetSource: _feedDir));

        rootReadme.Found.Should().BeTrue();
        rootReadme.Content.Should().Contain("TestLib 2.0.0");
        rootReadme.PackageId.Should().Be("TestLib");

        var nestedReadme = await _resolver.GetPackageReadmeAsync(new PackageReadmeRequest(
            Package: "TestLib.Core@1.0.0",
            NuGetSource: _feedDir));

        nestedReadme.Found.Should().BeTrue();
        nestedReadme.Content.Should().Contain("Nested README content.");

        var legacy = await _resolver.GetPackageReadmeAsync(new PackageReadmeRequest(
            Package: "LegacyNoReadme@1.0.0",
            NuGetSource: _feedDir));

        legacy.Found.Should().BeFalse();
        legacy.Content.Should().BeNull();
        legacy.FallbackSummary.Should().Contain("Legacy package without embedded README.");
        legacy.ProjectUrl.Should().Be("https://example.org/legacy");
    }

    [Fact]
    public async Task GetPackageReadmeAsync_ReadmeOnlyCache_DoesNotTriggerCompleteAssemblyCache()
    {
        var readmeOnlyDir = Path.Combine(_cacheDir, "testlib", "2.0.0");
        Directory.CreateDirectory(readmeOnlyDir);
        await File.WriteAllTextAsync(Path.Combine(readmeOnlyDir, "readme.md"), "# Pre-cached README");

        var readme = await _resolver.GetPackageReadmeAsync(new PackageReadmeRequest(
            Package: "TestLib@2.0.0",
            NuGetSource: _feedDir));
        readme.Found.Should().BeTrue();
        readme.Content.Should().Be("# Pre-cached README");
        File.Exists(Path.Combine(readmeOnlyDir, ".complete")).Should().BeFalse();

        // Now resolve assemblies: must NOT mistake README-only folder for extracted package
        var resolved = await _resolver.ResolvePackageAsync("TestLib@2.0.0", "net8.0", _feedDir);
        resolved.AssemblyPaths.Should().ContainSingle(p => p.EndsWith("TestLib.dll", StringComparison.OrdinalIgnoreCase));
        File.Exists(Path.Combine(readmeOnlyDir, ".complete")).Should().BeTrue();
    }

    [Fact]
    public async Task ResolvePackageAsync_HandlesLatestStable_Prerelease_Metapackage_AndMissingTfm()
    {
        var latestStable = await _resolver.ResolvePackageAsync("TestLib", "net8.0", _feedDir);
        latestStable.PackageId.Should().Be("TestLib");
        latestStable.Version.Should().Be("2.0.0");
        latestStable.DependencyAssemblyPaths.Should().NotBeNull();
        latestStable.DependencyAssemblyPaths!.Should().Contain(p => p.EndsWith("TestLib.Core.dll", StringComparison.OrdinalIgnoreCase));

        var explicitBeta = await _resolver.ResolvePackageAsync("TestLib@2.1.0-beta.1", "net8.0", _feedDir);
        explicitBeta.Version.Should().Be("2.1.0-beta.1");

        var metapackage = await _resolver.ResolvePackageAsync("TestMeta@1.0.0", "net8.0", _feedDir);
        metapackage.AssemblyPaths.Should().BeEmpty();
        metapackage.DependencyAssemblyPaths.Should().NotBeNull();
        metapackage.DependencyAssemblyPaths!.Should().ContainSingle(p => p.EndsWith("TestLib.Core.dll", StringComparison.OrdinalIgnoreCase));

        var emptyAct = () => _resolver.ResolvePackageAsync("EmptyNoTfm@1.0.0", "net8.0", _feedDir);
        (await emptyAct.Should().ThrowAsync<NavException>()).Which.Code.Should().Be("PACKAGE_TFM_NOT_FOUND");
    }

    [Fact]
    public async Task ResolvePackageAsync_MatchesWorkspaceProjectAssetsJsonVersion_IncludingMetapackages()
    {
        var fakeProjDir = Path.Combine(_tempRoot, "WorkspaceApp");
        var fakeObjDir = Path.Combine(fakeProjDir, "obj");
        Directory.CreateDirectory(fakeObjDir);

        var csprojPath = Path.Combine(fakeProjDir, "WorkspaceApp.csproj");
        await File.WriteAllTextAsync(csprojPath, """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <TargetFramework>net10.0</TargetFramework>
              </PropertyGroup>
            </Project>
            """);

        // Workspace references TestLib 1.0.0 even though feed has 2.0.0
        await File.WriteAllTextAsync(Path.Combine(fakeObjDir, "project.assets.json"), """
            {
              "version": 3,
              "libraries": {
                "TestLib/1.0.0": {
                  "type": "package",
                  "path": "testlib/1.0.0"
                },
                "TestMeta/1.0.0": {
                  "type": "package",
                  "path": "testmeta/1.0.0"
                }
              }
            }
            """);

        using var workspace = new RoslynSolutionWorkspace(csprojPath);
        await workspace.InitializeAsync();
        var snapshot = workspace.TryGetCurrentSnapshot();
        snapshot.Should().NotBeNull();

        var resolved = await _resolver.ResolvePackageAsync("TestLib", nugetSource: _feedDir, snapshot: snapshot);
        resolved.Version.Should().Be("1.0.0");

        var resolvedMeta = await _resolver.ResolvePackageAsync("TestMeta", nugetSource: _feedDir, snapshot: snapshot);
        resolvedMeta.Version.Should().Be("1.0.0");
    }

    [Fact]
    public async Task RoslynTypeExplorer_ExploreTypeInPackageAsync_InspectsGenericsNestedTypesAndExcludesBcl()
    {
        var pkg = await _resolver.ResolvePackageAsync("TestLib@2.0.0", "net8.0", _feedDir);
        var explorer = new RoslynTypeExplorer();

        var generic = await explorer.ExploreTypeInPackageAsync(pkg, "CoreValidator<T>", new ExploreOptions(NoInherited: true));
        generic.Should().NotBeNull();
        generic!.FullName.Should().Be("TestLib.Core.CoreValidator<T>");
        generic.Summary.Should().Contain("Generic validator base class");

        var nested = await explorer.ExploreTypeInPackageAsync(pkg, "NestedCoreOptions", new ExploreOptions(NoInherited: true));
        nested.Should().NotBeNull();
        nested!.Members.Should().Contain(m => m.Name == "MaxRetries");

        // Must NOT fall through to BCL runtime assemblies
        var bclResult = await explorer.ExploreTypeInPackageAsync(pkg, "System.Uri", new ExploreOptions(NoInherited: true));
        bclResult.Should().BeNull();
    }

    [Fact]
    public async Task RoslynApiSearchEngine_SearchPackageAsync_IsolatesVersionsInCache_AndIncludesCompanion1Hop()
    {
        var apiCacheDir = Path.Combine(_tempRoot, "api_cache");
        var searchEngine = new RoslynApiSearchEngine(apiCacheDir);

        var pkgV1 = await _resolver.ResolvePackageAsync("TestLib@1.0.0", "net8.0", _feedDir);
        var v1Results = await searchEngine.SearchPackageAsync(pkgV1, new ApiSearchCriteria(Pattern: "*"));
        v1Results.Should().Contain(r => r.Name.Contains("RunV1"));
        v1Results.Should().Contain(r => r.Name.Contains("ExecuteCore"));
        v1Results.Should().NotContain(r => r.Name.Contains("NewV2Method"));

        // Query v2 on the SAME searchEngine instance: MVID isolation must prevent stale v1 results
        var pkgV2 = await _resolver.ResolvePackageAsync("TestLib@2.0.0", "net8.0", _feedDir);
        var v2Results = await searchEngine.SearchPackageAsync(pkgV2, new ApiSearchCriteria(Pattern: "*"));
        v2Results.Should().Contain(r => r.Name.Contains("NewV2Method"));
        v2Results.Should().NotContain(r => r.Name.Contains("RunV1"));

        var docResults = await searchEngine.SearchPackageAsync(pkgV2, new ApiSearchCriteria(DocText: "enhanced retry"));
        docResults.Should().ContainSingle(r => r.Name.Contains("NewV2Method"));
    }

    [Fact]
    public async Task ILSpyDecompiler_DecompilesUnqualifiedType_OneHopDottedSymbol_AndLeavesZeroFileLocks()
    {
        var pkg = await _resolver.ResolvePackageAsync("TestLib@2.0.0", "net8.0", _feedDir);
        var decompiler = new ILSpyDecompiler();

        // Unqualified type name without --member
        var unqualified = await decompiler.DecompileAsync(null, new DecompileCriteria(
            Type: "TestClient",
            Package: pkg));
        unqualified.Should().NotBeNull();
        unqualified!.Type.Should().Be("TestLib.TestClient");
        unqualified.Source.Should().Contain("NewV2Method");

        // 1-hop dependency dotted symbol without Doc-ID prefix
        var oneHop = await decompiler.DecompileAsync(null, new DecompileCriteria(
            Symbol: "TestLib.Core.CorePipeline.ExecuteCore",
            Package: pkg));
        oneHop.Should().NotBeNull();
        oneHop!.Assembly.Should().Be("TestLib.Core");
        oneHop.Type.Should().Be("TestLib.Core.CorePipeline");
        oneHop.Member.Should().Be("ExecuteCore");
        oneHop.Source.Should().Contain("core:");

        // Verify zero Windows file locks remain on extracted cache files
        Directory.Delete(_cacheDir, recursive: true);
        Directory.Exists(_cacheDir).Should().BeFalse();
    }

    [Fact]
    public async Task NullSolutionWorkspace_ReportsStandaloneStatus_AndThrowsSolutionRequired()
    {
        var ws = new NullSolutionWorkspace();
        ws.State.Should().Be("ready");
        ws.TryGetCurrentSnapshot().Should().BeNull();

        var status = await ws.GetStatusAsync();
        status.SolutionName.Should().Be("Standalone");
        status.SolutionPath.Should().Be(NavConstants.StandaloneSolutionSentinel);
        status.ProjectCount.Should().Be(0);
        status.State.Should().Be("ready");

        var snapAct = () => ws.GetCurrentSnapshotAsync();
        (await snapAct.Should().ThrowAsync<NavException>()).Which.Code.Should().Be("SOLUTION_REQUIRED");
    }
}
