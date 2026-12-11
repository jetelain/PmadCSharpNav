using System.Collections.Concurrent;
using System.Collections.Immutable;
using System.Reflection.PortableExecutable;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using NuGet.Versioning;
using Pmad.CSharpNav.Application.Ports;
using Pmad.CSharpNav.Infrastructure.Workspace;

namespace Pmad.CSharpNav.Infrastructure.Adapters;

internal sealed record PackageCompilationContext(
    CSharpCompilation Compilation,
    IReadOnlyList<(string Path, MetadataReference Reference)> PrimaryReferences,
    IReadOnlyList<(string Path, MetadataReference Reference)> DependencyReferences);

/// <summary>
/// Builds lightweight in-memory Roslyn compilations for arbitrary NuGet package assemblies
/// without holding open OS file handles on the package cache.
/// </summary>
internal static partial class AdHocPackageCompilationFactory
{
    private const int MaxCachedFrameworks = 32;

    private static readonly StringComparer s_pathComparer = OperatingSystem.IsWindows()
        ? StringComparer.OrdinalIgnoreCase
        : StringComparer.Ordinal;

    private static readonly Lazy<List<MetadataReference>> s_runtimeReferences = new(LoadRuntimeReferences);
    private static readonly ConcurrentDictionary<string, Lazy<List<MetadataReference>>> s_frameworkReferencesCache = new(StringComparer.OrdinalIgnoreCase);

    private static readonly Lazy<CSharpCompilation> s_runtimeCompilation = new(() =>
        CSharpCompilation.Create(
            assemblyName: "RuntimeInspection",
            references: s_runtimeReferences.Value,
            options: new CSharpCompilationOptions(
                OutputKind.DynamicallyLinkedLibrary,
                metadataImportOptions: MetadataImportOptions.All)));

    public static CSharpCompilation CreateRuntimeOnly() => s_runtimeCompilation.Value;

    public static PackageCompilationContext Create(ResolvedNuGetPackage package, CancellationToken ct = default)
    {
        var runtimeRefs = s_runtimeReferences.Value;
        var primaryRefs = new List<(string Path, MetadataReference Reference)>();
        var depRefs = new List<(string Path, MetadataReference Reference)>();
        var seenPaths = new HashSet<string>(s_pathComparer);
        var packageAssemblyNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var dllPath in package.AssemblyPaths)
        {
            ct.ThrowIfCancellationRequested();
            if (seenPaths.Add(dllPath) && TryLoadInMemoryReference(dllPath) is { } peRef)
            {
                primaryRefs.Add((dllPath, peRef));
                packageAssemblyNames.Add(Path.GetFileNameWithoutExtension(dllPath));
            }
        }

        if (package.DependencyAssemblyPaths != null)
        {
            foreach (var dllPath in package.DependencyAssemblyPaths)
            {
                ct.ThrowIfCancellationRequested();
                var asmName = Path.GetFileNameWithoutExtension(dllPath);
                if (packageAssemblyNames.Contains(asmName))
                {
                    continue;
                }

                if (seenPaths.Add(dllPath) && TryLoadInMemoryReference(dllPath) is { } peRef)
                {
                    depRefs.Add((dllPath, peRef));
                    packageAssemblyNames.Add(asmName);
                }
            }
        }

        var extraFrameworkRefs = LoadFrameworkReferences(package.FrameworkReferences);
        var allRefs = new List<MetadataReference>(primaryRefs.Count + depRefs.Count + extraFrameworkRefs.Count + runtimeRefs.Count);
        foreach (var (_, reference) in primaryRefs) allRefs.Add(reference);
        foreach (var (_, reference) in depRefs) allRefs.Add(reference);

        foreach (var fwRef in extraFrameworkRefs)
        {
            if (fwRef is PortableExecutableReference pe &&
                !string.IsNullOrWhiteSpace(pe.FilePath) &&
                !packageAssemblyNames.Add(Path.GetFileNameWithoutExtension(pe.FilePath)))
            {
                continue;
            }
            allRefs.Add(fwRef);
        }

