using Xunit;
using BeagleTerm.PowerShell;

namespace BeagleTerm.Tests.PowerShell;

public class CommandAliasResolverTests
{
    [Theory]
    [InlineData("?", "Where-Object")]
    [InlineData("where", "Where-Object")]
    [InlineData("%", "ForEach-Object")]
    [InlineData("foreach", "ForEach-Object")]
    [InlineData("select", "Select-Object")]
    [InlineData("sort", "Invoke-BashSort")]
    [InlineData("ft", "Format-Table")]
    [InlineData("fl", "Format-List")]
    [InlineData("gm", "Get-Member")]
    [InlineData("measure", "Measure-Object")]
    [InlineData("group", "Group-Object")]
    [InlineData("gc", "Get-Content")]
    [InlineData("gci", "Get-ChildItem")]
    [InlineData("gps", "Get-Process")]
    [InlineData("gsv", "Get-Service")]
    public void Resolve_PowerShellAlias_ReturnsCanonicalCmdlet(string alias, string expected)
    {
        Assert.Equal(expected, CommandAliasResolver.Resolve(alias));
    }

    [Theory]
    [InlineData("ls", "Invoke-BashLs")]
    [InlineData("ps", "Invoke-BashPs")]
    [InlineData("cat", "Invoke-BashCat")]
    [InlineData("pwd", "Invoke-BashPwd")]
    [InlineData("kill", "Stop-Process")]
    public void Resolve_NativeCommand_ReturnsCanonicalCmdlet(string native, string expected)
    {
        Assert.Equal(expected, CommandAliasResolver.Resolve(native));
    }

    [Fact]
    public void Resolve_NativeWithParameters_ExtractsJustCmdletName()
    {
        // "mkdir" maps to Invoke-BashMkdir in AliasToCmdlet (ps-bash)
        Assert.Equal("Invoke-BashMkdir", CommandAliasResolver.Resolve("mkdir"));
    }

