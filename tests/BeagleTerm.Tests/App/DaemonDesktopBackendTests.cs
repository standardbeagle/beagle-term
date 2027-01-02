using System.Text.Json;
using BeagleTerm.App;
using BeagleTerm.App.Handlers;
using BeagleTerm.Layout;
using BeagleTerm.Pty.Transport;
using BeagleTerm.Terminal;
using Xunit;
using BeagleTerm.Tests.Helpers;

namespace BeagleTerm.Tests.App;

/// <summary>
/// The GUI side of daemon-owned desktops: each operation goes to the host that owns the desktop,
/// an unreachable host is reported rather than treated as empty, and nothing is invented on a
/// host that was only asked to list.
/// </summary>
public sealed class DaemonDesktopBackendTests
{
    private static JsonElement J(string raw) => JsonDocument.Parse(raw).RootElement.Clone();

    private sealed class FakeDaemon : ISessionBridge
    {
        public string Host => "fake";
        public List<(string Method, JsonElement Args)> Calls { get; } = [];
        public Func<string, JsonRpcResponse?> Reply { get; set; } = _ => null;
        public string DesktopsJson { get; set; } = "[]";
        /// <summary>Told of a call that has arrived; the answer, as it was then, goes out once this is done.</summary>
        public Func<string, Task>? Arrived { get; set; }
        public event EventHandler<WorkspaceNotificationEventArgs>? NotificationReceived { add { } remove { } }
        public event EventHandler<TransportDisconnectedEventArgs>? Disconnected;
        /// <summary>The link drops, as a lost SSH connection's bridge reports it.</summary>
        public void Drop() => Disconnected?.Invoke(this, new TransportDisconnectedEventArgs("gone"));

        public async Task<JsonRpcResponse> SendRequestAsync(string method, object? @params = null, CancellationToken ct = default)
        {
            Calls.Add((method, JsonSerializer.SerializeToElement(@params, new JsonSerializerOptions(JsonSerializerDefaults.Web))));
            if (Reply(method) is { } custom) return custom;
            var result = method == "desktop.list" ? J($$"""{"daemonInstanceId":"d","desktops":{{DesktopsJson}}}""") : J("""{"ok":true}""");
            if (Arrived is { } arrived) await arrived(method);
            return new JsonRpcResponse(1, result, null);
        }

        public Task SendNotificationAsync(string method, object? @params = null, CancellationToken ct = default) => Task.CompletedTask;
        public void Dispose() { }
    }

    private static string Desktop(string id, bool detached = false) =>
        $$"""{"id":"{{id}}","name":"{{id}}","sortOrder":0,"isActive":false,"createdAt":"2026-10-23T00:00:00Z","processes":[{"id":"p-{{id}}","name":"n","type":"pty","state":"running","isForeground":false,"sortOrder":0}],"attachments":[]{{(detached ? ""","detachedAt":"2026-10-23T00:00:00Z" """ : "")}}}""";

    private static (DaemonDesktopBackend Backend, FakeDaemon Local, FakeDaemon Remote) Make(FakeDaemon? remote = null, string instance = "default")
    {
        var local = new FakeDaemon();
        remote ??= new FakeDaemon();
        var r = remote;
        return (new DaemonDesktopBackend((host, _) => host is null ? Task.FromResult<ISessionBridge>(local)
            : host == "wsl://down" ? throw new IOException("no route")
            : Task.FromResult<ISessionBridge>(r)) { Instance = instance }, local, remote);
    }

    /// <summary>
    /// A window with a desktop on this computer ("here") and one on a host ("far") that nobody can reach until
    /// <c>Back</c> is set: a call to it waits, as it does while the reconnect loop has yet to try.
    /// </summary>
    private static async Task<(Func<string, string, Task> Send, FakeDaemon Local, FakeDaemon Remote, TaskCompletionSource Back,
        CreateSessionDispatchTests.RecordingTransport Page, DaemonDesktopBackend Backend)> AsleepHost(TimeProvider? time = null)
    {
        var (local, remote) = (new FakeDaemon { DesktopsJson = $"[{Desktop("here")}]" }, new FakeDaemon { DesktopsJson = $"[{Desktop("far")}]" });
        var back = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var asleep = false;
        var backend = new DaemonDesktopBackend(async (host, ct) =>
        {
            if (host is null) return local;
            if (asleep) await back.Task.WaitAsync(ct);
            return remote;
        }, listBudget: TimeSpan.FromMilliseconds(50));
        await backend.GetLayoutAsync(null);
        await backend.GetLayoutAsync("wsl://far");
        asleep = true;
        local.Calls.Clear();
        remote.Calls.Clear();
        var page = new CreateSessionDispatchTests.RecordingTransport();
        var handlers = new Dictionary<string, Func<JsonElement, Task>>();
        new LayoutHandler(new MessageSender(page, new JsonSerializerOptions(JsonSerializerDefaults.Web)), backend) { Time = time ?? TimeProvider.System }
            .Register((type, h) => handlers[type] = h);
        return ((type, payload) => handlers[type](J(payload)), local, remote, back, page, backend);
    }

