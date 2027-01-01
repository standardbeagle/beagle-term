using System.Text.Json;
using BeagleTerm.Store;
using BeagleTerm.Utilities;

namespace BeagleTerm.App.Handlers;

/// <summary>
/// Handles ui:pref:* messages for persisting UI preferences (sidebar width, etc.)
/// to SessionStore. Replaces browser localStorage usage per the no-local-storage rule.
///
/// <para>
/// Two surfaces share the table. The plain one — <c>ui:pref:get</c>, <c>ui:pref:set { key, value }</c>,
/// <c>ui:pref:delete { key }</c>, <c>ui:pref:list</c> with no prefix — is today's preferences, unconditional and unchanged. The
/// stamped one is the rail's thread marks (SPEC §3.7, B8), under <see cref="SessionStore.StampedKeyPrefix"/>
/// only: <c>ui:pref:set { key, value, inc, turn, rev, by }</c> is a conditional write decided by the
/// stored row, <c>ui:pref:delete</c> leaves a tombstone, <c>ui:pref:rekey</c> moves a row to a new
/// incarnation, and <c>ui:pref:list { prefix, afterSeq? }</c> lists incrementally. Every stamped
/// request is answered with <c>{method}:result</c> / <c>{method}:error</c> carrying its ids.
/// </para>
/// </summary>
internal sealed class UiPreferencesHandler : IMessageHandler
{
    // Bounds checked before anything is stored. A thread key is 'inbox.t.' plus a short id; a row's
    // value is one JSON object with at most five past turns.
    internal const int MaxKeyChars = 512;
    internal const int MaxValueChars = 64 * 1024;
    internal const int MaxIncChars = 256;
    internal const int MaxByChars = 128;
    // Stamps reach the page as JS numbers; nothing above 2^53 survives the round trip intact.
    internal const long MaxStampNumber = (1L << 53) - 1;

    /// <summary>Messages written in a chat and not sent (chat-drafts.ts). One goes with its chat; a chat that ended with no window open leaves it.</summary>
    internal const string DraftPrefix = "chat.draft.";
    internal static readonly TimeSpan DraftRetention = TimeSpan.FromDays(60);

    private readonly MessageSender _sender;
    private readonly SessionStore _store;

    public UiPreferencesHandler(MessageSender sender, SessionStore store)
    {
        _sender = sender;
        _store = store;
        ResetForE2eIfAsked(_store, Environment.GetEnvironmentVariable(ResetVariable), BeagleTermPaths.IsDefaultInstance);
        PruneTombstones();
    }

    /// <summary>Set to <c>1</c> by <c>scripts/start-backend-e2e.ps1</c>: start from no UI preferences.</summary>
    internal const string ResetVariable = "BEAGLE_E2E_RESET_UI_PREFS";

    /// <summary>
    /// The E2E backend starts from no UI preferences, as a CI runner's fresh database does. They are
    /// persisted per instance and the e2e instance outlives every run on a box, so one failed test
    /// poisoned every later run there: a collapse test that stopped half way left
    /// <c>sidebar.collapsed=true</c>, the rail drew no process rows, and every spec that counts them
    /// failed on that box until someone deleted the row by hand. run-e2e.ps1 restarts the backend
    /// before each batch, so each batch starts clean. Never on the default instance, whatever the
    /// variable says: those are a user's real preferences.
    /// </summary>
    internal static int ResetForE2eIfAsked(SessionStore store, string? flag, bool isDefaultInstance)
    {
        if (flag != "1") return 0;
        if (isDefaultInstance)
        {
            DiagnosticLog.Log($"[UiPreferences] {ResetVariable}=1 ignored on the default instance");
            return 0;
        }
        try
        {
            var removed = store.ClearUiPreferences();
            DiagnosticLog.Log($"[UiPreferences] {ResetVariable}: cleared {removed} preference row(s)");
            return removed;
        }
        catch (Exception ex)
        {
            DiagnosticLog.Log($"[UiPreferences] {ResetVariable}: reset failed: {ex.Message}");
            return 0;
        }
    }

    private readonly SerialChain _chain = new();

    public void Register(Action<string, Func<JsonElement, Task>> register)
    {
        // sessions.db I/O, so off the read thread and in arrival order (SerialChain): a sidebar drag
        // or a view toggle used to write SQLite on the thread every keystroke waits behind.
        register("ui:pref:get", p => _chain.Enqueue(() => HandleGet(p)));
        register("ui:pref:list", p => _chain.Enqueue(() => HandleList(p)));
        register("ui:pref:set", p => _chain.Enqueue(() => HandleSet(p)));
        register("ui:pref:delete", p => _chain.Enqueue(() => HandleDelete(p)));
        register("ui:pref:rekey", p => _chain.Enqueue(() => HandleRekey(p)));
    }

