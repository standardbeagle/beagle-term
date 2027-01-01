using System.Collections.Concurrent;
using System.Net.Sockets;
using System.Reflection;
using System.Text.Json;
using BeagleTerm.SessionServer;
using BeagleTerm.Terminal;
using BeagleTerm.Tests.Helpers;
using Xunit;
using Daemon = BeagleTerm.SessionServer.SessionServer;

namespace BeagleTerm.Tests.Sessions;

/// <summary>
/// A window that is started again asks for its shells, terminals and chats before the daemon has noticed that the last one's
/// connection has ended. It used to be refused for a holder that was gone. Each test stops the daemon between the end of the
/// first connection and its notice of it, and asks in that gap (tests/Statewalk/models/checked/closed-holder.kdl).
/// </summary>
[Collection("IntegrationServer")]
[Trait("Category", "Integration")]
public sealed class ClosedHolderTests : IAsyncLifetime
{
    private readonly Daemon _server = new(port: 9174);
    private DaemonWireClient _first = null!;
    private DaemonWireClient _next = null!;
    private ServerClient _holder = null!;
    private string _manager = null!;

    public async Task InitializeAsync()
    {
        await _server.StartLocalAsync();
        _first = await DaemonWireClient.ConnectSocketAsync(_server.LocalSocketPath);
        _manager = Result(await ConnectShellAsync(_first)).GetProperty("sessionManagerId").GetString()!;
        var clients = (ConcurrentDictionary<string, ServerClient>)typeof(Daemon)
            .GetField("_clients", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(_server)!;
        _holder = Assert.Single(clients.Values);
        _holder.ClosedNoticeBound = TestTimeouts.Hang; // a busy machine is no reason to judge early here
        _next = await DaemonWireClient.ConnectSocketAsync(_server.LocalSocketPath);
    }

    public async Task DisposeAsync()
    {
        await _next.DisposeAsync();
        await _first.DisposeAsync();
        await _server.DisposeAsync();
    }

    private static Task<JsonElement> ConnectShellAsync(DaemonWireClient window) =>
        window.RequestAsync("sm.connect", new { connectionKind = "local", sessionKey = "closed-holder" });

    private static JsonElement Result(JsonElement reply)
    {
        Assert.True(reply.TryGetProperty("result", out var result), reply.GetRawText());
        return result;
    }

    private static void AssertRefused(JsonElement reply) =>
        Assert.True(reply.TryGetProperty("error", out var error)
            && error.GetProperty("message").GetString()!.Contains("another client holds this session"), reply.GetRawText());

    /// <summary>The first window's connection ends, and <paramref name="ask"/> is sent before the daemon has noticed.</summary>
    private async Task<JsonElement> AskBeforeItIsNoticedAsync(Func<Task<JsonElement>> ask)
    {
        var ended = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var notice = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var waits = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _holder.BeforeReadLoopEndedForTest = () => { ended.TrySetResult(); return notice.Task; };
        _holder.WaitsForItsEndForTest = () => waits.TrySetResult();
        try
        {
            await _first.DisposeAsync();
            await ended.Task.WaitAsync(TestTimeouts.Hang);
            var asked = ask();
            // Answered already: judged by a connection that has ended.
            await Task.WhenAny(asked, waits.Task).WaitAsync(TestTimeouts.Hang);
            notice.TrySetResult();
            return await asked.WaitAsync(TestTimeouts.Hang);
        }
        finally { notice.TrySetResult(); }
    }

    [Fact]
    public async Task AConnect_GetsTheShellBack()
    {
        var shell = Result(await AskBeforeItIsNoticedAsync(() => ConnectShellAsync(_next)));

        Assert.True(shell.GetProperty("reattached").GetBoolean());
        Assert.Equal(_manager, shell.GetProperty("sessionManagerId").GetString());
    }

    [Fact]
    public async Task AnAttach_GetsTheShellBack()
    {
        var shell = Result(await AskBeforeItIsNoticedAsync(
            () => _next.RequestAsync("sm.attach", new { sessionManagerId = _manager })));

        Assert.Equal("closed-holder", shell.GetProperty("sessionKey").GetString());
    }

    [Fact]
    public async Task ACommand_IsRun() =>
        Result(await AskBeforeItIsNoticedAsync(
            () => _next.RequestAsync("sm.exec", new { sessionId = _manager, executionId = "e1", command = "1" })));

    [Fact]
    public async Task ATerminal_IsAttached()
    {
        var program = OperatingSystem.IsWindows() ? "cmd.exe" : "cat";
        var processId = Result(await _first.RequestAsync("process.spawn",
            new { sessionManagerId = _manager, command = program, cols = 80, rows = 24 })).GetProperty("processId").GetString()!;

        Result(await AskBeforeItIsNoticedAsync(() => _next.RequestAsync("process.attach", new { processId, cols = 80, rows = 24 })));
    }

    /// <summary><c>bctl op start</c> and at once <c>bctl op cancel</c>: two connections, and the first has just gone.</summary>
    [Theory]
    [InlineData("operation.cancel")]
    [InlineData("process.kill")]
    public async Task ACommand_IsStopped(string method)
    {
        var processId = Result(await _first.RequestAsync("process.spawn", new
        {
            sessionManagerId = _manager, command = OperatingSystem.IsWindows() ? "cmd.exe" : "cat", cols = 80, rows = 24, launch = "operation"
        })).GetProperty("processId").GetString()!;

        Result(await AskBeforeItIsNoticedAsync(() => _next.RequestAsync(method, new { processId, operationId = "op-" + processId })));
    }

    [Fact]
    public async Task ATerminalThatHasEnded_ShowsItsLastScreen()
    {
        var windows = OperatingSystem.IsWindows();
        var processId = Result(await _first.RequestAsync("process.spawn", new
        {
            sessionManagerId = _manager, command = windows ? "cmd.exe" : "sh",
            args = windows ? new[] { "/c", "echo last words" } : ["-c", "echo last words"], cols = 80, rows = 24
        })).GetProperty("processId").GetString()!;
        await _first.WaitForFrameAsync(f => f.TryGetProperty("method", out var m) && m.GetString() == "process.exited"
            && f.GetProperty("params").GetProperty("processId").GetString() == processId, "the end of the terminal");

        var attached = Result(await AskBeforeItIsNoticedAsync(() => _next.RequestAsync("process.attach", new { processId, cols = 80, rows = 24 })));

        Assert.Equal("Exited", attached.GetProperty("state").GetString());
    }

    [Fact]
    public async Task APlainSession_IsAttached()
    {
        var sessionId = Result(await _first.RequestAsync("session.create", new { cols = 80, rows = 24 })).GetProperty("sessionId").GetString()!;

        Result(await AskBeforeItIsNoticedAsync(() => _next.RequestAsync("session.attach", new { sessionId })));
    }

    [Fact]
    public async Task AWindowThatIsStillThere_KeepsItsShell_AndTheOtherIsToldAtOnce()
    {
        _holder.WaitsForItsEndForTest = () => Assert.Fail("waited for a window that has not gone");

        AssertRefused(await ConnectShellAsync(_next));
        AssertRefused(await _next.RequestAsync("sm.attach", new { sessionManagerId = _manager }));

        Assert.True(Result(await ConnectShellAsync(_first)).GetProperty("reattached").GetBoolean());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)] // it sent something before it closed
    public async Task AnAgentChat_IsAttached(bool unread)
    {
        var (owner, next) = await AskForAChatAsync(theirs =>
        {
            if (unread) theirs.Send("{}\n"u8);
            theirs.Dispose();
        }, (holder, _) => holder.MarkReadLoopEnded());

        Assert.Equal(next, owner);
    }

