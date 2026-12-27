using Xunit;

namespace BeagleTerm.Tests.Sessions;

/// <summary>
/// The daemon and the window's own process keep their GC compact (System.GC.ConserveMemory): measured on Windows, the
/// daemon's private bytes at idle dropped by about 30% with it. The setting is in the project file, where a cleanup could drop it unseen.
/// </summary>
public sealed class DaemonGcSettingsTests
{
    [Theory]
    [InlineData("BeagleTerm.SessionServer")]
    [InlineData("BeagleTerm")]
    public void TheRuntimeConfig_AsksTheGcToConserveMemory(string project)
    {
        var dir = AppContext.BaseDirectory;
        string? found = null;
        for (var d = new DirectoryInfo(dir); d is not null && found is null; d = d.Parent)
        {
            var csproj = Path.Combine(d.FullName, "src", project, project + ".csproj");
            if (File.Exists(csproj)) found = csproj;
        }
        Assert.NotNull(found);
        var text = File.ReadAllText(found!);
        Assert.Matches(@"<RuntimeHostConfigurationOption\s+Include=""System\.GC\.ConserveMemory""\s+Value=""[1-9]""\s*/>", text);
        Assert.DoesNotContain("<ServerGarbageCollection>true", text);
    }
}
