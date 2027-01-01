using BeagleTerm.Store;
using BeagleTerm.Tests.Fixtures;
using Microsoft.Data.Sqlite;
using Xunit;

namespace BeagleTerm.Tests.Store;

/// <summary>
/// B8: stamped preference rows (SPEC §3.7). One conditional write decided by the stored row —
/// incarnation, then turn, then revision, then writer; never a timestamp — plus delete as a
/// tombstone that keeps the stamp it deleted, re-key, and an incremental list by sequence.
/// </summary>
public sealed class UiPreferenceRowsTests : IDisposable
{
    private const string Key = "inbox.t.agent:a1";
    private readonly SessionStoreFixture _fixture = new();
    private SessionStore Store => _fixture.Store!;

    public void Dispose() => _fixture.Dispose();

    private static UiPreferenceStamp S(string inc, long turn, long rev, string by = "w1") => new(inc, turn, rev, by);

    private UiPreferenceWriteResult Set(string value, UiPreferenceStamp stamp, string key = Key) =>
        Store.WriteUiPreferenceRow(key, value, stamp);

    private UiPreferenceWriteResult Delete(UiPreferenceStamp stamp, string key = Key) =>
        Store.WriteUiPreferenceRow(key, "", stamp, delete: true);

    private UiPreferenceRow? Row(string key = Key) =>
        Store.ListUiPreferenceRows(key).Rows.SingleOrDefault(r => r.Key == key);

    // -- the decision table, row by row ------------------------------------------

    [Fact]
    public void Nothing_Stored_Applies()
    {
        var result = Set("working", S("a1", 1, 0));

        Assert.True(result.Applied);
        Assert.Equal("working", result.Current!.Value);
        Assert.Equal(("a1", 1L, 0L, "w1"), (result.Current.Inc, result.Current.Turn!.Value, result.Current.Rev!.Value, result.Current.By));
    }

    [Fact]
    public void SameTurn_HigherRev_Applies_LowerRev_IsRefused()
    {
        Set("working", S("a1", 1, 1));

        Assert.True(Set("returned", S("a1", 1, 2)).Applied);
        var stale = Set("working", S("a1", 1, 1));

        Assert.False(stale.Applied);
        Assert.Equal("older-revision", stale.Reason);
        Assert.Equal("returned", stale.Current!.Value);
    }

    [Fact]
    public void SameTurn_EqualRev_IsDecidedByWriter_TheSameWayFromBothSides()
    {
        Set("from-a", S("a1", 1, 3, by: "a"));
        Assert.True(Set("from-b", S("a1", 1, 3, by: "b")).Applied);
        Assert.False(Set("from-a", S("a1", 1, 3, by: "a")).Applied);

        // Reversed arrival order, fresh key: the same winner.
        const string other = "inbox.t.agent:a2";
        Set("from-b", S("a2", 1, 3, by: "b"), other);
        Assert.False(Set("from-a", S("a2", 1, 3, by: "a"), other).Applied);
        Assert.Equal("from-b", Row(other)!.Value);
        Assert.Equal("from-b", Row()!.Value);
    }

    /// <summary>
    /// Two windows that both saw one start write the same thing: the first applies, the second is
    /// refused with <c>current</c> equal to what it sent — which the client counts as applied. A
    /// retry is the same case.
    /// </summary>
    [Fact]
    public void TwoWindowsWritingTheSameStart_OneApplies_TheOtherIsRefusedEqual()
    {
        Assert.True(Set("working", S("a1", 4, 0, by: "w2")).Applied);
        var second = Set("working", S("a1", 4, 0, by: "w1"));

        Assert.False(second.Applied);
        Assert.Equal("working", second.Current!.Value);
        Assert.Equal(4, second.Current.Turn);

        var retry = Set("working", S("a1", 4, 0, by: "w2"));
        Assert.False(retry.Applied);
        Assert.Equal("working", retry.Current!.Value);
    }

    [Fact]
    public void AHigherTurn_Applies_WhateverItsRevision()
    {
        Set("turn 1 returned", S("a1", 1, 9));

        Assert.True(Set("turn 2 working", S("a1", 2, 0)).Applied);
        Assert.Equal(2, Row()!.Turn);
    }

