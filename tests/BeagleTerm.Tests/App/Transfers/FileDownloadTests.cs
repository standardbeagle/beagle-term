using BeagleTerm.App.Transfers;
using BeagleTerm.PowerShell;
using BeagleTerm.Pty.Transport;
using BeagleTerm.Tests.Helpers;
using Xunit;

namespace BeagleTerm.Tests.App.Transfers;

/// <summary>One file from a host to this disk: any size, one slice in memory, and never a mixed or partial file.</summary>
public sealed class FileDownloadTests : IDisposable
{
    private readonly TestTempDir _temp = TestTempDir.Create("file-download");
    private string Folder => _temp.File("dl");

    public void Dispose() => _temp.Dispose();

    /// <summary>A file on a pretend host, whose length costs nothing until a slice of it is asked for.</summary>
    private sealed class Host(long length)
    {
        public long Length = length;
        public string? Version = "v1";
        public string? Identity = "file-1";
        public int Reads;
        public long LargestAsked;
        public Func<long, long, HostFileSlice?>? Answer;

        public Task<HostFileSlice> Read(long offset, long wanted, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            Reads++;
            LargestAsked = Math.Max(LargestAsked, wanted);
            if (Answer?.Invoke(offset, wanted) is { } answer) return Task.FromResult(answer);
            if (offset > 0 && offset >= Length) return Task.FromResult(HostFileSlice.Failed("past the end", "range"));
            var bytes = new byte[Math.Min(wanted, Length - offset)];
            for (var i = 0; i < bytes.Length; i++) bytes[i] = (byte)((offset + i) % 251);
            return Task.FromResult(new HostFileSlice { Content = bytes, TotalSize = Length, Version = Version, Identity = Identity });
        }
    }

    private static Task<HostFileStream> Open(Host host, int slice = 1000, List<TimeSpan>? pauses = null)
        => HostFileStream.OpenAsync(host.Read, slice, CancellationToken.None,
            (t, _) => { pauses?.Add(t); return Task.CompletedTask; });

    private DiskRoom Room(long free = long.MaxValue / 4) => new(Folder, () => free);

    private async Task<string> Save(HostFileStream source, string name = "a.bin", DiskRoom? room = null,
        Action<long>? progress = null, CancellationToken ct = default)
        => await LocalFileSaver.SaveAsync(source, Folder, name, room ?? Room(), progress, ct);

