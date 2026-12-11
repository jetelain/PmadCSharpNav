namespace Pmad.CSharpNav.Contracts;

public sealed record PackageCleanResponse(
    string CacheDirectory,
    int RemovedPackages,
    long ReclaimedBytes,
    int SkippedFiles = 0);

public sealed record PackageSearchRequest(
    string Query,
    bool Prerelease = false,
    bool ExactMatch = false,
    string SortBy = "relevance", // "relevance", "downloads", "name"
    int Limit = NavConstants.PackageSearchDefaultLimit,
    int Offset = 0,
    string? NuGetSource = null,
    string? WorkingDirectory = null);

public sealed record PackageSearchItemDto(
    string Id,
    string Version,
    string Description,
    string? Authors,
    long? TotalDownloads,
    string? ProjectUrl,
    IReadOnlyList<string> Tags,
    bool Verified);

public sealed record PackageSearchResponse(
    string Query,
    int TotalMatches,
    int Offset,
    int Limit,
    bool Truncated,
    IReadOnlyList<PackageSearchItemDto> Results,
    int? NextOffset = null);

public sealed record PackageReadmeRequest(
    string Package,
    string? Version = null,
    string? NuGetSource = null,
    string? WorkingDirectory = null);

public sealed record PackageReadmeResponse(
    string PackageId,
    string Version,
    bool Found,
    string? Content,
    string? FallbackSummary = null,
    string? ProjectUrl = null);
