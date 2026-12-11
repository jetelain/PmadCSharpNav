using AwesomeAssertions;
using Pmad.CSharpNav.Contracts;
using Xunit;

namespace Pmad.CSharpNav.Domain.Tests;

[Collection("EnvironmentSensitive")]
public class ContractsSerializationTests
{
    [Fact]
    public void FindReferencesResponse_SerializesToCompactJson_WithoutNulls()
    {
        var response = new FindReferencesResponse(
            Target: new ReferenceTargetDto(
                Name: "PlaceOrder",
                Kind: "Method",
                ContainingType: "OrderService",
                DefinedIn: "src/OrderService.cs",
                Line: 42),
            TotalReferences: 1,
            Offset: 0,
            Limit: 50,
            Truncated: false,
            References: new[]
            {
                new ReferenceItemDto(
                    File: "src/Controller.cs",
                    Line: 28,
                    Column: 32,
                    Kind: "Invocation",
                    ContainingMember: "Controller.CreateOrder",
                    IsGenerated: false,
                    Snippet: "service.PlaceOrder(dto);")
            });

        var json = NavJsonSerializer.Serialize(response);

        // Verification of LLM token efficiency: camelCase, no null fields
        json.Should().NotContain("nextOffset");
        json.Should().NotContain("snapshotVersion");
        json.Should().Contain("\"name\":\"PlaceOrder\"");
        json.Should().Contain("\"kind\":\"Method\"");
        json.Should().Contain("\"totalReferences\":1");
        json.Should().Contain("\"truncated\":false");

        // Round-trip deserialization
        var roundTripped = NavJsonSerializer.Deserialize<FindReferencesResponse>(json);
        roundTripped.Should().NotBeNull();
        roundTripped!.Target.Name.Should().Be("PlaceOrder");
        roundTripped.References.Should().HaveCount(1);
        roundTripped.References[0].Kind.Should().Be("Invocation");
    }

    [Fact]
    public void SearchApiResponse_RoundTrips_Correctly()
    {
        var response = new SearchApiResponse(
            Query: "hash password",
            Scope: "all",
            TotalMatches: 1,
            Offset: 0,
            Limit: 50,
            Truncated: false,
            Results: new[]
            {
                new ApiSearchResultDto(
                    Name: "PasswordHasher.HashPassword",
                    Kind: "Method",
                    Signature: "public string HashPassword(TUser user, string password)",
                    ContainingType: "PasswordHasher<TUser>",
                    Assembly: "Microsoft.AspNetCore.Identity",
                    IsExternal: true,
                    Summary: "Returns a hashed representation of the supplied password.")
            });

        var json = NavJsonSerializer.Serialize(response);
        var deserialized = NavJsonSerializer.Deserialize<SearchApiResponse>(json);

        deserialized.Should().NotBeNull();
        deserialized!.Query.Should().Be("hash password");
        deserialized.Results[0].IsExternal.Should().BeTrue();
    }

    [Fact]
    public void ServerStartResponse_Serializes_Expected_Json_Fields()
    {
        var startedAt = new DateTimeOffset(2026, 10, 31, 10, 30, 0, TimeSpan.Zero);
        var payload = new ServerStartResponse(
            Version: 1,
            Pid: 12345,
            Port: 54321,
            Token: "a1b2c3d4",
            SolutionPath: "C:\\path\\to\\Solution.sln",
            StartedAt: startedAt,
            Url: "http://127.0.0.1:54321");

        var json = NavJsonSerializer.Serialize(payload);
        json.Should().Contain("\"version\":1");
        json.Should().Contain("\"pid\":12345");
        json.Should().Contain("\"port\":54321");
        json.Should().Contain("\"token\":\"a1b2c3d4\"");
        json.Should().Contain("\"solutionPath\":\"C:\\\\path\\\\to\\\\Solution.sln\"");
        json.Should().Contain("\"url\":\"http://127.0.0.1:54321\"");

        var deserialized = NavJsonSerializer.Deserialize<ServerStartResponse>(json);
        deserialized.Should().NotBeNull();
        deserialized!.Port.Should().Be(54321);
        deserialized.Token.Should().Be("a1b2c3d4");
        deserialized.Url.Should().Be("http://127.0.0.1:54321");
    }

