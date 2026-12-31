using System.Diagnostics;
using System.Text;
using BeagleTerm.PtyHost;
using BeagleTerm.PtyHost.Protocol;
using BeagleTerm.SessionServer;
using BeagleTerm.SessionServer.PtyHost;
using BeagleTerm.Tests.Helpers;
using Porta.Pty;
using Xunit;

namespace BeagleTerm.Tests.PtyHosting;

/// <summary>
/// Runs alone: <see cref="PtyHostRouting"/> is process-wide, and while a test has it configured every PTY
/// any other test spawns through <see cref="PortaPtySpawn"/> would land in that test's host.
/// </summary>
[CollectionDefinition("PtyHost", DisableParallelization = true)]
public sealed class PtyHostCollection { }

/// <summary>
/// The PTY host (docs/design/live-upgrade.md §10), the real binary started as the daemon starts it: a
/// terminal it holds outlives the client that spawned it, a later client resumes it from an offset
/// without losing or repeating a byte, a host advertising fewer features (an older build) still serves,
/// and a host of a protocol this build cannot speak is refused so terminals are spawned directly.
/// Linux runs it under the gate's Integration pass; on Windows (CI) it drives ConPTY.
/// </summary>
[Trait("Category", "Integration")]
[Collection("PtyHost")]
public sealed class PtyHostTests : IAsyncLifetime
{
    private readonly ShortSocketDir _temp = ShortSocketDir.Create("ptyhost"); // h.sock goes in it
    private string _root => Path.Combine(_temp.Path, "r");
    private readonly List<PtyHostClient> _clients = [];
    private readonly List<string> _pipes = [];

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync()
    {
        await PtyHostRouting.ResetForTestsAsync();
        // Every host this test started ends its sessions and exits when told to stop: closing what it
        // holds through a client, then letting its idle timer (2s here) take it.
        foreach (var pipe in _pipes)
        {
            try
            {
                var c = await PtyHostClient.ConnectAsync(pipe, TimeSpan.FromMilliseconds(500), CancellationToken.None);
                if (c is null) continue;
                await using (c)
                {
                    foreach (var s in await c.ListAsync(CancellationToken.None))
                        c.SendControl(new System.Text.Json.Nodes.JsonObject { ["op"] = "close", ["session"] = s.Session });
                    await Task.Delay(200);
                }
            }
            catch (Exception) { /* already gone */ }
        }
        foreach (var c in _clients) await c.DisposeAsync();
        _temp.Dispose();
    }

    /// <summary>
    /// The hosts' logs, kept after the test and after the run (they are what explains a failure here): small,
    /// one per host, named by its pipe. Under the tree's <c>test-results/ptyhost</c> (gitignored), as
    /// <c>RunspaceHostTestSetup</c> keeps its hosts' — the run's temp root is removed when the run ends, pass or
    /// fail, which took them with it. They used to go to a fixed directory in the shared temp directory that
    /// nothing emptied: 3,600 files on one CI runner. Without a source tree (a copied test binary) they go in a
    /// directory of this test host's own.
    /// </summary>
    internal static readonly string LogDir = TestResultsDir() is { } results
        ? Path.Combine(results, "ptyhost")
        : TestTemp.CreateSubdirectory("ptyhost-logs-").FullName;

