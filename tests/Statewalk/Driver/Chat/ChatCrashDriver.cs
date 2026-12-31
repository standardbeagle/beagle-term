using System.Text;
using System.Text.Json.Nodes;
using BeagleTerm.SessionServer;
using BeagleTerm.SessionServer.LiveUpgrade;
using BeagleTerm.SessionServer.PtyHost;
using BeagleTerm.SessionServer.Secrets;
using BeagleTerm.Tests.Helpers;
using Daemon = BeagleTerm.SessionServer.SessionServer;

namespace BeagleTerm.Statewalk;

/// <summary>
/// models/chat-crash.kdl: a chat (a bash program that speaks the line protocol) in a real PTY host, and one real session server after
/// another that holds it, on one state root. A server crashes as in CrashRecoveryTests: its socket and its host connection go, it says
/// nothing, and the disk takes nothing more of what it had queued. Linux only.
///
/// The output <c>c</c> is the end of a turn, with a leased secret in it. A second prompt stands behind that turn, so the count of ended turns
/// tells a reader that had <c>c</c> once from one that had it twice.
///
/// Pause points: process.output.read = the chat's read loop is about to read; it comes there only once it may.
/// Bindings: read and readForTheFile = the loop goes on, by one read; store and refuse = the transcript's writer, held at <c>c</c>, writes it
/// or meets a full disk; sayMissing = the chat says one more line, which is stored; note = <c>WriteCrashNotesAsync</c>; lend = the lease cache is
/// given the secret, as by the vault or a window; crash, takeOver* = the above, and a new server's start; takeOverWithoutItsReaders = as many more
/// servers go down as it takes; stopForAnUpgrade and goOnAfterAnUpgrade = the two halves of <c>server.upgrade</c>.
/// Observed: where in the host's stream the server has read to and its note stands, the transcript on disk, the server's turn count, the lease
/// cache. A role the model forbids an action is refused here: these are the server's own steps, for which there is no request.
/// </summary>
sealed class ChatCrashDriver : IScenarioDriver
{
    public const string Fixture = "one-chat-in-the-host";
    private const string Reading = "process.output.read", SecretName = "STATEWALK_CHAT_SECRET";

    private static PtyHostRouting.Options? s_host;

    /// <summary>
    /// One host for the whole run: it copies its program before its first start. It ends by itself soon after the run. Its socket stands
    /// beside the servers', for a run's temp directory can be too long a path for one.
    /// </summary>
    private static PtyHostRouting.Options HostBeside(string serverSocket)
    {
        var root = Path.Combine(Path.GetDirectoryName(Environment.GetEnvironmentVariable("BEAGLE_SERVER_LOG"))!, "ptyhost");
        return new PtyHostRouting.Options(Path.Combine(Path.GetDirectoryName(serverSocket)!, "sw-host-" + Guid.NewGuid().ToString("N")[..8]),
            Path.Combine(AppContext.BaseDirectory, PtyHostRouting.HostDirName), Path.Combine(root, "install"), Path.Combine(root, "host.log"), ["--idle-seconds", "15"]);
    }

    private readonly SeamControl _seams = new();
    private readonly string _secretA = "sk-" + Guid.NewGuid().ToString("N"), _secretB = Guid.NewGuid().ToString("N");
    private readonly TaskCompletionSource _rebuild = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly List<Daemon> _servers = [];
    private Daemon? _server;
    private Disk _disk = null!;
    private DaemonWireClient? _window;
    private (Daemon Next, Disk Disk, LiveUpgradeLaunch Launch, Task<Daemon.UpgradeOutcome> Outcome)? _upgrade;
    private string _chat = "", _file = "";
    /// <summary>The chat's session in the PTY host; null until it runs there.</summary>
    private uint? _session;
    private int _pid;
    /// <summary>Where <c>c</c> begins in the host's stream, and how far a server had read when the last one went down.</summary>
    private long _begin, _readTo;

    /// <summary>The chat's read loop in the server that runs, as an actor. Each server's is one of its own: a loop let go as its server goes down is not taken for the next one's.</summary>
    private string _reader = "";

    /// <summary>One server's disk: it holds the writer at the next line of the chat when told to, and takes nothing after a crash.</summary>
    private sealed class Disk(SeamControl seams)
    {
        private readonly ManualResetEventSlim _go = new(false);
        private volatile bool _hold, _held, _refuse, _refused, _gone;

