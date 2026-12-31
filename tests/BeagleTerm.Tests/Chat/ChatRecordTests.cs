using System.Text;
using BeagleTerm.SessionServer;
using BeagleTerm.SessionServer.PtyHost;
using BeagleTerm.Terminal;
using BeagleTerm.Tests.Helpers;
using Xunit;

namespace BeagleTerm.Tests.Chat;

/// <summary>A chat's record on file: read back page by page over the archive, carried to a chat that goes on from it, and whole after a crash.</summary>
public sealed class ChatRecordTests : IAsyncLifetime
{
    private readonly TestTempDir _temp = TestTempDir.Create("chat-record");
    private TranscriptStore _store = null!;

    public Task InitializeAsync()
    {
        _store = Open();
        return Task.CompletedTask;
    }

    public async Task DisposeAsync()
    {
        await _store.DisposeAsync();
        _temp.Dispose();
    }

    private TranscriptStore Open(long maxFileBytes = 512 * 1024) => new(_temp.File("t"), maxFileBytes);

    private static string Text(string chunk) => Encoding.UTF8.GetString(Convert.FromBase64String(chunk));
    private static byte[] Prompt(int n) => Encoding.UTF8.GetBytes($$"""{"type":"user","message":{"role":"user","content":"prompt {{n}}"},"uuid":"u{{n}}"}""" + "\n");
    private static byte[] Answer(int n, int size = 4000) => Encoding.UTF8.GetBytes($$"""{"type":"assistant","n":{{n}},"text":"{{new string('a', size)}}"}""" + "\n");

    private static async Task WriteTurnsAsync(ChatRecord record, int turns)
    {
        long through = 0;
        for (var n = 0; n < turns; n++)
        {
            record.AppendOutput(Prompt(n), null);
            record.AppendOutput(ChatStamp.New(TimeProvider.System).Line(), null);
            record.AppendOutput(Answer(n), through += 100);
        }
        await record.MarkAsync(through);
    }

    /// <summary>Every page, the oldest first, as one stream; and how many there were.</summary>
    private static async Task<(string Stream, int Pages)> ReadAllPagesAsync(ChatRecord record, string? before = null)
    {
        var pages = new List<string>();
        do
        {
            var page = await record.ReadPageAsync(before, CancellationToken.None);
            Assert.NotNull(page);
            pages.Add(string.Concat(page.Lines.Select(Text)));
            before = page.Before;
        }
        while (before is not null);
        pages.Reverse();
        return (string.Concat(pages), pages.Count);
    }

    [Fact]
    public async Task EveryPromptIsReached_OnceAndInOrder_OverTheArchive_AndAPageBeginsWithOne()
    {
        var record = ChatRecord.OfClaude(_store, "c");
        record.Begin(new TranscriptHeader());
        await WriteTurnsAsync(record, 500);
        Assert.True(File.Exists(Path.ChangeExtension(_store.PathFor("pipes", "c"), ".archive")));

        var newest = await record.ReadPageAsync(null, CancellationToken.None);
        Assert.StartsWith("""{"type":"user",""", Text(newest!.Lines[0]));
        Assert.InRange(newest.Lines.Sum(l => l.Length), ChatPage.Chars, 2 * ChatPage.Chars);

        var (stream, pages) = await ReadAllPagesAsync(record);
        Assert.True(pages > 4);
        var prompts = stream.Split('\n').Where(l => l.StartsWith("""{"type":"user",""", StringComparison.Ordinal)).ToList();
        Assert.Equal(Enumerable.Range(0, 500).Select(n => Encoding.UTF8.GetString(Prompt(n)).TrimEnd('\n')), prompts);
    }

    /// <summary>The cursor a window got from what the daemon had in memory names a line by what it says.</summary>
    [Fact]
    public async Task ACursorFromMemory_GivesWhatIsInFrontOfThatLine()
    {
        var record = ChatRecord.OfClaude(_store, "c");
        record.Begin(new TranscriptHeader());
        await WriteTurnsAsync(record, 20);

        var page = await record.ReadPageAsync(ChatPage.CursorOf([Convert.ToBase64String(Prompt(7))]), CancellationToken.None);

        var text = string.Concat(page!.Lines.Select(Text));
        Assert.Null(page.Before);
        Assert.Contains("\"prompt 6\"", text);
        Assert.DoesNotContain("\"prompt 7\"", text);
        Assert.Null(await record.ReadPageAsync(ChatPage.CursorOf(["bm90IHRoZXJl"]), CancellationToken.None));
        Assert.Null(await record.ReadPageAsync("nonsense", CancellationToken.None));
    }

