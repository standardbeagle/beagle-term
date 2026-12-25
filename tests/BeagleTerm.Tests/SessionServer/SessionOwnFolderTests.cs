using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.RegularExpressions;
using BeagleTerm.PowerShell;
using BeagleTerm.Pty.Transport;
using BeagleTerm.Tests.Helpers;
using BeagleTerm.Tests.Integration;
using BeagleTerm.Utilities;
using Xunit;

namespace BeagleTerm.Tests.Sessions;

/// <summary>
/// Many PowerShell sessions share the daemon's process, and the process has one current folder and one environment.
/// A bash line works in its own SESSION's folder all the same: two projects with folders of the same name, a session
/// in each, driven over the daemon's own protocol. Serial, because the tests look at the process's folder, which is
/// shared with every other test too.
/// </summary>
[Trait("Category", "Integration")]
[Collection("ProcessEnvironment")]
public sealed class SessionOwnFolderTests : IAsyncLifetime
{
    private readonly string _root = TestTemp.CreateSubdirectory("own-folder-").FullName;
    private readonly ConcurrentDictionary<string, ConcurrentQueue<string>> _said = new();
    private readonly ConcurrentDictionary<string, TaskCompletionSource> _done = new();
    private readonly string _processFolder = Environment.CurrentDirectory;
    private InProcessSessionServer _server = null!;
    private ISessionBridge _bridge = null!;
    private string _a = "", _b = "", _sa = "", _sb = "";

    public async Task InitializeAsync()
    {
        _a = Directory.CreateDirectory(Path.Combine(_root, "proj-a")).FullName;
        _b = Directory.CreateDirectory(Path.Combine(_root, "proj-b")).FullName;
        foreach (var project in new[] { _a, _b }) Directory.CreateDirectory(Path.Combine(project, "build", "deep"));
        Directory.CreateDirectory(Path.Combine(_a, "only-a"));
        Directory.CreateDirectory(Path.Combine(_b, "only-b"));

        (_server, _bridge) = await InProcessSessionServer.CreateAsync();
        _bridge.NotificationReceived += (_, e) =>
        {
            if (e.Params is not { } p || !p.TryGetProperty("executionId", out var x) || x.GetString() is not { } id) return;
            if (e.Method == "sm.complete") Done(id).TrySetResult();
            else _said.GetOrAdd(id, _ => new()).Enqueue(e.Method + " " + p.GetRawText());
        };
        _sa = await Connect("own-folder-a");
        _sb = await Connect("own-folder-b");
    }

