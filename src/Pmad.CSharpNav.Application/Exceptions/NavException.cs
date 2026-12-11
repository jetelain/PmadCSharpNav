using Pmad.CSharpNav.Contracts;

namespace Pmad.CSharpNav.Application.Exceptions;

public class NavException : Exception
{
    public string Code { get; }
    public IReadOnlyList<DisambiguationCandidateDto>? Candidates { get; }
    public string? Hint { get; }
    public bool? WorkspaceRestored { get; }
    public string? NuGetPackagesPath { get; }

    public NavException(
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
