using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using BeagleTerm.SessionServer;
using BeagleTerm.SessionServer.PtyHost;
using BeagleTerm.Tests.Helpers;
using BeagleTerm.Tests.Sessions;
using Microsoft.Extensions.Time.Testing;
using Xunit;
using Daemon = BeagleTerm.SessionServer.SessionServer;

namespace BeagleTerm.Tests.PtyHosting;

/// <summary>
/// A program in the PTY host that writes more than the host keeps while the session server takes nothing. The host used to
/// read on and write over what it had not sent; a listing then lost lines out of its middle, and nothing said so.
///
/// <para>The session server is held still with a gate, so the output piles up every time and not when a machine happens to be
/// slow. The gate opens when the program has either written everything (a host that reads on) or waits (one that does not).
/// Model: tests/Statewalk/models/checked/host-output-flow.kdl.</para>
/// </summary>
[Trait("Category", "Integration")]
[Collection("PtyHost")]
public sealed partial class HostOutputFlowTests : IAsyncLifetime
{
    private const int KeptByTheHost = 1024 * 1024;
    /// <summary>How much of that output fills by itself: the rest is kept for input.</summary>
    private const int ReadAhead = KeptByTheHost - BeagleTerm.PtyHost.RingRoom.InputReserve;
    private readonly ShortSocketDir _temp = ShortSocketDir.Create("hostflow");
    private PtyHostRouting.Options? _options;

    private string Root => Path.Combine(_temp.Path, "r");
    private string In(string file) => Path.Combine(Root, file);

    public Task InitializeAsync()
    {
        Directory.CreateDirectory(Root);
        return Task.CompletedTask;
    }

    public async Task DisposeAsync()
    {
        await PtyHostRouting.ResetForTestsAsync();
        if (_options is not null && await PtyHostClient.ConnectAsync(_options.PipeName, TimeSpan.FromMilliseconds(500), CancellationToken.None) is { } c)
            await using (c)
            {
                foreach (var s in await c.ListAsync(CancellationToken.None))
                    c.SendControl(new System.Text.Json.Nodes.JsonObject { ["op"] = "close", ["session"] = s.Session });
                await Task.Delay(200);
            }
        _temp.Dispose();
    }

    // ── the program ──

    /// <summary>
    /// Numbered lines, far more than the host keeps. In a Unix terminal each is one row of the screen: the rest of it are
    /// colour codes, so the screen still holds every line at the end. ConPTY takes such codes out, so there it is plain text.
    /// Plain, for a pipes process, it is less than what the session server keeps of one (DetachBufferLimits.MaxBytes).
    /// </summary>
    private int WriteListing(bool plain)
    {
        var (lines, rest) = OperatingSystem.IsWindows()
            ? (plain ? 16_000 : 30_000, new string('x', 88))
            : plain ? (330, new string('x', 5_000)) : (450, string.Concat(Enumerable.Repeat("\u001b[0m", 1_250)));
        File.WriteAllText(In("listing"), string.Concat(Enumerable.Range(1, lines).Select(i => $"line-{i:D6} {rest}\n")));
        Assert.InRange(new FileInfo(In("listing")).Length, 3 * KeptByTheHost / 2, plain ? BeagleTerm.SessionServer.DetachBufferLimits.MaxBytes : long.MaxValue);
        return lines;
    }

    /// <summary>
    /// Waits for "go", writes the listing, says "done", and ends on "end". With dd, not cat: the cat of uutils enlarges the pipe
    /// it writes to from 64 KB to 1 MB, which then holds what these tests need the host to run out of room for.
    /// </summary>
    private (string App, string[] Args) Program() => OperatingSystem.IsWindows()
        ? ("powershell.exe", ["-NoLogo", "-NoProfile", "-Command",
            $"while (!(Test-Path '{In("go")}')) {{ Start-Sleep -Milliseconds 50 }}; cmd /c type '{In("listing")}'; " +
            $"New-Item -ItemType File '{In("done")}' | Out-Null; while (!(Test-Path '{In("end")}')) {{ Start-Sleep -Milliseconds 50 }}"])
        : ("/bin/sh", ["-c", $"while [ ! -e '{In("go")}' ]; do sleep 0.05; done; dd if='{In("listing")}' bs=16k 2>/dev/null; : > '{In("done")}'; " +
            $"while [ ! -e '{In("end")}' ]; do sleep 0.05; done"]);