    [Fact]
    public void ApiSearchResultDto_SourceLocation_And_SymbolId_Serialize_Correctly()
    {
        var dto = new ApiSearchResultDto(
            Name: "MyClass.DoSomething",
            Kind: "Method",
            Signature: "public void DoSomething()",
            ContainingType: "MyClass",
            Assembly: "MyAssembly",
            IsExternal: false,
            Summary: "Does something.",
            IsObsolete: true,
            ObsoleteMessage: "Use DoSomethingElse instead.",
            File: "src/MyClass.cs",
            Line: 42,
            EndLine: 50,
            SymbolId: "M:MyClass.DoSomething");

        dto.FullName.Should().Be("MyClass.DoSomething");

        var json = NavJsonSerializer.Serialize(dto);
        json.Should().Contain("\"file\":\"src/MyClass.cs\"");
        json.Should().Contain("\"line\":42");
        json.Should().Contain("\"endLine\":50");
        json.Should().Contain("\"symbolId\":\"M:MyClass.DoSomething\"");
        json.Should().Contain("\"isObsolete\":true");
        json.Should().Contain("\"obsoleteMessage\":\"Use DoSomethingElse instead.\"");
        json.Should().Contain("\"fullName\":\"MyClass.DoSomething\"");

        var deserialized = NavJsonSerializer.Deserialize<ApiSearchResultDto>(json);
        deserialized.Should().NotBeNull();
        deserialized!.File.Should().Be("src/MyClass.cs");
        deserialized.Line.Should().Be(42);
        deserialized.EndLine.Should().Be(50);
        deserialized.SymbolId.Should().Be("M:MyClass.DoSomething");
        deserialized.IsObsolete.Should().BeTrue();
        deserialized.ObsoleteMessage.Should().Be("Use DoSomethingElse instead.");
    }

    [Fact]
    public void DefinitionItemDto_EndLine_Serializes_Correctly()
    {
        var dto = new DefinitionItemDto(
            File: "src/Program.cs",
            Line: 10,
            Column: 5,
            Kind: "Method",
            ContainingMember: "Main",
            EndLine: 25);

        var json = NavJsonSerializer.Serialize(dto);
        json.Should().Contain("\"endLine\":25");

        var deserialized = NavJsonSerializer.Deserialize<DefinitionItemDto>(json);
        deserialized.Should().NotBeNull();
        deserialized!.Line.Should().Be(10);
        deserialized.EndLine.Should().Be(25);
    }

    [Fact]
    public void SearchApiRequest_Patterns_Serializes_Correctly()
    {
        var req = new SearchApiRequest(
            Pattern: "Foo",
            Patterns: new[] { "Bar", "Baz" });

        var json = NavJsonSerializer.Serialize(req);
        json.Should().Contain("\"patterns\":[\"Bar\",\"Baz\"]");

        var deserialized = NavJsonSerializer.Deserialize<SearchApiRequest>(json);
        deserialized.Should().NotBeNull();
        deserialized!.Patterns.Should().BeEquivalentTo(new[] { "Bar", "Baz" });
    }

