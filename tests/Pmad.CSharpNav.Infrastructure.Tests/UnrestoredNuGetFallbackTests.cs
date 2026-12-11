using System.Globalization;
using System.Text;
using AwesomeAssertions;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Pmad.CSharpNav.Application.Exceptions;
using Pmad.CSharpNav.Application.Ports;
using Pmad.CSharpNav.Application.Queries;
using Pmad.CSharpNav.Contracts;
using Pmad.CSharpNav.Infrastructure.Adapters;
using Pmad.CSharpNav.Infrastructure.Workspace;

namespace Pmad.CSharpNav.Infrastructure.Tests;

public sealed class UnrestoredNuGetFallbackTests : IDisposable
{
    private readonly string _tempRoot;
    private readonly string _nugetPackagesDir;
    private readonly string _csnavCacheDir;
    private readonly NuGetPackageResolver _resolver;

    public UnrestoredNuGetFallbackTests()
    {
        RoslynLocator.EnsureRegistered();
        _tempRoot = Path.Combine(Path.GetTempPath(), "csnav_unrestored_tests_" + Guid.NewGuid().ToString("N"));
        _nugetPackagesDir = Path.Combine(_tempRoot, "nuget_packages");
        _csnavCacheDir = Path.Combine(_tempRoot, "nonexistent_ro_cache");
        Directory.CreateDirectory(_nugetPackagesDir);

        _resolver = new NuGetPackageResolver(
            packagesDirectoryProvider: () => _csnavCacheDir,
            globalPackagesFolderProvider: () => _nugetPackagesDir);

        PopulateLowercaseNuGetCache();
    }

    public void Dispose()
    {
        ClearReadOnlyAttributes(_tempRoot);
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

    private static void ClearReadOnlyAttributes(string dir)
    {
        if (!Directory.Exists(dir))
        {
            return;
        }

        foreach (var file in Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories))
        {
            try
            {
                var attrs = File.GetAttributes(file);
                if ((attrs & FileAttributes.ReadOnly) != 0)
                {
                    File.SetAttributes(file, attrs & ~FileAttributes.ReadOnly);
                }
            }
            catch
            {
            }
        }
    }

