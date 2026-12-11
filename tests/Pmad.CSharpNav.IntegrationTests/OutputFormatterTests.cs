using System.CommandLine;
using AwesomeAssertions;
using Pmad.CSharpNav.Cli.Client;
using Pmad.CSharpNav.Cli.Commands;
using Pmad.CSharpNav.Cli.Formatting;
using Pmad.CSharpNav.Contracts;

namespace Pmad.CSharpNav.IntegrationTests;

[Collection("EnvironmentSensitive")]
public sealed class OutputFormatterTests
{
    [Fact]
    public void GlobalOptions_FormatOption_DefaultsToMarkdown()
    {
        var globals = new GlobalOptions();
        var root = new RootCommand();
        globals.AddTo(root);

        var parseResult = root.Parse("");
        var format = parseResult.GetValue(globals.FormatOption);

        format.Should().Be("markdown");
    }

    [Fact]
    public void FormatReferences_DefaultsToMarkdown()
    {
        var response = new FindReferencesResponse(
            Target: new ReferenceTargetDto(
                Name: "MyMethod",
                Kind: "Method",
                ContainingType: "MyApp.MyClass",
                DefinedIn: "C:\\MyApp\\MyClass.cs",
                Line: 10),
            TotalReferences: 1,
            Offset: 0,
            Limit: 50,
            Truncated: false,
            References:
            [
                new ReferenceItemDto(
                    File: "C:\\MyApp\\Consumer.cs",
                    Line: 20,
                    Column: 12,
                    Kind: "Invocation",
                    ContainingMember: "Run",
                    IsGenerated: false,
                    Snippet: "myClass.MyMethod();")
            ]);

        // Default when format is null/omitted
        var defaultOutput = OutputFormatter.FormatReferences(response);
        defaultOutput.Should().StartWith("### References for `MyMethod` (Method)");
        defaultOutput.Should().Contain("| Location | Kind | Containing Member | Snippet |");
        defaultOutput.Should().Contain("| :--- | :--- | :--- | :--- | :--- |");
        defaultOutput.Should().Contain("| `C:\\MyApp\\Consumer.cs:20:12` | Invocation | Run | `myClass.MyMethod();` |");

        // Explicit markdown
        var markdownOutput = OutputFormatter.FormatReferences(response, "markdown");
        markdownOutput.Should().Be(defaultOutput);

        // JSON format
        var jsonOutput = OutputFormatter.FormatReferences(response, "json");
        jsonOutput.Should().StartWith("{").And.Contain("\"totalReferences\":1");

        // Text format
        var textOutput = OutputFormatter.FormatReferences(response, "text");
        textOutput.Should().StartWith("Target: MyMethod (Method)");
        textOutput.Should().NotContain("| Location |");
    }

    [Fact]
    public void FormatApiSearch_DefaultsToMarkdown()
    {
        var response = new SearchApiResponse(
            Query: "*Repository",
            Scope: "all",
            TotalMatches: 1,
            Offset: 0,
            Limit: 50,
            Truncated: false,
            Results:
            [
                new ApiSearchResultDto(
                    Name: "IOrderRepository",
                    Kind: "Interface",
                    Signature: "interface IOrderRepository",
                    Assembly: "MyApp.Core",
                    Summary: "Order repository contract.")
            ]);

        // Default when format is null/omitted
        var defaultOutput = OutputFormatter.FormatApiSearch(response);
        defaultOutput.Should().StartWith("### API Search Results for `*Repository` (Total: 1)");
        defaultOutput.Should().Contain("| Symbol | Kind | Signature | Assembly | Summary |");
        defaultOutput.Should().Contain("| `IOrderRepository` | Interface | `interface IOrderRepository` | MyApp.Core | Order repository contract. |");

        // Explicit markdown
        var markdownOutput = OutputFormatter.FormatApiSearch(response, "markdown");
        markdownOutput.Should().Be(defaultOutput);

        // JSON format
        var jsonOutput = OutputFormatter.FormatApiSearch(response, "json");
        jsonOutput.Should().StartWith("{").And.Contain("\"totalMatches\":1");

        // Text format
        var textOutput = OutputFormatter.FormatApiSearch(response, "text");
        textOutput.Should().StartWith("Search: '*Repository'");
        textOutput.Should().NotContain("| Symbol |");
    }

