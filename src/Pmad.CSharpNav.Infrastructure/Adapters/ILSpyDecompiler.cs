using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using ICSharpCode.Decompiler;
using ICSharpCode.Decompiler.CSharp;
using ICSharpCode.Decompiler.CSharp.OutputVisitor;
using ICSharpCode.Decompiler.CSharp.Syntax;
using ICSharpCode.Decompiler.Documentation;
using ICSharpCode.Decompiler.Metadata;
using ICSharpCode.Decompiler.TypeSystem;
using Microsoft.CodeAnalysis;
using NuGet.Frameworks;
using NuGet.Versioning;
using Pmad.CSharpNav.Application.Ports;
using Pmad.CSharpNav.Domain;
using Pmad.CSharpNav.Infrastructure.Workspace;

namespace Pmad.CSharpNav.Infrastructure.Adapters;

/// <summary>
/// Decompiles external assemblies, classes, or single methods using ICSharpCode.Decompiler.
/// Resolves reference assemblies to runtime implementation assemblies.
/// </summary>
public sealed class ILSpyDecompiler : IAssemblyDecompiler
{
    public async Task<DecompiledSource?> DecompileAsync(
        IWorkspaceSnapshot? snapshot,
        DecompileCriteria criteria,
        CancellationToken ct = default)
    {
        var roslynSnapshot = snapshot as RoslynWorkspaceSnapshot;
        var preferredProject = roslynSnapshot?.GetPreferredProject(targetFramework: criteria.Framework);
        var compilation = preferredProject != null
            ? await roslynSnapshot!.GetCompilationAsync(preferredProject.Id, ct)
            : null;

        string? assemblyPath = null;
        string? targetTypeName = StripDocIdPrefix(criteria.Type);
        string? targetMemberName = criteria.Member;
        string? targetDocId = null;
        string? fallbackTypeFromSymbol = null;
        string? fallbackMemberFromSymbol = null;

        // Parse symbol criteria regardless of whether a workspace compilation is available
        if (string.IsNullOrWhiteSpace(criteria.File) && !string.IsNullOrWhiteSpace(criteria.Symbol))
        {
            // Parse FQN symbol or Doc-ID like T:System.Uri, M:System.Uri.IsLoopback, or System.Collections.Generic.List<T>.Add
            var fullSym = criteria.Symbol.Trim();
            char? docPrefix = null;
            if (fullSym.Length > 2 && fullSym[1] == ':' && char.IsLetter(fullSym[0]))
            {
                docPrefix = char.ToUpperInvariant(fullSym[0]);
                targetDocId = fullSym;
                if (compilation != null)
                {
                    var resolvedDocSym = DocumentationCommentId.GetFirstSymbolForDeclarationId(fullSym, compilation);
                    if (resolvedDocSym != null)
                    {
                        var containingType = (resolvedDocSym as INamedTypeSymbol) ?? resolvedDocSym.ContainingType;
                        if (containingType != null)
                        {
                            targetTypeName = containingType.OriginalDefinition.ToDisplayString();
                        }
                        if (resolvedDocSym is not INamedTypeSymbol && string.IsNullOrWhiteSpace(targetMemberName))
                        {
                            targetMemberName = resolvedDocSym.Name;
                        }
                        assemblyPath = ResolveAssemblyPath(compilation, resolvedDocSym.ContainingAssembly);
                    }
                }
                fullSym = fullSym[2..];
            }

            if (string.IsNullOrWhiteSpace(targetTypeName))
            {
                var hadParens = false;
                var parenSuffix = string.Empty;
                var parenIdx = fullSym.IndexOf('(');
                if (parenIdx >= 0)
                {
                    parenSuffix = fullSym[parenIdx..];
                    fullSym = fullSym[..parenIdx];
                    hadParens = true;
                }

                if (docPrefix == 'T')
                {
                    targetTypeName = fullSym;
                }
                else
                {
                    var (splitType, splitMember) = SplitTypeAndMember(fullSym);
                    if (docPrefix != null || hadParens || splitMember is ".ctor" or ".cctor")
                    {
                        targetTypeName = splitType;
                        if (string.IsNullOrWhiteSpace(targetMemberName))
                        {
                            targetMemberName = splitMember + parenSuffix;
                        }
                    }
                    else if (!string.IsNullOrWhiteSpace(targetMemberName) || splitMember == null)
                    {
                        targetTypeName = fullSym;
                    }
                    else
                    {
                        // Unprefixed dotted symbol without parentheses (e.g. "System.Uri" vs "System.Uri.IsLoopback"):
                        // Try resolving fullSym as a type first; fall back to splitType + splitMember if not a type.
                        targetTypeName = fullSym;
                        fallbackTypeFromSymbol = splitType;
                        fallbackMemberFromSymbol = splitMember;
                    }
                }
            }
        }

        if (criteria.Package != null)
        {
            return DecompileFromPackage(
                criteria.Package,
                criteria.Assembly,
                targetTypeName,
                targetMemberName,
                targetDocId,
                fallbackTypeFromSymbol,
                fallbackMemberFromSymbol);
        }
        // If queried by source code position: file, line, [column]
        if (!string.IsNullOrWhiteSpace(criteria.File) && criteria.Line.HasValue)
        {
            if (roslynSnapshot == null) return null;
            var col = criteria.Column ?? 1;
            var docId = roslynSnapshot.FindDocumentId(criteria.File);
            if (docId != null)
            {
                var doc = roslynSnapshot.Solution.GetDocument(docId);
                if (doc != null)
                {
                    var docCompilation = await roslynSnapshot.GetCompilationAsync(doc.Project.Id, ct);
                    if (docCompilation != null)
                    {
                        compilation = docCompilation;
                    }
                    var sourceText = await doc.GetTextAsync(ct);
                    if (criteria.Line.Value < 1 || criteria.Line.Value > sourceText.Lines.Count)
                    {
                        return null;
                    }
                    var textLine = sourceText.Lines[criteria.Line.Value - 1];
                    var pos = textLine.Start + Math.Clamp(col - 1, 0, textLine.Span.Length);
                    var semModel = await doc.GetSemanticModelAsync(ct);
                    var root = await doc.GetSyntaxRootAsync(ct);
                    if (semModel != null && root != null)
                    {
                        var token = root.FindToken(pos);
                        var node = token.Parent;
                        var symbol = node != null ? (semModel.GetSymbolInfo(node, ct).Symbol ?? semModel.GetDeclaredSymbol(node, ct)) : null;

                        if (symbol == null && node != null)
                        {
                            var parent = node.Parent;
                            while (parent != null && symbol == null)
                            {
                                if (parent is Microsoft.CodeAnalysis.CSharp.Syntax.MemberDeclarationSyntax or Microsoft.CodeAnalysis.CSharp.Syntax.BaseTypeDeclarationSyntax)
                                {
                                    break;
                                }
                                symbol = semModel.GetSymbolInfo(parent, ct).Symbol ?? semModel.GetDeclaredSymbol(parent, ct);
                                parent = parent.Parent;
                            }
                        }

                        if (symbol == null || (!criteria.Column.HasValue && symbol.Locations.Any(l => l.IsInSource)))
                        {
                            foreach (var tok in root.DescendantTokens(textLine.Span))
                            {
                                if (tok.Parent == null) continue;
                                var cand = semModel.GetSymbolInfo(tok.Parent, ct).Symbol;
                                if (cand != null && !cand.Locations.Any(l => l.IsInSource))
                                {
                                    symbol = cand;
                                    break;
                                }
                                symbol ??= cand;
                            }
                        }

                        if (symbol is ILocalSymbol localSym)
                        {
                            symbol = localSym.Type;
                        }
                        else if (symbol is IParameterSymbol paramSym)
                        {
                            symbol = paramSym.Type;
                        }
                        else if (symbol is IFieldSymbol fieldSym && fieldSym.Locations.Any(l => l.IsInSource))
                        {
                            symbol = fieldSym.Type;
                        }
                        else if (symbol is IPropertySymbol propSym && propSym.Locations.Any(l => l.IsInSource))
                        {
                            symbol = propSym.Type;
                        }
                        else if (symbol is IEventSymbol eventSym && eventSym.Locations.Any(l => l.IsInSource))
                        {
                            symbol = eventSym.Type;
                        }

                        if (symbol != null)
                        {
                            var containingType = (symbol as INamedTypeSymbol) ?? symbol.ContainingType;
                            if (containingType != null)
                            {
                                targetTypeName = containingType.OriginalDefinition.ToDisplayString();
                            }
                            if (symbol is not INamedTypeSymbol)
                            {
                                targetMemberName = symbol.Name;
                            }

                            if (compilation != null)
                            {
                                assemblyPath = ResolveAssemblyPath(compilation, symbol.ContainingAssembly);
                            }
                        }
                    }
                }
            }
        }

        assemblyPath ??= await TryResolveAssemblyPathAsync(roslynSnapshot, preferredProject, compilation, targetTypeName, criteria.Assembly, ct);

        if (assemblyPath == null && fallbackTypeFromSymbol != null)
        {
            var fallbackPath = await TryResolveAssemblyPathAsync(roslynSnapshot, preferredProject, compilation, fallbackTypeFromSymbol, criteria.Assembly, ct);
            if (fallbackPath != null)
            {
                targetTypeName = fallbackTypeFromSymbol;
                targetMemberName ??= fallbackMemberFromSymbol;
                assemblyPath = fallbackPath;
                fallbackTypeFromSymbol = null;
            }
        }

        if (string.IsNullOrWhiteSpace(assemblyPath) || !File.Exists(assemblyPath))
        {
            var isReferenced = compilation != null && !string.IsNullOrWhiteSpace(criteria.Assembly) &&
                compilation.References.Any(r => r.Display != null && r.Display.Contains(criteria.Assembly, StringComparison.OrdinalIgnoreCase));

            if (isReferenced)
            {
                throw new Pmad.CSharpNav.Application.Exceptions.NavException(
                    "NUGET_RESTORE_REQUIRED",
                    $"Referenced assembly '{criteria.Assembly}' was not found on disk. Please run 'dotnet restore' on the solution.");
            }

            return null;
        }

        // Map reference assembly to implementation assembly
        var (finalAssemblyPath, isRefAssemblyOnly) = MapToImplementationAssembly(assemblyPath);

        if (string.IsNullOrWhiteSpace(targetTypeName))
        {
            return null;
        }

        var result = DecompileInternal(finalAssemblyPath, targetTypeName, targetMemberName, isRefAssemblyOnly, targetDocId: targetDocId);
        if (result == null && fallbackTypeFromSymbol != null)
        {
            var fallbackPath = await TryResolveAssemblyPathAsync(roslynSnapshot, preferredProject, compilation, fallbackTypeFromSymbol, criteria.Assembly, ct) ?? assemblyPath;
            var (finalFallbackPath, fallbackRefOnly) = MapToImplementationAssembly(fallbackPath);
            result = DecompileInternal(finalFallbackPath, fallbackTypeFromSymbol, fallbackMemberFromSymbol, fallbackRefOnly, targetDocId: targetDocId);
        }

        return result;
    }