    /// <summary>A window that let go of the older part names the entry it kept: a prompt by its line's id, anything else by its stamp.</summary>
    [Fact]
    public async Task ACursorOfAnEntry_GivesWhatIsInFrontOfIt()
    {
        var record = ChatRecord.OfClaude(_store, "c");
        record.Begin(new TranscriptHeader());
        await WriteTurnsAsync(record, 5);
        var stamp = ChatStamp.New(TimeProvider.System);
        record.AppendOutput(stamp.Line(), null);
        record.AppendOutput(Answer(5), null);

        var byPrompt = await record.ReadPageAsync("eu3", CancellationToken.None);
        Assert.EndsWith(Encoding.UTF8.GetString(Answer(2)), string.Concat(byPrompt!.Lines.Select(Text)));
        var byStamp = await record.ReadPageAsync("e" + stamp.Id, CancellationToken.None);
        Assert.EndsWith(Encoding.UTF8.GetString(Answer(4)), string.Concat(byStamp!.Lines.Select(Text)));
        Assert.Null(await record.ReadPageAsync("e\"u3", CancellationToken.None));
    }

    /// <summary>What Claude said before there were stamps gets one by its place, without a time; what has one keeps it.</summary>
    [Fact]
    public async Task AnOldClaudeChunk_IsNamedByItsPlace()
    {
        var record = ChatRecord.OfClaude(_store, "c");
        record.Begin(new TranscriptHeader());
        record.AppendOutput(Answer(1, 10), null);
        record.AppendOutput(ChatStamp.New(TimeProvider.System).Line(), null);
        record.AppendOutput(Answer(2, 10), null);

        var lines = string.Concat((await record.ReadPageAsync(null, CancellationToken.None))!.Lines.Select(Text)).Split('\n');

        Assert.StartsWith("{\"type\":\"beagleterm_stamp\",\"id\":\"p", lines[0]);
        Assert.DoesNotContain("\"at\"", lines[0]);
        Assert.Contains("\"at\"", lines[2]);
        Assert.Contains("\"n\":2", lines[3]);
        Assert.Equal(5, lines.Length); // the last one is empty
    }

    [Fact]
    public async Task AChatThatGoesOnFromAnother_HasItsWholeRecordInFront_AndTheOtherIsLeftAsItIs()
    {
        var old = ChatRecord.OfClaude(_store, "old");
        old.Begin(new TranscriptHeader());
        await WriteTurnsAsync(old, 300);
        old.AppendOutput("""{"type":"assistant","cut":"""u8, null); // its host ended here
        await _store.FlushAsync();
        var before = (await ReadAllPagesAsync(old)).Stream;

        var next = ChatRecord.OfClaude(_store, "new");
        next.Begin(new TranscriptHeader { Command = "claude" });
        var cursor = await next.CarryAsync("old");
        next.AppendOutput(Prompt(1000), null);
        await _store.FlushAsync();

        Assert.Equal(before + "\n" + Encoding.UTF8.GetString(Prompt(1000)), (await ReadAllPagesAsync(next)).Stream);
        Assert.Equal(before + "\n", (await ReadAllPagesAsync(next, cursor)).Stream);
        Assert.Equal(before, (await ReadAllPagesAsync(old)).Stream);
        old.Delete();
        Assert.Contains("\"prompt 0\"", (await ReadAllPagesAsync(next)).Stream);
    }

    [Fact]
    public async Task NothingToGoOnFrom_CarriesNothing()
    {
        var next = ChatRecord.OfClaude(_store, "new");
        next.Begin(new TranscriptHeader());
        Assert.Null(await next.CarryAsync("never-was"));
        Assert.NotNull(await next.ReadAsync(CancellationToken.None));
    }

