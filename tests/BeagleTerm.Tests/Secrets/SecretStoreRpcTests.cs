using BeagleTerm.Secrets;
using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using BeagleTerm.SessionServer;
using BeagleTerm.SessionServer.Secrets;
using BeagleTerm.Terminal;
using Xunit;
using BeagleTerm.Tests.Helpers;

namespace BeagleTerm.Tests.Secrets;

/// <summary>
/// <c>secret.store</c> (<c>bctl secret set</c> / <c>import</c>). With a vault it stores; without
/// one it is only a request: the window is told the names, never the values, and nothing is stored
/// until a window takes the values and says it stored them.
/// </summary>
public sealed class SecretStoreRpcTests : IAsyncDisposable
{
    private const string Canary = "canary-store-0011223344";
    private static readonly TimeSpan Bound = TestTimeouts.Hang;

    private readonly TestTempDir _dirTemp = TestTempDir.Create("secret-store-tes");
    private string _dir => _dirTemp.Path;
    private readonly Peer _caller = new();
    private readonly Peer _window = new();
    private readonly Peer _otherWindow = new();
    private long _id;

    private sealed class Peer : IAsyncDisposable
    {
        public readonly MemoryStream Output = new();
        public readonly ServerClient Client;
        public Peer() => Client = new ServerClient(new StreamReader(new MemoryStream()),
            new StreamWriter(Output, new UTF8Encoding(false)) { AutoFlush = true });

        public List<JsonElement> Lines()
        {
            // Read while the handler may still be writing: a torn last line is skipped, not a failure.
            var lines = new List<JsonElement>();
            foreach (var l in Encoding.UTF8.GetString(Output.ToArray()).Split('\n', StringSplitOptions.RemoveEmptyEntries))
            {
                try { lines.Add(JsonDocument.Parse(l).RootElement.Clone()); }
                catch (JsonException) { }
            }
            return lines;
        }

        public string Text() => Encoding.UTF8.GetString(Output.ToArray());
        public ValueTask DisposeAsync() => Client.DisposeAsync();
    }

    public async ValueTask DisposeAsync()
    {
        await _caller.DisposeAsync();
        await _window.DisposeAsync();
        await _otherWindow.DisposeAsync();
        _dirTemp.Dispose();
    }

    private Task Send(SecretRpcHandler handler, Peer peer, string method, object args) =>
        handler.HandleAsync(method, peer.Client, new JsonRpcRequest(++_id, method, JsonSerializer.SerializeToElement(args)),
            CancellationToken.None);

    private static JsonElement Last(Peer peer) => peer.Lines().Last(l => l.TryGetProperty("id", out _));

    private static async Task<JsonElement> NotificationAsync(Peer peer, string method)
    {
        var deadline = DateTime.UtcNow + Bound;
        while (DateTime.UtcNow < deadline)
        {
            var found = peer.Lines().FirstOrDefault(l => l.TryGetProperty("method", out var m) && m.GetString() == method);
            if (found.ValueKind == JsonValueKind.Object) return found.GetProperty("params");
            await Task.Delay(10);
        }
        throw new TimeoutException(method);
    }

    private static object Item(string name, string value) => new { name, value };

    private ConcurrentDictionary<string, ServerClient> Clients()
    {
        _window.Client.TryDeclareWindow();
        _otherWindow.Client.TryDeclareWindow();
        return ClientsAsIs();
    }

    private ConcurrentDictionary<string, ServerClient> ClientsAsIs() => new(new Dictionary<string, ServerClient>
    {
        [_caller.Client.Id] = _caller.Client,
        [_window.Client.Id] = _window.Client,
        [_otherWindow.Client.Id] = _otherWindow.Client,
    });

