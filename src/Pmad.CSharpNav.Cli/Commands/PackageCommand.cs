using System.CommandLine;
using Pmad.CSharpNav.Cli.Client;
using Pmad.CSharpNav.Cli.Formatting;
using Pmad.CSharpNav.Contracts;

namespace Pmad.CSharpNav.Cli.Commands;

public static class PackageCommand
{
    public static Command Create(GlobalOptions globals, NavDaemonClient client)
    {
        var packageCmd = new Command("package", "Discover, inspect READMEs, and manage cached NuGet packages");
        packageCmd.Add(CreateSearchCommand("search", globals, client));
        packageCmd.Add(CreateReadmeCommand("readme", globals, client));
        packageCmd.Add(CreateCleanCommand(globals));
        return packageCmd;
    }

    public static Command CreatePackagesAlias(GlobalOptions globals, NavDaemonClient client) =>
        CreateSearchCommand("packages", globals, client);

    public static Command CreateReadmeAlias(GlobalOptions globals, NavDaemonClient client) =>
        CreateReadmeCommand("readme", globals, client);

    private static Command CreateSearchCommand(string name, GlobalOptions globals, NavDaemonClient client)
    {
        var queryArg = new Argument<string>("query") { Description = "Package search query string" };
        var prereleaseOption = new Option<bool>("--prerelease") { Description = "Include prerelease versions in search results", DefaultValueFactory = _ => false };
        var exactMatchOption = new Option<bool>("--exact-match") { Description = "Filter results to exact package ID match only", DefaultValueFactory = _ => false };
        var sortByOption = new Option<string>("--sort-by") { Description = "Sort order: relevance (default), downloads, or name", DefaultValueFactory = _ => "relevance" };
        var nugetSourceOption = new Option<string?>("--nuget-source") { Description = "NuGet feed URL, directory, or configured source name" };
        var limitOption = new Option<int>("--limit") { Description = "Maximum number of packages to return", DefaultValueFactory = _ => NavConstants.PackageSearchDefaultLimit };
        var offsetOption = new Option<int>("--offset") { Description = "Number of results to skip for pagination", DefaultValueFactory = _ => 0 };

        var cmd = new Command(name, "Search remote or local NuGet feeds for packages");
        cmd.Add(queryArg);
        cmd.Add(prereleaseOption);
        cmd.Add(exactMatchOption);
        cmd.Add(sortByOption);
        cmd.Add(nugetSourceOption);
        cmd.Add(limitOption);
        cmd.Add(offsetOption);

        cmd.SetAction(async (parseResult, ct) =>
        {
            var query = parseResult.GetValue(queryArg) ?? string.Empty;
            var prerelease = parseResult.GetValue(prereleaseOption);
            var exactMatch = parseResult.GetValue(exactMatchOption);
            var sortBy = parseResult.GetValue(sortByOption) ?? "relevance";
            var nugetSource = parseResult.GetValue(nugetSourceOption);
            var limit = parseResult.GetValue(limitOption);
            var offset = parseResult.GetValue(offsetOption);

            var specifiedSolution = parseResult.GetValue(globals.SolutionOption);
            var format = parseResult.GetValue(globals.FormatOption) ?? GlobalOptions.GetDefaultFormat();
            var noColor = parseResult.GetValue(globals.NoColorOption);
            var useColor = ConsoleColorizer.ShouldUseColor(noColor);
            var errorTheme = ConsoleColorizer.ShouldUseErrorColor(noColor) ? ColorTheme.Default : ColorTheme.None;

            if (string.IsNullOrWhiteSpace(query))
            {
                await OutputFormatter.WriteLocalErrorAsync("INVALID_REQUEST", "Package search query must not be empty.", format, errorTheme);
                return 1;
            }

            var normalizedSortBy = sortBy.Trim().ToLowerInvariant();
            if (normalizedSortBy is not ("relevance" or "downloads" or "name"))
            {
                await OutputFormatter.WriteLocalErrorAsync(
                    "INVALID_REQUEST",
                    $"Invalid --sort-by value '{sortBy}'. Expected 'relevance', 'downloads', or 'name'.",
                    format,
                    errorTheme);
                return 1;
            }

            try
            {
                var candidatePath = NavDaemonClient.ResolveSolutionPath(specifiedSolution, allowStandalone: true);
                var solutionPath = candidatePath;
                if (string.IsNullOrWhiteSpace(specifiedSolution) &&
                    !NavDiscovery.IsStandalone(candidatePath) &&
                    await client.GetRunningDiscoveryAsync(candidatePath, ct) == null)
                {
                    solutionPath = NavConstants.StandaloneSolutionSentinel;
                }

                var effectiveWorkingDir = !NavDiscovery.IsStandalone(candidatePath)
                    ? Path.GetDirectoryName(candidatePath) ?? Directory.GetCurrentDirectory()
                    : Directory.GetCurrentDirectory();

                var req = new PackageSearchRequest(
                    Query: query,
                    Prerelease: prerelease,
                    ExactMatch: exactMatch,
                    SortBy: normalizedSortBy,
                    Limit: limit,
                    Offset: offset,
                    NuGetSource: nugetSource,
                    WorkingDirectory: effectiveWorkingDir);

                var response = await client.PostAsync<PackageSearchRequest, PackageSearchResponse>(
                    solutionPath, "/api/packages/search", req, ct);

                Console.WriteLine(OutputFormatter.FormatPackageSearch(response, format, useColor: useColor));
                return 0;
            }
            catch (NavClientException ex)
            {
                await OutputFormatter.WriteNavClientErrorAsync(ex, format, errorTheme);
                return 1;
            }
            catch (Exception ex)
            {
                await OutputFormatter.WriteExceptionErrorAsync(ex, format, errorTheme);
                return 1;
            }
        });

        return cmd;
    }