    /// <summary>The crash between the move to the archive and the live file without the moved lines: they are in both, and shown once.</summary>
    [Fact]
    public async Task AMoveToTheArchiveThatWasCutOff_ShowsNoLineTwice()
    {
        var record = ChatRecord.OfClaude(_store, "c");
        record.Begin(new TranscriptHeader());
        await WriteTurnsAsync(record, 300);
        var whole = (await ReadAllPagesAsync(record)).Stream;
        var live = _store.PathFor("pipes", "c");
        var archive = Path.ChangeExtension(live, ".archive");
        await _store.DisposeAsync();
        await File.AppendAllLinesAsync(archive, (await File.ReadAllLinesAsync(live)).Skip(1).Take(5));

        _store = Open();
        record = ChatRecord.OfClaude(_store, "c");

        Assert.Equal(whole, (await ReadAllPagesAsync(record)).Stream);
        await WriteTurnsAsync(record, 200); // moves again
        Assert.StartsWith(whole, (await ReadAllPagesAsync(record)).Stream);
    }

    [Fact]
    public async Task ALineACrashCutOff_IsRemoved_AndTheNextOneIsWhole()
    {
        var record = ChatRecord.OfClaude(_store, "c");
        record.Begin(new TranscriptHeader());
        await WriteTurnsAsync(record, 3);
        await _store.DisposeAsync();
        await File.AppendAllTextAsync(_store.PathFor("pipes", "c"), "eyJ0eXBl");

        _store = Open();
        record = ChatRecord.OfClaude(_store, "c");
        record.AppendOutput(Prompt(3), null);

        var (stream, _) = await ReadAllPagesAsync(record);
        Assert.EndsWith(Encoding.UTF8.GetString(Answer(2)) + Encoding.UTF8.GetString(Prompt(3)), stream);
    }

    /// <summary>A line from before there were stamps gets an id that is the same each time, and no time.</summary>
    [Fact]
    public async Task AnOldAcpLine_IsNamedByItsPlace_WhetherReadFromTheFileOrRecovered()
    {
        var record = new ChatRecord(_store, ChatRecord.AcpKind, "s");
        record.Begin(new TranscriptHeader());
        for (var n = 0; n < 3; n++)
            await _store.AppendAsync("acp", "s", JsonRpcProtocol.SerializeNotification("acp.delta", new { sessionId = "s", content = $"d{n}" }), _ => "");

        var page = await record.ReadPageAsync(null, CancellationToken.None);

        Assert.All(page!.Lines, line => Assert.Matches("\"params\":\\{\"entry\":\\{\"id\":\"p[0-9]+\"\\},", line));
        Assert.Equal(3, page.Lines.Distinct().Count());
        var recovered = await record.ReadAsync(CancellationToken.None);
        Assert.Equal(page.Lines, recovered!.Placed().Select(l => ChatStamp.OfPlace(l.Place).Into(l.Line)));
        var middle = await record.ReadPageAsync(ChatPage.CursorOf(page.Lines.Skip(1)), CancellationToken.None);
        Assert.Equal([page.Lines[0]], middle!.Lines);
    }

    /// <summary>A disk that refuses a line for a while: the chat says where, and what follows is there.</summary>
    [Fact]
    public async Task ALineTheDiskRefused_LeavesAGap_AndItsWriterIsTold()
    {
        var record = new ChatRecord(_store, ChatRecord.AcpKind, "s");
        record.Begin(new TranscriptHeader());
        await record.Append("""{"jsonrpc":"2.0","method":"acp.delta","params":{"n":1}}""");
        var full = true;
        _store.AppendingForTests = _ => { if (full) throw new IOException("full"); };
        await Assert.ThrowsAsync<IOException>(() => record.Append("""{"jsonrpc":"2.0","method":"acp.delta","params":{"n":2}}"""));
        full = false;
        await record.Append("""{"jsonrpc":"2.0","method":"acp.delta","params":{"n":3}}""");

        var lines = (await record.ReadAsync(CancellationToken.None))!.Lines;

        Assert.Equal(3, lines.Count);
        Assert.Contains("\"method\":\"acp.gap\"", lines[1]);
        Assert.Contains("\"lost\":1", lines[1]);
        Assert.Contains("\"n\":3", lines[2]);
    }

