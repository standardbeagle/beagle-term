using BeagleTerm.Pty.Transport;
using BeagleTerm.SessionServer;
using Xunit;

namespace BeagleTerm.Tests.Sessions;

public class ModulePackageUploadsTests : IDisposable
{
    private readonly TestTempDir _tmp = TestTempDir.Create("module-uploads");
    private string _dir => _tmp.Path;
    private readonly ModulePackageUploads _uploads;
    private long _free = long.MaxValue;

    public ModulePackageUploadsTests()
        => _uploads = new ModulePackageUploads(() => _dir, dir => new DiskRoom(dir, () => _free));

    public void Dispose()
    {
        foreach (var client in new[] { "a", "b" }) _uploads.DropAll(client);
        _tmp.Dispose();
    }

    private static string NewId() => Guid.NewGuid().ToString("N");
    private string[] Files => Directory.GetFiles(_dir);

    private Task<string?> Add(string id, long offset, long length, byte[] slice, string client = "a")
        => _uploads.AddAsync(client, id, offset, length, slice, CancellationToken.None);

    [Fact]
    public async Task Slices_BecomeThePackage_AndItsFileGoesWhenTheInstallIsDone()
    {
        var id = NewId();
        Assert.Null(await Add(id, 0, 5, [1, 2, 3]));
        Assert.Null(_uploads.Take("a", id)); // Not whole yet, and still there after the question.
        Assert.Null(await Add(id, 3, 5, [4, 5]));

        await using (var package = _uploads.Take("a", id)!)
        {
            var bytes = new byte[5];
            await package.ReadExactlyAsync(bytes);
            Assert.Equal([1, 2, 3, 4, 5], bytes);
            Assert.Null(_uploads.Take("a", id));
        }
        Assert.Empty(Files);
    }

    [Theory]
    [InlineData(2, 5)] // Overlaps.
    [InlineData(4, 5)] // Leaves a hole.
    [InlineData(3, 6)] // Another length than the first slice said.
    [InlineData(-1, 5)]
    [InlineData(long.MaxValue, 5)]
    public async Task ASliceThatDoesNotFollow_IsRefused(long offset, long length)
    {
        var id = NewId();
        Assert.Null(await Add(id, 0, 5, [1, 2, 3]));
        Assert.NotNull(await Add(id, offset, length, [9]));
        Assert.Null(await Add(id, 3, 5, [4, 5])); // The right one still is taken.
    }

    [Fact]
    public async Task AnIdThatIsNotAnId_NamesNoFile()
    {
        Assert.NotNull(await Add("../../escape", 0, 1, [1]));
        Assert.NotNull(await Add(NewId(), 0, ModulePackageUploads.MaxSliceBytes + 1L, new byte[ModulePackageUploads.MaxSliceBytes + 1]));
        Assert.Empty(Files);
    }

    [Fact]
    public async Task AnotherClient_CanNeitherAddToNorTakeNorDropAPackage()
    {
        var id = NewId();
        Assert.Null(await Add(id, 0, 1, [1]));
        Assert.NotNull(await Add(id, 1, 2, [2], client: "b"));
        Assert.Null(_uploads.Take("b", id));
        _uploads.Drop("b", id);
        await using var package = _uploads.Take("a", id);
        Assert.NotNull(package);
    }

    [Fact]
    public async Task ADisconnect_DeletesWhatWasOnTheWay_AndLeavesARunningInstallItsPackage()
    {
        var installing = NewId();
        Assert.Null(await Add(installing, 0, 1, [7]));
        await using var package = _uploads.Take("a", installing)!;
        Assert.Null(await Add(NewId(), 0, 9, [1]));
        Assert.Null(await Add(NewId(), 0, 9, [1], client: "b"));

        _uploads.DropAll("a");

        Assert.Equal(7, package.ReadByte());
        Assert.Equal(1, _uploads.Count);
    }

    [Fact]
    public async Task ASliceOfAConnectionThatEnded_LeavesNothing()
    {
        using var ended = new CancellationTokenSource();
        await ended.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => _uploads.AddAsync("a", NewId(), 0, 2, [1], ended.Token));
        Assert.Equal(0, _uploads.Count);
        Assert.Empty(Files);
    }

    [Fact]
    public async Task NotEnoughRoom_IsSaidWithBothNumbers_BeforeAndWhileReceiving()
    {
        const long gb = 1L << 30;
        _free = gb;
        var refused = await Add(NewId(), 0, 6 * gb, [1]);
        Assert.Contains("6 GB", refused);
        Assert.Empty(Files);

        _free = long.MaxValue;
        var id = NewId();
        Assert.Null(await Add(id, 0, 6 * gb, [1]));
        _free = 0;
        Assert.Contains("Not enough disk space", await Add(id, 1, 6 * gb, [2]));
        Assert.Empty(Files);
    }

    [Fact]
    public async Task OneClient_CannotOpenPackagesWithoutEnd()
    {
        for (var i = 0; i < ModulePackageUploads.MaxPerClient; i++) Assert.Null(await Add(NewId(), 0, 2, [1]));
        Assert.NotNull(await Add(NewId(), 0, 2, [1]));
        Assert.Null(await Add(NewId(), 0, 2, [1], client: "b"));
    }

    [Fact]
    public async Task WhatAKilledServerLeft_IsRemovedOnceItIsADayOld()
    {
        var old = Path.Combine(_dir, ".beagleterm-package-old");
        var recent = Path.Combine(_dir, ".beagleterm-package-recent");
        await File.WriteAllTextAsync(old, "x");
        await File.WriteAllTextAsync(recent, "x");
        File.SetLastWriteTimeUtc(old, DateTime.UtcNow.AddDays(-2));
        Assert.Null(await Add(NewId(), 0, 2, [1]));
        Assert.False(File.Exists(old));
        Assert.True(File.Exists(recent));
    }
}
