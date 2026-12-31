using System.Collections.Concurrent;
using System.Text.Json;
using BeagleTerm.SessionServer;
using BeagleTerm.Terminal;
using BeagleTerm.Tests.Helpers;
using BeagleTerm.Utilities;
using Xunit;

namespace BeagleTerm.Tests.Chat;

/// <summary>
/// One <c>/acp</c> chat over the wire, with the mock agent: what a window is sent live, what a reload is sent, what it reads page by
/// page and what the next server makes of the record are the same entries with the same ids and times.
/// </summary>
[Collection("IntegrationServer")]
[Trait("Category", "Integration")]
public sealed class AcpChatHistoryTests : IAsyncLifetime
{
    private const string Chat = "history";
    private readonly TestTempDir _temp = TestTempDir.Create("acp-history");
    private readonly ConcurrentDictionary<string, ServerClient> _clients = new();
    private readonly TranscriptStore _store;
    private readonly AcpRpcHandler _handler;
    private long _id;

    public AcpChatHistoryTests()
    {
        _store = new TranscriptStore(_temp.File("t"));
        _handler = new AcpRpcHandler(_clients, _store);
    }

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync()
    {
        await _handler.DisposeAsync();
        foreach (var client in _clients.Values) await client.DisposeAsync();
        await _store.DisposeAsync();
        _temp.Dispose();
    }

    private (ServerClient Client, WireCapture Wire) Window()
    {
        var (client, wire) = WireCapture.NewClient();
        _clients[client.Id] = client;
        return (client, wire);
    }

    private Task<JsonElement> CallAsync((ServerClient Client, WireCapture Wire) window, string method, object args) =>
        CallAsync(_handler.HandleAsync, window, method, args);

    private async Task<JsonElement> CallAsync(Func<string, ServerClient, JsonRpcRequest, CancellationToken, Task> handle,
        (ServerClient Client, WireCapture Wire) window, string method, object args)
    {
        var id = Interlocked.Increment(ref _id);
        await handle(method, window.Client, JsonRpcProtocol.TryParseRequest(JsonRpcProtocol.SerializeRequest((int)id, method, args))!,
            CancellationToken.None).WaitAsync(TestTimeouts.Hang);
        var reply = await window.Wire.ReplyAsync(id, TestTimeouts.Hang);
        Assert.False(reply.TryGetProperty("error", out var error), error.ValueKind == JsonValueKind.Undefined ? "" : error.ToString());
        return reply.GetProperty("result");
    }

