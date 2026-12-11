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

    private static string GetBaseDataDirectory()
    {
        if (OperatingSystem.IsWindows())
        {
            var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            if (!string.IsNullOrWhiteSpace(localAppData))
            {
                return Path.Combine(localAppData, "PmadCSharpNav");
            }

            return Path.Combine(Path.GetTempPath(), "PmadCSharpNav");
        }

        var xdgStateHome = Environment.GetEnvironmentVariable("XDG_STATE_HOME");
        if (!string.IsNullOrWhiteSpace(xdgStateHome))
        {
            return Path.Combine(Path.GetFullPath(xdgStateHome.Trim()), "PmadCSharpNav");
        }

        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (!string.IsNullOrWhiteSpace(home))
        {
            return Path.Combine(home, ".local", "state", "PmadCSharpNav");
        }

        return Path.Combine(Path.GetTempPath(), $"PmadCSharpNav-{SanitizeUserName(Environment.UserName)}");
    }

    private static string EnsureWritableDirectory(string preferredDir, string fallbackSubfolder)
    {
        var cacheKey = (preferredDir, fallbackSubfolder);
        if (s_writableDirectoryCache.TryGetValue(cacheKey, out var cachedDir) && Directory.Exists(cachedDir))
        {
            return cachedDir;
        }

        string resolved;
        if (TryProbeWritableDirectory(preferredDir))
        {
            resolved = preferredDir;
        }
        else
        {
            resolved = ResolveFallbackWritableDirectory(fallbackSubfolder);
        }

        s_writableDirectoryCache[cacheKey] = resolved;
        return resolved;
    }

    private static bool TryProbeWritableDirectory(string dir)
    {
        try
        {
            Directory.CreateDirectory(dir);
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

    private static string ResolveFallbackWritableDirectory(string fallbackSubfolder)
    {
        if (!OperatingSystem.IsWindows())
        {
            var xdgRuntimeDir = Environment.GetEnvironmentVariable("XDG_RUNTIME_DIR");
            if (!string.IsNullOrWhiteSpace(xdgRuntimeDir))
            {
                var runtimeRoot = Path.Combine(Path.GetFullPath(xdgRuntimeDir.Trim()), "PmadCSharpNav");
                var runtimeSubdir = Path.Combine(runtimeRoot, fallbackSubfolder);
                if (TryProbeWritableDirectory(runtimeSubdir))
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
            try
            {
                if (new DirectoryInfo(fallbackRoot).LinkTarget != null)
                {
                    fallbackRoot = Path.Combine(Path.GetTempPath(), $"{rootName}-{Environment.ProcessId}");
                }
            }
            catch
            {
                // Ignore link inspection failure
            }
        }

        var fallback = Path.Combine(fallbackRoot, fallbackSubfolder);
        Directory.CreateDirectory(fallback);
        TryRestrictUnixDirectoryPermissions(fallbackRoot);
        TryRestrictUnixDirectoryPermissions(fallback);
        return fallback;
    }

    private static void TryRestrictUnixDirectoryPermissions(string directory)
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        try
        {
            File.SetUnixFileMode(directory, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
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
        var serversDir = Path.Combine(GetBaseDataDirectory(), "servers");
        return EnsureWritableDirectory(serversDir, "servers");
    }

    public static string GetLogsDirectory()
    {
        var logsDir = Path.Combine(GetBaseDataDirectory(), "logs");
        return EnsureWritableDirectory(logsDir, "logs");
    }

    public static string GetPackagesDirectoryPath()
    {
        var envOverride = Environment.GetEnvironmentVariable("CSNAV_PACKAGES_DIR");
        return !string.IsNullOrWhiteSpace(envOverride)
            ? Path.GetFullPath(envOverride.Trim())
            : Path.Combine(GetBaseDataDirectory(), "packages");
    }

    public static string GetPackagesDirectory()
    {
        return EnsureWritableDirectory(GetPackagesDirectoryPath(), "packages");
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
