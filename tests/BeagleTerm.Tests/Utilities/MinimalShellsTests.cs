using BeagleTerm.Pty.Transport;
using BeagleTerm.Utilities;
using Xunit;

namespace BeagleTerm.Tests.MinimalShellArgs;

/// <summary>
/// <see cref="MinimalShells"/>: an E2E daemon's shells start without the box's profile or rc
/// files, and a real user's (the default instance) never do. Pure: the flag and the instance are
/// passed in, so nothing here touches the process environment.
/// </summary>
public class MinimalShellsTests
{
    [Theory]
    [InlineData("pwsh")]
    [InlineData("pwsh.exe")]
    [InlineData("PWSH.EXE")]
    [InlineData("powershell.exe")]
    [InlineData("/usr/bin/pwsh")]
    [InlineData(@"C:\Program Files\PowerShell\7\pwsh.exe")]
    [InlineData(@"C:\Windows\System32\WindowsPowerShell\v1.0\powershell.exe")]
    public void Pwsh_GetsNoProfileFirst(string executable)
    {
        var (exe, args) = MinimalShells.Apply(executable, ["-NoLogo"]);
        Assert.Equal(executable, exe);
        Assert.Equal(["-NoProfile", "-NoLogo"], args);
    }

    [Fact]
    public void Pwsh_WithNoArgs_GetsNoProfile()
    {
        Assert.Equal(["-NoProfile"], MinimalShells.Apply("pwsh", null).Args);
        Assert.Equal(["-NoProfile"], MinimalShells.Apply("pwsh", []).Args);
    }

    [Fact]
    public void Pwsh_Command_KeepsItsCommandAfterTheFlag()
    {
        var (_, args) = MinimalShells.Apply("pwsh", ["-Command", "Get-Date"]);
        Assert.Equal(["-NoProfile", "-Command", "Get-Date"], args);
    }

    [Theory]
    [InlineData("-NoProfile")]
    [InlineData("-noprofile")]
    [InlineData("-NOPROFILE")]
    [InlineData("-nop")]
    [InlineData("--noprofile")]
    [InlineData("/NoProfile")]
    public void Pwsh_AlreadyNoProfile_IsUnchanged(string flag)
    {
        string[] given = ["-NoLogo", flag];
        var (_, args) = MinimalShells.Apply("pwsh.exe", given);
        Assert.Equal(given, args);
    }

    [Fact]
    public void Pwsh_NoLogo_IsNotMistakenForNoProfile()
    {
        // "-no" is ambiguous in PowerShell, and -NoLogo / -NonInteractive are other switches.
        var (_, args) = MinimalShells.Apply("pwsh", ["-NonInteractive", "-no"]);
        Assert.Equal("-NoProfile", args[0]);
    }

    [Theory]
    [InlineData("bash")]
    [InlineData("/bin/bash")]
    [InlineData("/usr/bin/bash")]
    [InlineData(@"C:\Program Files\Git\bin\bash.exe")]
    public void Bash_GetsNoProfileNoRcFirst(string executable)
    {
        var (exe, args) = MinimalShells.Apply(executable, ["-l"]);
        Assert.Equal(executable, exe);
        Assert.Equal(["--noprofile", "--norc", "-l"], args);
    }

    [Fact]
    public void Bash_DashC_KeepsItsScriptAfterTheFlags()
    {
        var (_, args) = MinimalShells.Apply("bash", ["-c", "echo hi"]);
        Assert.Equal(["--noprofile", "--norc", "-c", "echo hi"], args);
    }

    [Fact]
    public void Bash_AlreadyNoRc_AddsOnlyWhatIsMissing()
    {
        Assert.Equal(["--noprofile", "--norc", "-i"], MinimalShells.Apply("bash", ["--norc", "-i"]).Args);
        Assert.Equal(["--noprofile", "--norc"], MinimalShells.Apply("bash", ["--noprofile", "--norc"]).Args);
    }

    [Theory]
    [InlineData("zsh")]
    [InlineData("/bin/zsh")]
    public void Zsh_GetsNoRcs(string executable)
    {
        Assert.Equal(["-f", "-l"], MinimalShells.Apply(executable, ["-l"]).Args);
        Assert.Equal(["-f"], MinimalShells.Apply(executable, ["-f"]).Args);
    }

    [Theory]
    [InlineData("htop")]
    [InlineData("/usr/bin/vim")]
    [InlineData("cmd.exe")]
    [InlineData("sh")]
    [InlineData("claude")]
    [InlineData("pwsh-preview")]
    [InlineData("bashtop")]
    [InlineData(@"C:\Windows\System32\wsl.exe")]
    public void OtherExecutables_AreUnchanged(string executable)
    {
        string[] given = ["-d", "Ubuntu", "--", "x"];
        var (exe, args) = MinimalShells.Apply(executable, given);
        Assert.Equal(executable, exe);
        Assert.Equal(given, args);
    }

    [Fact]
    public void IsOn_OnlyForOneOnANamedInstance()
    {
        Assert.True(MinimalShells.IsOn("1", isDefaultInstance: false));
        Assert.False(MinimalShells.IsOn(null, isDefaultInstance: false));
        Assert.False(MinimalShells.IsOn("0", isDefaultInstance: false));
        Assert.False(MinimalShells.IsOn("true", isDefaultInstance: false));
    }

    [Fact]
    public void DefaultInstance_IgnoresTheVariable()
    {
        Assert.False(MinimalShells.IsOn("1", isDefaultInstance: true));
        Assert.Null(MinimalShells.LaunchAssignment("1", isDefaultInstance: true));
    }

    [Fact]
    public void RemoteLaunch_CarriesTheVariable_OnANamedInstanceOnly()
    {
        Assert.Equal(
            "env BEAGLETERM_INSTANCE=e2e MALLOC_ARENA_MAX=2 DOTNET_EnableDiagnostics_Debugger=0 DOTNET_SYSTEM_GLOBALIZATION_INVARIANT=1 BEAGLE_E2E_MINIMAL_SHELLS=1 ~/.beagle-term-e2e/workspace-server",
            RemoteHostLayout.For("e2e").WithInstance("~/.beagle-term-e2e/workspace-server", "1"));
        Assert.Equal(
            "env BEAGLETERM_INSTANCE=e2e MALLOC_ARENA_MAX=2 DOTNET_EnableDiagnostics_Debugger=0 DOTNET_SYSTEM_GLOBALIZATION_INVARIANT=1 ~/.beagle-term-e2e/workspace-server",
            RemoteHostLayout.For("e2e").WithInstance("~/.beagle-term-e2e/workspace-server", null));
        // A real user's remote daemon never gets it, whatever the GUI's environment says.
        Assert.DoesNotContain(MinimalShells.Variable,
            RemoteHostLayout.For(null).WithInstance("~/.beagle-term/workspace-server", "1"));
    }
}
