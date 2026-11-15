using System.Text;
using BeagleTerm.SessionServer;
using Xunit;

namespace BeagleTerm.Tests.Sessions;

/// <summary>
/// The durable half of the tmux contract: what a daemon writes so the NEXT daemon can hand back
/// what this one did. The store is line-oriented, bounded, and best effort; these pin the parts
/// that are easy to get subtly wrong — the header round trip, the per-file cap compacting to the
/// newer half, key hashing (a client id is never a path component), retention, and deletion.
/// </summary>
public sealed class TranscriptStoreTests : IAsyncLifetime
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "beagleterm-tests", "transcripts-" + Guid.NewGuid().ToString("N"));
    private TranscriptStore _store = null!;

    public Task InitializeAsync()
    {
        _store = new TranscriptStore(_root, maxFileBytes: 4096);
        return Task.CompletedTask;
    }

    public async Task DisposeAsync()
    {
        await _store.DisposeAsync();
        try { Directory.Delete(_root, recursive: true); } catch { }
    }

    [Fact]
    public async Task BeginAppendLoad_RoundTripsHeaderAndLinesInOrder()
    {
        _store.Begin("acp", "s1", new TranscriptHeader { Command = "opencode", Cwd = "/w", DaemonInstanceId = "d-1" });
        _store.Append("acp", "s1", "{\"n\":1}");
        _store.Append("acp", "s1", "{\"n\":2}");

        var t = await _store.LoadAsync("acp", "s1");

        Assert.NotNull(t);
        Assert.Equal("acp", t!.Header.Kind);
        Assert.Equal("s1", t.Header.Key);
        Assert.Equal("opencode", t.Header.Command);
        Assert.Equal("d-1", t.Header.DaemonInstanceId);
        Assert.Equal(new[] { "{\"n\":1}", "{\"n\":2}" }, t.Lines);
    }

    /// <summary>
    /// A pipes process's ring now holds raw bytes, so the transcript line is encoded straight from
    /// the read buffer. The file must be byte-for-byte what the base64-string append wrote, so a
    /// transcript from an older daemon and one from this daemon replay the same way.
    /// </summary>
    [Fact]
    public async Task AppendBase64_WritesTheSameFileAsAppendingTheBase64String()
    {
        var chunks = new[]
        {
            Enumerable.Range(0, 256).Select(i => (byte)i).ToArray(),
            Encoding.UTF8.GetBytes("{\"type\":\"result\"}\n"),
            new byte[] { 0xFF },
        };
        var header = new TranscriptHeader { Command = "claude", DaemonInstanceId = "d-1", Created = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc) };
        _store.Begin("pipes", "old", header);
        _store.Begin("pipes", "new", header);
        foreach (var c in chunks)
        {
            _store.Append("pipes", "old", Convert.ToBase64String(c));
            _store.AppendBase64("pipes", "new", c);
        }
        await _store.FlushAsync();

        var oldLines = File.ReadAllLines(_store.PathFor("pipes", "old")).Skip(1).ToArray();
        var newLines = File.ReadAllLines(_store.PathFor("pipes", "new")).Skip(1).ToArray();
        Assert.Equal(chunks.Length, newLines.Length);
        Assert.Equal(oldLines, newLines);
        var oldBytes = File.ReadAllBytes(_store.PathFor("pipes", "old"));
        var newBytes = File.ReadAllBytes(_store.PathFor("pipes", "new"));
        Assert.Equal(oldBytes.AsSpan(Array.IndexOf(oldBytes, (byte)'\n')).ToArray(),
            newBytes.AsSpan(Array.IndexOf(newBytes, (byte)'\n')).ToArray());

        var loaded = await _store.LoadAsync("pipes", "new");
        Assert.NotNull(loaded);
        Assert.Equal(chunks, loaded!.Lines.Select(Convert.FromBase64String).ToArray());
    }

    /// <summary>
    /// A control that fails on disk used to be logged and forgotten, so the next flush succeeded
    /// and a caller dropped its retryable state while the transcript was still there. The flush
    /// now carries the failure, once.
    /// </summary>
    [Fact]
    public async Task Flush_ReportsAControlThatFailedSinceTheLastFlush()
    {
        // A directory where the reset's temp file must go makes the write fail on every platform.
        Directory.CreateDirectory(_store.PathFor("acp", "blocked") + ".tmp");

        _store.Begin("acp", "blocked", new TranscriptHeader());

        await Assert.ThrowsAnyAsync<Exception>(() => _store.FlushAsync());
        await _store.FlushAsync(); // reported once; a later flush is about later writes
    }

    [SkippableFact]
    public async Task DeleteAsync_FaultsWhileTheFileIsLocked_AndSucceedsOnRetry()
    {
        Skip.IfNot(OperatingSystem.IsWindows(), "only Windows refuses to delete an open file");
        _store.Begin("pipes", "locked", new TranscriptHeader());
        await _store.FlushAsync();
        var path = _store.PathFor("pipes", "locked");

        using (File.Open(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            await Assert.ThrowsAnyAsync<IOException>(() => _store.DeleteAsync("pipes", "locked"));
            Assert.True(File.Exists(path));
            await Assert.ThrowsAnyAsync<IOException>(() => _store.FlushAsync());
        }

        await _store.DeleteAsync("pipes", "locked");
        Assert.False(File.Exists(path));
    }

    /// <summary>
    /// Absence is success, including when the kind's directory was never created — File.Delete
    /// throws for a missing directory, and that must not turn "nothing to delete" into a fault.
    /// </summary>
    [Fact]
    public async Task DeleteAsync_NeverBegun_SucceedsAndLeavesFlushGreen()
    {
        await _store.DeleteAsync("never-a-kind", "never").WaitAsync(TimeSpan.FromSeconds(5));
        await _store.FlushAsync().WaitAsync(TimeSpan.FromSeconds(5));
    }

    /// <summary>
    /// File.Exists answers false when the file cannot be reached, so a delete guarded by it was
    /// acknowledged while the transcript stayed on disk.
    /// </summary>
    [SkippableFact]
    public async Task DeleteAsync_FaultsWhenTheFileCannotBeReached_RatherThanReportingItGone()
    {
        Skip.If(OperatingSystem.IsWindows(), "needs a directory mode that hides its entries");
        Skip.If(Environment.UserName == "root", "root ignores directory permissions");
        _store.Begin("pipes", "hidden", new TranscriptHeader());
        await _store.FlushAsync();
        var path = _store.PathFor("pipes", "hidden");
        var dir = Path.GetDirectoryName(path)!;
        var mode = File.GetUnixFileMode(dir);

        File.SetUnixFileMode(dir, UnixFileMode.None);
        try
        {
            await Assert.ThrowsAnyAsync<Exception>(
                () => _store.DeleteAsync("pipes", "hidden").WaitAsync(TimeSpan.FromSeconds(5)));
        }
        finally
        {
            File.SetUnixFileMode(dir, mode);
        }

        Assert.True(File.Exists(path));
        await Assert.ThrowsAnyAsync<Exception>(() => _store.FlushAsync().WaitAsync(TimeSpan.FromSeconds(5)));
        await _store.DeleteAsync("pipes", "hidden").WaitAsync(TimeSpan.FromSeconds(5));
        Assert.False(File.Exists(path));
    }

    [Fact]
    public async Task Load_UnknownKey_IsNull()
    {
        Assert.Null(await _store.LoadAsync("acp", "never"));
    }

    [Fact]
    public async Task Load_MissingFileInExistingDirectory_IsNull()
    {
        _store.Begin("acp", "existing", new TranscriptHeader());
        await _store.FlushAsync();

        Assert.Null(await _store.LoadAsync("acp", "missing"));
    }

    [Fact]
    public void LoadAll_MissingDirectory_IsEmpty()
    {
        Assert.Empty(_store.LoadAll("acp"));
    }

    [Fact]
    public async Task SaturatedQueue_CountsDroppedAppends_RejectsControls_AndPreservesOrder()
    {
        var root = Path.Combine(_root, "saturated");
        await using (var seed = new TranscriptStore(root))
            seed.Begin("console", "k", new TranscriptHeader());
        await using var store = new TranscriptStore(root, queueCapacity: 1);
        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        store.UpdateHeader("console", "k", header =>
        {
            entered.Set();
            if (!release.Wait(TimeSpan.FromSeconds(10))) throw new TimeoutException();
            return header;
        });
        try
        {
            Assert.True(entered.Wait(TimeSpan.FromSeconds(5)));
            store.Append("console", "k", "accepted");
            store.Append("console", "k", "dropped");
            Assert.Equal(1, store.DroppedWrites);
            await Assert.ThrowsAsync<InvalidOperationException>(() => store.FlushAsync().WaitAsync(TimeSpan.FromSeconds(2)));
            await Assert.ThrowsAsync<InvalidOperationException>(() => store.LoadAsync("console", "k"));
            Assert.Throws<InvalidOperationException>(() => store.LoadAll("console"));
            Assert.Throws<InvalidOperationException>(() => store.Delete("console", "k"));
            Assert.Throws<InvalidOperationException>(() => store.Reset("console", "k", new TranscriptHeader(), ["replacement"]));
            Assert.Throws<InvalidOperationException>(() => store.Begin("console", "k", new TranscriptHeader()));
            Assert.Throws<InvalidOperationException>(() => store.UpdateHeader("console", "k", h => h));
            Assert.Equal(1, store.DroppedWrites);
        }
        finally { release.Set(); }

        await store.DisposeAsync();
        await using var reader = new TranscriptStore(store.Root);
        Assert.Equal(new[] { "accepted" }, (await reader.LoadAsync("console", "k"))!.Lines);
        reader.Delete("console", "k");
        reader.Append("console", "k", "late");
        Assert.Null(await reader.LoadAsync("console", "k"));
    }

    [Fact]
    public async Task LoadAsync_ObservesItsQueuePosition_BeforeLaterAppendAndDelete()
    {
        _store.Begin("console", "k", new TranscriptHeader());
        _store.Append("console", "k", "before");
        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        _store.UpdateHeader("console", "k", header =>
        {
            entered.Set();
            if (!release.Wait(TimeSpan.FromSeconds(10))) throw new TimeoutException();
            return header;
        });
        Task<RecoveredTranscript?> before;
        Task<RecoveredTranscript?> after;
        Task<RecoveredTranscript?> deleted;
        try
        {
            Assert.True(entered.Wait(TimeSpan.FromSeconds(5)));
            before = _store.LoadAsync("console", "k");
            _store.Append("console", "k", "after");
            after = _store.LoadAsync("console", "k");
            _store.Delete("console", "k");
            deleted = _store.LoadAsync("console", "k");
        }
        finally { release.Set(); }

        Assert.Equal(new[] { "before" }, (await before.WaitAsync(TimeSpan.FromSeconds(5)))!.Lines);
        Assert.Equal(new[] { "before", "after" }, (await after.WaitAsync(TimeSpan.FromSeconds(5)))!.Lines);
        Assert.Null(await deleted.WaitAsync(TimeSpan.FromSeconds(5)));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task QueuedRead_FailureReachesCaller_AndWriterContinues(bool loadAll)
    {
        var fail = true;
        await using var store = new TranscriptStore(Path.Combine(_root, "read-failure"), openRead: path =>
        {
            if (fail) throw new IOException("Read failed");
            return File.OpenRead(path);
        });
        store.Begin("acp", "k", new TranscriptHeader());
        store.Append("acp", "k", "before");

        if (loadAll)
            Assert.Empty(store.LoadAll("acp")); // skipped and logged, never thrown: daemon start
        else
            await Assert.ThrowsAsync<IOException>(() => store.LoadAsync("acp", "k").WaitAsync(TimeSpan.FromSeconds(5)));

        fail = false;
        store.Append("acp", "k", "after");
        var recovered = loadAll
            ? Assert.Single(store.LoadAll("acp"))
            : await store.LoadAsync("acp", "k").WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(new[] { "before", "after" }, recovered!.Lines);
    }

    [Fact]
    public async Task LoadAll_SkipsAnUnreadableFile_AndReturnsTheRest()
    {
        // LoadAll runs in the agent handlers' constructors. One unreadable file used to throw out
        // of it and stop the daemon starting at all.
        var root = Path.Combine(_root, "skip-unreadable");
        string? badPath = null;
        await using var store = new TranscriptStore(root, openRead: path =>
        {
            if (path == badPath) throw new UnauthorizedAccessException("denied");
            return File.OpenRead(path);
        });
        badPath = store.PathFor("acp", "bad");
        store.Begin("acp", "good", new TranscriptHeader());
        store.Append("acp", "good", "kept");
        store.Begin("acp", "bad", new TranscriptHeader());
        await store.FlushAsync();

        var all = store.LoadAll("acp");

        var only = Assert.Single(all);
        Assert.Equal("good", only.Header.Key);
        Assert.True(File.Exists(badPath), "a failed read is not evidence the transcript is gone");
    }

    [Fact]
    public async Task LoadAll_Timeout_ReturnsWhatWasReadSoFar()
    {
        var root = Path.Combine(_root, "timeout-partial");
        using var release = new ManualResetEventSlim();
        var opens = 0;
        var armed = false;
        await using var store = new TranscriptStore(root, openRead: path =>
        {
            // The SECOND file opened blocks, whichever it is, so exactly one is read in time.
            if (Volatile.Read(ref armed) && Interlocked.Increment(ref opens) == 2)
                release.Wait(TimeSpan.FromSeconds(10));
            return File.OpenRead(path);
        });
        store.Begin("acp", "a", new TranscriptHeader());
        store.Begin("acp", "b", new TranscriptHeader());
        await store.FlushAsync();
        Volatile.Write(ref armed, true);

        try
        {
            var partial = store.LoadAll("acp", TimeSpan.FromMilliseconds(300));
            Assert.Single(partial);
        }
        finally { release.Set(); }

        await store.FlushAsync().WaitAsync(TimeSpan.FromSeconds(10));
    }

    [Fact]
    public async Task SizeCache_IsBounded()
    {
        await using var store = new TranscriptStore(Path.Combine(_root, "size-cache"), maxTrackedSizes: 8);
        for (var i = 0; i < 50; i++)
        {
            store.Begin("pipes", $"p{i}", new TranscriptHeader());
            store.Append("pipes", $"p{i}", "line");
        }
        await store.FlushAsync();
        Assert.InRange(store.TrackedSizeCount, 1, 8);

        // Dropping the cache loses nothing: appends to an evicted key re-derive its size from disk.
        store.Append("pipes", "p0", "after-eviction");
        Assert.Equal(new[] { "line", "after-eviction" }, (await store.LoadAsync("pipes", "p0"))!.Lines);
    }

    [Fact]
    public async Task Delete_ForgetsTheCachedSize()
    {
        await using var store = new TranscriptStore(Path.Combine(_root, "size-delete"));
        store.Begin("pipes", "p", new TranscriptHeader());
        await store.FlushAsync();
        Assert.Equal(1, store.TrackedSizeCount);
        store.Delete("pipes", "p");
        await store.FlushAsync();
        Assert.Equal(0, store.TrackedSizeCount);
    }

    [Fact]
    public async Task LoadAll_HoldsWriterUntilSnapshotIsComplete()
    {
        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        await using var store = new TranscriptStore(Path.Combine(_root, "read-all"), openRead: path =>
        {
            entered.Set();
            if (!release.Wait(TimeSpan.FromSeconds(10))) throw new TimeoutException();
            return File.OpenRead(path);
        });
        store.Begin("acp", "k", new TranscriptHeader());
        store.Append("acp", "k", "before");
        var snapshot = Task.Run(() => store.LoadAll("acp"));
        Task flushed;
        try
        {
            Assert.True(entered.Wait(TimeSpan.FromSeconds(5)));
            store.Append("acp", "k", "after");
            flushed = store.FlushAsync();
            Assert.False(flushed.IsCompleted);
        }
        finally { release.Set(); }

        Assert.Equal(new[] { "before" }, Assert.Single(await snapshot).Lines);
        await flushed.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(new[] { "before", "after" }, Assert.Single(store.LoadAll("acp")).Lines);
    }

    [Fact]
    public async Task AppendWithoutBegin_IsDropped_NotResurrected()
    {
        // A deleted transcript must stay deleted: a late append from the process that owned it
        // must not recreate a headerless file the reader would then reject anyway.
        _store.Begin("pipes", "p1", new TranscriptHeader());
        _store.Delete("pipes", "p1");
        _store.Append("pipes", "p1", "late");

        Assert.Null(await _store.LoadAsync("pipes", "p1"));
    }

    [Fact]
    public async Task SaturatedControls_KeepJournalStateUntilAccepted()
    {
        await using var store = new TranscriptStore(Path.Combine(_root, "journal"), queueCapacity: 2);
        var journal = new AgentSessionJournal("acp", store);
        var entry = journal.Register("s", "client", "agent", null);
        await store.FlushAsync();
        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        store.UpdateHeader("acp", "s", header =>
        {
            entered.Set();
            if (!release.Wait(TimeSpan.FromSeconds(10))) throw new TimeoutException();
            return header;
        });
        try
        {
            Assert.True(entered.Wait(TimeSpan.FromSeconds(5)));
            store.Append("acp", "s", "one");
            store.Append("acp", "s", "two");
            await Assert.ThrowsAsync<InvalidOperationException>(() => journal.ForgetAsync("s"));
            Assert.True(journal.TryGet("s", out var retained));
            Assert.Same(entry, retained);
            var reserved = journal.ReserveCreate("r", "client", "agent", null, out _)!;
            Assert.Throws<InvalidOperationException>(() => journal.CommitCreate(reserved, "provider-id"));
            Assert.Null(reserved.AgentSessionId);
            Assert.Throws<InvalidOperationException>(() => journal.Register("new", "client", "agent", null));
            Assert.False(journal.TryGet("new", out _));
            journal.MarkExited("s");
            Assert.Equal(0, journal.PruneExited(DateTime.UtcNow.AddMinutes(1)));
            Assert.True(journal.TryGet("s", out _));
            Assert.Throws<InvalidOperationException>(() => store.LoadAll("acp"));
        }
        finally { release.Set(); }
    }

    [Fact]
    public async Task OverflowingTheCap_CompactsToTheNewerHalf()
    {
        _store.Begin("console", "k", new TranscriptHeader());
        // ~100 bytes each against a 4 KB cap: the file cannot hold them all.
        for (var i = 0; i < 200; i++)
            _store.Append("console", "k", $"{{\"i\":{i},\"pad\":\"{new string('x', 80)}\"}}");

        var t = await _store.LoadAsync("console", "k");

        Assert.NotNull(t);
        Assert.True(t!.Lines.Count < 200, "the cap did not evict anything");
        Assert.True(t.Lines.Count > 0);
        // The NEWEST survive, oldest go first — the same policy as every ring in the daemon.
        Assert.Contains("\"i\":199,", t.Lines[^1]);
        Assert.DoesNotContain(t.Lines, l => l.Contains("\"i\":0,"));
        Assert.True(new FileInfo(_store.PathFor("console", "k")).Length <= 4096 + 200,
            "file is not bounded by the cap");
    }

    /// <summary>
    /// A pipes transcript's lines are base64 CHUNKS of a line protocol, so compacting to the newer
    /// half cuts wherever a read happened to end. What survives must begin on a protocol line, or
    /// a chat recovered after a restart opens with a line no parser can read.
    /// </summary>
    [Fact]
    public async Task PipesCompaction_KeptStreamBeginsOnAProtocolLineBoundary()
    {
        static string B64(string s) => Convert.ToBase64String(Encoding.UTF8.GetBytes(s));

        _store.Begin("pipes", "p", new TranscriptHeader());
        // Every protocol line straddles two chunks, so no chunk boundary is a line boundary.
        for (var i = 0; i < 200; i++)
        {
            _store.Append("pipes", "p", B64($"{{\"i\":{i},\"pad\":\"{new string('x', 30)}"));
            _store.Append("pipes", "p", B64($"{new string('y', 30)}\"}}\n"));
        }

        var t = await _store.LoadAsync("pipes", "p");

        Assert.NotNull(t);
        Assert.True(t!.Lines.Count < 400, "the cap did not evict anything");
        var stream = string.Concat(t.Lines.Select(l => Encoding.UTF8.GetString(Convert.FromBase64String(l))));
        Assert.StartsWith("{\"i\":", stream);
        Assert.EndsWith("\"i\":199,\"pad\":\"" + new string('x', 30) + new string('y', 30) + "\"}\n", stream);
        foreach (var line in stream.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            using var _ = System.Text.Json.JsonDocument.Parse(line);
        }
    }

    [Fact]
    public async Task Reset_ReplacesEverything()
    {
        _store.Begin("console", "k", new TranscriptHeader { DaemonInstanceId = "old" });
        _store.Append("console", "k", "a");
        _store.Reset("console", "k", new TranscriptHeader { DaemonInstanceId = "new" }, ["b", "c"]);

        var t = await _store.LoadAsync("console", "k");

        Assert.Equal("new", t!.Header.DaemonInstanceId);
        Assert.Equal(new[] { "b", "c" }, t.Lines);
    }

    [Fact]
    public void Keys_AreHashed_NeverPathComponents()
    {
        // A client-supplied id is never trusted as a file name. Both must resolve INSIDE the kind
        // directory, and they must not collide.
        var evil = _store.PathFor("acp", "../../../etc/passwd");
        var plain = _store.PathFor("acp", "s1");

        Assert.StartsWith(Path.Combine(_root, "acp"), evil);
        Assert.StartsWith(Path.Combine(_root, "acp"), plain);
        Assert.NotEqual(evil, plain);
        Assert.DoesNotContain("..", Path.GetFileName(evil));
        Assert.Throws<ArgumentException>(() => _store.PathFor("../x", "s1"));
    }

    [Fact]
    public async Task LinesWithEmbeddedNewlines_SurviveTheLineFraming()
    {
        _store.Begin("acp", "s", new TranscriptHeader());
        _store.Append("acp", "s", "one\ntwo\r\nthree");
        _store.Append("acp", "s", "four");

        var t = await _store.LoadAsync("acp", "s");

        Assert.Equal(new[] { "one\ntwo\r\nthree", "four" }, t!.Lines);
    }

    [Fact]
    public async Task LoadAll_ReturnsEveryTranscriptOfAKind_OldestFirst()
    {
        _store.Begin("copilot", "b", new TranscriptHeader { Created = new DateTime(2026, 1, 2, 0, 0, 0, DateTimeKind.Utc) });
        _store.Begin("copilot", "a", new TranscriptHeader { Created = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc) });
        _store.Begin("acp", "other", new TranscriptHeader());
        await _store.FlushAsync();

        var all = _store.LoadAll("copilot");

        Assert.Equal(new[] { "a", "b" }, all.Select(t => t.Header.Key));
    }

    [Fact]
    public async Task SweepStale_DeletesOnlyFilesOlderThanRetention()
    {
        _store.Begin("acp", "old", new TranscriptHeader());
        _store.Begin("acp", "fresh", new TranscriptHeader());
        await _store.FlushAsync();
        File.SetLastWriteTimeUtc(_store.PathFor("acp", "old"), DateTime.UtcNow - TranscriptStore.Retention - TimeSpan.FromDays(1));

        var swept = _store.SweepStale();

        Assert.Equal(1, swept);
        Assert.Null(await _store.LoadAsync("acp", "old"));
        Assert.NotNull(await _store.LoadAsync("acp", "fresh"));
    }

    [Fact]
    public async Task ForeignFile_IsNotATranscript()
    {
        var dir = Path.Combine(_root, "acp");
        Directory.CreateDirectory(dir);
        var path = _store.PathFor("acp", "x");
        await File.WriteAllTextAsync(path, "not json\nmore\n", Encoding.UTF8);

        Assert.Null(await _store.LoadAsync("acp", "x"));
    }
}
