using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using BeagleTerm.Secrets;
using BeagleTerm.SessionServer;
using BeagleTerm.SessionServer.LiveUpgrade;
using BeagleTerm.SessionServer.Secrets;
using BeagleTerm.Terminal;
using BeagleTerm.Tests.Helpers;
using Xunit;

namespace BeagleTerm.Tests.Secrets;

/// <summary>
/// <c>secret.setDelivery</c> (<c>bctl secret delivery</c>): with a vault it is done at once, all names or none;
/// without one it is a request that a local window takes and answers. No value takes part.
/// </summary>
public sealed class SecretDeliveryRpcTests : IAsyncDisposable
{
    private const string Canary = "canary-delivery-5566778899";
    private static readonly TimeSpan Bound = TestTimeouts.Hang;

    private readonly TestTempDir _dir = TestTempDir.Create("secret-delivery");
    private readonly Peer _caller = new();
    private readonly Peer _window = new();
    /// <summary>A window of another computer, with that computer's vault.</summary>
    private readonly Peer _elsewhere = new();
    private long _id;

    private sealed class Peer : IAsyncDisposable
    {
        private readonly MemoryStream _output;
        public readonly ServerClient Client;
        public Peer(MemoryStream? output = null)
        {
            _output = output ?? new MemoryStream();
            Client = new ServerClient(new StreamReader(new MemoryStream()), new StreamWriter(_output, new UTF8Encoding(false)) { AutoFlush = true });
        }

        public string Text() => Encoding.UTF8.GetString(_output.ToArray());

        public List<JsonElement> Lines()
        {
            var lines = new List<JsonElement>();
            foreach (var l in Text().Split('\n', StringSplitOptions.RemoveEmptyEntries))
            {
                try { lines.Add(JsonDocument.Parse(l).RootElement.Clone()); }
                catch (JsonException) { /* read while it is written */ }
            }
            return lines;
        }

        public ValueTask DisposeAsync() => Client.DisposeAsync();
    }

    public async ValueTask DisposeAsync()
    {
        await _caller.DisposeAsync();
        await _window.DisposeAsync();
        await _elsewhere.DisposeAsync();
        _dir.Dispose();
    }

    private Task Send(SecretRpcHandler handler, Peer peer, string method, object args) =>
        handler.HandleAsync(method, peer.Client, new JsonRpcRequest(++_id, method, JsonSerializer.SerializeToElement(args)),
            CancellationToken.None);

    private static JsonElement Last(Peer peer) => peer.Lines().Last(l => l.TryGetProperty("id", out _));
    private static string? Reason(Peer peer) => Last(peer).GetProperty("error").GetProperty("data").GetProperty("reason").GetString();

    private static IEnumerable<string?> Strings(JsonElement e, string name) =>
        e.GetProperty(name).EnumerateArray().Select(x => x.GetString());

    private ConcurrentDictionary<string, ServerClient> Clients(params Peer[] windows)
    {
        var clients = new ConcurrentDictionary<string, ServerClient> { [_caller.Client.Id] = _caller.Client };
        foreach (var w in windows)
        {
            w.Client.TryDeclareWindow();
            clients[w.Client.Id] = w.Client;
        }
        return clients;
    }

    private SecretRpcHandler WithoutAVault(TimeProvider? time = null) =>
        new(null, new SecretLeaseCache(), clients: Clients(_window), time: time);

    private async Task<(SecretRpcHandler Handler, Task Change, string? StoreId)> AskedOfTwoComputersAsync()
    {
        var handler = new SecretRpcHandler(null, new SecretLeaseCache(), clients: Clients(_window, _elsewhere));
        var change = Send(handler, _caller, "secret.setDelivery", new { names = new[] { "A_KEY" }, delivery = "on-request" });
        return (handler, change, (await AskedAsync()).GetProperty("storeId").GetString());
    }

    private async Task<JsonElement> AskedAsync()
    {
        var deadline = DateTime.UtcNow + Bound;
        while (DateTime.UtcNow < deadline)
        {
            var found = _window.Lines().FirstOrDefault(l => l.TryGetProperty("method", out var m) && m.GetString() == "secret.deliveryRequested");
            if (found.ValueKind == JsonValueKind.Object) return found.GetProperty("params");
            await Task.Delay(10);
        }
        throw new TimeoutException("secret.deliveryRequested");
    }

    private SecretVault Vault()
    {
        var vault = SecretVault.Open(_dir.Path, new OwnerOnlyFileKeyProtector());
        vault.Put("A_KEY", Canary);
        vault.Put("B_KEY", Canary + "b");
        return vault;
    }

