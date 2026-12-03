using BeagleTerm.PowerShell.Remoting;
using Xunit;

namespace BeagleTerm.Tests.PsRemote;

/// <summary>
/// A commands-only (JEA / NoLanguage) endpoint gets plain invocations, never a script: the line is
/// parsed here and either becomes AddCommand / AddParameter / AddArgument or is refused with why.
/// </summary>
public sealed class PsRemoteCommandLineTests
{
    private static IReadOnlyList<PsRemoteCommandLine.Invocation> Parse(string line) => PsRemoteCommandLine.Parse(line, "srv01");

    [Fact]
    public void ABareCommand_IsOneInvocationWithNoArguments()
    {
        var p = Assert.Single(Parse("Get-Date"));
        Assert.Equal("Get-Date", p.Command);
        Assert.Empty(p.Arguments);
    }

    [Fact]
    public void Parameters_Switches_AndPositionals_KeepTheirMeaning()
    {
        var p = Assert.Single(Parse("Get-Service -Name 'Win*' -ComputerName:srv02 -DisplayName spooler 42 -Verbose"));

        Assert.Equal("Get-Service", p.Command);
        Assert.Equal(
            [("Name", (object?)"Win*", false), ("ComputerName", "srv02", false), ("DisplayName", "spooler", false),
             (null, 42, false), ("Verbose", null, true)],
            p.Arguments);
    }

    [Fact]
    public void ColonForm_AndAutomaticConstants_AndLists_AreLiterals()
    {
        var p = Assert.Single(Parse("Restart-Service -Force:$true -Name a,\"b\" -PassThru:$false"));

        Assert.Equal(("Force", (object?)true, false), p.Arguments[0]);
        Assert.Equal("Name", p.Arguments[1].Name);
        Assert.Equal(new object?[] { "a", "b" }, (object?[])p.Arguments[1].Value!);
        Assert.Equal(("PassThru", (object?)false, false), p.Arguments[2]);
    }

    [Fact]
    public void APipelineOfCommands_IsSentAsOne()
    {
        var p = Parse("Get-Process | Select-Object -First 3");

        Assert.Equal(["Get-Process", "Select-Object"], p.Select(i => i.Command));
        Assert.Equal(("First", (object?)3, false), p[1].Arguments[0]);
    }

    [Theory]
    [InlineData("$d = Get-Date; $d", "more than one statement")]
    [InlineData("Get-Date; Get-Date", "more than one statement")]
    [InlineData("$x = 1", "not a command")]
    [InlineData("Get-Item $HOME", "is not a literal value")]
    [InlineData("Write-Output \"hi $env:USERNAME\"", "is not a literal value")]
    [InlineData("Get-Date -Date (Get-Date)", "is not a literal value")]
    [InlineData("Get-Process | ForEach-Object { $_.Name }", "is not a literal value")]
    [InlineData("& Get-Date", "call operator")]
    [InlineData("Get-Date > out.txt", "redirects output")]
    [InlineData("1 + 1", "not a command")]
    [InlineData("Get-Date (", "does not parse")]
    [InlineData("", "no command")]
    public void LanguageTheEndpointForbids_IsRefusedHere_WithTheReason(string line, string why)
    {
        var ex = Assert.Throws<PsRemoteException>(() => Parse(line));

        Assert.Equal(PsRemoteFailure.Unsupported, ex.Reason);
        Assert.Contains("srv01 runs commands only", ex.Message);
        Assert.Contains(why, ex.Message);
    }

    [Fact]
    public void AddTo_BuildsInvocations_NeverAScript()
    {
        using var ps = System.Management.Automation.PowerShell.Create();

        PsRemoteCommandLine.AddTo(ps, "Get-Date -Format o | Out-String", "srv01");

        var commands = ps.Commands.Commands;
        Assert.Equal(2, commands.Count);
        Assert.All(commands, c => Assert.False(c.IsScript));
        Assert.Equal("Get-Date", commands[0].CommandText);
        Assert.Equal("Format", commands[0].Parameters[0].Name);
        Assert.Equal("o", commands[0].Parameters[0].Value);
    }
}
