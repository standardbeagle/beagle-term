using Xunit;
using BeagleTerm.PowerShell;

namespace BeagleTerm.Tests.PowerShell;

/// <summary>
/// Routing for aliases defined the way a user defines them: in <c>~/.psbashrc</c>, sourced by a real
/// session host. The unit tests in CommandAliasResolverTests hand-write the function shape; this
/// pins the shape ps-bash actually produces, for an arbitrary program the resolver has never heard of.
/// </summary>
// A host given PSBASH_HOME writes it into the process, where every other host built meanwhile reads it.
[Collection("ProcessEnvironment")]
public class AliasRoutingEndToEndTests : IDisposable
{
    private static string NativeExe => OperatingSystem.IsWindows() ? "cmd.exe" : "sh";

    private readonly TestTempDir _tmp = TestTempDir.Create("alias-e2e");

    public void Dispose() => _tmp.Dispose();

    [Theory]
    [InlineData("alias tool1='{0} --pinned'")]
    [InlineData("alias tool1='BT_X=1 {0} --pinned'")]
    [InlineData("alias tool1='BT_X=1 BT_Y=2 {0} --pinned'")]
    public void RcAlias_ForAnyNativeProgram_RoutesToPtyAndExpandsToIt(string aliasTemplate)
    {
        var home = _tmp.Directory("home");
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

    private (PowerShellHost host, string home) HostWithRc(string rc,
        IReadOnlyDictionary<string, string>? shellAliases = null)
    {
        var home = _tmp.Directory("home-" + Guid.NewGuid().ToString("N")[..8]);
        File.WriteAllText(Path.Combine(home, ".psbashrc"), rc);
        return (new PowerShellHost("alias-e2e",
            environmentVariables: new Dictionary<string, string> { ["PSBASH_HOME"] = home },
            shellAliases: shellAliases), home);
    }

    // Every word that began with a dot was read as dot-sourcing, so `./build.sh` held the prompt until it ended.
    [Theory]
    [InlineData("./{0}", true)]
    [InlineData("./{0} --fast 'two words'", true)]
    [InlineData("../work/{0}", true)]
    [InlineData("./deploy.ps1", false)]      // returns objects to the session
    [InlineData(". ./deploy.ps1", false)]    // dot-sourcing
    [InlineData("./notes.txt", false)]       // not a program: the session says so
    [InlineData("./missing", false)]
    [InlineData("./sub", false)]
    [InlineData("./{0} | sort", false)]
    public void AProgramByRelativePath_GetsATerminal(string line, bool terminal)
    {
        var work = _tmp.Directory("work");
        Directory.CreateDirectory(Path.Combine(work, "sub"));
        var name = OperatingSystem.IsWindows() ? "build.cmd" : "build.sh";
        File.WriteAllText(Path.Combine(work, name), OperatingSystem.IsWindows() ? "@echo off\r\n" : "#!/bin/sh\n");
        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(Path.Combine(work, name), UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        File.WriteAllText(Path.Combine(work, "deploy.ps1"), "1");
        File.WriteAllText(Path.Combine(work, "notes.txt"), "a note");
        var (host, _) = HostWithRc("");
        using (host)
        {
            Assert.Null(host.SetCurrentDirectory(work));

            var typed = string.Format(line, name);
            Assert.NotEqual(true, CommandAliasResolver.TryResolveWithoutRunspace(typed));
            Assert.Equal(terminal, CommandAliasResolver.ResolveForPty(typed, host.GetRunspace()).UsePty);
        }
    }

    // ps-bash implements these in the transpiler, so Get-Command finds no `export`: the line went to a
    // terminal as a program, "'export' was not found on the host's PATH", and nothing was set.
    [Theory]
    [InlineData("export BT_ROUTE=1")]
    [InlineData("export PATH=/tmp/btbin:$PATH")]
    [InlineData("readonly BT_ROUTE=1")]
    [InlineData("declare -x BT_ROUTE=1")]
    [InlineData("BT_ROUTE=1")]
    [InlineData("BT_A=\"a b\" BT_B='c d'")]
    public void ABashLineThatChangesTheSession_RunsInTheSession(string command)
    {
        var (host, home) = HostWithRc("");
        try
        {
            Assert.False(CommandAliasResolver.ResolveForPty(command, host.GetRunspace()).UsePty);
        }
        finally { host.Dispose(); }
    }

    [Fact]
    public void AnAssignmentPrefix_OnAProgram_StillGetsItsTerminal()
    {
        var (host, home) = HostWithRc("");
        try
        {
            Assert.True(CommandAliasResolver.ResolveForPty("BT_X=1 definitely-not-installed-tui", host.GetRunspace()).UsePty);
        }
        finally { host.Dispose(); }
    }

    // Not `sh`: in a session that is ps-bash's own command, and a wrapper around it runs there.
    private static string Program => OperatingSystem.IsWindows() ? "dotnet.exe" : "dotnet";

    // Typed at a bash-mode prompt, not hand-written into the runspace: the prompt's own reading of the definition
    // decides what the function becomes, and with it whether calling it is seen as calling the program.
    [Theory]
    [InlineData("function bt-wrap {{ {0} --pinned }}", "bt-wrap", "{0} --pinned")]
    [InlineData("function bt-wrap {{ {0} --pinned @args }}", "bt-wrap -c 'two words'", "{0} --pinned -c 'two words'")]
    public async Task AWrapperFunctionTypedAtThePrompt_OpensATerminal_WithTheTypedWords(
        string definition, string call, string expected)
    {
        var (host, home) = HostWithRc("");
        try
        {
            var line = string.Format(definition, Program);
            await host.ExecuteAsync(host.TryTranspileBash(line) ?? line, _ => { }, _ => { }, _ => { });

            var decision = CommandAliasResolver.ResolveForPty(call, host.GetRunspace());

            Assert.True(decision.UsePty, "a wrapper function's program must be given a terminal");
            Assert.Equal(string.Format(expected, Program), decision.ExpandedCommand);
        }
        finally { host.Dispose(); }
    }

    [Theory]
    [InlineData("> out.txt", false)]
    [InlineData("2> errors.txt", false)]
    [InlineData("2>$NULL", true)]
    [InlineData("2>/dev/null", true)]
    [InlineData("2>/dev/NULL", false)]
    public async Task AWrapperFunctionThatWritesAFile_RunsInTheSession(string redirection, bool terminal)
    {
        var (host, home) = HostWithRc("");
        try
        {
            var line = $"function bt-save {{ {Program} --pinned @args {redirection} }}";
            Assert.Null(host.TryTranspileBash(line));
            await host.ExecuteAsync(line, _ => { }, _ => { }, _ => { });

            var decision = CommandAliasResolver.ResolveForPty("bt-save", host.GetRunspace());
            Assert.Equal(terminal, decision.UsePty);
            // An unknown name is given a terminal too: this one was found, and is the program.
            Assert.Equal(terminal ? $"{Program} --pinned" : null, decision.ExpandedCommand);
        }
        finally { host.Dispose(); }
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
        finally { host.Dispose(); }
    }

    // ~/.bashrc's aliases, as bash read them (the daemon's shell probe), become the session's: `cdsp`
    // on an SSH host whose only definition is in ~/.bashrc was "not found on the host's PATH".
    // Names this session already runs itself stay its own, and the host's ~/.psbashrc wins.
    [Fact]
    public void ShellAliases_AreImported_ExceptOverThisSessionsOwnCommands_AndThePsBashRcWins()
    {
        var (host, home) = HostWithRc("alias both='from-psbashrc-tui'\n", new Dictionary<string, string>
        {
            ["cdsp"] = "BT_X=1 definitely-not-installed-tui --dangerously-skip-permissions",
            ["ls"] = "ls --color=auto",
            ["grep"] = "grep --color=auto",
            ["both"] = "from-bashrc-tui",
        });
        try
        {
            var rs = host.GetRunspace();
            Assert.Contains("cdsp", host.ImportedShellAliases);
            Assert.DoesNotContain("ls", host.ImportedShellAliases);
            Assert.DoesNotContain("grep", host.ImportedShellAliases);

            Assert.Equal(
                new[] { "env", "BT_X=1", "definitely-not-installed-tui", "--dangerously-skip-permissions", "-c" },
                CommandAliasResolver.ResolveLaunch("cdsp -c", rs, Launch()));
            Assert.Equal(new[] { "from-psbashrc-tui" }, CommandAliasResolver.ResolveLaunch("both", rs, Launch()));
        }
        finally { host.Dispose(); }
    }

    // Ubuntu's stock ~/.bashrc, as `alias -p` prints it. `alert`'s body is `$([ $? = 0 ] ...)`, which
    // ps-bash's alias builtin could not take: the whole set went in one call, so that one alias cost
    // the user every other one, `cdsp` included, on every stock Ubuntu host.
    [Fact]
    public void ShellAliases_OneThatPsBashCannotDefine_DoesNotCostTheOthers()
    {
        const string stockUbuntu = """
            alias alert='notify-send --urgency=low -i "$([ $? = 0 ] && echo terminal || echo error)" "$(history|tail -n1|sed -e '\''s/^\s*[0-9]\+\s*//;s/[;&|]\s*alert$//'\'')"'
            alias bt-cdsp='definitely-not-installed-tui --dangerously-skip-permissions'
            alias egrep='egrep --color=auto'
            alias grep='grep --color=auto'
            alias la='ls -A'
            alias ls='ls --color=auto'
            """;
        var aliases = BeagleTerm.Utilities.UserShellEnvironment.ParseAliasDefinitions(stockUbuntu);
        Assert.Equal(6, aliases.Count);

        var (host, home) = HostWithRc("", aliases);
        try
        {
            Assert.Contains("bt-cdsp", host.ImportedShellAliases);
            Assert.Contains("la", host.ImportedShellAliases);
            Assert.DoesNotContain("ls", host.ImportedShellAliases);
            Assert.DoesNotContain("grep", host.ImportedShellAliases);
            Assert.Equal(
                new[] { "definitely-not-installed-tui", "--dangerously-skip-permissions", "-c" },
                CommandAliasResolver.ResolveLaunch("bt-cdsp -c", host.GetRunspace(), Launch()));
        }
        finally { host.Dispose(); }
    }

    [Fact]
    public void ShellAliases_AreNotImported_WithoutAProfile()
    {
        using var host = new PowerShellHost("alias-noprofile", noPsBashProfile: true,
            shellAliases: new Dictionary<string, string> { ["cdsp"] = "claude" });
        Assert.Empty(host.ImportedShellAliases);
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
        finally { host.Dispose(); }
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
        finally { host.Dispose(); }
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
        finally { host.Dispose(); }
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
        finally { host.Dispose(); }
    }
}
