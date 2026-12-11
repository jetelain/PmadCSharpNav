using Pmad.CSharpNav.Application.Exceptions;
using Pmad.CSharpNav.Application.Ports;
using Pmad.CSharpNav.Contracts;

namespace Pmad.CSharpNav.Infrastructure.Workspace;

/// <summary>
/// Standalone (solution-less) workspace used when the daemon is launched with <see cref="NavConstants.StandaloneSolutionSentinel"/>.
/// </summary>
public sealed class NullSolutionWorkspace : ISolutionWorkspace
{
    private readonly DateTimeOffset _startedAt = DateTimeOffset.UtcNow;

    public string State => "ready";

    public IWorkspaceSnapshot? TryGetCurrentSnapshot() => null;

    public Task<IWorkspaceSnapshot> GetCurrentSnapshotAsync(CancellationToken ct = default) =>
        Task.FromException<IWorkspaceSnapshot>(new NavException(
            "SOLUTION_REQUIRED",
            "This command requires a C# solution or project (.slnx, .sln, or .csproj). Run from a solution directory or specify --solution."));

    public Task<IWorkspaceSnapshot> SyncDocumentAsync(string filePath, string? content = null, CancellationToken ct = default) =>
        Task.FromException<IWorkspaceSnapshot>(new NavException(
            "SOLUTION_REQUIRED",
            "Document synchronization requires a C# solution or project."));

    public Task ReloadSolutionAsync(CancellationToken ct = default) =>
        Task.FromException(new NavException(
            "SOLUTION_REQUIRED",
            "Reloading a workspace requires a C# solution or project."));

    public Task<WorkspaceStatusResponse> GetStatusAsync(CancellationToken ct = default)
    {
        var status = new WorkspaceStatusResponse(
            SolutionName: "Standalone",
            SolutionPath: NavConstants.StandaloneSolutionSentinel,
            ProjectCount: 0,
            MemoryUsageBytes: GC.GetTotalMemory(forceFullCollection: false),
            CacheStatus: "Ready",
            SnapshotVersion: 0,
            StartedAt: _startedAt,
            State: "ready");
        return Task.FromResult(status);
    }
}
