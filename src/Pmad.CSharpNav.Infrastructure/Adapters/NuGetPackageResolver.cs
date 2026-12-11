using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO.Compression;
using System.Net;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml;
using Microsoft.CodeAnalysis;
using NuGet.Common;
using NuGet.Configuration;
using NuGet.Frameworks;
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

/// <summary>
/// Resolves, searches, caches, and extracts arbitrary NuGet packages using the official NuGet Client SDK.
/// </summary>
public sealed partial class NuGetPackageResolver : INuGetPackageResolver
{
    private const long MaxNupkgDownloadBytes = 256L * 1024 * 1024;
    private const long MaxExtractedPackageBytes = 256L * 1024 * 1024;
    private const int MaxReadmeResponseBytes = 5 * 1024 * 1024;

    private static readonly EnumerationOptions s_caseInsensitiveFileEnumeration = new()
    {
        MatchCasing = MatchCasing.CaseInsensitive,
        IgnoreInaccessible = true
    };

    private static readonly HttpClient s_httpClient = new(new SocketsHttpHandler
    {
        PooledConnectionLifetime = TimeSpan.FromMinutes(2)
    })
    {
        Timeout = TimeSpan.FromSeconds(15)
    };

    private static readonly string[] s_skippedDependencyPrefixes =
    [
        "Microsoft.NETCore.",
        "runtime."
    ];

    private static readonly HashSet<string> s_skippedDependencyIds = new(StringComparer.OrdinalIgnoreCase)
    {
        "NETStandard.Library",
        "Microsoft.CSharp",
        "Microsoft.VisualBasic",
        "Microsoft.Win32.Primitives"
    };

    private static readonly HashSet<string> s_legacySystemFacadeIds = new(StringComparer.OrdinalIgnoreCase)
    {
        "System.Runtime",
        "System.Collections",
        "System.Diagnostics.Debug",
        "System.Globalization",
        "System.IO",
        "System.Linq",
        "System.Reflection",
        "System.Resources.ResourceManager",
        "System.Runtime.Extensions",
        "System.Runtime.Handles",
        "System.Runtime.InteropServices",
        "System.Text.Encoding",
        "System.Text.Encoding.Extensions",
        "System.Threading",
        "System.Threading.Tasks"
    };

    private const int MaxCachedRepositories = 64;
    private static readonly ConcurrentDictionary<string, SourceRepository> s_repositoryCache = new(StringComparer.Ordinal);

    private readonly Func<string> _getPackagesDirectory;
    private readonly bool _hasCustomPackagesDir;
    private readonly Func<string?>? _globalPackagesFolderProvider;

    public NuGetPackageResolver(
        Func<string>? packagesDirectoryProvider = null,
        Func<string?>? globalPackagesFolderProvider = null)
    {
        _hasCustomPackagesDir = packagesDirectoryProvider != null;
        _getPackagesDirectory = packagesDirectoryProvider ?? NavDiscovery.GetPackagesDirectoryPath;
        _globalPackagesFolderProvider = globalPackagesFolderProvider;
    }

    private string GetWritablePackagesDirectory() =>
        _hasCustomPackagesDir ? _getPackagesDirectory() : NavDiscovery.GetPackagesDirectory();

    private static string? ResolveEffectiveWorkspaceDirectory(string? workspaceDirectory, IWorkspaceSnapshot? snapshot) =>
        !string.IsNullOrWhiteSpace(workspaceDirectory)
            ? workspaceDirectory
            : (!string.IsNullOrWhiteSpace(snapshot?.SolutionPath) && !NavDiscovery.IsStandalone(snapshot.SolutionPath)
                ? Path.GetDirectoryName(snapshot.SolutionPath)
                : null);

    private static WorkspaceProjectMetadata GetWorkspaceMetadata(
        RoslynWorkspaceSnapshot? roslynSnapshot,
        IWorkspaceSnapshot? snapshot,
        string? effectiveWorkspaceDir) =>
        roslynSnapshot?.ProjectMetadata ?? WorkspaceProjectInspector.Inspect(
            snapshot?.SolutionPath,
            effectiveWorkspaceDir,
            roslynSnapshot?.Solution);

    private static SourceRepository GetOrCreateRepository(PackageSource source)
    {
        if (s_repositoryCache.Count >= MaxCachedRepositories)
        {
            s_repositoryCache.Clear();
        }

        var key = $"{source.Source}|{source.Name}|{source.IsEnabled}|{source.Credentials?.Username}";
        return s_repositoryCache.GetOrAdd(key, _ => Repository.Factory.GetCoreV3(source));
    }

    public string GetGlobalPackagesDirectory(string? workspaceDirectory = null)
    {
        var settings = TryLoadSettings(workspaceDirectory);
        return GetGlobalPackagesFolder(settings);
    }

