using System.Diagnostics;
using System.Net.Http.Headers;
using System.Text;
using Pmad.CSharpNav.Contracts;

namespace Pmad.CSharpNav.Cli.Client;

public sealed class NavDaemonClient : IDisposable
{
    private static readonly object s_processStartLock = new();
    private static readonly TimeSpan s_pingTimeout = TimeSpan.FromSeconds(3);
    private static readonly TimeSpan s_requestTimeout = TimeSpan.FromSeconds(105);
    private static readonly TimeSpan s_reloadTimeout = TimeSpan.FromSeconds(135);
    private readonly HttpClient _httpClient = new() { Timeout = Timeout.InfiniteTimeSpan };
    private bool _isDisposed;

    public static string NormalizeSolutionPath(string solutionPath) =>
        NavDiscovery.IsStandalone(solutionPath)
            ? NavConstants.StandaloneSolutionSentinel
            : Path.GetFullPath(solutionPath);

    public static string ResolveSolutionPath(string? specifiedPath, bool allowStandalone = false)
    {
        if (!string.IsNullOrWhiteSpace(specifiedPath))
        {
            if (NavDiscovery.IsStandalone(specifiedPath.Trim()))
            {
                if (!allowStandalone)
                {
                    throw new InvalidOperationException("This command requires a C# solution or project (.slnx, .sln, or .csproj).");
                }
                return NavConstants.StandaloneSolutionSentinel;
            }

            var fullPath = Path.GetFullPath(specifiedPath);
            if (File.Exists(fullPath) || Directory.Exists(fullPath))
            {
                if (Directory.Exists(fullPath))
                {
                    var found = FindSolutionInDir(fullPath);
                    if (found != null) return found;
                    throw new FileNotFoundException($"No .slnx, .sln, or .csproj found in directory: {specifiedPath}");
                }
                return fullPath;
            }
            throw new FileNotFoundException($"Specified solution or project file not found: {specifiedPath}");
        }

        // Walk up from current working directory
        var current = new DirectoryInfo(Directory.GetCurrentDirectory());
        while (current != null)
        {
            var found = FindSolutionInDir(current.FullName);
            if (found != null) return found;
            current = current.Parent;
        }

        if (allowStandalone)
        {
            return NavConstants.StandaloneSolutionSentinel;
        }

        throw new FileNotFoundException("No .slnx, .sln, or .csproj found in current or parent directories.");
    }

    private static string? FindSolutionInDir(string dir)
    {
        return Directory.GetFiles(dir, "*.slnx").OrderBy(p => p, StringComparer.OrdinalIgnoreCase).FirstOrDefault()
            ?? Directory.GetFiles(dir, "*.sln").OrderBy(p => p, StringComparer.OrdinalIgnoreCase).FirstOrDefault()
            ?? Directory.GetFiles(dir, "*.csproj").OrderBy(p => p, StringComparer.OrdinalIgnoreCase).FirstOrDefault();
    }

    public Task<DiscoveryInfo> EnsureDaemonRunningAsync(string solutionPath, CancellationToken ct = default)
        => EnsureDaemonRunningAsync(solutionPath, Console.Error, allowWmi: true, ct);

    public Task<DiscoveryInfo> EnsureDaemonRunningAsync(string solutionPath, TextWriter? progress, CancellationToken ct = default)
        => EnsureDaemonRunningAsync(solutionPath, progress, allowWmi: true, ct);

