using Pmad.CSharpNav.Application.Ports;
using Pmad.CSharpNav.Domain;

namespace Pmad.CSharpNav.Application.Tests.Fakes;

public sealed class FakeApiSearchEngine : IApiSearchEngine
{
    public List<ApiDefinition> SearchResults { get; set; } = new();
    public List<ApiDefinition>? PackageSearchResults { get; set; }
    public string IndexState { get; set; } = "ready";
    public ApiSearchCriteria? LastCriteria { get; private set; }

    public Task<IReadOnlyList<ApiDefinition>> SearchAsync(
        IWorkspaceSnapshot snapshot,
        ApiSearchCriteria criteria,
        CancellationToken ct = default)
    {
        LastCriteria = criteria;
        return Task.FromResult<IReadOnlyList<ApiDefinition>>(SearchResults);
    }

    public Task<IReadOnlyList<ApiDefinition>> SearchPackageAsync(
        ResolvedNuGetPackage package,
        ApiSearchCriteria criteria,
        CancellationToken ct = default)
    {
        LastPackage = package;
        LastCriteria = criteria;
        return Task.FromResult<IReadOnlyList<ApiDefinition>>(PackageSearchResults ?? SearchResults);
    }

    public ResolvedNuGetPackage? LastPackage { get; private set; }

    public string GetIndexState() => IndexState;
}

public sealed class FakeTypeExplorer : ITypeExplorer
{
    public TypeExplorationResult? ExplorationResult { get; set; }
    public TypeExplorationResult? PackageExplorationResult { get; set; }
    public TypeExplorationResult? RuntimeExplorationResult { get; set; }

    public Task<TypeExplorationResult?> ExploreTypeByNameAsync(
        IWorkspaceSnapshot snapshot,
        string typeName,
        ExploreOptions options,
        CancellationToken ct = default) =>
        Task.FromResult(ExplorationResult);

    public ResolvedNuGetPackage? LastPackage { get; private set; }

    public Task<TypeExplorationResult?> ExploreTypeAtLocationAsync(
        IWorkspaceSnapshot snapshot,
        string file,
        int line,
        int column,
        ExploreOptions options,
        CancellationToken ct = default) =>
        Task.FromResult(ExplorationResult);

    public Task<TypeExplorationResult?> ExploreTypeInPackageAsync(
        ResolvedNuGetPackage package,
        string typeName,
        ExploreOptions options,
        CancellationToken ct = default)
    {
        LastPackage = package;
        return Task.FromResult(PackageExplorationResult ?? ExplorationResult);
    }

    public Task<TypeExplorationResult?> ExploreTypeInRuntimeAsync(
        string typeName,
        ExploreOptions options,
        CancellationToken ct = default) =>
        Task.FromResult(RuntimeExplorationResult);
}

public sealed class FakeNuGetPackageResolver : INuGetPackageResolver
{
    public ResolvedNuGetPackage? ResolvedPackage { get; set; }
    public List<ResolvedNuGetPackage> FallbackPackages { get; set; } = [];
    public string GlobalPackagesDirectory { get; set; } = "/cache/nuget";
    public Pmad.CSharpNav.Contracts.PackageSearchResponse? SearchResponse { get; set; }
    public Pmad.CSharpNav.Contracts.PackageReadmeResponse? ReadmeResponse { get; set; }
    public Exception? ExceptionToThrow { get; set; }

    public string? LastPackageSpec { get; private set; }
    public string? LastPackageVersion { get; private set; }
    public IWorkspaceSnapshot? LastSnapshot { get; private set; }
    public Pmad.CSharpNav.Contracts.PackageSearchRequest? LastSearchRequest { get; private set; }
    public Pmad.CSharpNav.Contracts.PackageReadmeRequest? LastReadmeRequest { get; private set; }

    public string GetGlobalPackagesDirectory(string? workspaceDirectory = null) => GlobalPackagesDirectory;

    public Task<IReadOnlyList<ResolvedNuGetPackage>> ResolveFallbackPackagesOfflineAsync(
        string? assemblyName,
        string? typeOrSymbolName,
        string? targetFramework = null,
        string? workspaceDirectory = null,
        IWorkspaceSnapshot? snapshot = null,
        CancellationToken ct = default)
    {
        LastSnapshot = snapshot;
        return Task.FromResult<IReadOnlyList<ResolvedNuGetPackage>>(FallbackPackages);
    }

    public Task<ResolvedNuGetPackage> ResolvePackageAsync(
        string packageSpec,
        string? targetFramework = null,
        string? nugetSource = null,
        string? workspaceDirectory = null,
        IWorkspaceSnapshot? snapshot = null,
        string? packageVersion = null,
        CancellationToken ct = default)
    {
        LastPackageSpec = packageSpec;
        LastPackageVersion = packageVersion;
        LastSnapshot = snapshot;
        if (ExceptionToThrow != null) throw ExceptionToThrow;
        return Task.FromResult(ResolvedPackage ?? new ResolvedNuGetPackage(
            PackageId: packageSpec.Split('@', '/')[0],
            Version: packageVersion ?? "1.0.0",
            TargetFramework: targetFramework ?? "net10.0",
            AssemblyPaths: ["C:/fake/pkg.dll"],
            IsReferenceAssemblyOnly: false));
    }

    public Task<Pmad.CSharpNav.Contracts.PackageSearchResponse> SearchPackagesAsync(
        Pmad.CSharpNav.Contracts.PackageSearchRequest request,
        CancellationToken ct = default)
    {
        LastSearchRequest = request;
        if (ExceptionToThrow != null) throw ExceptionToThrow;
        return Task.FromResult(SearchResponse ?? new Pmad.CSharpNav.Contracts.PackageSearchResponse(
            Query: request.Query,
            TotalMatches: 0,
            Offset: request.Offset,
            Limit: request.Limit,
            Truncated: false,
            Results: []));
    }

    public Task<Pmad.CSharpNav.Contracts.PackageReadmeResponse> GetPackageReadmeAsync(
        Pmad.CSharpNav.Contracts.PackageReadmeRequest request,
        IWorkspaceSnapshot? snapshot = null,
        CancellationToken ct = default)
    {
        LastReadmeRequest = request;
        LastSnapshot = snapshot;
        if (ExceptionToThrow != null) throw ExceptionToThrow;
        return Task.FromResult(ReadmeResponse ?? new Pmad.CSharpNav.Contracts.PackageReadmeResponse(
            PackageId: request.Package,
            Version: request.Version ?? "1.0.0",
            Found: true,
            Content: "# Fake README"));
    }
}
