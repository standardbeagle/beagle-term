using System.Collections;
using System.Text.Json;
using BeagleTerm.PowerShell.Types;

namespace BeagleTerm.SessionServer;

/// <summary>
/// What one console timeline (<see cref="ConsoleProcess"/>) may hold in memory, and how an entry is
/// measured against it.
///
/// <para>
/// The timeline was capped by COUNT alone (10,000 entries), and every <c>sm.output</c> /
/// <c>sm.object</c> / <c>sm.error</c> payload was kept whole. A user-owned manager is never swept,
/// by design, so one <c>Get-Content big.log -Raw</c> stayed resident in the daemon, per pane, until
/// ten thousand later entries pushed it out — for days, in a process that outlives every GUI. Now
/// a timeline has a byte budget (<see cref="MaxBytes"/>, oldest evicted past it) and a single entry
/// is capped (<see cref="MaxEntryChars"/>): a larger payload is kept truncated, with an explicit
/// marker, rather than dropped — the same "bounded, and saying so" rule <see cref="TranscriptStore"/>
/// applies to its lines (it drops one over 4 MB; an entry capped here always fits under that, so
/// the timeline in memory and the one on disk keep the same entry).
/// </para>
/// <para>
/// Two measures come out of ONE walk of the payload (it is about to be serialized for the wire
/// anyway; serializing it a second time just to weigh it would double the hot path's cost):
/// </para>
/// <list type="bullet">
/// <item><b>Characters</b> of the serialized form — what the per-entry cap
/// (<see cref="MaxEntryChars"/>) is about, since it keeps the entry under the transcript's line cap.</item>
/// <item><b>Retained bytes</b> of the live managed graph — what the budget (<see cref="MaxBytes"/>)
/// is about. This used to be the character count too, which under-counted twice over: a .NET string
/// is UTF-16 (two bytes a character, plus a header), and every entry, row, dictionary and boxed
/// number has object overhead the character count never saw. A text-heavy "8 MB" timeline held
/// about 16 MB, an object-heavy one several times that. The byte model below is the CLR's
/// (64-bit) layout, calibrated against measured retention (<c>ConsoleHistoryMemoryProbe</c>).</item>
/// </list>
/// <para>
/// Strings every row shares — a type name, a widget name, property keys (the adapter's member
/// names), the column and action definitions (static templates) — are charged as references only:
/// charging their characters per row would count one string thousands of times.
/// </para>
/// </summary>
internal static class ConsoleHistoryBudget
{
    /// <summary>
    /// Per-timeline budget, in bytes of managed memory (<c>BEAGLE_CONSOLE_HISTORY_BYTES</c>).
    /// Matches the transcript live-file cap, past which older lines move to the archive.
    /// </summary>
    internal static readonly long MaxBytes = ParseEnvLong("BEAGLE_CONSOLE_HISTORY_BYTES", 8L * 1024 * 1024);

    /// <summary>
    /// How many output and object rows ONE execution keeps in the timeline
    /// (<c>BEAGLE_CONSOLE_HISTORY_ROWS</c>); past it the rest are counted, not kept, and a
    /// <see cref="BeagleTerm.Sessions.HistoryEntryKind.Truncated"/> entry says so. Every row is its own entry, so a
    /// 10,000-file <c>ls</c> used to fill the entry cap by itself: it evicted every earlier command
    /// AND its own Command entry, and a reload, having no command to hang the rows on, dropped
    /// them all — 5.8 MB of reply that restored nothing. Capped, the listing restores its first rows
    /// under a marker and the commands before it survive.
    /// </summary>
    internal static readonly int MaxRowsPerExecution =
        (int)Math.Clamp(ParseEnvLong("BEAGLE_CONSOLE_HISTORY_ROWS", 2000), 1, int.MaxValue);

    /// <summary>The largest single payload kept whole, in characters.</summary>
    internal const int MaxEntryChars = 1024 * 1024;

    /// <summary>
    /// Retained cost of an entry around its payload, in bytes: the <c>HistoryEntryModel</c> (64),
    /// its 32-character id string (88), and its slot in the timeline's queue (16, about 24 once the
    /// doubling queue's slack is averaged in). The execution id is shared by every entry of an
    /// execution, so it is a reference here, not a string.
    /// </summary>
    internal const int EntryOverhead = 176;

    /// <summary>What an opaque value (an anonymous system event, a number) is charged, in characters.</summary>
    private const int OpaqueValueChars = 64;

    /// <summary>
    /// What an opaque value is charged, in bytes: a small anonymous object with a few fields (a
    /// boxed number is 24; the daemon's system events are a handful of references).
    /// </summary>
    private const int OpaqueValueBytes = 64;

    /// <summary>A boxed primitive (int, long, double, bool) — header plus an 8-byte payload.</summary>
    private const int BoxBytes = 24;

