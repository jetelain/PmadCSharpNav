using System.Diagnostics;
using System.IO.Compression;
using System.Xml;
using NuGet.Common;
using NuGet.Configuration;
using NuGet.Packaging;
using NuGet.Packaging.Core;
using NuGet.Protocol.Core.Types;
using NuGet.Versioning;
using Pmad.CSharpNav.Application.Exceptions;

namespace Pmad.CSharpNav.Infrastructure.Adapters;

public sealed partial class NuGetPackageResolver
{
    private List<NuGetVersion> FindCachedVersions(string packageId, ISettings settings)
    {
        if (!IsValidPackageId(packageId))
        {
            return [];
        }

        var versions = new List<NuGetVersion>();
        var idLower = packageId.ToLowerInvariant();

        foreach (var rootDir in EnumerateCsnavPackageDirectories())
        {
            var csnavIdDir = Path.Combine(rootDir, idLower);
            if (!Directory.Exists(csnavIdDir))
            {
                continue;
            }

            try
            {
                foreach (var verDir in Directory.EnumerateDirectories(csnavIdDir))
                {
                    if (!File.Exists(Path.Combine(verDir, ".complete")))
                    {
                        continue;
                    }
                    var folderName = Path.GetFileName(verDir);
                    if (NuGetVersion.TryParse(folderName, out var ver))
                    {
                        versions.Add(ver);
                    }
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Best-effort enumeration
            }
        }

        var globalPackagesFolder = GetGlobalPackagesFolder(settings);
        if (!string.IsNullOrWhiteSpace(globalPackagesFolder))
        {
            var globalIdDir = FindSubdirectoryCaseInsensitive(globalPackagesFolder, idLower);
            if (globalIdDir != null && Directory.Exists(globalIdDir))
            {
                try
                {
                    foreach (var verDir in Directory.EnumerateDirectories(globalIdDir))
                    {
                        if (!IsCompleteGlobalPackageDirectory(verDir))
                        {
                            continue;
                        }
                        var folderName = Path.GetFileName(verDir);
                        if (NuGetVersion.TryParse(folderName, out var ver))
                        {
                            versions.Add(ver);
                        }
                    }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    // Best-effort enumeration
                }
            }
        }

        return versions;
    }

    private static string? FindGlobalPackageVersionDir(string globalPackagesFolder, string packageId, NuGetVersion version)
    {
        var idLower = packageId.ToLowerInvariant();
        var verLower = version.ToNormalizedString().ToLowerInvariant();

        var exact = Path.Combine(globalPackagesFolder, idLower, verLower);
        if (Directory.Exists(exact))
        {
            return exact;
        }

        var idDir = FindSubdirectoryCaseInsensitive(globalPackagesFolder, idLower);
        if (idDir == null)
        {
            return null;
        }

        var exactVer = Path.Combine(idDir, verLower);
        if (Directory.Exists(exactVer))
        {
            return exactVer;
        }

        try
        {
            foreach (var dir in Directory.EnumerateDirectories(idDir))
            {
                var name = Path.GetFileName(dir);
                if (NuGetVersion.TryParse(name, out var parsed) && parsed == version)
                {
                    return dir;
                }
            }
        }
        catch
        {
            // Ignore directory enumeration failures
        }

        return null;
    }

    private (string PackageDirectory, bool IsCsnavCache, string CanonicalId)? TryFindCachedPackageDirectory(
        string packageId,
        NuGetVersion version,
        ISettings settings)
    {
        if (!IsValidPackageId(packageId))
        {
            return null;
        }

        var idLower = packageId.ToLowerInvariant();
        var verLower = version.ToNormalizedString().ToLowerInvariant();

        foreach (var rootDir in EnumerateCsnavPackageDirectories())
        {
            var csnavPkgDir = Path.Combine(rootDir, idLower, verLower);
            var completeMarker = Path.Combine(csnavPkgDir, ".complete");

            if (File.Exists(completeMarker))
            {
                var (canonicalId, _, _) = TryReadNuspecMetadata(Path.Combine(csnavPkgDir, "package.nuspec"));
                return (csnavPkgDir, true, canonicalId ?? packageId);
            }
        }

        var globalPackagesFolder = GetGlobalPackagesFolder(settings);
        if (!string.IsNullOrWhiteSpace(globalPackagesFolder))
        {
            var globalPkgDir = FindGlobalPackageVersionDir(globalPackagesFolder, packageId, version);
            if (globalPkgDir != null && IsCompleteGlobalPackageDirectory(globalPkgDir))
            {
                var nuspec = FindNuspecFile(globalPkgDir, isCsnavCache: false);
                var (canonicalId, _, _) = TryReadNuspecMetadata(nuspec);
                return (globalPkgDir, false, canonicalId ?? packageId);
            }
        }

        return null;
    }

    private async Task<(string PackageDirectory, bool IsCsnavCache, string CanonicalId)> EnsurePackageExtractedAsync(
        string packageId,
        NuGetVersion version,
        IReadOnlyList<SourceRepository> repositories,
        ISettings settings,
        CancellationToken ct)
    {
        if (!IsValidPackageId(packageId))
        {
            throw new NavException("INVALID_PACKAGE_SPEC", $"Invalid NuGet package identifier '{packageId}'.");
        }

        var cachedHit = TryFindCachedPackageDirectory(packageId, version, settings);
        if (cachedHit != null)
        {
            return cachedHit.Value;
        }

        var idLower = packageId.ToLowerInvariant();
        var verLower = version.ToNormalizedString().ToLowerInvariant();
        var packagesRoot = GetWritablePackagesDirectory();
        var csnavPkgDir = Path.Combine(packagesRoot, idLower, verLower);
        var completeMarker = Path.Combine(csnavPkgDir, ".complete");
        var globalPackagesFolder = GetGlobalPackagesFolder(settings);

        var packagesRootFull = Path.GetFullPath(packagesRoot);
        if (!packagesRootFull.EndsWith(Path.DirectorySeparatorChar))
        {
            packagesRootFull += Path.DirectorySeparatorChar;
        }
        var csnavPkgDirFull = Path.GetFullPath(csnavPkgDir);
        if (!csnavPkgDirFull.StartsWith(packagesRootFull, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
        {
            throw new NavException("INVALID_PACKAGE_SPEC", $"Invalid NuGet package cache path for '{packageId}@{version.ToNormalizedString()}'.");
        }

        // 3. Cross-process lock + atomic extraction into PmadCSharpNav cache
        try
        {
            Directory.CreateDirectory(packagesRoot);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new NavException(
                "NUGET_SOURCE_UNAVAILABLE",
                $"Package '{packageId}@{version.ToNormalizedString()}' was not found in NUGET_PACKAGES ('{globalPackagesFolder}') and the csnav cache ('{packagesRoot}') is not writable: {ex.Message}",
                hint: $"Ensure '{packageId}@{version.ToNormalizedString()}' is present in NUGET_PACKAGES ('{globalPackagesFolder}').",
                nuGetPackagesPath: globalPackagesFolder);
        }

        var lockPath = Path.Combine(packagesRoot, $"{idLower}.{verLower}.lock");
        using var fileLock = await AcquireFileLockAsync(lockPath, TimeSpan.FromSeconds(30), ct);

        if (File.Exists(completeMarker))
        {
            var (canonicalId, _, _) = TryReadNuspecMetadata(Path.Combine(csnavPkgDir, "package.nuspec"));
            return (csnavPkgDir, true, canonicalId ?? packageId);
        }

        var stagingDir = Path.Combine(packagesRoot, $"{idLower}.{verLower}.staging.{Guid.NewGuid():N}");
        Directory.CreateDirectory(stagingDir);
        var nupkgTempPath = Path.Combine(stagingDir, "package.nupkg.tmp");

        try
        {
            using var cacheContext = new SourceCacheContext();
            var downloaded = false;
            var responded = false;
            var errors = new List<string>();
            var corruptErrors = new List<string>();

            foreach (var repo in repositories)
            {
                try
                {
                    var findResource = await repo.GetResourceAsync<FindPackageByIdResource>(ct);
                    if (findResource == null)
                    {
                        errors.Add($"{SanitizeSourceForError(repo.PackageSource.Source)}: FindPackageByIdResource unavailable");
                        continue;
                    }

                    long downloadedBytes;
                    using (var fileStream = new FileStream(nupkgTempPath, FileMode.Create, FileAccess.Write, FileShare.None))
                    using (var boundedStream = new BoundedWriteStream(fileStream, MaxNupkgDownloadBytes))
                    {
                        var ok = await findResource.CopyNupkgToStreamAsync(
                            packageId,
                            version,
                            boundedStream,
                            cacheContext,
                            NullLogger.Instance,
                            ct);

                        responded = true;
                        downloadedBytes = fileStream.Length;
                        if (ok && downloadedBytes > 0)
                        {
                            downloaded = true;
                        }
                    }

                    if (downloaded)
                    {
                        break;
                    }
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex) when (ex is InvalidDataException or PackageSizeLimitExceededException or XmlException or PackagingException)
                {
                    responded = true;
                    corruptErrors.Add($"{SanitizeSourceForError(repo.PackageSource.Source)}: {SanitizeErrorMessage(ex.Message)}");
                }
                catch (Exception ex)
                {
                    errors.Add($"{SanitizeSourceForError(repo.PackageSource.Source)}: {SanitizeErrorMessage(ex.Message)}");
                }
            }

            if (!downloaded)
            {
                if (corruptErrors.Count > 0 && errors.Count == 0)
                {
                    throw new NavException(
                        "PACKAGE_CORRUPT",
                        $"Failed to extract NuGet package '{packageId}@{version.ToNormalizedString()}': {string.Join("; ", corruptErrors)}");
                }

                var otherCached = FindCachedVersions(packageId, settings);
                var cachedNote = otherCached.Count > 0
                    ? $" Cached version(s) found in '{globalPackagesFolder}': {string.Join(", ", otherCached.OrderByDescending(v => v).Select(v => v.ToNormalizedString()))}. Pass --package {packageId}@<version> to inspect a cached version."
                    : $" Ensure '{packageId}@{version.ToNormalizedString()}' is cached under '{globalPackagesFolder}' when running offline.";
                var partialErrorsNote = errors.Count > 0
                    ? $" Source errors: {string.Join("; ", errors)}."
                    : string.Empty;

                if (!responded && errors.Count > 0)
                {
                    throw new NavException(
                        "NUGET_SOURCE_UNAVAILABLE",
                        $"Unable to download '{packageId}@{version.ToNormalizedString()}' (and not found in NUGET_PACKAGES '{globalPackagesFolder}'): {string.Join("; ", errors)}",
                        hint: cachedNote.Trim(),
                        nuGetPackagesPath: globalPackagesFolder);
                }

                throw new NavException(
                    "PACKAGE_NOT_FOUND",
                    $"Package '{packageId}@{version.ToNormalizedString()}' was not found in NUGET_PACKAGES ('{globalPackagesFolder}') or any configured NuGet source.{partialErrorsNote}",
                    hint: cachedNote.Trim(),
                    nuGetPackagesPath: globalPackagesFolder);
            }

            string extractedId = packageId;
            try
            {
                long totalExtractedBytes = 0;
                using var readStream = File.OpenRead(nupkgTempPath);
                using var archive = new ZipArchive(readStream, ZipArchiveMode.Read);

                string? readmeEntryPath = null;
                ZipArchiveEntry? nuspecEntry = null;
                var stagedLibRoot = Path.Combine(stagingDir, "lib");
                var stagedRefRoot = Path.Combine(stagingDir, "ref");

                foreach (var entry in archive.Entries)
                {
                    ct.ThrowIfCancellationRequested();
                    var normalizedEntry = entry.FullName.Replace('\\', '/').TrimStart('/');
                    if (string.IsNullOrEmpty(normalizedEntry) || normalizedEntry.EndsWith('/'))
                    {
                        continue;
                    }

                    if (normalizedEntry.Split('/').Any(seg => seg == ".."))
                    {
                        throw new InvalidOperationException($"Unsafe archive entry path '{entry.FullName}'.");
                    }

                    if (!normalizedEntry.Contains('/', StringComparison.Ordinal) &&
                        normalizedEntry.EndsWith(".nuspec", StringComparison.OrdinalIgnoreCase))
                    {
                        nuspecEntry = entry;
                        continue;
                    }

                    if (normalizedEntry.StartsWith("lib/", StringComparison.OrdinalIgnoreCase))
                    {
                        totalExtractedBytes = await ExtractEntrySafelyAsync(
                            entry, stagedLibRoot, normalizedEntry["lib/".Length..], totalExtractedBytes, ct: ct);
                    }
                    else if (normalizedEntry.StartsWith("ref/", StringComparison.OrdinalIgnoreCase))
                    {
                        totalExtractedBytes = await ExtractEntrySafelyAsync(
                            entry, stagedRefRoot, normalizedEntry["ref/".Length..], totalExtractedBytes, ct: ct);
                    }
                }

                if (nuspecEntry != null)
                {
                    var stagedNuspec = Path.Combine(stagingDir, "package.nuspec");
                    totalExtractedBytes = await ExtractStreamBoundedAsync(nuspecEntry, stagedNuspec, totalExtractedBytes, maxEntryBytes: MaxReadmeResponseBytes, ct);

                    using var nuspecStream = File.OpenRead(stagedNuspec);
                    var reader = new NuspecReader(nuspecStream);
                    var rawId = reader.GetId();
                    extractedId = !string.IsNullOrWhiteSpace(rawId) ? rawId : packageId;
                    readmeEntryPath = NormalizeArchiveRelativePath(reader.GetReadme());
                }

                ZipArchiveEntry? readmeEntry = null;
                if (!string.IsNullOrWhiteSpace(readmeEntryPath))
                {
                    readmeEntry = archive.Entries.FirstOrDefault(e =>
                        string.Equals(NormalizeArchiveRelativePath(e.FullName), readmeEntryPath, StringComparison.OrdinalIgnoreCase));
                }

                readmeEntry ??= archive.Entries.FirstOrDefault(e =>
                    string.Equals(NormalizeArchiveRelativePath(e.FullName), "readme.md", StringComparison.OrdinalIgnoreCase));

                if (readmeEntry != null)
                {
                    var stagedReadme = Path.Combine(stagingDir, "readme.md");
                    totalExtractedBytes = await ExtractStreamBoundedAsync(readmeEntry, stagedReadme, totalExtractedBytes, maxEntryBytes: MaxReadmeResponseBytes, ct);
                }
            }
            catch (NavException)
            {
                throw;
            }
            catch (Exception ex) when (ex is InvalidDataException or XmlException or PackagingException or InvalidOperationException or IOException or NotSupportedException or PathTooLongException)
            {
                throw new NavException(
                    "PACKAGE_CORRUPT",
                    $"Failed to extract NuGet package '{packageId}@{version.ToNormalizedString()}': {ex.Message}");
            }

            if (File.Exists(nupkgTempPath))
            {
                File.Delete(nupkgTempPath);
            }

            // Write .complete inside stagingDir BEFORE moving atomically into place
            await File.WriteAllTextAsync(Path.Combine(stagingDir, ".complete"), string.Empty, CancellationToken.None);

            Directory.CreateDirectory(Path.GetDirectoryName(csnavPkgDir)!);
            string? trashDir = null;
            if (Directory.Exists(csnavPkgDir))
            {
                trashDir = Path.Combine(packagesRoot, $"{idLower}.{verLower}.trash.{Guid.NewGuid():N}");
                await MoveDirectoryWithRetryAsync(csnavPkgDir, trashDir, ct);
            }

            try
            {
                await MoveDirectoryWithRetryAsync(stagingDir, csnavPkgDir, CancellationToken.None);
            }
            catch
            {
                if (trashDir != null && Directory.Exists(trashDir) && !Directory.Exists(csnavPkgDir))
                {
                    try
                    {
                        await MoveDirectoryWithRetryAsync(trashDir, csnavPkgDir, CancellationToken.None);
                    }
                    catch
                    {
                        // Best-effort rollback of original cached directory
                    }
                }
                throw;
            }

            if (trashDir != null && Directory.Exists(trashDir))
            {
                try
                {
                    Directory.Delete(trashDir, recursive: true);
                }
                catch
                {
                    // Best effort cleanup of replaced directory
                }
            }
            return (csnavPkgDir, true, extractedId);
        }
        finally
        {
            if (Directory.Exists(stagingDir))
            {
                try
                {
                    Directory.Delete(stagingDir, recursive: true);
                }
                catch
                {
                    // Best effort staging cleanup
                }
            }
        }
    }

    private static string? NormalizeArchiveRelativePath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return null;
        }

        var normalized = path.Replace('\\', '/').Trim().TrimStart('/');
        while (normalized.StartsWith("./", StringComparison.Ordinal))
        {
            normalized = normalized[2..];
        }
        return normalized;
    }

    private static async Task MoveDirectoryWithRetryAsync(string sourceDir, string destinationDir, CancellationToken ct)
    {
        for (int attempt = 0; attempt < 5; attempt++)
        {
            try
            {
                Directory.Move(sourceDir, destinationDir);
                return;
            }
            catch (Exception ex) when ((ex is IOException or UnauthorizedAccessException) && attempt < 4)
            {
                await Task.Delay(50, ct);
            }
        }

        Directory.Move(sourceDir, destinationDir);
    }

    private static async Task<long> ExtractEntrySafelyAsync(
        ZipArchiveEntry entry,
        string targetRoot,
        string normalizedRelativePath,
        long totalExtractedBytes,
        long? maxEntryBytes = null,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(normalizedRelativePath))
        {
            throw new InvalidOperationException($"Unsafe archive entry path '{entry.FullName}'.");
        }

        var fullRoot = Path.GetFullPath(targetRoot);
        if (!fullRoot.EndsWith(Path.DirectorySeparatorChar))
        {
            fullRoot += Path.DirectorySeparatorChar;
        }

        var relativeOsPath = normalizedRelativePath.Replace('/', Path.DirectorySeparatorChar);
        if (Path.IsPathRooted(relativeOsPath))
        {
            throw new InvalidOperationException($"Unsafe archive entry path '{entry.FullName}'.");
        }

        var destinationPath = Path.GetFullPath(Path.Combine(fullRoot, relativeOsPath));
        var pathComparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        if (!destinationPath.StartsWith(fullRoot, pathComparison))
        {
            throw new InvalidOperationException($"Unsafe archive entry path '{entry.FullName}'.");
        }

        Directory.CreateDirectory(Path.GetDirectoryName(destinationPath)!);
        return await ExtractStreamBoundedAsync(entry, destinationPath, totalExtractedBytes, maxEntryBytes, ct);
    }

