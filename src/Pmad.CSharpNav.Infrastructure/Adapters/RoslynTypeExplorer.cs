using System.Xml.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.FindSymbols;
using Pmad.CSharpNav.Application.Ports;
using Pmad.CSharpNav.Domain;
using Pmad.CSharpNav.Infrastructure.Workspace;
using DomainAccessibility = Pmad.CSharpNav.Domain.Accessibility;
using DomainSymbolKind = Pmad.CSharpNav.Domain.SymbolKind;

namespace Pmad.CSharpNav.Infrastructure.Adapters;

/// <summary>
/// Semantic type and member inspector, evaluating class declarations, hierarchies,
/// and variable inferred types across partial classes and compilation models.
/// </summary>
public sealed class RoslynTypeExplorer : ITypeExplorer
{
    public async Task<TypeExplorationResult?> ExploreTypeByNameAsync(
        IWorkspaceSnapshot snapshot,
        string typeName,
        ExploreOptions options,
        CancellationToken ct = default)
    {
        typeName = NormalizeInputTypeName(typeName);

        var cleanAssemblyFilter = NormalizeAssemblyFilter(options.Assembly);
        var roslynSnapshot = (RoslynWorkspaceSnapshot)snapshot;
        INamedTypeSymbol? foundType = null;

        var sourceProjects = roslynSnapshot.Solution.Projects.ToList();
        if (!string.IsNullOrWhiteSpace(options.Framework))
        {
            var filteredSource = sourceProjects.Where(p =>
                p.Name.Contains(options.Framework, StringComparison.OrdinalIgnoreCase) ||
                (p.OutputFilePath != null && p.OutputFilePath.Contains(options.Framework, StringComparison.OrdinalIgnoreCase))).ToList();
            if (filteredSource.Count > 0)
            {
                sourceProjects = filteredSource;
            }
        }

        foreach (var project in sourceProjects)
        {
            if (cleanAssemblyFilter != null &&
                !string.Equals(project.AssemblyName, cleanAssemblyFilter, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var compilation = await roslynSnapshot.GetCompilationAsync(project.Id, ct);
            if (compilation == null) continue;

            // Try exact metadata name lookup and nested dot/+ variants
            var cleanTypeName = NormalizeTypeNameForMetadata(typeName);
            foreach (var candidateName in EnumerateMetadataNameVariants(typeName, cleanTypeName))
            {
                var direct = compilation.GetTypeByMetadataName(candidateName);
                if (direct != null &&
                    (cleanAssemblyFilter == null || string.Equals(direct.ContainingAssembly?.Name, cleanAssemblyFilter, StringComparison.OrdinalIgnoreCase)))
                {
                    foundType = direct;
                    break;
                }
            }
            if (foundType != null) break;

            // Try finding by simple name in source declarations
            var lastSep = cleanTypeName.LastIndexOfAny(['.', '+']);
            var simpleMeta = lastSep >= 0 ? cleanTypeName[(lastSep + 1)..] : cleanTypeName;
            var simpleBase = simpleMeta.Contains('`', StringComparison.Ordinal)
                ? simpleMeta[..simpleMeta.IndexOf('`')]
                : simpleMeta;
            var hasQualifier = typeName.Contains('.', StringComparison.Ordinal) || typeName.Contains('+', StringComparison.Ordinal);

            var declarations = await SymbolFinder.FindSourceDeclarationsAsync(
                project,
                name => string.Equals(name, simpleBase, StringComparison.OrdinalIgnoreCase) ||
                        string.Equals(name, simpleMeta, StringComparison.OrdinalIgnoreCase) ||
                        string.Equals(name, typeName, StringComparison.OrdinalIgnoreCase),
                SymbolFilter.Type,
                cancellationToken: ct);

            var cleanDotForm = cleanTypeName.Replace('+', '.');
            var candidates = declarations.OfType<INamedTypeSymbol>();
            if (hasQualifier)
            {
                foundType = candidates.FirstOrDefault(t =>
                {
                    var metaFull = GetFullMetadataName(t);
                    var metaDot = metaFull.Replace('+', '.');
                    return string.Equals(metaFull, cleanTypeName, StringComparison.OrdinalIgnoreCase) ||
                           string.Equals(metaDot, cleanDotForm, StringComparison.OrdinalIgnoreCase) ||
                           string.Equals(t.ToDisplayString(), typeName, StringComparison.OrdinalIgnoreCase) ||
                           string.Equals(t.OriginalDefinition.ToDisplayString(), typeName, StringComparison.OrdinalIgnoreCase);
                });
            }
            else
            {
                foundType = candidates.FirstOrDefault(t =>
                    string.Equals(t.MetadataName, simpleMeta, StringComparison.OrdinalIgnoreCase))
                    ?? candidates.FirstOrDefault();
            }

            if (foundType != null) break;
        }

        // If not found in source, search external referenced assemblies across all projects
        if (foundType == null)
        {
            var projects = roslynSnapshot.Solution.Projects.ToList();
            if (!string.IsNullOrWhiteSpace(options.Framework))
            {
                var filtered = projects.Where(p =>
                    p.Name.Contains(options.Framework, StringComparison.OrdinalIgnoreCase) ||
                    (p.OutputFilePath != null && p.OutputFilePath.Contains(options.Framework, StringComparison.OrdinalIgnoreCase))).ToList();
                if (filtered.Count > 0)
                {
                    projects = filtered;
                }
            }

            foreach (var project in projects)
            {
                var compilation = await roslynSnapshot.GetCompilationAsync(project.Id, ct);
                if (compilation == null) continue;

                foundType = FindExternalType(compilation, typeName, cleanAssemblyFilter, ct);
                if (foundType != null) break;
            }
        }

        if (foundType == null) return null;

        return BuildExplorationResult(foundType, options);
    }

    public Task<TypeExplorationResult?> ExploreTypeInPackageAsync(
        ResolvedNuGetPackage package,
        string typeName,
        ExploreOptions options,
        CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();

        var normalizedInput = NormalizeInputTypeName(typeName);
        if (string.IsNullOrWhiteSpace(normalizedInput))
        {
            return Task.FromResult<TypeExplorationResult?>(null);
        }

        var cleanAssemblyFilter = NormalizeAssemblyFilter(options.Assembly);
        var context = AdHocPackageCompilationFactory.Create(package, ct);
        var cleanTypeName = NormalizeTypeNameForMetadata(normalizedInput);

        var primaryAssemblies = context.PrimaryReferences
            .Select(r => (Symbol: context.Compilation.GetAssemblyOrModuleSymbol(r.Reference) as IAssemblySymbol, Path: (string?)r.Path))
            .Where(x => x.Symbol != null && (cleanAssemblyFilter == null || string.Equals(x.Symbol.Name, cleanAssemblyFilter, StringComparison.OrdinalIgnoreCase)))
            .Select(x => (x.Symbol!, x.Path))
            .ToList();

        var depAssemblies = context.DependencyReferences
            .Select(r => (Symbol: context.Compilation.GetAssemblyOrModuleSymbol(r.Reference) as IAssemblySymbol, Path: (string?)r.Path))
            .Where(x => x.Symbol != null && (cleanAssemblyFilter == null || string.Equals(x.Symbol.Name, cleanAssemblyFilter, StringComparison.OrdinalIgnoreCase)))
            .Select(x => (x.Symbol!, x.Path))
            .ToList();

        var foundType = FindTypeInAssemblies(primaryAssemblies, normalizedInput, cleanTypeName, ct)
            ?? FindTypeInAssemblies(depAssemblies, normalizedInput, cleanTypeName, ct);

        return Task.FromResult(foundType != null ? BuildExplorationResult(foundType, options) : null);
    }

    public Task<TypeExplorationResult?> ExploreTypeInRuntimeAsync(
        string typeName,
        ExploreOptions options,
        CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();

        var normalizedInput = NormalizeInputTypeName(typeName);
        if (string.IsNullOrWhiteSpace(normalizedInput))
        {
            return Task.FromResult<TypeExplorationResult?>(null);
        }

        var cleanAssemblyFilter = NormalizeAssemblyFilter(options.Assembly);
        var compilation = AdHocPackageCompilationFactory.CreateRuntimeOnly();
        var foundType = FindExternalType(compilation, normalizedInput, cleanAssemblyFilter, ct);
        return Task.FromResult(foundType != null ? BuildExplorationResult(foundType, options) : null);
    }

    private static string? NormalizeAssemblyFilter(string? assembly)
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

    private static string NormalizeInputTypeName(string typeName)
    {
        var result = typeName.Trim().TrimEnd('?');
        if (result.Length > 2 && result[1] == ':' && char.IsLetter(result[0]))
        {
            result = result[2..].Trim().TrimEnd('?');
        }
        return result;
    }

    private static IEnumerable<string> EnumerateMetadataNameVariants(string rawTypeName, string cleanTypeName)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        if (!string.IsNullOrWhiteSpace(rawTypeName) && seen.Add(rawTypeName))
        {
            yield return rawTypeName;
        }
        if (!string.IsNullOrWhiteSpace(cleanTypeName) && seen.Add(cleanTypeName))
        {
            yield return cleanTypeName;
        }

        var plusIdx = cleanTypeName.IndexOf('+', StringComparison.Ordinal);
        var limit = plusIdx >= 0 ? plusIdx : cleanTypeName.Length;
        if (limit > 0 && cleanTypeName[..limit].Contains('.', StringComparison.Ordinal))
        {
            var chars = cleanTypeName.ToCharArray();
            for (int i = limit - 1; i >= 0; i--)
            {
                if (chars[i] == '.')
                {
                    chars[i] = '+';
                    var variant = new string(chars);
                    if (seen.Add(variant))
                    {
                        yield return variant;
                    }
                }
            }
        }
    }

    private static INamedTypeSymbol? FindTypeInAssemblies(
        IReadOnlyList<(IAssemblySymbol Assembly, string? FilePath)> assemblies,
        string typeName,
        string cleanTypeName,
        CancellationToken ct = default)
    {
        INamedTypeSymbol? nonPublicDirectFallback = null;
        foreach (var (asm, _) in assemblies)
        {
            ct.ThrowIfCancellationRequested();
            var direct = ResolveDirectOrForwarded(asm, cleanTypeName)
                ?? ResolveDirectOrForwarded(asm, typeName);
            if (direct != null)
            {
                if (direct.DeclaredAccessibility == Microsoft.CodeAnalysis.Accessibility.Public)
                {
                    return direct;
                }
                nonPublicDirectFallback ??= direct;
            }
        }

        var cleanDotForm = cleanTypeName.Replace('+', '.');
        var lastSep = cleanTypeName.LastIndexOfAny(['.', '+']);
        var simpleClean = lastSep >= 0 ? cleanTypeName[(lastSep + 1)..] : cleanTypeName;
        var simpleBase = simpleClean.Contains('`', StringComparison.Ordinal)
            ? simpleClean[..simpleClean.IndexOf('`')]
            : simpleClean;
        var hasExplicitArity = simpleClean.Contains('`', StringComparison.Ordinal);
        var hasNamespaceOrQualifier = cleanTypeName.Contains('.', StringComparison.Ordinal) ||
                                      cleanTypeName.Contains('+', StringComparison.Ordinal);

        INamedTypeSymbol? bestFallback = nonPublicDirectFallback;
        int bestScore = nonPublicDirectFallback != null ? 1000 : -1;

        foreach (var (asm, _) in assemblies)
        {
            ct.ThrowIfCancellationRequested();
            foreach (var type in EnumerateAllTypes(asm.GlobalNamespace, ct))
            {
                // Cheap pre-filter before expensive ToDisplayString / GetFullMetadataName allocations
                if (!string.Equals(type.Name, simpleBase, StringComparison.OrdinalIgnoreCase) &&
                    !string.Equals(type.MetadataName, simpleClean, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                var fullDisplay = type.ToDisplayString();
                var origDisplay = type.OriginalDefinition.ToDisplayString();
                var metadataFull = GetFullMetadataName(type);
                var metadataFullDot = metadataFull.Replace('+', '.');

                if (string.Equals(metadataFull, cleanTypeName, StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(metadataFullDot, cleanDotForm, StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(fullDisplay, typeName, StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(origDisplay, typeName, StringComparison.OrdinalIgnoreCase))
                {
                    if (type.DeclaredAccessibility == Microsoft.CodeAnalysis.Accessibility.Public)
                    {
                        return type;
                    }
                    if (1000 > bestScore)
                    {
                        bestScore = 1000;
                        bestFallback = type;
                    }
                    continue;
                }

                var accessBonus = type.DeclaredAccessibility == Microsoft.CodeAnalysis.Accessibility.Public ? 100 : 0;

                if (!hasNamespaceOrQualifier)
                {
                    if (string.Equals(type.MetadataName, simpleClean, StringComparison.OrdinalIgnoreCase))
                    {
                        var score = 50 + accessBonus;
                        if (score > bestScore)
                        {
                            bestScore = score;
                            bestFallback = type;
                        }
                    }
                    else if (!hasExplicitArity &&
                             string.Equals(type.Name, simpleBase, StringComparison.OrdinalIgnoreCase))
                    {
                        var score = 20 + accessBonus;
                        if (score > bestScore)
                        {
                            bestScore = score;
                            bestFallback = type;
                        }
                    }
                }
                else
                {
                    // Support Outer.Nested or Outer+Nested lookup without full namespace
                    if (metadataFull.EndsWith("." + cleanTypeName, StringComparison.OrdinalIgnoreCase) ||
                        metadataFull.EndsWith("+" + cleanTypeName, StringComparison.OrdinalIgnoreCase) ||
                        metadataFullDot.EndsWith("." + cleanDotForm, StringComparison.OrdinalIgnoreCase) ||
                        origDisplay.EndsWith("." + typeName, StringComparison.OrdinalIgnoreCase))
                    {
                        var score = 30 + accessBonus;
                        if (score > bestScore)
                        {
                            bestScore = score;
                            bestFallback = type;
                        }
                    }
                }
            }
        }

        if (bestFallback != null)
        {
            return bestFallback;
        }

        return FindForwardedTypeFallback(assemblies, cleanTypeName, cleanDotForm, simpleClean, simpleBase, hasExplicitArity, hasNamespaceOrQualifier, ct);
    }

    private static INamedTypeSymbol? FindForwardedTypeFallback(
        IReadOnlyList<(IAssemblySymbol Assembly, string? FilePath)> assemblies,
        string cleanTypeName,
        string cleanDotForm,
        string simpleClean,
        string simpleBase,
        bool hasExplicitArity,
        bool hasNamespaceOrQualifier,
        CancellationToken ct)
    {
        INamedTypeSymbol? best = null;
        int bestScore = -1;

        foreach (var (asm, filePath) in assemblies)
        {
            ct.ThrowIfCancellationRequested();
            if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath))
            {
                continue;
            }

            try
            {
                using var stream = File.OpenRead(filePath);
                using var peReader = new System.Reflection.PortableExecutable.PEReader(stream);
                if (!peReader.HasMetadata)
                {
                    continue;
                }

                var reader = System.Reflection.Metadata.PEReaderExtensions.GetMetadataReader(peReader);
                foreach (var handle in reader.ExportedTypes)
                {
                    var exported = reader.GetExportedType(handle);
                    var name = reader.GetString(exported.Name);
                    var nameBase = name.Contains('`', StringComparison.Ordinal) ? name[..name.IndexOf('`')] : name;
                    if (!string.Equals(nameBase, simpleBase, StringComparison.OrdinalIgnoreCase) &&
                        !string.Equals(name, simpleClean, StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    var fullMeta = BuildExportedFullMetadataName(reader, exported);
                    var fullDot = fullMeta.Replace('+', '.');

                    int score = -1;
                    if (string.Equals(fullMeta, cleanTypeName, StringComparison.OrdinalIgnoreCase) ||
                        string.Equals(fullDot, cleanDotForm, StringComparison.OrdinalIgnoreCase))
                    {
                        score = 1000;
                    }
                    else if (!hasNamespaceOrQualifier)
                    {
                        if (string.Equals(name, simpleClean, StringComparison.OrdinalIgnoreCase))
                        {
                            score = 50;
                        }
                        else if (!hasExplicitArity && string.Equals(nameBase, simpleBase, StringComparison.OrdinalIgnoreCase))
                        {
                            score = 20;
                        }
                    }
                    else if (fullMeta.EndsWith("." + cleanTypeName, StringComparison.OrdinalIgnoreCase) ||
                             fullMeta.EndsWith("+" + cleanTypeName, StringComparison.OrdinalIgnoreCase) ||
                             fullDot.EndsWith("." + cleanDotForm, StringComparison.OrdinalIgnoreCase))
                    {
                        score = 30;
                    }

                    if (score < 0 || score + 100 <= bestScore)
                    {
                        continue;
                    }

                    var resolved = asm.ResolveForwardedType(fullMeta);
                    if (resolved == null || resolved.TypeKind == TypeKind.Error)
                    {
                        continue;
                    }

                    var accessBonus = resolved.DeclaredAccessibility == Microsoft.CodeAnalysis.Accessibility.Public ? 100 : 0;
                    var totalScore = score + accessBonus;
                    if (score == 1000 && accessBonus > 0)
                    {
                        return resolved;
                    }

                    if (totalScore > bestScore)
                    {
                        bestScore = totalScore;
                        best = resolved;
                    }
                }
            }
            catch
            {
                // Ignore malformed PE/metadata during exported type fallback
            }
        }

        return best;
    }

    private static string BuildExportedFullMetadataName(
        System.Reflection.Metadata.MetadataReader reader,
        System.Reflection.Metadata.ExportedType exported)
    {
        var parts = new Stack<string>();
        var current = exported;
        while (true)
        {
            parts.Push(reader.GetString(current.Name));
            if (current.Implementation.IsNil ||
                current.Implementation.Kind != System.Reflection.Metadata.HandleKind.ExportedType)
            {
                var ns = reader.GetString(current.Namespace);
                return string.IsNullOrEmpty(ns)
                    ? string.Join("+", parts)
                    : $"{ns}.{string.Join("+", parts)}";
            }

            current = reader.GetExportedType((System.Reflection.Metadata.ExportedTypeHandle)current.Implementation);
        }
    }

    private static INamedTypeSymbol? ResolveDirectOrForwarded(IAssemblySymbol asm, string metadataName)
    {
        if (string.IsNullOrWhiteSpace(metadataName))
        {
            return null;
        }

        var direct = asm.GetTypeByMetadataName(metadataName);
        if (direct is { TypeKind: not TypeKind.Error })
        {
            return direct;
        }
        var directForwarded = asm.ResolveForwardedType(metadataName);
        if (directForwarded is { TypeKind: not TypeKind.Error })
        {
            return directForwarded;
        }

        var plusIdx = metadataName.IndexOf('+', StringComparison.Ordinal);
        var limit = plusIdx >= 0 ? plusIdx : metadataName.Length;
        if (limit > 0 && metadataName[..limit].Contains('.', StringComparison.Ordinal))
        {
            var chars = metadataName.ToCharArray();
            for (int i = limit - 1; i >= 0; i--)
            {
                if (chars[i] == '.')
                {
                    chars[i] = '+';
                    var variant = new string(chars);
                    var found = asm.GetTypeByMetadataName(variant);
                    if (found is { TypeKind: not TypeKind.Error })
                    {
                        return found;
                    }
                    var foundForwarded = asm.ResolveForwardedType(variant);
                    if (foundForwarded is { TypeKind: not TypeKind.Error })
                    {
                        return foundForwarded;
                    }
                }
            }
        }

        return null;
    }

    private static IEnumerable<INamedTypeSymbol> EnumerateAllTypes(INamespaceSymbol rootNamespace, CancellationToken ct = default)
    {
        var nsStack = new Stack<INamespaceSymbol>();
        nsStack.Push(rootNamespace);

        while (nsStack.Count > 0)
        {
            ct.ThrowIfCancellationRequested();
            var ns = nsStack.Pop();
            foreach (var childNs in ns.GetNamespaceMembers())
            {
                nsStack.Push(childNs);
            }

            var typeStack = new Stack<INamedTypeSymbol>();
            foreach (var type in ns.GetTypeMembers())
            {
                typeStack.Push(type);
            }

            while (typeStack.Count > 0)
            {
                var current = typeStack.Pop();
                yield return current;

                foreach (var nested in current.GetTypeMembers())
                {
                    typeStack.Push(nested);
                }
            }
        }
    }

    internal static string GetFullMetadataName(INamedTypeSymbol type)
    {
        var parts = new Stack<string>();
        INamedTypeSymbol? cur = type;
        while (cur != null)
        {
            parts.Push(cur.MetadataName);
            if (cur.ContainingType == null)
            {
                if (cur.ContainingNamespace is { IsGlobalNamespace: false } ns)
                {
                    return $"{ns.ToDisplayString()}.{string.Join("+", parts)}";
                }
                return string.Join("+", parts);
            }
            cur = cur.ContainingType;
        }
        return type.MetadataName;
    }

    public async Task<TypeExplorationResult?> ExploreTypeAtLocationAsync(
        IWorkspaceSnapshot snapshot,
        string file,
        int line,
        int column,
        ExploreOptions options,
        CancellationToken ct = default)
    {
        var roslynSnapshot = (RoslynWorkspaceSnapshot)snapshot;
        var docId = roslynSnapshot.FindDocumentId(file);
        if (docId == null)
        {
            return await ExploreTypeInMappedFileAsync(roslynSnapshot, file, line, column, options, ct);
        }

        var document = roslynSnapshot.Solution.GetDocument(docId);
        if (document == null) return null;

        var sourceText = await document.GetTextAsync(ct);
        if (line < 1 || line > sourceText.Lines.Count) return null;

        var textLine = sourceText.Lines[line - 1];
        var position = textLine.Start + Math.Clamp(column - 1, 0, textLine.Span.Length);

        var semanticModel = await document.GetSemanticModelAsync(ct);
        if (semanticModel == null) return null;

        var root = await document.GetSyntaxRootAsync(ct);
        if (root == null) return null;

        var token = root.FindToken(position);
        var node = token.Parent;
        if (node == null) return null;

        var typeSymbol = ResolveTypeSymbolFromNode(semanticModel, node, ct);

        if (typeSymbol == null)
        {
            var parent = node.Parent;
            while (parent != null && typeSymbol == null)
            {
                typeSymbol = ResolveTypeSymbolFromNode(semanticModel, parent, ct);
                parent = parent.Parent;
            }
        }

        if (typeSymbol == null)
        {
            // Fallback when column=1 or line=1 points to whitespace/comments/usings: find declaration on that line or in file
            var lineDecl = root.DescendantNodes()
                .FirstOrDefault(n =>
                {
                    var span = n.GetLocation().GetLineSpan();
                    return span.StartLinePosition.Line <= line - 1 &&
                           span.EndLinePosition.Line >= line - 1 &&
                           semanticModel.GetDeclaredSymbol(n, ct) is ITypeSymbol;
                })
                ?? root.DescendantNodes().FirstOrDefault(n => semanticModel.GetDeclaredSymbol(n, ct) is ITypeSymbol);

            if (lineDecl != null)
            {
                typeSymbol = semanticModel.GetDeclaredSymbol(lineDecl, ct) as ITypeSymbol;
            }
        }

        if (typeSymbol is IArrayTypeSymbol arrayType)
        {
            typeSymbol = arrayType.ElementType;
        }

        if (typeSymbol is not INamedTypeSymbol namedType)
        {
            return null;
        }

        return BuildExplorationResult(namedType, options);
    }

    private static ITypeSymbol? ResolveTypeSymbolFromNode(SemanticModel semanticModel, SyntaxNode node, CancellationToken ct)
    {
        var typeInfo = semanticModel.GetTypeInfo(node, ct);
        if (typeInfo.Type != null)
        {
            return typeInfo.Type;
        }

        var sym = semanticModel.GetSymbolInfo(node, ct).Symbol;
        var symType = UnwrapSymbolType(sym);
        if (symType != null)
        {
            return symType;
        }

        var declared = semanticModel.GetDeclaredSymbol(node, ct);
        return UnwrapSymbolType(declared);
    }

    private static ITypeSymbol? UnwrapSymbolType(ISymbol? symbol) =>
        symbol switch
        {
            null => null,
            ITypeSymbol t => t,
            ILocalSymbol l => l.Type,
            IParameterSymbol p => p.Type,
            IFieldSymbol f => f.Type,
            IPropertySymbol prop => prop.Type,
            IEventSymbol evt => evt.Type,
            _ => symbol.ContainingType
        };

    private static async Task<TypeExplorationResult?> ExploreTypeInMappedFileAsync(
        RoslynWorkspaceSnapshot roslynSnapshot,
        string file,
        int line,
        int column,
        ExploreOptions options,
        CancellationToken ct)
    {
        var fullPath = Path.GetFullPath(file);
        var normalizedPath = RoslynWorkspaceSnapshot.NormalizePath(fullPath);
        var targetLine = Math.Max(0, line - 1);
        var targetCol = Math.Max(0, column - 1);

        foreach (var project in roslynSnapshot.Solution.Projects)
        {
            var compilation = await roslynSnapshot.GetCompilationAsync(project.Id, ct);
            if (compilation == null) continue;

            foreach (var tree in compilation.SyntaxTrees)
            {
                if (!await RoslynWorkspaceSnapshot.SyntaxTreeMapsToFileAsync(tree, normalizedPath, ct))
                {
                    continue;
                }

                var root = await tree.GetRootAsync(ct);
                var semanticModel = compilation.GetSemanticModel(tree);

                SyntaxToken? bestToken = null;
                SyntaxToken? fallbackToken = null;

                foreach (var token in root.DescendantTokens())
                {
                    if (string.IsNullOrWhiteSpace(token.Text)) continue;
                    var mapped = token.GetLocation().GetMappedLineSpan();
                    if (!mapped.HasMappedPath || !RoslynWorkspaceSnapshot.PathMatches(mapped.Path, normalizedPath))
                    {
                        continue;
                    }

                    if (mapped.StartLinePosition.Line <= targetLine && mapped.EndLinePosition.Line >= targetLine)
                    {
                        fallbackToken ??= token;
                        var onStartLine = mapped.StartLinePosition.Line == targetLine;
                        var onEndLine = mapped.EndLinePosition.Line == targetLine;

                        if ((!onStartLine || mapped.StartLinePosition.Character <= targetCol) &&
                            (!onEndLine || mapped.EndLinePosition.Character >= targetCol))
                        {
                            bestToken = token;
                            break;
                        }
                    }
                }

                bestToken ??= fallbackToken;
                ITypeSymbol? typeSymbol = null;

                if (bestToken?.Parent != null)
                {
                    var node = bestToken.Value.Parent;
                    typeSymbol = ResolveTypeSymbolFromNode(semanticModel, node, ct);
                    var parent = node.Parent;
                    while (parent != null && typeSymbol == null)
                    {
                        typeSymbol = ResolveTypeSymbolFromNode(semanticModel, parent, ct);
                        parent = parent.Parent;
                    }
                }

                if (typeSymbol == null)
                {
                    var firstTypeNode = root.DescendantNodes()
                        .FirstOrDefault(n => semanticModel.GetDeclaredSymbol(n, ct) is ITypeSymbol);
                    if (firstTypeNode != null)
                    {
                        typeSymbol = semanticModel.GetDeclaredSymbol(firstTypeNode, ct) as ITypeSymbol;
                    }
                }

                if (typeSymbol is IArrayTypeSymbol arrayType)
                {
                    typeSymbol = arrayType.ElementType;
                }

                if (typeSymbol is INamedTypeSymbol namedType)
                {
                    return BuildExplorationResult(namedType, options);
                }
            }
        }

        return null;
    }

    private static TypeExplorationResult BuildExplorationResult(INamedTypeSymbol type, ExploreOptions options)
    {
        if (type.OriginalDefinition.SpecialType == SpecialType.System_Nullable_T &&
            type.TypeArguments.Length == 1 &&
            type.TypeArguments[0] is INamedTypeSymbol underlyingValueType)
        {
            type = underlyingValueType;
        }
        else if (type.NullableAnnotation == NullableAnnotation.Annotated)
        {
            type = (INamedTypeSymbol)type.WithNullableAnnotation(NullableAnnotation.NotAnnotated);
        }

        var members = new List<TypeMemberInfo>();

        var allMembers = options.NoInherited
            ? type.GetMembers().ToList()
            : GetAllMembersRecursive(type);

        foreach (var member in allMembers)
        {
            if (member is INamedTypeSymbol || IsPropertyOrEventAccessor(member))
            {
                continue;
            }

            if (member.IsImplicitlyDeclared && member is not IMethodSymbol { MethodKind: MethodKind.Constructor })
            {
                continue;
            }

            var accessibility = MapAccessibility(member.DeclaredAccessibility);
            if (options.Access == "public" && accessibility != DomainAccessibility.Public)
            {
                continue;
            }
            if (options.Access == "internal" && accessibility is not (DomainAccessibility.Public or DomainAccessibility.Internal))
            {
                continue;
            }

            var kind = MapSymbolKind(member);
            var modifiers = GetModifiers(member);
            var signature = member.ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat);
            var summary = ExtractDocumentation(member);

            string? accessors = null;
            if (member is IPropertySymbol prop)
            {
                var parts = new List<string>();
                if (prop.GetMethod != null)
                {
                    var getAcc = prop.GetMethod.DeclaredAccessibility != prop.DeclaredAccessibility
                        ? $"{prop.GetMethod.DeclaredAccessibility.ToString().ToLowerInvariant()} get;"
                        : "get;";
                    parts.Add(getAcc);
                }
                if (prop.SetMethod != null)
                {
                    var setWord = prop.SetMethod.IsInitOnly ? "init;" : "set;";
                    var setAcc = prop.SetMethod.DeclaredAccessibility != prop.DeclaredAccessibility
                        ? $"{prop.SetMethod.DeclaredAccessibility.ToString().ToLowerInvariant()} {setWord}"
                        : setWord;
                    parts.Add(setAcc);
                }
                if (parts.Count > 0)
                {
                    accessors = string.Join(" ", parts);
                }
            }

            string? returnType = member switch
            {
                IMethodSymbol m => m.ReturnType.ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat),
                IPropertySymbol p => p.Type.ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat),
                IFieldSymbol f => f.Type.ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat),
                _ => null
            };

            members.Add(new TypeMemberInfo(
                Name: member.Name,
                Kind: kind,
                Signature: signature,
                Accessibility: accessibility,
                Modifiers: modifiers,
                ReturnType: returnType,
                Summary: summary,
                Accessors: accessors));
        }

        var baseType = type.BaseType?.ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat);
        var interfaces = type.AllInterfaces
            .Select(i => i.ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat))
            .ToList();

        var typeModifiers = GetTypeModifiers(type);
        var typeSummary = ExtractDocumentation(type);

        return new TypeExplorationResult(
            Name: type.Name,
            FullName: type.ToDisplayString(),
            Kind: MapSymbolKind(type),
            Accessibility: MapAccessibility(type.DeclaredAccessibility),
            Modifiers: typeModifiers,
            BaseType: baseType,
            Interfaces: interfaces,
            Summary: typeSummary,
            Members: members);
    }

