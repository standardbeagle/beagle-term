using System.Text;
using BeagleTerm.SessionServer;
using BeagleTerm.SessionServer.Checks;
using Xunit;
using BeagleTerm.Tests.Helpers;

namespace BeagleTerm.Tests.Sessions;

/// <summary>
/// A reader holding a record file open must not cost the writer a line. On Windows it used to: the
/// store read with <c>File.OpenRead</c> (share Read only), so an open reader refused the writer's
/// append — logged and dropped — and its rotate (temp + rename over the live file), and the check
/// record's rename failed the same way: <c>IOException: The process cannot access the file … because
/// it is being used by another process</c>. On Unix nothing here can collide, so these pass trivially
/// there; they are the Windows proof (<see cref="SharedFile"/>).
/// </summary>
public sealed class TranscriptSharedReadTests : IAsyncLifetime
{
    private readonly TestTempDir _temp = TestTempDir.Create("tx-shared");
    private string _root => _temp.File("transcripts");

    public Task InitializeAsync()
    {
        Directory.CreateDirectory(_root);
        return Task.CompletedTask;
    }

    public Task DisposeAsync()
    {
        _temp.Dispose();
        return Task.CompletedTask;
    }

    /// <summary>
    /// A buffered handle keeps a write the disk refused, and SetLength writes it again before it cuts: on a full disk the
    /// half line stayed, and the next one went on in it. So a write must be at the disk when it returns.
    /// </summary>
    [Fact]
    public void AnAppend_IsNotKeptInABuffer_SoARefusedOneCanBeTakenBack()
    {
        var path = _temp.File("append.jsonl");
        File.WriteAllText(path, "one\n");
        using var file = SharedFile.OpenAppend(path);
        file.Write("two\n"u8);
        Assert.Equal("one\ntwo\n", SharedFile.ReadAllText(path));
        file.SetLength(4);
        Assert.Equal("one\n", SharedFile.ReadAllText(path));
    }

    [Fact]
    public async Task AReaderHeldOpen_ThroughAppendsAndRotations_LosesNoLine()
    {
        await using var store = new TranscriptStore(Path.Combine(_root, "t"), maxFileBytes: 4096);
        store.Begin("acp", "held", new TranscriptHeader { Command = "agent" });
        var expected = new List<string>();
        for (var i = 0; i < 10; i++) Append(i);
        await store.FlushAsync().WaitAsync(TestTimeouts.Hang);

        var live = store.PathFor("acp", "held");
        var before = await File.ReadAllBytesAsync(live);
        // Held across everything below: well past the 4 KB cap, so the live file is rotated (older half
        // to the archive, the rest renamed over it) several times while this handle stays open.
        using (var reader = SharedFile.OpenRead(live))
        {
            for (var i = 10; i < 400; i++) Append(i);
            await store.FlushAsync().WaitAsync(TestTimeouts.Hang);

            Assert.True(File.Exists(TranscriptStore.ArchivePathOf(live)), "the appends should have rotated the live file");
            // The held handle still reads the file it opened: a rename replaces the name, not its bytes.
            var seen = new byte[before.Length];
            reader.ReadExactly(seen);
            Assert.Equal(before, seen);

            // And with the reader still open, a reload sees every line, in order.
            var loaded = await store.LoadAsync("acp", "held", includeArchive: true).WaitAsync(TestTimeouts.Hang);
            Assert.NotNull(loaded);
            Assert.Equal(expected, loaded!.Lines);
        }

        Assert.Equal(0, store.DroppedWrites);

        void Append(int i)
        {
            var line = $"{{\"n\":{i},\"pad\":\"{new string('x', 60)}\"}}";
            expected.Add(line);
            store.Append("acp", "held", line);
        }
    }

