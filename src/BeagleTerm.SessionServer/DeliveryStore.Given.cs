using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace BeagleTerm.SessionServer;

/// <summary>
/// What the user gave for another host (<see cref="DeliveryKinds.Given"/>; modelled in tests/Statewalk/models/outbox-answer.kdl and
/// outbox-setting.kdl). The same rows and states as a message's, and three differences:
/// <list type="bullet">
/// <item>Every one is claimed before it is handed over, and one that no courier ever had can be taken back (<see cref="TakeBack"/>).
/// <c>outbox_handed</c> names those a courier had and did not release: they may be there already.</item>
/// <item>One whose courier has gone is on offer again and not <see cref="Uncertain"/>: the daemon it is for knows a repeat.</item>
/// <item>One answer to a question waits; of two changes to one setting that no courier had, the later one.</item>
/// </list>
/// </summary>
internal sealed partial class DeliveryStore
{
    internal const int GivenTold = 50;
    /// <summary>Why an item is <see cref="Uncertain"/> that a device gave which the user has removed since.</summary>
    internal const string Revoked = "revoked";
    internal const string AlreadyWaiting = "already-waiting";
    /// <summary>The device that gave it was removed: what was on its way here as the user did that is not kept.</summary>
    internal const string DeviceRemoved = "device-removed";
    private const int MaxSeen = 16;
    private const int MaxRemovedDevices = 256;

    private const string IsGiven = "kind <> '" + KindMessage + "'";
    private const string Unsettled = "state IN ('" + Queued + "', '" + Sent + "')";
    private const string NotHanded = "id NOT IN (SELECT id FROM outbox_handed)";

    /// <summary>What a setting's item says: the values the user saw, and the one they chose.</summary>
    internal sealed record Setting(IReadOnlyList<string> Seen, string Value)
    {
        internal JsonElement ToJson() => JsonSerializer.SerializeToElement(this, Json);

        internal static Setting? From(JsonElement? data)
        {
            if (data is not { ValueKind: JsonValueKind.Object } d || !d.TryGetProperty("seen", out var seen) || seen.ValueKind != JsonValueKind.Array
                || seen.GetArrayLength() > MaxSeen || seen.EnumerateArray().Any(e => e.ValueKind != JsonValueKind.String)
                || !d.TryGetProperty("value", out var value) || value.ValueKind != JsonValueKind.String) return null;
            return new([.. seen.EnumerateArray().Select(e => e.GetString()!)], value.GetString()!);
        }
    }

    /// <param name="Handed">A courier had it and did not say what became of it: it may be there.</param>
    internal sealed record GivenItem(Item Item, bool Handed);

    /// <summary>
    /// Saves what the user gave for <paramref name="toHost"/>; once this returns an item it is on disk. The same <paramref name="id"/> again is the same item.
    /// <see cref="AlreadyWaiting"/> with the item that waits: the question is answered. Else as <see cref="Accept"/>. A text is never changed
    /// here: one that may not be kept is the caller's to refuse.
    /// </summary>
    internal (Item? Item, string? Reason) Give(string id, string toHost, string kind, Body body, Actor actor)
    {
        if (!file.HasRoom()) return (null, "not-saved");
        var stream = string.Join('\n', kind, body.To);
        var now = Now;
        lock (_lock)
        {
            return Do<(Item?, string?)>("what the user gave for another host", (null, "not-saved"), db =>
            {
                using var tx = db.BeginTransaction();
                if (actor.Device is { } device && Scalar(db, tx, "SELECT 1 FROM removed_devices WHERE device = $d", ("$d", device)) is not null) return (null, DeviceRemoved);
                if (One(db, id, tx) is { } same) return (same, null);
                var before = Last(db, tx, toHost, stream);
                if (DeliveryKinds.IsSetting(kind))
                {
                    // No clock says which change is the newer one: the later one names the values the user went past and the host may still have. One
                    // that no courier had is replaced, and the host still has what the user saw before it. Else the host judges the earlier one
                    // first, and the older value there after that is somebody's own choice, which stays.
                    var replaced = before is { State: Queued } && Run(db, tx, $"DELETE FROM outbox WHERE id = $i AND {NotHanded}", ("$i", before.Id)) == 1;
                    if (before is { State: Queued or Sent or Delivered } && Setting.From(before.Body.Data) is { } was && Setting.From(body.Data) is { } chosen)
                        body = body with { Data = new Setting([.. chosen.Seen.Concat(replaced ? was.Seen : []).Append(was.Value).Distinct(StringComparer.Ordinal).Take(MaxSeen)], chosen.Value).ToJson() };
                }
                else if (before is { IsSettled: false }) return (before, AlreadyWaiting);
                if (Full(db, tx, toHost, JsonSerializer.Serialize(body, Json).Length) is { } full) return (null, full);
                var item = Insert(db, tx, id, toHost, stream, kind, body, actor, now, null);
                tx.Commit();
                return (item, null);
            });
        }
    }

