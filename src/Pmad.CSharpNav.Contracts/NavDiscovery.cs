using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Pmad.CSharpNav.Contracts;

public sealed record DiscoveryInfo(
    int Version,
    int Pid,
    int Port,
    string Token,
    string SolutionPath,
    DateTimeOffset StartedAt);

public sealed record ServerStartResponse(
    int Version,
    int Pid,
    int Port,
    string Token,
    string SolutionPath,
    DateTimeOffset StartedAt,
    string Url);

public static class NavDiscovery
{
    private static readonly ConcurrentDictionary<(string Preferred, string Subfolder), string> s_writableDirectoryCache = new();

    public static bool IsStandalone(string? solutionPath) =>
        string.Equals(solutionPath, NavConstants.StandaloneSolutionSentinel, StringComparison.Ordinal);

    public static string ComputeSolutionHash(string solutionPath)
    {
        var normalized = IsStandalone(solutionPath)
            ? NavConstants.StandaloneSolutionSentinel
            : Path.GetFullPath(solutionPath).Replace('\\', '/').TrimEnd('/').ToLowerInvariant();
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(normalized));
        return Convert.ToHexString(bytes)[..16].ToLowerInvariant();
    }

    internal static string? GetBaseDataDirectory() =>
        GetBaseDataDirectory(
            OperatingSystem.IsWindows(),
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            Environment.GetEnvironmentVariable("XDG_STATE_HOME"),
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile));

    internal static string? GetBaseDataDirectory(bool isWindows, string? localAppData, string? xdgStateHome, string? userProfile)
    {
        if (isWindows)
        {
            return !string.IsNullOrWhiteSpace(localAppData)
                ? Path.Combine(localAppData, "PmadCSharpNav")
                : null;
        }

        if (TryNormalizeRootedPath(xdgStateHome, out var normalizedStateHome))
        {
            return Path.Combine(normalizedStateHome, "PmadCSharpNav");
        }

        if (!string.IsNullOrWhiteSpace(userProfile))
        {
            return Path.Combine(userProfile, ".local", "state", "PmadCSharpNav");
        }

        return null;
    }

    private static bool TryNormalizeRootedPath(string? rawPath, out string fullPath)
    {
        fullPath = string.Empty;
        if (string.IsNullOrWhiteSpace(rawPath))
        {
            return false;
        }

        var trimmed = rawPath.Trim();
        try
        {
            if (!Path.IsPathRooted(trimmed))
            {
                return false;
            }

            fullPath = Path.GetFullPath(trimmed);
            return true;
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return false;
        }
    }

    private static string EnsureWritableDirectory(string? preferredDir, string fallbackSubfolder, bool restrictUnixPermissions = false)
    {
        var cacheKey = (preferredDir ?? string.Empty, fallbackSubfolder);
        if (s_writableDirectoryCache.TryGetValue(cacheKey, out var cachedDir) && Directory.Exists(cachedDir))
        {
            return cachedDir;
        }

        string resolved;
        if (!string.IsNullOrWhiteSpace(preferredDir) && TryProbeWritableDirectory(preferredDir))
        {
            if (restrictUnixPermissions)
            {
                TryRestrictUnixDirectoryPermissions(preferredDir);
            }
            resolved = preferredDir;
        }
        else
        {
            resolved = ResolveFallbackWritableDirectory(fallbackSubfolder);
        }

        s_writableDirectoryCache[cacheKey] = resolved;
        return resolved;
    }

    private static bool TryProbeExistingWritableDirectory(string dir)
    {
        try
        {
            var probePath = Path.Combine(dir, $".write-probe-{Environment.ProcessId}-{Guid.NewGuid():N}");
            using (File.Create(probePath, 1, FileOptions.DeleteOnClose))
            {
            }
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static bool TryProbeWritableDirectory(string dir)
    {
        try
        {
            Directory.CreateDirectory(dir);
            return TryProbeExistingWritableDirectory(dir);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static bool CanCreateDirectoryWithoutFallback(string targetDir)
    {
        try
        {
            var current = Path.GetFullPath(targetDir);
            while (!string.IsNullOrEmpty(current))
            {
                if (Directory.Exists(current))
                {
                    return TryProbeExistingWritableDirectory(current);
                }

                current = Path.GetDirectoryName(current);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException or PathTooLongException)
        {
        }

        return false;
    }

    private static string ResolveFallbackWritableDirectory(string fallbackSubfolder)
    {
        if (!OperatingSystem.IsWindows())
        {
            var xdgRuntimeDir = Environment.GetEnvironmentVariable("XDG_RUNTIME_DIR");
            if (TryNormalizeRootedPath(xdgRuntimeDir, out var normalizedRuntimeDir))
            {
                var runtimeRoot = Path.Combine(normalizedRuntimeDir, "PmadCSharpNav");
                var runtimeSubdir = Path.Combine(runtimeRoot, fallbackSubfolder);
                if (!IsSymlinkOrReparsePoint(runtimeRoot) &&
                    !IsSymlinkOrReparsePoint(runtimeSubdir) &&
                    TryProbeWritableDirectory(runtimeSubdir))
                {
                    TryRestrictUnixDirectoryPermissions(runtimeRoot);
                    TryRestrictUnixDirectoryPermissions(runtimeSubdir);
                    return runtimeSubdir;
                }
            }
        }

        var rootName = OperatingSystem.IsWindows()
            ? "PmadCSharpNav"
            : $"PmadCSharpNav-{SanitizeUserName(Environment.UserName)}";
        var fallbackRoot = Path.Combine(Path.GetTempPath(), rootName);
        if (!OperatingSystem.IsWindows() && Directory.Exists(fallbackRoot))
        {
            if (IsSymlinkOrReparsePoint(fallbackRoot))
            {
                throw new UnauthorizedAccessException(
                    $"Refusing to use symlinked temporary state directory '{fallbackRoot}'.");
            }
        }

        var fallback = Path.Combine(fallbackRoot, fallbackSubfolder);
        if (!OperatingSystem.IsWindows() && Directory.Exists(fallback) && IsSymlinkOrReparsePoint(fallback))
        {
            throw new UnauthorizedAccessException(
                $"Refusing to use symlinked temporary state directory '{fallback}'.");
        }

        Directory.CreateDirectory(fallback);
        if (!OperatingSystem.IsWindows())
        {
            EnsurePrivateUnixDirectory(fallbackRoot);
            EnsurePrivateUnixDirectory(fallback);
        }
        return fallback;
    }

    private static bool IsSymlinkOrReparsePoint(string path)
    {
        try
        {
            if (!Directory.Exists(path))
            {
                return false;
            }

            var info = new DirectoryInfo(path);
            return info.LinkTarget != null || (info.Attributes & FileAttributes.ReparsePoint) != 0;
        }
        catch
        {
            return true;
        }
    }

    private static void EnsurePrivateUnixDirectory(string directory)
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        if (IsSymlinkOrReparsePoint(directory))
        {
            throw new UnauthorizedAccessException($"Refusing to use symlinked directory '{directory}'.");
        }

        // File.SetUnixFileMode fails with UnauthorizedAccessException/IOException if owned by another user
        File.SetUnixFileMode(directory, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
    }

    private static void TryRestrictUnixDirectoryPermissions(string directory)
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        try
        {
            if (!IsSymlinkOrReparsePoint(directory))
            {
                File.SetUnixFileMode(directory, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            }
        }
        catch
        {
            // Best effort permission restriction
        }
    }

    private static string SanitizeUserName(string? userName)
    {
        if (string.IsNullOrWhiteSpace(userName))
        {
            return "user";
        }

        var sb = new StringBuilder(userName.Length);
        foreach (var ch in userName)
        {
            sb.Append(char.IsLetterOrDigit(ch) || ch is '-' or '_' ? ch : '_');
        }
        return sb.Length > 0 ? sb.ToString() : "user";
    }

    public static string GetServersDirectory()
    {
        var baseDir = GetBaseDataDirectory();
        var serversDir = baseDir != null ? Path.Combine(baseDir, "servers") : null;
        return EnsureWritableDirectory(serversDir, "servers", restrictUnixPermissions: true);
    }

    public static string GetLogsDirectory()
    {
        var baseDir = GetBaseDataDirectory();
        var logsDir = baseDir != null ? Path.Combine(baseDir, "logs") : null;
        return EnsureWritableDirectory(logsDir, "logs", restrictUnixPermissions: true);
    }

    private static string? GetPreferredPackagesDirectoryPath()
    {
        var envOverride = Environment.GetEnvironmentVariable("CSNAV_PACKAGES_DIR");
        if (!string.IsNullOrWhiteSpace(envOverride))
        {
            try
            {
                return Path.GetFullPath(envOverride.Trim());
            }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
            {
                // Fall back to default data directory when override is syntactically invalid
            }
        }

        var baseDir = GetBaseDataDirectory();
        return baseDir != null ? Path.Combine(baseDir, "packages") : null;
    }

    public static string GetPackagesDirectoryPath()
    {
        var preferred = GetPreferredPackagesDirectoryPath();
        if (preferred != null)
        {
            return preferred;
        }

        if (!OperatingSystem.IsWindows())
        {
            var xdgRuntimeDir = Environment.GetEnvironmentVariable("XDG_RUNTIME_DIR");
            if (TryNormalizeRootedPath(xdgRuntimeDir, out var normalizedRuntimeDir))
            {
                return Path.Combine(normalizedRuntimeDir, "PmadCSharpNav", "packages");
            }
        }

        var rootName = OperatingSystem.IsWindows()
            ? "PmadCSharpNav"
            : $"PmadCSharpNav-{SanitizeUserName(Environment.UserName)}";
        return Path.Combine(Path.GetTempPath(), rootName, "packages");
    }

    public static string GetPackagesDirectory()
    {
        return EnsureWritableDirectory(GetPreferredPackagesDirectoryPath(), "packages");
    }

    public static IReadOnlyList<string> GetCandidatePackagesDirectories()
    {
        var list = new List<string>();
        var comparer = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
        var seen = new HashSet<string>(comparer);

        void AddCandidate(string path)
        {
            try
            {
                var full = Path.GetFullPath(path);
                if (seen.Add(full))
                {
                    list.Add(full);
                }
            }
            catch
            {
            }
        }

        AddCandidate(GetPackagesDirectoryPath());

        if (!OperatingSystem.IsWindows())
        {
            var xdgRuntimeDir = Environment.GetEnvironmentVariable("XDG_RUNTIME_DIR");
            if (TryNormalizeRootedPath(xdgRuntimeDir, out var normalizedRuntimeDir))
            {
                AddCandidate(Path.Combine(normalizedRuntimeDir, "PmadCSharpNav", "packages"));
            }
        }

        var rootName = OperatingSystem.IsWindows()
            ? "PmadCSharpNav"
            : $"PmadCSharpNav-{SanitizeUserName(Environment.UserName)}";
        AddCandidate(Path.Combine(Path.GetTempPath(), rootName, "packages"));

        return list;
    }

    public static string? FindExistingPackagesDirectory()
    {
        var candidates = GetCandidatePackagesDirectories();
        if (candidates.Count == 0)
        {
            return null;
        }

        var preferred = candidates[0];
        if (Directory.Exists(preferred))
        {
            if (TryProbeExistingWritableDirectory(preferred))
            {
                return preferred;
            }
        }
        else if (CanCreateDirectoryWithoutFallback(preferred))
        {
            return null;
        }

        foreach (var dir in candidates.Skip(1))
        {
            if (Directory.Exists(dir))
            {
                return dir;
            }
        }

        return null;
    }

    public static string GetDiscoveryFilePath(string solutionPath)
    {
        var hash = ComputeSolutionHash(solutionPath);
        return Path.Combine(GetServersDirectory(), $"{hash}.json");
    }

    public static string GetLockFilePath(string solutionPath)
    {
        var hash = ComputeSolutionHash(solutionPath);
        return Path.Combine(GetServersDirectory(), $"{hash}.lock");
    }

    public static string GetLogFilePath(string solutionPath)
    {
        var hash = ComputeSolutionHash(solutionPath);
        return Path.Combine(GetLogsDirectory(), $"{hash}.log");
    }

    public static async Task WriteDiscoveryFileAsync(string solutionPath, int port, string token, CancellationToken ct = default)
    {
        var filePath = GetDiscoveryFilePath(solutionPath);
        var info = new DiscoveryInfo(
            Version: NavConstants.CurrentContractVersion,
            Pid: Environment.ProcessId,
            Port: port,
            Token: token,
            SolutionPath: IsStandalone(solutionPath) ? NavConstants.StandaloneSolutionSentinel : Path.GetFullPath(solutionPath),
            StartedAt: DateTimeOffset.UtcNow);

        var json = JsonSerializer.Serialize(info, NavJsonSerializer.IndentedOptions);
        var tempPath = $"{filePath}.{Environment.ProcessId}.{Guid.NewGuid():N}.tmp";
        var streamOptions = new FileStreamOptions
        {
            Mode = FileMode.CreateNew,
            Access = FileAccess.Write,
            Share = FileShare.None
        };
        if (!OperatingSystem.IsWindows())
        {
            streamOptions.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        }

        try
        {
            await using (var fs = new FileStream(tempPath, streamOptions))
            await using (var writer = new StreamWriter(fs, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false)))
            {
                await writer.WriteAsync(json.AsMemory(), ct);
                await writer.FlushAsync(ct);
            }

            File.Move(tempPath, filePath, overwrite: true);
        }
        finally
        {
            try
            {
                if (File.Exists(tempPath))
                {
                    File.Delete(tempPath);
                }
            }
            catch
            {
                // Best effort temp cleanup
            }
        }
    }

    public static void DeleteDiscoveryFile(string solutionPath, int? expectedPid = null)
    {
        try
        {
            var filePath = GetDiscoveryFilePath(solutionPath);
            if (!File.Exists(filePath))
            {
                return;
            }

            if (expectedPid.HasValue)
            {
                try
                {
                    var json = File.ReadAllText(filePath);
                    var info = JsonSerializer.Deserialize<DiscoveryInfo>(json, NavJsonSerializer.Options);
                    if (info != null && info.Pid != expectedPid.Value)
                    {
                        return;
                    }
                }
                catch
                {
                    // If unreadable/corrupt, proceed with deletion
                }
            }

            File.Delete(filePath);
        }
        catch
        {
            // Best effort cleanup
        }
    }

    public static async Task<DiscoveryInfo?> ReadDiscoveryFileAsync(string solutionPath, CancellationToken ct = default)
    {
        var filePath = GetDiscoveryFilePath(solutionPath);
        if (!File.Exists(filePath)) return null;

        try
        {
            var json = await File.ReadAllTextAsync(filePath, ct);
            return JsonSerializer.Deserialize<DiscoveryInfo>(json, NavJsonSerializer.Options);
        }
        catch
        {
            return null;
        }
    }
}
