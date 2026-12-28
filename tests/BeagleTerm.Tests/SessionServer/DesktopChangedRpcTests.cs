using System.Net.Sockets;
using System.Text.Json;
using System.Threading.Channels;
using BeagleTerm.SessionServer;
using BeagleTerm.Terminal;
using Xunit;
using BeagleTerm.Tests.Helpers;

namespace BeagleTerm.Tests.DesktopRpc;

/// <summary>
/// desktop.changed, the new desktop RPCs and cross-host forwarding over the daemon's own socket,
/// with two clients: a "window" (the GUI's bridge) and a "cli". The test daemon keeps its desktop
/// database in a private temp root, never the developer's.
/// </summary>
[Trait("Category", "Integration")]
[Collection("IntegrationServer")]
public class DesktopChangedRpcTests : IAsyncLifetime
{
    private BeagleTerm.SessionServer.SessionServer _server = null!;
    private Client _window = null!;
    private Client _cli = null!;

    /// <summary>A socket client that separates responses (by id) from notifications.</summary>
    private sealed class Client : IAsyncDisposable
    {
        private readonly NetworkStream _stream;
        private readonly StreamReader _reader;
        private readonly StreamWriter _writer;
        // Per request id: two requests may be in flight on one client (a forward and its settle).
        private readonly System.Collections.Concurrent.ConcurrentDictionary<int, TaskCompletionSource<JsonElement>> _responses = new();
        private readonly Channel<JsonElement> _notifications = Channel.CreateUnbounded<JsonElement>();
        private readonly CancellationTokenSource _stop = new();
        private readonly Task _pump;
        private int _id;

        public Client(NetworkStream stream)
        {
            _stream = stream;
            _reader = new StreamReader(stream, leaveOpen: true);
            _writer = new StreamWriter(stream, leaveOpen: true) { AutoFlush = true };
            _pump = Task.Run(PumpAsync);
        }

        private async Task PumpAsync()
        {
            try
            {
                while (!_stop.IsCancellationRequested)
                {
                    var line = await _reader.ReadLineAsync(_stop.Token);
                    if (line is null) return;
                    var el = JsonDocument.Parse(line).RootElement.Clone();
                    if (el.TryGetProperty("method", out _) && !el.TryGetProperty("id", out _))
                        await _notifications.Writer.WriteAsync(el);
                    else if (el.TryGetProperty("id", out var rid) && rid.ValueKind == JsonValueKind.Number
                             && _responses.TryRemove(rid.GetInt32(), out var waiter))
                        waiter.TrySetResult(el);
                }
            }
            catch (Exception) { /* closed */ }
        }

        public async Task<JsonElement> SendAsync(string method, object? parameters = null)
        {
            var id = Interlocked.Increment(ref _id);
            var waiter = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
            _responses[id] = waiter;
            var line = parameters is null
                ? JsonRpcProtocol.SerializeRequest(id, method)
                : JsonRpcProtocol.SerializeRequest(id, method, parameters);
            lock (_writer) _writer.WriteLine(line);
            return await waiter.Task.WaitAsync(TestTimeouts.Hang);
        }

        /// <summary>The next notification of <paramref name="method"/>, skipping others.</summary>
        public async Task<JsonElement> NextAsync(string method, TimeSpan? within = null)
        {
            using var cts = new CancellationTokenSource(within ?? TestTimeouts.Hang);
            while (true)
            {
                var n = await _notifications.Reader.ReadAsync(cts.Token);
                if (n.GetProperty("method").GetString() == method) return n.GetProperty("params");
            }
        }

        public bool TryNext(string method, out JsonElement found)
        {
            while (_notifications.Reader.TryRead(out var n))
                if (n.GetProperty("method").GetString() == method) { found = n.GetProperty("params"); return true; }
            found = default;
            return false;
        }

        public async ValueTask DisposeAsync()
        {
            _stop.Cancel();
            _writer.Dispose();
            _reader.Dispose();
            _stream.Dispose();
            await _pump.WaitAsync(TimeSpan.FromSeconds(5)).ContinueWith(_ => { });
        }
    }

