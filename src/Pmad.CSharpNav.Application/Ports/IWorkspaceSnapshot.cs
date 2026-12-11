namespace Pmad.CSharpNav.Application.Ports;

public sealed record WorkspaceRestoreInfo(
    bool IsRestored,
    int TotalProjectCount,
    int UnrestoredProjectCount,
    IReadOnlyList<string> UnrestoredProjects,
    IReadOnlyList<string> Diagnostics);

/// <summary>
/// Represents an immutable, point-in-time snapshot of the solution compilation state.
/// Pure application interface with no dependency on Roslyn types.
/// </summary>
public interface IWorkspaceSnapshot
{
    long SnapshotVersion { get; }
    string SolutionPath { get; }
    bool IsStale { get; }
    WorkspaceRestoreInfo? RestoreInfo => null;
}
