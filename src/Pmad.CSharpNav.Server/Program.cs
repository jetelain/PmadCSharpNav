using System.Runtime.InteropServices;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Pmad.CSharpNav.Application.Exceptions;
using Pmad.CSharpNav.Application.Ports;
using Pmad.CSharpNav.Application.Queries;
using Pmad.CSharpNav.Contracts;
using Pmad.CSharpNav.Infrastructure.Adapters;
using Pmad.CSharpNav.Infrastructure.Watcher;
using Pmad.CSharpNav.Infrastructure.Workspace;
using Pmad.CSharpNav.Server.Lifecycle;
using Pmad.CSharpNav.Server.Security;

RoslynLocator.EnsureRegistered();

var builder = WebApplication.CreateBuilder(args);

// Parse command line arguments
string? solutionPath = null;
var port = 0;
var timeoutMinutes = 30;
string? explicitToken = null;

for (int i = 0; i < args.Length; i++)
{
    if (args[i] is "--solution" or "-s" && i + 1 < args.Length)
    {
        solutionPath = args[++i];
    }
    else if (args[i] is "--port" or "-p" && i + 1 < args.Length && int.TryParse(args[++i], out var p))
    {
        port = p;
    }
    else if (args[i] is "--timeout-minutes" && i + 1 < args.Length && int.TryParse(args[++i], out var t))
    {
        if (t > 0)
        {
            timeoutMinutes = t;
        }
    }
    else if (args[i] is "--token" && i + 1 < args.Length)
    {
        explicitToken = args[++i];
    }
}

var isStandalone = NavDiscovery.IsStandalone(solutionPath);

if (isStandalone)
{
    solutionPath = NavConstants.StandaloneSolutionSentinel;
}
else
{
    if (string.IsNullOrWhiteSpace(solutionPath))
    {
        // Search current directory for solution/project deterministically
        var cwd = Directory.GetCurrentDirectory();
        solutionPath = Directory.GetFiles(cwd, "*.slnx").OrderBy(p => p, StringComparer.OrdinalIgnoreCase).FirstOrDefault()
                       ?? Directory.GetFiles(cwd, "*.sln").OrderBy(p => p, StringComparer.OrdinalIgnoreCase).FirstOrDefault()
                       ?? Directory.GetFiles(cwd, "*.csproj").OrderBy(p => p, StringComparer.OrdinalIgnoreCase).FirstOrDefault();

        if (solutionPath == null)
        {
            SafeConsoleError("Error: No solution or project file specified and none found in the current directory.");
            return 1;
        }
    }

    solutionPath = Path.GetFullPath(solutionPath);
    if (!File.Exists(solutionPath))
    {
        SafeConsoleError($"Error: Solution or project file not found: {solutionPath}");
        return 1;
    }

    var solutionExt = Path.GetExtension(solutionPath).ToLowerInvariant();
    if (solutionExt is not (".sln" or ".slnx" or ".csproj"))
    {
        SafeConsoleError($"Error: Target path extension '{solutionExt}' is not supported. Use .sln, .slnx, or .csproj.");
        return 1;
    }
}

// Configure structured rolling file logging under user logs directory
var logFilePath = NavDiscovery.GetLogFilePath(solutionPath);
builder.Logging.ClearProviders();
builder.Logging.AddProvider(new FileLoggerProvider(logFilePath));

// Configure Kestrel to bind to loopback on ephemeral or specified port
builder.WebHost.ConfigureKestrel(serverOptions =>
{
    serverOptions.Listen(System.Net.IPAddress.Loopback, port);
});

// Configure services
var securityOptions = new DaemonSecurityOptions(explicitToken);
builder.Services.AddSingleton(securityOptions);

ISolutionWorkspace workspace = isStandalone
    ? new NullSolutionWorkspace()
    : new RoslynSolutionWorkspace(solutionPath);