    public async Task InitializeAsync()
    {
        _server = new BeagleTerm.SessionServer.SessionServer(port: 9145);
        await _server.StartLocalAsync();
        _window = new Client(await UdsTestClient.ConnectAsync(_server.LocalSocketPath));
        _cli = new Client(await UdsTestClient.ConnectAsync(_server.LocalSocketPath));
    }

    public async Task DisposeAsync()
    {
        await _window.DisposeAsync();
        await _cli.DisposeAsync();
        await _server.DisposeAsync();
    }

    private static JsonElement Result(JsonElement r)
    {
        Assert.False(r.TryGetProperty("error", out var e), e.ValueKind == JsonValueKind.Undefined ? "" : e.ToString());
        return r.GetProperty("result");
    }

    private static string? Reason(JsonElement r) =>
        r.GetProperty("error").TryGetProperty("data", out var d) && d.TryGetProperty("reason", out var rs) ? rs.GetString() : null;

    private Task<JsonElement> SubscribeWindow() => _window.SendAsync("desktop.subscribe", new { window = true });

    [Fact]
    public async Task AWrite_IsAnnouncedToEverySubscriber_WithTheResultingRow_AndTheOrigin()
    {
        var sub = Result(await SubscribeWindow());
        var startRev = sub.GetProperty("rev").GetInt64();
        await _cli.SendAsync("desktop.subscribe");

        var created = Result(await _cli.SendAsync("desktop.create", new { id = "d1", name = "fleet", originRequestId = "req-1" }));
        Assert.Equal("d1", created.GetProperty("id").GetString());

        // The window did not make the edit and is told of it; so is the cli that did.
        foreach (var c in new[] { _window, _cli })
        {
            var n = await c.NextAsync("desktop.changed");
            Assert.Equal("create", n.GetProperty("op").GetString());
            Assert.Equal(startRev + 1, n.GetProperty("rev").GetInt64());
            Assert.Equal("req-1", n.GetProperty("origin").GetProperty("requestId").GetString());
            var row = n.GetProperty("desktops").EnumerateArray().Single();
            Assert.Equal("fleet", row.GetProperty("name").GetString());
            Assert.False(string.IsNullOrEmpty(n.GetProperty("daemonInstanceId").GetString()));
        }
    }

    [Fact]
    public async Task Revisions_AreMonotonic_AndTheListReportsTheCurrentOne()
    {
        Result(await SubscribeWindow());
        await _cli.SendAsync("desktop.create", new { id = "d1", name = "a" });
        await _cli.SendAsync("desktop.rename", new { id = "d1", name = "b" });
        await _cli.SendAsync("desktop.create", new { id = "d2", name = "c" });

        var revs = new List<long>();
        for (var i = 0; i < 3; i++) revs.Add((await _window.NextAsync("desktop.changed")).GetProperty("rev").GetInt64());
        Assert.Equal([revs[0], revs[0] + 1, revs[0] + 2], revs);

        var list = Result(await _cli.SendAsync("desktop.list"));
        Assert.Equal(revs[2], list.GetProperty("rev").GetInt64());
    }

    [Fact]
    public async Task AnUnsubscribedClient_GetsNoUnsolicitedFrames()
    {
        Result(await SubscribeWindow());
        await _cli.SendAsync("desktop.create", new { id = "d1", name = "a" });
        await _window.NextAsync("desktop.changed");
        Assert.False(_cli.TryNext("desktop.changed", out _));
    }

