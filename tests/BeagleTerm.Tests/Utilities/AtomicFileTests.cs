using BeagleTerm.Utilities;
using Xunit;
using BeagleTerm.Tests.Helpers;

namespace BeagleTerm.Tests.AtomicWrites;

public sealed class AtomicFileTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"beagle-atomic-{Guid.NewGuid():N}");

    public AtomicFileTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch { }
    }

    [Fact]
    public async Task FailedWrite_LeavesOriginalIntact_AndNoTempFile()
    {
        var path = Path.Combine(_root, "doc.txt");
        await File.WriteAllTextAsync(path, "original");

        await Assert.ThrowsAsync<IOException>(() => AtomicFile.WriteAsync(path, async (stream, ct) =>
        {
            await stream.WriteAsync(new byte[] { 1, 2, 3 }, ct);
            throw new IOException("disk full");
        }).WaitAsync(TestTimeouts.Hang));

        Assert.Equal("original", await File.ReadAllTextAsync(path));
        Assert.Equal(new[] { path }, Directory.GetFileSystemEntries(_root));
    }

    [Fact]
    public async Task Write_ReplacesExistingContent()
    {
        var path = Path.Combine(_root, "doc.txt");
        await File.WriteAllTextAsync(path, "a much longer original body");

        await AtomicFile.WriteAllTextAsync(path, "new").WaitAsync(TestTimeouts.Hang);

        Assert.Equal("new", await File.ReadAllTextAsync(path));
        Assert.Single(Directory.GetFileSystemEntries(_root));
    }

    [SkippableFact]
    public async Task TempFile_IsOwnerOnlyWhileWritten_AndTheOriginalModeIsRestored()
    {
        Skip.If(OperatingSystem.IsWindows(), "Unix file modes");

        var path = Path.Combine(_root, "secret.txt");
        await File.WriteAllTextAsync(path, "original");
        const UnixFileMode Mode = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead;
        File.SetUnixFileMode(path, Mode);

        UnixFileMode? duringWrite = null;
        await AtomicFile.WriteAsync(path, async (stream, ct) =>
        {
            await stream.WriteAsync(new byte[] { 1 }, ct);
            var temp = Directory.GetFiles(_root).Single(f => f != path);
            duringWrite = File.GetUnixFileMode(temp);
        }).WaitAsync(TestTimeouts.Hang);

        // Not the umask default: nobody but the owner could read the replacement mid-write.
        Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, duringWrite);
        Assert.Equal(Mode, File.GetUnixFileMode(path));
    }

    [Fact]
    public async Task Write_CreatesMissingFile()
    {
        var path = Path.Combine(_root, "fresh.bin");

        await AtomicFile.WriteAllBytesAsync(path, new byte[] { 9, 8, 7 }).WaitAsync(TestTimeouts.Hang);

        Assert.Equal(new byte[] { 9, 8, 7 }, await File.ReadAllBytesAsync(path));
        Assert.Single(Directory.GetFileSystemEntries(_root));
    }
}
