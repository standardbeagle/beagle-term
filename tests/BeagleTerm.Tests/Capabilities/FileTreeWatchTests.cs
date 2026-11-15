using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using BeagleTerm.SessionServer;
using BeagleTerm.SessionServer.Capabilities;
using BeagleTerm.Terminal;
using Xunit;

namespace BeagleTerm.Tests.Capabilities;

/// <summary>
/// Exercises the <c>filetree.watch</c> / <c>filetree.unwatch</c> streaming surface of
/// <see cref="FileTreeRpcHandler"/> against real temp directories and a real
/// <see cref="FileSystemWatcher"/>. FileSystemWatcher delivery is inherently asynchronous and
/// racy, so every assertion polls with a generous timeout rather than sleeping a fixed amount.
/// </summary>
public sealed class FileTreeWatchTests : IDisposable
{
    private readonly string _root;
    private readonly FileTreeRpcHandler _handler = new();

    public FileTreeWatchTests()
    {
        _root = Directory.CreateTempSubdirectory("filetree-watch-").FullName;
    }

    [DllImport("libc")]
    private static extern uint geteuid();

    public void Dispose()
    {
        _handler.Dispose();
        try { Directory.Delete(_root, recursive: true); } catch { }
    }

    [Fact]
    public async Task Watch_CreateFile_DeliversCreatedEvent()
    {
        var client = new CapturingClient();
        var ack = await WatchAsync(client, _root);
        Assert.True(ack.GetProperty("watching").GetBoolean());

        File.WriteAllText(Path.Combine(_root, "fresh.txt"), "hi");

        var evt = await client.WaitForEventAsync(
            e => e.Path.EndsWith("fresh.txt", StringComparison.Ordinal));
        Assert.NotNull(evt);
        // A create may surface as "created" or, on some platforms, an immediate "changed".
        Assert.Contains(evt!.Value.ChangeType, new[] { "created", "changed" });
    }

    [Fact]
    public async Task Watch_ModifyFile_DeliversEvent()
    {
        var file = Path.Combine(_root, "edit.txt");
        File.WriteAllText(file, "first");

        var client = new CapturingClient();
        await WatchAsync(client, _root);

        File.AppendAllText(file, "-second");

        var evt = await client.WaitForEventAsync(
            e => e.Path.EndsWith("edit.txt", StringComparison.Ordinal));
        Assert.NotNull(evt);
    }

    [Fact]
    public async Task Watch_DeleteFile_DeliversDeletedEvent()
    {
        var file = Path.Combine(_root, "doomed.txt");
        File.WriteAllText(file, "x");

        var client = new CapturingClient();
        await WatchAsync(client, _root);

        File.Delete(file);

        var evt = await client.WaitForEventAsync(
            e => e.Path.EndsWith("doomed.txt", StringComparison.Ordinal)
                 && e.ChangeType == "deleted");
        Assert.NotNull(evt);
    }

    [Fact]
    public async Task Watch_RenameFile_DeliversRenamedEventWithOldPath()
    {
        var oldPath = Path.Combine(_root, "before.txt");
        var newPath = Path.Combine(_root, "after.txt");
        File.WriteAllText(oldPath, "x");

        var client = new CapturingClient();
        await WatchAsync(client, _root);

        File.Move(oldPath, newPath);

        var evt = await client.WaitForEventAsync(e =>
            e.ChangeType == "renamed"
            && string.Equals(e.Path, newPath, StringComparison.Ordinal)
            && string.Equals(e.OldPath, oldPath, StringComparison.Ordinal));
        Assert.NotNull(evt);
        Assert.Equal(oldPath, evt!.Value.OldPath);
    }

