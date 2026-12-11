using System.CommandLine;
using AwesomeAssertions;
using Pmad.CSharpNav.Cli.Client;
using Pmad.CSharpNav.Cli.Commands;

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

        var errorJson = Pmad.CSharpNav.Contracts.NavJsonSerializer.Serialize(new Pmad.CSharpNav.Contracts.ErrorResponse("INVALID_REQUEST", "Bad arg", "INVALID_REQUEST"));
        var navAct = () => NavDaemonClient.ThrowResponseError(System.Net.HttpStatusCode.BadRequest, errorJson);
        navAct.Should().Throw<NavClientException>().Which.Code.Should().Be("INVALID_REQUEST");
    }
}
