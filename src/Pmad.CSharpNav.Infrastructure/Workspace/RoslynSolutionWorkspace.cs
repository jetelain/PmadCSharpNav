using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.MSBuild;
using Microsoft.CodeAnalysis.Text;
using Pmad.CSharpNav.Application.Ports;
using Pmad.CSharpNav.Contracts;

namespace Pmad.CSharpNav.Infrastructure.Workspace;

/// <summary>
/// Manages the in-memory Roslyn MSBuild workspace, incremental document synchronization,
/// and atomic snapshot swapping.
/// </summary>
public sealed class RoslynSolutionWorkspace : ISolutionWorkspace, IDisposable
{
    private readonly string _targetPath;
    private readonly SemaphoreSlim _updateLock = new(1, 1);
    private readonly object _workspaceSwapLock = new();
    private readonly CancellationTokenSource _disposeCts = new();
    private readonly TaskCompletionSource _initTcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private volatile string _state = "starting";
    private MSBuildWorkspace? _workspace;
    private RoslynWorkspaceSnapshot? _currentSnapshot;
    private WorkspaceRestoreInfo? _lastRestoreInfo;
    private long _snapshotVersion;
    private readonly DateTimeOffset _startedAt = DateTimeOffset.UtcNow;
    private int _disposed;

    public string State => _state;

    public IWorkspaceSnapshot? TryGetCurrentSnapshot() => Volatile.Read(ref _currentSnapshot);

    public WorkspaceRestoreInfo? GetRestoreInfo() =>
        Volatile.Read(ref _currentSnapshot)?.RestoreInfo ?? Volatile.Read(ref _lastRestoreInfo);

    public RoslynSolutionWorkspace(string targetPath)
    {
        RoslynLocator.EnsureRegistered();
        _targetPath = Path.GetFullPath(targetPath);
    }

