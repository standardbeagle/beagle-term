using System.Text.Json;
using BeagleTerm.App.Capabilities;
using BeagleTerm.Tests.PowerShell;
using BeagleTerm.Terminal;
using Xunit;

namespace BeagleTerm.Tests.Capabilities;

/// <summary>
/// Unit tests for the GUI-side <see cref="FileTreeProxy"/> forwarder. The proxy is a thin
/// transport: it forwards <c>filetree.*</c> requests over the bridge and deserializes the typed
/// response, returning safe empty/negative defaults on error (never fabricated data).
/// </summary>
public class FileTreeProxyTests
{
    private static JsonElement Json(string raw) => JsonDocument.Parse(raw).RootElement;

    [Fact]
    public async Task ListAsync_forwards_filetree_list_and_deserializes_entries()
    {
        var bridge = new FakeBridge();
        bridge.ResponseQueue.Enqueue(new JsonRpcResponse(1L, Json(
            """
            {"entries":[
              {"name":"src","path":"/repo/src","kind":"directory","size":0,"mtime":"2026-01-01T00:00:00.0000000Z"},
              {"name":"a.txt","path":"/repo/a.txt","kind":"file","size":12,"mtime":"2026-01-02T00:00:00.0000000Z"}
            ],"truncated":false}
            """), null));

        var result = await new FileTreeProxy(bridge).ListAsync("/repo", 2);

        Assert.Equal("filetree.list", bridge.SentRequests[0].Method);
        Assert.NotNull(result.Result);
        Assert.Equal(2, result.Result.Entries.Count);
        Assert.Equal("src", result.Result.Entries[0].Name);
        Assert.Equal("directory", result.Result.Entries[0].Kind);
        Assert.Equal(12, result.Result.Entries[1].Size);
        Assert.False(result.Result.Truncated);
        Assert.Null(result.Error);
    }

    [Fact]
    public async Task ListAsync_surfaces_error_without_fabricating_entries()
    {
        var bridge = new FakeBridge();
        bridge.ResponseQueue.Enqueue(new JsonRpcResponse(1L, null,
            new JsonRpcError(-32602, "Not a directory")));

        var result = await new FileTreeProxy(bridge).ListAsync("/missing");

        Assert.Null(result.Result);
        // The failure is surfaced without a dummy empty directory result.
        Assert.Equal("Not a directory", result.Error);
    }

    [Fact]
    public async Task StatAsync_returns_found_entry()
    {
        var bridge = new FakeBridge();
        bridge.ResponseQueue.Enqueue(new JsonRpcResponse(1L, Json(
            """
            {"entry":{"name":"a.txt","path":"/repo/a.txt","kind":"file","size":5,"mtime":"2026-01-01T00:00:00.0000000Z"},"found":true}
            """), null));

        var result = await new FileTreeProxy(bridge).StatAsync("/repo/a.txt");

        Assert.Equal("filetree.stat", bridge.SentRequests[0].Method);
        Assert.NotNull(result.Result);
        Assert.True(result.Result.Found);
        Assert.NotNull(result.Result.Entry);
        Assert.Equal("a.txt", result.Result.Entry!.Name);
        Assert.Null(result.Error);
    }

    [Fact]
    public async Task StatAsync_surfaces_error_distinct_from_not_found()
    {
        var bridge = new FakeBridge();
        bridge.ResponseQueue.Enqueue(new JsonRpcResponse(1L, null,
            new JsonRpcError(-32603, "boom")));

        var result = await new FileTreeProxy(bridge).StatAsync("/x");

        Assert.Null(result.Result);
        // A failed stat cannot be mistaken for a genuinely missing path result.
        Assert.Equal("boom", result.Error);
    }

    [Fact]
    public async Task WatchAsync_surfaces_rejection_reason_and_UnwatchAsync_reports_acceptance()
    {
        var bridge = new FakeBridge();
        bridge.ResponseQueue.Enqueue(new JsonRpcResponse(1L, Json("""{"watching":true,"path":"/repo"}"""), null));
        bridge.ResponseQueue.Enqueue(new JsonRpcResponse(1L, null,
            new JsonRpcError(-32602, "Watch limit reached (64 per client)")));

        var proxy = new FileTreeProxy(bridge);
        var watched = await proxy.WatchAsync("/repo");
        var rejected = await proxy.WatchAsync("/repo2");

        Assert.Equal("filetree.watch", bridge.SentRequests[0].Method);
        Assert.True(watched.Result?.Watching);
        Assert.Null(watched.Error);
        // A rejected watch (e.g. cap hit) carries the reason instead of a silent watching:false.
        Assert.Null(rejected.Result);
        Assert.Equal("Watch limit reached (64 per client)", rejected.Error);
    }

    [Fact]
    public async Task UnwatchAsync_reports_acceptance()
    {
        var bridge = new FakeBridge();
        bridge.ResponseQueue.Enqueue(new JsonRpcResponse(1L, null, new JsonRpcError(-32602, "bad")));

        var unwatched = await new FileTreeProxy(bridge).UnwatchAsync("/repo");

        Assert.Equal("filetree.unwatch", bridge.SentRequests[0].Method);
        Assert.Null(unwatched.Result);
        Assert.Equal("bad", unwatched.Error);
    }
}