    internal static string GetDefaultGlobalPackagesFolder(ISettings? settings = null)
    {
        var envPackages = Environment.GetEnvironmentVariable("NUGET_PACKAGES");
        if (!string.IsNullOrWhiteSpace(envPackages))
        {
            return Path.GetFullPath(envPackages.Trim());
        }

        if (settings != null)
        {
            var fromSettings = SettingsUtility.GetGlobalPackagesFolder(settings);
            if (!string.IsNullOrWhiteSpace(fromSettings))
            {
                return Path.GetFullPath(fromSettings);
            }
        }

        return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".nuget", "packages");
    }

    private string GetGlobalPackagesFolder(ISettings? settings)
    {
        if (_globalPackagesFolderProvider != null)
        {
            var provided = _globalPackagesFolderProvider();
            if (!string.IsNullOrWhiteSpace(provided))
            {
                return Path.GetFullPath(provided.Trim());
            }
        }

        return GetDefaultGlobalPackagesFolder(settings);
    }

    private static ISettings TryLoadSettings(string? workspaceDirectory)
    {
        try
        {
            var rootDir = !string.IsNullOrWhiteSpace(workspaceDirectory) && Directory.Exists(workspaceDirectory)
                ? workspaceDirectory
                : Directory.GetCurrentDirectory();
            return Settings.LoadDefaultSettings(rootDir);
        }
        catch
        {
            return NullSettings.Instance;
        }
    }

    public async Task<ResolvedNuGetPackage> ResolvePackageAsync(
        string packageSpec,
        string? targetFramework = null,
        string? nugetSource = null,
        string? workspaceDirectory = null,
        IWorkspaceSnapshot? snapshot = null,
        string? packageVersion = null,
        CancellationToken ct = default)
    {
        var (packageId, explicitVersion) = ParsePackageSpec(packageSpec, packageVersion);
        var roslynSnapshot = snapshot as RoslynWorkspaceSnapshot;
        var effectiveWorkspaceDir = ResolveEffectiveWorkspaceDirectory(workspaceDirectory, snapshot);

        var (sources, settings) = ResolveSources(nugetSource, effectiveWorkspaceDir);
        var allRepositories = sources.Select(GetOrCreateRepository).ToList();
        var hasExplicitNuGetSource = !string.IsNullOrWhiteSpace(nugetSource);
        var primaryRepositories = FilterRepositoriesByPackageSourceMapping(allRepositories, settings, packageId, hasExplicitNuGetSource);
        var globalPackagesFolder = GetGlobalPackagesFolder(settings);
        var workspaceMeta = GetWorkspaceMetadata(roslynSnapshot, snapshot, effectiveWorkspaceDir);

        var preferredNuGetTfm = InferTargetFramework(targetFramework, roslynSnapshot, workspaceMeta);
        var allowTfmFallback = string.IsNullOrWhiteSpace(targetFramework);

        var (resolvedVersion, resolutionSource) = await ResolveTargetVersionAsync(
            packageId,
            explicitVersion,
            primaryRepositories,
            settings,
            roslynSnapshot,
            workspaceMeta,
            hasExplicitNuGetSource,
            ct);

        var (packageDir, isCsnavCache, canonicalId) = await EnsurePackageExtractedAsync(
            packageId,
            resolvedVersion,
            primaryRepositories,
            settings,
            ct);

        var (primaryAssemblies, selectedTfm, isRefOnly) = SelectTargetFrameworkAssemblies(packageDir, preferredNuGetTfm, allowTfmFallback);

        var nuspecPath = FindNuspecFile(packageDir, isCsnavCache);
        var readmePath = FindExistingReadmeFile(packageDir, nuspecPath, isCsnavCache);

        var effectiveDepTfm = !string.IsNullOrWhiteSpace(selectedTfm) &&
            !string.Equals(selectedTfm, "any", StringComparison.OrdinalIgnoreCase)
            ? NuGetFramework.ParseFolder(selectedTfm)
            : preferredNuGetTfm;
        if (effectiveDepTfm.IsUnsupported)
        {
            effectiveDepTfm = preferredNuGetTfm;
        }

        var depAssemblies = await ResolveOneHopDependenciesAsync(
            canonicalId,
            nuspecPath,
            effectiveDepTfm,
            allowTfmFallback,
            allRepositories,
            settings,
            roslynSnapshot,
            workspaceMeta,
            offlineOnly: false,
            hasExplicitNuGetSource: hasExplicitNuGetSource,
            ct);

        if (primaryAssemblies.Count == 0 && depAssemblies.Count == 0)
        {
            throw new NavException(
                "PACKAGE_TFM_NOT_FOUND",
                $"Package '{canonicalId}@{resolvedVersion.ToNormalizedString()}' has no compatible managed assemblies for target framework '{preferredNuGetTfm.GetShortFolderName()}'.",
                nuGetPackagesPath: globalPackagesFolder);
        }

        return new ResolvedNuGetPackage(
            PackageId: canonicalId,
            Version: resolvedVersion.ToNormalizedString(),
            TargetFramework: selectedTfm ?? preferredNuGetTfm.GetShortFolderName(),
            AssemblyPaths: primaryAssemblies,
            IsReferenceAssemblyOnly: isRefOnly,
            ReadmePath: readmePath,
            DependencyAssemblyPaths: depAssemblies.Count > 0 ? depAssemblies : null,
            ResolutionSource: resolutionSource,
            NuGetPackagesPath: globalPackagesFolder);
    }

    public async Task<IReadOnlyList<ResolvedNuGetPackage>> ResolveFallbackPackagesOfflineAsync(
        string? assemblyName,
        string? typeOrSymbolName,
        string? targetFramework = null,
        string? workspaceDirectory = null,
        IWorkspaceSnapshot? snapshot = null,
        CancellationToken ct = default)
    {
        var roslynSnapshot = snapshot as RoslynWorkspaceSnapshot;
        var effectiveWorkspaceDir = ResolveEffectiveWorkspaceDirectory(workspaceDirectory, snapshot);

        var settings = TryLoadSettings(effectiveWorkspaceDir);
        var globalPackagesFolder = GetGlobalPackagesFolder(settings);
        var workspaceMeta = GetWorkspaceMetadata(roslynSnapshot, snapshot, effectiveWorkspaceDir);

        var preferredNuGetTfm = InferTargetFramework(targetFramework, roslynSnapshot, workspaceMeta);
        var allowTfmFallback = string.IsNullOrWhiteSpace(targetFramework);

        var cleanAsm = string.IsNullOrWhiteSpace(assemblyName)
            ? null
            : (assemblyName.Trim().EndsWith(".dll", StringComparison.OrdinalIgnoreCase)
                ? assemblyName.Trim()[..^4]
                : assemblyName.Trim());

        var cleanType = StripDocPrefixAndArgs(typeOrSymbolName);
        var results = new List<ResolvedNuGetPackage>();
        var triedIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        async Task<ResolvedNuGetPackage?> TryResolveSingleOfflineAsync(string packageId)
        {
            ct.ThrowIfCancellationRequested();
            if (!IsValidPackageId(packageId))
            {
                return null;
            }

            NuGetVersion? targetVer = null;
            string? source = null;

            var wsVer = TryResolveVersionFromWorkspace(roslynSnapshot, workspaceMeta, packageId, settings);
            if (wsVer != null && TryFindCachedPackageDirectory(packageId, wsVer, settings) != null)
            {
                targetVer = wsVer;
                source = "workspace";
            }
            else
            {
                var cachedVersions = FindCachedVersions(packageId, settings);
                if (cachedVersions.Count > 0)
                {
                    targetVer = SelectBestVersion(cachedVersions);
                    source = "cache-latest";
                }
            }

            if (targetVer == null || source == null)
            {
                return null;
            }

            var cachedDir = TryFindCachedPackageDirectory(packageId, targetVer, settings);
            if (cachedDir == null)
            {
                return null;
            }

            var (pkgDir, isCsnavCache, canonicalId) = cachedDir.Value;
            var (primaryAssemblies, selectedTfm, isRefOnly) = SelectTargetFrameworkAssemblies(pkgDir, preferredNuGetTfm, allowTfmFallback);
            var nuspecPath = FindNuspecFile(pkgDir, isCsnavCache);
            var readmePath = FindExistingReadmeFile(pkgDir, nuspecPath, isCsnavCache);

            var effectiveDepTfm = !string.IsNullOrWhiteSpace(selectedTfm) &&
                !string.Equals(selectedTfm, "any", StringComparison.OrdinalIgnoreCase)
                ? NuGetFramework.ParseFolder(selectedTfm)
                : preferredNuGetTfm;
            if (effectiveDepTfm.IsUnsupported)
            {
                effectiveDepTfm = preferredNuGetTfm;
            }

            var depAssemblies = await ResolveOneHopDependenciesAsync(
                canonicalId,
                nuspecPath,
                effectiveDepTfm,
                allowTfmFallback,
                allRepositories: [],
                settings,
                roslynSnapshot,
                workspaceMeta,
                offlineOnly: true,
                hasExplicitNuGetSource: false,
                ct);

            if (primaryAssemblies.Count == 0 && depAssemblies.Count == 0)
            {
                return null;
            }

            return new ResolvedNuGetPackage(
                PackageId: canonicalId,
                Version: targetVer.ToNormalizedString(),
                TargetFramework: selectedTfm ?? preferredNuGetTfm.GetShortFolderName(),
                AssemblyPaths: primaryAssemblies,
                IsReferenceAssemblyOnly: isRefOnly,
                ReadmePath: readmePath,
                DependencyAssemblyPaths: depAssemblies.Count > 0 ? depAssemblies : null,
                ResolutionSource: source,
                NuGetPackagesPath: globalPackagesFolder);
        }

        // 1. Direct --assembly -> package match (e.g., Newtonsoft.Json -> newtonsoft.json)
        if (!string.IsNullOrWhiteSpace(cleanAsm) && IsValidPackageId(cleanAsm) && triedIds.Add(cleanAsm))
        {
            var directMatch = await TryResolveSingleOfflineAsync(cleanAsm);
            if (directMatch != null)
            {
                var containsRequestedAsm = directMatch.AllAssemblyPaths.Any(p =>
                    string.Equals(Path.GetFileNameWithoutExtension(p), cleanAsm, StringComparison.OrdinalIgnoreCase));
                if (containsRequestedAsm)
                {
                    results.Add(directMatch);
                    return results;
                }
            }
        }

        // 2. Workspace-guided lookup via <PackageReference> / Directory.Packages.props
        var declaredIds = workspaceMeta.PackageReferences
            .Select(p => p.PackageId)
            .Concat(workspaceMeta.CentralPackageVersions.Keys)
            .Where(IsValidPackageId)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        var scoredDeclared = declaredIds
            .Select(id => (Id: id, Score: ScorePackageCandidate(id, cleanAsm, cleanType)))
            .OrderByDescending(x => x.Score)
            .ThenBy(x => x.Id, StringComparer.OrdinalIgnoreCase)
            .ToList();

        async Task TryAddDeclaredAsync(string pkgId)
        {
            if (!triedIds.Add(pkgId))
            {
                return;
            }

            var resolved = await TryResolveSingleOfflineAsync(pkgId);
            if (resolved == null)
            {
                return;
            }

            if (!string.IsNullOrWhiteSpace(cleanAsm))
            {
                var containsRequestedAsm = resolved.AllAssemblyPaths.Any(p =>
                    string.Equals(Path.GetFileNameWithoutExtension(p), cleanAsm, StringComparison.OrdinalIgnoreCase));
                if (!containsRequestedAsm)
                {
                    return;
                }
            }

            results.Add(resolved);
        }

        foreach (var item in scoredDeclared.Where(x => x.Score > 0))
        {
            await TryAddDeclaredAsync(item.Id);
        }

        // 3. Namespace-prefix probe in NUGET_PACKAGES when no --assembly was provided
        if (string.IsNullOrWhiteSpace(cleanAsm) &&
            !string.IsNullOrWhiteSpace(cleanType) &&
            cleanType.Contains('.', StringComparison.Ordinal))
        {
            foreach (var prefix in EnumerateNamespacePrefixes(cleanType))
            {
                if (!IsValidPackageId(prefix) || !triedIds.Add(prefix))
                {
                    continue;
                }

                var resolved = await TryResolveSingleOfflineAsync(prefix);
                if (resolved != null)
                {
                    results.Add(resolved);
                }
            }
        }

        // 4. Remaining declared workspace packages (capped to avoid unbounded scanning on large CPM repos)
        const int maxUnscoredDeclared = 20;
        var unscoredTried = 0;
        foreach (var item in scoredDeclared.Where(x => x.Score == 0))
        {
            if (unscoredTried >= maxUnscoredDeclared)
            {
                break;
            }
            unscoredTried++;
            await TryAddDeclaredAsync(item.Id);
        }

        return results;
    }

    private static int ScorePackageCandidate(string packageId, string? cleanAsm, string? cleanType)
    {
        if (!string.IsNullOrWhiteSpace(cleanAsm))
        {
            if (string.Equals(packageId, cleanAsm, StringComparison.OrdinalIgnoreCase))
            {
                return 10000;
            }
            if (cleanAsm.StartsWith(packageId + ".", StringComparison.OrdinalIgnoreCase) ||
                packageId.StartsWith(cleanAsm + ".", StringComparison.OrdinalIgnoreCase))
            {
                return 5000 + packageId.Length;
            }
        }

        if (!string.IsNullOrWhiteSpace(cleanType) &&
            cleanType.StartsWith(packageId + ".", StringComparison.OrdinalIgnoreCase))
        {
            return 2000 + packageId.Length;
        }

        return 0;
    }

    private static string? StripDocPrefixAndArgs(string? input)
    {
        if (string.IsNullOrWhiteSpace(input))
        {
            return null;
        }

        var s = input.Trim();
        if (s.Length > 2 && s[1] == ':' && char.IsLetter(s[0]))
        {
            s = s[2..].Trim();
        }

        var parenIdx = s.IndexOf('(');
        if (parenIdx >= 0)
        {
            s = s[..parenIdx];
        }

        var angleIdx = s.IndexOf('<');
        if (angleIdx >= 0)
        {
            s = s[..angleIdx];
        }

        return s.Trim();
    }

    private static IEnumerable<string> EnumerateNamespacePrefixes(string cleanType)
    {
        var current = cleanType;
        while (true)
        {
            var lastDot = current.LastIndexOf('.');
            if (lastDot <= 0)
            {
                yield break;
            }

            current = current[..lastDot];
            if (!string.Equals(current, "System", StringComparison.OrdinalIgnoreCase) &&
                !string.Equals(current, "Microsoft", StringComparison.OrdinalIgnoreCase))
            {
                yield return current;
            }
        }
    }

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
        var successCount = 0;
        var failureMessages = new List<string>();
        var gate = new object();

        if (request.ExactMatch)
        {
            var exactRepositories = FilterRepositoriesByPackageSourceMapping(
                allRepositories,
                settings,
                trimmedQuery,
                hasExplicitNuGetSource);
            var exactHits = new List<(IPackageSearchMetadata Meta, int Order)>();
            var searchFilter = new SearchFilter(includePrerelease: request.Prerelease);

            await Parallel.ForEachAsync(
                exactRepositories.Select((repo, index) => (repo, index)),
                new ParallelOptions { MaxDegreeOfParallelism = 4, CancellationToken = ct },
                async (item, token) =>
                {
                    try
                    {
                        IPackageSearchMetadata? best = null;
                        var metaResource = await item.repo.GetResourceAsync<PackageMetadataResource>(token);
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

                        if (best == null)
                        {
                            var searchResource = await item.repo.GetResourceAsync<PackageSearchResource>(token);
                            if (searchResource != null)
                            {
                                var found = await searchResource.SearchAsync(
                                    trimmedQuery,
                                    searchFilter,
                                    skip: 0,
                                    take: 20,
                                    NullLogger.Instance,
                                    token);

                                best = found?.FirstOrDefault(p =>
                                    string.Equals(p.Identity.Id, trimmedQuery, StringComparison.OrdinalIgnoreCase));
                            }
                        }

                        lock (gate)
                        {
                            successCount++;
                            if (best != null)
                            {
                                exactHits.Add((best, item.index));
                            }
                        }
                    }
                    catch (OperationCanceledException) when (token.IsCancellationRequested)
                    {
                        throw;
                    }
                    catch (Exception ex)
                    {
                        lock (gate)
                        {
                            failureMessages.Add($"{SanitizeSourceForError(item.repo.PackageSource.Source)}: {SanitizeErrorMessage(ex.Message)}");
                        }
                    }
                });

            if (successCount == 0 && failureMessages.Count > 0)
            {
                throw new NavException(
                    "NUGET_SOURCE_UNAVAILABLE",
                    $"Unable to query configured NuGet source(s): {string.Join("; ", failureMessages)}");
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
        var isSingleFeedRelevance = repositories.Count == 1 && sortBy == "relevance";
        if (!isSingleFeedRelevance)
        {
            offset = Math.Clamp(offset, 0, Math.Max(0, 1000 - limit));
        }
        var fetchSkip = isSingleFeedRelevance ? offset : 0;
        var fetchTake = isSingleFeedRelevance ? Math.Min(1000, limit + 1) : Math.Min(1000, Math.Max(offset + limit + 1, 100));
        var collected = new List<(IPackageSearchMetadata Meta, int Order)>();
        var filter = new SearchFilter(includePrerelease: request.Prerelease);
        var repoCount = Math.Max(1, repositories.Count);

        await Parallel.ForEachAsync(
            repositories.Select((repo, index) => (repo, index)),
            new ParallelOptions { MaxDegreeOfParallelism = 4, CancellationToken = ct },
            async (item, token) =>
            {
                try
                {
                    var searchResource = await item.repo.GetResourceAsync<PackageSearchResource>(token);
                    if (searchResource == null)
                    {
                        lock (gate)
                        {
                            failureMessages.Add($"{SanitizeSourceForError(item.repo.PackageSource.Source)}: PackageSearchResource unavailable");
                        }
                        return;
                    }

                    var results = await searchResource.SearchAsync(
                        trimmedQuery,
                        filter,
                        skip: fetchSkip,
                        take: fetchTake,
                        NullLogger.Instance,
                        token);

                    var list = results?.ToList() ?? [];
                    lock (gate)
                    {
                        successCount++;
                        for (int i = 0; i < list.Count; i++)
                        {
                            collected.Add((list[i], i * repoCount + item.index));
                        }
                    }
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    lock (gate)
                    {
                        failureMessages.Add($"{SanitizeSourceForError(item.repo.PackageSource.Source)}: {SanitizeErrorMessage(ex.Message)}");
                    }
                }
            });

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
                TotalMatches: offset + paged.Count,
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
        var packagesRoot = _getPackagesDirectory();
        var csnavPkgDir = Path.Combine(packagesRoot, idLower, verLower);
        var csnavReadmePath = Path.Combine(csnavPkgDir, "readme.md");
        var lockPath = Path.Combine(packagesRoot, $"{idLower}.{verLower}.lock");

        // 1. Direct cache check in PmadCSharpNav packages cache (even for README-only caches without .complete)
        if (File.Exists(csnavReadmePath))
        {
            try
            {
                var content = await File.ReadAllTextAsync(csnavReadmePath, ct);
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
                    var content = await File.ReadAllTextAsync(globalReadme, ct);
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
        if (File.Exists(Path.Combine(csnavPkgDir, ".complete")))
        {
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

        // 4. V3 ReadmeUriTemplate fast path (HTTP feeds)
        using var cacheContext = new SourceCacheContext();
        foreach (var repo in repositories)
        {
            if (!repo.PackageSource.IsHttp)
            {
                continue;
            }

            try
            {
                var serviceIndex = await repo.GetResourceAsync<ServiceIndexResourceV3>(ct);
                var templateUri = serviceIndex?.GetServiceEntryUri("ReadmeUriTemplate/6.13.0")
                    ?? serviceIndex?.GetServiceEntryUri("ReadmeUriTemplate");
                if (templateUri == null)
                {
                    continue;
                }

                var readmeUrl = ExpandReadmeTemplateUri(templateUri, idLower, verLower, repo.PackageSource.SourceUri);
                if (readmeUrl == null)
                {
                    continue;
                }

                using var response = await SendReadmeGetAsync(repo, readmeUrl, ct);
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
            var content = await File.ReadAllTextAsync(extractedReadme, ct);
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

    internal static string? ExpandReadmeTemplateUri(Uri templateUri, string idLower, string verLower) =>
        ExpandReadmeTemplateUri(templateUri, idLower, verLower, sourceUri: null);

    internal static string? ExpandReadmeTemplateUri(Uri templateUri, string idLower, string verLower, Uri? sourceUri)
    {
        var template = templateUri.OriginalString;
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

        if (result.Scheme is not ("http" or "https"))
        {
            return null;
        }

        if (sourceUri != null &&
            sourceUri.Scheme.Equals("https", StringComparison.OrdinalIgnoreCase) &&
            !result.Scheme.Equals("https", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        return result.AbsoluteUri;
    }

    private static async Task<HttpResponseMessage> SendReadmeGetAsync(
        SourceRepository repo,
        string readmeUrl,
        CancellationToken ct)
    {
        HttpHandlerResource? handlerResource = null;
        try
        {
            handlerResource = await repo.GetResourceAsync<HttpHandlerResource>(ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            // Fall back to shared HttpClient if handler resource lookup fails
        }

        if (handlerResource?.MessageHandler != null &&
            Uri.TryCreate(readmeUrl, UriKind.Absolute, out var targetUri))
        {
            var sourceUri = repo.PackageSource.SourceUri;
            var hasCreds = repo.PackageSource.Credentials != null;
            var sameOriginOrNoCreds = !hasCreds ||
                (sourceUri != null &&
                 string.Equals(sourceUri.Host, targetUri.Host, StringComparison.OrdinalIgnoreCase) &&
                 string.Equals(sourceUri.Scheme, targetUri.Scheme, StringComparison.OrdinalIgnoreCase));

            if (sameOriginOrNoCreds)
            {
                using var repoClient = new HttpClient(handlerResource.MessageHandler, disposeHandler: false)
                {
                    Timeout = TimeSpan.FromSeconds(15)
                };
                return await repoClient.GetAsync(readmeUrl, HttpCompletionOption.ResponseHeadersRead, ct);
            }
        }

        return await s_httpClient.GetAsync(readmeUrl, HttpCompletionOption.ResponseHeadersRead, ct);
    }

    private static async Task<string> ReadBoundedStringAsync(HttpContent content, int maxBytes, CancellationToken ct)
    {
        if (content.Headers.ContentLength is > 0 && content.Headers.ContentLength.Value > maxBytes)
        {
            throw new InvalidOperationException($"README response exceeds maximum size of {maxBytes} bytes.");
        }

        await using var stream = await content.ReadAsStreamAsync(ct);
        using var ms = new MemoryStream();
        var buffer = new byte[16 * 1024];
        var total = 0;
        int read;
        while ((read = await stream.ReadAsync(buffer, ct)) > 0)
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
        return await reader.ReadToEndAsync(ct);
    }

    internal static bool IsValidPackageId(string? id)
    {
        if (string.IsNullOrWhiteSpace(id))
        {
            return false;
        }

        var trimmed = id.Trim();
        if (trimmed.Contains("..", StringComparison.Ordinal) ||
            trimmed.Contains('\\') ||
            trimmed.Contains('/') ||
            trimmed.Contains(':') ||
            trimmed.StartsWith('.') ||
            trimmed.EndsWith('.'))
        {
            return false;
        }

        return PackageIdRegex().IsMatch(trimmed);
    }

    internal static (string PackageId, NuGetVersion? ExplicitVersion) ParsePackageSpec(string spec, string? versionOverride = null)
    {
        if (string.IsNullOrWhiteSpace(spec))
        {
            throw new NavException("INVALID_PACKAGE_SPEC", "Package specifier must not be empty.");
        }

        var trimmed = spec.Trim();
        if (trimmed.Contains("..", StringComparison.Ordinal) ||
            trimmed.Contains('\\') ||
            trimmed.Contains(':'))
        {
            throw new NavException("INVALID_PACKAGE_SPEC", $"Invalid package specifier '{spec}'.");
        }

        var parts = trimmed.Split(['@', '/']);
        if (parts.Length > 2)
        {
            throw new NavException("INVALID_PACKAGE_SPEC", $"Invalid package specifier '{spec}'. Expected '<PackageId>' or '<PackageId>@<Version>'.");
        }

        var idPart = parts[0].Trim();
        if (!IsValidPackageId(idPart))
        {
            throw new NavException("INVALID_PACKAGE_SPEC", $"Invalid NuGet package identifier '{idPart}'.");
        }

        NuGetVersion? inlineVersion = null;
        if (parts.Length == 2)
        {
            var verPart = parts[1].Trim();
            if (string.IsNullOrEmpty(verPart) || !NuGetVersion.TryParse(verPart, out inlineVersion))
            {
                throw new NavException("INVALID_PACKAGE_SPEC", $"Invalid NuGet package version '{parts[1]}' in '{spec}'.");
            }
        }

        NuGetVersion? overrideVersion = null;
        if (!string.IsNullOrWhiteSpace(versionOverride))
        {
            var trimmedOverride = versionOverride.Trim();
            if (trimmedOverride.Contains("..", StringComparison.Ordinal) ||
                trimmedOverride.Contains('\\') ||
                trimmedOverride.Contains('/') ||
                !NuGetVersion.TryParse(trimmedOverride, out overrideVersion))
            {
                throw new NavException("INVALID_PACKAGE_SPEC", $"Invalid NuGet package version '{versionOverride}'.");
            }
        }

        if (inlineVersion != null && overrideVersion != null && inlineVersion != overrideVersion)
        {
            throw new NavException(
                "INVALID_PACKAGE_SPEC",
                $"Conflicting versions specified: '{inlineVersion.ToNormalizedString()}' in package specifier and '{overrideVersion.ToNormalizedString()}' in --package-version.");
        }

        return (idPart, inlineVersion ?? overrideVersion);
    }

    private static string NormalizeSourceUri(string source) =>
        source.Trim().TrimEnd('/');

    private static string SanitizeSourceForError(string source)
    {
        if (Uri.TryCreate(source, UriKind.Absolute, out var uri) &&
            (uri.Scheme.Equals("http", StringComparison.OrdinalIgnoreCase) ||
             uri.Scheme.Equals("https", StringComparison.OrdinalIgnoreCase)))
        {
            var builder = new UriBuilder(uri)
            {
                UserName = string.Empty,
                Password = string.Empty,
                Query = string.Empty,
                Fragment = string.Empty
            };
            return builder.Uri.GetLeftPart(UriPartial.Path);
        }

        return SanitizeErrorMessage(source);
    }

    internal static string SanitizeErrorMessage(string? message)
    {
        if (string.IsNullOrEmpty(message))
        {
            return string.Empty;
        }

        return UrlWithCredentialsOrQueryRegex().Replace(message, m =>
        {
            var scheme = m.Groups["scheme"].Value;
            var host = m.Groups["host"].Value;
            var path = m.Groups["path"].Value;
            return $"{scheme}{host}{path}";
        });
    }

    private static IReadOnlyList<SourceRepository> FilterRepositoriesByPackageSourceMapping(
        IReadOnlyList<SourceRepository> repositories,
        ISettings settings,
        string packageId,
        bool hasExplicitNuGetSource)
    {
        if (hasExplicitNuGetSource)
        {
            return repositories;
        }

        try
        {
            var mapping = PackageSourceMapping.GetPackageSourceMapping(settings);
            if (!mapping.IsEnabled)
            {
                return repositories;
            }

            var mappedSources = mapping.GetConfiguredPackageSources(packageId);
            if (mappedSources.Count == 0)
            {
                return [];
            }

            var allowed = new HashSet<string>(mappedSources, StringComparer.OrdinalIgnoreCase);
            return repositories.Where(r => allowed.Contains(r.PackageSource.Name)).ToList();
        }
        catch
        {
            return repositories;
        }
    }

    private static (IReadOnlyList<PackageSource> Sources, ISettings Settings) ResolveSources(
        string? nugetSource,
        string? workspaceDirectory)
    {
        var rootDir = !string.IsNullOrWhiteSpace(workspaceDirectory) && Directory.Exists(workspaceDirectory)
            ? workspaceDirectory
            : Directory.GetCurrentDirectory();

        var settings = TryLoadSettings(rootDir);
        var sourceProvider = new PackageSourceProvider(settings);
        var configuredSources = sourceProvider.LoadPackageSources().ToList();
        var enabledSources = configuredSources.Where(s => s.IsEnabled).ToList();

        if (!string.IsNullOrWhiteSpace(nugetSource))
        {
            var trimmed = nugetSource.Trim();
            var normTrimmed = NormalizeSourceUri(trimmed);
            var namedMatch = enabledSources.FirstOrDefault(s =>
                string.Equals(s.Name, trimmed, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(NormalizeSourceUri(s.Source), normTrimmed, StringComparison.OrdinalIgnoreCase))
                ?? configuredSources.FirstOrDefault(s =>
                    string.Equals(s.Name, trimmed, StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(NormalizeSourceUri(s.Source), normTrimmed, StringComparison.OrdinalIgnoreCase));

            if (namedMatch != null)
            {
                return ([namedMatch], settings);
            }

            if (trimmed.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
                trimmed.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
            {
                if (!Uri.TryCreate(trimmed, UriKind.Absolute, out _))
                {
                    throw new NavException("NUGET_SOURCE_UNAVAILABLE", $"Invalid NuGet source URL '{SanitizeSourceForError(nugetSource)}'.");
                }
                return ([new PackageSource(trimmed)], settings);
            }

            string localPath;
            try
            {
                localPath = Path.IsPathRooted(trimmed)
                    ? Path.GetFullPath(trimmed)
                    : Path.GetFullPath(trimmed, rootDir);
            }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
            {
                throw new NavException("NUGET_SOURCE_UNAVAILABLE", $"Invalid NuGet source '{nugetSource}': {ex.Message}");
            }

            if (!Directory.Exists(localPath))
            {
                throw new NavException(
                    "NUGET_SOURCE_UNAVAILABLE",
                    $"NuGet source '{nugetSource}' could not be found as a configured source name or directory '{localPath}'.");
            }

            return ([new PackageSource(localPath)], settings);
        }

        if (enabledSources.Count > 0)
        {
            return (enabledSources, settings);
        }

        if (configuredSources.Count > 0)
        {
            throw new NavException(
                "NUGET_SOURCE_UNAVAILABLE",
                "All configured NuGet sources in nuget.config are disabled. Enable a source or pass --nuget-source <source>.");
        }

        return ([new PackageSource("https://api.nuget.org/v3/index.json", "nuget.org")], settings);
    }

    private async Task<(NuGetVersion Version, string ResolutionSource)> ResolveTargetVersionAsync(
        string packageId,
        NuGetVersion? explicitVersion,
        IReadOnlyList<SourceRepository> repositories,
        ISettings settings,
        RoslynWorkspaceSnapshot? snapshot,
        WorkspaceProjectMetadata? workspaceMeta,
        bool hasExplicitNuGetSource,
        CancellationToken ct)
    {
        if (explicitVersion != null)
        {
            return (explicitVersion, "explicit");
        }

        // 1. Workspace version match (MetadataReferences + obj/project.assets.json + .csproj + Directory.Packages.props)
        var workspaceVersion = TryResolveVersionFromWorkspace(
            snapshot,
            workspaceMeta,
            packageId,
            settings,
            allowCachedRangeResolution: !hasExplicitNuGetSource);
        if (workspaceVersion != null)
        {
            return (workspaceVersion, "workspace");
        }

        var workspaceRange = TryGetWorkspaceVersionRange(workspaceMeta, packageId);

        // 2. When --nuget-source is omitted, prefer offline local caches (NUGET_PACKAGES + csnav cache) with zero network calls
        if (!hasExplicitNuGetSource)
        {
            var localVersions = FindCachedVersions(packageId, settings);
            if (workspaceRange != null)
            {
                localVersions = localVersions.Where(v => SatisfiesVersionRange(workspaceRange, v)).ToList();
            }
            if (localVersions.Count > 0)
            {
                return (SelectBestVersion(localVersions), workspaceRange != null ? "workspace" : "cache-latest");
            }
        }

        // 3. Remote / configured feeds
        using var cacheContext = new SourceCacheContext();
        var allVersions = new List<NuGetVersion>();
        var successCount = 0;
        var failureMessages = new List<string>();
        var gate = new object();

        await Parallel.ForEachAsync(
            repositories,
            new ParallelOptions { MaxDegreeOfParallelism = 4, CancellationToken = ct },
            async (repo, token) =>
            {
                try
                {
                    var findResource = await repo.GetResourceAsync<FindPackageByIdResource>(token);
                    if (findResource == null)
                    {
                        lock (gate)
                        {
                            failureMessages.Add($"{SanitizeSourceForError(repo.PackageSource.Source)}: FindPackageByIdResource unavailable");
                        }
                        return;
                    }

                    var versions = await findResource.GetAllVersionsAsync(
                        packageId,
                        cacheContext,
                        NullLogger.Instance,
                        token);

                    lock (gate)
                    {
                        successCount++;
                        if (versions != null)
                        {
                            allVersions.AddRange(versions);
                        }
                    }
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    lock (gate)
                    {
                        failureMessages.Add($"{SanitizeSourceForError(repo.PackageSource.Source)}: {SanitizeErrorMessage(ex.Message)}");
                    }
                }
            });

        var filteredVersions = workspaceRange != null
            ? allVersions.Where(v => SatisfiesVersionRange(workspaceRange, v)).ToList()
            : allVersions;

        if (filteredVersions.Count > 0)
        {
            return (SelectBestVersion(filteredVersions), workspaceRange != null ? "workspace" : "feed-latest");
        }

        // 4. Offline fallback from local caches (when explicit --nuget-source had no match or was unavailable)
        var offlineVersions = FindCachedVersions(packageId, settings);
        if (workspaceRange != null)
        {
            offlineVersions = offlineVersions.Where(v => SatisfiesVersionRange(workspaceRange, v)).ToList();
        }
        if (offlineVersions.Count > 0)
        {
            return (SelectBestVersion(offlineVersions), workspaceRange != null ? "workspace" : "cache-latest");
        }

        var globalPackagesFolder = GetGlobalPackagesFolder(settings);
        if (successCount == 0 && failureMessages.Count > 0)
        {
            throw new NavException(
                "NUGET_SOURCE_UNAVAILABLE",
                $"Package '{packageId}' was not found in NUGET_PACKAGES ('{globalPackagesFolder}') and NuGet source(s) could not be reached: {string.Join("; ", failureMessages)}",
                hint: $"If running offline, ensure '{packageId}' is cached under '{globalPackagesFolder}' or pass --nuget-source <local-feed-dir>.",
                nuGetPackagesPath: globalPackagesFolder);
        }

        throw new NavException(
            "PACKAGE_NOT_FOUND",
            $"Package '{packageId}' was not found in NUGET_PACKAGES ('{globalPackagesFolder}') or any configured NuGet source.",
            hint: $"Verify package ID '{packageId}' exists in '{globalPackagesFolder}' or pass --nuget-source <feed>.",
            nuGetPackagesPath: globalPackagesFolder);
    }

    internal static bool SatisfiesVersionRange(VersionRange range, NuGetVersion version) =>
        range.IsFloating
            ? (range.Float.Satisfies(version) && range.Satisfies(version))
            : range.Satisfies(version);

    private static NuGetVersion SelectBestVersion(IEnumerable<NuGetVersion> versions)
    {
        var distinct = versions.Distinct().ToList();
        var bestStable = distinct.Where(v => !v.IsPrerelease).OrderByDescending(v => v).FirstOrDefault();
        return bestStable ?? distinct.OrderByDescending(v => v).First();
    }

    private NuGetVersion? TryResolveVersionFromWorkspace(
        RoslynWorkspaceSnapshot? snapshot,
        WorkspaceProjectMetadata? workspaceMeta,
        string packageId,
        ISettings settings,
        bool allowCachedRangeResolution = true)
    {
        var idLower = packageId.ToLowerInvariant();
        var foundVersions = new List<NuGetVersion>();

        // Pattern: .../<id-lower>/<version>/(lib|ref)/...
        var segmentMarker = $"/{idLower}/";

        if (snapshot != null)
        {
            foreach (var project in snapshot.Solution.Projects)
            {
                foreach (var reference in project.MetadataReferences)
                {
                    if (reference is not PortableExecutableReference peRef || string.IsNullOrWhiteSpace(peRef.FilePath))
                    {
                        continue;
                    }

                    var norm = peRef.FilePath.Replace('\\', '/');
                    var searchFrom = 0;
                    while (true)
                    {
                        var idx = norm.IndexOf(segmentMarker, searchFrom, StringComparison.OrdinalIgnoreCase);
                        if (idx < 0)
                        {
                            break;
                        }

                        searchFrom = idx + 1;
                        var rest = norm[(idx + segmentMarker.Length)..];
                        var slashIdx = rest.IndexOf('/');
                        if (slashIdx <= 0)
                        {
                            continue;
                        }

                        var afterVer = rest[(slashIdx + 1)..];
                        if (!afterVer.StartsWith("lib/", StringComparison.OrdinalIgnoreCase) &&
                            !afterVer.StartsWith("ref/", StringComparison.OrdinalIgnoreCase) &&
                            !afterVer.StartsWith("runtimes/", StringComparison.OrdinalIgnoreCase))
                        {
                            continue;
                        }

                        var verCandidate = rest[..slashIdx];
                        if (NuGetVersion.TryParse(verCandidate, out var parsedVer))
                        {
                            foundVersions.Add(parsedVer);
                            break;
                        }
                    }
                }

                if (!string.IsNullOrWhiteSpace(project.FilePath))
                {
                    var projDir = Path.GetDirectoryName(project.FilePath);
                    if (!string.IsNullOrWhiteSpace(projDir))
                    {
                        var assetsPath = Path.Combine(projDir, "obj", "project.assets.json");
                        if (File.Exists(assetsPath))
                        {
                            var assetsVer = TryReadVersionFromProjectAssets(assetsPath, packageId);
                            if (assetsVer != null)
                            {
                                foundVersions.Add(assetsVer);
                            }
                        }

                        var lockPath = Path.Combine(projDir, "packages.lock.json");
                        if (File.Exists(lockPath))
                        {
                            var lockVer = TryReadVersionFromPackagesLock(lockPath, packageId);
                            if (lockVer != null)
                            {
                                foundVersions.Add(lockVer);
                            }
                        }
                    }
                }
            }
        }

        if (foundVersions.Count == 0 && workspaceMeta != null)
        {
            foreach (var assetsPath in workspaceMeta.AssetsFilePaths ?? [])
            {
                var assetsVer = TryReadVersionFromProjectAssets(assetsPath, packageId);
                if (assetsVer != null)
                {
                    foundVersions.Add(assetsVer);
                }
            }

            foreach (var lockPath in workspaceMeta.PackagesLockFilePaths ?? [])
            {
                var lockVer = TryReadVersionFromPackagesLock(lockPath, packageId);
                if (lockVer != null)
                {
                    foundVersions.Add(lockVer);
                }
            }
        }

        if (foundVersions.Count == 0 && workspaceMeta != null)
        {
            List<NuGetVersion>? cachedForPkg = null;

            void TryAddDeclaredVersion(string? rawVer)
            {
                if (string.IsNullOrWhiteSpace(rawVer))
                {
                    return;
                }

                var trimmed = rawVer.Trim();
                if (NuGetVersion.TryParse(trimmed, out var exactVer))
                {
                    foundVersions.Add(exactVer);
                    return;
                }

                if (VersionRange.TryParse(trimmed, out var range))
                {
                    if (allowCachedRangeResolution)
                    {
                        cachedForPkg ??= FindCachedVersions(packageId, settings);
                        var matching = cachedForPkg.Where(v => SatisfiesVersionRange(range, v)).ToList();
                        if (matching.Count > 0)
                        {
                            foundVersions.Add(SelectBestVersion(matching));
                            return;
                        }
                    }

                    if (range.IsMinInclusive &&
                        !range.IsFloating &&
                        range.HasUpperBound &&
                        range.IsMaxInclusive &&
                        range.MinVersion != null &&
                        range.MinVersion == range.MaxVersion)
                    {
                        foundVersions.Add(range.MinVersion);
                    }
                }
            }

            foreach (var pkgRef in workspaceMeta.PackageReferences)
            {
                if (string.Equals(pkgRef.PackageId, packageId, StringComparison.OrdinalIgnoreCase))
                {
                    TryAddDeclaredVersion(pkgRef.Version);
                }
            }

            if (foundVersions.Count == 0 &&
                workspaceMeta.CentralPackageVersions.TryGetValue(packageId, out var cpmVer))
            {
                TryAddDeclaredVersion(cpmVer);
            }
        }

        return foundVersions.Count > 0 ? foundVersions.OrderByDescending(v => v).First() : null;
    }

    private static VersionRange? TryGetWorkspaceVersionRange(WorkspaceProjectMetadata? workspaceMeta, string packageId)
    {
        if (workspaceMeta == null)
        {
            return null;
        }

        foreach (var pkgRef in workspaceMeta.PackageReferences)
        {
            if (string.Equals(pkgRef.PackageId, packageId, StringComparison.OrdinalIgnoreCase) &&
                !string.IsNullOrWhiteSpace(pkgRef.Version) &&
                VersionRange.TryParse(pkgRef.Version.Trim(), out var range))
            {
                return range;
            }
        }

        if (workspaceMeta.CentralPackageVersions.TryGetValue(packageId, out var cpmVer) &&
            !string.IsNullOrWhiteSpace(cpmVer) &&
            VersionRange.TryParse(cpmVer.Trim(), out var cpmRange))
        {
            return cpmRange;
        }

        return null;
    }

    private static NuGetVersion? TryReadVersionFromProjectAssets(string assetsPath, string packageId)
    {
        try
        {
            using var stream = File.OpenRead(assetsPath);
            using var doc = JsonDocument.Parse(stream);
            if (!doc.RootElement.TryGetProperty("libraries", out var libraries) ||
                libraries.ValueKind != JsonValueKind.Object)
            {
                return null;
            }

            var prefix = packageId + "/";
            var found = new List<NuGetVersion>();
            foreach (var prop in libraries.EnumerateObject())
            {
                if (!prop.Name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                if (prop.Value.TryGetProperty("type", out var typeProp) &&
                    !string.Equals(typeProp.GetString(), "package", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                var verStr = prop.Name[prefix.Length..];
                if (NuGetVersion.TryParse(verStr, out var ver))
                {
                    found.Add(ver);
                }
            }

            return found.Count > 0 ? found.OrderByDescending(v => v).First() : null;
        }
        catch
        {
            // Ignore malformed project.assets.json
        }

        return null;
    }

    private static NuGetVersion? TryReadVersionFromPackagesLock(string lockPath, string packageId)
    {
        try
        {
            using var stream = File.OpenRead(lockPath);
            using var doc = JsonDocument.Parse(stream);
            if (!doc.RootElement.TryGetProperty("dependencies", out var deps) ||
                deps.ValueKind != JsonValueKind.Object)
            {
                return null;
            }

            var found = new List<NuGetVersion>();
            foreach (var tfmProp in deps.EnumerateObject())
            {
                if (tfmProp.Value.ValueKind != JsonValueKind.Object)
                {
                    continue;
                }

                foreach (var pkgProp in tfmProp.Value.EnumerateObject())
                {
                    if (!string.Equals(pkgProp.Name, packageId, StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    if (pkgProp.Value.TryGetProperty("resolved", out var resolvedProp) &&
                        resolvedProp.ValueKind == JsonValueKind.String &&
                        NuGetVersion.TryParse(resolvedProp.GetString(), out var ver))
                    {
                        found.Add(ver);
                    }
                }
            }

            return found.Count > 0 ? found.OrderByDescending(v => v).First() : null;
        }
        catch
        {
            // Ignore malformed packages.lock.json
        }

        return null;
    }

    private List<NuGetVersion> FindCachedVersions(string packageId, ISettings settings)
    {
        if (!IsValidPackageId(packageId))
        {
            return [];
        }

        var versions = new List<NuGetVersion>();
        var idLower = packageId.ToLowerInvariant();

        var csnavIdDir = Path.Combine(_getPackagesDirectory(), idLower);
        if (Directory.Exists(csnavIdDir))
        {
            try
            {
                foreach (var verDir in Directory.EnumerateDirectories(csnavIdDir))
                {
                    if (!File.Exists(Path.Combine(verDir, ".complete")))
                    {
                        continue;
                    }
                    var folderName = Path.GetFileName(verDir);
                    if (NuGetVersion.TryParse(folderName, out var ver))
                    {
                        versions.Add(ver);
                    }
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Best-effort enumeration
            }
        }

        var globalPackagesFolder = GetGlobalPackagesFolder(settings);
        if (!string.IsNullOrWhiteSpace(globalPackagesFolder))
        {
            var globalIdDir = FindSubdirectoryCaseInsensitive(globalPackagesFolder, idLower);
            if (globalIdDir != null && Directory.Exists(globalIdDir))
            {
                try
                {
                    foreach (var verDir in Directory.EnumerateDirectories(globalIdDir))
                    {
                        if (!IsCompleteGlobalPackageDirectory(verDir))
                        {
                            continue;
                        }
                        var folderName = Path.GetFileName(verDir);
                        if (NuGetVersion.TryParse(folderName, out var ver))
                        {
                            versions.Add(ver);
                        }
                    }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    // Best-effort enumeration
                }
            }
        }

        return versions;
    }

    private static string? FindGlobalPackageVersionDir(string globalPackagesFolder, string packageId, NuGetVersion version)
    {
        var idLower = packageId.ToLowerInvariant();
        var verLower = version.ToNormalizedString().ToLowerInvariant();

        var exact = Path.Combine(globalPackagesFolder, idLower, verLower);
        if (Directory.Exists(exact))
        {
            return exact;
        }

        var idDir = FindSubdirectoryCaseInsensitive(globalPackagesFolder, idLower);
        if (idDir == null)
        {
            return null;
        }

        var exactVer = Path.Combine(idDir, verLower);
        if (Directory.Exists(exactVer))
        {
            return exactVer;
        }

        try
        {
            foreach (var dir in Directory.EnumerateDirectories(idDir))
            {
                var name = Path.GetFileName(dir);
                if (NuGetVersion.TryParse(name, out var parsed) && parsed == version)
                {
                    return dir;
                }
            }
        }
        catch
        {
            // Ignore directory enumeration failures
        }

        return null;
    }

    private (string PackageDirectory, bool IsCsnavCache, string CanonicalId)? TryFindCachedPackageDirectory(
        string packageId,
        NuGetVersion version,
        ISettings settings)
    {
        if (!IsValidPackageId(packageId))
        {
            return null;
        }

        var idLower = packageId.ToLowerInvariant();
        var verLower = version.ToNormalizedString().ToLowerInvariant();
        var csnavPkgDir = Path.Combine(_getPackagesDirectory(), idLower, verLower);
        var completeMarker = Path.Combine(csnavPkgDir, ".complete");

        if (File.Exists(completeMarker))
        {
            var (canonicalId, _, _) = TryReadNuspecMetadata(Path.Combine(csnavPkgDir, "package.nuspec"));
            return (csnavPkgDir, true, canonicalId ?? packageId);
        }

        var globalPackagesFolder = GetGlobalPackagesFolder(settings);
        if (!string.IsNullOrWhiteSpace(globalPackagesFolder))
        {
            var globalPkgDir = FindGlobalPackageVersionDir(globalPackagesFolder, packageId, version);
            if (globalPkgDir != null && IsCompleteGlobalPackageDirectory(globalPkgDir))
            {
                var nuspec = FindNuspecFile(globalPkgDir, isCsnavCache: false);
                var (canonicalId, _, _) = TryReadNuspecMetadata(nuspec);
                return (globalPkgDir, false, canonicalId ?? packageId);
            }
        }

        return null;
    }

    private async Task<(string PackageDirectory, bool IsCsnavCache, string CanonicalId)> EnsurePackageExtractedAsync(
        string packageId,
        NuGetVersion version,
        IReadOnlyList<SourceRepository> repositories,
        ISettings settings,
        CancellationToken ct)
    {
        if (!IsValidPackageId(packageId))
        {
            throw new NavException("INVALID_PACKAGE_SPEC", $"Invalid NuGet package identifier '{packageId}'.");
        }

        var cachedHit = TryFindCachedPackageDirectory(packageId, version, settings);
        if (cachedHit != null)
        {
            return cachedHit.Value;
        }

        var idLower = packageId.ToLowerInvariant();
        var verLower = version.ToNormalizedString().ToLowerInvariant();
        var packagesRoot = GetWritablePackagesDirectory();
        var csnavPkgDir = Path.Combine(packagesRoot, idLower, verLower);
        var completeMarker = Path.Combine(csnavPkgDir, ".complete");
        var globalPackagesFolder = GetGlobalPackagesFolder(settings);

        var packagesRootFull = Path.GetFullPath(packagesRoot);
        if (!packagesRootFull.EndsWith(Path.DirectorySeparatorChar))
        {
            packagesRootFull += Path.DirectorySeparatorChar;
        }
        var csnavPkgDirFull = Path.GetFullPath(csnavPkgDir);
        var pathComparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        if (!csnavPkgDirFull.StartsWith(packagesRootFull, pathComparison))
        {
            throw new NavException("INVALID_PACKAGE_SPEC", $"Invalid NuGet package cache path for '{packageId}@{version.ToNormalizedString()}'.");
        }

        // 3. Cross-process lock + atomic extraction into PmadCSharpNav cache
        try
        {
            Directory.CreateDirectory(packagesRoot);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new NavException(
                "NUGET_SOURCE_UNAVAILABLE",
                $"Package '{packageId}@{version.ToNormalizedString()}' was not found in NUGET_PACKAGES ('{globalPackagesFolder}') and the csnav cache ('{packagesRoot}') is not writable: {ex.Message}",
                hint: $"Ensure '{packageId}@{version.ToNormalizedString()}' is present in NUGET_PACKAGES ('{globalPackagesFolder}').",
                nuGetPackagesPath: globalPackagesFolder);
        }

        var lockPath = Path.Combine(packagesRoot, $"{idLower}.{verLower}.lock");
        using var fileLock = await AcquireFileLockAsync(lockPath, TimeSpan.FromSeconds(30), ct);

        if (File.Exists(completeMarker))
        {
            var (canonicalId, _, _) = TryReadNuspecMetadata(Path.Combine(csnavPkgDir, "package.nuspec"));
            return (csnavPkgDir, true, canonicalId ?? packageId);
        }

        var stagingDir = Path.Combine(packagesRoot, $"{idLower}.{verLower}.staging.{Guid.NewGuid():N}");
        Directory.CreateDirectory(stagingDir);
        var nupkgTempPath = Path.Combine(stagingDir, "package.nupkg.tmp");

        try
        {
            using var cacheContext = new SourceCacheContext();
            var downloaded = false;
            var responded = false;
            var errors = new List<string>();
            var corruptErrors = new List<string>();

            foreach (var repo in repositories)
            {
                try
                {
                    var findResource = await repo.GetResourceAsync<FindPackageByIdResource>(ct);
                    if (findResource == null)
                    {
                        errors.Add($"{SanitizeSourceForError(repo.PackageSource.Source)}: FindPackageByIdResource unavailable");
                        continue;
                    }

                    long downloadedBytes;
                    using (var fileStream = new FileStream(nupkgTempPath, FileMode.Create, FileAccess.Write, FileShare.None))
                    using (var boundedStream = new BoundedWriteStream(fileStream, MaxNupkgDownloadBytes))
                    {
                        var ok = await findResource.CopyNupkgToStreamAsync(
                            packageId,
                            version,
                            boundedStream,
                            cacheContext,
                            NullLogger.Instance,
                            ct);

                        responded = true;
                        downloadedBytes = fileStream.Length;
                        if (ok && downloadedBytes > 0)
                        {
                            downloaded = true;
                        }
                    }

                    if (downloaded)
                    {
                        break;
                    }
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex) when (ex is InvalidDataException or PackageSizeLimitExceededException or XmlException or PackagingException)
                {
                    responded = true;
                    corruptErrors.Add($"{SanitizeSourceForError(repo.PackageSource.Source)}: {SanitizeErrorMessage(ex.Message)}");
                }
                catch (Exception ex)
                {
                    errors.Add($"{SanitizeSourceForError(repo.PackageSource.Source)}: {SanitizeErrorMessage(ex.Message)}");
                }
            }

            if (!downloaded)
            {
                if (corruptErrors.Count > 0 && errors.Count == 0)
                {
                    throw new NavException(
                        "PACKAGE_CORRUPT",
                        $"Failed to extract NuGet package '{packageId}@{version.ToNormalizedString()}': {string.Join("; ", corruptErrors)}");
                }

                var otherCached = FindCachedVersions(packageId, settings);
                var cachedNote = otherCached.Count > 0
                    ? $" Cached version(s) found in '{globalPackagesFolder}': {string.Join(", ", otherCached.OrderByDescending(v => v).Select(v => v.ToNormalizedString()))}. Pass --package {packageId}@<version> to inspect a cached version."
                    : $" Ensure '{packageId}@{version.ToNormalizedString()}' is cached under '{globalPackagesFolder}' when running offline.";
                var partialErrorsNote = errors.Count > 0
                    ? $" Source errors: {string.Join("; ", errors)}."
                    : string.Empty;

                if (!responded && errors.Count > 0)
                {
                    throw new NavException(
                        "NUGET_SOURCE_UNAVAILABLE",
                        $"Unable to download '{packageId}@{version.ToNormalizedString()}' (and not found in NUGET_PACKAGES '{globalPackagesFolder}'): {string.Join("; ", errors)}",
                        hint: cachedNote.Trim(),
                        nuGetPackagesPath: globalPackagesFolder);
                }

                throw new NavException(
                    "PACKAGE_NOT_FOUND",
                    $"Package '{packageId}@{version.ToNormalizedString()}' was not found in NUGET_PACKAGES ('{globalPackagesFolder}') or any configured NuGet source.{partialErrorsNote}",
                    hint: cachedNote.Trim(),
                    nuGetPackagesPath: globalPackagesFolder);
            }

            string extractedId = packageId;
            try
            {
                long totalExtractedBytes = 0;
                using var readStream = File.OpenRead(nupkgTempPath);
                using var archive = new ZipArchive(readStream, ZipArchiveMode.Read);

                string? readmeEntryPath = null;
                ZipArchiveEntry? nuspecEntry = null;
                var stagedLibRoot = Path.Combine(stagingDir, "lib");
                var stagedRefRoot = Path.Combine(stagingDir, "ref");

                foreach (var entry in archive.Entries)
                {
                    ct.ThrowIfCancellationRequested();
                    var normalizedEntry = entry.FullName.Replace('\\', '/').TrimStart('/');
                    if (string.IsNullOrEmpty(normalizedEntry) || normalizedEntry.EndsWith('/'))
                    {
                        continue;
                    }

                    if (normalizedEntry.Split('/').Any(seg => seg == ".."))
                    {
                        throw new InvalidOperationException($"Unsafe archive entry path '{entry.FullName}'.");
                    }

                    if (!normalizedEntry.Contains('/', StringComparison.Ordinal) &&
                        normalizedEntry.EndsWith(".nuspec", StringComparison.OrdinalIgnoreCase))
                    {
                        nuspecEntry = entry;
                        continue;
                    }

                    if (normalizedEntry.StartsWith("lib/", StringComparison.OrdinalIgnoreCase))
                    {
                        totalExtractedBytes = await ExtractEntrySafelyAsync(
                            entry, stagedLibRoot, normalizedEntry["lib/".Length..], totalExtractedBytes, ct);
                    }
                    else if (normalizedEntry.StartsWith("ref/", StringComparison.OrdinalIgnoreCase))
                    {
                        totalExtractedBytes = await ExtractEntrySafelyAsync(
                            entry, stagedRefRoot, normalizedEntry["ref/".Length..], totalExtractedBytes, ct);
                    }
                }

                if (nuspecEntry != null)
                {
                    var stagedNuspec = Path.Combine(stagingDir, "package.nuspec");
                    totalExtractedBytes = await ExtractStreamBoundedAsync(nuspecEntry, stagedNuspec, totalExtractedBytes, ct);

                    using var nuspecStream = File.OpenRead(stagedNuspec);
                    var reader = new NuspecReader(nuspecStream);
                    var rawId = reader.GetId();
                    extractedId = !string.IsNullOrWhiteSpace(rawId) ? rawId : packageId;
                    readmeEntryPath = NormalizeArchiveRelativePath(reader.GetReadme());
                }

                ZipArchiveEntry? readmeEntry = null;
                if (!string.IsNullOrWhiteSpace(readmeEntryPath))
                {
                    readmeEntry = archive.Entries.FirstOrDefault(e =>
                        string.Equals(NormalizeArchiveRelativePath(e.FullName), readmeEntryPath, StringComparison.OrdinalIgnoreCase));
                }

                readmeEntry ??= archive.Entries.FirstOrDefault(e =>
                    string.Equals(NormalizeArchiveRelativePath(e.FullName), "readme.md", StringComparison.OrdinalIgnoreCase));

                if (readmeEntry != null)
                {
                    var stagedReadme = Path.Combine(stagingDir, "readme.md");
                    totalExtractedBytes = await ExtractStreamBoundedAsync(readmeEntry, stagedReadme, totalExtractedBytes, ct);
                }
            }
            catch (NavException)
            {
                throw;
            }
            catch (Exception ex) when (ex is InvalidDataException or XmlException or PackagingException or InvalidOperationException)
            {
                throw new NavException(
                    "PACKAGE_CORRUPT",
                    $"Failed to extract NuGet package '{packageId}@{version.ToNormalizedString()}': {ex.Message}");
            }

            if (File.Exists(nupkgTempPath))
            {
                File.Delete(nupkgTempPath);
            }

            // Write .complete inside stagingDir BEFORE moving atomically into place
            await File.WriteAllTextAsync(Path.Combine(stagingDir, ".complete"), string.Empty, CancellationToken.None);

            Directory.CreateDirectory(Path.GetDirectoryName(csnavPkgDir)!);
            string? trashDir = null;
            if (Directory.Exists(csnavPkgDir))
            {
                trashDir = Path.Combine(packagesRoot, $"{idLower}.{verLower}.trash.{Guid.NewGuid():N}");
                MoveDirectoryWithRetry(csnavPkgDir, trashDir);
            }

            Directory.Move(stagingDir, csnavPkgDir);
            if (trashDir != null && Directory.Exists(trashDir))
            {
                try
                {
                    Directory.Delete(trashDir, recursive: true);
                }
                catch
                {
                    // Best effort cleanup of replaced directory
                }
            }
            return (csnavPkgDir, true, extractedId);
        }
        finally
        {
            if (Directory.Exists(stagingDir))
            {
                try
                {
                    Directory.Delete(stagingDir, recursive: true);
                }
                catch
                {
                    // Best effort staging cleanup
                }
            }
        }
    }

    private static string? NormalizeArchiveRelativePath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return null;
        }

        var normalized = path.Replace('\\', '/').Trim().TrimStart('/');
        while (normalized.StartsWith("./", StringComparison.Ordinal))
        {
            normalized = normalized[2..];
        }
        return normalized;
    }

    private static void MoveDirectoryWithRetry(string sourceDir, string destinationDir)
    {
        for (int attempt = 0; attempt < 5; attempt++)
        {
            try
            {
                Directory.Move(sourceDir, destinationDir);
                return;
            }
            catch (Exception ex) when ((ex is IOException or UnauthorizedAccessException) && attempt < 4)
            {
                Thread.Sleep(50);
            }
        }

        Directory.Move(sourceDir, destinationDir);
    }

    private static async Task<long> ExtractEntrySafelyAsync(
        ZipArchiveEntry entry,
        string targetRoot,
        string normalizedRelativePath,
        long totalExtractedBytes,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(normalizedRelativePath))
        {
            throw new InvalidOperationException($"Unsafe archive entry path '{entry.FullName}'.");
        }

        var fullRoot = Path.GetFullPath(targetRoot);
        if (!fullRoot.EndsWith(Path.DirectorySeparatorChar))
        {
            fullRoot += Path.DirectorySeparatorChar;
        }

        var relativeOsPath = normalizedRelativePath.Replace('/', Path.DirectorySeparatorChar);
        if (Path.IsPathRooted(relativeOsPath))
        {
            throw new InvalidOperationException($"Unsafe archive entry path '{entry.FullName}'.");
        }

        var destinationPath = Path.GetFullPath(Path.Combine(fullRoot, relativeOsPath));
        var pathComparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        if (!destinationPath.StartsWith(fullRoot, pathComparison))
        {
            throw new InvalidOperationException($"Unsafe archive entry path '{entry.FullName}'.");
        }

        Directory.CreateDirectory(Path.GetDirectoryName(destinationPath)!);
        return await ExtractStreamBoundedAsync(entry, destinationPath, totalExtractedBytes, ct);
    }

    private static async Task<long> ExtractStreamBoundedAsync(
        ZipArchiveEntry entry,
        string destinationPath,
        long totalExtractedBytes,
        CancellationToken ct)
    {
        using var src = entry.Open();
        using var dst = File.Create(destinationPath);
        var buffer = new byte[16 * 1024];
        int read;
        while ((read = await src.ReadAsync(buffer, ct)) > 0)
        {
            totalExtractedBytes += read;
            if (totalExtractedBytes > MaxExtractedPackageBytes)
            {
                throw new InvalidOperationException($"Package uncompressed size exceeds maximum allowed {MaxExtractedPackageBytes} bytes.");
            }
            await dst.WriteAsync(buffer.AsMemory(0, read), ct);
        }

        return totalExtractedBytes;
    }

    private sealed class PackageSizeLimitExceededException(string message) : Exception(message);

    private sealed class BoundedWriteStream(Stream inner, long maxBytes) : Stream
    {
        private long _written;

        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => inner.CanWrite;
        public override long Length => inner.Length;
        public override long Position { get => inner.Position; set => throw new NotSupportedException(); }
        public override void Flush() => inner.Flush();
        public override Task FlushAsync(CancellationToken cancellationToken) => inner.FlushAsync(cancellationToken);
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => inner.SetLength(value);

        public override void Write(byte[] buffer, int offset, int count)
        {
            _written += count;
            if (_written > maxBytes)
            {
                throw new PackageSizeLimitExceededException($"Package download exceeds maximum allowed {maxBytes} bytes.");
            }
            inner.Write(buffer, offset, count);
        }

        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        {
            _written += count;
            if (_written > maxBytes)
            {
                throw new PackageSizeLimitExceededException($"Package download exceeds maximum allowed {maxBytes} bytes.");
            }
            return inner.WriteAsync(buffer, offset, count, cancellationToken);
        }

        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            _written += buffer.Length;
            if (_written > maxBytes)
            {
                throw new PackageSizeLimitExceededException($"Package download exceeds maximum allowed {maxBytes} bytes.");
            }
            return inner.WriteAsync(buffer, cancellationToken);
        }
    }

    private async Task<IReadOnlyList<string>> ResolveOneHopDependenciesAsync(
        string primaryPackageId,
        string? nuspecPath,
        NuGetFramework targetFramework,
        bool allowTfmFallback,
        IReadOnlyList<SourceRepository> allRepositories,
        ISettings settings,
        RoslynWorkspaceSnapshot? roslynSnapshot,
        WorkspaceProjectMetadata? workspaceMeta,
        bool offlineOnly,
        bool hasExplicitNuGetSource,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(nuspecPath) || !File.Exists(nuspecPath))
        {
            return [];
        }

        List<PackageDependency> directDeps;
        try
        {
            using var stream = File.OpenRead(nuspecPath);
            var reader = new NuspecReader(stream);
            var groups = reader.GetDependencyGroups().ToList();
            if (groups.Count == 0)
            {
                return [];
            }

            var reducer = new FrameworkReducer();
            var nearestFramework = reducer.GetNearest(targetFramework, groups.Select(g => g.TargetFramework));
            var selectedGroup = nearestFramework != null
                ? groups.FirstOrDefault(g => g.TargetFramework.Equals(nearestFramework))
                : null;

            if (selectedGroup == null && allowTfmFallback)
            {
                selectedGroup = groups
                    .Where(g => !g.TargetFramework.IsUnsupported)
                    .OrderByDescending(g => GetFrameworkPriority(g.TargetFramework))
                    .ThenByDescending(g => g.TargetFramework.Version)
                    .ThenBy(g => g.TargetFramework.HasPlatform ? 1 : 0)
                    .FirstOrDefault() ?? groups.FirstOrDefault();
            }

            if (selectedGroup == null)
            {
                return [];
            }

            directDeps = selectedGroup.Packages
                .Where(p => !ShouldSkipDependency(p.Id, primaryPackageId, targetFramework))
                .ToList();
        }
        catch
        {
            return [];
        }

        if (directDeps.Count == 0)
        {
            return [];
        }

        var resolvedAssembliesByDepIndex = new ConcurrentDictionary<int, IReadOnlyList<string>>();

        await Parallel.ForEachAsync(
            directDeps.Select((dep, index) => (dep, index)),
            new ParallelOptions { MaxDegreeOfParallelism = 4, CancellationToken = ct },
            async (item, token) =>
            {
                try
                {
                    var depRepositories = FilterRepositoriesByPackageSourceMapping(
                        allRepositories, settings, item.dep.Id, hasExplicitNuGetSource);

                    var depVersion = await ResolveDependencyVersionAsync(
                        item.dep.Id,
                        item.dep.VersionRange,
                        depRepositories,
                        settings,
                        roslynSnapshot,
                        workspaceMeta,
                        offlineOnly,
                        hasExplicitNuGetSource,
                        token);

                    if (depVersion == null)
                    {
                        return;
                    }

                    string? depDir;
                    if (offlineOnly)
                    {
                        var cached = TryFindCachedPackageDirectory(item.dep.Id, depVersion, settings);
                        if (cached == null)
                        {
                            return;
                        }
                        depDir = cached.Value.PackageDirectory;
                    }
                    else
                    {
                        var extracted = await EnsurePackageExtractedAsync(
                            item.dep.Id,
                            depVersion,
                            depRepositories,
                            settings,
                            token);
                        depDir = extracted.PackageDirectory;
                    }

                    var (dlls, _, _) = SelectTargetFrameworkAssemblies(depDir, targetFramework, allowFallbackToHighest: allowTfmFallback);
                    if (dlls.Count > 0)
                    {
                        resolvedAssembliesByDepIndex[item.index] = dlls;
                    }
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested)
                {
                    throw;
                }
                catch
                {
                    // Best-effort 1-hop dependency resolution
                }
            });

        var result = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < directDeps.Count; i++)
        {
            if (resolvedAssembliesByDepIndex.TryGetValue(i, out var dlls))
            {
                foreach (var dll in dlls)
                {
                    if (seen.Add(dll))
                    {
                        result.Add(dll);
                    }
                }
            }
        }

        return result;
    }

    private async Task<NuGetVersion?> ResolveDependencyVersionAsync(
        string depId,
        VersionRange? range,
        IReadOnlyList<SourceRepository> repositories,
        ISettings settings,
        RoslynWorkspaceSnapshot? roslynSnapshot,
        WorkspaceProjectMetadata? workspaceMeta,
        bool offlineOnly,
        bool hasExplicitNuGetSource,
        CancellationToken ct)
    {
        var wsDepVer = TryResolveVersionFromWorkspace(roslynSnapshot, workspaceMeta, depId, settings);
        var cachedVersions = FindCachedVersions(depId, settings);
        if (cachedVersions.Count > 0)
        {
            var matchingCached = range != null
                ? cachedVersions.Where(v => SatisfiesVersionRange(range, v)).ToList()
                : cachedVersions;

            if (matchingCached.Count > 0)
            {
                if (wsDepVer != null && matchingCached.Contains(wsDepVer))
                {
                    return wsDepVer;
                }

                if (offlineOnly || !hasExplicitNuGetSource)
                {
                    // Prefer already-cached compatible version when offline or no explicit feed is forced
                    if (range is { IsMinInclusive: true, IsFloating: false, MinVersion: not null } &&
                        matchingCached.Contains(range.MinVersion))
                    {
                        return range.MinVersion;
                    }
                    return SelectBestVersion(matchingCached);
                }
            }
        }

        if (offlineOnly)
        {
            return null;
        }

        if (wsDepVer != null && (range == null || SatisfiesVersionRange(range, wsDepVer)))
        {
            return wsDepVer;
        }

        // Short-circuit only for exact pinned range (e.g. [1.0.0])
        if (range is { IsMinInclusive: true, IsFloating: false, HasUpperBound: true, IsMaxInclusive: true, MinVersion: not null } &&
            range.MinVersion == range.MaxVersion)
        {
            return range.MinVersion;
        }

        using var cacheContext = new SourceCacheContext();
        var candidates = new List<NuGetVersion>();

        foreach (var repo in repositories)
        {
            try
            {
                var findResource = await repo.GetResourceAsync<FindPackageByIdResource>(ct);
                if (findResource == null)
                {
                    continue;
                }

                var versions = await findResource.GetAllVersionsAsync(depId, cacheContext, NullLogger.Instance, ct);
                if (versions != null)
                {
                    candidates.AddRange(versions);
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch
            {
                // Best effort across sources
            }
        }

        if (candidates.Count == 0)
        {
            candidates.AddRange(cachedVersions);
        }

        if (candidates.Count == 0)
        {
            return range is { IsMinInclusive: true, IsFloating: false, MinVersion: not null }
                ? range.MinVersion
                : null;
        }

        var matching = range != null
            ? candidates.Where(v => SatisfiesVersionRange(range, v)).ToList()
            : candidates;

        if (matching.Count == 0)
        {
            return range is { IsMinInclusive: true, IsFloating: false, MinVersion: not null }
                ? range.MinVersion
                : null;
        }

        if (range is { IsMinInclusive: true, IsFloating: false, MinVersion: not null } &&
            matching.Contains(range.MinVersion))
        {
            return range.MinVersion;
        }

        // For dependency ranges, NuGet prefers lowest compatible version unless floating
        if (range is { IsFloating: false })
        {
            var distinct = matching.Distinct().ToList();
            var lowestStable = distinct.Where(v => !v.IsPrerelease).OrderBy(v => v).FirstOrDefault();
            return lowestStable ?? distinct.OrderBy(v => v).First();
        }

        return SelectBestVersion(matching);
    }

    internal static bool ShouldSkipDependency(string dependencyId, string primaryPackageId, NuGetFramework? targetFramework = null)
    {
        if (!IsValidPackageId(dependencyId))
        {
            return true;
        }

        if (string.Equals(dependencyId, primaryPackageId, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (s_skippedDependencyIds.Contains(dependencyId))
        {
            return true;
        }

        foreach (var prefix in s_skippedDependencyPrefixes)
        {
            if (dependencyId.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        if (dependencyId.StartsWith("System.", StringComparison.OrdinalIgnoreCase))
        {
            if (s_legacySystemFacadeIds.Contains(dependencyId))
            {
                return true;
            }

            if (targetFramework == null ||
                string.Equals(targetFramework.Framework, FrameworkConstants.FrameworkIdentifiers.NetCoreApp, StringComparison.OrdinalIgnoreCase))
            {
                var runtimeDir = RuntimeEnvironment.GetRuntimeDirectory();
                if (!string.IsNullOrWhiteSpace(runtimeDir) &&
                    File.Exists(Path.Combine(runtimeDir, dependencyId + ".dll")))
                {
                    return true;
                }
            }
        }

        return false;
    }

    private static NuGetFramework InferTargetFramework(
        string? explicitFramework,
        RoslynWorkspaceSnapshot? snapshot,
        WorkspaceProjectMetadata? workspaceMeta = null)
    {
        if (!string.IsNullOrWhiteSpace(explicitFramework))
        {
            var parsed = NuGetFramework.ParseFolder(explicitFramework.Trim());
            if (parsed.IsUnsupported)
            {
                throw new NavException("INVALID_REQUEST", $"Unsupported target framework '{explicitFramework}'.");
            }
            return parsed;
        }

        if (snapshot != null)
        {
            var preferredProject = snapshot.GetPreferredProject();
            if (preferredProject != null)
            {
                var nameOpen = preferredProject.Name.LastIndexOf('(');
                var nameClose = preferredProject.Name.LastIndexOf(')');
                if (nameOpen >= 0 && nameClose > nameOpen)
                {
                    var candidate = preferredProject.Name[(nameOpen + 1)..nameClose].Trim();
                    var parsed = NuGetFramework.ParseFolder(candidate);
                    if (IsConcreteFramework(parsed))
                    {
                        return parsed;
                    }
                }

                if (!string.IsNullOrWhiteSpace(preferredProject.OutputFilePath))
                {
                    var segments = preferredProject.OutputFilePath.Replace('\\', '/').Split('/', StringSplitOptions.RemoveEmptyEntries);
                    for (int i = segments.Length - 2; i >= 0; i--)
                    {
                        var seg = segments[i];
                        if (seg.Equals("bin", StringComparison.OrdinalIgnoreCase) ||
                            seg.Equals("obj", StringComparison.OrdinalIgnoreCase))
                        {
                            // Never inspect ancestor repository/user directories above bin/ or obj/
                            break;
                        }

                        if (seg.Equals("Debug", StringComparison.OrdinalIgnoreCase) ||
                            seg.Equals("Release", StringComparison.OrdinalIgnoreCase))
                        {
                            continue;
                        }

                        var parsed = NuGetFramework.ParseFolder(seg);
                        if (IsConcreteFramework(parsed))
                        {
                            return parsed;
                        }
                    }
                }
            }
        }

        if (workspaceMeta is { TargetFrameworks.Count: > 0 })
        {
            var parsedWorkspaceTfms = workspaceMeta.TargetFrameworks
                .Select(NuGetFramework.ParseFolder)
                .Where(IsConcreteFramework)
                .OrderByDescending(GetFrameworkPriority)
                .ThenByDescending(f => f.Version)
                .ThenBy(f => f.HasPlatform ? 1 : 0)
                .ToList();

            if (parsedWorkspaceTfms.Count > 0)
            {
                return parsedWorkspaceTfms[0];
            }
        }

        return NuGetFramework.ParseFolder("net10.0");
    }

    private static bool IsConcreteFramework(NuGetFramework fx) =>
        !fx.IsUnsupported && !fx.IsAny && !fx.IsAgnostic && fx.Version > new Version(0, 0, 0, 0);

    private static int GetFrameworkPriority(NuGetFramework fx)
    {
        if (string.Equals(fx.Framework, FrameworkConstants.FrameworkIdentifiers.NetCoreApp, StringComparison.OrdinalIgnoreCase))
        {
            return 3;
        }
        if (string.Equals(fx.Framework, FrameworkConstants.FrameworkIdentifiers.NetStandard, StringComparison.OrdinalIgnoreCase))
        {
            return 2;
        }
        if (string.Equals(fx.Framework, FrameworkConstants.FrameworkIdentifiers.Net, StringComparison.OrdinalIgnoreCase))
        {
            return 1;
        }
        return 0;
    }

    internal static (IReadOnlyList<string> Assemblies, string? SelectedTfm, bool IsRefOnly) SelectTargetFrameworkAssemblies(
        string packageDir,
        NuGetFramework preferredFramework,
        bool allowFallbackToHighest = true)
    {
        var libDir = FindSubdirectoryCaseInsensitive(packageDir, "lib");
        var refDir = FindSubdirectoryCaseInsensitive(packageDir, "ref");

        // 1. Compatible lib/ match (no incompatible fallback yet)
        if (libDir != null)
        {
            var libExact = SelectFromFolderGroup(libDir, preferredFramework, allowFallbackToHighest: false);
            if (libExact.SelectedTfm != null)
            {
                if (libExact.Assemblies.Count > 0)
                {
                    return (libExact.Assemblies, libExact.SelectedTfm, false);
                }

                // lib/<tfm>/_._ suppresses lower lib/ TFMs; check compatible ref/<tfm>/ before giving up
                if (refDir != null)
                {
                    var refSuppressed = SelectFromFolderGroup(refDir, preferredFramework, allowFallbackToHighest: false);
                    if (refSuppressed.SelectedTfm != null && refSuppressed.Assemblies.Count > 0)
                    {
                        return (refSuppressed.Assemblies, refSuppressed.SelectedTfm, true);
                    }
                }

                return ([], libExact.SelectedTfm, false);
            }
        }

        // 2. Compatible ref/ match before falling back to an incompatible lib/ TFM
        if (refDir != null)
        {
            var refExact = SelectFromFolderGroup(refDir, preferredFramework, allowFallbackToHighest: false);
            if (refExact.SelectedTfm != null)
            {
                return (refExact.Assemblies, refExact.SelectedTfm, true);
            }
        }

        // 3. Fallback to highest available TFM when allowed
        if (allowFallbackToHighest)
        {
            if (libDir != null)
            {
                var libFallback = SelectFromFolderGroup(libDir, preferredFramework, allowFallbackToHighest: true);
                if (libFallback.Assemblies.Count > 0)
                {
                    return (libFallback.Assemblies, libFallback.SelectedTfm, false);
                }
            }

            if (refDir != null)
            {
                var refFallback = SelectFromFolderGroup(refDir, preferredFramework, allowFallbackToHighest: true);
                if (refFallback.Assemblies.Count > 0)
                {
                    return (refFallback.Assemblies, refFallback.SelectedTfm, true);
                }
            }
        }

        return ([], null, false);
    }

    private static (IReadOnlyList<string> Assemblies, string? SelectedTfm) SelectFromFolderGroup(
        string groupRoot,
        NuGetFramework preferredFramework,
        bool allowFallbackToHighest)
    {
        if (!Directory.Exists(groupRoot))
        {
            return ([], null);
        }

        string[] subdirs;
        try
        {
            subdirs = Directory.GetDirectories(groupRoot);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return ([], null);
        }

        var folderByFramework = new Dictionary<NuGetFramework, (string FolderPath, string FolderName, bool IsSuppressionMarker)>();
        foreach (var dir in subdirs)
        {
            var folderName = Path.GetFileName(dir);
            var parsed = NuGetFramework.ParseFolder(folderName);
            if (parsed.IsUnsupported)
            {
                continue;
            }

            var hasDlls = Directory.EnumerateFiles(dir, "*.dll", s_caseInsensitiveFileEnumeration).Any();
            var hasPlaceholder = File.Exists(Path.Combine(dir, "_._"));
            if (hasDlls || hasPlaceholder)
            {
                folderByFramework.TryAdd(parsed, (dir, folderName, !hasDlls && hasPlaceholder));
            }
        }

        if (folderByFramework.Count == 0)
        {
            var topDlls = Directory.GetFiles(groupRoot, "*.dll", s_caseInsensitiveFileEnumeration)
                .OrderBy(p => p, StringComparer.OrdinalIgnoreCase)
                .ToList();
            return topDlls.Count > 0 ? (topDlls, "any") : ([], null);
        }

        var reducer = new FrameworkReducer();
        var nearest = reducer.GetNearest(preferredFramework, folderByFramework.Keys);
        if (nearest == null && allowFallbackToHighest)
        {
            nearest = folderByFramework
                .Where(kvp => !kvp.Value.IsSuppressionMarker)
                .Select(kvp => kvp.Key)
                .OrderByDescending(GetFrameworkPriority)
                .ThenByDescending(f => f.Version)
                .ThenBy(f => f.HasPlatform ? 1 : 0)
                .ThenBy(f => f.GetShortFolderName(), StringComparer.OrdinalIgnoreCase)
                .FirstOrDefault();
        }

        if (nearest == null || !folderByFramework.TryGetValue(nearest, out var selected))
        {
            return ([], null);
        }

        if (selected.IsSuppressionMarker)
        {
            // Selected TFM explicitly suppresses lower-TFM assets via _._
            return ([], selected.FolderName);
        }

        var dlls = Directory.GetFiles(selected.FolderPath, "*.dll", s_caseInsensitiveFileEnumeration)
            .OrderBy(p => p, StringComparer.OrdinalIgnoreCase)
            .ToList();

        return (dlls, selected.FolderName);
    }

    internal static string? FindSubdirectoryCaseInsensitive(string parentDir, string targetName)
    {
        var exact = Path.Combine(parentDir, targetName);
        if (Directory.Exists(exact))
        {
            return exact;
        }

        if (!Directory.Exists(parentDir))
        {
            return null;
        }

        try
        {
            return Directory.EnumerateDirectories(parentDir)
                .FirstOrDefault(d => string.Equals(Path.GetFileName(d), targetName, StringComparison.OrdinalIgnoreCase));
        }
        catch
        {
            return null;
        }
    }

    internal static bool IsCompleteGlobalPackageDirectory(string globalPkgDir)
    {
        if (!Directory.Exists(globalPkgDir))
        {
            return false;
        }

        try
        {
            if (File.Exists(Path.Combine(globalPkgDir, ".nupkg.metadata")) ||
                Directory.EnumerateFiles(globalPkgDir, "*.nuspec", s_caseInsensitiveFileEnumeration).Any())
            {
                return true;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }

        return FindSubdirectoryCaseInsensitive(globalPkgDir, "lib") != null ||
               FindSubdirectoryCaseInsensitive(globalPkgDir, "ref") != null;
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
        List<(IPackageSearchMetadata Meta, int Order)> items,
        string sortBy)
    {
        var merged = new Dictionary<string, (IPackageSearchMetadata Meta, long? Downloads, bool Verified, int Order)>(
            StringComparer.OrdinalIgnoreCase);

        foreach (var (meta, order) in items)
        {
            var id = meta.Identity.Id;
            if (!merged.TryGetValue(id, out var existing))
            {
                merged[id] = (meta, meta.DownloadCount, meta.PrefixReserved, order);
                continue;
            }

            var maxDownloads = (existing.Downloads, meta.DownloadCount) switch
            {
                (long a, long b) => Math.Max(a, b),
                (long a, null) => a,
                (null, long b) => b,
                _ => (long?)null
            };
            var verified = existing.Verified || meta.PrefixReserved;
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

    private static async Task<IDisposable> AcquireFileLockAsync(string lockPath, TimeSpan timeout, CancellationToken ct)
    {
        var startTimestamp = Stopwatch.GetTimestamp();
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                return new FileStream(
                    lockPath,
                    FileMode.OpenOrCreate,
                    FileAccess.ReadWrite,
                    FileShare.None,
                    bufferSize: 1,
                    FileOptions.None);
            }
            catch (Exception ex) when (ex is DirectoryNotFoundException or PathTooLongException or UnauthorizedAccessException)
            {
                throw new NavException(
                    "NUGET_SOURCE_UNAVAILABLE",
                    $"Unable to acquire NuGet package cache lock '{lockPath}': {ex.Message}");
            }
            catch (IOException)
            {
            }

            if (Stopwatch.GetElapsedTime(startTimestamp) >= timeout)
            {
                throw new NavException(
                    "NUGET_CACHE_LOCK_TIMEOUT",
                    $"Timed out waiting for NuGet package cache lock '{lockPath}'.");
            }

            await Task.Delay(50, ct);
        }
    }

    [GeneratedRegex("^[A-Za-z0-9_.-]+$", RegexOptions.CultureInvariant)]
    private static partial Regex PackageIdRegex();

    [GeneratedRegex(@"(?<scheme>https?://)(?:[^@\s/]+@)?(?<host>[^/?#\s]+)(?<path>[^?\s#]*)(?:\?[^\s#]*)?", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex UrlWithCredentialsOrQueryRegex();
}
