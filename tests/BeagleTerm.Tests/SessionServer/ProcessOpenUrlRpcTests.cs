using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using BeagleTerm.SessionServer;
using BeagleTerm.Sessions;
using BeagleTerm.Terminal;
using Porta.Pty;
using Xunit;

namespace BeagleTerm.Tests.ActivityPush;

/// <summary>
/// process.openUrl: a program on the host (bctl open, as $BROWSER) asks for a page, and the
/// window holding its terminal is told — with the session manager, so it can forward a port of the
/// right host first. The caller is a different client from the window: bctl connects on its own.
/// </summary>
public class ProcessOpenUrlRpcTests
{
    private sealed class QuietPty : IPtyConnection
    {
        public Stream ReaderStream { get; } = new BlockingReader();
        public Stream WriterStream { get; } = new MemoryStream();
        public int Pid => 1;
        public int ExitCode => 0;
#pragma warning disable CS0067
        public event EventHandler<PtyExitedEventArgs>? ProcessExited;
#pragma warning restore CS0067
        public bool WaitForExit(int ms) => false;
        public void Kill() { }
        public void Resize(int c, int r) { }
        public void Dispose() { }

        private sealed class BlockingReader : Stream
        {
            public override async ValueTask<int> ReadAsync(Memory<byte> b, CancellationToken ct = default)
            {
                await Task.Delay(Timeout.Infinite, ct);
                return 0;
            }
            public override int Read(byte[] b, int o, int c) => ReadAsync(b.AsMemory(o, c)).AsTask().GetAwaiter().GetResult();
            public override bool CanRead => true; public override bool CanSeek => false; public override bool CanWrite => false;
            public override long Length => 0; public override long Position { get => 0; set { } }
            public override void Flush() { } public override long Seek(long o, SeekOrigin w) => 0;
            public override void SetLength(long v) { } public override void Write(byte[] b, int o, int c) { }
        }
    }

    private sealed record Peer(ServerClient Client, MemoryStream Sink);

    private static Peer NewPeer(ConcurrentDictionary<string, ServerClient> clients)
    {
        var sink = new MemoryStream();
        var client = new ServerClient(new StreamReader(Stream.Null),
            new StreamWriter(sink, new UTF8Encoding(false)) { AutoFlush = true });
        clients[client.Id] = client;
        return new Peer(client, sink);
    }

    /// <summary>A handler with one terminal p1 in manager "sm-7", held by <c>Window</c>; <c>Cli</c> is bctl.</summary>
    private static (ProcessRpcHandler Handler, Peer Window, Peer Cli, ConcurrentDictionary<string, ServerClient> Clients) Rig(bool owned = true)
    {
        var clients = new ConcurrentDictionary<string, ServerClient>();
        var handler = new ProcessRpcHandler(new(), clients);
        var window = NewPeer(clients);
        var cli = NewPeer(clients);
        var model = new ProcessModel
        {
            Id = "p1", SessionManagerId = "sm-7", Kind = ProcessKind.Pty, Command = "bash", Name = "bash",
            StartedAt = DateTime.UtcNow, Cols = 100, Rows = 30,
        };
        var proc = new ManagedProcess(model, new QuietPty(), onExited: null);
        proc.AttachAndStartReading(null);
        handler.SeedProcessForTest(proc);
        if (owned) handler.SeedOwnerForTest("p1", window.Client.Id);
        return (handler, window, cli, clients);
    }

    private static async Task<JsonElement> CallAsync(ProcessRpcHandler h, Peer caller, object args, string method = "process.openUrl")
    {
        caller.Sink.SetLength(0);
        var request = JsonRpcProtocol.TryParseRequest(JsonRpcProtocol.SerializeRequest(7, method, args))!;
        await h.HandleAsync(method, caller.Client, request, CancellationToken.None);
        return JsonDocument.Parse(caller.Sink.ToArray()).RootElement.Clone();
    }

    private static JsonElement[] Frames(Peer p) =>
        Encoding.UTF8.GetString(p.Sink.ToArray())
            .Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Select(l => JsonDocument.Parse(l).RootElement.Clone())
            .ToArray();