    [Fact]
    public void PackageContracts_RoundTrip_Correctly()
    {
        var searchReq = new PackageSearchRequest(
            Query: "polly",
            Prerelease: true,
            ExactMatch: true,
            SortBy: "downloads",
            Limit: 10,
            Offset: 5,
            NuGetSource: "https://api.nuget.org/v3/index.json",
            WorkingDirectory: "C:\\work");

        var searchReqJson = NavJsonSerializer.Serialize(searchReq);
        var searchReqRt = NavJsonSerializer.Deserialize<PackageSearchRequest>(searchReqJson);
        searchReqRt.Should().BeEquivalentTo(searchReq);

        var searchRes = new PackageSearchResponse(
            Query: "polly",
            TotalMatches: 1,
            Offset: 0,
            Limit: 20,
            Truncated: false,
            Results:
            [
                new PackageSearchItemDto(
                    Id: "Polly",
                    Version: "8.4.2",
                    Description: "Resilience library",
                    Authors: "App vNext",
                    TotalDownloads: 412_000_000,
                    ProjectUrl: "https://github.com/App-vNext/Polly",
                    Tags: ["resilience", "retry"],
                    Verified: true)
            ]);

        var searchResJson = NavJsonSerializer.Serialize(searchRes);
        searchResJson.Should().NotContain("nextOffset");
        var searchResRt = NavJsonSerializer.Deserialize<PackageSearchResponse>(searchResJson);
        searchResRt.Should().BeEquivalentTo(searchRes);

        var readmeReq = new PackageReadmeRequest("Polly", "8.4.2", "nuget.org", "C:\\work");
        var readmeReqRt = NavJsonSerializer.Deserialize<PackageReadmeRequest>(NavJsonSerializer.Serialize(readmeReq));
        readmeReqRt.Should().Be(readmeReq);

        var readmeRes = new PackageReadmeResponse("Polly", "8.4.2", true, "# Polly", null, "https://github.com/App-vNext/Polly");
        var readmeResRt = NavJsonSerializer.Deserialize<PackageReadmeResponse>(NavJsonSerializer.Serialize(readmeRes));
        readmeResRt.Should().Be(readmeRes);

        var cleanRes = new PackageCleanResponse("C:\\cache\\packages", 3, 10240, 1);
        var cleanResRt = NavJsonSerializer.Deserialize<PackageCleanResponse>(NavJsonSerializer.Serialize(cleanRes));
        cleanResRt.Should().Be(cleanRes);

        var decompileRes = new DecompileResponse("Polly", "Polly.ResiliencePipeline", null, "CSharp10", "class ResiliencePipeline {}", false, null, null, "Polly", "8.4.2", "net8.0", "workspace");
        var decompileJson = NavJsonSerializer.Serialize(decompileRes);
        decompileJson.Should().Contain("\"packageId\":\"Polly\"");
        decompileJson.Should().Contain("\"packageVersion\":\"8.4.2\"");
        decompileJson.Should().Contain("\"targetFramework\":\"net8.0\"");
        decompileJson.Should().Contain("\"packageVersionSource\":\"workspace\"");
        NavJsonSerializer.Deserialize<DecompileResponse>(decompileJson).Should().Be(decompileRes);
    }

    [Fact]
    public void UnrestoredWorkspaceContracts_RoundTrip_Correctly()
    {
        var err = new ErrorResponse(
            Error: "DECOMPILATION_FAILED",
            Message: "Workspace is not restored.",
            Code: "DECOMPILATION_FAILED",
            Hint: "Run dotnet restore or pass --package",
            WorkspaceRestored: false,
            NuGetPackagesPath: "/cache/nuget");

        var errJson = NavJsonSerializer.Serialize(err);
        errJson.Should().Contain("\"workspaceRestored\":false");
        errJson.Should().Contain("\"nuGetPackagesPath\":\"/cache/nuget\"");
        errJson.Should().Contain("\"hint\":\"Run dotnet restore or pass --package\"");
        NavJsonSerializer.Deserialize<ErrorResponse>(errJson).Should().Be(err);

        var status = new WorkspaceStatusResponse(
            SolutionName: "App",
            SolutionPath: "/repo/App.sln",
            ProjectCount: 2,
            MemoryUsageBytes: 1024,
            CacheStatus: "Ready",
            SnapshotVersion: 1,
            StartedAt: new DateTimeOffset(2026, 12, 10, 12, 0, 0, TimeSpan.Zero),
            State: "ready",
            IsRestored: false,
            UnrestoredProjectCount: 1,
            UnrestoredProjects: ["App.Core"],
            RestoreHint: "Run dotnet restore");

        var statusJson = NavJsonSerializer.Serialize(status);
        statusJson.Should().Contain("\"isRestored\":false");
        statusJson.Should().Contain("\"unrestoredProjectCount\":1");
        statusJson.Should().Contain("\"unrestoredProjects\":[\"App.Core\"]");
        var statusRt = NavJsonSerializer.Deserialize<WorkspaceStatusResponse>(statusJson);
        statusRt.Should().BeEquivalentTo(status);
    }

