using System.Collections.Concurrent;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.FindSymbols;
using Pmad.CSharpNav.Application.Ports;
using Pmad.CSharpNav.Domain;
using Pmad.CSharpNav.Infrastructure.Workspace;
using DomainSymbolKind = Pmad.CSharpNav.Domain.SymbolKind;

namespace Pmad.CSharpNav.Infrastructure.Adapters;

/// <summary>
/// Searches APIs across local source projects and referenced external assemblies (NuGet/BCL).
/// Features MVID-based disk caching for external symbols and background indexing.
/// </summary>
public sealed class RoslynApiSearchEngine : IApiSearchEngine
{
    private const int MaxCachedAssemblies = 256;
    private static readonly StringComparer s_pathComparer = OperatingSystem.IsWindows()
        ? StringComparer.OrdinalIgnoreCase
        : StringComparer.Ordinal;
    private readonly ConcurrentDictionary<string, List<ApiDefinition>> _assemblyCache = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentQueue<string> _assemblyCacheOrder = new();
    private readonly ConcurrentDictionary<string, Lazy<Task<List<ApiDefinition>>>> _inFlightScans = new(StringComparer.OrdinalIgnoreCase);
    private readonly string _cacheDirectory;
    private volatile string _indexState = "ready";

    public RoslynApiSearchEngine(string? customCacheDir = null)
    {
        _cacheDirectory = customCacheDir ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "PmadCSharpNav",
            "cache");

