using AwesomeAssertions;
using Pmad.CSharpNav.Application.Exceptions;
using Pmad.CSharpNav.Application.Ports;
using Pmad.CSharpNav.Application.Queries;
using Pmad.CSharpNav.Application.Tests.Fakes;
using Pmad.CSharpNav.Contracts;
using Pmad.CSharpNav.Domain;

namespace Pmad.CSharpNav.Application.Tests;

public sealed class FakeAssemblyDecompiler : IAssemblyDecompiler
{
    public DecompiledSource? Result { get; set; }
    public DecompileCriteria? LastCriteria { get; private set; }
    public IWorkspaceSnapshot? LastSnapshot { get; private set; }

    public Task<DecompiledSource?> DecompileAsync(
        IWorkspaceSnapshot? snapshot,
        DecompileCriteria criteria,
        CancellationToken ct = default)
    {
        LastSnapshot = snapshot;
        LastCriteria = criteria;
        return Task.FromResult(Result);
    }
}

public sealed class PackageHandlerTests
{
    private readonly FakeSolutionWorkspace _workspace = new();
    private readonly FakeNuGetPackageResolver _resolver = new();
    private readonly FakeApiSearchEngine _searchEngine = new();
    private readonly FakeTypeExplorer _explorer = new();
    private readonly FakeAssemblyDecompiler _decompiler = new();

    [Fact]
    public async Task SearchPackagesHandler_ValidatesQueryAndSortBy_AndDelegates()
    {
        var handler = new SearchPackagesHandler(_resolver);

        var emptyAct = () => handler.HandleAsync(new PackageSearchRequest("  "));
        (await emptyAct.Should().ThrowAsync<NavException>()).Which.Code.Should().Be("INVALID_REQUEST");

        var badSortAct = () => handler.HandleAsync(new PackageSearchRequest("polly", SortBy: "rating"));
        (await badSortAct.Should().ThrowAsync<NavException>()).Which.Code.Should().Be("INVALID_REQUEST");

        _resolver.SearchResponse = new PackageSearchResponse("polly", 1, 0, 20, false, []);
        var res = await handler.HandleAsync(new PackageSearchRequest("polly", SortBy: "Downloads"));
        res.Query.Should().Be("polly");
        _resolver.LastSearchRequest!.SortBy.Should().Be("downloads");
    }

    [Fact]
    public async Task GetPackageReadmeHandler_UsesTryGetCurrentSnapshot_AndValidatesSpec()
    {
        _workspace.ReturnNullCurrentSnapshot = true;
        var handler = new GetPackageReadmeHandler(_workspace, _resolver);

        var emptyAct = () => handler.HandleAsync(new PackageReadmeRequest(" "));
        (await emptyAct.Should().ThrowAsync<NavException>()).Which.Code.Should().Be("INVALID_PACKAGE_SPEC");

        var res = await handler.HandleAsync(new PackageReadmeRequest("Polly@8.4.2"));
        res.Found.Should().BeTrue();
        _resolver.LastSnapshot.Should().BeNull();
    }

    [Fact]
    public async Task SearchApiHandler_WithPackage_DefaultsPatternToWildcard_AndValidatesConflicts()
    {
        _workspace.ReturnNullCurrentSnapshot = true;
        var handler = new SearchApiHandler(_workspace, _searchEngine, _resolver);

        var projConflict = () => handler.HandleAsync(new SearchApiRequest(Package: "Polly", Project: "MyApp"));
        (await projConflict.Should().ThrowAsync<NavException>()).Which.Code.Should().Be("INVALID_REQUEST");

        var sourceConflict = () => handler.HandleAsync(new SearchApiRequest(Package: "Polly", Scope: "source"));
        (await sourceConflict.Should().ThrowAsync<NavException>()).Which.Code.Should().Be("INVALID_REQUEST");

        var solutionConflict = () => handler.HandleAsync(new SearchApiRequest(Package: "Polly", Scope: "solution"));
        (await solutionConflict.Should().ThrowAsync<NavException>()).Which.Code.Should().Be("INVALID_REQUEST");

        _resolver.ResolvedPackage = new ResolvedNuGetPackage("Polly", "8.4.2", "net8.0", ["Polly.dll"], false);
        _searchEngine.SearchResults.Add(new ApiDefinition("Polly.ResiliencePipeline", SymbolKind.Class, "class ResiliencePipeline", null, "Polly.Core", true));

        var res = await handler.HandleAsync(new SearchApiRequest(Package: "Polly@8.4.2", Scope: "Polly.Core"));
        res.PackageId.Should().Be("Polly");
        res.PackageVersion.Should().Be("8.4.2");
        res.TargetFramework.Should().Be("net8.0");
        res.Scope.Should().Be("package:Polly@8.4.2");
        res.Query.Should().Be("*");
        _searchEngine.LastCriteria!.Pattern.Should().Be("*");
        _searchEngine.LastCriteria.Assembly.Should().Be("Polly.Core");
        _resolver.LastSnapshot.Should().BeNull();
    }

