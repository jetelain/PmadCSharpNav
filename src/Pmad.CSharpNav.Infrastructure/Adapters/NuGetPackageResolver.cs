using System.Collections.Concurrent;
using System.Net;
using System.Runtime.InteropServices;
using NuGet.Configuration;
using NuGet.Frameworks;
using NuGet.Packaging;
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
    internal const int MaxReadmeResponseBytes = 5 * 1024 * 1024;
    private const int MaxReadmeRedirects = 3;

    private static readonly StringComparer s_pathComparer = OperatingSystem.IsWindows()
        ? StringComparer.OrdinalIgnoreCase
        : StringComparer.Ordinal;

    private static readonly EnumerationOptions s_caseInsensitiveFileEnumeration = new()
    {
        MatchCasing = MatchCasing.CaseInsensitive,
        IgnoreInaccessible = true
    };

    private static readonly HttpClient s_httpClient = new(new SocketsHttpHandler
    {
        PooledConnectionLifetime = TimeSpan.FromMinutes(2),
        AllowAutoRedirect = false,
        ConnectCallback = SafePublicConnectAsync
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

    private static readonly Lazy<HashSet<string>> s_runtimeAssemblyFileNames = new(LoadRuntimeAssemblyFileNames);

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

    private IEnumerable<string> EnumerateCsnavPackageDirectories()
    {
        var seen = new HashSet<string>(s_pathComparer);
        var primary = _getPackagesDirectory();
        if (!string.IsNullOrWhiteSpace(primary))
        {
            string normalizedPrimary;
            try
            {
                normalizedPrimary = Path.GetFullPath(primary);
            }
            catch
            {
                normalizedPrimary = primary;
            }
            if (seen.Add(normalizedPrimary))
            {
                yield return normalizedPrimary;
            }
        }

        if (!_hasCustomPackagesDir)
        {
            foreach (var candidate in NavDiscovery.GetCandidatePackagesDirectories())
            {
                if (seen.Add(candidate) && Directory.Exists(candidate))
                {
                    yield return candidate;
                }
            }
        }
    }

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

    private static HashSet<string> LoadRuntimeAssemblyFileNames()
    {
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var runtimeDir = RuntimeEnvironment.GetRuntimeDirectory();
        if (string.IsNullOrWhiteSpace(runtimeDir) || !Directory.Exists(runtimeDir))
        {
            return names;
        }

        try
        {
            foreach (var file in Directory.EnumerateFiles(runtimeDir, "*.dll", s_caseInsensitiveFileEnumeration))
            {
                names.Add(Path.GetFileName(file));
            }
        }
        catch
        {
            // Best-effort enumeration
        }

        return names;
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

        var resolved = await ResolvePackageAssetsAndDependenciesAsync(
            canonicalId,
            resolvedVersion,
            packageDir,
            isCsnavCache,
            preferredNuGetTfm,
            allowTfmFallback,
            allRepositories,
            settings,
            roslynSnapshot,
            workspaceMeta,
            offlineOnly: false,
            hasExplicitNuGetSource: hasExplicitNuGetSource,
            resolutionSource: resolutionSource,
            globalPackagesFolder: globalPackagesFolder,
            ct);

        if (resolved == null)
        {
            throw new NavException(
                "PACKAGE_TFM_NOT_FOUND",
                $"Package '{canonicalId}@{resolvedVersion.ToNormalizedString()}' has no compatible managed assemblies for target framework '{preferredNuGetTfm.GetShortFolderName()}'.",
                nuGetPackagesPath: globalPackagesFolder);
        }

        return resolved;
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
            (string PackageDirectory, bool IsCsnavCache, string CanonicalId)? cachedDir = null;

            var wsVer = TryResolveVersionFromWorkspace(roslynSnapshot, workspaceMeta, packageId, settings);
            if (wsVer != null)
            {
                cachedDir = TryFindCachedPackageDirectory(packageId, wsVer, settings);
                if (cachedDir != null)
                {
                    targetVer = wsVer;
                    source = "workspace";
                }
            }

            if (cachedDir == null)
            {
                var workspaceRange = TryGetWorkspaceVersionRange(workspaceMeta, packageId);
                var cachedVersions = FindCachedVersions(packageId, settings);
                if (workspaceRange != null)
                {
                    cachedVersions = cachedVersions.Where(v => SatisfiesVersionRange(workspaceRange, v)).ToList();
                }

                if (cachedVersions.Count > 0)
                {
                    targetVer = SelectBestVersion(cachedVersions);
                    source = workspaceRange != null ? "workspace" : "cache-latest";
                    cachedDir = TryFindCachedPackageDirectory(packageId, targetVer, settings);
                }
            }

            if (targetVer == null || source == null || cachedDir == null)
            {
                return null;
            }

            var (pkgDir, isCsnavCache, canonicalId) = cachedDir.Value;
            return await ResolvePackageAssetsAndDependenciesAsync(
                canonicalId,
                targetVer,
                pkgDir,
                isCsnavCache,
                preferredNuGetTfm,
                allowTfmFallback,
                allRepositories: [],
                settings,
                roslynSnapshot,
                workspaceMeta,
                offlineOnly: true,
                hasExplicitNuGetSource: false,
                resolutionSource: source,
                globalPackagesFolder: globalPackagesFolder,
                ct);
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

    private async Task<ResolvedNuGetPackage?> ResolvePackageAssetsAndDependenciesAsync(
        string canonicalId,
        NuGetVersion resolvedVersion,
        string packageDir,
        bool isCsnavCache,
        NuGetFramework preferredNuGetTfm,
        bool allowTfmFallback,
        IReadOnlyList<SourceRepository> allRepositories,
        ISettings settings,
        RoslynWorkspaceSnapshot? roslynSnapshot,
        WorkspaceProjectMetadata workspaceMeta,
        bool offlineOnly,
        bool hasExplicitNuGetSource,
        string resolutionSource,
        string globalPackagesFolder,
        CancellationToken ct)
    {
        var (primaryAssemblies, selectedTfm, isRefOnly) = SelectTargetFrameworkAssemblies(packageDir, preferredNuGetTfm, allowTfmFallback);

        var nuspecPath = FindNuspecFile(packageDir, isCsnavCache);
        var readmePath = FindExistingReadmeFile(packageDir, nuspecPath, isCsnavCache);

        var effectiveDepTfm = preferredNuGetTfm;
        if (!string.IsNullOrWhiteSpace(selectedTfm) &&
            !string.Equals(selectedTfm, "any", StringComparison.OrdinalIgnoreCase))
        {
            var parsedSelected = NuGetFramework.ParseFolder(selectedTfm);
            if (!parsedSelected.IsUnsupported &&
                !DefaultCompatibilityProvider.Instance.IsCompatible(preferredNuGetTfm, parsedSelected))
            {
                effectiveDepTfm = parsedSelected;
            }
        }

        var isMetapackage = primaryAssemblies.Count == 0;
        var maxDepDepth = isMetapackage ? 2 : 1;
        var visitedDeps = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { canonicalId };

        var depAssemblies = await ResolveDependenciesAsync(
            canonicalId,
            nuspecPath,
            effectiveDepTfm,
            allowTfmFallback,
            allRepositories,
            settings,
            roslynSnapshot,
            workspaceMeta,
            offlineOnly,
            hasExplicitNuGetSource,
            remainingDepth: maxDepDepth,
            visitedPackageIds: visitedDeps,
            ct);

        if (primaryAssemblies.Count == 0 && depAssemblies.Count == 0)
        {
            return null;
        }

        var frameworkRefs = ExtractFrameworkReferences(nuspecPath, effectiveDepTfm);

        return new ResolvedNuGetPackage(
            PackageId: canonicalId,
            Version: resolvedVersion.ToNormalizedString(),
            TargetFramework: selectedTfm ?? preferredNuGetTfm.GetShortFolderName(),
            AssemblyPaths: primaryAssemblies,
            IsReferenceAssemblyOnly: isRefOnly,
            ReadmePath: readmePath,
            DependencyAssemblyPaths: depAssemblies.Count > 0 ? depAssemblies : null,
            ResolutionSource: resolutionSource,
            NuGetPackagesPath: globalPackagesFolder,
            FrameworkReferences: frameworkRefs.Count > 0 ? frameworkRefs : null);
    }
}