    /// <summary>The record could not be begun: nobody is told that a line is saved, and it is begun once the disk has room.</summary>
    [Fact]
    public async Task ARecordTheDiskDidNotLetBegin_IsBegunWithTheNextLine()
    {
        var full = true;
        _store.WritingWholeForTests = _ => { if (full) throw new IOException("full"); };
        var record = new ChatRecord(_store, ChatRecord.AcpKind, "s");
        record.Begin(new TranscriptHeader { Command = "agent" });
        await Assert.ThrowsAsync<IOException>(() => record.Append("{\"jsonrpc\":\"2.0\",\"method\":\"acp.delta\",\"params\":{\"n\":1}}"));
        _store.UpdateHeader(ChatRecord.AcpKind, "s", h => h with { Cwd = "/w" });
        full = false;
        await record.Append("{\"jsonrpc\":\"2.0\",\"method\":\"acp.delta\",\"params\":{\"n\":2}}");

        var kept = (await record.ReadAsync(CancellationToken.None))!;
        Assert.Equal(("agent", "/w"), (kept.Header.Command, kept.Header.Cwd));
        Assert.Equal(2, kept.Lines.Count);
        Assert.Contains("\"method\":\"acp.gap\"", kept.Lines[0]);
    }

    [Fact]
    public async Task ALineForARecordTheUserDeleted_IsNotSaidToBeSaved()
    {
        var record = new ChatRecord(_store, ChatRecord.AcpKind, "s");
        record.Begin(new TranscriptHeader());
        await record.DeleteAsync(CancellationToken.None);
        await Assert.ThrowsAsync<IOException>(() => record.Append("{}"));
        Assert.False(record.Exists);
    }

    /// <summary>A disk that hangs: the sender is told that it is not saved, and nothing waits for ever.</summary>
    [Fact]
    public async Task ASaveThatNeverEnds_IsNotWaitedForForEver()
    {
        Assert.False(await ChatRecord.IsSavedAsync("s", new TaskCompletionSource().Task, TimeSpan.FromMilliseconds(1)));
        Assert.False(await ChatRecord.IsSavedAsync("s", Task.FromException(new IOException("full"))));
        Assert.True(await ChatRecord.IsSavedAsync("s", Task.CompletedTask));
    }

    /// <summary>A turn too long for a page is cut at a line, and never between a stamp and what it is the stamp of.</summary>
    [Fact]
    public async Task APageOfOneLongTurn_BeginsWithAStamp()
    {
        await _store.DisposeAsync();
        _store = Open(64 * 1024 * 1024);
        var record = ChatRecord.OfClaude(_store, "c");
        record.Begin(new TranscriptHeader());
        record.AppendOutput(Prompt(0), null);
        for (var n = 0; n < 120; n++)
        {
            record.AppendOutput(ChatStamp.New(TimeProvider.System).Line(), null);
            record.AppendOutput(Answer(n, 100_000), null);
        }

        var page = await record.ReadPageAsync(null, CancellationToken.None);
        Assert.NotNull(page!.Before);
        while (page.Before is { } before)
        {
            Assert.True(ChatStamp.BeginsEntry(page.Lines[0]));
            page = (await record.ReadPageAsync(before, CancellationToken.None))!;
        }
        Assert.Equal(Encoding.UTF8.GetString(Prompt(0)), Text(page.Lines[0]));
    }

    [Fact]
    public void TheNewestPageOfWhatIsInMemory_BeginsWithAStamp_WhenNoTurnBeginsInIt()
    {
        var ring = new DetachOutputRing(1_000, 64, lineProtocol: true);
        ring.Append(Prompt(0));
        for (var n = 0; n < 20; n++)
        {
            ring.Append(ChatStamp.New(TimeProvider.System).Line());
            ring.Append(Answer(n, 50));
        }
        var (through, _) = ring.NewestPage(100_000);
        var first = ring.ExportForHandover().Chunks.First(c => c.Seq > through);
        Assert.True(ChatStamp.IsStamp(Convert.FromBase64String(first.Data)));
    }

    /// <summary>What the CLI says before the first prompt is no page of its own, which would have nothing to show.</summary>
    [Fact]
    public async Task WhatStandsBeforeTheFirstPrompt_GoesWithItsPage()
    {
        var record = ChatRecord.OfClaude(_store, "c");
        var ring = new DetachOutputRing(8 * 1024 * 1024, 64, lineProtocol: true);
        record.Begin(new TranscriptHeader());
        byte[][] said = [ChatStamp.New(TimeProvider.System).Line(), "{\"type\":\"system\"}\n"u8.ToArray(), Prompt(0), Answer(0, 2 * ChatPage.Chars)];
        foreach (var chunk in said)
        {
            record.AppendOutput(chunk, null);
            ring.Append(chunk);
        }

        var page = await record.ReadPageAsync(null, CancellationToken.None);
        Assert.Null(page!.Before);
        Assert.Equal(4, page.Lines.Count);
        Assert.Equal(ring.ExportForHandover().Chunks[0].Seq - 1, ring.NewestPage(ChatPage.Chars).DeliveredThrough);
    }

