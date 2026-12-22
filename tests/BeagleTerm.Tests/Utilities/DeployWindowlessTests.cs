using Xunit;
using System.Text.RegularExpressions;

namespace BeagleTerm.Tests.InstallerScript;

/// <summary>
/// A deploy reaches the user's desktop only through one-shot Interactive scheduled tasks, and whatever such a task
/// runs is on the user's screen. A console program there opens a terminal window (Windows Terminal, where it is the
/// default) for as long as it runs: every deploy did, for the whole install. So a task runs the window itself (a
/// GUI program) or a console program under <c>conhost.exe --headless</c>, which has no window;
/// <c>-WindowStyle Hidden</c> still flashes one.
/// </summary>
public class DeployWindowlessTests
{
    private static string RepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "BeagleTerm.sln"))) dir = dir.Parent;
        return dir?.FullName ?? throw new InvalidOperationException("repository root not found");
    }

    private static IEnumerable<(string File, string Line)> Lines(string pattern) =>
        Directory.GetFiles(Path.Combine(RepoRoot(), "scripts"), "*.ps1", SearchOption.AllDirectories)
            .SelectMany(f => File.ReadAllLines(f)
                .Where(l => !l.TrimStart().StartsWith('#') && Regex.IsMatch(l, pattern))
                .Select(l => (Path.GetFileName(f), l.Trim())));

    [Fact]
    public void EveryInteractiveTaskRunsNoVisibleConsole()
    {
        // Start-InteractiveTask's own two actions pass on what its callers name, checked below.
        var actions = Lines(@"New-ScheduledTaskAction\b").Where(a => !a.Line.Contains("-Execute $Execute ")).ToList();
        var launches = Lines(@"Start-InteractiveTask\s+-").ToList();
        Assert.NotEmpty(actions);
        Assert.NotEmpty(launches);

        // $exe is BeagleTerm.exe, a GUI program (checked below).
        Assert.All(launches, l => Assert.Contains("-Execute $exe ", l.Line));
        Assert.All(actions, a =>
        {
            Assert.Contains("-Execute $conhost ", a.Line);
            Assert.Contains("-Argument \"--headless ", a.Line);
        });
        Assert.All(actions.Select(a => a.File).Distinct(), file => Assert.Contains(
            "$conhost = Join-Path $env:SystemRoot 'System32\\conhost.exe'",
            File.ReadAllText(Path.Combine(RepoRoot(), "scripts", file))));
    }

    [Fact]
    public void TheAppTheTasksStartIsAGuiProgram() =>
        Assert.Contains("<OutputType>WinExe</OutputType>",
            File.ReadAllText(Path.Combine(RepoRoot(), "src", "BeagleTerm", "BeagleTerm.csproj")));
}