    [Fact]
    public async Task WithAVault_ChangesTheDeliveryOnly_AndNewTerminalsFollow()
    {
        var vault = Vault();
        var cache = new SecretLeaseCache();
        var handler = new SecretRpcHandler(vault, cache);

        await Send(handler, _caller, "secret.setDelivery", new { names = new[] { "A_KEY" }, delivery = "on-request" }).WaitAsync(Bound);
        Assert.Equal(["A_KEY"], Strings(Last(_caller).GetProperty("result"), "changed"));
        Assert.False(cache.AutoEnvironment().ContainsKey("A_KEY"));
        Assert.Equal(Canary + "b", cache.AutoEnvironment()["B_KEY"]);

        await Send(handler, _caller, "secret.setDelivery", new { names = new[] { "A_KEY", "B_KEY" }, delivery = "on-request" }).WaitAsync(Bound);
        Assert.Equal(["B_KEY"], Strings(Last(_caller).GetProperty("result"), "changed"));
        Assert.Equal(["A_KEY"], Strings(Last(_caller).GetProperty("result"), "unchanged"));

        var kept = SecretVault.Open(_dir.Path, new OwnerOnlyFileKeyProtector()).List().Single(m => m.Name == "A_KEY");
        Assert.Equal("on-request", kept.Delivery);
        Assert.Null(kept.RotatedAt);

        // Back to auto: the value is the one that was there.
        await Send(handler, _caller, "secret.setDelivery", new { names = new[] { "A_KEY" }, delivery = "auto" }).WaitAsync(Bound);
        Assert.Equal(Canary, cache.AutoEnvironment()["A_KEY"]);
        Assert.DoesNotContain(Canary, _caller.Text());
    }

    [Fact]
    public async Task WithAVault_AMissingName_ChangesNone()
    {
        var vault = Vault();
        await Send(new SecretRpcHandler(vault, new SecretLeaseCache()), _caller, "secret.setDelivery",
            new { names = new[] { "A_KEY", "GONE" }, delivery = "on-request" }).WaitAsync(Bound);
        Assert.Equal("not-found", Reason(_caller));
        Assert.Equal(["GONE"], Strings(Last(_caller).GetProperty("error").GetProperty("data"), "names"));
        Assert.All(vault.List(), m => Assert.Equal("auto", m.Delivery));
    }

    /// <summary>A host is told only about secrets it may use.</summary>
    [Fact]
    public async Task ForAHost_OnlySecretsItMayUseTakePart()
    {
        const string host = "beagle@buildhost3:22";
        var vault = Vault();
        vault.Put("HERE_KEY", Canary, scopes: ["host:" + host]);
        var handler = new SecretRpcHandler(vault, new SecretLeaseCache());

        await Send(handler, _caller, "secret.list", new { forHost = host }).WaitAsync(Bound);
        var list = Last(_caller).GetProperty("result");
        Assert.Equal(["HERE_KEY"], list.GetProperty("secrets").EnumerateArray().Select(s => s.GetProperty("name").GetString()));
        Assert.Equal(host, list.GetProperty("forHost").GetString());

        await Send(handler, _caller, "secret.setDelivery",
            new { names = new[] { "HERE_KEY", "A_KEY", "GONE" }, delivery = "on-request", forHost = host }).WaitAsync(Bound);
        Assert.Equal("not-found", Reason(_caller));
        Assert.Equal(["A_KEY", "GONE"], Strings(Last(_caller).GetProperty("error").GetProperty("data"), "names"));
        Assert.All(vault.List(), m => Assert.Equal("auto", m.Delivery));

        await Send(handler, _caller, "secret.setDelivery", new { names = new[] { "HERE_KEY" }, delivery = "on-request", forHost = host }).WaitAsync(Bound);
        Assert.Equal(["HERE_KEY"], Strings(Last(_caller).GetProperty("result"), "changed"));
    }

    /// <summary>The windows lend to the hosts, so they hear of a change nobody made in them.</summary>
    [Fact]
    public async Task AVaultChange_IsToldToTheWindows_WithoutAName()
    {
        var handler = new SecretRpcHandler(Vault(), new SecretLeaseCache(), clients: Clients(_window));
        await Send(handler, _caller, "secret.setDelivery", new { names = new[] { "A_KEY" }, delivery = "auto" }).WaitAsync(Bound);
        Assert.DoesNotContain("secret.vaultChanged", _window.Text());

        await Send(handler, _caller, "secret.setDelivery", new { names = new[] { "A_KEY" }, delivery = "on-request" }).WaitAsync(Bound);
        Assert.Contains("secret.vaultChanged", _window.Text());
        Assert.DoesNotContain("A_KEY", _window.Text());
        Assert.DoesNotContain("secret.vaultChanged", _caller.Text());
    }

