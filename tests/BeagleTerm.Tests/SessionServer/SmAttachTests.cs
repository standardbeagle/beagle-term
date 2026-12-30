using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using BeagleTerm.SessionServer;
using BeagleTerm.Terminal;
using Xunit;
using BeagleTerm.Tests.Helpers;

namespace BeagleTerm.Tests.Sessions;

/// <summary>
/// <c>sm.attach</c>: an older window's attach dialog ("resume this shell") adopts the EXISTING session manager.
///
/// It used to verify the id and then connect the new tab under the tab's own process id; the
/// daemon indexes managers by key, so that connect built a fresh runspace and the variables the
/// user attached for were gone. These pin that the attach hands over the same manager, names the
/// key it is published under, and that a later connect under that key — the adopting tab's
/// reconnect, or its restore after a reload — reaches that same manager again.
/// </summary>
[Collection("IntegrationServer")]
[Trait("Category", "Integration")]
public sealed class SmAttachTests : IAsyncLifetime
{
    private static readonly TimeSpan Bound = TestTimeouts.Hang;

    private readonly ConcurrentDictionary<string, SessionManagerInstance> _managers = new();
    private readonly ConcurrentDictionary<string, HashSet<string>> _clients = new();
    private readonly ConcurrentDictionary<string, string> _index = new();
    private readonly SmRpcHandler _handler;
    private readonly List<(ServerClient Client, MemoryStream Output)> _windows = [];

    public SmAttachTests()
    {
        _handler = new SmRpcHandler(new SessionManagerRegistry(_managers, _clients, _index));
    }

    /// <summary>One daemon client — what one GUI backend's bridge is.</summary>
    private int NewWindow()
    {
        var output = new MemoryStream();
        var client = new ServerClient(new StreamReader(new MemoryStream()),
            new StreamWriter(output, new UTF8Encoding(false)) { AutoFlush = true });
        _windows.Add((client, output));
        return _windows.Count - 1;
    }

    private async Task<JsonElement> Call(int window, string method, object payload)
    {
        var (client, output) = _windows[window];
        output.SetLength(0);
        await _handler.HandleAsync(method, client,
            new JsonRpcRequest(1L, method, JsonSerializer.SerializeToElement(payload)), CancellationToken.None)
            .WaitAsync(Bound);
        // The first JSON line is the reply; later lines (if any) are notifications.
        var text = Encoding.UTF8.GetString(output.ToArray());
        return JsonDocument.Parse(text.Split('\n', StringSplitOptions.RemoveEmptyEntries)[0]).RootElement.Clone();
    }

    private static JsonElement ResultOf(JsonElement reply)
    {
        Assert.True(reply.TryGetProperty("result", out var result), reply.GetRawText());
        return result;
    }

    private async Task<string> ConnectAsync(int window, string key)
        => ResultOf(await Call(window, "sm.connect", new { connectionKind = "local", sessionKey = key }))
            .GetProperty("sessionManagerId").GetString()!;

    private static async Task SetMarkerAsync(SessionManagerInstance sm, string value)
    {
        var errors = new List<string>();
        await sm.ExecuteAsync($"$global:beagleAttachMarker = '{value}'", _ => { }, _ => { }, errors.Add)
            .WaitAsync(Bound);
        Assert.Empty(errors);
    }

    private string Holder(int window) => _windows[window].Client.Id;

    [Fact]
    public async Task Attach_AdoptsTheSameManager_AndAConnectUnderItsKeyReachesItAgain()
    {
        var original = NewWindow();
        var adopter = NewWindow();
        var id = await ConnectAsync(original, "attach-original-tab");
        var sm = _managers[id];
        await SetMarkerAsync(sm, "set-in-the-original-shell");
        // The original window leaves: its disconnect cleanup detaches the manager, never kills it.
        Assert.True(sm.MarkDisconnectedIf(Holder(original)));

        var attached = ResultOf(await Call(adopter, "sm.attach", new { sessionManagerId = id }));

        Assert.Equal(id, attached.GetProperty("sessionManagerId").GetString());
        Assert.Equal("attach-original-tab", attached.GetProperty("sessionKey").GetString());
        Assert.True(attached.GetProperty("reattached").GetBoolean());
        Assert.True(sm.IsOwnedBy(Holder(adopter)));
        Assert.Same(sm, _managers[id]);

        // The adopting tab connects under the key the attach named — exactly what its restore
        // does after a reload — and reaches the same runspace, marker and all.
        var reconnected = ResultOf(await Call(adopter, "sm.connect",
            new { connectionKind = "local", sessionKey = attached.GetProperty("sessionKey").GetString() }));
        Assert.Equal(id, reconnected.GetProperty("sessionManagerId").GetString());
        Assert.True(reconnected.GetProperty("reattached").GetBoolean());
        Assert.Single(_managers);
        Assert.Equal("set-in-the-original-shell", _managers[id].GetVariableValue("beagleAttachMarker")?.ToString());
    }

    [Fact]
    public async Task Attach_RefusesAManagerAnotherLiveWindowHolds_NamingTheHolder()
    {
        var original = NewWindow();
        var adopter = NewWindow();
        var id = await ConnectAsync(original, "attach-held-elsewhere");

        var refused = await Call(adopter, "sm.attach", new { sessionManagerId = id });

        var error = refused.GetProperty("error");
        Assert.Equal(OwnershipGuard.RefusedMessage, error.GetProperty("message").GetString());
        Assert.Equal(Holder(original), error.GetProperty("data").GetProperty("holderClientId").GetString());
        Assert.True(_managers[id].IsOwnedBy(Holder(original)), "a refused attach must not move the holder");
    }

