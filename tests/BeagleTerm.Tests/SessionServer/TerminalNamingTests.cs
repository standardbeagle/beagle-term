using BeagleTerm.SessionServer;
using BeagleTerm.Tests.Helpers;
using Xunit;

namespace BeagleTerm.Tests.Sessions;

/// <summary>
/// The one rule for what a terminal is called (docs/design/terminal-names.md). Every surface shows this name, so its
/// precedence is the contract: the user's name, the agent's session title (live, else remembered for the
/// conversation), "&lt;agent&gt; · &lt;project&gt;", a short command, the shell.
/// </summary>
public class TerminalNamingTests
{
    private static TerminalNaming.Result Name(string? given = null, string? title = null, string? remembered = null,
        string? agent = null, string? project = null, string? folder = null, string command = "bash", string[]? args = null) =>
        TerminalNaming.Resolve(new TerminalNaming.Facts(given, title, remembered, agent, project, folder, command, args ?? []));

    [Fact]
    public void TheUsersName_LeadsOverEverything()
    {
        var n = Name(given: "release work", title: "Fix the login flow", agent: "claude", project: "beagle-term",
            command: "claude", args: ["--dangerously-skip-permissions", "-c"]);
        Assert.Equal(("release work", TerminalNaming.SourceUser), (n.Name, n.Source));
        Assert.Equal("claude --dangerously-skip-permissions -c", n.CommandLine);
    }

    [Fact]
    public void ACommandWithAWholePromptAsAnArgument_IsShortenedAsBefore_AndKeptWholeAsDetail()
    {
        var prompt = string.Join(' ', Enumerable.Repeat("read the notes", 500));
        var n = Name(command: "/usr/bin/mytool", args: ["--run", prompt, "--last"]);

        Assert.Equal(TerminalNaming.SourceCommand, n.Source);
        Assert.Equal("mytool --run \"read the notes read the notes rea…", n.Name);
        Assert.Equal($"/usr/bin/mytool --run \"{prompt}\" --last", n.CommandLine);
    }

    [Fact]
    public void ACommandLineTheCallerHas_IsUsedAsItIs()
    {
        var line = TerminalNaming.CommandLine("mytool", ["a b"]);
        var n = TerminalNaming.Resolve(new TerminalNaming.Facts(null, null, null, null, null, null, "mytool", ["a b"], CommandLine: line));
        Assert.Same(line, n.CommandLine);
        Assert.Equal("mytool \"a b\"", n.Name);
    }

    [Fact]
    public void AnAgentsSessionTitle_ComesNext()
    {
        var n = Name(title: "ok, deploy to the tablet once both land", agent: "claude", project: "beagle-term", command: "claude", args: ["-c"]);
        Assert.Equal(("ok, deploy to the tablet once both land", TerminalNaming.SourceTitle), (n.Name, n.Source));
    }

    [Theory]
    [InlineData("Claude Code")]          // Claude Code's resting title says only what it is
    [InlineData("claude")]
    [InlineData("/home/u/bin/claude")]   // a console's default title is its executable
    [InlineData("C:\\tools\\claude.exe")]
    [InlineData("✳ Claude Code")]
    public void ATitleThatNamesOnlyTheProgram_IsNotAName(string title)
    {
        var n = Name(title: title, agent: "claude", project: "beagle-term", command: "claude");
        Assert.Equal(("Claude Code · beagle-term", TerminalNaming.SourceAgent), (n.Name, n.Source));
    }

    [Fact]
    public void ARememberedTitle_NamesAResumedConversation_UntilTheAgentSetsANewOne()
    {
        var resumed = Name(title: "Claude Code", remembered: "Fix the login flow", agent: "claude", project: "beagle-term",
            command: "claude", args: ["--resume", "0b0f7d1e-1f2a-4c3b-9d4e-5f6a7b8c9d0e"]);
        Assert.Equal(("Fix the login flow", TerminalNaming.SourceTitle), (resumed.Name, resumed.Source));

        var retitled = Name(title: "Ship the naming PR", remembered: "Fix the login flow", agent: "claude", project: "beagle-term", command: "claude");
        Assert.Equal("Ship the naming PR", retitled.Name);
    }

