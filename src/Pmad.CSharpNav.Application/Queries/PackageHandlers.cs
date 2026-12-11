using Pmad.CSharpNav.Application.Exceptions;
using Pmad.CSharpNav.Application.Ports;
using Pmad.CSharpNav.Contracts;

namespace Pmad.CSharpNav.Application.Queries;

public sealed class SearchPackagesHandler
{
    private readonly INuGetPackageResolver _packageResolver;

    public SearchPackagesHandler(INuGetPackageResolver packageResolver)
    {
        _packageResolver = packageResolver;
    }

    public Task<PackageSearchResponse> HandleAsync(PackageSearchRequest request, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(request.Query))
        {
            throw new NavException("INVALID_REQUEST", "Package search query must not be empty.");
        }

        var sortBy = string.IsNullOrWhiteSpace(request.SortBy)
            ? "relevance"
            : request.SortBy.Trim().ToLowerInvariant();

        if (sortBy is not ("relevance" or "downloads" or "name"))
        {
            throw new NavException(
                "INVALID_REQUEST",
                $"Invalid --sort-by value '{request.SortBy}'. Expected 'relevance', 'downloads', or 'name'.");
        }

        var normalizedRequest = request with { SortBy = sortBy };
        return _packageResolver.SearchPackagesAsync(normalizedRequest, ct);
    }
}

public sealed class GetPackageReadmeHandler
{
    private readonly ISolutionWorkspace _workspace;
    private readonly INuGetPackageResolver _packageResolver;

    public GetPackageReadmeHandler(ISolutionWorkspace workspace, INuGetPackageResolver packageResolver)
    {
        _workspace = workspace;
        _packageResolver = packageResolver;
    }

    public Task<PackageReadmeResponse> HandleAsync(PackageReadmeRequest request, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(request.Package))
        {
            throw new NavException("INVALID_PACKAGE_SPEC", "Package identifier must not be empty.");
        }

        var snapshot = _workspace.TryGetCurrentSnapshot();
        return _packageResolver.GetPackageReadmeAsync(request, snapshot, ct);
    }
}