    private static async Task<long> ExtractStreamBoundedAsync(
        ZipArchiveEntry entry,
        string destinationPath,
        long totalExtractedBytes,
        long? maxEntryBytes,
        CancellationToken ct)
    {
        using var src = entry.Open();
        using var dst = File.Create(destinationPath);
        var buffer = new byte[16 * 1024];
        long entryBytes = 0;
        int read;
        while ((read = await src.ReadAsync(buffer, ct)) > 0)
        {
            entryBytes += read;
            if (maxEntryBytes.HasValue && entryBytes > maxEntryBytes.Value)
            {
                throw new InvalidOperationException($"Package entry '{entry.FullName}' exceeds maximum allowed {maxEntryBytes.Value} bytes.");
            }

            totalExtractedBytes += read;
            if (totalExtractedBytes > MaxExtractedPackageBytes)
            {
                throw new InvalidOperationException($"Package uncompressed size exceeds maximum allowed {MaxExtractedPackageBytes} bytes.");
            }
            await dst.WriteAsync(buffer.AsMemory(0, read), ct);
        }

        return totalExtractedBytes;
    }

    private sealed class PackageSizeLimitExceededException(string message) : Exception(message);

    private sealed class BoundedWriteStream(Stream inner, long maxBytes) : Stream
    {
        private long _written;

        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => inner.CanWrite;
        public override long Length => inner.Length;
        public override long Position { get => inner.Position; set => throw new NotSupportedException(); }
        public override void Flush() => inner.Flush();
        public override Task FlushAsync(CancellationToken cancellationToken) => inner.FlushAsync(cancellationToken);
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => inner.SetLength(value);