    internal async Task<DiscoveryInfo> EnsureDaemonRunningAsync(
        string solutionPath,
        TextWriter? progress,
        bool allowWmi,
        CancellationToken ct = default)
    {
        var fullPath = NormalizeSolutionPath(solutionPath);

        // Fast path: if daemon is already running and healthy, avoid taking the lock
        var existing = await NavDiscovery.ReadDiscoveryFileAsync(fullPath, ct);
        if (existing != null &&
            existing.Version == NavConstants.CurrentContractVersion &&
            IsProcessAlive(existing.Pid) &&
            await PingHealthAsync(existing, ct))
        {
            return existing;
        }

        // Slow path: acquire cross-process solution lock
        using var fileLock = await AcquireSolutionLockAsync(fullPath, TimeSpan.FromSeconds(15), ct);

        // Re-check after acquiring the lock in case another process already started the daemon
        var info = await NavDiscovery.ReadDiscoveryFileAsync(fullPath, ct);
        if (info != null)
        {
            if (info.Version != NavConstants.CurrentContractVersion)
            {
                if (progress != null)
                {
                    await progress.WriteLineAsync($"[csnav] Daemon contract version mismatch (expected {NavConstants.CurrentContractVersion}, found {info.Version}). Restarting daemon...");
                }
                await StopDaemonUnlockedAsync(fullPath, ct);
                info = null;
            }
            else if (IsProcessAlive(info.Pid))
            {
                if (await PingHealthAsync(info, ct))
                {
                    return info;
                }

                await StopDaemonUnlockedAsync(fullPath, ct);
            }
        }

        // Stale or dead daemon, clean up and start a new one
        NavDiscovery.DeleteDiscoveryFile(fullPath);

        if (progress != null)
        {
            var targetLabel = NavDiscovery.IsStandalone(fullPath) ? "standalone mode" : Path.GetFileName(fullPath);
            await progress.WriteLineAsync($"[csnav] Starting background daemon for {targetLabel}...");
        }
        using var serverProcess = StartBackgroundServer(fullPath, allowWmi, out var hasRedirectedError);
        var stderrBuffer = new StringBuilder();
        CancellationTokenSource? stderrDrainCts = null;
        Task? stderrDrainTask = null;
        if (serverProcess != null && hasRedirectedError)
        {
            stderrDrainCts = new CancellationTokenSource();
            stderrDrainTask = DrainStandardErrorAsync(serverProcess, stderrBuffer, stderrDrainCts.Token);
        }

        try
        {
            // Poll health endpoint
            var stopwatch = Stopwatch.StartNew();
            while (stopwatch.Elapsed < TimeSpan.FromSeconds(20))
            {
                await Task.Delay(250, ct);

                if (serverProcess != null && HasProcessExited(serverProcess))
                {
                    if (stderrDrainTask != null)
                    {
                        try
                        {
                            await stderrDrainTask.WaitAsync(TimeSpan.FromSeconds(2), ct);
                        }
                        catch (OperationCanceledException) when (ct.IsCancellationRequested)
                        {
                            throw;
                        }
                        catch
                        {
                        }
                    }

                    string? errorDetail;
                    lock (stderrBuffer)
                    {
                        errorDetail = stderrBuffer.Length > 0 ? stderrBuffer.ToString().Trim() : null;
                    }
                    var hasExitCode = TryGetExitCode(serverProcess, out var exitCode);

                    if (!string.IsNullOrWhiteSpace(errorDetail))
                    {
                        throw new InvalidOperationException(
                            hasExitCode
                                ? $"csnav daemon exited prematurely with code {exitCode}: {errorDetail}"
                                : $"csnav daemon exited prematurely: {errorDetail}");
                    }

                    throw new InvalidOperationException(
                        hasExitCode
                            ? $"csnav daemon exited prematurely with code {exitCode}."
                            : "csnav daemon exited prematurely.");
                }

                info = await NavDiscovery.ReadDiscoveryFileAsync(fullPath, ct);
                if (info != null &&
                    info.Version == NavConstants.CurrentContractVersion &&
                    (serverProcess == null || (TryGetProcessId(serverProcess, out var expectedPid) && info.Pid == expectedPid)) &&
                    await PingHealthAsync(info, ct))
                {
                    if (progress != null)
                    {
                        await progress.WriteLineAsync($"[csnav] Daemon ready on port {info.Port}.");
                    }
                    return info;
                }
            }

            throw new TimeoutException("Failed to communicate with csnav daemon within 20 seconds.");
        }
        finally
        {
            if (stderrDrainCts != null)
            {
                try
                {
                    await stderrDrainCts.CancelAsync();
                }
                catch
                {
                }
            }

            if (serverProcess != null && hasRedirectedError)
            {
                try
                {
                    serverProcess.StandardError.Close();
                }
                catch
                {
                }
            }

            if (stderrDrainTask != null)
            {
                try
                {
                    await stderrDrainTask.WaitAsync(TimeSpan.FromMilliseconds(200), CancellationToken.None);
                }
                catch
                {
                }
            }

            stderrDrainCts?.Dispose();
        }
    }