    [Fact]
    public async Task MoveProcess_IsOneWrite_AndAnnouncesBothDesktops()
    {
        await _cli.SendAsync("desktop.create", new { id = "a", name = "A" });
        await _cli.SendAsync("desktop.create", new { id = "b", name = "B" });
        await _cli.SendAsync("desktop.addProcess", new
        {
            desktopId = "a", process = new { id = "p1", name = "shell", type = "pty", daemonProcessId = "proc-1" },
        });
        Result(await SubscribeWindow());

        var moved = Result(await _cli.SendAsync("desktop.moveProcess", new { processId = "p1", toDesktopId = "b" }));
        Assert.Equal("a", moved.GetProperty("fromDesktopId").GetString());

        var n = await _window.NextAsync("desktop.changed");
        Assert.Equal("moveProcess", n.GetProperty("op").GetString());
        var rows = n.GetProperty("desktops").EnumerateArray().ToDictionary(d => d.GetProperty("id").GetString()!);
        Assert.Equal(0, rows["a"].GetProperty("processes").GetArrayLength());
        var p = rows["b"].GetProperty("processes").EnumerateArray().Single();
        Assert.Equal("proc-1", p.GetProperty("daemonProcessId").GetString()); // the linkage travels with it

        var unknown = await _cli.SendAsync("desktop.moveProcess", new { processId = "nope", toDesktopId = "b" });
        Assert.True(unknown.TryGetProperty("error", out _));
    }

    [Fact]
    public async Task SetPlacement_IsStored_Announced_AndBounded()
    {
        await _cli.SendAsync("desktop.create", new { id = "a", name = "A" });
        await _cli.SendAsync("desktop.addProcess", new { desktopId = "a", process = new { id = "p1", name = "shell" } });
        Result(await SubscribeWindow());

        Result(await _cli.SendAsync("desktop.setPlacement", new { processId = "p1", placement = "drawer" }));
        var n = await _window.NextAsync("desktop.changed");
        Assert.Equal("setPlacement", n.GetProperty("op").GetString());
        var placement = n.GetProperty("desktops")[0].GetProperty("processes")[0].GetProperty("placement");
        Assert.Equal("drawer", placement.GetProperty("kind").GetString());

        // A rename re-adds the process without a placement: it must stay docked.
        await _cli.SendAsync("desktop.addProcess", new { desktopId = "a", process = new { id = "p1", name = "renamed" } });
        var row = Result(await _cli.SendAsync("desktop.list")).GetProperty("desktops")[0].GetProperty("processes")[0];
        Assert.Equal("drawer", row.GetProperty("placement").GetProperty("kind").GetString());

        Assert.True((await _cli.SendAsync("desktop.setPlacement", new { processId = "p1", placement = "sideways" })).TryGetProperty("error", out _));
        Assert.True((await _cli.SendAsync("desktop.setPlacement", new { processId = "p1", size = 0 })).TryGetProperty("error", out _));
        Assert.True((await _cli.SendAsync("desktop.setPlacement", new { processId = "p1", size = 101 })).TryGetProperty("error", out _));
        Assert.True((await _cli.SendAsync("desktop.setPlacement", new { processId = "nope", placement = "pane" })).TryGetProperty("error", out _));

        Result(await _cli.SendAsync("desktop.setPlacement", new { processId = "p1", placement = "pane", size = 40, pinned = true }));
        row = Result(await _cli.SendAsync("desktop.list")).GetProperty("desktops")[0].GetProperty("processes")[0];
        Assert.Equal(40, row.GetProperty("placement").GetProperty("size").GetInt32());
        Assert.True(row.GetProperty("placement").GetProperty("pinned").GetBoolean());
    }