        public override void Write(byte[] buffer, int offset, int count)
        {
            _written += count;
            if (_written > maxBytes)
            {
                throw new PackageSizeLimitExceededException($"Package download exceeds maximum allowed {maxBytes} bytes.");
            }
            inner.Write(buffer, offset, count);
        }

        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        {
            _written += count;
            if (_written > maxBytes)
            {
                throw new PackageSizeLimitExceededException($"Package download exceeds maximum allowed {maxBytes} bytes.");
            }
            return inner.WriteAsync(buffer, offset, count, cancellationToken);
        }

        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            _written += buffer.Length;
            if (_written > maxBytes)
            {
                throw new PackageSizeLimitExceededException($"Package download exceeds maximum allowed {maxBytes} bytes.");
            }
            return inner.WriteAsync(buffer, cancellationToken);
        }
    }

    private static async Task<IDisposable> AcquireFileLockAsync(string lockPath, TimeSpan timeout, CancellationToken ct)
    {
        var startTimestamp = Stopwatch.GetTimestamp();
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                return new FileStream(
                    lockPath,
                    FileMode.OpenOrCreate,
                    FileAccess.ReadWrite,
                    FileShare.None,
                    bufferSize: 1,
                    FileOptions.None);
            }
            catch (Exception ex) when (ex is DirectoryNotFoundException or PathTooLongException or UnauthorizedAccessException)
            {
                throw new NavException(
                    "NUGET_SOURCE_UNAVAILABLE",
                    $"Unable to acquire NuGet package cache lock '{lockPath}': {ex.Message}");
            }
            catch (IOException)
            {
            }

            if (Stopwatch.GetElapsedTime(startTimestamp) >= timeout)
            {
                throw new NavException(
                    "NUGET_CACHE_LOCK_TIMEOUT",
                    $"Timed out waiting for NuGet package cache lock '{lockPath}'.");
            }

            await Task.Delay(50, ct);
        }
    }
}
