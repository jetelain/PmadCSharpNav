using Pmad.CSharpNav.Contracts;

namespace Pmad.CSharpNav.Application.Ports;

public sealed record ResolvedNuGetPackage(
    string PackageId,
    string Version,
    string TargetFramework,
    IReadOnlyList<string> AssemblyPaths,
    bool IsReferenceAssemblyOnly,
    string? ReadmePath = null,
    IReadOnlyList<string>? DependencyAssemblyPaths = null,
    string? ResolutionSource = null,
    string? NuGetPackagesPath = null,
    IReadOnlyList<string>? FrameworkReferences = null)
{
    public IReadOnlyList<string> AllAssemblyPaths =>
        DependencyAssemblyPaths is { Count: > 0 }
            ? [.. AssemblyPaths, .. DependencyAssemblyPaths]
            : AssemblyPaths;
}

/// <summary>
/// Port for resolving, searching, and inspecting arbitrary NuGet packages.
/// </summary>
public interface INuGetPackageResolver
{
    Task<ResolvedNuGetPackage> ResolvePackageAsync(
        string packageSpec,
        string? targetFramework = null,
        string? nugetSource = null,
        string? workspaceDirectory = null,
        IWorkspaceSnapshot? snapshot = null,
        string? packageVersion = null,
        CancellationToken ct = default);

    Task<PackageSearchResponse> SearchPackagesAsync(
        PackageSearchRequest request,
        CancellationToken ct = default);

    Task<PackageReadmeResponse> GetPackageReadmeAsync(
        PackageReadmeRequest request,
        IWorkspaceSnapshot? snapshot = null,
        CancellationToken ct = default);

    string GetGlobalPackagesDirectory(string? workspaceDirectory = null) =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".nuget", "packages");

    Task<IReadOnlyList<ResolvedNuGetPackage>> ResolveFallbackPackagesOfflineAsync(
        string? assemblyName,
        string? typeOrSymbolName,
        string? targetFramework = null,
        string? workspaceDirectory = null,
        IWorkspaceSnapshot? snapshot = null,
        CancellationToken ct = default) => Task.FromResult<IReadOnlyList<ResolvedNuGetPackage>>([]);
}