    private async Task<(ServerClient Client, WireCapture Wire)> OpenAsync()
    {
        var script = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "Fixtures", "mock-acp.js"));
        Skip.If(ExecutableFinder() is null || script.Contains(' '), "Node unavailable");
        var window = Window();
        await CallAsync(window, "acp.create", new { sessionId = Chat, correlationId = "c", command = $"node {script}", cwd = _temp.Path });
        return window;

        static string? ExecutableFinder() => LaunchDirectory.Program("node") is { } node && (File.Exists(node) || node == "node") ? node : null;
    }

    private async Task SayAsync((ServerClient Client, WireCapture Wire) window, string text, string answer)
    {
        var ended = window.Wire.Notifications("acp.idle").Count;
        await CallAsync(window, "acp.input", new { sessionId = Chat, content = text });
        await window.Wire.WaitForAsync(f => f.GetRawText().Contains(answer, StringComparison.Ordinal), TestTimeouts.Hang);
        using var hang = TestTimeouts.HangToken();
        while (window.Wire.Notifications("acp.idle").Count == ended) await Task.Delay(5, hang.Token);
    }

    /// <summary>The entries of the record among <paramref name="frames"/>: id, time and what was told.</summary>
    private static List<(string Id, string At)> Entries(IEnumerable<JsonElement> frames) =>
        [.. frames.Where(f => f.TryGetProperty("params", out var told) && told.TryGetProperty("entry", out _))
            .Select(f => f.GetProperty("params").GetProperty("entry"))
            .Select(e => (e.GetProperty("id").GetString()!, e.GetProperty("at").GetRawText()))];

    private static IEnumerable<JsonElement> Lines(JsonElement page) =>
        page.GetProperty("lines").EnumerateArray().Select(l => JsonDocument.Parse(l.GetString()!).RootElement);

    /// <summary>Attaches a new window to the chat and answers what it was replayed, up to the closing statement.</summary>
    private static async Task<(List<JsonElement> Replay, string? Before)> AttachedAsync(WireCapture wire)
    {
        var closing = (await wire.WaitForAsync(f => f.TryGetProperty("method", out var m) && m.GetString() == "acp.attached", TestTimeouts.Hang)).GetProperty("params");
        return ([.. wire.Frames], closing.TryGetProperty("before", out var before) ? before.GetString() : null);
    }

    [SkippableFact]
    public async Task ALiveWindow_AReload_TheOlderPages_AndTheNextServer_HaveTheSameEntries()
    {
        var live = await OpenAsync();
        const int turns = 5;
        for (var n = 1; n <= turns; n++) await SayAsync(live, $"/bulk 150 {n}", $"Bulk {n} done.");
        // Another window's prompts come as entries too, so the live window has every one of them.
        await _store.FlushAsync();

        var reload = Window();
        await CallAsync(live, "acp.detach", new { sessionId = Chat });
        await CallAsync(reload, "acp.attach", new { sessionId = Chat, correlationId = "r", page = true });
        var (newest, before) = await AttachedAsync(reload.Wire);
        Assert.NotNull(before);

        var pages = new ProcessRpcHandler(new ConcurrentDictionary<string, SessionManagerInstance>(), _clients, _store);
        var older = new List<JsonElement>();
        var totals = (await CallAsync(pages.HandleAsync, reload, "chat.history", new { chat = "acp", id = Chat, before, totals = true })).GetProperty("totals");
        for (var at = before; at is not null;)
        {
            var page = await CallAsync(pages.HandleAsync, reload, "chat.history", new { chat = "acp", id = Chat, before = at });
            older.InsertRange(0, Lines(page));
            at = page.TryGetProperty("before", out var next) ? next.GetString() : null;
        }

        var whole = Entries([.. older, .. newest]);
        Assert.Equal(whole.Count, whole.Select(e => e.Id).Distinct().Count());
        var seenLive = Entries(live.Wire.Frames);
        Assert.NotEmpty(seenLive);
        Assert.Equal(seenLive, whole.Where(seenLive.Contains));

        var prompts = older.Count(l => l.GetRawText().Contains("user_message_chunk", StringComparison.Ordinal));
        Assert.InRange(prompts, 1, turns - 1);
        Assert.Equal(prompts, totals.GetProperty("turns").GetInt32());
        Assert.Equal(prompts, totals.GetProperty("toolCalls").GetInt32());

        // The next server reads the files as they lie: this one was not closed.
        await using var store = new TranscriptStore(_temp.File("t"));
        await using var nextServer = new AcpRpcHandler(_clients, store);
        var after = Window();
        await CallAsync(nextServer.HandleAsync, after, "acp.attach", new { sessionId = Chat, correlationId = "n", page = true });
        var (recovered, _) = await AttachedAsync(after.Wire);
        var again = Entries(recovered);
        Assert.NotEmpty(again);
        Assert.Equal(whole[^again.Count..], again);
    }

    /// <summary>The user's answer to a permission request is in the record, after the request.</summary>
    [SkippableFact]
    public async Task AnAnsweredPermission_IsInTheRecord()
    {
        var window = await OpenAsync();
        await CallAsync(window, "acp.input", new { sessionId = Chat, content = "/permission" });
        var asked = (await window.Wire.WaitForAsync(f => f.TryGetProperty("method", out var m) && m.GetString() == "acp.permissionRequest", TestTimeouts.Hang)).GetProperty("params");
        await CallAsync(window, "acp.permissionResponse", new { sessionId = Chat, requestId = JsonDocument.Parse(asked.GetProperty("request").GetString()!).RootElement.GetProperty("requestId").GetString(), optionId = "allow" });
        await window.Wire.WaitForAsync(f => f.GetRawText().Contains("PERMISSION: ", StringComparison.Ordinal), TestTimeouts.Hang);
        await _store.FlushAsync();

        var record = (await _store.LoadAsync("acp", Chat))!.Lines;
        var request = record.ToList().FindIndex(l => l.Contains("\"acp.permissionRequest\"", StringComparison.Ordinal));
        var answer = record.ToList().FindIndex(l => l.Contains("\"allow\"", StringComparison.Ordinal) && !l.Contains("\"acp.permissionRequest\"", StringComparison.Ordinal));
        Assert.True(request >= 0 && answer > request, string.Join('\n', record));
    }

    [SkippableFact]
    public async Task APromptThatCouldNotBeSaved_IsSaidToBe_AndIsStillAnswered()
    {
        var window = await OpenAsync();
        await _store.FlushAsync();
        _store.AppendingForTests = _ => throw new IOException("full");

        await SayAsync(window, "hello", "Echo: hello");

        var gap = await window.Wire.WaitForAsync(f => f.TryGetProperty("method", out var m) && m.GetString() == "acp.gap", TestTimeouts.Hang);
        Assert.True(gap.GetProperty("params").GetProperty("prompt").GetBoolean());
        _store.AppendingForTests = null;
    }
}
