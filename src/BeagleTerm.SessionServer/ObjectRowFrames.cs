using System.Buffers;
using System.Diagnostics.CodeAnalysis;
using System.Text;
using System.Text.Json;
using BeagleTerm.PowerShell.Types;
using BeagleTerm.Terminal;

namespace BeagleTerm.SessionServer;

/// <summary>
/// Writes the wire form of an execution's rich rows: one <c>sm.object</c> frame for a single row, and the batched
/// <c>sm.objects</c> frame <see cref="ObjectRowBatch"/> sends.
/// <para>
/// <b>Shared sets.</b> Every row of a listing carries the same column definitions and one of two or three action
/// lists; per row they were about half of its bytes (an <c>ls</c> row: ~1.5 KB, of which ~0.7 KB columns and
/// actions). A batch sends each distinct list once, in <c>columnSets</c> / <c>actionSets</c>, and every row names
/// its entry in <c>columnsRef</c> / <c>actionsRef</c> (parallel to <c>data</c>) with its own <c>columns</c> /
/// <c>actions</c> left out. A ref of <c>-1</c> means the row kept its own lists (more than
/// <see cref="MaxSharedSets"/> distinct ones in a frame). The reader puts them back before anything sees the row
/// (<c>expandObjectsBatch</c> in the frontend), so a consumer still reads complete <c>ObjectData</c>. A single
/// <c>sm.object</c> is unchanged, and the transcript (<c>sm.getHistory</c>) keeps every row whole.
/// </para>
/// <para>
/// <b>Row cap.</b> A row whose JSON is over <see cref="MaxRowBytes"/> — the transcript's own framing bound, so a row
/// the record could not hold is not sent whole either — goes out reduced: its cells and scalar properties clipped
/// to <see cref="MaxCellChars"/>, nested values and children dropped, and <c>truncated</c> set to its original size.
/// One such row used to be a frame of any size, through every hop's buffers, into the page.
/// </para>
/// </summary>
internal static class ObjectRowFrames
{
    internal const int MaxRowBytes = TranscriptStore.MaxLineBytes;
    internal const int MaxCellChars = 4096;
    internal const int MaxSharedSets = 16;

    /// <summary>The <c>sm.object</c> notification for one row (capped).</summary>
    public static string Single(string sessionId, string executionId, ObjectData row)
    {
        var buffer = new ArrayBufferWriter<byte>(2048);
        using (var w = new Utf8JsonWriter(buffer))
        {
            WriteEnvelopeStart(w, "sm.object", sessionId, executionId);
            w.WritePropertyName("data"u8);
            w.WriteRawValue(SerializeRow(row).Span, skipInputValidation: true);
            w.WriteEndObject();
            w.WriteEndObject();
        }
        return Encoding.UTF8.GetString(buffer.WrittenSpan);
    }

    /// <summary>
    /// The rows of one <c>sm.objects</c> frame, accumulated as they arrive (serialized on add, so the batch knows its
    /// size). Not thread-safe; <see cref="ObjectRowBatch"/> holds it under the execution's report lock.
    /// </summary>
    internal sealed class Builder
    {
        private readonly List<List<ColumnDef>> _columnSets = new();
        private readonly List<List<ObjectAction>> _actionSets = new();
        private readonly List<int> _columnRefs = new();
        private readonly List<int> _actionRefs = new();
        private readonly List<ReadOnlyMemory<byte>> _rows = new();

        public int Count => _rows.Count;

        /// <summary>Bytes of row JSON held (the frame is this plus the shared sets and envelope).</summary>
        public long Bytes { get; private set; }

        public void Add(ObjectData row)
        {
            var c = RefOf(_columnSets, row.Columns);
            var a = RefOf(_actionSets, row.Actions);
            var slim = row with
            {
                Columns = c >= 0 ? null! : row.Columns,
                Actions = a >= 0 ? null! : row.Actions,
            };
            var json = SerializeRow(slim);
            _columnRefs.Add(c);
            _actionRefs.Add(a);
            _rows.Add(json);
            Bytes += json.Length;
        }

        /// <summary>The frame for what is held; the builder is then empty.</summary>
        [UnconditionalSuppressMessage("Trimming", "IL2026", Justification = "ColumnDef/ObjectAction are plain records")]
        [UnconditionalSuppressMessage("AOT", "IL3050", Justification = "ColumnDef/ObjectAction are plain records")]
        public string Build(string sessionId, string executionId)
        {
            var buffer = new ArrayBufferWriter<byte>((int)Math.Min(int.MaxValue / 2, Bytes + 4096));
            using (var w = new Utf8JsonWriter(buffer))
            {
                WriteEnvelopeStart(w, "sm.objects", sessionId, executionId);
                w.WritePropertyName("columnSets"u8);
                JsonSerializer.Serialize(w, _columnSets, JsonRpcProtocol.SerializerOptions);
                w.WritePropertyName("actionSets"u8);
                JsonSerializer.Serialize(w, _actionSets, JsonRpcProtocol.SerializerOptions);
                w.WriteStartArray("columnsRef"u8);
                foreach (var r in _columnRefs) w.WriteNumberValue(r);
                w.WriteEndArray();
                w.WriteStartArray("actionsRef"u8);
                foreach (var r in _actionRefs) w.WriteNumberValue(r);
                w.WriteEndArray();
                w.WriteStartArray("data"u8);
                foreach (var row in _rows) w.WriteRawValue(row.Span, skipInputValidation: true);
                w.WriteEndArray();
                w.WriteEndObject();
                w.WriteEndObject();
            }
            _columnSets.Clear(); _actionSets.Clear(); _columnRefs.Clear(); _actionRefs.Clear(); _rows.Clear();
            Bytes = 0;
            return Encoding.UTF8.GetString(buffer.WrittenSpan);
        }