    /// <summary>A window that missed a start still holds turn 4 and writes after turn 5 began.</summary>
    [Fact]
    public void ALowerTurn_IsRefused_AsStale()
    {
        Set("turn 5 working", S("a1", 5, 0));

        var late = Set("turn 4 returned", S("a1", 4, 7));

        Assert.False(late.Applied);
        Assert.Equal("stale-turn", late.Reason);
        Assert.Equal("turn 5 working", late.Current!.Value);
    }

    [Fact]
    public void ADifferentIncarnation_IsRefused_Always()
    {
        Set("x", S("a1", 1, 0));

        var other = Set("y", S("other", 99, 99, by: "zzz"));

        Assert.False(other.Applied);
        Assert.Equal("other-incarnation", other.Reason);
    }

    /// <summary>
    /// No timestamp is an input: a later turn replaces an earlier one even when it is written in
    /// the same instant, or with a clock that went backwards. The store keeps no clock to compare.
    /// </summary>
    [Fact]
    public void Turns_AreOrderedByTurnAlone()
    {
        Set("t1", S("a1", 1, 0));
        Set("t2", S("a1", 2, 0));
        Set("t3", S("a1", 3, 0));

        Assert.Equal("t3", Row()!.Value);
        Assert.False(Set("t2 again", S("a1", 2, 5)).Applied);
    }

    // -- tombstones ----------------------------------------------------------------

    [Fact]
    public void ADelete_LeavesATombstone_ThatKeepsTheStampItDeleted()
    {
        Set("returned", S("a1", 3, 1));

        var deleted = Delete(S("a1", 3, 2));

        Assert.True(deleted.Applied);
        var row = Row()!;
        Assert.True(row.Deleted);
        Assert.Equal("", row.Value);
        Assert.Equal(("a1", 3L), (row.Inc, row.Turn!.Value));
        // The plain readers never see it.
        Assert.Null(Store.GetUiPreference(Key));
        Assert.False(Store.GetAllUiPreferences().ContainsKey(Key));
    }

    [Fact]
    public void ADeletedTurn_CannotBeWrittenBack_ByAHigherRevision_OrAnEarlierTurn()
    {
        Set("returned", S("a1", 3, 1));
        Delete(S("a1", 3, 2));

        var higherRev = Set("returned", S("a1", 3, 50, by: "zzz"));
        var earlier = Set("old", S("a1", 2, 0));

        Assert.False(higherRev.Applied);
        Assert.Equal("deleted", higherRev.Reason);
        Assert.False(earlier.Applied);
        Assert.True(Row()!.Deleted);
    }

    [Fact]
    public void ALaterTurn_RecreatesADeletedRow()
    {
        Set("returned", S("a1", 3, 1));
        Delete(S("a1", 3, 2));

        var next = Set("turn 4 working", S("a1", 4, 0));

        Assert.True(next.Applied);
        var row = Row()!;
        Assert.False(row.Deleted);
        Assert.Equal("turn 4 working", row.Value);
    }

    [Fact]
    public void ATombstone_OfAnotherIncarnation_RefusesEverything()
    {
        Delete(S("a1", 3, 0));

        Assert.False(Set("y", S("other", 9, 0)).Applied);
    }

    [Fact]
    public void Stamped_Writes_AreAcceptedOnlyUnderInbox_AndThePlainSetIsRefusedThere()
    {
        Assert.Throws<ArgumentException>(() => Store.WriteUiPreferenceRow("sidebar.width", "1", S("a", 1, 0), delete: true));
        Assert.Throws<ArgumentException>(() => Store.WriteUiPreferenceRow("sidebar.width", "1", S("a", 1, 0)));
        Assert.Throws<InvalidOperationException>(() => Store.SetUiPreference(Key, "unconditional"));
    }