    public Task<DiscoveryInfo> EnsureStartedAsync(string solutionPath, CancellationToken ct = default)
        => EnsureDaemonRunningAsync(solutionPath, Console.Error, ct);

    public Task<DiscoveryInfo> EnsureStartedAsync(string solutionPath, TextWriter? progress, CancellationToken ct = default)
        => EnsureDaemonRunningAsync(solutionPath, progress, ct);

    public Task<DiscoveryInfo> EnsureStartedWithInfoAsync(string solutionPath, CancellationToken ct = default)
        => EnsureDaemonRunningAsync(solutionPath, Console.Error, ct);

    public Task<DiscoveryInfo> EnsureStartedWithInfoAsync(string solutionPath, TextWriter? progress, CancellationToken ct = default)
        => EnsureDaemonRunningAsync(solutionPath, progress, ct);

    private static async Task<IDisposable> AcquireSolutionLockAsync(string solutionPath, TimeSpan timeout, CancellationToken ct)
    {
        var lockFilePath = NavDiscovery.GetLockFilePath(solutionPath);
        var stopwatch = Stopwatch.StartNew();

        while (true)
        {
            ct.ThrowIfCancellationRequested();

            try
            {
                return new FileStream(
                    lockFilePath,
                    FileMode.OpenOrCreate,
                    FileAccess.ReadWrite,
                    FileShare.None,
                    bufferSize: 1,
                    FileOptions.None);
            }
            catch (IOException)
            {
                // File is locked by another process
            }
            catch (UnauthorizedAccessException)
            {
                // File sharing conflict or lock transition
            }

            if (stopwatch.Elapsed >= timeout)
            {
                throw new TimeoutException($"Failed to acquire daemon startup lock for {solutionPath} within {timeout.TotalSeconds} seconds.");
            }

            await Task.Delay(50, ct);
        }
    }

    public async Task<TResponse> PostAsync<TRequest, TResponse>(
        string solutionPath,
        string endpoint,
        TRequest request,
        CancellationToken ct = default)
    {
        var discovery = await EnsureDaemonRunningAsync(solutionPath, ct);
        var url = $"http://127.0.0.1:{discovery.Port}{endpoint}";

        var requestJson = NavJsonSerializer.Serialize(request);
        using var httpRequest = new HttpRequestMessage(HttpMethod.Post, url)
        {
            Content = new StringContent(requestJson, Encoding.UTF8, "application/json")
        };
        httpRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", discovery.Token);

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(s_requestTimeout);
        using var response = await _httpClient.SendAsync(httpRequest, timeoutCts.Token);
        var responseContent = await response.Content.ReadAsStringAsync(timeoutCts.Token);

        if (!response.IsSuccessStatusCode)
        {
            ThrowResponseError(response.StatusCode, responseContent);
        }

        var result = NavJsonSerializer.Deserialize<TResponse>(responseContent);
        if (result == null)
        {
            throw new InvalidOperationException("Failed to deserialize server response.");
        }

        return result;
    }

    public async Task<TResponse> GetAsync<TResponse>(
        string solutionPath,
        string endpoint,
        CancellationToken ct = default)
    {
        var discovery = await EnsureDaemonRunningAsync(solutionPath, ct);
        return await GetAsync<TResponse>(discovery, endpoint, ct);
    }