        // The converters share the ELEMENTS of a kind's lists (static templates; each row gets its own List), so an
        // element-wise compare finds them in a few reference checks; records compare by value otherwise.
        private static int RefOf<T>(List<List<T>> sets, List<T>? list)
        {
            if (list is null) return -1;
            for (int i = 0; i < sets.Count; i++)
                if (SameElements(sets[i], list)) return i;
            if (sets.Count >= MaxSharedSets) return -1;
            sets.Add(list);
            return sets.Count - 1;
        }

        private static bool SameElements<T>(List<T> a, List<T> b)
        {
            if (a.Count != b.Count) return false;
            var cmp = EqualityComparer<T>.Default;
            for (int i = 0; i < a.Count; i++)
                if (!ReferenceEquals(a[i], b[i]) && !cmp.Equals(a[i], b[i])) return false;
            return true;
        }
    }

    private static void WriteEnvelopeStart(Utf8JsonWriter w, string method, string sessionId, string executionId)
    {
        w.WriteStartObject();
        w.WriteString("jsonrpc"u8, "2.0");
        w.WriteString("method"u8, method);
        w.WriteStartObject("params"u8);
        w.WriteString("sessionId"u8, sessionId);
        w.WriteString("executionId"u8, executionId);
    }

    /// <summary>One row's JSON, reduced if it is over <see cref="MaxRowBytes"/>.</summary>
    [UnconditionalSuppressMessage("Trimming", "IL2026", Justification = "ObjectData is serialized the same way by SerializeNotification")]
    [UnconditionalSuppressMessage("AOT", "IL3050", Justification = "ObjectData is serialized the same way by SerializeNotification")]
    internal static ReadOnlyMemory<byte> SerializeRow(ObjectData row)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(row, JsonRpcProtocol.SerializerOptions);
        if (bytes.Length <= MaxRowBytes) return bytes;
        var reduced = JsonSerializer.SerializeToUtf8Bytes(Reduce(row, bytes.Length), JsonRpcProtocol.SerializerOptions);
        if (reduced.Length <= MaxRowBytes) return reduced;
        // Thousands of columns or properties, each under the clip: keep only what names the row.
        return JsonSerializer.SerializeToUtf8Bytes(new ReducedRow
        {
            Id = row.Id, TypeName = Clip(row.TypeName), DisplayName = Clip(row.DisplayName), Kind = row.Kind,
            Path = row.Path is null ? null : Clip(row.Path), Widget = row.Widget, IsExpandable = row.IsExpandable,
            Truncated = bytes.Length,
        }, JsonRpcProtocol.SerializerOptions);
    }

    private static ReducedRow Reduce(ObjectData row, int originalBytes)
    {
        var props = new Dictionary<string, object?>();
        foreach (var (k, v) in row.Properties)
        {
            switch (v)
            {
                case null: props[k] = null; break;
                case string s: props[k] = Clip(s); break;
                case bool or byte or sbyte or short or ushort or int or uint or long or ulong or float or double or decimal:
                    props[k] = v; break;
                default: break; // nested values are what made it big; the row's identity is in its scalars
            }
        }
        return new ReducedRow
        {
            Id = row.Id,
            TypeName = Clip(row.TypeName),
            DisplayName = Clip(row.DisplayName),
            Kind = row.Kind,
            Properties = props,
            Widget = row.Widget,
            Path = row.Path is null ? null : Clip(row.Path),
            IsExpandable = row.IsExpandable,
            Columns = row.Columns,
            ColumnValues = row.ColumnValues.Select(Clip).ToList(),
            Actions = row.Actions,
            Partial = row.Partial,
            Truncated = originalBytes,
        };
    }

    private static string Clip(string s) => s.Length <= MaxCellChars ? s : string.Concat(s.AsSpan(0, MaxCellChars), "…");

    /// <summary>An <see cref="ObjectData"/> that went out reduced, with the size it had.</summary>
    internal sealed record ReducedRow
    {
        public required string Id { get; init; }
        public required string TypeName { get; init; }
        public required string DisplayName { get; init; }
        public required ObjectKind Kind { get; init; }
        public Dictionary<string, object?> Properties { get; init; } = new();
        public string? Widget { get; init; }
        public string? Path { get; init; }
        public bool IsExpandable { get; init; }
        public List<ColumnDef> Columns { get; init; } = new();
        public List<string> ColumnValues { get; init; } = new();
        public List<ObjectAction> Actions { get; init; } = new();
        public bool? Partial { get; init; }
        public long Truncated { get; init; }
    }
}