    [Fact]
    public void TombstonesArePruned_AfterTheRetention_AndLiveRowsAreNot()
    {
        Set("live", S("a1", 1, 0), "inbox.t.live");
        Set("x", S("a1", 1, 0));
        Delete(S("a1", 1, 1));

        Assert.Equal(0, Store.PruneUiPreferenceTombstones(SessionStore.UiPreferenceTombstoneRetention));
        var pruned = Store.PruneUiPreferenceTombstones(SessionStore.UiPreferenceTombstoneRetention,
            now: DateTime.UtcNow.AddDays(8));

        Assert.Equal(1, pruned);
        Assert.Null(Row());
        Assert.NotNull(Row("inbox.t.live"));
    }

    [Fact]
    public void OldPlainRowsUnderAPrefixArePruned_AndNoOthers()
    {
        Store.SetUiPreference("chat.draft.a", "x");
        Store.SetUiPreference("chat.prompts.a", "x");

        Assert.Equal(0, Store.PruneUiPreferences("chat.draft.", TimeSpan.FromDays(60)));
        Assert.Equal(1, Store.PruneUiPreferences("chat.draft.", TimeSpan.FromDays(60), now: DateTime.UtcNow.AddDays(61)));

        Assert.Null(Store.GetUiPreference("chat.draft.a"));
        Assert.Equal("x", Store.GetUiPreference("chat.prompts.a"));
        Assert.Throws<ArgumentException>(() => Store.PruneUiPreferences("inbox.", TimeSpan.Zero));
    }

    // -- re-key ----------------------------------------------------------------------

    private const string From = "inbox.t.agent:old";
    private const string To = "inbox.t.agent:new";

    [Fact]
    public void Rekey_WithNoDestination_MovesTheRow_ReStampedAtTurnZero_AndTheResumedTurnOneReplacesIt()
    {
        Set("turn 7 returned", S("old", 7, 2), From);

        var moved = Store.RekeyUiPreferenceRow(From, To, "new");

        Assert.True(moved.Applied);
        Assert.Equal(("turn 7 returned", "new", 0L), (moved.Current!.Value, moved.Current.Inc, moved.Current.Turn!.Value));
        var source = Row(From)!;
        Assert.Equal(To, source.MovedTo);
        Assert.True(source.Deleted);

        Assert.True(Set("turn 1 working", S("new", 1, 0), To).Applied);
        Assert.Equal(1, Row(To)!.Turn);
    }

    [Fact]
    public void Rekey_OntoADestinationThatAlreadyHoldsTurnOne_LeavesItAtTurnOne()
    {
        Set("old content", S("old", 7, 0), From);
        Set("turn 1 working", S("new", 1, 0), To);

        var result = Store.RekeyUiPreferenceRow(From, To, "new");

        Assert.True(result.Applied);
        Assert.Equal(("turn 1 working", 1L), (result.Current!.Value, result.Current.Turn!.Value));
        Assert.Equal(To, Row(From)!.MovedTo);
    }

    [Fact]
    public void Rekey_RepeatedAfterALostReply_ChangesNothing()
    {
        Set("content", S("old", 7, 0), From);
        Store.RekeyUiPreferenceRow(From, To, "new");
        Set("turn 1 working", S("new", 1, 0), To);
        var seqBefore = Store.ListUiPreferenceRows("inbox.").MaxSeq;

        var again = Store.RekeyUiPreferenceRow(From, To, "new");

        Assert.True(again.Applied);
        Assert.Equal(1, again.Current!.Turn);
        Assert.Equal(seqBefore, Store.ListUiPreferenceRows("inbox.").MaxSeq);
    }

    [Fact]
    public void Rekey_OfASourceThatPointsElsewhere_IsRefused()
    {
        Set("content", S("old", 7, 0), From);
        Store.RekeyUiPreferenceRow(From, To, "new");

        var elsewhere = Store.RekeyUiPreferenceRow(From, "inbox.t.agent:third", "third");

        Assert.False(elsewhere.Applied);
        Assert.Equal("moved", elsewhere.Reason);
        Assert.Equal(To, elsewhere.Current!.MovedTo);
        Assert.Null(Row("inbox.t.agent:third"));
    }

