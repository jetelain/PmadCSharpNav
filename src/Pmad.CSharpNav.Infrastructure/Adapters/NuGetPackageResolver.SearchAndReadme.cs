using System.Net;
using System.Net.Http.Headers;
using System.Net.Security;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using NuGet.Common;
using NuGet.Configuration;
using NuGet.Packaging;
using NuGet.Packaging.Core;
using NuGet.Protocol;
using NuGet.Protocol.Core.Types;
using NuGet.Versioning;
using Pmad.CSharpNav.Application.Exceptions;
using Pmad.CSharpNav.Application.Ports;
using Pmad.CSharpNav.Contracts;
using Pmad.CSharpNav.Infrastructure.Workspace;

namespace Pmad.CSharpNav.Infrastructure.Adapters;

public sealed partial class NuGetPackageResolver
{
    public async Task<PackageSearchResponse> SearchPackagesAsync(
        PackageSearchRequest request,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(request.Query))
        {
            throw new NavException("INVALID_REQUEST", "Package search query must not be empty.");
        }

        var trimmedQuery = request.Query.Trim();
        var (sources, settings) = ResolveSources(request.NuGetSource, request.WorkingDirectory);
        var hasExplicitNuGetSource = !string.IsNullOrWhiteSpace(request.NuGetSource);
        var allRepositories = sources.Select(GetOrCreateRepository).ToList();
        var packageSourceMapping = TryGetPackageSourceMapping(settings, hasExplicitNuGetSource);

        var limit = Math.Clamp(request.Limit, 1, NavConstants.PackageSearchMaxLimit);
        var offset = Math.Clamp(request.Offset, 0, 10_000);
        var sortBy = string.IsNullOrWhiteSpace(request.SortBy)
            ? "relevance"
            : request.SortBy.Trim().ToLowerInvariant();

        if (sortBy is not ("relevance" or "downloads" or "name"))
        {
            throw new NavException(
                "INVALID_REQUEST",
                $"Invalid --sort-by value '{request.SortBy}'. Expected 'relevance', 'downloads', or 'name'.");
        }

        using var cacheContext = new SourceCacheContext();
        var gate = new object();

        if (request.ExactMatch)
        {
            var exactRepositories = FilterRepositoriesByPackageSourceMapping(
                allRepositories,
                settings,
                trimmedQuery,
                hasExplicitNuGetSource);
            var exactHits = new List<(IPackageSearchMetadata Meta, long? Downloads, bool Verified, int Order)>();
            var searchFilter = new SearchFilter(includePrerelease: request.Prerelease);

            var (exactSuccess, exactFailures) = await QueryRepositoriesInParallelAsync(
                exactRepositories,
                async (repo, index, token) =>
                {
                    IPackageSearchMetadata? best = null;
                    long? searchDownloads = null;
                    var searchVerified = false;

                    var metaResource = await repo.GetResourceAsync<PackageMetadataResource>(token);
                    if (metaResource != null)
                    {
                        var metadata = await metaResource.GetMetadataAsync(
                            trimmedQuery,
                            includePrerelease: request.Prerelease,
                            includeUnlisted: false,
                            cacheContext,
                            NullLogger.Instance,
                            token);

                        best = metadata?
                            .OrderByDescending(m => m.Identity.Version)
                            .FirstOrDefault();
                    }

                    if (best == null || best.DownloadCount == null || !best.PrefixReserved)
                    {
                        try
                        {
                            var searchResource = await repo.GetResourceAsync<PackageSearchResource>(token);
                            if (searchResource != null)
                            {
                                var found = await searchResource.SearchAsync(
                                    trimmedQuery,
                                    searchFilter,
                                    skip: 0,
                                    take: 20,
                                    NullLogger.Instance,
                                    token);

                                var searchHit = found?.FirstOrDefault(p =>
                                    string.Equals(p.Identity.Id, trimmedQuery, StringComparison.OrdinalIgnoreCase));
                                if (searchHit != null)
                                {
                                    best ??= searchHit;
                                    searchDownloads = searchHit.DownloadCount;
                                    searchVerified = searchHit.PrefixReserved;
                                }
                            }
                        }
                        catch (OperationCanceledException) when (token.IsCancellationRequested)
                        {
                            throw;
                        }
                        catch when (best != null)
                        {
                            // Keep metadata hit if search enrichment fails
                        }
                    }

                    if (best != null)
                    {
                        lock (gate)
                        {
                            exactHits.Add((
                                best,
                                best.DownloadCount ?? searchDownloads,
                                best.PrefixReserved || searchVerified,
                                index));
                        }
                    }
                },
                ct);

            if (exactSuccess == 0 && exactFailures.Count > 0)
            {
                throw new NavException(
                    "NUGET_SOURCE_UNAVAILABLE",
                    $"Unable to query configured NuGet source(s): {string.Join("; ", exactFailures)}");
            }

            var merged = MergeAndSortSearchResults(exactHits, sortBy);
            var paged = merged.Skip(offset).Take(limit).ToList();
            var truncated = offset + paged.Count < merged.Count;
            return new PackageSearchResponse(
                Query: request.Query,
                TotalMatches: merged.Count,
                Offset: offset,
                Limit: limit,
                Truncated: truncated,
                Results: paged,
                NextOffset: truncated ? offset + paged.Count : null);
        }