    public async Task DisposeAsync()
    {
        await _server.DisposeAsync();
        Environment.CurrentDirectory = _processFolder;
        try { Directory.Delete(_root, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    private TaskCompletionSource Done(string id) =>
        _done.GetOrAdd(id, _ => new(TaskCreationOptions.RunContinuationsAsynchronously));

    private async Task<string> Connect(string key)
    {
        var r = await _bridge.SendRequestAsync("sm.connect", new { connectionKind = "local", sessionKey = key });
        Assert.False(r.IsError, r.Error?.Message);
        return r.Result!.Value.GetProperty("sessionManagerId").GetString()!;
    }

    /// <summary>Runs one bash line; everything the client was told about it, up to its completion.</summary>
    private async Task<string> Bash(string session, string command, string? cwd = null, bool bashMode = true)
    {
        var id = await Start(session, command, cwd, bashMode);
        await Done(id).Task.WaitAsync(TestTimeouts.Hang);
        return _said.TryGetValue(id, out var said) ? string.Join("\n", said) : "";
    }

    private Task<string> PowerShell(string session, string command) => Bash(session, command, bashMode: false);

    /// <summary>Starts a line; its execution id.</summary>
    private async Task<string> Start(string session, string command, string? cwd = null, bool bashMode = true)
    {
        var r = await _bridge.SendRequestAsync("sm.exec", new { command, sessionId = session, bashMode, cwd });
        Assert.False(r.IsError, r.Error?.Message);
        return r.Result!.Value.GetProperty("executionId").GetString()!;
    }

    private async Task Cancel(string session, string executionId)
    {
        var r = await _bridge.SendRequestAsync("sm.cancel", new { sessionId = session, executionId });
        Assert.False(r.IsError, r.Error?.Message);
        await Done(executionId).Task.WaitAsync(TestTimeouts.Hang);
    }

    private static async Task Until(Func<bool> condition)
    {
        using var hang = new CancellationTokenSource(TestTimeouts.Hang);
        while (!condition()) await Task.Delay(20, hang.Token);
    }

    private static bool ProcessIsOut => Environment.CurrentDirectory == LaunchDirectory.ForDaemon();

    /// <summary>
    /// The process is in no user's folder and keeps no PWD, so the folder can be renamed and deleted: Windows refuses
    /// both for a process's current folder, and the first assertion says the same on every system. It refuses them, too,
    /// while any program has something in the folder open: see <see cref="Change"/>.
    /// </summary>
    private static void AssertFree(string folder)
    {
        Assert.Equal(LaunchDirectory.ForDaemon(), Environment.CurrentDirectory);
        Assert.Null(Environment.GetEnvironmentVariable("PWD"));
        Assert.Null(Environment.GetEnvironmentVariable("OLDPWD"));
        var renamed = folder + "-renamed";
        Change(folder, () => Directory.Move(folder, renamed));
        Change(renamed, () => Directory.Delete(renamed, recursive: true));
    }

    /// <summary>
    /// Runs <paramref name="change"/>, which renames or deletes <paramref name="folder"/>. A virus scanner opens what was
    /// just written, and Windows refuses until it lets go: that is waited out (<see cref="HeldRename"/>). A refusal while
    /// this process or another of this user's, such as a child of a session, has something in the folder open fails at once,
    /// unless that ends before it is looked for.
    /// </summary>
    private static void Change(string folder, Action change, Action<TimeSpan>? sleep = null) => HeldRename.Run(() =>
    {
        try { change(); }
        catch (Exception ex) when (OperatingSystem.IsWindows() && HeldRename.MayPass(ex))
        {
            var holders = OwnHolders(folder, ex);
            Assert.True(holders.Length == 0, $"{ex.Message} Held by: {holders}"); // not an IOException: not tried again
            throw;
        }
    }, sleep);

    /// <summary>
    /// This user's processes that have <paramref name="folder"/> or something below it open, "" for none; a scanner runs
    /// as another user and is not among them. ps-bash's own scan, there once a session has run a line. Not Windows'
    /// Restart Manager, which answers nobody in a service's logon, such as a CI runner's.
    /// </summary>
    private static string OwnHolders(string folder, Exception refusal)
    {
        var find = AppDomain.CurrentDomain.GetAssemblies()
            .Select(a => a.GetType("PsBash.Cmdlets.WindowsHandleScan", throwOnError: false)).FirstOrDefault(t => t is not null)
            ?.GetMethod("Find") ?? throw new InvalidOperationException("ps-bash's WindowsHandleScan.Find is not there", refusal);
        var holders = find.Invoke(null, [new[] { folder }]) as System.Collections.IEnumerable
            ?? throw new InvalidOperationException("the open files could not be read", refusal);
        return string.Join(", ", holders.Cast<object>());
    }

    /// <summary>Whether the line named exactly this folder, and nothing of the other project.</summary>
    private static bool Names(string said, string folder)
    {
        var shown = folder.Replace('\\', '/');
        var other = shown.Contains("proj-a") ? "proj-b" : "proj-a";
        return Regex.IsMatch(said, Regex.Escape(shown) + "(?![/A-Za-z0-9_-])") && !said.Contains(other);
    }

    private static void AssertNames(string folder, string said) =>
        Assert.True(Names(said, folder), $"expected {folder}, was told: {said}");

    private string A(params string[] below) => Path.Combine([_a, .. below]);
    private string B(params string[] below) => Path.Combine([_b, .. below]);

    /// <summary>Each session enters its own project, B last: the process's folder and variables are B's afterwards.</summary>
    private async Task EnterBoth(bool byTheWindow = false)
    {
        foreach (var (session, folder) in new[] { (_sa, _a), (_sb, _b) })
        {
            if (byTheWindow)
            {
                await Bash(session, "echo here", cwd: folder);
                continue;
            }
            await Bash(session, $"cd '{folder}'");
            await Bash(session, "cd . && pwd");
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ARelativeCd_StartsFromTheSessionsOwnFolder(bool byTheWindow)
    {
        await EnterBoth(byTheWindow);
        AssertNames(A("build"), await Bash(_sa, "(cd build && pwd)"));
        AssertNames(_a, await Bash(_sa, "pwd"));

        await EnterBoth(byTheWindow);
        AssertNames(A("build"), await Bash(_sa, "cd build && pwd"));
        await Bash(_sb, $"cd '{B("build")}' && pwd");
        AssertNames(A("build", "deep"), await Bash(_sa, "cd deep && pwd"));
        await Bash(_sb, $"cd '{B("build")}' && pwd");
        AssertNames(A("build"), await Bash(_sa, "cd .. && pwd"));
        await Bash(_sb, $"cd '{_b}'");
        await Bash(_sa, "cd ..");
        AssertNames(_a, await Bash(_sa, "pwd"));
    }

    [Fact]
    public async Task AFolderOnlyOneProjectHas_IsFoundThereAndOnlyThere()
    {
        await EnterBoth();
        AssertNames(A("only-a"), await Bash(_sa, "cd only-a && pwd"));

        await EnterBoth();
        var said = await Bash(_sa, "cd only-b && pwd");
        Assert.Contains("No such file or directory", said);
        AssertNames(_a, await Bash(_sa, "pwd"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Pwd_IsTheSessionsOwn(bool byTheWindow)
    {
        await EnterBoth(byTheWindow);
        AssertNames(_a, await Bash(_sa, "echo \"$PWD\""));
        AssertNames(_b, await Bash(_sb, "echo \"$PWD\""));

        // A lone cd is not transpiled: it is the session's own `cd` (the smart cd).
        await Bash(_sa, "cd build");
        await Bash(_sb, "cd only-b");
        AssertNames(A("build"), await Bash(_sa, "echo \"$PWD\""));
        AssertNames(A("build"), await Bash(_sa, "pwd"));
        AssertNames(B("only-b"), await Bash(_sb, "echo \"$PWD\""));
    }

    [Fact]
    public async Task Pwd_FollowsAFolderSetByTheWindow_AfterACd()
    {
        await EnterBoth();
        AssertNames(A("build"), await Bash(_sa, "pwd", cwd: A("build")));
        AssertNames(A("build"), await Bash(_sa, "echo \"$PWD\""));
        AssertNames(A("build", "deep"), await Bash(_sa, "cd deep && pwd"));
    }

    [Fact]
    public async Task CdDash_GoesToTheSessionsOwnPreviousFolder()
    {
        await EnterBoth();
        await Bash(_sa, "cd build");
        await Bash(_sb, "cd build && cd deep && pwd");
        AssertNames(_a, await Bash(_sa, "echo \"$OLDPWD\""));
        AssertNames(_a, await Bash(_sa, "cd - && pwd"));
        await Bash(_sb, "cd - && pwd");
        AssertNames(A("build"), await Bash(_sa, "cd - && pwd"));
        await Bash(_sa, "cd -");
        AssertNames(_a, await Bash(_sa, "pwd"));
    }

    [Fact]
    public async Task ASubshellsCd_IsNotThePreviousFolderOfTheNextLine()
    {
        await EnterBoth();
        await Bash(_sa, "cd only-a && cd ../build && pwd");
        AssertNames(A("only-a"), await Bash(_sa, "(cd deep && ls) >/dev/null; echo \"$OLDPWD\""));
        await Bash(_sa, "(cd deep; cd ..; pwd)");
        AssertNames(A("build"), await Bash(_sa, "echo \"$PWD\""));
        AssertNames(A("only-a"), await Bash(_sa, "cd - && pwd"));
    }

    [Fact]
    public async Task OldPwd_SurvivesNestedSubshells_AndACdToHere()
    {
        await EnterBoth();
        await Bash(_sa, "cd only-a && cd ../build && pwd");
        // Inside the outer subshell, the inner one's end brings back the outer's; after both, the session's own.
        AssertNames(A("build"), await Bash(_sa, "(cd deep; (cd ../../only-a; ls); echo \"$OLDPWD\")"));
        AssertNames(A("only-a"), await Bash(_sa, "echo \"$OLDPWD\""));
        AssertNames(A("only-a"), await Bash(_sa, "(cd deep; (cd ../../only-a; ls)) >/dev/null; echo \"$OLDPWD\""));

        // `cd .` makes the folder its own previous one, and a subshell after it does not undo that.
        AssertNames(A("build"), await Bash(_sa, "cd .; (cd deep; ls) >/dev/null; echo \"$OLDPWD\""));
        AssertNames(A("build"), await Bash(_sa, "echo \"$OLDPWD\""));
    }

    [Fact]
    public async Task ASessionThatNeverMoved_HasNoPreviousFolder()
    {
        await EnterBoth();
        var fresh = await Connect("own-folder-fresh");
        Assert.Contains("old==end", await Bash(fresh, "echo \"old=$OLDPWD=end\""));
    }

    [Fact]
    public async Task Pushd_StartsFromTheSessionsOwnFolder_AndPwdFollowsOnTheSameLine()
    {
        await EnterBoth();
        AssertNames(A("only-a"), await Bash(_sa, "pushd only-a >/dev/null && pwd"));
        await Bash(_sb, "echo here");
        AssertNames(_a, await Bash(_sa, "popd >/dev/null && echo \"$PWD\""));
        await Bash(_sb, "echo here");
        AssertNames(A("build"), await Bash(_sa, "pushd build >/dev/null && echo \"$PWD\""));
        AssertNames(_a, await Bash(_sa, "echo \"$OLDPWD\""));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ARelativeRedirect_WritesInTheSessionsOwnFolder_WhenSessionsTakeTurns(bool byTheWindow)
    {
        await EnterBoth(byTheWindow);
        for (var round = 0; round < 3; round++)
        {
            foreach (var (session, who) in new[] { (_sa, "a"), (_sb, "b") })
            {
                await Bash(session, $"echo from-{who} > out-{round}.txt");
                await Bash(session, $"echo from-{who} >> added.txt");
                await Bash(session, $"cat missing-{who} 2> err-{round}.txt");
                await Bash(session, $"name=var-{round}.txt; echo from-{who} > \"$name\"");
            }
        }

        var expected = new[] { "added.txt" }
            .Concat(Enumerable.Range(0, 3).SelectMany(r => new[] { $"err-{r}.txt", $"out-{r}.txt", $"var-{r}.txt" }))
            .Order(StringComparer.Ordinal).ToArray();
        foreach (var (folder, who) in new[] { (_a, "a"), (_b, "b") })
        {
            Assert.Equal(expected, Directory.GetFiles(folder).Select(Path.GetFileName).Order(StringComparer.Ordinal));
            Assert.Equal(3, File.ReadAllLines(Path.Combine(folder, "added.txt")).Count(l => l == $"from-{who}"));
            Assert.Equal($"from-{who}", File.ReadAllText(Path.Combine(folder, "out-2.txt")).Trim());
            Assert.Contains($"missing-{who}", File.ReadAllText(Path.Combine(folder, "err-2.txt")));
        }
    }

    [Fact]
    public async Task AFunctionDefinedEarlier_WorksInTheSessionsOwnFolder()
    {
        // Calling it is a line with nothing of ps-bash's in it.
        await EnterBoth();
        await Bash(_sa, "save() { echo from-a > saved.txt; cd build; pwd; }; echo defined");
        await Bash(_sb, "echo here");
        AssertNames(A("build"), await Bash(_sa, "save"));
        Assert.True(File.Exists(A("saved.txt")));
        Assert.False(File.Exists(B("saved.txt")));
    }

    [Fact]
    public async Task BothSessionsAtOnce_EachStaysInItsOwnProject()
    {
        await EnterBoth();
        var misses = new ConcurrentQueue<string>();

        async Task Work(string session, string project)
        {
            for (var round = 0; round < 25; round++)
            {
                foreach (var (line, folder) in new[]
                {
                    ("cd build && pwd", Path.Combine(project, "build")),
                    ("echo \"$PWD\"", Path.Combine(project, "build")),
                    ("(cd deep && pwd)", Path.Combine(project, "build", "deep")),
                    ("cd .. && echo \"$PWD\"", project),
                    ("cd - && pwd", Path.Combine(project, "build")),
                    ("cd .. && pwd", project),
                })
                {
                    var said = await Bash(session, line);
                    if (!Names(said, folder)) misses.Enqueue($"{Path.GetFileName(project)} round {round}, {line}: {said}");
                }
            }
        }

        await Task.WhenAll(Work(_sa, _a), Work(_sb, _b));

        Assert.True(misses.IsEmpty, $"{misses.Count} of 300 lines were in another folder; the first: {misses.FirstOrDefault()}");
    }

    /// <summary>
    /// Runs <paramref name="rest"/> in A after B has moved the process since A's line began: A's line says it is running
    /// and waits, B runs a line of its own, then A goes on. With <paramref name="bStillRuns"/> B's line runs until A's
    /// has ended, else it has ended before A goes on.
    /// </summary>
    private async Task<string> InAOnceBHasMoved(string rest, bool bStillRuns = false)
    {
        await EnterBoth();
        var mark = Guid.NewGuid().ToString("N");
        string At(string name) => Path.Combine(_root, name + "-" + mark);
        string Wait(string at) => $"while [ ! -e '{At(at)}' ]; do sleep 0.05; done";
        var a = Bash(_sa, $"echo x > '{At("a-runs")}'; {Wait("a-go")}; {rest}");
        await Until(() => File.Exists(At("a-runs")));

        var b = Bash(_sb, $"cd '{_b}' && pwd && echo x > '{At("b-runs")}'" + (bStillRuns ? $"; {Wait("b-go")}; echo from-b > b-own.txt" : ""));
        if (bStillRuns)
        {
            await Until(() => File.Exists(At("b-runs")));
            Assert.Equal(_b, Environment.CurrentDirectory); // what A does next is done while the process is B's
        }
        else AssertNames(_b, await b);

        File.WriteAllText(At("a-go"), "");
        var said = await a;
        File.WriteAllText(At("b-go"), "");
        await b;
        return said;
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task WhenLinesOverlap_CdAndPwdAreStillTheSessionsOwn(bool bStillRuns)
    {
        AssertNames(A("build"), await InAOnceBHasMoved("cd build && pwd", bStillRuns));
        AssertNames(A("only-a"), await InAOnceBHasMoved("cd only-a && echo \"$PWD\"", bStillRuns));
        AssertNames(_a, await InAOnceBHasMoved("echo \"$PWD\"", bStillRuns));
        AssertNames(_a, await InAOnceBHasMoved("cd build; cd ..; pwd", bStillRuns));
    }

    /// <summary>A bash file that ps-bash transpiles itself while the line runs, with a relative cd in it.</summary>
    private string SourcedCd()
    {
        var script = Path.Combine(_root, "go.sh").Replace('\\', '/');
        File.WriteAllText(script, "cd build\npwd\n");
        return $"source '{script}'";
    }

    [Fact]
    public async Task OnceTheOtherLineHasEnded_TheProcessIsBackWithTheLineThatStillRuns()
    {
        await InAOnceBHasMoved("echo from-a > late.txt");
        Assert.True(File.Exists(A("late.txt")));
        Assert.False(File.Exists(B("late.txt")));
        AssertNames(A("only-a"), await InAOnceBHasMoved("pushd only-a >/dev/null; pwd"));
        AssertNames(A("build"), await Bash(_sa, SourcedCd(), cwd: _a));
        AssertNames(A("build"), await InAOnceBHasMoved(SourcedCd()));
        AssertFree(_a);
        AssertFree(_b);
    }

    /// <summary>
    /// Every relative name is the session's own while another session's line holds the process: ps-bash up to 0.15.13
    /// opened redirect targets, looked for pushd's folder and started a sourced file's cd by the process's folder.
    /// </summary>
    [Theory]
    [InlineData("echo from-a > new.txt", "new.txt", "from-a")]
    [InlineData("name=new.txt; echo from-a > \"$name\"", "new.txt", "from-a")]
    [InlineData("echo from-a >> both.txt", "both.txt", "own-a|from-a")]
    [InlineData("cat missing-a 2> new.txt", "new.txt", "missing-a")]
    [InlineData("cat < both.txt > new.txt", "new.txt", "own-a")]
    [InlineData("while read -r l; do echo \"got $l\"; done < both.txt > new.txt", "new.txt", "got own-a")]
    [InlineData("exec 3> new.txt; echo from-a >&3; exec 3>&-", "new.txt", "from-a")]
    [InlineData("(echo from-a > new.txt)", "new.txt", "from-a")]
    public async Task WhileAnotherLineHoldsTheProcess_ARedirectIsInTheSessionsOwnFolder(string line, string file, string holds)
    {
        File.WriteAllText(A("both.txt"), "own-a\n");
        File.WriteAllText(B("both.txt"), "own-b\n");

        await InAOnceBHasMoved(line, bStillRuns: true);

        var text = File.ReadAllText(A(file));
        Assert.All(holds.Split('|'), part => Assert.Contains(part, text));
        Assert.DoesNotContain("own-b", text);
        Assert.Equal("own-b\n", File.ReadAllText(B("both.txt")));
        Assert.Equal(["b-own.txt", "both.txt"], Directory.GetFiles(_b).Select(Path.GetFileName).Order(StringComparer.Ordinal));
        AssertFree(_a);
        AssertFree(_b);
    }

    [Fact]
    public async Task WhileAnotherLineHoldsTheProcess_PushdAndASourcedCdStartFromTheSessionsOwnFolder()
    {
        AssertNames(A("only-a"), await InAOnceBHasMoved("pushd only-a >/dev/null; pwd", bStillRuns: true));
        AssertNames(_a, await InAOnceBHasMoved("pushd only-a >/dev/null; popd >/dev/null; pwd", bStillRuns: true));
        Assert.Contains("No such file or directory", await InAOnceBHasMoved("pushd only-b; pwd", bStillRuns: true));
        AssertNames(_a, await Bash(_sa, "pwd")); // refused, not moved somewhere else

        AssertNames(A("build"), await InAOnceBHasMoved(SourcedCd(), bStillRuns: true));
        AssertFree(_a);
        AssertFree(_b);
    }

    [Theory]
    [InlineData("cd ..", true)]
    [InlineData("cd .. && pwd", true)]
    [InlineData("pushd .. >/dev/null", true)]
    [InlineData("cd ..", false)]
    [InlineData("Set-Location ..", false)]
    public async Task AFolderASessionHasLeft_CanBeRenamedAndDeleted(string leave, bool bashMode)
    {
        await EnterBoth();
        await Bash(_sa, "cd build && pwd");
        await Bash(_sa, leave, bashMode: bashMode);
        AssertFree(A("build"));
        AssertNames(_a, await Bash(_sa, "pwd"));
    }

    [Fact]
    public async Task AFolderAnotherProgramHoldsForAMoment_IsWaitedFor()
    {
        await EnterBoth();
        var waits = new List<TimeSpan>();
        var tries = 0;
        Change(_a, () =>
        {
            if (++tries < 3) throw new IOException($"Access to the path '{_a}' is denied.");
        }, waits.Add);
        Assert.Equal(3, tries);
        Assert.Equal(HeldRename.Waits.Take(2), waits);
    }

    [SkippableTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Windows_AFolderWeStillHold_IsNotWaitedFor(bool byAChild)
    {
        Skip.IfNot(OperatingSystem.IsWindows(), "elsewhere a folder in use is renamed");
        await EnterBoth();
        var waits = new List<TimeSpan>();
        // What must not pass as a scanner's hold: a file this process has not closed, and a child that works in the folder.
        using var child = !byAChild ? null : System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(
            Path.Combine(Environment.SystemDirectory, "cmd.exe"), "/d /q /k echo ready")
        {
            WorkingDirectory = A("build"), RedirectStandardInput = true, RedirectStandardOutput = true, UseShellExecute = false, CreateNoWindow = true,
        });
        // It has the folder once it speaks, not yet when Start returns.
        if (child is not null) Assert.Equal("ready", (await child.StandardOutput.ReadLineAsync().WaitAsync(TestTimeouts.Hang))?.Trim());
        using (byAChild ? null : new FileStream(A("build", "open.txt"), FileMode.Create, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete))
        {
            var failure = Assert.ThrowsAny<Xunit.Sdk.XunitException>(() => Change(_a, () => Directory.Move(_a, _a + "-renamed"), waits.Add));
            Assert.Contains($"Pid = {child?.Id ?? Environment.ProcessId},", failure.Message);
        }
        Assert.Empty(waits);
        if (child is null) return;
        child.StandardInput.Close(); // cmd ends with its input
        await child.WaitForExitAsync().WaitAsync(TestTimeouts.Hang);
    }

    [Fact]
    public async Task AFolderLeftAndRemovedOnOneLine_IsRemoved()
    {
        await EnterBoth();
        await PowerShell(_sa, "Set-Location build; Set-Location ..; [IO.Directory]::Delete((Join-Path $PWD.ProviderPath 'build'), $true)");
        Assert.False(Directory.Exists(A("build")));
    }

    [Theory]
    [InlineData("cat not-there", true)]
    [InlineData("cd not-there && ls", true)]
    [InlineData("throw 'on purpose'", false)]
    [InlineData("not-a-command-at-all", false)]
    public async Task AfterALineThatFailed_TheFolderIsFree(string line, bool bashMode)
    {
        await EnterBoth();
        await Bash(_sa, "cd build && pwd");
        Assert.Contains("sm.error", await Bash(_sa, line, bashMode: bashMode));
        AssertFree(A("build"));
    }

    [Fact]
    public async Task AfterACancelledLine_TheFolderIsFree()
    {
        await EnterBoth();
        var ready = Path.Combine(_root, "ready");
        var line = await Start(_sa, $"cd build && echo x > '{ready}'; sleep 600");
        await Until(() => File.Exists(ready));
        await Cancel(_sa, line);
        await Until(() => ProcessIsOut); // a line that does not stop at once is reported before it has ended
        AssertFree(A("build"));
    }

    [Fact]
    public async Task ALineThatOutlivesItsCancel_KeepsTheProcessUntilItEnds()
    {
        await EnterBoth();
        string ready = Path.Combine(_root, "ready"), go = Path.Combine(_root, "go");
        SessionOwnFolderWait.Ready = ready;
        SessionOwnFolderWait.Go = go;
        var line = await Start(_sa, "Set-Location build; [BeagleTerm.Tests.Sessions.SessionOwnFolderWait]::Block()", bashMode: false);
        await Until(() => File.Exists(ready));
        await Cancel(_sa, line); // answered after the grace period: the line is given up on, and still runs
        Assert.Equal(A("build"), Environment.CurrentDirectory);

        File.WriteAllText(go, "");
        await Until(() => ProcessIsOut);
        AssertFree(A("build"));
    }

    [Fact]
    public async Task ALineThatOutlivesItsSession_LeavesTheProcessOut()
    {
        await EnterBoth();
        string ready = Path.Combine(_root, "ready"), go = Path.Combine(_root, "go");
        SessionOwnFolderWait.Ready = ready;
        SessionOwnFolderWait.Go = go;
        // What ps-bash's subshell does as it unwinds: it puts the process back into the folder it began in.
        await Start(_sa, "Set-Location build; $here = $PWD.ProviderPath; [BeagleTerm.Tests.Sessions.SessionOwnFolderWait]::Block($here)", bashMode: false);
        await Until(() => File.Exists(ready));
        var r = await _bridge.SendRequestAsync("sm.stop", new { sessionManagerId = _sa, allProcesses = true });
        Assert.False(r.IsError, r.Error?.Message);
        await Until(() => ProcessIsOut);

        File.WriteAllText(go, "");
        await Until(() => SessionOwnFolderWait.WentBack);
        await Until(() => ProcessIsOut);
        AssertFree(A("build"));
    }

    [Fact]
    public async Task AFolderDeletedWhileTheSessionIsIdle_IsGone_AndTheSessionCanLeaveIt()
    {
        await EnterBoth();
        await Bash(_sa, "cd build && pwd");
        AssertFree(A("build"));
        Assert.Contains("this session's folder no longer exists", await Bash(_sa, "echo x > stray.txt"));
        await Bash(_sa, "cd ..");
        await Bash(_sa, $"cd '{_a}'");
        AssertNames(_a, await Bash(_sa, "pwd"));
        Assert.Empty(Directory.GetFiles(_root, "stray.txt", SearchOption.AllDirectories));
    }

    /// <summary>
    /// ps-bash runs `(…) &amp;` in this process, and .NET code the job calls goes by the process's folder: the folder its
    /// line ended in is kept for it until it ends, through other lines of either session.
    /// </summary>
    [Fact]
    public async Task ABackgroundJob_WritesInTheFolderItsLineEndedIn_AndThenThatFolderIsFree()
    {
        await EnterBoth();
        var go = Path.Combine(_root, "go");
        await Bash(_sa, "cd build && pwd");
        await Bash(_sa, $"(while [ ! -e '{go}' ]; do sleep 0.05; done; echo from-a > late.txt) & echo started");
        Assert.Equal(A("build"), Environment.CurrentDirectory);
        await Bash(_sb, "echo from-b > b-own.txt");
        await Bash(_sa, "cd .. && pwd");
        Assert.Equal(A("build"), Environment.CurrentDirectory);

        File.WriteAllText(go, "");
        await Until(() => ProcessIsOut);

        Assert.Equal("from-a", File.ReadAllText(A("build", "late.txt")).Trim());
        Assert.True(File.Exists(B("b-own.txt")));
        AssertFree(A("build"));
    }

    [Fact]
    public async Task ClosingASessionWithABackgroundJob_FreesItsFolder()
    {
        await EnterBoth();
        await Bash(_sa, "cd build && pwd");
        await Bash(_sa, "(sleep 600; echo x > late.txt) & echo started");
        Assert.Equal(A("build"), Environment.CurrentDirectory);
        var r = await _bridge.SendRequestAsync("sm.stop", new { sessionManagerId = _sa, allProcesses = true });
        Assert.False(r.IsError, r.Error?.Message);
        await Until(() => ProcessIsOut);
        AssertFree(A("build"));
    }

    [Fact]
    public void ACdInTheStartupFile_DoesNotLeaveTheProcessThere()
    {
        var home = Directory.CreateDirectory(Path.Combine(_root, "home")).FullName;
        try
        {
            using var host = new PowerShellHost("rc-cd",
                environmentVariables: new Dictionary<string, string> { ["PSBASH_HOME"] = home },
                defaultPsBashRcContent: $"cd '{A("build")}'\n",
                sessionEnvironment: new SessionEnvironment());
            Assert.Equal(A("build"), host.GetRunspace().SessionStateProxy.Path.CurrentFileSystemLocation.ProviderPath);
            AssertFree(A("build"));
        }
        finally { Environment.SetEnvironmentVariable("PSBASH_HOME", null); }
    }

    [Fact]
    public async Task ABackgroundJobOfTheStartupFile_KeepsItsFolderUntilItEnds()
    {
        string home = Directory.CreateDirectory(Path.Combine(_root, "home")).FullName, go = Path.Combine(_root, "go");
        try
        {
            using var host = new PowerShellHost("rc-job",
                environmentVariables: new Dictionary<string, string> { ["PSBASH_HOME"] = home },
                defaultPsBashRcContent: $"cd '{A("build")}'\n(while [ ! -e '{go}' ]; do sleep 0.05; done; echo from-rc > late.txt) &\n",
                sessionEnvironment: new SessionEnvironment());
            Assert.Equal(A("build"), Environment.CurrentDirectory);

            File.WriteAllText(go, "");
            await Until(() => ProcessIsOut);
            Assert.Equal("from-rc", File.ReadAllText(A("build", "late.txt")).Trim());
            AssertFree(A("build"));
        }
        finally { Environment.SetEnvironmentVariable("PSBASH_HOME", null); }
    }

    [Fact]
    public async Task ALineWhoseFolderIsGone_IsRefused_AndACdOutOfItWorks()
    {
        await EnterBoth();
        var gone = Directory.CreateDirectory(A("gone")).FullName;
        await Bash(_sa, $"cd '{gone}'");
        await Bash(_sb, "echo here");
        Directory.Delete(gone);

        var said = await Bash(_sa, "echo from-a > stray.txt");

        // It names the folder, and the way out it offers works.
        Assert.Contains("The command was not run", said);
        Assert.Contains(gone.Replace('\\', '/'), said.Replace("\\\\", "/"));
        Assert.Contains("run a plain cd on a line of its own", said);
        Assert.Contains("The command was not run", await Bash(_sa, $"cd '{_a}' && ls"));
        Assert.Empty(Directory.GetFiles(_root, "stray.txt", SearchOption.AllDirectories));

        await Bash(_sa, $"cd '{_a}'");
        await Bash(_sa, "echo from-a > back.txt");
        Assert.True(File.Exists(A("back.txt")));
    }

    [SkippableFact]
    public async Task ASymlinkedFolder_KeepsItsLogicalName()
    {
        Skip.If(OperatingSystem.IsWindows(), "creating a symbolic link needs a privilege on Windows");
        Directory.CreateSymbolicLink(A("link"), A("build", "deep"));
        await EnterBoth();

        AssertNames(A("link"), await Bash(_sa, "cd link && pwd"));
        AssertNames(A("link"), await Bash(_sa, "echo \"$PWD\""));
        AssertNames(_a, await Bash(_sa, "cd .. && pwd"));
        await Bash(_sa, "cd link");
        AssertNames(A("link"), await Bash(_sa, "pwd"));
    }
}

/// <summary>One .NET call that a cancel cannot stop, until the test lets it go.</summary>
public static class SessionOwnFolderWait
{
    public static string Ready { get; set; } = "";
    public static string Go { get; set; } = "";

    public static bool WentBack { get; private set; }

    public static void Block(string? thenEnter = null)
    {
        WentBack = false;
        File.WriteAllText(Ready, "");
        SpinWait.SpinUntil(() => File.Exists(Go), TestTimeouts.Hang);
        if (thenEnter is null) return;
        Environment.CurrentDirectory = thenEnter;
        WentBack = true;
    }
}
