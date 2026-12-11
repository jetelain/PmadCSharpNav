using System.Diagnostics;
using System.Globalization;
using System.IO.Compression;
using System.Text;
using AwesomeAssertions;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Pmad.CSharpNav.Cli.Client;
using Pmad.CSharpNav.Contracts;

namespace Pmad.CSharpNav.IntegrationTests;

[Collection("EnvironmentSensitive")]
public sealed class NuGetPackageIntegrationTests : IAsyncLifetime
{
    private readonly string _tempRoot;
    private readonly string _solutionlessDir;
    private readonly string _feedDir;
    private readonly string _cacheDir;
    private readonly string _cliAssembly;

    public NuGetPackageIntegrationTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), "csnav_nuget_e2e_" + Guid.NewGuid().ToString("N"));
        _solutionlessDir = Path.Combine(_tempRoot, "empty_cwd");
        _feedDir = Path.Combine(_tempRoot, "feed");
        _cacheDir = Path.Combine(_tempRoot, "pkg_cache");
        _cliAssembly = Path.Combine(AppContext.BaseDirectory, "Pmad.CSharpNav.Cli.dll");
    }

    public async Task InitializeAsync()
    {
        Directory.CreateDirectory(_solutionlessDir);
        Directory.CreateDirectory(_feedDir);
        Directory.CreateDirectory(_cacheDir);
        BuildSyntheticFeed();

        using var client = new NavDaemonClient();
        await client.StopDaemonAsync(NavConstants.StandaloneSolutionSentinel);
    }

    public async Task DisposeAsync()
    {
        try
        {
            using var client = new NavDaemonClient();
            await client.StopDaemonAsync(NavConstants.StandaloneSolutionSentinel);
        }
        catch
        {
            // Best effort
        }

        try
        {
            if (Directory.Exists(_tempRoot))
            {
                Directory.Delete(_tempRoot, recursive: true);
            }
        }
        catch
        {
            // Best effort
        }
    }

    private void BuildSyntheticFeed()
    {
        var coreSource = """
            namespace TestLib.Core
            {
                /// <summary>Core pipeline class.</summary>
                public class CorePipeline
                {
                    /// <summary>Executes core pipeline.</summary>
                    public string ExecuteCore(string input) => "core:" + input;
                }

                public abstract class CoreValidator<T>
                {
                    public virtual bool Validate(T item) => item != null;
                }
            }
            """;
        var (coreDll, coreXml) = CompileAssembly("TestLib.Core", "1.0.0", coreSource);
        WriteNupkg("TestLib.Core", "1.0.0", "Core library.", "docs/README.md", "# TestLib.Core", ("net8.0", "TestLib.Core.dll", coreDll, coreXml), null);

        var mainSource = """
            using TestLib.Core;
            namespace TestLib
            {
                /// <summary>Main facade.</summary>
                public class TestClient
                {
                    public CorePipeline Pipeline { get; } = new CorePipeline();
                    public string Run(string name) => Pipeline.ExecuteCore(name);
                }
            }
            """;
        var (mainDll, mainXml) = CompileAssembly("TestLib", "2.0.0", mainSource, [coreDll]);
        WriteNupkg("TestLib", "2.0.0", "Main library.", "README.md", "# TestLib 2.0.0\n\nUsage guide.", ("net8.0", "TestLib.dll", mainDll, mainXml), [("TestLib.Core", "[1.0.0, )")]);
    }

    private static (byte[] DllBytes, byte[] XmlBytes) CompileAssembly(string assemblyName, string version, string sourceCode, byte[][]? extra = null)
    {
        var parseOptions = new CSharpParseOptions(LanguageVersion.Latest, DocumentationMode.Parse);
        var references = new List<MetadataReference>();
        var trustedAssemblies = (AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES") as string)?.Split(Path.PathSeparator) ?? [];
        foreach (var path in trustedAssemblies)
        {
            var fileName = Path.GetFileName(path);
            if (fileName is "System.Runtime.dll" or "System.Private.CoreLib.dll" or "netstandard.dll")
            {
                references.Add(MetadataReference.CreateFromFile(path));
            }
        }
        if (extra != null)
        {
            foreach (var bytes in extra)
            {
                references.Add(MetadataReference.CreateFromImage(bytes));
            }
        }

        var tree = CSharpSyntaxTree.ParseText(sourceCode, parseOptions);
        var asmAttrTree = CSharpSyntaxTree.ParseText($"[assembly: System.Reflection.AssemblyVersion(\"{version}.0\")]", parseOptions);
        var compilation = CSharpCompilation.Create(assemblyName, [tree, asmAttrTree], references, new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));

        using var dllMs = new MemoryStream();
        using var xmlMs = new MemoryStream();
        var emitResult = compilation.Emit(dllMs, xmlDocumentationStream: xmlMs);
        emitResult.Success.Should().BeTrue();
        return (dllMs.ToArray(), xmlMs.ToArray());
    }

    private void WriteNupkg(
        string id,
        string version,
        string description,
        string readmePath,
        string readmeContent,
        (string Tfm, string DllName, byte[] DllBytes, byte[] XmlBytes) assembly,
        IReadOnlyList<(string Id, string Range)>? deps)
    {
        var nupkgPath = Path.Combine(_feedDir, $"{id}.{version}.nupkg");
        using var fs = File.Create(nupkgPath);
        using var archive = new ZipArchive(fs, ZipArchiveMode.Create);

        var sb = new StringBuilder();
        sb.AppendLine("<?xml version=\"1.0\" encoding=\"utf-8\"?>");
        sb.AppendLine("<package xmlns=\"http://schemas.microsoft.com/packaging/2013/05/nuspec.xsd\">");
        sb.AppendLine("  <metadata>");
        sb.AppendLine(CultureInfo.InvariantCulture, $"    <id>{id}</id>");
        sb.AppendLine(CultureInfo.InvariantCulture, $"    <version>{version}</version>");
        sb.AppendLine("    <authors>TestAuthor</authors>");
        sb.AppendLine(CultureInfo.InvariantCulture, $"    <description>{description}</description>");
        sb.AppendLine(CultureInfo.InvariantCulture, $"    <readme>{readmePath}</readme>");
        if (deps is { Count: > 0 })
        {
            sb.AppendLine("    <dependencies>");
            sb.AppendLine(CultureInfo.InvariantCulture, $"      <group targetFramework=\"{assembly.Tfm}\">");
            foreach (var (depId, range) in deps)
            {
                sb.AppendLine(CultureInfo.InvariantCulture, $"        <dependency id=\"{depId}\" version=\"{range}\" />");
            }
            sb.AppendLine("      </group>");
            sb.AppendLine("    </dependencies>");
        }
        sb.AppendLine("  </metadata>");
        sb.AppendLine("</package>");

        var nuspecEntry = archive.CreateEntry($"{id}.nuspec");
        using (var w = new StreamWriter(nuspecEntry.Open(), new UTF8Encoding(false))) w.Write(sb.ToString());

        var readmeEntry = archive.CreateEntry(readmePath);
        using (var w = new StreamWriter(readmeEntry.Open(), new UTF8Encoding(false))) w.Write(readmeContent);

        var dllEntry = archive.CreateEntry($"lib/{assembly.Tfm}/{assembly.DllName}");
        using (var s = dllEntry.Open()) s.Write(assembly.DllBytes, 0, assembly.DllBytes.Length);

        var xmlEntry = archive.CreateEntry($"lib/{assembly.Tfm}/{Path.ChangeExtension(assembly.DllName, ".xml")}");
        using (var s = xmlEntry.Open()) s.Write(assembly.XmlBytes, 0, assembly.XmlBytes.Length);
    }

    private async Task<(int ExitCode, string Stdout, string Stderr)> RunCliAsync(
        string args,
        string? workingDirectory = null,
        string? nugetPackagesDir = null)
    {
        File.Exists(_cliAssembly).Should().BeTrue();
        var psi = new ProcessStartInfo
        {
            FileName = "dotnet",
            Arguments = $"\"{_cliAssembly}\" {args}",
            WorkingDirectory = workingDirectory ?? _solutionlessDir,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        psi.Environment["CSNAV_PACKAGES_DIR"] = _cacheDir;
        if (!string.IsNullOrWhiteSpace(nugetPackagesDir))
        {
            psi.Environment["NUGET_PACKAGES"] = nugetPackagesDir;
        }

        using var proc = Process.Start(psi);
        proc.Should().NotBeNull();
        proc!.StandardInput.Close();

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        var stdoutTask = proc.StandardOutput.ReadToEndAsync(cts.Token);
        var stderrTask = proc.StandardError.ReadToEndAsync(cts.Token);
        await proc.WaitForExitAsync(cts.Token);

        var stdout = await stdoutTask;
        var stderr = await stderrTask;
        return (proc.ExitCode, stdout.Trim(), stderr.Trim());
    }

    [Fact]
    public async Task EndToEnd_Offline_Standalone_Packages_Readme_Search_Inspect_Decompile_And_Clean()
    {
        // 1. csnav packages (cold-starts standalone daemon)
        var (pkgExit, pkgOut, pkgErr) = await RunCliAsync($"packages TestLib --nuget-source \"{_feedDir}\" --format json");
        pkgExit.Should().Be(0, because: $"stderr: {pkgErr}");
        var pkgRes = NavJsonSerializer.Deserialize<PackageSearchResponse>(pkgOut);
        pkgRes.Should().NotBeNull();
        pkgRes!.Results.Should().Contain(r => r.Id == "TestLib" && r.Version == "2.0.0");

        // 2. csnav readme
        var (readmeExit, readmeOut, readmeErr) = await RunCliAsync($"readme TestLib@2.0.0 --nuget-source \"{_feedDir}\" --format json");
        readmeExit.Should().Be(0, because: $"stderr: {readmeErr}");
        var readmeRes = NavJsonSerializer.Deserialize<PackageReadmeResponse>(readmeOut);
        readmeRes.Should().NotBeNull();
        readmeRes!.Found.Should().BeTrue();
        readmeRes.Content.Should().Contain("# TestLib 2.0.0");

        // 3. csnav search --package (omitting pattern -> defaults to "*")
        var (searchExit, searchOut, searchErr) = await RunCliAsync($"search --package TestLib@2.0.0 --nuget-source \"{_feedDir}\" --format json");
        searchExit.Should().Be(0, because: $"stderr: {searchErr}");
        var searchRes = NavJsonSerializer.Deserialize<SearchApiResponse>(searchOut);
        searchRes.Should().NotBeNull();
        searchRes!.PackageId.Should().Be("TestLib");
        searchRes.PackageVersion.Should().Be("2.0.0");
        searchRes.Results.Should().Contain(r => r.Name.Contains("TestClient"));
        searchRes.Results.Should().Contain(r => r.Name.Contains("CorePipeline"));

        // 4. csnav inspect --package (1-hop generic type)
        var (inspectExit, inspectOut, inspectErr) = await RunCliAsync($"inspect --package TestLib@2.0.0 --type \"CoreValidator<T>\" --no-inherited --nuget-source \"{_feedDir}\" --format json");
        inspectExit.Should().Be(0, because: $"stderr: {inspectErr}");
        var inspectRes = NavJsonSerializer.Deserialize<ExploreTypeResponse>(inspectOut);
        inspectRes.Should().NotBeNull();
        inspectRes!.PackageId.Should().Be("TestLib");
        inspectRes.Type.FullName.Should().Be("TestLib.Core.CoreValidator<T>");

        // 5. csnav decompile --package (1-hop dotted symbol)
        var (decExit, decOut, decErr) = await RunCliAsync($"decompile --package TestLib@2.0.0 --symbol TestLib.Core.CorePipeline.ExecuteCore --nuget-source \"{_feedDir}\" --format json");
        decExit.Should().Be(0, because: $"stderr: {decErr}");
        var decRes = NavJsonSerializer.Deserialize<DecompileResponse>(decOut);
        decRes.Should().NotBeNull();
        decRes!.Assembly.Should().Be("TestLib.Core");
        decRes.PackageId.Should().Be("TestLib");
        decRes.Source.Should().Contain("core:");

        // 6. csnav server status (from solution-less dir)
        var (statusExit, statusOut, statusErr) = await RunCliAsync("server status --format json");
        statusExit.Should().Be(0, because: $"stderr: {statusErr}");
        var statusRes = NavJsonSerializer.Deserialize<WorkspaceStatusResponse>(statusOut);
        statusRes.Should().NotBeNull();
        statusRes!.State.Should().Be("ready");
        statusRes.SolutionPath.Should().Be(NavConstants.StandaloneSolutionSentinel);
        statusRes.ProjectCount.Should().Be(0);

        // 7. csnav package clean WHILE daemon is still running -> zero file locks (SkippedFiles == 0)
        var (cleanExit, cleanOut, cleanErr) = await RunCliAsync("package clean --format json");
        cleanExit.Should().Be(0, because: $"stderr: {cleanErr}");
        var cleanRes = NavJsonSerializer.Deserialize<PackageCleanResponse>(cleanOut);
        cleanRes.Should().NotBeNull();
        cleanRes!.RemovedPackages.Should().BeGreaterThanOrEqualTo(2);
        cleanRes.ReclaimedBytes.Should().BeGreaterThan(0);
        cleanRes.SkippedFiles.Should().Be(0);

        // 8. csnav server stop (from solution-less dir)
        var (stopExit, stopOut, stopErr) = await RunCliAsync("server stop --format json");
        stopExit.Should().Be(0, because: $"stderr: {stopErr}");
        stopOut.Should().Contain("\"status\":\"stopped\"");
    }

    [Fact]
    public async Task EndToEnd_UnrestoredWorkspace_WithNuGetPackagesEnv_Status_Fallback_And_Diagnostics()
    {
        var nugetCacheDir = Path.Combine(_tempRoot, "global_nuget_cache");
        var repoDir = Path.Combine(_tempRoot, "unrestored_repo");
        Directory.CreateDirectory(nugetCacheDir);
        Directory.CreateDirectory(repoDir);

        // Populate lowercase global NUGET_PACKAGES cache (without .nupkg feed)
        var offlineSource = """
            namespace OfflineLib
            {
                /// <summary>Service from offline NuGet cache.</summary>
                public class OfflineService
                {
                    public string Compute(int x) => "offline:" + x;
                }
            }
            """;
        var (offlineDll, offlineXml) = CompileAssembly("OfflineLib", "1.4.2", offlineSource);
        var pkgDir = Path.Combine(nugetCacheDir, "offlinelib", "1.4.2", "lib", "net8.0");
        Directory.CreateDirectory(pkgDir);
        await File.WriteAllBytesAsync(Path.Combine(pkgDir, "OfflineLib.dll"), offlineDll);
        await File.WriteAllBytesAsync(Path.Combine(pkgDir, "OfflineLib.xml"), offlineXml);
        await File.WriteAllTextAsync(Path.Combine(nugetCacheDir, "offlinelib", "1.4.2", "offlinelib.nuspec"), """
            <?xml version="1.0" encoding="utf-8"?>
            <package xmlns="http://schemas.microsoft.com/packaging/2013/05/nuspec.xsd">
              <metadata>
                <id>OfflineLib</id>
                <version>1.4.2</version>
                <authors>Test</authors>
                <description>Offline test lib</description>
              </metadata>
            </package>
            """);

        // Unrestored project (no obj/project.assets.json, read-only csproj)
        var csprojPath = Path.Combine(repoDir, "UnrestoredApp.csproj");
        await File.WriteAllTextAsync(csprojPath, """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <TargetFramework>net8.0</TargetFramework>
              </PropertyGroup>
              <ItemGroup>
                <PackageReference Include="OfflineLib" Version="1.4.2" />
              </ItemGroup>
            </Project>
            """);
        await File.WriteAllTextAsync(Path.Combine(repoDir, "Program.cs"), "namespace UnrestoredApp; public class Program { public static void Main() {} }");
        File.SetAttributes(csprojPath, FileAttributes.ReadOnly);

        try
        {
            // 1. csnav server status (starts daemon and inspects unrestored state)
            var (startExit, _, startErr) = await RunCliAsync("server start", repoDir, nugetCacheDir);
            startExit.Should().Be(0, because: $"stderr: {startErr}");
            var (statusJsonExit, statusJsonOut, statusJsonErr) = await RunCliAsync("server status --format json", repoDir, nugetCacheDir);
            statusJsonExit.Should().Be(0, because: $"stderr: {statusJsonErr}");
            var status = NavJsonSerializer.Deserialize<WorkspaceStatusResponse>(statusJsonOut);
            status.Should().NotBeNull();
            status!.IsRestored.Should().BeFalse();
            status.UnrestoredProjectCount.Should().Be(1);
            status.UnrestoredProjects.Should().Contain("UnrestoredApp");
            status.RestoreHint.Should().Contain("dotnet restore").And.Contain("--package");

            var (statusMdExit, statusMdOut, _) = await RunCliAsync("server status --format markdown", repoDir, nugetCacheDir);
            statusMdExit.Should().Be(0);
            statusMdOut.Should().Contain("**Restored:** No");

            // 2. Explicit --package without version or --nuget-source resolves from NUGET_PACKAGES + csproj
            var (decPkgExit, decPkgOut, decPkgErr) = await RunCliAsync(
                "decompile --package OfflineLib --type OfflineLib.OfflineService --member Compute --format json",
                repoDir,
                nugetCacheDir);
            decPkgExit.Should().Be(0, because: $"stderr: {decPkgErr}");
            var decPkgRes = NavJsonSerializer.Deserialize<DecompileResponse>(decPkgOut);
            decPkgRes.Should().NotBeNull();
            decPkgRes!.PackageId.Should().Be("OfflineLib");
            decPkgRes.PackageVersion.Should().Be("1.4.2");
            decPkgRes.Source.Should().Contain("offline:");

            var (inspPkgExit, inspPkgOut, inspPkgErr) = await RunCliAsync(
                "inspect --package OfflineLib --type OfflineLib.OfflineService --no-inherited --format json",
                repoDir,
                nugetCacheDir);
            inspPkgExit.Should().Be(0, because: $"stderr: {inspPkgErr}");
            var inspPkgRes = NavJsonSerializer.Deserialize<ExploreTypeResponse>(inspPkgOut);
            inspPkgRes.Should().NotBeNull();
            inspPkgRes!.PackageId.Should().Be("OfflineLib");
            inspPkgRes.PackageVersion.Should().Be("1.4.2");
            inspPkgRes.Type.Summary.Should().Contain("Service from offline NuGet cache");

            // 3. Automatic fallback via --assembly without --package
            var (decAsmExit, decAsmOut, decAsmErr) = await RunCliAsync(
                "decompile --assembly OfflineLib --type OfflineLib.OfflineService --format json",
                repoDir,
                nugetCacheDir);
            decAsmExit.Should().Be(0, because: $"stderr: {decAsmErr}");
            var decAsmRes = NavJsonSerializer.Deserialize<DecompileResponse>(decAsmOut);
            decAsmRes.Should().NotBeNull();
            decAsmRes!.PackageId.Should().Be("OfflineLib");
            decAsmRes.PackageVersion.Should().Be("1.4.2");

            var (inspAsmExit, inspAsmOut, inspAsmErr) = await RunCliAsync(
                "inspect --assembly OfflineLib --type OfflineLib.OfflineService --no-inherited --format json",
                repoDir,
                nugetCacheDir);
            inspAsmExit.Should().Be(0, because: $"stderr: {inspAsmErr}");
            var inspAsmRes = NavJsonSerializer.Deserialize<ExploreTypeResponse>(inspAsmOut);
            inspAsmRes.Should().NotBeNull();
            inspAsmRes!.PackageId.Should().Be("OfflineLib");
            inspAsmRes.Type.Summary.Should().Contain("Service from offline NuGet cache");

            // 4. Failed decompile/inspect/definition/search emit explicit unrestored diagnostics (JSON + stderr markdown)
            var (searchMissExit, searchMissOut, searchMissErr) = await RunCliAsync(
                "search MissingApi --assembly MissingNuGetPkg --format json",
                repoDir,
                nugetCacheDir);
            searchMissExit.Should().Be(0, because: $"stderr: {searchMissErr}");
            var searchMissRes = NavJsonSerializer.Deserialize<SearchApiResponse>(searchMissOut);
            searchMissRes.Should().NotBeNull();
            searchMissRes!.WorkspaceRestored.Should().BeFalse();
            searchMissRes.NuGetPackagesPath.Should().Be(nugetCacheDir);
            searchMissRes.Hint.Should().Contain("dotnet restore").And.Contain("--package MissingNuGetPkg");

            var (failJsonExit, failJsonOut, _) = await RunCliAsync(
                "decompile --assembly MissingNuGetPkg --type MissingNuGetPkg.Foo --format json",
                repoDir,
                nugetCacheDir);
            failJsonExit.Should().Be(1);
            var errObj = NavJsonSerializer.Deserialize<ErrorResponse>(failJsonOut);
            errObj.Should().NotBeNull();
            errObj!.WorkspaceRestored.Should().BeFalse();
            errObj.NuGetPackagesPath.Should().Be(nugetCacheDir);
            errObj.Hint.Should().Contain("dotnet restore").And.Contain("--package MissingNuGetPkg");

            var (failMdExit, failMdOut, failMdErr) = await RunCliAsync(
                "definition --symbol MissingNuGetPkg.Foo --format markdown",
                repoDir,
                nugetCacheDir);
            failMdExit.Should().Be(1);
            failMdOut.Should().BeEmpty();
            failMdErr.Should().Contain("not restored").And.Contain("dotnet restore");
        }
        finally
        {
            try
            {
                if (File.Exists(csprojPath))
                {
                    File.SetAttributes(csprojPath, FileAttributes.Normal);
                }
            }
            catch
            {
            }

            using var client = new NavDaemonClient();
            await client.StopDaemonAsync(csprojPath);
        }
    }

    [Fact]
    public async Task LiveNuGetOrg_SmokeTest_WhenOptedIn()
    {
        if (!string.Equals(Environment.GetEnvironmentVariable("CSNAV_LIVE_NUGET_TESTS"), "1", StringComparison.Ordinal))
        {
            return;
        }

        var (pkgExit, pkgOut, pkgErr) = await RunCliAsync("packages Polly --exact-match --format json");
        pkgExit.Should().Be(0, because: $"stderr: {pkgErr}");
        var pkgRes = NavJsonSerializer.Deserialize<PackageSearchResponse>(pkgOut);
        pkgRes.Should().NotBeNull();
        pkgRes!.Results.Should().ContainSingle(r => string.Equals(r.Id, "Polly", StringComparison.OrdinalIgnoreCase));

        var (readmeExit, readmeOut, readmeErr) = await RunCliAsync("readme Polly@8.4.2 --format json");
        readmeExit.Should().Be(0, because: $"stderr: {readmeErr}");
        var readmeRes = NavJsonSerializer.Deserialize<PackageReadmeResponse>(readmeOut);
        readmeRes.Should().NotBeNull();
        readmeRes!.Found.Should().BeTrue();

        var (decExit, decOut, decErr) = await RunCliAsync("decompile --package Polly@8.4.2 --symbol Polly.ResiliencePipeline.ExecuteAsync --format json");
        decExit.Should().Be(0, because: $"stderr: {decErr}");
        var decRes = NavJsonSerializer.Deserialize<DecompileResponse>(decOut);
        decRes.Should().NotBeNull();
        decRes!.PackageId.Should().Be("Polly");
    }

    [Fact]
    public async Task CliValidation_And_StandaloneSearchAssembly_And_CleanNonExistentDir()
    {
        // 1. Validation errors fail fast in JSON without spawning daemon
        var (inspExit, inspOut, _) = await RunCliAsync("inspect --package MediatR --format json");
        inspExit.Should().Be(1);
        NavJsonSerializer.Deserialize<ErrorResponse>(inspOut)!.Code.Should().Be("INVALID_REQUEST");

        var (decExit, decOut, _) = await RunCliAsync("decompile --package Polly --format json");
        decExit.Should().Be(1);
        NavJsonSerializer.Deserialize<ErrorResponse>(decOut)!.Code.Should().Be("INVALID_REQUEST");

        var (searchBadExit, searchBadOut, _) = await RunCliAsync("search Foo --package-version 1.0.0 --format json");
        searchBadExit.Should().Be(1);
        NavJsonSerializer.Deserialize<ErrorResponse>(searchBadOut)!.Code.Should().Be("INVALID_REQUEST");

        // 2. csnav package clean on non-existent CSNAV_PACKAGES_DIR must NOT create the directory
        var nonExistentDir = Path.Combine(_tempRoot, "never_created_pkg_cache");
        var cleanPsi = new ProcessStartInfo
        {
            FileName = "dotnet",
            Arguments = $"\"{_cliAssembly}\" package clean --format json",
            WorkingDirectory = _solutionlessDir,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        cleanPsi.Environment["CSNAV_PACKAGES_DIR"] = nonExistentDir;
        using (var cleanProc = Process.Start(cleanPsi)!)
        {
            var cleanOutTask = cleanProc.StandardOutput.ReadToEndAsync();
            var cleanErrTask = cleanProc.StandardError.ReadToEndAsync();
            await cleanProc.WaitForExitAsync();
            var cleanOut = await cleanOutTask;
            var cleanErr = await cleanErrTask;
            cleanProc.ExitCode.Should().Be(0, because: $"stderr: {cleanErr}");
            var cleanRes = NavJsonSerializer.Deserialize<PackageCleanResponse>(cleanOut);
            cleanRes!.RemovedPackages.Should().Be(0);
        }
        Directory.Exists(nonExistentDir).Should().BeFalse();

        // 3. Standalone search --assembly from solution-less directory probes NUGET_PACKAGES
        var nugetCacheDir = Path.Combine(_tempRoot, "standalone_search_nuget");
        var (offlineDll, _) = CompileAssembly("StandaloneLib", "1.0.0", "namespace StandaloneLib { public class StandaloneWidget { public int Ping() => 7; } }");
        var pkgLibDir = Path.Combine(nugetCacheDir, "standalonelib", "1.0.0", "lib", "net8.0");
        Directory.CreateDirectory(pkgLibDir);
        await File.WriteAllBytesAsync(Path.Combine(pkgLibDir, "StandaloneLib.dll"), offlineDll);
        await File.WriteAllTextAsync(Path.Combine(nugetCacheDir, "standalonelib", "1.0.0", "standalonelib.nuspec"),
            "<?xml version=\"1.0\"?><package><metadata><id>StandaloneLib</id><version>1.0.0</version><authors>T</authors><description>D</description></metadata></package>");

        var (sExit, sOut, sErr) = await RunCliAsync("search \"*\" --assembly StandaloneLib --format json", _solutionlessDir, nugetCacheDir);
        sExit.Should().Be(0, because: $"stderr: {sErr}");
        var sRes = NavJsonSerializer.Deserialize<SearchApiResponse>(sOut);
        sRes.Should().NotBeNull();
        sRes!.PackageId.Should().Be("StandaloneLib");
        sRes.Results.Should().Contain(r => r.Name.Contains("StandaloneWidget"));
    }
}