    private void PopulateLowercaseNuGetCache()
    {
        // 1. Transitive dependency package (referenced by Custom.Lib, NOT direct)
        var depSource = """
            namespace TransitiveDep
            {
                public class DepHelper
                {
                    public int Compute(int x) => x * 2;
                }
            }
            """;
        var (depDll, depXml) = CompileAssembly("TransitiveDep", "1.2.0", depSource);
        WriteGlobalCachePackage(
            id: "TransitiveDep",
            version: "1.2.0",
            dependencies: null,
            tfmAssets: new Dictionary<string, IReadOnlyList<(string DllName, byte[] Dll, byte[]? Xml)>>
            {
                ["net8.0"] = [("TransitiveDep.dll", depDll, depXml)]
            });

        // 2. PascalCase package ID stored strictly lowercase in NUGET_PACKAGES, with multiple versions (stable + prerelease)
        //    and BOTH ref/ (stub) and lib/ (real IL) to verify lib/ is always preferred.
        var libV1Source = """
            using TransitiveDep;

            namespace Custom.Lib
            {
                /// <summary>Custom library v1.0.0.</summary>
                public class CustomClient
                {
                    public int Evaluate(int value)
                    {
                        var helper = new DepHelper();
                        return helper.Compute(value) + 1;
                    }
                }
            }
            """;
        var (libV1Dll, libV1Xml) = CompileAssembly("Custom.Lib", "1.0.0", libV1Source, [depDll]);
        var (libV1RefDll, _) = CompileAssembly("Custom.Lib", "1.0.0", "namespace Custom.Lib { public class CustomClient { public int Evaluate(int value) => throw null!; } }");

        WriteGlobalCachePackage(
            id: "Custom.Lib",
            version: "1.0.0",
            dependencies: [("TransitiveDep", "1.2.0")],
            tfmAssets: new Dictionary<string, IReadOnlyList<(string DllName, byte[] Dll, byte[]? Xml)>>
            {
                ["net8.0"] = [("Custom.Lib.dll", libV1Dll, libV1Xml)]
            },
            refAssets: new Dictionary<string, IReadOnlyList<(string DllName, byte[] Dll)>>
            {
                ["net8.0"] = [("Custom.Lib.dll", libV1RefDll)]
            });

        var libV2Source = """
            using TransitiveDep;

            namespace Custom.Lib
            {
                /// <summary>Custom library v2.0.0.</summary>
                public class CustomClient
                {
                    public int EvaluateV2(int value)
                    {
                        var helper = new DepHelper();
                        return helper.Compute(value) + 200;
                    }
                }
            }
            """;
        var (libV2Dll, libV2Xml) = CompileAssembly("Custom.Lib", "2.0.0", libV2Source, [depDll]);
        WriteGlobalCachePackage(
            id: "Custom.Lib",
            version: "2.0.0",
            dependencies: [("TransitiveDep", "1.2.0")],
            tfmAssets: new Dictionary<string, IReadOnlyList<(string DllName, byte[] Dll, byte[]? Xml)>>
            {
                ["net8.0"] = [("Custom.Lib.dll", libV2Dll, libV2Xml)]
            });

        var libBetaSource = """
            namespace Custom.Lib
            {
                public class CustomClient
                {
                    public int EvaluateBeta() => 999;
                }
            }
            """;
        var (libBetaDll, libBetaXml) = CompileAssembly("Custom.Lib", "3.0.0-preview.1", libBetaSource);
        WriteGlobalCachePackage(
            id: "Custom.Lib",
            version: "3.0.0-preview.1",
            dependencies: null,
            tfmAssets: new Dictionary<string, IReadOnlyList<(string DllName, byte[] Dll, byte[]? Xml)>>
            {
                ["net8.0"] = [("Custom.Lib.dll", libBetaDll, libBetaXml)]
            });

        // 3. Multi-DLL package where assembly name != package ID
        var part1Source = "namespace AliasEngine.Alpha { public class EngineAlpha { public string Name() => \"alpha\"; } }";
        var part2Source = "namespace AliasEngine.Beta { public class EngineBeta { public string Name() => \"beta\"; } }";
        var (part1Dll, part1Xml) = CompileAssembly("EngineAlpha", "1.5.0", part1Source);
        var (part2Dll, part2Xml) = CompileAssembly("EngineBeta", "1.5.0", part2Source);
        WriteGlobalCachePackage(
            id: "Alias.Bundle",
            version: "1.5.0",
            dependencies: null,
            tfmAssets: new Dictionary<string, IReadOnlyList<(string DllName, byte[] Dll, byte[]? Xml)>>
            {
                ["net8.0"] = [("EngineAlpha.dll", part1Dll, part1Xml), ("EngineBeta.dll", part2Dll, part2Xml)]
            });

        // 4. Prerelease-only package
        var preOnlySource = "namespace PreOnly { public class PreType { public string Hello() => \"pre\"; } }";
        var (preOnlyDll, preOnlyXml) = CompileAssembly("PreOnly", "0.9.0-alpha.1", preOnlySource);
        WriteGlobalCachePackage(
            id: "PreOnly",
            version: "0.9.0-alpha.1",
            dependencies: null,
            tfmAssets: new Dictionary<string, IReadOnlyList<(string DllName, byte[] Dll, byte[]? Xml)>>
            {
                ["netstandard2.0"] = [("PreOnly.dll", preOnlyDll, preOnlyXml)]
            });
    }