    [Theory]
    [InlineData("Get-ChildItem")]
    [InlineData("SomeUnknownCommand")]
    [InlineData("My-Custom-Cmdlet")]
    public void Resolve_UnknownCommand_ReturnsOriginal(string command)
    {
        Assert.Equal(command, CommandAliasResolver.Resolve(command));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void Resolve_NullOrWhitespace_ReturnsAsIs(string? input)
    {
        Assert.Equal(input, CommandAliasResolver.Resolve(input!));
    }

    [Fact]
    public void Resolve_IsCaseInsensitive()
    {
        Assert.Equal("Where-Object", CommandAliasResolver.Resolve("WHERE"));
        Assert.Equal("Invoke-BashLs", CommandAliasResolver.Resolve("LS"));
        Assert.Equal("Invoke-BashSort", CommandAliasResolver.Resolve("SORT"));
    }

    [Theory]
    [InlineData("?", true)]
    [InlineData("ls", true)]
    [InlineData("Get-ChildItem", false)]
    [InlineData("nonexistent", false)]
    public void IsKnownAlias_ReturnsCorrectly(string name, bool expected)
    {
        Assert.Equal(expected, CommandAliasResolver.IsKnownAlias(name));
    }

    [Fact]
    public void SortAlias_ResolvesToInvokeBashSort()
    {
        Assert.Equal("Invoke-BashSort", CommandAliasResolver.Resolve("sort"));
    }

    // --- A bash line that changes the session is never a program ---

    [Theory]
    [InlineData("VAR=x", true)]
    [InlineData("A=\"a b\" B='c d'", true)]
    [InlineData("P=/tmp/btbin:$PATH", true)]
    [InlineData("X=$(date +%s)", true)]
    [InlineData("X=", true)]
    [InlineData("X=1 vim", false)]
    [InlineData("X=1; vim", false)]
    [InlineData("X=1 > out.txt", false)]
    [InlineData("export X=1", false)]
    [InlineData("$x = 1", false)]
    [InlineData("1X=2", false)]
    public void IsAssignmentOnly_IsALineOfNothingButAssignments(string command, bool expected)
    {
        Assert.Equal(expected, CommandAliasResolver.IsAssignmentOnly(command));
    }

    [Theory]
    [InlineData("VAR=x")]
    [InlineData("A=\"a b\" B='c d'")]
    public void TryResolveWithoutRunspace_AnAssignmentLine_RunsInTheSession(string command)
    {
        // Was null (look it up), then "not found" — a terminal for a program named "VAR=x".
        Assert.False(CommandAliasResolver.TryResolveWithoutRunspace(command));
    }

    [Theory]
    [InlineData("export")]
    [InlineData("readonly")]
    [InlineData("declare")]
    [InlineData("local")]
    [InlineData("exit")]
    [InlineData("unset")]
    public void IsShellBuiltin_KnowsTheBuiltinsPsBashImplementsInline(string name)
    {
        Assert.True(CommandAliasResolver.IsShellBuiltin(name));
    }

    [Theory]
    [InlineData("vim")]
    [InlineData("claude")]
    [InlineData("Export")]
    public void IsShellBuiltin_IsNotAProgram(string name)
    {
        Assert.False(CommandAliasResolver.IsShellBuiltin(name));
    }

    // --- TryResolveWithoutRunspace tests ---

    [Theory]
    [InlineData("ls")]
    [InlineData("Get-ChildItem")]
    [InlineData("Write-Output hello")]
    [InlineData("gci")]
    [InlineData("$env:PATH")]
    [InlineData("if ($true) { 1 }")]
    [InlineData("foreach ($x in $y) { $x }")]
    public void TryResolveWithoutRunspace_PsNativeCommand_ReturnsFalse(string command)
    {
        var result = CommandAliasResolver.TryResolveWithoutRunspace(command);
        Assert.Equal(false, result);
    }

    [Theory]
    [InlineData("git status")]
    [InlineData("cargo build")]
    [InlineData("npm install")]
    [InlineData("ssh user@host")]
    [InlineData("python")]
    [InlineData("htop")]
    [InlineData("claude")]
    [InlineData("vim file.txt")]
    public void TryResolveWithoutRunspace_UnknownCommand_ReturnsNull(string command)
    {
        // Without hardcoded lists, all unknown commands need Get-Command resolution
        var result = CommandAliasResolver.TryResolveWithoutRunspace(command);
        Assert.Null(result);
    }

    /// <summary>
    /// A PTY execs one program with argv — no shell — so a compound line routed there had its
    /// operators passed as arguments ("could not start terminal process C:\…\echo "x" "|" …").
    /// Every compound line runs in the session, decided without a runspace lookup.
    /// </summary>
    [Theory]
    [InlineData("Get-Content file | ssh host")]
    [InlineData("git log --oneline | Select-Object -First 3")]
    [InlineData("echo piped-payload | node cli.js --print")]
    [InlineData("cd src; vim notes.txt")]
    [InlineData("make && ./run")]
    [InlineData("make || echo failed")]
    [InlineData("git log > out.txt")]
    [InlineData("node cli.js < input.txt")]
    [InlineData("git status\nhtop")]
    [InlineData("vim file.txt;")] // argv would hand vim "file.txt;"
    public void TryResolveWithoutRunspace_CompoundLine_RunsInTheSession(string command)
    {
        Assert.True(CommandAliasResolver.IsCompoundCommandLine(command));
        Assert.Equal(false, CommandAliasResolver.TryResolveWithoutRunspace(command));
    }

    /// <summary>Quoted operators are arguments: these are single invocations and keep their route.</summary>
    [Theory]
    [InlineData("claude \"fix the bug; then run the tests\"")]
    [InlineData("node -e \"console.log(1|2)\"")]
    [InlineData("git commit -m 'a && b'")]
    [InlineData("htop")]
    public void IsCompoundCommandLine_QuotedOperatorsAreArguments(string command)
    {
        Assert.False(CommandAliasResolver.IsCompoundCommandLine(command));
        Assert.Null(CommandAliasResolver.TryResolveWithoutRunspace(command));
    }

    [Fact]
    public void TryResolveWithoutRunspace_AllPsSegments_ReturnsFalse()
    {
        // Both segments are recognized PS patterns
        var result = CommandAliasResolver.TryResolveWithoutRunspace("Get-ChildItem | Sort-Object");
        Assert.Equal(false, result);
    }

    // --- Shell -c detection (non-interactive one-shot → PS SDK, not PTY) ---

    [Theory]
    [InlineData("bash -c \"echo hello\"")]
    [InlineData("sh -c 'echo $PATH'")]
    [InlineData("zsh -c \"whoami\"")]
    [InlineData("bash -lc \"echo $PATH\"")]         // combined flags: login + command
    [InlineData("bash -lic \"echo $PATH\"")]         // login + interactive + command
    [InlineData("fish -c \"echo hello\"")]
    [InlineData("dash -c 'echo test'")]
    public void TryResolveWithoutRunspace_ShellWithDashC_ReturnsFalse(string command)
    {
        var result = CommandAliasResolver.TryResolveWithoutRunspace(command);
        Assert.Equal(false, result);
    }

    [Theory]
    [InlineData("bash")]                             // bare shell → needs Get-Command
    [InlineData("bash script.sh")]                   // running a script → needs Get-Command
    [InlineData("bash -l")]                           // login shell → needs Get-Command
    public void TryResolveWithoutRunspace_ShellWithoutDashC_ReturnsNull(string command)
    {
        var result = CommandAliasResolver.TryResolveWithoutRunspace(command);
        Assert.Null(result);
    }

    // ── PTY routing follows aliases to what they actually run ────────────────────────
    //
    // Routing on the typed token alone gave `claude` (an Application) a PTY but denied one to
    // a user alias for it — e.g. `cdsp` = `claude --dangerously-skip-permissions`. The CLI then
    // ran with no TTY and either failed or demanded a non-interactive flag like `--print`.
    // A user's own alias must land in the same terminal the aliased command would.

    private static System.Management.Automation.Runspaces.Runspace CreateRunspace()
    {
        var rs = System.Management.Automation.Runspaces.RunspaceFactory.CreateRunspace();
        rs.Open();
        return rs;
    }

    private static void Run(System.Management.Automation.Runspaces.Runspace rs, string script)
    {
        using var ps = System.Management.Automation.PowerShell.Create();
        ps.Runspace = rs;
        ps.AddScript(script);
        ps.Invoke();
    }

    /// <summary>A native executable that exists on every platform the tests run on.</summary>
    private static string NativeExe => OperatingSystem.IsWindows() ? "cmd.exe" : "sh";

    [Fact]
    public void ShouldUsePty_AliasToNativeExecutable_RoutesToPty()
    {
        using var rs = CreateRunspace();
        Run(rs, $"Set-Alias -Name bt-alias-test -Value {NativeExe}");

        Assert.True(CommandAliasResolver.ShouldUsePty("bt-alias-test", rs),
            "an alias for a native executable must get a PTY, exactly as the executable does");
    }

    [Fact]
    public void ShouldUsePty_WrapperFunctionPinningFlags_RoutesToPty()
    {
        using var rs = CreateRunspace();
        // The `cdsp` shape: a one-line wrapper that pins flags onto a native CLI.
        Run(rs, $"function bt-fn-test {{ {NativeExe} /c echo hi }}");

        Assert.True(CommandAliasResolver.ShouldUsePty("bt-fn-test", rs),
            "a wrapper function around a native CLI must get a PTY");
    }

    [Fact]
    public void ShouldUsePty_AliasChain_FollowsToTheEnd()
    {
        using var rs = CreateRunspace();
        Run(rs, $"Set-Alias -Name bt-alias-inner -Value {NativeExe}");
        Run(rs, "Set-Alias -Name bt-alias-outer -Value bt-alias-inner");

        Assert.True(CommandAliasResolver.ShouldUsePty("bt-alias-outer", rs));
    }

    [Fact]
    public void ShouldUsePty_AliasToCmdlet_StaysInPowerShell()
    {
        using var rs = CreateRunspace();
        Run(rs, "Set-Alias -Name bt-alias-cmdlet -Value Get-ChildItem");

        Assert.False(CommandAliasResolver.ShouldUsePty("bt-alias-cmdlet", rs),
            "following an alias must not drag genuine cmdlets out of the PS SDK path");
    }

    [Fact]
    public void ShouldUsePty_RealPowerShellFunction_StaysInPowerShell()
    {
        using var rs = CreateRunspace();
        // Multi-statement body — real PowerShell, not a thin CLI wrapper.
        Run(rs, "function bt-fn-real { $x = Get-Date; Write-Output $x }");

        Assert.False(CommandAliasResolver.ShouldUsePty("bt-fn-real", rs),
            "a multi-statement function is PowerShell and must not be re-routed to a PTY");
    }

    [Fact]
    public void ShouldUsePty_SelfRecursiveFunction_DoesNotHang()
    {
        using var rs = CreateRunspace();
        Run(rs, "function bt-fn-loop { bt-fn-loop }");

        // The assertion that matters is that this returns at all — an unbounded walk would
        // spin here rather than fail.
        Assert.False(CommandAliasResolver.ShouldUsePty("bt-fn-loop", rs));
    }

    // ── The expansion an alias/function exports ──────────────────────────────────────
    //
    // A PTY execs a binary directly — there is no shell to expand an alias — so routing is
    // only half the job. The resolver has to hand back the command line that actually runs,
    // or the spawn fails with "could not start terminal process <alias name>".

    [Fact]
    public void ResolveForPty_WrapperFunction_ExportsTheRealCommandLine()
    {
        using var rs = CreateRunspace();
        // The `cdsp` shape: pin flags onto a CLI.
        Run(rs, $"function bt-cdsp {{ {NativeExe} --dangerously-skip-permissions }}");

        var decision = CommandAliasResolver.ResolveForPty("bt-cdsp", rs);

        Assert.True(decision.UsePty);
        Assert.NotNull(decision.ExpandedCommand);
        Assert.Contains("--dangerously-skip-permissions", decision.ExpandedCommand);
        Assert.DoesNotContain("bt-cdsp", decision.ExpandedCommand);
    }

    // `alias cdsp='CLAUDE_FLAG=1 claude --dangerously-skip-permissions'` — ps-bash 0.11 wraps it as
    // `& CLAUDE_FLAG=1 claude ... @args`, which PowerShell cannot execute. The env prefix is the
    // user's bash intent: route to a PTY and carry the variable through env(1).
    [Fact]
    public void ResolveForPty_EnvPrefixedWrapper_RoutesToPtyAndCarriesTheEnv()
    {
        using var rs = CreateRunspace();
        Run(rs, $"function bt-cdsp-env {{ & BT_FLAG=1 {NativeExe} --pinned @args }}");

        var decision = CommandAliasResolver.ResolveForPty("bt-cdsp-env --typed", rs);

        Assert.True(decision.UsePty);
        Assert.Equal($"env BT_FLAG=1 {NativeExe} --pinned --typed", decision.ExpandedCommand);
    }

    [Fact]
    public void ShouldUsePty_EnvPrefixedWrapper_RoutesToPty()
    {
        using var rs = CreateRunspace();
        Run(rs, $"function bt-cdsp-env2 {{ & BT_A=1 BT_B=2 {NativeExe} @args }}");

        Assert.True(CommandAliasResolver.ShouldUsePty("bt-cdsp-env2", rs));
        Assert.Equal($"env BT_A=1 BT_B=2 {NativeExe}",
            CommandAliasResolver.ResolveForPty("bt-cdsp-env2", rs).ExpandedCommand);
    }

    [Fact]
    public void ResolveForPty_WrapperFunction_PinnedFlagsPrecedeUserArgs()
    {
        using var rs = CreateRunspace();
        Run(rs, $"function bt-wrap {{ {NativeExe} --pinned }}");

        var decision = CommandAliasResolver.ResolveForPty("bt-wrap --typed", rs);

        Assert.NotNull(decision.ExpandedCommand);
        var pinnedAt = decision.ExpandedCommand!.IndexOf("--pinned", StringComparison.Ordinal);
        var typedAt = decision.ExpandedCommand!.IndexOf("--typed", StringComparison.Ordinal);
        Assert.True(pinnedAt >= 0 && typedAt > pinnedAt,
            $"wrapper flags must precede the user's own, as a shell would produce: {decision.ExpandedCommand}");
    }

    [Fact]
    public void ResolveForPty_WrapperForwardingArgs_DoesNotLeakTheForwardingToken()
    {
        using var rs = CreateRunspace();
        // `@args` forwards the caller's arguments. Passing it through literally would spawn a
        // process with "@args" as an argument.
        Run(rs, $"function bt-fwd {{ {NativeExe} --pinned @args }}");

        var decision = CommandAliasResolver.ResolveForPty("bt-fwd --typed", rs);

        Assert.NotNull(decision.ExpandedCommand);
        Assert.DoesNotContain("@args", decision.ExpandedCommand);
        Assert.Contains("--pinned", decision.ExpandedCommand);
        Assert.Contains("--typed", decision.ExpandedCommand);
    }

    [Fact]
    public void ResolveForPty_NativeCommandInAPipeline_RunsInTheSession()
    {
        using var rs = CreateRunspace();

        var decision = CommandAliasResolver.ResolveForPty($"{NativeExe} --flag | Select-Object -First 1", rs);

        Assert.False(decision.UsePty);
        Assert.Null(decision.ExpandedCommand);
        Assert.False(CommandAliasResolver.ShouldUsePty($"Write-Output x | {NativeExe}", rs));
    }

    [Fact]
    public void ResolveForPty_PlainExecutable_ExportsNoExpansion()
    {
        using var rs = CreateRunspace();

        var decision = CommandAliasResolver.ResolveForPty(NativeExe, rs);

        Assert.True(decision.UsePty);
        Assert.Null(decision.ExpandedCommand); // already concrete — nothing to rewrite
    }

    /// <summary>
    /// Routing a native command used to look its head up twice — once to decide PTY, again to
    /// decide the expansion — and a Get-Command for an application searches PATH (~5 ms each on
    /// Windows, more on a long PATH), on the session's runspace, before every such command. One
    /// lookup now serves both. Counted by shadowing Get-Command with a counting function, which
    /// the resolver's AddCommand("Get-Command") resolves to just as a user's override would.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ResolveForPty_PlainExecutable_LooksTheCommandUpOnce(bool withArgs)
    {
        using var rs = CreateRunspace();
        Run(rs, "$global:btGcmCount = 0; function global:Get-Command { $global:btGcmCount++; Microsoft.PowerShell.Core\\Get-Command @args }");

        var decision = CommandAliasResolver.ResolveForPty(withArgs ? $"{NativeExe} --flag" : NativeExe, rs);

        Assert.True(decision.UsePty);
        Assert.Equal(1, Convert.ToInt32(rs.SessionStateProxy.GetVariable("btGcmCount")));
    }

    [Fact]
    public void ResolveForPty_ComputedArguments_RefusesToExpand()
    {
        using var rs = CreateRunspace();
        // A run-time value cannot be reproduced by a literal spawn, so this must not be
        // rewritten into something that silently drops it.
        Run(rs, $"function bt-computed {{ {NativeExe} $env:USERNAME }}");

        var decision = CommandAliasResolver.ResolveForPty("bt-computed", rs);

        Assert.Null(decision.ExpandedCommand);
    }

    // ── A wrapper's arguments keep their PowerShell values ─────────────────────────────────
    //
    // The expansion is read back as BASH (BashWordExpansion.ExpandLine). It used to be built from
    // the body's source text, which is PowerShell: `'it''s'` came back as `its`, and a backtick —
    // PowerShell's escape character — read as a command substitution and lost the whole argv.

    private static LaunchContext NoVars()
        => new(_ => null, Path.Combine(Path.GetFullPath("/nonexistent"), "beagle-nowhere-" + Guid.NewGuid().ToString("N")), "/home/u");

    [Fact]
    public void ResolveLaunch_WrapperArguments_AreTheirPowerShellValues()
    {
        using var rs = CreateRunspace();
        Run(rs, $"function bt-q {{ {NativeExe} --append-system-prompt 'it''s' \"cost `$5\" a``b 'a b' @args }}");

        Assert.Equal(
            new[] { NativeExe, "--append-system-prompt", "it's", "cost $5", "a`b", "a b", "--typed" },
            CommandAliasResolver.ResolveLaunch("bt-q --typed", rs, NoVars()));
        // The routed line is bash text that means the same words.
        Assert.Equal($"{NativeExe} --append-system-prompt 'it'\\''s' 'cost $5' 'a`b' 'a b' --typed",
            CommandAliasResolver.ResolveForPty("bt-q --typed", rs).ExpandedCommand);
    }

    [Fact]
    public void ResolveLaunch_WrapperBarewords_KeepTheirTildeAndGlobMeaning()
    {
        using var rs = CreateRunspace();
        Run(rs, $"function bt-bare {{ {NativeExe} --flag=1 ~/notes.md }}");

        Assert.Equal(new[] { NativeExe, "--flag=1", "/home/u/notes.md" },
            CommandAliasResolver.ResolveLaunch("bt-bare", rs, NoVars()));
    }

    // The env prefix's grammar: NAME a shell identifier, the value anything — empty, or quoted.
    [Fact]
    public void ResolveLaunch_WrapperEnvPrefix_AcceptsEmptyAndQuotedValues()
    {
        using var rs = CreateRunspace();
        Run(rs, $"function bt-envq {{ & BT_E= BT_Q='a b' {NativeExe} --pinned @args }}");

        Assert.Equal(new[] { "env", "BT_E=", "BT_Q=a b", NativeExe, "--pinned" },
            CommandAliasResolver.ResolveLaunch("bt-envq", rs, NoVars()));
    }

    [Fact]
    public void ResolveLaunch_WrapperSettingEnvFirst_PinsTheVariable()
    {
        using var rs = CreateRunspace();
        Run(rs, $"function bt-envs {{ $env:BT_S = 'x y'; {NativeExe} --flag @args }}");

        Assert.Equal(new[] { "env", "BT_S=x y", NativeExe, "--flag" },
            CommandAliasResolver.ResolveLaunch("bt-envs", rs, NoVars()));
    }

    [Fact]
    public void ResolveLaunch_NestedWrappers_TheInnerVariableWins()
    {
        using var rs = CreateRunspace();
        Run(rs, $"function bt-inner {{ & BT_X=inner {NativeExe} --inner @args }}");
        Run(rs, "function bt-outer { & BT_X=outer bt-inner --outer @args }");

        // env(1) applies assignments in order: the wrapper that runs last must come last.
        Assert.Equal(new[] { "env", "BT_X=outer", "BT_X=inner", NativeExe, "--inner", "--outer" },
            CommandAliasResolver.ResolveLaunch("bt-outer", rs, NoVars()));
    }

    [Fact]
    public void ResolveForPty_FunctionWithParamBlock_RefusesToExpand()
    {
        using var rs = CreateRunspace();
        // A parameterised wrapper transforms its input; expanding it would drop that.
        Run(rs, $"function bt-param {{ param($x) {NativeExe} $x }}");

        var decision = CommandAliasResolver.ResolveForPty("bt-param 1", rs);

        Assert.Null(decision.ExpandedCommand);
    }

    [Fact]
    public void ResolveForPty_MultiLineWrapper_IsParsedNotSplit()
    {
        using var rs = CreateRunspace();
        // Comments and line breaks around a single invocation. A whitespace/newline split
        // reads this as several statements and gives up; the parser sees one command.
        Run(rs, $"function bt-multiline {{\n  # launch it\n  {NativeExe} --flag\n}}");

        var decision = CommandAliasResolver.ResolveForPty("bt-multiline", rs);

        Assert.True(decision.UsePty);
        Assert.NotNull(decision.ExpandedCommand);
        Assert.Contains("--flag", decision.ExpandedCommand);
    }
    // ── A shell the session shadows ─────────────────────────────────────────────────────────
    //
    // ps-bash defines its own `bash` (Invoke-BashBash: a nested, non-interactive transpile for
    // `bash -c` / `bash file`), so Get-Command answers with that instead of /usr/bin/bash. A bare
    // `bash` on a WSL or SSH session therefore ran in the session and failed with "bash: ps-bash
    // executable not found". The shadow here is a cmdlet alias — the same shape, no ps-bash needed.

    /// <summary>A shell binary this host really has, or null (the test then skips, visibly).</summary>
    private static string? HostShell(System.Management.Automation.Runspaces.Runspace rs)
    {
        foreach (var name in new[] { "bash", "sh", "zsh" })
        {
            using var ps = System.Management.Automation.PowerShell.Create();
            ps.Runspace = rs;
            ps.AddCommand("Get-Command").AddParameter("Name", name)
              .AddParameter("CommandType", System.Management.Automation.CommandTypes.Application)
              .AddParameter("ErrorAction", "SilentlyContinue");
            if (ps.Invoke().Count > 0) return name;
        }
        return null;
    }

    [SkippableTheory]
    [InlineData("")]
    [InlineData(" -l")]
    [InlineData(" --norc --noprofile")]
    public void ResolveForPty_ShadowedShell_InteractiveInvocationGetsATerminal(string flags)
    {
        using var rs = CreateRunspace();
        var shell = HostShell(rs);
        Skip.If(shell is null, "no bash/sh/zsh executable on this host");
        Run(rs, $"Set-Alias -Name {shell} -Value Get-ChildItem -Force");

        var decision = CommandAliasResolver.ResolveForPty(shell + flags, rs);
        Assert.True(decision.UsePty, $"'{shell}{flags}' asks for an interactive shell; the shadow must not keep it in the session");
        Assert.Null(decision.ExpandedCommand);
        Assert.True(CommandAliasResolver.ShouldUsePty(shell + flags, rs));
    }

    [SkippableTheory]
    [InlineData(" -c \"echo hi\"")]
    [InlineData(" -lc \"echo hi\"")]
    [InlineData(" script.sh")]
    [InlineData(" --rcfile x")]
    public void ResolveForPty_ShadowedShell_ScriptOrOneShotStaysWithTheShadow(string args)
    {
        using var rs = CreateRunspace();
        var shell = HostShell(rs);
        Skip.If(shell is null, "no bash/sh/zsh executable on this host");
        Run(rs, $"Set-Alias -Name {shell} -Value Get-ChildItem -Force");

        Assert.False(CommandAliasResolver.ResolveForPty(shell + args, rs).UsePty,
            "a script or -c invocation is what the shadow serves; it must keep resolving there");
        Assert.False(CommandAliasResolver.ShouldUsePty(shell + args, rs));
    }

    [SkippableFact]
    public void ResolveForPty_ShadowedShellNameWithNoRealShell_StaysWithTheShadow()
    {
        using var rs = CreateRunspace();
        // `fish` stands in for a shell name the host does not have: only the shadow exists.
        Skip.If(HostShellNamed(rs, "fish"), "this host has fish");
        Run(rs, "Set-Alias -Name fish -Value Get-ChildItem -Force");

        Assert.False(CommandAliasResolver.ResolveForPty("fish", rs).UsePty);
    }

    private static bool HostShellNamed(System.Management.Automation.Runspaces.Runspace rs, string name)
    {
        using var ps = System.Management.Automation.PowerShell.Create();
        ps.Runspace = rs;
        ps.AddCommand("Get-Command").AddParameter("Name", name)
          .AddParameter("CommandType", System.Management.Automation.CommandTypes.Application)
          .AddParameter("ErrorAction", "SilentlyContinue");
        return ps.Invoke().Count > 0;
    }

    // A clear typed alone is a view action the GUI performs; anything more is the session's.
    [Theory]
    [InlineData("clear", true)]
    [InlineData(" CLS ", true)]
    [InlineData("Clear-Host", true)]
    [InlineData("clear -x", false)]
    [InlineData("clearly", false)]
    public void IsClearCommand_IsTheWholeStatement(string command, bool expected)
        => Assert.Equal(expected, CommandAliasResolver.IsClearCommand(command));
}
