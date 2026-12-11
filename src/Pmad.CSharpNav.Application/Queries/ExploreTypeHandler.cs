using System.Runtime.ExceptionServices;
using Pmad.CSharpNav.Application.Exceptions;
using Pmad.CSharpNav.Application.Ports;
using Pmad.CSharpNav.Contracts;
using Pmad.CSharpNav.Domain;

namespace Pmad.CSharpNav.Application.Queries;

public sealed class ExploreTypeHandler
{
    private readonly ISolutionWorkspace _workspace;
    private readonly ITypeExplorer _explorer;
    private readonly INuGetPackageResolver? _packageResolver;

    public ExploreTypeHandler(
        ISolutionWorkspace workspace,
        ITypeExplorer explorer,
        INuGetPackageResolver? packageResolver = null)
    {
        _workspace = workspace;
        _explorer = explorer;
        _packageResolver = packageResolver;
    }

    public async Task<ExploreTypeResponse> HandleAsync(ExploreTypeRequest request, CancellationToken ct = default)
    {
        var options = new ExploreOptions(
            NoInherited: request.NoInherited,
            Access: request.Access,
            Framework: request.Framework,
            Assembly: request.Assembly);

        IWorkspaceSnapshot? snapshot = null;
        TypeExplorationResult? result = null;
        ResolvedNuGetPackage? resolvedPackage = null;

        if (!string.IsNullOrWhiteSpace(request.Package))
        {
            if (!string.IsNullOrWhiteSpace(request.File))
            {
                throw new NavException("INVALID_REQUEST", "--package cannot be combined with --file.");
            }

            if (string.IsNullOrWhiteSpace(request.Type))
            {
                throw new NavException("INVALID_REQUEST", "--type must be specified when using --package.");
            }

            if (_packageResolver == null)
            {
                throw new NavException("NUGET_SOURCE_UNAVAILABLE", "NuGet package resolver is not configured.");
            }

            snapshot = _workspace.TryGetCurrentSnapshot();
            resolvedPackage = await _packageResolver.ResolvePackageAsync(
                request.Package,
                request.Framework,
                request.NuGetSource,
                request.WorkingDirectory,
                snapshot,
                request.PackageVersion,
                ct);

            result = await _explorer.ExploreTypeInPackageAsync(resolvedPackage, request.Type, options, ct);
            if (result == null)
            {
                var cacheNote = !string.IsNullOrWhiteSpace(resolvedPackage.NuGetPackagesPath)
                    ? $"; NUGET_PACKAGES: '{resolvedPackage.NuGetPackagesPath}'"
                    : string.Empty;
                throw new NavException(
                    "TYPE_NOT_FOUND",
                    $"No type matching '{request.Type}' was found in cached package '{resolvedPackage.PackageId}@{resolvedPackage.Version}' (TFM: {resolvedPackage.TargetFramework}{cacheNote}).",
                    hint: $"Package '{resolvedPackage.PackageId}@{resolvedPackage.Version}' was loaded, but '{request.Type}' was not found in its assemblies. Run 'csnav search --package {resolvedPackage.PackageId}@{resolvedPackage.Version} --kind type' to list available types.",
                    nuGetPackagesPath: resolvedPackage.NuGetPackagesPath);
            }
        }
        else
        {
            if (!string.IsNullOrWhiteSpace(request.PackageVersion) ||
                !string.IsNullOrWhiteSpace(request.NuGetSource))
            {
                throw new NavException("INVALID_REQUEST", "--package-version and --nuget-source require --package.");
            }

            if (!string.IsNullOrWhiteSpace(request.File))
            {
                snapshot = await _workspace.GetCurrentSnapshotAsync(ct);
                var line = request.Line ?? 1;
                var col = request.Column ?? 1;
                result = await _explorer.ExploreTypeAtLocationAsync(
                    snapshot,
                    request.File,
                    line,
                    col,
                    options,
                    ct);

                if (result == null)
                {
                    var restoreInfo = snapshot.RestoreInfo ?? _workspace.GetRestoreInfo();
                    if (restoreInfo is { IsRestored: false })
                    {
                        var nugetPath = WorkspaceDiagnosticHelper.ResolveNuGetPackagesPath(_packageResolver, request.WorkingDirectory, snapshot.SolutionPath);
                        throw new NavException(
                            "TYPE_NOT_FOUND",
                            $"No type expression could be evaluated at {request.File}:{line}:{col}. {WorkspaceDiagnosticHelper.FormatUnrestoredPrefix(restoreInfo)}",
                            hint: WorkspaceDiagnosticHelper.BuildUnrestoredHint(),
                            workspaceRestored: false,
                            nuGetPackagesPath: nugetPath);
                    }

                    throw new NavException(
                        "TYPE_NOT_FOUND",
                        $"No type expression could be evaluated at {request.File}:{line}:{col}");
                }
            }
            else if (!string.IsNullOrWhiteSpace(request.Type))
            {
                Exception? workspaceException = null;
                try
                {
                    snapshot = await _workspace.GetCurrentSnapshotAsync(ct);
                }
                catch (Exception ex) when (!ct.IsCancellationRequested)
                {
                    workspaceException = ex;
                    // Allow standalone NUGET_PACKAGES / BCL inspection even when workspace is unavailable
                }

                if (snapshot != null)
                {
                    result = await _explorer.ExploreTypeByNameAsync(snapshot, request.Type, options, ct);
                }

                IReadOnlyList<ResolvedNuGetPackage> fallbackCandidates = [];
                if (result == null && _packageResolver != null)
                {
                    fallbackCandidates = await _packageResolver.ResolveFallbackPackagesOfflineAsync(
                        request.Assembly,
                        request.Type,
                        request.Framework,
                        request.WorkingDirectory,
                        snapshot,
                        ct);

                    foreach (var candidate in fallbackCandidates)
                    {
                        var candidateResult = await _explorer.ExploreTypeInPackageAsync(candidate, request.Type, options, ct);
                        if (candidateResult != null)
                        {
                            resolvedPackage = candidate;
                            result = candidateResult;
                            break;
                        }
                    }
                }

                result ??= await _explorer.ExploreTypeInRuntimeAsync(request.Type, options, ct);

                if (result == null)
                {
                    if (workspaceException != null &&
                        workspaceException is not NavException { Code: "SOLUTION_REQUIRED" })
                    {
                        ExceptionDispatchInfo.Capture(workspaceException).Throw();
                    }

                    var restoreInfo = snapshot?.RestoreInfo ?? _workspace.GetRestoreInfo();
                    var nugetPath = WorkspaceDiagnosticHelper.ResolveNuGetPackagesPath(_packageResolver, request.WorkingDirectory, snapshot?.SolutionPath);
                    if (restoreInfo is { IsRestored: false })
                    {
                        var details = WorkspaceDiagnosticHelper.BuildUnrestoredFailureDetails(
                            $"Type '{request.Type}'",
                            restoreInfo,
                            fallbackCandidates,
                            nugetPath,
                            request.Assembly);
                        throw new NavException(
                            "TYPE_NOT_FOUND",
                            $"No type matching '{request.Type}' was found. {details}".Trim(),
                            hint: WorkspaceDiagnosticHelper.BuildUnrestoredHint(request.Assembly),
                            workspaceRestored: false,
                            nuGetPackagesPath: nugetPath);
                    }

                    throw new NavException(
                        "TYPE_NOT_FOUND",
                        $"No type matching '{request.Type}' was found.");
                }
            }
            else
            {
                throw new NavException("INVALID_REQUEST", "Either Type or File+Line+Column must be provided.");
            }
        }

        var typeSummary = new TypeSummaryDto(
            Name: result.Name,
            FullName: result.FullName,
            Kind: result.Kind.ToString(),
            Accessibility: result.Accessibility.ToString(),
            Modifiers: result.Modifiers,
            BaseType: result.BaseType,
            Interfaces: result.Interfaces,
            Summary: result.Summary);

        var limit = Math.Clamp(request.Limit, 1, NavConstants.MaxLimit);
        var offset = Math.Max(0, request.Offset);
        var totalMembers = result.Members.Count;
        var pagedMembers = result.Members.Skip(offset).Take(limit).ToList();
        var truncated = (offset + pagedMembers.Count) < totalMembers;
        var nextOffset = truncated ? offset + pagedMembers.Count : (int?)null;

        // Group members by kind
        var constructors = pagedMembers
            .Where(m => m.Kind == SymbolKind.Constructor)
            .Select(MapMember)
            .ToList();

        var properties = pagedMembers
            .Where(m => m.Kind == SymbolKind.Property)
            .Select(MapMember)
            .ToList();

        var methods = pagedMembers
            .Where(m => m.Kind == SymbolKind.Method)
            .Select(MapMember)
            .ToList();

        var fields = pagedMembers
            .Where(m => m.Kind == SymbolKind.Field)
            .Select(MapMember)
            .ToList();

        var events = pagedMembers
            .Where(m => m.Kind == SymbolKind.Event)
            .Select(MapMember)
            .ToList();

        return new ExploreTypeResponse(
            Type: typeSummary,
            Constructors: constructors.Count > 0 ? constructors : null,
            Properties: properties.Count > 0 ? properties : null,
            Methods: methods.Count > 0 ? methods : null,
            Fields: fields.Count > 0 ? fields : null,
            Events: events.Count > 0 ? events : null,
            SnapshotVersion: snapshot?.SnapshotVersion,
            Stale: snapshot?.IsStale == true ? true : null,
            TotalMembers: totalMembers,
            Offset: offset,
            Limit: limit,
            Truncated: truncated,
            NextOffset: nextOffset,
            PackageId: resolvedPackage?.PackageId,
            PackageVersion: resolvedPackage?.Version,
            TargetFramework: resolvedPackage?.TargetFramework,
            PackageVersionSource: resolvedPackage?.ResolutionSource);
    }

    private static MemberSummaryDto MapMember(TypeMemberInfo m) =>
        new(
            Name: m.Name,
            Kind: m.Kind.ToString(),
            Signature: m.Signature,
            Accessors: m.Accessors,
            ReturnType: m.ReturnType,
            Summary: m.Summary,
            Modifiers: m.Modifiers.Count > 0 ? m.Modifiers : null);
}
