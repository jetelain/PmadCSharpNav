using System.Collections.Concurrent;
using System.Globalization;
using System.IO.Compression;
using System.Net;
using System.Net.Sockets;
using System.Text;
using AwesomeAssertions;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Pmad.CSharpNav.Application.Exceptions;
using NuGet.Configuration;
using Pmad.CSharpNav.Application.Ports;
using Pmad.CSharpNav.Contracts;
using Pmad.CSharpNav.Domain;
using Pmad.CSharpNav.Infrastructure.Adapters;
using Pmad.CSharpNav.Infrastructure.Workspace;

namespace Pmad.CSharpNav.Infrastructure.Tests;

public sealed class NuGetPackageDependencyAndCacheTests : IDisposable
{
    private readonly string _tempRoot;
    private readonly string _feedDir;
    private readonly string _cacheDir;
    private readonly string _nugetPackagesDir;
    private readonly NuGetPackageResolver _resolver;

    public NuGetPackageDependencyAndCacheTests()
    {
        RoslynLocator.EnsureRegistered();
        _tempRoot = Path.Combine(Path.GetTempPath(), "csnav_round2_" + Guid.NewGuid().ToString("N"));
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
    public void ExpandReadmeTemplateUri_BlocksSsrfDowngradeAndMismatchedPorts_AllowsExactSourceOrigin()
    {
        var httpsSource = new Uri("https://api.nuget.org/v3/index.json");

        // Unknown placeholder rejected
        NuGetPackageResolver.ExpandReadmeTemplateUri(
            new Uri("https://api.nuget.org/pkg/{unknown}/readme"), "mypkg", "1.0.0", httpsSource)
            .Should().BeNull();

        // Non-HTTP scheme rejected
        NuGetPackageResolver.ExpandReadmeTemplateUri(
            new Uri("file:///etc/{lower_id}/{lower_version}/passwd"), "mypkg", "1.0.0", httpsSource)
            .Should().BeNull();

        // HTTPS -> HTTP downgrade rejected
        NuGetPackageResolver.ExpandReadmeTemplateUri(
            new Uri("http://api.nuget.org/pkg/{lower_id}/{lower_version}/readme"), "mypkg", "1.0.0", httpsSource)
            .Should().BeNull();

        // Private IP & localhost blocked when sourceUri is public
        NuGetPackageResolver.ExpandReadmeTemplateUri(
            new Uri("https://127.0.0.1/pkg/{lower_id}/{lower_version}"), "mypkg", "1.0.0", httpsSource)
            .Should().BeNull();
        NuGetPackageResolver.ExpandReadmeTemplateUri(
            new Uri("https://169.254.169.254/latest/{lower_id}/{lower_version}"), "mypkg", "1.0.0", httpsSource)
            .Should().BeNull();

        // Loopback HTTP source allowed ONLY on exact (Scheme, Host, Port)
        var loopbackSource = new Uri("http://127.0.0.1:50001/v3/index.json");
        NuGetPackageResolver.ExpandReadmeTemplateUri(
            new Uri("http://127.0.0.1:50001/readme/{lower_id}/{lower_version}.md"), "mypkg", "1.0.0", loopbackSource)
            .Should().Be("http://127.0.0.1:50001/readme/mypkg/1.0.0.md");
        NuGetPackageResolver.ExpandReadmeTemplateUri(
            new Uri("http://127.0.0.1:50002/readme/{lower_id}/{lower_version}.md"), "mypkg", "1.0.0", loopbackSource)
            .Should().BeNull("different loopback port must not bypass same-origin check");
    }

    [Fact]
    public async Task GetPackageReadmeAsync_CapsOversizedBodyAndPrioritizesEmbeddedOverTemplate()
    {
        // 1. Oversized (> 5 MB) remote template README is rejected/skipped instead of unbounded read
        using var largeServer = new LoopbackTestHttpServer(path =>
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
                    """);
            }
            if (path == "/pkg/giantpkg/index.json")
            {
                return (200, "application/json", """{ "versions": ["1.0.0"] }""");
            }
            if (path == "/reg/giantpkg/index.json")
            {
                return (200, "application/json", """
                    {
                      "items": [
                        {
                          "lower": "1.0.0",
                          "upper": "1.0.0",
                          "items": [
                            {
                              "catalogEntry": {
                                "id": "GiantPkg",
                                "version": "1.0.0",
                                "description": "Fallback description",
                                "listed": true
                              }
                            }
                          ]
                        }
                      ]
                    }
                    """);
            }
            if (path == "/pkg/giantpkg/1.0.0/giantpkg.1.0.0.nupkg")
            {
                var nupkg = BuildNupkgBytes("GiantPkg", "1.0.0", "Fallback description", readmeContent: null, readmePath: null);
                return (200, "application/octet-stream", nupkg);
            }
            if (path == "/readme/giantpkg/1.0.0")
            {
                var bigBody = new byte[6 * 1024 * 1024];
                Array.Fill(bigBody, (byte)'A');
                return (200, "text/markdown", bigBody);
            }
            return (404, "text/plain", Encoding.UTF8.GetBytes("Not found"));
        });

        var cfgDir = Path.Combine(_tempRoot, "cfg_big");
        Directory.CreateDirectory(cfgDir);
        await File.WriteAllTextAsync(Path.Combine(cfgDir, "nuget.config"), $"""
            <configuration>
              <packageSources>
                <clear />
                <add key="loopback" value="{largeServer.IndexUrl}" allowInsecureConnections="true" />
              </packageSources>
            </configuration>
            """);

        var readmeGiant = await _resolver.GetPackageReadmeAsync(
            new PackageReadmeRequest("GiantPkg", Version: "1.0.0", NuGetSource: null, WorkingDirectory: cfgDir));
        readmeGiant.Found.Should().BeFalse("README larger than 5 MB must not be loaded into memory");
        readmeGiant.FallbackSummary.Should().Be("Fallback description");

        // 2. Embedded readme inside .nupkg takes priority over remote ReadmeUriTemplate
        var embeddedBytes = BuildNupkgBytes(
            "EmbeddedWins",
            "1.0.0",
            "Desc",
            readmeContent: "# Embedded Markdown README",
            readmePath: "docs/readme.md");
        var localPkgPath = Path.Combine(_feedDir, "EmbeddedWins.1.0.0.nupkg");
        await File.WriteAllBytesAsync(localPkgPath, embeddedBytes);

        var readmeEmbedded = await _resolver.GetPackageReadmeAsync(
            new PackageReadmeRequest("EmbeddedWins", Version: "1.0.0", NuGetSource: _feedDir));
        readmeEmbedded.Found.Should().BeTrue();
        readmeEmbedded.Content.Should().Contain("# Embedded Markdown README");
    }

    [Fact]
    public void RepositoryCache_IsolatesCredentialsAndAllowInsecureConnectionsFlag()
    {
        var sourceUrl = "http://127.0.0.1:59999/v3/index.json";
        var sAllow = new PackageSource(sourceUrl, "test")
        {
            AllowInsecureConnections = true,
            Credentials = new PackageSourceCredential("test", "alice", "secret-1", isPasswordClearText: true, validAuthenticationTypesText: null)
        };
        var sAllowClone = new PackageSource(sourceUrl, "test")
        {
            AllowInsecureConnections = true,
            Credentials = new PackageSourceCredential("test", "alice", "secret-1", isPasswordClearText: true, validAuthenticationTypesText: null)
        };
        var sDeny = new PackageSource(sourceUrl, "test")
        {
            AllowInsecureConnections = false,
            Credentials = new PackageSourceCredential("test", "alice", "secret-1", isPasswordClearText: true, validAuthenticationTypesText: null)
        };
        var sOtherCred = new PackageSource(sourceUrl, "test")
        {
            AllowInsecureConnections = true,
            Credentials = new PackageSourceCredential("test", "bob", "secret-2", isPasswordClearText: true, validAuthenticationTypesText: null)
        };

        var rAllow = NuGetPackageResolver.GetOrCreateRepository(sAllow);
        var rAllowClone = NuGetPackageResolver.GetOrCreateRepository(sAllowClone);
        var rDeny = NuGetPackageResolver.GetOrCreateRepository(sDeny);
        var rOtherCred = NuGetPackageResolver.GetOrCreateRepository(sOtherCred);

        ReferenceEquals(rAllow, rAllowClone).Should().BeTrue();
        ReferenceEquals(rAllow, rDeny).Should().BeFalse("AllowInsecureConnections difference must produce a distinct cached repository");
        ReferenceEquals(rAllow, rOtherCred).Should().BeFalse("credential difference must produce a distinct cached repository");
    }

    [Fact]
    public async Task ResolvePackageAsync_HandlesTwoHopMetapackage_PreservesCompatibleDepTfm_AndSkipsUnlistedLatest()
    {
        // 2-hop metapackage: MetaPkg -> MidMetaPkg (empty lib) -> LeafPkg (net6.0)
        // Plus direct net6.0 dep preservation: MidPkg (lib/net6.0/MidPkg.dll) -> LeafPkg (net6.0)
        var (leafDll, leafXml) = CompileAssembly("LeafPkg", "1.0.0", "namespace LeafNs { public class LeafType { public int X => 42; } }");
        var leafNupkg = BuildNupkgBytes(
            "LeafPkg", "1.0.0", "Leaf", null, null,
            new Dictionary<string, IReadOnlyList<(string, byte[])>> { ["net6.0"] = [("lib/net6.0/LeafPkg.dll", leafDll), ("lib/net6.0/LeafPkg.xml", leafXml)] });

        var midMetaNupkg = BuildNupkgBytes(
            "MidMetaPkg", "1.0.0", "MidMeta", null, null,
            new Dictionary<string, IReadOnlyList<(string, byte[])>>(),
            new Dictionary<string, IReadOnlyList<(string, string)>> { ["net6.0"] = [("LeafPkg", "[1.0.0]")] });

        var metaNupkg = BuildNupkgBytes(
            "MetaPkg", "1.0.0", "Meta", null, null,
            new Dictionary<string, IReadOnlyList<(string, byte[])>>(),
            new Dictionary<string, IReadOnlyList<(string, string)>> { ["net8.0"] = [("MidMetaPkg", "[1.0.0]")] });

        var (midDll, midXml) = CompileAssembly("MidPkg", "1.0.0", "namespace MidNs { public class MidType : LeafNs.LeafType { } }", [leafDll]);
        var midNupkg = BuildNupkgBytes(
            "MidPkg", "1.0.0", "Mid", null, null,
            new Dictionary<string, IReadOnlyList<(string, byte[])>> { ["net6.0"] = [("lib/net6.0/MidPkg.dll", midDll), ("lib/net6.0/MidPkg.xml", midXml)] },
            new Dictionary<string, IReadOnlyList<(string, string)>> { ["net6.0"] = [("LeafPkg", "[1.0.0]")] });

        await File.WriteAllBytesAsync(Path.Combine(_feedDir, "LeafPkg.1.0.0.nupkg"), leafNupkg);
        await File.WriteAllBytesAsync(Path.Combine(_feedDir, "MidMetaPkg.1.0.0.nupkg"), midMetaNupkg);
        await File.WriteAllBytesAsync(Path.Combine(_feedDir, "MetaPkg.1.0.0.nupkg"), metaNupkg);
        await File.WriteAllBytesAsync(Path.Combine(_feedDir, "MidPkg.1.0.0.nupkg"), midNupkg);

        var resolvedMeta = await _resolver.ResolvePackageAsync("MetaPkg", nugetSource: _feedDir, targetFramework: "net8.0");
        resolvedMeta.PackageId.Should().Be("MetaPkg");
        resolvedMeta.DependencyAssemblyPaths.Should().Contain(p => Path.GetFileName(p) == "LeafPkg.dll");

        var resolvedMid = await _resolver.ResolvePackageAsync("MidPkg", nugetSource: _feedDir, targetFramework: "net8.0");
        resolvedMid.AssemblyPaths.Should().Contain(p => Path.GetFileName(p) == "MidPkg.dll");
        resolvedMid.DependencyAssemblyPaths.Should().Contain(p => Path.GetFileName(p) == "LeafPkg.dll");

        // Unlisted 2.0.0 must be skipped in favor of listed 1.0.0
        var v1Nupkg = BuildNupkgBytes(
            "ListedPkg", "1.0.0", "v1", null, null,
            new Dictionary<string, IReadOnlyList<(string, byte[])>> { ["net8.0"] = [("lib/net8.0/ListedPkg.dll", leafDll)] });
        var v2Nupkg = BuildNupkgBytes(
            "ListedPkg", "2.0.0", "v2 unlisted", null, null,
            new Dictionary<string, IReadOnlyList<(string, byte[])>> { ["net8.0"] = [("lib/net8.0/ListedPkg.dll", leafDll)] });

        using var unlistedServer = new LoopbackTestHttpServer(path =>
        {
            if (path == "/v3/index.json")
            {
                return (200, "application/json", """
                    {
                      "version": "3.0.0",
                      "resources": [
                        { "@id": "http://127.0.0.1:__PORT__/pkg/", "@type": "PackageBaseAddress/3.0.0" },
                        { "@id": "http://127.0.0.1:__PORT__/reg/", "@type": "RegistrationsBaseUrl/3.6.0" }
                      ]
                    }
                    """);
            }
            if (path == "/pkg/listedpkg/index.json")
            {
                return (200, "application/json", """{ "versions": ["1.0.0", "2.0.0"] }""");
            }
            if (path == "/reg/listedpkg/index.json")
            {
                return (200, "application/json", """
                    {
                      "items": [
                        {
                          "lower": "1.0.0",
                          "upper": "2.0.0",
                          "items": [
                            { "catalogEntry": { "id": "ListedPkg", "version": "1.0.0", "listed": true } },
                            { "catalogEntry": { "id": "ListedPkg", "version": "2.0.0", "listed": false } }
                          ]
                        }
                      ]
                    }
                    """);
            }
            if (path == "/pkg/listedpkg/1.0.0/listedpkg.1.0.0.nupkg")
            {
                return (200, "application/octet-stream", v1Nupkg);
            }
            if (path == "/pkg/listedpkg/2.0.0/listedpkg.2.0.0.nupkg")
            {
                return (200, "application/octet-stream", v2Nupkg);
            }
            return (404, "text/plain", Encoding.UTF8.GetBytes("Not found"));
        });

        var unlistedCfgDir = Path.Combine(_tempRoot, "cfg_unlisted");
        Directory.CreateDirectory(unlistedCfgDir);
        await File.WriteAllTextAsync(Path.Combine(unlistedCfgDir, "nuget.config"), $"""
            <configuration>
              <packageSources>
                <clear />
                <add key="loopback" value="{unlistedServer.IndexUrl}" allowInsecureConnections="true" />
              </packageSources>
            </configuration>
            """);

        var latestListed = await _resolver.ResolvePackageAsync("ListedPkg", workspaceDirectory: unlistedCfgDir);
        latestListed.Version.Should().Be("1.0.0");
    }

    [Fact]
    public async Task SearchPackagesAsync_SupportsOffsetPagination_AndPackageSourceMapping()
    {
        var psmDir = Path.Combine(_tempRoot, "psm_ws");
        var feedA = Path.Combine(psmDir, "feedA");
        var feedB = Path.Combine(psmDir, "feedB");
        Directory.CreateDirectory(feedA);
        Directory.CreateDirectory(feedB);

        var (dll, _) = CompileAssembly("Dummy", "1.0.0", "namespace D { public class C {} }");
        await File.WriteAllBytesAsync(Path.Combine(feedA, "Alpha.One.1.0.0.nupkg"), BuildNupkgBytes("Alpha.One", "1.0.0", "alpha one", null, null, new() { ["net8.0"] = [("lib/net8.0/Dummy.dll", dll)] }));
        await File.WriteAllBytesAsync(Path.Combine(feedA, "Alpha.Two.1.0.0.nupkg"), BuildNupkgBytes("Alpha.Two", "1.0.0", "alpha two", null, null, new() { ["net8.0"] = [("lib/net8.0/Dummy.dll", dll)] }));
        await File.WriteAllBytesAsync(Path.Combine(feedA, "Beta.Blocked.1.0.0.nupkg"), BuildNupkgBytes("Beta.Blocked", "1.0.0", "blocked in A", null, null, new() { ["net8.0"] = [("lib/net8.0/Dummy.dll", dll)] }));
        await File.WriteAllBytesAsync(Path.Combine(feedB, "Beta.Allowed.1.0.0.nupkg"), BuildNupkgBytes("Beta.Allowed", "1.0.0", "allowed in B", null, null, new() { ["net8.0"] = [("lib/net8.0/Dummy.dll", dll)] }));

        await File.WriteAllTextAsync(Path.Combine(psmDir, "nuget.config"), $"""
            <configuration>
              <packageSources>
                <clear />
                <add key="FeedA" value="{feedA}" />
                <add key="FeedB" value="{feedB}" />
              </packageSources>
              <packageSourceMapping>
                <packageSource key="FeedA">
                  <package pattern="Alpha.*" />
                </packageSource>
                <packageSource key="FeedB">
                  <package pattern="Beta.Allowed" />
                </packageSource>
              </packageSourceMapping>
            </configuration>
            """);

        // PackageSourceMapping filters out unmapped Beta.Blocked while keeping Alpha.* + Beta.Allowed
        var betaRes = await _resolver.SearchPackagesAsync(
            new PackageSearchRequest("Beta", WorkingDirectory: psmDir));
        betaRes.Results.Should().ContainSingle(r => r.Id == "Beta.Allowed");
        betaRes.Results.Should().NotContain(r => r.Id == "Beta.Blocked");

        // Offset + limit pagination
        var page1 = await _resolver.SearchPackagesAsync(
            new PackageSearchRequest("Alpha", Limit: 1, Offset: 0, WorkingDirectory: psmDir));
        var page2 = await _resolver.SearchPackagesAsync(
            new PackageSearchRequest("Alpha", Limit: 1, Offset: 1, WorkingDirectory: psmDir));
        page1.Results.Should().HaveCount(1);
        page1.Truncated.Should().BeTrue();
        page1.NextOffset.Should().Be(1);
        page2.Results.Should().HaveCount(1);
        page2.Results[0].Id.Should().NotBe(page1.Results[0].Id);
    }

    [Fact]
    public async Task AdHocCompilation_ILSpyDecompiler_And_RoslynTypeExplorer_Round2Fixes()
    {
        var code = """
            namespace MyAlpha.Core { public class Widget { } }
            namespace Alpha.Core
            {
                public class Widget { }
                public class Box<T> { public T? Value { get; set; } }
                public class Box<T1, T2> { }
                public interface IContainer<T> { void Add(T item); }
                public class Outer : IContainer<int>
                {
                    public class Nested
                    {
                        public int GetNestedValue() => 7;
                    }
                    internal class InternalSecret
                    {
                        internal int SecretCode() => 99;
                    }
                    void IContainer<int>.Add(int item) { }
                    public string Overloaded(int? value) => value?.ToString() ?? "";
                    public string Overloaded(ref int value) => value.ToString();
                    public int this[int index] => index * 2;
                }
            }
            """;

        var (dllBytes, _) = CompileAssembly("Round2Lib", "1.0.0", code);
        var pkgDir = Path.Combine(_tempRoot, "round2_pkg");
        Directory.CreateDirectory(pkgDir);
        var dllPath = Path.Combine(pkgDir, "Round2Lib.dll");
        await File.WriteAllBytesAsync(dllPath, dllBytes);

        var resolvedPkg = new ResolvedNuGetPackage("Round2Lib", "1.0.0", "net8.0", [dllPath], false);

        // 1. AdHocPackageCompilationFactory uses MetadataImportOptions.All (internal types/members visible)
        var explorer = new RoslynTypeExplorer();
        var internalRes = await explorer.ExploreTypeInPackageAsync(resolvedPkg, "Alpha.Core.Outer.InternalSecret", new ExploreOptions());
        internalRes.Should().NotBeNull();
        internalRes!.Members.Should().Contain(m => m.Name == "SecretCode");

        // Exact namespace boundary check: Alpha.Core.Widget must not pick MyAlpha.Core.Widget
        var exactWidget = await explorer.ExploreTypeInPackageAsync(resolvedPkg, "Alpha.Core.Widget", new ExploreOptions());
        exactWidget.Should().NotBeNull();
        exactWidget!.FullName.Should().Be("Alpha.Core.Widget");

        // Generic arity match
        var genericTwo = await explorer.ExploreTypeInPackageAsync(resolvedPkg, "Alpha.Core.Box`2", new ExploreOptions());
        genericTwo.Should().NotBeNull();
        genericTwo!.FullName.Should().Contain("Box");

        // 2. ILSpyDecompiler fixes
        var decompiler = new ILSpyDecompiler();

        // Primitive BCL types
        var primInt = await decompiler.DecompileAsync(null, new DecompileCriteria(Type: "System.Int32"));
        primInt.Should().NotBeNull();
        primInt!.Type.Should().Be("System.Int32");

        var primStr = await decompiler.DecompileAsync(null, new DecompileCriteria(Type: "System.String"));
        primStr.Should().NotBeNull();
        primStr!.Type.Should().Be("System.String");

        // Outer.Nested resolution in package
        var nestedDec = await decompiler.DecompileAsync(null, new DecompileCriteria(Type: "Alpha.Core.Outer.Nested", Package: resolvedPkg));
        nestedDec.Should().NotBeNull();
        nestedDec!.Source.Should().Contain("GetNestedValue");

        // Explicit generic interface method, nullable int?, ref int, and indexer Item
        var explicitIface = await decompiler.DecompileAsync(null, new DecompileCriteria(
            Type: "Alpha.Core.Outer",
            Member: "IContainer<int>.Add(int)",
            Package: resolvedPkg));
        explicitIface.Should().NotBeNull();
        explicitIface!.Source.Should().Contain("IContainer<int>.Add");

        var nullableOverload = await decompiler.DecompileAsync(null, new DecompileCriteria(
            Type: "Alpha.Core.Outer",
            Member: "M:Alpha.Core.Outer.Overloaded(System.Nullable{System.Int32})",
            Package: resolvedPkg));
        nullableOverload.Should().NotBeNull();
        nullableOverload!.Source.Should().Contain("int?");

        var refOverload = await decompiler.DecompileAsync(null, new DecompileCriteria(
            Type: "Alpha.Core.Outer",
            Member: "M:Alpha.Core.Outer.Overloaded(System.Int32@)",
            Package: resolvedPkg));
        refOverload.Should().NotBeNull();
        refOverload!.Source.Should().Contain("ref int");

        var indexerRes = await decompiler.DecompileAsync(null, new DecompileCriteria(
            Type: "Alpha.Core.Outer",
            Member: "Item",
            Package: resolvedPkg));
        indexerRes.Should().NotBeNull();

        // MapToImplementationAssembly must not misidentify an ancestor directory named 'ref'
        var ancestorRefPath = Path.Combine("C:", "repos", "ref", "MyProject", "bin", "Debug", "net10.0", "MyLib.dll");
        var mapped = ILSpyDecompiler.MapToImplementationAssemblyForTesting(ancestorRefPath);
        mapped.IsRefOnly.Should().BeFalse();
        mapped.Path.Should().Be(ancestorRefPath);
    }

    [Fact]
    public async Task RoslynApiSearchEngine_HandlesForwarders_AndIsolatesConcurrentScanCancellation()
    {
        var scanCacheDir = Path.Combine(_tempRoot, "scan_cache");
        var engine = new RoslynApiSearchEngine(scanCacheDir);

        // Compile a target, a forwarder facade referencing the target, then omit the target to simulate unresolved forwarder
        var (targetDll, _) = CompileAssembly("ForwardedTarget", "1.0.0", "namespace TargetNs { public class MissingFwdTarget {} }");
        var (facadeDll, _) = CompileAssembly(
            "FacadeLib",
            "1.0.0",
            "[assembly: System.Runtime.CompilerServices.TypeForwardedTo(typeof(TargetNs.MissingFwdTarget))]\nnamespace FacadeNs { public class RealClass { public void Ping() {} } }",
            [targetDll]);

        var pkgDir = Path.Combine(_tempRoot, "fwd_pkg");
        Directory.CreateDirectory(pkgDir);
        var facadePath = Path.Combine(pkgDir, "FacadeLib.dll");
        await File.WriteAllBytesAsync(facadePath, facadeDll);

        var facadePkg = new ResolvedNuGetPackage("FacadeLib", "1.0.0", "net8.0", [facadePath], false);

        // Must not poison cache or throw when a TypeForwardedTo cannot be resolved;
        // once dependency assembly is present, forwarded target must be discovered cleanly
        var first = await engine.SearchPackageAsync(facadePkg, new ApiSearchCriteria("*RealClass*"));
        first.Should().Contain(r => r.Name.Contains("RealClass", StringComparison.Ordinal));
        var second = await engine.SearchPackageAsync(facadePkg, new ApiSearchCriteria("*Ping*"));
        second.Should().Contain(r => r.Name.Contains("Ping", StringComparison.Ordinal));
        Directory.GetFiles(scanCacheDir).Should().BeEmpty("unresolved forwards must not poison disk cache");

        var targetPath = Path.Combine(pkgDir, "ForwardedTarget.dll");
        await File.WriteAllBytesAsync(targetPath, targetDll);
        var completeFacadePkg = new ResolvedNuGetPackage("FacadeLib", "1.0.0", "net8.0", [facadePath], false, DependencyAssemblyPaths: [targetPath]);
        var allComplete = await engine.SearchPackageAsync(completeFacadePkg, new ApiSearchCriteria("*"));
        var forwardedHits = await engine.SearchPackageAsync(completeFacadePkg, new ApiSearchCriteria("*MissingFwdTarget*"));
        forwardedHits.Should().Contain(r => r.Name.Contains("MissingFwdTarget", StringComparison.Ordinal), because: $"all hits were: {string.Join(", ", allComplete.Select(a => a.Name))}");

        // Concurrent caller cancellation isolation on _inFlightScans
        var (bigDll, _) = CompileAssembly("ConcurrentPkg", "1.0.0", "namespace ConcNs { public class Alpha { public void Run() {} } }");
        var concPath = Path.Combine(pkgDir, "ConcurrentPkg.dll");
        await File.WriteAllBytesAsync(concPath, bigDll);
        var concPkg = new ResolvedNuGetPackage("ConcurrentPkg", "1.0.0", "net8.0", [concPath], false);

        using var cancelledCts = new CancellationTokenSource();
        var t1 = engine.SearchPackageAsync(concPkg, new ApiSearchCriteria("*"), cancelledCts.Token);
        var t2 = engine.SearchPackageAsync(concPkg, new ApiSearchCriteria("Alpha"), CancellationToken.None);
        await cancelledCts.CancelAsync();

        try { await t1; } catch (OperationCanceledException) { }
        var res2 = await t2;
        res2.Should().Contain(r => r.Name == "ConcNs.Alpha");
    }

    [Fact]
    public async Task WorkspaceProjectInspector_Round2MsBuildEvaluationFixes()
    {
        var repo = Path.Combine(_tempRoot, "msbuild_repo");
        var nestedDir = Path.Combine(repo, "src", "MultiApp");
        var libDir = Path.Combine(repo, "src", "SharedLib");
        Directory.CreateDirectory(nestedDir);
        Directory.CreateDirectory(libDir);

        await File.WriteAllTextAsync(Path.Combine(repo, "Directory.Build.props"), """
            <Project>
              <PropertyGroup>
                <UseArtifactsOutput>true</UseArtifactsOutput>
                <ArtifactsPath>$(MSBuildThisFileDirectory)out-artifacts</ArtifactsPath>
                <SharedProp>yes</SharedProp>
              </PropertyGroup>
            </Project>
            """);

        // Sub-props using GetDirectoryNameOfFileAbove
        await File.WriteAllTextAsync(Path.Combine(repo, "src", "Directory.Build.props"), """
            <Project>
              <Import Project="$([MSBuild]::GetDirectoryNameOfFileAbove('$(MSBuildThisFileDirectory)..', 'Directory.Build.props'))\Directory.Build.props" />
              <PropertyGroup>
                <ChildFlag>false</ChildFlag>
              </PropertyGroup>
            </Project>
            """);

        // SharedLib opted out of Artifacts and NO ManagePackageVersionsCentrally => defaults to false
        var libProj = Path.Combine(libDir, "SharedLib.csproj");
        await File.WriteAllTextAsync(libProj, """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <TargetFramework>net8.0</TargetFramework>
                <UseArtifactsOutput>false</UseArtifactsOutput>
              </PropertyGroup>
              <ItemGroup>
                <PackageReference Include="LibDirectPkg" Version="1.0.0" />
              </ItemGroup>
            </Project>
            """);

        // Restore SharedLib in standard obj/ (verifying UseArtifactsOutput=false overrides parent ArtifactsPath)
        Directory.CreateDirectory(Path.Combine(libDir, "obj"));
        await File.WriteAllTextAsync(Path.Combine(libDir, "obj", "project.assets.json"), "{}");

        // MultiApp references SharedLib and tests Choose/When/Otherwise, unary !, empty == '', conditional Version, per-TFM ItemGroups
        await File.WriteAllTextAsync(Path.Combine(repo, "Directory.Packages.props"), """
            <Project>
              <PropertyGroup><ManagePackageVersionsCentrally>true</ManagePackageVersionsCentrally></PropertyGroup>
              <ItemGroup>
                <PackageVersion Include="Net8OnlyPkg" Version="8.0.1" />
                <PackageVersion Include="Net9OnlyPkg" Version="9.0.1" />
              </ItemGroup>
            </Project>
            """);

        var appProj = Path.Combine(nestedDir, "MultiApp.csproj");
        await File.WriteAllTextAsync(appProj, """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <TargetFrameworks>net8.0;net9.0</TargetFrameworks>
                <UseArtifactsOutput>false</UseArtifactsOutput>
              </PropertyGroup>
              <Choose>
                <When Condition="!$(ChildFlag) and $(MissingProp) == ''">
                  <ItemGroup>
                    <PackageReference Include="ChooseMatchedPkg" Version="2.0.0" />
                  </ItemGroup>
                </When>
                <Otherwise>
                  <ItemGroup>
                    <PackageReference Include="ChooseSkippedPkg" Version="9.9.9" />
                  </ItemGroup>
                </Otherwise>
              </Choose>
              <ItemGroup Condition="'$(TargetFramework)' == 'net8.0'">
                <PackageReference Include="Net8OnlyPkg" />
              </ItemGroup>
              <ItemGroup Condition="'$(TargetFramework)' == 'net9.0'">
                <PackageReference Include="Net9OnlyPkg" />
              </ItemGroup>
              <ItemGroup>
                <PackageReference Include="CondChildPkg">
                  <Version Condition="'$(TargetFramework)' == 'net9.0'">3.1.0</Version>
                </PackageReference>
              </ItemGroup>
              <ItemGroup>
                <ProjectReference Include="..\SharedLib\SharedLib.csproj" />
              </ItemGroup>
            </Project>
            """);

        // Inspecting single appProj follows ProjectReference to SharedLib
        var meta = WorkspaceProjectInspector.Inspect(appProj, nestedDir, msbuildDiagnostics: ["error NETSDK1064: Unable to find package Foo"]);
        meta.ProjectFiles.Should().HaveCount(2);
        meta.TargetFrameworks.Should().Contain(["net8.0", "net9.0"]);
        meta.PackageReferences.Should().Contain(p => p.PackageId == "ChooseMatchedPkg" && p.Version == "2.0.0");
        meta.PackageReferences.Should().NotContain(p => p.PackageId == "ChooseSkippedPkg");
        meta.PackageReferences.Should().Contain(p => p.PackageId == "Net8OnlyPkg" && p.Version == "8.0.1");
        meta.PackageReferences.Should().Contain(p => p.PackageId == "Net9OnlyPkg" && p.Version == "9.0.1");
        meta.PackageReferences.Should().Contain(p => p.PackageId == "CondChildPkg" && p.Version == "3.1.0");
        meta.PackageReferences.Should().Contain(p => p.PackageId == "LibDirectPkg" && p.Version == "1.0.0");
        meta.AssetsFilePaths.Should().Contain(p => p.EndsWith(Path.Combine("SharedLib", "obj", "project.assets.json"), StringComparison.OrdinalIgnoreCase));
        meta.RestoreInfo.IsRestored.Should().BeFalse();
        meta.RestoreInfo.Diagnostics.Should().Contain(d => d.Contains("NETSDK1064", StringComparison.OrdinalIgnoreCase));

        // Standalone Directory.Packages.props without ManagePackageVersionsCentrally=true defaults CPM to OFF
        var noTrueCpmDir = Path.Combine(_tempRoot, "no_true_cpm");
        Directory.CreateDirectory(noTrueCpmDir);
        await File.WriteAllTextAsync(Path.Combine(noTrueCpmDir, "Directory.Packages.props"), """
            <Project>
              <ItemGroup>
                <PackageVersion Include="ShouldStayDisabled" Version="1.0.0" />
              </ItemGroup>
            </Project>
            """);
        var noTrueCpmMeta = WorkspaceProjectInspector.Inspect(null, noTrueCpmDir);
        noTrueCpmMeta.CentralPackageVersions.Should().BeEmpty();
    }

    [Fact]
    public async Task RoslynSolutionWorkspace_Dispose_And_Snapshot_And_Locator_Ordering_Fixes()
    {
        // 1. Dispose unblocks GetCurrentSnapshotAsync immediately with ObjectDisposedException
        var ws = new RoslynSolutionWorkspace(Path.Combine(_tempRoot, "NonExistent.sln"));
        var waitTask = ws.GetCurrentSnapshotAsync(CancellationToken.None);
        ws.Dispose();
        var act = async () => await waitTask.WaitAsync(TimeSpan.FromSeconds(2));
        await act.Should().ThrowAsync<ObjectDisposedException>();

        // 2. RoslynWorkspaceSnapshot.GetCompilationAsync honors caller CancellationToken on in-flight compilation
        using var adhoc = new AdhocWorkspace();
        var projId = ProjectId.CreateNewId();
        var sln = adhoc.CurrentSolution.AddProject(ProjectInfo.Create(projId, VersionStamp.Create(), "TestProj", "TestProj", LanguageNames.CSharp));
        var pendingTcs = new TaskCompletionSource<Compilation?>();
        var cache = new ConcurrentDictionary<ProjectId, Task<Compilation?>>();
        cache[projId] = pendingTcs.Task;
        var snapshot = new RoslynWorkspaceSnapshot(sln, Path.Combine(_tempRoot, "Test.sln"), 1, isStale: false, restoreInfo: null, projectMetadata: null, compilationCache: cache);
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();
        Func<Task> cancelledComp = () => snapshot.GetCompilationAsync(projId, cts.Token);
        await cancelledComp.Should().ThrowAsync<OperationCanceledException>();

        // 3. RoslynLocator.OrderSdkVersionDirectories handles trailing slashes, invalid 4th segments, lower before higher majors, and numeric prerelease
        var ordered = RoslynLocator.OrderSdkVersionDirectories(
            [
                "/sdk/11.0.100/",
                "/sdk/9.0.200/",
                "/sdk/10.0.100-preview.2/",
                "/sdk/10.0.100-preview.10/",
                "/sdk/10.0.100.1/",
                "/sdk/10.0.100.bad/"
            ],
            preferredMajor: 10).ToList();

        ordered[0].Should().Be("/sdk/10.0.100.1/");
        ordered[1].Should().Be("/sdk/10.0.100-preview.10/");
        ordered[2].Should().Be("/sdk/10.0.100-preview.2/");
        ordered[3].Should().Be("/sdk/9.0.200/");
        ordered[4].Should().Be("/sdk/11.0.100/");
        ordered[5].Should().Be("/sdk/10.0.100.bad/");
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
        string? readmeContent,
        string? readmePath) =>
        BuildNupkgBytes(id, version, description, readmeContent, readmePath, new());

    private static byte[] BuildNupkgBytes(
        string id,
        string version,
        string description,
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
            using (var w = new StreamWriter(nuspecEntry.Open(), new UTF8Encoding(false)))
            {
                w.Write(sb.ToString());
            }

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

    private sealed class LoopbackTestHttpServer : IDisposable
    {
        private readonly TcpListener _listener;
        private readonly Func<string, (int Status, string ContentType, object Body)> _handler;
        private readonly CancellationTokenSource _cts = new();
        private readonly Task _acceptLoop;

        public int Port { get; }
        public string IndexUrl => $"http://127.0.0.1:{Port}/v3/index.json";

        public LoopbackTestHttpServer(Func<string, (int Status, string ContentType, object Body)> handler)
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

                var (status, contentType, rawBody) = _handler(path);
                byte[] body = rawBody switch
                {
                    byte[] bytes => bytes,
                    string str => Encoding.UTF8.GetBytes(
                        contentType == "application/json"
                            ? str.Replace("__PORT__", Port.ToString(CultureInfo.InvariantCulture), StringComparison.Ordinal)
                            : str),
                    _ => []
                };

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
