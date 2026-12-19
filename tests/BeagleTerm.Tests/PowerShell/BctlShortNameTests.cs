using BeagleTerm.PowerShell;
using BeagleTerm.Tests.Helpers;
using BeagleTerm.Utilities;
using Xunit;

namespace BeagleTerm.Tests.PowerShell;

/// <summary>
/// <c>bc</c> for bctl in an interactive session, only where the host has no bc (<see cref="BctlShortName"/>).
/// </summary>
[Collection("PsRunspaceSerial")]
public class BctlShortNameTests : IClassFixture<SharedPowerShellHostFixture>
{
    private readonly PowerShellHost _host;

    public BctlShortNameTests(SharedPowerShellHostFixture fixture) => _host = fixture.Host;

    [Fact]
    public void AHostWithItsOwnBc_KeepsTheCalculator() =>
        Assert.Null(BctlShortName.TargetFor(name => name == "bc" ? "/usr/bin/bc" : null, nameTaken: false, toolDirectory: null));

    [Fact]
    public void ABcTheUserDefined_IsLeftAlone() =>
        Assert.Null(BctlShortName.TargetFor(_ => null, nameTaken: true, toolDirectory: null));

    [Fact]
    public void WithoutABc_ItRunsTheBctlBesideTheDaemon_ElseBctlByName()
    {
        var dir = Directory.CreateTempSubdirectory("bt-bc-").FullName;
        try
        {
            Assert.Equal(CliTool.Name, BctlShortName.TargetFor(_ => null, nameTaken: false, toolDirectory: dir));
            var bctl = Path.Combine(dir, CliTool.FileName);
            File.WriteAllText(bctl, "");
            Assert.Equal(bctl, BctlShortName.TargetFor(_ => null, nameTaken: false, toolDirectory: dir));
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void FindOnPath_HonoursPathExtOnWindowsOnly()
    {
        var dir = Directory.CreateTempSubdirectory("bt-bc-path-").FullName;
        try
        {
            // Named as PATHEXT spells it: Windows matches either case, a Linux test host only this one.
            File.WriteAllText(Path.Combine(dir, "bc.EXE"), "");
            Assert.NotNull(BctlShortName.FindOnPath("bc", dir, ".COM;.EXE", isWindows: true));
            Assert.Null(BctlShortName.FindOnPath("bc", dir, null, isWindows: false));
            File.WriteAllText(Path.Combine(dir, "bc"), "");
            Assert.NotNull(BctlShortName.FindOnPath("bc", dir, null, isWindows: false));
            Assert.Null(BctlShortName.FindOnPath("bc", "", null, isWindows: false));
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    /// <summary>
    /// The alias is private to the global scope: a command line typed at the prompt runs there and sees it, a
    /// script block or script (a child scope) does not. Proven with a stand-in target so no bctl is needed.
    /// </summary>
    [Fact]
    public async Task ThePromptSeesIt_AScriptDoesNot()
    {
        var runspace = _host.GetRunspace();
        Assert.False(BctlShortName.DefinedIn(runspace));
        BctlShortName.Define(runspace, "Write-Output");
        try
        {
            Assert.True(BctlShortName.DefinedIn(runspace));
            var output = new List<string>();
            var errors = new List<string>();
            await _host.ExecuteAsync("bc 'at-the-prompt'", o => output.Add(o.Content), o => output.Add(o.DisplayName), errors.Add)
                .WaitAsync(TestTimeouts.Hang);
            Assert.Empty(errors);
            Assert.Contains(output, o => o.Contains("at-the-prompt"));

            output.Clear();
            await _host.ExecuteAsync("& { [bool](Get-Command bc -CommandType Alias -ErrorAction Ignore) }",
                o => output.Add(o.Content), o => output.Add(o.DisplayName), errors.Add).WaitAsync(TestTimeouts.Hang);
            Assert.Contains(output, o => o.Contains("False"));
        }
        finally
        {
            using var ps = System.Management.Automation.PowerShell.Create();
            ps.Runspace = runspace;
            ps.AddScript("Remove-Item -LiteralPath Alias:bc -Force -ErrorAction Ignore").Invoke();
        }
    }
}