    [Fact]
    public async Task SetDockColumns_IsAnnounced_AndAPlacementNamesOnlyAColumnItsDesktopHas()
    {
        await _cli.SendAsync("desktop.create", new { id = "a", name = "A" });
        await _cli.SendAsync("desktop.addProcess", new { desktopId = "a", process = new { id = "p1", name = "shell" } });
        Result(await SubscribeWindow());

        var listed = Result(await _cli.SendAsync("desktop.list")).GetProperty("desktops")[0].GetProperty("dockColumns");
        Assert.Equal("main", listed[0].GetProperty("id").GetString());
        Assert.Equal("preview", listed[0].GetProperty("type").GetString());

        Assert.True((await _cli.SendAsync("desktop.setPlacement", new { processId = "p1", placement = "drawer", column = "icons" }))
            .TryGetProperty("error", out _));

        Result(await _cli.SendAsync("desktop.setDockColumns", new
        {
            desktopId = "a", columns = new[] { new { id = "main", type = "preview" }, new { id = "icons", type = "compact" } },
        }));
        var n = await _window.NextAsync("desktop.changed");
        Assert.Equal("setDockColumns", n.GetProperty("op").GetString());
        Assert.Equal("compact", n.GetProperty("desktops")[0].GetProperty("dockColumns")[1].GetProperty("type").GetString());

        // A type or a position names a column too; the stored value is its id.
        Result(await _cli.SendAsync("desktop.setPlacement", new { processId = "p1", placement = "drawer", column = "compact" }));
        var row = Result(await _cli.SendAsync("desktop.list")).GetProperty("desktops")[0].GetProperty("processes")[0];
        Assert.Equal("icons", row.GetProperty("placement").GetProperty("column").GetString());

        Assert.True((await _cli.SendAsync("desktop.setDockColumns", new { desktopId = "a", columns = Array.Empty<object>() }))
            .TryGetProperty("error", out _));
        Assert.True((await _cli.SendAsync("desktop.setDockColumns", new
        {
            desktopId = "a", columns = new[] { new { id = "x", type = "huge" } },
        })).TryGetProperty("error", out _));
        Assert.True((await _cli.SendAsync("desktop.setDockColumns", new
        {
            desktopId = "nope", columns = new[] { new { id = "x", type = "preview" } },
        })).TryGetProperty("error", out _));
    }

    [Fact]
    public async Task Focus_WithNoWindow_FailsNoWindow_AndWithOne_IsDeliveredToTheWindow()
    {
        var none = await _cli.SendAsync("desktop.focus", new { desktop = "fleet" });
        Assert.Equal("no-window", Reason(none));

        Result(await SubscribeWindow());
        var ok = Result(await _cli.SendAsync("desktop.focus", new { desktop = "fleet" }));
        Assert.Equal(1, ok.GetProperty("delivered").GetInt32());
        var n = await _window.NextAsync("desktop.focusRequested");
        Assert.Equal("fleet", n.GetProperty("desktop").GetString());
    }

    [Fact]
    public async Task Split_IsHandedToTheWindow()
    {
        Result(await SubscribeWindow());
        Result(await _cli.SendAsync("desktop.split", new { process = "proc-1", dir = "right" }));
        var n = await _window.NextAsync("desktop.splitRequested");
        Assert.Equal("proc-1", n.GetProperty("process").GetString());
        Assert.True((await _cli.SendAsync("desktop.split", new { process = "proc-1", dir = "up" })).TryGetProperty("error", out _));
    }

    [Fact]
    public async Task Forward_WithNoWindow_NamesTheOwnerTheLastWindowReported()
    {
        Result(await SubscribeWindow());
        Result(await _window.SendAsync("desktop.directory", new
        {
            entries = new[]
            {
                new { id = "far-1", name = "fleet", owner = "WINBOX (BeagleTerm window)", detached = false,
                      processes = new[] { new { id = "p9", daemonProcessId = "proc-9", name = "claude" } } },
            },
        }));
        // The window goes away; the CLI then names the far desktop.
        await _window.DisposeAsync();
        _window = new Client(await UdsTestClient.ConnectAsync(_server.LocalSocketPath));
        await Task.Delay(200); // let the daemon run the disconnect cleanup

        var r = await _cli.SendAsync("desktop.forward", new { method = "desktop.rename", desktop = "fleet", @params = new { name = "x" } });
        Assert.Equal("no-window", Reason(r));
        Assert.Equal("WINBOX (BeagleTerm window)", r.GetProperty("error").GetProperty("data").GetProperty("owner").GetString());

        var byProcess = await _cli.SendAsync("desktop.forward", new { method = "desktop.setPlacement", process = "proc-9", @params = new { placement = "drawer" } });
        Assert.Equal("WINBOX (BeagleTerm window)", byProcess.GetProperty("error").GetProperty("data").GetProperty("owner").GetString());
    }

