using BeagleTerm.SessionServer;
using BeagleTerm.SessionServer.LiveUpgrade;
using BeagleTerm.Tests.Helpers;
using Xunit;

namespace BeagleTerm.Tests.Terminal;

/// <summary>A terminal's record of the numbered keys it took: each is written once, in order, or refused with the reason.</summary>
public sealed class TypedKeysTests
{
    private const string Me = "block-1";

    private static async Task<TypedVerdict> SendAsync(TypedKeys keys, long run, long seq, bool again = false, string typist = Me)
    {
        using var turn = await keys.BeginAsync(new TypedName(typist, run, seq, again), default);
        if (turn.Verdict == TypedVerdict.Write) turn.Take();
        return turn.Verdict;
    }

    [Fact]
    public async Task AKeyIsWrittenOnce_AndNeverAheadOfAMissingOne()
    {
        var keys = new TypedKeys();
        Assert.Equal(TypedVerdict.Write, await SendAsync(keys, 1, 1));
        Assert.Equal(TypedVerdict.Taken, await SendAsync(keys, 1, 1, again: true));
        Assert.Equal(TypedVerdict.Gap, await SendAsync(keys, 1, 3));
        Assert.Equal(TypedVerdict.Write, await SendAsync(keys, 1, 2));
        Assert.Equal(TypedVerdict.Write, await SendAsync(keys, 1, 3, again: true));
        Assert.Equal(TypedVerdict.Write, await SendAsync(keys, 1, 1, typist: "block-2"));
    }

    [Fact]
    public async Task ANewRunClosesTheOldOne()
    {
        var keys = new TypedKeys();
        await SendAsync(keys, 1, 1);
        Assert.Equal(TypedVerdict.Write, await SendAsync(keys, 2, 1));
        Assert.Equal(TypedVerdict.Closed, await SendAsync(keys, 1, 2));
    }

    [Fact]
    public async Task ARefusedWriteLeavesTheKeyTheNextOne()
    {
        var keys = new TypedKeys();
        using (var turn = await keys.BeginAsync(new TypedName(Me, 1, 1, false), default)) Assert.Equal(TypedVerdict.Write, turn.Verdict);
        Assert.Equal(TypedVerdict.Write, await SendAsync(keys, 1, 1, again: true));
    }

    /// <summary>The old connection's copy is still being written while the new connection sends the key again.</summary>
    [Fact]
    public async Task TheSameKeyOnTwoConnections_IsWrittenByOne()
    {
        var keys = new TypedKeys();
        var first = await keys.BeginAsync(new TypedName(Me, 1, 1, false), default);
        var second = SendAsync(keys, 1, 1, again: true);
        Assert.False(second.IsCompleted);
        first.Take();
        first.Dispose();
        Assert.Equal(TypedVerdict.Taken, await second.WaitAsync(TestTimeouts.Hang));
    }

    [Fact]
    public async Task TheRecordCrossesAnUpgrade()
    {
        var before = new TypedKeys();
        await SendAsync(before, 1, 1);
        var after = new TypedKeys();
        after.Restore(System.Text.Json.JsonSerializer.Deserialize<HandedTypedKeys>(
            System.Text.Json.JsonSerializer.Serialize(before.ForHandover(), HandoverManifest.Json), HandoverManifest.Json));
        Assert.Equal(TypedVerdict.Taken, await SendAsync(after, 1, 1, again: true));
        Assert.Equal(TypedVerdict.Write, await SendAsync(after, 1, 2));
        Assert.Equal(TypedVerdict.Write, await SendAsync(after, 1, 1, again: true, typist: "block-2"));
    }

    /// <summary>The program may have a key that is being written while the record is made: sent again, it is not typed a second time.</summary>
    [Fact]
    public async Task AKeyBeingWrittenWhenTheRecordIsMade_IsUnknownToTheNextOne()
    {
        var before = new TypedKeys();
        using var writing = await before.BeginAsync(new TypedName(Me, 1, 1, false), default);
        var after = new TypedKeys();
        after.Restore(before.ForHandover());
        Assert.Equal(TypedVerdict.Unknown, await SendAsync(after, 1, 1, again: true));
        Assert.Equal(TypedVerdict.Unknown, await SendAsync(after, 1, 2));
    }

    /// <summary>An older session server, or a crash: whether the first copy was written is not known, so the second is not.</summary>
    [Fact]
    public async Task WithoutARecord_AKeySentAgainIsNotWritten()
    {
        var keys = new TypedKeys();
        keys.Restore(null);
        Assert.Equal(TypedVerdict.Unknown, await SendAsync(keys, 1, 1, again: true));
        Assert.Equal(TypedVerdict.Unknown, await SendAsync(keys, 1, 7));
        Assert.Equal(TypedVerdict.Write, await SendAsync(keys, 2, 1));
    }

    [Fact]
    public async Task ForgettingATypist_ForgetsNoAnswer()
    {
        var keys = new TypedKeys();
        for (var i = 0; i <= TypedKeys.MaxTypists; i++) await SendAsync(keys, 1, 1, typist: $"block-{i}");
        Assert.Equal(TypedKeys.MaxTypists, keys.ForHandover().Typists.Count);
        Assert.Equal(TypedVerdict.Unknown, await SendAsync(keys, 1, 1, again: true, typist: "block-0"));
    }

    /// <summary>How many keys were typed may be how long a password is: a note on disk does not say it.</summary>
    [Fact]
    public void ACrashNoteDoesNotSayHowManyKeysWereTyped()
    {
        var handed = new HandedProcess
        {
            Id = "p", SessionManagerId = "sm", Pid = 1, MasterFd = 0, Command = "bash",
            TypedKeys = new HandedTypedKeys(true, [new HandedTypist(Me, 1, 8, false)]),
        };
        Assert.Null(BeagleTerm.SessionServer.SessionServer.ForNote(handed).TypedKeys);
    }
}