    [Fact]
    public async Task AWindowThatHasJustSentSomething_KeepsItsChat()
    {
        var (owner, next) = await AskForAChatAsync(theirs => theirs.Send("{}\n"u8), (_, ours) => ours.Receive(new byte[16]));

        Assert.NotEqual(next, owner);
    }

    /// <summary>A window that never stops sending looks like one that has gone for as long as anyone looks: that ends.</summary>
    [Fact]
    public async Task AWindowWithAlwaysSomethingUnread_KeepsItsChat_AndTheOtherIsToldInTheEnd()
    {
        var (owner, next) = await AskForAChatAsync(theirs => theirs.Send("{}\n"u8), (_, _) => { }, limit: TimeSpan.FromMilliseconds(100));

        Assert.NotEqual(next, owner);
    }

    [Fact]
    public async Task ARequestThatNamesTheHolder_TakesTheChatOver_WithoutWaiting()
    {
        var (owner, next) = await AskForAChatAsync(theirs => theirs.Send("{}\n"u8), (_, _) => Assert.Fail("waited"), takeover: true);

        Assert.Equal(next, owner);
    }

    [Fact]
    public async Task AWindowThatIsSilent_KeepsItsChat_AndTheOtherIsToldAtOnce()
    {
        var (owner, next) = await AskForAChatAsync(_ => { }, (_, _) => Assert.Fail("waited"), silent: true);

        Assert.NotEqual(next, owner);
    }

