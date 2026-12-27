using System.Diagnostics;
using BeagleTerm.App;
using BeagleTerm.App.Transfers;
using BeagleTerm.Capabilities;
using BeagleTerm.Pty.Transport;
using BeagleTerm.SessionServer;
using BeagleTerm.Tests.Helpers;
using Xunit;

namespace BeagleTerm.Tests.App.Transfers;

/// <summary>
/// One file from this computer to a place on a host (<c>/upload</c>), against the session server's own handlers: it arrives whole
/// whatever its size, it writes the target as <c>file.write</c> does, a cut connection does not end it, and nothing is left behind.
/// </summary>
public sealed class HostFileUploadTests : IDisposable
{
    private readonly TestTempDir _tmp = TestTempDir.Create("host-upload");
    private readonly UploadHost _host;
    private readonly List<TimeSpan> _waits = [];
    private readonly string _source;
    private readonly string _work;

    public HostFileUploadTests()
    {
        _work = Directory.CreateDirectory(_tmp.File("work")).FullName;
        _source = Path.Combine(Directory.CreateDirectory(_tmp.File("mine")).FullName, "a.txt");
        _host = new UploadHost(_tmp.File("daemon"), _work);
    }

    public void Dispose() => _tmp.Dispose();

    private async Task<string> SendAsync(string path, CancellationToken ct = default, Action<long>? onSent = null)
    {
        await using var source = Open();
        return await SendAsync(source, path, ct, onSent);
    }

    private FileStream Open() => new(_source, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 0, useAsync: true);

    private Task<string> SendAsync(FileStream source, string path, CancellationToken ct = default, Action<long>? onSent = null)
        => new HostFileUpload((method, args, token) =>
        {
            args["sessionManagerId"] = "sm-1";
            return _host.SendRequestAsync(method, args, token);
        }, (wait, _) => { _waits.Add(wait); return Task.CompletedTask; }).SendAsync(source, "a.txt", path, onSent, ct);

    /// <summary>Several slices, no two alike.</summary>
    private static byte[] Slices(int seed = 1)
    {
        var bytes = new byte[600_000];
        new Random(seed).NextBytes(bytes);
        return bytes;
    }

    /// <summary>The target folder holds these files and nothing else, and the host keeps no copy.</summary>
    private void OnlyThere(params string[] names)
    {
        Assert.Equal(names.Order(StringComparer.Ordinal), Directory.GetFiles(_work, "*", SearchOption.AllDirectories)
            .Select(f => Path.GetRelativePath(_work, f).Replace('\\', '/')).Order(StringComparer.Ordinal));
        Assert.Empty(_host.Staged);
        Assert.Equal(0, _host.Paste.OpenUploads);
    }

    [Theory]
    [InlineData(".", "a.txt")]
    [InlineData("sub", "sub/a.txt")]
    [InlineData("sub/", "sub/a.txt")]
    [InlineData("b.txt", "b.txt")]
    [InlineData("sub/b.txt", "sub/b.txt")]
    [InlineData("new/b.txt", "new/b.txt")]
    [InlineData("new/", "new/a.txt")]
    [InlineData("it's a (b).txt", "it's a (b).txt")]
    public async Task TheHostSaysWhereThePathIs(string path, string expected)
    {
        Directory.CreateDirectory(Path.Combine(_work, "sub"));
        var bytes = Slices();
        await File.WriteAllBytesAsync(_source, bytes);

        var landed = await SendAsync(path);

        Assert.Equal(Path.GetFullPath(Path.Combine(_work, expected)), landed);
        Assert.Equal(bytes, await File.ReadAllBytesAsync(landed));
        OnlyThere(expected);
    }

    [Fact]
    public async Task AnEmptyFile_Arrives()
    {
        await File.WriteAllBytesAsync(_source, []);
        Assert.Empty(await File.ReadAllBytesAsync(await SendAsync("b.txt")));
        OnlyThere("b.txt");
    }

