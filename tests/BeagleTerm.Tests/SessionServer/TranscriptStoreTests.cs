using System.Text;
using BeagleTerm.SessionServer;
using BeagleTerm.SessionServer.PtyHost;
using Xunit;
using BeagleTerm.Tests.Helpers;

namespace BeagleTerm.Tests.Sessions;

/// <summary>
/// The durable half of the tmux contract: what a daemon writes so the NEXT daemon can hand back
/// what this one did. The store is line-oriented, bounded, and best effort; these pin the parts
/// that are easy to get subtly wrong — the header round trip, the per-file cap moving the older
/// half to an archive without losing a line, key hashing (a client id is never a path component),
/// no age-based deletion, and deletion taking the archive with it.
/// </summary>
public sealed class TranscriptStoreTests : IAsyncLifetime
{
    private readonly TestTempDir _temp = TestTempDir.Create("transcripts");
    private string _root => _temp.File("transcripts");
    private TranscriptStore _store = null!;

    public Task InitializeAsync()
    {
        _store = new TranscriptStore(_root, maxFileBytes: 4096);
        return Task.CompletedTask;
    }

    public async Task DisposeAsync()
    {
        await _store.DisposeAsync();
        _temp.Dispose();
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
    /// A mark says that the file has all output up to it. What a disk refused is said in front of the next one, and what it
    /// took of the refused record is not left there.
    /// </summary>
    [Fact]
    public async Task OutputTheDiskRefused_IsSaidToBeMissing_BeforeTheNextMark()
    {
        _store.Begin("pipes", "p1", new TranscriptHeader { Command = "claude" });
        _store.AppendBase64("pipes", "p1", "one\n"u8, PipeStreamMark.Of(4));
        await _store.FlushAsync();
        _store.AppendingForTests = _ => throw new IOException("There is not enough space on the disk");
        _store.AppendBase64("pipes", "p1", "two\n"u8, PipeStreamMark.Of(8));
        await _store.FlushAsync();
        _store.AppendingForTests = null;
        _store.AppendBase64("pipes", "p1", "three\n"u8, PipeStreamMark.Of(14));

        var lines = (await _store.LoadAsync("pipes", "p1"))!.Lines;
        Assert.Equal((lines.Count, 14L), PipeStreamMark.End(lines));
        string[] chunks = [.. lines.Where(l => !PipeStreamMark.Is(l)).Select(l => Encoding.UTF8.GetString(Convert.FromBase64String(l)))];
        Assert.Equal(["one\n", Encoding.UTF8.GetString(PipeStreamMark.Gap(4)), "three\n"], chunks);

        _store.AppendBase64("pipes", "p1", "four\n"u8, PipeStreamMark.Of(19)); // said once
        Assert.Equal(lines.Count + 2, (await _store.LoadAsync("pipes", "p1"))!.Lines.Count);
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
        await _store.DeleteAsync("never-a-kind", "never").WaitAsync(TestTimeouts.Hang);
        await _store.FlushAsync().WaitAsync(TestTimeouts.Hang);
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
                () => _store.DeleteAsync("pipes", "hidden").WaitAsync(TestTimeouts.Hang));
        }
        finally
        {
            File.SetUnixFileMode(dir, mode);
        }