        public bool Held => _held;
        public bool Refused => _refused;
        public void HoldNext() => _hold = true;

        public void LetGo(bool refuse)
        {
            _refuse = refuse;
            _go.Set();
        }

        public void Crash()
        {
            _gone = true;
            _go.Set();
        }

        public void Appending(string path, string chat)
        {
            if (_hold && path == chat)
            {
                (_hold, _held) = (false, true);
                seams.Hold(_go, "the transcript's writer");
                (_held, _refused) = (false, _refuse);
                if (_refuse) throw new IOException("the scenario's disk is full");
            }
            if (_gone) throw new IOException("the server has crashed");
        }
    }

    public async Task<Reply?> StartAsync()
    {
        if (!OperatingSystem.IsLinux()) return Reply.Unsupported("the chat is a bash program");
        Daemon.ForgetLineageForTests();
        Lend();
        ReadAs("reader1");
        var first = Daemon.CreateIsolatedForTests();
        PtyHostRouting.Configure(s_host ??= HostBeside(first.SocketPath));
        HandoverHost.Manager.Transcripts = first.TranscriptsForTests; // as sm.connect sets it: every scenario has a store of its own
        first.SessionManagersForTests[HandoverHost.Manager.Id] = HandoverHost.Manager;
        (_server, _disk) = (first, Own(first));
        await first.StartAsync();

        // The secret is on the program's command line in two halves: whole, it is only in what the program says.
        var program = $$"""
            A={{_secretA}}; B={{_secretB}}
            while IFS= read -r line; do case "$line" in
              first) echo '{"type":"assistant","n":0}';;
              c) echo "{\"type\":\"result\",\"subtype\":\"success\",\"is_error\":false,\"said\":\"c\",\"key\":\"$A$B\"}";;
              more) echo '{"type":"assistant","n":1}';;
            esac; done
            """.ReplaceLineEndings("\n");
        _window = await DaemonWireClient.ConnectAsync(first, HandoverHost.Bound);
        var made = HandoverHost.Result(await _window.RequestAsync("process.spawn", new
        {
            sessionManagerId = HandoverHost.Manager.Id, command = "bash", args = new[] { "--norc", "--noprofile", "-c", program }, cwd = "/", cols = 80, rows = 24, usePty = false,
        }, HandoverHost.Bound), "process.spawn");
        _chat = made.GetProperty("processId").GetString()!;
        _pid = made.GetProperty("pid").GetInt32();
        _file = first.TranscriptsForTests!.PathFor(ManagedProcess.TranscriptKind, _chat);
        var chat = Held!;
        if (chat.Connection is not HostPtyConnection host) throw new InvalidOperationException("the chat does not run in the PTY host");
        _session = host.Session;

        Say("first", turn: true);
        await ReadOnceAsync();
        await first.FlushTranscriptsForTestsAsync();
        _begin = host.Consumed;
        await UntilAsync(async () =>
        {
            await first.WriteCrashNotesAsync();
            return await NotedAsync() == _begin;
        }, "the first note");
        Say("c", turn: true);
        await UntilAsync(async () => (await HostNoteAsync())?.SentTo > _begin, "the host has what the chat said");
        return null;
    }