builder.Services.AddSingleton(workspace);
builder.Services.AddSingleton<RoslynReferenceFinder>();
builder.Services.AddSingleton<IReferenceFinder>(sp => sp.GetRequiredService<RoslynReferenceFinder>());
builder.Services.AddSingleton<IDefinitionFinder>(sp => sp.GetRequiredService<RoslynReferenceFinder>());
builder.Services.AddSingleton<IImplementationFinder>(sp => sp.GetRequiredService<RoslynReferenceFinder>());
builder.Services.AddSingleton<ITypeExplorer, RoslynTypeExplorer>();
builder.Services.AddSingleton<IApiSearchEngine, RoslynApiSearchEngine>();
builder.Services.AddSingleton<IAssemblyDecompiler, ILSpyDecompiler>();
builder.Services.AddSingleton<INuGetPackageResolver, NuGetPackageResolver>();

builder.Services.AddTransient<FindReferencesHandler>();
builder.Services.AddTransient<FindDefinitionHandler>();
builder.Services.AddTransient<FindImplementationsHandler>();
builder.Services.AddTransient<SearchApiHandler>();
builder.Services.AddTransient<ExploreTypeHandler>();
builder.Services.AddTransient<DecompileMemberHandler>();
builder.Services.AddTransient<GetWorkspaceStatusHandler>();
builder.Services.AddTransient<SyncDocumentHandler>();
builder.Services.AddTransient<SearchPackagesHandler>();
builder.Services.AddTransient<GetPackageReadmeHandler>();

builder.Services.AddSingleton(sp => new IdleTimeoutService(
    sp.GetRequiredService<IHostApplicationLifetime>(),
    sp.GetRequiredService<ILogger<IdleTimeoutService>>(),
    TimeSpan.FromMinutes(timeoutMinutes)));
builder.Services.AddHostedService(sp => sp.GetRequiredService<IdleTimeoutService>());

var app = builder.Build();

// Security middleware
app.UseMiddleware<DaemonSecurityMiddleware>();

// Activity tracking middleware (only records authenticated activity)
app.Use(async (context, next) =>
{
    context.RequestServices.GetRequiredService<IdleTimeoutService>().RecordActivity();
    await next(context);
});

// Global exception handling & query timeout (120s for reload, 90s for package/NuGet operations, 30s otherwise)
app.Use(async (context, next) =>
{
    var clientAborted = context.RequestAborted;
    var path = context.Request.Path.Value ?? string.Empty;
    var timeout = path.Equals("/api/reload", StringComparison.OrdinalIgnoreCase)
        ? TimeSpan.FromSeconds(120)
        : (path.StartsWith("/api/packages/", StringComparison.OrdinalIgnoreCase) ||
           path.Equals("/api/api-search", StringComparison.OrdinalIgnoreCase) ||
           path.Equals("/api/explore", StringComparison.OrdinalIgnoreCase) ||
           path.Equals("/api/decompile", StringComparison.OrdinalIgnoreCase)
            ? TimeSpan.FromSeconds(90)
            : TimeSpan.FromSeconds(30));

    using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(clientAborted);
    timeoutCts.CancelAfter(timeout);
    context.RequestAborted = timeoutCts.Token;

    try
    {
        await next(context);
    }
    catch (OperationCanceledException) when (clientAborted.IsCancellationRequested)
    {
        if (!context.Response.HasStarted)
        {
            context.Response.StatusCode = 499;
        }
    }
    catch (OperationCanceledException) when (timeoutCts.IsCancellationRequested && !clientAborted.IsCancellationRequested && !context.Response.HasStarted)
    {
        context.Response.StatusCode = StatusCodes.Status408RequestTimeout;
        context.Response.ContentType = "application/json";
        var errResponse = new ErrorResponse(
            Error: "QUERY_TIMEOUT",
            Message: $"The query exceeded the server timeout of {(int)timeout.TotalSeconds} seconds.",
            Code: "QUERY_TIMEOUT");
        await context.Response.WriteAsync(NavJsonSerializer.Serialize(errResponse));
    }
    catch (NavException ex) when (!context.Response.HasStarted)
    {
        context.Response.StatusCode = StatusCodes.Status400BadRequest;
        context.Response.ContentType = "application/json";
        var errResponse = new ErrorResponse(
            Error: ex.Code,
            Message: ex.Message,
            Code: ex.Code,
            Candidates: ex.Candidates,
            Hint: ex.Hint,
            WorkspaceRestored: ex.WorkspaceRestored,
            NuGetPackagesPath: ex.NuGetPackagesPath);
        await context.Response.WriteAsync(NavJsonSerializer.Serialize(errResponse));
    }
    catch (Exception ex) when (!context.Response.HasStarted)
    {
        Program.LogUnhandledRequestException(app.Logger, ex, path, ex.Message);
        context.Response.StatusCode = StatusCodes.Status500InternalServerError;
        context.Response.ContentType = "application/json";
        var errResponse = new ErrorResponse(
            Error: "INTERNAL_ERROR",
            Message: ex.Message,
            Code: "INTERNAL_ERROR");
        await context.Response.WriteAsync(NavJsonSerializer.Serialize(errResponse));
    }
    finally
    {
        context.RequestAborted = clientAborted;
    }
});

