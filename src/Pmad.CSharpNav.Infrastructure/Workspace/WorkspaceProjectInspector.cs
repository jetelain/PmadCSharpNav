using System.Text.RegularExpressions;
using System.Xml.Linq;
using Microsoft.CodeAnalysis;
using Pmad.CSharpNav.Application.Ports;
using Pmad.CSharpNav.Contracts;

namespace Pmad.CSharpNav.Infrastructure.Workspace;

internal sealed record DeclaredPackageReference(
    string PackageId,
    string? Version,
    string SourceFile);

internal sealed record WorkspaceProjectMetadata(
    IReadOnlyList<string> ProjectFiles,
    IReadOnlyList<DeclaredPackageReference> PackageReferences,
    IReadOnlyDictionary<string, string> CentralPackageVersions,
    IReadOnlyList<string> TargetFrameworks,
    WorkspaceRestoreInfo RestoreInfo,
    IReadOnlyList<string>? AssetsFilePaths = null,
    IReadOnlyList<string>? PackagesLockFilePaths = null);

/// <summary>
/// Strictly read-only inspector for solution/project files, Directory.Build.props,
/// Directory.Packages.props (Central Package Management), and obj/project.assets.json state.
/// </summary>
internal static partial class WorkspaceProjectInspector
{
    private const int MaxImportDepth = 32;

    private static readonly StringComparer s_pathComparer = OperatingSystem.IsWindows()
        ? StringComparer.OrdinalIgnoreCase
        : StringComparer.Ordinal;

    private sealed class OutputPathAnchors
    {
        public string? BaseIntermediateOutputPath { get; set; }
        public string? UseArtifactsAnchorDir { get; set; }
        public string? ArtifactsPathAnchorDir { get; set; }
    }

    private sealed class PackageRefEqualityComparer : IEqualityComparer<(string PackageId, string? Version, string SourceFile)>
    {
        public bool Equals((string PackageId, string? Version, string SourceFile) x, (string PackageId, string? Version, string SourceFile) y) =>
            string.Equals(x.PackageId, y.PackageId, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(x.Version, y.Version, StringComparison.OrdinalIgnoreCase) &&
            s_pathComparer.Equals(x.SourceFile, y.SourceFile);

        public int GetHashCode((string PackageId, string? Version, string SourceFile) obj) =>
            HashCode.Combine(
                StringComparer.OrdinalIgnoreCase.GetHashCode(obj.PackageId),
                obj.Version != null ? StringComparer.OrdinalIgnoreCase.GetHashCode(obj.Version) : 0,
                s_pathComparer.GetHashCode(obj.SourceFile));
    }

