using System.Reflection;
using System.Runtime.CompilerServices;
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

            RegisterCore();
            Volatile.Write(ref _registered, true);
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void RegisterCore()
    {
        if (!MSBuildLocator.IsRegistered)
        {
            try
            {
                var instances = MSBuildLocator.QueryVisualStudioInstances().ToArray();
                if (instances.Length > 0)
                {
                    // Prefer highest matching the running .NET runtime major version (e.g. 10), then highest overall
                    var ordered = instances.OrderByDescending(i => i.Version).ToArray();
                    var target = ordered.FirstOrDefault(i => i.Version.Major == Environment.Version.Major)
                                 ?? ordered[0];
                    MSBuildLocator.RegisterInstance(target);
                    _resolvedSdkPath = target.MSBuildPath;
                }
                else
                {
                    var instance = MSBuildLocator.RegisterDefaults();
                    _resolvedSdkPath = instance?.MSBuildPath;
                }
            }
            catch
            {
                // Fallback: manually locate .NET SDK directory containing Microsoft.Build.Framework.dll
                var fallbackSdkPath = FindDotNetSdkPath();
                if (!string.IsNullOrEmpty(fallbackSdkPath))
                {
                    try
                    {
                        MSBuildLocator.RegisterMSBuildPath(fallbackSdkPath);
                        _resolvedSdkPath = fallbackSdkPath;
                    }
                    catch
                    {
                        _resolvedSdkPath = fallbackSdkPath;
                    }
                }
            }
        }

        _resolvedSdkPath ??= FindDotNetSdkPath();

        // Additional safety net: In environments where MSBuildLocator's internal resolver misses or
        // before MSBuildLocator hook, ensure AssemblyLoadContext can load Microsoft.Build.* from resolved SDK path.
        if (!string.IsNullOrEmpty(_resolvedSdkPath))
        {
            var sdkDir = _resolvedSdkPath;
            AssemblyLoadContext.Default.Resolving += (context, assemblyName) =>
            {
                if (assemblyName.Name != null &&
                    (assemblyName.Name.StartsWith("Microsoft.Build", StringComparison.OrdinalIgnoreCase) ||
                     assemblyName.Name.StartsWith("Microsoft.CodeAnalysis.Workspaces.MSBuild", StringComparison.OrdinalIgnoreCase)))
                {
                    var candidate = Path.Combine(sdkDir, assemblyName.Name + ".dll");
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
        }
    }

    private static string? FindDotNetSdkPath()
    {
        var candidates = new List<string?>();

        candidates.Add(Environment.GetEnvironmentVariable("DOTNET_ROOT"));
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
            candidates.Add(@"C:\Program Files\dotnet");
            candidates.Add(@"C:\Program Files (x86)\dotnet");
        }
        else
        {
            candidates.Add("/usr/share/dotnet");
            candidates.Add("/usr/local/share/dotnet");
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

    internal static IEnumerable<string> OrderSdkVersionDirectories(IEnumerable<string> directories, int preferredMajor)
    {
        return directories
            .Select(d => (Path: d, Parsed: ParseSdkVersion(Path.GetFileName(d))))
            .OrderByDescending(x => x.Parsed.HasValue ? 1 : 0)
            .ThenByDescending(x => x.Parsed.HasValue && x.Parsed.Value.Major == preferredMajor ? 1 : 0)
            .ThenByDescending(x => x.Parsed?.Major ?? -1)
            .ThenByDescending(x => x.Parsed?.Minor ?? -1)
            .ThenByDescending(x => x.Parsed?.Patch ?? -1)
            .ThenByDescending(x => x.Parsed?.IsStable == true ? 1 : 0)
            .ThenByDescending(x => Path.GetFileName(x.Path), StringComparer.OrdinalIgnoreCase)
            .Select(x => x.Path);
    }

    private static (int Major, int Minor, int Patch, bool IsStable)? ParseSdkVersion(string? name)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            return null;
        }

        var dashIdx = name.IndexOf('-');
        var core = dashIdx >= 0 ? name[..dashIdx] : name;
        var parts = core.Split('.');
        if (parts.Length < 2 || parts.Length > 4)
        {
            return null;
        }

        if (!int.TryParse(parts[0], out var major) || !int.TryParse(parts[1], out var minor))
        {
            return null;
        }

        var patch = 0;
        if (parts.Length >= 3 && !int.TryParse(parts[2], out patch))
        {
            return null;
        }

        return (major, minor, patch, dashIdx < 0);
    }
}