    private static string? TestResultsDir()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
            if (File.Exists(Path.Combine(dir.FullName, "BeagleTerm.sln"))) return Path.Combine(dir.FullName, "test-results");
        return null;
    }

    internal static PtyHostRouting.Options NewOptions(string root, params string[] extra)
    {
        var pipe = "bt-test-ptyhost-" + Guid.NewGuid().ToString("N")[..12];
        return new PtyHostRouting.Options(pipe, Path.Combine(EarlierBuild.Directory ?? AppContext.BaseDirectory, PtyHostRouting.HostDirName),
            Path.Combine(root, "install"), Path.Combine(LogDir, pipe + ".log"), ["--idle-seconds", "2", .. extra]);
    }

    private async Task<(PtyHostRouting.Options Options, PtyHostClient Client)> StartHostAsync(params string[] extra)
    {
        var options = NewOptions(_root, extra);
        _pipes.Add(options.PipeName);
        PtyHostRouting.Start(options);
        return (options, await ConnectAsync(options.PipeName));
    }

    private async Task<PtyHostClient> ConnectAsync(string pipe)
    {
        var sw = Stopwatch.StartNew();
        while (true)
        {
            var client = await PtyHostClient.ConnectAsync(pipe, TimeSpan.FromMilliseconds(500), CancellationToken.None);
            if (client is not null)
            {
                _clients.Add(client);
                return client;
            }
            if (sw.Elapsed > TestTimeouts.Hang) throw new TimeoutException($"the PTY host at {pipe} never answered");
            await Task.Delay(100);
        }
    }

    /// <summary>
    /// The upgrade: a host an earlier build started is still running, with its terminals, at the plain pipe name
    /// (<c>$TMPDIR/CoreFxPipe_&lt;name&gt;</c>), and this build's endpoint is a socket in the private runtime directory. The
    /// daemon uses the host that runs. Starting another failed on the lock the first one holds, 20 seconds per try, and a
    /// recovery after a crash never found the terminals.
    /// </summary>
    [SkippableFact]
    public async Task AHostOfAnEarlierBuild_AtItsPlainName_IsFoundAndUsed()
    {
        Skip.If(OperatingSystem.IsWindows(), "a Windows pipe name did not change");
        var (old, first) = await StartHostAsync();
        var pid = first.HostPid;
        await first.SpawnAsync(Ticker(), CancellationToken.None); // left running, as the host leaves it
        var now = old with { PipeName = Path.Combine(_root, "h.sock"), PlainName = old.PipeName };
        Assert.Equal(old.LockPath, now.LockPath);
        await first.DisposeAsync(); // the old daemon has ended

        PtyHostRouting.Configure(now);
        using var cts = new CancellationTokenSource(TestTimeouts.Hang);
        var recovered = await PtyHostRouting.ExistingAsync(cts.Token);
        Assert.Equal(pid, recovered?.HostPid);
        Assert.NotEmpty(await recovered!.ListAsync(cts.Token));
        Assert.Same(recovered, await PtyHostRouting.GetAsync(cts.Token)); // and new terminals go to it
    }

    internal static PtyOptions Shell(string script) => OperatingSystem.IsWindows()
        ? new PtyOptions
        {
            Name = "ptyhost-test", Cols = 80, Rows = 24, Cwd = AppContext.BaseDirectory,
            App = "powershell.exe", CommandLine = ["-NoLogo", "-NoProfile", "-Command", script],
            Environment = new Dictionary<string, string>(),
        }
        : new PtyOptions
        {
            Name = "ptyhost-test", Cols = 80, Rows = 24, Cwd = AppContext.BaseDirectory,
            App = "/bin/sh", CommandLine = ["-c", script],
            Environment = new Dictionary<string, string>(),
        };

    private static PtyOptions Ticker() => OperatingSystem.IsWindows()
        ? Shell("$i=0; while ($true) { Write-Host \"tick-$i\"; $i++; Start-Sleep -Milliseconds 50 }")
        : Shell("i=0; while :; do echo tick-$i; i=$((i+1)); sleep 0.05; done");

    private static PtyOptions EchoThenExit(string text, int code) => OperatingSystem.IsWindows()
        ? Shell($"Write-Host '{text}'; exit {code}")
        : Shell($"echo {text}; exit {code}");

    /// <summary>Reads until <paramref name="done"/> holds for everything read so far.</summary>
    private static async Task<string> ReadUntilAsync(IPtyConnection connection, StringBuilder sofar, Func<string, bool> done, string what)
    {
        var buffer = new byte[8192];
        using var cts = new CancellationTokenSource(TestTimeouts.Hang);
        while (!done(sofar.ToString()))
        {
            int n;
            try { n = await connection.ReaderStream.ReadAsync(buffer, cts.Token); }
            catch (OperationCanceledException) { throw new TimeoutException($"timed out waiting for {what}; read: {sofar}"); }
            if (n == 0) throw new EndOfStreamException($"the terminal ended before {what}; read: {sofar}");
            sofar.Append(Encoding.UTF8.GetString(buffer, 0, n));
        }
        return sofar.ToString();
    }

    private static int MaxTick(string text)
    {
        var max = -1;
        foreach (System.Text.RegularExpressions.Match m in System.Text.RegularExpressions.Regex.Matches(text, @"tick-(\d+)"))
            if (int.TryParse(m.Groups[1].Value, out var n) && n > max) max = n;
        return max;
    }

    /// <summary>Whether <paramref name="pid"/> exists and is not a zombie (an ended process nobody has reaped yet).</summary>
    internal static bool Runs(int pid)
    {
        try
        {
            var stat = File.ReadAllText($"/proc/{pid}/stat");
            var fields = stat[(stat.LastIndexOf(')') + 1)..].Split(' ', StringSplitOptions.RemoveEmptyEntries);
            return fields.Length > 0 && fields[0] is not ("Z" or "X");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
    }

    internal static bool IsAlive(int pid)
    {
        try
        {
            using var p = Process.GetProcessById(pid);
            return !p.HasExited;
        }
        catch (ArgumentException) { return false; }
    }

    /// <summary>
    /// Ending a terminal ends everything it runs, however the program arranged its process groups. Under the
    /// job-control parent (<see cref="JobControlParent"/>) the PTY's session leader is <c>bash -m</c> and the program is
    /// its job; when the program is itself an interactive shell running a command, that command's group holds the
    /// terminal and the shell is in neither the leader's group nor the foreground one. Neither the hangup of a closed
    /// PTY (it signals the leader and the foreground group) nor a tree kill that starts at the leader (the leader dies
    /// first and its children go to init) reached it: CrashRecoveryTests left six such shells looping on a deleted
    /// /dev/pts, one for each terminal it closed.
    /// </summary>
    [SkippableTheory]
    [InlineData("host", "close")]
    [InlineData("host", "kill")]
    [InlineData("direct", "close")]
    [InlineData("direct", "kill")]
    public async Task EndingATerminal_EndsAShellRunningACommand_UnderTheJobControlParent(string where, string how)
    {
        Skip.IfNot(JobControlParent.FindBash() is not null, "the job-control parent is Linux with bash");
        var bash = JobControlParent.FindBash()!;
        var env = new Dictionary<string, string>();
        var (app, args) = JobControlParent.Wrap(bash, bash, ["--norc", "--noprofile"], env);
        var options = new PtyOptions
        {
            Name = "ptyhost-test", Cols = 80, Rows = 24, Cwd = AppContext.BaseDirectory,
            App = app, CommandLine = args, Environment = env,
        };
        // "direct" is the daemon's own PTY, as every Linux daemon runs its terminals unless the host is switched on.
        IPtyConnection connection = where == "host"
            ? await (await StartHostAsync()).Client.SpawnAsync(options, CancellationToken.None)
            : await PortaPtySpawn.SpawnAsync(options, CancellationToken.None);
        await connection.WriterStream.WriteAsync(Encoding.UTF8.GetBytes("i=0; while :; do echo tick-$i; i=$((i+1)); sleep 0.1; done\n"));
        await connection.WriterStream.FlushAsync();
        await ReadUntilAsync(connection, new StringBuilder(), s => MaxTick(s) >= 3, "the loop to run");
        var shell = JobControlParent.ProgramOf(connection.Pid);
        Assert.True(shell is > 0, "the program runs as the job-control parent's job");

        // The daemon ends its own terminals through PtyTermination, with the budgets of a close (ManagedProcess.Dispose)
        // and of process.kill; the host ends its own on the "close" and "kill" ops.
        if (where == "direct")
            PtyTermination.Terminate(connection, TimeSpan.FromSeconds(how == "close" ? 1 : 3), how == "close" ? TimeSpan.Zero : TimeSpan.FromSeconds(7));
        else if (how == "close") connection.Dispose();
        else await connection.KillAsync(entireProcessTree: true, grace: TimeSpan.FromSeconds(1));

        var sw = Stopwatch.StartNew();
        while (Runs(shell!.Value) && sw.Elapsed < TestTimeouts.Hang) await Task.Delay(100);
        Assert.False(Runs(shell.Value), $"the shell (pid {shell}) outlived its terminal's {how}");
        if (where == "direct" || how != "close") connection.Dispose();
    }

    [Fact]
    public async Task Spawn_DeliversOutputAndTheExitCode()
    {
        var (_, client) = await StartHostAsync();
        using var connection = await client.SpawnAsync(EchoThenExit("hello-from-the-host", 7), CancellationToken.None);
        Assert.IsType<HostPtyConnection>(connection);
        Assert.True(connection.Pid > 0);

        await ReadUntilAsync(connection, new StringBuilder(), s => s.Contains("hello-from-the-host"), "the child's output");
        Assert.True(connection.WaitForExit((int)TestTimeouts.Hang.TotalMilliseconds), "the child's exit was reported");
        Assert.Equal(7, connection.ExitCode);
    }

    /// <summary>
    /// More quiet terminals than the pool has threads at once, beside one that writes all the time (so the pool sees progress
    /// and adds none). Each held a thread, and the host left requests unanswered past their 10 s: a terminal's saved state was
    /// not written, and after a crash the next server could not take the terminals over.
    /// </summary>
    [Fact]
    public async Task WithMoreQuietTerminalsThanCores_TheHostStillAnswers()
    {
        var (_, client) = await StartHostAsync();
        var terminals = new List<HostPtyConnection> { await client.SpawnAsync(Ticker(), CancellationToken.None) };
        try
        {
            for (var i = 0; i < Environment.ProcessorCount + 4; i++)
                terminals.Add(await client.SpawnAsync(Shell(OperatingSystem.IsWindows() ? "Start-Sleep 600" : "sleep 600"), CancellationToken.None));
            for (var i = 0; i < 30; i++)
            {
                Assert.Equal(terminals.Count, (await client.ListAsync(CancellationToken.None)).Count); // throws when not answered
                await Task.Delay(100);
            }
        }
        finally { foreach (var t in terminals) t.Dispose(); }
    }

    /// <summary>
    /// A child left in the background goes on writing without end. The host stops reading soon after the exit, and what it
    /// keeps still has the program's own last line in it for a server that attaches later.
    /// </summary>
    [SkippableFact]
    public async Task AChildThatNeverStopsWriting_DoesNotPushOutTheProgramsLastLine()
    {
        Skip.If(OperatingSystem.IsWindows(), "a pseudoconsole ends its children's output with the terminal");
        var (options, first) = await StartHostAsync();
        // The child writes only once the program is gone ($$ is the program's pid in the child too).
        var connection = await first.SpawnAsync(Shell(
            "(trap '' HUP; while kill -0 $$ 2>/dev/null; do sleep 0.05; done; exec yes 0123456789012345678901234567890123456789) & " +
            "sleep 1; echo THE-OWN-LAST-LINE; exit 3"), CancellationToken.None);
        var pid = connection.Pid;
        await first.DisposeAsync(); // nobody attached: what the host keeps is all there is
        var second = await ConnectAsync(options.PipeName);
        var sw = Stopwatch.StartNew();
        while (!(await second.ListAsync(CancellationToken.None)).Single(s => s.Session == connection.Session).Exited)
        {
            Assert.True(sw.Elapsed < TestTimeouts.Hang, "the program's exit was never seen");
            await Task.Delay(50);
        }
        await Task.Delay(500); // long enough for a megabyte and more

        using var resumed = await second.AttachAsync(connection.Session, 0, pid, CancellationToken.None);
        var read = new StringBuilder();
        var buffer = new byte[64 * 1024];
        using var cts = new CancellationTokenSource(TestTimeouts.Hang);
        for (int n; (n = await resumed.ReaderStream.ReadAsync(buffer, cts.Token)) > 0;)
            read.Append(Encoding.UTF8.GetString(buffer, 0, n));

        Assert.StartsWith("THE-OWN-LAST-LINE", read.ToString());
        Assert.Contains("0123456789", read.ToString());
        Assert.True(resumed.WaitForExit((int)TestTimeouts.Hang.TotalMilliseconds));
        Assert.Equal(3, resumed.ExitCode);
    }

    [Fact]
    public async Task AStdioChild_ReadsItsStdin_AndOutlivesItsClient_WithNoByteLostOrDoubled()
    {
        // A pipes process (a /claude chat) in the host: no pseudoconsole — so no echo and no CR translation — and the
        // same ring and offsets as a terminal, so the next daemon resumes the line protocol exactly where it stopped.
        var (options, first) = await StartHostAsync();
        Assert.True(first.Has(BeagleTerm.PtyHost.Protocol.PtyHostProtocol.Features.Stdio));
        var (app, args) = OperatingSystem.IsWindows()
            ? ("powershell.exe", new[] { "-NoLogo", "-NoProfile", "-Command",
                "while (($l = [Console]::In.ReadLine()) -ne $null) { [Console]::Out.WriteLine(\"got:$l\"); [Console]::Error.WriteLine('err'); [Console]::Out.Flush() }" })
            : ("/bin/sh", new[] { "-c", "while IFS= read -r l; do echo \"got:$l\"; echo err >&2; done" });
        var connection = await first.SpawnStdioAsync(app, args, AppContext.BaseDirectory, null, CancellationToken.None);
        var pid = connection.Pid;
        connection.WriterStream.Write("one\n"u8);
        // Exactly what the child wrote — its own line ending, never a terminal's echo of the input or its CR translation.
        var read = await ReadUntilAsync(connection, new StringBuilder(), s => s.EndsWith('\n'), "the child's answer");
        Assert.Equal("got:one" + Environment.NewLine, read);
        var consumed = connection.Consumed;

        await first.DisposeAsync();
        await Task.Delay(300);
        Assert.True(IsAlive(pid), $"child {pid} outlived the client that spawned it");

        var second = await ConnectAsync(options.PipeName);
        var resumed = await second.AttachAsync(connection.Session, consumed, pid, CancellationToken.None);
        resumed.WriterStream.Write("two\n"u8);
        var after = await ReadUntilAsync(resumed, new StringBuilder(), s => s.EndsWith('\n'), "the answer after the resume");
        Assert.Equal("got:two" + Environment.NewLine, after);

        resumed.Dispose();
        var sw = Stopwatch.StartNew();
        while (IsAlive(pid) && sw.Elapsed < TestTimeouts.Hang) await Task.Delay(50);
        Assert.False(IsAlive(pid), "closing the session ended the stdio child");
    }

    /// <summary>
    /// A host of an older build has no bound on its log and runs until its last terminal ends, so the session server ends
    /// the file for it. That host writes by name, line for line, and goes on in a new file.
    /// </summary>
    [Fact]
    public async Task TheLogOfAHostOfAnOlderBuild_IsEndedByTheSessionServer_AndTheHostGoesOnWriting()
    {
        var options = NewOptions(_root);
        Directory.CreateDirectory(_root);
        var log = Path.Combine(_root, "old-host.log");
        string[] Files() => Directory.GetFiles(_root, "old-host.log*").Select(f => Path.GetFileName(f)).Where(f => !f.EndsWith(".lock")).Order().ToArray();
        void OldHostWrites(string line) => File.AppendAllText(log, $"{DateTime.UtcNow:O} [ptyhost 1] {line}{Environment.NewLine}");
        File.WriteAllText(log, $"{DateTime.UtcNow.AddDays(-30):O} [ptyhost 1] listening{Environment.NewLine}");
        OldHostWrites("before");
        File.WriteAllText(log + ".7", "expired");
        File.SetLastWriteTimeUtc(log + ".7", DateTime.UtcNow.AddDays(-22));

        PtyHostRouting.Configure(options with { LogPath = log });
        var sw = Stopwatch.StartNew();
        while (Files() is not ["old-host.log.1"] && sw.Elapsed < TestTimeouts.Hang) await Task.Delay(20);

        Assert.Equal(["old-host.log.1"], Files());
        Assert.Contains("before", await File.ReadAllTextAsync(log + ".1"));
        OldHostWrites("after");
        Assert.Contains("after", await File.ReadAllTextAsync(log));
    }

    /// <summary>A program without a terminal can write any amount of error text; the host's log takes a bounded part of it.</summary>
    [Fact]
    public async Task AStdioChildsFloodOfErrorOutput_IsBoundedInTheHostsLog_AndTheRestIsCounted()
    {
        var (options, client) = await StartHostAsync();
        var (app, args) = OperatingSystem.IsWindows()
            ? ("powershell.exe", new[] { "-NoLogo", "-NoProfile", "-Command", "$s = 'x' * 1500; 1..1000 | % { [Console]::Error.WriteLine($s) }" })
            : ("/bin/sh", new[] { "-c", "s=$(printf '%01500d' 0); i=0; while [ $i -lt 1000 ]; do echo \"$s\" >&2; i=$((i+1)); done" });
        using var connection = await client.SpawnStdioAsync(app, args, AppContext.BaseDirectory, null, CancellationToken.None);

        string Log()
        {
            using var file = new StreamReader(new FileStream(options.LogPath!, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete));
            return file.ReadToEnd();
        }
        var sw = Stopwatch.StartNew();
        while (!Log().Contains("exited (") && sw.Elapsed < TestTimeouts.Hang) await Task.Delay(50);

        var log = Log();
        Assert.Contains("[500 more characters]", log);
        Assert.Matches(@"exited \(0\); \d+ lines of its error output were not logged", log);
        Assert.InRange(log.Length, 100_000, 400_000);
    }

    [Fact]
    public async Task AHostWithoutStdio_IsNeverAskedForOne()
    {
        // An older host would start a pseudoconsole for spawn {stdio: true}: the daemon must not send it.
        var (_, client) = await StartHostAsync("--advertise-features", "list,kill-tree,detach");
        Assert.False(client.Has(BeagleTerm.PtyHost.Protocol.PtyHostProtocol.Features.Stdio));
        await Assert.ThrowsAsync<PtyHostRequestException>(() =>
            client.SpawnStdioAsync("/bin/sh", ["-c", "true"], null, null, CancellationToken.None));
    }

    /// <summary>
    /// A session server connects while the one before it goes. The host listens all along: on Unix the pipe instances share
    /// one listening socket, which closes with the last of them, and a connect that waited on it was dropped. On Windows a client
    /// that leaves before the host waits for it fails that wait, which must not end the host.
    /// </summary>
    [Fact]
    public async Task AConnect_IsNotDropped_WhenTheClientBeforeItGoesAtOnce()
    {
        var options = NewOptions(_root);
        _pipes.Add(options.PipeName);
        PtyHostRouting.Start(options);
        await using (var first = await PtyHostClient.ConnectAsync(options.PipeName, TestTimeouts.Hang, CancellationToken.None))
            Assert.NotNull(first);

        for (var i = 0; i < 500; i++)
        {
            await using (var goes = new System.IO.Pipes.NamedPipeClientStream(".", options.PipeName, System.IO.Pipes.PipeDirection.InOut,
                System.IO.Pipes.PipeOptions.Asynchronous | System.IO.Pipes.PipeOptions.CurrentUserOnly))
                await goes.ConnectAsync(CancellationToken.None).WaitAsync(TestTimeouts.Hang);
            // Throws "the PTY host connection closed" when the host dropped it.
            await using var next = await PtyHostClient.ConnectAsync(options.PipeName, TestTimeouts.Hang, CancellationToken.None);
            Assert.NotNull(next);
        }
    }

    [Fact]
    public async Task AClientThatGoes_EndsNothing_AndTheNextResumesWhereItStopped()
    {
        var (options, first) = await StartHostAsync();
        var connection = (HostPtyConnection)await first.SpawnAsync(Ticker(), CancellationToken.None);
        var pid = connection.Pid;
        var read = await ReadUntilAsync(connection, new StringBuilder(), s => MaxTick(s) >= 5, "ticks");
        var consumed = connection.Consumed;
        var lastSeen = MaxTick(read);

        // The spawning client vanishes without closing anything — a daemon that exited (or was killed).
        await first.DisposeAsync();
        await Task.Delay(300);
        Assert.True(IsAlive(pid), $"child {pid} outlived the client that spawned it");

        var second = await ConnectAsync(options.PipeName);
        var listed = await second.ListAsync(CancellationToken.None);
        Assert.Contains(listed, s => s.Session == connection.Session && !s.Attached && !s.Exited);

        using var resumed = await second.AttachAsync(connection.Session, consumed, pid, CancellationToken.None);
        Assert.Equal(pid, resumed.Pid);
        var after = await ReadUntilAsync(resumed, new StringBuilder(), s => MaxTick(s) > lastSeen + 3, "ticks after resuming");
        // Resumed from exactly the offset the first stopped at: what the first read and what the second
        // read, joined, are one stream — every tick once, in order, none skipped and none repeated (a tick
        // cut in half by the hand-over is whole again only if not one byte was lost or sent twice).
        var ticks = System.Text.RegularExpressions.Regex.Matches(read + after, @"tick-(\d+)")
            .Select(m => int.Parse(m.Groups[1].Value)).ToList();
        for (var i = 1; i < ticks.Count; i++)
            Assert.True(ticks[i] == ticks[i - 1] + 1, $"tick {ticks[i - 1]} was followed by {ticks[i]}: {read}|{after}");
    }

    [Fact]
    public async Task ASecondAttach_TakesTheSession_AndTheFirstHolderCanTakeItBack()
    {
        var (options, first) = await StartHostAsync();
        var original = (HostPtyConnection)await first.SpawnAsync(Ticker(), CancellationToken.None);
        await ReadUntilAsync(original, new StringBuilder(), s => MaxTick(s) >= 2, "ticks");

        var second = await ConnectAsync(options.PipeName);
        using var taker = await second.AttachAsync(original.Session, original.Consumed, original.Pid, CancellationToken.None);
        await ReadUntilAsync(taker, new StringBuilder(), s => MaxTick(s) >= 0, "ticks for the taker");

        // The original's next read finds it was taken and attaches again from what it had consumed —
        // what a donor does when a handover fails after the successor attached.
        var back = await ReadUntilAsync(original, new StringBuilder(), s => MaxTick(s) >= 0, "ticks after taking it back");
        Assert.Contains("tick-", back);
        await original.KillAsync();
        original.Dispose();
    }

    [SkippableFact]
    public async Task ATerminalsSizeInPixels_IsThereWhenItsProgramStarts_AndFollowsAResize()
    {
        Skip.IfNot(OperatingSystem.IsLinux() && File.Exists("/usr/bin/python3"), "a pseudoconsole has no size in pixels; python3 reads it");
        var (_, client) = await StartHostAsync();
        using var connection = await client.SpawnAsync(SizeReader(), CancellationToken.None);
        var seen = new StringBuilder();
        await ReadUntilAsync(connection, seen, s => s.Contains("size 24 80 640 384;"), "the size at the start");

        CellPixelSize.Resize(connection, 100, 30, new CellPixelSize(8.5, 17));
        await ReadUntilAsync(connection, seen, s => s.Contains("size 30 100 850 510;"), "the size after the resize");
        connection.Kill();
    }

    [SkippableFact]
    public async Task AnOlderHost_ThatKnowsNoPixels_StillStartsAndResizes()
    {
        Skip.IfNot(OperatingSystem.IsLinux() && File.Exists("/usr/bin/python3"), "a pseudoconsole has no size in pixels; python3 reads it");
        var (_, client) = await StartHostAsync("--advertise-features",
            string.Join(',', PtyHostProtocol.Features.All.Except([PtyHostProtocol.Features.PixelSize])));
        using var connection = await client.SpawnAsync(SizeReader(), CancellationToken.None);
        var seen = new StringBuilder();
        await ReadUntilAsync(connection, seen, s => s.Contains("size 24 80 0 0;"), "the size at the start");
        CellPixelSize.Resize(connection, 100, 30, new CellPixelSize(8.5, 17));
        await ReadUntilAsync(connection, seen, s => s.Contains("size 30 100 0 0;"), "the size after the resize");
        connection.Kill();
    }

    /// <summary>Prints its terminal's size at once, and again whenever it changes.</summary>
    private static PtyOptions SizeReader() => new SizedPtyOptions
    {
        App = "/usr/bin/python3",
        CommandLine = ["-ISuc", """
            import fcntl, struct, time
            last = None
            while True:
                now = struct.unpack('4H', fcntl.ioctl(0, 0x5413, bytes(8)))
                if now != last: print('size', *now, end=';\n')
                last = now
                time.sleep(0.02)
            """],
        Cols = 80,
        Rows = 24,
        XPixels = 640,
        YPixels = 384,
        Cwd = AppContext.BaseDirectory,
        Environment = new Dictionary<string, string> { ["PATH"] = "/usr/bin:/bin" },
    };

    [Fact]
    public async Task AnOlderHost_WithoutTheOptionalFeatures_StillServesThisDaemon()
    {
        var (_, client) = await StartHostAsync("--advertise-features", "");
        Assert.Empty(client.Features);
        Assert.Empty(await client.ListAsync(CancellationToken.None));
        using var connection = await client.SpawnAsync(EchoThenExit("old-host-ok", 3), CancellationToken.None);
        await ReadUntilAsync(connection, new StringBuilder(), s => s.Contains("old-host-ok"), "the child's output");
        Assert.True(connection.WaitForExit((int)TestTimeouts.Hang.TotalMilliseconds));
        Assert.Equal(3, connection.ExitCode);
    }

    [Fact]
    public async Task AHostOfAProtocolThisBuildCannotSpeak_IsRefused_AndTerminalsAreSpawnedDirectly()
    {
        var options = NewOptions(_root, "--advertise-protocol", "99");
        _pipes.Add(options.PipeName);
        PtyHostRouting.Start(options);
        var sw = Stopwatch.StartNew();
        PtyHostIncompatibleException? refused = null;
        while (refused is null && sw.Elapsed < TestTimeouts.Hang)
        {
            try
            {
                var c = await PtyHostClient.ConnectAsync(options.PipeName, TimeSpan.FromMilliseconds(500), CancellationToken.None);
                if (c is not null) { await c.DisposeAsync(); Assert.Fail("a protocol-99 host was accepted"); }
            }
            catch (PtyHostIncompatibleException ex) { refused = ex; }
            await Task.Delay(100);
        }
        Assert.NotNull(refused);
        Assert.Equal(99, refused!.Protocol);

        // Crash recovery asks for it before anyone listens, and nobody asks again: what it found is told to who listens later.
        PtyHostRouting.Configure(options);
        Assert.Null(await PtyHostRouting.ExistingAsync(CancellationToken.None).WaitAsync(TestTimeouts.Hang));
        var said = new List<string?>();
        PtyHostRouting.ReportTo(said.Add);
        Assert.Contains("Another version of BeagleTerm", Assert.Single(said));
        using var connection = await PortaPtySpawn.SpawnAsync(EchoThenExit("direct-ok", 0), CancellationToken.None);
        Assert.IsNotType<HostPtyConnection>(connection);
        await ReadUntilAsync(connection, new StringBuilder(), s => s.Contains("direct-ok"), "the directly spawned child's output");
    }

    [Fact]
    public async Task Routing_PutsTheDaemonsTerminalsInTheHost_AndADroppedConnectionLeavesThemRunningUnheld()
    {
        var options = NewOptions(_root);
        _pipes.Add(options.PipeName);
        PtyHostRouting.Configure(options);

        var connection = await PortaPtySpawn.SpawnAsync(Ticker(), CancellationToken.None);
        var hosted = Assert.IsType<HostPtyConnection>(connection);
        await ReadUntilAsync(hosted, new StringBuilder(), s => MaxTick(s) >= 1, "ticks through routing");

        // The daemon dies without a word. What becomes of the terminal is the next daemon's decision (CrashRecoveryTests).
        await PtyHostRouting.DropConnectionForTestsAsync();
        Assert.True(IsAlive(hosted.Pid), "the terminal outlived its daemon's connection");
        var client = await ConnectAsync(options.PipeName);
        // The host lets go when it reads the end of the old connection, which can be after it has answered the new one.
        var sw = Stopwatch.StartNew();
        var session = Assert.Single(await client.ListAsync(CancellationToken.None));
        while (session.Attached && sw.Elapsed < TestTimeouts.Hang)
        {
            await Task.Delay(50);
            session = Assert.Single(await client.ListAsync(CancellationToken.None));
        }
        Assert.False(session.Attached);
        Assert.False(session.Noted);
    }

    [Fact]
    public async Task ANote_IsTheHolders_OutlivesIt_AndSaysHowFarOutputWasSent()
    {
        var (options, first) = await StartHostAsync();
        var held = await first.SpawnAsync(Ticker(), CancellationToken.None);
        await ReadUntilAsync(held, new StringBuilder(), s => MaxTick(s) >= 2, "ticks");
        Assert.True(await first.NoteAsync(held.Session, "one", CancellationToken.None));
        Assert.True(await first.NoteAsync(held.Session, "two", CancellationToken.None));
        Assert.False(await first.NoteAsync(held.Session, new string('x', BeagleTerm.PtyHost.Protocol.PtyHostProtocol.MaxNoteChars + 1), CancellationToken.None));

        var second = await ConnectAsync(options.PipeName);
        Assert.False(await second.NoteAsync(held.Session, "not yours", CancellationToken.None));
        var consumed = held.Consumed;
        await first.DisposeAsync();

        var note = await second.ReadNoteAsync(held.Session, CancellationToken.None);
        Assert.Equal("two", note?.Note);
        Assert.True(note!.SentTo >= consumed, $"sent to {note.SentTo}, consumed {consumed}");
    }
}