    [GeneratedRegex(@"Project\(""[^""]*""\)\s*=\s*""[^""]*""\s*,\s*""([^""]+\.csproj)""", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex SlnProjectRegex();

    [GeneratedRegex(@"\$\(([A-Za-z0-9_.-]+)\)")]
    private static partial Regex MsBuildPropertyRegex();

    [GeneratedRegex(@"\$\(\[MSBuild\]::GetPathOfFileAbove\(\s*(?:['""]([^'""]+)['""]|(\$\(MSBuildThisFile\)|\$\(MSBuildThisFileName\)\$\(MSBuildThisFileExtension\)))(?:\s*,\s*['""]?((?:[^'""()]|\$\([^)]*\))*)['""]?)?\s*\)\)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex GetPathOfFileAboveRegex();

    [GeneratedRegex(@"\$\(\[MSBuild\]::GetDirectoryNameOfFileAbove\(\s*['""]?((?:[^'""(),]|\$\([^)]*\))*)['""]?\s*,\s*['""]?((?:[^'""()]|\$\([^)]*\))*)['""]?\s*\)\)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex GetDirectoryNameOfFileAboveRegex();

    [GeneratedRegex(@"^\s*'([^']*)'\s*(==|!=)\s*'([^']*)'\s*$", RegexOptions.CultureInvariant)]
    private static partial Regex MsBuildQuotedConditionRegex();

    [GeneratedRegex(@"^\s*(?:'([^']*)'|([^=!<>\s']*))\s*(==|!=)\s*(?:'([^']*)'|([^=!<>\s']*))\s*$", RegexOptions.CultureInvariant)]
    private static partial Regex MsBuildEqualityConditionRegex();

    private enum MsBuildParseMode
    {
        Full,
        PropertiesAndImportsOnly,
        ItemsOnly
    }

    public static WorkspaceProjectMetadata Inspect(
        string? solutionPath,
        string? workspaceDirectory,
        Solution? roslynSolution = null,
        IReadOnlyList<string>? msbuildDiagnostics = null)
    {
        var projectFiles = DiscoverProjectFiles(solutionPath, workspaceDirectory, roslynSolution);
        var packageRefs = new List<DeclaredPackageReference>();
        var centralVersions = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var tfms = new List<string>();
        var seenTfms = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var unrestoredProjects = new List<string>();
        var seenUnrestoredPaths = new HashSet<string>(s_pathComparer);
        var assetsFilePaths = new List<string>();
        var seenAssetsPaths = new HashSet<string>(s_pathComparer);
        var lockFilePaths = new List<string>();
        var seenLockPaths = new HashSet<string>(s_pathComparer);
        var xmlCache = new Dictionary<string, XDocument?>(s_pathComparer);
        var dirFileCache = new Dictionary<string, string[]?>(s_pathComparer);

        string? solutionDirProp = null;
        if (!string.IsNullOrWhiteSpace(solutionPath) && !NavDiscovery.IsStandalone(solutionPath))
        {
            var slnDir = Path.GetDirectoryName(Path.GetFullPath(solutionPath));
            if (!string.IsNullOrWhiteSpace(slnDir))
            {
                solutionDirProp = slnDir.EndsWith(Path.DirectorySeparatorChar)
                    ? slnDir
                    : slnDir + Path.DirectorySeparatorChar;
            }
        }

        foreach (var projFile in projectFiles)
        {
            var projDir = Path.GetDirectoryName(projFile);
            if (string.IsNullOrWhiteSpace(projDir))
            {
                continue;
            }

            var projName = Path.GetFileNameWithoutExtension(projFile);
            var projDirWithSep = projDir.EndsWith(Path.DirectorySeparatorChar)
                ? projDir
                : projDir + Path.DirectorySeparatorChar;
            var props = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["MSBuildProjectDirectory"] = projDir,
                ["MSBuildProjectName"] = projName,
                ["MSBuildProjectFile"] = Path.GetFileName(projFile),
                ["MSBuildProjectExtension"] = Path.GetExtension(projFile),
                ["ProjectDir"] = projDirWithSep,
                ["Configuration"] = "Debug",
                ["OS"] = OperatingSystem.IsWindows() ? "Windows_NT" : "Unix"
            };
            if (solutionDirProp != null)
            {
                props["SolutionDir"] = solutionDirProp;
            }

            var baseProps = new Dictionary<string, string>(props, StringComparer.OrdinalIgnoreCase);

            var anchors = new OutputPathAnchors();
            var emptyLocalCentral = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var emptyProjPkgs = new Dictionary<string, (string? Version, string? VersionOverride, string SourceFile)>(StringComparer.OrdinalIgnoreCase);
            var emptyGlobalPkgs = new Dictionary<string, (string? Version, string SourceFile)>(StringComparer.OrdinalIgnoreCase);
            var declaredTfms = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            // 1. Pass 1: properties and imports in MSBuild evaluation order:
            //    Directory.Build.props chain -> .csproj -> Directory.Packages.props chain
            var buildPropsChain = FindPropsChain(projDir, "Directory.Build.props", xmlCache, dirFileCache, props);
            var activeBuildPropsChain = new List<string>(buildPropsChain.Count);
            var visitedBuildProps = new HashSet<string>(s_pathComparer);
            foreach (var propsFile in buildPropsChain)
            {
                if (IsPropFalse(props, "ImportDirectoryBuildProps"))
                {
                    break;
                }

                activeBuildPropsChain.Add(propsFile);
                ParseMsBuildFile(
                    propsFile, props, emptyLocalCentral, emptyProjPkgs, emptyGlobalPkgs, declaredTfms,
                    visitedBuildProps, xmlCache, dirFileCache, anchors, MsBuildParseMode.PropertiesAndImportsOnly);
            }

            var visitedProjProps = new HashSet<string>(s_pathComparer);
            ParseMsBuildFile(
                projFile, props, emptyLocalCentral, emptyProjPkgs, emptyGlobalPkgs, declaredTfms,
                visitedProjProps, xmlCache, dirFileCache, anchors, MsBuildParseMode.PropertiesAndImportsOnly);

            var explicitProjectCpmOptOut = IsPropFalse(props, "ManagePackageVersionsCentrally");

            var activePackagesPropsChain = new List<string>();
            if (!IsPropFalse(props, "ImportDirectoryPackagesProps"))
            {
                var packagesPropsChain = FindPropsChain(projDir, "Directory.Packages.props", xmlCache, dirFileCache, props);
                var visitedPkgProps = new HashSet<string>(s_pathComparer);
                foreach (var propsFile in packagesPropsChain)
                {
                    if (IsPropFalse(props, "ImportDirectoryPackagesProps"))
                    {
                        break;
                    }

                    activePackagesPropsChain.Add(propsFile);
                    ParseMsBuildFile(
                        propsFile, props, emptyLocalCentral, emptyProjPkgs, emptyGlobalPkgs, declaredTfms,
                        visitedPkgProps, xmlCache, dirFileCache, anchors, MsBuildParseMode.PropertiesAndImportsOnly);
                }
            }

            var cpmEnabled = !explicitProjectCpmOptOut && IsPropTrue(props, "ManagePackageVersionsCentrally");

            var projectTfms = CollectEffectiveTfms(props, seenTfms, tfms);

            // 2. Pass 2: for multi-targeted projects, re-evaluate properties, imports, and items per TargetFramework
            //    so TFM-conditioned <PropertyGroup>s / <Import>s cannot overwrite or leak across TFMs.
            var multiTargetPass = projectTfms.Count > 0 && !props.ContainsKey("TargetFramework");
            IReadOnlyList<string?> evalTfms = multiTargetPass ? projectTfms : new string?[] { null };
            var projectSeenPackages = new HashSet<(string PackageId, string? Version, string SourceFile)>(
                new PackageRefEqualityComparer());

            foreach (var tfm in evalTfms)
            {
                Dictionary<string, string> evalProps;
                HashSet<string> evalDeclaredTfms;
                List<string> evalBuildPropsChain;
                List<string> evalPackagesPropsChain;
                bool evalCpmEnabled;

                if (multiTargetPass)
                {
                    evalProps = new Dictionary<string, string>(baseProps, StringComparer.OrdinalIgnoreCase)
                    {
                        ["TargetFramework"] = tfm!
                    };
                    evalDeclaredTfms = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { tfm! };

                    var rawBuildChain = FindPropsChain(projDir, "Directory.Build.props", xmlCache, dirFileCache, evalProps);
                    evalBuildPropsChain = new List<string>(rawBuildChain.Count);
                    var visitedEvalBuildProps = new HashSet<string>(s_pathComparer);
                    foreach (var propsFile in rawBuildChain)
                    {
                        if (IsPropFalse(evalProps, "ImportDirectoryBuildProps"))
                        {
                            break;
                        }

                        evalBuildPropsChain.Add(propsFile);
                        ParseMsBuildFile(
                            propsFile, evalProps, emptyLocalCentral, emptyProjPkgs, emptyGlobalPkgs, evalDeclaredTfms,
                            visitedEvalBuildProps, xmlCache, dirFileCache, anchors: null, MsBuildParseMode.PropertiesAndImportsOnly,
                            lockTargetFramework: true);
                    }

                    var visitedEvalProjProps = new HashSet<string>(s_pathComparer);
                    ParseMsBuildFile(
                        projFile, evalProps, emptyLocalCentral, emptyProjPkgs, emptyGlobalPkgs, evalDeclaredTfms,
                        visitedEvalProjProps, xmlCache, dirFileCache, anchors: null, MsBuildParseMode.PropertiesAndImportsOnly,
                        lockTargetFramework: true);

                    var evalExplicitOptOut = IsPropFalse(evalProps, "ManagePackageVersionsCentrally");

                    evalPackagesPropsChain = new List<string>();
                    if (!IsPropFalse(evalProps, "ImportDirectoryPackagesProps"))
                    {
                        var rawPkgChain = FindPropsChain(projDir, "Directory.Packages.props", xmlCache, dirFileCache, evalProps);
                        var visitedEvalPkgProps = new HashSet<string>(s_pathComparer);
                        foreach (var propsFile in rawPkgChain)
                        {
                            if (IsPropFalse(evalProps, "ImportDirectoryPackagesProps"))
                            {
                                break;
                            }

                            evalPackagesPropsChain.Add(propsFile);
                            ParseMsBuildFile(
                                propsFile, evalProps, emptyLocalCentral, emptyProjPkgs, emptyGlobalPkgs, evalDeclaredTfms,
                                visitedEvalPkgProps, xmlCache, dirFileCache, anchors: null, MsBuildParseMode.PropertiesAndImportsOnly,
                                lockTargetFramework: true);
                        }
                    }

                    evalCpmEnabled = !evalExplicitOptOut && IsPropTrue(evalProps, "ManagePackageVersionsCentrally");
                }
                else
                {
                    evalProps = props;
                    evalDeclaredTfms = declaredTfms;
                    evalBuildPropsChain = activeBuildPropsChain;
                    evalPackagesPropsChain = activePackagesPropsChain;
                    evalCpmEnabled = cpmEnabled;
                }

                var localCentralVersions = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                var projectPackages = new Dictionary<string, (string? Version, string? VersionOverride, string SourceFile)>(StringComparer.OrdinalIgnoreCase);
                var globalPackages = new Dictionary<string, (string? Version, string SourceFile)>(StringComparer.OrdinalIgnoreCase);

                var visitedBuildItems = new HashSet<string>(s_pathComparer);
                foreach (var propsFile in evalBuildPropsChain)
                {
                    ParseMsBuildFile(
                        propsFile, evalProps, localCentralVersions, projectPackages, globalPackages, evalDeclaredTfms,
                        visitedBuildItems, xmlCache, dirFileCache, anchors: null, MsBuildParseMode.ItemsOnly,
                        lockTargetFramework: multiTargetPass);
                }

                var visitedPkgItems = new HashSet<string>(s_pathComparer);
                foreach (var propsFile in evalPackagesPropsChain)
                {
                    ParseMsBuildFile(
                        propsFile, evalProps, localCentralVersions, projectPackages, globalPackages, evalDeclaredTfms,
                        visitedPkgItems, xmlCache, dirFileCache, anchors: null, MsBuildParseMode.ItemsOnly,
                        lockTargetFramework: multiTargetPass);
                }

                var visitedProjItems = new HashSet<string>(s_pathComparer);
                ParseMsBuildFile(
                    projFile, evalProps, localCentralVersions, projectPackages, globalPackages, evalDeclaredTfms,
                    visitedProjItems, xmlCache, dirFileCache, anchors: null, MsBuildParseMode.ItemsOnly,
                    lockTargetFramework: multiTargetPass);

                ApplyResolvedPackages(
                    evalCpmEnabled, evalProps, localCentralVersions, projectPackages, globalPackages,
                    centralVersions, packageRefs, projectSeenPackages);
            }

            // 3. Check obj/project.assets.json (supporting BaseIntermediateOutputPath, MSBuildProjectExtensionsPath, and ArtifactsPath)
            var assetsPath = ResolveAssetsFilePath(projDir, projName, props, anchors);
            if (File.Exists(assetsPath))
            {
                if (seenAssetsPaths.Add(assetsPath))
                {
                    assetsFilePaths.Add(assetsPath);
                }
            }
            else if (seenUnrestoredPaths.Add(projFile))
            {
                unrestoredProjects.Add(projName);
            }

            var lockPath = Path.Combine(projDir, "packages.lock.json");
            if (File.Exists(lockPath) && seenLockPaths.Add(lockPath))
            {
                lockFilePaths.Add(lockPath);
            }
        }

        // Also include any Directory.Packages.props / Directory.Build.props discovered directly from workspaceDirectory
        // when no project files were found (e.g., standalone invocation inside a repo subdir).
        if (projectFiles.Count == 0 && !string.IsNullOrWhiteSpace(workspaceDirectory) && Directory.Exists(workspaceDirectory))
        {
            var props = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["Configuration"] = "Debug",
                ["OS"] = OperatingSystem.IsWindows() ? "Windows_NT" : "Unix"
            };
            if (solutionDirProp != null)
            {
                props["SolutionDir"] = solutionDirProp;
            }
            var localCentralVersions = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var projectPackages = new Dictionary<string, (string? Version, string? VersionOverride, string SourceFile)>(StringComparer.OrdinalIgnoreCase);
            var globalPackages = new Dictionary<string, (string? Version, string SourceFile)>(StringComparer.OrdinalIgnoreCase);
            var declaredTfms = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var visitedBuild = new HashSet<string>(s_pathComparer);
            var visitedPkg = new HashSet<string>(s_pathComparer);
            var baseProps = new Dictionary<string, string>(props, StringComparer.OrdinalIgnoreCase);

            var anchors = new OutputPathAnchors();

            foreach (var file in FindPropsChain(workspaceDirectory, "Directory.Build.props", xmlCache, dirFileCache, props))
            {
                if (IsPropFalse(props, "ImportDirectoryBuildProps"))
                {
                    break;
                }
                ParseMsBuildFile(file, props, localCentralVersions, projectPackages, globalPackages, declaredTfms, visitedBuild, xmlCache, dirFileCache, anchors, MsBuildParseMode.Full);
            }

            var explicitCpmOptOut = IsPropFalse(props, "ManagePackageVersionsCentrally");

            if (!IsPropFalse(props, "ImportDirectoryPackagesProps"))
            {
                foreach (var file in FindPropsChain(workspaceDirectory, "Directory.Packages.props", xmlCache, dirFileCache, props))
                {
                    if (IsPropFalse(props, "ImportDirectoryPackagesProps"))
                    {
                        break;
                    }
                    ParseMsBuildFile(file, props, localCentralVersions, projectPackages, globalPackages, declaredTfms, visitedPkg, xmlCache, dirFileCache, anchors, MsBuildParseMode.Full);
                }
            }

            var cpmEnabled = !explicitCpmOptOut && IsPropTrue(props, "ManagePackageVersionsCentrally");

            ApplyResolvedPackages(
                cpmEnabled, props, localCentralVersions, projectPackages, globalPackages,
                centralVersions, packageRefs, seenSet: null);

            CollectEffectiveTfms(props, seenTfms, tfms);
        }

        var restoreDiagnostics = (msbuildDiagnostics ?? [])
            .Where(d => !string.IsNullOrWhiteSpace(d) &&
                        (d.Contains("NETSDK1004", StringComparison.OrdinalIgnoreCase) ||
                         d.Contains("NETSDK1064", StringComparison.OrdinalIgnoreCase) ||
                         d.Contains("project.assets.json", StringComparison.OrdinalIgnoreCase)))
            .Distinct(StringComparer.Ordinal)
            .ToList();

        var isRestored = unrestoredProjects.Count == 0 && restoreDiagnostics.Count == 0;
        var restoreInfo = new WorkspaceRestoreInfo(
            IsRestored: isRestored,
            TotalProjectCount: projectFiles.Count,
            UnrestoredProjectCount: unrestoredProjects.Count,
            UnrestoredProjects: unrestoredProjects,
            Diagnostics: restoreDiagnostics);

        return new WorkspaceProjectMetadata(
            ProjectFiles: projectFiles,
            PackageReferences: packageRefs,
            CentralPackageVersions: centralVersions,
            TargetFrameworks: tfms,
            RestoreInfo: restoreInfo,
            AssetsFilePaths: assetsFilePaths,
            PackagesLockFilePaths: lockFilePaths);
    }

    private static bool IsPropTrue(Dictionary<string, string> props, string name) =>
        props.TryGetValue(name, out var val) &&
        string.Equals(val.Trim(), "true", StringComparison.OrdinalIgnoreCase);

    private static bool IsPropFalse(Dictionary<string, string> props, string name) =>
        props.TryGetValue(name, out var val) &&
        string.Equals(val.Trim(), "false", StringComparison.OrdinalIgnoreCase);

    private static void ApplyResolvedPackages(
        bool cpmEnabled,
        Dictionary<string, string> props,
        Dictionary<string, string> localCentralVersions,
        Dictionary<string, (string? Version, string? VersionOverride, string SourceFile)> projectPackages,
        Dictionary<string, (string? Version, string SourceFile)> globalPackages,
        Dictionary<string, string> centralVersions,
        List<DeclaredPackageReference> packageRefs,
        HashSet<(string PackageId, string? Version, string SourceFile)>? seenSet)
    {
        if (cpmEnabled)
        {
            foreach (var kvp in localCentralVersions)
            {
                var expanded = ExpandAndValidateValue(kvp.Value, props);
                if (!string.IsNullOrWhiteSpace(expanded))
                {
                    centralVersions[kvp.Key] = expanded;
                }
            }

            foreach (var g in globalPackages)
            {
                if (!projectPackages.ContainsKey(g.Key))
                {
                    projectPackages[g.Key] = (g.Value.Version, null, g.Value.SourceFile);
                }
            }
        }

        foreach (var kvp in projectPackages)
        {
            var rawVer = !string.IsNullOrWhiteSpace(kvp.Value.VersionOverride)
                ? kvp.Value.VersionOverride
                : kvp.Value.Version;

            var expandedVer = ExpandAndValidateValue(rawVer, props);

            if (string.IsNullOrWhiteSpace(expandedVer) &&
                cpmEnabled &&
                localCentralVersions.TryGetValue(kvp.Key, out var centralVer))
            {
                expandedVer = ExpandAndValidateValue(centralVer, props);
            }

            var key = (kvp.Key, expandedVer, kvp.Value.SourceFile);
            if (seenSet == null || seenSet.Add(key))
            {
                packageRefs.Add(new DeclaredPackageReference(kvp.Key, expandedVer, kvp.Value.SourceFile));
            }
        }
    }

    private static List<string> CollectEffectiveTfms(
        Dictionary<string, string> props,
        HashSet<string> seenTfms,
        List<string> tfms)
    {
        var projectTfms = new List<string>();
        var raw = props.TryGetValue("TargetFrameworks", out var multi) && !string.IsNullOrWhiteSpace(multi)
            ? multi
            : (props.TryGetValue("TargetFramework", out var single) ? single : null);

        if (string.IsNullOrWhiteSpace(raw))
        {
            return projectTfms;
        }

        var expanded = ExpandProperties(raw, props);
        if (string.IsNullOrWhiteSpace(expanded))
        {
            return projectTfms;
        }

        var projectSeen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var part in expanded.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (!part.Contains("$(", StringComparison.Ordinal))
            {
                if (projectSeen.Add(part))
                {
                    projectTfms.Add(part);
                }
                if (seenTfms.Add(part))
                {
                    tfms.Add(part);
                }
            }
        }

        return projectTfms;
    }

    private static string ResolveAssetsFilePath(
        string projDir,
        string projName,
        Dictionary<string, string> props,
        OutputPathAnchors anchors)
    {
        if (props.TryGetValue("MSBuildProjectExtensionsPath", out var rawExtensionsPath) &&
            ExpandAndValidateValue(rawExtensionsPath, props) is { } expandedExt)
        {
            var normExt = expandedExt.Replace('\\', Path.DirectorySeparatorChar).Replace('/', Path.DirectorySeparatorChar);
            var extDir = Path.IsPathRooted(normExt) ? normExt : Path.GetFullPath(normExt, projDir);
            return Path.Combine(extDir, "project.assets.json");
        }

        if (props.TryGetValue("RestoreOutputPath", out var rawRestorePath) &&
            ExpandAndValidateValue(rawRestorePath, props) is { } expandedRestore)
        {
            var normRestore = expandedRestore.Replace('\\', Path.DirectorySeparatorChar).Replace('/', Path.DirectorySeparatorChar);
            var restoreDir = Path.IsPathRooted(normRestore) ? normRestore : Path.GetFullPath(normRestore, projDir);
            return Path.Combine(restoreDir, "project.assets.json");
        }

        var expandedInterm = ExpandAndValidateValue(anchors.BaseIntermediateOutputPath, props);
        if (!string.IsNullOrWhiteSpace(expandedInterm))
        {
            var normInterm = expandedInterm.Replace('\\', Path.DirectorySeparatorChar).Replace('/', Path.DirectorySeparatorChar);
            var intermDir = Path.IsPathRooted(normInterm) ? normInterm : Path.GetFullPath(normInterm, projDir);
            return Path.Combine(intermDir, "project.assets.json");
        }

        var explicitUseArtifactsFalse = IsPropFalse(props, "UseArtifactsOutput");
        var expandedArtifacts = props.TryGetValue("ArtifactsPath", out var rawArtifactsPath)
            ? ExpandAndValidateValue(rawArtifactsPath, props)
            : null;

        if (!explicitUseArtifactsFalse &&
            (IsPropTrue(props, "UseArtifactsOutput") || !string.IsNullOrWhiteSpace(expandedArtifacts)))
        {
            string artifactsDir;
            if (!string.IsNullOrWhiteSpace(expandedArtifacts))
            {
                var anchor = anchors.ArtifactsPathAnchorDir ?? anchors.UseArtifactsAnchorDir ?? projDir;
                var normArt = expandedArtifacts.Replace('\\', Path.DirectorySeparatorChar).Replace('/', Path.DirectorySeparatorChar);
                artifactsDir = Path.IsPathRooted(normArt) ? normArt : Path.GetFullPath(normArt, anchor);
            }
            else
            {
                var anchor = anchors.UseArtifactsAnchorDir ?? projDir;
                artifactsDir = Path.Combine(anchor, "artifacts");
            }

            return Path.Combine(artifactsDir, "obj", projName, "project.assets.json");
        }

        return Path.Combine(projDir, "obj", "project.assets.json");
    }

    private static string? ExpandAndValidateValue(string? value, Dictionary<string, string> props)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        var expanded = ExpandProperties(value, props);
        if (string.IsNullOrWhiteSpace(expanded) || expanded.Contains("$(", StringComparison.Ordinal))
        {
            return null;
        }

        return expanded;
    }

    public static IReadOnlyList<string> DiscoverProjectFiles(
        string? solutionPath,
        string? workspaceDirectory,
        Solution? roslynSolution = null)
    {
        var results = new List<string>();
        var seen = new HashSet<string>(s_pathComparer);

        void AddProjectPath(string? candidate)
        {
            if (string.IsNullOrWhiteSpace(candidate))
            {
                return;
            }
            try
            {
                var full = Path.GetFullPath(candidate);
                if (File.Exists(full) && seen.Add(full))
                {
                    results.Add(full);
                }
            }
            catch
            {
                // Ignore invalid path
            }
        }

        if (roslynSolution != null)
        {
            foreach (var proj in roslynSolution.Projects)
            {
                AddProjectPath(proj.FilePath);
            }
        }

        var targetSolution = solutionPath;
        if (string.IsNullOrWhiteSpace(targetSolution) || NavDiscovery.IsStandalone(targetSolution))
        {
            targetSolution = FindNearestSolutionOrProject(workspaceDirectory);
        }

        if (!string.IsNullOrWhiteSpace(targetSolution) &&
            !NavDiscovery.IsStandalone(targetSolution) &&
            File.Exists(targetSolution))
        {
            var fullTarget = Path.GetFullPath(targetSolution);
            var ext = Path.GetExtension(fullTarget).ToLowerInvariant();
            var baseDir = Path.GetDirectoryName(fullTarget) ?? string.Empty;

            if (ext == ".csproj")
            {
                CollectProjectAndReferences(fullTarget, seen, results);
            }
            else if (ext == ".sln")
            {
                try
                {
                    var text = File.ReadAllText(fullTarget);
                    foreach (Match match in SlnProjectRegex().Matches(text))
                    {
                        try
                        {
                            var rel = match.Groups[1].Value
                                .Replace('\\', Path.DirectorySeparatorChar)
                                .Replace('/', Path.DirectorySeparatorChar);
                            AddProjectPath(Path.GetFullPath(rel, baseDir));
                        }
                        catch
                        {
                            // Ignore malformed individual solution entry
                        }
                    }
                }
                catch
                {
                    // Ignore unreadable sln
                }
            }
            else if (ext == ".slnx")
            {
                try
                {
                    var doc = XDocument.Load(fullTarget);
                    foreach (var el in doc.Descendants().Where(e => string.Equals(e.Name.LocalName, "Project", StringComparison.OrdinalIgnoreCase)))
                    {
                        try
                        {
                            var pathAttr = el.Attributes().FirstOrDefault(a => string.Equals(a.Name.LocalName, "Path", StringComparison.OrdinalIgnoreCase))?.Value;
                            if (!string.IsNullOrWhiteSpace(pathAttr) &&
                                pathAttr.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase))
                            {
                                var rel = pathAttr
                                    .Replace('\\', Path.DirectorySeparatorChar)
                                    .Replace('/', Path.DirectorySeparatorChar);
                                AddProjectPath(Path.GetFullPath(rel, baseDir));
                            }
                        }
                        catch
                        {
                            // Ignore malformed individual solution entry
                        }
                    }
                }
                catch
                {
                    // Ignore unreadable slnx
                }
            }
        }

        return results;
    }

    private static void CollectProjectAndReferences(
        string entryProjectPath,
        HashSet<string> seen,
        List<string> results)
    {
        const int maxProjects = 256;
        var queue = new Queue<string>();
        try
        {
            var entryFull = Path.GetFullPath(entryProjectPath);
            if (File.Exists(entryFull) && seen.Add(entryFull))
            {
                results.Add(entryFull);
                queue.Enqueue(entryFull);
            }
        }
        catch
        {
            return;
        }

        while (queue.Count > 0 && results.Count < maxProjects)
        {
            var current = queue.Dequeue();
            var currentDir = Path.GetDirectoryName(current);
            if (string.IsNullOrWhiteSpace(currentDir))
            {
                continue;
            }

            try
            {
                var doc = XDocument.Load(current);
                if (doc.Root == null)
                {
                    continue;
                }

                var props = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                {
                    ["MSBuildProjectDirectory"] = currentDir,
                    ["MSBuildThisFileDirectory"] = currentDir.EndsWith(Path.DirectorySeparatorChar)
                        ? currentDir
                        : currentDir + Path.DirectorySeparatorChar
                };

                foreach (var el in doc.Root.Descendants()
                             .Where(e => string.Equals(e.Name.LocalName, "ProjectReference", StringComparison.OrdinalIgnoreCase)))
                {
                    var include = GetAttrOrChild(el, "Include", props);
                    if (string.IsNullOrWhiteSpace(include))
                    {
                        continue;
                    }

                    foreach (var part in SplitItemIds(include, props))
                    {
                        if (part.Contains("$(", StringComparison.Ordinal) ||
                            !part.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase))
                        {
                            continue;
                        }

                        var norm = part.Replace('\\', Path.DirectorySeparatorChar).Replace('/', Path.DirectorySeparatorChar);
                        var refFull = Path.IsPathRooted(norm) ? Path.GetFullPath(norm) : Path.GetFullPath(norm, currentDir);
                        if (File.Exists(refFull) && seen.Add(refFull))
                        {
                            results.Add(refFull);
                            queue.Enqueue(refFull);
                            if (results.Count >= maxProjects)
                            {
                                return;
                            }
                        }
                    }
                }
            }
            catch
            {
                // Ignore unreadable project file
            }
        }
    }