// Lifecycle hooks & watcher setup (created before endpoints so /api/reload can recover watcher after failed init)
var lifetime = app.Services.GetRequiredService<IHostApplicationLifetime>();
DebouncedFileWatcher? watcher = null;
var watcherStarted = 0;
if (!isStandalone)
{
    try
    {
        watcher = new DebouncedFileWatcher(Path.GetDirectoryName(solutionPath)!, workspace);
    }
    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
    {
        SafeConsoleError($"[csnav] File watcher unavailable: {ex.Message}");
    }
}

bool TryStartWatcher()
{
    if (watcher == null || lifetime.ApplicationStopping.IsCancellationRequested)
    {
        return false;
    }

    if (Interlocked.CompareExchange(ref watcherStarted, 1, 0) != 0)
    {
        return false;
    }

    try
    {
        watcher.Start();
        return true;
    }
    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
    {
        Interlocked.Exchange(ref watcherStarted, 0);
        SafeConsoleError($"[csnav] File watcher unavailable: {ex.Message}");
        return false;
    }
    catch
    {
        Interlocked.Exchange(ref watcherStarted, 0);
        throw;
    }
}

// Endpoints
app.MapPost("/api/references", async (FindReferencesRequest req, FindReferencesHandler handler, CancellationToken ct) =>
    Results.Json(await handler.HandleAsync(req, ct), NavJsonSerializer.Options));

app.MapPost("/api/definition", async (FindDefinitionRequest req, FindDefinitionHandler handler, CancellationToken ct) =>
    Results.Json(await handler.HandleAsync(req, ct), NavJsonSerializer.Options));

app.MapPost("/api/implementations", async (FindImplementationsRequest req, FindImplementationsHandler handler, CancellationToken ct) =>
    Results.Json(await handler.HandleAsync(req, ct), NavJsonSerializer.Options));

app.MapPost("/api/api-search", async (SearchApiRequest req, SearchApiHandler handler, CancellationToken ct) =>
    Results.Json(await handler.HandleAsync(req, ct), NavJsonSerializer.Options));

app.MapPost("/api/explore", async (ExploreTypeRequest req, ExploreTypeHandler handler, CancellationToken ct) =>
    Results.Json(await handler.HandleAsync(req, ct), NavJsonSerializer.Options));

app.MapPost("/api/decompile", async (DecompileRequest req, DecompileMemberHandler handler, CancellationToken ct) =>
    Results.Json(await handler.HandleAsync(req, ct), NavJsonSerializer.Options));

