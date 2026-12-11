namespace Pmad.CSharpNav.Contracts;

public sealed record DecompileRequest(
    string? Assembly = null,
    string? Type = null,
    string? Member = null,
    string? Symbol = null,
    string? File = null,
    int? Line = null,
    int? Column = null,
    string? Framework = null,
    string? Package = null,
    string? NuGetSource = null,
    string? WorkingDirectory = null,
    string? PackageVersion = null);

public sealed record DecompileResponse(
    string Assembly,
    string Type,
    string? Member,
    string LanguageVersion,
    string Source,
    bool IsReferenceAssemblyOnly = false,
    long? SnapshotVersion = null,
    bool? Stale = null,
    string? PackageId = null,
    string? PackageVersion = null,
    string? TargetFramework = null,
    string? PackageVersionSource = null);