    /// <summary>
    /// One queue served every host, and a write to a host that is asleep waits for the next try to reach it: a click on a tab
    /// over there, and then a split, a rename or a reattach here did nothing for as long as it stayed away.
    /// </summary>
    [Fact]
    public async Task AWriteToAHostThatIsAsleep_HoldsUpNothingOnThisComputer()
    {
        var (send, local, remote, back, _, _) = await AsleepHost();
        var far = send("desktop:setForeground", """{ "desktopId": "far", "processId": "p-far" }""");

        await send("desktop:rename", """{ "id": "here", "name": "Work" }""").WaitAsync(TestTimeouts.Hang);
        await send("desktop:updateProcess", """{ "processId": "p-here", "cwd": "/srv" }""").WaitAsync(TestTimeouts.Hang);
        await send("desktop:reattach", """{ "id": "here" }""").WaitAsync(TestTimeouts.Hang);

        Assert.False(far.IsCompleted);
        Assert.Equal(["desktop.rename", "desktop.updateProcess", "desktop.reattach"], local.Calls.Select(c => c.Method).Where(m => m != "desktop.list"));
        back.SetResult();
        await far.WaitAsync(TestTimeouts.Hang);
        Assert.Contains(remote.Calls, c => c.Method == "desktop.setForeground");
    }

    /// <summary>What a waiting write makes is known to be where it makes it: what follows goes behind it, not ahead.</summary>
    [Fact]
    public async Task WhatIsAskedOfANewDesktop_WaitsForTheHostItIsMadeOn()
    {
        var (send, local, remote, back, _, _) = await AsleepHost();
        Task[] writes =
        [
            send("desktop:create", """{ "id": "new", "host": "wsl://far" }"""),
            send("desktop:addProcess", """{ "desktopId": "new", "process": { "id": "p-new", "name": "PS1", "type": "powershell" } }"""),
            send("desktop:updateProcess", """{ "processId": "p-new", "cwd": "/srv" }"""),
            send("desktop:recordAttachment", """{ "desktopId": "new", "id": "a-new", "kind": "widget" }"""),
            send("desktop:forgetAttachment", """{ "id": "a-new" }"""),
        ];
        await send("desktop:rename", """{ "id": "here", "name": "Work" }""").WaitAsync(TestTimeouts.Hang);
        Assert.All(writes, w => Assert.False(w.IsCompleted));

        back.SetResult();
        await Task.WhenAll(writes).WaitAsync(TestTimeouts.Hang);

        Assert.Equal(["desktop.create", "desktop.addProcess", "desktop.updateProcess", "desktop.recordAttachment", "desktop.forgetAttachment"],
            remote.Calls.Select(c => c.Method).Where(m => m.StartsWith("desktop.") && m is not ("desktop.list" or "desktop.subscribe" or "desktop.directory")));
        Assert.DoesNotContain(local.Calls, c => c.Method is "desktop.addProcess" or "desktop.updateProcess" or "desktop.forgetAttachment");
    }