    [Fact]
    public async Task ExploreTypeHandler_WithPackage_ValidatesArguments_AndMapsPackageMetadata()
    {
        _workspace.ReturnNullCurrentSnapshot = true;
        var handler = new ExploreTypeHandler(_workspace, _explorer, _resolver);

        var fileConflict = () => handler.HandleAsync(new ExploreTypeRequest(Package: "MediatR", File: "Foo.cs", Type: "IMediator"));
        (await fileConflict.Should().ThrowAsync<NavException>()).Which.Code.Should().Be("INVALID_REQUEST");

        var missingType = () => handler.HandleAsync(new ExploreTypeRequest(Package: "MediatR"));
        (await missingType.Should().ThrowAsync<NavException>()).Which.Code.Should().Be("INVALID_REQUEST");

        _resolver.ResolvedPackage = new ResolvedNuGetPackage("MediatR", "12.4.1", "net8.0", ["MediatR.dll"], false);
        _explorer.ExplorationResult = null;

        var notFound = () => handler.HandleAsync(new ExploreTypeRequest(Package: "MediatR@12.4.1", Type: "MissingType"));
        (await notFound.Should().ThrowAsync<NavException>()).Which.Code.Should().Be("TYPE_NOT_FOUND");

        _explorer.ExplorationResult = new TypeExplorationResult(
            "IMediator",
            "MediatR.IMediator",
            SymbolKind.Interface,
            Accessibility.Public,
            [],
            null,
            [],
            null,
            []);

        var res = await handler.HandleAsync(new ExploreTypeRequest(Package: "MediatR@12.4.1", Type: "IMediator"));
        res.PackageId.Should().Be("MediatR");
        res.PackageVersion.Should().Be("12.4.1");
        res.TargetFramework.Should().Be("net8.0");
        res.SnapshotVersion.Should().BeNull();
    }

    [Fact]
    public async Task DecompileMemberHandler_WithPackage_ValidatesArguments_AndMapsPackageMetadata()
    {
        _workspace.ReturnNullCurrentSnapshot = true;
        var handler = new DecompileMemberHandler(_workspace, _decompiler, _resolver);

        var fileConflict = () => handler.HandleAsync(new DecompileRequest(Package: "Polly", File: "Foo.cs", Type: "Policy"));
        (await fileConflict.Should().ThrowAsync<NavException>()).Which.Code.Should().Be("INVALID_REQUEST");

        var missingTarget = () => handler.HandleAsync(new DecompileRequest(Package: "Polly"));
        (await missingTarget.Should().ThrowAsync<NavException>()).Which.Code.Should().Be("INVALID_REQUEST");

        _resolver.ResolvedPackage = new ResolvedNuGetPackage("Polly", "8.4.2", "net8.0", ["Polly.dll"], false);
        _decompiler.Result = null;

        var notFound = () => handler.HandleAsync(new DecompileRequest(Package: "Polly@8.4.2", Type: "MissingType"));
        (await notFound.Should().ThrowAsync<NavException>()).Which.Code.Should().Be("TYPE_NOT_FOUND");

        _decompiler.Result = new DecompiledSource("Polly.Core", "Polly.ResiliencePipeline", "Execute", "CSharp10", "public void Execute() {}");
        var res = await handler.HandleAsync(new DecompileRequest(Package: "Polly@8.4.2", Symbol: "Polly.ResiliencePipeline.Execute"));
        res.PackageId.Should().Be("Polly");
        res.PackageVersion.Should().Be("8.4.2");
        res.TargetFramework.Should().Be("net8.0");
        _decompiler.LastSnapshot.Should().BeNull();
        _decompiler.LastCriteria!.Package.Should().Be(_resolver.ResolvedPackage);
    }