    [Fact]
    public async Task Attach_NamingTheHolder_TakesTheManagerOver()
    {
        var original = NewWindow();
        var adopter = NewWindow();
        var id = await ConnectAsync(original, "attach-takeover");
        await SetMarkerAsync(_managers[id], "survives-takeover");

        var attached = ResultOf(await Call(adopter, "sm.attach", new { sessionManagerId = id, force = Holder(original) }));

        Assert.Equal(id, attached.GetProperty("sessionManagerId").GetString());
        Assert.True(_managers[id].IsOwnedBy(Holder(adopter)));
        Assert.Equal("survives-takeover", _managers[id].GetVariableValue("beagleAttachMarker")?.ToString());
    }

    [Fact]
    public async Task Attach_NamingSomeoneElse_DoesNotTakeTheManagerOver()
    {
        var original = NewWindow();
        var adopter = NewWindow();
        var id = await ConnectAsync(original, "attach-stale-takeover");

        var refused = await Call(adopter, "sm.attach", new { sessionManagerId = id, force = "a-holder-that-has-since-changed" });

        Assert.Equal(OwnershipGuard.RefusedMessage, refused.GetProperty("error").GetProperty("message").GetString());
        Assert.True(_managers[id].IsOwnedBy(Holder(original)));
    }

    [Fact]
    public async Task Attach_RefusesAManagerWithNoStableKey()
    {
        var original = NewWindow();
        var adopter = NewWindow();
        // A keyless local connect is the client's default slot: no key a reload could present.
        var id = ResultOf(await Call(original, "sm.connect", new { connectionKind = "local" }))
            .GetProperty("sessionManagerId").GetString()!;
        _managers[id].MarkDisconnected();

        var refused = await Call(adopter, "sm.attach", new { sessionManagerId = id });

        Assert.Equal(SmRpcHandler.NotAttachableMessage, refused.GetProperty("error").GetProperty("message").GetString());
    }

    [Fact]
    public async Task Connect_ByADifferentLiveClient_IsRefusedLikeAttach_AndMovesNothing()
    {
        var original = NewWindow();
        var other = NewWindow();
        var id = await ConnectAsync(original, "connect-held-elsewhere");

        var refused = await Call(other, "sm.connect", new { connectionKind = "local", sessionKey = "connect-held-elsewhere" });

        var error = refused.GetProperty("error");
        Assert.Equal(OwnershipGuard.RefusedMessage, error.GetProperty("message").GetString());
        Assert.Equal(Holder(original), error.GetProperty("data").GetProperty("holderClientId").GetString());
        Assert.True(_managers[id].IsOwnedBy(Holder(original)));
    }

    [Fact]
    public async Task Connect_ByTheHolderItself_StillReachesTheSameManager()
    {
        var original = NewWindow();
        var id = await ConnectAsync(original, "connect-same-client");

        var again = ResultOf(await Call(original, "sm.connect", new { connectionKind = "local", sessionKey = "connect-same-client" }));

        Assert.Equal(id, again.GetProperty("sessionManagerId").GetString());
        Assert.True(again.GetProperty("reattached").GetBoolean());
    }

    [Fact]
    public async Task Connect_NamingTheHolder_TakesOver_AndADetachedShellIsReclaimedWithoutForce()
    {
        var original = NewWindow();
        var taker = NewWindow();
        var id = await ConnectAsync(original, "connect-takeover");

        var taken = ResultOf(await Call(taker, "sm.connect",
            new { connectionKind = "local", sessionKey = "connect-takeover", force = Holder(original) }));
        Assert.Equal(id, taken.GetProperty("sessionManagerId").GetString());
        Assert.True(_managers[id].IsOwnedBy(Holder(taker)));

        var latecomer = NewWindow();
        Assert.True(_managers[id].MarkDisconnectedIf(Holder(taker)));
        var reclaimed = ResultOf(await Call(latecomer, "sm.connect",
            new { connectionKind = "local", sessionKey = "connect-takeover" }));
        Assert.Equal(id, reclaimed.GetProperty("sessionManagerId").GetString());
        Assert.True(_managers[id].IsOwnedBy(Holder(latecomer)));
    }

    [Fact]
    public async Task Attach_UnknownId_IsNotFound()
    {
        var adopter = NewWindow();

        var refused = await Call(adopter, "sm.attach", new { sessionManagerId = "no-such-manager" });

        Assert.Equal("Session manager not found", refused.GetProperty("error").GetProperty("message").GetString());
    }

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync()
    {
        foreach (var manager in _managers.Values) manager.Dispose();
        foreach (var (client, _) in _windows) await client.DisposeAsync();
    }
}

/// <summary>
/// The key <c>sm.attach</c> names is the inverse of the index key <c>sm.connect</c> publishes
/// under — only for a client-supplied key; a URI slot has none a reload could present. Pure, so
/// it runs in the fast gate.
/// </summary>
public sealed class SessionKeyOfTests
{
    [Theory]
    [InlineData("tab-1")]
    [InlineData("key:looks-like-a-prefix")]
    [InlineData("wsl://Ubuntu")]
    public void SessionKeyOf_InvertsIndexKeyFor(string sessionKey)
        => Assert.Equal(sessionKey, SessionManagerRegistry.SessionKeyOf(SessionManagerRegistry.IndexKeyFor(sessionKey, null)));

    [Theory]
    [InlineData(null)]
    [InlineData("wsl://Ubuntu")]
    public void SessionKeyOf_AUriSlot_HasNoSessionKey(string? connectionUri)
        => Assert.Null(SessionManagerRegistry.SessionKeyOf(SessionManagerRegistry.IndexKeyFor(null, connectionUri)));

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("key:")]
    public void SessionKeyOf_NoKey_IsNull(string? indexKey)
        => Assert.Null(SessionManagerRegistry.SessionKeyOf(indexKey));
}