    /// <summary>With a vault a hand-over passes the change on; without one the user answers on this connection.</summary>
    [Fact]
    public void AHandOver_AsksAgainOnlyWhereTheUserIsAsked()
    {
        var withVault = new SecretRpcHandler(Vault(), new SecretLeaseCache());
        var without = new SecretRpcHandler(null, new SecretLeaseCache());
        foreach (var method in new[] { "secret.setDelivery", "secret.store", "secret.restore" })
        {
            var request = new JsonRpcRequest(1, method, null);
            Assert.Equal(HandoverRule.AskAgain, without.HandoverRuleOf(request));
            Assert.Equal(HandoverRule.PassOn, withVault.HandoverRuleOf(request) ?? HandoverPolicy.RuleFor(request, RpcWork.Plumbing));
        }
    }

    [Fact]
    public async Task WithoutAVault_OneComputerWithoutTheSecret_DoesNotAnswerForTheOther()
    {
        var (handler, change, storeId) = await AskedOfTwoComputersAsync();
        await Send(handler, _elsewhere, "secret.answerStore", new { storeId, reason = "not-found", names = new[] { "A_KEY" } });
        Assert.False(change.IsCompleted);

        await Send(handler, _window, "secret.takeStore", new { storeId });
        await Send(handler, _window, "secret.answerStore", new { storeId, changed = new[] { "A_KEY" }, unchanged = Array.Empty<string>() });
        await change.WaitAsync(Bound);
        Assert.Equal(["A_KEY"], Strings(Last(_caller).GetProperty("result"), "changed"));
    }

    /// <summary>Every window passed or left: the most telling answer is the caller's.</summary>
    [Theory]
    [InlineData("not-found")]
    [InlineData("unchanged")]
    [InlineData("failed")]
    [InlineData("left")]
    public async Task WithoutAVault_WhenNoComputerHasAnythingToAsk_ItEnds(string other)
    {
        var (handler, change, storeId) = await AskedOfTwoComputersAsync();
        await Send(handler, _elsewhere, "secret.answerStore", new { storeId, reason = "not-found", names = new[] { "A_KEY" } });
        Assert.False(change.IsCompleted);
        if (other == "left") handler.CleanupClient(_window.Client.Id);
        else await Send(handler, _window, "secret.answerStore", new { storeId, reason = other, unchanged = new[] { "A_KEY" } });
        await change.WaitAsync(Bound);

        if (other == "unchanged")
        {
            Assert.Equal(["A_KEY"], Strings(Last(_caller).GetProperty("result"), "unchanged"));
            Assert.Empty(Strings(Last(_caller).GetProperty("result"), "changed"));
        }
        else Assert.Equal(other == "failed" ? "failed" : "not-found", Reason(_caller));
        Assert.Equal(0, handler.PendingStoreCount);
    }

    /// <summary>A refusal and the closing are one step: once the caller hears "nothing was changed", no window can take the request.</summary>
    [Fact]
    public async Task WithoutAVault_ARefusal_ClosesTheRequestToTheOtherWindow()
    {
        var (handler, change, storeId) = await AskedOfTwoComputersAsync();
        // Sent before the caller is told: the request may still be listed then.
        var refused = Send(handler, _elsewhere, "secret.answerStore", new { storeId, reason = "declined" });
        await Send(handler, _window, "secret.takeStore", new { storeId });
        Assert.Equal("not-found", Reason(_window));
        await Task.WhenAll(refused, change).WaitAsync(Bound);
        Assert.Equal("declined", Reason(_caller));
    }

    [Theory]
    [InlineData("sometimes", "A_KEY")]
    [InlineData("auto", "bad name")]
    public async Task ABadRequest_IsRefused_BeforeAWindowIsAsked(string delivery, string name)
    {
        var handler = WithoutAVault();
        await Send(handler, _caller, "secret.setDelivery", new { names = new[] { name }, delivery }).WaitAsync(Bound);
        Assert.Equal("bad-request", Reason(_caller));
        Assert.DoesNotContain("secret.deliveryRequested", _window.Text());
    }

