using System.CommandLine;
using Pmad.CSharpNav.Cli.Client;
using Pmad.CSharpNav.Cli.Formatting;
using Pmad.CSharpNav.Contracts;

namespace Pmad.CSharpNav.Cli.Commands;

public static class InspectCommand
{
    public static Command Create(GlobalOptions globals, NavDaemonClient client)
    {
        var typeOption = new Option<string?>("--type") { Description = "Fully qualified type name (e.g. MyNamespace.MyClass)" };
        var fileOption = new Option<string?>("--file") { Description = "Path to C# source file containing type definition" };
        var lineOption = new Option<int?>("--line") { Description = "1-indexed line number in source file" };
        var colOption = new Option<int?>("--column") { Description = "1-indexed column number in source file" };
        var noInheritedOption = new Option<bool>("--no-inherited") { Description = "Exclude inherited members (show only declared members)", DefaultValueFactory = _ => false };
        var accessOption = new Option<string>("--access") { Description = "Filter by minimum accessibility: public (default), internal, private, or all", DefaultValueFactory = _ => "public" };
        var limitOption = new Option<int>("--limit") { Description = "Maximum number of members to return", DefaultValueFactory = _ => NavConstants.DefaultLimit };
        var offsetOption = new Option<int>("--offset") { Description = "Offset for pagination", DefaultValueFactory = _ => 0 };
        var assemblyOption = new Option<string?>("--assembly") { Description = "Filter to a specific assembly name (also probes NUGET_PACKAGES offline)" };
        var packageOption = new Option<string?>("--package") { Description = "NuGet package to inspect, backed by NUGET_PACKAGES offline cache or NuGet feeds (e.g. MediatR@12.4.1)" };
        var packageVersionOption = new Option<string?>("--package-version") { Description = "Explicit NuGet package version (alternative to inline @version)" };
        var nugetSourceOption = new Option<string?>("--nuget-source") { Description = "NuGet feed URL, directory, or configured source name" };

        var cmd = new Command("inspect", "Inspect type members, constructors, properties, methods, and hierarchy");
        cmd.Aliases.Add("explore");
        cmd.Aliases.Add("type");

        cmd.Add(typeOption);
        cmd.Add(fileOption);
        cmd.Add(lineOption);
        cmd.Add(colOption);
        cmd.Add(noInheritedOption);
        cmd.Add(accessOption);
        cmd.Add(limitOption);
        cmd.Add(offsetOption);
        cmd.Add(assemblyOption);
        cmd.Add(packageOption);
        cmd.Add(packageVersionOption);
        cmd.Add(nugetSourceOption);

        cmd.SetAction(async (parseResult, ct) =>
        {
            var typeName = parseResult.GetValue(typeOption);
            var file = parseResult.GetValue(fileOption);
            var line = parseResult.GetValue(lineOption);
            var col = parseResult.GetValue(colOption);
            var noInherited = parseResult.GetValue(noInheritedOption);
            var access = parseResult.GetValue(accessOption) ?? "public";
            var limit = parseResult.GetValue(limitOption);
            var offset = parseResult.GetValue(offsetOption);
            var assembly = parseResult.GetValue(assemblyOption);
            var package = parseResult.GetValue(packageOption);
            var packageVersion = parseResult.GetValue(packageVersionOption);
            var nugetSource = parseResult.GetValue(nugetSourceOption);

            var specifiedSolution = parseResult.GetValue(globals.SolutionOption);
            var framework = parseResult.GetValue(globals.FrameworkOption);
            var format = parseResult.GetValue(globals.FormatOption) ?? GlobalOptions.GetDefaultFormat();
            var noColor = parseResult.GetValue(globals.NoColorOption);
            var useColor = ConsoleColorizer.ShouldUseColor(noColor);
            var errorTheme = ConsoleColorizer.ShouldUseErrorColor(noColor) ? ColorTheme.Default : ColorTheme.None;

            var hasPackage = !string.IsNullOrWhiteSpace(package);
            if (!hasPackage && (!string.IsNullOrWhiteSpace(packageVersion) || !string.IsNullOrWhiteSpace(nugetSource)))
            {
                await OutputFormatter.WriteLocalErrorAsync("INVALID_REQUEST", "--package-version and --nuget-source require --package.", format, errorTheme);
                return 1;
            }

            if (hasPackage && string.IsNullOrWhiteSpace(typeName))
            {
                await OutputFormatter.WriteLocalErrorAsync("INVALID_REQUEST", "--type must be specified when using --package.", format, errorTheme);
                return 1;
            }

            if (hasPackage && !string.IsNullOrWhiteSpace(file))
            {
                await OutputFormatter.WriteLocalErrorAsync("INVALID_REQUEST", "--package cannot be combined with --file.", format, errorTheme);
                return 1;
            }

            if (hasPackage && (line.HasValue || col.HasValue))
            {
                await OutputFormatter.WriteLocalErrorAsync("INVALID_REQUEST", "--package cannot be combined with --line or --column.", format, errorTheme);
                return 1;
            }

            if (!string.IsNullOrWhiteSpace(file) && !string.IsNullOrWhiteSpace(typeName))
            {
                await OutputFormatter.WriteLocalErrorAsync("INVALID_REQUEST", "--file cannot be combined with --type.", format, errorTheme);
                return 1;
            }

            if (!hasPackage && string.IsNullOrWhiteSpace(typeName) && string.IsNullOrWhiteSpace(file))
            {
                await OutputFormatter.WriteLocalErrorAsync("INVALID_REQUEST", "Either --type or --file must be specified.", format, errorTheme);
                return 1;
            }

            try
            {
                var allowStandalone = hasPackage || (!string.IsNullOrWhiteSpace(typeName) && string.IsNullOrWhiteSpace(file));
                var solutionPath = NavDaemonClient.ResolveSolutionPath(specifiedSolution, allowStandalone: allowStandalone);
                var effectiveWorkingDir = !NavDiscovery.IsStandalone(solutionPath)
                    ? Path.GetDirectoryName(solutionPath) ?? Directory.GetCurrentDirectory()
                    : Directory.GetCurrentDirectory();
                var req = new ExploreTypeRequest(
                    Type: typeName,
                    File: !string.IsNullOrWhiteSpace(file) ? Path.GetFullPath(file) : null,
                    Line: line,
                    Column: col,
                    NoInherited: noInherited,
                    Access: access,
                    Framework: framework,
                    Limit: limit,
                    Offset: offset,
                    Package: package,
                    NuGetSource: nugetSource,
                    WorkingDirectory: effectiveWorkingDir,
                    Assembly: assembly,
                    PackageVersion: packageVersion);

                var response = await client.PostAsync<ExploreTypeRequest, ExploreTypeResponse>(
                    solutionPath, "/api/explore", req, ct);

                var output = OutputFormatter.FormatExplore(response, format, useColor: useColor);
                Console.WriteLine(output);
                return 0;
            }
            catch (NavClientException ex)
            {
                await OutputFormatter.WriteNavClientErrorAsync(ex, format, errorTheme);
                return 1;
            }
            catch (Exception ex)
            {
                await OutputFormatter.WriteExceptionErrorAsync(ex, format, errorTheme);
                return 1;
            }
        });

        return cmd;
    }
}

[Obsolete("Use InspectCommand instead")]
public static class ExploreCommand
{
    public static Command Create(GlobalOptions globals, NavDaemonClient client) => InspectCommand.Create(globals, client);
}