    /// <summary>It was refused past 50 MiB, and read whole into memory before that.</summary>
    [Fact]
    public async Task AFilePastTheOldLimit_ArrivesWhole()
    {
        const long length = FileRpcHandler.MaxFileBytes + 3;
        using (var big = SparseFile.Create(_source, length))
        {
            big.Position = length - 1;
            big.WriteByte(255);
        }
        long told = 0;
        var landed = await SendAsync("big.bin", onSent: bytes => { Assert.True(bytes >= told); told = bytes; });

        Assert.Equal(length, told);
        using var reader = File.OpenRead(landed);
        Assert.Equal(length, reader.Length);
        reader.Position = length - 1;
        Assert.Equal(255, reader.ReadByte());
    }

    [Fact]
    public async Task AFileOfTheSameSizeAndTime_IsReplacedByItsOtherContent()
    {
        var target = Path.Combine(_work, "a.txt");
        await File.WriteAllTextAsync(_source, "new");
        await File.WriteAllTextAsync(target, "old");
        File.SetLastWriteTimeUtc(target, File.GetLastWriteTimeUtc(_source));

        await SendAsync(".");

        Assert.Equal("new", await File.ReadAllTextAsync(target));
    }

    [SkippableFact]
    public async Task APrivateFile_StaysPrivate()
    {
        Skip.If(OperatingSystem.IsWindows(), "Unix permissions");
        if (OperatingSystem.IsWindows()) return;
        var target = Path.Combine(_work, "key");
        await File.WriteAllTextAsync(target, "old");
        File.SetUnixFileMode(target, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        await File.WriteAllTextAsync(_source, "new");

        await SendAsync("key");

        Assert.Equal("new", await File.ReadAllTextAsync(target));
        Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(target));
    }

    [SkippableFact]
    public async Task ALinkInTheWay_IsWrittenThrough()
    {
        var behind = Path.Combine(_work, "real.txt");
        await File.WriteAllTextAsync(behind, "old");
        var link = Path.Combine(_work, "link.txt");
        try { File.CreateSymbolicLink(link, behind); }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException) { Skip.If(true, "Symbolic link creation is unavailable"); }
        await File.WriteAllTextAsync(_source, "new");

        await SendAsync("link.txt");