    private void WriteGlobalCachePackage(
        string id,
        string version,
        IReadOnlyList<(string Id, string Range)>? dependencies,
        Dictionary<string, IReadOnlyList<(string DllName, byte[] Dll, byte[]? Xml)>> tfmAssets,
        Dictionary<string, IReadOnlyList<(string DllName, byte[] Dll)>>? refAssets = null)
    {
        var pkgDir = Path.Combine(_nugetPackagesDir, id.ToLowerInvariant(), version.ToLowerInvariant());
        Directory.CreateDirectory(pkgDir);

        var sb = new StringBuilder();
        sb.AppendLine("<?xml version=\"1.0\" encoding=\"utf-8\"?>");
        sb.AppendLine("<package xmlns=\"http://schemas.microsoft.com/packaging/2013/05/nuspec.xsd\">");
        sb.AppendLine("  <metadata>");
        sb.AppendLine(CultureInfo.InvariantCulture, $"    <id>{id}</id>");
        sb.AppendLine(CultureInfo.InvariantCulture, $"    <version>{version}</version>");
        sb.AppendLine("    <authors>TestAuthor</authors>");
        sb.AppendLine("    <description>Offline cache test package.</description>");
        if (dependencies is { Count: > 0 })
        {
            sb.AppendLine("    <dependencies>");
            sb.AppendLine("      <group targetFramework=\"net8.0\">");
            foreach (var (depId, depRange) in dependencies)
            {
                sb.AppendLine(CultureInfo.InvariantCulture, $"        <dependency id=\"{depId}\" version=\"{depRange}\" />");
            }
            sb.AppendLine("      </group>");
            sb.AppendLine("    </dependencies>");
        }
        sb.AppendLine("  </metadata>");
        sb.AppendLine("</package>");

        File.WriteAllText(Path.Combine(pkgDir, id.ToLowerInvariant() + ".nuspec"), sb.ToString());
        File.WriteAllText(Path.Combine(pkgDir, ".nupkg.metadata"), "{\"version\":2}");

        foreach (var (tfm, items) in tfmAssets)
        {
            var tfmDir = Path.Combine(pkgDir, "lib", tfm);
            Directory.CreateDirectory(tfmDir);
            foreach (var (dllName, dll, xml) in items)
            {
                File.WriteAllBytes(Path.Combine(tfmDir, dllName), dll);
                if (xml != null)
                {
                    File.WriteAllBytes(Path.Combine(tfmDir, Path.ChangeExtension(dllName, ".xml")), xml);
                }
            }
        }

        if (refAssets != null)
        {
            foreach (var (tfm, items) in refAssets)
            {
                var refDir = Path.Combine(pkgDir, "ref", tfm);
                Directory.CreateDirectory(refDir);
                foreach (var (dllName, dll) in items)
                {
                    File.WriteAllBytes(Path.Combine(refDir, dllName), dll);
                }
            }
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

    [Fact]
    public async Task OfflineNuGetPackages_ResolvesVersions_PrefersLibOverRef_HandlesMultiDll_AndCaseInsensitivity()
    {
        // 1. Unpinned resolution prefers highest stable (2.0.0) over prerelease (3.0.0-preview.1)
        var latestStable = await _resolver.ResolvePackageAsync("Custom.Lib");
        latestStable.PackageId.Should().Be("Custom.Lib");
        latestStable.Version.Should().Be("2.0.0");
        latestStable.ResolutionSource.Should().Be("cache-latest");
        latestStable.IsReferenceAssemblyOnly.Should().BeFalse();

        // 2. Explicit version (1.0.0) prefers lib/ over ref/ so IL bodies decompile cleanly
        var v1 = await _resolver.ResolvePackageAsync("Custom.Lib", packageVersion: "1.0.0");
        v1.Version.Should().Be("1.0.0");
        v1.ResolutionSource.Should().Be("explicit");
        v1.IsReferenceAssemblyOnly.Should().BeFalse();

        var decompiler = new ILSpyDecompiler();
        var decompiled = await decompiler.DecompileAsync(null, new DecompileCriteria(
            Type: "Custom.Lib.CustomClient",
            Member: "Evaluate",
            Package: v1));
        decompiled.Should().NotBeNull();
        decompiled!.IsReferenceAssemblyOnly.Should().BeFalse();
        decompiled.Source.Should().Contain("Compute(value)").And.NotContain("throw null");

        // 3. Prerelease-only package falls back to prerelease when no stable exists
        var preOnly = await _resolver.ResolvePackageAsync("PreOnly");
        preOnly.Version.Should().Be("0.9.0-alpha.1");
        preOnly.TargetFramework.Should().Be("netstandard2.0");

        // 4. Multi-DLL package under lib/net8.0/ resolves across all DLLs and narrows with --assembly
        var multi = await _resolver.ResolvePackageAsync("Alias.Bundle");
        var explorer = new RoslynTypeExplorer();
        var alpha = await explorer.ExploreTypeInPackageAsync(multi, "EngineAlpha", new ExploreOptions(NoInherited: true));
        alpha.Should().NotBeNull();
        var beta = await explorer.ExploreTypeInPackageAsync(multi, "EngineBeta", new ExploreOptions(NoInherited: true));
        beta.Should().NotBeNull();

        var narrowedMiss = await explorer.ExploreTypeInPackageAsync(multi, "EngineBeta", new ExploreOptions(NoInherited: true, Assembly: "EngineAlpha"));
        narrowedMiss.Should().BeNull();

        var narrowedDecompile = await decompiler.DecompileAsync(null, new DecompileCriteria(
            Type: "AliasEngine.Beta.EngineBeta",
            Assembly: "EngineBeta",
            Package: multi));
        narrowedDecompile.Should().NotBeNull();
        narrowedDecompile!.Assembly.Should().Be("EngineBeta");

        // Verify csnav cache dir was never created during strictly offline NUGET_PACKAGES reads
        Directory.Exists(_csnavCacheDir).Should().BeFalse();
    }

    [Fact]
    public async Task UnrestoredWorkspace_CpmAndCsprojVersionDiscovery_StatusAndAutomaticFallback()
    {
        var repoDir = Path.Combine(_tempRoot, "UnrestoredRepo");
        var appDir = Path.Combine(repoDir, "src", "MyApp");
        Directory.CreateDirectory(appDir);

        await File.WriteAllTextAsync(Path.Combine(repoDir, "Directory.Packages.props"), """
            <Project>
              <PropertyGroup>
                <ManagePackageVersionsCentrally>true</ManagePackageVersionsCentrally>
                <CustomLibVersion>1.0.0</CustomLibVersion>
              </PropertyGroup>
              <ItemGroup>
                <PackageVersion Include="Custom.Lib" Version="$(CustomLibVersion)" />
                <PackageVersion Include="Alias.Bundle" Version="1.5.0" />
              </ItemGroup>
            </Project>
            """);

        var csprojPath = Path.Combine(appDir, "MyApp.csproj");
        await File.WriteAllTextAsync(csprojPath, """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <TargetFramework>net8.0</TargetFramework>
              </PropertyGroup>
              <ItemGroup>
                <PackageReference Include="Custom.Lib" />
                <PackageReference Include="Alias.Bundle" />
              </ItemGroup>
            </Project>
            """);

        var programPath = Path.Combine(appDir, "Program.cs");
        await File.WriteAllTextAsync(programPath, """
            namespace MyApp;
            public class Program { public static void Main() {} }
            """);

        // Mark project files ReadOnly to verify zero writes
        File.SetAttributes(csprojPath, FileAttributes.ReadOnly);
        File.SetAttributes(Path.Combine(repoDir, "Directory.Packages.props"), FileAttributes.ReadOnly);

        using var workspace = new RoslynSolutionWorkspace(csprojPath);
        await workspace.InitializeAsync();

        var status = await workspace.GetStatusAsync();
        status.State.Should().Be("ready");
        status.IsRestored.Should().BeFalse();
        status.UnrestoredProjectCount.Should().Be(1);
        status.UnrestoredProjects.Should().Contain("MyApp");
        status.RestoreHint.Should().Contain("dotnet restore").And.Contain("--package");

        var decompileHandler = new DecompileMemberHandler(workspace, new ILSpyDecompiler(), _resolver);
        var exploreHandler = new ExploreTypeHandler(workspace, new RoslynTypeExplorer(), _resolver);
        var searchHandler = new SearchApiHandler(workspace, new RoslynApiSearchEngine(Path.Combine(_tempRoot, "api_cache")), _resolver);

        // 1. Explicit --package without version picks Directory.Packages.props pinned 1.0.0 (NOT 2.0.0)
        var explicitPkgDecompile = await decompileHandler.HandleAsync(new DecompileRequest(
            Package: "Custom.Lib",
            Type: "Custom.Lib.CustomClient",
            Member: "Evaluate"));
        explicitPkgDecompile.PackageVersion.Should().Be("1.0.0");
        explicitPkgDecompile.PackageVersionSource.Should().Be("workspace");
        explicitPkgDecompile.Source.Should().Contain("Compute(value)");

        // 2. Automatic fallback with --assembly Custom.Lib (no --package)
        var autoAsmDecompile = await decompileHandler.HandleAsync(new DecompileRequest(
            Assembly: "Custom.Lib",
            Type: "Custom.Lib.CustomClient",
            Member: "Evaluate"));
        autoAsmDecompile.PackageId.Should().Be("Custom.Lib");
        autoAsmDecompile.PackageVersion.Should().Be("1.0.0");
        autoAsmDecompile.PackageVersionSource.Should().Be("workspace");

        // 3. Workspace-guided fallback where assembly name != package ID and no --assembly passed
        var guidedInspect = await exploreHandler.HandleAsync(new ExploreTypeRequest(
            Type: "AliasEngine.Beta.EngineBeta",
            NoInherited: true));
        guidedInspect.PackageId.Should().Be("Alias.Bundle");
        guidedInspect.PackageVersion.Should().Be("1.5.0");
        guidedInspect.Type.FullName.Should().Be("AliasEngine.Beta.EngineBeta");

        // 4. Search fallback with --assembly EngineAlpha
        var searchHit = await searchHandler.HandleAsync(new SearchApiRequest(
            Pattern: "EngineAlpha",
            Assembly: "EngineAlpha"));
        searchHit.PackageId.Should().Be("Alias.Bundle");
        searchHit.PackageVersion.Should().Be("1.5.0");
        searchHit.Results.Should().Contain(r => r.Name.Contains("EngineAlpha"));

        // 5. Missing symbol/package on unrestored workspace emits actionable diagnostic
        var missAct = () => decompileHandler.HandleAsync(new DecompileRequest(
            Assembly: "NotCachedPkg",
            Type: "NotCachedPkg.MissingType"));
        var missEx = (await missAct.Should().ThrowAsync<NavException>()).Which;
        missEx.Code.Should().Be("DECOMPILATION_FAILED");
        missEx.WorkspaceRestored.Should().BeFalse();
        missEx.NuGetPackagesPath.Should().Be(_nugetPackagesDir);
        missEx.Hint.Should().Contain("dotnet restore").And.Contain("--package NotCachedPkg");

        // 6. Once obj/project.assets.json exists and workspace reloads, status reports IsRestored = true
        var objDir = Path.Combine(appDir, "obj");
        Directory.CreateDirectory(objDir);
        await File.WriteAllTextAsync(Path.Combine(objDir, "project.assets.json"), "{ \"version\": 3, \"libraries\": {} }");
        await workspace.ReloadSolutionAsync();
        var restoredStatus = await workspace.GetStatusAsync();
        restoredStatus.IsRestored.Should().BeTrue();
        restoredStatus.UnrestoredProjectCount.Should().BeNull();
    }
}
