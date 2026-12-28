using System.Text.RegularExpressions;
using Xunit;

namespace BeagleTerm.Tests.Hygiene;

/// <summary>
/// Every PowerShell runspace of ours is opened by <c>PolicyRunspace</c>, which makes it follow the computer's script policy.
/// The one other is a session on another computer, whose own PowerShell applies its own policy.
/// (<c>PowerShell.Create()</c> without a runspace, which would open one, is <see cref="DefaultSessionStateInvariantTests"/>.)
/// </summary>
public class PolicyRunspaceInvariantTests
{
    private const string Owner = "PolicyRunspace.cs";

    // The file that opens a runspace on another computer, and the only form it may have there.
    private const string Remote = "PsRemoteConnector.cs";
    private static readonly Regex RemoteCreate = new(@"\bRunspaceFactory\s*\.\s*CreateRunspace\s*\(\s*info\b", RegexOptions.CultureInvariant);

    private static readonly Regex Opens = new(
        @"\bRunspaceFactory\b" +
        @"|\bPowerShell\s*\.\s*Create\s*\(\s*[^)\s]" +
        @"|\bRunspacePool\s*\.\s*Open|\bPowerShellProcessInstance\b" +
        // What is put into a session state runs in full language, whatever the session's own mode.
        @"|\bSessionState(?:Function|Script)Entry\b|\.\s*StartupScripts\b|\.\s*ImportPSModule" +
        // Nobody else sets a session's mode.
        @"|\bLanguageMode\s*=[^=>]",
        RegexOptions.CultureInvariant);

    [Fact]
    public void OnlyTheOwner_OpensARunspace()
    {
        var src = Path.Combine(RepoRoot(), "src");
        var found = Directory.EnumerateFiles(src, "*.cs", SearchOption.AllDirectories)
            .Where(f => !f.Split(Path.DirectorySeparatorChar).Any(p => p is "bin" or "obj") && Path.GetFileName(f) != Owner)
            .SelectMany(f => Found(File.ReadAllText(f), Path.GetFileName(f) == Remote).Select(line => $"{Path.GetRelativePath(src, f)}:{line}"))
            .ToList();
        Assert.True(found.Count == 0, "open the runspace with PolicyRunspace.Open: " + string.Join(", ", found));
    }

    [Theory]
    [InlineData("using var r = RunspaceFactory.CreateRunspace(iss);", true)]
    [InlineData("using var r = System.Management.Automation.Runspaces.RunspaceFactory\n .CreateRunspace(host, iss);", true)]
    [InlineData("using var p = RunspaceFactory.CreateRunspacePool(iss);", true)]
    [InlineData("using var ps = PowerShell.Create(iss);", true)]
    [InlineData("runspace.SessionStateProxy.LanguageMode = PSLanguageMode.FullLanguage;", true)]
    [InlineData("iss.LanguageMode = mode;", true)]
    [InlineData("iss.Commands.Add(new SessionStateFunctionEntry(name, body));", true)]
    [InlineData("iss.StartupScripts.Add(path);", true)]
    [InlineData("iss.ImportPSModule(path);", true)]
    [InlineData("if (state.LanguageMode == PSLanguageMode.FullLanguage) return;", false)]
    [InlineData("using var ps = PowerShell.Create(); ps.Runspace = runspace;", false)]
    [InlineData("using var r = PolicyRunspace.Open(iss);", false)]
    [InlineData("// RunspaceFactory.CreateRunspace(iss)", false)]
    public void TheScan_SeesARunspaceOpenedElsewhere_AndNothingElse(string code, bool opens) =>
        Assert.Equal(opens, Found(code, remote: false).Count > 0);

    [Fact]
    public void InTheRemoteFile_OnlyTheRemoteFormIsLeftOut()
    {
        Assert.Empty(Found("var r = RunspaceFactory.CreateRunspace(info, host);", remote: true));
        Assert.Single(Found("var r = RunspaceFactory.CreateRunspace(iss);", remote: true));
    }

    private static List<int> Found(string source, bool remote)
    {
        var code = SourceStrippers.CSharp(source).Skeleton;
        return [.. Opens.Matches(code).Where(m => !remote || !RemoteCreate.IsMatch(code[m.Index..].Split(';')[0]))
            .Select(m => code.AsSpan(0, m.Index).Count('\n') + 1).Distinct().Order()];
    }

    private static string RepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "BeagleTerm.sln"))) dir = dir.Parent;
        return dir?.FullName ?? throw new InvalidOperationException("the repository root was not found");
    }
}