    /// <summary>The disk refused the very line a window's page begins with: what is in front of it is found all the same.</summary>
    [Fact]
    public async Task ACursorWhoseFirstLineIsNotOnFile_GivesWhatIsInFrontOfTheNextOne()
    {
        var record = ChatRecord.OfClaude(_store, "c");
        record.Begin(new TranscriptHeader());
        await WriteTurnsAsync(record, 5);
        string[] page = [Convert.ToBase64String(Answer(99)), Convert.ToBase64String(Prompt(3)), Convert.ToBase64String(ChatStamp.New(TimeProvider.System).Line())];

        var older = await record.ReadPageAsync(ChatPage.CursorOf(page), CancellationToken.None);

        Assert.EndsWith(Encoding.UTF8.GetString(Answer(2)), string.Concat(older!.Lines.Select(Text)));
        Assert.True(ChatPage.CursorOf(Enumerable.Range(0, 50).Select(n => $"{n}")).Length <= ChatPage.MaxCursorChars);
    }

    /// <summary>The disk refused a line inside the window's page: the page in front of it repeats nothing the window has.</summary>
    [Fact]
    public async Task ACursorWithAGapBehindItsFirstLine_StillEndsAtTheFirst()
    {
        var record = ChatRecord.OfClaude(_store, "c");
        record.Begin(new TranscriptHeader());
        await WriteTurnsAsync(record, 5);
        var page = (await record.ReadPageAsync("eu3", CancellationToken.None))!;
        var lines = (await record.ReadAsync(CancellationToken.None))!.Lines.Where(l => !PipeStreamMark.Is(l)).Skip(page.Lines.Count).ToList();
        lines.Insert(1, Convert.ToBase64String(Answer(99)));

        Assert.Equal(page.Lines, (await record.ReadPageAsync(ChatPage.CursorOf(lines), CancellationToken.None))!.Lines);
        Assert.Equal(page.Lines, (await record.ReadPageAsync("enever-written,u3,u4", CancellationToken.None))!.Lines);
    }

    /// <summary>A crash in the very first move: the archive is there, and the live file still has all it holds.</summary>
    [Fact]
    public async Task AFirstMoveThatWasCutOff_ShowsNoLineTwice()
    {
        var record = ChatRecord.OfClaude(_store, "c");
        record.Begin(new TranscriptHeader());
        await WriteTurnsAsync(record, 5);
        var whole = (await ReadAllPagesAsync(record)).Stream;
        var live = _store.PathFor("pipes", "c");
        var archive = Path.ChangeExtension(live, ".archive");
        Assert.False(File.Exists(archive));
        await _store.DisposeAsync();
        await File.WriteAllLinesAsync(archive, (await File.ReadAllLinesAsync(live)).Take(6));

        _store = Open();
        record = ChatRecord.OfClaude(_store, "c");
        Assert.Equal(whole, (await ReadAllPagesAsync(record)).Stream);
        await WriteTurnsAsync(record, 300); // moves
        Assert.StartsWith(whole, (await ReadAllPagesAsync(record)).Stream);
    }

    /// <summary>The same for a chat of an older build, whose header says nothing of an archive: without one, and with one.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AMoveThatWasCutOff_InAnOlderBuildsChat_ShowsNoLineTwice(bool hasArchive)
    {
        var record = ChatRecord.OfClaude(_store, "c");
        record.Begin(new TranscriptHeader());
        await WriteTurnsAsync(record, hasArchive ? 300 : 5);
        var live = _store.PathFor("pipes", "c");
        Assert.Equal(hasArchive, File.Exists(Path.ChangeExtension(live, ".archive")));
        await _store.DisposeAsync();
        var lines = await File.ReadAllLinesAsync(live);
        lines[0] = System.Text.RegularExpressions.Regex.Replace(lines[0], ",\"archiveLength\":\\d+", "");
        Assert.DoesNotContain("archiveLength", lines[0]);
        await File.WriteAllLinesAsync(live, lines);

        _store = Open();
        record = ChatRecord.OfClaude(_store, "c");
        var before = (await ReadAllPagesAsync(record)).Stream;
        var moves = 0;
        _store.MovedToArchiveForTests = () => { moves++; throw new InvalidOperationException("the daemon ends here"); };
        try { await WriteTurnsAsync(record, 300); } catch (InvalidOperationException) { }
        await _store.DisposeAsync();
        Assert.True(moves > 0);

        _store = Open();
        var stream = (await ReadAllPagesAsync(ChatRecord.OfClaude(_store, "c"))).Stream;
        Assert.StartsWith(before, stream);
        var ids = System.Text.RegularExpressions.Regex.Matches(stream, "beagleterm_stamp\",\"id\":\"([^\"]+)").Select(m => m.Groups[1].Value).ToList();
        Assert.Equal(ids.Distinct(), ids);
    }