        var repositories = allRepositories;
        var isSingleFeedRelevance = repositories.Count == 1 && sortBy == "relevance" && packageSourceMapping == null;
        var fetchSkip = isSingleFeedRelevance ? offset : 0;
        var fetchTake = isSingleFeedRelevance ? Math.Min(1000, limit + 1) : Math.Min(1000, Math.Max(offset + limit + 1, 100));
        var collected = new List<(IPackageSearchMetadata Meta, long? Downloads, bool Verified, int Order)>();
        var filter = new SearchFilter(includePrerelease: request.Prerelease);
        var repoCount = Math.Max(1, repositories.Count);

        var (successCount, failureMessages) = await QueryRepositoriesInParallelAsync(
            repositories,
            async (repo, index, token) =>
            {
                var searchResource = await repo.GetResourceAsync<PackageSearchResource>(token);
                if (searchResource == null)
                {
                    throw new InvalidOperationException("PackageSearchResource unavailable");
                }

                var results = await searchResource.SearchAsync(
                    trimmedQuery,
                    filter,
                    skip: fetchSkip,
                    take: fetchTake,
                    NullLogger.Instance,
                    token);

                var list = results?.ToList() ?? [];
                if (packageSourceMapping != null)
                {
                    list = list
                        .Where(m =>
                        {
                            var mapped = packageSourceMapping.GetConfiguredPackageSources(m.Identity.Id);
                            return mapped.Any(s => string.Equals(s, repo.PackageSource.Name, StringComparison.OrdinalIgnoreCase));
                        })
                        .ToList();
                }

                lock (gate)
                {
                    for (int i = 0; i < list.Count; i++)
                    {
                        collected.Add((list[i], list[i].DownloadCount, list[i].PrefixReserved, i * repoCount + index));
                    }
                }
            },
            ct);

        if (successCount == 0 && failureMessages.Count > 0)
        {
            throw new NavException(
                "NUGET_SOURCE_UNAVAILABLE",
                $"Unable to query configured NuGet source(s): {string.Join("; ", failureMessages)}");
        }

        if (isSingleFeedRelevance)
        {
            var rawItems = collected.OrderBy(x => x.Order).Select(x => MapSearchItem(x.Meta)).ToList();
            var hasMore = rawItems.Count > limit;
            var paged = rawItems.Take(limit).ToList();
            return new PackageSearchResponse(
                Query: request.Query,
                TotalMatches: offset + rawItems.Count,
                Offset: offset,
                Limit: limit,
                Truncated: hasMore,
                Results: paged,
                NextOffset: hasMore ? offset + paged.Count : null);
        }

