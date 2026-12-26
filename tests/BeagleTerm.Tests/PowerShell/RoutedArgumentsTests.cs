using Xunit;
using BeagleTerm.PowerShell;

namespace BeagleTerm.Tests.PowerShell;

/// <summary>
/// The words typed after an alias or wrapper function reach the terminal it routes to, exactly as the
/// function would have received them in <c>$args</c>: <c>cdsp -c</c> must start
/// <c>claude --dangerously-skip-permissions -c</c> (continue the conversation), never a fresh one.
///
/// <para>
/// Each case goes through the console's real route (<see cref="CommandAliasResolver.ResolveForPty"/>
/// with a <see cref="LaunchContext"/>, as <c>sm.execRouted</c> asks it) and checks the argv the window
/// spawns, against a real program on disk: a stand-in "agent" the session's Get-Command resolves as an
/// application, the way it resolves <c>claude</c> on a host.
/// </para>
/// </summary>
// A host given PSBASH_HOME writes it into the process, where every other host built meanwhile reads it.
[Collection("ProcessEnvironment")]
public sealed class RoutedArgumentsTests : IDisposable
{
    private readonly TestTempDir _dirTmp = TestTempDir.Create("routed-args");
    private string _dir => _dirTmp.Path;
    private readonly string _agent;

    public RoutedArgumentsTests()
    {
        Directory.CreateDirectory(_dir);
        if (OperatingSystem.IsWindows())
        {
            // Forward slashes: the path is written into bash text (an alias body), where a backslash escapes.
            _agent = Path.Combine(_dir, "fake-agent.cmd").Replace('\\', '/');
            File.WriteAllText(_agent, "@exit /b 0\r\n");
        }
        else
        {
            _agent = Path.Combine(_dir, "fake-agent");
            File.WriteAllText(_agent, "#!/bin/sh\nexit 0\n");
            File.SetUnixFileMode(_agent, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute
                | UnixFileMode.GroupRead | UnixFileMode.GroupExecute | UnixFileMode.OtherRead | UnixFileMode.OtherExecute);
        }
    }

    public void Dispose()
    {
        _dirTmp.Dispose();
    }

    private static LaunchContext Launch() => new(_ => null, "/w", "/home/u");

    private PowerShellHost HostWithShellAlias(string name, string body) => Host(new Dictionary<string, string> { [name] = body });

    // PSBASH_HOME points at the temp directory, so the developer's own ~/.psbashrc is not read.
    private PowerShellHost Host(IReadOnlyDictionary<string, string>? shellAliases = null)
        => new("routed-args",
            environmentVariables: new Dictionary<string, string> { ["PSBASH_HOME"] = _dir },
            shellAliases: shellAliases);

    private static void Run(System.Management.Automation.Runspaces.Runspace rs, string script)
    {
        using var ps = System.Management.Automation.PowerShell.Create();
        ps.Runspace = rs;
        ps.AddScript(script);
        ps.Invoke();
        Assert.False(ps.HadErrors, string.Join("; ", ps.Streams.Error));
    }

    private static string Pwsh(string s) => "'" + s.Replace("'", "''") + "'";

    // The hub's own shape: `alias cdsp='claude --dangerously-skip-permissions'` in ~/.bashrc, imported
    // into the session as a ps-bash alias (whose function reads $args).
    [Fact]
    public void ShellAlias_WithAFlagAfterIt_RoutesToTheTerminalWithTheFlag()
    {
        using var host = HostWithShellAlias("cdsp", $"{_agent} --dangerously-skip-permissions");

        var decision = CommandAliasResolver.ResolveForPty("cdsp -c", host.GetRunspace(), Launch());

        Assert.True(decision.UsePty);
        Assert.Equal(new[] { _agent, "--dangerously-skip-permissions", "-c" }, decision.Argv);
        Assert.EndsWith("--dangerously-skip-permissions -c", decision.ExpandedCommand);
    }

    [Fact]
    public void ShellAlias_QuotedArguments_ArriveAsOneWordEach()
    {
        using var host = HostWithShellAlias("cdsp", $"{_agent} --dangerously-skip-permissions");

        var decision = CommandAliasResolver.ResolveForPty("cdsp -c 'fix the build' \"then test it\" plain",
            host.GetRunspace(), Launch());

        Assert.True(decision.UsePty);
        Assert.Equal(new[] { _agent, "--dangerously-skip-permissions", "-c", "fix the build", "then test it", "plain" },
            decision.Argv);
    }

    // A PowerShell profile function that forwards its arguments, in each of the ways one is written.
    // The program is named by path, as a profile often does: the terminal must start THAT file, not
    // whatever PATH holds under its file name.
    [Theory]
    [InlineData("& {0} --dangerously-skip-permissions @args")]
    [InlineData("& {0} --dangerously-skip-permissions $args")]
    public void WrapperFunction_WithArguments_ForwardsThemAfterItsPinnedFlags(string body)
    {
        using var host = Host();
        var rs = host.GetRunspace();
        Run(rs, "function global:cdspfn { " + string.Format(body, Pwsh(_agent)) + " }");

        var decision = CommandAliasResolver.ResolveForPty("cdspfn -c --model opus", rs, Launch());

        Assert.True(decision.UsePty);
        Assert.Equal(new[] { _agent, "--dangerously-skip-permissions", "-c", "--model", "opus" }, decision.Argv);
    }

    [Fact]
    public void WrapperFunction_QuotedArguments_ArriveAsOneWordEach()
    {
        using var host = Host();
        var rs = host.GetRunspace();
        Run(rs, $"function global:cdspfn {{ & {Pwsh(_agent)} --dangerously-skip-permissions @args }}");

        var decision = CommandAliasResolver.ResolveForPty("cdspfn -c 'two words' \"and three more\"", rs, Launch());

        Assert.Equal(new[] { _agent, "--dangerously-skip-permissions", "-c", "two words", "and three more" },
            decision.Argv);
    }

    // Set-Alias carries no arguments of its own; the typed ones still go to the program.
    [Fact]
    public void PowerShellAlias_WithArguments_ForwardsThem()
    {
        using var host = Host();
        var rs = host.GetRunspace();
        Run(rs, $"Set-Alias -Name agentalias -Value {Pwsh(_agent)} -Scope Global");

        var decision = CommandAliasResolver.ResolveForPty("agentalias -c 'a b'", rs, Launch());

        Assert.True(decision.UsePty);
        Assert.Equal(new[] { _agent, "-c", "a b" }, decision.Argv);
    }

    // The launch a restart replays is the same expansion as the prompt's route.
    [Fact]
    public void ResolveLaunch_ForTheSameLine_IsTheRoutedArgv()
    {
        using var host = HostWithShellAlias("cdsp", $"{_agent} --dangerously-skip-permissions");
        var rs = host.GetRunspace();

        Assert.Equal(CommandAliasResolver.ResolveForPty("cdsp -c 'x y'", rs, Launch()).Argv,
            CommandAliasResolver.ResolveLaunch("cdsp -c 'x y'", rs, Launch()));
    }
}