    /// <summary>What waits to be begun: a clear reaches its lines, and what goes on from it goes behind it.</summary>
    [Fact]
    public async Task WhatWaitsToBeBegun_IsClearedToo_AndGoesOnInOrder()
    {
        var full = true;
        _store.WritingWholeForTests = _ => { if (full) throw new IOException("full"); };
        _store.Reset("console", "k", new TranscriptHeader(), ["a", "secret"]);
        _store.Continue("console", "k", new TranscriptHeader(), ["b"]);
        await Assert.ThrowsAsync<IOException>(() => _store.RemoveLinesAsync("console", "k", l => l != "secret"));
        await Assert.ThrowsAsync<IOException>(() => _store.AppendAsync("console", "k", "too early"));
        full = false;
        await Assert.ThrowsAsync<IOException>(() => _store.AppendAsync("console", "k", "still too early"));
        await _store.RemoveLinesAsync("console", "k", l => l != "secret");
        await _store.AppendAsync("console", "k", "c");

        Assert.Equal(["a", "b", "c"], (await _store.LoadAsync("console", "k"))!.Lines);
    }

    /// <summary>A read leaves the files as they are: another server may be moving lines in them.</summary>
    [Fact]
    public async Task ARead_ChangesNoArchive()
    {
        var record = ChatRecord.OfClaude(_store, "c");
        record.Begin(new TranscriptHeader());
        await WriteTurnsAsync(record, 300);
        var whole = (await ReadAllPagesAsync(record)).Stream;
        var live = _store.PathFor("pipes", "c");
        var archive = Path.ChangeExtension(live, ".archive");
        await File.AppendAllLinesAsync(archive, (await File.ReadAllLinesAsync(live)).Skip(1).Take(5));
        var length = new FileInfo(archive).Length;

        Assert.Equal(whole, (await ReadAllPagesAsync(record)).Stream);
        Assert.Equal(whole, string.Concat((await record.ReadAsync(CancellationToken.None, includeArchive: true))!.Lines.Where(l => !PipeStreamMark.Is(l)).Select(Text)));
        Assert.Equal(length, new FileInfo(archive).Length);
        var next = ChatRecord.OfClaude(_store, "next");
        next.Begin(new TranscriptHeader());
        await next.CarryAsync("c");
        Assert.Equal(whole, (await ReadAllPagesAsync(next)).Stream);
    }

    /// <summary>Whoever reads the chat's agent waits while the disk is slow, and no line is lost.</summary>
    [Fact]
    public async Task ASlowDisk_HoldsTheReaderBack_AndLosesNothing()
    {
        await _store.DisposeAsync();
        await using var store = new TranscriptStore(_temp.File("slow"), maxQueuedAppendBytes: 64 * 1024);
        using var release = new ManualResetEventSlim();
        var record = ChatRecord.OfClaude(store, "c");
        record.Begin(new TranscriptHeader());
        store.AppendingForTests = _ => release.Wait(TestTimeouts.Hang);

        var written = 0;
        ValueTask room;
        while ((room = record.RoomAsync(CancellationToken.None)).IsCompleted)
        {
            await room;
            record.AppendOutput(Answer(written++), null);
            Assert.True(written < 1000);
        }
        release.Set();
        await room.AsTask().WaitAsync(TestTimeouts.Hang);
        await store.FlushAsync();

        Assert.Equal(0, store.DroppedWrites);
        Assert.Equal(written, (await record.ReadAsync(CancellationToken.None))!.Lines.Count);
        _store = Open();
    }
}
