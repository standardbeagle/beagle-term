using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.RegularExpressions;
using BeagleTerm.Pty.Transport;
using BeagleTerm.Tests.Helpers;
using BeagleTerm.Tests.Integration;
using Xunit;

namespace BeagleTerm.Tests.Sessions;

/// <summary>
/// Many PowerShell sessions share the daemon's process, and the process has one current folder and one environment.
/// A bash line works in its own SESSION's folder all the same: two projects with folders of the same name, a session
/// in each, driven over the daemon's own protocol. Serial, because the process's folder is shared with every other
/// test too, and a redirect still goes by it (<see cref="WhenLinesOverlap_ARelativeRedirectStillGoesByTheProcesssFolder"/>).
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
        Environment.CurrentDirectory = _processFolder; // the sessions moved it below the folder deleted next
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
    private async Task<string> Bash(string session, string command, string? cwd = null)
    {
        var r = await _bridge.SendRequestAsync("sm.exec", new { command, sessionId = session, bashMode = true, cwd });
        Assert.False(r.IsError, r.Error?.Message);
        var id = r.Result!.Value.GetProperty("executionId").GetString()!;
        await Done(id).Task.WaitAsync(TestTimeouts.Hang);
        return _said.TryGetValue(id, out var said) ? string.Join("\n", said) : "";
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
    /// Runs <paramref name="rest"/> in A at a moment when B has moved the process since A's line began: A's line says
    /// it is running and waits, B runs a line of its own, then A goes on.
    /// </summary>
    private async Task<string> InAOnceBHasMoved(string rest)
    {
        await EnterBoth();
        string mark = Guid.NewGuid().ToString("N"), ready = Path.Combine(_root, "ready-" + mark), go = Path.Combine(_root, "go-" + mark);
        var line = Bash(_sa, $"echo x > '{ready}'; while [ ! -e '{go}' ]; do sleep 0.05; done; {rest}");
        using var hang = new CancellationTokenSource(TestTimeouts.Hang);
        while (!File.Exists(ready)) await Task.Delay(20, hang.Token);
        AssertNames(_b, await Bash(_sb, $"cd '{_b}' && pwd"));
        File.WriteAllText(go, "");
        return await line;
    }

    [Fact]
    public async Task WhenLinesOverlap_CdAndPwdAreStillTheSessionsOwn()
    {
        AssertNames(A("build"), await InAOnceBHasMoved("cd build && pwd"));
        AssertNames(A("only-a"), await InAOnceBHasMoved("cd only-a && echo \"$PWD\""));
        AssertNames(_a, await InAOnceBHasMoved("echo \"$PWD\""));
        AssertNames(_a, await InAOnceBHasMoved("cd build; cd ..; pwd"));
    }

    /// <summary>
    /// A KNOWN LIMIT, written down rather than hidden: ps-bash opens a relative redirect target, and looks for
    /// pushd's, in the PROCESS's folder. BeagleTerm sets that folder as each line starts, so sessions that take turns
    /// are right, and a line another session overtakes is not. When this test fails because the file is in A, ps-bash
    /// goes by the session's folder: assert that instead.
    /// </summary>
    [Fact]
    public async Task WhenLinesOverlap_ARelativeRedirectStillGoesByTheProcesssFolder()
    {
        await InAOnceBHasMoved("echo from-a > late.txt");
        Assert.False(File.Exists(A("late.txt")));
        Assert.True(File.Exists(B("late.txt")));

        var said = await InAOnceBHasMoved("pushd only-a; pwd");
        Assert.Contains("No such file or directory", said);
        AssertNames(_a, await Bash(_sa, "pwd")); // refused, not moved somewhere else
    }

    /// <summary>
    /// The same limit for bash that ps-bash transpiles itself while the line runs: a relative cd in a sourced file is
    /// right when sessions take turns, and starts from the process's folder when another line has overtaken this one.
    /// </summary>
    [Fact]
    public async Task ARelativeCdInASourcedFile_IsRightInTurns_AndGoesByTheProcesssFolderInAnOverlap()
    {
        var script = Path.Combine(_root, "go.sh").Replace('\\', '/');
        File.WriteAllText(script, "cd build\npwd\n");
        await EnterBoth();
        AssertNames(A("build"), await Bash(_sa, $"source '{script}'"));

        AssertNames(B("build"), await InAOnceBHasMoved($"source '{script}'"));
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