    [Fact]
    public async Task DecompileMemberHandler_FallsBackOfflineToNuGetPackages_AndReportsUnrestoredDiagnosticsOnMiss()
    {
        var snap = new FakeWorkspaceSnapshot
        {
            RestoreInfo = new WorkspaceRestoreInfo(false, 2, 1, ["App.Core"], [])
        };
        _workspace.Snapshot = snap;
        _resolver.GlobalPackagesDirectory = "/cache/nuget";
        _resolver.FallbackPackages.Add(new ResolvedNuGetPackage(
            "Newtonsoft.Json",
            "13.0.3",
            "net8.0",
            ["/cache/nuget/newtonsoft.json/13.0.3/lib/net8.0/Newtonsoft.Json.dll"],
            false,
            ResolutionSource: "workspace",
            NuGetPackagesPath: "/cache/nuget"));

        var decompiler = new FallbackOnlyDecompiler(
            new DecompiledSource("Newtonsoft.Json", "Newtonsoft.Json.JsonConvert", null, "CSharp10", "public static class JsonConvert {}"));
        var handler = new DecompileMemberHandler(_workspace, decompiler, _resolver);

        var ok = await handler.HandleAsync(new DecompileRequest(Assembly: "Newtonsoft.Json", Type: "Newtonsoft.Json.JsonConvert"));
        ok.PackageId.Should().Be("Newtonsoft.Json");
        ok.PackageVersion.Should().Be("13.0.3");
        ok.PackageVersionSource.Should().Be("workspace");

        // Now simulate miss inside cached package on unrestored workspace
        var failingDecompiler = new FallbackOnlyDecompiler(null);
        var failingHandler = new DecompileMemberHandler(_workspace, failingDecompiler, _resolver);
        var act = () => failingHandler.HandleAsync(new DecompileRequest(Assembly: "Newtonsoft.Json", Type: "MissingType"));
        var ex = (await act.Should().ThrowAsync<NavException>()).Which;
        ex.Code.Should().Be("DECOMPILATION_FAILED");
        ex.WorkspaceRestored.Should().BeFalse();
        ex.NuGetPackagesPath.Should().Be("/cache/nuget");
        ex.Hint.Should().Contain("dotnet restore").And.Contain("--package Newtonsoft.Json");
        ex.Message.Should().Contain("not restored").And.Contain("Newtonsoft.Json@13.0.3");
    }

    [Fact]
    public async Task ExploreTypeHandler_FallsBackOfflineToNuGetPackages_AndReportsUnrestoredDiagnosticsOnMiss()
    {
        var snap = new FakeWorkspaceSnapshot
        {
            RestoreInfo = new WorkspaceRestoreInfo(false, 1, 1, ["App"], [])
        };
        _workspace.Snapshot = snap;
        _resolver.GlobalPackagesDirectory = "/cache/nuget";
        _resolver.FallbackPackages.Add(new ResolvedNuGetPackage(
            "Dapper",
            "2.1.35",
            "net8.0",
            ["/cache/nuget/dapper/2.1.35/lib/net8.0/Dapper.dll"],
            false,
            ResolutionSource: "cache-latest",
            NuGetPackagesPath: "/cache/nuget"));

        _explorer.ExplorationResult = null;
        _explorer.PackageExplorationResult = new TypeExplorationResult(
            "SqlMapper",
            "Dapper.SqlMapper",
            SymbolKind.Class,
            Accessibility.Public,
            [],
            null,
            [],
            null,
            []);

        var handler = new ExploreTypeHandler(_workspace, _explorer, _resolver);
        var ok = await handler.HandleAsync(new ExploreTypeRequest(Type: "Dapper.SqlMapper", Assembly: "Dapper"));
        ok.PackageId.Should().Be("Dapper");
        ok.PackageVersion.Should().Be("2.1.35");
        ok.PackageVersionSource.Should().Be("cache-latest");

        // Miss when neither package nor runtime has the type
        _explorer.PackageExplorationResult = null;
        _resolver.FallbackPackages.Clear();
        var act = () => handler.HandleAsync(new ExploreTypeRequest(Type: "Missing.Type", Assembly: "MissingPkg"));
        var ex = (await act.Should().ThrowAsync<NavException>()).Which;
        ex.Code.Should().Be("TYPE_NOT_FOUND");
        ex.WorkspaceRestored.Should().BeFalse();
        ex.NuGetPackagesPath.Should().Be("/cache/nuget");
        ex.Message.Should().Contain("/cache/nuget").And.Contain("MissingPkg");
    }

