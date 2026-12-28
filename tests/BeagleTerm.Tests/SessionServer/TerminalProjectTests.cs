using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using BeagleTerm.SessionServer;
using BeagleTerm.SessionServer.Posts;
using BeagleTerm.SessionServer.Projects;
using BeagleTerm.Sessions;
using BeagleTerm.Terminal;
using BeagleTerm.Tests.Helpers;
using Porta.Pty;
using Xunit;

namespace BeagleTerm.Tests.Sessions;

/// <summary>
/// A terminal inside a git work tree is in that project, wherever in the tree it is and however it got there
/// (docs/design/terminal-names.md). Agents that ran in repositories showed no project at all on the Desktops rail,
/// because the daemon read the project from the directory a terminal STARTED in — a shell opened in the home folder
/// that then <c>cd</c>'d into a repository and started Claude stayed "nowhere" for its whole life. The daemon now
/// reads where the terminal is (<c>/proc/&lt;pid&gt;/cwd</c> of its foreground program on Linux) and resolves it with
/// the same resolver as every other project read, which walks up from a subdirectory and reads a linked worktree's
/// <c>.git</c> file through to its main repository.
/// </summary>
public class TerminalProjectTests : IDisposable
{
    private readonly TestTempDir _temp = TestTempDir.Create("term-project");
    private string _root => _temp.File("r");
    private readonly List<Process> _children = [];