    private static Command CreateReadmeCommand(string name, GlobalOptions globals, NavDaemonClient client)
    {
        var packageArg = new Argument<string>("package") { Description = "Package identifier with optional version (e.g. Polly or Polly@8.4.2)" };
        var packageVersionOption = new Option<string?>("--package-version") { Description = "Explicit package version (alternative to inline @version)" };
        var nugetSourceOption = new Option<string?>("--nuget-source") { Description = "NuGet feed URL, directory, or configured source name" };

        var cmd = new Command(name, "Retrieve and display the README of a NuGet package");
        cmd.Add(packageArg);
        cmd.Add(packageVersionOption);
        cmd.Add(nugetSourceOption);

        cmd.SetAction(async (parseResult, ct) =>
        {
            var package = parseResult.GetValue(packageArg) ?? string.Empty;
            var packageVersion = parseResult.GetValue(packageVersionOption);
            var nugetSource = parseResult.GetValue(nugetSourceOption);

            var specifiedSolution = parseResult.GetValue(globals.SolutionOption);
            var format = parseResult.GetValue(globals.FormatOption) ?? GlobalOptions.GetDefaultFormat();
            var noColor = parseResult.GetValue(globals.NoColorOption);
            var errorTheme = ConsoleColorizer.ShouldUseErrorColor(noColor) ? ColorTheme.Default : ColorTheme.None;

            if (string.IsNullOrWhiteSpace(package))
            {
                await OutputFormatter.WriteLocalErrorAsync("INVALID_PACKAGE_SPEC", "Package identifier must not be empty.", format, errorTheme);
                return 1;
            }

            try
            {
                var solutionPath = NavDaemonClient.ResolveSolutionPath(specifiedSolution, allowStandalone: true);
                var effectiveWorkingDir = !NavDiscovery.IsStandalone(solutionPath)
                    ? Path.GetDirectoryName(solutionPath) ?? Directory.GetCurrentDirectory()
                    : Directory.GetCurrentDirectory();
                var req = new PackageReadmeRequest(
                    Package: package,
                    Version: packageVersion,
                    NuGetSource: nugetSource,
                    WorkingDirectory: effectiveWorkingDir);

                var response = await client.PostAsync<PackageReadmeRequest, PackageReadmeResponse>(
                    solutionPath, "/api/packages/readme", req, ct);

                Console.WriteLine(OutputFormatter.FormatPackageReadme(response, format));
                return 0;
            }
            catch (NavClientException ex)
            {
                await OutputFormatter.WriteNavClientErrorAsync(ex, format, errorTheme);
                return 1;
            }
            catch (Exception ex)
            {
                await OutputFormatter.WriteExceptionErrorAsync(ex, format, errorTheme);
                return 1;
            }
        });

        return cmd;
    }

    private static Command CreateCleanCommand(GlobalOptions globals)
    {
        var cmd = new Command("clean", "Clear csnav's isolated downloaded NuGet package cache");
        cmd.SetAction(async (parseResult, _) =>
        {
            var format = parseResult.GetValue(globals.FormatOption) ?? GlobalOptions.GetDefaultFormat();
            var noColor = parseResult.GetValue(globals.NoColorOption);
            var useColor = ConsoleColorizer.ShouldUseColor(noColor);
            var errorTheme = ConsoleColorizer.ShouldUseErrorColor(noColor) ? ColorTheme.Default : ColorTheme.None;

            try
            {
                var targetDir = NavDiscovery.FindExistingPackagesDirectory() ?? NavDiscovery.GetPackagesDirectoryPath();
                var result = CleanPackagesCache(targetDir);
                Console.WriteLine(OutputFormatter.FormatPackageClean(result, format, useColor: useColor));
                return 0;
            }
            catch (Exception ex)
            {
                await OutputFormatter.WriteLocalErrorAsync("CLEAN_FAILED", ex.Message, format, errorTheme);
                return 1;
            }
        });

        return cmd;
    }