        var mergedAll = MergeAndSortSearchResults(collected, sortBy);
        var pagedAll = mergedAll.Skip(offset).Take(limit).ToList();
        var truncatedAll = offset + pagedAll.Count < mergedAll.Count;
        return new PackageSearchResponse(
            Query: request.Query,
            TotalMatches: mergedAll.Count,
            Offset: offset,
            Limit: limit,
            Truncated: truncatedAll,
            Results: pagedAll,
            NextOffset: truncatedAll ? offset + pagedAll.Count : null);
    }

    public async Task<PackageReadmeResponse> GetPackageReadmeAsync(
        PackageReadmeRequest request,
        IWorkspaceSnapshot? snapshot = null,
        CancellationToken ct = default)
    {
        var (packageId, explicitVersion) = ParsePackageSpec(request.Package, request.Version);
        var roslynSnapshot = snapshot as RoslynWorkspaceSnapshot;
        var effectiveWorkspaceDir = ResolveEffectiveWorkspaceDirectory(request.WorkingDirectory, snapshot);

        var (sources, settings) = ResolveSources(request.NuGetSource, effectiveWorkspaceDir);
        var hasExplicitNuGetSource = !string.IsNullOrWhiteSpace(request.NuGetSource);
        var allRepositories = sources.Select(GetOrCreateRepository).ToList();
        var repositories = FilterRepositoriesByPackageSourceMapping(allRepositories, settings, packageId, hasExplicitNuGetSource);
        var workspaceMeta = GetWorkspaceMetadata(roslynSnapshot, snapshot, effectiveWorkspaceDir);

        var (resolvedVersion, _) = await ResolveTargetVersionAsync(
            packageId,
            explicitVersion,
            repositories,
            settings,
            roslynSnapshot,
            workspaceMeta,
            hasExplicitNuGetSource: hasExplicitNuGetSource,
            ct);

        var idLower = packageId.ToLowerInvariant();
        var verLower = resolvedVersion.ToNormalizedString().ToLowerInvariant();

        // 1. Direct cache check in PmadCSharpNav packages cache (even for README-only caches without .complete)
        foreach (var rootDir in EnumerateCsnavPackageDirectories())
        {
            var csnavPkgDir = Path.Combine(rootDir, idLower, verLower);
            var csnavReadmePath = Path.Combine(csnavPkgDir, "readme.md");
            if (!File.Exists(csnavReadmePath))
            {
                continue;
            }

            try
            {
                var content = await ReadBoundedFileTextAsync(csnavReadmePath, MaxReadmeResponseBytes, ct);
                var (canonicalId, _, projectUrl) = TryReadNuspecMetadata(Path.Combine(csnavPkgDir, "package.nuspec"));
                if (canonicalId == null || projectUrl == null)
                {
                    var (sidecarId, sidecarUrl) = TryReadReadmeSidecar(Path.Combine(csnavPkgDir, "readme.meta.json"));
                    canonicalId ??= sidecarId;
                    projectUrl ??= sidecarUrl;
                }
                return new PackageReadmeResponse(
                    PackageId: canonicalId ?? packageId,
                    Version: resolvedVersion.ToNormalizedString(),
                    Found: true,
                    Content: content,
                    ProjectUrl: projectUrl);
            }
            catch (Exception ex) when (ex is IOException or DirectoryNotFoundException)
            {
                // Concurrent cache replacement; fall through to re-resolve cleanly
            }
        }

        // 2. Read-only global NuGet cache check
        var globalPackagesFolder = GetGlobalPackagesFolder(settings);
        if (!string.IsNullOrWhiteSpace(globalPackagesFolder))
        {
            var globalPkgDir = FindGlobalPackageVersionDir(globalPackagesFolder, packageId, resolvedVersion);
            if (globalPkgDir != null && Directory.Exists(globalPkgDir))
            {
                var nuspec = FindNuspecFile(globalPkgDir, isCsnavCache: false);
                var globalReadme = FindExistingReadmeFile(globalPkgDir, nuspec, isCsnavCache: false);
                var (canonicalId, description, projectUrl) = TryReadNuspecMetadata(nuspec);
                if (globalReadme != null && File.Exists(globalReadme))
                {
                    var content = await ReadBoundedFileTextAsync(globalReadme, MaxReadmeResponseBytes, ct);
                    return new PackageReadmeResponse(
                        PackageId: canonicalId ?? packageId,
                        Version: resolvedVersion.ToNormalizedString(),
                        Found: true,
                        Content: content,
                        ProjectUrl: projectUrl);
                }

                if (nuspec != null)
                {
                    return new PackageReadmeResponse(
                        PackageId: canonicalId ?? packageId,
                        Version: resolvedVersion.ToNormalizedString(),
                        Found: false,
                        Content: null,
                        FallbackSummary: description,
                        ProjectUrl: projectUrl);
                }
            }
        }

        // 3. If package is already completely extracted in csnav cache without a readme.md, return fallback directly
        foreach (var rootDir in EnumerateCsnavPackageDirectories())
        {
            var csnavPkgDir = Path.Combine(rootDir, idLower, verLower);
            if (!File.Exists(Path.Combine(csnavPkgDir, ".complete")))
            {
                continue;
            }

            var nuspec = FindNuspecFile(csnavPkgDir, isCsnavCache: true);
            var (canonicalId, description, projectUrl) = TryReadNuspecMetadata(nuspec);
            return new PackageReadmeResponse(
                PackageId: canonicalId ?? packageId,
                Version: resolvedVersion.ToNormalizedString(),
                Found: false,
                Content: null,
                FallbackSummary: description,
                ProjectUrl: projectUrl);
        }

        // 4. V3 ReadmeUriTemplate fast path (HTTP feeds) — respect feed priority order
        using var cacheContext = new SourceCacheContext();
        foreach (var repo in repositories)
        {
            if (!repo.PackageSource.IsHttp)
            {
                // If a higher-priority local feed hosts this package version, extract its .nupkg instead of hitting a lower-priority HTTP feed
                if (await DoesRepositoryHostPackageVersionAsync(repo, packageId, resolvedVersion, cacheContext, ct))
                {
                    break;
                }
                continue;
            }

            try
            {
                var serviceIndex = await repo.GetResourceAsync<ServiceIndexResourceV3>(ct);
                var templateUri = serviceIndex?.GetServiceEntryUri("ReadmeUriTemplate/6.13.0")
                    ?? serviceIndex?.GetServiceEntryUri("ReadmeUriTemplate");
                if (templateUri == null)
                {
                    if (await DoesRepositoryHostPackageVersionAsync(repo, packageId, resolvedVersion, cacheContext, ct))
                    {
                        break;
                    }
                    continue;
                }

                var readmeUrl = ExpandReadmeTemplateUri(templateUri, idLower, verLower, repo.PackageSource.SourceUri);
                if (readmeUrl == null)
                {
                    if (await DoesRepositoryHostPackageVersionAsync(repo, packageId, resolvedVersion, cacheContext, ct))
                    {
                        break;
                    }
                    continue;
                }

                using var response = await SendReadmeGetAsync(repo.PackageSource, readmeUrl, ct);
                if (response.StatusCode == HttpStatusCode.OK)
                {
                    var mediaType = response.Content.Headers.ContentType?.MediaType;
                    if (string.Equals(mediaType, "text/html", StringComparison.OrdinalIgnoreCase) ||
                        string.Equals(mediaType, "application/xhtml+xml", StringComparison.OrdinalIgnoreCase))
                    {
                        // Avoid caching SSO login/error HTML pages as README.md
                        continue;
                    }

                    var content = await ReadBoundedStringAsync(response.Content, MaxReadmeResponseBytes, ct);
                    var (canonicalId, _, projectUrl) = await TryFetchMetadataFromRepoAsync(
                        repo, packageId, resolvedVersion, cacheContext, ct);

                    var writableRoot = GetWritablePackagesDirectory();
                    var writablePkgDir = Path.Combine(writableRoot, idLower, verLower);
                    var writableLockPath = Path.Combine(writableRoot, $"{idLower}.{verLower}.lock");
                    await TrySaveReadmeOnlyCacheAsync(
                        writableRoot, writablePkgDir, writableLockPath, content, canonicalId ?? packageId, projectUrl, ct);

                    return new PackageReadmeResponse(
                        PackageId: canonicalId ?? packageId,
                        Version: resolvedVersion.ToNormalizedString(),
                        Found: true,
                        Content: content,
                        ProjectUrl: projectUrl);
                }

                if (response.StatusCode == HttpStatusCode.NotFound)
                {
                    var (canonicalId, description, projectUrl) = await TryFetchMetadataFromRepoAsync(
                        repo, packageId, resolvedVersion, cacheContext, ct);

                    // Only return Found: false if this repo actually hosts the package version
                    if (canonicalId != null)
                    {
                        return new PackageReadmeResponse(
                            PackageId: canonicalId,
                            Version: resolvedVersion.ToNormalizedString(),
                            Found: false,
                            Content: null,
                            FallbackSummary: description,
                            ProjectUrl: projectUrl);
                    }
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch
            {
                // Fall back to next source or .nupkg extraction
            }
        }

        // 5. Fallback for local feeds or feeds without ReadmeUriTemplate: extract package and inspect .nuspec / readme
        var (extractedDir, isCsnav, extractedId) = await EnsurePackageExtractedAsync(
            packageId,
            resolvedVersion,
            repositories,
            settings,
            ct);

        var extractedNuspec = FindNuspecFile(extractedDir, isCsnav);
        var extractedReadme = FindExistingReadmeFile(extractedDir, extractedNuspec, isCsnav);
        var (metaId, metaDesc, metaUrl) = TryReadNuspecMetadata(extractedNuspec);

        if (extractedReadme != null && File.Exists(extractedReadme))
        {
            var content = await ReadBoundedFileTextAsync(extractedReadme, MaxReadmeResponseBytes, ct);
            return new PackageReadmeResponse(
                PackageId: metaId ?? extractedId,
                Version: resolvedVersion.ToNormalizedString(),
                Found: true,
                Content: content,
                ProjectUrl: metaUrl);
        }

        return new PackageReadmeResponse(
            PackageId: metaId ?? extractedId,
            Version: resolvedVersion.ToNormalizedString(),
            Found: false,
            Content: null,
            FallbackSummary: metaDesc,
            ProjectUrl: metaUrl);
    }

    private static async Task<bool> DoesRepositoryHostPackageVersionAsync(
        SourceRepository repo,
        string packageId,
        NuGetVersion version,
        SourceCacheContext cacheContext,
        CancellationToken ct)
    {
        try
        {
            var findResource = await repo.GetResourceAsync<FindPackageByIdResource>(ct);
            if (findResource == null)
            {
                return false;
            }

            return await findResource.DoesPackageExistAsync(packageId, version, cacheContext, NullLogger.Instance, ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            return false;
        }
    }

    internal static string? ExpandReadmeTemplateUri(Uri templateUri, string idLower, string verLower) =>
        ExpandReadmeTemplateUri(templateUri, idLower, verLower, sourceUri: null);

    internal static string? ExpandReadmeTemplateUri(Uri templateUri, string idLower, string verLower, Uri? sourceUri)
    {
        var template = templateUri.OriginalString;
        var hasPlaceholder =
            template.Contains("{lower_id}", StringComparison.OrdinalIgnoreCase) ||
            template.Contains("%7Blower_id%7D", StringComparison.OrdinalIgnoreCase) ||
            template.Contains("{lower_version}", StringComparison.OrdinalIgnoreCase) ||
            template.Contains("%7Blower_version%7D", StringComparison.OrdinalIgnoreCase);

        if (!hasPlaceholder)
        {
            return null;
        }

        var escapedId = Uri.EscapeDataString(idLower);
        var escapedVer = Uri.EscapeDataString(verLower);

        var expanded = template
            .Replace("{lower_id}", escapedId, StringComparison.OrdinalIgnoreCase)
            .Replace("%7Blower_id%7D", escapedId, StringComparison.OrdinalIgnoreCase)
            .Replace("{lower_version}", escapedVer, StringComparison.OrdinalIgnoreCase)
            .Replace("%7Blower_version%7D", escapedVer, StringComparison.OrdinalIgnoreCase);

        if (!Uri.TryCreate(expanded, UriKind.Absolute, out var result))
        {
            return null;
        }

        if (!IsSafeReadmeTargetUri(result, sourceUri))
        {
            return null;
        }

        return result.AbsoluteUri;
    }

    private static bool IsSafeReadmeTargetUri(Uri targetUri, Uri? sourceUri)
    {
        if (targetUri.Scheme is not ("http" or "https"))
        {
            return false;
        }

        if (sourceUri != null &&
            sourceUri.Scheme.Equals("https", StringComparison.OrdinalIgnoreCase) &&
            !targetUri.Scheme.Equals("https", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (IsExactSameOrigin(sourceUri, targetUri))
        {
            return true;
        }

        var host = targetUri.IdnHost;
        if (string.IsNullOrWhiteSpace(host) ||
            host.Equals("localhost", StringComparison.OrdinalIgnoreCase) ||
            host.EndsWith(".localhost", StringComparison.OrdinalIgnoreCase) ||
            host.EndsWith(".local", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (IPAddress.TryParse(host, out var ip))
        {
            return IsPublicRoutableIp(ip);
        }

        return true;
    }

    private static bool IsExactSameOrigin(Uri? sourceUri, Uri targetUri) =>
        sourceUri != null &&
        string.Equals(sourceUri.Scheme, targetUri.Scheme, StringComparison.OrdinalIgnoreCase) &&
        string.Equals(sourceUri.Host, targetUri.Host, StringComparison.OrdinalIgnoreCase) &&
        sourceUri.Port == targetUri.Port;

    internal static bool IsPublicRoutableIp(IPAddress ip)
    {
        if (ip.IsIPv4MappedToIPv6)
        {
            ip = ip.MapToIPv4();
        }

        if (IPAddress.IsLoopback(ip) ||
            ip.Equals(IPAddress.Any) ||
            ip.Equals(IPAddress.IPv6Any) ||
            ip.Equals(IPAddress.None) ||
            ip.Equals(IPAddress.IPv6None))
        {
            return false;
        }

        var bytes = ip.GetAddressBytes();
        if (bytes.Length == 4)
        {
            if (bytes[0] == 0 ||
                bytes[0] == 10 ||
                (bytes[0] == 100 && bytes[1] >= 64 && bytes[1] <= 127) ||
                bytes[0] == 127 ||
                (bytes[0] == 169 && bytes[1] == 254) ||
                (bytes[0] == 172 && bytes[1] >= 16 && bytes[1] <= 31) ||
                (bytes[0] == 192 && bytes[1] == 0 && bytes[2] == 0) ||
                (bytes[0] == 192 && bytes[1] == 0 && bytes[2] == 2) ||
                (bytes[0] == 192 && bytes[1] == 168) ||
                (bytes[0] == 198 && bytes[1] is 18 or 19) ||
                (bytes[0] == 198 && bytes[1] == 51 && bytes[2] == 100) ||
                (bytes[0] == 203 && bytes[1] == 0 && bytes[2] == 113) ||
                bytes[0] >= 224)
            {
                return false;
            }
            return true;
        }

        if (bytes.Length == 16)
        {
            if (ip.IsIPv6LinkLocal ||
                ip.IsIPv6SiteLocal ||
                ip.IsIPv6Multicast ||
                (bytes[0] & 0xFE) == 0xFC || // fc00::/7 ULA
                (bytes[0] == 0x00 && bytes[1] == 0x64 && bytes[2] == 0xFF && bytes[3] == 0x9B &&
                 bytes[4] == 0x00 && bytes[5] == 0x00 && bytes[6] == 0x00 && bytes[7] == 0x00 &&
                 bytes[8] == 0x00 && bytes[9] == 0x00 && bytes[10] == 0x00 && bytes[11] == 0x00) || // 64:ff9b::/96 NAT64
                (bytes[0] == 0x00 && bytes[1] == 0x64 && bytes[2] == 0xFF && bytes[3] == 0x9B &&
                 bytes[4] == 0x00 && bytes[5] == 0x01)) // 64:ff9b:1::/48 local-use NAT64
            {
                return false;
            }
        }

        return true;
    }

    internal static IPAddress[] ValidateResolvedAddresses(string host, IPAddress[] addresses)
    {
        if (addresses.Length == 0)
        {
            throw new HttpRequestException($"DNS resolution returned no addresses for '{host}'.");
        }

        foreach (var addr in addresses)
        {
            if (!IsPublicRoutableIp(addr))
            {
                throw new HttpRequestException($"Blocked non-public IP address '{addr}' resolved for '{host}'.");
            }
        }

        return addresses;
    }

    private static async ValueTask<Stream> SafePublicConnectAsync(SocketsHttpConnectionContext context, CancellationToken ct)
    {
        var host = context.DnsEndPoint.Host;
        var addresses = IPAddress.TryParse(host, out var literalIp)
            ? ValidateResolvedAddresses(host, [literalIp])
            : ValidateResolvedAddresses(host, await Dns.GetHostAddressesAsync(host, ct).ConfigureAwait(false));

        Exception? lastException = null;
        foreach (var ip in addresses)
        {
            var socket = new Socket(ip.AddressFamily, SocketType.Stream, ProtocolType.Tcp)
            {
                NoDelay = true
            };
            try
            {
                await socket.ConnectAsync(new IPEndPoint(ip, context.DnsEndPoint.Port), ct).ConfigureAwait(false);
                return new NetworkStream(socket, ownsSocket: true);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                socket.Dispose();
                throw;
            }
            catch (Exception ex)
            {
                socket.Dispose();
                lastException = ex;
            }
        }

        throw new HttpRequestException($"Failed to connect to '{host}:{context.DnsEndPoint.Port}'.", lastException);
    }

    private static async Task<HttpResponseMessage> SendReadmeGetAsync(
        PackageSource packageSource,
        string readmeUrl,
        CancellationToken ct)
    {
        var sourceUri = packageSource.SourceUri;
        for (int attempt = 0; attempt < 2; attempt++)
        {
            var response = await SendSingleReadmeRequestWithSafeRedirectsAsync(
                packageSource, sourceUri, readmeUrl, ct);

            if ((response.StatusCode == HttpStatusCode.TooManyRequests ||
                 response.StatusCode == HttpStatusCode.ServiceUnavailable) &&
                attempt == 0)
            {
                response.Dispose();
                await Task.Delay(250, ct);
                continue;
            }

            return response;
        }

        throw new HttpRequestException("Failed to fetch package README.");
    }

    private static async Task<HttpResponseMessage> SendSingleReadmeRequestWithSafeRedirectsAsync(
        PackageSource packageSource,
        Uri? sourceUri,
        string initialUrl,
        CancellationToken ct)
    {
        var currentUri = new Uri(initialUrl, UriKind.Absolute);
        for (int redirectHop = 0; redirectHop <= MaxReadmeRedirects; redirectHop++)
        {
            if (!IsSafeReadmeTargetUri(currentUri, sourceUri))
            {
                throw new HttpRequestException($"Blocked unsafe README redirect target '{SanitizeSourceForError(currentUri.AbsoluteUri)}'.");
            }

            HttpResponseMessage response;
            if (IsExactSameOrigin(sourceUri, currentUri))
            {
                using var sameOriginHandler = new SocketsHttpHandler
                {
                    AllowAutoRedirect = false,
                    UseProxy = true
                };
                if (packageSource.DisableTLSCertificateValidation)
                {
#pragma warning disable CA5359 // Explicitly opted in by user's nuget.config PackageSource.DisableTLSCertificateValidation setting
                    sameOriginHandler.SslOptions = new SslClientAuthenticationOptions
                    {
                        RemoteCertificateValidationCallback = static (_, _, _, _) => true
                    };
#pragma warning restore CA5359
                }

                using var repoClient = new HttpClient(sameOriginHandler, disposeHandler: false)
                {
                    Timeout = TimeSpan.FromSeconds(15)
                };
                using var req = new HttpRequestMessage(HttpMethod.Get, currentUri);
                TryAttachBasicCredentials(req, packageSource.Credentials);
                response = await repoClient.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);
            }
            else
            {
                response = await s_httpClient.GetAsync(currentUri, HttpCompletionOption.ResponseHeadersRead, ct);
            }

            if ((int)response.StatusCode is >= 300 and <= 399 && response.Headers.Location != null)
            {
                var nextUri = response.Headers.Location.IsAbsoluteUri
                    ? response.Headers.Location
                    : new Uri(currentUri, response.Headers.Location);
                response.Dispose();

                if (redirectHop == MaxReadmeRedirects)
                {
                    throw new HttpRequestException("Exceeded maximum README redirects.");
                }

                if (currentUri.Scheme.Equals("https", StringComparison.OrdinalIgnoreCase) &&
                    !nextUri.Scheme.Equals("https", StringComparison.OrdinalIgnoreCase))
                {
                    throw new HttpRequestException("Blocked HTTPS to HTTP downgrade redirect.");
                }

                currentUri = nextUri;
                continue;
            }

            return response;
        }

        throw new HttpRequestException("Exceeded maximum README redirects.");
    }

    private static void TryAttachBasicCredentials(HttpRequestMessage request, PackageSourceCredential? credentials)
    {
        if (credentials == null || string.IsNullOrEmpty(credentials.Username))
        {
            return;
        }

        try
        {
            var password = credentials.IsPasswordClearText ? credentials.PasswordText : credentials.Password;
            if (string.IsNullOrEmpty(password))
            {
                return;
            }

            var token = Convert.ToBase64String(Encoding.UTF8.GetBytes($"{credentials.Username}:{password}"));
            request.Headers.Authorization = new AuthenticationHeaderValue("Basic", token);
        }
        catch
        {
            // Ignore undecryptable credentials on unsupported platforms
        }
    }

    private static async Task<string> ReadBoundedStringAsync(HttpContent content, int maxBytes, CancellationToken ct)
    {
        if (content.Headers.ContentLength is > 0 && content.Headers.ContentLength.Value > maxBytes)
        {
            throw new InvalidOperationException($"README response exceeds maximum size of {maxBytes} bytes.");
        }

        using var bodyCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        bodyCts.CancelAfter(TimeSpan.FromSeconds(15));
        var token = bodyCts.Token;

        await using var stream = await content.ReadAsStreamAsync(token);
        using var ms = new MemoryStream();
        var buffer = new byte[16 * 1024];
        var total = 0;
        int read;
        while ((read = await stream.ReadAsync(buffer, token)) > 0)
        {
            total += read;
            if (total > maxBytes)
            {
                throw new InvalidOperationException($"README response exceeds maximum size of {maxBytes} bytes.");
            }
            ms.Write(buffer, 0, read);
        }

        ms.Position = 0;
        using var reader = new StreamReader(ms);
        return await reader.ReadToEndAsync(token);
    }

    private static async Task<string> ReadBoundedFileTextAsync(string filePath, int maxBytes, CancellationToken ct)
    {
        await using var stream = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read, bufferSize: 16 * 1024, useAsync: true);
        using var ms = new MemoryStream();
        var buffer = new byte[16 * 1024];
        var total = 0;
        int read;
        while ((read = await stream.ReadAsync(buffer, ct)) > 0)
        {
            total += read;
            if (total > maxBytes)
            {
                throw new InvalidOperationException($"README file '{filePath}' exceeds maximum size of {maxBytes} bytes.");
            }
            ms.Write(buffer, 0, read);
        }

        ms.Position = 0;
        using var reader = new StreamReader(ms, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
        return await reader.ReadToEndAsync(ct);
    }

    private static string? FindNuspecFile(string packageDir, bool isCsnavCache)
    {
        if (isCsnavCache)
        {
            var p = Path.Combine(packageDir, "package.nuspec");
            return File.Exists(p) ? p : null;
        }

        var dirName = Path.GetFileName(Path.GetDirectoryName(packageDir));
        if (!string.IsNullOrWhiteSpace(dirName))
        {
            var expected = Path.Combine(packageDir, dirName + ".nuspec");
            if (File.Exists(expected))
            {
                return expected;
            }
        }

        try
        {
            return Directory.EnumerateFiles(packageDir, "*.nuspec", s_caseInsensitiveFileEnumeration).FirstOrDefault();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static string? FindExistingReadmeFile(string packageDir, string? nuspecPath, bool isCsnavCache)
    {
        if (isCsnavCache)
        {
            var p = Path.Combine(packageDir, "readme.md");
            return File.Exists(p) ? p : null;
        }

        if (!string.IsNullOrWhiteSpace(nuspecPath) && File.Exists(nuspecPath))
        {
            try
            {
                using var stream = File.OpenRead(nuspecPath);
                var reader = new NuspecReader(stream);
                var declaredReadme = reader.GetReadme();
                if (!string.IsNullOrWhiteSpace(declaredReadme))
                {
                    var normalizedRel = declaredReadme
                        .Replace('\\', Path.DirectorySeparatorChar)
                        .Replace('/', Path.DirectorySeparatorChar)
                        .Trim();
                    while (normalizedRel.StartsWith("." + Path.DirectorySeparatorChar, StringComparison.Ordinal))
                    {
                        normalizedRel = normalizedRel[2..];
                    }
                    normalizedRel = normalizedRel.TrimStart(Path.DirectorySeparatorChar);

                    if (!string.IsNullOrWhiteSpace(normalizedRel) && !Path.IsPathRooted(normalizedRel))
                    {
                        var fullRoot = Path.GetFullPath(packageDir);
                        if (!fullRoot.EndsWith(Path.DirectorySeparatorChar))
                        {
                            fullRoot += Path.DirectorySeparatorChar;
                        }

                        var candidate = Path.GetFullPath(Path.Combine(fullRoot, normalizedRel));
                        var cmp = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
                        if (candidate.StartsWith(fullRoot, cmp))
                        {
                            if (File.Exists(candidate))
                            {
                                return candidate;
                            }

                            var ciMatch = ResolveRelativeFileCaseInsensitive(fullRoot.TrimEnd(Path.DirectorySeparatorChar), normalizedRel);
                            if (ciMatch != null)
                            {
                                return ciMatch;
                            }
                        }
                    }
                }
            }
            catch
            {
                // Ignore nuspec read failures
            }
        }

        try
        {
            return Directory.EnumerateFiles(packageDir, "*", SearchOption.TopDirectoryOnly)
                .FirstOrDefault(f => string.Equals(Path.GetFileName(f), "readme.md", StringComparison.OrdinalIgnoreCase));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static string? ResolveRelativeFileCaseInsensitive(string baseDir, string relativePath)
    {
        var segments = relativePath.Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries);
        var current = baseDir;
        for (int i = 0; i < segments.Length; i++)
        {
            var seg = segments[i];
            if (i < segments.Length - 1)
            {
                var nextDir = FindSubdirectoryCaseInsensitive(current, seg);
                if (nextDir == null)
                {
                    return null;
                }
                current = nextDir;
            }
            else
            {
                try
                {
                    return Directory.EnumerateFiles(current, "*", SearchOption.TopDirectoryOnly)
                        .FirstOrDefault(f => string.Equals(Path.GetFileName(f), seg, StringComparison.OrdinalIgnoreCase));
                }
                catch
                {
                    return null;
                }
            }
        }

        return null;
    }

    private static (string? Id, string? Description, string? ProjectUrl) TryReadNuspecMetadata(string? nuspecPath)
    {
        if (string.IsNullOrWhiteSpace(nuspecPath) || !File.Exists(nuspecPath))
        {
            return (null, null, null);
        }

        try
        {
            using var stream = File.OpenRead(nuspecPath);
            var reader = new NuspecReader(stream);
            var id = reader.GetId();
            var description = reader.GetDescription();
            var projectUrl = reader.GetProjectUrl();
            return (
                string.IsNullOrWhiteSpace(id) ? null : id,
                string.IsNullOrWhiteSpace(description) ? null : description.Trim(),
                string.IsNullOrWhiteSpace(projectUrl) ? null : projectUrl.Trim());
        }
        catch
        {
            return (null, null, null);
        }
    }

    private static (string? PackageId, string? ProjectUrl) TryReadReadmeSidecar(string sidecarPath)
    {
        if (!File.Exists(sidecarPath))
        {
            return (null, null);
        }

        try
        {
            using var stream = File.OpenRead(sidecarPath);
            using var doc = JsonDocument.Parse(stream);
            string? id = null;
            string? url = null;
            if (doc.RootElement.TryGetProperty("packageId", out var idProp) && idProp.ValueKind == JsonValueKind.String)
            {
                id = idProp.GetString();
            }
            if (doc.RootElement.TryGetProperty("projectUrl", out var urlProp) && urlProp.ValueKind == JsonValueKind.String)
            {
                url = urlProp.GetString();
            }
            return (id, url);
        }
        catch
        {
            return (null, null);
        }
    }

    private static async Task<(string? Id, string? Description, string? ProjectUrl)> TryFetchMetadataFromRepoAsync(
        SourceRepository repo,
        string packageId,
        NuGetVersion version,
        SourceCacheContext cacheContext,
        CancellationToken ct)
    {
        try
        {
            var metaResource = await repo.GetResourceAsync<PackageMetadataResource>(ct);
            if (metaResource == null)
            {
                return (null, null, null);
            }

            var meta = await metaResource.GetMetadataAsync(
                new PackageIdentity(packageId, version),
                cacheContext,
                NullLogger.Instance,
                ct);

            if (meta == null)
            {
                return (null, null, null);
            }

            var desc = !string.IsNullOrWhiteSpace(meta.Description) ? meta.Description.Trim() : meta.Summary?.Trim();
            return (meta.Identity.Id, desc, meta.ProjectUrl?.ToString());
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            return (null, null, null);
        }
    }

    private static async Task TrySaveReadmeOnlyCacheAsync(
        string packagesRoot,
        string csnavPkgDir,
        string lockPath,
        string content,
        string? canonicalId,
        string? projectUrl,
        CancellationToken ct)
    {
        string? tmpReadme = null;
        string? tmpMeta = null;
        try
        {
            Directory.CreateDirectory(packagesRoot);
            using var fileLock = await AcquireFileLockAsync(lockPath, TimeSpan.FromSeconds(1), ct);
            Directory.CreateDirectory(csnavPkgDir);

            tmpReadme = Path.Combine(csnavPkgDir, $"readme.{Guid.NewGuid():N}.tmp");
            await File.WriteAllTextAsync(tmpReadme, content, ct);
            File.Move(tmpReadme, Path.Combine(csnavPkgDir, "readme.md"), overwrite: true);

            var metaObj = new Dictionary<string, string?>
            {
                ["packageId"] = canonicalId,
                ["projectUrl"] = projectUrl
            };
            tmpMeta = Path.Combine(csnavPkgDir, $"readme.meta.{Guid.NewGuid():N}.tmp");
            await File.WriteAllTextAsync(tmpMeta, JsonSerializer.Serialize(metaObj), ct);
            File.Move(tmpMeta, Path.Combine(csnavPkgDir, "readme.meta.json"), overwrite: true);
        }
        catch
        {
            // Best effort caching; deliberately does NOT create .complete
        }
        finally
        {
            TryDeleteTempFile(tmpReadme);
            TryDeleteTempFile(tmpMeta);
        }
    }

    private static void TryDeleteTempFile(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return;
        }

        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch
        {
        }
    }

    private static List<PackageSearchItemDto> MergeAndSortSearchResults(
        List<(IPackageSearchMetadata Meta, long? Downloads, bool Verified, int Order)> items,
        string sortBy)
    {
        var merged = new Dictionary<string, (IPackageSearchMetadata Meta, long? Downloads, bool Verified, int Order)>(
            StringComparer.OrdinalIgnoreCase);

        foreach (var (meta, downloads, itemVerified, order) in items)
        {
            var id = meta.Identity.Id;
            if (!merged.TryGetValue(id, out var existing))
            {
                merged[id] = (meta, downloads, itemVerified, order);
                continue;
            }

            var maxDownloads = (existing.Downloads, downloads) switch
            {
                (long a, long b) => Math.Max(a, b),
                (long a, null) => a,
                (null, long b) => b,
                _ => (long?)null
            };
            var verified = existing.Verified || itemVerified;
            var bestMeta = meta.Identity.Version > existing.Meta.Identity.Version ? meta : existing.Meta;
            var bestOrder = Math.Min(existing.Order, order);
            merged[id] = (bestMeta, maxDownloads, verified, bestOrder);
        }

        IEnumerable<(IPackageSearchMetadata Meta, long? Downloads, bool Verified, int Order)> ordered = sortBy switch
        {
            "downloads" => merged.Values
                .OrderByDescending(x => x.Downloads ?? -1L)
                .ThenBy(x => x.Meta.Identity.Id, StringComparer.OrdinalIgnoreCase),
            "name" => merged.Values
                .OrderBy(x => x.Meta.Identity.Id, StringComparer.OrdinalIgnoreCase),
            _ => merged.Values.OrderBy(x => x.Order)
        };

        return ordered.Select(x => MapSearchItem(x.Meta, x.Downloads, x.Verified)).ToList();
    }

    private static PackageSearchItemDto MapSearchItem(
        IPackageSearchMetadata meta,
        long? overrideDownloads = null,
        bool? overrideVerified = null)
    {
        var rawTags = meta.Tags ?? string.Empty;
        var tags = rawTags
            .Split([' ', ',', ';'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        var desc = !string.IsNullOrWhiteSpace(meta.Description)
            ? meta.Description.Trim()
            : (meta.Summary?.Trim() ?? string.Empty);

        return new PackageSearchItemDto(
            Id: meta.Identity.Id,
            Version: meta.Identity.Version.ToNormalizedString(),
            Description: desc,
            Authors: string.IsNullOrWhiteSpace(meta.Authors) ? null : meta.Authors.Trim(),
            TotalDownloads: overrideDownloads ?? meta.DownloadCount,
            ProjectUrl: meta.ProjectUrl?.ToString(),
            Tags: tags,
            Verified: overrideVerified ?? meta.PrefixReserved);
    }
}