    [Fact]
    public async Task WithAVault_StoresAtOnce_AndRefusesToOverwriteUnlessAsked()
    {
        var vault = SecretVault.Open(_dir, new OwnerOnlyFileKeyProtector());
        var cache = new SecretLeaseCache();
        var handler = new SecretRpcHandler(vault, cache);

        await Send(handler, _caller, "secret.store", new { secrets = new[] { Item("B2_KEY", Canary) } }).WaitAsync(Bound);
        var stored = Last(_caller);
        Assert.Equal("B2_KEY", stored.GetProperty("result").GetProperty("stored")[0].GetString());
        Assert.Equal(Canary, cache.AutoEnvironment()["B2_KEY"]);

        await Send(handler, _caller, "secret.store", new { secrets = new[] { Item("B2_KEY", Canary + "x") } }).WaitAsync(Bound);
        Assert.Equal("exists", Last(_caller).GetProperty("error").GetProperty("data").GetProperty("reason").GetString());
        Assert.Equal(Canary, cache.AutoEnvironment()["B2_KEY"]);

        await Send(handler, _caller, "secret.store", new { secrets = new[] { Item("B2_KEY", Canary + "x") }, replace = true }).WaitAsync(Bound);
        Assert.Equal("B2_KEY", Last(_caller).GetProperty("result").GetProperty("replaced")[0].GetString());
        Assert.Equal(Canary + "x", cache.AutoEnvironment()["B2_KEY"]);
        Assert.DoesNotContain(Canary, _caller.Text());
    }

    /// <summary>A window names what its user saw replaced; one that came into the vault since refuses the whole store.</summary>
    [Fact]
    public async Task WithAVault_OnlyTheNamedSecretsAreReplaced_OrNothingIsStored()
    {
        var vault = SecretVault.Open(_dir, new OwnerOnlyFileKeyProtector());
        vault.Put("SEEN", Canary);
        vault.Put("UNSEEN", Canary);
        var cache = new SecretLeaseCache();
        var handler = new SecretRpcHandler(vault, cache);

        await Send(handler, _caller, "secret.store", new { secrets = new[] { Item("SEEN", Canary + "x"), Item("UNSEEN", Canary + "x"), Item("NEW", Canary) },
            replace = true, mayReplace = new[] { "SEEN" } }).WaitAsync(Bound);
        var refused = Last(_caller).GetProperty("error").GetProperty("data");
        Assert.Equal("exists", refused.GetProperty("reason").GetString());
        Assert.Equal(["UNSEEN"], refused.GetProperty("names").EnumerateArray().Select(n => n.GetString()));
        Assert.Equal(["SEEN", "UNSEEN"], vault.List().Select(m => m.Name));
        Assert.All(vault.List(), m => Assert.Null(m.RotatedAt));

        await Send(handler, _caller, "secret.store", new { secrets = new[] { Item("SEEN", Canary + "x"), Item("NEW", Canary) },
            replace = true, mayReplace = new[] { "SEEN" } }).WaitAsync(Bound);
        Assert.Equal(["NEW", "SEEN", "UNSEEN"], vault.List().Select(m => m.Name));
        Assert.Equal(Canary + "x", cache.AutoEnvironment()["SEEN"]);
    }

    [Fact]
    public async Task BadInput_IsRefused_BeforeAnythingIsStored()
    {
        var vault = SecretVault.Open(_dir, new OwnerOnlyFileKeyProtector());
        var handler = new SecretRpcHandler(vault, new SecretLeaseCache());
        await Send(handler, _caller, "secret.store", new { secrets = new[] { Item("GOOD", Canary), Item("bad name", Canary) } }).WaitAsync(Bound);
        Assert.Equal("bad-request", Last(_caller).GetProperty("error").GetProperty("data").GetProperty("reason").GetString());
        Assert.Empty(vault.List());
        Assert.DoesNotContain(Canary, _caller.Text());
    }

    [Fact]
    public async Task WithoutAVault_AsksTheWindows_WithNamesOnly_AndStoresWhatTheTakerReports()
    {
        var handler = new SecretRpcHandler(null, new SecretLeaseCache(), clients: Clients());
        var store = Send(handler, _caller, "secret.store", new { secrets = new[] { Item("B2_KEY", Canary) } });

        var asked = await NotificationAsync(_window, "secret.storeRequested");
        await NotificationAsync(_otherWindow, "secret.storeRequested");
        Assert.DoesNotContain(Canary, _window.Text());
        Assert.False(store.IsCompleted);
        var id = asked.GetProperty("storeId").GetString()!;

        // The caller itself cannot take its own request; the first window to take it wins.
        await Send(handler, _caller, "secret.takeStore", new { storeId = id });
        Assert.Equal("not-found", Last(_caller).GetProperty("error").GetProperty("data").GetProperty("reason").GetString());
        await Send(handler, _window, "secret.takeStore", new { storeId = id });
        Assert.Equal(Canary, Last(_window).GetProperty("result").GetProperty("secrets")[0].GetProperty("value").GetString());
        await Send(handler, _otherWindow, "secret.takeStore", new { storeId = id });
        Assert.DoesNotContain(Canary, _otherWindow.Text());
        // Once taken, only the taker answers.
        await Send(handler, _otherWindow, "secret.answerStore", new { storeId = id, reason = "declined" });
        Assert.False(store.IsCompleted);

        await Send(handler, _window, "secret.answerStore", new { storeId = id, stored = new[] { "B2_KEY" } });
        await store.WaitAsync(Bound);
        Assert.Equal("window", Last(_caller).GetProperty("result").GetProperty("via").GetString());
        Assert.DoesNotContain(Canary, _caller.Text());
        await NotificationAsync(_otherWindow, "secret.storeClosed");
        Assert.Equal(0, handler.PendingStoreCount);
    }

