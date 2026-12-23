using System.Globalization;
using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace BeagleTerm.SessionServer;

/// <summary>
/// What this host accepted for other hosts, and what it knows of them (docs/features/process-messaging.md, "Across hosts";
/// modelled in tests/Statewalk/models/outbox-*.kdl). Tables beside the mailboxes in <c>posts.db</c>, opened as they are
/// (<see cref="MailboxStore.Open"/>): synced commits, additive, so an older daemon ignores them and they wait for the newer one.
///
/// <list type="bullet">
/// <item><b>outbox</b>: one row per item, from the moment its sender is told "queued". <c>queued</c> → <c>delivered</c> or
/// <c>refused</c>; <c>expired</c> after <see cref="OfferedFor"/>. <c>sent</c> is an item one courier claimed (<see cref="Claim"/>): for
/// a receiver that cannot tell a repeat, and for one that is wanted now or not at all. <c>uncertain</c>: nobody can say whether it arrived.</item>
/// <item><b>inbox_outcomes</b>: the ids other hosts' items arrived under, and the answer each was given.</item>
/// <item><b>peers</b>: the hosts a window has connected this one to, and what they are called.</item>
/// <item><b>process_successors</b>: which process went on with an ended agent's conversation, for mail that was on its way.</item>
/// </list>
/// Nothing is cached: during a live upgrade two daemons have the file open, and each sees what the other wrote.
/// </summary>
internal sealed partial class DeliveryStore(MailboxStore file, TimeProvider? time = null)
{
    internal const int MaxWaiting = 5000;
    internal const int MaxWaitingPerHost = 500;
    internal const long MaxWaitingChars = 32L * 1024 * 1024;
    internal const int SettledKept = 2000;
    internal static readonly TimeSpan SettledFor = TimeSpan.FromDays(7);
    /// <summary>An item that ended is there this long whatever its number, so whoever waited for its end finds how it ended.</summary>
    internal static readonly TimeSpan EndedJustNow = TimeSpan.FromHours(1);
    /// <summary>
    /// How long an item is offered, by this daemon's clock. A clock that jumps ends it early (its sender is told) or late; it
    /// cannot make it arrive twice, because the receiver counts no days (<see cref="Forget"/>).
    /// </summary>
    internal static readonly TimeSpan OfferedFor = TimeSpan.FromDays(90);
    /// <summary>Ids kept per sending host beyond the ones it may still offer.</summary>
    internal int OutcomesKept { get; init; } = 2000;
    internal const int MaxOrigins = 64;
    internal const int MaxPeers = 256;
    internal const int MaxNames = 16;
    internal const int MaxSuccessors = 4096;
    internal const int MaxPhoneServices = 16;
    /// <summary>
    /// An item the other daemon fails on, while it can take others, ends after this many tries over at least <see cref="FailingFor"/>:
    /// what comes after it in its conversation does not wait for the 90 days.
    /// </summary>
    internal const int MaxFailures = 10;
    internal static readonly TimeSpan FailingFor = TimeSpan.FromHours(1);
    /// <summary>Why an item is <see cref="Uncertain"/> that a current daemon was handed: it failed on it every time.</summary>
    internal const string Failing = "failing";
    internal const int PageItems = 50;
    internal const int PageChars = 512 * 1024;

    internal const string KindMessage = "message";
    internal const string ClassRecord = "record";

    internal const string Queued = "queued";
    internal const string Sent = "sent";
    internal const string Delivered = "delivered";
    internal const string Refused = "refused";
    internal const string Uncertain = "uncertain";
    internal const string Expired = "expired";

    /// <summary>The id of a host whose daemon is too old to have one: what the window calls it.</summary>
    internal const string OldHostPrefix = "old:";