    [Fact]
    public async Task WithoutAVault_TheWindowThatTookIt_SaysWhatChanged()
    {
        var handler = WithoutAVault();
        var change = Send(handler, _caller, "secret.setDelivery", new { names = new[] { "A_KEY", "B_KEY" }, delivery = "on-request" });
        var asked = await AskedAsync();
        Assert.Equal(["A_KEY", "B_KEY"], Strings(asked, "names"));
        Assert.Equal("on-request", asked.GetProperty("delivery").GetString());
        var storeId = asked.GetProperty("storeId").GetString();

        // Not without taking it, and not in a store's words.
        await Send(handler, _window, "secret.answerStore", new { storeId, changed = new[] { "A_KEY" } });
        Assert.Equal("bad-request", Reason(_window));
        Assert.False(change.IsCompleted);

        await Send(handler, _window, "secret.takeStore", new { storeId });
        await Send(handler, _window, "secret.answerStore", new { storeId, changed = new[] { "A_KEY" }, unchanged = new[] { "B_KEY" } });
        await change.WaitAsync(Bound);
        var result = Last(_caller).GetProperty("result");
        Assert.Equal(["A_KEY"], Strings(result, "changed"));
        Assert.Equal(["B_KEY"], Strings(result, "unchanged"));
        Assert.Equal(0, handler.PendingStoreCount);
    }

    [Fact]
    public async Task WithoutAVault_ADecline_IsTheCallersError()
    {
        var handler = WithoutAVault();
        var change = Send(handler, _caller, "secret.setDelivery", new { names = new[] { "A_KEY" }, delivery = "on-request" });
        var storeId = (await AskedAsync()).GetProperty("storeId").GetString();
        await Send(handler, _window, "secret.answerStore", new { storeId, reason = "declined" });
        await change.WaitAsync(Bound);
        Assert.Equal("declined", Reason(_caller));
        Assert.Contains("nothing was changed", Last(_caller).GetProperty("error").GetProperty("message").GetString());
    }

    /// <summary>What a window that hangs does to a write.</summary>
    private sealed class StuckOutput(Task until) : MemoryStream
    {
        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken ct = default) => await until.WaitAsync(ct);
    }

    [Fact]
    public async Task WindowsThatHang_DoNotHoldUpTheQuestionInAnother()
    {
        var until = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        // Several, as the order in which windows are told is not fixed.
        var stuck = Enumerable.Range(0, 6).Select(_ => new Peer(new StuckOutput(until.Task))).ToArray();
        try
        {
            var handler = new SecretRpcHandler(null, new SecretLeaseCache(), clients: Clients([.. stuck, _window]));
            var change = Send(handler, _caller, "secret.setDelivery", new { names = new[] { "A_KEY" }, delivery = "on-request" });
            var storeId = (await AskedAsync()).GetProperty("storeId").GetString();
            Assert.False(until.Task.IsCompleted);
            until.SetResult();
            await Send(handler, _window, "secret.answerStore", new { storeId, reason = "declined" });
            await change.WaitAsync(Bound);
            Assert.Equal("declined", Reason(_caller));
        }
        finally
        {
            until.TrySetResult();
            foreach (var peer in stuck) await peer.DisposeAsync();
        }
    }

    /// <summary>"Nothing was changed" is said only while no window can have changed it (model secret-delivery-request).</summary>
    [Theory]
    [InlineData(false, "unanswered")]
    [InlineData(true, "unconfirmed")]
    public async Task WithoutAVault_NoAnswerInTime_SaysNothingChanged_OnlyIfNobodyTookIt(bool taken, string reason)
    {
        var time = new ArmedTime();
        var handler = WithoutAVault(time);
        var change = Send(handler, _caller, "secret.setDelivery", new { names = new[] { "A_KEY" }, delivery = "on-request" });
        var storeId = (await AskedAsync()).GetProperty("storeId").GetString();
        if (taken) await Send(handler, _window, "secret.takeStore", new { storeId });

        await time.UntilArmedAsync(1);
        time.Advance(SecretRpcHandler.StoreAnswerTimeout);
        if (taken)
        {
            await time.UntilArmedAsync(2);
            Assert.False(change.IsCompleted);
            time.Advance(SecretRpcHandler.TakenAnswerTimeout);
        }
        await change.WaitAsync(Bound);
        Assert.Equal(reason, Reason(_caller));

        await Send(handler, _window, "secret.takeStore", new { storeId });
        Assert.Equal("not-found", Reason(_window));
    }
}