    [Theory]
    [InlineData(7, 0)]
    [InlineData(7, 99)]
    [InlineData(8, 0)]
    [InlineData(0, 0)]
    public void AnyWriteToAReKeyedSource_IsRefused_AndToldWhereTheRowWent(long turn, long rev)
    {
        Set("content", S("old", 7, 0), From);
        Store.RekeyUiPreferenceRow(From, To, "new");

        var write = Set("late", S("old", turn, rev, by: "zzz"), From);
        var delete = Delete(S("old", turn, rev), From);

        Assert.False(write.Applied);
        Assert.Equal("moved", write.Reason);
        Assert.Equal(To, write.Current!.MovedTo);
        Assert.False(delete.Applied);
    }

    [Fact]
    public void Rekey_WithNothingToMove_StillFencesTheOldKey()
    {
        var result = Store.RekeyUiPreferenceRow(From, To, "new");

        Assert.True(result.Applied);
        Assert.Null(result.Current);
        Assert.Equal(To, Row(From)!.MovedTo);
        Assert.False(Set("late", S("old", 1, 0), From).Applied);
    }

    /// <summary>
    /// A task row belongs to the task, so a new worker without a resume needs no re-key: the
    /// worker generation rises inside the turn number (gen · 2²⁰ + workerTurn), and the old
    /// worker's late write is a lower turn.
    /// </summary>
    [Fact]
    public void ATaskGivenANewWorker_IsReplacedByTheNewWorkersFirstTurn_AndTheOldWorkersLateWriteIsStale()
    {
        const string task = "inbox.t.task:t1";
        static long Encode(long gen, long workerTurn) => gen * (1L << 20) + workerTurn;
        Set("worker 1 turn 7", S("t1", Encode(1, 7), 0), task);

        Assert.True(Set("worker 2 turn 1", S("t1", Encode(2, 1), 0), task).Applied);
        var late = Set("worker 1 turn 8", S("t1", Encode(1, 8), 0), task);

        Assert.False(late.Applied);
        Assert.Equal("stale-turn", late.Reason);
    }

    // -- listing ---------------------------------------------------------------------

    [Fact]
    public void List_IsAKeyRange_SoAnUnderscoreInThePrefixIsLiteral()
    {
        Set("a", S("i", 1, 0), "inbox.t.cmd:p_1:e1");
        Set("b", S("i", 1, 0), "inbox.t.cmd:pX1:e1");
        Store.SetUiPreference("sidebar.width", "240");

        var rows = Store.ListUiPreferenceRows("inbox.t.cmd:p_").Rows;

        Assert.Equal(new[] { "inbox.t.cmd:p_1:e1" }, rows.Select(r => r.Key));
        Assert.DoesNotContain(Store.ListUiPreferenceRows("inbox.").Rows, r => r.Key == "sidebar.width");
    }

    [Fact]
    public void List_AfterSeq_ReturnsOnlyWhatChanged_IncludingDeletes()
    {
        Set("one", S("i", 1, 0), "inbox.t.a");
        Set("two", S("i", 1, 0), "inbox.t.b");
        var first = Store.ListUiPreferenceRows("inbox.");
        Assert.Equal(2, first.Rows.Count);

        Delete(S("i", 1, 1), "inbox.t.a");
        var next = Store.ListUiPreferenceRows("inbox.", first.MaxSeq);

        var changed = Assert.Single(next.Rows);
        Assert.Equal("inbox.t.a", changed.Key);
        Assert.True(changed.Deleted);
        Assert.True(next.MaxSeq > first.MaxSeq);
        Assert.Empty(Store.ListUiPreferenceRows("inbox.", next.MaxSeq).Rows);
    }