    [Fact]
    public async Task Forward_GoesToTheWindow_AndReturnsItsAnswer()
    {
        Result(await SubscribeWindow());
        var pending = _cli.SendAsync("desktop.forward", new { method = "desktop.rename", desktop = "fleet", @params = new { name = "x" } });

        var req = await _window.NextAsync("desktop.forwardRequested");
        Assert.Equal("desktop.rename", req.GetProperty("method").GetString());
        Assert.Equal("fleet", req.GetProperty("desktop").GetString());
        Result(await _window.SendAsync("desktop.forwardResult", new
        {
            forwardId = req.GetProperty("forwardId").GetString(), ok = true, owner = "local", result = new { ok = true },
        }));

        var answer = Result(await pending);
        Assert.True(answer.GetProperty("forwarded").GetBoolean());
        Assert.Equal("local", answer.GetProperty("owner").GetString());
    }

    /// <summary>
    /// A remote window (the user's phone, through the web host: <c>{window: true, remote: true}</c>) hears
    /// desktop.changed, but a forwarded edit is performed in front of the computer: it is never handed one —
    /// not when it is the only window (no-window), and not when it subscribed after the desktop window, which
    /// used to make it the "newest" window every once-only request went to.
    /// </summary>
    [Fact]
    public async Task Forward_NeverGoesToARemoteWindow_EvenTheNewest()
    {
        await using var phone = new Client(await UdsTestClient.ConnectAsync(_server.LocalSocketPath));
        Result(await phone.SendAsync("desktop.subscribe", new { window = true, remote = true }));
        var alone = await _cli.SendAsync("desktop.forward", new { method = "desktop.rename", desktop = "fleet", @params = new { name = "x" } });
        Assert.Equal("no-window", Reason(alone));

        Result(await SubscribeWindow());
        Result(await phone.SendAsync("desktop.subscribe", new { window = true, remote = true })); // newest again
        var pending = _cli.SendAsync("desktop.forward", new { method = "desktop.rename", desktop = "fleet", @params = new { name = "x" } });
        var req = await _window.NextAsync("desktop.forwardRequested");
        Result(await _window.SendAsync("desktop.forwardResult", new
        {
            forwardId = req.GetProperty("forwardId").GetString(), ok = true, owner = "local", result = new { ok = true },
        }));
        Assert.True(Result(await pending).GetProperty("forwarded").GetBoolean());
        Assert.False(phone.TryNext("desktop.forwardRequested", out _));

        // The phone still hears every change, like any subscriber.
        Result(await _cli.SendAsync("desktop.create", new { id = "d-phone", name = "seen from the phone" }));
        await phone.NextAsync("desktop.changed");
    }

    [Fact]
    public async Task Forward_RefusesMethodsThatCannotBeForwarded_AndOnlyTheWindowMayAnswer()
    {
        Result(await SubscribeWindow());
        Assert.Equal("unsupported", Reason(await _cli.SendAsync("desktop.forward", new { method = "desktop.shutdown", desktop = "x" })));
        Assert.Equal("unsupported", Reason(await _cli.SendAsync("desktop.forward", new { method = "process.kill", desktop = "x" })));

        var pending = _cli.SendAsync("desktop.forward", new { method = "desktop.detach", desktop = "fleet" });
        var req = await _window.NextAsync("desktop.forwardRequested");
        var id = req.GetProperty("forwardId").GetString();
        // Another client cannot settle it.
        var stolen = Result(await _cli.SendAsync("desktop.forwardResult", new { forwardId = id, ok = true }));
        Assert.False(stolen.GetProperty("settled").GetBoolean());
        Result(await _window.SendAsync("desktop.forwardResult", new { forwardId = id, ok = false, reason = "not-found" }));
        Assert.Equal("not-found", Reason(await pending));
    }