    /// <summary>
    /// A rotate appends the older half to the archive, then renames the rewritten live file into place.
    /// When that rename failed (a held reader on Windows), the live file was left whole and the archive
    /// kept its copy too, so a reload returned those lines twice. The archive is now cut back.
    /// Blocked here with a directory where the temp file goes, which fails on every platform.
    /// </summary>
    [Fact]
    public async Task ARotateWhoseRewriteFails_LeavesEveryLineExactlyOnce()
    {
        await using var store = new TranscriptStore(Path.Combine(_root, "r"), maxFileBytes: 4096);
        store.Begin("acp", "blocked", new TranscriptHeader { Command = "agent" });
        var expected = new List<string>();
        for (var i = 0; i < 20; i++) Append(i);
        await store.FlushAsync().WaitAsync(TestTimeouts.Hang);

        var live = store.PathFor("acp", "blocked");
        Directory.CreateDirectory(live + ".tmp");
        for (var i = 20; i < 80; i++) Append(i);
        await store.FlushAsync().WaitAsync(TestTimeouts.Hang);
        Directory.Delete(live + ".tmp");

        var loaded = await store.LoadAsync("acp", "blocked", includeArchive: true).WaitAsync(TestTimeouts.Hang);
        Assert.NotNull(loaded);
        Assert.Equal(expected, loaded!.Lines);

        void Append(int i)
        {
            var line = $"{{\"n\":{i},\"pad\":\"{new string('x', 60)}\"}}";
            expected.Add(line);
            store.Append("acp", "blocked", line);
        }
    }

    [Fact]
    public async Task AReaderHeldOpen_DoesNotStopTheTranscriptBeingDeleted()
    {
        await using var store = new TranscriptStore(Path.Combine(_root, "d"), maxFileBytes: 4096);
        store.Begin("acp", "gone", new TranscriptHeader { Command = "agent" });
        store.Append("acp", "gone", "{\"n\":1}");
        await store.FlushAsync().WaitAsync(TestTimeouts.Hang);
        var live = store.PathFor("acp", "gone");

        using (SharedFile.OpenRead(live))
        {
            await store.DeleteAsync("acp", "gone").WaitAsync(TestTimeouts.Hang);
            await store.FlushAsync().WaitAsync(TestTimeouts.Hang);
        }

        Assert.False(store.Exists("acp", "gone"));
    }

    /// <summary>
    /// A handle we do not own — a scanner, an indexer, a tool reading with the default share — is
    /// outlasted, not lost to: the append is retried once it lets go. Released from the retry's own
    /// wait, so the proof does not depend on timing.
    /// </summary>
    [Fact]
    public void AForeignHandleBrieflyOpen_IsOutlastedByTheRetry()
    {
        var path = Path.Combine(_root, "foreign.jsonl");
        File.WriteAllText(path, "head\n");
        var foreign = File.OpenRead(path); // FileShare.Read: refuses any writer on Windows
        var attempts = 0;
        try
        {
            SharedFile.Retry(() =>
            {
                attempts++;
                using var fs = SharedFile.OpenAppend(path);
                fs.Write("line\n"u8);
                return true;
            }, sleep: _ => foreign.Dispose());
        }
        finally { foreign.Dispose(); }

        Assert.Equal("head\nline\n", File.ReadAllText(path));
        Assert.Equal(OperatingSystem.IsWindows() ? 2 : 1, attempts);
    }

    [Fact]
    public void AHandleThatNeverLetsGo_FailsAfterABoundedNumberOfAttempts()
    {
        var attempts = 0;
        var sharing = new IOException("in use", unchecked((int)0x80070020));
        Assert.Throws<IOException>(() => SharedFile.Retry<bool>(() => { attempts++; throw sharing; }, sleep: _ => { }));
        Assert.Equal(SharedFile.MaxAttempts, attempts);

        // A rename also waits while the file is mapped (a scanner reading it). Never long: terminals, commands and
        // shutdown can be behind the caller.
        attempts = 0;
        var waited = 0;
        var mapped = new IOException("mapped", unchecked((int)0x800704C8));
        Assert.Throws<IOException>(() =>
            SharedFile.Retry<bool>(() => { attempts++; throw mapped; }, renameOrDelete: true, sleep: ms => waited += ms));
        Assert.Equal(SharedFile.MaxAttempts, attempts);
        Assert.InRange(waited, 1, 400);

        // Anything that is not "in use" is not retried at all.
        attempts = 0;
        Assert.Throws<FileNotFoundException>(() =>
            SharedFile.Retry<bool>(() => { attempts++; throw new FileNotFoundException(); }, sleep: _ => { }));
        Assert.Equal(1, attempts);
    }

    [Fact]
    public void TheCheckRecord_IsReplacedWhileAReaderHoldsIt()
    {
        var path = Path.Combine(_root, "checks.json");
        var file = new CheckRecordFile(path);
        Assert.True(file.Save([]));

        using (SharedFile.OpenRead(path))
        {
            Assert.True(file.Save([]));
            Assert.Empty(file.Load());
        }
        Assert.False(File.Exists(path + ".tmp"));
    }
}