    internal static PackageCleanResponse CleanPackagesCache(string packagesDir)
    {
        if (!Directory.Exists(packagesDir))
        {
            return new PackageCleanResponse(packagesDir, 0, 0, 0);
        }

        if (IsReparsePointOrSymlink(packagesDir))
        {
            return new PackageCleanResponse(packagesDir, 0, 0, 1);
        }

        int removedPackages = 0;
        long reclaimedBytes = 0;
        int skippedFiles = 0;

        var rootDirs = TryGetDirectories(packagesDir, out var rootDirEnumSkipped);
        foreach (var entryDir in rootDirs)
        {
            if (IsReparsePointOrSymlink(entryDir))
            {
                TryDeleteReparsePointOnly(entryDir, ref skippedFiles);
                continue;
            }

            var dirName = Path.GetFileName(entryDir);
            if (TryExtractStagingOrTrashPrefix(dirName, out var lockPrefix))
            {
                var lockPath = Path.Combine(packagesDir, $"{lockPrefix}.lock");
                using var stagingLock = TryAcquireNonBlockingLock(lockPath, out var lockBusy);
                if (lockBusy)
                {
                    skippedFiles++;
                    continue;
                }

                var (bytes, skipped, _) = DeleteDirectoryBestEffort(entryDir);
                reclaimedBytes += bytes;
                skippedFiles += skipped;
                continue;
            }

            var versionDirs = TryGetDirectories(entryDir, out var verEnumSkipped);
            skippedFiles += verEnumSkipped;
            if (versionDirs.Length > 0)
            {
                var anyVersionSkipped = verEnumSkipped > 0;
                foreach (var verDir in versionDirs)
                {
                    if (IsReparsePointOrSymlink(verDir))
                    {
                        TryDeleteReparsePointOnly(verDir, ref skippedFiles);
                        continue;
                    }

                    var verLockPath = Path.Combine(
                        packagesDir,
                        $"{dirName.ToLowerInvariant()}.{Path.GetFileName(verDir).ToLowerInvariant()}.lock");
                    using var verLock = TryAcquireNonBlockingLock(verLockPath, out var verLockBusy);
                    if (verLockBusy)
                    {
                        anyVersionSkipped = true;
                        skippedFiles++;
                        continue;
                    }

                    var (bytes, skipped, hadFiles) = DeleteDirectoryBestEffort(verDir);
                    reclaimedBytes += bytes;
                    skippedFiles += skipped;
                    if (skipped > 0)
                    {
                        anyVersionSkipped = true;
                    }
                    else if (hadFiles)
                    {
                        removedPackages++;
                    }
                }

                // Clean direct files in entryDir only (never re-walk failed versionDirs)
                var (directBytes, directSkipped, _) = DeleteDirectFilesBestEffort(entryDir);
                reclaimedBytes += directBytes;
                skippedFiles += directSkipped;

                if (!anyVersionSkipped && directSkipped == 0)
                {
                    try
                    {
                        if (!Directory.EnumerateFileSystemEntries(entryDir).Any())
                        {
                            Directory.Delete(entryDir, recursive: false);
                        }
                    }
                    catch (IOException)
                    {
                    }
                    catch (UnauthorizedAccessException)
                    {
                    }
                }
            }
            else if (verEnumSkipped == 0)
            {
                var (bytes, skipped, hadFiles) = DeleteDirectoryBestEffort(entryDir);
                reclaimedBytes += bytes;
                skippedFiles += skipped;
                if (skipped == 0 && hadFiles)
                {
                    removedPackages++;
                }
            }
        }

        skippedFiles += rootDirEnumSkipped;

        var (rootBytes, rootSkipped, _) = DeleteDirectFilesBestEffort(packagesDir, skipLockFiles: true);
        reclaimedBytes += rootBytes;
        skippedFiles += rootSkipped;

        return new PackageCleanResponse(
            CacheDirectory: packagesDir,
            RemovedPackages: removedPackages,
            ReclaimedBytes: reclaimedBytes,
            SkippedFiles: skippedFiles);
    }