    private void Say(string word) => File.WriteAllText(In(word), "");

    // ── the host ──

    private void UseHost(params string[] extra) => PtyHostRouting.Configure(_options = PtyHostTests.NewOptions(Root, extra));

    private async Task<PtyHostClient> ConnectAsync()
    {
        PtyHostClient? client = null;
        await UntilAsync(async () => (client = await PtyHostClient.ConnectAsync(_options!.PipeName, TimeSpan.FromMilliseconds(500), CancellationToken.None)) is not null,
            "the host to answer");
        return client!;
    }

    private bool HostSaid(string line)
    {
        using var log = new StreamReader(new FileStream(_options!.LogPath!, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete));
        return log.ReadToEnd().Contains(line, StringComparison.Ordinal);
    }

    /// <summary>Whether the host holds a program up. False as well when its answer took longer than the client waits: ask again.</summary>
    private static async Task<bool> WaitsAsync(PtyHostClient client)
    {
        try { return (await client.ListAsync(CancellationToken.None)).Any(s => s.Waiting); }
        catch (TimeoutException) { return false; }
    }

    private static async Task UntilAsync(Func<Task<bool>> condition, string what)
    {
        var sw = Stopwatch.StartNew();
        while (!await condition())
        {
            if (sw.Elapsed > TestTimeouts.Hang) throw new TimeoutException($"timed out waiting for {what}");
            await Task.Delay(50);
        }
    }

    // ── what arrived ──

    [GeneratedRegex(@"line-(\d{6})|earlier output is missing: [\d,]+ (?:KB|bytes) could not be kept")]
    private static partial Regex LineOrGap();

