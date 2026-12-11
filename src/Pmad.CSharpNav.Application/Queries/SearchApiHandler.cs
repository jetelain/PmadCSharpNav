using System.Runtime.ExceptionServices;
using Pmad.CSharpNav.Application.Exceptions;
using Pmad.CSharpNav.Application.Ports;
using Pmad.CSharpNav.Contracts;
using Pmad.CSharpNav.Domain;

namespace Pmad.CSharpNav.Application.Queries;

public sealed class SearchApiHandler
{
    private readonly ISolutionWorkspace _workspace;
    private readonly IApiSearchEngine _searchEngine;
    private readonly INuGetPackageResolver? _packageResolver;

    public SearchApiHandler(
        ISolutionWorkspace workspace,
        IApiSearchEngine searchEngine,
        INuGetPackageResolver? packageResolver = null)
    {
        _workspace = workspace;
        _searchEngine = searchEngine;
        _packageResolver = packageResolver;
    }

    public async Task<SearchApiResponse> HandleAsync(SearchApiRequest request, CancellationToken ct = default)
    {
        IWorkspaceSnapshot? snapshot;
        IReadOnlyList<ApiDefinition> allMatches;
        ResolvedNuGetPackage? resolvedPackage = null;
        var effectivePattern = request.Pattern;
        var effectiveAssembly = request.Assembly;
        string? responseHint = null;
        bool? workspaceRestored = null;
        string? nuGetPackagesPath = null;

        if (!string.IsNullOrWhiteSpace(request.Package))
        {
            if (!string.IsNullOrWhiteSpace(request.Project))
            {
                throw new NavException("INVALID_REQUEST", "--package cannot be combined with --project.");
            }

            if (string.Equals(request.Scope, "source", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(request.Scope, "solution", StringComparison.OrdinalIgnoreCase))
            {
                throw new NavException("INVALID_REQUEST", $"--package cannot be combined with --scope {request.Scope}.");
            }

            if (_packageResolver == null)
            {
                throw new NavException("NUGET_SOURCE_UNAVAILABLE", "NuGet package resolver is not configured.");
            }

            var hasPatterns = request.Patterns != null && request.Patterns.Any(p => !string.IsNullOrWhiteSpace(p));
            if (string.IsNullOrWhiteSpace(effectivePattern) && !hasPatterns && string.IsNullOrWhiteSpace(request.Doc))
            {
                effectivePattern = "*";
            }

            if (string.IsNullOrWhiteSpace(effectiveAssembly) &&
                !string.IsNullOrWhiteSpace(request.Scope) &&
                !string.Equals(request.Scope, "all", StringComparison.OrdinalIgnoreCase) &&
                !string.Equals(request.Scope, "dependencies", StringComparison.OrdinalIgnoreCase))
            {
                effectiveAssembly = request.Scope;
            }

            snapshot = _workspace.TryGetCurrentSnapshot();
            resolvedPackage = await _packageResolver.ResolvePackageAsync(
                request.Package,
                request.Framework,
                request.NuGetSource,
                request.WorkingDirectory,
                snapshot,
                request.PackageVersion,
                ct);

            var pkgCriteria = new ApiSearchCriteria(
                Pattern: effectivePattern,
                DocText: request.Doc,
                Scope: request.Scope,
                Kind: request.Kind,
                Access: request.Access,
                Framework: request.Framework,
                Project: null,
                Namespace: request.Namespace,
                Assembly: effectiveAssembly,
                IncludeObsolete: request.IncludeObsolete,
                InheritsFrom: request.InheritsFrom,
                ReturnsType: request.ReturnsType,
                Patterns: request.Patterns);

            allMatches = await _searchEngine.SearchPackageAsync(resolvedPackage, pkgCriteria, ct);
        }
        else
        {
            if (!string.IsNullOrWhiteSpace(request.PackageVersion) ||
                !string.IsNullOrWhiteSpace(request.NuGetSource))
            {
                throw new NavException("INVALID_REQUEST", "--package-version and --nuget-source require --package.");
            }

            var fallbackAsm = !string.IsNullOrWhiteSpace(effectiveAssembly)
                ? effectiveAssembly
                : (!string.Equals(request.Scope, "all", StringComparison.OrdinalIgnoreCase) &&
                   !string.Equals(request.Scope, "dependencies", StringComparison.OrdinalIgnoreCase)
                    ? request.Scope
                    : null);

            var canFallbackExternal = _packageResolver != null &&
                string.IsNullOrWhiteSpace(request.Project) &&
                !string.Equals(request.Scope, "source", StringComparison.OrdinalIgnoreCase) &&
                !string.Equals(request.Scope, "solution", StringComparison.OrdinalIgnoreCase);

            var allowStandaloneAssemblyFallback = canFallbackExternal && !string.IsNullOrWhiteSpace(fallbackAsm);

            snapshot = null;
            NavException? workspaceException = null;
            try
            {
                snapshot = await _workspace.GetCurrentSnapshotAsync(ct);
            }
            catch (NavException ex) when (canFallbackExternal &&
                                          ex.Code is "SOLUTION_REQUIRED" or "WORKSPACE_UNHEALTHY" or "WORKSPACE_LOADING" &&
                                          !ct.IsCancellationRequested)
            {
                workspaceException = ex;
                // Allow standalone NUGET_PACKAGES search fallback when workspace is unavailable or unrestored
            }

            var criteria = new ApiSearchCriteria(
                Pattern: effectivePattern,
                DocText: request.Doc,
                Scope: request.Scope,
                Kind: request.Kind,
                Access: request.Access,
                Framework: request.Framework,
                Project: request.Project,
                Namespace: request.Namespace,
                Assembly: effectiveAssembly,
                IncludeObsolete: request.IncludeObsolete,
                InheritsFrom: request.InheritsFrom,
                ReturnsType: request.ReturnsType,
                Patterns: request.Patterns);

            allMatches = snapshot != null
                ? await _searchEngine.SearchAsync(snapshot, criteria, ct)
                : [];

            var restoreInfo = snapshot?.RestoreInfo ?? _workspace.GetRestoreInfo();
            IReadOnlyList<ResolvedNuGetPackage> fallbackCandidates = [];

            if (allMatches.Count == 0 &&
                canFallbackExternal &&
                (!string.IsNullOrWhiteSpace(fallbackAsm) || restoreInfo is { IsRestored: false } || workspaceException != null))
            {
                var fallbackTypeHint = effectivePattern ?? request.Patterns?.FirstOrDefault(p => !string.IsNullOrWhiteSpace(p));
                fallbackCandidates = await _packageResolver!.ResolveFallbackPackagesOfflineAsync(
                    fallbackAsm,
                    fallbackTypeHint,
                    request.Framework,
                    request.WorkingDirectory,
                    snapshot,
                    ct);

                var fallbackCriteria = criteria with { Assembly = fallbackAsm };
                var aggregated = new List<ApiDefinition>();
                var matchedPackages = new List<ResolvedNuGetPackage>();

                foreach (var candidate in fallbackCandidates)
                {
                    var pkgMatches = await _searchEngine.SearchPackageAsync(candidate, fallbackCriteria, ct);
                    if (pkgMatches.Count > 0)
                    {
                        matchedPackages.Add(candidate);
                        aggregated.AddRange(pkgMatches);
                        if (!string.IsNullOrWhiteSpace(fallbackAsm))
                        {
                            break;
                        }
                    }
                }

                if (aggregated.Count > 0)
                {
                    allMatches = RankFallbackMatches(aggregated, effectivePattern, request.Patterns);
                    if (matchedPackages.Count == 1)
                    {
                        resolvedPackage = matchedPackages[0];
                    }
                }
            }

            if (allMatches.Count == 0 &&
                workspaceException != null &&
                workspaceException is not NavException { Code: "SOLUTION_REQUIRED" })
            {
                ExceptionDispatchInfo.Capture(workspaceException).Throw();
            }

            if (allMatches.Count == 0 && restoreInfo is { IsRestored: false })
            {
                nuGetPackagesPath = WorkspaceDiagnosticHelper.ResolveNuGetPackagesPath(_packageResolver, request.WorkingDirectory, snapshot?.SolutionPath);
                workspaceRestored = false;
                var targetDesc = !string.IsNullOrWhiteSpace(effectivePattern) ? $"Symbol '{effectivePattern}'" : "Matching API";
                var details = WorkspaceDiagnosticHelper.BuildUnrestoredFailureDetails(
                    targetDesc,
                    restoreInfo,
                    fallbackCandidates,
                    nuGetPackagesPath,
                    fallbackAsm);
                responseHint = $"{details} {WorkspaceDiagnosticHelper.BuildUnrestoredHint(fallbackAsm)}".Trim();
            }
        }

        var limit = Math.Clamp(request.Limit, 1, NavConstants.MaxLimit);
        var offset = Math.Max(0, request.Offset);

        var pagedResults = allMatches
            .Skip(offset)
            .Take(limit)
            .Select(m => new ApiSearchResultDto(
                Name: m.Name,
                Kind: m.Kind.ToString(),
                Signature: m.Signature,
                ContainingType: m.ContainingType,
                Assembly: m.Assembly,
                IsExternal: m.IsExternal,
                Summary: m.Summary,
                IsObsolete: m.IsObsolete,
                ObsoleteMessage: m.ObsoleteMessage,
                File: m.File,
                Line: m.Line,
                EndLine: m.EndLine,
                SymbolId: m.SymbolId))
            .ToList();

        var total = allMatches.Count;
        var truncated = (offset + pagedResults.Count) < total;
        var nextOffset = truncated ? offset + pagedResults.Count : (int?)null;

        var queryTerms = new List<string>();
        if (!string.IsNullOrWhiteSpace(effectivePattern))
        {
            queryTerms.Add(effectivePattern);
        }
        if (request.Patterns != null)
        {
            foreach (var p in request.Patterns)
            {
                if (!string.IsNullOrWhiteSpace(p) && !queryTerms.Contains(p, StringComparer.OrdinalIgnoreCase))
                {
                    queryTerms.Add(p);
                }
            }
        }

        var queryDescription = queryTerms.Count > 0
            ? string.Join(", ", queryTerms)
            : (!string.IsNullOrWhiteSpace(request.Doc) ? $"doc:{request.Doc}" : "*");

        var effectiveScope = resolvedPackage != null
            ? $"package:{resolvedPackage.PackageId}@{resolvedPackage.Version}"
            : (!string.IsNullOrWhiteSpace(request.Project) ? request.Project : request.Scope);

        return new SearchApiResponse(
            Query: queryDescription,
            Scope: effectiveScope,
            TotalMatches: total,
            Offset: offset,
            Limit: limit,
            Truncated: truncated,
            Results: pagedResults,
            NextOffset: nextOffset,
            IndexState: _searchEngine.GetIndexState(),
            SnapshotVersion: snapshot?.SnapshotVersion,
            Stale: snapshot?.IsStale == true ? true : null,
            PackageId: resolvedPackage?.PackageId,
            PackageVersion: resolvedPackage?.Version,
            TargetFramework: resolvedPackage?.TargetFramework,
            PackageVersionSource: resolvedPackage?.ResolutionSource,
            Hint: responseHint,
            WorkspaceRestored: workspaceRestored,
            NuGetPackagesPath: nuGetPackagesPath);
    }

    private static List<ApiDefinition> RankFallbackMatches(
        List<ApiDefinition> aggregated,
        string? primaryPattern,
        IReadOnlyList<string>? patterns)
    {
        var terms = new List<string>();
        if (!string.IsNullOrWhiteSpace(primaryPattern))
        {
            terms.Add(primaryPattern.Trim().Trim('*'));
        }
        if (patterns != null)
        {
            foreach (var p in patterns)
            {
                if (!string.IsNullOrWhiteSpace(p))
                {
                    var clean = p.Trim().Trim('*');
                    if (!string.IsNullOrEmpty(clean) && !terms.Contains(clean, StringComparer.OrdinalIgnoreCase))
                    {
                        terms.Add(clean);
                    }
                }
            }
        }

        int Score(ApiDefinition item)
        {
            if (terms.Count == 0)
            {
                return 0;
            }

            var fullName = item.Name;
            var withoutParams = fullName.IndexOf('(') is int pIdx and >= 0 ? fullName[..pIdx] : fullName;
            var shortName = withoutParams.LastIndexOf('.') is int dIdx and >= 0 ? withoutParams[(dIdx + 1)..] : withoutParams;
            var best = 10;

            foreach (var term in terms)
            {
                if (string.IsNullOrEmpty(term))
                {
                    continue;
                }
                if (string.Equals(shortName, term, StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(withoutParams, term, StringComparison.OrdinalIgnoreCase))
                {
                    best = Math.Min(best, 0);
                }
                else if (shortName.StartsWith(term, StringComparison.OrdinalIgnoreCase) ||
                         withoutParams.StartsWith(term, StringComparison.OrdinalIgnoreCase))
                {
                    best = Math.Min(best, 1);
                }
                else if (shortName.Contains(term, StringComparison.OrdinalIgnoreCase) ||
                         withoutParams.Contains(term, StringComparison.OrdinalIgnoreCase))
                {
                    best = Math.Min(best, 2);
                }
            }

            return best;
        }

        return aggregated
            .GroupBy(r => !string.IsNullOrEmpty(r.SymbolId) ? r.SymbolId : $"{r.Assembly}#{r.Name}#{r.Signature}")
            .Select(g => g.First())
            .OrderBy(Score)
            .ThenBy(r => r.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }
}