        Assert.True(File.Exists(path));
        await Assert.ThrowsAnyAsync<Exception>(() => _store.FlushAsync().WaitAsync(TestTimeouts.Hang));
        await _store.DeleteAsync("pipes", "hidden").WaitAsync(TestTimeouts.Hang);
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
        Assert.Empty(_store.LoadAll("acp", TestTimeouts.Hang));
    }

    /// <summary>A line that begins with the character the store marks an escaped line with comes back whole.</summary>
    [Theory]
    [InlineData("\u0001plain")]
    [InlineData("\u0001a\\nb")]
    [InlineData("\u0001a\nb")]
    public async Task ALineThatBeginsWithTheEscapeMark_ComesBackAsItWas(string line)
    {
        _store.Begin("console", "marked", new TranscriptHeader());
        _store.Append("console", "marked", line);
        Assert.Equal([line], (await _store.LoadAsync("console", "marked"))!.Lines);
    }

    /// <summary>A line the store refuses leaves a hole in the replay: the log says so, and why.</summary>
    [Fact]
    public async Task ALineThatIsNotKept_IsSaidInTheLog()
    {
        var root = Path.Combine(_root, "says-so");
        await using var store = new TranscriptStore(root);
        store.Begin("console", "too-long", new TranscriptHeader());
        store.Append("console", "too-long", new string('x', TranscriptStore.MaxLineBytes + 1));
        Assert.Equal(1, store.DroppedWrites);
        ServerLog.Flush(TestTimeouts.Hang);
        var name = Path.GetFileNameWithoutExtension(store.PathFor("console", "too-long"));
        Assert.Contains($"transcript console/{name}: a line was not kept, it is over the size limit", ServerLog.ReadAllForTests());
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
            if (!release.Wait(TestTimeouts.Hang * 2)) throw new TimeoutException();
            return header;
        });
        try
        {
            Assert.True(entered.Wait(TestTimeouts.Hang));
            store.Append("console", "k", "accepted");
            store.Append("console", "k", "dropped");
            Assert.Equal(1, store.DroppedWrites);
            await Assert.ThrowsAsync<InvalidOperationException>(() => store.FlushAsync().WaitAsync(TestTimeouts.Hang));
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
            if (!release.Wait(TestTimeouts.Hang * 2)) throw new TimeoutException();
            return header;
        });
        Task<RecoveredTranscript?> before;
        Task<RecoveredTranscript?> after;
        Task<RecoveredTranscript?> deleted;
        try
        {
            Assert.True(entered.Wait(TestTimeouts.Hang));
            before = _store.LoadAsync("console", "k");
            _store.Append("console", "k", "after");
            after = _store.LoadAsync("console", "k");
            _store.Delete("console", "k");
            deleted = _store.LoadAsync("console", "k");
        }
        finally { release.Set(); }

        Assert.Equal(new[] { "before" }, (await before.WaitAsync(TestTimeouts.Hang))!.Lines);
        Assert.Equal(new[] { "before", "after" }, (await after.WaitAsync(TestTimeouts.Hang))!.Lines);
        Assert.Null(await deleted.WaitAsync(TestTimeouts.Hang));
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
            Assert.Empty(store.LoadAll("acp", TestTimeouts.Hang)); // skipped and logged, never thrown: daemon start
        else
            await Assert.ThrowsAsync<IOException>(() => store.LoadAsync("acp", "k").WaitAsync(TestTimeouts.Hang));

        fail = false;
        store.Append("acp", "k", "after");
        var recovered = loadAll
            ? Assert.Single(store.LoadAll("acp", TestTimeouts.Hang))
            : await store.LoadAsync("acp", "k").WaitAsync(TestTimeouts.Hang);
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

        var all = store.LoadAll("acp", TestTimeouts.Hang);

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
                release.Wait(TestTimeouts.Hang * 2);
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

        await store.FlushAsync().WaitAsync(TestTimeouts.Hang);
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
            if (!release.Wait(TestTimeouts.Hang * 2)) throw new TimeoutException();
            return File.OpenRead(path);
        });
        store.Begin("acp", "k", new TranscriptHeader());
        store.Append("acp", "k", "before");
        var snapshot = Task.Run(() => store.LoadAll("acp", TestTimeouts.Hang));
        Task flushed;
        try
        {
            Assert.True(entered.Wait(TestTimeouts.Hang));
            store.Append("acp", "k", "after");
            flushed = store.FlushAsync();
            Assert.False(flushed.IsCompleted);
        }
        finally { release.Set(); }

        Assert.Equal(new[] { "before" }, Assert.Single(await snapshot).Lines);
        await flushed.WaitAsync(TestTimeouts.Hang);
        Assert.Equal(new[] { "before", "after" }, Assert.Single(store.LoadAll("acp", TestTimeouts.Hang)).Lines);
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
            if (!release.Wait(TestTimeouts.Hang * 2)) throw new TimeoutException();
            return header;
        });
        try
        {
            Assert.True(entered.Wait(TestTimeouts.Hang));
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
            // The sweep no longer touches the store (it used to queue a delete, which this full
            // queue refused): it retires the live entry to a recovered one and keeps the file.
            Assert.Equal(1, journal.PruneExited(DateTime.UtcNow.AddMinutes(1)));
            Assert.True(journal.TryGet("s", out var swept));
            Assert.True(swept.Recovered);
            Assert.Throws<InvalidOperationException>(() => store.LoadAll("acp"));
        }
        finally { release.Set(); }
    }

    private static string Padded(int i) => $"{{\"i\":{i},\"pad\":\"{new string('x', 80)}\"}}";

    /// <summary>
    /// The cap bounds the LIVE file — what replay loads — and nothing else: overflow moves the
    /// older lines to the archive, the newest stay live, and archive + live is every line in order.
    /// </summary>
    [Fact]
    public async Task OverflowingTheCap_ArchivesOlderLines_KeepsNewer_LosesNothing()
    {
        _store.Begin("console", "k", new TranscriptHeader());
        // ~100 bytes each against a 4 KB cap: the live file cannot hold them all.
        for (var i = 0; i < 200; i++)
            _store.Append("console", "k", Padded(i));

        var live = await _store.LoadAsync("console", "k");
        var full = await _store.LoadAsync("console", "k", includeArchive: true);

        Assert.NotNull(live);
        Assert.True(live!.Lines.Count < 200, "the cap did not move anything out of the live file");
        Assert.True(live.Lines.Count > 0);
        Assert.Equal(Padded(199), live.Lines[^1]);
        Assert.Equal(0, live.ArchivedLineCount);
        Assert.True(new FileInfo(_store.PathFor("console", "k")).Length <= 4096,
            "live file is not bounded by the cap");

        Assert.Equal(Enumerable.Range(0, 200).Select(Padded), full!.Lines);
        Assert.Equal(200 - live.Lines.Count, full.ArchivedLineCount);
        Assert.True(File.Exists(TranscriptStore.ArchivePathOf(_store.PathFor("console", "k"))));
        Assert.Equal(0, _store.DroppedWrites);
    }

    /// <summary>
    /// An archive is never trimmed, and an archive-inclusive read loaded all of it into one string:
    /// any client's <c>process.transcript {includeArchive}</c> was an unbounded allocation. The
    /// read is streamed now and keeps the newest archive lines within its budget, saying it cut.
    /// </summary>
    [Fact]
    public async Task ArchiveInclusiveRead_IsBounded_KeepsTheNewest_AndSaysItCut()
    {
        var root = Path.Combine(_root, "bounded");
        await using var store = new TranscriptStore(root, maxFileBytes: 4096, maxArchiveReadBytes: 2000);
        store.Begin("pipes", "p", new TranscriptHeader());
        for (var i = 0; i < 200; i++) store.Append("pipes", "p", Padded(i));

        var full = await store.LoadAsync("pipes", "p", includeArchive: true);

        Assert.NotNull(full);
        Assert.True(full!.ArchiveTruncated);
        var archived = full.Lines.Take(full.ArchivedLineCount).ToList();
        Assert.InRange(archived.Sum(l => l.Length), 1, 2000);
        // Contiguous with the live part: the newest archive lines, then the live file, in order.
        var first = System.Text.Json.JsonDocument.Parse(full.Lines[0]).RootElement.GetProperty("i").GetInt32();
        Assert.Equal(Enumerable.Range(first, 200 - first).Select(Padded), full.Lines);
        Assert.True(first > 0);
    }

    /// <summary>
    /// A reset rewrites the live file and never touches the archive: the archive is the same key's
    /// older history (core data), and lines a later overflow moves are appended after it.
    /// </summary>
    [Fact]
    public async Task Reset_KeepsTheArchive_AndLaterOverflowAppendsToIt()
    {
        _store.Begin("console", "r", new TranscriptHeader());
        for (var i = 0; i < 100; i++) _store.Append("console", "r", Padded(i));
        await _store.FlushAsync();
        var archivePath = TranscriptStore.ArchivePathOf(_store.PathFor("console", "r"));
        var before = await File.ReadAllTextAsync(archivePath);

        _store.Reset("console", "r", new TranscriptHeader(), []);
        for (var i = 1000; i < 1100; i++) _store.Append("console", "r", Padded(i));
        await _store.FlushAsync();

        var after = await File.ReadAllTextAsync(archivePath);
        Assert.StartsWith(before, after);
        Assert.True(after.Length > before.Length);
    }

    /// <summary>
    /// A pipes transcript's lines are base64 CHUNKS of a line protocol, so the cut between archive
    /// and live falls wherever a read happened to end. The live file must begin on a protocol
    /// line (a recovered chat opens with a line a parser can read), and archive + live must still
    /// be the exact byte stream — the split chunk's head goes to the archive, its rest stays live.
    /// </summary>
    [Fact]
    public async Task PipesArchive_LiveBeginsOnAProtocolLine_AndArchivePlusLiveIsTheWholeStream()
    {
        static string B64(string s) => Convert.ToBase64String(Encoding.UTF8.GetBytes(s));
        static string Decode(IEnumerable<string> lines) =>
            string.Concat(lines.Select(l => Encoding.UTF8.GetString(Convert.FromBase64String(l))));

        _store.Begin("pipes", "p", new TranscriptHeader());
        var expected = new StringBuilder();
        // Every protocol line straddles two chunks, so no chunk boundary is a line boundary.
        for (var i = 0; i < 200; i++)
        {
            var a = $"{{\"i\":{i},\"pad\":\"{new string('x', 30)}";
            var b = $"{new string('y', 30)}\"}}\n{{\"j\":{i}}}\n";
            _store.Append("pipes", "p", B64(a));
            _store.Append("pipes", "p", B64(b));
            expected.Append(a).Append(b);
        }

        var live = await _store.LoadAsync("pipes", "p");
        var full = await _store.LoadAsync("pipes", "p", includeArchive: true);

        Assert.True(live!.Lines.Count < 400, "the cap did not move anything out of the live file");
        var stream = Decode(live.Lines);
        Assert.StartsWith("{\"", stream);
        foreach (var line in stream.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            using var _ = System.Text.Json.JsonDocument.Parse(line);
        }
        Assert.Equal(expected.ToString(), Decode(full!.Lines));
    }

    /// <summary>
    /// A line over the live-file cap but under the framing bound is written, not refused. It is
    /// archived on the next overflow like any other.
    /// </summary>
    [Fact]
    public async Task LineLargerThanTheCap_IsWritten_ThenArchived()
    {
        var big = new string('b', 6000); // cap is 4096
        _store.Begin("acp", "big", new TranscriptHeader());
        _store.Append("acp", "big", "before");
        _store.Append("acp", "big", big);

        var afterBig = await _store.LoadAsync("acp", "big");
        Assert.Equal(big, afterBig!.Lines[^1]);

        _store.Append("acp", "big", "after");
        var live = await _store.LoadAsync("acp", "big");
        var full = await _store.LoadAsync("acp", "big", includeArchive: true);

        Assert.Equal(new[] { "after" }, live!.Lines);
        Assert.Equal(new[] { "before", big, "after" }, full!.Lines);
        Assert.Equal(0, _store.DroppedWrites);
    }

    /// <summary>
    /// Disk full, an I/O error: the move fails. The live file must be left exactly as it was —
    /// never compacted by discarding — and appends past the cap still land in it.
    /// </summary>
    [Fact]
    public async Task ArchiveFailure_KeepsTheLiveFileIntact_AndAppendsContinuePastTheCap()
    {
        _store.Begin("console", "f", new TranscriptHeader());
        await _store.FlushAsync();
        // A directory where the archive file should be: every open of it fails.
        var archive = TranscriptStore.ArchivePathOf(_store.PathFor("console", "f"));
        Directory.CreateDirectory(archive);
        try
        {
            for (var i = 0; i < 100; i++)
                _store.Append("console", "f", Padded(i));

            var live = await _store.LoadAsync("console", "f");

            Assert.Equal(Enumerable.Range(0, 100).Select(Padded), live!.Lines);
            Assert.True(new FileInfo(_store.PathFor("console", "f")).Length > 4096,
                "appends past the cap were not written to the live file");
            Assert.Equal(0, _store.DroppedWrites);
        }
        finally
        {
            Directory.Delete(archive);
        }
    }

    [Fact]
    public async Task Delete_RemovesTheArchiveToo()
    {
        _store.Begin("acp", "d", new TranscriptHeader());
        for (var i = 0; i < 100; i++)
            _store.Append("acp", "d", Padded(i));
        await _store.FlushAsync();
        var live = _store.PathFor("acp", "d");
        var archive = TranscriptStore.ArchivePathOf(live);
        Assert.True(File.Exists(archive));

        await _store.DeleteAsync("acp", "d");

        Assert.False(File.Exists(live));
        Assert.False(File.Exists(archive));
        Assert.Null(await _store.LoadAsync("acp", "d", includeArchive: true));
    }

    /// <summary>
    /// An archive is never a transcript to <see cref="TranscriptStore.LoadAll(string, TimeSpan?)"/>:
    /// its lines are arbitrary JSON, and one could read as a header.
    /// </summary>
    [Fact]
    public async Task LoadAll_DoesNotListArchives()
    {
        _store.Begin("copilot", "c", new TranscriptHeader());
        for (var i = 0; i < 100; i++)
            _store.Append("copilot", "c", Padded(i));
        await _store.FlushAsync();
        Assert.True(File.Exists(TranscriptStore.ArchivePathOf(_store.PathFor("copilot", "c"))));

        var all = _store.LoadAll("copilot", TestTimeouts.Hang);

        Assert.Equal(new[] { "c" }, all.Select(t => t.Header.Key));
    }

    /// <summary>
    /// A crash mid-append leaves a torn last line in the archive. It is cut back before the next
    /// append (that fragment was still whole in the live file), so it never fuses with the next
    /// line, and a read skips it.
    /// </summary>
    [Fact]
    public async Task TornArchiveTail_IsCutBack_BeforeTheNextMove()
    {
        _store.Begin("console", "t", new TranscriptHeader());
        for (var i = 0; i < 60; i++)
            _store.Append("console", "t", Padded(i));
        await _store.FlushAsync();
        var archive = TranscriptStore.ArchivePathOf(_store.PathFor("console", "t"));
        var before = (await _store.LoadAsync("console", "t", includeArchive: true))!.Lines;
        await File.AppendAllTextAsync(archive, "{\"torn\":");

        Assert.Equal(before, (await _store.LoadAsync("console", "t", includeArchive: true))!.Lines);

        for (var i = 60; i < 200; i++)
            _store.Append("console", "t", Padded(i));
        var full = await _store.LoadAsync("console", "t", includeArchive: true);

        Assert.Equal(Enumerable.Range(0, 200).Select(Padded), full!.Lines);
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

        var all = _store.LoadAll("copilot", TestTimeouts.Hang);

        Assert.Equal(new[] { "a", "b" }, all.Select(t => t.Header.Key));
    }

    /// <summary>
    /// Transcripts are core data: no age deletes them, however long untouched. What the start-up
    /// sweep removes is incidental — a rewrite temp file a dead writer left behind.
    /// </summary>
    [Fact]
    public async Task SweepLeftovers_NeverDeletesOldTranscripts_OnlyLeftoverTempFiles()
    {
        _store.Begin("acp", "old", new TranscriptHeader());
        for (var i = 0; i < 100; i++)
            _store.Append("acp", "old", Padded(i));
        _store.Begin("acp", "fresh", new TranscriptHeader());
        await _store.FlushAsync();
        var oldLive = _store.PathFor("acp", "old");
        var oldArchive = TranscriptStore.ArchivePathOf(oldLive);
        var ancient = DateTime.UtcNow - TimeSpan.FromDays(3650);
        File.SetLastWriteTimeUtc(oldLive, ancient);
        File.SetLastWriteTimeUtc(oldArchive, ancient);

        var staleTemp = _store.PathFor("acp", "crashed") + ".tmp";
        await File.WriteAllTextAsync(staleTemp, "partial");
        File.SetLastWriteTimeUtc(staleTemp, DateTime.UtcNow - TranscriptStore.LeftoverTempAge - TimeSpan.FromMinutes(1));
        var liveTemp = _store.PathFor("acp", "writing") + ".tmp";
        await File.WriteAllTextAsync(liveTemp, "in progress");

        var swept = _store.SweepLeftovers();

        Assert.Equal(1, swept);
        Assert.False(File.Exists(staleTemp));
        Assert.True(File.Exists(liveTemp), "a temp file young enough to be a live writer's was swept");
        Assert.True(File.Exists(oldArchive));
        var old = await _store.LoadAsync("acp", "old", includeArchive: true);
        Assert.Equal(Enumerable.Range(0, 100).Select(Padded), old!.Lines);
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