    [Fact]
    public void NavDiscovery_Standalone_And_PackagesDirOverride_BehaveAsExpected()
    {
        NavDiscovery.IsStandalone(NavConstants.StandaloneSolutionSentinel).Should().BeTrue();
        NavDiscovery.IsStandalone("C:\\repo\\App.sln").Should().BeFalse();

        var hash1 = NavDiscovery.ComputeSolutionHash(NavConstants.StandaloneSolutionSentinel);
        var hash2 = NavDiscovery.ComputeSolutionHash("__standalone__");
        hash1.Should().Be(hash2);
        hash1.Should().HaveLength(16);

        var originalEnv = Environment.GetEnvironmentVariable("CSNAV_PACKAGES_DIR");
        var customDir = Path.Combine(Path.GetTempPath(), "csnav_pkg_dir_test_" + Guid.NewGuid().ToString("N"));
        try
        {
            Environment.SetEnvironmentVariable("CSNAV_PACKAGES_DIR", customDir);
            var resolvedDir = NavDiscovery.GetPackagesDirectory();
            resolvedDir.Should().Be(Path.GetFullPath(customDir));
            Directory.Exists(resolvedDir).Should().BeTrue();
        }
        finally
        {
            Environment.SetEnvironmentVariable("CSNAV_PACKAGES_DIR", originalEnv);
            if (Directory.Exists(customDir))
            {
                Directory.Delete(customDir, recursive: true);
            }
        }
    }

    [Fact]
    public async Task NavDiscovery_DeleteDiscoveryFile_RespectsExpectedPid_AndStatusIncludesTotalProjectCount()
    {
        var fakeSln = Path.Combine(Path.GetTempPath(), "csnav_pid_test_" + Guid.NewGuid().ToString("N") + ".sln");
        try
        {
            await NavDiscovery.WriteDiscoveryFileAsync(fakeSln, port: 51234, token: "tok1");
            var discoveryPath = NavDiscovery.GetDiscoveryFilePath(fakeSln);
            File.Exists(discoveryPath).Should().BeTrue();

            // Mismatched PID must NOT delete another daemon's discovery file
            NavDiscovery.DeleteDiscoveryFile(fakeSln, expectedPid: Environment.ProcessId + 12345);
            File.Exists(discoveryPath).Should().BeTrue();

            // Matching PID deletes it
            NavDiscovery.DeleteDiscoveryFile(fakeSln, expectedPid: Environment.ProcessId);
            File.Exists(discoveryPath).Should().BeFalse();
        }
        finally
        {
            NavDiscovery.DeleteDiscoveryFile(fakeSln);
        }

        var status = new WorkspaceStatusResponse(
            SolutionName: "App",
            SolutionPath: "/repo/App.sln",
            ProjectCount: 2,
            MemoryUsageBytes: 1024,
            CacheStatus: "Ready",
            SnapshotVersion: 1,
            StartedAt: new DateTimeOffset(2026, 12, 10, 12, 0, 0, TimeSpan.Zero),
            State: "ready",
            IsRestored: false,
            UnrestoredProjectCount: 1,
            UnrestoredProjects: ["App"],
            RestoreHint: "Run dotnet restore",
            TotalProjectCount: 1);

        var json = NavJsonSerializer.Serialize(status);
        json.Should().Contain("\"totalProjectCount\":1");
        NavJsonSerializer.Deserialize<WorkspaceStatusResponse>(json).Should().BeEquivalentTo(status);
    }

    [Fact]
    public async Task NavDiscovery_WriteDiscoveryFileAsync_WritesAtomically_WithoutLeavingTempFiles()
    {
        var fakeSln = Path.Combine(Path.GetTempPath(), "csnav_atomic_test_" + Guid.NewGuid().ToString("N") + ".sln");
        try
        {
            await NavDiscovery.WriteDiscoveryFileAsync(fakeSln, port: 51235, token: "atomic-token");
            var discoveryPath = NavDiscovery.GetDiscoveryFilePath(fakeSln);
            File.Exists(discoveryPath).Should().BeTrue();

            var readBack = await NavDiscovery.ReadDiscoveryFileAsync(fakeSln);
            readBack.Should().NotBeNull();
            readBack!.Port.Should().Be(51235);
            readBack.Token.Should().Be("atomic-token");

            var hash = NavDiscovery.ComputeSolutionHash(fakeSln);
            var serversDir = NavDiscovery.GetServersDirectory();
            Directory.EnumerateFiles(serversDir, $"{hash}.json.*.tmp").Should().BeEmpty();
        }
        finally
        {
            NavDiscovery.DeleteDiscoveryFile(fakeSln);
        }
    }
}
