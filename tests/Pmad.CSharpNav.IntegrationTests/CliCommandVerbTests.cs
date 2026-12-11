using System.CommandLine;
using System.Diagnostics;
using AwesomeAssertions;
using Pmad.CSharpNav.Cli.Client;
using Pmad.CSharpNav.Cli.Commands;
using Pmad.CSharpNav.Contracts;

namespace Pmad.CSharpNav.IntegrationTests;

[Collection("EnvironmentSensitive")]
public sealed class CliCommandVerbTests
{
    private static RootCommand CreateTestRoot()
    {
        var root = new RootCommand("Test csnav CLI");
        var globals = new GlobalOptions();
        globals.AddTo(root);

        using var client = new NavDaemonClient();
        root.Add(ReferencesCommand.Create(globals, client));
        root.Add(DefinitionCommand.Create(globals, client));
        root.Add(ImplementationsCommand.Create(globals, client));
        root.Add(SearchCommand.Create(globals, client));
        root.Add(InspectCommand.Create(globals, client));
        root.Add(DecompileCommand.Create(globals, client));
        root.Add(PackageCommand.Create(globals, client));
        root.Add(PackageCommand.CreatePackagesAlias(globals, client));
        root.Add(PackageCommand.CreateReadmeAlias(globals, client));
        root.Add(ServerCommand.Create(globals, client));
        return root;
    }

    [Theory]
    [InlineData("definition --symbol MyClass")]
    [InlineData("definitions --symbol MyClass")]
    [InlineData("def --symbol MyClass")]
    [InlineData("goto-def --symbol MyClass")]
    [InlineData("find-def --symbol MyClass")]
    public void Definition_Command_And_Aliases_Parse_Successfully(string commandLine)
    {
        var root = CreateTestRoot();
        var parseResult = root.Parse(commandLine);

        parseResult.Errors.Should().BeEmpty();
        parseResult.CommandResult.Command.Name.Should().Be("definition");
    }

    [Theory]
    [InlineData("implementations --symbol IMyInterface")]
    [InlineData("implementation --symbol IMyInterface")]
    [InlineData("impl --symbol IMyInterface")]
    [InlineData("goto-impl --symbol IMyInterface")]
    [InlineData("find-impl --symbol IMyInterface")]
    public void Implementations_Command_And_Aliases_Parse_Successfully(string commandLine)
    {
        var root = CreateTestRoot();
        var parseResult = root.Parse(commandLine);

        parseResult.Errors.Should().BeEmpty();
        parseResult.CommandResult.Command.Name.Should().Be("implementations");
    }

    [Theory]
    [InlineData("references --symbol MyClass")]
    [InlineData("reference --symbol MyClass")]
    [InlineData("refs --symbol MyClass")]
    [InlineData("ref --symbol MyClass")]
    [InlineData("find-refs --symbol MyClass")]
    public void References_Command_And_Aliases_Parse_Successfully(string commandLine)
    {
        var root = CreateTestRoot();
        var parseResult = root.Parse(commandLine);

        parseResult.Errors.Should().BeEmpty();
        parseResult.CommandResult.Command.Name.Should().Be("references");
    }

    [Theory]
    [InlineData("search MySymbol")]
    [InlineData("search MySymbol --project Pmad.CSharpNav.Cli")]
    [InlineData("api MySymbol")]
    [InlineData("find MySymbol")]
    public void Search_Command_And_Aliases_Parse_Successfully(string commandLine)
    {
        var root = CreateTestRoot();
        var parseResult = root.Parse(commandLine);

        parseResult.Errors.Should().BeEmpty();
        parseResult.CommandResult.Command.Name.Should().Be("search");
    }

    [Theory]
    [InlineData("inspect --type MyNamespace.MyClass")]
    [InlineData("explore --type MyNamespace.MyClass")]
    [InlineData("type --type MyNamespace.MyClass")]
    public void Inspect_Command_And_Aliases_Parse_Successfully(string commandLine)
    {
        var root = CreateTestRoot();
        var parseResult = root.Parse(commandLine);

        parseResult.Errors.Should().BeEmpty();
        parseResult.CommandResult.Command.Name.Should().Be("inspect");
    }

