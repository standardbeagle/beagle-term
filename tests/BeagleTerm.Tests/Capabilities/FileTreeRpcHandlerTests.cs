using System.Text;
using System.Text.Json;
using BeagleTerm.Capabilities;
using BeagleTerm.SessionServer;
using BeagleTerm.SessionServer.Capabilities;
using BeagleTerm.Terminal;
using Xunit;

namespace BeagleTerm.Tests.Capabilities;

/// <summary>
/// Exercises the filetree capability handler through its registered RPC methods
/// (<c>filetree.list</c> / <c>filetree.stat</c>) against a real temp directory tree, capturing
/// the JSON-RPC response written to an in-memory <see cref="ServerClient"/>.
/// </summary>
/// <summary>
/// Large flat directories shared by every bounds/cancellation test in
/// <see cref="FileTreeRpcHandlerTests"/>. Building them is pure I/O setup with no assertions
/// attached, so it is done once per class (not once per test) and in parallel — the tests
/// previously wrote ~9,000 files one at a time, which cost more than everything they asserted.
/// The directories are read-only from the tests' point of view, so sharing is safe.
/// </summary>
public sealed class FileTreeBulkDirectories : IDisposable
{
    /// <summary>Enough entries that enumeration has real work to cancel mid-flight.</summary>
    public const int BulkCount = 2000;

    private readonly string _base;

    /// <summary>A flat directory holding exactly <see cref="BulkCount"/> files.</summary>
    public string Bulk { get; }

    /// <summary>A flat directory holding more than <see cref="FileTreeRpcHandler.MaxEntries"/> files.</summary>
    public string OverMaxEntries { get; }

    public FileTreeBulkDirectories()
    {
        _base = Directory.CreateTempSubdirectory("filetree-bulk-").FullName;
        Bulk = CreateFlatDirectory("bulk", BulkCount);
        OverMaxEntries = CreateFlatDirectory("over-max", FileTreeRpcHandler.MaxEntries + 50);
    }

    private string CreateFlatDirectory(string name, int fileCount)
    {
        var dir = Directory.CreateDirectory(Path.Combine(_base, name)).FullName;
        Parallel.For(0, fileCount, i => File.WriteAllText(Path.Combine(dir, $"f{i:D5}.txt"), ""));
        return dir;
    }

    public void Dispose()
    {
        try { Directory.Delete(_base, recursive: true); } catch { }
    }
}

public sealed class FileTreeRpcHandlerTests : IClassFixture<FileTreeBulkDirectories>, IDisposable
{
    private readonly string _root;
    private readonly FileTreeBulkDirectories _bulk;
    private readonly FileTreeRpcHandler _handler = new();

    public FileTreeRpcHandlerTests(FileTreeBulkDirectories bulk)
    {
        _bulk = bulk;
        // Layout under _root:
        //   alpha/        (dir)
        //     nested.txt  (file)
        //   beta/         (dir)
        //   one.txt       (file, "12345")
        //   two.log       (file, "")
        _root = Directory.CreateTempSubdirectory("filetree-test-").FullName;
        Directory.CreateDirectory(Path.Combine(_root, "alpha"));
        Directory.CreateDirectory(Path.Combine(_root, "beta"));
        File.WriteAllText(Path.Combine(_root, "alpha", "nested.txt"), "deep");
        File.WriteAllText(Path.Combine(_root, "one.txt"), "12345");
        File.WriteAllText(Path.Combine(_root, "two.log"), "");
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch { }
    }

    [Fact]
    public async Task List_Depth1_ReturnsImmediateChildrenWithKinds()
    {
        var result = await InvokeAsync("filetree.list", new { path = _root, depth = 1 });

        var entries = result.GetProperty("entries");
        Assert.Equal(JsonValueKind.Array, entries.ValueKind);

        var byName = ToEntryMap(entries);
        // Immediate children only — nested.txt must not appear at depth 1.
        Assert.False(byName.ContainsKey("nested.txt"));
        Assert.Equal(new[] { "alpha", "beta", "one.txt", "two.log" }, byName.Keys.OrderBy(k => k));

        Assert.Equal("dir", byName["alpha"].GetProperty("kind").GetString());
        Assert.Equal("dir", byName["beta"].GetProperty("kind").GetString());
        Assert.Equal("file", byName["one.txt"].GetProperty("kind").GetString());
        Assert.Equal(5, byName["one.txt"].GetProperty("size").GetInt64());
        Assert.False(result.GetProperty("truncated").GetBoolean());
    }

