using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using NuGet.Common;
using NuGet.Configuration;
using NuGet.Protocol;
using NuGet.Protocol.Core.Types;
using NuGet.Versioning;
using Pmad.CSharpNav.Application.Exceptions;
using Pmad.CSharpNav.Infrastructure.Workspace;

namespace Pmad.CSharpNav.Infrastructure.Adapters;

public sealed partial class NuGetPackageResolver
{
    internal static SourceRepository GetOrCreateRepository(PackageSource source)
    {
        if (s_repositoryCache.Count >= MaxCachedRepositories)
        {
            s_repositoryCache.Clear();
        }

        var credDigest = ComputeSourceFingerprint(source);
        var key = $"{source.Source}|{source.Name}|{source.IsEnabled}|{credDigest}";
        return s_repositoryCache.GetOrAdd(key, _ => Repository.Factory.GetCoreV3(source));
    }

    private static string ComputeSourceFingerprint(PackageSource source)
    {
        var cred = source.Credentials;
        var raw = string.Join(
            "|",
            cred?.Username ?? string.Empty,
            cred?.PasswordText ?? string.Empty,
            cred?.IsPasswordClearText.ToString() ?? string.Empty,
            cred?.ValidAuthenticationTypesText ?? string.Empty,
            source.AllowInsecureConnections.ToString(),
            source.DisableTLSCertificateValidation.ToString(),
            source.ProtocolVersion.ToString(System.Globalization.CultureInfo.InvariantCulture));
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(raw));
        return Convert.ToHexString(hash)[..16];
    }

    public string GetGlobalPackagesDirectory(string? workspaceDirectory = null)
    {
        var settings = TryLoadSettings(workspaceDirectory);
        return GetGlobalPackagesFolder(settings);
    }

    internal static string GetDefaultGlobalPackagesFolder(ISettings? settings = null)
    {
        var envPackages = Environment.GetEnvironmentVariable("NUGET_PACKAGES");
        if (!string.IsNullOrWhiteSpace(envPackages))
        {
            return Path.GetFullPath(envPackages.Trim());
        }

        if (settings != null)
        {
            var fromSettings = SettingsUtility.GetGlobalPackagesFolder(settings);
            if (!string.IsNullOrWhiteSpace(fromSettings))
            {
                return Path.GetFullPath(fromSettings);
            }
        }

        return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".nuget", "packages");
    }

    private string GetGlobalPackagesFolder(ISettings? settings)
    {
        if (_globalPackagesFolderProvider != null)
        {
            var provided = _globalPackagesFolderProvider();
            if (!string.IsNullOrWhiteSpace(provided))
            {
                return Path.GetFullPath(provided.Trim());
            }
        }

        return GetDefaultGlobalPackagesFolder(settings);
    }

    private static ISettings TryLoadSettings(string? workspaceDirectory)
    {
        try
        {
            var rootDir = !string.IsNullOrWhiteSpace(workspaceDirectory) && Directory.Exists(workspaceDirectory)
                ? workspaceDirectory
                : Directory.GetCurrentDirectory();
            return Settings.LoadDefaultSettings(rootDir);
        }
        catch
        {
            return NullSettings.Instance;
        }
    }

    internal static bool IsValidPackageId(string? id)
    {
        if (string.IsNullOrWhiteSpace(id))
        {
            return false;
        }

        var trimmed = id.Trim();
        if (trimmed.Contains("..", StringComparison.Ordinal) ||
            trimmed.Contains('\\') ||
            trimmed.Contains('/') ||
            trimmed.Contains(':') ||
            trimmed.StartsWith('.') ||
            trimmed.EndsWith('.'))
        {
            return false;
        }

        return PackageIdRegex().IsMatch(trimmed);
    }

    internal static (string PackageId, NuGetVersion? ExplicitVersion) ParsePackageSpec(string spec, string? versionOverride = null)
    {
        if (string.IsNullOrWhiteSpace(spec))
        {
            throw new NavException("INVALID_PACKAGE_SPEC", "Package specifier must not be empty.");
        }

        var trimmed = spec.Trim();
        if (trimmed.Contains("..", StringComparison.Ordinal) ||
            trimmed.Contains('\\') ||
            trimmed.Contains(':'))
        {
            throw new NavException("INVALID_PACKAGE_SPEC", $"Invalid package specifier '{spec}'.");
        }

        var parts = trimmed.Split(['@', '/']);
        if (parts.Length > 2)
        {
            throw new NavException("INVALID_PACKAGE_SPEC", $"Invalid package specifier '{spec}'. Expected '<PackageId>' or '<PackageId>@<Version>'.");
        }

        var idPart = parts[0].Trim();
        if (!IsValidPackageId(idPart))
        {
            throw new NavException("INVALID_PACKAGE_SPEC", $"Invalid NuGet package identifier '{idPart}'.");
        }

        NuGetVersion? inlineVersion = null;
        if (parts.Length == 2)
        {
            var verPart = parts[1].Trim();
            if (string.IsNullOrEmpty(verPart) || !NuGetVersion.TryParse(verPart, out inlineVersion))
            {
                throw new NavException("INVALID_PACKAGE_SPEC", $"Invalid NuGet package version '{parts[1]}' in '{spec}'.");
            }
        }

        NuGetVersion? overrideVersion = null;
        if (!string.IsNullOrWhiteSpace(versionOverride))
        {
            var trimmedOverride = versionOverride.Trim();
            if (trimmedOverride.Contains("..", StringComparison.Ordinal) ||
                trimmedOverride.Contains('\\') ||
                trimmedOverride.Contains('/') ||
                !NuGetVersion.TryParse(trimmedOverride, out overrideVersion))
            {
                throw new NavException("INVALID_PACKAGE_SPEC", $"Invalid NuGet package version '{versionOverride}'.");
            }
        }

        if (inlineVersion != null && overrideVersion != null && inlineVersion != overrideVersion)
        {
            throw new NavException(
                "INVALID_PACKAGE_SPEC",
                $"Conflicting versions specified: '{inlineVersion.ToNormalizedString()}' in package specifier and '{overrideVersion.ToNormalizedString()}' in --package-version.");
        }

        return (idPart, inlineVersion ?? overrideVersion);
    }

    private static string NormalizeSourceUri(string source) =>
        source.Trim().TrimEnd('/');

    private static string SanitizeSourceForError(string source)
    {
        if (Uri.TryCreate(source, UriKind.Absolute, out var uri) &&
            (uri.Scheme.Equals("http", StringComparison.OrdinalIgnoreCase) ||
             uri.Scheme.Equals("https", StringComparison.OrdinalIgnoreCase)))
        {
            var builder = new UriBuilder(uri)
            {
                UserName = string.Empty,
                Password = string.Empty,
                Query = string.Empty,
                Fragment = string.Empty
            };
            return builder.Uri.GetLeftPart(UriPartial.Path);
        }

        return SanitizeErrorMessage(source);
    }

    internal static string SanitizeErrorMessage(string? message)
    {
        if (string.IsNullOrEmpty(message))
        {
            return string.Empty;
        }

        return UrlWithCredentialsOrQueryRegex().Replace(message, m =>
        {
            var scheme = m.Groups["scheme"].Value;
            var host = m.Groups["host"].Value;
            var path = m.Groups["path"].Value;
            return $"{scheme}{host}{path}";
        });
    }

    private static PackageSourceMapping? TryGetPackageSourceMapping(ISettings settings, bool hasExplicitNuGetSource)
    {
        if (hasExplicitNuGetSource)
        {
            return null;
        }

        try
        {
            var mapping = PackageSourceMapping.GetPackageSourceMapping(settings);
            return mapping.IsEnabled ? mapping : null;
        }
        catch
        {
            return null;
        }
    }

    private static IReadOnlyList<SourceRepository> FilterRepositoriesByPackageSourceMapping(
        IReadOnlyList<SourceRepository> repositories,
        ISettings settings,
        string packageId,
        bool hasExplicitNuGetSource)
    {
        var mapping = TryGetPackageSourceMapping(settings, hasExplicitNuGetSource);
        if (mapping == null)
        {
            return repositories;
        }

        try
        {
            var mappedSources = mapping.GetConfiguredPackageSources(packageId);
            if (mappedSources.Count == 0)
            {
                return [];
            }

            var allowed = new HashSet<string>(mappedSources, StringComparer.OrdinalIgnoreCase);
            return repositories.Where(r => allowed.Contains(r.PackageSource.Name)).ToList();
        }
        catch
        {
            return repositories;
        }
    }

    private static (IReadOnlyList<PackageSource> Sources, ISettings Settings) ResolveSources(
        string? nugetSource,
        string? workspaceDirectory)
    {
        var rootDir = !string.IsNullOrWhiteSpace(workspaceDirectory) && Directory.Exists(workspaceDirectory)
            ? workspaceDirectory
            : Directory.GetCurrentDirectory();

        var settings = TryLoadSettings(rootDir);
        var sourceProvider = new PackageSourceProvider(settings);
        var configuredSources = sourceProvider.LoadPackageSources().ToList();
        var enabledSources = configuredSources.Where(s => s.IsEnabled).ToList();

        if (!string.IsNullOrWhiteSpace(nugetSource))
        {
            var trimmed = nugetSource.Trim();
            var normTrimmed = NormalizeSourceUri(trimmed);
            var namedMatch = enabledSources.FirstOrDefault(s =>
                string.Equals(s.Name, trimmed, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(NormalizeSourceUri(s.Source), normTrimmed, StringComparison.OrdinalIgnoreCase))
                ?? configuredSources.FirstOrDefault(s =>
                    string.Equals(s.Name, trimmed, StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(NormalizeSourceUri(s.Source), normTrimmed, StringComparison.OrdinalIgnoreCase));

            if (namedMatch != null)
            {
                return ([namedMatch], settings);
            }

            if (trimmed.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
                trimmed.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
            {
                if (!Uri.TryCreate(trimmed, UriKind.Absolute, out _))
                {
                    throw new NavException("NUGET_SOURCE_UNAVAILABLE", $"Invalid NuGet source URL '{SanitizeSourceForError(nugetSource)}'.");
                }
                return ([new PackageSource(trimmed)], settings);
            }

            var localCandidate = trimmed;
            if (trimmed.StartsWith("file://", StringComparison.OrdinalIgnoreCase))
            {
                if (!Uri.TryCreate(trimmed, UriKind.Absolute, out var fileUri) || !fileUri.IsFile)
                {
                    throw new NavException("NUGET_SOURCE_UNAVAILABLE", $"Invalid NuGet file source '{SanitizeSourceForError(nugetSource)}'.");
                }
                localCandidate = fileUri.LocalPath;
            }

            string localPath;
            try
            {
                localPath = Path.IsPathRooted(localCandidate)
                    ? Path.GetFullPath(localCandidate)
                    : Path.GetFullPath(localCandidate, rootDir);
            }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
            {
                throw new NavException("NUGET_SOURCE_UNAVAILABLE", $"Invalid NuGet source '{SanitizeSourceForError(nugetSource)}': {SanitizeErrorMessage(ex.Message)}");
            }

            if (!Directory.Exists(localPath))
            {
                throw new NavException(
                    "NUGET_SOURCE_UNAVAILABLE",
                    $"NuGet source '{SanitizeSourceForError(nugetSource)}' could not be found as a configured source name or directory '{localPath}'.");
            }

            return ([new PackageSource(localPath)], settings);
        }

        if (enabledSources.Count > 0)
        {
            return (enabledSources, settings);
        }

        if (configuredSources.Count > 0)
        {
            throw new NavException(
                "NUGET_SOURCE_UNAVAILABLE",
                "All configured NuGet sources in nuget.config are disabled. Enable a source or pass --nuget-source <source>.");
        }

        return ([new PackageSource("https://api.nuget.org/v3/index.json", "nuget.org")], settings);
    }

    private static async Task<(int SuccessCount, List<string> FailureMessages)> QueryRepositoriesInParallelAsync(
        IReadOnlyList<SourceRepository> repositories,
        Func<SourceRepository, int, CancellationToken, Task> action,
        CancellationToken ct)
    {
        var successCount = 0;
        var failureMessages = new List<string>();
        var gate = new object();

        await Parallel.ForEachAsync(
            repositories.Select((repo, index) => (repo, index)),
            new ParallelOptions { MaxDegreeOfParallelism = 4, CancellationToken = ct },
            async (item, token) =>
            {
                try
                {
                    await action(item.repo, item.index, token);
                    lock (gate)
                    {
                        successCount++;
                    }
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    lock (gate)
                    {
                        failureMessages.Add($"{SanitizeSourceForError(item.repo.PackageSource.Source)}: {SanitizeErrorMessage(ex.Message)}");
                    }
                }
            });

        return (successCount, failureMessages);
    }

    private async Task<(NuGetVersion Version, string ResolutionSource)> ResolveTargetVersionAsync(
        string packageId,
        NuGetVersion? explicitVersion,
        IReadOnlyList<SourceRepository> repositories,
        ISettings settings,
        RoslynWorkspaceSnapshot? snapshot,
        WorkspaceProjectMetadata? workspaceMeta,
        bool hasExplicitNuGetSource,
        CancellationToken ct)
    {
        if (explicitVersion != null)
        {
            return (explicitVersion, "explicit");
        }

        // 1. Workspace version match (MetadataReferences + obj/project.assets.json + .csproj + Directory.Packages.props)
        var workspaceVersion = TryResolveVersionFromWorkspace(
            snapshot,
            workspaceMeta,
            packageId,
            settings,
            allowCachedRangeResolution: !hasExplicitNuGetSource);
        if (workspaceVersion != null)
        {
            return (workspaceVersion, "workspace");
        }

        var workspaceRange = TryGetWorkspaceVersionRange(workspaceMeta, packageId);

        // 2. When --nuget-source is omitted, prefer offline local caches (NUGET_PACKAGES + csnav cache) with zero network calls
        if (!hasExplicitNuGetSource)
        {
            var localVersions = FindCachedVersions(packageId, settings);
            if (workspaceRange != null)
            {
                localVersions = localVersions.Where(v => SatisfiesVersionRange(workspaceRange, v)).ToList();
            }
            if (localVersions.Count > 0)
            {
                return (SelectBestVersion(localVersions), workspaceRange != null ? "workspace" : "cache-latest");
            }
        }

        // 3. Remote / configured feeds (excluding unlisted versions when metadata resource is supported)
        using var cacheContext = new SourceCacheContext();
        var allVersions = new List<NuGetVersion>();
        var gate = new object();

        var (successCount, failureMessages) = await QueryRepositoriesInParallelAsync(
            repositories,
            async (repo, _, token) =>
            {
                var repoVersions = new List<NuGetVersion>();
                var handledByMetadata = false;

                if (repo.PackageSource.IsHttp)
                {
                    try
                    {
                        var metaResource = await repo.GetResourceAsync<PackageMetadataResource>(token);
                        if (metaResource != null)
                        {
                            var listedMeta = (await metaResource.GetMetadataAsync(
                                packageId,
                                includePrerelease: true,
                                includeUnlisted: false,
                                cacheContext,
                                NullLogger.Instance,
                                token))?.ToList();

                            if (listedMeta is { Count: > 0 })
                            {
                                repoVersions.AddRange(listedMeta.Select(m => m.Identity.Version));
                                handledByMetadata = true;
                            }
                            else
                            {
                                // Distinguish "all versions unlisted" vs "endpoint unavailable/empty package"
                                var allMeta = (await metaResource.GetMetadataAsync(
                                    packageId,
                                    includePrerelease: true,
                                    includeUnlisted: true,
                                    cacheContext,
                                    NullLogger.Instance,
                                    token))?.ToList();
                                if (allMeta is { Count: > 0 })
                                {
                                    handledByMetadata = true;
                                }
                            }
                        }
                    }
                    catch (OperationCanceledException) when (token.IsCancellationRequested)
                    {
                        throw;
                    }
                    catch
                    {
                        // Fall back to FindPackageByIdResource
                    }
                }

                if (!handledByMetadata)
                {
                    var findResource = await repo.GetResourceAsync<FindPackageByIdResource>(token);
                    if (findResource == null)
                    {
                        throw new InvalidOperationException("FindPackageByIdResource unavailable");
                    }

                    var versions = await findResource.GetAllVersionsAsync(
                        packageId,
                        cacheContext,
                        NullLogger.Instance,
                        token);

                    if (versions != null)
                    {
                        repoVersions.AddRange(versions);
                    }
                }

                lock (gate)
                {
                    allVersions.AddRange(repoVersions);
                }
            },
            ct);

        var filteredVersions = workspaceRange != null
            ? allVersions.Where(v => SatisfiesVersionRange(workspaceRange, v)).ToList()
            : allVersions;

        if (filteredVersions.Count > 0)
        {
            return (SelectBestVersion(filteredVersions), workspaceRange != null ? "workspace" : "feed-latest");
        }

        // 4. Offline fallback from local caches (when explicit --nuget-source had no match or was unavailable)
        var offlineVersions = FindCachedVersions(packageId, settings);
        if (workspaceRange != null)
        {
            offlineVersions = offlineVersions.Where(v => SatisfiesVersionRange(workspaceRange, v)).ToList();
        }
        if (offlineVersions.Count > 0)
        {
            return (SelectBestVersion(offlineVersions), workspaceRange != null ? "workspace" : "cache-latest");
        }

        var globalPackagesFolder = GetGlobalPackagesFolder(settings);
        if (successCount == 0 && failureMessages.Count > 0)
        {
            throw new NavException(
                "NUGET_SOURCE_UNAVAILABLE",
                $"Package '{packageId}' was not found in NUGET_PACKAGES ('{globalPackagesFolder}') and NuGet source(s) could not be reached: {string.Join("; ", failureMessages)}",
                hint: $"If running offline, ensure '{packageId}' is cached under '{globalPackagesFolder}' or pass --nuget-source <local-feed-dir>.",
                nuGetPackagesPath: globalPackagesFolder);
        }

        throw new NavException(
            "PACKAGE_NOT_FOUND",
            $"Package '{packageId}' was not found in NUGET_PACKAGES ('{globalPackagesFolder}') or any configured NuGet source.",
            hint: $"Verify package ID '{packageId}' exists in '{globalPackagesFolder}' or pass --nuget-source <feed>.",
            nuGetPackagesPath: globalPackagesFolder);
    }

    internal static bool SatisfiesVersionRange(VersionRange range, NuGetVersion version) =>
        range.IsFloating
            ? (range.Float.Satisfies(version) && range.Satisfies(version))
            : range.Satisfies(version);

    private static NuGetVersion SelectBestVersion(IEnumerable<NuGetVersion> versions)
    {
        var distinct = versions.Distinct().ToList();
        var bestStable = distinct.Where(v => !v.IsPrerelease).OrderByDescending(v => v).FirstOrDefault();
        return bestStable ?? distinct.OrderByDescending(v => v).First();
    }

    [GeneratedRegex("^[A-Za-z0-9_.-]+$", RegexOptions.CultureInvariant)]
    private static partial Regex PackageIdRegex();

    [GeneratedRegex(@"(?<scheme>https?://)(?:[^@\s/]+@)?(?<host>[^/?#\s]+)(?<path>[^?\s#]*)(?:\?[^\s#]*)?", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex UrlWithCredentialsOrQueryRegex();
}
