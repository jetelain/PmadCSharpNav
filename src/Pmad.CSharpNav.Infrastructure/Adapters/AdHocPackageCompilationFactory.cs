using System.Collections.Immutable;
using System.Reflection.PortableExecutable;
using System.Runtime.InteropServices;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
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
internal static class AdHocPackageCompilationFactory
{
    private static readonly Lazy<List<MetadataReference>> s_runtimeReferences = new(LoadRuntimeReferences);
    private static readonly Lazy<CSharpCompilation> s_runtimeCompilation = new(() =>
        CSharpCompilation.Create(
            assemblyName: "RuntimeInspection",
            references: s_runtimeReferences.Value,
            options: new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary)));

    public static CSharpCompilation CreateRuntimeOnly() => s_runtimeCompilation.Value;

    public static PackageCompilationContext Create(ResolvedNuGetPackage package, CancellationToken ct = default)
    {
        var runtimeRefs = s_runtimeReferences.Value;
        var primaryRefs = new List<(string Path, MetadataReference Reference)>();
        var depRefs = new List<(string Path, MetadataReference Reference)>();
        var seenPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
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

        var allRefs = new List<MetadataReference>(primaryRefs.Count + depRefs.Count + runtimeRefs.Count);
        foreach (var (_, reference) in primaryRefs) allRefs.Add(reference);
        foreach (var (_, reference) in depRefs) allRefs.Add(reference);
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
            options: new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));

        return new PackageCompilationContext(compilation, primaryRefs, depRefs);
    }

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

        foreach (var dllPath in Directory.EnumerateFiles(runtimeDir, "*.dll", SearchOption.TopDirectoryOnly))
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

    private static bool IsManagedAssembly(string dllPath)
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