    [Fact]
    public async Task WithoutAVault_ADecline_IsTheCallersError_AndNoValueLeaves()
    {
        var handler = new SecretRpcHandler(null, new SecretLeaseCache(), clients: Clients());
        var store = Send(handler, _caller, "secret.store", new { secrets = new[] { Item("B2_KEY", Canary) } });
        var id = (await NotificationAsync(_window, "secret.storeRequested")).GetProperty("storeId").GetString()!;

        // "stored" without taking it first is refused: a window cannot claim a store it never received.
        await Send(handler, _window, "secret.answerStore", new { storeId = id, stored = new[] { "B2_KEY" } });
        Assert.Equal("bad-request", Last(_window).GetProperty("error").GetProperty("data").GetProperty("reason").GetString());

        await Send(handler, _otherWindow, "secret.answerStore", new { storeId = id, reason = "declined" });
        await store.WaitAsync(Bound);
        Assert.Equal("declined", Last(_caller).GetProperty("error").GetProperty("data").GetProperty("reason").GetString());
        Assert.DoesNotContain(Canary, _window.Text() + _otherWindow.Text() + _caller.Text());
    }

    /// <summary>
    /// Only a window is asked, and only a window may take or answer. Another client of the daemon
    /// (an events watcher, another agent) made the request look delivered with nobody to answer it,
    /// and could take the values itself.
    /// </summary>
    [Fact]
    public async Task WithoutAVault_ANonWindowClient_IsNeverAsked_AndCannotTakeOrAnswer()
    {
        _window.Client.TryDeclareWindow();
        var handler = new SecretRpcHandler(null, new SecretLeaseCache(), clients: ClientsAsIs());
        var store = Send(handler, _caller, "secret.store", new { secrets = new[] { Item("B2_KEY", Canary) } });
        var id = (await NotificationAsync(_window, "secret.storeRequested")).GetProperty("storeId").GetString()!;
        Assert.DoesNotContain("secret.storeRequested", _otherWindow.Text());

        await Send(handler, _otherWindow, "secret.takeStore", new { storeId = id });
        Assert.Equal("not-found", Last(_otherWindow).GetProperty("error").GetProperty("data").GetProperty("reason").GetString());
        await Send(handler, _otherWindow, "secret.answerStore", new { storeId = id, reason = "declined" });
        Assert.Equal("not-found", Last(_otherWindow).GetProperty("error").GetProperty("data").GetProperty("reason").GetString());
        Assert.DoesNotContain(Canary, _otherWindow.Text());

        await Send(handler, _window, "secret.answerStore", new { storeId = id, reason = "declined" });
        await store.WaitAsync(Bound);
        Assert.Equal("declined", Last(_caller).GetProperty("error").GetProperty("data").GetProperty("reason").GetString());
    }

