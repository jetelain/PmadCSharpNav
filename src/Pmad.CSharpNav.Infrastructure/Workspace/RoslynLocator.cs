using System.Globalization;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Loader;
using Microsoft.Build.Locator;

namespace Pmad.CSharpNav.Infrastructure.Workspace;

/// <summary>
/// Ensures MSBuildLocator registers the .NET SDK before any Roslyn MSBuild types are JIT-compiled.
/// </summary>
public static class RoslynLocator
{
    private static readonly object s_registerLock = new();
    private static bool _registered;
    private static bool _resolvingHandlerAttached;
    private static string? _resolvedSdkPath;

    [ModuleInitializer]
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Usage", "CA2255:The 'ModuleInitializer' attribute should not be used in libraries", Justification = "RoslynLocator must register MSBuildLocator before any MSBuild types are referenced in the library.")]
    public static void Init()
    {
        EnsureRegistered();
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    public static void EnsureRegistered()
    {
        if (Volatile.Read(ref _registered))
        {
            return;
        }

        lock (s_registerLock)
        {
            if (_registered)
            {
                return;
            }

            if (RegisterCore())
            {
                Volatile.Write(ref _registered, true);
            }
        }
    }

    private static int GetMajorPriority(int major, int preferredMajor) =>
        major == preferredMajor ? 2 : (major < preferredMajor ? 1 : 0);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static bool RegisterCore()
    {
        var registeredNow = MSBuildLocator.IsRegistered;
        if (!registeredNow)
        {
            try
            {
                var instances = MSBuildLocator.QueryVisualStudioInstances().ToArray();
                if (instances.Length > 0)
                {
                    var preferredMajor = Environment.Version.Major;
                    var target = OrderVisualStudioInstances(
                        instances,
                        static i => i.Version,
                        static i => i.MSBuildPath,
                        preferredMajor).First();
                    MSBuildLocator.RegisterInstance(target);
                    _resolvedSdkPath = target.MSBuildPath;
                    registeredNow = true;
                }
                else
                {
                    var instance = MSBuildLocator.RegisterDefaults();
                    _resolvedSdkPath = instance?.MSBuildPath;
                    registeredNow = MSBuildLocator.IsRegistered;
                }
            }
            catch
            {
                var fallbackSdkPath = FindDotNetSdkPath();
                if (!string.IsNullOrEmpty(fallbackSdkPath))
                {
                    try
                    {
                        MSBuildLocator.RegisterMSBuildPath(fallbackSdkPath);
                        _resolvedSdkPath = fallbackSdkPath;
                        registeredNow = MSBuildLocator.IsRegistered;
                    }
                    catch
                    {
                        _resolvedSdkPath = fallbackSdkPath;
                        registeredNow = MSBuildLocator.IsRegistered;
                    }
                }
            }

            _resolvedSdkPath ??= FindDotNetSdkPath();

            // Only attach Resolving handler when we registered MSBuildLocator ourselves (and only once).
            if (!_resolvingHandlerAttached && !string.IsNullOrEmpty(_resolvedSdkPath))
            {
                var sdkDir = _resolvedSdkPath;
                AssemblyLoadContext.Default.Resolving += (context, assemblyName) =>
                {
                    var name = assemblyName.Name;
                    if (name != null &&
                        (string.Equals(name, "Microsoft.NET.StringTools", StringComparison.OrdinalIgnoreCase) ||
                         string.Equals(name, "Microsoft.Build", StringComparison.OrdinalIgnoreCase) ||
                         name.StartsWith("Microsoft.Build.", StringComparison.OrdinalIgnoreCase)))
                    {
                        var candidate = Path.Combine(sdkDir, name + ".dll");
                        if (File.Exists(candidate))
                        {
                            try
                            {
                                return context.LoadFromAssemblyPath(candidate);
                            }
                            catch
                            {
                                // Ignore and continue normal probing
                            }
                        }
                    }
                    return null;
                };
                _resolvingHandlerAttached = true;
            }
        }

        return registeredNow;
    }

    private static string? FindDotNetSdkPath()
    {
        var candidates = new List<string?>();

        candidates.Add(Environment.GetEnvironmentVariable("DOTNET_ROOT"));
        candidates.Add(RuntimeInformation.ProcessArchitecture == Architecture.Arm64
            ? Environment.GetEnvironmentVariable("DOTNET_ROOT_ARM64")
            : Environment.GetEnvironmentVariable("DOTNET_ROOT_X64"));
        candidates.Add(Environment.GetEnvironmentVariable("DOTNET_ROOT_X64"));
        candidates.Add(Environment.GetEnvironmentVariable("DOTNET_ROOT_ARM64"));
        candidates.Add(Environment.GetEnvironmentVariable("DOTNET_INSTALL_DIR"));
        candidates.Add(Environment.GetEnvironmentVariable("DOTNET_MSBUILD_SDK_RESOLVER_CLI_DIR"));

        var processPath = Environment.ProcessPath;
        if (!string.IsNullOrEmpty(processPath))
        {
            var processDir = Path.GetDirectoryName(processPath);
            if (!string.IsNullOrEmpty(processDir))
            {
                candidates.Add(processDir);
                candidates.Add(Path.GetDirectoryName(processDir));
            }
        }

        if (OperatingSystem.IsWindows())
        {
            var programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
            var programFilesX86 = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86);
            if (RuntimeInformation.ProcessArchitecture == Architecture.X86)
            {
                if (!string.IsNullOrEmpty(programFilesX86)) candidates.Add(Path.Combine(programFilesX86, "dotnet"));
                if (!string.IsNullOrEmpty(programFiles)) candidates.Add(Path.Combine(programFiles, "dotnet"));
            }
            else
            {
                if (!string.IsNullOrEmpty(programFiles)) candidates.Add(Path.Combine(programFiles, "dotnet"));
                if (!string.IsNullOrEmpty(programFilesX86)) candidates.Add(Path.Combine(programFilesX86, "dotnet"));
            }
            candidates.Add(@"C:\Program Files\dotnet");
            candidates.Add(@"C:\Program Files (x86)\dotnet");
        }
        else
        {
            candidates.Add("/usr/share/dotnet");
            candidates.Add("/usr/local/share/dotnet");
            if (OperatingSystem.IsMacOS())
            {
                candidates.Add("/opt/homebrew/opt/dotnet/libexec");
                candidates.Add("/usr/local/opt/dotnet/libexec");
                candidates.Add("/opt/homebrew/share/dotnet");
                candidates.Add("/usr/local/share/dotnet");
            }
            else
            {
                candidates.Add("/snap/dotnet-sdk/current");
            }

            var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            if (!string.IsNullOrEmpty(home))
            {
                candidates.Add(Path.Combine(home, ".dotnet"));
            }
        }

        foreach (var root in candidates)
        {
            if (string.IsNullOrWhiteSpace(root) || !Directory.Exists(root))
                continue;

            var sdkDir = Path.Combine(root, "sdk");
            if (!Directory.Exists(sdkDir))
                continue;

            try
            {
                var versionDirs = OrderSdkVersionDirectories(Directory.GetDirectories(sdkDir), Environment.Version.Major);

                foreach (var dir in versionDirs)
                {
                    if (File.Exists(Path.Combine(dir, "Microsoft.Build.Framework.dll")))
                    {
                        return dir;
                    }
                }
            }
            catch
            {
                // Skip if directory access fails
            }
        }

        return null;
    }

