using System.Collections.Concurrent;
using System.Globalization;
using System.IO.Compression;
using System.Net;
using System.Net.Sockets;
using System.Text;
using AwesomeAssertions;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Pmad.CSharpNav.Application.Ports;
using Pmad.CSharpNav.Application.Queries;
using Pmad.CSharpNav.Contracts;
using Pmad.CSharpNav.Infrastructure.Adapters;
using Pmad.CSharpNav.Infrastructure.Workspace;
using DomainSymbolKind = Pmad.CSharpNav.Domain.SymbolKind;

namespace Pmad.CSharpNav.Infrastructure.Tests;

public sealed class NuGetPackageFrameworkAndDaemonTests : IDisposable
{
    private readonly string _tempRoot;
    private readonly string _feedDir;
    private readonly string _cacheDir;
    private readonly string _nugetPackagesDir;
    private readonly NuGetPackageResolver _resolver;

    public NuGetPackageFrameworkAndDaemonTests()
    {
        RoslynLocator.EnsureRegistered();
        _tempRoot = Path.Combine(Path.GetTempPath(), "csnav_round3_" + Guid.NewGuid().ToString("N"));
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

    [Fact]
    public void AdHocCompilationFactory_SharedFramework_RejectsTraversalAndPrefersExactOrHighestSemVer()
    {
        var sharedRoot = Path.Combine(_tempRoot, "shared");
        var outsideDir = Path.Combine(_tempRoot, "outside", "1.0.0");
        var aspnetRoot = Path.Combine(sharedRoot, "Microsoft.AspNetCore.App");
        Directory.CreateDirectory(outsideDir);
        Directory.CreateDirectory(Path.Combine(aspnetRoot, "9.0.10"));
        Directory.CreateDirectory(Path.Combine(aspnetRoot, "10.0.1-preview.1"));
        Directory.CreateDirectory(Path.Combine(aspnetRoot, "10.0.1"));

        AdHocPackageCompilationFactory.IsValidSharedFrameworkName("Microsoft.AspNetCore.App").Should().BeTrue();
        AdHocPackageCompilationFactory.IsValidSharedFrameworkName("../outside").Should().BeFalse();
        AdHocPackageCompilationFactory.IsValidSharedFrameworkName(@"C:\Windows\System32").Should().BeFalse();
        AdHocPackageCompilationFactory.IsValidSharedFrameworkName("a/b").Should().BeFalse();
        AdHocPackageCompilationFactory.IsValidSharedFrameworkName("").Should().BeFalse();

        AdHocPackageCompilationFactory.ResolveSharedFrameworkVersionDirectory(sharedRoot, "../outside", "1.0.0")
            .Should().BeNull();

        // Exact runtime version match succeeds
        AdHocPackageCompilationFactory.ResolveSharedFrameworkVersionDirectory(sharedRoot, "Microsoft.AspNetCore.App", "10.0.1-preview.1")
            .Should().Be(Path.Combine(aspnetRoot, "10.0.1-preview.1"));

        // Fallback ranks 10.0.1 (GA) above 10.0.1-preview.1 and 9.0.10 (avoiding lexicographical "9.x" > "10.x")
        AdHocPackageCompilationFactory.ResolveSharedFrameworkVersionDirectory(sharedRoot, "Microsoft.AspNetCore.App", "10.0.99")
            .Should().Be(Path.Combine(aspnetRoot, "10.0.1"));
    }

    [Fact]
    public async Task ResolvePackageAsync_FiltersUnsafeFrameworkReferenceNamesFromNuspec()
    {
        var (dllBytes, _) = CompileAssembly("FwRefPkg", "1.0.0", "namespace FwRefPkg; public class Hello { }");
        var nupkg = BuildNupkgBytes(
            "FwRefPkg",
            "1.0.0",
            "Framework ref validation test",
            new Dictionary<string, IReadOnlyList<(string EntryPath, byte[] Bytes)>>
            {
                ["lib"] = [("lib/net8.0/FwRefPkg.dll", dllBytes)]
            },
            frameworkRefsByTfm: new Dictionary<string, IReadOnlyList<string>>
            {
                ["net8.0"] = ["../../outside", @"C:\evil", "Microsoft.AspNetCore.App"]
            });

        File.WriteAllBytes(Path.Combine(_feedDir, "FwRefPkg.1.0.0.nupkg"), nupkg);

        var resolved = await _resolver.ResolvePackageAsync("FwRefPkg@1.0.0", nugetSource: _feedDir);
        resolved.FrameworkReferences.Should().BeEquivalentTo(["Microsoft.AspNetCore.App"]);
    }

    [Fact]
    public async Task GetPackageReadmeAsync_DoesNotFollowSameOriginRedirectToPrivatePortOrOtherOrigin()
    {
        var secretHit = false;
        using var secretServer = new LoopbackTestHttpServer(path =>
        {
            secretHit = true;
            return (200, "text/markdown", "TOP SECRET", null);
        });

        var (dllBytes, _) = CompileAssembly("RedirectPkg", "1.0.0", "namespace RedirectPkg; public class Foo { }");
        var nupkg = BuildNupkgBytes(
            "RedirectPkg",
            "1.0.0",
            "Fallback summary",
            new Dictionary<string, IReadOnlyList<(string EntryPath, byte[] Bytes)>>
            {
                ["lib"] = [("lib/net8.0/RedirectPkg.dll", dllBytes)]
            });

        using var feedServer = new LoopbackTestHttpServer(path =>
        {
            if (path == "/v3/index.json")
            {
                return (200, "application/json", """
                    {
                      "version": "3.0.0",
                      "resources": [
                        { "@id": "http://127.0.0.1:__PORT__/pkg/", "@type": "PackageBaseAddress/3.0.0" },
                        { "@id": "http://127.0.0.1:__PORT__/reg/", "@type": "RegistrationsBaseUrl/3.6.0" },
                        { "@id": "http://127.0.0.1:__PORT__/readme/{lower_id}/{lower_version}", "@type": "ReadmeUriTemplate/6.13.0" }
                      ]
                    }
                    """, null);
            }
            if (path == "/pkg/redirectpkg/index.json")
            {
                return (200, "application/json", """{ "versions": ["1.0.0"] }""", null);
            }
            if (path == "/pkg/redirectpkg/1.0.0/redirectpkg.1.0.0.nupkg")
            {
                return (200, "application/octet-stream", nupkg, null);
            }
            if (path == "/reg/redirectpkg/index.json")
            {
                return (200, "application/json", """
                    {
                      "items": [
                        {
                          "items": [
                            {
                              "catalogEntry": {
                                "id": "RedirectPkg",
                                "version": "1.0.0",
                                "description": "Fallback summary",
                                "listed": true
                              }
                            }
                          ]
                        }
                      ]
                    }
                    """, null);
            }
            if (path == "/readme/redirectpkg/1.0.0")
            {
                return (302, "text/plain", string.Empty, $"http://127.0.0.1:{secretServer.Port}/secret.md");
            }
            return (404, "text/plain", "Not Found", null);
        });

        var res = await _resolver.GetPackageReadmeAsync(new PackageReadmeRequest("RedirectPkg", "1.0.0", feedServer.IndexUrl));
        secretHit.Should().BeFalse("same-origin HTTP handler must not auto-follow 302 redirects to another loopback port");
        res.Found.Should().BeFalse();
        res.FallbackSummary.Should().Be("Fallback summary");
    }

    [Fact]
    public void ReadmeSsrfValidation_BlocksNonRoutableMulticastNat64AndMixedDns()
    {
        string[] blockedIps =
        [
            "127.0.0.1",
            "10.0.0.1",
            "172.16.0.1",
            "192.168.1.1",
            "169.254.169.254",
            "100.64.0.1",
            "0.0.0.0",
            "224.0.0.1",
            "240.0.0.1",
            "255.255.255.255",
            "198.18.0.1",
            "::1",
            "fe80::1",
            "fc00::1",
            "::ffff:127.0.0.1",
            "64:ff9b::7f00:1",
            "64:ff9b:1::1"
        ];

        foreach (var raw in blockedIps)
        {
            NuGetPackageResolver.IsPublicRoutableIp(IPAddress.Parse(raw)).Should().BeFalse(because: raw);
        }

        NuGetPackageResolver.IsPublicRoutableIp(IPAddress.Parse("1.1.1.1")).Should().BeTrue();
        NuGetPackageResolver.IsPublicRoutableIp(IPAddress.Parse("2606:4700:4700::1111")).Should().BeTrue();

        Action mixedAct = () => NuGetPackageResolver.ValidateResolvedAddresses(
            "dual.example",
            [IPAddress.Parse("1.1.1.1"), IPAddress.Parse("127.0.0.1")]);
        mixedAct.Should().Throw<HttpRequestException>();

        Action emptyAct = () => NuGetPackageResolver.ValidateResolvedAddresses("empty.example", []);
        emptyAct.Should().Throw<HttpRequestException>();

        var ok = NuGetPackageResolver.ValidateResolvedAddresses("public.example", [IPAddress.Parse("1.1.1.1")]);
        ok.Should().ContainSingle();
    }

    [Fact]
    public void NavDiscovery_GetBaseDataDirectory_ReturnsNullOnUnixWhenHomeAndXdgUnset()
    {
        NavDiscovery.GetBaseDataDirectory(isWindows: false, localAppData: null, xdgStateHome: null, userProfile: null)
            .Should().BeNull();
        NavDiscovery.GetBaseDataDirectory(isWindows: false, localAppData: null, xdgStateHome: "  ", userProfile: "")
            .Should().BeNull();
        NavDiscovery.GetBaseDataDirectory(isWindows: false, localAppData: null, xdgStateHome: "relative/path", userProfile: null)
            .Should().BeNull();

        var expectedHome = Path.Combine(Path.GetTempPath(), "home_user");
        NavDiscovery.GetBaseDataDirectory(isWindows: false, localAppData: null, xdgStateHome: null, userProfile: expectedHome)
            .Should().Be(Path.Combine(expectedHome, ".local", "state", "PmadCSharpNav"));
    }

    [Fact]
    public async Task RoslynSolutionWorkspace_FailedReloadWithExistingSnapshot_ReportsReadyAndStaleNotReloading()
    {
        var projDir = Path.Combine(_tempRoot, "reload_proj");
        Directory.CreateDirectory(projDir);
        var csprojPath = Path.Combine(projDir, "ReloadApp.csproj");
        File.WriteAllText(csprojPath, """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <TargetFramework>net10.0</TargetFramework>
              </PropertyGroup>
            </Project>
            """);
        File.WriteAllText(Path.Combine(projDir, "Program.cs"), "public class ReloadDemo { }");

        using var ws = new RoslynSolutionWorkspace(csprojPath);
        await ws.InitializeAsync();
        var initialStatus = await ws.GetStatusAsync();
        initialStatus.State.Should().Be("ready");
        initialStatus.CacheStatus.Should().Be("Ready");

        // Remove the project file so ReloadSolutionAsync fails while keeping the previous snapshot
        File.Delete(csprojPath);

        Func<Task> reloadAct = () => ws.ReloadSolutionAsync();
        await reloadAct.Should().ThrowAsync<Exception>();

        ws.State.Should().Be("ready");
        var afterStatus = await ws.GetStatusAsync();
        afterStatus.State.Should().Be("ready");
        afterStatus.CacheStatus.Should().Be("Stale");
    }

    [Fact]
    public void RoslynLocator_OrderVisualStudioInstances_PrefersGaOverPrereleaseForSameVersion()
    {
        var instances = new[]
        {
            (Version: new Version(10, 0, 100), MSBuildPath: "/usr/share/dotnet/sdk/10.0.100-preview.1/"),
            (Version: new Version(10, 0, 100), MSBuildPath: "/usr/share/dotnet/sdk/10.0.100-rc.1/"),
            (Version: new Version(10, 0, 100), MSBuildPath: "/usr/share/dotnet/sdk/10.0.100/")
        };

        var ordered = RoslynLocator.OrderVisualStudioInstances(
            instances,
            static x => x.Version,
            static x => x.MSBuildPath,
            preferredMajor: 10).ToList();

        ordered[0].MSBuildPath.Should().Be("/usr/share/dotnet/sdk/10.0.100/");
        ordered[1].MSBuildPath.Should().Be("/usr/share/dotnet/sdk/10.0.100-rc.1/");
        ordered[2].MSBuildPath.Should().Be("/usr/share/dotnet/sdk/10.0.100-preview.1/");
    }

    [Fact]
    public void WorkspaceProjectInspector_NegatedUnknownConditionsAndMultiTfmPropertyGroups()
    {
        var props = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["TargetFramework"] = "net8.0"
        };

        WorkspaceProjectInspector.EvaluateMsBuildCondition("!Exists('missing.props')", props).Should().BeTrue();
        WorkspaceProjectInspector.EvaluateMsBuildCondition("!$([MSBuild]::IsTargetFrameworkCompatible('$(TargetFramework)', 'net6.0'))", props).Should().BeTrue();
        WorkspaceProjectInspector.EvaluateMsBuildCondition("!true", props).Should().BeFalse();
        WorkspaceProjectInspector.EvaluateMsBuildCondition("!'true'", props).Should().BeFalse();
        WorkspaceProjectInspector.EvaluateMsBuildCondition("false and !Exists('missing.props')", props).Should().BeFalse();
        WorkspaceProjectInspector.EvaluateMsBuildCondition("true or !Exists('missing.props')", props).Should().BeTrue();

        var multiDir = Path.Combine(_tempRoot, "multi_tfm_props");
        Directory.CreateDirectory(multiDir);
        var csprojPath = Path.Combine(multiDir, "MultiApp.csproj");
        File.WriteAllText(csprojPath, """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <TargetFrameworks>net8.0;net10.0</TargetFrameworks>
              </PropertyGroup>
              <PropertyGroup Condition="'$(TargetFramework)' == 'net8.0'">
                <ExtVer>8.0.1</ExtVer>
                <IncludeNet8Only>true</IncludeNet8Only>
              </PropertyGroup>
              <PropertyGroup Condition="'$(TargetFramework)' == 'net10.0'">
                <ExtVer>10.0.2</ExtVer>
                <IncludeNet8Only>false</IncludeNet8Only>
              </PropertyGroup>
              <ItemGroup>
                <PackageReference Include="MyExt" Version="$(ExtVer)" />
                <PackageReference Include="Net8OnlyPkg" Version="2.0.0" Condition="'$(IncludeNet8Only)' == 'true'" />
                <PackageReference Include="GuardedUnknownPkg" Version="3.1.0" Condition="!Exists('nonexistent.props')" />
              </ItemGroup>
            </Project>
            """);

        var meta = WorkspaceProjectInspector.Inspect(csprojPath, multiDir);
        meta.PackageReferences.Where(p => p.PackageId == "MyExt").Select(p => p.Version)
            .Should().BeEquivalentTo(["8.0.1", "10.0.2"]);
        meta.PackageReferences.Should().Contain(p => p.PackageId == "Net8OnlyPkg" && p.Version == "2.0.0");
        meta.PackageReferences.Should().Contain(p => p.PackageId == "GuardedUnknownPkg" && p.Version == "3.1.0");
    }