    public async Task<Reply> PerformAsync(Request r)
    {
        SeamControl.Actor = _reader; // whatever these servers start
        if (r.Role is { } role && role != (r.Action == "lend" ? "window" : "server")) return Reply.Refused("role", "not its to do");
        if (r.Action is "goOnAfterAnUpgrade" != _upgrade is not null) return Reply.Refused("no-such-moment", "a live upgrade is, or is not, under way");
        if (r.Action!.StartsWith("takeOver", StringComparison.Ordinal))
        {
            if (_server is not null) return Reply.Refused("held", "a server holds the chat");
        }
        else if (_upgrade is null && _server is null) return Reply.Refused("down", "no server runs");
        switch (r.Action)
        {
            case "read":
            case "readForTheFile":
            {
                if (HasRead) return Reply.Refused("nothing-there", "the host has nothing more of it");
                if (await IsNotedAsync() != (r.Action == "readForTheFile")) return Reply.Refused("note", "the note says otherwise");
                if (_seams.ParkedAt(_reader) != Reading) return Reply.Refused("waits-for-secrets", "it does not read what it could not replace a secret in");
                _disk.HoldNext();
                await ReadOnceAsync();
                await UntilAsync(() => Task.FromResult(_disk.Held), "the writer has it");
                return Reply.Done();
            }
            case "store":
            case "refuse":
                if (!_disk.Held) return Reply.Refused("nothing-queued", "the writer has nothing");
                _disk.LetGo(refuse: r.Action == "refuse");
                await _server!.FlushTranscriptsForTestsAsync();
                return Reply.Done();
            case "sayMissing":
                if (Stored() != "Dropped") return Reply.Refused("nothing-missing", "the file lacks nothing it does not say");
                Say("more");
                await ReadOnceAsync();
                await _server!.FlushTranscriptsForTestsAsync();
                return Reply.Done();
            case "note":
            {
                var before = await NotedAsync();
                await _server!.WriteCrashNotesAsync();
                return await NotedAsync() > before && await IsNotedAsync() ? Reply.Done() : Reply.Refused("nothing-new", "the note stands where it stood");
            }
            case "lend":
                if (IsLent) return Reply.Refused("held", "the server has it");
                Lend();
                await SettledAsync();
                return Reply.Done();
            case "crash":
                await CrashAsync();
                return Reply.Done();
            case "stopForAnUpgrade":
                if (Stored() is "Queued" or "Dropped") return Reply.Refused("file-behind", "the file does not have all that was read");
                return await StopForAnUpgradeAsync();
            case "goOnAfterAnUpgrade":
            {
                var (next, disk, launch, outcome) = _upgrade!.Value;
                SecretLeaseCache.Process.Revoke(null); // the new server is another process, and holds none
                await launch.CompleteAsync(next);
                var said = await outcome.WaitAsync(HandoverHost.Bound);
                launch.Dispose();
                if (!said.Upgraded) throw new InvalidOperationException($"the hand-over failed at {said.Stage}: {said.Reason}");
                var old = _server!;
                (_server, _disk, _upgrade) = (next, disk, null);
                await EndAsync(old);
                await SettledAsync();
                return Reply.Done();
            }
            case "takeOver":
            case "takeOverAheadOfTheNote":
            case "takeOverBehindTheNote":
            case "takeOverAgain":
            {
                var filed = Stored() is "Once" or "Gap" or "Raw";
                if (filed != r.Action is "takeOver" or "takeOverAheadOfTheNote" || await IsNotedAsync() != r.Action is "takeOver" or "takeOverBehindTheNote")
                    return Reply.Refused("not-so", "the file and the note say otherwise");
                await TakeOverAsync();
                return Reply.Done();
            }
            case "takeOverWithoutItsReaders":
                if (!HasRead || Stored() != "Without") return Reply.Refused("not-so", "no server read it, or the file has it");
                while (CrashNote.Read((await HostNoteAsync())!.Note)!.Attempts < CrashNote.MaxAttempts)
                {
                    await TakeOverAsync();
                    await CrashAsync();
                }
                await TakeOverAsync();
                await _server!.FlushTranscriptsForTestsAsync();
                return Reply.Done();
            default:
                return Reply.Unsupported($"no binding for {r.Action}");
        }
    }

    public async Task<Reply> ObserveAsync(string machine, string instance)
    {
        var state = machine switch
        {
            "Output" => HasRead ? "Read" : "Sent",
            "File" => Stored(),
            "Readers" => Told(),
            "Note" => await IsNotedAsync() ? "After" : "Before",
            "Lease" => IsLent ? "Held" : "Gone",
            "Server" => _upgrade is not null ? "Replacing" : Held is not null ? "Up" : _server is null ? "Down" : "up without the chat",
            _ => null,
        };
        return state is null ? Reply.Fault($"no machine {machine}") : Reply.Ok(state, new() { ["chat"] = JsonValue.Create(_chat) });
    }

    // ---- What is so ------------------------------------------------------------------------------------------------