        Assert.Equal("new", await File.ReadAllTextAsync(behind));
        Assert.NotNull(new FileInfo(link).LinkTarget);
    }

    /// <summary>What can't be written to is said before a byte is sent, and stays as it was.</summary>
    [Fact]
    public async Task AFolderOfThatName_AFileForAFolder_AndAWayOut_AreRefusedBeforeAnythingIsSent()
    {
        await File.WriteAllTextAsync(_source, "new");
        Directory.CreateDirectory(Path.Combine(_work, "taken", "a.txt"));
        await File.WriteAllTextAsync(Path.Combine(_work, "file"), "old");

        Assert.Equal(FileRpcHandler.NotRegularFileMessage, (await RefusedAsync("taken")).Message);
        Assert.Equal(FileRpcHandler.NotAFolderMessage, (await RefusedAsync("file/")).Message);
        Assert.Equal(FileRpcHandler.BadPlaceMessage, (await RefusedAsync("../b.txt")).Message);

        Assert.All(_host.Asked, method => Assert.Equal("file.place", method));
        Assert.Equal("old", await File.ReadAllTextAsync(Path.Combine(_work, "file")));
        OnlyThere("file");
    }

    [SkippableFact]
    public async Task APipeInTheWay_IsRefused_AlsoInsideAFolder()
    {
        Skip.If(OperatingSystem.IsWindows(), "no FIFO there");
        await File.WriteAllTextAsync(_source, "new");
        using (var mkfifo = Process.Start("mkfifo", [Path.Combine(_work, "a.txt")])) await mkfifo.WaitForExitAsync();

        Assert.Equal(FileRpcHandler.NotRegularFileMessage, (await RefusedAsync("a.txt")).Message);
        Assert.Equal(FileRpcHandler.NotRegularFileMessage, (await RefusedAsync(".")).Message);
    }

    [Fact]
    public async Task AFullDisk_IsSaid_AndTheOldFileStays()
    {
        await File.WriteAllBytesAsync(_source, Slices());
        await File.WriteAllTextAsync(Path.Combine(_work, "b.txt"), "old");
        // Full once the bytes are on the host.
        _host.FileRpc.Room = path => new DiskRoom(path, () => _host.Asked.Contains(PasteFileMethods.End) ? DiskRoom.Reserve : long.MaxValue);

        Assert.StartsWith("Not enough disk space on this host", (await RefusedAsync("b.txt")).Message);

        Assert.Equal("old", await File.ReadAllTextAsync(Path.Combine(_work, "b.txt")));
        OnlyThere("b.txt");
    }

    [Fact]
    public async Task AnOlderSessionServer_IsSaidAtOnce()
    {
        await File.WriteAllTextAsync(_source, "new");
        _host.Unknown.Add("file.place");

        Assert.Equal(FileUploadFailure.HostTooOld, (await RefusedAsync("b.txt")).Reason);
        Assert.Equal(["file.place"], _host.Asked);
    }

    /// <summary>The request, or only its answer, is lost once at every step in turn.</summary>
    [Theory]
    [InlineData(PasteFileMethods.Append, 2, false)]
    [InlineData(PasteFileMethods.Append, 2, true)]
    [InlineData(PasteFileMethods.End, 1, false)]
    [InlineData(PasteFileMethods.End, 1, true)]
    [InlineData("file.place", 2, false)]
    [InlineData("file.place", 2, true)]
    public async Task ACutConnection_GoesOnFromWhereItWas(string method, int occurrence, bool answerOnly)
    {
        var bytes = Slices();
        await File.WriteAllBytesAsync(_source, bytes);
        var seen = 0;
        Task Cut(string asked) => asked == method && ++seen == occurrence ? throw new IOException("cut") : Task.CompletedTask;
        if (answerOnly) _host.After = Cut; else _host.Before = Cut;

        Assert.Equal(bytes, await File.ReadAllBytesAsync(await SendAsync("b.txt")));

        Assert.Equal([HostFileUpload.RetryWaits[0]], _waits);
        Assert.Single(_host.Asked, PasteFileMethods.Begin);
        OnlyThere("b.txt");
    }

    [Fact]
    public async Task AHostThatStaysAway_EndsIt_AndTheOldFileStays()
    {
        await File.WriteAllBytesAsync(_source, Slices());
        await File.WriteAllTextAsync(Path.Combine(_work, "b.txt"), "old");
        _host.After = asked => asked == PasteFileMethods.Append ? throw new IOException("cut") : Task.CompletedTask;
        _host.Before = asked => _host.Asked.Contains(PasteFileMethods.Append) && asked != PasteFileMethods.Append
            ? throw new IOException("cut") : Task.CompletedTask;

        Assert.Equal(FileUploadFailure.ConnectionLost, (await RefusedAsync("b.txt")).Reason);

        Assert.Equal(HostFileUpload.RetryWaits, _waits);
        Assert.Equal("old", await File.ReadAllTextAsync(Path.Combine(_work, "b.txt")));
    }

    [Fact]
    public async Task AReplacedSessionServer_IsSentTheFileAgain()
    {
        var bytes = Slices();
        await File.WriteAllBytesAsync(_source, bytes);
        var appended = 0;
        _host.Before = asked =>
        {
            if (asked == PasteFileMethods.Append && ++appended == 2) _host.Replace();
            return Task.CompletedTask;
        };

        Assert.Equal(bytes, await File.ReadAllBytesAsync(await SendAsync("b.txt")));
        Assert.Equal(2, _host.Asked.Count(m => m == PasteFileMethods.Begin));
    }

    [Theory]
    [InlineData(PasteFileMethods.Append)]
    [InlineData(PasteFileMethods.End)]
    public async Task ACancel_LeavesNothingBehind(string during)
    {
        await File.WriteAllBytesAsync(_source, Slices());
        using var cancel = new CancellationTokenSource();
        _host.After = asked => { if (asked == during) cancel.Cancel(); return Task.CompletedTask; };

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => SendAsync("b.txt", cancel.Token));

        OnlyThere();
    }

    /// <summary>The host goes on with a request whose caller has gone, so giving the upload up is what stops the copy.</summary>
    [Fact]
    public async Task ACancelWhileTheHostCopies_PlacesNothing()
    {
        await File.WriteAllBytesAsync(_source, Slices());
        await File.WriteAllTextAsync(Path.Combine(_work, "b.txt"), "old");
        using var cancel = new CancellationTokenSource();
        var goOn = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _host.FileRpc.DuringPlaceForTest = () => { cancel.Cancel(); return goOn.Task; };

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => SendAsync("b.txt", cancel.Token));
        goOn.SetResult();
        // The next write to that path waits for the copy to end.
        (await FileWriteLocks.AcquireAsync(Path.Combine(_work, "b.txt"), CancellationToken.None)).Dispose();

        Assert.Equal("old", await File.ReadAllTextAsync(Path.Combine(_work, "b.txt")));
        OnlyThere("b.txt");
    }

    [Fact]
    public async Task ASourceThatGetsShorterOrIsRewritten_IsNotPlaced()
    {
        foreach (var change in new Action[]
        {
            () => File.WriteAllBytes(_source, [1]),
            () => { File.WriteAllBytes(_source, Slices(seed: 2)); File.SetLastWriteTimeUtc(_source, DateTime.UtcNow.AddMinutes(1)); },
        })
        {
            await File.WriteAllBytesAsync(_source, Slices());
            var changed = false;
            _host.After = asked =>
            {
                if (asked == PasteFileMethods.Append && !changed) { changed = true; change(); }
                return Task.CompletedTask;
            };
            Assert.Equal(FileUploadFailure.Changed, (await RefusedAsync("b.txt")).Reason);
            OnlyThere();
        }
    }

    [Fact]
    public async Task ALogThatGrows_IsSentAsItWasAtTheStart()
    {
        var bytes = Slices();
        await File.WriteAllBytesAsync(_source, bytes);
        _host.After = asked =>
        {
            if (asked == PasteFileMethods.Append) File.AppendAllText(_source, "one more line");
            return Task.CompletedTask;
        };

        Assert.Equal(bytes, await File.ReadAllBytesAsync(await SendAsync("b.txt")));
    }

    /// <summary>An upload that belongs to a question is that question's, also when its id is known.</summary>
    [Fact]
    public async Task AFileForAQuestion_IsNotPlaced()
    {
        var begun = await _host.SendRequestAsync(PasteFileMethods.Begin, new { name = "a.txt", size = 1, @for = "post:1" });
        var uploadId = begun.Result!.Value.GetProperty("uploadId").GetString()!;
        PasteUploads.Finish(_host.Paste, uploadId, [1]);

        var reply = await _host.SendRequestAsync("file.place", new { path = Path.Combine(_work, "b.txt"), uploadId });

        Assert.Equal(FileRpcHandler.UploadGoneMessage, reply.Error!.Message);
        Assert.Empty(Directory.GetFiles(_work));
    }

    /// <summary>A name goes into the folder or nowhere.</summary>
    [Theory]
    [InlineData("")]
    [InlineData("..")]
    [InlineData(".")]
    [InlineData("../a.txt")]
    [InlineData("sub/a.txt")]
    [InlineData("a\0.txt")]
    public async Task AName_ThatIsNoPlainName_IsRefused(string name)
    {
        var reply = await _host.SendRequestAsync("file.place", new { path = _work, name });
        Assert.Equal(FileRpcHandler.BadNameMessage, reply.Error!.Message);
    }

    private async Task<FileUploadException> RefusedAsync(string path)
    {
        var failure = await Assert.ThrowsAsync<FileUploadException>(() => SendAsync(path));
        // What the user reads is the reason itself.
        Assert.Equal(failure.Message, ErrorSanitizer.ForClient(failure));
        return failure;
    }
}
