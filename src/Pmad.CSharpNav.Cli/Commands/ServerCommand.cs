using System.CommandLine;
using System.Globalization;
using Pmad.CSharpNav.Cli.Client;
using Pmad.CSharpNav.Cli.Formatting;
using Pmad.CSharpNav.Contracts;

namespace Pmad.CSharpNav.Cli.Commands;

public static class ServerCommand
{
    public static Command Create(GlobalOptions globals, NavDaemonClient client)
    {
        var serverCmd = new Command("server", "Manage the background csnav daemon");

        var statusCmd = new Command("status", "Check the status of the background daemon");
        statusCmd.SetAction(async (parseResult, ct) =>
        {
            var specifiedSolution = parseResult.GetValue(globals.SolutionOption);
            var format = parseResult.GetValue(globals.FormatOption) ?? GlobalOptions.GetDefaultFormat();
            var noColor = parseResult.GetValue(globals.NoColorOption);
            var theme = ConsoleColorizer.ShouldUseColor(noColor) ? ColorTheme.Default : ColorTheme.None;

            try
            {
                var solutionPath = NavDaemonClient.ResolveSolutionPath(specifiedSolution, allowStandalone: true);
                var displaySolution = NavDiscovery.IsStandalone(solutionPath) ? "standalone mode" : solutionPath;
                var running = await client.GetRunningDiscoveryAsync(solutionPath, ct);

                if (running == null)
                {
                    if (format.Equals("json", StringComparison.OrdinalIgnoreCase))
                    {
                        Console.WriteLine("{\"status\":\"stopped\"}");
                    }
                    else if (format.Equals("markdown", StringComparison.OrdinalIgnoreCase))
                    {
                        Console.WriteLine(string.Format(CultureInfo.InvariantCulture, "Server is not running for: `{0}`", displaySolution));
                    }
                    else
                    {
                        Console.WriteLine(string.Format(CultureInfo.InvariantCulture, "Server is not running for: {0}", displaySolution));
                    }
                    return 0;
                }

                var status = await client.GetAsync<WorkspaceStatusResponse>(solutionPath, "/api/status", ct);
                var statusSolution = NavDiscovery.IsStandalone(status.SolutionPath) ? "standalone mode" : status.SolutionPath;
                var totalRestorable = status.TotalProjectCount ?? Math.Max(status.ProjectCount, status.UnrestoredProjectCount ?? 0);
                var unrestoredSummary = (status.UnrestoredProjectCount ?? 0) > 0
                    ? string.Format(CultureInfo.InvariantCulture, "{0} of {1} project(s) missing `obj/project.assets.json`", status.UnrestoredProjectCount ?? 0, totalRestorable)
                    : "restore errors reported";

                if (format.Equals("json", StringComparison.OrdinalIgnoreCase))
                {
                    Console.WriteLine(NavJsonSerializer.Serialize(status));
                }
                else if (format.Equals("markdown", StringComparison.OrdinalIgnoreCase))
                {
                    Console.WriteLine(string.Format(CultureInfo.InvariantCulture, "### Server Status: Running (PID: {0}, Port: {1})", running.Pid, running.Port));
                    Console.WriteLine(string.Format(CultureInfo.InvariantCulture, "- **Solution:** `{0}`", statusSolution));
                    Console.WriteLine(string.Format(CultureInfo.InvariantCulture, "- **Projects:** {0}", status.ProjectCount));
                    Console.WriteLine(string.Format(CultureInfo.InvariantCulture, "- **Memory:** {0:F1} MB", status.MemoryUsageBytes / (1024.0 * 1024.0)));
                    Console.WriteLine(string.Format(CultureInfo.InvariantCulture, "- **State:** {0}", status.State));
                    if (status.IsRestored == false)
                    {
                        Console.WriteLine(string.Format(CultureInfo.InvariantCulture, "- **Restored:** No ({0})", unrestoredSummary));
                        if (status.UnrestoredProjects is { Count: > 0 })
                        {
                            Console.WriteLine(string.Format(CultureInfo.InvariantCulture, "- **Unrestored Projects:** {0}", string.Join(", ", status.UnrestoredProjects)));
                        }
                        if (!string.IsNullOrWhiteSpace(status.RestoreHint))
                        {
                            Console.WriteLine(string.Format(CultureInfo.InvariantCulture, "- **Hint:** {0}", status.RestoreHint));
                        }
                    }
                    else if (status.IsRestored == true)
                    {
                        Console.WriteLine("- **Restored:** Yes");
                    }
                }
                else
                {
                    Console.WriteLine(string.Format(CultureInfo.InvariantCulture, "Server Status: Running (PID: {0}, Port: {1})", running.Pid, running.Port));
                    Console.WriteLine(string.Format(CultureInfo.InvariantCulture, "Solution:    {0}", statusSolution));
                    Console.WriteLine(string.Format(CultureInfo.InvariantCulture, "Projects:    {0}", status.ProjectCount));
                    Console.WriteLine(string.Format(CultureInfo.InvariantCulture, "Memory:      {0:F1} MB", status.MemoryUsageBytes / (1024.0 * 1024.0)));
                    Console.WriteLine(string.Format(CultureInfo.InvariantCulture, "State:       {0}", status.State));
                    if (status.IsRestored == false)
                    {
                        var plainSummary = unrestoredSummary.Replace("`", "", StringComparison.Ordinal);
                        Console.WriteLine(string.Format(CultureInfo.InvariantCulture, "Restored:    No ({0})", plainSummary));
                        if (status.UnrestoredProjects is { Count: > 0 })
                        {
                            Console.WriteLine(string.Format(CultureInfo.InvariantCulture, "Unrestored:  {0}", string.Join(", ", status.UnrestoredProjects)));
                        }
                        if (!string.IsNullOrWhiteSpace(status.RestoreHint))
                        {
                            Console.WriteLine(string.Format(CultureInfo.InvariantCulture, "Hint:        {0}", status.RestoreHint));
                        }
                    }
                    else if (status.IsRestored == true)
                    {
                        Console.WriteLine("Restored:    Yes");
                    }
                }

                return 0;
            }
            catch (NavClientException ex)
            {
                await OutputFormatter.WriteNavClientErrorAsync(ex, format, theme);
                return 1;
            }
            catch (Exception ex)
            {
                await OutputFormatter.WriteExceptionErrorAsync(ex, format, theme);
                return 1;
            }
        });

        var startCmd = new Command("start", "Start the background daemon if not already running");
        startCmd.SetAction(async (parseResult, ct) =>
        {
            var specifiedSolution = parseResult.GetValue(globals.SolutionOption);
            var format = parseResult.GetValue(globals.FormatOption) ?? GlobalOptions.GetDefaultFormat();
            var noColor = parseResult.GetValue(globals.NoColorOption);
            var theme = ConsoleColorizer.ShouldUseColor(noColor) ? ColorTheme.Default : ColorTheme.None;
            try
            {
                var solutionPath = NavDaemonClient.ResolveSolutionPath(specifiedSolution);
                var info = await client.EnsureStartedAsync(solutionPath, Console.Error, ct);
                if (format.Equals("json", StringComparison.OrdinalIgnoreCase))
                {
                    var payload = new ServerStartResponse(
                        Version: info.Version,
                        Pid: info.Pid,
                        Port: info.Port,
                        Token: info.Token,
                        SolutionPath: info.SolutionPath,
                        StartedAt: info.StartedAt,
                        Url: $"http://127.0.0.1:{info.Port}");
                    Console.WriteLine(NavJsonSerializer.Serialize(payload));
                }
                else
                {
                    Console.WriteLine(string.Format(CultureInfo.InvariantCulture, "Server is running on port {0} (PID: {1})", info.Port, info.Pid));
                }
                return 0;
            }
            catch (Exception ex)
            {
                await OutputFormatter.WriteExceptionErrorAsync(ex, format, theme);
                return 1;
            }
        });

        var stopCmd = new Command("stop", "Stop the background daemon gracefully");
        stopCmd.SetAction(async (parseResult, ct) =>
        {
            var specifiedSolution = parseResult.GetValue(globals.SolutionOption);
            var format = parseResult.GetValue(globals.FormatOption) ?? GlobalOptions.GetDefaultFormat();
            var noColor = parseResult.GetValue(globals.NoColorOption);
            var theme = ConsoleColorizer.ShouldUseColor(noColor) ? ColorTheme.Default : ColorTheme.None;
            try
            {
                var solutionPath = NavDaemonClient.ResolveSolutionPath(specifiedSolution, allowStandalone: true);
                var stopped = await client.StopDaemonAsync(solutionPath, ct);
                if (format.Equals("json", StringComparison.OrdinalIgnoreCase))
                {
                    Console.WriteLine(stopped ? "{\"status\":\"stopped\"}" : "{\"status\":\"not_running\"}");
                }
                else if (stopped)
                {
                    Console.WriteLine("Server stopped.");
                }
                else
                {
                    Console.WriteLine("Server was not running.");
                }
                return 0;
            }
            catch (Exception ex)
            {
                await OutputFormatter.WriteExceptionErrorAsync(ex, format, theme);
                return 1;
            }
        });

        var reloadCmd = new Command("reload", "Trigger manual workspace reload for the active daemon");
        reloadCmd.SetAction(async (parseResult, ct) =>
        {
            var specifiedSolution = parseResult.GetValue(globals.SolutionOption);
            var format = parseResult.GetValue(globals.FormatOption) ?? GlobalOptions.GetDefaultFormat();
            var noColor = parseResult.GetValue(globals.NoColorOption);
            var theme = ConsoleColorizer.ShouldUseColor(noColor) ? ColorTheme.Default : ColorTheme.None;
            try
            {
                var solutionPath = NavDaemonClient.ResolveSolutionPath(specifiedSolution);
                await client.ReloadSolutionAsync(solutionPath, ct);
                if (format.Equals("json", StringComparison.OrdinalIgnoreCase))
                {
                    Console.WriteLine("{\"status\":\"reloaded\"}");
                }
                else
                {
                    Console.WriteLine("Solution workspace reloaded successfully.");
                }
                return 0;
            }
            catch (NavClientException ex)
            {
                await OutputFormatter.WriteNavClientErrorAsync(ex, format, theme);
                return 1;
            }
            catch (Exception ex)
            {
                await OutputFormatter.WriteExceptionErrorAsync(ex, format, theme);
                return 1;
            }
        });

        serverCmd.Add(statusCmd);
        serverCmd.Add(startCmd);
        serverCmd.Add(stopCmd);
        serverCmd.Add(reloadCmd);

        return serverCmd;
    }
}