    [Fact]
    public async Task TheWindowHoldingTheTerminal_IsToldTheAddressAndItsSessionManager()
    {
        var (h, window, cli, _) = Rig();
        var reply = await CallAsync(h, cli, new { url = "http://localhost:5173/", processId = "p1" });

        Assert.Equal(1, reply.GetProperty("result").GetProperty("delivered").GetInt32());
        var frame = Assert.Single(Frames(window));
        Assert.Equal("process.urlRequested", frame.GetProperty("method").GetString());
        var p = frame.GetProperty("params");
        Assert.Equal("http://localhost:5173/", p.GetProperty("url").GetString());
        // No target named: the window's setting decides, so the daemon says so rather than choosing.
        Assert.Equal("default", p.GetProperty("target").GetString());
        Assert.Equal("p1", p.GetProperty("processId").GetString());
        Assert.Equal("sm-7", p.GetProperty("sessionManagerId").GetString());
    }

    [Fact]
    public async Task APageFromATerminal_CarriesTheSameReuseDecisionAsBrowserOpen_KeyedOnItsToken()
    {
        var (h, window, cli, _) = Rig();
        h.BrowserHostIdentity = "host-test";
        // The token proves its own terminal; the claimed processId only routes the address to p1's window.
        var token = ProcessTokens.Issue("p-openurl-caller");
        try
        {
            await CallAsync(h, cli, new Dictionary<string, object> { ["url"] = "http://localhost:8765/open.html", ["processId"] = "p1", [ProcessTokens.Param] = token });
            var p = Assert.Single(Frames(window)).GetProperty("params");
            // The caller is in no project here: the terminal is the scope.
            Assert.Equal(BrowserPanelReuse.PanelIdFor("host-test", "terminal:p-openurl-caller", "http://localhost:8765"),
                p.GetProperty("reusePanelId").GetString());
            Assert.Equal("p-openurl-caller", p.GetProperty("besideProcessId").GetString());
        }
        finally
        {
            ProcessTokens.Revoke("p-openurl-caller");
        }

        // A claimed processId with no token routes the address, but keys nothing.
        window.Sink.SetLength(0);
        await CallAsync(h, cli, new { url = "http://localhost:8765/", processId = "p1" });
        var q = Assert.Single(Frames(window)).GetProperty("params");
        // (A null field is left off the wire.)
        Assert.False(q.TryGetProperty("reusePanelId", out var r) && r.ValueKind != JsonValueKind.Null);
        Assert.False(q.TryGetProperty("besideProcessId", out var b) && b.ValueKind != JsonValueKind.Null);
        Assert.Equal("p1", q.GetProperty("processId").GetString());
    }

    [Fact]
    public async Task APanelTarget_IsCarriedThrough()
    {
        var (h, window, cli, _) = Rig();
        await CallAsync(h, cli, new { url = "https://example.com", processId = "p1", target = "panel" });
        Assert.Equal("panel", Assert.Single(Frames(window)).GetProperty("params").GetProperty("target").GetString());
    }

    [Theory]
    [InlineData("system", "system")]
    [InlineData("default", "default")]
    [InlineData("tab", "default")]
    [InlineData("", "default")]
    public async Task AnExplicitTarget_IsCarried_AndAnythingElseIsLeftToTheWindow(string sent, string carried)
    {
        var (h, window, cli, _) = Rig();
        await CallAsync(h, cli, new { url = "https://example.com", processId = "p1", target = sent });
        Assert.Equal(carried, Assert.Single(Frames(window)).GetProperty("params").GetProperty("target").GetString());
    }

    [Fact]
    public async Task OnlyTheHolder_IsTold_NotEveryWindow()
    {
        var (h, window, cli, clients) = Rig();
        var otherWindow = NewPeer(clients);
        await CallAsync(h, cli, new { url = "https://example.com", processId = "p1" });
        Assert.Single(Frames(window));
        Assert.Empty(Frames(otherWindow));
    }

    [Fact]
    public async Task ATerminalNobodyHolds_IsAnErrorTheCallerCanActOn_NotASilentSuccess()
    {
        // bctl prints the address when it gets this, and exits nonzero so $BROWSER falls through.
        var (h, _, cli, _) = Rig(owned: false);
        var reply = await CallAsync(h, cli, new { url = "https://example.com", processId = "p1" });
        var error = reply.GetProperty("error");
        Assert.Equal("no-window", error.GetProperty("data").GetProperty("reason").GetString());
    }