    [Fact]
    public async Task List_DepthN_DescendsIntoSubdirectories()
    {
        var result = await InvokeAsync("filetree.list", new { path = _root, depth = 2 });

        var byName = ToEntryMap(result.GetProperty("entries"));
        Assert.True(byName.ContainsKey("nested.txt"));
        Assert.Equal("file", byName["nested.txt"].GetProperty("kind").GetString());
    }

    [Fact]
    public async Task List_OrdersDirectoriesBeforeFiles_ThenAlphabetical()
    {
        var result = await InvokeAsync("filetree.list", new { path = _root, depth = 1 });

        var names = result.GetProperty("entries").EnumerateArray()
            .Select(e => e.GetProperty("name").GetString())
            .ToArray();

        // dirs first (alpha, beta), then files (one.txt, two.log), each ordinal-alphabetical.
        Assert.Equal(new[] { "alpha", "beta", "one.txt", "two.log" }, names);
    }

    [Fact]
    public async Task List_MissingDirectory_ReturnsInvalidParams()
    {
        var error = await InvokeErrorAsync("filetree.list",
            new { path = Path.Combine(_root, "does-not-exist") });

        Assert.Equal(JsonRpcProtocol.InvalidParams, error.GetProperty("code").GetInt32());
    }

    [Fact]
    public async Task List_TruncatesAtMaxEntries()
    {
        // A flat directory with more than MaxEntries files so the cap is hit.
        var big = _bulk.OverMaxEntries;

        var result = await InvokeAsync("filetree.list", new { path = big, depth = 1 });

        Assert.True(result.GetProperty("truncated").GetBoolean());
        Assert.Equal(FileTreeRpcHandler.MaxEntries,
            result.GetProperty("entries").GetArrayLength());
    }

    [Fact]
    public async Task Stat_File_ReturnsFoundWithSizeAndFileKind()
    {
        var result = await InvokeAsync("filetree.stat",
            new { path = Path.Combine(_root, "one.txt") });

        Assert.True(result.GetProperty("found").GetBoolean());
        var entry = result.GetProperty("entry");
        Assert.Equal("file", entry.GetProperty("kind").GetString());
        Assert.Equal("one.txt", entry.GetProperty("name").GetString());
        Assert.Equal(5, entry.GetProperty("size").GetInt64());
    }

    [Fact]
    public async Task Stat_Directory_ReturnsFoundWithDirKind()
    {
        var result = await InvokeAsync("filetree.stat",
            new { path = Path.Combine(_root, "alpha") });

        Assert.True(result.GetProperty("found").GetBoolean());
        Assert.Equal("dir", result.GetProperty("entry").GetProperty("kind").GetString());
    }

    [Fact]
    public async Task Stat_MissingPath_ReturnsFoundFalseWithNullEntry()
    {
        var result = await InvokeAsync("filetree.stat",
            new { path = Path.Combine(_root, "ghost.txt") });

        Assert.False(result.GetProperty("found").GetBoolean());
        // A null entry is omitted on the wire (WhenWritingNull); absent or explicit null both
        // mean "no entry".
        Assert.True(!result.TryGetProperty("entry", out var entry)
            || entry.ValueKind == JsonValueKind.Null);
    }

    [Fact]
    public void List_HonorsCancellation_AbortsEnumeration()
    {
        // A large flat directory so enumeration has real work to abort.
        var big = _bulk.Bulk;

        using var cts = new CancellationTokenSource();
        cts.Cancel();

        // A cancelled token aborts the in-flight enumeration instead of statting every entry.
        Assert.Throws<OperationCanceledException>(
            () => FileTreeRpcHandler.List(big, depth: 1, cts.Token));
    }