    private static DecompiledSource? DecompileFromPackage(
        ResolvedNuGetPackage package,
        string? assemblyFilter,
        string? targetTypeName,
        string? targetMemberName,
        string? targetDocId,
        string? fallbackTypeFromSymbol,
        string? fallbackMemberFromSymbol)
    {
        if (string.IsNullOrWhiteSpace(targetTypeName))
        {
            throw new Pmad.CSharpNav.Application.Exceptions.NavException(
                "INVALID_REQUEST",
                "Either --type or --symbol must be specified when decompiling a NuGet package.");
        }

        var candidatePaths = package.AllAssemblyPaths
            .Where(File.Exists)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        if (!string.IsNullOrWhiteSpace(assemblyFilter))
        {
            var cleanFilter = assemblyFilter.EndsWith(".dll", StringComparison.OrdinalIgnoreCase)
                ? assemblyFilter[..^4]
                : assemblyFilter;

            var filtered = candidatePaths
                .Where(p => string.Equals(Path.GetFileNameWithoutExtension(p), cleanFilter, StringComparison.OrdinalIgnoreCase))
                .ToList();

            candidatePaths = filtered;
        }

        if (candidatePaths.Count == 0)
        {
            return null;
        }

        var extraSearchDirs = package.AllAssemblyPaths
            .Select(Path.GetDirectoryName)
            .Where(d => !string.IsNullOrWhiteSpace(d))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Cast<string>()
            .ToList();

        var nuGetPackagesRoot = package.NuGetPackagesPath ?? NuGetPackageResolver.GetDefaultGlobalPackagesFolder();
        var allowedForwardPaths = candidatePaths;

        foreach (var candPath in candidatePaths)
        {
            try
            {
                var (mappedPath, candRefOnly) = MapToImplementationAssembly(candPath);
                var result = DecompileInternal(
                    mappedPath,
                    targetTypeName,
                    targetMemberName,
                    package.IsReferenceAssemblyOnly || candRefOnly,
                    extraSearchDirs,
                    package.AllAssemblyPaths,
                    inMemory: true,
                    nuGetPackagesRoot: nuGetPackagesRoot,
                    targetFramework: package.TargetFramework,
                    targetDocId: targetDocId,
                    restrictToPackage: true,
                    allowedForwardPaths: allowedForwardPaths);

                if (result != null)
                {
                    return result;
                }
            }
            catch (Exception ex) when (ex is BadImageFormatException or IOException or UnauthorizedAccessException)
            {
                // Skip unreadable or native DLLs and try remaining package assemblies
            }
        }

        if (!string.IsNullOrWhiteSpace(fallbackTypeFromSymbol))
        {
            foreach (var candPath in candidatePaths)
            {
                try
                {
                    var (mappedPath, candRefOnly) = MapToImplementationAssembly(candPath);
                    var result = DecompileInternal(
                        mappedPath,
                        fallbackTypeFromSymbol,
                        fallbackMemberFromSymbol,
                        package.IsReferenceAssemblyOnly || candRefOnly,
                        extraSearchDirs,
                        package.AllAssemblyPaths,
                        inMemory: true,
                        nuGetPackagesRoot: nuGetPackagesRoot,
                        targetFramework: package.TargetFramework,
                        targetDocId: targetDocId,
                        restrictToPackage: true,
                        allowedForwardPaths: allowedForwardPaths);

                    if (result != null)
                    {
                        return result;
                    }
                }
                catch (Exception ex) when (ex is BadImageFormatException or IOException or UnauthorizedAccessException)
                {
                    // Skip unreadable or native DLLs
                }
            }
        }

        return null;
    }