    private async Task<Task<JsonElement>> CliShutsDownADesktopWithWorkElsewhere()
    {
        Result(await SubscribeWindow());
        Result(await _cli.SendAsync("desktop.create", new { id = "mixed", name = "mixed" }));
        Result(await _cli.SendAsync("desktop.addProcess", new
        {
            desktopId = "mixed",
            process = new { id = "far", name = "pwsh", type = "powershell", sourceKind = "workspace", sourceUri = "workspace://me@elsewhere.invalid" },
        }));
        return _cli.SendAsync("desktop.shutdown", new { id = "mixed" });
    }

    /// <summary>
    /// A CLI's shutdown of a desktop with work on another host goes to the window, which ends it there and
    /// asks this daemon for the same shutdown. It used to tell the caller to go and click.
    /// </summary>
    [Fact]
    public async Task Shutdown_OfWorkOnAnotherHost_GoesThroughTheWindow()
    {
        var pending = await CliShutsDownADesktopWithWorkElsewhere();
        var req = await _window.NextAsync("desktop.forwardRequested");
        Assert.Equal("desktop.shutdown", req.GetProperty("method").GetString());
        Assert.Equal("mixed", req.GetProperty("desktop").GetString());
        Result(await _window.SendAsync("desktop.shutdown", new { id = "mixed", stopped = new[] { "far" } }));
        Result(await _window.SendAsync("desktop.forwardResult", new { forwardId = req.GetProperty("forwardId").GetString(), ok = true }));

        var answer = Result(await pending);
        Assert.True(answer.GetProperty("forwarded").GetBoolean());
        Assert.Equal("far", Assert.Single(answer.GetProperty("stoppedElsewhere").EnumerateArray()).GetString());
    }

    [Fact]
    public async Task Shutdown_TheWindowCouldNotFinish_NamesTheHost_AndKeepsTheDesktop()
    {
        var pending = await CliShutsDownADesktopWithWorkElsewhere();
        var req = await _window.NextAsync("desktop.forwardRequested");
        Result(await _window.SendAsync("desktop.forwardResult", new
        {
            forwardId = req.GetProperty("forwardId").GetString(), ok = false, reason = "work-running",
            result = new { failures = new[] { new { id = "far", kind = "terminal", host = new { key = "k", label = "elsewhere" }, unreachable = true } } },
        }));

        var error = (await pending).GetProperty("error");
        var failure = Assert.Single(error.GetProperty("data").GetProperty("failures").EnumerateArray());
        Assert.StartsWith("elsewhere can't be reached", failure.GetProperty("reason").GetString());
        // The window's own request is refused here, never handed back to a window.
        var own = await _window.SendAsync("desktop.shutdown", new { id = "mixed" });
        Assert.Equal("work-running", Reason(own));
        Assert.False(_window.TryNext("desktop.forwardRequested", out _));
    }

    [Fact]
    public async Task Directory_IsAcceptedOnlyFromAWindow_AndBounded()
    {
        await _cli.SendAsync("desktop.subscribe");
        Assert.True((await _cli.SendAsync("desktop.directory", new { entries = Array.Empty<object>() })).TryGetProperty("error", out _));

        Result(await SubscribeWindow());
        var tooMany = Enumerable.Range(0, 1025).Select(i => new { id = $"d{i}", name = "n", owner = "o" }).ToArray();
        Assert.True((await _window.SendAsync("desktop.directory", new { entries = tooMany })).TryGetProperty("error", out _));
    }

    private Task<JsonElement> Directory(Client window, params (string Id, string Name, string Owner)[] entries) =>
        window.SendAsync("desktop.directory", new
        {
            entries = entries.Select(e => new { id = e.Id, name = e.Name, owner = e.Owner, detached = false,
                processes = new[] { new { id = $"p-{e.Id}", daemonProcessId = (string?)null, name = "claude" } } }).ToArray(),
        });