    private ManagedProcess? Held => _server is { } s && s.ProcessHandlerForTests.TryGetLiveProcess(_chat, out var held) ? held : null;
    private bool HasRead => (Held?.Connection is HostPtyConnection host ? host.Consumed : _readTo) > _begin;
    private static bool IsLent => SecretLeaseCache.Process.Snapshot().Any(l => l.Name == SecretName);
    private void Lend() => SecretLeaseCache.Process.Lease([new SecretLease(SecretName, [], _secretA + _secretB, SecretDelivery.Auto, DateTimeOffset.MaxValue)], replace: true);

    /// <summary>What the transcript says of <c>c</c>, and where it says nothing, what the writer of the server that runs does.</summary>
    private string Stored()
    {
        using var file = new StreamReader(new FileStream(_file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete));
        var said = string.Concat(file.ReadToEnd().Split('\n').Skip(1).Where(l => l.Trim().Length > 0)
            .Select(l => Encoding.UTF8.GetString(Convert.FromBase64String(l))));
        if (said.Contains(_secretA + _secretB, StringComparison.Ordinal)) return "Raw";
        var times = said.Split("\"said\":\"c\"").Length - 1;
        if (times > 0) return times == 1 ? "Once" : "Twice";
        if (said.Contains("could not be written here", StringComparison.Ordinal) || said.Contains("output is missing", StringComparison.Ordinal)) return "Gap";
        return _server is null ? "Without" : _disk.Held ? "Queued" : _disk.Refused ? "Dropped" : "Without";
    }

    /// <summary>What the running server's readers know: the first turn ended by <c>c</c>, or that they can't tell.</summary>
    private string Told()
    {
        if (Held?.Turns?.Snapshot() is not { } turns) return "Unaware";
        return turns.CompletedOrdinal switch
        {
            0 => turns.Uncertain || turns.TurnOrdinal == 0 ? "Aware" : "Unaware", // in doubt whether it ended, or begun anew
            1 => "Aware",
            _ => "Twice",
        };
    }

    private static async Task<PtyHostClient> HostAsync() =>
        await PtyHostRouting.ExistingAsync(CancellationToken.None) ?? throw new IOException("the PTY host is gone");
    private async Task<HostSessionNote?> HostNoteAsync() => await (await HostAsync()).ReadNoteAsync(_session!.Value, CancellationToken.None);
    private async Task<long> NotedAsync() => await HostNoteAsync() is { } kept && CrashNote.Read(kept.Note) is { } note ? note.Process!.Host!.Offset : -1;
    private async Task<bool> IsNotedAsync() => await NotedAsync() > _begin;

    // ---- What is done ----------------------------------------------------------------------------------------------

    private void Say(string line, bool turn = false)
    {
        var data = Convert.ToBase64String(Encoding.UTF8.GetBytes(line + "\n"));
        if (turn) Held!.WriteTurnStart(data);
        else Held!.WriteInput(data);
    }

    /// <summary>The read loop makes one read, and is back where it was with it done.</summary>
    private async Task ReadOnceAsync()
    {
        await UntilAsync(() => Task.FromResult(_seams.ParkedAt(_reader) == Reading), "the chat is read");
        _seams.Go(_reader);
        await UntilAsync(() => Task.FromResult(_seams.ParkedAt(_reader) == Reading), "one read of the chat");
    }

    /// <summary>The server that just began, or was just lent the secret, is about to read, or waits for the secret.</summary>
    private Task SettledAsync() => UntilAsync(() => Task.FromResult(_seams.ParkedAt(_reader) == Reading
        || !IsLent && Held?.Connection is HostPtyConnection { ReadingWaits: true }), "the chat's read loop");

    /// <summary>What is started from here on in the caller's flow reads as <paramref name="reader"/>, and stops before each read.</summary>
    private void ReadAs(string reader)
    {
        _reader = reader;
        _seams.Arm(reader, Reading);
        SeamControl.Actor = reader;
    }

    private Disk Own(Daemon server)
    {
        server.KeepStateRootOnDisposeForTests = true;
        server.RebuildGateForTests = _rebuild.Task;
        var disk = new Disk(_seams);
        server.TranscriptsForTests!.AppendingForTests = path => disk.Appending(path, _file);
        _servers.Add(server);
        return disk;
    }