    /// <summary>
    /// Tombstones refuse a deleted turn for seven days, then go. Done when the backend starts; a
    /// failure costs only disk, so it is logged, never thrown into startup.
    /// </summary>
    private void PruneTombstones()
    {
        try
        {
            var pruned = _store.PruneUiPreferenceTombstones(SessionStore.UiPreferenceTombstoneRetention);
            if (pruned > 0) DiagnosticLog.Log($"[UiPreferences] pruned {pruned} preference tombstone(s)");
            var drafts = _store.PruneUiPreferences(DraftPrefix, DraftRetention);
            if (drafts > 0) DiagnosticLog.Log($"[UiPreferences] dropped {drafts} unsent chat message(s) nobody came back to");
        }
        catch (Exception ex)
        {
            DiagnosticLog.Log($"[UiPreferences] tombstone prune failed: {ex.Message}");
        }
    }

    private void HandleGet(JsonElement payload)
    {
        var ids = RequestIds.From(payload);
        var key = payload.TryGetProperty("key", out var keyEl) ? keyEl.GetString() : null;
        if (string.IsNullOrEmpty(key))
        {
            _sender.ReplyErrorAs("ui:pref:error", ids, "ui:pref:get requires 'key'");
            return;
        }

        var value = _store.GetUiPreference(key);
        // Echo the request's ids so a correlated caller (settingsStore's per-key load) can settle on
        // exactly its own reply; uncorrelated listeners still key on `key`.
        _sender.ReplyAs("ui:pref:value", ids,
            new Dictionary<string, object?> { ["key"] = key, ["value"] = value });
    }

    private void HandleList(JsonElement payload)
    {
        // No prefix: today's uncorrelated listing, a key → value map of live rows.
        if (!payload.TryGetProperty("prefix", out var prefixEl) || prefixEl.ValueKind == JsonValueKind.Null)
        {
            var prefs = _store.GetAllUiPreferences();
            _sender.Send("ui:pref:list:result", new { prefs });
            return;
        }

        const string method = "ui:pref:list";
        var ids = RequestIds.From(payload);
        if (prefixEl.ValueKind != JsonValueKind.String || prefixEl.GetString()!.Length > MaxKeyChars)
        {
            _sender.ReplyError(method, ids, "ui:pref:list 'prefix' must be a string");
            return;
        }
        long? afterSeq = null;
        if (payload.TryGetProperty("afterSeq", out var afterEl) && afterEl.ValueKind != JsonValueKind.Null)
        {
            if (!TryStampNumber(afterEl, out var after))
            {
                _sender.ReplyError(method, ids, "ui:pref:list 'afterSeq' must be a non-negative integer");
                return;
            }
            afterSeq = after;
        }

        var listing = _store.ListUiPreferenceRows(prefixEl.GetString()!, afterSeq);
        _sender.Reply(method, ids, new Dictionary<string, object?>
        {
            ["prefs"] = listing.Rows.Select(RowWire).ToArray(),
            ["maxSeq"] = listing.MaxSeq,
        });
    }

    private void HandleSet(JsonElement payload)
    {
        if (IsStamped(payload))
        {
            HandleStampedWrite("ui:pref:set", payload, delete: false);
            return;
        }

        var key = payload.TryGetProperty("key", out var keyEl) ? keyEl.GetString() : null;
        var value = payload.TryGetProperty("value", out var valEl) ? valEl.GetString() : null;

        if (string.IsNullOrEmpty(key) || value is null)
        {
            _sender.Send("ui:pref:error", new { error = "ui:pref:set requires 'key' and 'value'" });
            return;
        }
        // A thread mark written unconditionally would step around the rule that orders its writers.
        if (SessionStore.IsStampedUiPreferenceKey(key))
        {
            _sender.ReplyErrorAs("ui:pref:error", RequestIds.From(payload),
                "ui:pref:set under 'inbox.' requires 'inc', 'turn', 'rev' and 'by'");
            return;
        }

        _store.SetUiPreference(key, value);
        _sender.Send("ui:pref:saved", new { key });
    }

    private void HandleDelete(JsonElement payload)
    {
        const string method = "ui:pref:delete";
        if (!IsStamped(payload) && TryText(payload, "key", MaxKeyChars, out var key) && !SessionStore.IsStampedUiPreferenceKey(key))
        {
            _store.DeleteUiPreference(key);
            _sender.Reply(method, RequestIds.From(payload), new Dictionary<string, object?> { ["key"] = key });
            return;
        }
        HandleStampedWrite(method, payload, delete: true);
    }