    [Fact]
    public async Task Watch_RapidWritesToSameFile_AreDebouncedToBoundedCount()
    {
        var file = Path.Combine(_root, "noisy.txt");
        File.WriteAllText(file, "0");

        var client = new CapturingClient();
        await WatchAsync(client, _root);

        // A burst of writes well exceeding any plausible notification count. Per-path coalescing
        // (last event wins per path) plus the debounce window must collapse a burst on a single file
        // to a tiny number of notifications — one per debounce window the burst happens to straddle,
        // not one per write.
        const int writes = 40;
        for (int i = 0; i < writes; i++)
            File.AppendAllText(file, i.ToString());

        // Wait until at least one notification has landed, then let the debounce window settle.
        await client.WaitForEventAsync(_ => true);
        await SettleAsync(client);

        // Only noisy.txt's coalesced events count (ignore any incidental noise on other paths).
        var count = client.CountEvents(e => e.Path.EndsWith("noisy.txt", StringComparison.Ordinal));
        Assert.True(count >= 1, "expected at least one coalesced event");
        // Meaningful bound: 40 writes to one file must not leak more than a handful of events. A
        // regression to per-write delivery (or lost coalescing) would blow far past this.
        Assert.True(count <= 5,
            $"expected <= 5 coalesced events for 40 writes, got {count}");
    }

    [Fact]
    public async Task Unwatch_StopsFurtherEvents()
    {
        var client = new CapturingClient();
        await WatchAsync(client, _root);

        File.WriteAllText(Path.Combine(_root, "before.txt"), "1");
        await client.WaitForEventAsync(e => e.Path.EndsWith("before.txt", StringComparison.Ordinal));

        var unack = await UnwatchAsync(client, _root);
        Assert.False(unack.GetProperty("watching").GetBoolean());

        await SettleAsync(client);
        var baseline = client.EventCount;

        // Activity after unwatch must not produce more notifications.
        File.WriteAllText(Path.Combine(_root, "after.txt"), "2");
        await SettleAsync(client);

        Assert.Equal(baseline, client.EventCount);
    }

    [Fact]
    public async Task CleanupClient_StopsFurtherEvents()
    {
        var client = new CapturingClient();
        await WatchAsync(client, _root);

        File.WriteAllText(Path.Combine(_root, "live.txt"), "1");
        await client.WaitForEventAsync(e => e.Path.EndsWith("live.txt", StringComparison.Ordinal));

        // Simulate the SessionServer client-disconnect cleanup path.
        _handler.CleanupClient(client.Id);

        await SettleAsync(client);
        var baseline = client.EventCount;

        File.WriteAllText(Path.Combine(_root, "ghost.txt"), "2");
        await SettleAsync(client);

        Assert.Equal(baseline, client.EventCount);
    }

    [Fact]
    public async Task Watch_MissingDirectory_ReturnsInvalidParams()
    {
        var client = new CapturingClient();
        var response = await DispatchAsync(client, "filetree.watch",
            new { path = Path.Combine(_root, "nope") });

        Assert.True(response.TryGetProperty("error", out var error));
        Assert.Equal(JsonRpcProtocol.InvalidParams, error.GetProperty("code").GetInt32());
    }

    [Fact]
    public async Task Watch_SamePathTwice_IsIdempotent()
    {
        var client = new CapturingClient();
        var first = await WatchAsync(client, _root);
        var second = await WatchAsync(client, _root);

        Assert.True(first.GetProperty("watching").GetBoolean());
        Assert.True(second.GetProperty("watching").GetBoolean());

        // The second watch must REPLACE the first (dispose it), not add a second live watcher. If the
        // old registration leaked, one file change would be delivered twice (once per watcher). Write
        // one file, settle, and assert exactly one coalesced event for it — a double-registered
        // watcher would produce two.
        File.WriteAllText(Path.Combine(_root, "once.txt"), "x");
        await client.WaitForEventAsync(e => e.Path.EndsWith("once.txt", StringComparison.Ordinal));
        await SettleAsync(client);

        var count = client.CountEvents(e => e.Path.EndsWith("once.txt", StringComparison.Ordinal));
        Assert.Equal(1, count);
    }