    [Fact]
    public void FormatExplore_DefaultsToMarkdown()
    {
        var response = new ExploreTypeResponse(
            Type: new TypeSummaryDto(
                Name: "OrderService",
                FullName: "MyApp.OrderService",
                Kind: "Class",
                Accessibility: "Public",
                Modifiers: ["public"],
                BaseType: "System.Object",
                Interfaces: ["MyApp.IOrderService"],
                Summary: "Handles orders."),
            Constructors:
            [
                new MemberSummaryDto(
                    Name: "OrderService",
                    Kind: "Constructor",
                    Signature: "OrderService()")
            ],
            Methods:
            [
                new MemberSummaryDto(
                    Name: "ProcessOrder",
                    Kind: "Method",
                    Signature: "void ProcessOrder(int id)",
                    Summary: "Processes an order.")
            ],
            Properties: [],
            Fields: [],
            Events: []);

        // Default when format is null/omitted
        var defaultOutput = OutputFormatter.FormatExplore(response);
        defaultOutput.Should().StartWith("## `MyApp.OrderService` (Class)");
        defaultOutput.Should().Contain("- **Base Type:** `System.Object`");
        defaultOutput.Should().Contain("- **Interfaces:** `MyApp.IOrderService`");
        defaultOutput.Should().Contain("### Methods");
        defaultOutput.Should().Contain("| `ProcessOrder` | `void ProcessOrder(int id)` | Processes an order. |");

        // Explicit markdown
        var markdownOutput = OutputFormatter.FormatExplore(response, "markdown");
        markdownOutput.Should().Be(defaultOutput);

        // JSON format
        var jsonOutput = OutputFormatter.FormatExplore(response, "json");
        jsonOutput.Should().StartWith("{").And.Contain("\"fullName\":\"MyApp.OrderService\"");

        // Text format
        var textOutput = OutputFormatter.FormatExplore(response, "text");
        textOutput.Should().StartWith("Type: MyApp.OrderService (Class)");
        textOutput.Should().NotContain("## `MyApp.OrderService`");
    }

    [Fact]
    public void FormatDecompile_DefaultsToMarkdown()
    {
        var response = new DecompileResponse(
            Assembly: "System.Private.CoreLib",
            Type: "System.Uri",
            Member: "IsLoopback",
            LanguageVersion: "CSharp12",
            Source: "public bool IsLoopback => true;",
            IsReferenceAssemblyOnly: false);

        // Default when format is null/omitted
        var defaultOutput = OutputFormatter.FormatDecompile(response);
        defaultOutput.Should().Contain("// Decompiled from: System.Private.CoreLib");
        defaultOutput.Should().Contain("```csharp");
        defaultOutput.Should().Contain("public bool IsLoopback => true;");
        defaultOutput.Should().Contain("```");

        // Explicit markdown
        var markdownOutput = OutputFormatter.FormatDecompile(response, "markdown");
        markdownOutput.Should().Be(defaultOutput);

        // JSON format
        var jsonOutput = OutputFormatter.FormatDecompile(response, "json");
        jsonOutput.Should().StartWith("{").And.Contain("\"assembly\":\"System.Private.CoreLib\"");

        // Text format
        var textOutput = OutputFormatter.FormatDecompile(response, "text");
        textOutput.Should().NotContain("```csharp");
        textOutput.Should().Contain("public bool IsLoopback => true;");
    }

    [Fact]
    public void PathHelper_MakeRelative_Behaviors()
    {
        var baseDir = Path.GetTempPath().TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var subFile = Path.Combine(baseDir, "subdir", "file.cs");
        var expectedRel = Path.Combine("subdir", "file.cs");

        PathHelper.MakeRelative(subFile, baseDir).Should().Be(expectedRel);
        PathHelper.MakeRelative("already/relative.cs", baseDir).Should().Be("already/relative.cs");
        PathHelper.MakeRelative(null, baseDir).Should().BeNull();
        PathHelper.MakeRelative("", baseDir).Should().Be("");
        PathHelper.MakeRelative("   ", baseDir).Should().Be("   ");
    }