    [Theory]
    [InlineData("server start")]
    [InlineData("server start --format json")]
    [InlineData("server status")]
    [InlineData("server status --format json")]
    [InlineData("server reload")]
    [InlineData("server stop")]
    public void Server_Command_Parses_Successfully(string commandLine)
    {
        var root = CreateTestRoot();
        var parseResult = root.Parse(commandLine);

        parseResult.Errors.Should().BeEmpty();
        var cmd = parseResult.CommandResult.Command;
        cmd.Parents.Should().Contain(p => p.Name == "server");
    }

    [Theory]
    [InlineData("package search jwt")]
    [InlineData("package search \"csv parser\" --prerelease --exact-match --sort-by downloads --limit 10 --offset 5 --nuget-source https://api.nuget.org/v3/index.json")]
    [InlineData("packages polly --sort-by name")]
    [InlineData("package readme Polly@8.4.2 --package-version 8.4.2 --nuget-source MyGet")]
    [InlineData("readme MediatR")]
    [InlineData("package clean")]
    [InlineData("package clean --format json")]
    [InlineData("search --package Bogus --kind type")]
    [InlineData("search *Retry* --package Polly@8.4.2 --nuget-source local")]
    [InlineData("inspect --package MediatR@12.4.1 --type IMediator --no-inherited")]
    [InlineData("decompile --package Polly@8.4.2 --symbol Polly.ResiliencePipeline.ExecuteAsync")]
    public void Package_Commands_And_Options_Parse_Successfully(string commandLine)
    {
        var root = CreateTestRoot();
        var parseResult = root.Parse(commandLine);

        parseResult.Errors.Should().BeEmpty();
    }

#pragma warning disable CS0618 // Type or member is obsolete
    [Fact]
    public void Obsolete_Command_Factories_Remain_Functional()
    {
        var globals = new GlobalOptions();
        using var client = new NavDaemonClient();

        var refs = RefsCommand.Create(globals, client);
        refs.Name.Should().Be("references");
        refs.Aliases.Should().Contain("refs");

        var api = ApiCommand.Create(globals, client);
        api.Name.Should().Be("search");
        api.Aliases.Should().Contain("api");

        var explore = ExploreCommand.Create(globals, client);
        explore.Name.Should().Be("inspect");
        explore.Aliases.Should().Contain("explore");
    }
#pragma warning restore CS0618