    private static string? FindNearestSolutionOrProject(string? startDirectory)
    {
        if (string.IsNullOrWhiteSpace(startDirectory) || !Directory.Exists(startDirectory))
        {
            return null;
        }

        try
        {
            var current = new DirectoryInfo(Path.GetFullPath(startDirectory));
            while (current != null)
            {
                var found = Directory.GetFiles(current.FullName, "*.slnx").OrderBy(p => p, StringComparer.OrdinalIgnoreCase).FirstOrDefault()
                    ?? Directory.GetFiles(current.FullName, "*.sln").OrderBy(p => p, StringComparer.OrdinalIgnoreCase).FirstOrDefault()
                    ?? Directory.GetFiles(current.FullName, "*.csproj").OrderBy(p => p, StringComparer.OrdinalIgnoreCase).FirstOrDefault();
                if (found != null)
                {
                    return found;
                }
                current = current.Parent;
            }
        }
        catch
        {
            // Ignore directory walk errors
        }

        return null;
    }

    private static XDocument? LoadXDocumentCached(string filePath, Dictionary<string, XDocument?> xmlCache)
    {
        var fullPath = Path.GetFullPath(filePath);
        if (xmlCache.TryGetValue(fullPath, out var cached))
        {
            return cached;
        }

        XDocument? doc = null;
        try
        {
            if (File.Exists(fullPath))
            {
                doc = XDocument.Load(fullPath);
            }
        }
        catch
        {
            doc = null;
        }

        xmlCache[fullPath] = doc;
        return doc;
    }