    internal static IEnumerable<T> OrderVisualStudioInstances<T>(
        IEnumerable<T> instances,
        Func<T, Version> getVersion,
        Func<T, string> getMsBuildPath,
        int preferredMajor)
    {
        return instances
            .Select(i =>
            {
                var version = getVersion(i);
                var msbuildPath = getMsBuildPath(i);
                var trimmed = msbuildPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                var dirName = Path.GetFileName(trimmed);
                var parsed = ParseSdkVersion(dirName);
                return (Instance: i, Version: version, Parsed: parsed);
            })
            .OrderByDescending(x => GetMajorPriority(x.Version.Major, preferredMajor))
            .ThenByDescending(x => x.Version)
            .ThenByDescending(x => x.Parsed.HasValue ? (x.Parsed.Value.IsStable ? 1 : 0) : 1)
            .ThenByDescending(x => x.Parsed?.Prerelease, PrereleaseVersionComparer.Instance)
            .Select(x => x.Instance);
    }

    internal static IEnumerable<string> OrderSdkVersionDirectories(IEnumerable<string> directories, int preferredMajor)
    {
        return directories
            .Select(d =>
            {
                var trimmed = d.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                var dirName = Path.GetFileName(trimmed);
                return (Path: d, DirName: dirName, Parsed: ParseSdkVersion(dirName));
            })
            .OrderByDescending(x => x.Parsed.HasValue ? 1 : 0)
            .ThenByDescending(x => x.Parsed.HasValue ? GetMajorPriority(x.Parsed.Value.Major, preferredMajor) : -1)
            .ThenByDescending(x => x.Parsed?.Major ?? -1)
            .ThenByDescending(x => x.Parsed?.Minor ?? -1)
            .ThenByDescending(x => x.Parsed?.Patch ?? -1)
            .ThenByDescending(x => x.Parsed?.Revision ?? -1)
            .ThenByDescending(x => x.Parsed?.IsStable == true ? 1 : 0)
            .ThenByDescending(x => x.Parsed?.Prerelease, PrereleaseVersionComparer.Instance)
            .ThenByDescending(x => x.DirName, StringComparer.OrdinalIgnoreCase)
            .Select(x => x.Path);
    }

