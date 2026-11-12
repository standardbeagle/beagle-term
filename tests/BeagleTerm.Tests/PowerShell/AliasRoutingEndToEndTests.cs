using Xunit;
using BeagleTerm.PowerShell;

namespace BeagleTerm.Tests.PowerShell;

/// <summary>
/// Routing for aliases defined the way a user defines them: in <c>~/.psbashrc</c>, sourced by a real
/// session host. The unit tests in CommandAliasResolverTests hand-write the function shape; this
/// pins the shape ps-bash actually produces, for an arbitrary program the resolver has never heard of.
/// </summary>
[Collection("PsRunspaceSerial")]
public class AliasRoutingEndToEndTests
{
    private static string NativeExe => OperatingSystem.IsWindows() ? "cmd.exe" : "sh";

    [Theory]
    [InlineData("alias tool1='{0} --pinned'")]
    [InlineData("alias tool1='BT_X=1 {0} --pinned'")]
    [InlineData("alias tool1='BT_X=1 BT_Y=2 {0} --pinned'")]
    public void RcAlias_ForAnyNativeProgram_RoutesToPtyAndExpandsToIt(string aliasTemplate)
    {
        var home = Path.Combine(Path.GetTempPath(), "beagle-alias-e2e-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(home);
        try
        {
            File.WriteAllText(Path.Combine(home, ".psbashrc"), string.Format(aliasTemplate, NativeExe) + "\n");
            using var host = new PowerShellHost("alias-e2e",
                environmentVariables: new Dictionary<string, string> { ["PSBASH_HOME"] = home });
            var rs = host.GetRunspace();

            var decision = CommandAliasResolver.ResolveForPty("tool1 --typed", rs);

            Assert.True(decision.UsePty, "an alias for a native program must be given a terminal");
            Assert.NotNull(decision.ExpandedCommand);
            Assert.Contains("--pinned", decision.ExpandedCommand);
            Assert.Contains("--typed", decision.ExpandedCommand);
            Assert.DoesNotContain("tool1", decision.ExpandedCommand);
        }
        finally { try { Directory.Delete(home, true); } catch { } }
    }

    private static (PowerShellHost host, string home) HostWithRc(string rc)
    {
        var home = Path.Combine(Path.GetTempPath(), "beagle-alias-e2e-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(home);
        File.WriteAllText(Path.Combine(home, ".psbashrc"), rc);
        return (new PowerShellHost("alias-e2e",
            environmentVariables: new Dictionary<string, string> { ["PSBASH_HOME"] = home }), home);
    }

    [Fact]
    public void RcAlias_ForAProgramThisMachineHasNeverHeardOf_StillGetsATerminal()
    {
        var (host, home) = HostWithRc("alias zz='BT_X=1 definitely-not-installed-tui --flag'\n");
        try
        {
            var decision = CommandAliasResolver.ResolveForPty("zz", host.GetRunspace());
            Assert.True(decision.UsePty);
            Assert.Equal("env BT_X=1 definitely-not-installed-tui --flag", decision.ExpandedCommand);
        }
        finally { host.Dispose(); try { Directory.Delete(home, true); } catch { } }
    }

    private static LaunchContext Launch(string cwd = "/w")
        => new(n => n == "PROJ" ? "/p/my proj" : null, cwd, "/home/u");

    // The argv a terminal starts is the alias's program with the typed arguments expanded on the
    // host: a restart that replayed the typed `cdsp` asked the host for a program called `cdsp`.
    [Fact]
    public void ResolveLaunch_ExpandsTheAlias_ThenTheTypedWords()
    {
        var (host, home) = HostWithRc("alias zz='BT_X=1 definitely-not-installed-tui --flag'\n");
        try
        {
            var argv = CommandAliasResolver.ResolveLaunch("zz ~/a.md \"$PROJ\" 'b c'", host.GetRunspace(), Launch());
            Assert.Equal(new[] { "env", "BT_X=1", "definitely-not-installed-tui", "--flag", "/home/u/a.md", "/p/my proj", "b c" }, argv);
        }
        finally { host.Dispose(); try { Directory.Delete(home, true); } catch { } }
    }

    // The prompt's PTY route carries the same argv, so a routed alias spawns exactly what a restart would.
    [Fact]
    public void ResolveForPty_WithAContext_CarriesTheLaunchArgv()
    {
        var (host, home) = HostWithRc("alias zz='definitely-not-installed-tui --flag'\n");
        try
        {
            var decision = CommandAliasResolver.ResolveForPty("zz ~/x", host.GetRunspace(), Launch());
            Assert.True(decision.UsePty);
            Assert.Equal(new[] { "definitely-not-installed-tui", "--flag", "/home/u/x" }, decision.Argv);
        }
        finally { host.Dispose(); try { Directory.Delete(home, true); } catch { } }
    }

    // `alias sudo='sudo '` is how bash users get their aliases under sudo: a body ending in a blank
    // makes the next word an alias position too. The trailing blank was trimmed away, so `sudo zz`
    // handed sudo a program called `zz`.
    [Fact]
    public void ResolveLaunch_AnAliasEndingInABlank_ExpandsTheNextWord()
    {
        var (host, home) = HostWithRc("alias sudo='sudo '\nalias zz='definitely-not-installed-tui --flag'\n");
        try
        {
            var argv = CommandAliasResolver.ResolveLaunch("sudo zz ~/x", host.GetRunspace(), Launch());
            Assert.Equal(new[] { "sudo", "definitely-not-installed-tui", "--flag", "/home/u/x" }, argv);
        }
        finally { host.Dispose(); try { Directory.Delete(home, true); } catch { } }
    }

    [Fact]
    public void ResolveLaunch_WithoutARunspace_IsWordExpansionAlone()
        => Assert.Equal(new[] { "vim", "/home/u/n.md" },
            CommandAliasResolver.ResolveLaunch("vim ~/n.md", null, Launch()));

    [Fact]
    public void RcAlias_ChainedAliases_ExpandLikeBash()
    {
        var (host, home) = HostWithRc($"alias inner='{NativeExe} --a'\nalias outer='inner --b'\n");
        try
        {
            var decision = CommandAliasResolver.ResolveForPty("outer --c", host.GetRunspace());
            Assert.True(decision.UsePty);
            // outer -> inner -> the program, flags in the order a shell would produce.
            Assert.Equal($"{NativeExe} --a --b --c", decision.ExpandedCommand);
        }
        finally { host.Dispose(); try { Directory.Delete(home, true); } catch { } }
    }
}