    [Fact]
    public async Task HandleList_ReturnsToDispatchLoopBeforeEnumerationFinishes()
    {
        // The dispatch loop that carries session.input awaits each handler inline, so filetree.list
        // must hand back a completed task immediately and answer the client on a background task —
        // otherwise a slow/blocked listing would freeze PTY keystrokes. Proven here at the handler
        // seam: dispatch returns synchronously even for a directory large enough to take real time.
        var big = _bulk.Bulk;

        var output = new MemoryStream();
        var writer = new StreamWriter(output, new UTF8Encoding(false), leaveOpen: true) { AutoFlush = true };
        var reader = new StreamReader(new MemoryStream());
        await using var client = new ServerClient(reader, writer);

        var request = JsonRpcProtocol.TryParseRequest(
            JsonRpcProtocol.SerializeRequest(1, "filetree.list", new { path = big, depth = 1 }))!;

        var dispatch = _handler.HandleAsync("filetree.list", client, request, CancellationToken.None);
        Assert.True(dispatch.IsCompleted,
            "filetree.list must return to the dispatch loop without blocking on the filesystem");
        await dispatch;

        // The response is delivered on the offloaded background task.
        await _handler.WaitForInFlightAsync();
        var line = Encoding.UTF8.GetString(output.ToArray());
        var result = JsonDocument.Parse(line).RootElement.GetProperty("result");
        Assert.Equal(FileTreeBulkDirectories.BulkCount, result.GetProperty("entries").GetArrayLength());
    }

    [Fact]
    public async Task ConcurrentWatch_SameKey_LeavesExactlyOneLiveRegistration()
    {
        // Dispatch is no longer serialized, so many filetree.watch calls for the same
        // (client, session, path) can race. The atomic AddOrUpdate must collapse them to exactly one
        // live registration, disposing every displaced watcher — no leak, no duplicate.
        var output = new MemoryStream();
        var writer = new StreamWriter(output, new UTF8Encoding(false), leaveOpen: true) { AutoFlush = true };
        var reader = new StreamReader(new MemoryStream());
        await using var client = new ServerClient(reader, writer);

        var tasks = Enumerable.Range(0, 32).Select(_ =>
        {
            var request = JsonRpcProtocol.TryParseRequest(
                JsonRpcProtocol.SerializeRequest(1, "filetree.watch",
                    new { path = _root, sessionId = "s1" }))!;
            return Task.Run(() => _handler.HandleAsync("filetree.watch", client, request, CancellationToken.None));
        }).ToArray();

        await Task.WhenAll(tasks);

        Assert.Equal(1, _handler.WatchCount);
    }

    // --- harness ----------------------------------------------------------------

    /// <summary>
    /// Dispatches a request through the handler and returns the JSON-RPC <c>result</c> element.
    /// Fails the test if the handler wrote an error instead.
    /// </summary>
    private async Task<JsonElement> InvokeAsync(string method, object parameters)
    {
        var response = await DispatchAsync(method, parameters);
        Assert.False(response.TryGetProperty("error", out _),
            $"Unexpected error response for {method}");
        return response.GetProperty("result");
    }

    /// <summary>Dispatches and returns the JSON-RPC <c>error</c> element (fails if absent).</summary>
    private async Task<JsonElement> InvokeErrorAsync(string method, object parameters)
    {
        var response = await DispatchAsync(method, parameters);
        Assert.True(response.TryGetProperty("error", out var error),
            $"Expected error response for {method}");
        return error;
    }

    private async Task<JsonElement> DispatchAsync(string method, object parameters)
    {
        var output = new MemoryStream();
        var writer = new StreamWriter(output, new UTF8Encoding(false), leaveOpen: true) { AutoFlush = true };
        var reader = new StreamReader(new MemoryStream());
        await using var client = new ServerClient(reader, writer);

        var request = JsonRpcProtocol.TryParseRequest(
            JsonRpcProtocol.SerializeRequest(1, method, parameters))!;

        await _handler.HandleAsync(method, client, request, CancellationToken.None);
        // list/stat are offloaded off the dispatch loop and answered on a background task; wait for
        // that fire-and-forget response to land before reading the captured output.
        await _handler.WaitForInFlightAsync();

        var line = Encoding.UTF8.GetString(output.ToArray());
        return JsonDocument.Parse(line).RootElement.Clone();
    }

    private static Dictionary<string, JsonElement> ToEntryMap(JsonElement entries) =>
        entries.EnumerateArray()
            .ToDictionary(e => e.GetProperty("name").GetString()!, e => e.Clone());
}