    /// <summary>A layout is opened by the daemon that keeps the desktop it was asked from, and the window is given the new desktop to draw.</summary>
    [Fact]
    public async Task AnOpenedLayout_IsMadeWhereItWasAskedFor_AndComesBackToBeDrawn()
    {
        var (send, local, remote, back, page, _) = await AsleepHost();
        back.SetResult();
        remote.DesktopsJson = $"[{Desktop("far")},{Desktop("made").Replace("\"type\":\"pty\"", "\"type\":\"pty\",\"waiting\":[\"npm\",\"run\",\"dev\"]")}]";
        remote.Reply = m => m == "desktop.openLayout" ? new JsonRpcResponse(1, J("""{"id":"made","name":"made","opened":true,"waiting":1}"""), null) : null;

        await send("desktop:openLayout", """{ "correlationId": "c1", "desktopId": "far", "name": "dev" }""").WaitAsync(TestTimeouts.Hang);

        Assert.DoesNotContain(local.Calls, c => c.Method == "desktop.openLayout");
        var reply = J(page.Snapshot()[^1]).GetProperty("payload");
        var drawn = reply.GetProperty("desktops")[0];
        Assert.Equal("made", drawn.GetProperty("id").GetString());
        Assert.Equal(["npm", "run", "dev"], drawn.GetProperty("processes")[0].GetProperty("waiting").EnumerateArray().Select(w => w.GetString()!));

        // Start on what was opened goes to the same host.
        await send("desktop:startWaiting", """{ "correlationId": "c2", "processId": "p-made" }""").WaitAsync(TestTimeouts.Hang);
        Assert.Contains(remote.Calls, c => c.Method == "desktop.startWaiting");
        Assert.DoesNotContain(local.Calls, c => c.Method == "desktop.startWaiting");
    }

    /// <summary>
    /// A refused change says why, in this app's own words: the owner's text is for the log and never reaches the page.
    /// </summary>
    [Theory]
    [InlineData("""{ "reason": "too-long", "field": "args" }""", "The command line is too long to keep")]
    [InlineData("""{ "reason": "too-long", "field": "name" }""", "The name is too long to keep")]
    [InlineData("""{ "reason": "too-large" }""", "It holds more than can be kept with a desktop")]
    [InlineData("""{ "reason": "desktop-full" }""", "The desktop is full")]
    [InlineData("""{ "reason": "a word of a newer server" }""", "The session server that keeps this desktop refused it")]
    [InlineData(null, "The session server that keeps this desktop refused it")]
    public async Task ARefusedChange_SaysWhy(string? data, string why)
    {
        var (send, local, _, _, page, _) = await AsleepHost();
        local.Reply = method => method == "desktop.addProcess"
            ? new JsonRpcResponse(1, null, new JsonRpcError(JsonRpcProtocol.InvalidParams, "text of the owner", data is null ? null : J(data)))
            : null;

        await send("desktop:addProcess", """{ "desktopId": "here", "correlationId": "c1", "process": { "id": "p1", "name": "pwsh", "type": "pty" } }""")
            .WaitAsync(TestTimeouts.Hang);

        var raw = page.Snapshot()[^1];
        Assert.Contains("desktop:addProcess:error", raw);
        Assert.Equal(why, J(raw).GetProperty("payload").GetProperty("error").GetString());
        Assert.DoesNotContain("text of the owner", raw);
    }

    /// <summary>A tab moved between two hosts is behind both, and what follows it on either is behind it.</summary>
    [Fact]
    public async Task AMoveBetweenHosts_KeepsItsPlaceOnBoth()
    {
        var (send, local, _, back, _, _) = await AsleepHost();
        var move = send("desktop:moveProcess", """{ "processId": "p-here", "toDesktopId": "far" }""");
        var after = send("desktop:removeProcess", """{ "processId": "p-here" }""");
        var rename = send("desktop:rename", """{ "id": "here", "name": "Work" }""");
        Assert.False(after.IsCompleted || rename.IsCompleted);

        back.SetResult();
        await Task.WhenAll(move, after, rename).WaitAsync(TestTimeouts.Hang);

        var order = local.Calls.Select(c => c.Method).ToList();
        Assert.True(order.IndexOf("desktop.removeProcess") < order.IndexOf("desktop.rename"), string.Join(", ", order));
    }

    /// <summary>A reload while a write to such a host waits: the window comes up with what it can reach.</summary>
    [Fact]
    public async Task ARestore_WaitsForAnotherHostsWrite_OnlyAMoment()
    {
        var time = new Microsoft.Extensions.Time.Testing.FakeTimeProvider(DateTimeOffset.UnixEpoch);
        var (send, _, _, back, page, _) = await AsleepHost(time);
        var far = send("desktop:setForeground", """{ "desktopId": "far", "processId": "p-far" }""");
        var restore = send("desktop:restore", """{ "hosts": ["wsl://far"] }""");
        Assert.False(restore.IsCompleted);

        await AdvanceUntil(restore, time);

        Assert.False(far.IsCompleted);
        Assert.Contains("\"here\"", page.Snapshot()[^1]);
        back.SetResult();
        await far.WaitAsync(TestTimeouts.Hang);
    }

    [Fact]
    public async Task ADesktopThatTookLongToOpen_DoesNotTakeTheFront_FromTheOneTheUserWentTo()
    {
        var (send, _, _, back, _, backend) = await AsleepHost();
        var create = send("desktop:create", """{ "id": "new", "host": "wsl://far" }""");
        await send("desktop:setActive", """{ "id": "here" }""").WaitAsync(TestTimeouts.Hang);
        back.SetResult();
        await create.WaitAsync(TestTimeouts.Hang);

        Assert.Equal("here", backend.SettleActive(["here", "new"]));
    }

    /// <summary>Two asked for, one after the other: the later one is in front, though the first took longer and nobody pressed a tab.</summary>
    [Fact]
    public async Task OfTwoDesktopsAskedFor_TheLaterIsInFront_WhicheverHostIsSlower()
    {
        var (send, _, _, back, _, backend) = await AsleepHost();
        var slow = send("desktop:create", """{ "id": "slow", "host": "wsl://far" }""");
        await send("desktop:create", """{ "id": "quick" }""").WaitAsync(TestTimeouts.Hang);
        back.SetResult();
        await slow.WaitAsync(TestTimeouts.Hang);

        Assert.Equal("quick", backend.SettleActive(["here", "slow", "quick"]));
    }

    /// <summary>
    /// A tab moved to the host that is asleep is ahead of this computer's own changes too: a reload behind it waits a moment,
    /// not for the host, and what is asked after the reload still comes after the move.
    /// </summary>
    [Fact]
    public async Task ARestoreBehindAMoveToThatHost_WaitsOnlyAMoment_AndTheOrderStays()
    {
        var time = new Microsoft.Extensions.Time.Testing.FakeTimeProvider(DateTimeOffset.UnixEpoch);
        var (send, _, _, back, page, _) = await AsleepHost(time);
        var move = send("desktop:moveProcess", """{ "processId": "p-here", "toDesktopId": "far" }""");
        var restore = send("desktop:restore", "{}");
        var after = send("desktop:rename", """{ "id": "here", "name": "Work" }""");

        await AdvanceUntil(restore, time);

        Assert.Contains("\"here\"", page.Snapshot()[^1]);
        Assert.False(move.IsCompleted || after.IsCompleted);
        back.SetResult();
        await Task.WhenAll(move, after).WaitAsync(TestTimeouts.Hang);
    }

    /// <summary>
    /// The host is back and this window's changes for it are still being made: a listing read in between lacked the terminal
    /// that was about to be recorded, and the page does not draw a tab's terminals from what is announced later.
    /// </summary>
    [Fact]
    public async Task AListing_OfAHostThatStillHasChangesToMake_IsReadBehindThem()
    {
        TaskCompletionSource Signal() => new(TaskCreationOptions.RunContinuationsAsynchronously);
        var (made, changing, listed) = (Signal(), Signal(), Signal());
        var (send, _, remote, back, page, _) = await AsleepHost();
        remote.Arrived = method =>
        {
            if (method == "desktop.list") listed.TrySetResult();
            if (method != "desktop.addProcess") return Task.CompletedTask;
            changing.SetResult();
            return made.Task;
        };
        var write = send("desktop:addProcess", """{ "desktopId": "far", "process": { "id": "p-late", "name": "PS1", "type": "powershell" } }""");
        back.SetResult();
        await changing.Task.WaitAsync(TestTimeouts.Hang);
        var listing = send("desktop:list", """{ "host": "wsl://far" }""");
        await listed.Task.WaitAsync(TestTimeouts.Hang);

        remote.DesktopsJson = $"[{Desktop("after")}]";
        made.SetResult();
        await Task.WhenAll(write, listing).WaitAsync(TestTimeouts.Hang);

        Assert.Contains("\"after\"", page.Snapshot()[^1]);
    }

    /// <summary>A change that takes its turn after a wait of the clock: the wait is armed off this thread, so it is moved until it is over.</summary>
    private static async Task AdvanceUntil(Task done, Microsoft.Extensions.Time.Testing.FakeTimeProvider time)
    {
        var giveUp = DateTime.UtcNow + TestTimeouts.Hang;
        while (!done.IsCompleted && DateTime.UtcNow < giveUp)
        {
            time.Advance(HostQueues.OthersWait);
            await Task.WhenAny(done, Task.Delay(10));
        }
        Assert.True(done.IsCompletedSuccessfully);
    }

    [Fact]
    public async Task ThisComputersDaemon_IsMadeToHoldADesktop_OnlyWhenAskedForTheWindowsTab()
    {
        var (backend, local, _) = Make();
        local.DesktopsJson = $"[{Desktop("closed", detached: true)}]";

        // A listing is a listing: a host whose own desktops are all closed while other hosts have
        // tabs is not a reason to make one (that is what brought "Desktop N" back after a close).
        await backend.GetLayoutAsync(null);
        Assert.DoesNotContain(local.Calls, c => c.Method == "desktop.create");

        await backend.GetLayoutAsync(null, makeATabIfNone: true);
        Assert.Contains(local.Calls, c => c.Method == "desktop.create");
    }

    /// <summary>
    /// Restore makes a tab only when the WINDOW has none — no host it asked has an attached desktop.
    /// Deciding it per host made a "Desktop N" on this computer on every reload after its own
    /// desktops were closed, while the window had tabs from other hosts.
    /// </summary>
    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task Restore_MakesATab_OnlyWhenNoHostHasOne(bool hostHasATab, bool expectCreate)
    {
        var (backend, local, remote) = Make();
        local.DesktopsJson = $"[{Desktop("closed", detached: true)}]";
        remote.DesktopsJson = hostHasATab ? $"[{Desktop("far")}]" : "[]";
        var transport = new CreateSessionDispatchTests.RecordingTransport();
        var handlers = new Dictionary<string, Func<JsonElement, Task>>();
        new LayoutHandler(new MessageSender(transport, new JsonSerializerOptions(JsonSerializerDefaults.Web)), backend)
            .Register((type, h) => handlers[type] = h);

        await handlers["desktop:restore"](J("""{"hosts":["workspace://me@host:22"]}"""));

        Assert.Equal(expectCreate, local.Calls.Any(c => c.Method == "desktop.create"));
        Assert.DoesNotContain(remote.Calls, c => c.Method == "desktop.create");
        using var reply = JsonDocument.Parse(transport.Snapshot()[^1]);
        Assert.Equal("desktop:restored", reply.RootElement.GetProperty("type").GetString());
        var ids = reply.RootElement.GetProperty("payload").GetProperty("desktops").EnumerateArray()
            .Select(d => d.GetProperty("id").GetString()).ToList();
        Assert.Contains("closed", ids);
        Assert.Equal(hostHasATab, ids.Contains("far"));
    }

    /// <summary>
    /// A reload's restore names no hosts (the page cannot know which hosts own its tabs before it has
    /// them), so the backend lists every host it holds a live bridge to. Without that, a reload dropped
    /// the tab of a desktop an SSH host's daemon owns whenever no restored tab connected to that host
    /// (#485). A host whose bridge has dropped is not asked: asking connects it.
    /// </summary>
    [Theory]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public async Task Restore_NamingNoHosts_ListsEveryHostWithALiveBridge(bool dropped, bool expectFar)
    {
        var local = new FakeDaemon { DesktopsJson = $"[{Desktop("near")}]" };
        var remote = new FakeDaemon { DesktopsJson = $"[{Desktop("far")}]" };
        var backend = new DaemonDesktopBackend(
            (host, _) => Task.FromResult<ISessionBridge>(host is null ? local : remote),
            notify: (_, _) => { });
        // The window met the host before the reload (it made a desktop there, or the rail listed it).
        await backend.GetLayoutAsync(Host);
        if (dropped) remote.Drop();
        remote.Calls.Clear();
        var transport = new CreateSessionDispatchTests.RecordingTransport();
        var handlers = new Dictionary<string, Func<JsonElement, Task>>();
        new LayoutHandler(new MessageSender(transport, new JsonSerializerOptions(JsonSerializerDefaults.Web)), backend)
            .Register((type, h) => handlers[type] = h);

        await handlers["desktop:restore"](J("""{"correlationId":"boot"}"""));

        using var reply = JsonDocument.Parse(transport.Snapshot()[^1]);
        var desktops = reply.RootElement.GetProperty("payload").GetProperty("desktops").EnumerateArray().ToList();
        Assert.Contains(desktops, d => d.GetProperty("id").GetString() == "near");
        Assert.Equal(expectFar, desktops.Any(d => d.GetProperty("id").GetString() == "far"));
        if (expectFar)
            Assert.Equal(Host, desktops.Single(d => d.GetProperty("id").GetString() == "far").GetProperty("host").GetString());
        else
            Assert.DoesNotContain(remote.Calls, c => c.Method == "desktop.list");
    }

    /// <summary>
    /// A reload in front of another host's desktop comes back on it: listing this computer, which a restore does first,
    /// made its first tab the active one. With the host gone, or its desktop closed by another client, there is no such
    /// tab: this computer's first stands in, and stays the active one when the desktop is a tab again.
    /// </summary>
    [Theory]
    [InlineData("connected", "far")]
    [InlineData("host gone", "near")]
    [InlineData("desktop closed", "near")]
    public async Task Restore_ComesBackOnTheActiveTab_OfAnotherHostToo(string then, string expected)
    {
        var local = new FakeDaemon { DesktopsJson = $"[{Desktop("near")}]" };
        var remote = new FakeDaemon { DesktopsJson = $"[{Desktop("far")}]" };
        var backend = new DaemonDesktopBackend(
            (host, _) => Task.FromResult<ISessionBridge>(host is null ? local : remote),
            notify: (_, _) => { });
        await backend.GetLayoutAsync(Host);
        await backend.SetActiveAsync("far");
        if (then == "host gone") remote.Drop();
        if (then == "desktop closed") remote.DesktopsJson = $"[{Desktop("far", detached: true)}]";
        var transport = new CreateSessionDispatchTests.RecordingTransport();
        var handlers = new Dictionary<string, Func<JsonElement, Task>>();
        new LayoutHandler(new MessageSender(transport, new JsonSerializerOptions(JsonSerializerDefaults.Web)), backend)
            .Register((type, h) => handlers[type] = h);

        // Twice: the first reload must not change what the second finds.
        for (var i = 0; i < 2; i++)
        {
            await handlers["desktop:restore"](J("""{"correlationId":"boot"}"""));

            using var reply = JsonDocument.Parse(transport.Snapshot()[^1]);
            var active = reply.RootElement.GetProperty("payload").GetProperty("desktops").EnumerateArray()
                .Where(d => d.GetProperty("isActive").GetBoolean()).Select(d => d.GetProperty("id").GetString());
            Assert.Equal([expected], active);
            if (then == "desktop closed") remote.DesktopsJson = $"[{Desktop("far")}]";
        }
    }

    /// <summary>A host named by the request AND live is listed once: its desktops are not sent twice.</summary>
    [Fact]
    public async Task Restore_ListsANamedLiveHostOnce()
    {
        var local = new FakeDaemon();
        var remote = new FakeDaemon { DesktopsJson = $"[{Desktop("far")}]" };
        var backend = new DaemonDesktopBackend(
            (host, _) => Task.FromResult<ISessionBridge>(host is null ? local : remote),
            notify: (_, _) => { });
        await backend.GetLayoutAsync(Host);
        var transport = new CreateSessionDispatchTests.RecordingTransport();
        var handlers = new Dictionary<string, Func<JsonElement, Task>>();
        new LayoutHandler(new MessageSender(transport, new JsonSerializerOptions(JsonSerializerDefaults.Web)), backend)
            .Register((type, h) => handlers[type] = h);

        await handlers["desktop:restore"](J($$"""{"hosts":["{{Host}}"]}"""));

        using var reply = JsonDocument.Parse(transport.Snapshot()[^1]);
        Assert.Single(reply.RootElement.GetProperty("payload").GetProperty("desktops").EnumerateArray(),
            d => d.GetProperty("id").GetString() == "far");
    }

    /// <summary>
    /// The test reset (closeAllSessions) forgets the desktops on every host this backend listed, not
    /// only this computer's: restore makes a tab only when no host has one, so a remote desktop left
    /// by an earlier spec came back as the reset page's only tab and its "local" commands ran there.
    /// A host that refuses is skipped, never a failed reset.
    /// </summary>
    [Fact]
    public async Task Clear_ForgetsTheDesktopsOfEveryListedHost()
    {
        var (backend, local, remote) = Make();
        local.DesktopsJson = $"[{Desktop("near")}]";
        remote.DesktopsJson = $"[{Desktop("far")}]";
        await backend.GetLayoutAsync(null);
        await backend.GetLayoutAsync("workspace://me@host:22");

        await backend.ClearAsync();

        var shutdown = remote.Calls.Single(c => c.Method == "desktop.shutdown").Args;
        Assert.Equal("far", shutdown.GetProperty("id").GetString());
        Assert.True(shutdown.GetProperty("force").GetBoolean());
        Assert.Contains(local.Calls, c => c.Method == "desktop.shutdown" && c.Args.GetProperty("id").GetString() == "near");
        Assert.Equal((0, 0, 0), backend.RoutingCounts);
    }

    /// <summary>
    /// On a test instance the reset also ends the terminals, on every host it forgets desktops on and BEFORE it
    /// forgets them: a terminal tile's session is bound to nothing else in this process, so a forgotten row left its
    /// shell running, and since #786 the next test's dock listed it.
    /// </summary>
    [Theory]
    [InlineData("e2e")]
    [InlineData("e2e-w2")]
    [InlineData("ci")]
    public async Task Clear_OnATestInstance_EndsTheTerminalsOfEveryListedHostFirst(string instance)
    {
        var (backend, local, remote) = Make(instance: instance);
        local.DesktopsJson = $"[{Desktop("near")}]";
        remote.DesktopsJson = $"[{Desktop("far")}]";
        await backend.GetLayoutAsync(null);
        await backend.GetLayoutAsync("workspace://me@host:22");

        await backend.ClearAsync();

        foreach (var daemon in new[] { local, remote })
        {
            var methods = daemon.Calls.Select(c => c.Method).ToList();
            Assert.Single(methods, ResetForTests);
            Assert.True(methods.IndexOf(ResetForTests) < methods.IndexOf("desktop.shutdown"), string.Join(", ", methods));
        }
    }

    /// <summary>The window of an instance a person works in never asks a daemon for it, whatever that daemon would say.</summary>
    [Theory]
    [InlineData("default")]
    [InlineData("dev")]
    [InlineData("demo")]
    public async Task Clear_OnAnyOtherInstance_NeverAsksForTheTerminals(string instance)
    {
        var (backend, local, remote) = Make(instance: instance);
        local.DesktopsJson = $"[{Desktop("near")}]";
        remote.DesktopsJson = $"[{Desktop("far")}]";
        await backend.GetLayoutAsync(null);
        await backend.GetLayoutAsync("workspace://me@host:22");

        await backend.ClearAsync();

        Assert.Contains(local.Calls, c => c.Method == "desktop.shutdown");
        Assert.DoesNotContain(local.Calls.Concat(remote.Calls), c => c.Method == ResetForTests);
    }

    /// <summary>A daemon that has no such method (an older build) or refuses still has its desktops forgotten.</summary>
    [Fact]
    public async Task Clear_WhenADaemonCannotEndItsTerminals_StillForgetsTheDesktops()
    {
        var (backend, local, _) = Make(instance: "e2e");
        local.DesktopsJson = $"[{Desktop("near")}]";
        local.Reply = m => m == ResetForTests ? new JsonRpcResponse(1, null, new JsonRpcError(-32601, "no such method")) : null;

        await backend.ClearAsync();

        Assert.Contains(local.Calls, c => c.Method == ResetForTests);
        Assert.Contains(local.Calls, c => c.Method == "desktop.shutdown");
        Assert.Equal((0, 0, 0), backend.RoutingCounts);
    }

    private const string ResetForTests = "sm.resetForTests";

    [Fact]
    public async Task Clear_SkipsAHostThatRefuses()
    {
        var (backend, local, remote) = Make();
        remote.DesktopsJson = $"[{Desktop("far")}]";
        await backend.GetLayoutAsync("workspace://me@host:22");
        remote.Reply = m => m == "desktop.list" ? new JsonRpcResponse(1, null, new JsonRpcError(-32000, "no")) : null;

        await backend.ClearAsync();

        Assert.Contains(local.Calls, c => c.Method == "desktop.list");
        Assert.Equal((0, 0, 0), backend.RoutingCounts);
    }

    [Fact]
    public async Task AnotherHost_IsOnlyAsked_NeverGivenADesktop()
    {
        var (backend, local, remote) = Make();
        remote.DesktopsJson = "[]";

        var layout = await backend.GetLayoutAsync("workspace://me@host:22");

        Assert.Empty(layout.Desktops);
        Assert.DoesNotContain(remote.Calls, c => c.Method == "desktop.create");
        Assert.Empty(local.Calls);
    }

    [Fact]
    public async Task AnOperation_GoesToTheHostThatListedTheDesktop_NotToTheLocalDaemon()
    {
        var (backend, local, remote) = Make();
        remote.DesktopsJson = $"[{Desktop("far")}]";
        await backend.GetLayoutAsync("workspace://me@host:22");

        await backend.RenameAsync("far", "Renamed");
        await backend.RemoveProcessAsync("p-far");
        await backend.RecordAttachmentAsync("far", "e1", "editor", null, null, null, null, null, """{"draft":"x"}""");

        Assert.Contains(remote.Calls, c => c.Method == "desktop.rename");
        Assert.Contains(remote.Calls, c => c.Method == "desktop.removeProcess");
        var record = remote.Calls.Single(c => c.Method == "desktop.recordAttachment").Args;
        Assert.Equal("x", record.GetProperty("payload").GetProperty("draft").GetString());
        Assert.DoesNotContain(local.Calls, c => c.Method is "desktop.rename" or "desktop.removeProcess" or "desktop.recordAttachment");
    }

    [Fact]
    public async Task ADesktopNobodyHasListed_BelongsToThisComputersDaemon()
    {
        var (backend, local, remote) = Make();

        await backend.RenameAsync("never-seen", "x");

        Assert.Contains(local.Calls, c => c.Method == "desktop.rename");
        Assert.Empty(remote.Calls);
    }

    [Fact]
    public async Task AnUnreachableHost_IsReported_WithFixedText()
    {
        var (backend, _, _) = Make();

        var ex = await Assert.ThrowsAsync<DesktopHostException>(() => backend.GetLayoutAsync("wsl://down"));

        Assert.Equal("That host could not be reached", ex.Message);
        Assert.False(ex.Unsupported);
    }

    [Fact]
    public async Task AHostThatNeverAnswersTheConnect_IsUnreachableWithinTheListBudget()
    {
        // The acquire honours its token, as a real connect does: it only ends when cancelled.
        var backend = new DaemonDesktopBackend(
            async (host, ct) => { await Task.Delay(Timeout.Infinite, ct); return new FakeDaemon(); },
            listBudget: TimeSpan.FromMilliseconds(150));

        var ex = await Assert.ThrowsAsync<DesktopHostException>(() => backend.GetLayoutAsync("wsl://slow")
            .WaitAsync(TestTimeouts.Hang));

        Assert.Equal("That host could not be reached", ex.Message);
    }

    [Fact]
    public async Task AnOlderDaemonWithNoDesktopRpcs_IsUnsupported_NotEmpty()
    {
        var old = new FakeDaemon { Reply = m => new JsonRpcResponse(1, null, new JsonRpcError(-32601, "Method 'desktop.list' not found")) };
        var (backend, _, _) = Make(old);

        var ex = await Assert.ThrowsAsync<DesktopHostException>(() => backend.GetLayoutAsync("workspace://old@host:22"));

        Assert.True(ex.Unsupported);
    }

    [Fact]
    public async Task TheActiveTab_StaysInThisWindow_AndIsNeverSentToADaemon()
    {
        var (backend, local, _) = Make();
        local.DesktopsJson = $"[{Desktop("a")},{Desktop("b")}]";
        await backend.SetActiveAsync("b");

        var layout = await backend.GetLayoutAsync(null);

        Assert.Equal("b", layout.ActiveDesktopId);
        Assert.True(layout.Desktops.Single(d => d.Id == "b").IsActive);
        Assert.DoesNotContain(local.Calls, c => c.Method.Contains("setActive", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task Reattach_ReportsDetachedToAttached_AndHandsBackTheDesktop()
    {
        var (backend, local, _) = Make();
        local.DesktopsJson = $"[{Desktop("d", detached: true)}]";
        local.Reply = m => m == "desktop.reattach"
            ? new JsonRpcResponse(1, J($$"""{"reattached":true,"known":true,"desktop":{{Desktop("d")}}}"""), null)
            : null;
        await backend.GetLayoutAsync(null);

        var result = await backend.ReattachAsync("d");

        Assert.True(result.Reattached);
        Assert.Equal("p-d", result.Snapshot!.Desktops.Single().Processes.Single().Id);
    }

    /// <summary>
    /// Two windows can share this backend (the app and a browser). A change told without the asking window's id is taken by
    /// both for their own, and the other one kept a tab whose desktop was gone: every command in it answered "Unknown console".
    /// </summary>
    [Theory]
    [InlineData("desktop:shutdown", "desktop.shutdown", "\"originRequestId\":\"mine\",", "mine")]
    [InlineData("desktop:shutdown", "desktop.shutdown", "", "c1")]
    [InlineData("desktop:reattach", "desktop.reattach", "\"originRequestId\":\"mine\",", "mine")]
    [InlineData("desktop:reattach", "desktop.reattach", "", "c1")]
    public async Task AShutdownAndAReattach_NameTheWindowThatAsked(string type, string method, string origin, string expected)
    {
        var (backend, local, _) = Make();
        local.DesktopsJson = $"[{Desktop("d", detached: true)}]";
        var (ask, _) = Handler(backend);

        await ask($$"""{"type":"{{type}}","id":"d",{{origin}}"correlationId":"c1"}""");

        Assert.Equal(expected, local.Calls.Single(c => c.Method == method).Args.GetProperty("originRequestId").GetString());
    }

    [Fact]
    public async Task Clear_ForgetsEachDesktopThroughShutdown_NotAWipeRpc()
    {
        var (backend, local, _) = Make();
        local.DesktopsJson = $"[{Desktop("a")},{Desktop("b")}]";

        await backend.ClearAsync();

        Assert.Equal(2, local.Calls.Count(c => c.Method == "desktop.shutdown"));
        Assert.DoesNotContain(local.Calls, c => c.Method.Contains("clear", StringComparison.OrdinalIgnoreCase));
    }

    // ── Shutting down a desktop this window never opened ───────────────────────────────────────

    private const string Host = "workspace://me@host:22";

    private static (Func<string, Task<JsonElement>> Ask, List<(IReadOnlySet<string> Forget, DesktopWorkOwner? Owner)> Stops) Handler(
        DaemonDesktopBackend backend, Func<DesktopSnapshot, Task<DesktopStopOutcome>>? stop = null)
    {
        var transport = new CreateSessionDispatchTests.RecordingTransport();
        var handlers = new Dictionary<string, Func<JsonElement, Task>>();
        var stops = new List<(IReadOnlySet<string>, DesktopWorkOwner?)>();
        new LayoutHandler(new MessageSender(transport, new JsonSerializerOptions(JsonSerializerDefaults.Web)), backend,
            stopDesktop: (desktop, _, owner, forget) =>
            {
                stops.Add((forget, owner));
                return stop?.Invoke(desktop) ?? Task.FromResult(new DesktopStopOutcome([], desktop.Processes.Select(p => p.Id).ToList(), () => Task.CompletedTask));
            }).Register((type, h) => handlers[type] = h);
        return (async request =>
        {
            var root = J(request);
            await handlers[root.GetProperty("type").GetString()!](root);
            return J(transport.Snapshot()[^1]);
        }, stops);
    }

    /// <summary>
    /// The window listed it from its host; this backend may never have met it (it restarted since). Without
    /// the host it asked this computer's daemon, which has no such desktop, and reported it shut down.
    /// </summary>
    [Fact]
    public async Task ANeverOpenedRemoteDesktop_IsPreviewedAndShutDownOnItsOwnHost()
    {
        var (backend, local, remote) = Make();
        remote.DesktopsJson = $"[{Desktop("far", detached: true)}]";
        var (ask, stops) = Handler(backend);

        var preview = (await ask($$"""{"type":"desktop:shutdownPreview","id":"far","host":"{{Host}}","correlationId":"c1"}""")).GetProperty("payload");
        Assert.True(preview.GetProperty("known").GetBoolean());
        Assert.True(preview.GetProperty("detached").GetBoolean());
        Assert.Equal("p-far", Assert.Single(preview.GetProperty("work").EnumerateArray()).GetProperty("id").GetString());

        var reply = await ask($$"""{"type":"desktop:shutdown","id":"far","host":"{{Host}}","seen":["p-far"],"correlationId":"c2"}""");
        Assert.Equal("desktop:shutdown:result", reply.GetProperty("type").GetString());
        Assert.Equal(Host, Assert.Single(stops).Owner?.Host);
        var sent = remote.Calls.Single(c => c.Method == "desktop.shutdown").Args;
        Assert.Equal("far", sent.GetProperty("id").GetString());
        Assert.Equal("p-far", Assert.Single(sent.GetProperty("onOwnerHost").EnumerateArray()).GetString());
        Assert.Empty(local.Calls);
    }

    [Fact]
    public async Task AnUnreachableHost_IsNamedInTheRefusal_WithNoInternals_AndForgetGoesToTheDaemon()
    {
        var (backend, local, _) = Make();
        local.DesktopsJson = $"[{Desktop("mixed")}]";
        var config = new WslTransportConfig { Distro = "beagle-x" };
        var fail = true;
        var (ask, stops) = Handler(backend, _ => fail
            ? throw new DesktopStopException([new("p-mixed", "pty", config, new IOException("10.0.0.9 secret-detail"))])
            : Task.FromResult(DesktopStopOutcome.None));

        var refused = await ask("""{"type":"desktop:shutdown","id":"mixed","correlationId":"c1"}""");
        Assert.Equal("desktop:shutdown:error", refused.GetProperty("type").GetString());
        Assert.DoesNotContain("secret-detail", refused.ToString());
        var said = refused.GetProperty("payload");
        Assert.Equal("c1", said.GetProperty("correlationId").GetString());
        Assert.Equal("work-running", said.GetProperty("code").GetString());
        var failure = Assert.Single(said.GetProperty("failures").EnumerateArray());
        Assert.True(failure.GetProperty("unreachable").GetBoolean());
        Assert.Equal("terminal", failure.GetProperty("kind").GetString());
        Assert.Equal("beagle-x", failure.GetProperty("host").GetProperty("label").GetString());
        Assert.DoesNotContain(local.Calls, c => c.Method == "desktop.shutdown");

        fail = false;
        var done = await ask("""{"type":"desktop:shutdown","id":"mixed","forget":["p-mixed"],"correlationId":"c2"}""");
        Assert.Equal("desktop:shutdown:result", done.GetProperty("type").GetString());
        Assert.Equal(["p-mixed"], stops[^1].Forget);
        var sent = local.Calls.Single(c => c.Method == "desktop.shutdown").Args;
        Assert.Equal("p-mixed", Assert.Single(sent.GetProperty("abandoned").EnumerateArray()).GetString());
        Assert.False(sent.GetProperty("force").GetBoolean());
    }

    /// <summary>The user was shown no terminals; one has appeared since. Nothing is stopped.</summary>
    [Fact]
    public async Task ADesktopHoldingMoreThanTheUserWasShown_IsKept()
    {
        var (backend, local, _) = Make();
        local.DesktopsJson = $"[{Desktop("grew")}]";
        var (ask, stops) = Handler(backend);

        var reply = await ask("""{"type":"desktop:shutdown","id":"grew","seen":[],"correlationId":"c1"}""");

        Assert.Equal("changed", reply.GetProperty("payload").GetProperty("code").GetString());
        Assert.Empty(stops);
        Assert.DoesNotContain(local.Calls, c => c.Method == "desktop.shutdown");
    }

    [Fact]
    public async Task AnOwnerThatCannotBeAsked_IsItsOwnAnswer()
    {
        var (backend, _, _) = Make();
        var (ask, stops) = Handler(backend);
        var reply = await ask("""{"type":"desktop:shutdown","id":"x","host":"wsl://down","correlationId":"c1"}""");
        Assert.Equal("owner-unreachable", reply.GetProperty("payload").GetProperty("code").GetString());
        Assert.Empty(stops);
    }

    /// <summary>
    /// A daemon from before <c>abandoned</c> ends what it can and refuses over the record the user agreed to
    /// leave. Its rows are then forgotten, and only then: a refusal over anything else stands.
    /// </summary>
    [Theory]
    [InlineData("p-old", true)]
    [InlineData("something-else", false)]
    public async Task AnOlderDaemon_ForgetsOnlyWhenExactlyTheAbandonedRecordsAreLeft(string failed, bool forgets)
    {
        var (backend, local, _) = Make();
        local.DesktopsJson = $"[{Desktop("old")}]";
        var refusals = 0;
        local.Reply = m => m == "desktop.shutdown" && refusals++ == 0
            ? new JsonRpcResponse(1, null, new JsonRpcError(-32602, "kept",
                J($$"""{"reason":"work-running","failures":[{"id":"{{failed}}","kind":"pty","reason":"x"}]}""")))
            : null;

        var shutdown = backend.ShutdownAsync("old", null, abandoned: ["p-old"]);
        if (forgets) await shutdown;
        else await Assert.ThrowsAsync<DesktopHostException>(() => shutdown);

        var calls = local.Calls.Where(c => c.Method == "desktop.shutdown").ToList();
        Assert.Equal(forgets ? 2 : 1, calls.Count);
        if (forgets) Assert.True(calls[1].Args.GetProperty("force").GetBoolean());
    }
}