    [Fact]
    public async Task SearchApiHandler_FallsBackOffline_AndPopulatesUnrestoredHintWhenEmpty()
    {
        var snap = new FakeWorkspaceSnapshot
        {
            RestoreInfo = new WorkspaceRestoreInfo(false, 1, 1, ["App"], [])
        };
        _workspace.Snapshot = snap;
        _resolver.GlobalPackagesDirectory = "/cache/nuget";

        var handler = new SearchApiHandler(_workspace, _searchEngine, _resolver);
        var emptyRes = await handler.HandleAsync(new SearchApiRequest(Pattern: "MissingApi", Assembly: "MissingPkg"));
        emptyRes.WorkspaceRestored.Should().BeFalse();
        emptyRes.NuGetPackagesPath.Should().Be("/cache/nuget");
        emptyRes.Hint.Should().Contain("dotnet restore").And.Contain("--package MissingPkg");

        _resolver.FallbackPackages.Add(new ResolvedNuGetPackage(
            "Dapper",
            "2.1.35",
            "net8.0",
            ["/cache/nuget/dapper/2.1.35/lib/net8.0/Dapper.dll"],
            false,
            ResolutionSource: "workspace",
            NuGetPackagesPath: "/cache/nuget"));
        _searchEngine.PackageSearchResults =
        [
            new ApiDefinition("Dapper.SqlMapper", SymbolKind.Class, "class SqlMapper", null, "Dapper", true)
        ];

        var hit = await handler.HandleAsync(new SearchApiRequest(Pattern: "SqlMapper", Assembly: "Dapper"));
        hit.PackageId.Should().Be("Dapper");
        hit.PackageVersion.Should().Be("2.1.35");
        hit.Results.Should().ContainSingle();
    }

    [Fact]
    public async Task FindDefinitionHandler_ReportsUnrestoredDiagnostic_WhenSymbolNotFound()
    {
        _workspace.Snapshot = new FakeWorkspaceSnapshot
        {
            RestoreInfo = new WorkspaceRestoreInfo(false, 2, 1, ["App"], [])
        };
        var handler = new FindDefinitionHandler(_workspace, new EmptyDefinitionFinder());
        var act = () => handler.HandleAsync(new FindDefinitionRequest(Symbol: "MissingPkg.MissingType"));
        var ex = (await act.Should().ThrowAsync<NavException>()).Which;
        ex.Code.Should().Be("SYMBOL_NOT_FOUND");
        ex.WorkspaceRestored.Should().BeFalse();
        ex.Hint.Should().Contain("dotnet restore").And.Contain("--package");
        ex.Message.Should().Contain("not restored");
    }