    public async Task<TResponse> GetAsync<TResponse>(
        DiscoveryInfo discovery,
        string endpoint,
        CancellationToken ct = default)
    {
        var url = $"http://127.0.0.1:{discovery.Port}{endpoint}";

        using var httpRequest = new HttpRequestMessage(HttpMethod.Get, url);
        httpRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", discovery.Token);

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(s_requestTimeout);
        using var response = await _httpClient.SendAsync(httpRequest, timeoutCts.Token);
        var responseContent = await response.Content.ReadAsStringAsync(timeoutCts.Token);

        if (!response.IsSuccessStatusCode)
        {
            ThrowResponseError(response.StatusCode, responseContent);
        }

        var result = NavJsonSerializer.Deserialize<TResponse>(responseContent);
        if (result == null)
        {
            throw new InvalidOperationException("Failed to deserialize server response.");
        }

        return result;
    }

    internal static void ThrowResponseError(System.Net.HttpStatusCode statusCode, string responseContent)
    {
        ErrorResponse? err = null;
        if (!string.IsNullOrWhiteSpace(responseContent))
        {
            try
            {
                err = NavJsonSerializer.Deserialize<ErrorResponse>(responseContent);
            }
            catch (System.Text.Json.JsonException)
            {
                // Non-JSON error response (e.g. plain-text 401/403/404)
            }
        }

        if (err != null && (!string.IsNullOrWhiteSpace(err.Code) || !string.IsNullOrWhiteSpace(err.Error) || !string.IsNullOrWhiteSpace(err.Message)))
        {
            var code = !string.IsNullOrWhiteSpace(err.Code)
                ? err.Code
                : (!string.IsNullOrWhiteSpace(err.Error) ? err.Error : $"HTTP_{(int)statusCode}");
            var message = !string.IsNullOrWhiteSpace(err.Message)
                ? err.Message
                : (!string.IsNullOrWhiteSpace(err.Details) ? err.Details : $"Server responded with {(int)statusCode}.");
            throw new NavClientException(code, message, err.Candidates, err.Hint, err.WorkspaceRestored, err.NuGetPackagesPath);
        }

        throw new HttpRequestException($"Server responded with {(int)statusCode}: {responseContent}");
    }

    public async Task<DiscoveryInfo?> GetRunningDiscoveryAsync(string solutionPath, CancellationToken ct = default)
    {
        var fullPath = NormalizeSolutionPath(solutionPath);
        var info = await NavDiscovery.ReadDiscoveryFileAsync(fullPath, ct);
        if (info != null &&
            info.Version == NavConstants.CurrentContractVersion &&
            IsProcessAlive(info.Pid) &&
            await PingHealthAsync(info, ct))
        {
            return info;
        }
        return null;
    }

    public async Task<bool> StopDaemonAsync(string solutionPath, CancellationToken ct = default)
    {
        var fullPath = NormalizeSolutionPath(solutionPath);
        using var fileLock = await AcquireSolutionLockAsync(fullPath, TimeSpan.FromSeconds(15), ct);
        return await StopDaemonUnlockedAsync(fullPath, ct);
    }