app.MapPost("/api/sync", async (SyncRequest req, SyncDocumentHandler handler, CancellationToken ct) =>
    Results.Json(await handler.HandleAsync(req, ct), NavJsonSerializer.Options));

app.MapPost("/api/packages/search", async (PackageSearchRequest req, SearchPackagesHandler handler, CancellationToken ct) =>
    Results.Json(await handler.HandleAsync(req, ct), NavJsonSerializer.Options));

app.MapPost("/api/packages/readme", async (PackageReadmeRequest req, GetPackageReadmeHandler handler, CancellationToken ct) =>
    Results.Json(await handler.HandleAsync(req, ct), NavJsonSerializer.Options));

app.MapGet("/api/health", (ISolutionWorkspace ws) =>
    Results.Json(new HealthResponse(
        Status: ws.State == "unhealthy" ? "unhealthy" : "healthy",
        State: ws.State,
        Version: NavConstants.CurrentContractVersion,
        SolutionPath: solutionPath), NavJsonSerializer.Options));

app.MapGet("/api/status", async (GetWorkspaceStatusHandler handler, CancellationToken ct) =>
    Results.Json(await handler.HandleAsync(ct), NavJsonSerializer.Options));

app.MapPost("/api/reload", async (ISolutionWorkspace ws, CancellationToken ct) =>
{
    await ws.ReloadSolutionAsync(ct);
    TryStartWatcher();
    return Results.Ok();
});

app.MapPost("/api/shutdown", (IHostApplicationLifetime lifetime) =>
{
    _ = Task.Run(async () =>
    {
        await Task.Delay(200);
        lifetime.StopApplication();
    });
    return Results.Ok(new { message = "Shutting down" });
});

// On POSIX systems, ignore SIGHUP so closing the invoking terminal or container session does not kill the daemon
using PosixSignalRegistration? sighupRegistration = RegisterSighupHandler();

static PosixSignalRegistration? RegisterSighupHandler()
{
    if (!OperatingSystem.IsWindows())
    {
        try
        {
            return PosixSignalRegistration.Create(PosixSignal.SIGHUP, ctx => ctx.Cancel = true);
        }
        catch
        {
            // Best effort: some restricted container environments may disallow signal registration
        }
    }

    return null;
}

static void SafeConsoleError(string message)
{
    try
    {
        Console.Error.WriteLine(message);
    }
    catch
    {
        // Safe to ignore if console stream is closed, broken, or redirected in background daemon
    }
}

lifetime.ApplicationStarted.Register(() =>
{
    var serverAddressesFeature = app.Urls;
    var boundUrl = serverAddressesFeature.FirstOrDefault() ?? $"http://127.0.0.1:{port}";
    var uri = new Uri(boundUrl);

    _ = Task.Run(async () =>
    {
        try
        {
            var stoppingToken = lifetime.ApplicationStopping;
            if (stoppingToken.IsCancellationRequested)
            {
                return;
            }

            // Write discovery file immediately so CLI and health checks can connect while loading
            await NavDiscovery.WriteDiscoveryFileAsync(
                solutionPath,
                uri.Port,
                securityOptions.ExpectedToken,
                stoppingToken);

            if (stoppingToken.IsCancellationRequested)
            {
                NavDiscovery.DeleteDiscoveryFile(solutionPath, Environment.ProcessId);
                return;
            }

            SafeConsoleError($"[csnav] Daemon started on port {uri.Port} for {solutionPath}");
            Program.LogDaemonStarted(app.Logger, uri.Port, solutionPath);

            if (workspace is RoslynSolutionWorkspace roslynWorkspace)
            {
                await roslynWorkspace.InitializeAsync();
                if (TryStartWatcher())
                {
                    SafeConsoleError($"[csnav] Workspace initialized and file watcher active.");
                }
                else
                {
                    SafeConsoleError($"[csnav] Workspace initialized.");
                }
                Program.LogWorkspaceInitialized(app.Logger);
            }
            else
            {
                SafeConsoleError("[csnav] Standalone daemon ready.");
            }
        }
        catch (Exception ex)
        {
            SafeConsoleError($"[csnav] Failed to initialize workspace: {ex.Message}");
            Program.LogWorkspaceInitFailed(app.Logger, ex, ex.Message);
        }
    });
});