    [Fact]
    public async Task ILSpyDecompiler_LibSuppressionMarkerFallingBackToRef_ReportsIsReferenceAssemblyOnlyTrue()
    {
        var (refBytes, _) = CompileAssembly("RefOnlyMarkerPkg", "1.0.0", """
            namespace RefOnlyMarkerPkg;
            public class MarkerService
            {
                public int Compute(int x) => x + 42;
            }
            """);

        var nupkg = BuildNupkgBytes(
            "RefOnlyMarkerPkg",
            "1.0.0",
            "Suppression marker package",
            new Dictionary<string, IReadOnlyList<(string EntryPath, byte[] Bytes)>>
            {
                ["lib"] = [("lib/net8.0/_._", Array.Empty<byte>())],
                ["ref"] = [("ref/net8.0/RefOnlyMarkerPkg.dll", refBytes)]
            });

        File.WriteAllBytes(Path.Combine(_feedDir, "RefOnlyMarkerPkg.1.0.0.nupkg"), nupkg);
        var resolved = await _resolver.ResolvePackageAsync("RefOnlyMarkerPkg@1.0.0", nugetSource: _feedDir);
        resolved.IsReferenceAssemblyOnly.Should().BeTrue();

        var decompiler = new ILSpyDecompiler();
        var decompiled = await decompiler.DecompileAsync(
            snapshot: null,
            new DecompileCriteria(Type: "RefOnlyMarkerPkg.MarkerService", Package: resolved));

        decompiled.Should().NotBeNull();
        decompiled!.IsReferenceAssemblyOnly.Should().BeTrue();
    }