    [Fact]
    public void AnAgentWithNoTitle_IsNamedByItsKindAndProject()
    {
        Assert.Equal("Claude Code · beagle-term", Name(agent: "claude", project: "beagle-term", command: "cdsp", args: ["-c"]).Name);
        Assert.Equal("Antigravity · beagle-term", Name(agent: "agy", project: "beagle-term", command: "agy").Name);
        Assert.Equal("Codex · scratch/notes", Name(agent: "codex", folder: "scratch/notes", command: "codex").Name);
        Assert.Equal("Claude Code", Name(agent: "claude", command: "claude").Name);
    }

    [Fact]
    public void AShellsOwnTitle_IsNeverAName()
    {
        // bash sets "user@host: ~/dir" itself: that is the shell's prompt chrome, not what the terminal is for.
        var n = Name(title: "beagle@buildhost2: ~/work", command: "bash");
        Assert.Equal(("bash", TerminalNaming.SourceShell), (n.Name, n.Source));
    }

    [Fact]
    public void AProgram_IsNamedByAShortCommand()
    {
        Assert.Equal(("node idle.js", TerminalNaming.SourceCommand), (Name(command: "/usr/bin/node", args: ["idle.js"]).Name, Name(command: "node", args: ["idle.js"]).Source));
        var longOne = Name(command: "python3", args: ["-m", "http.server", "8000", "--bind", "127.0.0.1", "--directory", "/srv/a/very/long/path"]);
        Assert.True(longOne.Name.Length <= TerminalNaming.MaxCommandChars);
        Assert.EndsWith("…", longOne.Name);
    }

    [Theory]
    [InlineData("pwsh", "PowerShell")]
    [InlineData("powershell.exe", "PowerShell")]
    [InlineData("/bin/zsh", "zsh")]
    [InlineData("cmd.exe", "Command Prompt")]
    public void AShell_IsNamedByWhatPeopleCallIt(string command, string expected)
    {
        Assert.Equal((expected, TerminalNaming.SourceShell), (Name(command: command).Name, Name(command: command).Source));
        Assert.Equal(expected, Name(command: command, args: ["-NoLogo"]).Name);
    }

    [Fact]
    public void APowerShellThatStaysOpen_OrRunsAnEncodedCommand_IsTheShell()
    {
        Assert.Equal("PowerShell", Name(command: "pwsh", args: ["-NoLogo", "-NoProfile", "-NoExit", "-EncodedCommand", new string('A', 400)]).Name);
        Assert.Equal("PowerShell", Name(command: "powershell.exe", args: ["-enc", "ZQBjAGgAbwA="]).Name);
        Assert.Equal("PowerShell", Name(command: "pwsh", args: ["-noexit", "-File", "setup.ps1"]).Name);
        Assert.Equal("pwsh -NoProfile -File build.ps1", Name(command: "pwsh", args: ["-NoProfile", "-File", "build.ps1"]).Name);
        Assert.Equal("pwsh -File build.ps1 -e", Name(command: "pwsh", args: ["-File", "build.ps1", "-e"]).Name);
        Assert.Equal("pwsh -ExecutionPolicy Bypass -File build.ps1", Name(command: "pwsh", args: ["-ExecutionPolicy", "Bypass", "-File", "build.ps1"]).Name);
    }

    [Theory]
    [InlineData("")]
    [InlineData("shell")]
    [InlineData("(shell)")]
    [InlineData("claude")]   // a pane named after the program it runs names nothing
    public void ASpawnFallback_IsNotAChosenName(string given)
    {
        var n = Name(given: given, agent: "claude", project: "beagle-term", command: "claude");
        Assert.Equal(TerminalNaming.SourceAgent, n.Source);
    }

    [Fact]
    public void ALongName_IsCapped()
    {
        var n = Name(title: new string('x', 200), agent: "claude", command: "claude");
        Assert.Equal(TerminalNaming.MaxNameChars, n.Name.Length);
    }
}

/// <summary>
/// Agent conversations' last titles, kept across a daemon restart (<see cref="TerminalNameMemory"/>): why a resumed
/// Claude session is named by its topic and not by <c>claude --resume …</c>.
/// </summary>
public class TerminalNameMemoryTests : IDisposable
{
    private readonly TestTempDir _temp = TestTempDir.Create("names");
    private string _dir => _temp.File("names");
    private string File => Path.Combine(_dir, "terminal-names.json");