    [Fact]
    public void FormatReferences_WithBaseDirectory_RelativizesPaths()
    {
        var baseDir = Path.GetTempPath().TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var defFile = Path.Combine(baseDir, "MyApp", "MyClass.cs");
        var refFile = Path.Combine(baseDir, "MyApp", "Consumer.cs");
        var relDef = Path.Combine("MyApp", "MyClass.cs");
        var relRef = Path.Combine("MyApp", "Consumer.cs");

        var response = new FindReferencesResponse(
            Target: new ReferenceTargetDto(
                Name: "MyMethod",
                Kind: "Method",
                ContainingType: "MyApp.MyClass",
                DefinedIn: defFile,
                Line: 10),
            TotalReferences: 1,
            Offset: 0,
            Limit: 50,
            Truncated: false,
            References:
            [
                new ReferenceItemDto(
                    File: refFile,
                    Line: 20,
                    Column: 12,
                    Kind: "Invocation",
                    ContainingMember: "Run",
                    IsGenerated: false,
                    Snippet: "myClass.MyMethod();")
            ]);

        // Markdown format
        var mdOutput = OutputFormatter.FormatReferences(response, "markdown", baseDirectory: baseDir);
        mdOutput.Should().Contain($"- **Defined In:** `{relDef}:10`");
        mdOutput.Should().Contain($"| `{relRef}:20:12` | Invocation | Run |");

        // Text format
        var textOutput = OutputFormatter.FormatReferences(response, "text", baseDirectory: baseDir);
        textOutput.Should().Contain($"Defined In: {relDef}:10");
        textOutput.Should().Contain($"{relRef}:20:12 [Invocation]");

        // JSON format
        var jsonOutput = OutputFormatter.FormatReferences(response, "json", baseDirectory: baseDir);
        var escapedRef = relRef.Replace("\\", "\\\\", StringComparison.Ordinal);
        var escapedDef = relDef.Replace("\\", "\\\\", StringComparison.Ordinal);
        jsonOutput.Should().Contain($"\"file\":\"{escapedRef}\"");
        jsonOutput.Should().Contain($"\"definedIn\":\"{escapedDef}\"");
    }

    [Fact]
    public void GlobalOptions_FormatOption_ReadsEnvironmentVariables()
    {
        var originalCsnavFormat = Environment.GetEnvironmentVariable("CSNAV_FORMAT");
        var originalDefaultFormat = Environment.GetEnvironmentVariable("CSNAV_DEFAULT_FORMAT");

        try
        {
            // Test CSNAV_FORMAT
            Environment.SetEnvironmentVariable("CSNAV_DEFAULT_FORMAT", null);
            Environment.SetEnvironmentVariable("CSNAV_FORMAT", "json");

            var globals = new GlobalOptions();
            var root = new RootCommand();
            globals.AddTo(root);

            var parseResult = root.Parse("");
            parseResult.GetValue(globals.FormatOption).Should().Be("json");

            // Explicit CLI argument overrides environment variable
            var overrideResult = root.Parse("--format text");
            overrideResult.GetValue(globals.FormatOption).Should().Be("text");

            // Test CSNAV_DEFAULT_FORMAT fallback
            Environment.SetEnvironmentVariable("CSNAV_FORMAT", null);
            Environment.SetEnvironmentVariable("CSNAV_DEFAULT_FORMAT", "text");

            var globals2 = new GlobalOptions();
            var root2 = new RootCommand();
            globals2.AddTo(root2);

            var parseResult2 = root2.Parse("");
            parseResult2.GetValue(globals2.FormatOption).Should().Be("text");

            // Test invalid environment variable value falls back to markdown
            Environment.SetEnvironmentVariable("CSNAV_FORMAT", "invalid_format");
            GlobalOptions.GetDefaultFormat().Should().Be("markdown");
        }
        finally
        {
            Environment.SetEnvironmentVariable("CSNAV_FORMAT", originalCsnavFormat);
            Environment.SetEnvironmentVariable("CSNAV_DEFAULT_FORMAT", originalDefaultFormat);
        }
    }

