using System.Buffers.Text;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using BeagleTerm.App;
using BeagleTerm.App.Handlers;
using BeagleTerm.Pty.Transport;
using BeagleTerm.Secrets;
using BeagleTerm.SessionServer;
using BeagleTerm.SessionServer.Fleet;
using BeagleTerm.Terminal;
using BeagleTerm.Tests.Helpers;
using Xunit;
using static BeagleTerm.Tests.Fleet.FleetQueueControlTests;

namespace BeagleTerm.Tests.Fleet;

/// <summary>
/// The proof that a start-now came from the user's window: the key and the grant's format, when the daemon asks for one, that it
/// reaches tman on stdin only, and what a refusal says.
/// </summary>
public sealed class WindowGrantTests : IDisposable
{
    private const string Grant = "cGF5bG9hZA.c2lnbmF0dXJl";
    private readonly TestTempDir _dir = TestTempDir.Create("window-grant");

    public void Dispose() => _dir.Dispose();

    private sealed class FixedKey(byte fill = 7) : ISecretKeyProtector
    {
        public string Kind => "test";
        public bool IsOsProtected => false;
        public byte[] LoadOrCreateKey(string directory) => Enumerable.Repeat(fill, 32).ToArray();
    }

    private string KeyDir => Path.Combine(_dir.Path, "window-key");

    [Fact]
    public void AGrant_VerifiesTheWayTmanDoes_AndNamesOneRunOnOneMachine()
    {
        using var key = new WindowGrantKey(KeyDir, new FixedKey());
        var before = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var grant = key.Sign("start-now", "run-1", "build-box");

        Assert.True(FleetQueueControl.ValidGrant(grant));
        var parts = grant.Split('.');
        var payload = Base64Url.DecodeFromChars(parts[0]);
        using var pub = ECDsa.Create();
        pub.ImportSubjectPublicKeyInfo(Convert.FromBase64String(File.ReadAllText(Path.Combine(KeyDir, WindowGrantKey.PublicFileName)).Trim()), out _);
        // Spelled out, not taken from the signer: this line is the contract with tman's WindowGrant.
        byte[] covered = [.. Encoding.ASCII.GetBytes("tman-window-grant-v1\n"), .. payload];
        Assert.True(pub.VerifyData(covered, Base64Url.DecodeFromChars(parts[1]), HashAlgorithmName.SHA256));
        Assert.False(pub.VerifyData(payload, Base64Url.DecodeFromChars(parts[1]), HashAlgorithmName.SHA256));

        using var doc = JsonDocument.Parse(payload);
        var p = doc.RootElement;
        Assert.Equal("start-now", p.GetProperty("verb").GetString());
        Assert.Equal("run-1", p.GetProperty("run").GetString());
        Assert.Equal("build-box", p.GetProperty("host").GetString());
        Assert.InRange(p.GetProperty("exp").GetInt64() - before, 1, 60);
        Assert.True(p.GetProperty("nonce").GetString()!.Length >= 16);
        Assert.NotEqual(grant, key.Sign("start-now", "run-1", "build-box"));
    }

    [Fact]
    public void TheKey_IsKept_AndOneThatCannotBeOpenedIsNeverReplaced()
    {
        string first;
        using (var key = new WindowGrantKey(KeyDir, new FixedKey())) first = key.PublicKey();
        using (var again = new WindowGrantKey(KeyDir, new FixedKey())) Assert.Equal(first, again.PublicKey());
        var file = Path.Combine(KeyDir, WindowGrantKey.KeyFileName);
        var sealedBytes = File.ReadAllBytes(file);

        using (var other = new WindowGrantKey(KeyDir, new FixedKey(9)))
            Assert.ThrowsAny<CryptographicException>(() => other.Sign("start-now", "run-1", "box"));

        Assert.Equal(sealedBytes, File.ReadAllBytes(file));
        Assert.Equal(first, File.ReadAllText(Path.Combine(KeyDir, WindowGrantKey.PublicFileName)).Trim());
    }

