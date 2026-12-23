using System.Text.RegularExpressions;
using Xunit;

namespace BeagleTerm.Tests.Hygiene;

/// <summary>
/// Every default PowerShell session state in <c>src</c> comes from <c>DefaultSessionState</c>, which loads the SDK's
/// built-in cmdlets and providers once and alone. A call that asks the SDK itself, or lets it make a default state behind
/// the caller's back (a runspace, pool or <c>PowerShell</c> given none), can get a session with no file system.
/// </summary>
public class DefaultSessionStateInvariantTests
{
    private const string Owner = "DefaultSessionState.cs";

    private static readonly Regex Bypass = new(
        @"\bInitialSessionState\s*\.\s*CreateDefault2?\b" +
        @"|\bRunspaceFactory\s*\.\s*CreateRunspacePool\s*\(\s*(?:\)|\d)" +
        @"|\bRunspaceFactory\s*\.\s*(?:CreateRunspace|CreateOutOfProcessRunspace)\s*\(\s*\)" +
        @"|\bRunspaceFactory\s*\.\s*CreateRunspace\s*\(\s*[\w.]*[hH]ost\s*\)" +
        @"|\bPowerShell\s*\.\s*Create\s*\(\s*RunspaceMode\s*\.\s*NewRunspace",
        RegexOptions.CultureInvariant);

    /// <summary><c>PowerShell.Create()</c> makes its own default runspace when it runs with none assigned.</summary>
    private static readonly Regex BareCreate = new(@"(?:\b(?<name>\w+)\s*=\s*)?(?:[\w.]+\.)?\bPowerShell\s*\.\s*Create\s*\(\s*\)", RegexOptions.CultureInvariant);

    [Fact]
    public void OnlyTheOwner_AsksTheSdkForADefaultState()
    {
        var src = Path.Combine(RepoRoot(), "src");
        var found = Directory.EnumerateFiles(src, "*.cs", SearchOption.AllDirectories)
            .Where(f => !f.Split(Path.DirectorySeparatorChar).Any(p => p is "bin" or "obj") && Path.GetFileName(f) != Owner)
            .SelectMany(f => Bypasses(File.ReadAllText(f)).Select(line => $"{Path.GetRelativePath(src, f)}:{line}")).ToList();
        Assert.True(found.Count == 0, "build the session state with DefaultSessionState.Create() and give it to the runspace: " + string.Join(", ", found));
    }

    [Theory]
    [InlineData("var iss = InitialSessionState.CreateDefault();", true)]
    [InlineData("var iss = InitialSessionState\n  .CreateDefault2();", true)]
    [InlineData("using var r = RunspaceFactory.CreateRunspace();", true)]
    [InlineData("using var r = RunspaceFactory.CreateRunspace(_beagleHost);", true)]
    [InlineData("using var p = RunspaceFactory.CreateRunspacePool(1, 4);", true)]
    [InlineData("using var ps = PowerShell.Create(RunspaceMode.NewRunspace);", true)]
    [InlineData("using var ps = PowerShell.Create(); ps.AddScript(\"1\"); ps.Invoke();", true)]
    [InlineData("return PowerShell.Create();", true)]
    [InlineData("using var ps = System.Management.Automation.PowerShell.Create();\n ps.Runspace = _runspace;", false)]
    [InlineData("using var ps = PowerShell.Create(iss);", true)]
    [InlineData("using var r = RunspaceFactory.CreateRunspace(iss);", false)]
    [InlineData("using var r = RunspaceFactory.CreateRunspace(_beagleHost, iss);", false)]
    [InlineData("using var r = RunspaceFactory.CreateRunspace(InitialSessionState.Create());", false)]
    [InlineData("// InitialSessionState.CreateDefault() is slow", false)]
    public void TheScan_SeesABypassAndNothingElse(string code, bool bypass) =>
        Assert.Equal(bypass, Bypasses(code).Count > 0);

    private static List<int> Bypasses(string source)
    {
        var code = SourceStrippers.CSharp(source).Skeleton;
        var at = Bypass.Matches(code).Select(m => m.Index).ToList();
        // PowerShell.Create(state) opens a runspace of its own on that state; nothing here needs it, so it is refused as well.
        at.AddRange(Regex.Matches(code, @"\bPowerShell\s*\.\s*Create\s*\(\s*(?!\)|RunspaceMode)\w").Select(m => m.Index));
        foreach (Match m in BareCreate.Matches(code))
        {
            var after = code.Substring(m.Index, Math.Min(400, code.Length - m.Index));
            var given = m.Groups["name"] is { Success: true, Value: var name } && Regex.IsMatch(after, $@"\b{name}\s*\.\s*Runspace(?:Pool)?\s*=[^=]");
            if (!given) at.Add(m.Index);
        }
        return [.. at.Select(i => code.AsSpan(0, i).Count('\n') + 1).Distinct().Order()];
    }

    private static string RepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "BeagleTerm.sln"))) dir = dir.Parent;
        return dir?.FullName ?? throw new InvalidOperationException("the repository root was not found");
    }
}