    [Fact]
    public void PackageCommand_CleanPackagesCache_DoesNotDoubleCountLockedFiles_OrCountEmptyDirs()
    {
        var tempCache = Path.Combine(Path.GetTempPath(), "csnav_clean_test_" + Guid.NewGuid().ToString("N"));
        try
        {
            var lockedDllDir = Path.Combine(tempCache, "polly", "8.4.2", "lib", "net8.0");
            Directory.CreateDirectory(lockedDllDir);
            var lockedFile = Path.Combine(lockedDllDir, "Polly.dll");
            File.WriteAllBytes(lockedFile, [1, 2, 3, 4]);

            // Empty package directory (no files, no versions)
            Directory.CreateDirectory(Path.Combine(tempCache, "emptypkg"));

            if (OperatingSystem.IsWindows())
            {
                using var lockHandle = new FileStream(lockedFile, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
                var result = PackageCommand.CleanPackagesCache(tempCache);
                result.SkippedFiles.Should().Be(1);
                result.RemovedPackages.Should().Be(0);
            }
            else if ((OperatingSystem.IsLinux() || OperatingSystem.IsMacOS()) &&
                     !string.Equals(Environment.UserName, "root", StringComparison.Ordinal))
            {
                File.SetUnixFileMode(lockedDllDir, UnixFileMode.UserRead | UnixFileMode.UserExecute);
                try
                {
                    var result = PackageCommand.CleanPackagesCache(tempCache);
                    result.SkippedFiles.Should().Be(1);
                    result.RemovedPackages.Should().Be(0);
                }
                finally
                {
                    if (Directory.Exists(lockedDllDir))
                    {
                        File.SetUnixFileMode(lockedDllDir, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
                    }
                }
            }

            // Once unlocked, cleaning removes the package version once (not counting emptypkg)
            var finalResult = PackageCommand.CleanPackagesCache(tempCache);
            finalResult.SkippedFiles.Should().Be(0);
            finalResult.RemovedPackages.Should().Be(1);
            finalResult.ReclaimedBytes.Should().Be(4);
        }
        finally
        {
            if (Directory.Exists(tempCache))
            {
                if ((OperatingSystem.IsLinux() || OperatingSystem.IsMacOS()) && Directory.Exists(Path.Combine(tempCache, "polly", "8.4.2", "lib", "net8.0")))
                {
                    File.SetUnixFileMode(Path.Combine(tempCache, "polly", "8.4.2", "lib", "net8.0"), UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
                }
                Directory.Delete(tempCache, recursive: true);
            }
        }
    }

    [Fact]
    public void NavDaemonClient_RejectsStandaloneSentinel_WhenNotAllowed_AndBypassesWmiOnProxyEnv()
    {
        var act = () => NavDaemonClient.ResolveSolutionPath(Pmad.CSharpNav.Contracts.NavConstants.StandaloneSolutionSentinel, allowStandalone: false);
        act.Should().Throw<InvalidOperationException>().WithMessage("*requires a C# solution*");

        NavDaemonClient.ResolveSolutionPath(Pmad.CSharpNav.Contracts.NavConstants.StandaloneSolutionSentinel, allowStandalone: true)
            .Should().Be(Pmad.CSharpNav.Contracts.NavConstants.StandaloneSolutionSentinel);

        var prevProxy = Environment.GetEnvironmentVariable("HTTPS_PROXY");
        try
        {
            Environment.SetEnvironmentVariable("HTTPS_PROXY", "http://127.0.0.1:8888");
            NavDaemonClient.ShouldBypassWmiForEnvironment().Should().BeTrue();
        }
        finally
        {
            Environment.SetEnvironmentVariable("HTTPS_PROXY", prevProxy);
        }
    }

    [Fact]
    public void PackageCommand_CleanPackagesCache_PreservesLockFiles_AndRemovesTrashDirs()
    {
        var tempCache = Path.Combine(Path.GetTempPath(), "csnav_clean_lock_test_" + Guid.NewGuid().ToString("N"));
        try
        {
            Directory.CreateDirectory(tempCache);
            var lockFile = Path.Combine(tempCache, "polly.8.4.2.lock");
            File.WriteAllText(lockFile, string.Empty);

            var trashDir = Path.Combine(tempCache, "polly.8.4.2.trash.1234");
            Directory.CreateDirectory(trashDir);
            File.WriteAllBytes(Path.Combine(trashDir, "stale.dll"), [1, 2, 3, 4, 5]);

            var result = PackageCommand.CleanPackagesCache(tempCache);
            result.SkippedFiles.Should().Be(0);
            result.ReclaimedBytes.Should().Be(5);
            File.Exists(lockFile).Should().BeTrue();
            Directory.Exists(trashDir).Should().BeFalse();
        }
        finally
        {
            if (Directory.Exists(tempCache))
            {
                Directory.Delete(tempCache, recursive: true);
            }
        }
    }

    [Fact]
    public void NavDaemonClient_ThrowResponseError_DoesNotTreatProblemDetailsAsBlankNavClientException()
    {
        var problemDetailsJson = """{"type":"https://tools.ietf.org/html/rfc9110","title":"Bad Request","status":400}""";
        var act = () => NavDaemonClient.ThrowResponseError(System.Net.HttpStatusCode.BadRequest, problemDetailsJson);
        act.Should().Throw<HttpRequestException>().WithMessage("*400*");

        var errorJson = NavJsonSerializer.Serialize(new ErrorResponse("INVALID_REQUEST", "Bad arg", "INVALID_REQUEST"));
        var navAct = () => NavDaemonClient.ThrowResponseError(System.Net.HttpStatusCode.BadRequest, errorJson);
        navAct.Should().Throw<NavClientException>().Which.Code.Should().Be("INVALID_REQUEST");
    }

    [Fact]
    public void PackageCommand_CleanPackagesCache_SkipsJunctionOrSymlinkTargets_AndSkipsLockedEntries()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), "csnav_clean_safety_" + Guid.NewGuid().ToString("N"));
        try
        {
            var cacheDir = Path.Combine(tempRoot, "cache");
            var outsideTarget = Path.Combine(tempRoot, "outside");
            Directory.CreateDirectory(cacheDir);
            Directory.CreateDirectory(outsideTarget);
            var preservedFile = Path.Combine(outsideTarget, "important.txt");
            File.WriteAllText(preservedFile, "keep-me");

            var linkDir = Path.Combine(cacheDir, "linkedpkg");
            if (OperatingSystem.IsWindows())
            {
                using var proc = Process.Start(new ProcessStartInfo("cmd.exe", $"/c mklink /J \"{linkDir}\" \"{outsideTarget}\"")
                {
                    CreateNoWindow = true,
                    UseShellExecute = false
                });
                proc!.WaitForExit(5000);
                proc.ExitCode.Should().Be(0);
            }
            else
            {
                Directory.CreateSymbolicLink(linkDir, outsideTarget);
            }

            // Locked staging and version directories must not be deleted while .lock is held exclusively
            var stagingDir = Path.Combine(cacheDir, "polly.8.4.2.staging.9999");
            Directory.CreateDirectory(stagingDir);
            File.WriteAllText(Path.Combine(stagingDir, "part.dll"), "staging");

            var verDir = Path.Combine(cacheDir, "polly", "8.4.2");
            Directory.CreateDirectory(verDir);
            File.WriteAllText(Path.Combine(verDir, "polly.dll"), "versioned");

            var lockPath = Path.Combine(cacheDir, "polly.8.4.2.lock");
            using (var heldLock = new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None))
            {
                var result = PackageCommand.CleanPackagesCache(cacheDir);
                result.SkippedFiles.Should().BeGreaterThanOrEqualTo(2);
            }

            File.Exists(preservedFile).Should().BeTrue("target directory contents behind a junction/symlink must never be deleted");
            Directory.Exists(linkDir).Should().BeFalse("only the reparse link itself should be removed");
            Directory.Exists(stagingDir).Should().BeTrue();
            Directory.Exists(verDir).Should().BeTrue();
            File.Exists(lockPath).Should().BeTrue();
        }
        finally
        {
            if (Directory.Exists(tempRoot))
            {
                Directory.Delete(tempRoot, recursive: true);
            }
        }
    }

    [Fact]
    public void NavDiscovery_FindExistingPackagesDirectory_ReturnsNullWhenWritablePreferredMissing_AndIgnoresRelativeXdg()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), "csnav_disc_test_" + Guid.NewGuid().ToString("N"));
        var prevPkgsDir = Environment.GetEnvironmentVariable("CSNAV_PACKAGES_DIR");
        var prevXdgState = Environment.GetEnvironmentVariable("XDG_STATE_HOME");
        try
        {
            Directory.CreateDirectory(tempRoot);
            var nonExistentPreferred = Path.Combine(tempRoot, "not-yet-created-packages");
            Environment.SetEnvironmentVariable("CSNAV_PACKAGES_DIR", nonExistentPreferred);

            NavDiscovery.FindExistingPackagesDirectory().Should().BeNull();
            Directory.Exists(nonExistentPreferred).Should().BeFalse();

            if (!OperatingSystem.IsWindows())
            {
                Environment.SetEnvironmentVariable("XDG_STATE_HOME", "relative/state/path");
                Environment.SetEnvironmentVariable("CSNAV_PACKAGES_DIR", null);
                Path.IsPathRooted(NavDiscovery.GetServersDirectory()).Should().BeTrue();
                Path.IsPathRooted(NavDiscovery.GetPackagesDirectoryPath()).Should().BeTrue();
            }
        }
        finally
        {
            Environment.SetEnvironmentVariable("CSNAV_PACKAGES_DIR", prevPkgsDir);
            Environment.SetEnvironmentVariable("XDG_STATE_HOME", prevXdgState);
            if (Directory.Exists(tempRoot))
            {
                Directory.Delete(tempRoot, recursive: true);
            }
        }
    }

    [Fact]
    public async Task CliValidation_RejectsInvalidFlagsAndEmptyDirs_AndStatusDoesNotAutoSpawn()
    {
        var root = CreateTestRoot();

        // Invalid --format rejected by Option validator
        root.Parse("search Foo --format xml").Errors.Should().NotBeEmpty();

        // server --standalone parses cleanly
        var statusStandalone = root.Parse("server status --standalone");
        statusStandalone.Errors.Should().BeEmpty();
        root.Parse("server start --standalone").Errors.Should().BeEmpty();
        root.Parse("server stop --standalone").Errors.Should().BeEmpty();

        // NavDaemonClient.ResolveSolutionPath throws FileNotFoundException on an empty directory
        var emptyDir = Path.Combine(Path.GetTempPath(), "csnav_empty_sln_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(emptyDir);
        try
        {
            var act = () => NavDaemonClient.ResolveSolutionPath(emptyDir, allowStandalone: true);
            act.Should().Throw<FileNotFoundException>();
        }
        finally
        {
            Directory.Delete(emptyDir, recursive: true);
        }

        // Invoke validations cleanly with live client & isolated console output
        var originalOut = Console.Out;
        var originalErr = Console.Error;
        try
        {
            using var outWriter = new StringWriter();
            using var errWriter = new StringWriter();
            Console.SetOut(outWriter);
            Console.SetError(errWriter);

            using var liveClient = new NavDaemonClient();
            var liveRoot = new RootCommand("Test");
            var globals = new GlobalOptions();
            globals.AddTo(liveRoot);
            liveRoot.Add(DefinitionCommand.Create(globals, liveClient));
            liveRoot.Add(DecompileCommand.Create(globals, liveClient));
            liveRoot.Add(InspectCommand.Create(globals, liveClient));
            liveRoot.Add(PackageCommand.Create(globals, liveClient));
            liveRoot.Add(PackageCommand.CreatePackagesAlias(globals, liveClient));
            liveRoot.Add(ServerCommand.Create(globals, liveClient));

            (await liveRoot.Parse("definition --file \"\" --line 1").InvokeAsync()).Should().Be(1);
            (await liveRoot.Parse("definition --file Foo.cs --symbol Bar --line 1").InvokeAsync()).Should().Be(1);
            (await liveRoot.Parse("inspect --package Polly --line 1").InvokeAsync()).Should().Be(1);
            (await liveRoot.Parse("decompile --assembly System.Runtime").InvokeAsync()).Should().Be(1);
            (await liveRoot.Parse("packages \" \"").InvokeAsync()).Should().Be(1);
            (await liveRoot.Parse("package readme \" \"").InvokeAsync()).Should().Be(1);

            // server status for an unstarted standalone dir must report not running immediately without spawning
            var probeDir = Path.Combine(Path.GetTempPath(), "csnav_status_nospawn_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(probeDir);
            var slnPath = Path.Combine(probeDir, "NoDaemon.sln");
            await File.WriteAllTextAsync(slnPath, string.Empty);
            try
            {
                outWriter.GetStringBuilder().Clear();
                errWriter.GetStringBuilder().Clear();
                var statusCode = await liveRoot.Parse($"server status -s \"{slnPath}\" --format json").InvokeAsync();
                statusCode.Should().Be(0);
                var statusJson = outWriter.ToString().Trim();
                statusJson.Should().Be("{\"status\":\"stopped\"}");
                errWriter.ToString().Should().NotContain("Starting background daemon");
            }
            finally
            {
                Directory.Delete(probeDir, recursive: true);
            }
        }
        finally
        {
            Console.SetOut(originalOut);
            Console.SetError(originalErr);
        }
    }
}