    private async Task<bool> StopDaemonUnlockedAsync(string fullPath, CancellationToken ct)
    {
        var info = await NavDiscovery.ReadDiscoveryFileAsync(fullPath, ct);
        if (info == null)
        {
            return false;
        }

        if (!IsProcessAlive(info.Pid))
        {
            NavDiscovery.DeleteDiscoveryFile(fullPath, info.Pid);
            return false;
        }

        if (!await PingHealthAsync(info, ct))
        {
            if (!IsLikelyDaemonProcess(info.Pid, info.StartedAt))
            {
                NavDiscovery.DeleteDiscoveryFile(fullPath, info.Pid);
                return false;
            }

            TryKillProcess(info.Pid);
            NavDiscovery.DeleteDiscoveryFile(fullPath, info.Pid);
            return true;
        }

        try
        {
            using var httpRequest = new HttpRequestMessage(HttpMethod.Post, $"http://127.0.0.1:{info.Port}/api/shutdown");
            httpRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", info.Token);
            using var shutdownCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            shutdownCts.CancelAfter(s_pingTimeout);
            await _httpClient.SendAsync(httpRequest, shutdownCts.Token);
        }
        catch
        {
            // Ignore error if process shuts down abruptly
        }

        var waitSw = Stopwatch.StartNew();
        while (waitSw.Elapsed < TimeSpan.FromSeconds(5) && IsProcessAlive(info.Pid))
        {
            try
            {
                await Task.Delay(50, ct);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }

        if (IsProcessAlive(info.Pid))
        {
            TryKillProcess(info.Pid);
        }

        NavDiscovery.DeleteDiscoveryFile(fullPath, info.Pid);
        return true;
    }

    internal static bool IsLikelyDaemonProcess(int pid, DateTimeOffset discoveryStartedAt)
    {
        if (pid <= 0)
        {
            return false;
        }

        try
        {
            using var proc = Process.GetProcessById(pid);
            if (proc.HasExited)
            {
                return false;
            }

            var name = proc.ProcessName;
            if (!string.Equals(name, "dotnet", StringComparison.OrdinalIgnoreCase) &&
                !string.Equals(name, "Pmad.CSharpNav.Server", StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            var startUtc = proc.StartTime.ToUniversalTime();
            var startedUtc = discoveryStartedAt.UtcDateTime;
            return startUtc >= startedUtc.AddMinutes(-5) &&
                   startUtc <= startedUtc.AddSeconds(30);
        }
        catch
        {
            return false;
        }
    }

    private static void TryKillProcess(int pid)
    {
        try
        {
            using var proc = Process.GetProcessById(pid);
            proc.Kill(entireProcessTree: false);
            proc.WaitForExit(1000);
        }
        catch
        {
            // Process may have exited concurrently or lack permission
        }
    }

    public async Task ReloadSolutionAsync(string solutionPath, CancellationToken ct = default)
    {
        var discovery = await EnsureDaemonRunningAsync(solutionPath, ct);
        using var httpRequest = new HttpRequestMessage(HttpMethod.Post, $"http://127.0.0.1:{discovery.Port}/api/reload");
        httpRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", discovery.Token);
        using var reloadCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        reloadCts.CancelAfter(s_reloadTimeout);
        using var response = await _httpClient.SendAsync(httpRequest, reloadCts.Token);
        if (!response.IsSuccessStatusCode)
        {
            var responseContent = await response.Content.ReadAsStringAsync(reloadCts.Token);
            ThrowResponseError(response.StatusCode, responseContent);
        }
    }

    private async Task<bool> PingHealthAsync(DiscoveryInfo info, CancellationToken ct)
    {
        try
        {
            using var pingCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            pingCts.CancelAfter(s_pingTimeout);
            using var req = new HttpRequestMessage(HttpMethod.Get, $"http://127.0.0.1:{info.Port}/api/health");
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", info.Token);

            using var res = await _httpClient.SendAsync(req, pingCts.Token);
            return res.IsSuccessStatusCode;
        }
        catch
        {
            return false;
        }
    }

    private static bool IsProcessAlive(int pid)
    {
        try
        {
            using var proc = Process.GetProcessById(pid);
            return !proc.HasExited;
        }
        catch
        {
            return false;
        }
    }

    private static bool HasProcessExited(Process process)
    {
        try
        {
            return process.HasExited;
        }
        catch
        {
            return true;
        }
    }

    private static bool TryGetExitCode(Process process, out int exitCode)
    {
        try
        {
            exitCode = process.ExitCode;
            return true;
        }
        catch
        {
            exitCode = 0;
            return false;
        }
    }

    private static bool TryGetProcessId(Process process, out int pid)
    {
        try
        {
            pid = process.Id;
            return pid > 0;
        }
        catch
        {
            pid = 0;
            return false;
        }
    }

    private static async Task DrainStandardErrorAsync(Process serverProcess, StringBuilder sb, CancellationToken ct)
    {
        try
        {
            var buffer = new char[1024];
            while (!ct.IsCancellationRequested)
            {
                var read = await serverProcess.StandardError
                    .ReadAsync(buffer.AsMemory(), ct)
                    .ConfigureAwait(false);
                if (read == 0)
                {
                    break;
                }

                lock (sb)
                {
                    var remaining = 8192 - sb.Length;
                    if (remaining > 0)
                    {
                        sb.Append(buffer, 0, Math.Min(read, remaining));
                    }
                }
            }
        }
        catch
        {
            // Expected on cancellation or stream close
        }
    }

    internal static Process? StartBackgroundServer(string solutionPath, bool allowWmi = true)
        => StartBackgroundServer(solutionPath, allowWmi, out _);

    internal static Process? StartBackgroundServer(string solutionPath, bool allowWmi, out bool hasRedirectedError)
    {
        hasRedirectedError = false;
        var serverAssembly = FindServerAssembly();
        var dotnetHost = FindDotNetHost();
        var workingDir = NavDiscovery.IsStandalone(solutionPath) ? null : Path.GetDirectoryName(solutionPath);

        if (OperatingSystem.IsWindows() &&
            allowWmi &&
            !ShouldBypassWmiForEnvironment())
        {
            var commandLine = string.Join(
                " ",
                QuoteWindowsCommandLineArg(dotnetHost),
                QuoteWindowsCommandLineArg(serverAssembly),
                "--solution",
                QuoteWindowsCommandLineArg(solutionPath));
            if (WindowsProcessLauncher.TryStartViaWmi(commandLine, workingDir, out var pid))
            {
                if (pid > 0)
                {
                    Process? wmiProcess = null;
                    try
                    {
                        wmiProcess = Process.GetProcessById(pid);
                        _ = wmiProcess.SafeHandle;
                        return wmiProcess;
                    }
                    catch
                    {
                        wmiProcess?.Dispose();
                        throw new InvalidOperationException($"csnav daemon (PID {pid}) exited prematurely.");
                    }
                }
                return null;
            }
        }

        var psi = new ProcessStartInfo
        {
            FileName = dotnetHost,
            WorkingDirectory = !string.IsNullOrWhiteSpace(workingDir) && Directory.Exists(workingDir) ? workingDir : string.Empty,
            UseShellExecute = false,
            CreateNoWindow = true,
            WindowStyle = ProcessWindowStyle.Hidden,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        psi.ArgumentList.Add(serverAssembly);
        psi.ArgumentList.Add("--solution");
        psi.ArgumentList.Add(solutionPath);

        Process? process;
        lock (s_processStartLock)
        {
            using var inheritanceScope = OperatingSystem.IsWindows()
                ? WindowsProcessLauncher.SuppressStandardHandleInheritance()
                : null;
            process = Process.Start(psi);
        }

        if (process != null)
        {
            hasRedirectedError = true;
            try
            {
                process.StandardInput.Close();
            }
            catch
            {
            }

            try
            {
                process.StandardOutput.Close();
            }
            catch
            {
            }
        }

        return process;
    }

    internal static string QuoteWindowsCommandLineArg(string arg)
    {
        if (string.IsNullOrEmpty(arg))
        {
            return "\"\"";
        }

        if (!arg.Any(c => char.IsWhiteSpace(c) || c == '"'))
        {
            return arg;
        }

        var sb = new StringBuilder(arg.Length + 4);
        sb.Append('"');
        var backslashes = 0;
        foreach (var c in arg)
        {
            if (c == '\\')
            {
                backslashes++;
            }
            else if (c == '"')
            {
                sb.Append('\\', backslashes * 2 + 1);
                sb.Append('"');
                backslashes = 0;
            }
            else
            {
                if (backslashes > 0)
                {
                    sb.Append('\\', backslashes);
                    backslashes = 0;
                }
                sb.Append(c);
            }
        }

        if (backslashes > 0)
        {
            sb.Append('\\', backslashes * 2);
        }
        sb.Append('"');
        return sb.ToString();
    }

    internal static bool ShouldBypassWmiForEnvironment()
    {
        if (string.Equals(Environment.GetEnvironmentVariable("CSNAV_DISABLE_WMI"), "1", StringComparison.Ordinal))
        {
            return true;
        }

        string[] envOverrides =
        [
            "CSNAV_PACKAGES_DIR",
            "NUGET_PACKAGES",
            "NUGET_CREDENTIALPROVIDERS_PATH",
            "HTTP_PROXY",
            "HTTPS_PROXY",
            "ALL_PROXY",
            "NO_PROXY",
            "NUGET_HTTP_CACHE_PATH",
            "NUGET_PLUGINS_CACHE_PATH",
            "VSS_NUGET_EXTERNAL_FEED_ENDPOINTS",
            "SSL_CERT_FILE",
            "SSL_CERT_DIR",
            "DOTNET_CLI_HOME",
            "DOTNET_ROOT"
        ];

        foreach (var name in envOverrides)
        {
            if (!string.IsNullOrEmpty(Environment.GetEnvironmentVariable(name)))
            {
                return true;
            }
        }

        if (OperatingSystem.IsWindows())
        {
            var currentLocalAppData = Environment.GetEnvironmentVariable("LOCALAPPDATA");
            var defaultLocalAppData = Environment.GetEnvironmentVariable("LOCALAPPDATA", EnvironmentVariableTarget.User);
            if (string.IsNullOrWhiteSpace(defaultLocalAppData))
            {
                var userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
                if (!string.IsNullOrWhiteSpace(userProfile))
                {
                    defaultLocalAppData = Path.Combine(userProfile, "AppData", "Local");
                }
            }

            if (!string.IsNullOrWhiteSpace(currentLocalAppData) &&
                !string.IsNullOrWhiteSpace(defaultLocalAppData))
            {
                try
                {
                    var normCurrent = Path.GetFullPath(currentLocalAppData).TrimEnd('\\', '/');
                    var normDefault = Path.GetFullPath(defaultLocalAppData).TrimEnd('\\', '/');
                    if (!string.Equals(normCurrent, normDefault, StringComparison.OrdinalIgnoreCase))
                    {
                        return true;
                    }
                }
                catch
                {
                    return true;
                }
            }
        }

        return false;
    }

    private static string FindDotNetHost()
    {
        var dotnetRoot = Environment.GetEnvironmentVariable("DOTNET_ROOT");
        if (!string.IsNullOrEmpty(dotnetRoot))
        {
            var candidate = Path.Combine(dotnetRoot, OperatingSystem.IsWindows() ? "dotnet.exe" : "dotnet");
            if (File.Exists(candidate)) return candidate;
        }

        if (OperatingSystem.IsWindows())
        {
            var defaultLocation = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "dotnet", "dotnet.exe");
            if (File.Exists(defaultLocation)) return defaultLocation;
        }

        return "dotnet";
    }

    private static string FindServerAssembly()
    {
        var baseDir = AppContext.BaseDirectory;

        // Check adjacent server assembly in output folder
        var candidate1 = Path.Combine(baseDir, "Pmad.CSharpNav.Server.dll");
        if (File.Exists(candidate1)) return candidate1;

        // Check relative build directory
        var candidate2 = Path.GetFullPath(Path.Combine(baseDir, "..", "..", "..", "..", "Pmad.CSharpNav.Server", "bin", "Debug", "net10.0", "Pmad.CSharpNav.Server.dll"));
        if (File.Exists(candidate2)) return candidate2;

        return candidate1;
    }

    public void Dispose()
    {
        if (_isDisposed) return;
        _isDisposed = true;
        _httpClient.Dispose();
    }
}

public sealed class NavClientException : Exception
{
    public string Code { get; }
    public IReadOnlyList<DisambiguationCandidateDto>? Candidates { get; }
    public string? Hint { get; }
    public bool? WorkspaceRestored { get; }
    public string? NuGetPackagesPath { get; }

    public NavClientException(
        string code,
        string message,
        IReadOnlyList<DisambiguationCandidateDto>? candidates = null,
        string? hint = null,
        bool? workspaceRestored = null,
        string? nuGetPackagesPath = null)
        : base(message)
    {
        Code = code;
        Candidates = candidates;
        Hint = hint;
        WorkspaceRestored = workspaceRestored;
        NuGetPackagesPath = nuGetPackagesPath;
    }
}
