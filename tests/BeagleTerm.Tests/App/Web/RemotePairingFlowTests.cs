using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using BeagleTerm.App;
using BeagleTerm.App.Handlers;
using BeagleTerm.App.RemoteAccess;
using BeagleTerm.Pty.Transport;
using BeagleTerm.SessionServer;
using BeagleTerm.Store;
using BeagleTerm.Terminal;
using BeagleTerm.Tests.Helpers;
using BeagleTerm.Web;
using BeagleTerm.Web.Auth;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace BeagleTerm.Tests.App.Web;

/// <summary>
/// A connection to a session server's <c>webdevice.*</c> / <c>webhost.*</c> handler with no socket: requests are
/// dispatched to the handler as this connection's <see cref="ServerClient"/>, and what the daemon writes back is read
/// as replies and notifications, off the writer's thread, as a network would deliver them.
/// </summary>
internal sealed class LoopbackDaemonBridge : ISessionBridge
{
    private readonly WebDeviceRpcHandler _daemon;
    private readonly ConcurrentDictionary<long, TaskCompletionSource<JsonRpcResponse>> _pending = new();
    private long _id;

    public LoopbackDaemonBridge(WebDeviceRpcHandler daemon, ConcurrentDictionary<string, ServerClient> clients, string host)
    {
        _daemon = daemon;
        Host = host;
        Client = new ServerClient(new StreamReader(new MemoryStream()),
            new StreamWriter(new LineSink(OnLine), new UTF8Encoding(false)) { AutoFlush = true });
        clients[Client.Id] = Client;
    }

    public ServerClient Client { get; }
    public string Host { get; }
    public event EventHandler<WorkspaceNotificationEventArgs>? NotificationReceived;
    public event EventHandler<TransportDisconnectedEventArgs>? Disconnected;

    public Task<JsonRpcResponse> SendRequestAsync(string method, object? @params = null, CancellationToken ct = default)
    {
        var id = Interlocked.Increment(ref _id);
        var done = new TaskCompletionSource<JsonRpcResponse>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pending[id] = done;
        var request = new JsonRpcRequest(id, method, @params is null ? null : JsonSerializer.SerializeToElement(@params));
        _ = Task.Run(() => _daemon.HandleAsync(method, Client, request, CancellationToken.None), CancellationToken.None);
        return done.Task.WaitAsync(TestTimeouts.Hang, ct);
    }

    public Task SendNotificationAsync(string method, object? @params = null, CancellationToken ct = default)
    {
        var request = new JsonRpcRequest(null, method, @params is null ? null : JsonSerializer.SerializeToElement(@params));
        return _daemon.HandleAsync(method, Client, request, ct);
    }

    /// <summary>The connection drops: the daemon cleans up after it, and the client is told.</summary>
    public void Drop()
    {
        _daemon.CleanupClient(Client.Id);
        Disconnected?.Invoke(this, new TransportDisconnectedEventArgs("dropped"));
    }

    private void OnLine(string line) => ThreadPool.QueueUserWorkItem(_ =>
    {
        using var doc = JsonDocument.Parse(line);
        if (doc.RootElement.TryGetProperty("method", out var m))
        {
            var p = doc.RootElement.TryGetProperty("params", out var pp) ? pp.Clone() : (JsonElement?)null;
            NotificationReceived?.Invoke(this, new WorkspaceNotificationEventArgs(m.GetString()!, p));
            return;
        }
        if (JsonRpcProtocol.TryParseResponse(line) is { Id: long id } response && _pending.TryRemove(id, out var done))
            done.TrySetResult(response);
    });

    public void Dispose() { }

    /// <summary>A write-only stream that hands on each complete line.</summary>
    private sealed class LineSink(Action<string> onLine) : Stream
    {
        private readonly List<byte> _buffer = [];
        public override void Write(byte[] buffer, int offset, int count)
        {
            lock (_buffer)
            {
                for (var i = offset; i < offset + count; i++)
                {
                    if (buffer[i] != (byte)'\n') { _buffer.Add(buffer[i]); continue; }
                    var line = Encoding.UTF8.GetString(_buffer.ToArray()).TrimEnd('\r');
                    _buffer.Clear();
                    if (line.Length > 0) onLine(line);
                }
            }
        }
        public override void Flush() { }
        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
    }
}