    [Fact]
    public void OutputFormatter_ColorsInTextAndMarkdown()
    {
        var response = new FindReferencesResponse(
            Target: new ReferenceTargetDto("MyMethod", "Method"),
            TotalReferences: 1,
            Offset: 0,
            Limit: 50,
            Truncated: false,
            References:
            [
                new ReferenceItemDto(
                    File: "Consumer.cs",
                    Line: 20,
                    Column: 12,
                    Kind: "Invocation",
                    ContainingMember: "Run",
                    Snippet: "myClass.MyMethod();")
            ]);

        // Text format with color
        var textColored = OutputFormatter.FormatReferences(response, "text", useColor: true);
        textColored.Should().Contain("\x1b[");

        // Text format without color
        var textUncolored = OutputFormatter.FormatReferences(response, "text", useColor: false);
        textUncolored.Should().NotContain("\x1b[");

        // Markdown format with color
        var mdColored = OutputFormatter.FormatReferences(response, "markdown", useColor: true);
        mdColored.Should().Contain("\x1b[");

        // Markdown format without color
        var mdUncolored = OutputFormatter.FormatReferences(response, "markdown", useColor: false);
        mdUncolored.Should().NotContain("\x1b[");
    }

    [Fact]
    public void ConsoleColorizer_RespectsNoColorOptionAndEnvVar()
    {
        var originalNoColor = Environment.GetEnvironmentVariable("NO_COLOR");
        try
        {
            // When noColorOption is true, ShouldUseColor should be false
            ConsoleColorizer.ShouldUseColor(noColorOption: true).Should().BeFalse();

            // When NO_COLOR environment variable is set, ShouldUseColor should be false
            Environment.SetEnvironmentVariable("NO_COLOR", "1");
            ConsoleColorizer.ShouldUseColor(noColorOption: false).Should().BeFalse();

            Environment.SetEnvironmentVariable("NO_COLOR", "");
            // In unit tests, if console is redirected, ShouldUseColor is false; otherwise true
            // The important thing is it didn't throw and respected noColorOption
            ConsoleColorizer.ShouldUseColor(noColorOption: true).Should().BeFalse();
        }
        finally
        {
            Environment.SetEnvironmentVariable("NO_COLOR", originalNoColor);
        }
    }

    [Fact]
    public void FormatDefinition_DefaultsToMarkdown_AndSupportsJsonAndText()
    {
        var response = new FindDefinitionResponse(
            Target: new DefinitionTargetDto(
                Name: "GetOrder",
                Kind: "Method",
                ContainingType: "MyApp.IOrderRepository",
                DefinedIn: "C:\\MyApp\\IOrderRepository.cs",
                Line: 60),
            TotalDefinitions: 1,
            Offset: 0,
            Limit: 50,
            Truncated: false,
            Definitions:
            [
                new DefinitionItemDto(
                    File: "C:\\MyApp\\IOrderRepository.cs",
                    Line: 60,
                    Column: 16,
                    Kind: "Method",
                    ContainingMember: "GetOrder",
                    ContainingType: "MyApp.IOrderRepository",
                    Snippet: "Order? GetOrder(int id);")
            ]);

        // Markdown default
        var mdOutput = OutputFormatter.FormatDefinition(response);
        mdOutput.Should().StartWith("### Definition for `GetOrder` (Method)");
        mdOutput.Should().Contain("| Location | Kind | Containing Type | Snippet |");
        mdOutput.Should().Contain("| :--- | :--- | :--- | :--- | :--- |");
        mdOutput.Should().Contain("`C:\\MyApp\\IOrderRepository.cs:60:16`");

        // JSON
        var jsonOutput = OutputFormatter.FormatDefinition(response, "json");
        jsonOutput.Should().StartWith("{").And.Contain("\"totalDefinitions\":1");

        // Text
        var textOutput = OutputFormatter.FormatDefinition(response, "text");
        textOutput.Should().StartWith("Target: GetOrder (Method)");
        textOutput.Should().Contain("Definitions (1 of 1):");
        textOutput.Should().Contain("in MyApp.IOrderRepository");
        textOutput.Should().NotContain("| Location |");
    }