    private void AssertNothingLeft() => Assert.Empty(Directory.Exists(Folder) ? Directory.GetFileSystemEntries(Folder) : []);

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(1000)]
    [InlineData(1001)]
    [InlineData(5500)]
    public async Task Saves_EveryByte(int length)
    {
        var host = new Host(length);
        var path = await Save(await Open(host));

        var bytes = await File.ReadAllBytesAsync(path);
        Assert.Equal(length, bytes.Length);
        Assert.All(bytes.Select((b, i) => (b, i)), x => Assert.Equal((byte)(x.i % 251), x.b));
        Assert.Equal([path], Directory.GetFileSystemEntries(Folder));
    }

    /// <summary>Constant memory at any size: a 10 TB file is read one slice at a time, and the next only when asked for.</summary>
    [Fact]
    public async Task AVeryLargeFile_HoldsOneSlice_AndReadsNothingAhead()
    {
        var host = new Host(10L << 40);
        var stream = await Open(host, slice: 4096);
        Assert.Equal(10L << 40, stream.TotalSize);

        for (var i = 1; i <= 50; i++)
        {
            Assert.Equal(4096, (await stream.NextAsync(default))!.Length);
            Assert.Equal(i, host.Reads);
        }
        Assert.Equal(4096, host.LargestAsked);
    }

    /// <summary>The last slices of a file above 4 GB are asked for at their real offsets.</summary>
    [Fact]
    public async Task OffsetsPastFourGigabytes_AreNotCutToInts()
    {
        const long length = (5L << 30) + 7;
        const int slice = 64 * 1024 * 1024;
        var asked = new List<(long Offset, long Length)>();
        // Short answers of one byte would take for ever; these claim their bytes through a shared buffer.
        var buffer = new byte[slice];
        var stream = await HostFileStream.OpenAsync((o, n, _) =>
        {
            asked.Add((o, n));
            return Task.FromResult(new HostFileSlice
                { Content = n == slice ? buffer : new byte[n], TotalSize = length, Version = "v" });
        }, slice, CancellationToken.None);

        long total = 0;
        while (await stream.NextAsync(default) is { } bytes) total += bytes.Length;

        Assert.Equal(length, total);
        Assert.Equal((5L << 30, 7L), asked[^1]);
    }

    /// <summary>"during" is a slice the host saw change while reading it, by more than growing.</summary>
    public static TheoryData<string> Changes => new()
        { "version", "shorter", "during", "replaced", "replaced by a copy that looks the same", "replaced by a longer one", "longer, on a host that names no file" };

    [Theory]
    [MemberData(nameof(Changes))]
    public async Task ASourceThatChanges_EndsTheDownload_AndKeepsNothing(string how)
    {
        var host = new Host(5000);
        var stream = await Open(host);
        if (how == "version") host.Version = "v2";
        else if (how == "shorter") host.Length = 500;
        else if (how == "replaced") (host.Version, host.Identity) = ("v2", "file-2");
        // cp -p on a Linux host, whose version cannot hold when a file was made.
        else if (how == "replaced by a copy that looks the same") host.Identity = "file-2";
        else if (how == "replaced by a longer one") (host.Version, host.Identity, host.Length) = ("v2", "file-2", 6000);
        else if (how.StartsWith("longer")) (host.Version, host.Identity, host.Length) = ("v2", null, 6000);
        else host.Answer = (_, n) => new HostFileSlice { Content = new byte[n], TotalSize = 5000, Version = "v1", Changed = true };

        var ex = await Assert.ThrowsAsync<FileDownloadException>(() => Save(stream));

        Assert.Equal(FileDownloadFailure.Changed, ex.Reason);
        AssertNothingLeft();
    }

    /// <summary>A live log: the length is fixed when the download starts, and it is that part of the file which is saved.</summary>
    [Fact]
    public async Task AFileThatOnlyGrows_IsSavedAsItWasAtTheStart_AndSaysSo()
    {
        var host = new Host(5000);
        var stream = await Open(host);
        var grown = 0;

        var saved = await Save(stream, progress: _ => (host.Length, host.Version) = (host.Length + 700, $"v{++grown + 1}"));

        Assert.Equal(5000, new FileInfo(saved).Length);
        Assert.Equal((byte)(4999 % 251), (await File.ReadAllBytesAsync(saved))[^1]);
        Assert.Equal(5000, stream.TotalSize);
        Assert.NotNull(stream.AsOf);
    }

    [Fact]
    public async Task AFileThatGrowsWhileOnlyOneSliceIsRead_SaysSoToo()
    {
        var host = new Host(1) { Answer = (_, _) => new HostFileSlice
            { Content = new byte[1], TotalSize = 1, Version = "v1", Identity = "file-1", Changed = true, Grew = true } };
        var stream = await Open(host);

        Assert.Equal(1, new FileInfo(await Save(stream)).Length);
        Assert.NotNull(stream.AsOf);
    }

    [Fact]
    public async Task AFileThatDoesNotChange_HasNothingToSay()
    {
        var stream = await Open(new Host(5000));
        await Save(stream);
        Assert.Null(stream.AsOf);
    }

    /// <summary>What a log cut back in place and written again does: longer than at the start, but shorter than it has been.</summary>
    [Theory]
    [InlineData(5500, "v3")] // shorter than the slice before saw
    [InlineData(6000, "v3")] // written to without getting longer
    public async Task AfterItGrew_AnythingButGrowing_EndsTheDownload(long length, string version)
    {
        var host = new Host(5000);
        var stream = await Open(host);
        await stream.NextAsync(default);
        (host.Length, host.Version) = (6000, "v2");
        await stream.NextAsync(default);
        (host.Length, host.Version) = (length, version);

        var ex = await Assert.ThrowsAsync<FileDownloadException>(() => stream.NextAsync(default));
        Assert.Equal(FileDownloadFailure.Changed, ex.Reason);
    }

    [Fact]
    public async Task AHostThatIsBusy_IsAskedAgain_AndGivenUpOnInTheEnd()
    {
        var host = new Host(1500);
        var pauses = new List<TimeSpan>();
        var busy = 3;
        host.Answer = (o, _) => o > 0 && busy-- > 0 ? HostFileSlice.Failed("busy", "busy") : null;
        await Save(await Open(host, pauses: pauses));
        Assert.Equal(3, pauses.Count);

        host.Answer = (_, _) => HostFileSlice.Failed("busy", "busy");
        var ex = await Assert.ThrowsAsync<FileDownloadException>(() => Open(host, pauses: pauses));
        Assert.Equal(FileDownloadFailure.Busy, ex.Reason);
    }

    [Fact]
    public async Task AnOldHostsCap_SaysToUpdateThatHost()
    {
        var host = new Host(1) { Answer = (_, _) => HostFileSlice.Failed("File exceeds the 50 MB limit (61.2 MB)") };
        var ex = await Assert.ThrowsAsync<FileDownloadException>(() => Open(host));
        Assert.Equal(FileDownloadFailure.HostTooOld, ex.Reason);
        Assert.Contains("Update BeagleTerm", ex.Message);
    }

    /// <summary>A host with no ranges sends a file up to its own limit whole; that still arrives.</summary>
    [Fact]
    public async Task AnOldHostsWholeFile_IsSaved()
    {
        var host = new Host(1) { Answer = (_, _) => new HostFileSlice { Content = new byte[3000], TotalSize = 3000, WholeFile = true } };
        Assert.Equal(3000, new FileInfo(await Save(await Open(host))).Length);
        Assert.Equal(1, host.Reads);
    }

    /// <summary>
    /// A released host answers slices without saying which state of the file they are from. Joining those could mix two
    /// states unseen, so its file is taken in one read.
    /// </summary>
    [Fact]
    public async Task AHostThatSendsNoVersion_IsReadInOneGo()
    {
        var asked = new List<long>();
        var host = new Host(3000) { Version = null };
        host.Answer = (_, wanted) =>
        {
            asked.Add(wanted);
            return wanted == HostFileSlice.WholeLength ? new HostFileSlice { Content = new byte[3000], TotalSize = 3000, WholeFile = true } : null;
        };
        Assert.Equal(3000, new FileInfo(await Save(await Open(host))).Length);
        Assert.Equal(2, asked.Count);
        Assert.Equal(HostFileSlice.WholeLength, asked[1]);
    }

    [Fact]
    public async Task ALargeFileOnAHostThatSendsNoVersion_SaysToUpdateThatHost()
    {
        var host = new Host(200L << 20) { Version = null };
        host.Answer = (_, wanted) => wanted == HostFileSlice.WholeLength ? HostFileSlice.Failed("File exceeds the 50 MB limit (209715200 bytes)") : null;
        var ex = await Assert.ThrowsAsync<FileDownloadException>(() => Open(host));
        Assert.Equal(FileDownloadFailure.HostTooOld, ex.Reason);
    }

    /// <summary>However a bridge says it (dropped, silent past its deadline, not connected), it is a lost connection.</summary>
    [Theory]
    [InlineData(typeof(IOException))]
    [InlineData(typeof(TaskCanceledException))]
    [InlineData(typeof(InvalidOperationException))]
    public async Task ASessionWhoseHostIsLost_SaysTheConnectionWasLost(Type how)
    {
        var files = new BridgeFileContext(_ => Task.FromException<BeagleTerm.Pty.Transport.ISessionBridge>((Exception)Activator.CreateInstance(how)!));
        var ex = await Assert.ThrowsAsync<FileDownloadException>(() =>
            HostFileStream.OpenAsync((o, n, ct) => files.ServeSliceAsync("/w/a", o, n, ct), 1000, CancellationToken.None));
        Assert.Equal(FileDownloadFailure.ConnectionLost, ex.Reason);
    }

    [Fact]
    public async Task NoRoom_IsSaidBeforeAnythingIsWritten()
    {
        var ex = await Assert.ThrowsAsync<FileDownloadException>(async () =>
            await Save(await Open(new Host(3L << 40)), room: Room(1L << 40)));

        Assert.Equal(FileDownloadFailure.NoSpace, ex.Reason);
        Assert.Contains("3 TB", ex.Message);
        Assert.Contains("1 TB is free", ex.Message);
        AssertNothingLeft();
    }

    [Fact]
    public async Task ADiskThatFillsWhileWriting_StopsIt_AndKeepsNothing()
    {
        var looks = 0;
        var room = new DiskRoom(Folder, () => ++looks < 4 ? long.MaxValue / 4 : DiskRoom.Reserve);

        var ex = await Assert.ThrowsAsync<FileDownloadException>(async () => await Save(await Open(new Host(50_000)), room: room));

        Assert.Equal(FileDownloadFailure.NoSpace, ex.Reason);
        AssertNothingLeft();
    }

    [Fact]
    public async Task Cancel_KeepsNothing()
    {
        using var cts = new CancellationTokenSource();
        var stream = await Open(new Host(50_000));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            Save(stream, progress: written => { if (written >= 3000) cts.Cancel(); }, ct: cts.Token));
        AssertNothingLeft();
    }

    [Fact]
    public async Task ADroppedConnection_KeepsNothing_AndSaysSo()
    {
        var host = new Host(50_000);
        host.Answer = (o, _) => o >= 5000 ? throw new IOException("pipe") : null;
        var stream = await Open(host);

        var ex = await Assert.ThrowsAsync<FileDownloadException>(() => Save(stream));

        Assert.Equal(FileDownloadFailure.ConnectionLost, ex.Reason);
        AssertNothingLeft();
    }

    /// <summary>Files that finish together never take the same name, and none is overwritten.</summary>
    [Fact]
    public async Task MoveToFreeNameAsync_ConcurrentMovesNeverShareAName()
    {
        Directory.CreateDirectory(Folder);
        await File.WriteAllTextAsync(Path.Combine(Folder, "r.txt"), "mine");
        var saved = await Task.WhenAll(Enumerable.Range(0, 16).Select(i => Task.Run(async () =>
        {
            var part = Path.Combine(Folder, $"{LocalFileSaver.PartPrefix}{i}{LocalFileSaver.PartSuffix}");
            File.WriteAllText(part, i.ToString());
            return await LocalFileSaver.MoveToFreeNameAsync(part, Folder, "r.txt", TestTimeouts.HangToken().Token);
        }))).WaitAsync(TestTimeouts.Hang);

        Assert.Equal(16, saved.Distinct().Count());
        Assert.Equal("mine", await File.ReadAllTextAsync(Path.Combine(Folder, "r.txt")));
        for (var i = 0; i < 16; i++) Assert.Equal(i.ToString(), await File.ReadAllTextAsync(saved[i]));
    }
}
