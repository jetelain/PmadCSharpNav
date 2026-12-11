using System.Globalization;
using Pmad.CSharpNav.Application.Ports;
using Pmad.CSharpNav.Contracts;

namespace Pmad.CSharpNav.Application.Queries;

internal static class WorkspaceDiagnosticHelper
{
    public static string FormatUnrestoredPrefix(WorkspaceRestoreInfo info) =>
        info.UnrestoredProjectCount > 0
            ? string.Format(
                CultureInfo.InvariantCulture,
                "Workspace is not restored ({0} of {1} project(s) missing obj/project.assets.json), so Roslyn cannot resolve NuGet dependencies.",
                info.UnrestoredProjectCount,
                info.TotalProjectCount)
            : "Workspace restore is incomplete or invalid (MSBuild reported restore errors), so Roslyn cannot resolve NuGet dependencies.";

    public static string BuildUnrestoredHint(string? suggestedPackage = null)
    {
        var pkgPlaceholder = !string.IsNullOrWhiteSpace(suggestedPackage)
            ? suggestedPackage.Trim()
            : "<PackageId>";
        return $"If writable, run 'dotnet restore' followed by 'csnav server reload'. If read-only/offline, use 'csnav search|inspect|decompile --package {pkgPlaceholder}' to inspect/decompile directly from NUGET_PACKAGES.";
    }

    public static string? ResolveNuGetPackagesPath(INuGetPackageResolver? packageResolver, string? solutionPath) =>
        ResolveNuGetPackagesPath(packageResolver, workingDirectory: null, solutionPath);

    public static string? ResolveNuGetPackagesPath(
        INuGetPackageResolver? packageResolver,
        string? workingDirectory,
        string? solutionPath)
    {
        if (packageResolver == null)
        {
            return null;
        }

        var wsDir = !string.IsNullOrWhiteSpace(workingDirectory)
            ? workingDirectory
            : (!string.IsNullOrWhiteSpace(solutionPath) && !NavDiscovery.IsStandalone(solutionPath)
                ? Path.GetDirectoryName(solutionPath)
                : null);
        return packageResolver.GetGlobalPackagesDirectory(wsDir);
    }

    public static string BuildUnrestoredFailureDetails(
        string targetDescription,
        WorkspaceRestoreInfo? restoreInfo,
        IReadOnlyList<ResolvedNuGetPackage> fallbackCandidates,
        string? nuGetPackagesPath,
        string? fallbackAssembly = null)
    {
        var parts = new List<string>();
        if (restoreInfo is { IsRestored: false })
        {
            parts.Add(FormatUnrestoredPrefix(restoreInfo));
        }

        if (fallbackCandidates.Count > 0)
        {
            var pkgList = string.Join(", ", fallbackCandidates.Select(c => $"{c.PackageId}@{c.Version}"));
            parts.Add($"{targetDescription} was not found inside cached package(s) ({pkgList}) under NUGET_PACKAGES ('{nuGetPackagesPath}').");
        }
        else if (!string.IsNullOrWhiteSpace(nuGetPackagesPath))
        {
            var pkgDesc = !string.IsNullOrWhiteSpace(fallbackAssembly)
                ? $"matching package '{fallbackAssembly}' was not cached"
                : "no matching cached package was found";
            parts.Add($"Searched NUGET_PACKAGES at '{nuGetPackagesPath}', but {pkgDesc}.");
        }

        return string.Join(" ", parts);
    }
}