    [Fact]
    public void FormatImplementations_DefaultsToMarkdown_AndSupportsJsonAndText()
    {
        var response = new FindImplementationsResponse(
            Target: new ImplementationTargetDto(
                Name: "IOrderRepository",
                Kind: "Interface",
                ContainingType: null,
                DefinedIn: "C:\\MyApp\\IOrderRepository.cs",
                Line: 10),
            TotalImplementations: 1,
            Offset: 0,
            Limit: 50,
            Truncated: false,
            Implementations:
            [
                new ImplementationItemDto(
                    File: "C:\\MyApp\\SqlOrderRepository.cs",
                    Line: 25,
                    Column: 14,
                    Kind: "Implementation",
                    ContainingType: "MyApp.SqlOrderRepository",
                    ContainingMember: null,
                    Snippet: "public class SqlOrderRepository : IOrderRepository")
            ]);

        // Markdown default
        var mdOutput = OutputFormatter.FormatImplementations(response);
        mdOutput.Should().StartWith("### Implementations for `IOrderRepository` (Interface)");
        mdOutput.Should().Contain("| Location | Kind | Containing Type | Snippet |");
        mdOutput.Should().Contain("| :--- | :--- | :--- | :--- | :--- |");
        mdOutput.Should().Contain("`C:\\MyApp\\SqlOrderRepository.cs:25:14`");

        // JSON
        var jsonOutput = OutputFormatter.FormatImplementations(response, "json");
        jsonOutput.Should().StartWith("{").And.Contain("\"totalImplementations\":1");

        // Text
        var textOutput = OutputFormatter.FormatImplementations(response, "text");
        textOutput.Should().StartWith("Target: IOrderRepository (Interface)");
        textOutput.Should().Contain("Implementations (1 of 1):");
        textOutput.Should().NotContain("| Location |");
    }

