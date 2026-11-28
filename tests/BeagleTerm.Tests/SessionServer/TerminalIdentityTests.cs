using BeagleTerm.SessionServer;
using Xunit;

namespace BeagleTerm.Tests.Sessions;

/// <summary>
/// Every PTY says the same thing about the terminal it runs in, from terminal-identity.json — the
/// file the frontend also answers XTVERSION from.
/// </summary>
public sealed class TerminalIdentityTests
{
    private static readonly TerminalIdentity.Spec Spec = new("BeagleTerm", "9.8.7", "xterm-256color", "truecolor", Hyperlinks: true);

    private static Dictionary<string, string> Env(params (string Key, string Value)[] vars)
    {
        var env = new Dictionary<string, string>();
        foreach (var (k, v) in vars) env[k] = v;
        return env;
    }

    [Fact]
    public void TheEmbeddedIdentity_IsTheFrontendsFile()
    {
        var file = Path.Combine(RepoRoot(), "src", "BeagleTerm.Frontend", "terminal-identity.json");
        using var doc = System.Text.Json.JsonDocument.Parse(File.ReadAllText(file));
        var root = doc.RootElement;
        var current = TerminalIdentity.Current;
        Assert.Equal(root.GetProperty("name").GetString(), current.Name);
        Assert.Equal(root.GetProperty("version").GetString(), current.Version);
        Assert.Equal(root.GetProperty("term").GetString(), current.Term);
        Assert.Equal(root.GetProperty("colorTerm").GetString(), current.ColorTerm);
        Assert.Equal(root.GetProperty("hyperlinks").GetBoolean(), current.Hyperlinks);
    }

    [Fact]
    public void APty_NamesTheTerminal_AndSaysItRendersHyperlinks()
    {
        var env = Env();
        TerminalIdentity.Apply(env, overlay: null, Spec);
        Assert.Equal("xterm-256color", env["TERM"]);
        Assert.Equal("truecolor", env["COLORTERM"]);
        Assert.Equal("BeagleTerm", env["TERM_PROGRAM"]);
        Assert.Equal("9.8.7", env["TERM_PROGRAM_VERSION"]);
        // Without it agy, seeing the tmux shim's TMUX, printed its sign-in URL raw and hard-wrapped.
        Assert.Equal("1", env[TerminalIdentity.ForceHyperlinkVar]);
    }

    [Fact]
    public void AnInheritedTerminalName_IsReplaced()
    {
        // A daemon started from another terminal's shell must not pass that terminal's name on.
        var env = Env(("TERM", "xterm-kitty"), ("TERM_PROGRAM", "vscode"), ("TERM_PROGRAM_VERSION", "1.95.0"));
        TerminalIdentity.Apply(env, overlay: new Dictionary<string, string?>(), Spec);
        Assert.Equal("xterm-256color", env["TERM"]);
        Assert.Equal("BeagleTerm", env["TERM_PROGRAM"]);
        Assert.Equal("9.8.7", env["TERM_PROGRAM_VERSION"]);
    }

    [Fact]
    public void ANameTheSessionSet_Stays()
    {
        var env = Env(("TERM_PROGRAM", "iTerm.app"), ("TERM_PROGRAM_VERSION", "3.5"));
        var overlay = new Dictionary<string, string?> { ["TERM_PROGRAM"] = "iTerm.app", ["TERM_PROGRAM_VERSION"] = "3.5" };
        TerminalIdentity.Apply(env, overlay, Spec);
        Assert.Equal("iTerm.app", env["TERM_PROGRAM"]);
        Assert.Equal("3.5", env["TERM_PROGRAM_VERSION"]);
    }

    [Fact]
    public void AHyperlinkChoiceTheUserMade_Stays()
    {
        var inherited = Env((TerminalIdentity.ForceHyperlinkVar, "0"));
        TerminalIdentity.Apply(inherited, null, Spec);
        Assert.Equal("0", inherited[TerminalIdentity.ForceHyperlinkVar]);

        // A tombstone on the session (ps.setEnvVar removed it) is a choice too.
        var session = Env();
        TerminalIdentity.Apply(session, new Dictionary<string, string?> { [TerminalIdentity.ForceHyperlinkVar] = null }, Spec);
        Assert.False(session.ContainsKey(TerminalIdentity.ForceHyperlinkVar));
    }

    [Fact]
    public void AnIdentityWithoutHyperlinks_DoesNotClaimThem()
    {
        var env = Env();
        TerminalIdentity.Apply(env, null, Spec with { Hyperlinks = false });
        Assert.False(env.ContainsKey(TerminalIdentity.ForceHyperlinkVar));
    }

    [Fact]
    public void PtyEnvironment_CarriesTheIdentity()
    {
        var env = PtyEnvironment.Build(80, 24, overlay: null,
            parent: new System.Collections.Hashtable { ["TERM_PROGRAM"] = "vscode", ["PATH"] = "/usr/bin" },
            autoSecrets: false);
        Assert.Equal(TerminalIdentity.Current.Name, env["TERM_PROGRAM"]);
        Assert.Equal(TerminalIdentity.Current.Version, env["TERM_PROGRAM_VERSION"]);
        Assert.Equal(TerminalIdentity.Current.Term, env["TERM"]);
    }

    private static string RepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "BeagleTerm.sln"))) dir = dir.Parent;
        return dir?.FullName ?? throw new InvalidOperationException("repo root not found");
    }
}
