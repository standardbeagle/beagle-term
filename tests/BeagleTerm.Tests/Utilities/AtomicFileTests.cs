using BeagleTerm.Utilities;
using Xunit;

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
        }).WaitAsync(TimeSpan.FromSeconds(30)));

        Assert.Equal("original", await File.ReadAllTextAsync(path));
        Assert.Equal(new[] { path }, Directory.GetFileSystemEntries(_root));
    }

    [Fact]
    public async Task Write_ReplacesExistingContent()
    {
        var path = Path.Combine(_root, "doc.txt");
        await File.WriteAllTextAsync(path, "a much longer original body");

        await AtomicFile.WriteAllTextAsync(path, "new").WaitAsync(TimeSpan.FromSeconds(30));

        Assert.Equal("new", await File.ReadAllTextAsync(path));
        Assert.Single(Directory.GetFileSystemEntries(_root));
    }

    [Fact]
    public async Task Write_CreatesMissingFile()
    {
        var path = Path.Combine(_root, "fresh.bin");

        await AtomicFile.WriteAllBytesAsync(path, new byte[] { 9, 8, 7 }).WaitAsync(TimeSpan.FromSeconds(30));

        Assert.Equal(new byte[] { 9, 8, 7 }, await File.ReadAllBytesAsync(path));
        Assert.Single(Directory.GetFileSystemEntries(_root));
    }
}