    private static DecompiledSource? DecompileInternal(
        string assemblyPath,
        string typeName,
        string? memberName,
        bool isRefAssemblyOnly,
        IReadOnlyList<string>? extraSearchDirectories = null,
        IReadOnlyList<string>? packageAssemblyPaths = null,
        bool inMemory = false,
        HashSet<string>? visitedAssemblies = null,
        string? nuGetPackagesRoot = null,
        string? targetFramework = null,
        string? targetDocId = null,
        bool restrictToPackage = false,
        IReadOnlyList<string>? allowedForwardPaths = null)
    {
        visitedAssemblies ??= new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (!visitedAssemblies.Add(assemblyPath))
        {
            return null;
        }

        var settings = new DecompilerSettings(LanguageVersion.CSharp10_0)
        {
            ThrowOnAssemblyResolveErrors = false
        };

        CSharpDecompiler? decompiler = null;
        IDisposable? disposableResources = null;

        try
        {
            if (inMemory || extraSearchDirectories != null || packageAssemblyPaths != null)
            {
                var resolver = new InMemoryPackageAssemblyResolver(
                    assemblyPath,
                    extraSearchDirectories ?? [],
                    packageAssemblyPaths ?? [],
                    nuGetPackagesRoot,
                    targetFramework);
                disposableResources = resolver;
                var mainPe = resolver.LoadMainModule(assemblyPath);
                decompiler = new CSharpDecompiler(mainPe, resolver, settings);
            }
            else
            {
                decompiler = new CSharpDecompiler(assemblyPath, settings);
            }

            // Normalize type name for ILSpy (e.g. List<T> -> List`1, List<T>.Enumerator -> List`1+Enumerator)
            var cleanTypeName = NormalizeTypeNameForMetadata(typeName);
            var typeSystem = decompiler.TypeSystem;
            var typeDefinition = FindTypeDefinition(typeSystem, typeName, cleanTypeName);

            if (typeDefinition == null)
            {
                return null;
            }

            if (typeDefinition.ParentModule != null && typeDefinition.ParentModule != typeSystem.MainModule)
            {
                var targetAssemblyName = typeDefinition.ParentModule.AssemblyName;
                string? forwardedPath = null;

                var moduleFile = typeDefinition.ParentModule.MetadataFile?.FileName;
                if (!string.IsNullOrWhiteSpace(moduleFile) && File.Exists(moduleFile))
                {
                    if (!restrictToPackage || IsAllowedForwardPath(moduleFile, targetAssemblyName, allowedForwardPaths))
                    {
                        forwardedPath = moduleFile;
                    }
                }

                if (forwardedPath == null && !string.IsNullOrWhiteSpace(targetAssemblyName))
                {
                    var searchPool = allowedForwardPaths ?? packageAssemblyPaths;
                    if (searchPool != null)
                    {
                        forwardedPath = searchPool.FirstOrDefault(p =>
                            string.Equals(Path.GetFileNameWithoutExtension(p), targetAssemblyName, StringComparison.OrdinalIgnoreCase) &&
                            File.Exists(p));
                    }

                    if (forwardedPath == null && !restrictToPackage)
                    {
                        var runtimeDir = Path.GetDirectoryName(typeof(object).Assembly.Location);
                        if (runtimeDir != null)
                        {
                            var runtimeCandidate = Path.Combine(runtimeDir, targetAssemblyName + ".dll");
                            if (File.Exists(runtimeCandidate))
                            {
                                forwardedPath = runtimeCandidate;
                            }
                        }
                    }
                }

                if (forwardedPath == null || string.Equals(assemblyPath, forwardedPath, StringComparison.OrdinalIgnoreCase))
                {
                    // Never pass a foreign module's MetadataToken to MainModule's CSharpDecompiler
                    return null;
                }

                var (mappedForwarded, forwardedRefOnly) = MapToImplementationAssembly(forwardedPath);
                return DecompileInternal(
                    mappedForwarded,
                    typeName,
                    memberName,
                    forwardedRefOnly,
                    extraSearchDirectories,
                    packageAssemblyPaths,
                    inMemory,
                    visitedAssemblies,
                    nuGetPackagesRoot,
                    targetFramework,
                    targetDocId,
                    restrictToPackage,
                    allowedForwardPaths);
            }

            string decompiledSource;
            string? resolvedMemberDisplay = memberName;

            if (!string.IsNullOrWhiteSpace(memberName))
            {
                var member = SelectMember(typeDefinition, memberName, targetDocId);
                if (member == null || member.MetadataToken.IsNil)
                {
                    return null;
                }

                resolvedMemberDisplay = member.Name;

                try
                {
                    decompiledSource = decompiler.DecompileAsString(member.MetadataToken).Trim();
                }
                catch
                {
                    return null;
                }
            }
            else
            {
                // Decompile entire type using resolved FullTypeName so unqualified inputs succeed
                decompiledSource = decompiler.DecompileTypeAsString(typeDefinition.FullTypeName).Trim();
            }

            var asmName = Path.GetFileNameWithoutExtension(assemblyPath);

            return new DecompiledSource(
                Assembly: asmName,
                Type: typeDefinition.FullName,
                Member: resolvedMemberDisplay,
                LanguageVersion: "CSharp10",
                Source: decompiledSource,
                IsReferenceAssemblyOnly: isRefAssemblyOnly);
        }
        finally
        {
            if (disposableResources != null)
            {
                disposableResources.Dispose();
            }
            else
            {
                (decompiler?.TypeSystem.MainModule.MetadataFile as IDisposable)?.Dispose();
            }
        }
    }