    private CancellationTokenSource CreateDisposeLinkedCts(CancellationToken ct)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        try
        {
            return CancellationTokenSource.CreateLinkedTokenSource(ct, _disposeCts.Token);
        }
        catch (ObjectDisposedException)
        {
            throw new ObjectDisposedException(nameof(RoslynSolutionWorkspace));
        }
    }

    public async Task InitializeAsync(CancellationToken ct = default)
    {
        using var linkedCts = CreateDisposeLinkedCts(ct);

        _state = "loading";
        try
        {
            var initialMeta = WorkspaceProjectInspector.Inspect(_targetPath, Path.GetDirectoryName(_targetPath));
            if (initialMeta.ProjectFiles.Count > 0)
            {
                Volatile.Write(ref _lastRestoreInfo, initialMeta.RestoreInfo);
            }
        }
        catch
        {
            // Best effort pre-check before MSBuildWorkspace opens the solution
        }

        RoslynLocator.EnsureRegistered();
        await _updateLock.WaitAsync(linkedCts.Token);
        try
        {
            if (Volatile.Read(ref _currentSnapshot) != null)
            {
                _state = "ready";
                _initTcs.TrySetResult();
                return;
            }

            await LoadSolutionInternalAsync(linkedCts.Token);
            _state = "ready";
            _initTcs.TrySetResult();
        }
        catch (Exception ex)
        {
            _state = "unhealthy";
            try
            {
                var fallbackMeta = WorkspaceProjectInspector.Inspect(
                    _targetPath,
                    Path.GetDirectoryName(_targetPath),
                    msbuildDiagnostics: [ex.Message]);
                Volatile.Write(ref _lastRestoreInfo, fallbackMeta.RestoreInfo);
            }
            catch
            {
                // Best effort restore inspection on init failure
            }
            _initTcs.TrySetException(ex);
            throw;
        }
        finally
        {
            ReleaseLockSafely();
        }
    }

    public async Task<IWorkspaceSnapshot> GetCurrentSnapshotAsync(CancellationToken ct = default)
    {
        var snapshot = Volatile.Read(ref _currentSnapshot);
        if (snapshot != null)
        {
            return snapshot;
        }

        // Workspace still initializing: wait up to bounded timeout
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(25));

        try
        {
            await _initTcs.Task.WaitAsync(timeoutCts.Token);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new Pmad.CSharpNav.Application.Exceptions.NavException(
                "WORKSPACE_LOADING",
                "Workspace is currently loading. Please retry shortly.");
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            var restoreInfo = Volatile.Read(ref _lastRestoreInfo);
            if (restoreInfo is { IsRestored: false })
            {
                throw new Pmad.CSharpNav.Application.Exceptions.NavException(
                    "WORKSPACE_UNHEALTHY",
                    $"Workspace failed to load: {ex.Message}",
                    hint: "Run 'dotnet restore' then 'csnav server reload', or pass --package <PackageId> to inspect cached NuGet packages offline.",
                    workspaceRestored: false);
            }

            throw new Pmad.CSharpNav.Application.Exceptions.NavException(
                "WORKSPACE_UNHEALTHY",
                $"Workspace failed to load: {ex.Message}");
        }

        snapshot = Volatile.Read(ref _currentSnapshot);
        if (snapshot == null)
        {
            throw new Pmad.CSharpNav.Application.Exceptions.NavException(
                "WORKSPACE_LOADING",
                "Workspace is currently loading. Please retry shortly.");
        }

        return snapshot;
    }

    public async Task<IWorkspaceSnapshot> SyncDocumentAsync(string filePath, string? content = null, CancellationToken ct = default)
    {
        using var linkedCts = CreateDisposeLinkedCts(ct);
        await _updateLock.WaitAsync(linkedCts.Token);
        try
        {
            var current = Volatile.Read(ref _currentSnapshot)
                ?? throw new InvalidOperationException("Workspace has not been initialized.");

            var fullPath = Path.GetFullPath(filePath);
            var text = content != null
                ? SourceText.From(content)
                : (File.Exists(fullPath) ? SourceText.From(await File.ReadAllTextAsync(fullPath, linkedCts.Token)) : null);

            var docIds = current.GetDocumentIds(fullPath);
            Solution newSolution = current.Solution;

            if (docIds.Count > 0)
            {
                foreach (var docId in docIds)
                {
                    if (text == null)
                    {
                        // File deleted
                        newSolution = newSolution.RemoveDocument(docId);
                    }
                    else
                    {
                        // File modified
                        newSolution = newSolution.WithDocumentText(docId, text);
                    }
                }
            }
            else
            {
                var additionalDocIds = current.GetAdditionalDocumentIds(fullPath);
                var ext = Path.GetExtension(fullPath).ToLowerInvariant();
                var isRazorOrCshtml = ext is ".razor" or ".cshtml";

                if (additionalDocIds.Count > 0)
                {
                    foreach (var addId in additionalDocIds)
                    {
                        if (text == null)
                        {
                            newSolution = newSolution.RemoveAdditionalDocument(addId);
                        }
                        else
                        {
                            newSolution = newSolution.WithAdditionalDocumentText(addId, text);
                        }
                    }
                }
                else if (isRazorOrCshtml)
                {
                    if (text == null)
                    {
                        // Non-existent file deletion, no-op
                        return current;
                    }

                    var targetProject = FindOwningProject(current.Solution, fullPath)
                        ?? current.Solution.Projects.FirstOrDefault();

                    if (targetProject == null)
                    {
                        return current;
                    }

                    var newDocId = DocumentId.CreateNewId(targetProject.Id);
                    newSolution = newSolution.AddAdditionalDocument(newDocId, Path.GetFileName(fullPath), text, filePath: fullPath);
                }
                else
                {
                    if (text == null)
                    {
                        // Non-existent file deletion, no-op
                        return current;
                    }

                    // File added: find owning project by matching directory hierarchy
                    var targetProject = FindOwningProject(current.Solution, fullPath)
                        ?? current.Solution.Projects.FirstOrDefault();

                    if (targetProject == null)
                    {
                        return current;
                    }

                    var newDocId = DocumentId.CreateNewId(targetProject.Id);
                    newSolution = newSolution.AddDocument(newDocId, Path.GetFileName(fullPath), text, filePath: fullPath);
                }
            }

            var newVersion = Interlocked.Increment(ref _snapshotVersion);
            var newSnapshot = new RoslynWorkspaceSnapshot(newSolution, _targetPath, newVersion, isStale: current.IsStale, restoreInfo: current.RestoreInfo, projectMetadata: current.ProjectMetadata);

            Volatile.Write(ref _currentSnapshot, newSnapshot);
            return newSnapshot;
        }
        finally
        {
            ReleaseLockSafely();
        }
    }

    public async Task ReloadSolutionAsync(CancellationToken ct = default)
    {
        using var linkedCts = CreateDisposeLinkedCts(ct);
        await _updateLock.WaitAsync(linkedCts.Token);
        try
        {
            _state = "reloading";
            // Mark current snapshot as stale while reloading in background (preserving compilation cache)
            var current = Volatile.Read(ref _currentSnapshot);
            if (current != null)
            {
                Volatile.Write(ref _currentSnapshot, current.WithIsStale(isStale: true));
            }

            await LoadSolutionInternalAsync(linkedCts.Token);
            _state = "ready";
        }
        catch (Exception ex)
        {
            var current = Volatile.Read(ref _currentSnapshot);
            if (current == null)
            {
                try
                {
                    var fallbackMeta = WorkspaceProjectInspector.Inspect(
                        _targetPath,
                        Path.GetDirectoryName(_targetPath),
                        msbuildDiagnostics: [ex.Message]);
                    Volatile.Write(ref _lastRestoreInfo, fallbackMeta.RestoreInfo);
                }
                catch
                {
                    // Best effort restore inspection on reload failure
                }
            }
            else
            {
                // Preserve existing solution's RestoreInfo (never mark an unrestored loaded snapshot as restored)
                Volatile.Write(ref _currentSnapshot, current.WithIsStale(isStale: false, restoreInfo: current.RestoreInfo));
            }

            _state = current != null ? "ready" : "unhealthy";
            throw;
        }
        finally
        {
            ReleaseLockSafely();
        }
    }

    public Task<WorkspaceStatusResponse> GetStatusAsync(CancellationToken ct = default)
    {
        var snapshot = Volatile.Read(ref _currentSnapshot);
        var restoreInfo = snapshot?.RestoreInfo ?? Volatile.Read(ref _lastRestoreInfo);
        if (restoreInfo == null && File.Exists(_targetPath))
        {
            try
            {
                var fallbackMeta = WorkspaceProjectInspector.Inspect(_targetPath, Path.GetDirectoryName(_targetPath));
                restoreInfo = fallbackMeta.RestoreInfo;
                Volatile.Write(ref _lastRestoreInfo, restoreInfo);
            }
            catch
            {
                // Best effort fallback inspection
            }
        }
        var solutionName = Path.GetFileNameWithoutExtension(_targetPath);
        var projectCount = snapshot?.Solution.ProjectIds.Count ?? 0;
        var version = snapshot?.SnapshotVersion ?? 0;
        var memoryBytes = GC.GetTotalMemory(forceFullCollection: false);

        bool? isRestored = restoreInfo?.IsRestored;
        int? unrestoredCount = restoreInfo is { IsRestored: false } ? restoreInfo.UnrestoredProjectCount : null;
        IReadOnlyList<string>? unrestoredProjects = restoreInfo is { IsRestored: false, UnrestoredProjects.Count: > 0 }
            ? restoreInfo.UnrestoredProjects
            : null;
        string? restoreHint = null;
        if (restoreInfo is { IsRestored: false })
        {
            var prefix = restoreInfo.UnrestoredProjectCount > 0
                ? $"Workspace is not restored ({restoreInfo.UnrestoredProjectCount} of {restoreInfo.TotalProjectCount} project(s) missing obj/project.assets.json)."
                : "Workspace restore is incomplete or invalid (MSBuild reported restore errors).";
            restoreHint = $"{prefix} Run 'dotnet restore' then 'csnav server reload', or pass --package <PackageId> to inspect cached NuGet packages offline.";
        }

        var status = new WorkspaceStatusResponse(
            SolutionName: solutionName,
            SolutionPath: _targetPath,
            ProjectCount: projectCount,
            MemoryUsageBytes: memoryBytes,
            CacheStatus: _state == "unhealthy" ? "Unhealthy" : "Ready",
            SnapshotVersion: version,
            StartedAt: _startedAt,
            State: _state == "unhealthy" ? "unhealthy" : (snapshot == null ? "loading" : (snapshot.IsStale ? "reloading" : "ready")),
            IsRestored: isRestored,
            UnrestoredProjectCount: unrestoredCount,
            UnrestoredProjects: unrestoredProjects,
            RestoreHint: restoreHint,
            TotalProjectCount: restoreInfo?.TotalProjectCount);

        return Task.FromResult(status);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private async Task LoadSolutionInternalAsync(CancellationToken ct)
    {
        var newWorkspace = MSBuildWorkspace.Create();
        try
        {
            var diagnostics = new ConcurrentBag<string>();
            using var failedSubscription = newWorkspace.RegisterWorkspaceFailedHandler(e =>
            {
                if (!string.IsNullOrWhiteSpace(e.Diagnostic?.Message))
                {
                    diagnostics.Add(e.Diagnostic.Message);
                }
            });

            Solution solution;
            var ext = Path.GetExtension(_targetPath).ToLowerInvariant();

            if (ext is ".sln" or ".slnx")
            {
                solution = await newWorkspace.OpenSolutionAsync(_targetPath, cancellationToken: ct);
            }
            else if (ext is ".csproj")
            {
                var project = await newWorkspace.OpenProjectAsync(_targetPath, cancellationToken: ct);
                solution = project.Solution;
            }
            else
            {
                throw new NotSupportedException($"Target path extension '{ext}' is not supported. Use .sln, .slnx, or .csproj.");
            }

            solution = AttachXmlDocumentationProviders(solution);
            var metadata = WorkspaceProjectInspector.Inspect(
                _targetPath,
                Path.GetDirectoryName(_targetPath),
                solution,
                diagnostics.ToList());
            Volatile.Write(ref _lastRestoreInfo, metadata.RestoreInfo);

            MSBuildWorkspace? oldWorkspace;
            lock (_workspaceSwapLock)
            {
                if (Volatile.Read(ref _disposed) != 0)
                {
                    newWorkspace.Dispose();
                    return;
                }

                oldWorkspace = Interlocked.Exchange(ref _workspace, newWorkspace);
            }

            var newVersion = Interlocked.Increment(ref _snapshotVersion);
            var newSnapshot = new RoslynWorkspaceSnapshot(
                solution,
                _targetPath,
                newVersion,
                isStale: false,
                restoreInfo: metadata.RestoreInfo,
                projectMetadata: metadata);
            Volatile.Write(ref _currentSnapshot, newSnapshot);

            oldWorkspace?.Dispose();
        }
        catch
        {
            newWorkspace.Dispose();
            throw;
        }
    }

    private static readonly ConcurrentDictionary<string, XmlDocumentationProvider> _docProviderCache = new(StringComparer.OrdinalIgnoreCase);

    public static Solution AttachXmlDocumentationProviders(Solution solution)
    {
        foreach (var project in solution.Projects)
        {
            var newReferences = new List<MetadataReference>();
            var modified = false;

            foreach (var reference in project.MetadataReferences)
            {
                if (reference is PortableExecutableReference peRef &&
                    !string.IsNullOrWhiteSpace(peRef.FilePath))
                {
                    var docProvider = GetDocumentationProvider(peRef.FilePath);
                    if (docProvider != null)
                    {
                        var newRef = MetadataReference.CreateFromFile(peRef.FilePath, peRef.Properties, docProvider);
                        newReferences.Add(newRef);
                        modified = true;
                        continue;
                    }
                }

                newReferences.Add(reference);
            }

            if (modified)
            {
                solution = solution.WithProjectMetadataReferences(project.Id, newReferences);
            }
        }

        return solution;
    }

    internal static bool HasXmlDocumentation(string dllPath) => ResolveXmlDocumentationPath(dllPath) != null;

    internal static XmlDocumentationProvider? GetDocumentationProvider(string dllPath, bool inMemory = false)
    {
        try
        {
            var xmlPath = ResolveXmlDocumentationPath(dllPath);
            if (xmlPath == null)
            {
                return null;
            }

            if (inMemory)
            {
                return XmlDocumentationProvider.CreateFromBytes(File.ReadAllBytes(xmlPath));
            }

            return _docProviderCache.GetOrAdd(xmlPath, p => XmlDocumentationProvider.CreateFromFile(p));
        }
        catch
        {
            return null;
        }
    }

    private static string? ResolveXmlDocumentationPath(string dllPath)
    {
        var xmlPath = Path.ChangeExtension(dllPath, ".xml");
        if (File.Exists(xmlPath))
        {
            return xmlPath;
        }

        var dir = Path.GetDirectoryName(dllPath);
        if (dir != null)
        {
            var baseName = Path.GetFileNameWithoutExtension(dllPath) + ".xml";
            if (!OperatingSystem.IsWindows() && Directory.Exists(dir))
            {
                var ciDirect = Directory.EnumerateFiles(dir, "*", SearchOption.TopDirectoryOnly)
                    .FirstOrDefault(f => string.Equals(Path.GetFileName(f), baseName, StringComparison.OrdinalIgnoreCase));
                if (ciDirect != null)
                {
                    return ciDirect;
                }
            }

            var enDir = Path.Combine(dir, "en");
            var enXml = Path.Combine(enDir, baseName);
            if (File.Exists(enXml))
            {
                return enXml;
            }

            if (!OperatingSystem.IsWindows() && Directory.Exists(enDir))
            {
                var ciEn = Directory.EnumerateFiles(enDir, "*", SearchOption.TopDirectoryOnly)
                    .FirstOrDefault(f => string.Equals(Path.GetFileName(f), baseName, StringComparison.OrdinalIgnoreCase));
                if (ciEn != null)
                {
                    return ciEn;
                }
            }
        }

        return null;
    }

    private static Project? FindOwningProject(Solution solution, string filePath)
    {
        var normalizedFileDir = RoslynWorkspaceSnapshot.NormalizePath(Path.GetDirectoryName(filePath) ?? "");

        return solution.Projects
            .Where(p => p.FilePath != null)
            .OrderByDescending(p =>
            {
                var pDir = RoslynWorkspaceSnapshot.NormalizePath(Path.GetDirectoryName(p.FilePath) ?? "");
                return normalizedFileDir.StartsWith(pDir, StringComparison.OrdinalIgnoreCase) ? pDir.Length : -1;
            })
            .FirstOrDefault();
    }

    private void ReleaseLockSafely()
    {
        try
        {
            _updateLock.Release();
        }
        catch (ObjectDisposedException)
        {
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;

        try { _disposeCts.Cancel(); } catch { }
        _disposeCts.Dispose();
        MSBuildWorkspace? workspaceToDispose;
        lock (_workspaceSwapLock)
        {
            workspaceToDispose = Interlocked.Exchange(ref _workspace, null);
        }
        workspaceToDispose?.Dispose();
    }
}