    private static bool TryExtractStagingOrTrashPrefix(string dirName, out string prefix)
    {
        var stagingIdx = dirName.IndexOf(".staging.", StringComparison.OrdinalIgnoreCase);
        if (stagingIdx > 0)
        {
            prefix = dirName[..stagingIdx].ToLowerInvariant();
            return true;
        }

        var trashIdx = dirName.IndexOf(".trash.", StringComparison.OrdinalIgnoreCase);
        if (trashIdx > 0)
        {
            prefix = dirName[..trashIdx].ToLowerInvariant();
            return true;
        }

        prefix = string.Empty;
        return false;
    }

    private static FileStream? TryAcquireNonBlockingLock(string lockPath, out bool isBusy)
    {
        isBusy = false;
        if (!File.Exists(lockPath))
        {
            return null;
        }

        try
        {
            return new FileStream(
                lockPath,
                FileMode.Open,
                FileAccess.ReadWrite,
                FileShare.None,
                bufferSize: 1,
                FileOptions.None);
        }
        catch (FileNotFoundException)
        {
            return null;
        }
        catch (IOException)
        {
            isBusy = true;
            return null;
        }
        catch (UnauthorizedAccessException)
        {
            isBusy = true;
            return null;
        }
    }

    private static bool IsReparsePointOrSymlink(string dirPath)
    {
        try
        {
            var info = new DirectoryInfo(dirPath);
            return info.LinkTarget != null || (info.Attributes & FileAttributes.ReparsePoint) != 0;
        }
        catch
        {
            return true;
        }
    }

    private static void TryDeleteReparsePointOnly(string linkPath, ref int skippedFiles)
    {
        try
        {
            Directory.Delete(linkPath, recursive: false);
        }
        catch (DirectoryNotFoundException)
        {
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            skippedFiles++;
        }
    }

    private static string[] TryGetDirectories(string dirPath, out int skipped)
    {
        skipped = 0;
        try
        {
            return Directory.GetDirectories(dirPath);
        }
        catch (DirectoryNotFoundException)
        {
            return [];
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            skipped = 1;
            return [];
        }
    }

    private static (long ReclaimedBytes, int SkippedFiles, bool HadFiles) DeleteDirectFilesBestEffort(
        string dirPath,
        bool skipLockFiles = false)
    {
        long reclaimed = 0;
        int skipped = 0;
        bool hadFiles = false;

        string[] files;
        try
        {
            files = Directory.GetFiles(dirPath);
        }
        catch (DirectoryNotFoundException)
        {
            return (0, 0, false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return (0, 1, false);
        }

        foreach (var file in files)
        {
            if (skipLockFiles && file.EndsWith(".lock", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            hadFiles = true;
            try
            {
                var info = new FileInfo(file);
                var len = info.Length;
                if ((info.Attributes & FileAttributes.ReadOnly) != 0)
                {
                    info.Attributes &= ~FileAttributes.ReadOnly;
                }
                File.Delete(file);
                reclaimed += len;
            }
            catch (FileNotFoundException)
            {
                // Concurrently deleted
            }
            catch (IOException)
            {
                skipped++;
            }
            catch (UnauthorizedAccessException)
            {
                skipped++;
            }
        }

        return (reclaimed, skipped, hadFiles);
    }

    private static (long ReclaimedBytes, int SkippedFiles, bool HadFiles) DeleteDirectoryBestEffort(string dirPath)
    {
        if (!Directory.Exists(dirPath))
        {
            return (0, 0, false);
        }

        if (IsReparsePointOrSymlink(dirPath))
        {
            int linkSkipped = 0;
            TryDeleteReparsePointOnly(dirPath, ref linkSkipped);
            return (0, linkSkipped, false);
        }

        long reclaimed = 0;
        int skipped = 0;
        bool hadFiles = false;

        var subDirs = TryGetDirectories(dirPath, out var enumSkipped);
        foreach (var subDir in subDirs)
        {
            if (IsReparsePointOrSymlink(subDir))
            {
                TryDeleteReparsePointOnly(subDir, ref skipped);
                continue;
            }

            var (subBytes, subSkipped, subHadFiles) = DeleteDirectoryBestEffort(subDir);
            reclaimed += subBytes;
            skipped += subSkipped;
            hadFiles |= subHadFiles;
        }
        skipped += enumSkipped;

        var (fileBytes, fileSkipped, directHadFiles) = DeleteDirectFilesBestEffort(dirPath);
        reclaimed += fileBytes;
        skipped += fileSkipped;
        hadFiles |= directHadFiles;

        if (skipped == 0)
        {
            try
            {
                Directory.Delete(dirPath, recursive: false);
            }
            catch (DirectoryNotFoundException)
            {
                // Concurrently deleted
            }
            catch (IOException)
            {
                skipped++;
            }
            catch (UnauthorizedAccessException)
            {
                skipped++;
            }
        }

        return (reclaimed, skipped, hadFiles);
    }
}
