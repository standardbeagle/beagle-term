using Xunit;
using BeagleTerm.PowerShell;

namespace BeagleTerm.Tests.PowerShell;

/// <summary>
/// The argv a terminal starts from a typed line. A PTY execs its program with no shell in between,
/// so before this `vim ~/notes.md` opened a file named `~/notes.md` and `less $LOGFILE` opened
/// `$LOGFILE`. Quoting must mean what bash says it means; anything only a shell can do is null.
/// </summary>
public class BashWordExpansionTests
{
    private static LaunchContext Ctx(string cwd = "/nowhere", params (string Name, string Value)[] env)
    {
        var vars = env.ToDictionary(e => e.Name, e => e.Value);
        return new LaunchContext(n => vars.TryGetValue(n, out var v) ? v : null, cwd, "/home/u");
    }

    [Theory]
    [InlineData("vim ~/notes.md", new[] { "vim", "/home/u/notes.md" })]
    [InlineData("vim ~", new[] { "vim", "/home/u" })]
    [InlineData("vim ~/\"a b\"", new[] { "vim", "/home/u/a b" })]
    [InlineData("vim ~/d/*.none", new[] { "vim", "/home/u/d/*.none" })]
    [InlineData("vim ~no-such-user-7f3a/x", new[] { "vim", "~no-such-user-7f3a/x" })]
    [InlineData("vim a~b", new[] { "vim", "a~b" })]
    [InlineData("vim '~/a b'", new[] { "vim", "~/a b" })]
    [InlineData("vim \"~/a\"", new[] { "vim", "~/a" })]
    [InlineData("vim a\\ b", new[] { "vim", "a b" })]
    [InlineData("claude --append-system-prompt 'be terse'", new[] { "claude", "--append-system-prompt", "be terse" })]
    public void Tilde_And_Quoting_FollowBash(string line, string[] expected)
        => Assert.Equal(expected, BashWordExpansion.ExpandLine(line, Ctx()));

    // `~name` is that account's home, as in bash. Windows has no such lookup: the word stays as typed.
    [Fact]
    public void ANamedAccountsTilde_IsItsHome_AsInBash()
    {
        var home = OperatingSystem.IsWindows() ? "~root"
            : Environment.UserName == "root" ? "/home/u"
            : File.ReadLines("/etc/passwd").First(l => l.StartsWith("root:", StringComparison.Ordinal)).Split(':')[5];
        Assert.Equal(new[] { "vim", home + "/x" }, BashWordExpansion.ExpandLine("vim ~root/x", Ctx()));
    }

    [Fact]
    public void Variables_SplitUnquoted_AndStayWholeQuoted()
    {
        var ctx = Ctx(env: ("LOG", "/var/log/a b"));
        Assert.Equal(new[] { "less", "/var/log/a", "b" }, BashWordExpansion.ExpandLine("less $LOG", ctx));
        Assert.Equal(new[] { "less", "/var/log/a b" }, BashWordExpansion.ExpandLine("less \"$LOG\"", ctx));
        Assert.Equal(new[] { "less", "/var/log/a b" }, BashWordExpansion.ExpandLine("less \"${LOG}\"", ctx));
        Assert.Equal(new[] { "less", "$LOG" }, BashWordExpansion.ExpandLine("less '$LOG'", ctx));
    }

    [Fact]
    public void AnUnsetVariable_IsNoWord_AndAloneLeavesNoProgram()
    {
        Assert.Equal(new[] { "htop" }, BashWordExpansion.ExpandLine("htop $UNSET_X", Ctx()));
        Assert.Equal(new[] { "htop", "" }, BashWordExpansion.ExpandLine("htop \"$UNSET_X\"", Ctx()));
        Assert.Null(BashWordExpansion.ExpandLine("$UNSET_X", Ctx()));
    }

    // A PTY has no shell to apply `NAME=value`, so it is an `env` prefix — the pinned environment
    // travels in the argv, never as a copy of the session's (which would put secrets in the record).
    [Fact]
    public void LeadingAssignments_BecomeAnEnvPrefix_ExpandedButNotSplit()
    {
        var argv = BashWordExpansion.ExpandLine("A=1 B=$HOME_DIR claude -c", Ctx(env: ("HOME_DIR", "/h/x y")));
        Assert.Equal(new[] { "env", "A=1", "B=/h/x y", "claude", "-c" }, argv);
    }

    [Fact]
    public void AnsiCQuoting_DecodesItsCommonEscapes()
        => Assert.Equal(new[] { "printf", "a\tb" }, BashWordExpansion.ExpandLine("printf $'a\\tb'", Ctx()));

    [Theory]
    [InlineData("vim $(ls)")]
    [InlineData("echo $((1+2))")]
    [InlineData("echo {a,b}")]
    [InlineData("echo ${X:-default}")]
    [InlineData("echo $1")]
    [InlineData("ls > out.txt")]
    [InlineData("ls | less")]
    [InlineData("a && b")]
    public void AnythingOnlyAShellCanDo_IsNull(string line)
        => Assert.Null(BashWordExpansion.ExpandLine(line, Ctx()));

    [Fact]
    public void Globs_MatchInTheStartDirectory_SortedAndSkippingDotfiles()
    {
        var dir = Path.Combine(Path.GetTempPath(), "beagle-glob-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(dir, "sub"));
        try
        {
            foreach (var f in new[] { "b.md", "a.md", ".hidden.md", "c.txt", "sub/d.md" })
                File.WriteAllText(Path.Combine(dir, f), "");
            var ctx = Ctx(dir);

            Assert.Equal(new[] { "vim", "a.md", "b.md" }, BashWordExpansion.ExpandLine("vim *.md", ctx));
            Assert.Equal(new[] { "vim", "sub/d.md" }, BashWordExpansion.ExpandLine("vim */*.md", ctx));
            Assert.Equal(new[] { "vim", ".hidden.md" }, BashWordExpansion.ExpandLine("vim .*.md", ctx));
            Assert.Equal(new[] { "vim", "a.md", "b.md" }, BashWordExpansion.ExpandLine("vim [ab].md", ctx));
            // Quoted: literal. No match: passed through, as bash does without nullglob.
            Assert.Equal(new[] { "vim", "*.md" }, BashWordExpansion.ExpandLine("vim '*.md'", ctx));
            Assert.Equal(new[] { "vim", "*.nope" }, BashWordExpansion.ExpandLine("vim *.nope", ctx));
        }
        finally { try { Directory.Delete(dir, true); } catch { } }
    }
}
