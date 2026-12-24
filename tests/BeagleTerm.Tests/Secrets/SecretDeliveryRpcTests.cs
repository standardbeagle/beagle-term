using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using BeagleTerm.Secrets;
using BeagleTerm.SessionServer;
using BeagleTerm.SessionServer.Secrets;
using BeagleTerm.Terminal;
using BeagleTerm.Tests.Helpers;
using Microsoft.Extensions.Time.Testing;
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
    private long _id;

    private sealed class Peer : IAsyncDisposable
    {
        private readonly MemoryStream _output = new();
        public readonly ServerClient Client;
        public Peer() => Client = new ServerClient(new StreamReader(new MemoryStream()),
            new StreamWriter(_output, new UTF8Encoding(false)) { AutoFlush = true });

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
        _dir.Dispose();
    }

    private Task Send(SecretRpcHandler handler, Peer peer, string method, object args) =>
        handler.HandleAsync(method, peer.Client, new JsonRpcRequest(++_id, method, JsonSerializer.SerializeToElement(args)),
            CancellationToken.None);

    private static JsonElement Last(Peer peer) => peer.Lines().Last(l => l.TryGetProperty("id", out _));
    private static string? Reason(Peer peer) => Last(peer).GetProperty("error").GetProperty("data").GetProperty("reason").GetString();

    private static IEnumerable<string?> Strings(JsonElement e, string name) =>
        e.GetProperty(name).EnumerateArray().Select(x => x.GetString());

    private SecretRpcHandler WithoutAVault(TimeProvider? time = null)
    {
        _window.Client.TryDeclareWindow();
        return new SecretRpcHandler(null, new SecretLeaseCache(), clients: new ConcurrentDictionary<string, ServerClient>
        {
            [_caller.Client.Id] = _caller.Client,
            [_window.Client.Id] = _window.Client,
        }, time: time);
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

    /// <summary>"Nothing was changed" is said only while no window can have changed it (model secret-delivery-request).</summary>
    [Theory]
    [InlineData(false, "unanswered")]
    [InlineData(true, "window-gone")]
    public async Task WithoutAVault_NoAnswerInTime_SaysNothingChanged_OnlyIfNobodyTookIt(bool taken, string reason)
    {
        var time = new FakeTimeProvider();
        var handler = WithoutAVault(time);
        var change = Send(handler, _caller, "secret.setDelivery", new { names = new[] { "A_KEY" }, delivery = "on-request" });
        var storeId = (await AskedAsync()).GetProperty("storeId").GetString();
        if (taken) await Send(handler, _window, "secret.takeStore", new { storeId });

        // The wait starts after the question went out, so one advance can come too early for it.
        var deadline = DateTime.UtcNow + Bound;
        while (!change.IsCompleted && DateTime.UtcNow < deadline)
        {
            time.Advance(SecretRpcHandler.StoreAnswerTimeout);
            await Task.Delay(10);
        }
        await change.WaitAsync(Bound);
        Assert.Equal(reason, Reason(_caller));

        await Send(handler, _window, "secret.takeStore", new { storeId });
        Assert.Equal("not-found", Reason(_window));
    }
}