    [Fact]
    public async Task TwoWindowsStartingAtOnce_EndWithOneKey()
    {
        var keys = await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => Task.Run(() =>
        {
            using var key = new WindowGrantKey(KeyDir, new FixedKey());
            return key.PublicKey();
        }))).WaitAsync(TestTimeouts.Hang);
        Assert.Single(keys.Distinct());
    }

    [Fact]
    public void OnlyTheDesktopWindowSigns()
    {
        Assert.True(MessageRouterOptions.ForAppHost(isWindows: true).SignsWindowGrants);
        Assert.False(MessageRouterOptions.ForAppHost(isWindows: false).SignsWindowGrants);
        Assert.False(new MessageRouterOptions().SignsWindowGrants);
        Assert.False(MessageRouterOptions.DesktopWindow.SignsWindowGrants);
        Assert.False(BeagleTerm.Web.WebHost.RouterOptions.SignsWindowGrants);
    }

    /// <summary>The page's id arrives as a JsonElement; read as a string it was none, and the user's click was sent unsigned.</summary>
    [Fact]
    public async Task TheUsersClick_IsSigned_ForTheRunThePageNamed()
    {
        using var key = new WindowGrantKey(KeyDir, new FixedKey());
        var bridge = new GrantBridge();
        var (type, _) = await Click(key, bridge);

        Assert.Equal("fleet:startNow:result", type);
        Assert.Equal(2, bridge.Requests.Count);
        Assert.True(bridge.Requests[0].GetProperty("signsGrants").GetBoolean());
        Assert.False(bridge.Requests[0].TryGetProperty("grant", out _));
        var payload = bridge.Requests[1].GetProperty("grant").GetString()!.Split('.')[0];
        using var said = JsonDocument.Parse(Base64Url.DecodeFromChars(payload));
        Assert.Equal("run-the-page-named", said.RootElement.GetProperty("run").GetString());
        Assert.Equal("test-box", said.RootElement.GetProperty("host").GetString());
    }

    [Fact]
    public async Task ABackendThatDoesNotSign_NeverSaysItCan()
    {
        var bridge = new GrantBridge();
        await Click(null, bridge);
        var only = Assert.Single(bridge.Requests);
        Assert.False(only.TryGetProperty("signsGrants", out _));
        Assert.False(only.TryGetProperty("grant", out _));
    }

    [Fact]
    public async Task AWindowWhoseKeyCannotBeOpened_AsksUnsigned_AndSaysSo()
    {
        using (var other = new WindowGrantKey(KeyDir, new FixedKey(9))) other.PublicKey();
        using var key = new WindowGrantKey(KeyDir, new FixedKey());
        var bridge = new GrantBridge();
        var (type, payload) = await Click(key, bridge);

        Assert.Equal("fleet:startNow:error", type);
        Assert.False(bridge.Requests[1].TryGetProperty("grant", out _));
        Assert.Equal("It would delay another. " + FleetMessageHandler.CouldNotSign, payload.GetProperty("error").GetString());
    }

    private static async Task<(string Type, JsonElement Payload)> Click(WindowGrantKey? key, GrantBridge bridge)
    {
        var transport = new RecordingTransport();
        var routes = new Dictionary<string, Func<JsonElement, Task>>();
        new FleetMessageHandler(
            new MessageSender(transport, new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase }),
            _ => Task.FromResult<ISessionBridge>(bridge)) { Grants = key }.Register((t, h) => routes[t] = h);
        await routes["fleet:startNow"](JsonDocument.Parse("""{"allocationId":"run-the-page-named","correlationId":"c1"}""").RootElement)
            .WaitAsync(TestTimeouts.Hang);
        using var doc = JsonDocument.Parse(Assert.Single(transport.Sent));
        return (doc.RootElement.GetProperty("type").GetString()!, doc.RootElement.GetProperty("payload").Clone());
    }

    /// <summary>A daemon whose machine wants a grant, and names another run in its answer than the page did.</summary>
    private sealed class GrantBridge : ISessionBridge
    {
        public List<JsonElement> Requests { get; } = [];
        public bool TakesUnsigned { get; init; }
        public string Host => "stub";
        public event EventHandler<WorkspaceNotificationEventArgs>? NotificationReceived { add { } remove { } }
        public event EventHandler<TransportDisconnectedEventArgs>? Disconnected { add { } remove { } }

        public Task<JsonRpcResponse> SendRequestAsync(string method, object? @params = null, CancellationToken ct = default)
        {
            var sent = JsonSerializer.SerializeToElement(@params);
            Requests.Add(sent);
            var error = sent.TryGetProperty("grant", out _) ? null
                : sent.TryGetProperty("signsGrants", out _)
                    ? new JsonRpcError(-32602, "sign it", JsonSerializer.SerializeToElement(new { reason = "grant-needed", host = "test-box", run = "another-run" }))
                    : TakesUnsigned ? null
                    : new JsonRpcError(-32602, "It would delay another", JsonSerializer.SerializeToElement(new { reason = "would-delay" }));
            return Task.FromResult(error is null
                ? new JsonRpcResponse(1L, JsonSerializer.SerializeToElement(new { changed = Array.Empty<object>() }), null)
                : new JsonRpcResponse(1L, null, error));
        }

        public Task SendNotificationAsync(string method, object? @params = null, CancellationToken ct = default) => Task.CompletedTask;
        public void Dispose() { }
    }

    private sealed class RecordingTransport : IMessageTransport
    {
        public List<string> Sent { get; } = [];
        public event Action<string>? MessageReceived { add { } remove { } }
        public void Send(string message) => Sent.Add(message);
        public Task StartAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task StopAsync() => Task.CompletedTask;
    }

    [Fact]
    public async Task AMachineWithAWindowKey_GetsTheGrantOnStdin_AndNeverInAnArgument()
    {
        var m = await Machine();
        var window = NewWindow();

        var asked = await Call(m.Handler, window, "fleet.startNow", new { window = true, allocationId = "w-false", force = "user", signsGrants = true });
        Assert.Equal("grant-needed", Reason(asked));
        var data = asked.GetProperty("error").GetProperty("data");
        Assert.Equal("test-box", data.GetProperty("host").GetString());
        Assert.Equal("w-false", data.GetProperty("run").GetString());
        Assert.Empty(m.Started);

        var done = await Call(m.Handler, window, "fleet.startNow", new { window = true, allocationId = "w-false", force = "user", grant = Grant });
        Assert.True(done.TryGetProperty("result", out _), done.ToString());
        var (args, stdin) = Assert.Single(m.Started);
        Assert.Equal(Grant + "\n", stdin);
        Assert.Equal(new[] { "--grant", "-" }, args.TakeLast(2));
        Assert.DoesNotContain(args, a => a.Contains(Grant));
    }

    [Fact]
    public async Task AWindowThatCannotSign_AsksUnsigned_AndAMalformedGrantIsRefused()
    {
        var m = await Machine();
        var window = NewWindow();

        await Call(m.Handler, window, "fleet.startNow", new { window = true, allocationId = "w-false", force = "user" });
        var (args, stdin) = Assert.Single(m.Started);
        Assert.Null(stdin);
        Assert.DoesNotContain("--grant", args);

        var bad = await Call(m.Handler, window, "fleet.startNow", new { window = true, allocationId = "w-false", force = "user", grant = "a.b\nc" });
        Assert.Equal("bad-request", Reason(bad));
        Assert.Single(m.Started);
    }

    [Fact]
    public async Task AMachineWithoutAWindowKey_NeverAsksForAGrant()
    {
        var m = await Machine(takesGrants: false);
        var done = await Call(m.Handler, NewWindow(), "fleet.startNow", new { window = true, allocationId = "w-false", force = "user", signsGrants = true });
        Assert.True(done.TryGetProperty("result", out _), done.ToString());
        Assert.Null(Assert.Single(m.Started).Stdin);
    }

    [Fact]
    public async Task ARefusal_NamesTheRunItWouldDelay()
    {
        var m = await Machine(answer: new TmanResult(5, Refused, "", false, false));
        var reply = await Call(m.Handler, NewWindow(), "fleet.startNow", new { window = true, allocationId = "w-false", force = "user" });
        Assert.Equal("would-delay", Reason(reply));
        Assert.Equal("Not started now: it would delay nightly-suite, which has waited about 42 min and is expected to start in about 3 min. "
            + "This run keeps its place in line and should have room in about 2 h.", reply.GetProperty("error").GetProperty("message").GetString());
    }

    [Fact]
    public async Task ARefusalDespiteAGrant_SaysTheSignatureWasNotAccepted()
    {
        var m = await Machine(answer: new TmanResult(5, Refused, "", false, false));
        var reply = await Call(m.Handler, NewWindow(), "fleet.startNow", new { window = true, allocationId = "w-false", force = "user", grant = Grant });
        Assert.Equal("would-delay", Reason(reply));
        var text = reply.GetProperty("error").GetProperty("message").GetString()!;
        Assert.StartsWith("Not started now: it would delay nightly-suite", text);
        Assert.EndsWith("about 2 h. " + FleetRpcHandler.GrantNotAccepted, text);
    }

    /// <summary>tman took the request as anyone's; answering plain success hid why the run could go back in line.</summary>
    [Theory]
    [InlineData("false", true)]
    [InlineData("true", false)]
    [InlineData(null, false)]
    public async Task AGrantTmanDidNotAccept_IsSaid_AlsoWhenTheRequestWasTaken(string? granted, bool said)
    {
        var field = granted is null ? "" : $",\"startNowGranted\":{granted}";
        var m = await Machine(answer: new TmanResult(0, $"{{\"changed\":[{{\"id\":\"w-false\",\"queue\":\"default\"{field}}}]}}", "", false, false));
        var reply = await Call(m.Handler, NewWindow(), "fleet.startNow", new { window = true, allocationId = "w-false", force = "user", grant = Grant });
        var unproven = reply.GetProperty("result").TryGetProperty("unproven", out var u) ? u.GetString() : null;
        Assert.Equal(said ? FleetRpcHandler.GrantNotAccepted : null, unproven);
    }

    [Fact]
    public async Task AnUnsignedRequestThatWasTaken_SaysTheWindowCouldNotSign()
    {
        using (var other = new WindowGrantKey(KeyDir, new FixedKey(9))) other.PublicKey();
        using var key = new WindowGrantKey(KeyDir, new FixedKey());
        var (type, payload) = await Click(key, new GrantBridge { TakesUnsigned = true });
        Assert.Equal("fleet:startNow:result", type);
        Assert.Equal(FleetMessageHandler.CouldNotSign, payload.GetProperty("unproven").GetString());
        Assert.Equal(JsonValueKind.Array, payload.GetProperty("changed").ValueKind);
    }

    [Theory]
    [InlineData("")]
    [InlineData("{\"refused\":[]}")]
    [InlineData("{\"refused\":[{\"delays\":7}]}")]
    [InlineData("{\"refused\":[1]}")]
    [InlineData("{\"refused\":[{\"delays\":{\"name\":")]
    public void ARefusalThatDoesNotSay_HasNoText(string stdout) => Assert.Null(FleetQueueControl.DelayText(stdout));

    private const string Refused = """
        {"changed":[],"refused":[{"id":"w-false","name":"mine","why":"text","delays":{"id":"p1","name":"nightly-suite","waitedSeconds":2520,
        "startsAt":"2026-12-19T11:00:00Z","startsInSeconds":180.0,"wouldStartAt":"2026-12-19T11:30:00Z","wouldStartInSeconds":1980.0},
        "fitsAt":"2026-12-19T13:00:00Z","fitsInSeconds":7200}]}
        """;

    private sealed record Box(FleetRpcHandler Handler, List<(IReadOnlyList<string> Args, string? Stdin)> Started);

    private static async Task<Box> Machine(bool takesGrants = true, TmanResult? answer = null)
    {
        var started = new List<(IReadOnlyList<string>, string?)>();
        var alloc = new FleetAllocations(aggregates: true, inventoryPath: null, new FleetAllocationRpcTests.FakeLauncher(),
            transportOf: s => new FleetAllocationRpcTests.FakeTransport(s.Name), startPolling: false, localName: "testbox");
        var poller = alloc.Poller(alloc.LocalMachine)!;
        var queue = takesGrants ? Queue().Replace("\"host\":{", "\"host\":{\"name\":\"test-box\",\"takesWindowGrants\":true,") : Queue();
        Assert.Equal(takesGrants, TmanJson.ParseQueue(queue)!.TakesWindowGrants);
        TmanResult Started(IReadOnlyList<string> args, string? stdin)
        {
            lock (started) started.Add((args, stdin));
            return answer ?? new TmanResult(0, """{"changed":[{"id":"w-false","queue":"default","priority":0}]}""", "", false, false);
        }
        poller.Run = (_, args, _, _) => Task.FromResult(args[0] switch
        {
            "queue" => new TmanResult(0, queue, "", false, false),
            "ls" => new TmanResult(0, "{\"runs\":[],\"holds\":[]}", "", false, false),
            "start-now" => Started(args, null),
            _ => new TmanResult(0, "", "", false, false),
        });
        poller.RunWithInput = (_, args, stdin, _, _) => Task.FromResult(Started(args, stdin));
        await poller.PollOnceAsync(CancellationToken.None);
        return new Box(new FleetRpcHandler(new FleetLeaseTable(), null, new DesktopChangeFeed(), _ => true, pid => pid, allocations: alloc), started);
    }
}