    /// <summary>
    /// A remote window (the user's phone, through the web host) is the user, but a secret is approved at the
    /// computer: it is never asked, never takes the values and never answers — only a local window does.
    /// </summary>
    [Fact]
    public async Task WithoutAVault_ARemoteWindow_IsNeverAsked_AndCannotTakeOrAnswer()
    {
        Assert.True(_window.Client.TryDeclareWindow());
        Assert.True(_otherWindow.Client.TryDeclareWindow(WindowOrigin.Remote));
        Assert.True(_otherWindow.Client.IsWindow);
        Assert.False(_otherWindow.Client.IsLocalWindow);
        var handler = new SecretRpcHandler(null, new SecretLeaseCache(), clients: ClientsAsIs());
        var store = Send(handler, _caller, "secret.store", new { secrets = new[] { Item("B2_KEY", Canary) } });
        var id = (await NotificationAsync(_window, "secret.storeRequested")).GetProperty("storeId").GetString()!;
        Assert.DoesNotContain("secret.storeRequested", _otherWindow.Text());

        await Send(handler, _otherWindow, "secret.takeStore", new { storeId = id });
        Assert.Equal("not-found", Last(_otherWindow).GetProperty("error").GetProperty("data").GetProperty("reason").GetString());
        await Send(handler, _otherWindow, "secret.answerStore", new { storeId = id, reason = "declined" });
        Assert.Equal("not-found", Last(_otherWindow).GetProperty("error").GetProperty("data").GetProperty("reason").GetString());
        Assert.False(store.IsCompleted);
        Assert.DoesNotContain(Canary, _otherWindow.Text());

        await Send(handler, _window, "secret.answerStore", new { storeId = id, reason = "declined" });
        await store.WaitAsync(Bound);
        Assert.Equal("declined", Last(_caller).GetProperty("error").GetProperty("data").GetProperty("reason").GetString());
    }

    [Fact]
    public async Task WithoutAVault_AndOnlyARemoteWindowAttached_FailsAtOnce_AsNoWindow()
    {
        Assert.True(_window.Client.TryDeclareWindow(WindowOrigin.Remote));
        var handler = new SecretRpcHandler(null, new SecretLeaseCache(), clients: ClientsAsIs());
        await Send(handler, _caller, "secret.store", new { secrets = new[] { Item("B2_KEY", Canary) } }).WaitAsync(Bound);
        Assert.Equal("no-window", Last(_caller).GetProperty("error").GetProperty("data").GetProperty("reason").GetString());
        Assert.DoesNotContain("secret.storeRequested", _window.Text());
    }

    [Fact]
    public async Task WithoutAVault_AndNoWindowAttached_FailsAtOnce_EvenWithOtherClientsConnected()
    {
        var handler = new SecretRpcHandler(null, new SecretLeaseCache(), clients: ClientsAsIs());
        await Send(handler, _caller, "secret.store", new { secrets = new[] { Item("B2_KEY", Canary) } }).WaitAsync(Bound);
        Assert.Equal("no-window", Last(_caller).GetProperty("error").GetProperty("data").GetProperty("reason").GetString());
        Assert.DoesNotContain(Canary, _window.Text() + _otherWindow.Text());
    }

    /// <summary>
    /// The vault stored item by item, so a refusal on a later item (a delivery the parse does not
    /// check) left the earlier ones stored — and a rotated one rotated — behind an error.
    /// </summary>
    [Fact]
    public async Task WithAVault_ARefusalPartway_StoresNothing_AndRotatesNothing()
    {
        var vault = SecretVault.Open(_dir, new OwnerOnlyFileKeyProtector());
        var cache = new SecretLeaseCache();
        var handler = new SecretRpcHandler(vault, cache);
        await Send(handler, _caller, "secret.store", new { secrets = new[] { Item("KEPT", Canary) } }).WaitAsync(Bound);

        await Send(handler, _caller, "secret.store", new
        {
            replace = true,
            secrets = new object[]
            {
                Item("KEPT", Canary + "-rotated"),
                Item("NEW_ONE", Canary),
                new { name = "LATER", value = Canary, delivery = "bogus" },
            },
        }).WaitAsync(Bound);

        Assert.True(Last(_caller).TryGetProperty("error", out _));
        Assert.Equal(["KEPT"], vault.List().Select(m => m.Name));
        Assert.Null(vault.List()[0].RotatedAt);
        // On disk too: a fresh open reads what the failed store did not write.
        var reopened = SecretVault.Open(_dir, new OwnerOnlyFileKeyProtector()).List();
        Assert.Equal(["KEPT"], reopened.Select(m => m.Name));
        Assert.Equal(Canary.Length, reopened[0].ValueLength);
    }