    [Fact]
    public async Task Watch_SamePathConcurrently_LeavesOneLiveRegistration()
    {
        var client = new CapturingClient();
        await WatchAsync(client, _root);

        // Hold both replacements after they read the same current registration and before either
        // compare-and-swap. One must win; the loser must retry against that winner rather than
        // disposing the value observed by its failed attempt.
        using var bothAtCas = new Barrier(2);
        _handler.BeforeWatchTryUpdateForTest = () =>
        {
            Assert.True(bothAtCas.SignalAndWait(TimeSpan.FromSeconds(3)));
            _handler.BeforeWatchTryUpdateForTest = null;
        };

        var first = Task.Run(() => DispatchWatchOnlyAsync(client, requestId: 2));
        var second = Task.Run(() => DispatchWatchOnlyAsync(client, requestId: 3));
        await Task.WhenAll(first, second);

        Assert.Equal(1, _handler.WatchCount);

        File.WriteAllText(Path.Combine(_root, "concurrent.txt"), "x");
        await client.WaitForEventAsync(e => e.Path.EndsWith("concurrent.txt", StringComparison.Ordinal));
        await SettleAsync(client);

        Assert.Equal(1, client.CountEvents(
            e => e.Path.EndsWith("concurrent.txt", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task Dispose_DuringConcurrentRewatch_RemovesOnlyMatchingRegistration()
    {
        var client = new CapturingClient();
        await WatchAsync(client, _root);

        // These gates coordinate the test's own threads and are deliberately NOT disposed. A hook
        // still parked in Wait when an assert unwinds would otherwise touch a disposed
        // ManualResetEventSlim on a background thread; that ObjectDisposedException joined the
        // assert failure in an AggregateException and buried the real signature.
        var firstInstalled = new ManualResetEventSlim();
        var releaseFirst = new ManualResetEventSlim();
        var secondInstalled = new ManualResetEventSlim();
        var releaseSecond = new ManualResetEventSlim();
        var disposeStarted = new ManualResetEventSlim();
        var releaseDispose = new ManualResetEventSlim();
        var installNumber = 0;

        // Cross-thread handshakes, not assertions about speed: generous so a busy scheduler
        // delays the signal rather than failing the test. The ordering, not the latency, is
        // what these tests pin.
        var signalBudget = TimeSpan.FromSeconds(20);

        _handler.WatchInstalledForTest = () =>
        {
            if (Interlocked.Increment(ref installNumber) == 1)
            {
                firstInstalled.Set();
                releaseFirst.Wait();
            }
            else
            {
                secondInstalled.Set();
                releaseSecond.Wait();
            }
        };
        _handler.DisposeStartedForTest = () =>
        {
            disposeStarted.Set();
            releaseDispose.Wait();
        };

        // LongRunning, not Task.Run: this test measures the handler's OWN concurrency ordering, so
        // its actors must not queue behind the shared thread pool the rest of the suite starves.
        // The recorded flake was exactly that — a queued Task.Run that never got scheduled, a
        // timed-out 3s wait, and an unwind that disposed the gates under the parked hooks.
        var first = RunOffPool(() => DispatchWatchOnlyAsync(client, requestId: 2));
        try
        {
            Assert.True(firstInstalled.Wait(signalBudget), "first watch did not install");

            var dispose = RunOffPool(_handler.Dispose);
            Assert.True(disposeStarted.Wait(signalBudget), "dispose did not start");

            var second = RunOffPool(() => DispatchWatchOnlyAsync(client, requestId: 3));
            Assert.True(secondInstalled.Wait(signalBudget), "second watch did not install");

            // The first request observes shutdown after a newer re-watch displaced it. Its
            // conditional removal must leave that newer registration intact.
            releaseFirst.Set();
            await first;
            Assert.Equal(1, _handler.WatchCount);

            // The newer request then removes its own exact registration; the paused Dispose sweep
            // has nothing left to clean up.
            releaseSecond.Set();
            await second;
            Assert.Equal(0, _handler.WatchCount);

            releaseDispose.Set();
            await dispose;
            Assert.Equal(0, _handler.WatchCount);
        }
        finally
        {
            // Never leave a hook parked if an assert above unwound.
            releaseFirst.Set();
            releaseSecond.Set();
            releaseDispose.Set();
            _handler.WatchInstalledForTest = null;
            _handler.DisposeStartedForTest = null;
        }
    }

    /// <summary>
    /// The watch's native half (Directory.Exists + the watcher's construction) runs under the
    /// 30s list/stat deadline, and disconnect cleanup runs after a 5s drain — so cleanup can walk
    /// this client's watches before the install lands. The install re-checked only server-wide
    /// shutdown, and the watch then lived (an inotify instance, a timer, a dead client's
    /// notifications) until the daemon exited. Cleanup is modelled here as having already started
    /// and walked, which is exactly the state such a late install finds.
    /// </summary>
    [Fact]
    public async Task Watch_InstalledAfterItsClientsDisconnectCleanup_IsUndone()
    {
        var client = new CapturingClient();
        client.ServerClient.MarkDisconnectCleanupStarted();
        _handler.CleanupClient(client.Id);

        var installs = 0;
        _handler.WatchInstalledForTest = () => Interlocked.Increment(ref installs);
        try
        {
            await DispatchWatchOnlyAsync(client, requestId: 2).WaitAsync(TimeSpan.FromSeconds(30));
        }
        finally
        {
            _handler.WatchInstalledForTest = null;
        }

        // It reached the install (the race is real) and then took itself back out.
        Assert.Equal(1, Volatile.Read(ref installs));
        Assert.Equal(0, _handler.WatchCount);
    }

    /// <summary>
    /// Runs <paramref name="work"/> on a dedicated thread (TaskCreationOptions.LongRunning
    /// bypasses the thread pool). A test that orchestrates handler-internal ordering must not
    /// depend on the same pool the surrounding suite is contending for.
    /// </summary>
    private static Task RunOffPool(Func<Task> work) =>
        Task.Factory.StartNew(work, CancellationToken.None,
            TaskCreationOptions.LongRunning, TaskScheduler.Default).Unwrap();

    private static Task RunOffPool(Action work) =>
        Task.Factory.StartNew(work, CancellationToken.None,
            TaskCreationOptions.LongRunning, TaskScheduler.Default);

    // --- sad paths --------------------------------------------------------------

    [Fact]
    public async Task Watch_WatchedDirectoryDeleted_HandlerSurvives()
    {
        var sub = Directory.CreateDirectory(Path.Combine(_root, "vanishing")).FullName;
        var client = new CapturingClient();
        var ack = await WatchAsync(client, sub);
        Assert.True(ack.GetProperty("watching").GetBoolean());

        // Deleting the watched directory faults its FileSystemWatcher (the OnError/resync path). The
        // handler must not crash and must stay usable for other watches.
        Directory.Delete(sub, recursive: true);
        await SettleAsync(client);

        // Proof of health: a fresh watch on the surviving root still registers and delivers events.
        var client2 = new CapturingClient();
        var ack2 = await WatchAsync(client2, _root);
        Assert.True(ack2.GetProperty("watching").GetBoolean());

        File.WriteAllText(Path.Combine(_root, "alive.txt"), "1");
        var evt = await client2.WaitForEventAsync(
            e => e.Path.EndsWith("alive.txt", StringComparison.Ordinal));
        Assert.NotNull(evt);
    }

    [Fact]
    public async Task Watch_NotificationWriteToDeadClient_StillDeliversToLiveClient()
    {
        // Two clients watch the same directory; one dies with its watch still registered.
        var dead = new CapturingClient();
        var live = new CapturingClient();
        await WatchAsync(dead, _root);
        await WatchAsync(live, _root);

        await dead.ServerClient.DisposeAsync(); // socket gone, watch not yet cleaned up

        // Each client has its own WatchRegistration, so the change fires both. The point here is the
        // dead watcher's Timer→Flush→WriteLineAsync on a disposed client: it must be swallowed (the
        // guard returns instead of throwing out of the timer callback), leaving the handler healthy —
        // proven by the live client still receiving its own notification.
        File.WriteAllText(Path.Combine(_root, "fanout.txt"), "1");
        // 10s, not the 3s default: two registrations fire, one of them into a dead client, and
        // under a loaded parallel run the live delivery alone exceeded 3s (5 recorded failures;
        // no product defect — the event always arrived, just late).
        var evt = await live.WaitForEventAsync(
            e => e.Path.EndsWith("fanout.txt", StringComparison.Ordinal), TimeSpan.FromSeconds(10));
        Assert.NotNull(evt);

        _handler.CleanupClient(dead.Id); // tidy the orphaned watch
    }

    [SkippableFact]
    public async Task List_PermissionDeniedDirectory_ReturnsEmptyWithoutThrowing()
    {
        // Removing all permissions is Unix-only semantics (Windows ACLs don't map to UnixFileMode).
        Skip.IfNot(OperatingSystem.IsLinux() || OperatingSystem.IsMacOS(),
            "UnixFileMode.None permission semantics are Unix-only");
        // root bypasses mode bits entirely, so chmod 000 does not deny it — the assertion would
        // false-fail on the root user common in Docker/CI containers.
        Skip.If(geteuid() == 0, "chmod 000 does not deny the root user");

        var locked = Directory.CreateDirectory(Path.Combine(_root, "locked")).FullName;
        File.WriteAllText(Path.Combine(locked, "secret.txt"), "x");
        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(locked, UnixFileMode.None); // no r/w/x for anyone

        try
        {
            // Descend catches UnauthorizedAccessException and yields a partial (here empty) listing
            // rather than throwing — the list must degrade gracefully, not fault the connection.
            var result = await ResultAsync(client: new CapturingClient(), "filetree.list",
                new { path = locked, depth = 1 });
            Assert.Equal(0, result.GetProperty("entries").GetArrayLength());
            Assert.False(result.GetProperty("truncated").GetBoolean());
        }
        finally
        {
            // Restore perms so cleanup can delete it.
            if (!OperatingSystem.IsWindows())
                File.SetUnixFileMode(locked, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
    }

    // --- harness ----------------------------------------------------------------

    private Task<JsonElement> WatchAsync(CapturingClient client, string path) =>
        ResultAsync(client, "filetree.watch", new { path });

    private Task<JsonElement> UnwatchAsync(CapturingClient client, string path) =>
        ResultAsync(client, "filetree.unwatch", new { path });

    private Task DispatchWatchOnlyAsync(CapturingClient client, int requestId)
    {
        var request = JsonRpcProtocol.TryParseRequest(
            JsonRpcProtocol.SerializeRequest(requestId, "filetree.watch", new { path = _root }))!;
        return _handler.HandleAsync("filetree.watch", client.ServerClient, request, CancellationToken.None);
    }

    private async Task<JsonElement> ResultAsync(CapturingClient client, string method, object parameters)
    {
        var response = await DispatchAsync(client, method, parameters);
        Assert.False(response.TryGetProperty("error", out _), $"Unexpected error for {method}");
        return response.GetProperty("result");
    }

    private async Task<JsonElement> DispatchAsync(CapturingClient client, string method, object parameters)
    {
        var request = JsonRpcProtocol.TryParseRequest(
            JsonRpcProtocol.SerializeRequest(1, method, parameters))!;
        await _handler.HandleAsync(method, client.ServerClient, request, CancellationToken.None);
        return client.TakeResponse();
    }

    /// <summary>
    /// Lets the debounce window flush and any in-flight FS events drain, by polling until the
    /// captured event count holds steady for longer than a debounce window (so a pending flush has
    /// definitely fired), or a hard deadline elapses. Replaces a fixed 600ms sleep: it returns as
    /// soon as things are quiet (usually well under 600ms) yet waits longer under load, so it is both
    /// faster and less flaky than the sleep it replaces.
    /// </summary>
    private static async Task SettleAsync(CapturingClient client)
    {
        // The count must stay unchanged for at least this long to count as "settled" — a debounce
        // window plus slack for FileSystemWatcher's own delivery latency.
        var quietFor = TimeSpan.FromMilliseconds(FileTreeRpcHandler.DebounceMs + 150);
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(5);

        var last = client.EventCount;
        var lastChange = DateTime.UtcNow;
        while (DateTime.UtcNow < deadline)
        {
            await Task.Delay(25);
            var now = client.EventCount;
            if (now != last)
            {
                last = now;
                lastChange = DateTime.UtcNow;
            }
            else if (DateTime.UtcNow - lastChange >= quietFor)
            {
                return;
            }
        }
    }
}

/// <summary>
/// A <see cref="ServerClient"/> whose write side is captured into a thread-safe in-memory buffer
/// that the test polls (no background reader thread, so nothing blocks or leaks a thread-pool
/// thread). The buffer is parsed on demand into JSON-RPC responses (those carrying an <c>id</c>)
/// and streamed <c>filetree.event</c> notifications, tracked separately so a test can await
/// pushed events independently of the watch/unwatch acks.
/// </summary>
internal sealed class CapturingClient
{
    private readonly CaptureStream _capture = new();
    private int _responseCursor;

    public ServerClient ServerClient { get; }
    public string Id => ServerClient.Id;

    public CapturingClient()
    {
        var writer = new StreamWriter(_capture, new UTF8Encoding(false), leaveOpen: true) { AutoFlush = true };
        var readerForServer = new StreamReader(new MemoryStream());
        ServerClient = new ServerClient(readerForServer, writer);
    }

    private List<JsonElement> ParseLines()
    {
        var text = _capture.Snapshot();
        var messages = new List<JsonElement>();
        foreach (var line in text.Split('\n'))
        {
            if (string.IsNullOrWhiteSpace(line)) continue;
            try
            {
                using var doc = JsonDocument.Parse(line);
                messages.Add(doc.RootElement.Clone());
            }
            catch (JsonException) { /* partial trailing line not yet flushed */ }
        }
        return messages;
    }

    private List<(string Path, string ChangeType, string? OldPath)> Events()
    {
        var events = new List<(string, string, string?)>();
        foreach (var m in ParseLines())
        {
            if (m.TryGetProperty("method", out var method)
                && method.GetString() == "filetree.event"
                && m.TryGetProperty("params", out var p))
            {
                events.Add((
                    p.GetProperty("path").GetString()!,
                    p.GetProperty("changeType").GetString()!,
                    p.TryGetProperty("oldPath", out var op) ? op.GetString() : null));
            }
        }
        return events;
    }

    /// <summary>Returns the next not-yet-consumed JSON-RPC response (one with an <c>id</c>).</summary>
    public JsonElement TakeResponse()
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(3);
        while (DateTime.UtcNow < deadline)
        {
            var responses = ParseLines().Where(m => m.TryGetProperty("id", out _)).ToList();
            if (responses.Count > _responseCursor)
                return responses[_responseCursor++];
            Thread.Sleep(10);
        }
        throw new TimeoutException("No JSON-RPC response captured within timeout.");
    }

    public int EventCount => Events().Count;

    /// <summary>Count of captured <c>filetree.event</c> notifications matching <paramref name="match"/>.</summary>
    public int CountEvents(Func<(string Path, string ChangeType, string? OldPath), bool> match) =>
        Events().Count(match);

    /// <summary>
    /// Polls for a captured <c>filetree.event</c> matching <paramref name="match"/>, for
    /// <paramref name="budget"/> (default 3s). A test whose event must cross a watcher and a
    /// debounce timer on a loaded machine passes a wider budget rather than widening everyone's.
    /// </summary>
    public async Task<(string Path, string ChangeType, string? OldPath)?> WaitForEventAsync(
        Func<(string Path, string ChangeType, string? OldPath), bool> match, TimeSpan? budget = null)
    {
        var deadline = DateTime.UtcNow + (budget ?? TimeSpan.FromSeconds(3));
        while (DateTime.UtcNow < deadline)
        {
            foreach (var e in Events())
                if (match(e)) return e;
            await Task.Delay(25);
        }
        return null;
    }
}

/// <summary>
/// A write-only in-memory stream that accumulates everything written under a lock and hands back
/// a UTF-8 snapshot on demand. Reads are unsupported — the test inspects via <see cref="Snapshot"/>
/// rather than a <see cref="StreamReader"/>, so there is no blocking reader to starve the pool.
/// </summary>
internal sealed class CaptureStream : Stream
{
    private readonly object _gate = new();
    private readonly MemoryStream _buffer = new();

    public string Snapshot()
    {
        lock (_gate)
        {
            return Encoding.UTF8.GetString(_buffer.GetBuffer(), 0, (int)_buffer.Length);
        }
    }

    public override bool CanRead => false;
    public override bool CanSeek => false;
    public override bool CanWrite => true;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
    public override void Flush() { }

    public override void Write(byte[] buffer, int offset, int count)
    {
        lock (_gate) { _buffer.Write(buffer, offset, count); }
    }

    public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
}
