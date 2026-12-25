using System.Collections.Concurrent;
using System.Net.Sockets;
using BeagleTerm.SessionServer;
using BeagleTerm.SessionServer.Posts;
using BeagleTerm.Store;
using BeagleTerm.Tests.Helpers;
using Microsoft.Data.Sqlite;
using Xunit;

namespace BeagleTerm.Tests.Sessions;

/// <summary>Whether a starting server may put a damaged <c>desktops.db</c> aside, and what it says while it waits for one it can't use.</summary>
public sealed class DesktopStoreStartTests : IDisposable
{
    private readonly ShortSocketDir _dir = ShortSocketDir.Create("ds");
    private string Db => _dir.File("desktops.db");
    private string SocketPath => _dir.File("s.sock");

    public void Dispose() => _dir.Dispose();

    private DesktopStoreStart Start(bool successor = false, TimeSpan longest = default, Action<string>? say = null) =>
        new(Db, SocketPath, successor, longest, say);

    private void Damage() => File.WriteAllBytes(Db, [.. Enumerable.Repeat((byte)0x5A, 16 * 1024)]);

    private bool Moved => Directory.GetFiles(_dir.Path).Any(f => f.Contains(".damaged-"));

    [Fact]
    public async Task TheOnlyServer_MovesADamagedFile_AndADeadServersSocketFileDoesNotStopIt()
    {
        Damage();
        using (var gone = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified)) gone.Bind(new UnixDomainSocketEndPoint(SocketPath));
        var (store, recovered) = await Start().OpenAsync();
        store.Dispose();
        Assert.NotNull(recovered);
        Assert.True(Moved);
    }

    [Fact]
    public async Task AServerThatAnswersOnTheSocket_KeepsItsFile()
    {
        Damage();
        using var serving = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        serving.Bind(new UnixDomainSocketEndPoint(SocketPath));
        serving.Listen(8);
        await Assert.ThrowsAsync<SocketInUseException>(() => Start().OpenAsync());
        Assert.False(Moved);
    }

    [Fact]
    public async Task ALiveUpgradesSuccessor_NeverMovesIt()
    {
        Damage();
        var refused = await Assert.ThrowsAsync<StoreUnavailableException>(() => Start(successor: true).OpenAsync());
        Assert.Equal(StoreFaultCause.Damaged, refused.Cause);
        Assert.False(Moved);
    }

    [Fact]
    public async Task WhileAnotherProgramHoldsIt_ItSaysSo_AndGoesOnByItselfOnceItIsFree()
    {
        TempStore.Migrated(Db);
        var said = new ConcurrentQueue<string>();
        using var other = new SqliteConnection($"Data Source={Db};Pooling=False");
        other.Open();
        void Sql(string sql) { using var cmd = other.CreateCommand(); cmd.CommandText = sql; cmd.ExecuteNonQuery(); }
        Sql("BEGIN IMMEDIATE");
        var (store, recovered) = await Start(longest: TimeSpan.FromHours(1), say: m => { said.Enqueue(m); Sql("ROLLBACK"); })
            .OpenAsync().WaitAsync(TestTimeouts.Hang);
        store.Dispose();
        Assert.Null(recovered);
        Assert.Contains(Db, Assert.Single(said));
    }

    [Fact]
    public async Task WhatWaitingCannotClear_IsSaidOnce_AndEndsTheStart()
    {
        TempStore.Migrated(Db);
        using (var newer = new SqliteConnection($"Data Source={Db};Pooling=False"))
        {
            newer.Open();
            using var cmd = newer.CreateCommand();
            cmd.CommandText = "INSERT INTO schema_version (version, applied_at) VALUES (9999, 'x')";
            cmd.ExecuteNonQuery();
        }
        var said = new List<string>();
        await Assert.ThrowsAsync<StoreUnavailableException>(() => Start(longest: TimeSpan.FromHours(1), say: said.Add).OpenAsync().WaitAsync(TestTimeouts.Hang));
        Assert.Contains("Update BeagleTerm", Assert.Single(said));
    }

    [Fact]
    public void TheNotice_SaysWhatIsMissing_WhereTheOldFileIs_AndWhatToDo()
    {
        var posts = new PostStore(null);
        var notices = new HostNotices(posts, hostName: "box");
        notices.DesktopsDamaged("/data/desktops.db");
        Assert.True(notices.DesktopsReplaced("/data/desktops.db.damaged-1", DateTimeOffset.UtcNow.AddHours(-5), ["Work", "Play"]));
        Assert.True(notices.DesktopsReplaced("/data/desktops.db.damaged-2", null, []));

        var open = posts.List(Post.HostProjectKey, filter: p => p.InQueue);
        Assert.Equal(2, open.Count);
        var restored = open.Single(p => p.Title.Contains("restored"));
        Assert.Contains("Work, Play", restored.Body);
        Assert.Contains("damaged-1", restored.Body);
        Assert.Contains("look through your desktops", restored.Body);
        Assert.Contains("make the ones you need again", open.Single(p => p != restored).Body);

        Assert.True(notices.DesktopsReplaced(null, DateTimeOffset.UtcNow.AddHours(-5), ["Work"]));
        var gone = posts.List(Post.HostProjectKey, filter: p => p.InQueue).Single(p => p.Body.Contains("was gone"));
        Assert.DoesNotContain("damaged", gone.Body);
    }

    [Fact]
    public void WordOfDamage_GoesOnceTheFileOpensSound()
    {
        var posts = new PostStore(null);
        var notices = new HostNotices(posts, hostName: "box");
        notices.DesktopsDamaged("/data/desktops.db");
        Assert.Single(posts.List(Post.HostProjectKey, filter: p => p.InQueue));
        notices.DesktopsSound();
        Assert.Empty(posts.List(Post.HostProjectKey, filter: p => p.InQueue));
    }
}
