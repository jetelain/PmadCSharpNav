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
    private static readonly StringComparer s_pathComparer = OperatingSystem.IsWindows()
        ? StringComparer.OrdinalIgnoreCase
        : StringComparer.Ordinal;

    [GeneratedRegex(@"Project\(""[^""]*""\)\s*=\s*""[^""]*""\s*,\s*""([^""]+\.csproj)""", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex SlnProjectRegex();

    [GeneratedRegex(@"\$\(([A-Za-z0-9_.-]+)\)")]
    private static partial Regex MsBuildPropertyRegex();

    [GeneratedRegex(@"GetPathOfFileAbove\(\s*(?:['""]([^'""]+)['""]|(\$\(MSBuildThisFile\)|\$\(MSBuildThisFileName\)\$\(MSBuildThisFileExtension\)))", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex GetPathOfFileAboveRegex();

    [GeneratedRegex(@"^\s*'([^']*)'\s*(==|!=)\s*'([^']*)'\s*$", RegexOptions.CultureInvariant)]
    private static partial Regex MsBuildQuotedConditionRegex();

    [GeneratedRegex(@"^\s*'?([^'=!<>\s]+)'?\s*(==|!=)\s*'?([^'=!<>\s]+)'?\s*$", RegexOptions.CultureInvariant)]
    private static partial Regex MsBuildSimpleEqualityRegex();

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
            var props = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["MSBuildProjectDirectory"] = projDir,
                ["MSBuildProjectName"] = projName,
                ["MSBuildProjectFile"] = Path.GetFileName(projFile)
            };
            if (solutionDirProp != null)
            {
                props["SolutionDir"] = solutionDirProp;
            }

            var localCentralVersions = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var projectPackages = new Dictionary<string, (string? Version, string? VersionOverride, string SourceFile)>(StringComparer.OrdinalIgnoreCase);
            var globalPackages = new Dictionary<string, (string? Version, string SourceFile)>(StringComparer.OrdinalIgnoreCase);
            var declaredTfms = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            string? baseIntermediateOutputPath = null;
            string? artifactsAnchorDir = null;

            // 1. Collect Directory.Build.props from root down to project directory
            var buildPropsChain = FindPropsChain(projDir, "Directory.Build.props", xmlCache);
            var visitedBuild = new HashSet<string>(s_pathComparer);
            foreach (var propsFile in buildPropsChain)
            {
                ParseMsBuildFile(
                    propsFile, props, localCentralVersions, projectPackages, globalPackages, declaredTfms,
                    visitedBuild, xmlCache, ref baseIntermediateOutputPath, ref artifactsAnchorDir, MsBuildParseMode.Full);
            }

            // 2. Evaluate .csproj properties & imports first so Directory.Packages.props conditions see them
            var visitedProjProps = new HashSet<string>(s_pathComparer);
            ParseMsBuildFile(
                projFile, props, localCentralVersions, projectPackages, globalPackages, declaredTfms,
                visitedProjProps, xmlCache, ref baseIntermediateOutputPath, ref artifactsAnchorDir, MsBuildParseMode.PropertiesAndImportsOnly);

            // 3. Collect Directory.Packages.props from root down to project directory
            var packagesPropsChain = FindPropsChain(projDir, "Directory.Packages.props", xmlCache);
            var visitedPkgProps = new HashSet<string>(s_pathComparer);
            foreach (var propsFile in packagesPropsChain)
            {
                ParseMsBuildFile(
                    propsFile, props, localCentralVersions, projectPackages, globalPackages, declaredTfms,
                    visitedPkgProps, xmlCache, ref baseIntermediateOutputPath, ref artifactsAnchorDir, MsBuildParseMode.Full);
            }

            // 4. Parse .csproj items (and items from any imported files)
            var visitedProjItems = new HashSet<string>(s_pathComparer);
            ParseMsBuildFile(
                projFile, props, localCentralVersions, projectPackages, globalPackages, declaredTfms,
                visitedProjItems, xmlCache, ref baseIntermediateOutputPath, ref artifactsAnchorDir, MsBuildParseMode.ItemsOnly);

            var cpmEnabled = !props.TryGetValue("ManagePackageVersionsCentrally", out var cpmVal) ||
                             !string.Equals(cpmVal.Trim(), "false", StringComparison.OrdinalIgnoreCase);

            ApplyResolvedPackages(
                cpmEnabled, props, localCentralVersions, projectPackages, globalPackages,
                centralVersions, packageRefs);

            CollectEffectiveTfms(props, seenTfms, tfms);

            // 5. Check obj/project.assets.json (supporting BaseIntermediateOutputPath, MSBuildProjectExtensionsPath, and ArtifactsPath)
            var assetsPath = ResolveAssetsFilePath(projDir, projName, props, baseIntermediateOutputPath, artifactsAnchorDir);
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
            var props = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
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
            string? dummyInterm = null;
            string? dummyAnchor = null;

            foreach (var file in FindPropsChain(workspaceDirectory, "Directory.Build.props", xmlCache))
            {
                ParseMsBuildFile(file, props, localCentralVersions, projectPackages, globalPackages, declaredTfms, visitedBuild, xmlCache, ref dummyInterm, ref dummyAnchor, MsBuildParseMode.Full);
            }

            foreach (var file in FindPropsChain(workspaceDirectory, "Directory.Packages.props", xmlCache))
            {
                ParseMsBuildFile(file, props, localCentralVersions, projectPackages, globalPackages, declaredTfms, visitedPkg, xmlCache, ref dummyInterm, ref dummyAnchor, MsBuildParseMode.Full);
            }

            var cpmEnabled = !props.TryGetValue("ManagePackageVersionsCentrally", out var cpmVal) ||
                             !string.Equals(cpmVal.Trim(), "false", StringComparison.OrdinalIgnoreCase);

            ApplyResolvedPackages(
                cpmEnabled, props, localCentralVersions, projectPackages, globalPackages,
                centralVersions, packageRefs);

            CollectEffectiveTfms(props, seenTfms, tfms);
        }

        var restoreDiagnostics = (msbuildDiagnostics ?? [])
            .Where(d => !string.IsNullOrWhiteSpace(d) &&
                        (d.Contains("NETSDK1004", StringComparison.OrdinalIgnoreCase) ||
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

    private static void ApplyResolvedPackages(
        bool cpmEnabled,
        Dictionary<string, string> props,
        Dictionary<string, string> localCentralVersions,
        Dictionary<string, (string? Version, string? VersionOverride, string SourceFile)> projectPackages,
        Dictionary<string, (string? Version, string SourceFile)> globalPackages,
        Dictionary<string, string> centralVersions,
        List<DeclaredPackageReference> packageRefs)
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

            packageRefs.Add(new DeclaredPackageReference(kvp.Key, expandedVer, kvp.Value.SourceFile));
        }
    }

    private static void CollectEffectiveTfms(
        Dictionary<string, string> props,
        HashSet<string> seenTfms,
        List<string> tfms)
    {
        var raw = props.TryGetValue("TargetFrameworks", out var multi) && !string.IsNullOrWhiteSpace(multi)
            ? multi
            : (props.TryGetValue("TargetFramework", out var single) ? single : null);

        if (string.IsNullOrWhiteSpace(raw))
        {
            return;
        }

        var expanded = ExpandProperties(raw, props);
        if (string.IsNullOrWhiteSpace(expanded))
        {
            return;
        }

        foreach (var part in expanded.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (!part.Contains("$(", StringComparison.Ordinal) && seenTfms.Add(part))
            {
                tfms.Add(part);
            }
        }
    }

    private static string ResolveAssetsFilePath(
        string projDir,
        string projName,
        Dictionary<string, string> props,
        string? baseIntermediateOutputPath,
        string? artifactsAnchorDir)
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

        var expandedInterm = ExpandAndValidateValue(baseIntermediateOutputPath, props);
        if (!string.IsNullOrWhiteSpace(expandedInterm))
        {
            var normInterm = expandedInterm.Replace('\\', Path.DirectorySeparatorChar).Replace('/', Path.DirectorySeparatorChar);
            var intermDir = Path.IsPathRooted(normInterm) ? normInterm : Path.GetFullPath(normInterm, projDir);
            return Path.Combine(intermDir, "project.assets.json");
        }

        var useArtifacts = props.TryGetValue("UseArtifactsOutput", out var useArtifactsVal) &&
                           string.Equals(useArtifactsVal.Trim(), "true", StringComparison.OrdinalIgnoreCase);
        var expandedArtifacts = props.TryGetValue("ArtifactsPath", out var rawArtifactsPath)
            ? ExpandAndValidateValue(rawArtifactsPath, props)
            : null;

        if (useArtifacts || !string.IsNullOrWhiteSpace(expandedArtifacts))
        {
            var anchor = artifactsAnchorDir ?? projDir;
            string artifactsDir;
            if (!string.IsNullOrWhiteSpace(expandedArtifacts))
            {
                var normArt = expandedArtifacts.Replace('\\', Path.DirectorySeparatorChar).Replace('/', Path.DirectorySeparatorChar);
                artifactsDir = Path.IsPathRooted(normArt) ? normArt : Path.GetFullPath(normArt, anchor);
            }
            else
            {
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
                AddProjectPath(fullTarget);
            }
            else if (ext == ".sln")
            {
                try
                {
                    var text = File.ReadAllText(fullTarget);
                    foreach (Match match in SlnProjectRegex().Matches(text))
                    {
                        var rel = match.Groups[1].Value
                            .Replace('\\', Path.DirectorySeparatorChar)
                            .Replace('/', Path.DirectorySeparatorChar);
                        AddProjectPath(Path.GetFullPath(rel, baseDir));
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
                }
                catch
                {
                    // Ignore unreadable slnx
                }
            }
        }

        return results;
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

    private static List<string> FindPropsChain(string startDir, string targetFileName, Dictionary<string, XDocument?> xmlCache)
    {
        var chain = new List<string>();
        var visited = new HashSet<string>(s_pathComparer);

        try
        {
            var current = new DirectoryInfo(Path.GetFullPath(startDir));
            while (current != null)
            {
                var match = FindFileCaseInsensitive(current.FullName, targetFileName);
                if (match != null && visited.Add(match))
                {
                    chain.Add(match);
                    if (!ImportsParentProps(match, targetFileName, xmlCache))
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

    private static bool ImportsParentProps(string filePath, string expectedFileName, Dictionary<string, XDocument?> xmlCache)
    {
        var doc = LoadXDocumentCached(filePath, xmlCache);
        if (doc == null)
        {
            return false;
        }

        foreach (var importEl in doc.Descendants().Where(e => string.Equals(e.Name.LocalName, "Import", StringComparison.OrdinalIgnoreCase)))
        {
            var projAttr = importEl.Attributes().FirstOrDefault(a => string.Equals(a.Name.LocalName, "Project", StringComparison.OrdinalIgnoreCase))?.Value;
            if (string.IsNullOrWhiteSpace(projAttr))
            {
                continue;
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

            if (projAttr.Contains("..", StringComparison.Ordinal) &&
                projAttr.Contains(expectedFileName, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private static string? FindFileCaseInsensitive(string directory, string fileName)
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
            return Directory.EnumerateFiles(directory, "*", SearchOption.TopDirectoryOnly)
                .FirstOrDefault(f => string.Equals(Path.GetFileName(f), fileName, StringComparison.OrdinalIgnoreCase));
        }
        catch
        {
            return null;
        }
    }

    private static string? FindFileAbove(string startDir, string fileName)
    {
        try
        {
            var current = new DirectoryInfo(Path.GetFullPath(startDir));
            while (current != null)
            {
                var found = FindFileCaseInsensitive(current.FullName, fileName);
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
        ref string? baseIntermediateOutputPath,
        ref string? artifactsAnchorDir,
        MsBuildParseMode mode)
    {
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
            var prevThisFileDir = props.TryGetValue("MSBuildThisFileDirectory", out var existingDir) ? existingDir : null;
            var prevThisFile = props.TryGetValue("MSBuildThisFile", out var existingFile) ? existingFile : null;
            props["MSBuildThisFileDirectory"] = thisFileDirValue;
            props["MSBuildThisFile"] = thisFileName;

            var parseProps = mode is MsBuildParseMode.Full or MsBuildParseMode.PropertiesAndImportsOnly;
            var parseItems = mode is MsBuildParseMode.Full or MsBuildParseMode.ItemsOnly;

            void ProcessImportElement(
                XElement importEl,
                ref string? baseInterm,
                ref string? artAnchor)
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

                if (projAttr.Contains("GetPathOfFileAbove", StringComparison.OrdinalIgnoreCase))
                {
                    var aboveMatch = GetPathOfFileAboveRegex().Match(projAttr);
                    if (aboveMatch.Success && !string.IsNullOrWhiteSpace(aboveMatch.Groups[1].Value))
                    {
                        var targetName = aboveMatch.Groups[1].Value.Trim();
                        if (!string.Equals(targetName, thisFileName, StringComparison.OrdinalIgnoreCase))
                        {
                            var parentDir = Directory.GetParent(fileDir)?.FullName ?? fileDir;
                            var resolvedAbove = FindFileAbove(parentDir, targetName);
                            if (resolvedAbove != null)
                            {
                                ParseMsBuildFile(
                                    resolvedAbove, props, centralVersions, projectPackages, globalPackages, declaredTfms,
                                    visitedFiles, xmlCache, ref baseInterm, ref artAnchor, mode);
                                props["MSBuildThisFileDirectory"] = thisFileDirValue;
                                props["MSBuildThisFile"] = thisFileName;
                            }
                        }
                    }
                    return;
                }

                var expandedImport = ExpandAndValidateValue(projAttr, props);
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
                        visitedFiles, xmlCache, ref baseInterm, ref artAnchor, mode);
                    props["MSBuildThisFileDirectory"] = thisFileDirValue;
                    props["MSBuildThisFile"] = thisFileName;
                }
            }

            try
            {
                foreach (var topEl in doc.Root.Elements())
                {
                    var topName = topEl.Name.LocalName;
                    var topCond = topEl.Attributes().FirstOrDefault(a => string.Equals(a.Name.LocalName, "Condition", StringComparison.OrdinalIgnoreCase))?.Value;
                    if (!EvaluateMsBuildCondition(topCond, props, declaredTfms))
                    {
                        continue;
                    }

                    if (string.Equals(topName, "Import", StringComparison.OrdinalIgnoreCase))
                    {
                        ProcessImportElement(topEl, ref baseIntermediateOutputPath, ref artifactsAnchorDir);
                    }
                    else if (string.Equals(topName, "ImportGroup", StringComparison.OrdinalIgnoreCase))
                    {
                        foreach (var childImport in topEl.Elements().Where(e => string.Equals(e.Name.LocalName, "Import", StringComparison.OrdinalIgnoreCase)))
                        {
                            ProcessImportElement(childImport, ref baseIntermediateOutputPath, ref artifactsAnchorDir);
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
                                if (string.Equals(name, "BaseIntermediateOutputPath", StringComparison.OrdinalIgnoreCase))
                                {
                                    baseIntermediateOutputPath = null;
                                }
                                continue;
                            }

                            var expanded = ExpandProperties(rawVal, props);
                            props[name] = expanded;

                            if (string.Equals(name, "TargetFramework", StringComparison.OrdinalIgnoreCase))
                            {
                                props.Remove("TargetFrameworks");
                                declaredTfms.Clear();
                                if (!expanded.Contains("$(", StringComparison.Ordinal))
                                {
                                    declaredTfms.Add(expanded);
                                }
                            }
                            else if (string.Equals(name, "TargetFrameworks", StringComparison.OrdinalIgnoreCase))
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
                            else if (string.Equals(name, "BaseIntermediateOutputPath", StringComparison.OrdinalIgnoreCase))
                            {
                                baseIntermediateOutputPath = expanded;
                            }
                            else if ((string.Equals(name, "UseArtifactsOutput", StringComparison.OrdinalIgnoreCase) &&
                                      string.Equals(expanded, "true", StringComparison.OrdinalIgnoreCase)) ||
                                     string.Equals(name, "ArtifactsPath", StringComparison.OrdinalIgnoreCase))
                            {
                                artifactsAnchorDir ??= fileDir;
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
                                var removeAttr = GetAttrOrChild(item, "Remove");
                                if (!string.IsNullOrWhiteSpace(removeAttr))
                                {
                                    foreach (var id in SplitItemIds(removeAttr, props))
                                    {
                                        centralVersions.Remove(id);
                                    }
                                    continue;
                                }

                                var idSpec = GetAttrOrChild(item, "Include") ?? GetAttrOrChild(item, "Update");
                                var ver = GetAttrOrChild(item, "Version");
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
                                var removeAttr = GetAttrOrChild(item, "Remove");
                                if (!string.IsNullOrWhiteSpace(removeAttr))
                                {
                                    foreach (var id in SplitItemIds(removeAttr, props))
                                    {
                                        globalPackages.Remove(id);
                                    }
                                    continue;
                                }

                                var idSpec = GetAttrOrChild(item, "Include") ?? GetAttrOrChild(item, "Update");
                                var ver = GetAttrOrChild(item, "Version");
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
                                var removeAttr = GetAttrOrChild(item, "Remove");
                                if (!string.IsNullOrWhiteSpace(removeAttr))
                                {
                                    foreach (var id in SplitItemIds(removeAttr, props))
                                    {
                                        projectPackages.Remove(id);
                                    }
                                    continue;
                                }

                                var includeAttr = GetAttrOrChild(item, "Include");
                                var updateAttr = GetAttrOrChild(item, "Update");
                                var rawVer = GetAttrOrChild(item, "Version");
                                var rawOverride = GetAttrOrChild(item, "VersionOverride");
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
            finally
            {
                if (prevThisFileDir != null)
                {
                    props["MSBuildThisFileDirectory"] = prevThisFileDir;
                }
                else
                {
                    props.Remove("MSBuildThisFileDirectory");
                }

                if (prevThisFile != null)
                {
                    props["MSBuildThisFile"] = prevThisFile;
                }
                else
                {
                    props.Remove("MSBuildThisFile");
                }
            }
        }
        catch
        {
            // Ignore malformed or unreadable MSBuild XML
        }
    }

    private static string[] SplitItemIds(string rawSpec, Dictionary<string, string> props)
    {
        var expanded = ExpandProperties(rawSpec, props);
        return expanded.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
    }

    private static bool EvaluateMsBuildCondition(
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
            return orParts.Any(p => EvaluateMsBuildCondition(p, props, declaredTfms));
        }

        var andParts = SplitLogicalOperator(trimmed, "and");
        if (andParts.Count > 1)
        {
            return andParts.All(p => EvaluateMsBuildCondition(p, props, declaredTfms));
        }

        // For multi-targeted projects (TargetFrameworks set, TargetFramework unset), match $(TargetFramework) against declaredTfms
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
                    var expandedRhs = ExpandConditionOperand(rawRhs, props);
                    return rawOp == "=="
                        ? declaredTfms.Contains(expandedRhs)
                        : declaredTfms.Any(t => !string.Equals(t, expandedRhs, StringComparison.OrdinalIgnoreCase));
                }
                if (string.Equals(rawRhs, "$(TargetFramework)", StringComparison.OrdinalIgnoreCase))
                {
                    var expandedLhs = ExpandConditionOperand(rawLhs, props);
                    return rawOp == "=="
                        ? declaredTfms.Contains(expandedLhs)
                        : declaredTfms.Any(t => !string.Equals(t, expandedLhs, StringComparison.OrdinalIgnoreCase));
                }
            }
        }

        var expanded = ExpandConditionOperand(trimmed, props);
        var quotedMatch = MsBuildQuotedConditionRegex().Match(expanded);
        if (quotedMatch.Success)
        {
            var lhs = quotedMatch.Groups[1].Value;
            var op = quotedMatch.Groups[2].Value;
            var rhs = quotedMatch.Groups[3].Value;
            var eq = string.Equals(lhs, rhs, StringComparison.OrdinalIgnoreCase);
            return op == "==" ? eq : !eq;
        }

        var simpleMatch = MsBuildSimpleEqualityRegex().Match(expanded);
        if (simpleMatch.Success)
        {
            var lhs = simpleMatch.Groups[1].Value;
            var op = simpleMatch.Groups[2].Value;
            var rhs = simpleMatch.Groups[3].Value;
            var eq = string.Equals(lhs, rhs, StringComparison.OrdinalIgnoreCase);
            return op == "==" ? eq : !eq;
        }

        return true;
    }

    private static string ExpandConditionOperand(string input, Dictionary<string, string> props) =>
        MsBuildPropertyRegex().Replace(input, m =>
            props.TryGetValue(m.Groups[1].Value, out var val) ? val : string.Empty);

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

    private static string? GetAttrOrChild(XElement element, string name)
    {
        var attr = element.Attributes()
            .FirstOrDefault(a => string.Equals(a.Name.LocalName, name, StringComparison.OrdinalIgnoreCase))
            ?.Value;
        if (!string.IsNullOrWhiteSpace(attr))
        {
            return attr;
        }

        var child = element.Elements()
            .FirstOrDefault(e => string.Equals(e.Name.LocalName, name, StringComparison.OrdinalIgnoreCase))
            ?.Value;
        return string.IsNullOrWhiteSpace(child) ? null : child;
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