lifetime.ApplicationStopping.Register(() =>
{
    watcher?.Dispose();
    NavDiscovery.DeleteDiscoveryFile(solutionPath, Environment.ProcessId);
    (workspace as IDisposable)?.Dispose();
    SafeConsoleError("[csnav] Daemon stopped.");
    Program.LogDaemonStopped(app.Logger);
});

try
{
    await app.RunAsync();
    return 0;
}
catch (Exception ex)
{
    SafeConsoleError($"[csnav] Daemon terminated unexpectedly: {ex.Message}");
    Program.LogDaemonTerminatedUnexpectedly(app.Logger, ex, ex.Message);
    return 1;
}

public partial class Program
{
    [LoggerMessage(EventId = 10, Level = LogLevel.Information, Message = "Daemon started on port {port} for {solutionPath}")]
    public static partial void LogDaemonStarted(ILogger logger, int port, string solutionPath);

    [LoggerMessage(EventId = 11, Level = LogLevel.Information, Message = "Workspace initialized and file watcher active.")]
    public static partial void LogWorkspaceInitialized(ILogger logger);

    [LoggerMessage(EventId = 12, Level = LogLevel.Error, Message = "Failed to initialize workspace: {message}")]
    public static partial void LogWorkspaceInitFailed(ILogger logger, Exception ex, string message);

    [LoggerMessage(EventId = 13, Level = LogLevel.Information, Message = "Daemon stopped.")]
    public static partial void LogDaemonStopped(ILogger logger);

    [LoggerMessage(EventId = 14, Level = LogLevel.Error, Message = "Daemon terminated unexpectedly: {message}")]
    public static partial void LogDaemonTerminatedUnexpectedly(ILogger logger, Exception ex, string message);

    [LoggerMessage(EventId = 15, Level = LogLevel.Error, Message = "Unhandled exception processing request {path}: {message}")]
    public static partial void LogUnhandledRequestException(ILogger logger, Exception ex, string path, string message);
}

sealed class FileLoggerProvider : ILoggerProvider
{
    private readonly string _path;
    private readonly object _lock = new();

    public FileLoggerProvider(string path) => _path = path;

    public ILogger CreateLogger(string categoryName) => new FileLogger(categoryName, _path, _lock);

    public void Dispose() { }
}

sealed class FileLogger : ILogger
{
    private readonly string _category;
    private readonly string _path;
    private readonly object _lock;

    public FileLogger(string category, string path, object fileLock)
    {
        _category = category;
        _path = path;
        _lock = fileLock;
    }

    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

    public bool IsEnabled(LogLevel logLevel) => logLevel >= LogLevel.Information;

    public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
    {
        if (!IsEnabled(logLevel)) return;
        var message = formatter(state, exception);
        var timestamp = DateTimeOffset.UtcNow.ToString("yyyy-MM-ddTHH:mm:ss.fffZ", System.Globalization.CultureInfo.InvariantCulture);
        var logLine = $"[{timestamp}] [{logLevel}] [{_category}] {message}{(exception != null ? "\n" + exception : "")}\n";

        lock (_lock)
        {
            try
            {
                if (File.Exists(_path))
                {
                    var fileInfo = new FileInfo(_path);
                    if (fileInfo.Length > 10 * 1024 * 1024)
                    {
                        var oldPath = _path + ".old";
                        File.Move(_path, oldPath, overwrite: true);
                    }
                }
                File.AppendAllText(_path, logLine);
            }
            catch
            {
                // Best-effort file logging
            }
        }
    }
}