    private static List<string> FindPropsChain(
        string startDir,
        string targetFileName,
        Dictionary<string, XDocument?> xmlCache,
        Dictionary<string, string[]?> dirFileCache,
        Dictionary<string, string> props)
    {
        var chain = new List<string>();
        var visited = new HashSet<string>(s_pathComparer);

        try
        {
            var current = new DirectoryInfo(Path.GetFullPath(startDir));
            while (current != null)
            {
                var match = FindFileCaseInsensitive(current.FullName, targetFileName, dirFileCache);
                if (match != null && visited.Add(match))
                {
                    chain.Add(match);
                    if (!ImportsParentProps(match, targetFileName, xmlCache, props))
                    {
                        break;
                    }
                }
                current = current.Parent;
            }
        }
        catch
        {
            // Ignore filesystem errors
        }

        chain.Reverse(); // Root-most first so child overrides parent
        return chain;
    }

    private static bool ImportsParentProps(
        string filePath,
        string expectedFileName,
        Dictionary<string, XDocument?> xmlCache,
        Dictionary<string, string> props)
    {
        var doc = LoadXDocumentCached(filePath, xmlCache);
        if (doc?.Root == null)
        {
            return false;
        }

        bool CheckImportElement(XElement importEl)
        {
            var importCond = importEl.Attributes().FirstOrDefault(a => string.Equals(a.Name.LocalName, "Condition", StringComparison.OrdinalIgnoreCase))?.Value;
            if (!EvaluateMsBuildCondition(importCond, props))
            {
                return false;
            }

            var projAttr = importEl.Attributes().FirstOrDefault(a => string.Equals(a.Name.LocalName, "Project", StringComparison.OrdinalIgnoreCase))?.Value;
            if (string.IsNullOrWhiteSpace(projAttr))
            {
                return false;
            }

            var m = GetPathOfFileAboveRegex().Match(projAttr);
            if (m.Success)
            {
                if (!string.IsNullOrEmpty(m.Groups[2].Value) ||
                    string.Equals(m.Groups[1].Value, expectedFileName, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }

            var dirAboveMatch = GetDirectoryNameOfFileAboveRegex().Match(projAttr);
            if (dirAboveMatch.Success &&
                string.Equals(dirAboveMatch.Groups[2].Value.Trim(), expectedFileName, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            if (projAttr.Contains("..", StringComparison.Ordinal) &&
                projAttr.Contains(expectedFileName, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            return false;
        }

        foreach (var el in doc.Root.Elements())
        {
            var localName = el.Name.LocalName;
            if (string.Equals(localName, "Import", StringComparison.OrdinalIgnoreCase))
            {
                if (CheckImportElement(el))
                {
                    return true;
                }
            }
            else if (string.Equals(localName, "ImportGroup", StringComparison.OrdinalIgnoreCase))
            {
                var groupCond = el.Attributes().FirstOrDefault(a => string.Equals(a.Name.LocalName, "Condition", StringComparison.OrdinalIgnoreCase))?.Value;
                if (!EvaluateMsBuildCondition(groupCond, props))
                {
                    continue;
                }

                if (el.Elements().Any(c =>
                        string.Equals(c.Name.LocalName, "Import", StringComparison.OrdinalIgnoreCase) &&
                        CheckImportElement(c)))
                {
                    return true;
                }
            }
        }

        return false;
    }

    private static string? FindFileCaseInsensitive(
        string directory,
        string fileName,
        Dictionary<string, string[]?> dirFileCache)
    {
        var exact = Path.Combine(directory, fileName);
        if (File.Exists(exact))
        {
            return exact;
        }

        if (OperatingSystem.IsWindows())
        {
            return null;
        }

        try
        {
            if (!dirFileCache.TryGetValue(directory, out var cachedFiles))
            {
                cachedFiles = Directory.Exists(directory)
                    ? Directory.GetFiles(directory, "*", SearchOption.TopDirectoryOnly)
                    : null;
                dirFileCache[directory] = cachedFiles;
            }

            return cachedFiles?.FirstOrDefault(f =>
                string.Equals(Path.GetFileName(f), fileName, StringComparison.OrdinalIgnoreCase));
        }
        catch
        {
            dirFileCache[directory] = null;
            return null;
        }
    }

    private static string? FindFileAbove(
        string startDir,
        string fileName,
        Dictionary<string, string[]?> dirFileCache)
    {
        try
        {
            var current = new DirectoryInfo(Path.GetFullPath(startDir));
            while (current != null)
            {
                var found = FindFileCaseInsensitive(current.FullName, fileName, dirFileCache);
                if (found != null)
                {
                    return found;
                }
                current = current.Parent;
            }
        }
        catch
        {
            // Ignore directory traversal errors
        }

        return null;
    }

    private static void ParseMsBuildFile(
        string filePath,
        Dictionary<string, string> props,
        Dictionary<string, string> centralVersions,
        Dictionary<string, (string? Version, string? VersionOverride, string SourceFile)> projectPackages,
        Dictionary<string, (string? Version, string SourceFile)> globalPackages,
        HashSet<string> declaredTfms,
        HashSet<string> visitedFiles,
        Dictionary<string, XDocument?> xmlCache,
        Dictionary<string, string[]?> dirFileCache,
        OutputPathAnchors? anchors,
        MsBuildParseMode mode,
        int depth = 0,
        bool lockTargetFramework = false)
    {
        if (depth >= MaxImportDepth)
        {
            return;
        }

        try
        {
            var fullPath = Path.GetFullPath(filePath);
            if (!visitedFiles.Add(fullPath))
            {
                return;
            }

            var doc = LoadXDocumentCached(fullPath, xmlCache);
            if (doc?.Root == null)
            {
                return;
            }

            var fileDir = Path.GetDirectoryName(fullPath) ?? string.Empty;
            var thisFileDirValue = fileDir.EndsWith(Path.DirectorySeparatorChar)
                ? fileDir
                : fileDir + Path.DirectorySeparatorChar;
            var thisFileName = Path.GetFileName(fullPath);
            var thisFileBaseName = Path.GetFileNameWithoutExtension(fullPath);
            var thisFileExtension = Path.GetExtension(fullPath);

            var prevThisFileDir = props.TryGetValue("MSBuildThisFileDirectory", out var existingDir) ? existingDir : null;
            var prevThisFile = props.TryGetValue("MSBuildThisFile", out var existingFile) ? existingFile : null;
            var prevThisFileName = props.TryGetValue("MSBuildThisFileName", out var existingFileName) ? existingFileName : null;
            var prevThisFileExt = props.TryGetValue("MSBuildThisFileExtension", out var existingFileExt) ? existingFileExt : null;

            void RestoreThisFileProps()
            {
                props["MSBuildThisFileDirectory"] = thisFileDirValue;
                props["MSBuildThisFile"] = thisFileName;
                props["MSBuildThisFileName"] = thisFileBaseName;
                props["MSBuildThisFileExtension"] = thisFileExtension;
            }

            RestoreThisFileProps();

            var parseProps = mode is MsBuildParseMode.Full or MsBuildParseMode.PropertiesAndImportsOnly;
            var parseItems = mode is MsBuildParseMode.Full or MsBuildParseMode.ItemsOnly;

            void ProcessImportElement(XElement importEl)
            {
                var importCond = importEl.Attributes().FirstOrDefault(a => string.Equals(a.Name.LocalName, "Condition", StringComparison.OrdinalIgnoreCase))?.Value;
                if (!EvaluateMsBuildCondition(importCond, props, declaredTfms))
                {
                    return;
                }

                var projAttr = importEl.Attributes().FirstOrDefault(a => string.Equals(a.Name.LocalName, "Project", StringComparison.OrdinalIgnoreCase))?.Value;
                if (string.IsNullOrWhiteSpace(projAttr))
                {
                    return;
                }

                var withFunctions = ExpandMsBuildPathFunctions(projAttr, fileDir, fullPath, props, dirFileCache);
                var expandedImport = ExpandAndValidateValue(withFunctions, props);
                if (string.IsNullOrWhiteSpace(expandedImport))
                {
                    return;
                }

                var normImport = expandedImport.Replace('\\', Path.DirectorySeparatorChar).Replace('/', Path.DirectorySeparatorChar);
                var resolvedImport = Path.IsPathRooted(normImport) ? normImport : Path.GetFullPath(normImport, fileDir);
                if (File.Exists(resolvedImport))
                {
                    ParseMsBuildFile(
                        resolvedImport, props, centralVersions, projectPackages, globalPackages, declaredTfms,
                        visitedFiles, xmlCache, dirFileCache, anchors, mode, depth + 1, lockTargetFramework);
                    RestoreThisFileProps();
                }
            }

            void ProcessElements(IEnumerable<XElement> elements)
            {
                foreach (var topEl in elements)
                {
                    var topName = topEl.Name.LocalName;
                    var topCond = topEl.Attributes().FirstOrDefault(a => string.Equals(a.Name.LocalName, "Condition", StringComparison.OrdinalIgnoreCase))?.Value;
                    if (!EvaluateMsBuildCondition(topCond, props, declaredTfms))
                    {
                        continue;
                    }

                    if (string.Equals(topName, "Import", StringComparison.OrdinalIgnoreCase))
                    {
                        ProcessImportElement(topEl);
                    }
                    else if (string.Equals(topName, "ImportGroup", StringComparison.OrdinalIgnoreCase))
                    {
                        foreach (var childImport in topEl.Elements().Where(e => string.Equals(e.Name.LocalName, "Import", StringComparison.OrdinalIgnoreCase)))
                        {
                            ProcessImportElement(childImport);
                        }
                    }
                    else if (string.Equals(topName, "Choose", StringComparison.OrdinalIgnoreCase))
                    {
                        var matchedWhen = false;
                        foreach (var whenEl in topEl.Elements().Where(e => string.Equals(e.Name.LocalName, "When", StringComparison.OrdinalIgnoreCase)))
                        {
                            var whenCond = whenEl.Attributes().FirstOrDefault(a => string.Equals(a.Name.LocalName, "Condition", StringComparison.OrdinalIgnoreCase))?.Value;
                            if (EvaluateMsBuildCondition(whenCond, props, declaredTfms))
                            {
                                ProcessElements(whenEl.Elements());
                                matchedWhen = true;
                                break;
                            }
                        }

                        if (!matchedWhen)
                        {
                            var otherwiseEl = topEl.Elements().FirstOrDefault(e => string.Equals(e.Name.LocalName, "Otherwise", StringComparison.OrdinalIgnoreCase));
                            if (otherwiseEl != null)
                            {
                                ProcessElements(otherwiseEl.Elements());
                            }
                        }
                    }
                    else if (parseProps && string.Equals(topName, "PropertyGroup", StringComparison.OrdinalIgnoreCase))
                    {
                        foreach (var prop in topEl.Elements())
                        {
                            var propCond = prop.Attributes().FirstOrDefault(a => string.Equals(a.Name.LocalName, "Condition", StringComparison.OrdinalIgnoreCase))?.Value;
                            if (!EvaluateMsBuildCondition(propCond, props, declaredTfms))
                            {
                                continue;
                            }

                            var name = prop.Name.LocalName;
                            if (string.IsNullOrWhiteSpace(name))
                            {
                                continue;
                            }

                            var rawVal = prop.Value?.Trim() ?? string.Empty;
                            if (string.IsNullOrWhiteSpace(rawVal))
                            {
                                props.Remove(name);
                                if (anchors != null)
                                {
                                    if (string.Equals(name, "BaseIntermediateOutputPath", StringComparison.OrdinalIgnoreCase))
                                    {
                                        anchors.BaseIntermediateOutputPath = null;
                                    }
                                    else if (string.Equals(name, "ArtifactsPath", StringComparison.OrdinalIgnoreCase))
                                    {
                                        anchors.ArtifactsPathAnchorDir = null;
                                    }
                                }
                                continue;
                            }

                            var expanded = ExpandProperties(rawVal, props);
                            props[name] = expanded;

                            if (string.Equals(name, "TargetFramework", StringComparison.OrdinalIgnoreCase))
                            {
                                if (!lockTargetFramework)
                                {
                                    props.Remove("TargetFrameworks");
                                    declaredTfms.Clear();
                                    if (!expanded.Contains("$(", StringComparison.Ordinal))
                                    {
                                        declaredTfms.Add(expanded);
                                    }
                                }
                                else if (props.TryGetValue("TargetFramework", out var pinnedTfm))
                                {
                                    props["TargetFramework"] = pinnedTfm;
                                }
                            }
                            else if (string.Equals(name, "TargetFrameworks", StringComparison.OrdinalIgnoreCase))
                            {
                                if (!lockTargetFramework)
                                {
                                    props.Remove("TargetFramework");
                                    declaredTfms.Clear();
                                    foreach (var part in expanded.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                                    {
                                        if (!part.Contains("$(", StringComparison.Ordinal))
                                        {
                                            declaredTfms.Add(part);
                                        }
                                    }
                                }
                            }
                            else if (anchors != null)
                            {
                                if (string.Equals(name, "BaseIntermediateOutputPath", StringComparison.OrdinalIgnoreCase))
                                {
                                    anchors.BaseIntermediateOutputPath = expanded;
                                }
                                else if (string.Equals(name, "UseArtifactsOutput", StringComparison.OrdinalIgnoreCase))
                                {
                                    if (string.Equals(expanded, "true", StringComparison.OrdinalIgnoreCase))
                                    {
                                        anchors.UseArtifactsAnchorDir ??= fileDir;
                                    }
                                    else if (string.Equals(expanded, "false", StringComparison.OrdinalIgnoreCase))
                                    {
                                        anchors.UseArtifactsAnchorDir = null;
                                    }
                                }
                                else if (string.Equals(name, "ArtifactsPath", StringComparison.OrdinalIgnoreCase))
                                {
                                    anchors.ArtifactsPathAnchorDir = fileDir;
                                }
                            }
                        }
                    }
                    else if (parseItems && string.Equals(topName, "ItemGroup", StringComparison.OrdinalIgnoreCase))
                    {
                        foreach (var item in topEl.Elements())
                        {
                            var itemCond = item.Attributes().FirstOrDefault(a => string.Equals(a.Name.LocalName, "Condition", StringComparison.OrdinalIgnoreCase))?.Value;
                            if (!EvaluateMsBuildCondition(itemCond, props, declaredTfms))
                            {
                                continue;
                            }

                            var localName = item.Name.LocalName;
                            if (string.Equals(localName, "PackageVersion", StringComparison.OrdinalIgnoreCase))
                            {
                                var removeAttr = GetAttrOrChild(item, "Remove", props, declaredTfms);
                                if (!string.IsNullOrWhiteSpace(removeAttr))
                                {
                                    foreach (var id in SplitItemIds(removeAttr, props))
                                    {
                                        centralVersions.Remove(id);
                                    }
                                    continue;
                                }

                                var idSpec = GetAttrOrChild(item, "Include", props, declaredTfms)
                                             ?? GetAttrOrChild(item, "Update", props, declaredTfms);
                                var ver = GetAttrOrChild(item, "Version", props, declaredTfms);
                                if (!string.IsNullOrWhiteSpace(idSpec) && !string.IsNullOrWhiteSpace(ver))
                                {
                                    var expandedVer = ExpandProperties(ver.Trim(), props);
                                    foreach (var id in SplitItemIds(idSpec, props))
                                    {
                                        centralVersions[id] = expandedVer;
                                    }
                                }
                            }
                            else if (string.Equals(localName, "GlobalPackageReference", StringComparison.OrdinalIgnoreCase))
                            {
                                var removeAttr = GetAttrOrChild(item, "Remove", props, declaredTfms);
                                if (!string.IsNullOrWhiteSpace(removeAttr))
                                {
                                    foreach (var id in SplitItemIds(removeAttr, props))
                                    {
                                        globalPackages.Remove(id);
                                    }
                                    continue;
                                }

                                var idSpec = GetAttrOrChild(item, "Include", props, declaredTfms)
                                             ?? GetAttrOrChild(item, "Update", props, declaredTfms);
                                var ver = GetAttrOrChild(item, "Version", props, declaredTfms);
                                if (!string.IsNullOrWhiteSpace(idSpec))
                                {
                                    var expandedVer = !string.IsNullOrWhiteSpace(ver) ? ExpandProperties(ver.Trim(), props) : null;
                                    foreach (var id in SplitItemIds(idSpec, props))
                                    {
                                        globalPackages[id] = (expandedVer, fullPath);
                                    }
                                }
                            }
                            else if (string.Equals(localName, "PackageReference", StringComparison.OrdinalIgnoreCase))
                            {
                                var removeAttr = GetAttrOrChild(item, "Remove", props, declaredTfms);
                                if (!string.IsNullOrWhiteSpace(removeAttr))
                                {
                                    foreach (var id in SplitItemIds(removeAttr, props))
                                    {
                                        projectPackages.Remove(id);
                                    }
                                    continue;
                                }

                                var includeAttr = GetAttrOrChild(item, "Include", props, declaredTfms);
                                var updateAttr = GetAttrOrChild(item, "Update", props, declaredTfms);
                                var rawVer = GetAttrOrChild(item, "Version", props, declaredTfms);
                                var rawOverride = GetAttrOrChild(item, "VersionOverride", props, declaredTfms);
                                var expandedVer = !string.IsNullOrWhiteSpace(rawVer) ? ExpandProperties(rawVer.Trim(), props) : null;
                                var expandedOverride = !string.IsNullOrWhiteSpace(rawOverride) ? ExpandProperties(rawOverride.Trim(), props) : null;

                                if (!string.IsNullOrWhiteSpace(includeAttr))
                                {
                                    foreach (var id in SplitItemIds(includeAttr, props))
                                    {
                                        if (projectPackages.TryGetValue(id, out var existing))
                                        {
                                            projectPackages[id] = (
                                                expandedVer ?? existing.Version,
                                                expandedOverride ?? existing.VersionOverride,
                                                fullPath);
                                        }
                                        else
                                        {
                                            projectPackages[id] = (expandedVer, expandedOverride, fullPath);
                                        }
                                    }
                                }
                                else if (!string.IsNullOrWhiteSpace(updateAttr))
                                {
                                    foreach (var id in SplitItemIds(updateAttr, props))
                                    {
                                        if (projectPackages.TryGetValue(id, out var existing))
                                        {
                                            projectPackages[id] = (
                                                expandedVer ?? existing.Version,
                                                expandedOverride ?? existing.VersionOverride,
                                                existing.SourceFile);
                                        }
                                    }
                                }
                            }
                        }
                    }
                }
            }

            try
            {
                ProcessElements(doc.Root.Elements());
            }
            finally
            {
                RestoreOrRemoveProp(props, "MSBuildThisFileDirectory", prevThisFileDir);
                RestoreOrRemoveProp(props, "MSBuildThisFile", prevThisFile);
                RestoreOrRemoveProp(props, "MSBuildThisFileName", prevThisFileName);
                RestoreOrRemoveProp(props, "MSBuildThisFileExtension", prevThisFileExt);
            }
        }
        catch
        {
            // Ignore malformed or unreadable MSBuild XML
        }
    }

    private static void RestoreOrRemoveProp(Dictionary<string, string> props, string key, string? previous)
    {
        if (previous != null)
        {
            props[key] = previous;
        }
        else
        {
            props.Remove(key);
        }
    }

    private static string ExpandMsBuildPathFunctions(
        string input,
        string fileDir,
        string currentFullPath,
        Dictionary<string, string> props,
        Dictionary<string, string[]?> dirFileCache)
    {
        string ResolveAbove(string startDirExpr, string fileNameExpr, bool returnDirectoryOnly)
        {
            var expandedFileName = ExpandProperties(fileNameExpr, props).Trim();
            if (string.IsNullOrWhiteSpace(expandedFileName))
            {
                return string.Empty;
            }

            string startDir;
            var trimmedStart = startDirExpr.Trim();
            if (string.IsNullOrWhiteSpace(trimmedStart))
            {
                startDir = fileDir;
            }
            else
            {
                var expandedStart = ExpandProperties(trimmedStart, props)
                    .Replace('\\', Path.DirectorySeparatorChar)
                    .Replace('/', Path.DirectorySeparatorChar);
                startDir = Path.IsPathRooted(expandedStart)
                    ? Path.GetFullPath(expandedStart)
                    : Path.GetFullPath(expandedStart, fileDir);
            }

            var resolved = FindFileAbove(startDir, expandedFileName, dirFileCache);
            if (resolved != null && s_pathComparer.Equals(Path.GetFullPath(resolved), currentFullPath))
            {
                var parent = Directory.GetParent(Path.GetDirectoryName(currentFullPath)!)?.FullName;
                resolved = parent != null ? FindFileAbove(parent, expandedFileName, dirFileCache) : null;
            }

            if (resolved == null)
            {
                return string.Empty;
            }

            return returnDirectoryOnly
                ? (Path.GetDirectoryName(resolved) ?? string.Empty)
                : resolved;
        }

        var result = GetPathOfFileAboveRegex().Replace(input, m =>
        {
            var fileNameExpr = !string.IsNullOrWhiteSpace(m.Groups[1].Value)
                ? m.Groups[1].Value
                : m.Groups[2].Value;
            var startExpr = m.Groups[3].Success ? m.Groups[3].Value : string.Empty;
            return ResolveAbove(startExpr, fileNameExpr, returnDirectoryOnly: false);
        });

        result = GetDirectoryNameOfFileAboveRegex().Replace(result, m =>
            ResolveAbove(m.Groups[1].Value, m.Groups[2].Value, returnDirectoryOnly: true));

        return result;
    }

    private static string[] SplitItemIds(string rawSpec, Dictionary<string, string> props)
    {
        var expanded = ExpandProperties(rawSpec, props);
        return expanded.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
    }

    internal static bool EvaluateMsBuildCondition(
        string? condition,
        Dictionary<string, string> props,
        HashSet<string>? declaredTfms = null) =>
        EvaluateMsBuildConditionTriState(condition, props, declaredTfms) ?? true;

    private static bool? EvaluateMsBuildConditionTriState(
        string? condition,
        Dictionary<string, string> props,
        HashSet<string>? declaredTfms = null)
    {
        if (string.IsNullOrWhiteSpace(condition))
        {
            return true;
        }

        var trimmed = StripOuterParens(condition.Trim());
        if (string.Equals(trimmed, "false", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }
        if (string.Equals(trimmed, "true", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        var orParts = SplitLogicalOperator(trimmed, "or");
        if (orParts.Count > 1)
        {
            var allFalse = true;
            foreach (var part in orParts)
            {
                var partResult = EvaluateMsBuildConditionTriState(part, props, declaredTfms);
                if (partResult == true)
                {
                    return true;
                }
                if (partResult == null)
                {
                    allFalse = false;
                }
            }
            return allFalse ? false : null;
        }

        var andParts = SplitLogicalOperator(trimmed, "and");
        if (andParts.Count > 1)
        {
            var allTrue = true;
            foreach (var part in andParts)
            {
                var partResult = EvaluateMsBuildConditionTriState(part, props, declaredTfms);
                if (partResult == false)
                {
                    return false;
                }
                if (partResult == null)
                {
                    allTrue = false;
                }
            }
            return allTrue ? true : null;
        }

        if (trimmed.StartsWith('!'))
        {
            var inner = EvaluateMsBuildConditionTriState(trimmed[1..], props, declaredTfms);
            return inner.HasValue ? !inner.Value : null;
        }

        // Fallback for multi-targeted scenarios when $(TargetFramework) is evaluated before inner-build split
        if (declaredTfms is { Count: > 0 } && !props.ContainsKey("TargetFramework"))
        {
            var rawMatch = MsBuildQuotedConditionRegex().Match(trimmed);
            if (rawMatch.Success)
            {
                var rawLhs = rawMatch.Groups[1].Value.Trim();
                var rawOp = rawMatch.Groups[2].Value;
                var rawRhs = rawMatch.Groups[3].Value.Trim();
                if (string.Equals(rawLhs, "$(TargetFramework)", StringComparison.OrdinalIgnoreCase))
                {
                    var expandedRhs = ExpandPropertiesRemovingUnset(rawRhs, props);
                    return rawOp == "=="
                        ? declaredTfms.Contains(expandedRhs)
                        : declaredTfms.Any(t => !string.Equals(t, expandedRhs, StringComparison.OrdinalIgnoreCase));
                }
                if (string.Equals(rawRhs, "$(TargetFramework)", StringComparison.OrdinalIgnoreCase))
                {
                    var expandedLhs = ExpandPropertiesRemovingUnset(rawLhs, props);
                    return rawOp == "=="
                        ? declaredTfms.Contains(expandedLhs)
                        : declaredTfms.Any(t => !string.Equals(t, expandedLhs, StringComparison.OrdinalIgnoreCase));
                }
            }
        }

        var expanded = StripOuterParens(ExpandPropertiesRemovingUnset(trimmed, props).Trim());
        var unquoted = expanded.Length >= 2 && expanded[0] == '\'' && expanded[^1] == '\''
            ? expanded[1..^1].Trim()
            : expanded;
        if (string.Equals(unquoted, "false", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }
        if (string.Equals(unquoted, "true", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        var eqMatch = MsBuildEqualityConditionRegex().Match(expanded);
        if (eqMatch.Success)
        {
            var lhs = eqMatch.Groups[1].Success ? eqMatch.Groups[1].Value : eqMatch.Groups[2].Value;
            var op = eqMatch.Groups[3].Value;
            var rhs = eqMatch.Groups[4].Success ? eqMatch.Groups[4].Value : eqMatch.Groups[5].Value;
            var eq = string.Equals(lhs, rhs, StringComparison.OrdinalIgnoreCase);
            return op == "==" ? eq : !eq;
        }

        // Unknown / unsupported MSBuild function (e.g. Exists(...), IsTargetFrameworkCompatible(...)):
        // keep tri-state unknown so '!' does not invert an optimistic default into false.
        return null;
    }

    private static string ExpandPropertiesRemovingUnset(string input, Dictionary<string, string> props)
    {
        var current = input;
        for (int pass = 0; pass < 5; pass++)
        {
            var changed = false;
            var next = MsBuildPropertyRegex().Replace(current, m =>
            {
                changed = true;
                return props.TryGetValue(m.Groups[1].Value, out var val) ? val : string.Empty;
            });

            current = next;
            if (!changed)
            {
                break;
            }
        }
        return current;
    }

    private static string StripOuterParens(string text)
    {
        var current = text;
        while (current.Length >= 2 && current[0] == '(' && current[^1] == ')')
        {
            var depth = 0;
            var inQuote = false;
            var balancedAcrossWhole = true;
            for (int i = 0; i < current.Length; i++)
            {
                var c = current[i];
                if (c == '\'') inQuote = !inQuote;
                else if (!inQuote)
                {
                    if (c == '(') depth++;
                    else if (c == ')')
                    {
                        depth--;
                        if (depth == 0 && i < current.Length - 1)
                        {
                            balancedAcrossWhole = false;
                            break;
                        }
                    }
                }
            }

            if (!balancedAcrossWhole || depth != 0)
            {
                break;
            }
            current = current[1..^1].Trim();
        }
        return current;
    }

    private static List<string> SplitLogicalOperator(string expr, string opWord)
    {
        var parts = new List<string>();
        var depth = 0;
        var inQuote = false;
        var start = 0;

        for (int i = 0; i < expr.Length; i++)
        {
            var c = expr[i];
            if (c == '\'')
            {
                inQuote = !inQuote;
                continue;
            }
            if (inQuote)
            {
                continue;
            }

            if (c == '(') depth++;
            else if (c == ')' && depth > 0) depth--;
            else if (depth == 0 && i > start && i + opWord.Length < expr.Length &&
                     char.IsWhiteSpace(expr[i - 1]) &&
                     string.Compare(expr, i, opWord, 0, opWord.Length, StringComparison.OrdinalIgnoreCase) == 0 &&
                     char.IsWhiteSpace(expr[i + opWord.Length]))
            {
                parts.Add(expr[start..i].Trim());
                i += opWord.Length;
                start = i + 1;
            }
        }

        if (parts.Count > 0)
        {
            parts.Add(expr[start..].Trim());
        }
        return parts;
    }

    private static string? GetAttrOrChild(
        XElement element,
        string name,
        Dictionary<string, string>? props = null,
        HashSet<string>? declaredTfms = null)
    {
        var attr = element.Attributes()
            .FirstOrDefault(a => string.Equals(a.Name.LocalName, name, StringComparison.OrdinalIgnoreCase))
            ?.Value;
        if (!string.IsNullOrWhiteSpace(attr))
        {
            return attr;
        }

        string? result = null;
        foreach (var child in element.Elements()
                     .Where(e => string.Equals(e.Name.LocalName, name, StringComparison.OrdinalIgnoreCase)))
        {
            var cond = child.Attributes()
                .FirstOrDefault(a => string.Equals(a.Name.LocalName, "Condition", StringComparison.OrdinalIgnoreCase))
                ?.Value;
            if (props != null
                ? !EvaluateMsBuildCondition(cond, props, declaredTfms)
                : !string.IsNullOrWhiteSpace(cond) && !EvaluateMsBuildCondition(cond, new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)))
            {
                continue;
            }

            if (!string.IsNullOrWhiteSpace(child.Value))
            {
                result = child.Value;
            }
        }

        return result;
    }

    private static string ExpandProperties(string input, Dictionary<string, string> props)
    {
        var current = input;
        for (int pass = 0; pass < 5; pass++)
        {
            var changed = false;
            var next = MsBuildPropertyRegex().Replace(current, m =>
            {
                var key = m.Groups[1].Value;
                if (props.TryGetValue(key, out var val))
                {
                    changed = true;
                    return val;
                }
                return m.Value;
            });

            current = next;
            if (!changed)
            {
                break;
            }
        }
        return current.Trim();
    }
}