    [Fact]
    public async Task ForwardedTypeFallback_DoesNotPrunePublicCandidateWhenInternalCandidateHasLowerTotalScore()
    {
        var (internalDll, _) = CompileAssembly("InternalImplAsm", "1.0.0", """
            using System.Runtime.CompilerServices;
            [assembly: InternalsVisibleTo("FacadeRound3Asm")]
            namespace InternalHost.Shared;
            internal class TargetWidget
            {
                public int Value => 1;
            }
            """);

        var (publicDll, _) = CompileAssembly("PublicImplAsm", "1.0.0", """
            namespace PublicHost.Shared;
            public class TargetWidget
            {
                public int Value => 2;
                public void PublicWork() { }
            }
            """);

        // Put internal forwarder BEFORE public forwarder in ExportedTypes table
        var (facadeDll, _) = CompileAssembly("FacadeRound3Asm", "1.0.0", """
            using System.Runtime.CompilerServices;
            [assembly: TypeForwardedTo(typeof(InternalHost.Shared.TargetWidget))]
            [assembly: TypeForwardedTo(typeof(PublicHost.Shared.TargetWidget))]
            namespace FacadeRound3Asm;
            public class Anchor { }
            """,
            extraAssemblyBytes: [internalDll, publicDll]);

        var nupkg = BuildNupkgBytes(
            "ForwardedAccessPkg",
            "1.0.0",
            "Forwarded type access bonus test",
            new Dictionary<string, IReadOnlyList<(string EntryPath, byte[] Bytes)>>
            {
                ["lib"] =
                [
                    ("lib/net8.0/FacadeRound3Asm.dll", facadeDll),
                    ("lib/net8.0/InternalImplAsm.dll", internalDll),
                    ("lib/net8.0/PublicImplAsm.dll", publicDll)
                ]
            });

        File.WriteAllBytes(Path.Combine(_feedDir, "ForwardedAccessPkg.1.0.0.nupkg"), nupkg);
        var resolved = await _resolver.ResolvePackageAsync("ForwardedAccessPkg@1.0.0", nugetSource: _feedDir);

        var explorer = new RoslynTypeExplorer();
        var explored = await explorer.ExploreTypeInPackageAsync(
            resolved,
            "Shared.TargetWidget",
            new ExploreOptions(Assembly: "FacadeRound3Asm"));
        explored.Should().NotBeNull();
        explored!.FullName.Should().Be("PublicHost.Shared.TargetWidget");

        var decompiler = new ILSpyDecompiler();
        var decompiled = await decompiler.DecompileAsync(
            snapshot: null,
            new DecompileCriteria(Assembly: "FacadeRound3Asm", Type: "Shared.TargetWidget", Package: resolved));
        decompiled.Should().NotBeNull();
        decompiled!.Type.Should().Be("PublicHost.Shared.TargetWidget");
    }