    /// <summary>
    /// The duplicate "buildhost2": a name on this daemon and on a host a window reported is AMBIGUOUS,
    /// with both candidates and who owns each — never "this host's first". An exact id is one.
    /// </summary>
    [Fact]
    public async Task Resolve_ANameOnTwoHosts_IsAmbiguous_AndAnIdIsOne()
    {
        Result(await SubscribeWindow());
        Result(await _cli.SendAsync("desktop.create", new { id = "here-1", name = "buildhost2" }));
        Result(await Directory(_window, ("far-1", "buildhost2", "WINBOX (BeagleTerm window)")));

        var r = Result(await _cli.SendAsync("desktop.resolve", new { desktop = "buildhost2" })).GetProperty("desktop");
        Assert.Equal("ambiguous", r.GetProperty("match").GetString());
        var owners = r.GetProperty("candidates").EnumerateArray()
            .Select(c => (c.GetProperty("id").GetString(), c.GetProperty("local").GetBoolean())).OrderBy(c => c.Item1).ToArray();
        Assert.Equal(new[] { ("far-1", false), ("here-1", true) }, owners);

        var byId = Result(await _cli.SendAsync("desktop.resolve", new { desktop = "far-1", process = "p-far-1" }));
        Assert.Equal("one", byId.GetProperty("desktop").GetProperty("match").GetString());
        Assert.False(byId.GetProperty("desktop").GetProperty("local").GetBoolean());
        Assert.Equal("WINBOX (BeagleTerm window)", byId.GetProperty("desktop").GetProperty("owner").GetString());
        Assert.Equal("far-1", byId.GetProperty("process").GetProperty("desktopId").GetString());

        Assert.Equal("none", Result(await _cli.SendAsync("desktop.resolve", new { desktop = "nothing-like-it" }))
            .GetProperty("desktop").GetProperty("match").GetString());
        Assert.True((await _cli.SendAsync("desktop.resolve", new { })).TryGetProperty("error", out _));
    }

    /// <summary>A post may name a terminal of another host, as a window reported it; one with no terminal behind it is none.</summary>
    [Fact]
    public async Task ATerminalOfAnotherHost_IsFoundByIdOrName_AndATileWithoutOneIsNot()
    {
        Result(await SubscribeWindow());
        Result(await _window.SendAsync("desktop.directory", new
        {
            entries = new[]
            {
                new { id = "far-1", name = "fleet", owner = "WINBOX", detached = true, processes = new object[]
                {
                    new { id = "tile-9", daemonProcessId = "proc-9", name = "psbash-neon" },
                    new { id = "tile-8", daemonProcessId = (string?)null, name = "shell" },
                } },
            },
        }));
        var handler = _server.DesktopsForTests;
        var here = new BeagleTerm.SessionServer.Posts.PostTerminal("here-1", "build", "%1");
        TerminalReference.Answer Locate(string who, params BeagleTerm.SessionServer.Posts.PostTerminal[] called) => handler.LocateTerminal(who, _ => null, _ => called);

        foreach (var who in new[] { "proc-9", "tile-9", "psbash-neon" })
            Assert.Equal(new BeagleTerm.SessionServer.Posts.PostTerminal("proc-9", "psbash-neon", Host: "WINBOX"), Locate(who).Terminal);
        Assert.Equal("no-terminal", Locate("shell").Reason);
        Assert.Equal("no-terminal", Locate("%9").Reason);
        Assert.Equal("no-terminal", Locate("nobody").Reason);
        // By the name the lists show; with two of that name, here or on another host, it does not guess.
        Assert.Equal(here, Locate("build", here).Terminal);
        Assert.Equal("ambiguous-terminal", Locate("build", here, here with { ProcessId = "here-2" }).Reason);
        Assert.Equal("ambiguous-terminal", Locate("psbash-neon", here with { Name = "psbash-neon" }).Reason);
        // One this host runs, shown on another host's desktop: still one.
        Assert.Equal("proc-9", Locate("psbash-neon", here with { ProcessId = "proc-9", Name = "psbash-neon" }).Terminal!.ProcessId);
    }