    [Fact]
    public async Task Handlers_RejectPackageVersionOrNuGetSourceWithoutPackage()
    {
        var searchHandler = new SearchApiHandler(_workspace, _searchEngine, _resolver);
        var exploreHandler = new ExploreTypeHandler(_workspace, _explorer, _resolver);
        var decompileHandler = new DecompileMemberHandler(_workspace, _decompiler, _resolver);

        Func<Task> s1 = () => searchHandler.HandleAsync(new SearchApiRequest(Pattern: "Foo", PackageVersion: "1.0.0"));
        (await s1.Should().ThrowAsync<NavException>()).Which.Code.Should().Be("INVALID_REQUEST");
        Func<Task> s2 = () => searchHandler.HandleAsync(new SearchApiRequest(Pattern: "Foo", NuGetSource: "./feed"));
        (await s2.Should().ThrowAsync<NavException>()).Which.Code.Should().Be("INVALID_REQUEST");

        Func<Task> e1 = () => exploreHandler.HandleAsync(new ExploreTypeRequest(Type: "Foo", PackageVersion: "1.0.0"));
        (await e1.Should().ThrowAsync<NavException>()).Which.Code.Should().Be("INVALID_REQUEST");
        Func<Task> e2 = () => exploreHandler.HandleAsync(new ExploreTypeRequest(Type: "Foo", NuGetSource: "./feed"));
        (await e2.Should().ThrowAsync<NavException>()).Which.Code.Should().Be("INVALID_REQUEST");

        Func<Task> d1 = () => decompileHandler.HandleAsync(new DecompileRequest(Type: "Foo", PackageVersion: "1.0.0"));
        (await d1.Should().ThrowAsync<NavException>()).Which.Code.Should().Be("INVALID_REQUEST");
        Func<Task> d2 = () => decompileHandler.HandleAsync(new DecompileRequest(Type: "Foo", NuGetSource: "./feed"));
        (await d2.Should().ThrowAsync<NavException>()).Which.Code.Should().Be("INVALID_REQUEST");
    }

    [Fact]
    public async Task SearchApiHandler_WithAssembly_WorksStandaloneWithoutSolution()
    {
        _workspace.ReturnNullCurrentSnapshot = true;
        _resolver.FallbackPackages.Add(new ResolvedNuGetPackage(
            "OfflineLib",
            "1.4.2",
            "net8.0",
            ["/cache/nuget/offlinelib/1.4.2/lib/net8.0/OfflineLib.dll"],
            false,
            ResolutionSource: "cache-latest"));
        _searchEngine.PackageSearchResults =
        [
            new ApiDefinition("OfflineLib.OfflineService", SymbolKind.Class, "class OfflineService", null, "OfflineLib", true)
        ];

        var handler = new SearchApiHandler(_workspace, _searchEngine, _resolver);
        var res = await handler.HandleAsync(new SearchApiRequest(Pattern: "*", Assembly: "OfflineLib"));

        res.PackageId.Should().Be("OfflineLib");
        res.PackageVersion.Should().Be("1.4.2");
        res.SnapshotVersion.Should().BeNull();
        res.Results.Should().ContainSingle(r => r.Name == "OfflineLib.OfflineService");
    }

    [Fact]
    public async Task FindHandlers_PopulateNuGetPackagesPath_AndHandleZeroMissingAssetsCount()
    {
        _workspace.Snapshot = new FakeWorkspaceSnapshot
        {
            RestoreInfo = new WorkspaceRestoreInfo(false, 2, 0, [], ["NETSDK1004: project.assets.json error"])
        };
        _resolver.GlobalPackagesDirectory = "/custom/nuget/cache";

        var defHandler = new FindDefinitionHandler(_workspace, new EmptyDefinitionFinder(), _resolver);
        Func<Task> defAct = () => defHandler.HandleAsync(new FindDefinitionRequest(Symbol: "Missing.Sym"));
        var defEx = (await defAct.Should().ThrowAsync<NavException>()).Which;
        defEx.NuGetPackagesPath.Should().Be("/custom/nuget/cache");
        defEx.Message.Should().NotContain("0 of 2 project(s) missing").And.Contain("restore is incomplete");

        var refHandler = new FindReferencesHandler(_workspace, new EmptyReferenceFinder(), _resolver);
        Func<Task> refAct = () => refHandler.HandleAsync(new FindReferencesRequest(Symbol: "Missing.Sym"));
        var refEx = (await refAct.Should().ThrowAsync<NavException>()).Which;
        refEx.NuGetPackagesPath.Should().Be("/custom/nuget/cache");

        var implHandler = new FindImplementationsHandler(_workspace, new EmptyImplementationFinder(), _resolver);
        Func<Task> implAct = () => implHandler.HandleAsync(new FindImplementationsRequest(Symbol: "Missing.Sym"));
        var implEx = (await implAct.Should().ThrowAsync<NavException>()).Which;
        implEx.NuGetPackagesPath.Should().Be("/custom/nuget/cache");
    }