    private async Task TakeOverAsync()
    {
        var next = Daemon.CreateSuccessorForTests(_servers[^1]);
        next.TakesCrashLeftovers = true;
        _disk = Own(next);
        ReadAs($"reader{_servers.Count}");
        await next.StartAsync();
        _server = next;
        if (Held is null) throw new InvalidOperationException("the new server did not take the chat over");
        await SettledAsync();
    }

    private async Task CrashAsync()
    {
        var server = _server!;
        _readTo = ((HostPtyConnection)Held!.Connection).Consumed;
        _disk.Crash();
        await server.CrashForTestsAsync();
        _server = null;
        SecretLeaseCache.Process.Revoke(null);
        _seams.Disarm(_reader);
        await EndAsync(server);
    }

    private async Task<Reply> StopForAnUpgradeAsync()
    {
        var old = _server!;
        var chat = Held!;
        var next = Daemon.CreateSuccessorForTests(old);
        var disk = Own(next);
        var outcome = HandoverHost.Begin(old, out var received);
        await UntilAsync(() => Task.FromResult(chat.IsFrozen || outcome.IsCompleted), "the old server stops reading");
        _seams.Disarm(_reader); // it stops there: a read that has not begun takes nothing
        ReadAs($"reader{_servers.Count}");
        if (await HandoverHost.LaunchAsync(received, outcome) is not { } launch)
        {
            var said = await outcome;
            throw new InvalidOperationException($"no hand-over: {said.Stage}: {said.Reason}");
        }
        launch.Expect(next);
        await next.StartAsync();
        _upgrade = (next, disk, launch, outcome);
        return Reply.Done();
    }

    private async Task EndAsync(Daemon server)
    {
        if (_window is { } window)
        {
            _window = null;
            await window.DisposeAsync();
        }
        if (server.SessionManagersForTests.TryRemove(HandoverHost.Manager.Id, out _)) HandoverHost.Manager.Transcripts = null; // it outlives the scenario
        await server.DisposeAsync();
    }

    private static async Task UntilAsync(Func<Task<bool>> so, string what)
    {
        for (var until = DateTime.UtcNow + HandoverHost.Answer; !await so(); await Task.Delay(1))
            if (DateTime.UtcNow > until) throw new TimeoutException($"timed out: {what}");
    }

    public void Dispose()
    {
        _seams.Dispose();
        _disk?.Crash();
        DisposeAsync().GetAwaiter().GetResult();
    }

    private async Task DisposeAsync()
    {
        if (_upgrade is var (next, _, launch, outcome))
        {
            await next.AbandonEndpointAsync();
            await launch.AbortAsync("the scenario ended");
            await outcome.WaitAsync(HandoverHost.Bound);
            launch.Dispose();
        }
        foreach (var server in _servers) await EndAsync(server);
        _rebuild.TrySetResult();
        SecretLeaseCache.Process.Revoke(null);
        if (_servers.Count > 0)
        {
            // The host is the next scenario's too: none of this one's may be left there for its servers to take over.
            if (await HostToClearAsync() is { } host)
                await UntilAsync(async () =>
                {
                    var left = await host.ListAsync(CancellationToken.None);
                    foreach (var s in left) host.SendControl(new JsonObject { ["op"] = "close", ["session"] = s.Session });
                    return left.Count == 0;
                }, "the host lets go of the chat");
            if (_pid > 0) // 0 would be this process's own group
                try { using var program = System.Diagnostics.Process.GetProcessById(_pid); program.Kill(); }
                catch (Exception e) when (e is ArgumentException or InvalidOperationException) { } // ended with its session
            try { Directory.Delete(_servers[0].IsolatedStateRootForTests!, recursive: true); } catch (IOException) { }
            try { File.Delete(_servers[0].SocketPath + ".bind"); } catch (IOException) { }
        }
        await PtyHostRouting.ResetForTestsAsync();
    }

    /// <summary>The host to clear, or null when there is none. One that cannot be asked fails the clean-up only when the chat ran there.</summary>
    private async Task<PtyHostClient?> HostToClearAsync()
    {
        try { return await PtyHostRouting.ExistingAsync(CancellationToken.None); }
        catch (Exception e) when (_session is null)
        {
            Console.Error.WriteLine($"driver: clean-up: no chat reached the PTY host, and it cannot be asked: {e.GetType().Name}: {e.Message}");
            return null;
        }
    }
}
