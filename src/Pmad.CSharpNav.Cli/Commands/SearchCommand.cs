using System.CommandLine;
using Pmad.CSharpNav.Cli.Client;
using Pmad.CSharpNav.Cli.Formatting;
using Pmad.CSharpNav.Contracts;

namespace Pmad.CSharpNav.Cli.Commands;

public static class SearchCommand
{
    public static Command Create(GlobalOptions globals, NavDaemonClient client)
    {
        var patternArg = new Argument<string?>("pattern") { Description = "Symbol name or search pattern (wildcards * supported, e.g. *Repository)", Arity = ArgumentArity.ZeroOrOne };
        var docOption = new Option<string?>("--doc") { Description = "Full-text search across XML documentation comments (summary, param, returns)" };
        var scopeOption = new Option<string>("--scope") { Description = "Search scope: all (default), solution, source, dependencies, or assembly/project name", DefaultValueFactory = _ => "all" };
        var projectOption = new Option<string?>("--project") { Description = "Filter search results to a specific project name" };
        var kindOption = new Option<string>("--kind") { Description = "Filter by symbol kind (case-insensitive, comma-separated): type, member, class, interface, struct, record, enum, delegate, method, constructor, property, field, event, or all", DefaultValueFactory = _ => "all" };
        var accessOption = new Option<string>("--access") { Description = "Filter by accessibility: public (default), internal, or all", DefaultValueFactory = _ => "public" };
        var limitOption = new Option<int>("--limit") { Description = "Maximum number of results to return", DefaultValueFactory = _ => 50 };
        var offsetOption = new Option<int>("--offset") { Description = "Offset for pagination", DefaultValueFactory = _ => 0 };
        var assemblyOption = new Option<string?>("--assembly") { Description = "Filter search results to a specific assembly name (also probes NUGET_PACKAGES offline)" };
        var packageOption = new Option<string?>("--package") { Description = "NuGet package to search APIs within, backed by NUGET_PACKAGES offline cache or NuGet feeds (e.g. Polly@8.4.2)" };
        var packageVersionOption = new Option<string?>("--package-version") { Description = "Explicit NuGet package version (alternative to inline @version)" };
        var nugetSourceOption = new Option<string?>("--nuget-source") { Description = "NuGet feed URL, directory, or configured source name" };

        var cmd = new Command("search", "Search public API signatures and symbols");
        cmd.Aliases.Add("api");
        cmd.Aliases.Add("find");

        cmd.Add(patternArg);
        cmd.Add(docOption);
        cmd.Add(scopeOption);
        cmd.Add(projectOption);
        cmd.Add(kindOption);
        cmd.Add(accessOption);
        cmd.Add(limitOption);
        cmd.Add(offsetOption);
        cmd.Add(assemblyOption);
        cmd.Add(packageOption);
        cmd.Add(packageVersionOption);
        cmd.Add(nugetSourceOption);

        cmd.SetAction(async (parseResult, ct) =>
        {
            var pattern = parseResult.GetValue(patternArg);
            var doc = parseResult.GetValue(docOption);
            var scope = parseResult.GetValue(scopeOption) ?? "all";
            var project = parseResult.GetValue(projectOption);
            var kind = parseResult.GetValue(kindOption) ?? "all";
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

            if (hasPackage && !string.IsNullOrWhiteSpace(project))
            {
                await OutputFormatter.WriteLocalErrorAsync("INVALID_REQUEST", "--package cannot be combined with --project.", format, errorTheme);
                return 1;
            }

            if (hasPackage &&
                (string.Equals(scope, "source", StringComparison.OrdinalIgnoreCase) ||
                 string.Equals(scope, "solution", StringComparison.OrdinalIgnoreCase)))
            {
                await OutputFormatter.WriteLocalErrorAsync("INVALID_REQUEST", $"--package cannot be combined with --scope {scope}.", format, errorTheme);
                return 1;
            }

            if (hasPackage && string.IsNullOrWhiteSpace(pattern) && string.IsNullOrWhiteSpace(doc))
            {
                pattern = "*";
            }

            if (string.IsNullOrWhiteSpace(pattern) && string.IsNullOrWhiteSpace(doc))
            {
                await OutputFormatter.WriteLocalErrorAsync("INVALID_REQUEST", "Either search pattern or --doc must be specified.", format, errorTheme);
                return 1;
            }

            try
            {
                var fallbackAsm = !string.IsNullOrWhiteSpace(assembly)
                    ? assembly
                    : (!string.Equals(scope, "all", StringComparison.OrdinalIgnoreCase) &&
                       !string.Equals(scope, "dependencies", StringComparison.OrdinalIgnoreCase)
                        ? scope
                        : null);
                var allowStandalone = hasPackage ||
                    (!string.IsNullOrWhiteSpace(fallbackAsm) &&
                     string.IsNullOrWhiteSpace(project) &&
                     !string.Equals(scope, "source", StringComparison.OrdinalIgnoreCase) &&
                     !string.Equals(scope, "solution", StringComparison.OrdinalIgnoreCase));
                var solutionPath = NavDaemonClient.ResolveSolutionPath(specifiedSolution, allowStandalone: allowStandalone);
                var effectiveWorkingDir = !NavDiscovery.IsStandalone(solutionPath)
                    ? Path.GetDirectoryName(solutionPath) ?? Directory.GetCurrentDirectory()
                    : Directory.GetCurrentDirectory();
                var req = new SearchApiRequest(
                    Pattern: pattern,
                    Doc: doc,
                    Scope: scope,
                    Kind: kind.Equals("all", StringComparison.OrdinalIgnoreCase) ? null : kind,
                    Access: access,
                    Framework: framework,
                    Limit: limit,
                    Offset: offset,
                    Project: project,
                    Assembly: assembly,
                    Package: package,
                    NuGetSource: nugetSource,
                    WorkingDirectory: effectiveWorkingDir,
                    PackageVersion: packageVersion);

                var response = await client.PostAsync<SearchApiRequest, SearchApiResponse>(
                    solutionPath, "/api/api-search", req, ct);

                var output = OutputFormatter.FormatApiSearch(response, format, useColor: useColor);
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

[Obsolete("Use SearchCommand instead")]
public static class ApiCommand
{
    public static Command Create(GlobalOptions globals, NavDaemonClient client) => SearchCommand.Create(globals, client);
}