    /// <summary>
    /// Every line from <paramref name="first"/> (any, when 0) to <paramref name="last"/>, in order. A line may only be missing
    /// where the text says so. Returns how often it does.
    /// </summary>
    private static int AssertInOrder(string text, int first, int last, string where)
    {
        var (previous, gaps, said) = (first - 1, 0, false);
        foreach (Match m in LineOrGap().Matches(text))
        {
            if (!m.Groups[1].Success)
            {
                gaps++;
                said = true;
                continue;
            }
            var n = int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture);
            if (previous >= 0 && !said) Assert.True(n == previous + 1, $"{where}: line {n} follows line {previous}, and nothing says that output is missing");
            else Assert.True(n > previous, $"{where}: line {n} after line {previous}");
            (previous, said) = (n, false);
        }
        Assert.True(previous == last, $"{where}: ends at line {previous} of {last}");
        return gaps;
    }

    /// <summary>A window over the wire: it takes everything as it comes and says so.</summary>
    private sealed class Window(DaemonWireClient wire) : IAsyncDisposable
    {
        private int _acked;

        public static async Task<Window> OpenAsync(Daemon daemon) => new(await DaemonWireClient.ConnectAsync(daemon));

        public async Task<JsonElement> AskAsync(string method, object parameters)
        {
            var reply = await wire.RequestAsync(method, parameters);
            Assert.False(reply.TryGetProperty("error", out var error), $"{method}: {error}");
            return reply.GetProperty("result");
        }

        public async Task<string> SpawnAsync((string App, string[] Args) program, bool usePty)
        {
            var sm = (await AskAsync("sm.connect", new { connectionKind = "local" })).GetProperty("sessionManagerId").GetString();
            var id = (await AskAsync("process.spawn", new { sessionManagerId = sm, cols = 120, rows = 30, command = program.App, args = program.Args, usePty }))
                .GetProperty("processId").GetString()!;
            if (usePty)
                Assert.True((await AskAsync("process.ackOutput", new { processId = id, bytes = 0 })).GetProperty("applied").GetBoolean(),
                    "the server takes the acknowledgement of whom it told of the terminal");
            return id;
        }

        public string Text(string id) => Encoding.UTF8.GetString(Bytes(id));

        public byte[] Bytes(string id) => wire.Notifications().Where(n => Is(n, "process.output", id))
            .SelectMany(n => n.GetProperty("params").GetProperty("data").GetBytesFromBase64()).ToArray();

        private static bool Is(JsonElement n, string method, string id) =>
            n.GetProperty("method").GetString() == method && n.GetProperty("params").GetProperty("processId").GetString() == id;

        public bool Ended(string id) => wire.Notifications().Any(n => Is(n, "process.exited", id));

        public async Task<string> ReadToAsync(string id, int line, bool usePty)
        {
            var last = $"line-{line:D6}";
            await UntilAsync(async () =>
            {
                var bytes = Bytes(id);
                if (usePty && bytes.Length > _acked)
                {
                    await AskAsync("process.ackOutput", new { processId = id, bytes = bytes.Length - _acked });
                    _acked = bytes.Length;
                }
                return Encoding.UTF8.GetString(bytes).Contains(last, StringComparison.Ordinal);
            }, last);
            return Text(id);
        }

        public ValueTask DisposeAsync() => wire.DisposeAsync();
    }

    /// <summary>What a window that comes later is shown: the server's screen of a terminal, the kept stream of a pipes process.</summary>
    /// <remarks>
    /// A terminal's output is read off a screen, as a window does. The server may still be reading when the window comes, so
    /// the snapshot can end inside a line's number; the codes that end every snapshot then stand between its two halves.
    /// </remarks>
    private static async Task<string> ShownLaterAsync(Daemon daemon, string id, int last, bool usePty)
    {
        await using var later = await Window.OpenAsync(daemon);
        await later.AskAsync("process.attach", new { processId = id, cols = 120, rows = 30 });
        if (!usePty) return await later.ReadToAsync(id, last, usePty: false);
        var shown = "";
        await UntilAsync(() => Task.FromResult((shown = OnAScreen(later.Bytes(id))).Contains($"line-{last:D6}", StringComparison.Ordinal)),
            $"line {last} on the screen");
        return shown;
    }

    private static string OnAScreen(params byte[][] output)
    {
        var screen = new PtyScreen("later-window", 120, 30);
        foreach (var bytes in output) screen.Feed(bytes);
        return screen.TryTailText(int.MaxValue, int.MaxValue)!;
    }

    [Fact]
    public void ALineTheSnapshotCutInTwo_IsWholeOnTheScreen()
    {
        var server = new PtyScreen("server", 120, 30);
        server.Feed("line-000001\r\nline-0000"u8);
        var snapshot = Convert.FromBase64String(server.TrySerialize()!);
        var rest = "02\r\nline-000003"u8.ToArray();

        Assert.DoesNotContain("line-000002", Encoding.UTF8.GetString([.. snapshot, .. rest]));
        Assert.Equal(0, AssertInOrder(OnAScreen(snapshot, rest), 1, 3, "the screen"));
    }

    private static async Task<string> TranscriptAsync(Daemon daemon, string id)
    {
        await daemon.FlushTranscriptsForTestsAsync();
        // A header line in JSON, then one line of base64 per chunk.
        var chunks = daemon.ReadAllTranscriptsForTests().Split('\n').Where(l => l.Length > 0 && l[0] != '{');
        return Encoding.UTF8.GetString(chunks.SelectMany(Convert.FromBase64String).ToArray());
    }

    /// <summary>Holds the server's reading, lets the program write, and opens the gate once <paramref name="when"/> holds.</summary>
    private async Task WriteWhileNothingIsTakenAsync(Func<PtyHostClient, Task<bool>> when, string what)
    {
        var server = await PtyHostRouting.ExistingAsync(CancellationToken.None);
        Assert.NotNull(server);
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        server.ReadsHeldForTests = gate.Task;
        try
        {
            await using var looker = await ConnectAsync();
            Say("go");
            await UntilAsync(() => when(looker), what);
        }
        finally
        {
            server.ReadsHeldForTests = null;
            gate.SetResult();
        }
    }

    private bool Wrote => File.Exists(In("done"));

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task OutputTheServerIsSlowToTake_ArrivesWhole(bool usePty)
    {
        var lines = WriteListing(plain: !usePty);
        UseHost();
        await using var daemon = Daemon.CreateIsolatedForTests();
        string id;
        await using (var window = await Window.OpenAsync(daemon))
        {
            id = await window.SpawnAsync(Program(), usePty);

            await WriteWhileNothingIsTakenAsync(async host => Wrote || await WaitsAsync(host), "the program to be held up, or done");

            var text = await window.ReadToAsync(id, lines, usePty);
            Assert.Equal(0, AssertInOrder(text, 1, lines, "the window"));
        }

        var shown = await ShownLaterAsync(daemon, id, lines, usePty);
        // On Windows the listing is longer than what a screen keeps, so it starts further on there.
        Assert.Equal(0, AssertInOrder(shown, usePty && OperatingSystem.IsWindows() ? 0 : 1, lines, "the screen"));
        if (!usePty) Assert.Equal(0, AssertInOrder(await TranscriptAsync(daemon, id), 1, lines, "the record"));
        Say("end");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ProgramThatIsHeldUpTooLong_RunsOn_AndWhatIsLostIsSaidEverywhere(bool usePty)
    {
        var lines = WriteListing(plain: !usePty);
        UseHost("--longest-wait-ms", "300");
        await using var daemon = Daemon.CreateIsolatedForTests();
        string id;
        await using (var window = await Window.OpenAsync(daemon))
        {
            id = await window.SpawnAsync(Program(), usePty);

            await WriteWhileNothingIsTakenAsync(_ => Task.FromResult(Wrote), "the program to run on to its end though nobody takes its output");

            Assert.Equal(1, AssertInOrder(await window.ReadToAsync(id, lines, usePty), 1, lines, "the window"));
        }

        var shown = await ShownLaterAsync(daemon, id, lines, usePty);
        if (!usePty || !OperatingSystem.IsWindows()) Assert.Equal(1, AssertInOrder(shown, 1, lines, "the screen"));
        if (!usePty) Assert.Equal(1, AssertInOrder(await TranscriptAsync(daemon, id), 1, lines, "the record"));
        Say("end");
    }

    /// <summary>A terminal nobody looks at is not held up: the session server takes its output whether or not a window does.</summary>
    [Fact]
    public async Task ATerminalWithoutAWindow_RunsToItsEnd()
    {
        var lines = WriteListing(plain: false);
        UseHost("--longest-wait-ms", $"{4 * TestTimeouts.Hang.TotalMilliseconds:0}");
        await using var daemon = Daemon.CreateIsolatedForTests();
        string id;
        await using (var window = await Window.OpenAsync(daemon)) id = await window.SpawnAsync(Program(), usePty: true);

        Say("go");
        await UntilAsync(() => Task.FromResult(Wrote), "the program to write everything with no window attached");

        Assert.Equal(0, AssertInOrder(await ShownLaterAsync(daemon, id, lines, usePty: true), OperatingSystem.IsWindows() ? 0 : 1, lines, "the screen"));
        Say("end");
    }

    /// <summary>
    /// A window that stopped holds its program up only until the session server gives up on it (OutputAckStallLimit). The host's
    /// own limit is longer than this test waits, so nothing else can let the program go on.
    /// </summary>
    [Fact]
    public async Task AWindowThatStopped_HoldsTheProgramUp_OnlyUntilTheServerGivesUpOnIt()
    {
        WriteListing(plain: false);
        UseHost("--longest-wait-ms", $"{4 * TestTimeouts.Hang.TotalMilliseconds:0}");
        await using var daemon = Daemon.CreateIsolatedForTests();
        await using var window = await Window.OpenAsync(daemon);
        var id = await window.SpawnAsync(Program(), usePty: true);
        Assert.True(daemon.ProcessHandlerForTests.TryGetLiveProcess(id, out var process));
        var clock = new FakeTimeProvider();
        process.Pump.StallClock = clock;
        await using var looker = await ConnectAsync();

        Say("go"); // and the window never says that it has shown anything
        await UntilAsync(() => Task.FromResult(process.Pump.ReaderAwaitingAck), "the server to wait for the window");
        await UntilAsync(() => WaitsAsync(looker), "the program to be held up");
        Assert.False(Wrote, "held up, the program still has output to write");
        Assert.True(process.Pump.ReaderAwaitingAck, "it is the window the server waits for");

        clock.Advance(TimeSpan.FromSeconds(5));
        await UntilAsync(() => Task.FromResult(Wrote), "the program to go on without the window");
        Assert.False(process.Pump.OutputAcksEnabled, "the server has given up on the window");
        Say("end");
    }

    /// <summary>
    /// The server goes while the program is held up. The next one goes on where the output ends that the first had in its screen;
    /// what the first had accepted and not read is still in the host.
    /// </summary>
    [SkippableFact]
    public async Task AServerThatCrashes_WhileTheProgramIsHeldUp_IsFollowedByOneThatLosesNothing()
    {
        Skip.If(OperatingSystem.IsWindows(), "the screen has to hold every line");
        var lines = WriteListing(plain: false);
        UseHost("--longest-wait-ms", $"{4 * TestTimeouts.Hang.TotalMilliseconds:0}");
        var first = await StartAsync(Daemon.CreateIsolatedForTests());
        Daemon? next = null;
        try
        {
            string id;
            await using (var window = await Window.OpenAsync(first)) id = await window.SpawnAsync(Program(), usePty: true);
            await first.WriteCrashNotesAsync();
            var server = await PtyHostRouting.ExistingAsync(CancellationToken.None);
            var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            server!.ReadsHeldForTests = gate.Task;
            await using (var looker = await ConnectAsync())
            {
                Say("go");
                await UntilAsync(() => WaitsAsync(looker), "the program to be held up");
            }

            await first.CrashForTestsAsync();
            first.KeepStateRootOnDisposeForTests = true;
            await first.DisposeAsync();
            gate.SetResult();
            next = await StartAsync(Daemon.CreateSuccessorForTests(first));

            Assert.Equal(0, AssertInOrder(await ShownLaterAsync(next, id, lines, usePty: true), 1, lines, "the next server's screen"));
            Assert.True(Wrote, "and the program went on");
            Say("end");
        }
        finally
        {
            await first.DisposeAsync();
            if (next is not null) await next.DisposeAsync();
        }

    }

    private static async Task<Daemon> StartAsync(Daemon daemon)
    {
        daemon.CrashRecovery = true;
        daemon.TakesCrashLeftovers = true;
        await daemon.StartAsync();
        return daemon;
    }

    /// <summary>
    /// The server goes after it has stored a whole ring of output, and before it leaves the next note. The host counts from the
    /// note again, where the next server attaches: what that one replays has to be acknowledged too, or the host has no room for
    /// the program's next output and the server hears nothing it could acknowledge.
    /// </summary>
    [SkippableFact]
    public async Task AServerThatCrashes_WithAWholeRingStoredSinceItsNote_DoesNotLeaveTheProgramWaiting()
    {
        Skip.If(OperatingSystem.IsWindows(), "how much a program's output is in the host is only known on Unix");
        UseHost("--longest-wait-ms", $"{4 * TestTimeouts.Hang.TotalMilliseconds:0}");
        var first = await StartAsync(Daemon.CreateIsolatedForTests());
        Daemon? next = null;
        try
        {
            await using (var window = await Window.OpenAsync(first))
                await window.SpawnAsync(("/bin/sh", ["-c", $"stty -opost -echo; while [ ! -e '{In("go")}' ]; do sleep 0.05; done; " +
                    $"head -c {KeptByTheHost} /dev/zero | tr '\\0' x; while [ ! -e '{In("more")}' ]; do sleep 0.05; done; " +
                    $"head -c 200000 /dev/zero | tr '\\0' y; : > '{In("done")}'; while [ ! -e '{In("end")}' ]; do sleep 0.05; done"]), usePty: true);
            first.StopCrashNotesForTests();
            await first.WriteCrashNotesAsync();
            await using (var looker = await ConnectAsync())
            {
                var session = Assert.Single(await looker.ListAsync(CancellationToken.None)).Session;
                Say("go");
                await UntilAsync(async () => (await looker.ReadNoteAsync(session, CancellationToken.None))?.StoredTo == KeptByTheHost, "the server to store it all");
            }

            await first.CrashForTestsAsync();
            first.KeepStateRootOnDisposeForTests = true;
            await first.DisposeAsync();
            next = await StartAsync(Daemon.CreateSuccessorForTests(first));
            Say("more");

            await UntilAsync(() => Task.FromResult(Wrote), "the program to go on");
            Say("end");
        }
        finally
        {
            await first.DisposeAsync();
            if (next is not null) await next.DisposeAsync();
        }
    }

    // ── the host alone ──

    /// <summary>A terminal in a host of its own whose only client has gone, and which has output for the next one.</summary>
    private async Task<(uint Session, int Pid)> StartWithoutTakerAsync(Porta.Pty.PtyOptions program, params string[] extra)
    {
        _options = PtyHostTests.NewOptions(Root, extra);
        PtyHostRouting.Start(_options);
        await using var client = await ConnectAsync();
        var connection = await client.SpawnAsync(program, CancellationToken.None);
        return (connection.Session, connection.Pid);
    }

    /// <summary>Takes everything as a session server does, which says after each read that it has stored it.</summary>
    private static async Task<string> ReadToEndAsync(HostPtyConnection connection)
    {
        using var all = new MemoryStream();
        using var limit = new CancellationTokenSource(TestTimeouts.Hang);
        var buffer = new byte[16 * 1024];
        while (await connection.ReaderStream.ReadAsync(buffer, limit.Token) is > 0 and var n)
        {
            all.Write(buffer, 0, n);
            connection.Stored();
        }
        return Encoding.UTF8.GetString(all.ToArray());
    }

    /// <summary>
    /// The next server replays silently what one before it had stored, and takes the rest as new. One that goes while it takes
    /// over has acknowledged nothing yet: that must not turn a bell that was raised into a new one.
    /// </summary>
    [SkippableFact]
    public async Task WhatWasStored_StaysSo_WhenTheNextServerGoesBeforeItSaysAnything()
    {
        Skip.If(OperatingSystem.IsWindows(), "how much a program's output is in the host is only known on Unix");
        _options = PtyHostTests.NewOptions(Root);
        PtyHostRouting.Start(_options);
        uint session;
        int pid;
        await using (var first = await ConnectAsync())
        {
            var connection = await first.SpawnAsync(PtyHostTests.Shell("stty -opost; printf hello; sleep 600"), CancellationToken.None);
            (session, pid) = (connection.Session, connection.Pid);
            Assert.True(await first.NoteAsync(session, "note", CancellationToken.None));
            var buffer = new byte[16];
            while (connection.Consumed < 5) Assert.NotEqual(0, await connection.ReaderStream.ReadAsync(buffer).AsTask().WaitAsync(TestTimeouts.Hang));
            connection.Stored();
            await UntilAsync(async () => (await first.ReadNoteAsync(session, CancellationToken.None))?.StoredTo == 5, "the host to hear it");
        }
        await using (var second = await ConnectAsync())
            await second.AttachAsync(session, 0, pid, CancellationToken.None);

        await using var third = await ConnectAsync();
        Assert.Equal(5, (await third.ReadNoteAsync(session, CancellationToken.None))?.StoredTo);
    }

    [Fact]
    public async Task AServerThatAttaches_EndsTheWaitAtOnce_AndGetsEverything()
    {
        var lines = WriteListing(plain: false);
        var (app, args) = Program();
        var program = PtyHostTests.Shell("");
        (program.App, program.CommandLine) = (app, args);
        // Longer than this test may take: only the attach can end the wait.
        var (session, pid) = await StartWithoutTakerAsync(program, "--longest-wait-ms", $"{4 * TestTimeouts.Hang.TotalMilliseconds:0}");
        await using var client = await ConnectAsync();
        Say("go");
        Say("end");
        await UntilAsync(() => WaitsAsync(client), "the program to be held up with no server attached");

        var taken = await client.AttachAsync(session, 0, pid, CancellationToken.None);

        Assert.Equal(0, AssertInOrder(await ReadToEndAsync(taken), 1, lines, "the server that attached"));
        Assert.Equal(0, taken.TakeLost());
    }

    /// <summary>
    /// A session server that has stopped reading, and has not gone, keeps nothing from the one that takes its place: the host
    /// is still in the middle of a write to it. Some output may have gone to it, and is then said to be missing.
    /// </summary>
    [Fact]
    public async Task AServerThatStoppedReading_DoesNotHoldUpTheOneThatTakesItsPlace()
    {
        var lines = WriteListing(plain: false);
        var (app, args) = Program();
        var program = PtyHostTests.Shell("");
        (program.App, program.CommandLine) = (app, args);
        var (session, pid) = await StartWithoutTakerAsync(program, "--longest-wait-ms", $"{4 * TestTimeouts.Hang.TotalMilliseconds:0}");
        await using var stuck = await ConnectAsync();
        await stuck.AttachAsync(session, 0, pid, CancellationToken.None);
        stuck.ReadsHeldForTests = Task.Delay(Timeout.Infinite);
        await using var client = await ConnectAsync();
        Say("go");
        Say("end");
        await UntilAsync(() => WaitsAsync(client), "the program to be held up behind a server that does not read");

        var taken = await client.AttachAsync(session, 0, pid, CancellationToken.None);

        AssertInOrder(await ReadToEndAsync(taken), 0, lines, "the server that took its place");
    }

    /// <summary>
    /// The program has written its last bytes and ended, and the host has no room to read them. The end is not told as if the
    /// terminal had gone quiet: they are still in it.
    /// </summary>
    [SkippableFact]
    public async Task AProgramThatEndsWhileTheHostIsFull_IsReadToItsLastByte()
    {
        Skip.If(OperatingSystem.IsWindows(), "how much a terminal holds by itself is only known on Unix");
        // In three steps, each into a terminal with room for it. All at once, the last write sometimes sleeps until somebody
        // reads again, although it would fit, and the program doesn't end.
        const int fill = ReadAhead - 1024, over = 2048;
        const int total = fill + over + 4;
        string Wait(string word) => $"while [ ! -e '{In(word)}' ]; do sleep 0.05; done";
        var (session, pid) = await StartWithoutTakerAsync(PtyHostTests.Shell(
            $"stty -opost; {Wait("go")}; head -c {fill} /dev/zero | tr '\\0' x; : > '{In("filled")}'; " +
            $"{Wait("more")}; head -c {over} /dev/zero | tr '\\0' x; {Wait("last")}; printf LAST; : > '{In("done")}'"));
        await using var client = await ConnectAsync();
        Say("go");
        await UntilAsync(() => Task.FromResult(File.Exists(In("filled"))), "the ring to be nearly full");
        Say("more");
        await UntilAsync(() => WaitsAsync(client), "the host to be full");
        Say("last");
        await UntilAsync(async () => Wrote && await WaitsAsync(client), "the program to end while the host is full");
        await Task.Delay(BeagleTerm.PtyHost.ExitDrain.Quiet + TimeSpan.FromSeconds(1));

        var text = await ReadToEndAsync(await client.AttachAsync(session, 0, pid, CancellationToken.None));

        Assert.Equal(total, text.Length);
        Assert.EndsWith("LAST", text);
    }

    /// <summary>Held up, a terminal still takes keys and a new size, and passes on Ctrl+C.</summary>
    [SkippableFact]
    public async Task AProgramThatIsHeldUp_StillGetsKeysSizeAndCtrlC()
    {
        Skip.If(OperatingSystem.IsWindows(), "the program is a Unix shell script");
        WriteListing(plain: false);
        // The listing over and over in the background; one part waits for a new size, one for a line, and then one for the interrupt.
        var (session, pid) = await StartWithoutTakerAsync(PtyHostTests.Shell(
            $"while :; do cat '{In("listing")}'; done & " +
            $"(trap \": > '{In("resized")}'\" WINCH; while [ ! -e '{In("resized")}' ]; do sleep 0.05; done) & " +
            $"trap \": > '{In("interrupted")}'\" INT; read line; [ \"$line\" = hello ] && : > '{In("typed")}'; while :; do sleep 0.05; done"),
            "--longest-wait-ms", $"{4 * TestTimeouts.Hang.TotalMilliseconds:0}");
        await using var looker = await ConnectAsync();
        await UntilAsync(() => WaitsAsync(looker), "the program to be held up");
        // Attached and held still, so the wait goes on while the terminal is used.
        await using var client = await ConnectAsync();
        var terminal = await client.AttachAsync(session, 0, pid, CancellationToken.None);
        client.ReadsHeldForTests = Task.Delay(Timeout.Infinite);
        await UntilAsync(() => WaitsAsync(looker), "it to be held up again behind a server that takes nothing");

        // The reply to this cannot come while nothing is read, and must not hold up what follows.
        var noted = client.NoteAsync(session, "a note", CancellationToken.None);
        terminal.Resize(100, 40);
        await UntilAsync(() => Task.FromResult(File.Exists(In("resized"))), "the new size to reach the program");
        terminal.WriterStream.Write("hello\n"u8);
        await UntilAsync(() => Task.FromResult(File.Exists(In("typed"))), "the line to reach the program");
        terminal.WriterStream.Write("\u0003"u8);
        await UntilAsync(() => Task.FromResult(File.Exists(In("interrupted"))), "Ctrl+C to reach the program");
        await UntilAsync(() => WaitsAsync(looker), "it to be held up still");
        Assert.False(noted.IsCompletedSuccessfully, "nothing was read, so the reply is still to come");
    }

    /// <summary>
    /// On Windows closing a pseudoconsole waits until its output has been read, so a host that is not reading it would never
    /// come back from that.
    /// </summary>
    [Theory]
    [InlineData("kill")]
    [InlineData("close")]
    public async Task AProgramThatIsHeldUp_CanBeEnded(string how)
    {
        var endless = OperatingSystem.IsWindows()
            ? "$x = 'x' * 78; while ($true) { [Console]::Out.WriteLine($x) }"
            : "while :; do echo xxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxx; done";
        var (session, pid) = await StartWithoutTakerAsync(PtyHostTests.Shell(endless), "--longest-wait-ms", $"{4 * TestTimeouts.Hang.TotalMilliseconds:0}");
        await using var client = await ConnectAsync();
        await UntilAsync(() => WaitsAsync(client), "the program to be held up");

        if (how == "kill") await client.KillAsync(session, tree: true, TimeSpan.FromSeconds(1), CancellationToken.None).WaitAsync(TestTimeouts.Hang);
        else client.SendControl(new System.Text.Json.Nodes.JsonObject { ["op"] = "close", ["session"] = session });

        await UntilAsync(() => Task.FromResult(!LiveUpgradeTests.IsAlive(pid)), "the program to end");
        if (how == "close") await UntilAsync(() => Task.FromResult(HostSaid($"session {session} closed{Environment.NewLine}")), "the host to be done with closing the terminal");
        else await ReadToEndAsync(await client.AttachAsync(session, 0, pid, CancellationToken.None));
    }
}