    /// <summary>
    /// <c>ui:pref:set</c> with a stamp, and <c>ui:pref:delete</c>: one rule for both. Replies
    /// <c>{ key, applied, current, reason? }</c>; a refused write leaves the row as it was and hands
    /// it back, so the client can see whether what it sent is already there.
    /// </summary>
    private void HandleStampedWrite(string method, JsonElement payload, bool delete)
    {
        var ids = RequestIds.From(payload);
        if (!TryKey(payload, "key", out var key))
        {
            _sender.ReplyError(method, ids, $"{method} requires a 'key' under 'inbox.'");
            return;
        }
        if (!TryStamp(payload, out var stamp))
        {
            _sender.ReplyError(method, ids, $"{method} requires 'inc', 'turn', 'rev' and 'by'");
            return;
        }
        var value = "";
        if (!delete)
        {
            if (!payload.TryGetProperty("value", out var valueEl) || valueEl.ValueKind != JsonValueKind.String
                || valueEl.GetString()!.Length > MaxValueChars)
            {
                _sender.ReplyError(method, ids, $"{method} requires a string 'value' of at most {MaxValueChars} characters");
                return;
            }
            value = valueEl.GetString()!;
        }

        var result = _store.WriteUiPreferenceRow(key, value, stamp, delete);
        _sender.Reply(method, ids, ResultWire(key, result));
    }

    /// <summary>
    /// <c>ui:pref:rekey { from, to, toInc }</c>: the one operation that changes a row's incarnation.
    /// Replies <c>{ from, to, applied, current, reason? }</c> where <c>current</c> is the row now
    /// under <c>to</c> (or, when refused, the source that already points elsewhere).
    /// </summary>
    private void HandleRekey(JsonElement payload)
    {
        const string method = "ui:pref:rekey";
        var ids = RequestIds.From(payload);
        if (!TryKey(payload, "from", out var from) || !TryKey(payload, "to", out var to)
            || string.Equals(from, to, StringComparison.Ordinal))
        {
            _sender.ReplyError(method, ids, "ui:pref:rekey requires two different keys under 'inbox.'");
            return;
        }
        if (!TryText(payload, "toInc", MaxIncChars, out var toInc))
        {
            _sender.ReplyError(method, ids, "ui:pref:rekey requires 'toInc'");
            return;
        }

        var result = _store.RekeyUiPreferenceRow(from, to, toInc);
        var fields = ResultWire(to, result);
        fields.Remove("key");
        fields["from"] = from;
        fields["to"] = to;
        _sender.Reply(method, ids, fields);
    }

    // -- wire -------------------------------------------------------------------

    private static Dictionary<string, object?> ResultWire(string key, UiPreferenceWriteResult result)
    {
        var fields = new Dictionary<string, object?>
        {
            ["key"] = key,
            ["applied"] = result.Applied,
            ["current"] = result.Current is null ? null : RowWire(result.Current),
        };
        if (result.Reason is not null) fields["reason"] = result.Reason;
        return fields;
    }

    /// <summary>One row as the page reads it: <c>{ key, value, inc, turn, rev, by, deleted, movedTo, seq }</c>.</summary>
    private static Dictionary<string, object?> RowWire(UiPreferenceRow row) => new()
    {
        ["key"] = row.Key,
        ["value"] = row.Value,
        ["inc"] = row.Inc,
        ["turn"] = row.Turn,
        ["rev"] = row.Rev,
        ["by"] = row.By,
        ["deleted"] = row.Deleted,
        ["movedTo"] = row.MovedTo,
        ["seq"] = row.Seq,
    };

    // -- validation -------------------------------------------------------------

    /// <summary>A set that carries any stamp field is a stamped write, and then must carry all four.</summary>
    private static bool IsStamped(JsonElement payload) =>
        payload.TryGetProperty("inc", out _) || payload.TryGetProperty("turn", out _)
        || payload.TryGetProperty("rev", out _) || payload.TryGetProperty("by", out _);

    private static bool TryStamp(JsonElement payload, out UiPreferenceStamp stamp)
    {
        stamp = null!;
        if (!TryText(payload, "inc", MaxIncChars, out var inc) || !TryText(payload, "by", MaxByChars, out var by))
            return false;
        if (!payload.TryGetProperty("turn", out var turnEl) || !TryStampNumber(turnEl, out var turn)) return false;
        if (!payload.TryGetProperty("rev", out var revEl) || !TryStampNumber(revEl, out var rev)) return false;
        stamp = new UiPreferenceStamp(inc, turn, rev, by);
        return true;
    }

    private static bool TryStampNumber(JsonElement el, out long value)
    {
        value = 0;
        return el.ValueKind == JsonValueKind.Number && el.TryGetInt64(out value) && value >= 0 && value <= MaxStampNumber;
    }

    private static bool TryKey(JsonElement payload, string name, out string key)
    {
        if (TryText(payload, name, MaxKeyChars, out key) && SessionStore.IsStampedUiPreferenceKey(key)
            && key.Length > SessionStore.StampedKeyPrefix.Length)
            return true;
        key = "";
        return false;
    }

    private static bool TryText(JsonElement payload, string name, int maxChars, out string text)
    {
        text = "";
        if (!payload.TryGetProperty(name, out var el) || el.ValueKind != JsonValueKind.String) return false;
        var s = el.GetString()!;
        if (string.IsNullOrWhiteSpace(s) || s.Length > maxChars) return false;
        text = s;
        return true;
    }
}