    private static Item? Last(SqliteConnection db, SqliteTransaction tx, string toHost, string stream)
    {
        using var cmd = Command(db, tx, $"SELECT {Columns} FROM outbox WHERE to_host = $h AND stream = $m ORDER BY seq DESC LIMIT 1", ("$h", toHost), ("$m", stream));
        using var r = cmd.ExecuteReader();
        return r.Read() ? Read(r) : null;
    }

    /// <summary>The user takes back what no courier ever had. False: one has it or had it, so it may be there, or it has ended.</summary>
    internal bool TakeBack(string id)
    {
        lock (_lock)
            return Do("what the user took back", false, db => Run(db, null,
                $"DELETE FROM outbox WHERE id = $i AND {IsGiven} AND state = '{Queued}' AND {NotHanded}", ("$i", id)) == 1);
    }

    /// <summary>
    /// The user removed a device: what it gave and no courier had is gone, the rest is never offered again, and nothing more of it is kept, by the
    /// daemon that serves next either (a device paired again has a new id). Returns the latter, which may be there.
    /// </summary>
    internal (int Gone, IReadOnlyList<Item> Uncertain) CancelDevice(string device)
    {
        lock (_lock)
        {
            const string theirs = IsGiven + " AND json_extract(actor_json, '$.device') = $x";
            var gone = Do("a removed device", 0, db =>
            {
                using var tx = db.BeginTransaction();
                Run(db, tx, "INSERT OR IGNORE INTO removed_devices(device) VALUES ($x)", ("$x", device));
                Run(db, tx, $"DELETE FROM removed_devices WHERE n NOT IN (SELECT n FROM removed_devices ORDER BY n DESC LIMIT {MaxRemovedDevices})");
                var n = Run(db, tx, $"DELETE FROM outbox WHERE {theirs} AND state = '{Queued}' AND {NotHanded}", ("$x", device));
                tx.Commit();
                return n;
            });
            return (gone, End($"{theirs} AND {Unsettled}", device, new Outcome(Uncertain, Revoked)));
        }
    }

    /// <summary>What a courier had in hand and will not report on is on offer again, and cannot be taken back any more.</summary>
    private int OfferAgain(string where, string value) => Do("what is offered again", 0, db =>
    {
        using var tx = db.BeginTransaction();
        Run(db, tx, $"INSERT OR IGNORE INTO outbox_handed(id) SELECT id FROM outbox WHERE {IsGiven} AND state = '{Sent}' AND {where}", ("$x", value));
        var n = Run(db, tx, $"UPDATE outbox SET state = '{Queued}', claimed_by = NULL WHERE {IsGiven} AND state = '{Sent}' AND {where}", ("$x", value));
        tx.Commit();
        return n;
    });

    /// <summary>What the user gave and is not settled, and what of it ended last, oldest first.</summary>
    internal IReadOnlyList<GivenItem> GivenItems()
    {
        lock (_lock)
        {
            return Do<IReadOnlyList<GivenItem>>("what the user gave", [], db =>
            {
                var items = new List<GivenItem>();
                using var cmd = Command(db, null, $"""
                    SELECT {Columns}, id IN (SELECT id FROM outbox_handed) FROM outbox WHERE {IsGiven} AND ({Unsettled} OR seq IN
                      (SELECT seq FROM outbox WHERE {IsGiven} AND NOT {Unsettled} AND settled_at >= $t ORDER BY settled_at DESC LIMIT {GivenTold}))
                    ORDER BY seq
                    """, ("$t", Stamp(Now - SettledFor)));
                using var r = cmd.ExecuteReader();
                while (r.Read()) items.Add(new(Read(r), r.GetInt64(ColumnCount) == 1));
                return items;
            });
        }
    }

    internal bool WasHanded(string id)
    {
        lock (_lock) return Do("an item", true, db => Scalar(db, null, "SELECT 1 FROM outbox_handed WHERE id = $i", ("$i", id)) is not null);
    }
}
