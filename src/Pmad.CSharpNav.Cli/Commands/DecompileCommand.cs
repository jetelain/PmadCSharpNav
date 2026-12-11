using System.CommandLine;
using Pmad.CSharpNav.Cli.Client;
using Pmad.CSharpNav.Cli.Formatting;
using Pmad.CSharpNav.Contracts;

namespace Pmad.CSharpNav.Cli.Commands;

public static class DecompileCommand
{
    public static Command Create(GlobalOptions globals, NavDaemonClient client)
    {
        var assemblyOption = new Option<string?>("--assembly") { Description = "Name of external assembly (e.g. System.Text.Json; also probes NUGET_PACKAGES offline)" };
        var typeOption = new Option<string?>("--type") { Description = "Type name to decompile (e.g. System.Text.Json.JsonSerializer)" };
        var memberOption = new Option<string?>("--member") { Description = "Specific member name to decompile" };
        var symbolOption = new Option<string?>("--symbol") { Description = "Documentation comment ID or symbol name to decompile" };
        var fileOption = new Option<string?>("--file") { Description = "Path to source file containing symbol reference" };
        var lineOption = new Option<int?>("--line") { Description = "1-indexed line in source file" };
        var colOption = new Option<int?>("--column") { Description = "1-indexed column in source file" };
        var packageOption = new Option<string?>("--package") { Description = "NuGet package to decompile from, backed by NUGET_PACKAGES offline cache or NuGet feeds (e.g. Polly@8.4.2)" };
        var packageVersionOption = new Option<string?>("--package-version") { Description = "Explicit NuGet package version (alternative to inline @version)" };
        var nugetSourceOption = new Option<string?>("--nuget-source") { Description = "NuGet feed URL, directory, or configured source name" };

        var cmd = new Command("decompile", "Decompile metadata / external library symbol to readable C# source");
        cmd.Add(assemblyOption);
        cmd.Add(typeOption);
        cmd.Add(memberOption);
        cmd.Add(symbolOption);
        cmd.Add(fileOption);
        cmd.Add(lineOption);
        cmd.Add(colOption);
        cmd.Add(packageOption);
        cmd.Add(packageVersionOption);
        cmd.Add(nugetSourceOption);

        cmd.SetAction(async (parseResult, ct) =>
        {
            var assembly = parseResult.GetValue(assemblyOption);
            var type = parseResult.GetValue(typeOption);
            var member = parseResult.GetValue(memberOption);
            var symbol = parseResult.GetValue(symbolOption);
            var file = parseResult.GetValue(fileOption);
            var line = parseResult.GetValue(lineOption);
            var col = parseResult.GetValue(colOption);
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

            if (hasPackage && string.IsNullOrWhiteSpace(type) && string.IsNullOrWhiteSpace(symbol))
            {
                await OutputFormatter.WriteLocalErrorAsync("INVALID_REQUEST", "Either --type or --symbol must be specified when using --package.", format, errorTheme);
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

            if (!hasPackage &&
                string.IsNullOrWhiteSpace(type) &&
                string.IsNullOrWhiteSpace(symbol) &&
                string.IsNullOrWhiteSpace(file))
            {
                await OutputFormatter.WriteLocalErrorAsync("INVALID_REQUEST", "Target must be specified via --type, --symbol, or --file (with optional --assembly), or --package with --type/--symbol.", format, errorTheme);
                return 1;
            }

            try
            {
                var allowStandalone = hasPackage || string.IsNullOrWhiteSpace(file);
                var solutionPath = NavDaemonClient.ResolveSolutionPath(specifiedSolution, allowStandalone: allowStandalone);
                var effectiveWorkingDir = !NavDiscovery.IsStandalone(solutionPath)
                    ? Path.GetDirectoryName(solutionPath) ?? Directory.GetCurrentDirectory()
                    : Directory.GetCurrentDirectory();
                var req = new DecompileRequest(
                    Assembly: assembly,
                    Type: type,
                    Member: member,
                    Symbol: symbol,
                    File: !string.IsNullOrWhiteSpace(file) ? Path.GetFullPath(file) : null,
                    Line: line,
                    Column: col,
                    Framework: framework,
                    Package: package,
                    NuGetSource: nugetSource,
                    WorkingDirectory: effectiveWorkingDir,
                    PackageVersion: packageVersion);

                var response = await client.PostAsync<DecompileRequest, DecompileResponse>(
                    solutionPath, "/api/decompile", req, ct);

                var output = OutputFormatter.FormatDecompile(response, format, useColor: useColor);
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