    /// <summary>A desktop of this host can show a terminal of another: this daemon does not run it, and it is no ended one.</summary>
    [Fact]
    public async Task ATerminalOfAnotherHost_OnADesktopOfThisOne_IsFound_AndAnEndedOneHereIsNot()
    {
        await _cli.SendAsync("desktop.create", new { id = "mixed", name = "mixed" });
        Result(await _cli.SendAsync("desktop.addProcess", new { desktopId = "mixed", process = new
            { id = "far-tile", name = "neon", type = "pty", daemonProcessId = "proc-far", sourceKind = "ssh", sourceUri = "ssh://me@box" } }));
        Result(await _cli.SendAsync("desktop.addProcess", new { desktopId = "mixed", process = new
            { id = "own-tile", name = "gone", type = "pty", daemonProcessId = "proc-gone" } }));
        // Its own, under the address a window reached it by: ended, it is none, and beside a running one of its name no rival.
        Result(await _cli.SendAsync("desktop.addProcess", new { desktopId = "mixed", process = new
            { id = "over-ssh", name = "again", type = "pty", daemonProcessId = "proc-old", daemonInstanceId = BeagleTerm.SessionServer.SessionServer.InstanceId, sourceKind = "workspace", sourceUri = "workspace://me@box" } }));
        var handler = _server.DesktopsForTests;
        Assert.Equal("no-terminal", handler.LocateTerminal("again", _ => null, _ => []).Reason);
        var running = new BeagleTerm.SessionServer.Posts.PostTerminal("proc-new", "again");
        Assert.Equal(running, handler.LocateTerminal("again", _ => null, _ => [running]).Terminal);
        foreach (var who in new[] { "neon", "proc-far" })
        {
            var found = handler.LocateTerminal(who, _ => null, _ => []).Terminal;
            Assert.Equal(("proc-far", "ssh://me@box"), (found!.ProcessId, found.Host));
        }
        Assert.Equal("no-terminal", handler.LocateTerminal("gone", _ => null, _ => []).Reason);
    }

    /// <summary>
    /// The directory is per window: a second window's report adds to it rather than replacing the
    /// first's, a window's own desktops never come back as "elsewhere", and a window that leaves takes
    /// its entries with it — the daemon's half of the duplicate-"buildhost2" cause.
    /// </summary>
    [Fact]
    public async Task Directory_MergesPerWindow_AndAWindowThatLeavesTakesItsEntries()
    {
        Result(await SubscribeWindow());
        await using var second = new Client(await UdsTestClient.ConnectAsync(_server.LocalSocketPath));
        Result(await second.SendAsync("desktop.subscribe", new { window = true }));
        Result(await _cli.SendAsync("desktop.create", new { id = "own-1", name = "mine" }));

        Result(await Directory(_window, ("far-a", "alpha", "HOST-A"), ("own-1", "mine", "stale")));
        Result(await Directory(second, ("far-b", "beta", "HOST-B")));

        async Task<string> Match(string reference) =>
            Result(await _cli.SendAsync("desktop.resolve", new { desktop = reference }))
                .GetProperty("desktop").GetProperty("match").GetString()!;
        Assert.Equal("one", await Match("alpha"));
        Assert.Equal("one", await Match("beta"));
        var mine = Result(await _cli.SendAsync("desktop.resolve", new { desktop = "mine" })).GetProperty("desktop");
        Assert.True(mine.GetProperty("local").GetBoolean());

        await second.DisposeAsync();
        var deadline = DateTime.UtcNow + TestTimeouts.Hang;
        while (await Match("beta") != "none" && DateTime.UtcNow < deadline) await Task.Delay(50);
        Assert.Equal("none", await Match("beta"));
        Assert.Equal("one", await Match("alpha"));
    }
}
