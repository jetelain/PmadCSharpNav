using System.Collections.Concurrent;
using System.Text.Json;
using Microsoft.CodeAnalysis;
using NuGet.Common;
using NuGet.Configuration;
using NuGet.Frameworks;
using NuGet.Packaging;
using NuGet.Packaging.Core;
using NuGet.Protocol.Core.Types;
using NuGet.Versioning;
using Pmad.CSharpNav.Application.Exceptions;
using Pmad.CSharpNav.Infrastructure.Workspace;

namespace Pmad.CSharpNav.Infrastructure.Adapters;

public sealed partial class NuGetPackageResolver
{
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

        var ranges = new List<VersionRange>();
        foreach (var pkgRef in workspaceMeta.PackageReferences)
        {
            if (string.Equals(pkgRef.PackageId, packageId, StringComparison.OrdinalIgnoreCase) &&
                !string.IsNullOrWhiteSpace(pkgRef.Version) &&
                VersionRange.TryParse(pkgRef.Version.Trim(), out var range))
            {
                ranges.Add(range);
            }
        }

        if (ranges.Count == 0 &&
            workspaceMeta.CentralPackageVersions.TryGetValue(packageId, out var cpmVer) &&
            !string.IsNullOrWhiteSpace(cpmVer) &&
            VersionRange.TryParse(cpmVer.Trim(), out var cpmRange))
        {
            ranges.Add(cpmRange);
        }

        if (ranges.Count == 0)
        {
            return null;
        }

        if (ranges.Count == 1)
        {
            return ranges[0];
        }

        return ranges
            .OrderByDescending(r => r.MinVersion)
            .First();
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

    private async Task<IReadOnlyList<string>> ResolveDependenciesAsync(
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
        int remainingDepth,
        HashSet<string> visitedPackageIds,
        CancellationToken ct)
    {
        if (remainingDepth <= 0 || string.IsNullOrWhiteSpace(nuspecPath) || !File.Exists(nuspecPath))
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
                .Where(p => !ShouldSkipDependency(p.Id, primaryPackageId, targetFramework) && visitedPackageIds.Contains(p.Id) == false)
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
                    bool depIsCsnavCache;
                    if (offlineOnly)
                    {
                        var cached = TryFindCachedPackageDirectory(item.dep.Id, depVersion, settings);
                        if (cached == null)
                        {
                            return;
                        }
                        depDir = cached.Value.PackageDirectory;
                        depIsCsnavCache = cached.Value.IsCsnavCache;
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
                        depIsCsnavCache = extracted.IsCsnavCache;
                    }

                    var (dlls, _, _) = SelectTargetFrameworkAssemblies(depDir, targetFramework, allowFallbackToHighest: allowTfmFallback);
                    if (dlls.Count > 0)
                    {
                        resolvedAssembliesByDepIndex[item.index] = dlls;
                    }
                    else if (remainingDepth > 1)
                    {
                        // Transitive hop for metapackage dependencies whose own lib/ is empty
                        var childVisited = new HashSet<string>(visitedPackageIds, StringComparer.OrdinalIgnoreCase)
                        {
                            item.dep.Id
                        };
                        var depNuspec = FindNuspecFile(depDir, depIsCsnavCache);
                        var nestedDlls = await ResolveDependenciesAsync(
                            item.dep.Id,
                            depNuspec,
                            targetFramework,
                            allowTfmFallback,
                            allRepositories,
                            settings,
                            roslynSnapshot,
                            workspaceMeta,
                            offlineOnly,
                            hasExplicitNuGetSource,
                            remainingDepth - 1,
                            childVisited,
                            token);
                        if (nestedDlls.Count > 0)
                        {
                            resolvedAssembliesByDepIndex[item.index] = nestedDlls;
                        }
                    }
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested)
                {
                    throw;
                }
                catch
                {
                    // Best-effort dependency resolution
                }
            });

        var result = new List<string>();
        var seen = new HashSet<string>(s_pathComparer);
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
            return range is { IsMinInclusive: true, IsFloating: false, MinVersion: not null } &&
                   SatisfiesVersionRange(range, range.MinVersion)
                ? range.MinVersion
                : null;
        }

        var matching = range != null
            ? candidates.Where(v => SatisfiesVersionRange(range, v)).ToList()
            : candidates;

        if (matching.Count == 0)
        {
            return null;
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
                if (s_runtimeAssemblyFileNames.Value.Contains(dependencyId + ".dll"))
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
            subdirs = Directory.GetDirectories(groupRoot)
                .OrderBy(d => Path.GetFileName(d), StringComparer.OrdinalIgnoreCase)
                .ToArray();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return ([], null);
        }

        var folderByFramework = new Dictionary<NuGetFramework, (string FolderPath, string FolderName, List<string> ManagedDlls, bool IsSuppressionMarker)>();
        foreach (var dir in subdirs)
        {
            var folderName = Path.GetFileName(dir);
            var parsed = NuGetFramework.ParseFolder(folderName);
            if (parsed.IsUnsupported)
            {
                continue;
            }

            var managedDlls = Directory.EnumerateFiles(dir, "*.dll", s_caseInsensitiveFileEnumeration)
                .Where(AdHocPackageCompilationFactory.IsManagedAssembly)
                .OrderBy(p => p, StringComparer.OrdinalIgnoreCase)
                .ToList();
            var hasPlaceholder = File.Exists(Path.Combine(dir, "_._"));
            if (managedDlls.Count > 0 || hasPlaceholder)
            {
                folderByFramework.TryAdd(parsed, (dir, folderName, managedDlls, managedDlls.Count == 0 && hasPlaceholder));
            }
        }

        if (folderByFramework.Count == 0)
        {
            var topDlls = Directory.GetFiles(groupRoot, "*.dll", s_caseInsensitiveFileEnumeration)
                .Where(AdHocPackageCompilationFactory.IsManagedAssembly)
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

        return (selected.ManagedDlls, selected.FolderName);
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

    private static List<string> ExtractFrameworkReferences(string? nuspecPath, NuGetFramework targetFramework)
    {
        if (string.IsNullOrWhiteSpace(nuspecPath) || !File.Exists(nuspecPath))
        {
            return [];
        }

        try
        {
            using var stream = File.OpenRead(nuspecPath);
            var reader = new NuspecReader(stream);
            var groups = reader.GetFrameworkRefGroups().ToList();
            if (groups.Count == 0)
            {
                return [];
            }

            var reducer = new FrameworkReducer();
            var nearest = reducer.GetNearest(targetFramework, groups.Select(g => g.TargetFramework));
            var selected = nearest != null
                ? groups.FirstOrDefault(g => g.TargetFramework.Equals(nearest))
                : groups.FirstOrDefault(g => g.TargetFramework.IsAny);

            if (selected == null)
            {
                return [];
            }

            return selected.FrameworkReferences
                .Select(fr => fr.Name?.Trim())
                .Where(n => !string.IsNullOrWhiteSpace(n) && IsValidPackageId(n))
                .Cast<string>()
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
        }
        catch
        {
            return [];
        }
    }
}