    /// <summary>Its disconnect has been cleaned up already: a chat given to it now would stay with a window that is not there.</summary>
    [Fact]
    public async Task AWindowThatLeavesWhileItWaits_GetsNothing()
    {
        ServerClient? asking = null;
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => AskForAChatAsync(theirs => theirs.Dispose(),
            (holder, _) => { asking!.MarkDisconnectCleanupStarted(); holder.MarkReadLoopEnded(); }, asks: c => asking = c));
    }

    /// <summary>
    /// Who holds the chat after another window has asked for it. Nobody reads the holder's socket here: <paramref name="readLoop"/>
    /// stands for that, and runs when the request waits for it.
    /// </summary>
    private static async Task<(string? Owner, string Next)> AskForAChatAsync(Action<Socket> before, Action<ServerClient, Socket> readLoop,
        TimeSpan? limit = null, bool takeover = false, bool silent = false, Action<ServerClient>? asks = null)
    {
        var (theirs, ours) = await SocketPairAsync();
        using var peer = theirs;
        using var _ = ours;
        await using var holder = new ServerClient(ours) { ClosedNoticeBound = limit ?? TestTimeouts.Hang };
        await using var next = new ServerClient(new StreamReader(new MemoryStream()), new StreamWriter(new MemoryStream()));
        var clients = new ConcurrentDictionary<string, ServerClient> { [holder.Id] = holder, [next.Id] = next };
        var journal = new AgentSessionJournal("acp");
        journal.Register("chat", holder.Id, null, null);
        var waited = false;
        holder.WaitsForItsEndForTest = () => { if (!waited) readLoop(holder, ours); waited = true; };
        asks?.Invoke(next);
        before(theirs);
        Assert.Equal(!silent, ours.Poll(silent ? TimeSpan.Zero : TestTimeouts.Hang, SelectMode.SelectRead));

        var claim = await AgentSessionAttach.ClaimAsync(journal, clients, next,
            new JsonRpcRequest(1L, "acp.attach", JsonSerializer.SerializeToElement(new { sessionId = "chat", takeover = takeover ? holder.Id : null })), "chat", "acp",
            CancellationToken.None).WaitAsync(TestTimeouts.Hang);

        Assert.Equal(!silent && !takeover, waited);
        Assert.Equal(journal.OwnerOf("chat") == next.Id, claim.HeldBy is null);
        return (journal.OwnerOf("chat"), next.Id);
    }

    private static async Task<(Socket Theirs, Socket Ours)> SocketPairAsync()
    {
        using var listener = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        listener.Bind(new System.Net.IPEndPoint(System.Net.IPAddress.Loopback, 0));
        listener.Listen(1);
        var theirs = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        await theirs.ConnectAsync(listener.LocalEndPoint!).WaitAsync(TestTimeouts.Hang);
        return (theirs, await listener.AcceptAsync().WaitAsync(TestTimeouts.Hang));
    }
}