    /// <summary>
    /// An <see cref="ObjectData"/> object itself: header plus nine references, an enum and a bool.
    /// </summary>
    private const int ObjectDataBytes = 96;

    /// <summary>An <see cref="OutputBlock"/> object itself: header, content reference, stream, timestamp.</summary>
    private const int OutputBlockBytes = 40;

    /// <summary>
    /// Retained bytes of a .NET string of <paramref name="length"/> characters (UTF-16, 8-aligned).
    /// An empty string is <see cref="string.Empty"/>, shared, so it costs nothing of its own.
    /// </summary>
    internal static long StringBytes(int length) => length == 0 ? 0 : (22L + 2L * length + 7) & ~7L;

    /// <summary>A <c>List&lt;T&gt;</c> of reference-typed items: the list object, and its array (8 per slot).</summary>
    private static long ListBytes(int count) => 32 + (count == 0 ? 0 : 24 + 8L * count);

    /// <summary>
    /// A <c>Dictionary&lt;string, object?&gt;</c>: the object (80), its bucket array (4 a slot) and
    /// entry array (24 a slot: hash, next, key, value), with the slack of a prime-sized table.
    /// </summary>
    private static long DictionaryBytes(int count) => count == 0 ? 80 : 80 + 48 + 28L * count + 28L * (count / 8);

    /// <summary>
    /// A payload kept as a <see cref="JsonElement"/> (a seeded entry): its document's UTF-8 copy
    /// (about a byte a character) plus the parse metadata (12 bytes a token, about one token per
    /// eight bytes of an object payload), plus the document object.
    /// </summary>
    internal static long JsonElementBytes(long chars) => 96 + chars + chars * 3 / 2;

    /// <summary>
    /// Retained bytes of an entry seeded from a persisted transcript line of <paramref name="lineChars"/>
    /// characters: its payload is a boxed <see cref="JsonElement"/> over a document of its own (the
    /// line's length bounds the payload's), and — unlike a live entry — its execution id is a
    /// string of its own, read from the line.
    /// </summary>
    internal static long SeededEntryBytes(int lineChars, string? executionId) =>
        EntryOverhead + (executionId is null ? 0 : StringBytes(executionId.Length)) + 32 + JsonElementBytes(lineChars);

    private const int MaxWalkDepth = 16;

    /// <summary>
    /// Returns <paramref name="data"/>, or a truncated copy of it when it is over
    /// <paramref name="maxChars"/> characters, and the estimated retained bytes of the entry that
    /// will hold what is returned (payload plus <see cref="EntryOverhead"/>).
    /// </summary>
    internal static object? Cap(object? data, out long bytes, int maxChars = MaxEntryChars)
    {
        var (size, retained) = Measure(data, maxChars + 1L);
        if (size <= maxChars)
        {
            bytes = retained + EntryOverhead;
            return data;
        }

        object? capped = data switch
        {
            string s => TruncateText(s, maxChars),
            OutputBlock block => block with { Content = TruncateText(block.Content, maxChars) },
            ObjectData obj => obj with
            {
                // The object cannot be cut in half and still be the object, so it is kept as a
                // plain one that says what it was. Generic, and without its widget: a git-status
                // widget handed a property bag it does not recognise renders blank.
                TypeName = Clip(obj.TypeName, 512),
                DisplayName = Clip(obj.DisplayName, 4096),
                Path = obj.Path is null ? null : Clip(obj.Path, 4096),
                Kind = ObjectKind.Generic,
                Widget = null,
                IsExpandable = false,
                Children = null,
                Columns = new(),
                ColumnValues = new(),
                Actions = new(),
                Properties = new() { ["truncated"] = Marker(size) },
            },
            _ => Marker(size),
        };
        bytes = EntryBytes(capped);
        return capped;
    }

    /// <summary>Estimated retained bytes of an entry holding <paramref name="data"/> (payload plus envelope).</summary>
    internal static long EntryBytes(object? data) => Measure(data, long.MaxValue).Bytes + EntryOverhead;

    /// <summary>The in-band notice an entry carries when it was cut.</summary>
    internal static string Marker(long approxChars) =>
        $"[beagleterm: output of {approxChars}+ characters truncated in the session history]";

    private static string TruncateText(string s, int maxChars)
    {
        if (s.Length <= maxChars) return s;
        var keep = maxChars;
        // Never split a surrogate pair: half of one is not valid UTF-16 and serializes as garbage.
        if (keep > 0 && char.IsHighSurrogate(s[keep - 1])) keep--;
        return string.Concat(s.AsSpan(0, keep), "\n", Marker(s.Length));
    }

    private static string Clip(string s, int max) =>
        s.Length <= max ? s : TruncateText(s, max);

    /// <summary>
    /// Estimated serialized size of <paramref name="data"/>, in characters. Stops walking once the
    /// running total passes <paramref name="stopAt"/> (the answer is then "at least that much"), so
    /// weighing a huge object costs no more than deciding it is too big.
    /// </summary>
    internal static long Estimate(object? data, long stopAt = long.MaxValue) => Measure(data, stopAt).Chars;