    private static readonly JsonSerializerOptions Json = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };
    private readonly object _lock = new();
    private string? _hostId;
    private bool _ready;
    private int _takenSinceForget;

    internal TimeProvider Time { get; } = time ?? TimeProvider.System;
    internal DateTime Now => Time.GetUtcNow().UtcDateTime;

    /// <summary>Stands first in a text a secret was taken out of, so its recipient knows that it is not what was written.</summary>
    internal const string RemovedMark = "[BeagleTerm removed what looked like a secret from this message. Its sender was told.]\n";

    /// <param name="To">The recipient as the sender named it, resolved on the other host when the item arrives.</param>
    /// <param name="Redacted">What looked like a secret was taken out of the text, which says so (<see cref="RemovedMark"/>).</param>
    /// <param name="Data">What an answer or a setting carries (<see cref="DeliveryKinds"/>); null for a message.</param>
    internal sealed record Body(string To, string Text, string? Thread, string? ReplyTo, bool Redacted = false, JsonElement? Data = null);

    /// <summary>Who sent it, as this daemon proved it when it accepted the item. Never a token.</summary>
    /// <param name="On">For what the user gave: the kind of client (<see cref="ClientKinds"/>).</param>
    /// <param name="Device">For what the user gave on a paired device: which, so that revoking the device takes it back.</param>
    internal sealed record Actor(string Address, string? ProcessId, string? PaneId, string? Name, string? Label, bool Verified,
        string? On = null, string? Device = null);

    /// <summary>The receiving daemon's answer.</summary>
    internal sealed record Outcome(string State, string? Reason = null, string? Detail = null, string? Address = null,
        string? ProcessId = null, string? MessageId = null);

    internal sealed record Item(string Id, long Seq, string ToHost, string Stream, string Kind, string Class, Body Body, Actor Actor,
        DateTime CreatedAt, string State, Outcome? Outcome, DateTime? SettledAt, string? LiveFor = null)
    {
        public bool IsSettled => State is not (Queued or Sent);
    }

    /// <param name="After">The item of the same stream that is on offer before this one; null when none is.</param>
    internal sealed record Offer(Item Item, string? After);

    /// <param name="Exact">Names only this host goes by: its bridge key and connection key.</param>
    /// <param name="Names">Every name it answers to.</param>
    /// <param name="Shared">Another machine has the same id now (a copied disk): which names are its own is only what is said last.</param>
    /// <param name="Takes">Its daemon takes hand-overs (<c>delivery.accept</c>); false: through <c>msg.relay</c> only.</param>
    /// <param name="Given">It also takes answers and settings (<see cref="DeliveryKinds.Given"/>); null: no window has said.</param>
    internal sealed record Peer(string HostId, string Label, IReadOnlyList<string> Exact, IReadOnlyList<string> Names, bool Takes, bool Shared = false, bool? Given = null)
    {
        /// <summary>It was too old for answers and settings when a window last reached it.</summary>
        [System.Text.Json.Serialization.JsonIgnore] public bool NeedsUpdate => !Takes || Given == false;
    }

    // ---- this host ----------------------------------------------------------------------------

    /// <summary>
    /// This host's id: random, made once per data directory, never the machine's name. In a file of its own (<c>host-id</c>), so
    /// that a lost or restored <c>posts.db</c> is still this host to the ones that have mail for it. Null (logged) when it can be
    /// neither read nor made.
    /// </summary>
    internal string? HostId()
    {
        lock (_lock)
        {
            if (_hostId is not null) return _hostId;
            var path = Path.Combine(Path.GetDirectoryName(file.DbPath)!, "host-id");
            try
            {
                if (ReadHostId(path) is { } known) return _hostId = known;
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                // Whole on disk before it has its name; of two daemons that make one at once, the first one's counts.
                var temp = $"{path}.{RandomHex()}.tmp";
                try
                {
                    using (var f = new FileStream(temp, FileMode.CreateNew))
                    {
                        f.Write(System.Text.Encoding.ASCII.GetBytes("h-" + RandomHex()));
                        f.Flush(flushToDisk: true);
                    }
                    try { File.Move(temp, path, overwrite: false); }
                    catch (IOException) when (File.Exists(path)) { }
                }
                finally { File.Delete(temp); }
                return _hostId = ReadHostId(path) ?? throw new InvalidDataException("host-id holds no id");
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
            {
                ServerLog.Log($"deliveries: this host's id could not be read or made ({ex.GetType().Name}: {ex.Message})");
                return null;
            }
        }
    }

    /// <summary>
    /// Gives this host a new id, because another machine has the same one (a copied disk). What waits here stays and is sent under the new
    /// id; a receiver knows an item by its own id whichever host brings it (<see cref="OutcomeOf"/>), so what both machines
    /// hold arrives once. False (logged) when it could not be saved: the old one stays.
    /// </summary>
    internal bool NewHostId()
    {
        lock (_lock)
        {
            var path = Path.Combine(Path.GetDirectoryName(file.DbPath)!, "host-id");
            var temp = $"{path}.{RandomHex()}.tmp";
            try
            {
                using (var f = new FileStream(temp, FileMode.CreateNew))
                {
                    f.Write(System.Text.Encoding.ASCII.GetBytes("h-" + RandomHex()));
                    f.Flush(flushToDisk: true);
                }
                File.Move(temp, path, overwrite: true);
                var was = _hostId;
                _hostId = ReadHostId(path);
                // Under its old id it is another host now, and not one a window reaches by this host's names.
                if (was is not null) Do("the old host id", 0, db => Run(db, null, "DELETE FROM peers WHERE host_id = $h", ("$h", was)));
                return _hostId is not null;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                ServerLog.Log($"deliveries: a new id for this host could not be saved ({ex.GetType().Name}: {ex.Message})");
                return false;
            }
            finally
            {
                try { File.Delete(temp); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { ServerLog.Log($"deliveries: {temp} was left ({ex.GetType().Name})"); }
            }
        }
    }

    private static string? ReadHostId(string path) =>
        File.Exists(path) && File.ReadAllText(path).Trim() is var id && IsHostId(id) ? id : null;

    internal static bool IsHostId(string? id) =>
        id is { Length: 34 } && id.StartsWith("h-", StringComparison.Ordinal) && id.AsSpan(2).IndexOfAnyExcept("0123456789abcdef") < 0;

    internal static bool IsItemId(string? id) =>
        id is { Length: 34 } && id.StartsWith("d-", StringComparison.Ordinal) && id.AsSpan(2).IndexOfAnyExcept("0123456789abcdef") < 0;

    private static string RandomHex() => Convert.ToHexStringLower(System.Security.Cryptography.RandomNumberGenerator.GetBytes(16));

    /// <summary>The id of the one item that says something of <paramref name="about"/>, whose own id is random: so is this one, to anybody else.</summary>
    internal static string IdFor(string about) =>
        "d-" + Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(about)).AsSpan(0, 16));

    // ---- sending ------------------------------------------------------------------------------

    /// <summary>
    /// Accepts an item for another host: once this returns one it is on disk, and it is offered until it is settled. Else the
    /// reason it was refused: <c>not-saved</c>, <c>too-large</c>, <c>host-full</c>, <c>outbox-full</c>. A waiting item is never put out for it.
    /// </summary>
    /// <param name="liveFor">
    /// The daemon whose caller waits for the answer and wants it now or not at all. Only that daemon offers the item, a courier must
    /// claim it, and the caller withdraws it (<see cref="Withdraw"/>) when it stops waiting.
    /// </param>
    /// <param name="id">Of an item that may be put here twice and must go once: a repeat is answered with the item as it stands.</param>
    internal (Item? Item, string? Reason) Accept(string toHost, Body body, Actor actor, string? liveFor = null, string? id = null)
    {
        if (!file.HasRoom()) return (null, "not-saved");
        if (Secrets.SecretText.Redact(body.Text) is var clean && clean != body.Text) body = body with { Text = RemovedMark + clean, Redacted = true };
        if (body.Text.Length > ProcessMailboxes.MaxTextChars) return (null, "too-large");
        actor = actor with { Name = Secrets.SecretText.RedactOrNull(actor.Name), Label = Secrets.SecretText.RedactOrNull(actor.Label) };
        // One terminal to one recipient is one conversation: its order is kept. Nothing else waits for it.
        var stream = string.Join('\n', KindMessage, actor.ProcessId ?? actor.Address, body.To);
        var now = Now;
        lock (_lock)
        {
            return Do<(Item?, string?)>("an item for another host", (null, "not-saved"), db =>
            {
                if (id is not null && One(db, id) is { } earlier) return (earlier, null);
                using var tx = db.BeginTransaction();
                if (Full(db, tx, toHost, body.Text.Length) is { } full) return (null, full);
                var item = Insert(db, tx, id ?? "d-" + RandomHex(), toHost, stream, KindMessage, body, actor, now, liveFor);
                tx.Commit();
                return (item, null);
            });
        }
    }

    private static string? Full(SqliteConnection db, SqliteTransaction tx, string toHost, int adding)
    {
        using var cmd = Command(db, tx, $"""
            SELECT COUNT(*), COUNT(CASE WHEN to_host = $h THEN 1 END), COALESCE(SUM(LENGTH(body_json)), 0)
            FROM outbox WHERE state IN ('{Queued}', '{Sent}')
            """, ("$h", toHost));
        using var r = cmd.ExecuteReader();
        r.Read();
        return r.GetInt64(1) >= MaxWaitingPerHost ? "host-full"
            : r.GetInt64(0) >= MaxWaiting || r.GetInt64(2) + adding > MaxWaitingChars ? "outbox-full" : null;
    }

    private static Item Insert(SqliteConnection db, SqliteTransaction tx, string id, string toHost, string stream, string kind, Body body, Actor actor,
        DateTime now, string? liveFor)
    {
        var seq = (long)Scalar(db, tx, """
            INSERT INTO outbox(id, to_host, stream, kind, class, body_json, actor_json, created_at, state, live_for)
            VALUES ($i, $h, $m, $k, $c, $b, $a, $t, $s, NULLIF($l, '')) RETURNING seq
            """, ("$i", id), ("$h", toHost), ("$m", stream), ("$k", kind), ("$c", ClassRecord),
            ("$b", JsonSerializer.Serialize(body, Json)), ("$a", JsonSerializer.Serialize(actor, Json)), ("$t", Stamp(now)), ("$s", Queued), ("$l", liveFor ?? ""))!;
        return new Item(id, seq, toHost, stream, kind, ClassRecord, body, actor, now, Queued, null, null, liveFor);
    }

    /// <summary>
    /// What waits for a host after <paramref name="afterSeq"/>, oldest first, a page at a time, and <c>Floor</c>: no item before it will be offered again.
    /// Each names the item on offer before it in its stream, worked out now: one that was settled, refused or given up since
    /// is never named, so nothing waits behind it. What the user gave is listed only for a courier that knows how to carry it
    /// (<paramref name="given"/>); there an item a courier has in hand is named as well, because it is not settled.
    /// A kind this daemon does not know stays in the file.
    /// </summary>
    internal (IReadOnlyList<Offer> Items, long Floor) Pending(string toHost, long afterSeq = 0, string daemon = "", bool given = false)
    {
        lock (_lock)
        {
            return Do<(IReadOnlyList<Offer>, long)>("what waits for another host", ([], 0), db =>
            {
                var offers = new List<Offer>();
                var chars = 0;
                using (var cmd = Command(db, null, $"""
                    SELECT * FROM (
                      SELECT {Columns}, LAG(id) OVER (PARTITION BY stream ORDER BY seq) FROM outbox
                      WHERE to_host = $h AND class = '{ClassRecord}' AND created_at >= $t AND (live_for IS NULL OR live_for = $d)
                        AND ((kind = '{KindMessage}' AND state = '{Queued}') OR (kind IN ({(given ? DeliveryKinds.GivenSql : "''")}) AND state IN ('{Queued}', '{Sent}'))))
                    WHERE state = '{Queued}' AND seq > $q ORDER BY seq LIMIT {PageItems}
                    """, ("$h", toHost), ("$t", Stamp(Now - OfferedFor)), ("$d", daemon), ("$q", afterSeq)))
                using (var r = cmd.ExecuteReader())
                    while (r.Read() && chars < PageChars)
                    {
                        var item = Read(r);
                        chars += item.Body.Text.Length;
                        offers.Add(new Offer(item, r.IsDBNull(ColumnCount) ? null : r.GetString(ColumnCount)));
                    }
                var floor = (long)Scalar(db, null, $"""
                    SELECT COALESCE((SELECT MIN(seq) FROM outbox WHERE to_host = $h AND state IN ('{Queued}', '{Sent}')),
                                    (SELECT seq + 1 FROM sqlite_sequence WHERE name = 'outbox'), 0)
                    """, ("$h", toHost))!;
                return (offers, floor);
            });
        }
    }

    /// <summary>
    /// Grants an item to one courier, once, before it hands it to a daemon that cannot tell a repeat. From here on nobody
    /// hands it over again: it ends with that courier's report, or <see cref="Uncertain"/>.
    /// </summary>
    internal bool Claim(string id, string claimer)
    {
        lock (_lock)
            return Do("a claim", false, db => Run(db, null,
                $"UPDATE outbox SET state = '{Sent}', claimed_by = $c WHERE id = $i AND state = '{Queued}'", ("$c", claimer), ("$i", id)) == 1);
    }

    /// <summary>The caller that wanted an item now stopped waiting. False: it is claimed or settled, so it may be there already.</summary>
    internal bool Withdraw(string id)
    {
        lock (_lock)
            return Do("a withdrawal", false, db => Run(db, null, $"DELETE FROM outbox WHERE id = $i AND state = '{Queued}' AND live_for IS NOT NULL", ("$i", id)) == 1);
    }

    /// <summary>Items whose caller waited in another daemon than this one: it is gone, and nobody wants them now.</summary>
    internal void WithdrawOthers(string daemon)
    {
        lock (_lock)
            Do("a withdrawal", 0, db => Run(db, null, $"DELETE FROM outbox WHERE state = '{Queued}' AND live_for IS NOT NULL AND live_for <> $d", ("$d", daemon)));
    }

    /// <summary>
    /// The other daemon failed on this item and can take others. Past <see cref="MaxFailures"/> over <see cref="FailingFor"/> it ends, as
    /// <see cref="Uncertain"/>: a daemon that failed may still have saved it. Returns it when this ended it.
    /// </summary>
    internal Item? Failed(string id)
    {
        lock (_lock)
        {
            Do("a failed hand-over", 0, db => Run(db, null, $"""
                UPDATE outbox SET failures = failures + 1, failing_since = CASE WHEN failing_since <= $t THEN failing_since ELSE $t END
                WHERE id = $i AND state = '{Queued}'
                """, ("$i", id), ("$t", Stamp(Now))));
            return End($"state = '{Queued}' AND id = $x AND failures >= {MaxFailures} AND failing_since <= '{Stamp(Now - FailingFor)}'",
                id, new Outcome(Uncertain, Failing)).FirstOrDefault();
        }
    }

    /// <summary>Takes a claim back: the courier says the item was not handed over.</summary>
    internal bool Unclaim(string id, string claimer)
    {
        lock (_lock)
            return Do("a claim", false, db => Run(db, null,
                $"UPDATE outbox SET state = '{Queued}', claimed_by = NULL WHERE id = $i AND state = '{Sent}' AND claimed_by = $c", ("$c", claimer), ("$i", id)) == 1);
    }

    /// <summary>
    /// Records how an item ended. The first end stays, but one that was <see cref="Uncertain"/> or given up takes the
    /// answer when it comes after all. Returns the item when this changed it. What the user gave is never uncertain because a courier is: it is on
    /// offer again (<see cref="OfferAgain"/>).
    /// </summary>
    internal Item? Settle(string id, Outcome outcome)
    {
        lock (_lock)
        {
            if (outcome.State == Uncertain) OfferAgain("id = $x", id);
            return Do<Item?>("how an item ended", null, db =>
            {
                var changed = Run(db, null, $"""
                    UPDATE outbox SET state = $s, outcome_json = $o, settled_at = $t, claimed_by = NULL, told = 0
                    WHERE id = $i AND (state IN ('{Queued}', '{Sent}') OR (state IN ('{Uncertain}', '{Expired}') AND $s <> '{Uncertain}'))
                      AND ($s <> '{Uncertain}' OR kind = '{KindMessage}')
                    """, ("$s", outcome.State), ("$o", JsonSerializer.Serialize(outcome, Json)), ("$t", Stamp(Now)), ("$i", id));
                if (changed == 0) return null;
                Trim(db);
                return One(db, id);
            });
        }
    }

    /// <summary>
    /// Items a courier claimed and will not report on are <see cref="Uncertain"/>: <paramref name="claimer"/>'s, or with
    /// <paramref name="exceptDaemon"/> those claimed under another daemon process than this one.
    /// </summary>
    internal IReadOnlyList<Item> Abandon(string? claimer, string? exceptDaemon = null)
    {
        lock (_lock)
        {
            var whose = claimer is not null ? "claimed_by = $x" : "claimed_by NOT LIKE $x || ':%'";
            OfferAgain(whose, claimer ?? exceptDaemon!);
            return End($"state = '{Sent}' AND " + whose, claimer ?? exceptDaemon!, new Outcome(Uncertain));
        }
    }

    /// <summary>Items offered for <see cref="OfferedFor"/> are not offered any more.</summary>
    internal IReadOnlyList<Item> GiveUp()
    {
        lock (_lock) return End($"state = '{Queued}' AND created_at < $x", Stamp(Now - OfferedFor), new Outcome(Expired));
    }

    private IReadOnlyList<Item> End(string where, string value, Outcome outcome) =>
        Do<IReadOnlyList<Item>>("how an item ended", [], db =>
        {
            var ids = new List<string>();
            using (var cmd = Command(db, null, $"""
                UPDATE outbox SET state = $s, outcome_json = $o, settled_at = $t, claimed_by = NULL, told = 0 WHERE {where} RETURNING id
                """, ("$s", outcome.State), ("$o", JsonSerializer.Serialize(outcome, Json)), ("$t", Stamp(Now)), ("$x", value)))
            using (var r = cmd.ExecuteReader())
                while (r.Read()) ids.Add(r.GetString(0));
            return [.. ids.Select(id => One(db, id)!)];
        });

    /// <summary>Items that did not arrive, or may not have, whose sender has not been told.</summary>
    internal IReadOnlyList<Item> Untold()
    {
        lock (_lock)
        {
            return Do<IReadOnlyList<Item>>("whom to tell", [], db =>
            {
                var items = new List<Item>();
                using var cmd = Command(db, null, $"SELECT {Columns} FROM outbox WHERE told = 0 AND state IN ('{Refused}', '{Uncertain}', '{Expired}') ORDER BY seq");
                using var r = cmd.ExecuteReader();
                while (r.Read()) items.Add(Read(r));
                return items;
            });
        }
    }

    internal void Told(string id)
    {
        lock (_lock) Do("who was told", 0, db => Run(db, null, "UPDATE outbox SET told = 1 WHERE id = $i", ("$i", id)));
    }

    internal Item? Get(string id)
    {
        lock (_lock) return Do("an item", null, db => One(db, id));
    }

    /// <summary>Settled items go after <see cref="SettledFor"/> or past <see cref="SettledKept"/>; one whose sender is still to be told
    /// stays, and the text of one that was given up stays until it is past the number.</summary>
    private void Trim(SqliteConnection db) => Run(db, null, $"""
        DELETE FROM outbox WHERE state NOT IN ('{Queued}', '{Sent}') AND (told = 1 OR state = '{Delivered}') AND ((settled_at < $t AND state <> '{Expired}') OR (settled_at < $n AND seq <=
          (SELECT seq FROM outbox WHERE state NOT IN ('{Queued}', '{Sent}') ORDER BY seq DESC LIMIT 1 OFFSET {SettledKept})));
        DELETE FROM outbox_handed WHERE id NOT IN (SELECT id FROM outbox);
        """, ("$t", Stamp(Now - SettledFor)), ("$n", Stamp(Now - EndedJustNow)));

    // ---- receiving ----------------------------------------------------------------------------

    /// <summary>
    /// The answer an item was given; <c>Known</c> is false when it never arrived, null when the file cannot say. Its id is random, so it is
    /// the same item also when another host brought it: one of two machines that had one id, and has a new one now.
    /// </summary>
    internal (bool? Known, Outcome? Outcome) OutcomeOf(string originHost, string id)
    {
        lock (_lock)
        {
            return Do<(bool?, Outcome?)>("an item another host sent", (null, null), db =>
                Scalar(db, null, "SELECT outcome_json FROM inbox_outcomes WHERE id = $i ORDER BY origin_host = $o DESC LIMIT 1", ("$o", originHost), ("$i", id)) is string json
                    ? (true, JsonSerializer.Deserialize<Outcome>(json, Json)) : (false, null));
        }
    }

    internal static MailboxStore.Taken TakenAs(string originHost, string id, long seq, Outcome outcome) =>
        new(originHost, id, seq, JsonSerializer.Serialize(outcome, Json));

    /// <summary>Records the answer to an item that left nothing in a mailbox (a refusal). False: not saved, so it may not be given.</summary>
    internal bool Remember(MailboxStore.Taken taken)
    {
        lock (_lock)
            return Do("an answer", false, db =>
            {
                MailboxStore.SaveTaken(db, null, taken, Now);
                return true;
            });
    }

    /// <summary>
    /// Forgets ids a host will not offer again: before its <paramref name="floor"/>, and not among its newest
    /// <see cref="OutcomesKept"/> (a courier with an old list, or a sender restored from a backup). No clock decides it, so no
    /// clock can make an item arrive twice. A host never heard from again goes when there are more than <see cref="MaxOrigins"/>.
    /// </summary>
    internal void Forget(string originHost, long floor, int every = 256)
    {
        lock (_lock)
        {
            if (++_takenSinceForget < every) return;
            _takenSinceForget = 0;
            Do("which ids to forget", 0, db =>
            {
                Run(db, null, $"""
                    DELETE FROM inbox_outcomes WHERE origin_host = $o AND seq < $f AND n <=
                      (SELECT n FROM inbox_outcomes WHERE origin_host = $o ORDER BY n DESC LIMIT 1 OFFSET {OutcomesKept})
                    """, ("$o", originHost), ("$f", floor));
                return Run(db, null, $"""
                    DELETE FROM inbox_outcomes WHERE origin_host IN
                      (SELECT origin_host FROM inbox_outcomes GROUP BY origin_host ORDER BY MAX(n) DESC LIMIT -1 OFFSET {MaxOrigins})
                    """);
            });
        }
    }

    /// <summary>The process <paramref name="to"/> went on with the conversation of <paramref name="from"/>, which has ended.</summary>
    internal void Succeeded(string from, string to)
    {
        lock (_lock)
            Do("who resumed an agent", 0, db =>
            {
                Run(db, null, "INSERT INTO process_successors(from_process, to_process) VALUES ($f, $t) ON CONFLICT(from_process) DO UPDATE SET to_process = $t",
                    ("$f", from), ("$t", to));
                return Run(db, null, $"""
                    DELETE FROM process_successors WHERE n <= (SELECT n FROM process_successors ORDER BY n DESC LIMIT 1 OFFSET {MaxSuccessors})
                    """);
            });
    }

    /// <summary>The process that has <paramref name="process"/>'s conversation now; itself when nobody resumed it.</summary>
    internal string SuccessorOf(string process)
    {
        lock (_lock)
            return Do("who resumed an agent", process, db =>
            {
                var at = process;
                for (var hop = 0; hop < 64; hop++)
                {
                    if (Scalar(db, null, "SELECT to_process FROM process_successors WHERE from_process = $f", ("$f", at)) is not string next || next == process) break;
                    at = next;
                }
                return at;
            });
    }

    // ---- other hosts --------------------------------------------------------------------------

    /// <summary>What a window on the user's computer said its phone service will show (<see cref="Messaging.CourierProof"/>). The newest are kept.</summary>
    internal void ExpectPhoneService(string expected)
    {
        lock (_lock)
            Do("the phone service", 0, db =>
            {
                Run(db, null, "INSERT INTO phone_services(expected, seen) VALUES ($e, $t) ON CONFLICT(expected) DO UPDATE SET seen = $t", ("$e", expected), ("$t", Stamp(Now)));
                return Run(db, null, $"DELETE FROM phone_services WHERE expected NOT IN (SELECT expected FROM phone_services ORDER BY seen DESC LIMIT {MaxPhoneServices})");
            });
    }

    internal bool IsPhoneService(string proof)
    {
        lock (_lock)
            return Do("the phone service", false, db =>
                Scalar(db, null, "SELECT 1 FROM phone_services WHERE expected = $e", ("$e", Messaging.CourierProof.Expected(proof))) is not null);
    }

    /// <summary>
    /// Records hosts a window is connected to. What is known of a host is added to, never replaced: two windows may call it
    /// by different names. A host that had no id of its own (<see cref="OldHostPrefix"/>) and now has one keeps its mail, and so does one
    /// of two machines that shared an id. True: what one of them takes has changed.
    /// </summary>
    internal bool Seen(IReadOnlyCollection<Peer> hosts)
    {
        if (hosts.Count == 0) return false;
        lock (_lock)
        {
            return Do("the hosts a window reaches", false, db =>
            {
                var changed = false;
                using var tx = db.BeginTransaction();
                foreach (var h in hosts)
                {
                    var was = Peers(db, tx).FirstOrDefault(p => p.HostId == h.HostId);
                    var now = (h.Shared ? h : h with { Exact = Union(h.Exact, was?.Exact), Names = Union(h.Names, was?.Names) }) with { Given = h.Given ?? was?.Given };
                    changed |= now.NeedsUpdate != was?.NeedsUpdate;
                    Run(db, tx, """
                        INSERT INTO peers(host_id, names_json, last_seen, takes) VALUES ($i, $n, $t, $d)
                        ON CONFLICT(host_id) DO UPDATE SET names_json = $n, last_seen = $t, takes = $d
                        """, ("$i", now.HostId), ("$n", JsonSerializer.Serialize(now, Json)), ("$t", Stamp(Now)), ("$d", now.Takes ? 1 : 0));
                    if (h.HostId.StartsWith(OldHostPrefix, StringComparison.Ordinal)) continue;
                    Run(db, tx, $"UPDATE outbox SET to_host = $i WHERE to_host = $o AND state = '{Queued}'", ("$i", h.HostId), ("$o", OldHostPrefix + h.Label));
                    Run(db, tx, "DELETE FROM peers WHERE host_id = $o", ("$o", OldHostPrefix + h.Label));
                }
                Run(db, tx, $"""
                    DELETE FROM peers WHERE host_id NOT IN (SELECT host_id FROM peers ORDER BY last_seen DESC LIMIT {MaxPeers})
                      AND host_id NOT IN (SELECT to_host FROM outbox WHERE state IN ('{Queued}', '{Sent}'))
                    """);
                tx.Commit();
                return changed;
            });
        }
    }

    internal Peer? PeerOf(string hostId)
    {
        lock (_lock) return Do("a host", null, db => Peers(db, null).FirstOrDefault(p => p.HostId == hostId));
    }

    /// <summary>
    /// The hosts <paramref name="name"/> may mean: by a name only one host has, else by any name. Among several, those
    /// <paramref name="reachable"/> now. One is the answer; none is unknown; several are ambiguous, never "the first".
    /// </summary>
    internal IReadOnlyList<Peer> Find(string name, IReadOnlySet<string> reachable)
    {
        IReadOnlyList<Peer> all;
        lock (_lock) all = Do<IReadOnlyList<Peer>>("a host's name", [], db => Peers(db, null));
        bool Is(string n) => string.Equals(n, name, StringComparison.OrdinalIgnoreCase);
        var hits = all.Where(p => p.HostId == name || p.Exact.Any(Is)).ToList();
        if (hits.Count == 0) hits = all.Where(p => p.Names.Any(Is)).ToList();
        if (hits.Count > 1 && hits.Where(p => reachable.Contains(p.HostId)).ToList() is { Count: 1 } here) hits = here;
        return hits;
    }

    /// <summary>Whether an answer can be read and written here now: what fails while this is true fails for its own reasons.</summary>
    internal bool CanSave()
    {
        lock (_lock)
            return file.HasRoom() && Do("a check", false, db =>
                Run(db, null, "INSERT INTO save_check(id, at) VALUES (1, $t) ON CONFLICT(id) DO UPDATE SET at = $t", ("$t", Stamp(Now))) == 1);
    }

    private static List<string> Union(IEnumerable<string> now, IEnumerable<string>? was) =>
        [.. now.Concat(was ?? []).Distinct(StringComparer.OrdinalIgnoreCase).Take(MaxNames)];

    private static List<Peer> Peers(SqliteConnection db, SqliteTransaction? tx)
    {
        var peers = new List<Peer>();
        using var cmd = Command(db, tx, "SELECT names_json FROM peers ORDER BY last_seen DESC");
        using var r = cmd.ExecuteReader();
        while (r.Read())
            if (JsonSerializer.Deserialize<Peer>(r.GetString(0), Json) is { } p) peers.Add(p);
        return peers;
    }

    // ---- the file -----------------------------------------------------------------------------

    private const string Columns = "id, seq, to_host, stream, kind, class, body_json, actor_json, created_at, state, outcome_json, settled_at, live_for";
    private const int ColumnCount = 13;

    private static Item Read(SqliteDataReader r) => new(r.GetString(0), r.GetInt64(1), r.GetString(2), r.GetString(3), r.GetString(4), r.GetString(5),
        JsonSerializer.Deserialize<Body>(r.GetString(6), Json)!, JsonSerializer.Deserialize<Actor>(r.GetString(7), Json)!, Parse(r.GetString(8)),
        r.GetString(9), r.IsDBNull(10) ? null : JsonSerializer.Deserialize<Outcome>(r.GetString(10), Json), r.IsDBNull(11) ? null : Parse(r.GetString(11)),
        r.IsDBNull(12) ? null : r.GetString(12));

    private static Item? One(SqliteConnection db, string id, SqliteTransaction? tx = null)
    {
        using var cmd = Command(db, tx, $"SELECT {Columns} FROM outbox WHERE id = $i", ("$i", id));
        using var r = cmd.ExecuteReader();
        return r.Read() ? Read(r) : null;
    }

    /// <summary>Fixed width and UTC, so that text order is time order.</summary>
    private static string Stamp(DateTime at) => at.ToUniversalTime().ToString("yyyy-MM-ddTHH:mm:ss.fffffffZ", CultureInfo.InvariantCulture);
    private static DateTime Parse(string at) => DateTime.Parse(at, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind);

    private T Do<T>(string what, T failed, Func<SqliteConnection, T> act)
    {
        try
        {
            using var db = file.Open();
            if (!_ready)
            {
                // seq is never reused (AUTOINCREMENT): it is the order, and the floor the receiver forgets by.
                Run(db, null, """
                    CREATE TABLE IF NOT EXISTS outbox(seq INTEGER PRIMARY KEY AUTOINCREMENT, id TEXT NOT NULL UNIQUE,
                      to_host TEXT NOT NULL, stream TEXT NOT NULL, kind TEXT NOT NULL, class TEXT NOT NULL,
                      body_json TEXT NOT NULL, actor_json TEXT NOT NULL, created_at TEXT NOT NULL, state TEXT NOT NULL,
                      claimed_by TEXT, outcome_json TEXT, settled_at TEXT, told INTEGER NOT NULL DEFAULT 0,
                      live_for TEXT, failures INTEGER NOT NULL DEFAULT 0, failing_since TEXT);
                    CREATE TABLE IF NOT EXISTS outbox_handed(id TEXT PRIMARY KEY);
                    CREATE INDEX IF NOT EXISTS outbox_waiting ON outbox(state, to_host, seq);
                    CREATE TABLE IF NOT EXISTS peers(host_id TEXT PRIMARY KEY, names_json TEXT NOT NULL, last_seen TEXT NOT NULL,
                      takes INTEGER NOT NULL DEFAULT 0);
                    CREATE TABLE IF NOT EXISTS process_successors(n INTEGER PRIMARY KEY AUTOINCREMENT,
                      from_process TEXT NOT NULL UNIQUE, to_process TEXT NOT NULL);
                    CREATE INDEX IF NOT EXISTS inbox_outcomes_id ON inbox_outcomes(id);
                    CREATE TABLE IF NOT EXISTS phone_services(expected TEXT PRIMARY KEY, seen TEXT NOT NULL);
                    CREATE TABLE IF NOT EXISTS removed_devices(n INTEGER PRIMARY KEY AUTOINCREMENT, device TEXT NOT NULL UNIQUE);
                    CREATE TABLE IF NOT EXISTS save_check(id INTEGER PRIMARY KEY, at TEXT NOT NULL);
                    """);
                _ready = true;
            }
            return act(db);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            _ready = false;
            ServerLog.Log($"deliveries: {what} could not be read or saved ({ex.GetType().Name}: {ex.Message})");
            return failed;
        }
    }

    private static SqliteCommand Command(SqliteConnection db, SqliteTransaction? tx, string sql, params (string Name, object Value)[] values)
    {
        var cmd = db.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = sql;
        foreach (var (name, value) in values) cmd.Parameters.AddWithValue(name, value);
        return cmd;
    }

    private static int Run(SqliteConnection db, SqliteTransaction? tx, string sql, params (string Name, object Value)[] values)
    {
        using var cmd = Command(db, tx, sql, values);
        return cmd.ExecuteNonQuery();
    }

    private static object? Scalar(SqliteConnection db, SqliteTransaction? tx, string sql, params (string Name, object Value)[] values)
    {
        using var cmd = Command(db, tx, sql, values);
        return cmd.ExecuteScalar();
    }
}
