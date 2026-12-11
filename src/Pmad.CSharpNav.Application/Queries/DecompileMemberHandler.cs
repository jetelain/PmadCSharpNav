using System.Runtime.ExceptionServices;
using Pmad.CSharpNav.Application.Exceptions;
using Pmad.CSharpNav.Application.Ports;
using Pmad.CSharpNav.Contracts;
using Pmad.CSharpNav.Domain;

namespace Pmad.CSharpNav.Application.Queries;

public sealed class DecompileMemberHandler
{
    private readonly ISolutionWorkspace _workspace;
    private readonly IAssemblyDecompiler _decompiler;
    private readonly INuGetPackageResolver? _packageResolver;

    public DecompileMemberHandler(
        ISolutionWorkspace workspace,
        IAssemblyDecompiler decompiler,
        INuGetPackageResolver? packageResolver = null)
    {
        _workspace = workspace;
        _decompiler = decompiler;
        _packageResolver = packageResolver;
    }

    public async Task<DecompileResponse> HandleAsync(DecompileRequest request, CancellationToken ct = default)
    {
        if (!string.IsNullOrWhiteSpace(request.Package))
        {
            if (!string.IsNullOrWhiteSpace(request.File))
            {
                throw new NavException("INVALID_REQUEST", "--package cannot be combined with --file.");
            }

            if (string.IsNullOrWhiteSpace(request.Type) && string.IsNullOrWhiteSpace(request.Symbol))
            {
                throw new NavException("INVALID_REQUEST", "Either --type or --symbol must be specified when using --package.");
            }

            if (_packageResolver == null)
            {
                throw new NavException("NUGET_SOURCE_UNAVAILABLE", "NuGet package resolver is not configured.");
            }

            var pkgSnapshot = _workspace.TryGetCurrentSnapshot();
            var resolvedPackage = await _packageResolver.ResolvePackageAsync(
                request.Package,
                request.Framework,
                request.NuGetSource,
                request.WorkingDirectory,
                pkgSnapshot,
                request.PackageVersion,
                ct);

            var pkgCriteria = new DecompileCriteria(
                Assembly: request.Assembly,
                Type: request.Type,
                Member: request.Member,
                Symbol: request.Symbol,
                Framework: request.Framework,
                Package: resolvedPackage);

            var pkgDecompiled = await _decompiler.DecompileAsync(null, pkgCriteria, ct);
            if (pkgDecompiled == null)
            {
                var target = FormatTargetDescription(request);
                var cacheNote = !string.IsNullOrWhiteSpace(resolvedPackage.NuGetPackagesPath)
                    ? $"; NUGET_PACKAGES: '{resolvedPackage.NuGetPackagesPath}'"
                    : string.Empty;
                throw new NavException(
                    "TYPE_NOT_FOUND",
                    $"Symbol or type '{target}' was not found in cached package '{resolvedPackage.PackageId}@{resolvedPackage.Version}' (TFM: {resolvedPackage.TargetFramework}{cacheNote}).",
                    hint: $"Package '{resolvedPackage.PackageId}@{resolvedPackage.Version}' was loaded, but '{target}' was not found in its assemblies. Run 'csnav search --package {resolvedPackage.PackageId}@{resolvedPackage.Version} --kind type' to list available types.",
                    nuGetPackagesPath: resolvedPackage.NuGetPackagesPath);
            }

            return new DecompileResponse(
                Assembly: pkgDecompiled.Assembly,
                Type: pkgDecompiled.Type,
                Member: pkgDecompiled.Member,
                LanguageVersion: pkgDecompiled.LanguageVersion,
                Source: pkgDecompiled.Source,
                IsReferenceAssemblyOnly: pkgDecompiled.IsReferenceAssemblyOnly,
                SnapshotVersion: pkgSnapshot?.SnapshotVersion,
                Stale: pkgSnapshot?.IsStale == true ? true : null,
                PackageId: resolvedPackage.PackageId,
                PackageVersion: resolvedPackage.Version,
                TargetFramework: resolvedPackage.TargetFramework,
                PackageVersionSource: resolvedPackage.ResolutionSource);
        }

        if (!string.IsNullOrWhiteSpace(request.PackageVersion) ||
            !string.IsNullOrWhiteSpace(request.NuGetSource))
        {
            throw new NavException("INVALID_REQUEST", "--package-version and --nuget-source require --package.");
        }

        IWorkspaceSnapshot? snapshot = null;
        Exception? workspaceException = null;
        try
        {
            snapshot = await _workspace.GetCurrentSnapshotAsync(ct);
        }
        catch (Exception ex) when (string.IsNullOrWhiteSpace(request.File) && !ct.IsCancellationRequested)
        {
            workspaceException = ex;
            // Allow standalone decompilation of external BCL / runtime assemblies even when the workspace is unavailable
        }

        var criteria = new DecompileCriteria(
            Assembly: request.Assembly,
            Type: request.Type,
            Member: request.Member,
            Symbol: request.Symbol,
            File: request.File,
            Line: request.Line,
            Column: request.Column,
            Framework: request.Framework);

        DecompiledSource? decompiled = null;
        NavException? restoreRequiredEx = null;
        try
        {
            decompiled = await _decompiler.DecompileAsync(snapshot, criteria, ct);
        }
        catch (NavException ex) when (ex.Code == "NUGET_RESTORE_REQUIRED")
        {
            restoreRequiredEx = ex;
        }

        IReadOnlyList<ResolvedNuGetPackage> fallbackCandidates = [];
        if (decompiled == null &&
            string.IsNullOrWhiteSpace(request.File) &&
            _packageResolver != null &&
            (!string.IsNullOrWhiteSpace(request.Assembly) || !string.IsNullOrWhiteSpace(request.Type) || !string.IsNullOrWhiteSpace(request.Symbol)))
        {
            fallbackCandidates = await _packageResolver.ResolveFallbackPackagesOfflineAsync(
                request.Assembly,
                request.Type ?? request.Symbol,
                request.Framework,
                request.WorkingDirectory,
                snapshot,
                ct);

            foreach (var candidate in fallbackCandidates)
            {
                var fallbackCriteria = criteria with
                {
                    Package = candidate,
                    File = null,
                    Line = null,
                    Column = null
                };
                var fallbackDecompiled = await _decompiler.DecompileAsync(null, fallbackCriteria, ct);
                if (fallbackDecompiled != null)
                {
                    return new DecompileResponse(
                        Assembly: fallbackDecompiled.Assembly,
                        Type: fallbackDecompiled.Type,
                        Member: fallbackDecompiled.Member,
                        LanguageVersion: fallbackDecompiled.LanguageVersion,
                        Source: fallbackDecompiled.Source,
                        IsReferenceAssemblyOnly: fallbackDecompiled.IsReferenceAssemblyOnly,
                        SnapshotVersion: snapshot?.SnapshotVersion,
                        Stale: snapshot?.IsStale == true ? true : null,
                        PackageId: candidate.PackageId,
                        PackageVersion: candidate.Version,
                        TargetFramework: candidate.TargetFramework,
                        PackageVersionSource: candidate.ResolutionSource);
                }
            }
        }

        if (decompiled == null)
        {
            if (workspaceException != null &&
                workspaceException is not NavException { Code: "SOLUTION_REQUIRED" })
            {
                ExceptionDispatchInfo.Capture(workspaceException).Throw();
            }

            var restoreInfo = snapshot?.RestoreInfo ?? _workspace.GetRestoreInfo();
            var nugetPath = WorkspaceDiagnosticHelper.ResolveNuGetPackagesPath(_packageResolver, request.WorkingDirectory, snapshot?.SolutionPath);

            if (restoreInfo is { IsRestored: false } || restoreRequiredEx != null)
            {
                var targetDesc = FormatTargetDescription(request);
                var details = WorkspaceDiagnosticHelper.BuildUnrestoredFailureDetails(
                    $"'{targetDesc}'",
                    restoreInfo,
                    fallbackCandidates,
                    nugetPath,
                    request.Assembly);
                var message = restoreRequiredEx != null
                    ? $"{restoreRequiredEx.Message} {details}".Trim()
                    : $"Failed to resolve or decompile '{targetDesc}'. {details}".Trim();

                throw new NavException(
                    restoreRequiredEx?.Code ?? "DECOMPILATION_FAILED",
                    message,
                    hint: WorkspaceDiagnosticHelper.BuildUnrestoredHint(request.Assembly),
                    workspaceRestored: false,
                    nuGetPackagesPath: nugetPath);
            }

            throw new NavException("DECOMPILATION_FAILED", "Failed to resolve or decompile the requested symbol or assembly.");
        }

        return new DecompileResponse(
            Assembly: decompiled.Assembly,
            Type: decompiled.Type,
            Member: decompiled.Member,
            LanguageVersion: decompiled.LanguageVersion,
            Source: decompiled.Source,
            IsReferenceAssemblyOnly: decompiled.IsReferenceAssemblyOnly,
            SnapshotVersion: snapshot?.SnapshotVersion,
            Stale: snapshot?.IsStale == true ? true : null);
    }

    private static string FormatTargetDescription(DecompileRequest request)
    {
        if (!string.IsNullOrWhiteSpace(request.Type))
        {
            return !string.IsNullOrWhiteSpace(request.Member)
                ? $"{request.Type}.{request.Member}"
                : request.Type;
        }

        return request.Symbol ?? request.Assembly ?? "(unknown)";
    }
}