    /// <summary>
    /// Both measures of <paramref name="data"/> in one walk: serialized characters, and retained
    /// managed bytes. The walk stops once the characters pass <paramref name="stopAtChars"/>
    /// (both answers are then "at least that much").
    /// </summary>
    internal static (long Chars, long Bytes) Measure(object? data, long stopAtChars = long.MaxValue)
    {
        var m = new Measurement(stopAtChars);
        Walk(data, 0, ref m);
        return (m.Chars, m.Bytes);
    }

    private struct Measurement(long stopAt)
    {
        public long Chars;
        public long Bytes;

        // Methods rather than `m.Chars += …` at each call: a compound assignment to a member reads
        // exactly like an event subscription, and the event-subscription lint cannot tell them apart.
        public void AddChars(long chars) => Chars += chars;
        public void AddBytes(long bytes) => Bytes += bytes;
        public readonly long StopAt = stopAt;
        public readonly bool Done => Chars > StopAt;
    }

    private static void Walk(object? value, int depth, ref Measurement m)
    {
        if (m.Done) return;
        if (depth > MaxWalkDepth) { m.AddChars(OpaqueValueChars); m.AddBytes(OpaqueValueBytes); return; }

        switch (value)
        {
            case null:
                m.AddChars(4);
                return;
            case string s:
                m.AddChars(s.Length + 2);
                m.AddBytes(StringBytes(s.Length));
                return;
            case OutputBlock block:
                m.AddChars(block.Content.Length + 64);
                m.AddBytes(OutputBlockBytes + StringBytes(block.Content.Length));
                return;
            case ObjectData obj:
                m.AddChars(128 + obj.Id.Length + obj.TypeName.Length + obj.DisplayName.Length
                           + (obj.Path?.Length ?? 0) + (obj.Widget?.Length ?? 0));
                // Id, display name and path are the row's own; type name and widget are shared.
                m.AddBytes(ObjectDataBytes + StringBytes(obj.Id.Length) + StringBytes(obj.DisplayName.Length)
                           + (obj.Path is { } path ? StringBytes(path.Length) : 0)
                           + DictionaryBytes(obj.Properties.Count)
                           + ListBytes(obj.Columns.Count) + ListBytes(obj.ColumnValues.Count) + ListBytes(obj.Actions.Count));
                foreach (var (key, v) in obj.Properties)
                {
                    m.AddChars(key.Length + 4);
                    Walk(v, depth + 1, ref m);
                    if (m.Done) return;
                }
                // Column and action definitions come from shared templates: references only.
                foreach (var c in obj.Columns) m.AddChars(c.Name.Length + c.Label.Length + 48);
                foreach (var cv in obj.ColumnValues)
                {
                    m.AddChars(cv.Length + 3);
                    m.AddBytes(StringBytes(cv.Length));
                }
                foreach (var a in obj.Actions)
                    m.AddChars(a.Icon.Length + a.Label.Length + a.Title.Length + a.ActionType.Length + a.Value.Length + 80);
                if (obj.Children is { } children)
                {
                    m.AddBytes(ListBytes(children.Count));
                    foreach (var child in children)
                    {
                        Walk(child, depth + 1, ref m);
                        if (m.Done) return;
                    }
                }
                return;
            case JsonElement el:
                // Seeded entries carry their payload as a JsonElement. Rare on the live path.
                if (el.ValueKind is JsonValueKind.Undefined) { m.AddChars(4); return; }
                var raw = el.GetRawText().Length;
                m.AddChars(raw);
                m.AddBytes(JsonElementBytes(raw));
                return;
            case IDictionary dict:
                // Keys are member names (or a hashtable's own) — charged as references.
                m.AddBytes(DictionaryBytes(dict.Count));
                foreach (DictionaryEntry e in dict)
                {
                    m.AddChars((e.Key?.ToString()?.Length ?? 4) + 4);
                    Walk(e.Value, depth + 1, ref m);
                    if (m.Done) return;
                }
                return;
            case IEnumerable items:
                var count = 0;
                foreach (var item in items)
                {
                    Walk(item, depth + 1, ref m);
                    m.AddChars(1);
                    count++;
                    if (m.Done) break;
                }
                m.AddBytes(ListBytes(count));
                return;
            case bool or int or long or double or float or DateTime or Enum:
                m.AddChars(OpaqueValueChars);
                m.AddBytes(BoxBytes);
                return;
            case decimal:
                m.AddChars(OpaqueValueChars);
                m.AddBytes(32);
                return;
            default:
                m.AddChars(OpaqueValueChars);
                m.AddBytes(OpaqueValueBytes);
                return;
        }
    }

    private static long ParseEnvLong(string name, long fallback) =>
        long.TryParse(Environment.GetEnvironmentVariable(name), out var v) && v > 0 ? v : fallback;
}