    [SkippableFact]
    public void Vault_AWriteThatFails_LeavesMemoryAsItWas()
    {
        Skip.If(OperatingSystem.IsWindows(), "read-only directory via unix mode");
        var vault = SecretVault.Open(_dir, new OwnerOnlyFileKeyProtector());
        vault.Put("KEPT", Canary);
        File.SetUnixFileMode(_dir, UnixFileMode.UserRead | UnixFileMode.UserExecute);
        try
        {
            Skip.If(CanWrite(_dir), "running with privileges that ignore directory modes");
            Assert.ThrowsAny<Exception>(() => vault.PutAll([new SecretVault.PutItem("KEPT", Canary + "x"),
                new SecretVault.PutItem("NEW_ONE", Canary)]));
            Assert.Equal(["KEPT"], vault.List().Select(m => m.Name));
            Assert.Null(vault.List()[0].RotatedAt);
        }
        finally { File.SetUnixFileMode(_dir, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute); }
    }

    private static bool CanWrite(string dir)
    {
        try { File.WriteAllText(Path.Combine(dir, "probe"), ""); File.Delete(Path.Combine(dir, "probe")); return true; }
        catch (UnauthorizedAccessException) { return false; }
        catch (IOException) { return false; }
    }

    /// <summary>
    /// The window that took a request went away: nobody can answer now, and the caller waited out
    /// the full answer timeout (minutes). It hears at once, told to check rather than "nothing stored".
    /// </summary>
    [Fact]
    public async Task WithoutAVault_TheTakerGoingAway_AnswersTheCallerAtOnce()
    {
        var handler = new SecretRpcHandler(null, new SecretLeaseCache(), clients: Clients());
        var store = Send(handler, _caller, "secret.store", new { secrets = new[] { Item("B2_KEY", Canary) } });
        var id = (await NotificationAsync(_window, "secret.storeRequested")).GetProperty("storeId").GetString()!;
        await Send(handler, _window, "secret.takeStore", new { storeId = id });

        handler.CleanupClient(_otherWindow.Client.Id); // a window that took nothing changes nothing
        Assert.False(store.IsCompleted);
        handler.CleanupClient(_window.Client.Id);

        await store.WaitAsync(Bound);
        Assert.Equal("window-gone", Last(_caller).GetProperty("error").GetProperty("data").GetProperty("reason").GetString());
        Assert.Equal(0, handler.PendingStoreCount);
    }

    /// <summary>
    /// The user said Store in the last seconds. The caller was told "nobody answered; nothing was stored" while the
    /// window stored it. The orders of taking, declining and the deadline are secret-store-race.kdl's.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task WithoutAVault_ADeadlineAfterTheValuesWereTaken_IsNeverNothingWasStored(bool reports)
    {
        var time = new ArmedTime();
        var handler = new SecretRpcHandler(null, new SecretLeaseCache(), time, clients: Clients());
        var store = Send(handler, _caller, "secret.store", new { secrets = new[] { Item("B2_KEY", Canary) } });
        await time.UntilArmedAsync(1);
        var id = (await NotificationAsync(_window, "secret.storeRequested")).GetProperty("storeId").GetString()!;
        await Send(handler, _window, "secret.takeStore", new { storeId = id });

        time.Advance(SecretRpcHandler.StoreAnswerTimeout);
        await time.UntilArmedAsync(2);
        Assert.False(store.IsCompleted);
        if (reports) await Send(handler, _window, "secret.answerStore", new { storeId = id, stored = new[] { "B2_KEY" } });
        else time.Advance(SecretRpcHandler.TakenAnswerTimeout);

        await store.WaitAsync(Bound);
        if (reports) Assert.Equal("B2_KEY", Last(_caller).GetProperty("result").GetProperty("stored")[0].GetString());
        else Assert.Equal("unconfirmed", Last(_caller).GetProperty("error").GetProperty("data").GetProperty("reason").GetString());
    }

    [Fact]
    public async Task WithoutAVault_NoWindow_IsAnError_NotAWait()
    {
        var clients = new ConcurrentDictionary<string, ServerClient>{ [_caller.Client.Id] = _caller.Client };
        var handler = new SecretRpcHandler(null, new SecretLeaseCache(), clients: clients);
        await Send(handler, _caller, "secret.store", new { secrets = new[] { Item("B2_KEY", Canary) } }).WaitAsync(Bound);
        Assert.Equal("no-window", Last(_caller).GetProperty("error").GetProperty("data").GetProperty("reason").GetString());
        Assert.Equal(0, handler.PendingStoreCount);
    }
}