    private static INamedTypeSymbol? FindExternalType(Compilation compilation, string typeName, string? assemblyFilter = null, CancellationToken ct = default)
    {
        var cleanTypeName = NormalizeTypeNameForMetadata(typeName);
        var assemblies = new List<(IAssemblySymbol Assembly, string? FilePath)>();

        foreach (var reference in compilation.References)
        {
            ct.ThrowIfCancellationRequested();
            if (compilation.GetAssemblyOrModuleSymbol(reference) is not IAssemblySymbol asm) continue;

            if (assemblyFilter != null &&
                !string.Equals(asm.Name, assemblyFilter, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            assemblies.Add((asm, (reference as PortableExecutableReference)?.FilePath));
        }

        return FindTypeInAssemblies(assemblies, typeName, cleanTypeName, ct);
    }

    public static string NormalizeTypeNameForMetadata(string typeName)
    {
        if (string.IsNullOrWhiteSpace(typeName) || !typeName.Contains('<', StringComparison.Ordinal))
        {
            return typeName;
        }

        var sb = new System.Text.StringBuilder(typeName.Length);
        var depth = 0;
        var genericArgCount = 0;
        var sawGenericSegment = false;

        for (int i = 0; i < typeName.Length; i++)
        {
            char c = typeName[i];
            if (c == '<')
            {
                if (depth == 0)
                {
                    genericArgCount = 1;
                }
                depth++;
            }
            else if (c == '>')
            {
                if (depth > 0)
                {
                    depth--;
                    if (depth == 0)
                    {
                        sb.Append('`');
                        sb.Append(genericArgCount);
                        sawGenericSegment = true;
                    }
                }
            }
            else if (depth == 0)
            {
                if (c == '.' && sawGenericSegment)
                {
                    sb.Append('+');
                }
                else
                {
                    sb.Append(c);
                }
            }
            else if (c == ',' && depth == 1)
            {
                genericArgCount++;
            }
        }

        return sb.ToString();
    }

    private static readonly char[] SummarySplitChars = ['\r', '\n', '\t', ' '];

    private static readonly SymbolDisplayFormat s_memberDedupeFormat = new(
        typeQualificationStyle: SymbolDisplayTypeQualificationStyle.NameAndContainingTypesAndNamespaces,
        genericsOptions: SymbolDisplayGenericsOptions.IncludeTypeParameters,
        memberOptions: SymbolDisplayMemberOptions.IncludeParameters | SymbolDisplayMemberOptions.IncludeExplicitInterface,
        parameterOptions: SymbolDisplayParameterOptions.IncludeType | SymbolDisplayParameterOptions.IncludeParamsRefOut,
        miscellaneousOptions: SymbolDisplayMiscellaneousOptions.UseSpecialTypes);

    internal static bool IsPropertyOrEventAccessor(ISymbol symbol) =>
        symbol is IMethodSymbol
        {
            AssociatedSymbol: IPropertySymbol or IEventSymbol
        } or IMethodSymbol
        {
            MethodKind: MethodKind.PropertyGet
                or MethodKind.PropertySet
                or MethodKind.EventAdd
                or MethodKind.EventRemove
                or MethodKind.EventRaise
        };

    private static List<ISymbol> GetAllMembersRecursive(INamedTypeSymbol type)
    {
        var memberList = new List<ISymbol>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var overridden = new HashSet<ISymbol>(SymbolEqualityComparer.Default);

        void CollectFromType(INamedTypeSymbol current, bool includeConstructors)
        {
            foreach (var m in current.GetMembers())
            {
                if (m is INamedTypeSymbol || IsPropertyOrEventAccessor(m))
                {
                    continue;
                }

                if (m is IMethodSymbol { MethodKind: MethodKind.Constructor or MethodKind.StaticConstructor } &&
                    !includeConstructors)
                {
                    continue;
                }

                if (overridden.Contains(m) || overridden.Contains(m.OriginalDefinition))
                {
                    continue;
                }

                RecordOverriddenChain(m, overridden);

                var sig = m.ToDisplayString(s_memberDedupeFormat);
                if (seen.Add(sig))
                {
                    memberList.Add(m);
                }
            }
        }

        if (type.TypeKind == TypeKind.Interface)
        {
            CollectFromType(type, includeConstructors: false);
            foreach (var iface in type.AllInterfaces)
            {
                CollectFromType(iface, includeConstructors: false);
            }
        }
        else
        {
            INamedTypeSymbol? current = type;
            while (current != null)
            {
                var isTargetType = SymbolEqualityComparer.Default.Equals(current, type);
                CollectFromType(current, includeConstructors: isTargetType);
                current = current.BaseType;
            }
        }

        return memberList;
    }

    private static void RecordOverriddenChain(ISymbol member, HashSet<ISymbol> overridden)
    {
        switch (member)
        {
            case IMethodSymbol method:
                for (var ov = method.OverriddenMethod; ov != null; ov = ov.OverriddenMethod)
                {
                    overridden.Add(ov);
                    overridden.Add(ov.OriginalDefinition);
                }
                break;
            case IPropertySymbol prop:
                for (var ov = prop.OverriddenProperty; ov != null; ov = ov.OverriddenProperty)
                {
                    overridden.Add(ov);
                    overridden.Add(ov.OriginalDefinition);
                }
                break;
            case IEventSymbol evt:
                for (var ov = evt.OverriddenEvent; ov != null; ov = ov.OverriddenEvent)
                {
                    overridden.Add(ov);
                    overridden.Add(ov.OriginalDefinition);
                }
                break;
        }
    }

    private static List<string> GetModifiers(ISymbol member)
    {
        var list = new List<string>();
        if (member.IsStatic) list.Add("static");
        if (member.IsAbstract) list.Add("abstract");
        if (member.IsVirtual) list.Add("virtual");
        if (member.IsOverride) list.Add("override");
        if (member is IMethodSymbol { IsAsync: true }) list.Add("async");
        if (member is IFieldSymbol { IsReadOnly: true } or IPropertySymbol { IsReadOnly: true }) list.Add("readonly");
        return list;
    }

    private static List<string> GetTypeModifiers(INamedTypeSymbol type)
    {
        var list = new List<string>();
        if (type.IsStatic) list.Add("static");
        if (type.IsSealed) list.Add("sealed");
        if (type.IsAbstract && !type.IsStatic) list.Add("abstract");
        if (type.IsRecord) list.Add("record");
        return list;
    }

    private static DomainAccessibility MapAccessibility(Microsoft.CodeAnalysis.Accessibility acc) =>
        acc switch
        {
            Microsoft.CodeAnalysis.Accessibility.Public => DomainAccessibility.Public,
            Microsoft.CodeAnalysis.Accessibility.Internal => DomainAccessibility.Internal,
            Microsoft.CodeAnalysis.Accessibility.Protected => DomainAccessibility.Protected,
            Microsoft.CodeAnalysis.Accessibility.Private => DomainAccessibility.Private,
            Microsoft.CodeAnalysis.Accessibility.ProtectedOrInternal => DomainAccessibility.ProtectedInternal,
            Microsoft.CodeAnalysis.Accessibility.ProtectedAndInternal => DomainAccessibility.PrivateProtected,
            _ => DomainAccessibility.Private
        };

    private static DomainSymbolKind MapSymbolKind(ISymbol symbol) =>
        symbol switch
        {
            INamedTypeSymbol t when t.TypeKind == TypeKind.Class && t.IsRecord => DomainSymbolKind.Record,
            INamedTypeSymbol t when t.TypeKind == TypeKind.Class => DomainSymbolKind.Class,
            INamedTypeSymbol t when t.TypeKind == TypeKind.Interface => DomainSymbolKind.Interface,
            INamedTypeSymbol t when t.TypeKind == TypeKind.Struct => DomainSymbolKind.Struct,
            INamedTypeSymbol t when t.TypeKind == TypeKind.Enum => DomainSymbolKind.Enum,
            INamedTypeSymbol t when t.TypeKind == TypeKind.Delegate => DomainSymbolKind.Delegate,
            IMethodSymbol m when m.MethodKind == MethodKind.Constructor => DomainSymbolKind.Constructor,
            IMethodSymbol => DomainSymbolKind.Method,
            IPropertySymbol => DomainSymbolKind.Property,
            IFieldSymbol => DomainSymbolKind.Field,
            IEventSymbol => DomainSymbolKind.Event,
            _ => DomainSymbolKind.Class
        };

    public static string? ExtractDocumentation(ISymbol symbol)
    {
        var xml = symbol.GetDocumentationCommentXml();
        if (!string.IsNullOrWhiteSpace(xml))
        {
            var summary = ExtractXmlSummary(xml);
            if (!string.IsNullOrWhiteSpace(summary)) return summary;
        }

        foreach (var syntaxRef in symbol.DeclaringSyntaxReferences)
        {
            var node = syntaxRef.GetSyntax();
            var leadingTrivia = node.GetLeadingTrivia();
            var docTrivia = leadingTrivia.FirstOrDefault(t =>
                t.IsKind(Microsoft.CodeAnalysis.CSharp.SyntaxKind.SingleLineDocumentationCommentTrivia) ||
                t.IsKind(Microsoft.CodeAnalysis.CSharp.SyntaxKind.MultiLineDocumentationCommentTrivia));

            if (docTrivia != default)
            {
                var text = docTrivia.ToFullString();
                var cleaned = string.Join("\n", text.Split('\n')
                    .Select(line => line.TrimStart().TrimStart('/').Trim()));
                var summary = ExtractXmlSummary(cleaned);
                if (!string.IsNullOrWhiteSpace(summary)) return summary;
            }
        }

        return null;
    }

    public static string? ExtractFullDocumentation(ISymbol symbol)
    {
        var xml = symbol.GetDocumentationCommentXml();
        if (!string.IsNullOrWhiteSpace(xml))
        {
            var fullText = ExtractXmlFullText(xml);
            if (!string.IsNullOrWhiteSpace(fullText)) return fullText;
        }

        foreach (var syntaxRef in symbol.DeclaringSyntaxReferences)
        {
            var node = syntaxRef.GetSyntax();
            var leadingTrivia = node.GetLeadingTrivia();
            var docTrivia = leadingTrivia.FirstOrDefault(t =>
                t.IsKind(Microsoft.CodeAnalysis.CSharp.SyntaxKind.SingleLineDocumentationCommentTrivia) ||
                t.IsKind(Microsoft.CodeAnalysis.CSharp.SyntaxKind.MultiLineDocumentationCommentTrivia));

            if (docTrivia != default)
            {
                var text = docTrivia.ToFullString();
                var cleaned = string.Join("\n", text.Split('\n')
                    .Select(line => line.TrimStart().TrimStart('/').Trim()));
                var fullText = ExtractXmlFullText(cleaned);
                if (!string.IsNullOrWhiteSpace(fullText)) return fullText;
            }
        }

        return null;
    }

    public static string? ExtractXmlSummary(string? xmlDoc)
    {
        if (string.IsNullOrWhiteSpace(xmlDoc)) return null;

        try
        {
            var element = XElement.Parse($"<root>{xmlDoc}</root>");
            var target = element.DescendantsAndSelf("member").FirstOrDefault() ?? element;
            var summary = target.Element("summary")?.Value;
            if (summary != null)
            {
                return string.Join(" ", summary.Split(SummarySplitChars, StringSplitOptions.RemoveEmptyEntries)).Trim();
            }
        }
        catch
        {
            // Invalid or unparseable XML comments are ignored
        }

        return null;
    }

    public static string? ExtractXmlFullText(string? xmlDoc)
    {
        if (string.IsNullOrWhiteSpace(xmlDoc)) return null;

        try
        {
            var element = XElement.Parse($"<root>{xmlDoc}</root>");
            var target = element.DescendantsAndSelf("member").FirstOrDefault() ?? element;
            var parts = new List<string>();

            var summary = target.Element("summary")?.Value;
            if (!string.IsNullOrWhiteSpace(summary))
            {
                parts.Add(string.Join(" ", summary.Split(SummarySplitChars, StringSplitOptions.RemoveEmptyEntries)).Trim());
            }

            foreach (var param in target.Elements("param"))
            {
                var val = param.Value;
                if (!string.IsNullOrWhiteSpace(val))
                {
                    parts.Add(string.Join(" ", val.Split(SummarySplitChars, StringSplitOptions.RemoveEmptyEntries)).Trim());
                }
            }

            var returns = target.Element("returns")?.Value;
            if (!string.IsNullOrWhiteSpace(returns))
            {
                parts.Add(string.Join(" ", returns.Split(SummarySplitChars, StringSplitOptions.RemoveEmptyEntries)).Trim());
            }

            var remarks = target.Element("remarks")?.Value;
            if (!string.IsNullOrWhiteSpace(remarks))
            {
                parts.Add(string.Join(" ", remarks.Split(SummarySplitChars, StringSplitOptions.RemoveEmptyEntries)).Trim());
            }

            return parts.Count > 0 ? string.Join(" ", parts) : null;
        }
        catch
        {
            return null;
        }
    }
}