    /// <summary>
    /// A write that races a list: its sequence is assigned inside its own transaction, so a list
    /// that ran first reports a <c>maxSeq</c> below it and the next incremental list returns it.
    /// Nothing written during the race is lost between two listings.
    /// </summary>
    [Fact]
    public void AWriteRacingAList_IsReturnedByTheNextList()
    {
        var seen = new HashSet<string>();
        long after = 0;
        var writer = Task.Run(() =>
        {
            for (var i = 0; i < 200; i++) Set($"v{i}", S("i", 1, 0), $"inbox.t.k{i:D3}");
        });
        while (!writer.IsCompleted)
        {
            var listing = Store.ListUiPreferenceRows("inbox.", after);
            foreach (var r in listing.Rows) seen.Add(r.Key);
            // Every returned row is at or below the maxSeq read with it.
            Assert.All(listing.Rows, r => Assert.True(r.Seq <= listing.MaxSeq));
            after = listing.MaxSeq;
        }
        writer.GetAwaiter().GetResult();
        foreach (var r in Store.ListUiPreferenceRows("inbox.", after).Rows) seen.Add(r.Key);

        Assert.Equal(200, seen.Count);
    }

    // -- migration ---------------------------------------------------------------------

    [Fact]
    public void Upgrade_FromV12_KeepsPlainPreferences_AndTheyReadAsBefore()
    {
        using var old = SessionStoreFixture.AtSchemaVersion(12);
        old.SeedUiPref("sidebar.width", "300");

        var store = old.OpenStore();

        Assert.Equal(SessionStore.LatestSchemaVersion, store.GetSchemaVersion());
        Assert.Equal("300", store.GetUiPreference("sidebar.width"));
        var row = old.GetRawRow("ui_preferences", "key", "sidebar.width")!;
        foreach (var column in new[] { "inc", "turn", "rev", "writer", "seq", "deleted_at", "moved_to" })
            Assert.Null(row[column]);

        // The counter starts at zero and the first stamped write takes 1.
        Assert.Equal(0, store.ListUiPreferenceRows("inbox.").MaxSeq);
        Assert.Equal(1, store.WriteUiPreferenceRow(Key, "x", S("a1", 1, 0)).Current!.Seq);
    }

    [Fact]
    public void ThePlainSet_TakesASequence_SoAnIncrementalListSeesIt()
    {
        var before = Store.ListUiPreferenceRows("").MaxSeq;
        Store.SetUiPreference("sidebar.width", "240");

        var listing = Store.ListUiPreferenceRows("sidebar.", before);

        Assert.Equal("240", Assert.Single(listing.Rows).Value);
    }

    [Fact]
    public void TheDecision_IsAPureFunction_OfTheStoredRowAndTheStamp()
    {
        UiPreferenceRow Live(string inc, long turn, long rev, string by) => new(Key, "v", inc, turn, rev, by, false, null, 1);

        Assert.Null(SessionStore.DecideUiPreferenceWrite(null, S("a", 0, 0)));
        Assert.Equal("moved", SessionStore.DecideUiPreferenceWrite(
            new UiPreferenceRow(Key, "", "a", 1, 0, "w", true, To, 1), S("a", 9, 9)));
        Assert.Equal("other-incarnation", SessionStore.DecideUiPreferenceWrite(
            new UiPreferenceRow(Key, "v", null, null, null, null, false, null, null), S("a", 1, 0)));
        Assert.Null(SessionStore.DecideUiPreferenceWrite(Live("a", 1, 1, "w"), S("a", 1, 2)));
        Assert.Equal("older-revision", SessionStore.DecideUiPreferenceWrite(Live("a", 1, 1, "w"), S("a", 1, 1, "w")));
    }

    [Fact]
    public void ARowWrittenWithPooledConnectionsOff_IsWhatTheStoreReadsBack()
    {
        Set("v", S("a1", 2, 3));
        using var connection = new SqliteConnection($"Data Source={_fixture.DbPath};Pooling=False");
        connection.Open();
        using var cmd = connection.CreateCommand();
        cmd.CommandText = "SELECT inc, turn, rev, writer, seq FROM ui_preferences WHERE key = @k";
        cmd.Parameters.AddWithValue("@k", Key);
        using var reader = cmd.ExecuteReader();
        Assert.True(reader.Read());
        Assert.Equal(("a1", 2L, 3L, "w1"), (reader.GetString(0), reader.GetInt64(1), reader.GetInt64(2), reader.GetString(3)));
        Assert.False(reader.IsDBNull(4));
    }
}
