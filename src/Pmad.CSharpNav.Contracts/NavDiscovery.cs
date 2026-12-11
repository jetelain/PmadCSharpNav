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
            return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "PmadCSharpNav");
        }

        var xdgStateHome = Environment.GetEnvironmentVariable("XDG_STATE_HOME");
        if (!string.IsNullOrWhiteSpace(xdgStateHome))
        {
            return Path.Combine(Path.GetFullPath(xdgStateHome.Trim()), "PmadCSharpNav");
        }

        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        return Path.Combine(home, ".local", "state", "PmadCSharpNav");
    }

    private static string EnsureWritableDirectory(string preferredDir, string fallbackSubfolder)
    {
        try
        {
            Directory.CreateDirectory(preferredDir);
            var probePath = Path.Combine(preferredDir, $".write-probe-{Environment.ProcessId}-{Guid.NewGuid():N}");
            using (File.Create(probePath, 1, FileOptions.DeleteOnClose))
            {
            }
            return preferredDir;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            var rootName = OperatingSystem.IsWindows()
                ? "PmadCSharpNav"
                : $"PmadCSharpNav-{SanitizeUserName(Environment.UserName)}";
            var fallbackRoot = Path.Combine(Path.GetTempPath(), rootName);
            var fallback = Path.Combine(fallbackRoot, fallbackSubfolder);
            Directory.CreateDirectory(fallback);
            if (!OperatingSystem.IsWindows())
            {
                try
                {
                    File.SetUnixFileMode(fallbackRoot, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
                    File.SetUnixFileMode(fallback, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
                }
                catch
                {
                    // Best effort permission restriction
                }
            }
            return fallback;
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
        await File.WriteAllTextAsync(filePath, json, ct);

        if (!OperatingSystem.IsWindows())
        {
            try
            {
                File.SetUnixFileMode(filePath, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            }
            catch
            {
                // Best effort permission restriction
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