        foreach (var runtimeRef in runtimeRefs)
        {
            if (runtimeRef is PortableExecutableReference pe &&
                !string.IsNullOrWhiteSpace(pe.FilePath) &&
                packageAssemblyNames.Contains(Path.GetFileNameWithoutExtension(pe.FilePath)))
            {
                continue;
            }
            allRefs.Add(runtimeRef);
        }

        var compilation = CSharpCompilation.Create(
            assemblyName: "PackageInspection",
            references: allRefs,
            options: new CSharpCompilationOptions(
                OutputKind.DynamicallyLinkedLibrary,
                metadataImportOptions: MetadataImportOptions.All));

        return new PackageCompilationContext(compilation, primaryRefs, depRefs);
    }

    internal static bool IsValidSharedFrameworkName(string? name)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            return false;
        }

        var trimmed = name.Trim();
        if (trimmed.Contains("..", StringComparison.Ordinal) ||
            trimmed.Contains('/') ||
            trimmed.Contains('\\') ||
            trimmed.Contains(':') ||
            trimmed.StartsWith('.') ||
            trimmed.EndsWith('.'))
        {
            return false;
        }

        return SharedFrameworkNameRegex().IsMatch(trimmed);
    }

    private static List<MetadataReference> LoadFrameworkReferences(IReadOnlyList<string>? frameworkReferences)
    {
        if (frameworkReferences == null || frameworkReferences.Count == 0)
        {
            return [];
        }

        var result = new List<MetadataReference>();
        foreach (var fwName in frameworkReferences)
        {
            var trimmedName = fwName?.Trim();
            if (!IsValidSharedFrameworkName(trimmedName) ||
                string.Equals(trimmedName, "Microsoft.NETCore.App", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (s_frameworkReferencesCache.Count >= MaxCachedFrameworks)
            {
                s_frameworkReferencesCache.Clear();
            }

            var lazyRefs = s_frameworkReferencesCache.GetOrAdd(
                trimmedName!,
                static name => new Lazy<List<MetadataReference>>(() => LoadSharedFrameworkReferences(name)));
            var fwRefs = lazyRefs.Value;
            if (fwRefs.Count == 0)
            {
                s_frameworkReferencesCache.TryRemove(KeyValuePair.Create(trimmedName!, lazyRefs));
            }
            else
            {
                result.AddRange(fwRefs);
            }
        }

        return result;
    }

    internal static string? ResolveSharedFrameworkVersionDirectory(
        string sharedRootFullPath,
        string frameworkName,
        string runtimeVersionName)
    {
        if (string.IsNullOrWhiteSpace(sharedRootFullPath) || !IsValidSharedFrameworkName(frameworkName))
        {
            return null;
        }

        var trimmedFramework = frameworkName.Trim();
        var sharedRootNormalized = Path.GetFullPath(sharedRootFullPath);
        if (!sharedRootNormalized.EndsWith(Path.DirectorySeparatorChar))
        {
            sharedRootNormalized += Path.DirectorySeparatorChar;
        }

        var targetFwRoot = NuGetPackageResolver.FindSubdirectoryCaseInsensitive(sharedRootNormalized, trimmedFramework);
        if (string.IsNullOrWhiteSpace(targetFwRoot) || !Directory.Exists(targetFwRoot))
        {
            return null;
        }

        var pathComparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        var targetFwRootFull = Path.GetFullPath(targetFwRoot);
        if (!targetFwRootFull.StartsWith(sharedRootNormalized, pathComparison))
        {
            return null;
        }

        if (!string.IsNullOrWhiteSpace(runtimeVersionName))
        {
            var exactVerDir = Path.Combine(targetFwRootFull, runtimeVersionName);
            if (Directory.Exists(exactVerDir))
            {
                return exactVerDir;
            }
        }

        var preferredMajor = NuGetVersion.TryParse(runtimeVersionName, out var parsedRuntimeVer)
            ? parsedRuntimeVer.Major
            : Environment.Version.Major;

        return Directory.EnumerateDirectories(targetFwRootFull)
            .Select(d =>
            {
                var dirName = Path.GetFileName(d);
                return (Path: d, DirName: dirName, Parsed: NuGetVersion.TryParse(dirName, out var v) ? v : null);
            })
            .OrderByDescending(x => x.Parsed != null ? 1 : 0)
            .ThenByDescending(x => x.Parsed != null ? GetMajorPriority(x.Parsed.Major, preferredMajor) : -1)
            .ThenByDescending(x => x.Parsed)
            .ThenByDescending(x => x.DirName, StringComparer.OrdinalIgnoreCase)
            .Select(x => x.Path)
            .FirstOrDefault();
    }

    private static int GetMajorPriority(int major, int preferredMajor) =>
        major == preferredMajor ? 2 : (major < preferredMajor ? 1 : 0);

    private static List<MetadataReference> LoadSharedFrameworkReferences(string frameworkName)
    {
        var refs = new List<MetadataReference>();
        var runtimeDir = RuntimeEnvironment.GetRuntimeDirectory();
        if (string.IsNullOrWhiteSpace(runtimeDir))
        {
            return refs;
        }

        try
        {
            var trimmedRuntimeDir = runtimeDir.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            var runtimeVerName = Path.GetFileName(trimmedRuntimeDir);
            var netCoreAppDir = Directory.GetParent(trimmedRuntimeDir);
            var sharedRoot = netCoreAppDir?.Parent;
            if (sharedRoot == null || !sharedRoot.Exists)
            {
                return refs;
            }

            var selectedVerDir = ResolveSharedFrameworkVersionDirectory(sharedRoot.FullName, frameworkName, runtimeVerName);
            if (string.IsNullOrWhiteSpace(selectedVerDir) || !Directory.Exists(selectedVerDir))
            {
                return refs;
            }

            foreach (var dllPath in Directory.EnumerateFiles(selectedVerDir, "*.dll", SearchOption.TopDirectoryOnly)
                         .OrderBy(p => p, StringComparer.OrdinalIgnoreCase))
            {
                if (!IsManagedAssembly(dllPath))
                {
                    continue;
                }

                try
                {
                    refs.Add(MetadataReference.CreateFromFile(dllPath));
                }
                catch
                {
                    // Skip unreadable shared framework assemblies
                }
            }
        }
        catch
        {
            // Best effort shared framework discovery
        }

        return refs;
    }

    [GeneratedRegex("^[A-Za-z0-9_.-]+$", RegexOptions.CultureInvariant)]
    private static partial Regex SharedFrameworkNameRegex();

    private static PortableExecutableReference? TryLoadInMemoryReference(string dllPath)
    {
        try
        {
            if (!File.Exists(dllPath))
            {
                return null;
            }

            var bytes = File.ReadAllBytes(dllPath);
            using (var stream = new MemoryStream(bytes, writable: false))
            using (var peReader = new PEReader(stream))
            {
                if (!peReader.HasMetadata)
                {
                    return null;
                }
            }

            var docProvider = RoslynSolutionWorkspace.GetDocumentationProvider(dllPath, inMemory: true);
            return MetadataReference.CreateFromImage(ImmutableCollectionsMarshal.AsImmutableArray(bytes), filePath: dllPath, documentation: docProvider);
        }
        catch (Exception ex) when (ex is BadImageFormatException or IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static List<MetadataReference> LoadRuntimeReferences()
    {
        var refs = new List<MetadataReference>();
        var runtimeDir = RuntimeEnvironment.GetRuntimeDirectory();
        if (string.IsNullOrWhiteSpace(runtimeDir) || !Directory.Exists(runtimeDir))
        {
            return refs;
        }

        foreach (var dllPath in Directory.EnumerateFiles(runtimeDir, "*.dll", SearchOption.TopDirectoryOnly)
                     .OrderBy(p => p, StringComparer.OrdinalIgnoreCase))
        {
            if (!IsManagedAssembly(dllPath))
            {
                continue;
            }

            try
            {
                refs.Add(MetadataReference.CreateFromFile(dllPath));
            }
            catch
            {
                // Skip unreadable runtime assemblies
            }
        }

        return refs;
    }

    internal static bool IsManagedAssembly(string dllPath)
    {
        try
        {
            using var stream = File.OpenRead(dllPath);
            using var peReader = new PEReader(stream);
            return peReader.HasMetadata;
        }
        catch (BadImageFormatException)
        {
            return false;
        }
        catch (IOException)
        {
            return false;
        }
        catch (UnauthorizedAccessException)
        {
            return false;
        }
    }
}