    public void Dispose()
    {
        _temp.Dispose();
    }

    private const string Session = "0b0f7d1e-1f2a-4c3b-9d4e-5f6a7b8c9d0e";

    [Fact]
    public void ATitle_SurvivesANewDaemon()
    {
        var key = TerminalNameMemory.KeyOf(null, ["claude", "--resume", Session]);
        Assert.Equal("claude:" + Session, key);
        var memory = new TerminalNameMemory(File);
        memory.Remember(key, "Fix the login flow");
        Assert.True(memory.Flush(TestTimeouts.Hang));

        var next = new TerminalNameMemory(File);   // the next daemon reads it back
        Assert.Equal("Fix the login flow", next.TitleFor(key));
    }

    [Fact]
    public void TheConversation_IsReadFromTheResumeRecord_WhenTheArgvDoesNotNameIt()
    {
        // `claude -c` names no conversation; the SessionStart hook reports the real one (OSC 7577).
        var record = new ResumeCommand(["claude", "--dangerously-skip-permissions", "--resume", Session], "/w");
        Assert.Equal("claude:" + Session, TerminalNameMemory.KeyOf(record, ["claude", "-c"]));
        Assert.Null(TerminalNameMemory.KeyOf(null, ["claude", "-c"]));
        Assert.Equal("acp:abc", TerminalNameMemory.KeyOf(ResumeCommand.Agent(ResumeKinds.Acp, "abc", null), null));
    }

    [Fact]
    public void ItIsBounded_TheOldestGoesFirst()
    {
        var memory = new TerminalNameMemory(null);
        for (var i = 0; i <= TerminalNameMemory.MaxEntries; i++) memory.Remember($"claude:{i}", $"t{i}");
        Assert.Equal(TerminalNameMemory.MaxEntries, memory.Count);
        Assert.Null(memory.TitleFor("claude:0"));
        Assert.Equal($"t{TerminalNameMemory.MaxEntries}", memory.TitleFor($"claude:{TerminalNameMemory.MaxEntries}"));
    }

    [Fact]
    public void AnUnreadableFile_NamesNothing_AndBreaksNothing()
    {
        Directory.CreateDirectory(_dir);
        System.IO.File.WriteAllText(File, "{ not json");
        var memory = new TerminalNameMemory(File);
        Assert.Null(memory.TitleFor("claude:" + Session));
        memory.Remember("claude:" + Session, "after");
        Assert.True(memory.Flush(TestTimeouts.Hang));
        Assert.Equal("after", new TerminalNameMemory(File).TitleFor("claude:" + Session));
    }

    [Fact]
    public async Task AStalledWrite_HoldsNeitherTheCallerNorAReader()
    {
        // Remember runs on the activity tick and in process.* handlers, and used to fsync under the lock TitleFor
        // needs. A write that cannot finish (a disk another process saturates) must hold neither.
        var stalled = new ManualResetEventSlim(false);
        var entered = new ManualResetEventSlim(false);
        var memory = new TerminalNameMemory(File)
        {
            BeforeWriteForTests = () => { entered.Set(); stalled.Wait(TestTimeouts.Hang); },
        };
        try
        {
            memory.Remember("claude:a", "first");
            Assert.True(entered.Wait(TestTimeouts.Hang), "the save never started");

            var callers = Task.Run(() =>
            {
                memory.Remember("claude:a", "second");
                memory.Remember("claude:b", "other");
                return memory.TitleFor("claude:a");
            });
            var done = await Task.WhenAny(callers, Task.Delay(TimeSpan.FromSeconds(10)));
            Assert.True(done == callers, "Remember or TitleFor waited on a stalled write");
            Assert.Equal("second", await callers);
            Assert.False(stalled.IsSet);
        }
        finally
        {
            stalled.Set();
        }

        // The burst after the stall lands as one later write of the latest titles.
        Assert.True(memory.Flush(TestTimeouts.Hang));
        var next = new TerminalNameMemory(File);
        Assert.Equal("second", next.TitleFor("claude:a"));
        Assert.Equal("other", next.TitleFor("claude:b"));
    }
}
