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

    [Fact]
    public async Task Load_UnknownKey_IsNull()
    {
        Assert.Null(await _store.LoadAsync("acp", "never"));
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