    [Fact]
    public void FormatPackageSearch_FormatPackageReadme_And_FormatPackageClean_WorkAcrossFormats()
    {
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
                    Description: "Resilience library.",
                    Authors: "App vNext",
                    TotalDownloads: 412_000_000,
                    ProjectUrl: "https://github.com/App-vNext/Polly",
                    Tags: ["resilience"],
                    Verified: true)
            ]);

        var mdSearch = OutputFormatter.FormatPackageSearch(searchRes, "markdown");
        mdSearch.Should().Contain("| Package ID | Latest Version | Downloads | Description |");
        mdSearch.Should().Contain("| **Polly** | 8.4.2 | 412M | Resilience library. |");

        var textSearch = OutputFormatter.FormatPackageSearch(searchRes, "text");
        textSearch.Should().Be("Polly 8.4.2 (412M downloads) - Resilience library.");

        var jsonSearch = OutputFormatter.FormatPackageSearch(searchRes, "json");
        jsonSearch.Should().Contain("\"id\":\"Polly\"");

        var readmeFound = new PackageReadmeResponse("Polly", "8.4.2", true, "# Polly Title\n\nBody text.");
        OutputFormatter.FormatPackageReadme(readmeFound, "markdown").Should().Be("# Polly Title\n\nBody text.");
        OutputFormatter.FormatPackageReadme(readmeFound, "text").Should().Be("# Polly Title\n\nBody text.");
        OutputFormatter.FormatPackageReadme(readmeFound, "json").Should().Contain("\"found\":true");

        var readmeMissing = new PackageReadmeResponse("LegacyPkg", "1.0.0", false, null, "Legacy description", "https://example.org");
        var mdMissing = OutputFormatter.FormatPackageReadme(readmeMissing, "markdown");
        mdMissing.Should().Contain("No embedded README found for `LegacyPkg@1.0.0`.");
        mdMissing.Should().Contain("**Summary:** Legacy description");
        mdMissing.Should().Contain("**Project URL:** https://example.org");

        var cleanRes = new PackageCleanResponse("C:\\cache\\packages", 2, 2048, 1);
        OutputFormatter.FormatPackageClean(cleanRes, "markdown").Should().Contain("Cleaned **2** package version(s), reclaimed **2 KB**").And.Contain("1 locked file(s) skipped");
        OutputFormatter.FormatPackageClean(cleanRes, "text").Should().Contain("Cleaned 2 package version(s), reclaimed 2 KB").And.Contain("1 locked file(s) skipped");
        OutputFormatter.FormatPackageClean(cleanRes, "json").Should().Contain("\"removedPackages\":2");
    }

    [Fact]
    public void FormatDecompile_FormatExplore_And_FormatApiSearch_RenderPackageMetadata()
    {
        var decompileRes = new DecompileResponse(
            Assembly: "Polly.Core",
            Type: "Polly.ResiliencePipeline",
            Member: "Execute",
            LanguageVersion: "CSharp10",
            Source: "public void Execute() {}",
            PackageId: "Polly",
            PackageVersion: "8.4.2",
            TargetFramework: "net8.0");
        OutputFormatter.FormatDecompile(decompileRes, "markdown").Should().Contain("// Package: Polly@8.4.2 (net8.0)");
        OutputFormatter.FormatDecompile(decompileRes, "text").Should().Contain("// Package: Polly@8.4.2 (net8.0)");

        var exploreRes = new ExploreTypeResponse(
            Type: new TypeSummaryDto("IMediator", "MediatR.IMediator", "Interface", "Public", []),
            PackageId: "MediatR",
            PackageVersion: "12.4.1",
            TargetFramework: "net8.0");
        OutputFormatter.FormatExplore(exploreRes, "markdown").Should().Contain("- **Package:** `MediatR@12.4.1` (net8.0)");
        OutputFormatter.FormatExplore(exploreRes, "text").Should().Contain("Package: MediatR@12.4.1 (net8.0)");

        var searchRes = new SearchApiResponse(
            Query: "*",
            Scope: "package:Bogus@35.0.0",
            TotalMatches: 0,
            Offset: 0,
            Limit: 50,
            Truncated: false,
            Results: [],
            PackageId: "Bogus",
            PackageVersion: "35.0.0",
            TargetFramework: "net8.0",
            PackageVersionSource: "cache-latest",
            Hint: "Workspace is not restored.");
        OutputFormatter.FormatApiSearch(searchRes, "markdown").Should()
            .Contain("— Bogus@35.0.0 (net8.0)")
            .And.Contain("NUGET_PACKAGES")
            .And.Contain("> **Note:** Workspace is not restored.");
        OutputFormatter.FormatApiSearch(searchRes, "text").Should()
            .Contain("— Bogus@35.0.0 (net8.0)")
            .And.Contain("NUGET_PACKAGES")
            .And.Contain("Note: Workspace is not restored.");
    }

    [Fact]
    public void FormatPackageSearch_And_PackageMetadata_HandleNullDescriptions_Truncation_NullTfm_And_Colors()
    {
        var pkgSearch = new PackageSearchResponse(
            Query: "polly",
            TotalMatches: 20,
            Offset: 0,
            Limit: 20,
            Truncated: true,
            NextOffset: 20,
            Results:
            [
                new PackageSearchItemDto("NullDesc", "1.0.0", null!, null, null, null, [], false),
                new PackageSearchItemDto("EmptyDesc", "2.0.0", "   ", null, 1500, null, [], false)
            ]);

        var textPkg = OutputFormatter.FormatPackageSearch(pkgSearch, "text");
        textPkg.Should().Contain("NullDesc 1.0.0").And.NotContain("NullDesc 1.0.0 -");
        textPkg.Should().Contain("EmptyDesc 2.0.0 (1.5K downloads)").And.NotContain("downloads) -");
        textPkg.Should().Contain("--offset 20");

        var mdPkg = OutputFormatter.FormatPackageSearch(pkgSearch, "markdown");
        mdPkg.Should().Contain("| **NullDesc** | 1.0.0 | - |  |");
        mdPkg.Should().Contain("`--offset 20`");

        // Null TargetFramework omits empty ()
        var decompileNullTfm = new DecompileResponse("Polly", "Polly.Policy", null, "CSharp10", "class Policy {}", false, null, null, "Polly", "8.4.2", null);
        OutputFormatter.FormatDecompile(decompileNullTfm, "markdown").Should().Contain("// Package: Polly@8.4.2").And.NotContain("()");
        OutputFormatter.FormatDecompile(decompileNullTfm, "text").Should().Contain("// Package: Polly@8.4.2").And.NotContain("()");

        var exploreNullTfm = new ExploreTypeResponse(
            new TypeSummaryDto("Policy", "Polly.Policy", "Class", "Public", []),
            PackageId: "Polly",
            PackageVersion: "8.4.2",
            TargetFramework: null);
        OutputFormatter.FormatExplore(exploreNullTfm, "markdown").Should().Contain("`Polly@8.4.2`").And.NotContain("()");
        OutputFormatter.FormatExplore(exploreNullTfm, "text").Should().Contain("Package: Polly@8.4.2").And.NotContain("()");

        // Color span in FormatApiSearch keeps `--package ...` intact
        var coloredSearch = OutputFormatter.FormatApiSearch(new SearchApiResponse(
            Query: "*",
            Scope: "package:Bogus@35.0.0",
            TotalMatches: 0,
            Offset: 0,
            Limit: 50,
            Truncated: false,
            Results: [],
            PackageId: "Bogus",
            PackageVersion: "35.0.0",
            TargetFramework: null,
            PackageVersionSource: "cache-latest"), "markdown", useColor: true);
        coloredSearch.Should().Contain("`--package Bogus@<version>`");
        coloredSearch.Should().NotContain("()");
    }

    [Fact]
    public async Task WriteErrors_EmitStructuredJsonInJsonMode_AndFormattedErrorsInTextMode()
    {
        var originalOut = Console.Out;
        var originalErr = Console.Error;
        try
        {
            using var outWriter = new StringWriter();
            using var errWriter = new StringWriter();
            Console.SetOut(outWriter);
            Console.SetError(errWriter);

            var clientEx = new NavClientException(
                "TYPE_NOT_FOUND",
                "Missing type.",
                hint: "Run dotnet restore",
                workspaceRestored: false,
                nuGetPackagesPath: "/cache/nuget");

            await OutputFormatter.WriteNavClientErrorAsync(clientEx, "json", ColorTheme.None);
            var jsonLine = outWriter.ToString().Trim();
            var parsed = NavJsonSerializer.Deserialize<ErrorResponse>(jsonLine);
            parsed.Should().NotBeNull();
            parsed!.Code.Should().Be("TYPE_NOT_FOUND");
            parsed.Hint.Should().Be("Run dotnet restore");
            parsed.WorkspaceRestored.Should().BeFalse();
            parsed.NuGetPackagesPath.Should().Be("/cache/nuget");

            await OutputFormatter.WriteExceptionErrorAsync(new FileNotFoundException("No solution"), "json", ColorTheme.None);
            var allJsonLines = outWriter.ToString().Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries);
            NavJsonSerializer.Deserialize<ErrorResponse>(allJsonLines[^1])!.Code.Should().Be("SOLUTION_NOT_FOUND");

            await OutputFormatter.WriteNavClientErrorAsync(clientEx, "text", ColorTheme.None);
            await OutputFormatter.WriteLocalErrorAsync("CUSTOM_ERR", "Something failed", "markdown", ColorTheme.None);
            var errText = errWriter.ToString();
            errText.Should().Contain("Error [TYPE_NOT_FOUND]: Missing type.");
            errText.Should().Contain("Hint: Run dotnet restore");
            errText.Should().Contain("Error [CUSTOM_ERR]: Something failed");
        }
        finally
        {
            Console.SetOut(originalOut);
            Console.SetError(originalErr);
        }
    }

    [Fact]
    public void FormatExploreAndDecompile_TextMode_IncludesInterfacesMemberAndRefAssemblyWarning()
    {
        var explore = new ExploreTypeResponse(
            new TypeSummaryDto(
                Name: "MyService",
                FullName: "MyApp.MyService",
                Kind: "Class",
                Accessibility: "Public",
                Modifiers: ["sealed"],
                BaseType: "System.Object",
                Interfaces: ["MyApp.IService", "System.IDisposable"]));

        var exploreText = OutputFormatter.FormatExplore(explore, "text");
        exploreText.Should().Contain("Interfaces: MyApp.IService, System.IDisposable");

        var decompile = new DecompileResponse(
            Assembly: "System.Runtime",
            Type: "System.Uri",
            Member: "IsLoopback",
            LanguageVersion: "CSharp10",
            Source: "public bool IsLoopback { get; }",
            IsReferenceAssemblyOnly: true);

        var decompileText = OutputFormatter.FormatDecompile(decompile, "text");
        decompileText.Should().Contain("(System.Uri.IsLoopback)");
        decompileText.Should().Contain("// Warning: Reference assembly only (no method bodies)");
    }
}