    private sealed class EmptyReferenceFinder : IReferenceFinder
    {
        public Task<SymbolResolutionResult?> ResolveSymbolAtLocationAsync(IWorkspaceSnapshot snapshot, string filePath, int line, int column, CancellationToken ct = default) =>
            Task.FromResult<SymbolResolutionResult?>(null);

        public Task<IReadOnlyList<SymbolResolutionResult>> ResolveSymbolsByNameAsync(IWorkspaceSnapshot snapshot, string symbolName, CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<SymbolResolutionResult>>([]);

        public Task<IReadOnlyList<ReferenceLocation>> FindReferencesAsync(IWorkspaceSnapshot snapshot, SymbolIdentifier target, ReferenceSearchOptions options, CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<ReferenceLocation>>([]);
    }

    private sealed class EmptyImplementationFinder : IImplementationFinder
    {
        public Task<SymbolResolutionResult?> ResolveSymbolAtLocationAsync(IWorkspaceSnapshot snapshot, string filePath, int line, int column, CancellationToken ct = default) =>
            Task.FromResult<SymbolResolutionResult?>(null);

        public Task<IReadOnlyList<SymbolResolutionResult>> ResolveSymbolsByNameAsync(IWorkspaceSnapshot snapshot, string symbolName, CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<SymbolResolutionResult>>([]);

        public Task<IReadOnlyList<ImplementationLocation>> FindImplementationsAsync(IWorkspaceSnapshot snapshot, SymbolIdentifier target, ImplementationSearchOptions options, CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<ImplementationLocation>>([]);
    }

    private sealed class EmptyDefinitionFinder : IDefinitionFinder
    {
        public Task<SymbolResolutionResult?> ResolveSymbolAtLocationAsync(IWorkspaceSnapshot snapshot, string filePath, int line, int column, CancellationToken ct = default) =>
            Task.FromResult<SymbolResolutionResult?>(null);

        public Task<IReadOnlyList<SymbolResolutionResult>> ResolveSymbolsByNameAsync(IWorkspaceSnapshot snapshot, string symbolName, CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<SymbolResolutionResult>>([]);

        public Task<IReadOnlyList<DefinitionLocation>> FindDefinitionsAsync(IWorkspaceSnapshot snapshot, SymbolIdentifier target, DefinitionSearchOptions options, CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<DefinitionLocation>>([]);
    }

    private sealed class FallbackOnlyDecompiler : IAssemblyDecompiler
    {
        private readonly DecompiledSource? _packageResult;

        public FallbackOnlyDecompiler(DecompiledSource? packageResult) => _packageResult = packageResult;

        public Task<DecompiledSource?> DecompileAsync(IWorkspaceSnapshot? snapshot, DecompileCriteria criteria, CancellationToken ct = default)
        {
            if (criteria.Package != null)
            {
                return Task.FromResult(_packageResult);
            }
            return Task.FromResult<DecompiledSource?>(null);
        }
    }

    private sealed class RestoreRequiredDecompiler : IAssemblyDecompiler
    {
        public Task<DecompiledSource?> DecompileAsync(IWorkspaceSnapshot? snapshot, DecompileCriteria criteria, CancellationToken ct = default)
        {
            if (criteria.Package != null)
            {
                return Task.FromResult<DecompiledSource?>(null);
            }
            throw new NavException("NUGET_RESTORE_REQUIRED", "Referenced assembly 'MissingPkg' was not found on disk.");
        }
    }

    private sealed class FailingSnapshotWorkspace(Exception exceptionToThrow) : ISolutionWorkspace
    {
        public string State => "loading";
        public IWorkspaceSnapshot? TryGetCurrentSnapshot() => null;
        public WorkspaceRestoreInfo? GetRestoreInfo() => null;
        public Task<IWorkspaceSnapshot> GetCurrentSnapshotAsync(CancellationToken ct = default) => Task.FromException<IWorkspaceSnapshot>(exceptionToThrow);
        public Task<IWorkspaceSnapshot> SyncDocumentAsync(string filePath, string? content = null, CancellationToken ct = default) => throw new NotSupportedException();
        public Task ReloadSolutionAsync(CancellationToken ct = default) => Task.CompletedTask;
        public Task<WorkspaceStatusResponse> GetStatusAsync(CancellationToken ct = default) => throw new NotSupportedException();
    }

    [Fact]
    public async Task ExploreAndDecompileHandlers_PreserveNonStandaloneWorkspaceFailure_AndRestoreRequiredCode()
    {
        var loadingWs = new FailingSnapshotWorkspace(new NavException("WORKSPACE_LOADING", "Workspace is currently loading."));
        var exploreHandler = new ExploreTypeHandler(loadingWs, _explorer, _resolver);
        Func<Task> exploreAct = () => exploreHandler.HandleAsync(new ExploreTypeRequest(Type: "Missing.CustomType"));
        (await exploreAct.Should().ThrowAsync<NavException>()).Which.Code.Should().Be("WORKSPACE_LOADING");

        var decompileHandler = new DecompileMemberHandler(loadingWs, _decompiler, _resolver);
        Func<Task> decompileAct = () => decompileHandler.HandleAsync(new DecompileRequest(Type: "Missing.CustomType"));
        (await decompileAct.Should().ThrowAsync<NavException>()).Which.Code.Should().Be("WORKSPACE_LOADING");

        // Preserve NUGET_RESTORE_REQUIRED when offline fallback misses
        _workspace.Snapshot = new FakeWorkspaceSnapshot
        {
            RestoreInfo = new WorkspaceRestoreInfo(false, 1, 1, ["App"], [])
        };
        _resolver.GlobalPackagesDirectory = "/cache/nuget";
        var restoreHandler = new DecompileMemberHandler(_workspace, new RestoreRequiredDecompiler(), _resolver);
        Func<Task> restoreAct = () => restoreHandler.HandleAsync(new DecompileRequest(Assembly: "MissingPkg", Type: "MissingPkg.Client"));
        var restoreEx = (await restoreAct.Should().ThrowAsync<NavException>()).Which;
        restoreEx.Code.Should().Be("NUGET_RESTORE_REQUIRED");
        restoreEx.WorkspaceRestored.Should().BeFalse();

        // Include --member in TYPE_NOT_FOUND target description for --package
        _resolver.ResolvedPackage = new ResolvedNuGetPackage("Polly", "8.4.2", "net8.0", ["Polly.dll"], false);
        _decompiler.Result = null;
        Func<Task> memberMissAct = () => new DecompileMemberHandler(_workspace, _decompiler, _resolver)
            .HandleAsync(new DecompileRequest(Package: "Polly@8.4.2", Type: "Polly.ResiliencePipeline", Member: "MissingMethod"));
        (await memberMissAct.Should().ThrowAsync<NavException>()).Which.Message.Should().Contain("Polly.ResiliencePipeline.MissingMethod");
    }

    [Fact]
    public async Task SearchApiHandler_EmitsUnrestoredDiagnostics_WithoutPackageResolver_AndIncludesSearchedCandidates()
    {
        _workspace.Snapshot = new FakeWorkspaceSnapshot
        {
            RestoreInfo = new WorkspaceRestoreInfo(false, 1, 1, ["App"], [])
        };

        var withoutResolver = new SearchApiHandler(_workspace, _searchEngine, packageResolver: null);
        var resNoResolver = await withoutResolver.HandleAsync(new SearchApiRequest(Pattern: "MissingApi"));
        resNoResolver.WorkspaceRestored.Should().BeFalse();
        resNoResolver.Hint.Should().Contain("dotnet restore").And.Contain("csnav search|inspect|decompile --package");

        _resolver.GlobalPackagesDirectory = "/cache/nuget";
        _resolver.FallbackPackages.Add(new ResolvedNuGetPackage("Dapper", "2.1.35", "net8.0", ["/cache/nuget/dapper/2.1.35/lib/net8.0/Dapper.dll"], false));
        var withEmptyCandidate = new SearchApiHandler(_workspace, _searchEngine, _resolver);
        var resWithCandidate = await withEmptyCandidate.HandleAsync(new SearchApiRequest(Pattern: "MissingApi", Assembly: "Dapper"));
        resWithCandidate.WorkspaceRestored.Should().BeFalse();
        resWithCandidate.Hint.Should().Contain("Dapper@2.1.35");
    }

    [Fact]
    public async Task SearchApiHandler_FallsBackOfflineOnWorkspaceUnhealthyOrLoading_AndRethrowsOnZeroMatches()
    {
        var unhealthyWs = new FailingSnapshotWorkspace(
            new NavException("WORKSPACE_UNHEALTHY", "Workspace failed to load."));

        _resolver.GlobalPackagesDirectory = "/cache/nuget";
        _resolver.FallbackPackages.Add(new ResolvedNuGetPackage(
            "Polly",
            "8.4.2",
            "net8.0",
            ["/cache/nuget/polly/8.4.2/lib/net8.0/Polly.dll"],
            false,
            ResolutionSource: "cache-latest"));
        _searchEngine.PackageSearchResults =
        [
            new ApiDefinition("Polly.ResiliencePipeline", SymbolKind.Class, "class ResiliencePipeline", null, "Polly", true)
        ];

        var handler = new SearchApiHandler(unhealthyWs, _searchEngine, _resolver);
        var hit = await handler.HandleAsync(new SearchApiRequest(Pattern: "ResiliencePipeline", Assembly: "Polly"));
        hit.PackageId.Should().Be("Polly");
        hit.Results.Should().ContainSingle(r => r.Name == "Polly.ResiliencePipeline");

        // Zero fallback matches rethrows original WORKSPACE_UNHEALTHY instead of returning silent empty success
        _searchEngine.PackageSearchResults = [];
        Func<Task> act = () => handler.HandleAsync(new SearchApiRequest(Pattern: "NothingMatches", Assembly: "Polly"));
        (await act.Should().ThrowAsync<NavException>()).Which.Code.Should().Be("WORKSPACE_UNHEALTHY");
    }

    [Fact]
    public async Task SearchApiHandler_RanksFallbackMatchesAcrossMultiplePackages()
    {
        _workspace.ReturnNullCurrentSnapshot = true;
        _resolver.FallbackPackages.Add(new ResolvedNuGetPackage("SubPkg", "1.0.0", "net8.0", ["SubPkg.dll"], false));
        _resolver.FallbackPackages.Add(new ResolvedNuGetPackage("PrefPkg", "1.0.0", "net8.0", ["PrefPkg.dll"], false));
        _resolver.FallbackPackages.Add(new ResolvedNuGetPackage("ExactPkg", "1.0.0", "net8.0", ["ExactPkg.dll"], false));

        var perPackageEngine = new PerPackageApiSearchEngine(new Dictionary<string, IReadOnlyList<ApiDefinition>>(StringComparer.OrdinalIgnoreCase)
        {
            ["SubPkg"] = [new ApiDefinition("FooBarExactBaz", SymbolKind.Class, "class FooBarExactBaz", null, "SubPkg", true)],
            ["PrefPkg"] = [new ApiDefinition("ExactHelper", SymbolKind.Class, "class ExactHelper", null, "PrefPkg", true)],
            ["ExactPkg"] = [new ApiDefinition("MyApp.Exact", SymbolKind.Class, "class Exact", null, "ExactPkg", true)]
        });

        var handler = new SearchApiHandler(_workspace, perPackageEngine, _resolver);
        var res = await handler.HandleAsync(new SearchApiRequest(Pattern: "Exact"));

        res.TotalMatches.Should().Be(3);
        res.Results.Select(r => r.Name).Should().ContainInOrder("MyApp.Exact", "ExactHelper", "FooBarExactBaz");
    }

    private sealed class PerPackageApiSearchEngine(IReadOnlyDictionary<string, IReadOnlyList<ApiDefinition>> resultsByPackage) : IApiSearchEngine
    {
        public Task<IReadOnlyList<ApiDefinition>> SearchAsync(IWorkspaceSnapshot snapshot, ApiSearchCriteria criteria, CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<ApiDefinition>>([]);

        public Task<IReadOnlyList<ApiDefinition>> SearchPackageAsync(ResolvedNuGetPackage package, ApiSearchCriteria criteria, CancellationToken ct = default) =>
            Task.FromResult(resultsByPackage.TryGetValue(package.PackageId, out var list) ? list : (IReadOnlyList<ApiDefinition>)[]);

        public string GetIndexState() => "ready";
    }
}