    [Fact]
    public async Task ILSpyDecompiler_ExplicitGenericInterface_ExplicitIndexer_AndSourceOverloadAndExtension()
    {
        var (pkgDll, _) = CompileAssembly("ExplicitAndOverloadPkg", "1.0.0", """
            namespace Alpha.Core;
            public interface IContainer<T>
            {
                void Add(T item);
                T this[int index] { get; }
            }

            public class Box : IContainer<int>
            {
                void IContainer<int>.Add(int item)
                {
                    System.Console.WriteLine(item + 123);
                }

                int IContainer<int>.this[int index] => index * 7;
            }

            public static class OverloadHelper
            {
                public static int Compute(int x) => x + 111;
                public static string Compute(string s) => s + "STRING_OVERLOAD";
                public static int DoubleIt(this int x) => x * 2;
            }
            """);

        var nupkg = BuildNupkgBytes(
            "ExplicitAndOverloadPkg",
            "1.0.0",
            "Explicit interface & overload test",
            new Dictionary<string, IReadOnlyList<(string EntryPath, byte[] Bytes)>>
            {
                ["lib"] = [("lib/net8.0/ExplicitAndOverloadPkg.dll", pkgDll)]
            });

        File.WriteAllBytes(Path.Combine(_feedDir, "ExplicitAndOverloadPkg.1.0.0.nupkg"), nupkg);
        var resolved = await _resolver.ResolvePackageAsync("ExplicitAndOverloadPkg@1.0.0", nugetSource: _feedDir);
        var decompiler = new ILSpyDecompiler();

        // 1. Fully-qualified explicit generic interface member
        var explicitAdd = await decompiler.DecompileAsync(
            null,
            new DecompileCriteria(Type: "Alpha.Core.Box", Member: "Alpha.Core.IContainer<int>.Add(int)", Package: resolved));
        explicitAdd.Should().NotBeNull();
        explicitAdd!.Source.Should().Contain("123");

        // 2. Explicit generic interface indexer
        var explicitIndexer = await decompiler.DecompileAsync(
            null,
            new DecompileCriteria(Type: "Alpha.Core.Box", Member: "Alpha.Core.IContainer<int>.this[int]", Package: resolved));
        explicitIndexer.Should().NotBeNull();
        explicitIndexer!.Source.Should().Contain("7");

        // 3. Doc-ID passed via --member
        var docIdMember = await decompiler.DecompileAsync(
            null,
            new DecompileCriteria(Type: "Alpha.Core.Box", Member: "M:Alpha.Core.Box.Alpha#Core#IContainer{System#Int32}#Add(System.Int32)", Package: resolved));
        docIdMember.Should().NotBeNull();
        docIdMember!.Source.Should().Contain("123");

        // 4. Source-location decompilation selects exact overload and unwraps reduced extension method
        var pkgDllPath = resolved.AssemblyPaths.Single();
        var consumerFile = Path.Combine(_tempRoot, "Consumer.cs");
        var consumerCode = """
            using Alpha.Core;
            public class Consumer
            {
                public void Run()
                {
                    var s = OverloadHelper.Compute("hi");
                    var d = 5.DoubleIt();
                }
            }
            """;
        File.WriteAllText(consumerFile, consumerCode);

        using var adhoc = new AdhocWorkspace();
        var refs = new List<MetadataReference>
        {
            MetadataReference.CreateFromFile(pkgDllPath)
        };
        var trustedAssemblies = (AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES") as string)?.Split(Path.PathSeparator) ?? [];
        foreach (var path in trustedAssemblies)
        {
            if (Path.GetFileName(path) is "System.Runtime.dll" or "System.Private.CoreLib.dll" or "netstandard.dll")
            {
                refs.Add(MetadataReference.CreateFromFile(path));
            }
        }

        var projId = ProjectId.CreateNewId();
        var docId = DocumentId.CreateNewId(projId);
        var sln = adhoc.CurrentSolution
            .AddProject(ProjectInfo.Create(projId, VersionStamp.Create(), "ConsumerProj", "ConsumerProj", LanguageNames.CSharp, metadataReferences: refs))
            .AddDocument(docId, "Consumer.cs", Microsoft.CodeAnalysis.Text.SourceText.From(consumerCode), filePath: consumerFile);
        var snapshot = new RoslynWorkspaceSnapshot(sln, Path.Combine(_tempRoot, "Consumer.sln"), 1);

        var computeCol = "        var s = OverloadHelper.".Length + 1;
        var stringOverload = await decompiler.DecompileAsync(
            snapshot,
            new DecompileCriteria(File: consumerFile, Line: 6, Column: computeCol));
        stringOverload.Should().NotBeNull();
        stringOverload!.Source.Should().Contain("STRING_OVERLOAD");
        stringOverload.Source.Should().NotContain("111");

        var extCol = "        var d = 5.".Length + 1;
        var extensionDecompiled = await decompiler.DecompileAsync(
            snapshot,
            new DecompileCriteria(File: consumerFile, Line: 7, Column: extCol));
        extensionDecompiled.Should().NotBeNull();
        extensionDecompiled!.Type.Should().Be("Alpha.Core.OverloadHelper");
        extensionDecompiled.Member.Should().Be("DoubleIt");
    }

    [Fact]
    public async Task SearchAndExplore_FiltersAccessorsAndNestedTypes_DeduplicatesOverrides_AndIncludesInheritedInterfaces()
    {
        var (pkgDll, _) = CompileAssembly("HierarchyCleanPkg", "1.0.0", """
            using System;
            namespace HierarchyClean;

            public interface IBaseContract
            {
                void Ping();
            }

            public interface ISubContract : IBaseContract
            {
                void Pong();
            }

            public class BaseWidget
            {
                public BaseWidget(int seed) { }
                public virtual string Describe() => "base";
            }

            public class DerivedWidget : BaseWidget
            {
                public DerivedWidget() : base(0) { }
                public string Title { get; set; } = string.Empty;
                public event EventHandler? Changed;
                public override string Describe() => "derived";
                public override string ToString() => "derived";
                public class NestedHelper { }
            }
            """);

        var nupkg = BuildNupkgBytes(
            "HierarchyCleanPkg",
            "1.0.0",
            "Hierarchy and accessor filtering test",
            new Dictionary<string, IReadOnlyList<(string EntryPath, byte[] Bytes)>>
            {
                ["lib"] = [("lib/net8.0/HierarchyCleanPkg.dll", pkgDll)]
            });

        File.WriteAllBytes(Path.Combine(_feedDir, "HierarchyCleanPkg.1.0.0.nupkg"), nupkg);
        var resolved = await _resolver.ResolvePackageAsync("HierarchyCleanPkg@1.0.0", nugetSource: _feedDir);

        // 1. SearchPackageAsync does not emit get_/set_/add_/remove_ synthetic methods
        var searchEngine = new RoslynApiSearchEngine(Path.Combine(_tempRoot, "search_cache"));
        var searchResults = await searchEngine.SearchPackageAsync(
            resolved,
            new ApiSearchCriteria(Pattern: "*", Access: "public"));

        searchResults.Should().Contain(r => r.Name.EndsWith(".Title", StringComparison.Ordinal) && r.Kind == DomainSymbolKind.Property);
        searchResults.Should().Contain(r => r.Name.EndsWith(".Changed", StringComparison.Ordinal) && r.Kind == DomainSymbolKind.Event);
        searchResults.Should().NotContain(r => r.Name.Contains("get_Title", StringComparison.Ordinal) ||
                                               r.Name.Contains("set_Title", StringComparison.Ordinal) ||
                                               r.Name.Contains("add_Changed", StringComparison.Ordinal) ||
                                               r.Name.Contains("remove_Changed", StringComparison.Ordinal));

        // 2. RoslynTypeExplorer deduplicates overrides, excludes base constructors, excludes accessors & nested types
        var explorer = new RoslynTypeExplorer();
        var derived = await explorer.ExploreTypeInPackageAsync(
            resolved,
            "HierarchyClean.DerivedWidget",
            new ExploreOptions(NoInherited: false, Access: "public"));

        derived.Should().NotBeNull();
        derived!.Members.Where(m => m.Name == "Describe").Should().ContainSingle();
        derived.Members.Where(m => m.Name == "ToString").Should().ContainSingle();
        derived.Members.Where(m => m.Kind == DomainSymbolKind.Constructor).Should().ContainSingle();
        derived.Members.Select(m => m.Name).Should().NotContain(["get_Title", "set_Title", "add_Changed", "remove_Changed", "NestedHelper"]);

        // Verify ExploreTypeHandler pagination TotalMembers matches emitted members (no dropped nested type slots)
        var handler = new ExploreTypeHandler(new StubWorkspace(), explorer, new StubPackageResolver(resolved));
        var exploreRes = await handler.HandleAsync(new ExploreTypeRequest(Package: "HierarchyCleanPkg@1.0.0", Type: "HierarchyClean.DerivedWidget", Access: "public"));
        var emittedCount = (exploreRes.Constructors?.Count ?? 0) +
                           (exploreRes.Properties?.Count ?? 0) +
                           (exploreRes.Methods?.Count ?? 0) +
                           (exploreRes.Fields?.Count ?? 0) +
                           (exploreRes.Events?.Count ?? 0);
        exploreRes.TotalMembers.Should().Be(emittedCount);

        // 3. Interface hierarchy includes inherited interface members when NoInherited == false
        var subWithInherited = await explorer.ExploreTypeInPackageAsync(
            resolved,
            "HierarchyClean.ISubContract",
            new ExploreOptions(NoInherited: false, Access: "public"));
        subWithInherited.Should().NotBeNull();
        subWithInherited!.Members.Select(m => m.Name).Should().Contain(["Ping", "Pong"]);

        var subDeclaredOnly = await explorer.ExploreTypeInPackageAsync(
            resolved,
            "HierarchyClean.ISubContract",
            new ExploreOptions(NoInherited: true, Access: "public"));
        subDeclaredOnly.Should().NotBeNull();
        subDeclaredOnly!.Members.Select(m => m.Name).Should().BeEquivalentTo(["Pong"]);
    }

    private sealed class StubWorkspace : ISolutionWorkspace
    {
        public string State => "ready";
        public IWorkspaceSnapshot? TryGetCurrentSnapshot() => null;
        public Task<IWorkspaceSnapshot> GetCurrentSnapshotAsync(CancellationToken ct = default) => throw new NotSupportedException();
        public Task<IWorkspaceSnapshot> SyncDocumentAsync(string filePath, string? content = null, CancellationToken ct = default) => throw new NotSupportedException();
        public Task ReloadSolutionAsync(CancellationToken ct = default) => Task.CompletedTask;
        public Task<WorkspaceStatusResponse> GetStatusAsync(CancellationToken ct = default) => throw new NotSupportedException();
    }

    private sealed class StubPackageResolver(ResolvedNuGetPackage pkg) : INuGetPackageResolver
    {
        public Task<ResolvedNuGetPackage> ResolvePackageAsync(
            string packageSpec,
            string? targetFramework = null,
            string? nugetSource = null,
            string? workspaceDirectory = null,
            IWorkspaceSnapshot? snapshot = null,
            string? packageVersion = null,
            CancellationToken ct = default) => Task.FromResult(pkg);

        public Task<PackageSearchResponse> SearchPackagesAsync(PackageSearchRequest request, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<PackageReadmeResponse> GetPackageReadmeAsync(PackageReadmeRequest request, IWorkspaceSnapshot? snapshot = null, CancellationToken ct = default) => throw new NotSupportedException();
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
            if (fileName is "System.Runtime.dll" or "System.Private.CoreLib.dll" or "netstandard.dll" or "System.Console.dll")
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
        Dictionary<string, IReadOnlyList<(string EntryPath, byte[] Bytes)>> extraEntries,
        Dictionary<string, IReadOnlyList<string>>? frameworkRefsByTfm = null)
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
            if (frameworkRefsByTfm is { Count: > 0 })
            {
                sb.AppendLine("    <frameworkReferences>");
                foreach (var (tfm, refs) in frameworkRefsByTfm)
                {
                    sb.AppendLine(CultureInfo.InvariantCulture, $"      <group targetFramework=\"{tfm}\">");
                    foreach (var fwName in refs)
                    {
                        sb.AppendLine(CultureInfo.InvariantCulture, $"        <frameworkReference name=\"{System.Security.SecurityElement.Escape(fwName)}\" />");
                    }
                    sb.AppendLine("      </group>");
                }
                sb.AppendLine("    </frameworkReferences>");
            }
            sb.AppendLine("  </metadata>");
            sb.AppendLine("</package>");

            var nuspecEntry = archive.CreateEntry($"{id}.nuspec");
            using (var w = new StreamWriter(nuspecEntry.Open(), new UTF8Encoding(false)))
            {
                w.Write(sb.ToString());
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

    private sealed class LoopbackTestHttpServer : IDisposable
    {
        private readonly TcpListener _listener;
        private readonly Func<string, (int Status, string ContentType, object Body, string? Location)> _handler;
        private readonly CancellationTokenSource _cts = new();
        private readonly Task _acceptLoop;

        public int Port { get; }
        public string IndexUrl => $"http://127.0.0.1:{Port}/v3/index.json";

        public LoopbackTestHttpServer(Func<string, (int Status, string ContentType, object Body, string? Location)> handler)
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

                var (status, contentType, rawBody, location) = _handler(path);
                byte[] body = rawBody switch
                {
                    byte[] bytes => bytes,
                    string str => Encoding.UTF8.GetBytes(
                        contentType == "application/json"
                            ? str.Replace("__PORT__", Port.ToString(CultureInfo.InvariantCulture), StringComparison.Ordinal)
                            : str),
                    _ => []
                };

                var statusText = status switch
                {
                    200 => "OK",
                    302 => "Found",
                    _ => "Not Found"
                };
                var locationHeader = !string.IsNullOrEmpty(location) ? $"Location: {location}\r\n" : string.Empty;
                var headers = $"HTTP/1.1 {status} {statusText}\r\n{locationHeader}Content-Type: {contentType}\r\nContent-Length: {body.Length}\r\nConnection: close\r\n\r\n";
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