/// <summary>
/// "Window pairs it remotely" end to end (DESIGN.md, "Pairing from another computer"): a web host on a server with
/// no desktop window registers with that server's session server; the user's window, attached there as its local
/// window, asks for a code through it and draws the QR; a phone pairs with the code over HTTP; the approval card
/// arrives in the window naming the server, and the window's Allow lets the phone in. The web host itself — a
/// remote window — can never answer the card, and the window can revoke the phone again.
/// </summary>
public sealed class RemotePairingFlowTests : IAsyncLifetime
{
    private const string TailnetName = "server.tail1234.ts.net:8443";
    private readonly TestTempDir _dirTmp = TestTempDir.Create("remotepair");
    private string _dir => _dirTmp.Path;
    private readonly SessionStore _serverStore = TempStore.Create();
    private readonly SessionStore _windowStore = TempStore.Create();
    private readonly ConcurrentDictionary<string, ServerClient> _clients = new();
    private readonly CallClock _clock = new();
    private readonly WebDeviceRpcHandler _daemon;
    private readonly LoopbackDaemonBridge _webHostLink;
    private readonly LoopbackDaemonBridge _windowLink;
    /// <summary>What the web host does with a relayed op, for a test that loses or holds a reply; null = as it does.</summary>
    private Func<string, Func<Task<object>>, Task<object>>? _onWindowCall;
    private readonly HttpClient _http = new(new SocketsHttpHandler { UseCookies = false, AllowAutoRedirect = false });
    private readonly RecordingTransport _page = new();
    private readonly Dictionary<string, Func<JsonElement, Task>> _routes = new();
    private readonly WorkspaceTransportConfig _server = new() { Hostname = "server", Username = "me", Port = 22 };
    private WebHost? _host;
    private WebHostRegistration? _registration;
    private WebDeviceMessageHandler? _cards;

    public RemotePairingFlowTests()
    {
        _daemon = new WebDeviceRpcHandler(_clients, _clock);
        _webHostLink = new LoopbackDaemonBridge(_daemon, _clients, "server (web host)");
        _windowLink = new LoopbackDaemonBridge(_daemon, _clients, "server (window)");
    }

    private string Origin => $"http://127.0.0.1:{_host!.Port}";