        try
        {
            Directory.CreateDirectory(_cacheDirectory);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Read-only filesystem: continue without disk cache creation
        }
    }

    public string GetIndexState() => _indexState;

    public async Task<IReadOnlyList<ApiDefinition>> SearchAsync(
        IWorkspaceSnapshot snapshot,
        ApiSearchCriteria criteria,
        CancellationToken ct = default)
    {
        var roslynSnapshot = (RoslynWorkspaceSnapshot)snapshot;
        var solutionDir = !string.IsNullOrEmpty(roslynSnapshot.SolutionPath)
            ? PathNormalizer.GetDirectoryName(roslynSnapshot.SolutionPath)
            : "";
        var results = new List<ApiDefinition>();

        var hasProjectFilter = !string.IsNullOrWhiteSpace(criteria.Project);
        var isAll = string.Equals(criteria.Scope, "all", StringComparison.OrdinalIgnoreCase);
        var isSourceOnly = string.Equals(criteria.Scope, "source", StringComparison.OrdinalIgnoreCase) ||
                           string.Equals(criteria.Scope, "solution", StringComparison.OrdinalIgnoreCase);
        var isDependenciesOnly = string.Equals(criteria.Scope, "dependencies", StringComparison.OrdinalIgnoreCase);

        var scopeMatchesSourceProject = !isAll && !isSourceOnly && !isDependenciesOnly &&
                                        roslynSnapshot.Solution.Projects.Any(p => RoslynReferenceFinder.MatchesProject(p, criteria.Scope));

        var searchSource = !isDependenciesOnly && (isAll || isSourceOnly || scopeMatchesSourceProject);
        var searchExternal = !hasProjectFilter
            ? (isAll || isDependenciesOnly || (!isSourceOnly && !scopeMatchesSourceProject))
            : (isDependenciesOnly || (!isAll && !isSourceOnly && !scopeMatchesSourceProject));

        var (activePatterns, patternRegexes) = BuildActivePatterns(criteria);

        // 1. Search source code declarations
        if (searchSource)
        {
            var sourceProjects = roslynSnapshot.Solution.Projects.ToList();
            if (hasProjectFilter)
            {
                sourceProjects = sourceProjects.Where(p => RoslynReferenceFinder.MatchesProject(p, criteria.Project!)).ToList();
            }

            if (!isAll && !isSourceOnly)
            {
                sourceProjects = sourceProjects.Where(p => RoslynReferenceFinder.MatchesProject(p, criteria.Scope)).ToList();
            }

            if (!string.IsNullOrWhiteSpace(criteria.Framework))
            {
                var filtered = sourceProjects.Where(p =>
                    p.Name.Contains(criteria.Framework, StringComparison.OrdinalIgnoreCase) ||
                    (p.OutputFilePath != null && p.OutputFilePath.Contains(criteria.Framework, StringComparison.OrdinalIgnoreCase))).ToList();
                if (filtered.Count > 0)
                {
                    sourceProjects = filtered;
                }
            }

            foreach (var project in sourceProjects)
            {
                var declarations = await SymbolFinder.FindSourceDeclarationsAsync(
                    project,
                    name => MatchesAnyPatternName(name, activePatterns, patternRegexes),
                    cancellationToken: ct);

                foreach (var symbol in declarations)
                {
                    if (MatchesCriteria(symbol, criteria) && MatchesAnyPatternForSymbol(symbol, activePatterns, patternRegexes))
                    {
                        var fullDoc = RoslynTypeExplorer.ExtractFullDocumentation(symbol);
                        var summary = RoslynTypeExplorer.ExtractDocumentation(symbol);
                        if (MatchesDoc(fullDoc, criteria.DocText))
                        {
                            results.Add(CreateDefinition(symbol, project.Name, isExternal: false, summary, solutionDir));
                        }
                    }

                    if (symbol is INamedTypeSymbol namedType)
                    {
                        foreach (var ctor in namedType.InstanceConstructors)
                        {
                            if (ctor.IsImplicitlyDeclared) continue;
                            if (MatchesCriteria(ctor, criteria) && MatchesAnyPatternForSymbol(ctor, activePatterns, patternRegexes))
                            {
                                var ctorFullDoc = RoslynTypeExplorer.ExtractFullDocumentation(ctor);
                                var ctorSummary = RoslynTypeExplorer.ExtractDocumentation(ctor);
                                if (MatchesDoc(ctorFullDoc, criteria.DocText))
                                {
                                    results.Add(CreateDefinition(ctor, project.Name, isExternal: false, ctorSummary, solutionDir));
                                }
                            }
                        }
                    }
                }
            }
        }

        // 2. Search external referenced libraries across all solution projects
        if (searchExternal)
        {
            var projects = roslynSnapshot.Solution.Projects.ToList();
            if (hasProjectFilter)
            {
                projects = projects.Where(p => RoslynReferenceFinder.MatchesProject(p, criteria.Project!)).ToList();
            }

            if (!string.IsNullOrWhiteSpace(criteria.Framework))
            {
                var filtered = projects.Where(p =>
                    p.Name.Contains(criteria.Framework, StringComparison.OrdinalIgnoreCase) ||
                    (p.OutputFilePath != null && p.OutputFilePath.Contains(criteria.Framework, StringComparison.OrdinalIgnoreCase))).ToList();
                if (filtered.Count > 0)
                {
                    projects = filtered;
                }
            }

            var projectAssemblyNames = new HashSet<string>(
                roslynSnapshot.Solution.Projects.Select(p => p.AssemblyName),
                StringComparer.OrdinalIgnoreCase);
            var seenAssemblies = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            var assemblyFilter = NormalizeAssemblyName(criteria.Assembly);
            foreach (var project in projects)
            {
                var compilation = await roslynSnapshot.GetCompilationAsync(project.Id, ct);
                if (compilation == null) continue;

                var externalSymbols = await GetExternalApiDefinitionsAsync(compilation, criteria.Scope, assemblyFilter, projectAssemblyNames, seenAssemblies, ct);

                foreach (var api in externalSymbols)
                {
                    if (MatchesCriteria(api, criteria, activePatterns, patternRegexes) && MatchesDoc(api.Summary, criteria.DocText))
                    {
                        results.Add(api);
                    }
                }
            }
        }

        return DeduplicateAndRank(results, activePatterns);
    }

    private static string? NormalizeAssemblyName(string? assembly)
    {
        if (string.IsNullOrWhiteSpace(assembly))
        {
            return null;
        }
        var trimmed = assembly.Trim();
        return trimmed.EndsWith(".dll", StringComparison.OrdinalIgnoreCase)
            ? trimmed[..^4]
            : trimmed;
    }

    public async Task<IReadOnlyList<ApiDefinition>> SearchPackageAsync(
        ResolvedNuGetPackage package,
        ApiSearchCriteria criteria,
        CancellationToken ct = default)
    {
        var cleanAssemblyFilter = NormalizeAssemblyName(criteria.Assembly);
        var effectiveCriteria = cleanAssemblyFilter != criteria.Assembly
            ? criteria with { Assembly = cleanAssemblyFilter }
            : criteria;

        var (activePatterns, patternRegexes) = BuildActivePatterns(effectiveCriteria);
        var results = new List<ApiDefinition>();

        var candidatePaths = new List<string>();
        var seenCandidatePaths = new HashSet<string>(s_pathComparer);
        var primaryNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var path in package.AssemblyPaths)
        {
            if (seenCandidatePaths.Add(path))
            {
                candidatePaths.Add(path);
                primaryNames.Add(Path.GetFileNameWithoutExtension(path));
            }
        }

        var isMetapackage = candidatePaths.Count == 0;
        var companionPrefix = package.PackageId + ".";

        if (package.DependencyAssemblyPaths != null)
        {
            foreach (var depPath in package.DependencyAssemblyPaths)
            {
                var fileBaseName = Path.GetFileNameWithoutExtension(depPath);
                if (primaryNames.Contains(fileBaseName))
                {
                    continue;
                }

                var isCompanion = fileBaseName.StartsWith(companionPrefix, StringComparison.OrdinalIgnoreCase);
                var matchesExplicitAssembly = !string.IsNullOrWhiteSpace(cleanAssemblyFilter) &&
                    (string.Equals(fileBaseName, cleanAssemblyFilter, StringComparison.OrdinalIgnoreCase) ||
                     string.Equals(ReadAssemblyMetadata(depPath).AssemblyName, cleanAssemblyFilter, StringComparison.OrdinalIgnoreCase));

                if ((isMetapackage || isCompanion || matchesExplicitAssembly) && seenCandidatePaths.Add(depPath))
                {
                    candidatePaths.Add(depPath);
                }
            }
        }

        var seenCacheKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        PackageCompilationContext? lazyCompilationContext = null;

        PackageCompilationContext GetOrCreateCompilationContext()
        {
            return lazyCompilationContext ??= AdHocPackageCompilationFactory.Create(package, CancellationToken.None);
        }

        foreach (var dllPath in candidatePaths)
        {
            ct.ThrowIfCancellationRequested();

            var (asmName, identity, mvid) = ReadAssemblyMetadata(dllPath);
            if (string.IsNullOrWhiteSpace(asmName))
            {
                continue;
            }

            if (!string.IsNullOrWhiteSpace(cleanAssemblyFilter) &&
                !string.Equals(asmName, cleanAssemblyFilter, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var hasXml = RoslynSolutionWorkspace.HasXmlDocumentation(dllPath);
            var cacheKey = $"{identity}|{mvid:N}|xml={(hasXml ? 1 : 0)}";
            if (!seenCacheKeys.Add(cacheKey))
            {
                continue;
            }

            var definitions = await GetOrScanAssemblyAsync(
                cacheKey,
                asmName,
                mvid,
                dllPath,
                () =>
                {
                    var ctx = GetOrCreateCompilationContext();
                    var allPackageRefs = ctx.PrimaryReferences.Concat(ctx.DependencyReferences).ToList();
                    var matchRef = allPackageRefs
                        .FirstOrDefault(r => s_pathComparer.Equals(r.Path, dllPath))
                        .Reference;
                    if (matchRef == null)
                    {
                        var fileName = Path.GetFileNameWithoutExtension(dllPath);
                        matchRef = allPackageRefs
                            .FirstOrDefault(r => string.Equals(Path.GetFileNameWithoutExtension(r.Path), fileName, StringComparison.OrdinalIgnoreCase))
                            .Reference;
                    }
                    return matchRef != null
                        ? ctx.Compilation.GetAssemblyOrModuleSymbol(matchRef) as IAssemblySymbol
                        : null;
                },
                ct);

            foreach (var api in definitions)
            {
                if (MatchesCriteria(api, effectiveCriteria, activePatterns, patternRegexes) &&
                    MatchesDoc(api.Summary, effectiveCriteria.DocText))
                {
                    results.Add(api);
                }
            }
        }

        return DeduplicateAndRank(results, activePatterns);
    }

    private void CacheDefinitions(string cacheKey, List<ApiDefinition> definitions)
    {
        if (_assemblyCache.TryAdd(cacheKey, definitions))
        {
            _assemblyCacheOrder.Enqueue(cacheKey);
            while (_assemblyCache.Count > MaxCachedAssemblies && _assemblyCacheOrder.TryDequeue(out var oldest))
            {
                _assemblyCache.TryRemove(oldest, out _);
            }
        }
        else
        {
            _assemblyCache[cacheKey] = definitions;
        }
    }

    private async Task<List<ApiDefinition>> GetOrScanAssemblyAsync(
        string cacheKey,
        string asmName,
        Guid mvid,
        string? dllPath,
        Func<IAssemblySymbol?> resolveAssemblySymbol,
        CancellationToken ct,
        bool skipCacheOnAnyUnresolvedForward = true)
    {
        var canCache = mvid != Guid.Empty;
        if (canCache && _assemblyCache.TryGetValue(cacheKey, out var cached))
        {
            return cached;
        }

        var hashBytes = System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(cacheKey));
        var hash = Convert.ToHexString(hashBytes)[..16].ToLowerInvariant();
        var cacheFile = Path.Combine(_cacheDirectory, $"{SanitizeFileName(asmName)}_v6_{hash}.json");

        if (!canCache)
        {
            var uncachedSymbol = resolveAssemblySymbol();
            return uncachedSymbol != null ? ScanAssemblyPublicApis(uncachedSymbol, dllPath).Definitions : [];
        }

        Lazy<Task<List<ApiDefinition>>>? createdLazy = null;
        createdLazy = new Lazy<Task<List<ApiDefinition>>>(async () =>
        {
            try
            {
                if (_assemblyCache.TryGetValue(cacheKey, out var memHit))
                {
                    return memHit;
                }

                if (File.Exists(cacheFile))
                {
                    try
                    {
                        var diskJson = await File.ReadAllTextAsync(cacheFile, CancellationToken.None);
                        var diskDefinitions = JsonSerializer.Deserialize<List<ApiDefinition>>(diskJson);
                        if (diskDefinitions != null)
                        {
                            CacheDefinitions(cacheKey, diskDefinitions);
                            return diskDefinitions;
                        }
                    }
                    catch
                    {
                        // Fallback to scanning if disk cache is corrupted
                    }
                }

                var asmSymbol = resolveAssemblySymbol();
                if (asmSymbol == null)
                {
                    return [];
                }

                var (scanned, hasUnresolvedForwards) = ScanAssemblyPublicApis(asmSymbol, dllPath);
                var shouldCache = !hasUnresolvedForwards || (!skipCacheOnAnyUnresolvedForward && scanned.Count > 0);
                if (shouldCache)
                {
                    CacheDefinitions(cacheKey, scanned);
                    await PersistAssemblyCacheAsync(cacheFile, scanned, CancellationToken.None);
                }
                return scanned;
            }
            finally
            {
                _inFlightScans.TryRemove(new KeyValuePair<string, Lazy<Task<List<ApiDefinition>>>>(cacheKey, createdLazy!));
            }
        }, LazyThreadSafetyMode.ExecutionAndPublication);

        var lazyTask = _inFlightScans.GetOrAdd(cacheKey, createdLazy);
        return await lazyTask.Value.WaitAsync(ct);
    }

    private static (string AssemblyName, string Identity, Guid Mvid) ReadAssemblyMetadata(string dllPath)
    {
        try
        {
            if (!File.Exists(dllPath))
            {
                return (string.Empty, string.Empty, Guid.Empty);
            }

            using var stream = File.OpenRead(dllPath);
            using var peReader = new PEReader(stream);
            if (!peReader.HasMetadata)
            {
                return (string.Empty, string.Empty, Guid.Empty);
            }

            var reader = peReader.GetMetadataReader();
            var moduleDef = reader.GetModuleDefinition();
            var mvid = reader.GetGuid(moduleDef.Mvid);
            if (reader.IsAssembly)
            {
                var asmName = reader.GetAssemblyDefinition().GetAssemblyName();
                return (asmName.Name ?? Path.GetFileNameWithoutExtension(dllPath), asmName.FullName, mvid);
            }

            var fallbackName = Path.GetFileNameWithoutExtension(dllPath);
            return (fallbackName, fallbackName, mvid);
        }
        catch
        {
            return (string.Empty, string.Empty, Guid.Empty);
        }
    }

    private async Task PersistAssemblyCacheAsync(string cacheFile, List<ApiDefinition> scanned, CancellationToken ct)
    {
        var tmpFile = $"{cacheFile}.{Guid.NewGuid():N}.tmp";
        try
        {
            Directory.CreateDirectory(_cacheDirectory);
            var json = JsonSerializer.Serialize(scanned);
            await File.WriteAllTextAsync(tmpFile, json, ct);
            File.Move(tmpFile, cacheFile, overwrite: true);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            TryDeleteFileQuietly(tmpFile);
            throw;
        }
        catch
        {
            TryDeleteFileQuietly(tmpFile);
        }
    }

    private static void TryDeleteFileQuietly(string path)
    {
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

    private static Guid ReadAssemblyMvid(string dllPath)
    {
        try
        {
            using var stream = File.OpenRead(dllPath);
            using var peReader = new PEReader(stream);
            if (!peReader.HasMetadata)
            {
                return Guid.Empty;
            }
            var metadataReader = peReader.GetMetadataReader();
            var moduleDef = metadataReader.GetModuleDefinition();
            return metadataReader.GetGuid(moduleDef.Mvid);
        }
        catch
        {
            return Guid.Empty;
        }
    }

    private static (List<string> ActivePatterns, Dictionary<string, Regex> PatternRegexes) BuildActivePatterns(ApiSearchCriteria criteria)
    {
        var activePatterns = new List<string>();
        if (criteria.Patterns != null)
        {
            foreach (var p in criteria.Patterns)
            {
                var trimmed = p?.Trim();
                if (!string.IsNullOrWhiteSpace(trimmed) && !activePatterns.Contains(trimmed, StringComparer.OrdinalIgnoreCase))
                {
                    activePatterns.Add(trimmed);
                }
            }
        }
        if (!string.IsNullOrWhiteSpace(criteria.Pattern))
        {
            var trimmed = criteria.Pattern.Trim();
            if (!activePatterns.Contains(trimmed, StringComparer.OrdinalIgnoreCase))
            {
                activePatterns.Add(trimmed);
            }
        }

        var patternRegexes = new Dictionary<string, Regex>(StringComparer.OrdinalIgnoreCase);
        foreach (var p in activePatterns)
        {
            var regex = TryBuildPatternRegex(p);
            if (regex != null)
            {
                patternRegexes[p] = regex;
            }
        }

        return (activePatterns, patternRegexes);
    }

    private static List<ApiDefinition> DeduplicateAndRank(List<ApiDefinition> results, List<string> activePatterns)
    {
        var deduplicated = results
            .GroupBy(r => !string.IsNullOrEmpty(r.SymbolId) ? r.SymbolId : $"{r.Assembly}#{r.Name}#{r.Signature}")
            .Select(g => g.First())
            .ToList();

        return deduplicated
            .OrderBy(r => GetTier(r, activePatterns))
            .ThenBy(r => IsType(r.Kind) ? 0 : 1)
            .ThenBy(r => r.Name, StringComparer.Ordinal)
            .ToList();
    }

    private async Task<List<ApiDefinition>> GetExternalApiDefinitionsAsync(
        Compilation compilation,
        string scope,
        string? assemblyFilter,
        HashSet<string> projectAssemblyNames,
        HashSet<string> seenAssemblies,
        CancellationToken ct)
    {
        var allExternal = new List<ApiDefinition>();

        foreach (var reference in compilation.References)
        {
            if (reference is not PortableExecutableReference peRef) continue;

            var asmSymbol = compilation.GetAssemblyOrModuleSymbol(reference) as IAssemblySymbol;
            if (asmSymbol == null) continue;

            if (projectAssemblyNames.Contains(asmSymbol.Name))
            {
                continue;
            }

            if (!string.Equals(scope, "all", StringComparison.OrdinalIgnoreCase) &&
                !string.Equals(scope, "dependencies", StringComparison.OrdinalIgnoreCase) &&
                !string.Equals(asmSymbol.Name, scope, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (!string.IsNullOrWhiteSpace(assemblyFilter) &&
                !string.Equals(asmSymbol.Name, assemblyFilter, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var asmName = asmSymbol.Name;
            var dllPath = peRef.FilePath;
            var mvid = !string.IsNullOrWhiteSpace(dllPath) ? ReadAssemblyMvid(dllPath) : Guid.Empty;
            var hasXml = !string.IsNullOrWhiteSpace(dllPath) && RoslynSolutionWorkspace.HasXmlDocumentation(dllPath);
            var cacheKey = $"{asmSymbol.Identity.GetDisplayName()}|{mvid:N}|xml={(hasXml ? 1 : 0)}";

            if (!seenAssemblies.Add(cacheKey))
            {
                continue;
            }

            var defs = await GetOrScanAssemblyAsync(cacheKey, asmName, mvid, dllPath, () => asmSymbol, ct, skipCacheOnAnyUnresolvedForward: false);
            allExternal.AddRange(defs);
        }

        return allExternal;
    }

    private static (List<ApiDefinition> Definitions, bool HasUnresolvedForwards) ScanAssemblyPublicApis(
        IAssemblySymbol assembly,
        string? dllPath = null)
    {
        var list = new List<ApiDefinition>();
        var stack = new Stack<INamespaceSymbol>();
        stack.Push(assembly.GlobalNamespace);

        while (stack.Count > 0)
        {
            var ns = stack.Pop();
            foreach (var childNs in ns.GetNamespaceMembers())
            {
                stack.Push(childNs);
            }

            foreach (var type in ns.GetTypeMembers())
            {
                ScanType(type, assembly.Name, list);
            }
        }

        var hasUnresolvedForwards = false;
        if (!string.IsNullOrWhiteSpace(dllPath) && File.Exists(dllPath))
        {
            hasUnresolvedForwards = ScanForwardedTypes(assembly, dllPath, list);
        }

        return (list, hasUnresolvedForwards);
    }

    private static bool ScanForwardedTypes(IAssemblySymbol assembly, string dllPath, List<ApiDefinition> list)
    {
        var hasUnresolvedForwards = false;
        try
        {
            using var stream = File.OpenRead(dllPath);
            using var peReader = new PEReader(stream);
            if (!peReader.HasMetadata)
            {
                return false;
            }

            var reader = peReader.GetMetadataReader();
            if (reader.ExportedTypes.Count == 0)
            {
                return false;
            }

            var seenIds = new HashSet<string>(
                list.Select(d => d.SymbolId ?? $"{d.Assembly}#{d.Name}#{d.Signature}"),
                StringComparer.Ordinal);

            foreach (var handle in reader.ExportedTypes)
            {
                var exported = reader.GetExportedType(handle);
                if (!exported.Implementation.IsNil && exported.Implementation.Kind == HandleKind.ExportedType)
                {
                    continue;
                }

                var name = reader.GetString(exported.Name);
                var ns = reader.GetString(exported.Namespace);
                var fullName = string.IsNullOrEmpty(ns) ? name : $"{ns}.{name}";
                var forwarded = assembly.ResolveForwardedType(fullName);
                if (forwarded == null || forwarded.TypeKind == TypeKind.Error)
                {
                    hasUnresolvedForwards = true;
                    continue;
                }

                if (forwarded.DeclaredAccessibility != Microsoft.CodeAnalysis.Accessibility.Public)
                {
                    continue;
                }

                var temp = new List<ApiDefinition>();
                ScanType(forwarded, assembly.Name, temp);
                foreach (var item in temp)
                {
                    var key = item.SymbolId ?? $"{item.Assembly}#{item.Name}#{item.Signature}";
                    if (seenIds.Add(key))
                    {
                        list.Add(item);
                    }
                }
            }
        }
        catch
        {
            // Ignore malformed PE/metadata during forwarded type inspection
        }

        return hasUnresolvedForwards;
    }

    private static void ScanType(INamedTypeSymbol type, string assemblyName, List<ApiDefinition> list)
    {
        if (type.DeclaredAccessibility != Microsoft.CodeAnalysis.Accessibility.Public)
        {
            return;
        }

        var typeSummary = RoslynTypeExplorer.ExtractXmlSummary(type.GetDocumentationCommentXml());
        list.Add(MapSymbolToApiDefinition(type, assemblyName, isExternal: true, typeSummary));

        foreach (var member in type.GetMembers())
        {
            if (member.DeclaredAccessibility != Microsoft.CodeAnalysis.Accessibility.Public ||
                member.IsImplicitlyDeclared ||
                RoslynTypeExplorer.IsPropertyOrEventAccessor(member))
            {
                continue;
            }

            if (member is INamedTypeSymbol nestedType)
            {
                ScanType(nestedType, assemblyName, list);
            }
            else
            {
                var memberSummary = RoslynTypeExplorer.ExtractXmlSummary(member.GetDocumentationCommentXml());
                list.Add(MapSymbolToApiDefinition(member, assemblyName, isExternal: true, memberSummary));
            }
        }
    }

    private static bool IsRegexSyntax(string pattern) =>
        pattern.StartsWith('^') ||
        pattern.EndsWith('$') ||
        pattern.Contains('|') ||
        pattern.Contains('+') ||
        pattern.Contains('\\') ||
        (pattern.Contains('[') && !pattern.Contains("this[", StringComparison.OrdinalIgnoreCase));

    private static Regex? TryBuildPatternRegex(string p)
    {
        if (IsRegexSyntax(p))
        {
            try
            {
                return new Regex(p, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
            }
            catch (ArgumentException)
            {
                return null;
            }
        }

        if (p.Contains('*') || p.Contains('?'))
        {
            var body = Regex.Escape(p).Replace("\\*", ".*").Replace("\\?", ".");
            var regexPattern = p.Contains('.')
                ? "(?:^|\\.)" + body + "$"
                : "^" + body + "$";
            return new Regex(regexPattern, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        }

        return null;
    }

    private static bool MatchesAnyPatternName(string name, List<string> activePatterns, Dictionary<string, Regex> regexes)
    {
        if (activePatterns.Count == 0) return true;
        for (int i = 0; i < activePatterns.Count; i++)
        {
            var p = activePatterns[i];
            regexes.TryGetValue(p, out var reg);
            if (MatchesPattern(name, p, reg))
            {
                return true;
            }
        }
        return false;
    }

    private static bool MatchesAnyPatternForSymbol(ISymbol symbol, List<string> activePatterns, Dictionary<string, Regex> regexes)
    {
        if (activePatterns.Count == 0) return true;

        var simpleName = symbol is IMethodSymbol { MethodKind: MethodKind.Constructor } && symbol.ContainingType != null
            ? symbol.ContainingType.Name
            : symbol.Name;
        var fullName = symbol.ToDisplayString(SymbolDisplayFormat.CSharpErrorMessageFormat);
        var fullNameWithoutParams = StripParameters(fullName);
        var cleanFullName = CleanSignatureOrName(fullName);

        for (int i = 0; i < activePatterns.Count; i++)
        {
            var p = activePatterns[i];
            regexes.TryGetValue(p, out var reg);
            if (MatchesSinglePattern(simpleName, cleanFullName, fullNameWithoutParams, fullName, p, reg))
            {
                return true;
            }
        }
        return false;
    }

    private static bool MatchesSinglePattern(
        string simpleName,
        string cleanFullName,
        string fullNameWithoutParams,
        string fullName,
        string pattern,
        Regex? reg)
    {
        if (reg != null)
        {
            if (reg.IsMatch(simpleName) || reg.IsMatch(cleanFullName) || reg.IsMatch(fullNameWithoutParams))
            {
                return true;
            }
            if (pattern.Contains('(') && reg.IsMatch(fullName))
            {
                return true;
            }
            return false;
        }

        var cleanPattern = CleanSignatureOrName(pattern);
        if (string.IsNullOrEmpty(cleanPattern))
        {
            cleanPattern = pattern;
        }

        if (pattern.Contains('.'))
        {
            if (IsQualifiedSuffixMatch(cleanFullName, pattern) ||
                cleanFullName.Contains(cleanPattern, StringComparison.OrdinalIgnoreCase) ||
                fullNameWithoutParams.Contains(pattern, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
            if (pattern.Contains('(') && fullName.Contains(pattern, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
            return false;
        }

        if (string.Equals(simpleName, cleanPattern, StringComparison.OrdinalIgnoreCase) ||
            simpleName.Contains(cleanPattern, StringComparison.OrdinalIgnoreCase) ||
            MatchesPascalCaseWord(simpleName, cleanPattern))
        {
            return true;
        }

        if (pattern.Contains('(') && fullName.Contains(pattern, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return false;
    }

    private static bool MatchesPattern(string name, string? pattern, Regex? regex)
    {
        if (string.IsNullOrWhiteSpace(pattern)) return true;

        if (regex != null)
        {
            if (regex.IsMatch(name)) return true;
            if (IsRegexSyntax(pattern) && (pattern.Contains("\\.") || pattern.Contains('.')))
            {
                return true;
            }
        }

        var cleanPattern = CleanSignatureOrName(pattern);
        if (string.IsNullOrEmpty(cleanPattern))
        {
            cleanPattern = pattern;
        }

        if (string.Equals(name, cleanPattern, StringComparison.OrdinalIgnoreCase)) return true;

        if (cleanPattern.Contains('.'))
        {
            var simple = cleanPattern[(cleanPattern.LastIndexOf('.') + 1)..];
            if (string.IsNullOrWhiteSpace(simple) || simple == "*") return true;
            if (simple.Contains('*') || simple.Contains('?'))
            {
                var simpleRegex = "^" + Regex.Escape(simple).Replace("\\*", ".*").Replace("\\?", ".") + "$";
                if (Regex.IsMatch(name, simpleRegex, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant))
                {
                    return true;
                }
            }
            else if (name.Contains(simple, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
            return false;
        }

        return name.Contains(cleanPattern, StringComparison.OrdinalIgnoreCase);
    }

    private static string ExtractSimpleName(string name)
    {
        var clean = CleanSignatureOrName(name);
        var dotIndex = clean.LastIndexOf('.');
        if (dotIndex >= 0)
        {
            clean = clean[(dotIndex + 1)..];
        }
        return clean.Trim();
    }

    private static string StripParameters(string name)
    {
        var clean = name;
        var parenIndex = clean.IndexOf('(');
        if (parenIndex >= 0)
        {
            clean = clean[..parenIndex];
        }
        var bracketIndex = clean.IndexOf('[');
        if (bracketIndex >= 0)
        {
            clean = clean[..bracketIndex];
        }
        return clean.Trim();
    }

    private static string CleanSignatureOrName(string name)
    {
        var clean = name.Trim();
        if (clean.Length > 2 && clean[1] == ':' && char.IsLetter(clean[0]))
        {
            clean = clean[2..].Trim();
        }
        clean = StripParameters(clean);
        if (clean.Contains('<'))
        {
            clean = StripGenericArguments(clean);
        }
        return clean.Trim();
    }

    private static string StripGenericArguments(string text)
    {
        var sb = new System.Text.StringBuilder(text.Length);
        int depth = 0;
        for (int i = 0; i < text.Length; i++)
        {
            char c = text[i];
            if (c == '<')
            {
                depth++;
            }
            else if (c == '>')
            {
                if (depth > 0) depth--;
            }
            else if (depth == 0)
            {
                sb.Append(c);
            }
        }
        return sb.ToString();
    }

    private static List<string> SplitTopLevelTypeArguments(string inner)
    {
        var result = new List<string>();
        int depth = 0;
        int start = 0;
        for (int i = 0; i < inner.Length; i++)
        {
            char c = inner[i];
            if (c == '<')
            {
                depth++;
            }
            else if (c == '>')
            {
                if (depth > 0) depth--;
            }
            else if (c == ',' && depth == 0)
            {
                var segment = inner[start..i].Trim();
                if (segment.Length > 0)
                {
                    result.Add(segment);
                }
                start = i + 1;
            }
        }
        var last = inner[start..].Trim();
        if (last.Length > 0)
        {
            result.Add(last);
        }
        return result;
    }

    private static string? ExtractNamespace(ApiDefinition api)
    {
        if (!string.IsNullOrWhiteSpace(api.Namespace))
        {
            return api.Namespace;
        }

        var target = !string.IsNullOrWhiteSpace(api.ContainingType)
            ? api.ContainingType
            : api.Name;
        var clean = CleanSignatureOrName(target);
        var lastDot = clean.LastIndexOf('.');
        if (lastDot <= 0) return null;
        return clean[..lastDot];
    }

    private static bool IsQualifiedSuffixMatch(string cleanFullName, string pattern)
    {
        var cleanPattern = CleanSignatureOrName(pattern);
        if (string.IsNullOrEmpty(cleanPattern)) return false;
        if (string.Equals(cleanFullName, cleanPattern, StringComparison.OrdinalIgnoreCase))
            return true;
        if (cleanFullName.EndsWith("." + cleanPattern, StringComparison.OrdinalIgnoreCase))
            return true;
        return false;
    }

    private static bool MatchesPascalCaseWord(string name, string pattern)
    {
        if (string.IsNullOrEmpty(name) || string.IsNullOrEmpty(pattern)) return false;

        for (int i = 0; i < name.Length; i++)
        {
            bool isBoundary = i == 0 ||
                              name[i - 1] == '_' ||
                              (char.IsUpper(name[i]) && char.IsLower(name[i - 1])) ||
                              (char.IsUpper(name[i]) && i + 1 < name.Length && char.IsLower(name[i + 1])) ||
                              (!char.IsLetterOrDigit(name[i - 1]) && char.IsLetterOrDigit(name[i]));

            if (isBoundary)
            {
                if (name.AsSpan(i).StartsWith(pattern, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }
        }
        return false;
    }

    private static bool IsType(DomainSymbolKind kind) =>
        kind is DomainSymbolKind.Class
            or DomainSymbolKind.Interface
            or DomainSymbolKind.Record
            or DomainSymbolKind.Struct
            or DomainSymbolKind.Enum
            or DomainSymbolKind.Delegate;

    private static bool IsMember(DomainSymbolKind kind) =>
        kind is DomainSymbolKind.Method
            or DomainSymbolKind.Property
            or DomainSymbolKind.Field
            or DomainSymbolKind.Event
            or DomainSymbolKind.Constructor;

    private static int GetTier(ApiDefinition api, List<string> patterns)
    {
        if (patterns.Count == 0) return 5;

        var shortName = ExtractSimpleName(api.Name);
        var cleanFullName = CleanSignatureOrName(api.Name);
        bool isType = IsType(api.Kind);
        bool isMember = IsMember(api.Kind);

        // Tier 1 (Exact Type Name): Type symbol (class, interface, record, struct, enum) whose short name equals a pattern (case-insensitive).
        if (isType && patterns.Any(p =>
            string.Equals(shortName, p, StringComparison.OrdinalIgnoreCase) ||
            (!p.Contains('.') && !p.Contains('*') && !p.Contains('?') && string.Equals(shortName, CleanSignatureOrName(p), StringComparison.OrdinalIgnoreCase))))
        {
            return 1;
        }

        // Tier 2 (Exact Member Name): Member symbol (method, property, field, event, constructor) whose short name equals a pattern (case-insensitive).
        if (isMember && patterns.Any(p =>
            string.Equals(shortName, p, StringComparison.OrdinalIgnoreCase) ||
            (!p.Contains('.') && !p.Contains('*') && !p.Contains('?') && string.Equals(shortName, CleanSignatureOrName(p), StringComparison.OrdinalIgnoreCase))))
        {
            return 2;
        }

        // Tier 3 (Qualified Suffix Match): Type.Member or Namespace.Type suffix match.
        if (patterns.Any(p => p.Contains('.') && !p.Contains('*') && !p.Contains('?') && IsQualifiedSuffixMatch(cleanFullName, p)))
        {
            return 3;
        }

        // Tier 4 (Prefix / PascalCase Word Match): Symbol name starts with the pattern or matches a PascalCase word boundary.
        if (patterns.Any(p =>
        {
            if (p.Contains('.') || p.Contains('*') || p.Contains('?') || IsRegexSyntax(p)) return false;
            var cleanP = CleanSignatureOrName(p);
            if (string.IsNullOrEmpty(cleanP)) return false;
            return shortName.StartsWith(cleanP, StringComparison.OrdinalIgnoreCase) || MatchesPascalCaseWord(shortName, cleanP);
        }))
        {
            return 4;
        }

        // Tier 5 (Substring / Glob / Regex Match): General substring or wildcard match.
        return 5;
    }

    private static bool MatchesDoc(string? summary, string? docQuery)
    {
        if (string.IsNullOrWhiteSpace(docQuery)) return true;
        if (string.IsNullOrWhiteSpace(summary)) return false;

        var tokens = docQuery.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        return tokens.All(t => summary.Contains(t, StringComparison.OrdinalIgnoreCase));
    }

    private static DomainSymbolKind MapSymbolKind(ISymbol symbol) =>
        symbol switch
        {
            INamedTypeSymbol t when t.TypeKind == TypeKind.Interface => DomainSymbolKind.Interface,
            INamedTypeSymbol t when t.TypeKind == TypeKind.Enum => DomainSymbolKind.Enum,
            INamedTypeSymbol t when t.TypeKind == TypeKind.Struct => DomainSymbolKind.Struct,
            INamedTypeSymbol t when t.IsRecord => DomainSymbolKind.Record,
            INamedTypeSymbol t when t.TypeKind == TypeKind.Delegate => DomainSymbolKind.Delegate,
            INamedTypeSymbol => DomainSymbolKind.Class,
            IMethodSymbol m when m.MethodKind == MethodKind.Constructor => DomainSymbolKind.Constructor,
            IMethodSymbol => DomainSymbolKind.Method,
            IPropertySymbol => DomainSymbolKind.Property,
            IFieldSymbol => DomainSymbolKind.Field,
            IEventSymbol => DomainSymbolKind.Event,
            _ => DomainSymbolKind.Class
        };

    private static bool MatchesKind(DomainSymbolKind kind, string? kindCriteria)
    {
        if (string.IsNullOrWhiteSpace(kindCriteria) || kindCriteria.Equals("all", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (kindCriteria.Contains(','))
        {
            return kindCriteria
                .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Any(k => MatchesSingleKind(kind, k));
        }

        return MatchesSingleKind(kind, kindCriteria);
    }

    private static bool MatchesSingleKind(DomainSymbolKind kind, string k)
    {
        if (k.Equals("all", StringComparison.OrdinalIgnoreCase)) return true;
        if (k.Equals("type", StringComparison.OrdinalIgnoreCase)) return IsType(kind);
        if (k.Equals("member", StringComparison.OrdinalIgnoreCase)) return IsMember(kind);
        if (kind == DomainSymbolKind.Record && k.Equals("class", StringComparison.OrdinalIgnoreCase)) return true;
        return kind.ToString().Equals(k, StringComparison.OrdinalIgnoreCase);
    }

    private static ITypeSymbol? GetSymbolReturnType(ISymbol symbol) =>
        symbol switch
        {
            IMethodSymbol m when m.MethodKind != MethodKind.Constructor => m.ReturnType,
            IPropertySymbol p => p.Type,
            IFieldSymbol f => f.Type,
            IEventSymbol e => e.Type,
            _ => null
        };

    private static bool MatchesTypeName(ITypeSymbol typeSymbol, string targetType)
    {
        var cleanTarget = targetType.Trim().TrimEnd('?');
        if (string.IsNullOrEmpty(cleanTarget)) return false;

        var minDisplay = typeSymbol.ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat).TrimEnd('?');
        var fullDisplay = typeSymbol.ToDisplayString().TrimEnd('?');

        if (typeSymbol.Name.Equals(cleanTarget, StringComparison.OrdinalIgnoreCase) ||
            minDisplay.Equals(cleanTarget, StringComparison.OrdinalIgnoreCase) ||
            fullDisplay.Equals(cleanTarget, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (!cleanTarget.Contains('<'))
        {
            if (StripGenericArguments(minDisplay).Equals(cleanTarget, StringComparison.OrdinalIgnoreCase) ||
                StripGenericArguments(fullDisplay).Equals(cleanTarget, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
            return false;
        }

        return MatchesTypeNameString(fullDisplay, cleanTarget) || MatchesTypeNameString(minDisplay, cleanTarget);
    }

    private static bool MatchesReturnType(ITypeSymbol returnType, string targetReturnType)
    {
        if (MatchesTypeName(returnType, targetReturnType))
        {
            return true;
        }

        if (returnType is IArrayTypeSymbol arrayType && !targetReturnType.Trim().EndsWith("[]", StringComparison.Ordinal))
        {
            return MatchesReturnType(arrayType.ElementType, targetReturnType);
        }

        if (returnType is INamedTypeSymbol { IsGenericType: true } namedType && !targetReturnType.Contains('<'))
        {
            foreach (var typeArg in namedType.TypeArguments)
            {
                if (MatchesReturnType(typeArg, targetReturnType))
                {
                    return true;
                }
            }
        }

        return false;
    }

    private static bool MatchesTypeNameString(string candidateType, string targetType)
    {
        var cleanCandidate = candidateType.Trim().TrimEnd('?');
        var cleanTarget = targetType.Trim().TrimEnd('?');
        if (string.IsNullOrEmpty(cleanCandidate) || string.IsNullOrEmpty(cleanTarget)) return false;

        if (cleanCandidate.Equals(cleanTarget, StringComparison.OrdinalIgnoreCase)) return true;

        var strippedCandidate = StripGenericArguments(cleanCandidate);
        var shortCandidate = ExtractSimpleName(strippedCandidate);

        if (cleanTarget.Contains('<'))
        {
            var candOpen = cleanCandidate.IndexOf('<');
            var candClose = cleanCandidate.LastIndexOf('>');
            var targOpen = cleanTarget.IndexOf('<');
            var targClose = cleanTarget.LastIndexOf('>');
            if (candOpen < 0 || candClose <= candOpen || targOpen < 0 || targClose <= targOpen)
            {
                return false;
            }

            var strippedTarget = StripGenericArguments(cleanTarget);
            var shortTarget = ExtractSimpleName(strippedTarget);
            bool outerMatches = strippedCandidate.Equals(strippedTarget, StringComparison.OrdinalIgnoreCase) ||
                                (!strippedTarget.Contains('.') && shortCandidate.Equals(shortTarget, StringComparison.OrdinalIgnoreCase));
            if (!outerMatches)
            {
                return false;
            }

            var candArgs = SplitTopLevelTypeArguments(cleanCandidate[(candOpen + 1)..candClose]);
            var targArgs = SplitTopLevelTypeArguments(cleanTarget[(targOpen + 1)..targClose]);
            if (candArgs.Count != targArgs.Count)
            {
                return false;
            }

            for (int i = 0; i < candArgs.Count; i++)
            {
                if (!MatchesTypeNameString(candArgs[i], targArgs[i]))
                {
                    return false;
                }
            }

            return true;
        }

        if (strippedCandidate.Equals(cleanTarget, StringComparison.OrdinalIgnoreCase)) return true;
        if (!cleanTarget.Contains('.') && shortCandidate.Equals(cleanTarget, StringComparison.OrdinalIgnoreCase)) return true;

        if (cleanCandidate.EndsWith("[]", StringComparison.Ordinal) && !cleanTarget.EndsWith("[]", StringComparison.Ordinal))
        {
            if (MatchesTypeNameString(cleanCandidate[..^2], cleanTarget))
            {
                return true;
            }
        }

        // Also check generic type argument e.g. Task<Order> matching Order
        var openAngle = cleanCandidate.IndexOf('<');
        var closeAngle = cleanCandidate.LastIndexOf('>');
        if (openAngle >= 0 && closeAngle > openAngle)
        {
            var inner = cleanCandidate[(openAngle + 1)..closeAngle];
            foreach (var part in SplitTopLevelTypeArguments(inner))
            {
                if (MatchesTypeNameString(part, cleanTarget))
                {
                    return true;
                }
            }
        }

        return false;
    }

    private static bool MatchesCriteria(ISymbol symbol, ApiSearchCriteria criteria)
    {
        if (!MatchesKind(MapSymbolKind(symbol), criteria.Kind))
        {
            return false;
        }

        if (string.Equals(criteria.Access, "public", StringComparison.OrdinalIgnoreCase) &&
            symbol.DeclaredAccessibility != Microsoft.CodeAnalysis.Accessibility.Public)
        {
            return false;
        }

        if (string.Equals(criteria.Access, "internal", StringComparison.OrdinalIgnoreCase) &&
            symbol.DeclaredAccessibility != Microsoft.CodeAnalysis.Accessibility.Internal &&
            symbol.DeclaredAccessibility != Microsoft.CodeAnalysis.Accessibility.ProtectedOrInternal)
        {
            return false;
        }

        var isObsolete = symbol.GetAttributes().Any(a => a.AttributeClass?.Name is "ObsoleteAttribute" or "Obsolete");
        if (!criteria.IncludeObsolete && isObsolete)
        {
            return false;
        }

        if (!string.IsNullOrWhiteSpace(criteria.Namespace))
        {
            var ns = symbol.ContainingNamespace?.ToDisplayString();
            if (ns == null || (!ns.Equals(criteria.Namespace, StringComparison.OrdinalIgnoreCase) &&
                               !ns.StartsWith(criteria.Namespace + ".", StringComparison.OrdinalIgnoreCase)))
            {
                return false;
            }
        }

        var cleanAssembly = NormalizeAssemblyName(criteria.Assembly);
        if (!string.IsNullOrWhiteSpace(cleanAssembly))
        {
            var asm = symbol.ContainingAssembly?.Name;
            if (!string.Equals(asm, cleanAssembly, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }
        }

        if (!string.IsNullOrWhiteSpace(criteria.InheritsFrom))
        {
            if (symbol is not INamedTypeSymbol typeSymbol)
            {
                return false;
            }
            bool inherits = false;
            var baseType = typeSymbol.BaseType;
            while (baseType != null)
            {
                if (MatchesTypeName(baseType, criteria.InheritsFrom))
                {
                    inherits = true;
                    break;
                }
                baseType = baseType.BaseType;
            }
            if (!inherits)
            {
                foreach (var iface in typeSymbol.AllInterfaces)
                {
                    if (MatchesTypeName(iface, criteria.InheritsFrom))
                    {
                        inherits = true;
                        break;
                    }
                }
            }
            if (!inherits) return false;
        }

        if (!string.IsNullOrWhiteSpace(criteria.ReturnsType))
        {
            var returnType = GetSymbolReturnType(symbol);
            if (returnType == null || !MatchesReturnType(returnType, criteria.ReturnsType))
            {
                return false;
            }
        }

        return true;
    }

    private static bool MatchesCriteria(
        ApiDefinition api,
        ApiSearchCriteria criteria,
        List<string> activePatterns,
        Dictionary<string, Regex> regexes)
    {
        if (activePatterns.Count > 0)
        {
            var simpleName = ExtractSimpleName(api.Name);
            var fullNameWithoutParams = StripParameters(api.Name);
            var cleanFullName = CleanSignatureOrName(api.Name);
            bool anyMatched = false;

            for (int i = 0; i < activePatterns.Count; i++)
            {
                var p = activePatterns[i];
                regexes.TryGetValue(p, out var reg);
                if (MatchesSinglePattern(simpleName, cleanFullName, fullNameWithoutParams, api.Name, p, reg))
                {
                    anyMatched = true;
                    break;
                }
            }

            if (!anyMatched) return false;
        }

        if (!MatchesKind(api.Kind, criteria.Kind))
        {
            return false;
        }

        if (string.Equals(criteria.Access, "internal", StringComparison.OrdinalIgnoreCase))
        {
            // External APIs are public metadata; internal filter excludes external dependencies
            return false;
        }

        if (!criteria.IncludeObsolete && api.IsObsolete)
        {
            return false;
        }

        if (!string.IsNullOrWhiteSpace(criteria.Namespace))
        {
            var ns = ExtractNamespace(api);
            if (ns == null || (!ns.Equals(criteria.Namespace, StringComparison.OrdinalIgnoreCase) &&
                               !ns.StartsWith(criteria.Namespace + ".", StringComparison.OrdinalIgnoreCase)))
            {
                return false;
            }
        }

        if (!string.IsNullOrWhiteSpace(criteria.Assembly))
        {
            var cleanFilter = NormalizeAssemblyName(criteria.Assembly);
            if (!string.Equals(api.Assembly, cleanFilter, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }
        }

        if (!string.IsNullOrWhiteSpace(criteria.InheritsFrom))
        {
            if (!IsType(api.Kind) || api.BaseTypes == null || api.BaseTypes.Count == 0)
            {
                return false;
            }
            if (!api.BaseTypes.Any(b => MatchesTypeNameString(b, criteria.InheritsFrom)))
            {
                return false;
            }
        }

        if (!string.IsNullOrWhiteSpace(criteria.ReturnsType))
        {
            if (string.IsNullOrWhiteSpace(api.Returns) || !MatchesTypeNameString(api.Returns, criteria.ReturnsType))
            {
                return false;
            }
        }

        return true;
    }

    private static ApiDefinition CreateDefinition(ISymbol symbol, string assembly, bool isExternal, string? summary, string? solutionDir = null)
    {
        var kind = MapSymbolKind(symbol);

        var obsoleteAttr = symbol.GetAttributes().FirstOrDefault(a => a.AttributeClass?.Name is "ObsoleteAttribute" or "Obsolete");
        bool isObsolete = obsoleteAttr != null;
        string? obsoleteMessage = obsoleteAttr?.ConstructorArguments.FirstOrDefault().Value as string;

        var symbolId = SymbolKeyGenerator.GetId(symbol);
        string? file = null;
        int? line = null;
        int? endLine = null;

        var srcLoc = !isExternal ? symbol.Locations.FirstOrDefault(l => l.IsInSource) : null;
        if (srcLoc != null)
        {
            var mapped = srcLoc.GetMappedLineSpan();
            var isMapped = mapped.HasMappedPath && !string.IsNullOrWhiteSpace(mapped.Path);
            var lineSpan = isMapped ? mapped : srcLoc.GetLineSpan();
            var rawPath = !string.IsNullOrEmpty(lineSpan.Path) ? lineSpan.Path : srcLoc.SourceTree?.FilePath;
            if (!string.IsNullOrEmpty(rawPath))
            {
                file = !string.IsNullOrEmpty(solutionDir) ? PathNormalizer.GetRelativePath(solutionDir, rawPath) : rawPath;
            }
            line = lineSpan.StartLinePosition.Line + 1;
            endLine = RoslynReferenceFinder.GetDeclarationEndLine(symbol, srcLoc, lineSpan, isMapped);
        }

        var returnType = GetSymbolReturnType(symbol);
        var returns = returnType?.ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat);

        IReadOnlyList<string>? baseTypes = null;
        if (symbol is INamedTypeSymbol typeSymbol)
        {
            var bases = new List<string>();
            var bt = typeSymbol.BaseType;
            while (bt != null)
            {
                var display = bt.ToDisplayString();
                if (!bases.Contains(display, StringComparer.OrdinalIgnoreCase))
                {
                    bases.Add(display);
                }
                bt = bt.BaseType;
            }
            foreach (var iface in typeSymbol.AllInterfaces)
            {
                var display = iface.ToDisplayString();
                if (!bases.Contains(display, StringComparer.OrdinalIgnoreCase))
                {
                    bases.Add(display);
                }
            }
            if (bases.Count > 0)
            {
                baseTypes = bases;
            }
        }

        var ns = symbol.ContainingNamespace is { IsGlobalNamespace: false } cns
            ? cns.ToDisplayString()
            : null;

        return new ApiDefinition(
            Name: symbol.ToDisplayString(SymbolDisplayFormat.CSharpErrorMessageFormat),
            Kind: kind,
            Signature: symbol.ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat),
            ContainingType: symbol.ContainingType?.ToDisplayString(),
            Assembly: assembly,
            IsExternal: isExternal,
            Summary: summary,
            Returns: returns,
            IsObsolete: isObsolete,
            ObsoleteMessage: obsoleteMessage,
            File: file,
            Line: line,
            EndLine: endLine,
            SymbolId: symbolId,
            BaseTypes: baseTypes,
            Namespace: ns);
    }

    private static ApiDefinition MapSymbolToApiDefinition(ISymbol symbol, string assembly, bool isExternal, string? summary, string? solutionDir = null)
        => CreateDefinition(symbol, assembly, isExternal, summary, solutionDir);

    private static string SanitizeFileName(string name) =>
        string.Join("_", name.Split(Path.GetInvalidFileNameChars()));
}