    private static bool IsAllowedForwardPath(
        string candidatePath,
        string? targetAssemblyName,
        IReadOnlyList<string>? allowedForwardPaths)
    {
        if (allowedForwardPaths == null || allowedForwardPaths.Count == 0)
        {
            return false;
        }

        return allowedForwardPaths.Any(p =>
            string.Equals(p, candidatePath, StringComparison.OrdinalIgnoreCase) ||
            (!string.IsNullOrWhiteSpace(targetAssemblyName) &&
             string.Equals(Path.GetFileNameWithoutExtension(p), targetAssemblyName, StringComparison.OrdinalIgnoreCase)));
    }

    private static ITypeDefinition? FindTypeDefinition(IDecompilerTypeSystem typeSystem, string rawTypeName, string cleanTypeName)
    {
        foreach (var candidate in EnumerateMetadataNameVariants(cleanTypeName))
        {
            var found = typeSystem.MainModule.Compilation.FindType(new FullTypeName(candidate)).GetDefinition();
            if (found != null)
            {
                return found;
            }
        }

        var cleanDotForm = cleanTypeName.Replace('+', '.');
        var hasQualifier = cleanDotForm.Contains('.', StringComparison.Ordinal);

        ITypeDefinition? suffixOrSimpleMatch = null;
        foreach (var t in typeSystem.MainModule.TypeDefinitions)
        {
            var reflectionDot = t.FullTypeName.ReflectionName.Replace('+', '.');
            if (string.Equals(t.FullName, cleanDotForm, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(t.FullTypeName.ReflectionName, cleanTypeName, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(reflectionDot, cleanDotForm, StringComparison.OrdinalIgnoreCase))
            {
                return t;
            }

            if (suffixOrSimpleMatch != null)
            {
                continue;
            }

            var metaSimple = t.TypeParameterCount > 0 ? $"{t.Name}`{t.TypeParameterCount}" : t.Name;
            if (!hasQualifier)
            {
                if (cleanTypeName.Contains('`', StringComparison.Ordinal))
                {
                    if (string.Equals(metaSimple, cleanTypeName, StringComparison.OrdinalIgnoreCase))
                    {
                        suffixOrSimpleMatch = t;
                    }
                }
                else if (string.Equals(t.Name, cleanTypeName, StringComparison.OrdinalIgnoreCase) ||
                         string.Equals(t.Name, rawTypeName, StringComparison.OrdinalIgnoreCase))
                {
                    suffixOrSimpleMatch = t;
                }
            }
            else
            {
                if (reflectionDot.EndsWith("." + cleanDotForm, StringComparison.OrdinalIgnoreCase) ||
                    t.FullName.EndsWith("." + cleanDotForm, StringComparison.OrdinalIgnoreCase))
                {
                    suffixOrSimpleMatch = t;
                }
            }
        }

        return suffixOrSimpleMatch;
    }

    private static IEnumerable<string> EnumerateMetadataNameVariants(string cleanTypeName)
    {
        yield return cleanTypeName;

        // Allow Outer.Nested syntax to resolve as Outer+Nested
        if (!cleanTypeName.Contains('+', StringComparison.Ordinal) && cleanTypeName.Contains('.', StringComparison.Ordinal))
        {
            var chars = cleanTypeName.ToCharArray();
            for (int i = chars.Length - 1; i >= 0; i--)
            {
                if (chars[i] == '.')
                {
                    chars[i] = '+';
                    yield return new string(chars);
                }
            }
        }
    }

    private static IMember? SelectMember(ITypeDefinition typeDefinition, string memberQuery, string? exactDocId)
    {
        if (!string.IsNullOrWhiteSpace(exactDocId))
        {
            foreach (var m in typeDefinition.Members)
            {
                try
                {
                    var id = IdStringProvider.GetIdString(m);
                    if (string.Equals(id, exactDocId, StringComparison.OrdinalIgnoreCase))
                    {
                        return m;
                    }
                }
                catch
                {
                    // Ignore Doc-ID generation edge cases
                }
            }
        }

        var trimmed = memberQuery.Trim();
        List<string>? paramTypes = null;
        int? paramCount = null;
        var parenIdx = trimmed.IndexOf('(');
        if (parenIdx >= 0)
        {
            var closeParen = trimmed.LastIndexOf(')');
            var inside = closeParen > parenIdx
                ? trimmed[(parenIdx + 1)..closeParen].Trim()
                : trimmed[(parenIdx + 1)..].Trim();
            trimmed = trimmed[..parenIdx].Trim();
            if (string.IsNullOrEmpty(inside))
            {
                paramCount = 0;
                paramTypes = [];
            }
            else
            {
                paramTypes = SplitGenericOrParamList(inside);
                paramCount = paramTypes.Count;
            }
        }

        int? genericArity = null;
        var doubleBacktick = trimmed.IndexOf("``", StringComparison.Ordinal);
        if (doubleBacktick >= 0)
        {
            if (int.TryParse(trimmed[(doubleBacktick + 2)..], out var arity))
            {
                genericArity = arity;
            }
            trimmed = trimmed[..doubleBacktick];
        }
        else
        {
            var singleBacktick = trimmed.IndexOf('`');
            if (singleBacktick >= 0)
            {
                if (int.TryParse(trimmed[(singleBacktick + 1)..], out var arity))
                {
                    genericArity = arity;
                }
                trimmed = trimmed[..singleBacktick];
            }
            else
            {
                var angleIdx = trimmed.IndexOf('<');
                var angleClose = trimmed.LastIndexOf('>');
                if (angleIdx >= 0 && angleClose > angleIdx)
                {
                    genericArity = SplitGenericOrParamList(trimmed[(angleIdx + 1)..angleClose]).Count;
                    trimmed = trimmed[..angleIdx];
                }
            }
        }

        var normalizedExplicit = trimmed.Replace('#', '.');
        var cleanMemberName = NormalizeMemberName(normalizedExplicit);
        var isIndexerQuery = string.Equals(normalizedExplicit, "this[]", StringComparison.OrdinalIgnoreCase) ||
                             string.Equals(normalizedExplicit, "this", StringComparison.OrdinalIgnoreCase) ||
                             string.Equals(cleanMemberName, "Item", StringComparison.OrdinalIgnoreCase);

        var candidates = new List<(IMember Member, int Score)>();
        foreach (var m in typeDefinition.Members)
        {
            int score = 0;
            if (isIndexerQuery && m.SymbolKind == ICSharpCode.Decompiler.TypeSystem.SymbolKind.Indexer)
            {
                score += 100;
            }
            else if (cleanMemberName == ".ctor" && m.SymbolKind == ICSharpCode.Decompiler.TypeSystem.SymbolKind.Constructor && !m.IsStatic)
            {
                score += 100;
            }
            else if (cleanMemberName == ".cctor" && m.SymbolKind == ICSharpCode.Decompiler.TypeSystem.SymbolKind.Constructor && m.IsStatic)
            {
                score += 100;
            }
            else if (normalizedExplicit.Contains('.', StringComparison.Ordinal) &&
                     m.IsExplicitInterfaceImplementation &&
                     (m.Name.EndsWith("." + normalizedExplicit, StringComparison.OrdinalIgnoreCase) ||
                      string.Equals(m.Name, normalizedExplicit, StringComparison.OrdinalIgnoreCase)))
            {
                score += 120;
            }
            else if (string.Equals(m.Name, cleanMemberName, StringComparison.OrdinalIgnoreCase) ||
                     string.Equals(m.Name, trimmed, StringComparison.OrdinalIgnoreCase))
            {
                score += 100;
            }
            else
            {
                continue;
            }

            if (genericArity.HasValue)
            {
                var actualArity = m is IMethod gm ? gm.TypeParameters.Count : 0;
                if (actualArity != genericArity.Value)
                {
                    continue;
                }
                score += 30;
            }
            else if (m is IMethod gmNoArity && gmNoArity.TypeParameters.Count == 0)
            {
                score += 5;
            }

            if (paramCount.HasValue)
            {
                if (m is not IParameterizedMember pm || pm.Parameters.Count != paramCount.Value)
                {
                    continue;
                }
                score += 40;

                if (paramTypes is { Count: > 0 })
                {
                    var allParamsMatch = true;
                    for (int i = 0; i < paramTypes.Count; i++)
                    {
                        if (!ParameterTypeMatches(pm.Parameters[i].Type, paramTypes[i]))
                        {
                            allParamsMatch = false;
                            break;
                        }
                    }

                    if (!allParamsMatch)
                    {
                        continue;
                    }
                    score += 50;
                }
            }

            candidates.Add((m, score));
        }

        return candidates
            .OrderByDescending(c => c.Score)
            .Select(c => c.Member)
            .FirstOrDefault();
    }

    private static bool ParameterTypeMatches(IType actualType, string requested)
    {
        var req = requested.Trim().TrimEnd('@', '&');
        var aliasMap = req.ToLowerInvariant() switch
        {
            "string" => "System.String",
            "int" => "System.Int32",
            "long" => "System.Int64",
            "bool" => "System.Boolean",
            "double" => "System.Double",
            "float" => "System.Single",
            "decimal" => "System.Decimal",
            "object" => "System.Object",
            "byte" => "System.Byte",
            "char" => "System.Char",
            "short" => "System.Int16",
            "uint" => "System.UInt32",
            "ulong" => "System.UInt64",
            _ => req
        };

        return string.Equals(actualType.FullName, aliasMap, StringComparison.OrdinalIgnoreCase) ||
               string.Equals(actualType.ReflectionName, aliasMap, StringComparison.OrdinalIgnoreCase) ||
               string.Equals(actualType.Name, aliasMap, StringComparison.OrdinalIgnoreCase) ||
               actualType.FullName.EndsWith("." + aliasMap, StringComparison.OrdinalIgnoreCase);
    }

    private static List<string> SplitGenericOrParamList(string text)
    {
        var list = new List<string>();
        int depth = 0;
        int start = 0;
        for (int i = 0; i < text.Length; i++)
        {
            char c = text[i];
            if (c is '<' or '(' or '[') depth++;
            else if (c is '>' or ')' or ']' && depth > 0) depth--;
            else if (c == ',' && depth == 0)
            {
                list.Add(text[start..i].Trim());
                start = i + 1;
            }
        }
        list.Add(text[start..].Trim());
        return list;
    }

    private sealed class InMemoryPackageAssemblyResolver : IAssemblyResolver, IDisposable
    {
        private readonly UniversalAssemblyResolver _inner;
        private readonly Dictionary<string, string> _packageAssembliesByName;
        private readonly string? _nuGetPackagesRoot;
        private readonly NuGetFramework _preferredFramework;
        private readonly object _sync = new();
        private readonly Dictionary<string, string?> _nugetLookupCache = new(StringComparer.OrdinalIgnoreCase);
        private readonly List<PEFile> _loadedFiles = new();
        private readonly Dictionary<string, PEFile> _cacheByPath = new(StringComparer.OrdinalIgnoreCase);

        public InMemoryPackageAssemblyResolver(
            string mainAssemblyPath,
            IReadOnlyList<string> extraSearchDirectories,
            IReadOnlyList<string> packageAssemblyPaths,
            string? nuGetPackagesRoot = null,
            string? targetFramework = null)
        {
            _nuGetPackagesRoot = nuGetPackagesRoot;
            var parsedTfm = !string.IsNullOrWhiteSpace(targetFramework)
                ? NuGetFramework.ParseFolder(targetFramework.Trim())
                : NuGetFramework.UnsupportedFramework;
            _preferredFramework = !parsedTfm.IsUnsupported ? parsedTfm : NuGetFramework.ParseFolder("net10.0");

            _inner = new UniversalAssemblyResolver(
                mainAssemblyPath,
                throwOnError: false,
                targetFramework: null);

            foreach (var dir in extraSearchDirectories)
            {
                if (!string.IsNullOrWhiteSpace(dir) && Directory.Exists(dir))
                {
                    _inner.AddSearchDirectory(dir);
                }
            }

            var runtimeDir = Path.GetDirectoryName(typeof(object).Assembly.Location);
            if (!string.IsNullOrWhiteSpace(runtimeDir) && Directory.Exists(runtimeDir))
            {
                _inner.AddSearchDirectory(runtimeDir);
            }

            _packageAssembliesByName = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var path in packageAssemblyPaths)
            {
                if (File.Exists(path))
                {
                    var name = Path.GetFileNameWithoutExtension(path);
                    _packageAssembliesByName.TryAdd(name, path);
                }
            }
        }

        public PEFile LoadMainModule(string filePath)
        {
            lock (_sync)
            {
                if (_cacheByPath.TryGetValue(filePath, out var existing))
                {
                    return existing;
                }

                var bytes = File.ReadAllBytes(filePath);
                var stream = new MemoryStream(bytes, writable: false);
                PEFile peFile;
                try
                {
                    peFile = new PEFile(filePath, stream, PEStreamOptions.PrefetchEntireImage);
                }
                catch
                {
                    stream.Dispose();
                    throw;
                }
                _loadedFiles.Add(peFile);
                _cacheByPath[filePath] = peFile;
                return peFile;
            }
        }

        public MetadataFile? Resolve(IAssemblyReference reference)
        {
            try
            {
                if (_packageAssembliesByName.TryGetValue(reference.Name, out var explicitPath))
                {
                    return LoadMainModule(explicitPath);
                }

                var foundPath = _inner.FindAssemblyFile(reference);
                if (!string.IsNullOrWhiteSpace(foundPath) && File.Exists(foundPath))
                {
                    return LoadMainModule(foundPath);
                }

                var nugetPath = TryResolveFromNuGetPackages(reference);
                if (!string.IsNullOrWhiteSpace(nugetPath) && File.Exists(nugetPath))
                {
                    return LoadMainModule(nugetPath);
                }
            }
            catch (Exception ex) when (ex is BadImageFormatException or IOException or UnauthorizedAccessException)
            {
                return null;
            }

            return null;
        }

        private string? TryResolveFromNuGetPackages(IAssemblyReference reference)
        {
            if (string.IsNullOrWhiteSpace(_nuGetPackagesRoot) ||
                string.IsNullOrWhiteSpace(reference.Name) ||
                !NuGetPackageResolver.IsValidPackageId(reference.Name) ||
                !Directory.Exists(_nuGetPackagesRoot))
            {
                return null;
            }

            var cacheKey = $"{reference.Name}|{reference.Version}";
            lock (_sync)
            {
                if (_nugetLookupCache.TryGetValue(cacheKey, out var cached))
                {
                    return cached;
                }
            }

            string? resolved = null;
            try
            {
                var pkgIdDir = NuGetPackageResolver.FindSubdirectoryCaseInsensitive(_nuGetPackagesRoot, reference.Name.ToLowerInvariant());
                if (pkgIdDir != null)
                {
                    var candidates = new List<(NuGetVersion Version, string Dir)>();
                    foreach (var verDir in Directory.EnumerateDirectories(pkgIdDir))
                    {
                        if (!NuGetPackageResolver.IsCompleteGlobalPackageDirectory(verDir))
                        {
                            continue;
                        }
                        if (NuGetVersion.TryParse(Path.GetFileName(verDir), out var parsedVer))
                        {
                            candidates.Add((parsedVer, verDir));
                        }
                    }

                    if (candidates.Count > 0)
                    {
                        var refVer = reference.Version;
                        var best = candidates
                            .OrderByDescending(c => refVer != null && c.Version.Major == refVer.Major && c.Version.Minor == refVer.Minor && c.Version.Patch == refVer.Build)
                            .ThenByDescending(c => refVer != null && c.Version.Major == refVer.Major && c.Version.Minor == refVer.Minor)
                            .ThenByDescending(c => !c.Version.IsPrerelease)
                            .ThenByDescending(c => c.Version)
                            .First();

                        var (dlls, _, _) = NuGetPackageResolver.SelectTargetFrameworkAssemblies(best.Dir, _preferredFramework, allowFallbackToHighest: true);
                        resolved = dlls.FirstOrDefault(p =>
                            string.Equals(Path.GetFileNameWithoutExtension(p), reference.Name, StringComparison.OrdinalIgnoreCase));
                    }
                }
            }
            catch
            {
                resolved = null;
            }

            lock (_sync)
            {
                _nugetLookupCache[cacheKey] = resolved;
            }
            return resolved;
        }

        public Task<MetadataFile?> ResolveAsync(IAssemblyReference reference) =>
            Task.FromResult(Resolve(reference));

        public MetadataFile? ResolveModule(MetadataFile mainModule, string moduleName)
        {
            var baseDir = Path.GetDirectoryName(mainModule.FileName);
            if (!string.IsNullOrWhiteSpace(baseDir))
            {
                var cand = Path.Combine(baseDir, moduleName);
                if (File.Exists(cand))
                {
                    return LoadMainModule(cand);
                }
            }

            return null;
        }

        public Task<MetadataFile?> ResolveModuleAsync(MetadataFile mainModule, string moduleName) =>
            Task.FromResult(ResolveModule(mainModule, moduleName));

        public IDisposable? BeginSnapshot() => null;

        public void Dispose()
        {
            lock (_sync)
            {
                foreach (var pe in _loadedFiles)
                {
                    try
                    {
                        pe.Dispose();
                    }
                    catch
                    {
                        // Best effort
                    }
                }
                _loadedFiles.Clear();
                _cacheByPath.Clear();
            }
        }
    }

    private static async Task<string?> TryResolveAssemblyPathAsync(
        RoslynWorkspaceSnapshot? roslynSnapshot,
        Project? preferredProject,
        Compilation? compilation,
        string? targetTypeName,
        string? assemblyName,
        CancellationToken ct)
    {
        string? assemblyPath = null;

        if (compilation != null && !string.IsNullOrWhiteSpace(targetTypeName))
        {
            var cleanTypeName = NormalizeTypeNameForMetadata(targetTypeName);
            var typeSymbol = compilation.GetTypeByMetadataName(cleanTypeName)
                ?? compilation.GetTypeByMetadataName(targetTypeName);

            if (typeSymbol != null)
            {
                assemblyPath = ResolveAssemblyPath(compilation, typeSymbol.ContainingAssembly);
            }
        }

        if (assemblyPath == null && compilation != null && !string.IsNullOrWhiteSpace(assemblyName))
        {
            assemblyPath = ResolveAssemblyPathByName(compilation, assemblyName);
        }

        // Check other projects in the solution if not found in preferred project
        if (assemblyPath == null && roslynSnapshot != null && (!string.IsNullOrWhiteSpace(targetTypeName) || !string.IsNullOrWhiteSpace(assemblyName)))
        {
            foreach (var proj in roslynSnapshot.Solution.Projects)
            {
                if (preferredProject != null && proj.Id == preferredProject.Id) continue;
                var projCompilation = await roslynSnapshot.GetCompilationAsync(proj.Id, ct);
                if (projCompilation == null) continue;

                if (assemblyPath == null && !string.IsNullOrWhiteSpace(targetTypeName))
                {
                    var cleanTypeName = NormalizeTypeNameForMetadata(targetTypeName);
                    var typeSymbol = projCompilation.GetTypeByMetadataName(cleanTypeName)
                        ?? projCompilation.GetTypeByMetadataName(targetTypeName);

                    if (typeSymbol != null)
                    {
                        assemblyPath = ResolveAssemblyPath(projCompilation, typeSymbol.ContainingAssembly);
                    }
                }

                if (assemblyPath == null && !string.IsNullOrWhiteSpace(assemblyName))
                {
                    assemblyPath = ResolveAssemblyPathByName(projCompilation, assemblyName);
                }

                if (assemblyPath != null) break;
            }
        }

        // Fallback: check shared runtime directory for BCL assemblies
        if (assemblyPath == null)
        {
            var runtimeDir = Path.GetDirectoryName(typeof(object).Assembly.Location);
            if (runtimeDir != null)
            {
                if (!string.IsNullOrWhiteSpace(assemblyName))
                {
                    var cand1 = Path.Combine(runtimeDir, assemblyName.EndsWith(".dll", StringComparison.OrdinalIgnoreCase) ? assemblyName : assemblyName + ".dll");
                    if (File.Exists(cand1)) assemblyPath = cand1;
                }
                if (assemblyPath == null && !string.IsNullOrWhiteSpace(targetTypeName))
                {
                    assemblyPath = ResolveRuntimeAssemblyForType(runtimeDir, NormalizeTypeNameForMetadata(targetTypeName));
                }
            }
        }

        return assemblyPath;
    }

    private static (string TypeName, string? MemberName) SplitTypeAndMember(string fullSym)
    {
        if (fullSym.EndsWith("..ctor", StringComparison.OrdinalIgnoreCase))
        {
            return (fullSym[..^6], ".ctor");
        }
        if (fullSym.EndsWith("..cctor", StringComparison.OrdinalIgnoreCase))
        {
            return (fullSym[..^7], ".cctor");
        }
        if (fullSym.EndsWith(".#ctor", StringComparison.OrdinalIgnoreCase))
        {
            return (fullSym[..^6], ".ctor");
        }
        if (fullSym.EndsWith(".#cctor", StringComparison.OrdinalIgnoreCase))
        {
            return (fullSym[..^7], ".cctor");
        }

        // Find last dot outside of angle brackets <...>
        int depth = 0;
        int lastDot = -1;
        for (int i = 0; i < fullSym.Length; i++)
        {
            char c = fullSym[i];
            if (c == '<') depth++;
            else if (c == '>' && depth > 0) depth--;
            else if (c == '.' && depth == 0) lastDot = i;
        }

        if (lastDot > 0)
        {
            return (fullSym[..lastDot], fullSym[(lastDot + 1)..]);
        }

        return (fullSym, null);
    }

    private static string NormalizeMemberName(string memberName)
    {
        var clean = memberName.Trim();
        var parenIdx = clean.IndexOf('(');
        if (parenIdx >= 0)
        {
            clean = clean[..parenIdx];
        }

        if (clean.EndsWith("..ctor", StringComparison.OrdinalIgnoreCase) ||
            clean.EndsWith(".#ctor", StringComparison.OrdinalIgnoreCase) ||
            clean.EndsWith(".ctor", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(clean, "#ctor", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(clean, "ctor", StringComparison.OrdinalIgnoreCase))
        {
            return ".ctor";
        }

        if (clean.EndsWith("..cctor", StringComparison.OrdinalIgnoreCase) ||
            clean.EndsWith(".#cctor", StringComparison.OrdinalIgnoreCase) ||
            clean.EndsWith(".cctor", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(clean, "#cctor", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(clean, "cctor", StringComparison.OrdinalIgnoreCase))
        {
            return ".cctor";
        }

        var backtickIdx = clean.IndexOf('`');
        if (backtickIdx >= 0)
        {
            clean = clean[..backtickIdx];
        }

        var angleIdx = clean.IndexOf('<');
        if (angleIdx >= 0)
        {
            clean = clean[..angleIdx];
        }

        if (clean.Contains('.'))
        {
            clean = clean[(clean.LastIndexOf('.') + 1)..];
        }

        return clean.Trim();
    }

    private static string? ResolveAssemblyPath(Compilation compilation, IAssemblySymbol? assemblySymbol)
    {
        if (assemblySymbol == null) return null;

        var metadataRef = compilation.GetMetadataReference(assemblySymbol) as PortableExecutableReference;
        if (metadataRef?.FilePath != null)
        {
            return metadataRef.FilePath;
        }

        return ResolveAssemblyPathByName(compilation, assemblySymbol.Name);
    }

    private static string? ResolveAssemblyPathByName(Compilation compilation, string assemblyName)
    {
        foreach (var r in compilation.References)
        {
            if (r is PortableExecutableReference peRef && peRef.FilePath != null)
            {
                var fileName = Path.GetFileNameWithoutExtension(peRef.FilePath);
                if (string.Equals(fileName, assemblyName, StringComparison.OrdinalIgnoreCase))
                {
                    return peRef.FilePath;
                }
            }
        }

        return null;
    }

    private static (string Path, bool IsRefOnly) MapToImplementationAssembly(string assemblyPath)
    {
        var normalized = assemblyPath.Replace('\\', '/');

        // Check if path is in reference assembly directory (e.g. packs/Microsoft.NETCore.App.Ref/)
        if (normalized.Contains("/packs/", StringComparison.OrdinalIgnoreCase) &&
            normalized.Contains(".Ref/", StringComparison.OrdinalIgnoreCase))
        {
            var fileName = Path.GetFileName(assemblyPath);

            var runtimeDir = Path.GetDirectoryName(typeof(object).Assembly.Location);
            if (runtimeDir != null)
            {
                var candidate = Path.Combine(runtimeDir, fileName);
                if (File.Exists(candidate))
                {
                    return (candidate, false);
                }
            }

            return (assemblyPath, true);
        }

        // Check if path is in a NuGet package ref directory (e.g. /ref/net8.0/ -> /lib/net8.0/)
        if (normalized.Contains("/ref/", StringComparison.OrdinalIgnoreCase))
        {
            var libCandidate = normalized.Replace("/ref/", "/lib/", StringComparison.OrdinalIgnoreCase);
            if (File.Exists(libCandidate))
            {
                return (libCandidate, false);
            }
            return (assemblyPath, true);
        }

        return (assemblyPath, false);
    }

    private static string? StripDocIdPrefix(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return value;
        var trimmed = value.Trim().TrimEnd('?');
        if (trimmed.Length > 2 && trimmed[1] == ':' && char.IsLetter(trimmed[0]))
        {
            return trimmed[2..].Trim().TrimEnd('?');
        }
        return trimmed;
    }

    private static string? ResolveRuntimeAssemblyForType(string runtimeDir, string cleanTypeName)
    {
        // 1. Try standard BCL / CoreLib type resolution first
        var runtimeType = Type.GetType(cleanTypeName, throwOnError: false, ignoreCase: true);
        if (runtimeType != null && !string.IsNullOrWhiteSpace(runtimeType.Assembly.Location) && File.Exists(runtimeType.Assembly.Location))
        {
            return runtimeType.Assembly.Location;
        }

        // 2. Check loaded assemblies in the current AppDomain
        foreach (var asm in AppDomain.CurrentDomain.GetAssemblies())
        {
            if (asm.IsDynamic) continue;
            try
            {
                var loadedType = asm.GetType(cleanTypeName, throwOnError: false, ignoreCase: true);
                if (loadedType != null && !string.IsNullOrWhiteSpace(loadedType.Assembly.Location) && File.Exists(loadedType.Assembly.Location))
                {
                    return loadedType.Assembly.Location;
                }
            }
            catch
            {
                // Ignore assembly inspection errors
            }
        }

        // 3. Check candidate runtime DLLs matching namespace prefixes (longest prefix first)
        var candidateDlls = new List<string>();
        var baseNameWithoutArity = cleanTypeName.Contains('`')
            ? cleanTypeName[..cleanTypeName.IndexOf('`')]
            : cleanTypeName;

        var prefix = baseNameWithoutArity;
        while (!string.IsNullOrWhiteSpace(prefix))
        {
            var candPath = Path.Combine(runtimeDir, prefix + ".dll");
            if (File.Exists(candPath) && !candidateDlls.Contains(candPath, StringComparer.OrdinalIgnoreCase))
            {
                candidateDlls.Add(candPath);
            }

            var lastDot = prefix.LastIndexOf('.');
            if (lastDot <= 0) break;
            prefix = prefix[..lastDot];
        }

        var sysRuntime = Path.Combine(runtimeDir, "System.Runtime.dll");
        if (File.Exists(sysRuntime) && !candidateDlls.Contains(sysRuntime, StringComparer.OrdinalIgnoreCase))
        {
            candidateDlls.Add(sysRuntime);
        }

        var coreLib = Path.Combine(runtimeDir, "System.Private.CoreLib.dll");
        if (File.Exists(coreLib) && !candidateDlls.Contains(coreLib, StringComparer.OrdinalIgnoreCase))
        {
            candidateDlls.Add(coreLib);
        }

        foreach (var candidateDll in candidateDlls)
        {
            if (AssemblyDefinesOrForwardsType(candidateDll, cleanTypeName))
            {
                return candidateDll;
            }
        }

        return null;
    }

    private static bool AssemblyDefinesOrForwardsType(string assemblyPath, string cleanTypeName)
    {
        CSharpDecompiler? decompiler = null;
        try
        {
            var settings = new DecompilerSettings(LanguageVersion.CSharp10_0)
            {
                ThrowOnAssemblyResolveErrors = false
            };
            decompiler = new CSharpDecompiler(assemblyPath, settings);
            foreach (var candidate in EnumerateMetadataNameVariants(cleanTypeName))
            {
                var typeDef = decompiler.TypeSystem.MainModule.Compilation.FindType(new FullTypeName(candidate)).GetDefinition();
                if (typeDef != null) return true;
            }

            var cleanDotForm = cleanTypeName.Replace('+', '.');
            return decompiler.TypeSystem.MainModule.TypeDefinitions.Any(t =>
                string.Equals(t.FullName, cleanDotForm, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(t.Name, cleanTypeName, StringComparison.OrdinalIgnoreCase));
        }
        catch
        {
            return false;
        }
        finally
        {
            (decompiler?.TypeSystem.MainModule.MetadataFile as IDisposable)?.Dispose();
        }
    }

    private static string NormalizeTypeNameForMetadata(string typeName) =>
        RoslynTypeExplorer.NormalizeTypeNameForMetadata(typeName);
}