    public TerminalProjectTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        foreach (var child in _children)
        {
            try { child.Kill(entireProcessTree: true); } catch (Exception) { }
            try { child.WaitForExit(TestTimeouts.Hang); } catch (Exception) { }
            child.Dispose();
        }
        _temp.Dispose();
    }

    /// <summary>A reader that never delivers: the terminal stays running for as long as the test reads it.</summary>
    private sealed class SilentStream : Stream
    {
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => 0;
        public override long Position { get => 0; set { } }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            await Task.Delay(Timeout.Infinite, cancellationToken);
            return 0;
        }
        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();
        public override long Seek(long offset, SeekOrigin origin) => 0;
        public override void SetLength(long value) { }
        public override void Write(byte[] buffer, int offset, int count) { }
    }

    private sealed class IdlePty : IPtyConnection
    {
        public Stream ReaderStream { get; } = new SilentStream();
        public Stream WriterStream { get; } = Stream.Null;
        public int Pid => 0;
        public int ExitCode => 0;
#pragma warning disable CS0067
        public event EventHandler<PtyExitedEventArgs>? ProcessExited;
#pragma warning restore CS0067
        public bool WaitForExit(int ms) => false;
        public void Kill() { }
        public void Resize(int c, int r) { }
        public void Dispose() { }
    }

    private static ManagedProcess Terminal(string id, string command, int? pid = null, bool pipes = false) => new(
        new ProcessModel
        {
            Id = id, SessionManagerId = "sm", Kind = ProcessKind.Pty, Command = command, Args = [],
            Name = command, StartedAt = DateTime.UtcNow, Cols = 100, Rows = 30, Pid = pid,
        },
        new IdlePty(), onExited: null, hasScreen: !pipes) { ProcessTable = () => [] };

    /// <summary>The daemon's process handler, its project read wired as <c>SessionServer</c> wires it.</summary>
    private ProcessRpcHandler Daemon(ConcurrentDictionary<string, ServerClient>? clients = null)
    {
        var projects = new ProjectRpcHandler(new ProjectRegistry(null, home: Path.Combine(_root, "home")))
        {
            ResolveRepo = p => BeagleTerm.SessionServer.Capabilities.RepoIdentityResolver.Resolve(p),
        };
        var notices = new PostRpcHandler(new PostStore(null), projects);
        return new ProcessRpcHandler(new(), clients ?? new())
        {
            ProjectOfCwd = cwd => notices.ProjectFor(cwd, null) is var (key, name) && key != AnswerDelivery.UnfiledKey ? (key, name) : null,
            BranchOfCwd = cwd => TerminalPlaceFacts.BranchOf(projects.ResolveRepo(cwd)),
            HomeDirectory = Path.Combine(_root, "home"),
        };
    }

    private static void Git(string dir, params string[] args)
    {
        var psi = new ProcessStartInfo(BeagleTerm.Utilities.LaunchDirectory.Program("git")) { WorkingDirectory = dir, RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var a in new[] { "-c", "user.email=e2e@example.invalid", "-c", "user.name=e2e", "-c", "init.defaultBranch=main" }) psi.ArgumentList.Add(a);
        foreach (var a in args) psi.ArgumentList.Add(a);
        using var p = Process.Start(psi)!;
        var err = p.StandardError.ReadToEndAsync();
        p.StandardOutput.ReadToEndAsync();
        Assert.True(p.WaitForExit(TestTimeouts.Hang), "git did not finish");
        Assert.True(p.ExitCode == 0, $"git {string.Join(' ', args)} failed: {err.Result}");
    }

    /// <summary>A repository <paramref name="name"/> under the test root with one commit on <c>main</c>.</summary>
    private string Repo(string name)
    {
        var repo = Path.Combine(_root, name);
        Directory.CreateDirectory(repo);
        Git(repo, "init", "-q", "-b", "main");
        Git(repo, "commit", "-q", "--allow-empty", "-m", "init");
        return repo;
    }

    /// <summary>A real process running <paramref name="script"/> in <paramref name="dir"/>: what <c>/proc</c> reads.</summary>
    private Process Sh(string dir, string script)
    {
        var psi = new ProcessStartInfo(BeagleTerm.Utilities.LaunchDirectory.Program("sh")) { WorkingDirectory = dir };
        psi.ArgumentList.Add("-c");
        psi.ArgumentList.Add(script);
        var p = Process.Start(psi)!;
        _children.Add(p);
        return p;
    }

    private static async Task<string?> Eventually(Func<string?> read, string want, TimeSpan within)
    {
        var deadline = DateTime.UtcNow + within;
        string? last = null;
        while (DateTime.UtcNow < deadline)
        {
            last = read();
            if (last == want) return last;
            await Task.Delay(100);
        }
        return last;
    }

    private static async Task<JsonElement> ListedRow(ProcessRpcHandler daemon, string id)
    {
        var sink = new MemoryStream();
        var client = new ServerClient(new StreamReader(Stream.Null), new StreamWriter(sink, new UTF8Encoding(false)) { AutoFlush = true });
        using var req = JsonDocument.Parse("{}");
        await daemon.HandleAsync("process.listActivity", client, new JsonRpcRequest(1, "process.listActivity", req.RootElement.Clone()), CancellationToken.None);
        var lines = Encoding.UTF8.GetString(sink.ToArray()).Split('\n', StringSplitOptions.RemoveEmptyEntries);
        using var doc = JsonDocument.Parse(lines[^1]);
        return doc.RootElement.GetProperty("result").GetProperty("processes").EnumerateArray()
            .Single(r => r.GetProperty("processId").GetString() == id).Clone();
    }

    [Fact]
    public async Task ATerminalInASubdirectory_IsInTheRepository_WithItsBranch()
    {
        var repo = Repo("acme-web");
        var deep = Directory.CreateDirectory(Path.Combine(repo, "src", "deep")).FullName;
        var daemon = Daemon();
        var p = Terminal("t1", "claude");
        p.LaunchCwd = deep;
        daemon.SeedProcessForTest(p);

        Assert.Equal("acme-web", daemon.ProjectOf(p)?.Name);
        var row = await ListedRow(daemon, "t1");
        Assert.Equal("acme-web", row.GetProperty("project").GetProperty("name").GetString());
        Assert.Equal("main", row.GetProperty("project").GetProperty("branch").GetString());
    }

    [Fact]
    public async Task ATerminalInALinkedWorktree_IsInTheMainRepository_OnTheWorktreesBranch()
    {
        var repo = Repo("acme-api");
        var worktree = Path.Combine(_root, "acme-api-feature");
        Git(repo, "worktree", "add", "-q", "-b", "feature/login", worktree);
        Assert.True(File.Exists(Path.Combine(worktree, ".git")), "a linked worktree's .git is a file");
        var daemon = Daemon();
        var p = Terminal("t2", "claude");
        p.LaunchCwd = Directory.CreateDirectory(Path.Combine(worktree, "lib")).FullName;
        daemon.SeedProcessForTest(p);

        Assert.Equal("acme-api", daemon.ProjectOf(p)?.Name);
        var row = await ListedRow(daemon, "t2");
        Assert.Equal("acme-api", row.GetProperty("project").GetProperty("name").GetString());
        Assert.Equal("feature/login", row.GetProperty("project").GetProperty("branch").GetString());
    }

    [Fact]
    public async Task AClaudePipeProcess_IsInTheRepositoryItRunsIn_ThoughItWasStartedElsewhere()
    {
        if (!OperatingSystem.IsLinux()) return;   // /proc is the source; elsewhere the launch directory is all there is
        var repo = Repo("acme-cli");
        var elsewhere = Directory.CreateDirectory(Path.Combine(_root, "home")).FullName;
        var child = Sh(repo, "exec sleep 60");
        var daemon = Daemon();
        var p = Terminal("t3", "claude", pid: child.Id, pipes: true);
        p.LaunchCwd = elsewhere;   // what spawn recorded: the session's directory, not where the CLI runs
        daemon.SeedProcessForTest(p);

        Assert.Equal(repo, await Eventually(() => daemon.CurrentCwdOf(p), repo, TestTimeouts.Hang));
        Assert.Equal("acme-cli", daemon.ProjectOf(p)?.Name);
        var row = await ListedRow(daemon, "t3");
        Assert.Equal("acme-cli", row.GetProperty("project").GetProperty("name").GetString());
    }

    [Fact]
    public async Task AShellThatCdsAfterItStarted_MovesIntoTheRepository()
    {
        if (!OperatingSystem.IsLinux()) return;
        var repo = Repo("acme-docs");
        var start = Directory.CreateDirectory(Path.Combine(_root, "scratch")).FullName;
        var flag = Path.Combine(_root, "go");
        // A shell started outside any repository that, once told, changes into one and runs a program there.
        var child = Sh(start, $"while [ ! -e '{flag}' ]; do sleep 0.05; done; cd '{repo}' && exec sleep 60");
        var daemon = Daemon();
        var p = Terminal("t4", "bash", pid: child.Id);
        p.LaunchCwd = start;
        daemon.SeedProcessForTest(p);

        Assert.NotEqual("acme-docs", daemon.ProjectOf(p)?.Name);
        File.WriteAllText(flag, "");
        Assert.Equal("acme-docs", await Eventually(() => daemon.ProjectOf(p)?.Name, "acme-docs", TestTimeouts.Hang));
        var row = await ListedRow(daemon, "t4");
        Assert.Equal("acme-docs", row.GetProperty("project").GetProperty("name").GetString());
        Assert.Equal("main", row.GetProperty("project").GetProperty("branch").GetString());
    }

    [Fact]
    public void AFolderThatIsNoRepository_IsNamedByTheFolder()
    {
        var folder = Directory.CreateDirectory(Path.Combine(_root, "notes")).FullName;
        var daemon = Daemon();
        var p = Terminal("t5", "bash");
        p.LaunchCwd = folder;
        daemon.SeedProcessForTest(p);
        Assert.Equal("notes", daemon.ProjectOf(p)?.Name);
    }

    /// <summary>Every <c>process.activity</c> push the client has been sent so far.</summary>
    private static List<JsonElement> Pushes(MemoryStream sink) =>
        Encoding.UTF8.GetString(sink.ToArray()).Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Select(l => JsonDocument.Parse(l).RootElement.Clone())
            .Where(e => e.TryGetProperty("method", out var m) && m.GetString() == "process.activity")
            .Select(e => e.GetProperty("params"))
            .ToList();

    private static async Task<List<JsonElement>> PushesEventually(MemoryStream sink, int count)
    {
        var deadline = DateTime.UtcNow + TestTimeouts.Hang;
        var got = Pushes(sink);
        while (got.Count < count && DateTime.UtcNow < deadline)
        {
            await Task.Delay(20);
            got = Pushes(sink);
        }
        return got;
    }

    [Fact]
    public async Task ASilentTerminal_IsAnnouncedWithItsPlace_AndAgainWhenItMoves()
    {
        // `/x pwsh -Command Start-Sleep 600` prints nothing: it was never pushed, so a window whose listing came before
        // it never learned its name or its project (the Windows local-shell row that showed only its command line).
        var repo = Repo("acme-silent");
        var other = Repo("acme-other");
        var clients = new ConcurrentDictionary<string, ServerClient>();
        var sink = new MemoryStream();
        var client = new ServerClient(new StreamReader(Stream.Null), new StreamWriter(sink, new UTF8Encoding(false)) { AutoFlush = true });
        clients[client.Id] = client;
        var daemon = Daemon(clients);
        var p = Terminal("t6", "pwsh");
        p.LaunchCwd = repo;
        daemon.SeedProcessForTest(p);
        daemon.SeedOwnerForTest("t6", client.Id);
        using var pub = new ActivityPublisher(daemon, TimeSpan.FromHours(1));

        pub.Poll(DateTime.UtcNow);
        var first = Assert.Single(await PushesEventually(sink, 1));
        Assert.Equal("t6", first.GetProperty("processId").GetString());
        Assert.Equal("acme-silent", first.GetProperty("project").GetProperty("name").GetString());
        Assert.Equal("main", first.GetProperty("project").GetProperty("branch").GetString());
        // A terminal in a project names no folder (null is left off the wire).
        Assert.False(first.TryGetProperty("folder", out var folder) && folder.ValueKind == JsonValueKind.String);

        pub.Poll(DateTime.UtcNow);
        await Task.Delay(50);
        Assert.Single(Pushes(sink));   // nothing changed: nothing sent

        p.LaunchCwd = other;           // where it is now (here the start directory stands in for the host's read)
        pub.Poll(DateTime.UtcNow);
        var moved = await PushesEventually(sink, 2);
        Assert.Equal("acme-other", moved[^1].GetProperty("project").GetProperty("name").GetString());
    }

    [Fact]
    public async Task AShellThatMovedIntoARepository_IsInThatProjectsSummary()
    {
        // The project view placed a terminal by where it STARTED on a host that cannot read another process's directory
        // (Windows), so a shell that moved into a project was missing from it, and its dock icon showed no CPU or memory.
        var repo = Repo("acme-summary");
        var start = Directory.CreateDirectory(Path.Combine(_root, "elsewhere")).FullName;
        await using var daemon = BeagleTerm.SessionServer.SessionServer.CreateIsolatedForTests();
        var p = Terminal("t8", "pwsh");
        p.LaunchCwd = start;
        daemon.ProcessHandlerForTests.SeedProcessForTest(p);
        p.OnOscForTest($"9;9;\"{repo}\"");

        var summary = await daemon.ProjectSummaryForTests.BuildAsync(null, window: true, CancellationToken.None)
            .WaitAsync(TestTimeouts.Hang);
        var project = Assert.Single(summary.Projects, x => x.Name == "acme-summary");
        Assert.Equal("t8", Assert.Single(project.Terminals).ProcessId);
    }

    [Fact]
    public void AShellsReportedDirectory_IsWhereItIs()
    {
        // PowerShell's Set-Location never moves the process's own directory; a prompt that reports it (OSC 9;9, as
        // Windows Terminal's integration does) is the one fact that follows it.
        var repo = Repo("acme-report");
        var start = Directory.CreateDirectory(Path.Combine(_root, "elsewhere")).FullName;
        var daemon = Daemon();
        var p = Terminal("t7", "pwsh");
        p.LaunchCwd = start;
        daemon.SeedProcessForTest(p);

        p.OnOscForTest($"9;9;\"{repo}\"");
        Assert.Equal(repo, daemon.CurrentCwdOf(p));
        Assert.Equal("acme-report", daemon.ProjectOf(p)?.Name);
    }

    [Fact]
    public void AShellsLocation_IsNamedByTheSameRule_AndAPlainFolderIsNotRecordedAsAProject()
    {
        // A PowerShell tab is no daemon process: its runspace location rides sm.complete / sm.connect as `place`.
        var repo = Repo("acme-shell");
        var deep = Directory.CreateDirectory(Path.Combine(repo, "src")).FullName;
        var daemon = Daemon();

        var inRepo = daemon.PlaceOfCwd(deep);
        Assert.Equal("acme-shell", inRepo.Project);
        Assert.Equal("main", inRepo.Branch);
        Assert.Null(inRepo.Folder);

        var folder = Directory.CreateDirectory(Path.Combine(_root, "scratch", "notes")).FullName;
        var plain = daemon.PlaceOfCwd(folder);
        Assert.Null(plain.Project);
        Assert.Equal("scratch/notes", plain.Folder);
        Assert.Null(daemon.PlaceOfCwd(null).Folder);
    }
}