    public async Task InitializeAsync()
    {
        Directory.CreateDirectory(_dir);
        // The web host on the server: its home is the server's session server.
        var auth = new WebAuth(_serverStore, new DaemonDeviceApprover(_ => Task.FromResult<ISessionBridge>(_webHostLink)));
        _host = new WebHost(new WebHostOptions(0, [TailnetName], _dir), auth);
        using var cts = TestTimeouts.HangToken();
        await _host.StartAsync(cts.Token);
        _http.BaseAddress = new Uri(Origin);
        _http.Timeout = TestTimeouts.Hang;
        _registration = new WebHostRegistration(
            r => _onWindowCall is { } on ? on(r.GetProperty("method").GetString()!, () => auth.HandleWindowCallAsync(r)) : auth.HandleWindowCallAsync(r),
            () => WebHostRegistration.OriginFor([TailnetName], _host.Port));
        await _registration.OnConnectedAsync(_webHostLink, cts.Token);

        // The user's window on another computer, attached to that session server over SSH.
        var sender = new MessageSender(_page, new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase });
        var hosts = new HostBridges();
        var host = Assert.IsType<HostBridge>(hosts.Add(_server, _windowLink));
        new RemoteAccessMessageHandler(sender, _windowStore, hosts: hosts).Register((t, h) => _routes[t] = h);
        _cards = new WebDeviceMessageHandler(sender, _ => throw new IOException("no local session server in this test"), hosts);
        _cards.Register((t, h) => _routes[t] = h);
        _cards.WireHost(host);
    }

    public async Task DisposeAsync()
    {
        _cards?.Dispose();
        _registration?.Dispose();
        _http.Dispose();
        if (_host is not null) await _host.DisposeAsync();
        _serverStore.Dispose();
        _windowStore.Dispose();
        _dirTmp.Dispose();
    }

    private async Task<JsonElement> AskAsync(string type, object payload)
    {
        var correlationId = Guid.NewGuid().ToString("N");
        var json = JsonSerializer.SerializeToElement(payload);
        var withId = new Dictionary<string, JsonElement> { ["correlationId"] = JsonSerializer.SerializeToElement(correlationId) };
        foreach (var p in json.EnumerateObject()) withId[p.Name] = p.Value.Clone();
        await _routes[type](JsonSerializer.SerializeToElement(withId)).WaitAsync(TestTimeouts.Hang);
        return _page.Reply(correlationId);
    }

    /// <summary><see cref="AskAsync"/> for a request that must succeed: an error reply fails here, naming itself.</summary>
    private async Task<JsonElement> AskOkAsync(string type, object payload)
    {
        var reply = await AskAsync(type, payload);
        Assert.False(reply.TryGetProperty("error", out _), $"{type} answered {reply.GetRawText()}");
        return reply;
    }

    private async Task<(HttpStatusCode Status, JsonElement Body)> PostAsync(string path, object body)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, path) { Content = JsonContent.Create(body) };
        request.Headers.TryAddWithoutValidation("Origin", Origin);
        var response = await _http.SendAsync(request);
        var text = await response.Content.ReadAsStringAsync();
        return (response.StatusCode, text.Length == 0 ? default : JsonDocument.Parse(text).RootElement.Clone());
    }

    [Fact]
    public async Task TheWindow_PairsAPhone_WithAWebHostOnAnotherComputer_AndRevokesIt()
    {
        // Settings lists the server's web host, at the address the phone reaches it by.
        var listed = await AskOkAsync("remote:hostWebHosts", new { });
        var server = Assert.Single(listed.GetProperty("hosts").EnumerateArray());
        Assert.Equal("me@server:22", server.GetProperty("connectionKey").GetString());
        var webHost = Assert.Single(server.GetProperty("webHosts").EnumerateArray());
        Assert.Equal("https://" + TailnetName, webHost.GetProperty("origin").GetString());
        var webHostId = webHost.GetProperty("id").GetString();

        // A code from that web host, in a QR address on its own name, the code in the fragment.
        var pair = await AskOkAsync("remote:hostPairCode", new { connectionKey = "me@server:22", webHostId });
        var code = pair.GetProperty("code").GetString()!;
        Assert.Equal($"https://{TailnetName}/pair#c={code}", pair.GetProperty("url").GetString());

        // The phone pairs with it; the card is the window's, naming the server.
        using var device = new TestDevice();
        var (status, body) = await PostAsync("/api/pair", new { code, publicKeyJwk = device.Jwk, label = "Andy's phone" });
        Assert.Equal(HttpStatusCode.Created, status);
        var card = await _page.WaitForAsync("webdevice:changed", p => p.GetProperty("requests").GetArrayLength() > 0);
        var request = card.GetProperty("requests")[0];
        Assert.Equal("Andy's phone", request.GetProperty("label").GetString());
        Assert.Equal(device.Key.Fingerprint, request.GetProperty("fingerprint").GetString());
        Assert.Equal("me@server:22", request.GetProperty("connectionKey").GetString());
        Assert.Equal("server", request.GetProperty("hostLabel").GetString());

        // The web host's own connection is a remote window there: it cannot answer its own question.
        var selfAnswer = await _webHostLink.SendRequestAsync("webdevice.answer",
            WindowDeclaration.Remote.Into(new Dictionary<string, object?> { ["id"] = request.GetProperty("id").GetString(), ["allow"] = true }));
        Assert.NotNull(selfAnswer.Error);
        var (_, pending) = await PostAsync("/api/pair/status", new { pairingId = body.GetProperty("pairingId").GetString() });
        Assert.Equal("pending", pending.GetProperty("state").GetString());

        // The window's Allow goes back to the server that asked.
        var answered = await AskOkAsync("webdevice:answer", new { id = request.GetProperty("id").GetString(), connectionKey = "me@server:22", allow = true });
        Assert.True(answered.GetProperty("answered").GetBoolean());
        await _host!.Auth.Pairing.WhenSettled().WaitAsync(TestTimeouts.Hang);
        var (_, state) = await PostAsync("/api/pair/status", new { pairingId = body.GetProperty("pairingId").GetString() });
        Assert.Equal("approved", state.GetProperty("state").GetString());
        var deviceId = state.GetProperty("deviceId").GetString();

        // Settings lists it, and Revoke cuts it off on the server's web host.
        var devices = await AskOkAsync("remote:hostDevices", new { connectionKey = "me@server:22", webHostId });
        var listed1 = Assert.Single(devices.GetProperty("devices").EnumerateArray());
        Assert.Equal(deviceId, listed1.GetProperty("id").GetString());
        Assert.DoesNotContain("agents", listed1.GetProperty("scopes").EnumerateArray().Select(x => x.GetString()));

        // Start agents, granted from the window: the server's web host writes it to its own device row, and the
        // list the window gets back says so. Turned off again the same way.
        var granted = await AskOkAsync("remote:hostSetScope", new { connectionKey = "me@server:22", webHostId, deviceId, scope = "agents", enabled = true });
        Assert.Contains("agents", Assert.Single(granted.GetProperty("devices").EnumerateArray()).GetProperty("scopes").EnumerateArray().Select(x => x.GetString()));
        Assert.Contains("agents", _serverStore.GetWebDevice(deviceId!)!.Scopes);
        Assert.Contains("observe", _serverStore.GetWebDevice(deviceId!)!.Scopes);
        var withdrawn = await AskOkAsync("remote:hostSetScope", new { connectionKey = "me@server:22", webHostId, deviceId, scope = "agents", enabled = false });
        Assert.DoesNotContain("agents", Assert.Single(withdrawn.GetProperty("devices").EnumerateArray()).GetProperty("scopes").EnumerateArray().Select(x => x.GetString()));
        Assert.DoesNotContain("agents", _serverStore.GetWebDevice(deviceId!)!.Scopes);
        await AskOkAsync("remote:hostSetScope", new { connectionKey = "me@server:22", webHostId, deviceId, scope = "agents", enabled = true });

        // Nothing but the three checkboxes is settable, and web.sock — which any of the user's processes on the
        // server reaches, an agent's included — cannot widen a device at all.
        var refused = await AskAsync("remote:hostSetScope", new { connectionKey = "me@server:22", webHostId, deviceId, scope = "observe", enabled = false });
        Assert.True(refused.TryGetProperty("error", out _));
        var viaWebSock = await _host.Auth.HandleControlAsync(JsonSerializer.SerializeToElement(new { method = "device.setScope", id = deviceId, scope = "terminal", enabled = true }));
        Assert.Equal("bad-request", JsonSerializer.SerializeToElement(viaWebSock).GetProperty("error").GetString());
        Assert.DoesNotContain("terminal", _serverStore.GetWebDevice(deviceId!)!.Scopes);
        var after = await AskOkAsync("remote:hostRevoke", new { connectionKey = "me@server:22", webHostId, deviceId });
        Assert.Empty(after.GetProperty("devices").EnumerateArray());
        Assert.False(_serverStore.GetWebDevice(deviceId!)!.IsActive);
    }

    [Theory]
    // The reply to the revoke is not one; the list then shows the device is gone.
    [InlineData(true, false, true)]
    // The revoke is confirmed and only the list after it cannot be read.
    [InlineData(false, true, true)]
    // Neither call says anything: not known, so never "revoked" and never an empty list.
    [InlineData(true, true, false)]
    public async Task ARevokeThatWentThrough_IsReportedAsOne_UnlessNothingCanSaySo(bool loseRevoke, bool loseList, bool reported)
    {
        var (webHostId, deviceId) = await PairedDeviceAsync();
        _onWindowCall = async (op, run) =>
        {
            var result = await run();
            return (op == "device.revoke" && loseRevoke) || (op == "devices.list" && loseList) ? new { error = "failed" } : result;
        };

        var reply = await AskAsync("remote:hostRevoke", new { connectionKey = "me@server:22", webHostId, deviceId });

        Assert.False(_serverStore.GetWebDevice(deviceId)!.IsActive);
        Assert.Equal(!reported, reply.TryGetProperty("error", out _));
        if (reported) Assert.Equal(deviceId, reply.GetProperty("revoked").GetString());
        if (loseList) Assert.False(reply.TryGetProperty("devices", out _));
    }

    [Fact]
    public async Task ARevokeThatDidNotHappen_IsAnError_EvenThoughTheHostStillAnswersItsList()
    {
        var (webHostId, deviceId) = await PairedDeviceAsync();
        _onWindowCall = (op, run) => op == "device.revoke" ? Task.FromResult<object>(new { error = "failed" }) : run();

        var reply = await AskAsync("remote:hostRevoke", new { connectionKey = "me@server:22", webHostId, deviceId });

        Assert.Contains("did not confirm", reply.GetProperty("error").GetString());
        Assert.True(_serverStore.GetWebDevice(deviceId)!.IsActive);
    }

    [Fact]
    public async Task ARevokeAnsweredAfterTheSessionServerGaveUp_IsReportedAsRevoked()
    {
        var (webHostId, deviceId) = await PairedDeviceAsync();
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _onWindowCall = async (op, run) =>
        {
            var result = await run();
            if (op != "device.revoke") return result;
            done.SetResult();
            await release.Task.WaitAsync(TestTimeouts.Hang);
            return result;
        };
        var waiting = _clock.NextCallWait();

        var asked = AskAsync("remote:hostRevoke", new { connectionKey = "me@server:22", webHostId, deviceId });
        await Task.WhenAll(done.Task, waiting).WaitAsync(TestTimeouts.Hang);
        _clock.Advance(_daemon.CallTimeout);
        var reply = await asked;
        release.SetResult();

        Assert.Equal(deviceId, reply.GetProperty("revoked").GetString());
        Assert.Empty(reply.GetProperty("devices").EnumerateArray());
    }

    [Fact]
    public async Task AScopeWhoseReplyIsLost_IsSettledByTheList()
    {
        var (webHostId, deviceId) = await PairedDeviceAsync();
        _onWindowCall = async (op, run) =>
        {
            var result = await run();
            return op == "device.setScope" ? new { error = "failed" } : result;
        };

        var reply = await AskOkAsync("remote:hostSetScope", new { connectionKey = "me@server:22", webHostId, deviceId, scope = "agents", enabled = true });

        Assert.Contains("agents", Assert.Single(reply.GetProperty("devices").EnumerateArray()).GetProperty("scopes").EnumerateArray().Select(x => x.GetString()));
    }

    [Fact]
    public async Task AListTheWebHostCouldNotMake_IsAnError_NotNoDevices()
    {
        var (webHostId, _) = await PairedDeviceAsync();
        _onWindowCall = (op, run) => Task.FromResult<object>(new { error = "failed" });

        var reply = await AskAsync("remote:hostDevices", new { connectionKey = "me@server:22", webHostId });

        Assert.True(reply.TryGetProperty("error", out _), reply.GetRawText());
    }

    /// <summary>A device paired with the server's web host, written as approval would.</summary>
    private async Task<(string WebHostId, string DeviceId)> PairedDeviceAsync()
    {
        var webHostId = (await AskOkAsync("remote:hostWebHosts", new { })).GetProperty("hosts")[0].GetProperty("webHosts")[0].GetProperty("id").GetString()!;
        using var device = new TestDevice();
        var code = (await AskOkAsync("remote:hostPairCode", new { connectionKey = "me@server:22", webHostId })).GetProperty("code").GetString();
        var (_, body) = await PostAsync("/api/pair", new { code, publicKeyJwk = device.Jwk, label = "Andy's phone" });
        var card = await _page.WaitForAsync("webdevice:changed", p => p.GetProperty("requests").GetArrayLength() > 0);
        await AskOkAsync("webdevice:answer", new { id = card.GetProperty("requests")[0].GetProperty("id").GetString(), connectionKey = "me@server:22", allow = true });
        await _host!.Auth.Pairing.WhenSettled().WaitAsync(TestTimeouts.Hang);
        var (_, state) = await PostAsync("/api/pair/status", new { pairingId = body.GetProperty("pairingId").GetString() });
        return (webHostId, state.GetProperty("deviceId").GetString()!);
    }

    /// <summary>
    /// The session server's clock: its ten seconds for a web host's answer pass only when a test says so, never
    /// because the machine stalled. <see cref="NextCallWait"/> completes when the server starts waiting.
    /// </summary>
    private sealed class CallClock : FakeTimeProvider
    {
        private TaskCompletionSource? _armed;

        public Task NextCallWait() => (_armed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)).Task;

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var timer = base.CreateTimer(callback, state, dueTime, period);
            if (dueTime == WebDeviceRpcHandler.DefaultCallTimeout) Interlocked.Exchange(ref _armed, null)?.TrySetResult();
            return timer;
        }
    }

    [Fact]
    public async Task AWebHostThatStopped_IsNoLongerListed_AndItsCodeIsNotOffered()
    {
        var webHostId = (await AskAsync("remote:hostWebHosts", new { })).GetProperty("hosts")[0].GetProperty("webHosts")[0].GetProperty("id").GetString();
        _webHostLink.Drop();
        Assert.Empty((await AskAsync("remote:hostWebHosts", new { })).GetProperty("hosts").EnumerateArray());
        var error = await AskAsync("remote:hostPairCode", new { connectionKey = "me@server:22", webHostId });
        Assert.Equal("That web host is not running any more.", error.GetProperty("error").GetString());
    }

    [Fact]
    public async Task AComputerTheWindowIsNotAttachedTo_IsRefused_BeforeAnythingIsAsked()
    {
        var error = await AskAsync("remote:hostPairCode", new { connectionKey = "me@elsewhere:22", webHostId = "wh-1" });
        Assert.Equal("That computer is not connected.", error.GetProperty("error").GetString());
        var answer = await AskAsync("webdevice:answer", new { id = "wd-1", connectionKey = "me@elsewhere:22", allow = true });
        Assert.Equal("That computer is not connected any more.", answer.GetProperty("error").GetString());
    }

    /// <summary>What the backend sent the page, by correlation id and by type.</summary>
    private sealed class RecordingTransport : IMessageTransport
    {
        private readonly ConcurrentQueue<JsonElement> _messages = new();
        public event Action<string>? MessageReceived { add { } remove { } }
        public void Send(string message) => _messages.Enqueue(JsonDocument.Parse(message).RootElement.Clone());
        public Task StartAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task StopAsync() => Task.CompletedTask;

        public JsonElement Reply(string correlationId) => _messages.Select(m => m.GetProperty("payload"))
            .Last(p => p.TryGetProperty("correlationId", out var c) && c.GetString() == correlationId);

        public async Task<JsonElement> WaitForAsync(string type, Func<JsonElement, bool> match)
        {
            var deadline = DateTime.UtcNow + TestTimeouts.Hang;
            while (DateTime.UtcNow < deadline)
            {
                foreach (var m in _messages)
                    if (m.GetProperty("type").GetString() == type && match(m.GetProperty("payload"))) return m.GetProperty("payload");
                await Task.Delay(10);
            }
            throw new TimeoutException($"no {type}");
        }
    }
}