    [Fact]
    public async Task WithoutATerminal_EveryOtherClientIsTold_AndNoManagerIsClaimed()
    {
        var (h, window, cli, _) = Rig();
        var reply = await CallAsync(h, cli, new { url = "https://example.com" });

        Assert.Equal(1, reply.GetProperty("result").GetProperty("delivered").GetInt32());
        var p = Assert.Single(Frames(window)).GetProperty("params");
        // Null fields are omitted on the wire; either way, no manager is claimed.
        Assert.True(!p.TryGetProperty("sessionManagerId", out var sm) || sm.ValueKind == JsonValueKind.Null);
        Assert.DoesNotContain(Frames(cli), f => f.TryGetProperty("method", out _));
    }

    [Theory]
    [InlineData("file:///etc/passwd")]
    [InlineData("javascript:alert(1)")]
    [InlineData("localhost:3000")]
    [InlineData("")]
    public async Task OnlyHttpAndHttps_AreOpened(string url)
    {
        var (h, window, cli, _) = Rig();
        var reply = await CallAsync(h, cli, new { url, processId = "p1" });
        Assert.True(reply.TryGetProperty("error", out _));
        Assert.Empty(Frames(window));
    }

    private static void DeclareWindow(Peer p) =>
        Assert.True(p.Client.TryDeclareWindow(JsonRpcProtocol.TryParseRequest(JsonRpcProtocol.SerializeRequest(1, "surface.list", new { window = true }))!));

    [Fact]
    public async Task ALinkFollowedOnAPhone_GoesToTheWindowHoldingTheTerminal_AndSaysSo()
    {
        var (h, window, phone, clients) = Rig();
        var other = NewPeer(clients);
        DeclareWindow(window);
        DeclareWindow(other);
        var reply = await CallAsync(h, phone, new { url = "http://localhost:5173/", processId = "p1", target = "system" }, "process.followUrl");
        Assert.Equal(1, reply.GetProperty("result").GetProperty("delivered").GetInt32());
        var p = Assert.Single(Frames(window)).GetProperty("params");
        Assert.Equal(("http://localhost:5173/", "sm-7", "default", true),
            (p.GetProperty("url").GetString(), p.GetProperty("sessionManagerId").GetString(), p.GetProperty("target").GetString(), p.GetProperty("followed").GetBoolean()));
        Assert.Empty(Frames(other));
    }

    /// <summary>In another window the address would be another computer's: nobody is told.</summary>
    [Theory]
    [InlineData("gone", true, "window")]
    [InlineData("", true, "window")]
    [InlineData("p1", false, "window")]
    [InlineData("p1", true, "remote window")]
    [InlineData("p1", true, "program")]
    public async Task ALinkOfATerminalNoWindowHolds_IsOpenedNowhere(string processId, bool owned, string holds)
    {
        var (h, holder, phone, clients) = Rig(owned);
        var other = NewPeer(clients);
        if (holds == "window") DeclareWindow(holder);
        if (holds == "remote window") Assert.True(holder.Client.TryDeclareWindow(WindowOrigin.Remote));
        DeclareWindow(other);
        var reply = await CallAsync(h, phone, new { url = "http://localhost:5173/", processId }, "process.followUrl");
        Assert.Equal("no-window", reply.GetProperty("error").GetProperty("data").GetProperty("reason").GetString());
        Assert.Empty(Frames(holder));
        Assert.Empty(Frames(other));
    }

    [Fact]
    public void AnOversizedAddress_IsRefused()
    {
        var url = "https://example.com/?q=" + new string('a', ProcessRpcHandler.MaxOpenUrlChars);
        Assert.NotNull(ProcessRpcHandler.InvalidOpenUrl(url));
        Assert.Null(ProcessRpcHandler.InvalidOpenUrl("https://accounts.example.com/o/oauth2/auth?redirect_uri=http%3A%2F%2Flocalhost%3A8085%2F"));
    }

    [Theory]
    [InlineData("process.openUrl")]
    [InlineData("process.followUrl")]
    public void OpenUrl_IsRegisteredUnordered_SoItNeverQueuesBehindTheTerminalsInput(string method)
    {
        Assert.True(DispatchOrdering.HasPolicy(method));
        var request = JsonRpcProtocol.TryParseRequest(
            JsonRpcProtocol.SerializeRequest(1, method, new { url = "https://example.com", processId = "p1" }))!;
        Assert.Null(DispatchOrdering.KeyFor(request, authenticated: true));
    }
}
