namespace Pmad.CSharpNav.Infrastructure.Tests;

/// <summary>
/// Guards the Directory.Build.props rule that projects hosting Roslyn MSBuild (MSBuildLocator)
/// must not copy MSBuild runtime assemblies, while NuGet.Frameworks must still ship.
/// </summary>
public sealed class BuildOutputGuardTests
{
    [Fact]
    public void OutputDirectory_DoesNotContainMSBuildRuntimeAssemblies()
    {
        var dir = AppContext.BaseDirectory;
        foreach (var name in new[] { "Microsoft.Build.dll", "Microsoft.Build.Framework.dll", "Microsoft.Build.Utilities.Core.dll", "Microsoft.Build.Tasks.Core.dll" })
        {
            Assert.False(File.Exists(Path.Combine(dir, name)), $"{name} must not be copied to the output directory.");
        }
    }

    [Fact]
    public void OutputDirectory_ContainsNuGetFrameworks()
    {
        Assert.True(File.Exists(Path.Combine(AppContext.BaseDirectory, "NuGet.Frameworks.dll")));
    }
}