    private static (int Major, int Minor, int Patch, int Revision, bool IsStable, string? Prerelease)? ParseSdkVersion(string? name)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            return null;
        }

        var dashIdx = name.IndexOf('-');
        var core = dashIdx >= 0 ? name[..dashIdx] : name;
        var prerelease = dashIdx >= 0 ? name[(dashIdx + 1)..] : null;
        if (dashIdx >= 0 && string.IsNullOrEmpty(prerelease))
        {
            return null;
        }

        var parts = core.Split('.');
        if (parts.Length < 2 || parts.Length > 4)
        {
            return null;
        }

        if (!int.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out var major) ||
            !int.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out var minor))
        {
            return null;
        }

        var patch = 0;
        if (parts.Length >= 3 && !int.TryParse(parts[2], NumberStyles.None, CultureInfo.InvariantCulture, out patch))
        {
            return null;
        }

        var revision = 0;
        if (parts.Length == 4 && !int.TryParse(parts[3], NumberStyles.None, CultureInfo.InvariantCulture, out revision))
        {
            return null;
        }

        return (major, minor, patch, revision, dashIdx < 0, prerelease);
    }

    private sealed class PrereleaseVersionComparer : IComparer<string?>
    {
        public static readonly PrereleaseVersionComparer Instance = new();

        public int Compare(string? x, string? y)
        {
            if (ReferenceEquals(x, y)) return 0;
            if (x == null) return -1;
            if (y == null) return 1;

            var xParts = x.Split('.');
            var yParts = y.Split('.');
            var len = Math.Min(xParts.Length, yParts.Length);
            for (int i = 0; i < len; i++)
            {
                var xp = xParts[i];
                var yp = yParts[i];
                var xIsNum = int.TryParse(xp, NumberStyles.None, CultureInfo.InvariantCulture, out var xn);
                var yIsNum = int.TryParse(yp, NumberStyles.None, CultureInfo.InvariantCulture, out var yn);

                if (xIsNum && yIsNum)
                {
                    var cmp = xn.CompareTo(yn);
                    if (cmp != 0) return cmp;
                }
                else if (xIsNum != yIsNum)
                {
                    // Per SemVer 2.0, numeric identifiers have lower precedence than non-numeric identifiers
                    return xIsNum ? -1 : 1;
                }
                else
                {
                    var cmp = StringComparer.OrdinalIgnoreCase.Compare(xp, yp);
                    if (cmp != 0) return cmp;
                }
            }

            return xParts.Length.CompareTo(yParts.Length);
        }
    }
}
