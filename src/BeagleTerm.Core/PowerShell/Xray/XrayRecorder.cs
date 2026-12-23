using System.Management.Automation;
using BeagleTerm.PowerShell.Types;

namespace BeagleTerm.PowerShell.Xray;

/// <summary>
/// What one X-rayed pipeline emitted, stage by stage (<c>sm.xray</c>). Sent once, when the command ends.
/// </summary>
public sealed record XrayReport
{
    public required IReadOnlyList<XrayStage> Stages { get; init; }

    /// <summary>The limits the capture ran under, so the strip can say "first 25" rather than imply "all".</summary>
    public required XrayLimits Limits { get; init; }
}

public sealed record XrayLimits(int SamplesPerStage, long BytesPerStage, int IdentityPerStage);

/// <summary>One stage of an X-rayed pipeline.</summary>
public sealed record XrayStage
{
    public required int Index { get; init; }

    /// <summary>The stage as it ran (for a bash line, as transpiled).</summary>
    public required string Text { get; init; }

    /// <summary>False when nothing recorded this stage (it is beside a native program).</summary>
    public required bool Captured { get; init; }

    /// <summary>Every object the stage emitted (counted past every other limit).</summary>
    public long Count { get; init; }

    /// <summary>The stage's output types and how many of each (the first <see cref="XrayRecorder.MaxTypes"/>).</summary>
    public IReadOnlyList<XrayTypeCount> Types { get; init; } = [];

    /// <summary>The property names of the first object the stage emitted.</summary>
    public IReadOnlyList<string> Properties { get; init; } = [];

    /// <summary>The first objects the stage emitted, as rows (bounded in count and bytes).</summary>
    public IReadOnlyList<ObjectData> Samples { get; init; } = [];

    /// <summary>True when the samples stopped before the stage did.</summary>
    public bool SamplesTruncated { get; init; }

    /// <summary>
    /// What the NEXT stage did with this stage's objects: <c>passed</c> (it let every one through), <c>filtered</c>
    /// (it dropped some — <see cref="Dropped"/> says how many), <c>stopped</c> (the pipeline was stopped early —
    /// <c>Select-Object -First</c> — before the next stage had handed on everything it was given, so what is
    /// missing was cut off, not dropped; <see cref="Dropped"/> counts what it is still known to have dropped, or is
    /// null when nothing can be told apart), <c>transformed</c> (it emitted objects of its own), <c>unknown</c>
    /// (it was not captured, or there were too many objects to follow), or <c>final</c> (this is the last stage).
    /// </summary>
    public required string NextStage { get; init; }

    /// <summary>How many of this stage's objects the next stage dropped; null when that is not known.</summary>
    public long? Dropped { get; init; }

    /// <summary>The ids of the <see cref="Samples"/> the next stage dropped.</summary>
    public IReadOnlyList<string> DroppedSampleIds { get; init; } = [];

    /// <summary>
    /// The index of the stage that stopped the pipeline early (<c>Select-Object -First</c>, or an error in it), on
    /// every earlier stage that had not finished when it did: its count is what it emitted before the stop. Null for a
    /// stage that ran to its end (everything ahead of a <c>Sort-Object</c>), and when no stage is known to have done it.
    /// </summary>
    public int? StoppedBy { get; init; }
}

public sealed record XrayTypeCount(string Name, long Count);

/// <summary>
/// Records what each stage of one pipeline emits, while it runs. Fed by <see cref="XrayTapCommand"/> (between
/// stages) and by the engine (the last stage's output). Thread-safe; every limit is enforced as objects arrive,
/// so a stage of a million objects costs a counter, not a million rows.
///
/// <para>
/// <b>Dropped objects</b> are found by identity: each stage remembers the first <see cref="IdentityPerStage"/>
/// objects it emitted (by reference — the object itself, never a copy), and the next stage marks the ones it
/// re-emits. A filter (<c>Where-Object</c>, <c>Select -First</c>, <c>Sort</c>) re-emits the same objects, so what
/// is left unmarked is what it dropped; a stage that emits objects of its own (<c>Select Name</c>,
/// <c>ForEach-Object</c>) is reported as transforming, without guessing. The remembered references are released
/// when the report is built.
/// </para>
/// </summary>
public sealed class XrayRecorder
{
    public const int DefaultSamplesPerStage = 25;
    public const long DefaultBytesPerStage = 256 * 1024;
    public const int DefaultIdentityPerStage = 10_000;
    internal const int MaxTypes = 8;
    internal const int MaxProperties = 64;
    internal const int MaxSampleTextChars = 400;

    public int SamplesPerStage { get; }
    public long BytesPerStage { get; }
    public int IdentityPerStage { get; }

    private readonly object _lock = new();
    private readonly Stage[] _stages;
    private readonly Func<PSObject, ObjectData?> _convert;

    public XrayRecorder(int stageCount, Func<PSObject, ObjectData?> convert,
        int samplesPerStage = DefaultSamplesPerStage, long bytesPerStage = DefaultBytesPerStage,
        int identityPerStage = DefaultIdentityPerStage)
    {
        if (stageCount < 1) throw new ArgumentOutOfRangeException(nameof(stageCount));
        _convert = convert ?? throw new ArgumentNullException(nameof(convert));
        SamplesPerStage = samplesPerStage;
        BytesPerStage = bytesPerStage;
        IdentityPerStage = identityPerStage;
        _stages = new Stage[stageCount];
        for (var i = 0; i < stageCount; i++) _stages[i] = new Stage();
    }

    /// <summary>
    /// Records one object stage <paramref name="index"/> emitted. <paramref name="row"/> is the row it was already
    /// converted to (the last stage's, which the client was sent), so a sample shares that row's id. Never throws
    /// into the pipeline.
    /// </summary>
    public void Record(int index, PSObject? item, ObjectData? row = null)
    {
        if ((uint)index >= (uint)_stages.Length) return;
        try
        {
            lock (_lock) RecordLocked(index, item, row);
        }
        catch
        {
            // A property getter that throws while a sample is read must not fail the user's command.
        }
    }

    /// <summary>
    /// Stage <paramref name="index"/> ran to its end: the tap after it reached its own end, which PowerShell gives it
    /// only after that stage has emitted everything. A tapped stage that never gets here was cut short — a later
    /// stage stopped the pipeline (<c>Select-Object -First</c> stops everything upstream of it; nothing upstream
    /// is told, its end is just never run) or failed it.
    /// </summary>
    public void Completed(int index)
    {
        if ((uint)index >= (uint)_stages.Length) return;
        lock (_lock) _stages[index].Completed = true;
    }

    /// <summary>
    /// The stage after <paramref name="index"/> broke off while it was being handed an object: it stopped the pipeline
    /// (<c>Select-Object -First</c>), failed, or a cancel reached it.
    /// </summary>
    public void BrokenByNext(int index)
    {
        if ((uint)index >= (uint)_stages.Length) return;
        lock (_lock) _stages[index].BrokenByNext = true;
    }

    private void RecordLocked(int index, PSObject? item, ObjectData? converted)
    {
        var stage = _stages[index];
        stage.Count++;

        var key = IdentityOf(item);
        stage.LastKey = key;
        // The previous stage's object, re-emitted here: it was not dropped.
        if (index > 0)
        {
            var previous = _stages[index - 1];
            if (key is not null && previous.Seen is { } seen && seen.TryGetValue(key, out var reached))
            {
                if (!reached) seen[key] = true;
            }
            else
            {
                stage.Foreign++;
            }
        }

        if (key is not null && stage.Seen is { } own)
        {
            if (own.Count < IdentityPerStage) own.TryAdd(key, false);
            else stage.Seen = null; // too many to follow: "dropped" is unknown from here on
        }

        // A custom object's type is its first type name (PSTypeName, Deserialized.*); anything else is its .NET type.
        var typeName = item is null ? "$null"
            : item.BaseObject is PSCustomObject ? (item.TypeNames.Count > 0 ? item.TypeNames[0] : "System.Management.Automation.PSCustomObject")
            : item.BaseObject.GetType().FullName ?? "Object";
        if (stage.Types.TryGetValue(typeName, out var n)) stage.Types[typeName] = n + 1;
        else if (stage.Types.Count < MaxTypes) stage.Types[typeName] = 1;

        if (stage.Properties is null && item is not null)
            stage.Properties = PropertyNamesOf(item);

        if (stage.Samples.Count >= SamplesPerStage || stage.Bytes >= BytesPerStage)
        {
            stage.SamplesTruncated = true;
            return;
        }
        var row = converted ?? SampleOf(item, typeName);
        var size = ResultObjectWindow.EstimateSize(row);
        if (stage.Bytes + size > BytesPerStage && stage.Samples.Count > 0)
        {
            stage.SamplesTruncated = true;
            return;
        }
        stage.Bytes = stage.Bytes + size; // spelled out: the event-subscription lint reads a compound add as a subscription
        stage.Samples.Add((row, key));
    }

    /// <summary>Builds the report and lets go of every object reference the recorder held.</summary>
    /// <param name="cancelled">The pipeline was cancelled (Ctrl+C) before its end: no stage of it did that.</param>
    public XrayReport Build(IReadOnlyList<string> stageTexts, IReadOnlyList<bool> captured, bool cancelled = false)
    {
        lock (_lock)
        {
            // A tapped stage whose tap never reached its end was cut short; after an error that goes for the stages
            // behind the culprit too. So who did it is the stage after the deepest tap it broke through, never simply
            // the one after the deepest unfinished tap. (The last stage has no tap: the engine records it.)
            var stopper = Array.FindLastIndex(_stages, s => s.BrokenByNext) + 1; // 0: none
            var cut = -1;
            for (var i = _stages.Length - 2; i >= 0; i--)
                if (i < captured.Count && captured[i] && !_stages[i].Completed) { cut = i; break; }
            bool CutShort(int i) => cut >= 0 && i <= cut && !_stages[i].Completed;

            var stages = new List<XrayStage>(_stages.Length);
            for (var i = 0; i < _stages.Length; i++)
            {
                var s = _stages[i];
                var isCaptured = i < captured.Count && captured[i];
                var last = i == _stages.Length - 1;
                string next;
                long? dropped = null;
                var droppedIds = new List<string>();
                if (last) next = "final";
                else if (!isCaptured || !(i + 1 < captured.Count && captured[i + 1]) || s.Seen is null) next = "unknown";
                else if (_stages[i + 1].Foreign > 0) next = "transformed";
                else if (CutShort(i) ? _stages[i + 1].Count == 0 : i < cut || (cancelled && i + 1 == _stages.Length - 1))
                {
                    // This stage finished and the next one (Sort-Object, which emits only once it has read
                    // everything) was stopped while handing its objects on, or it was stopped before the next one had
                    // handed on any: the missing ones may have been waiting in there, and nothing tells them apart
                    // from any it dropped. Claim no drop.
                    next = "stopped";
                }
                else
                {
                    // Stopped mid-stream, this stage was handing its last object on when the stop came: the next
                    // stage either took it (then it is reached) or stopped on it unused. Either way, not a drop.
                    var inFlight = s.BrokenByNext ? s.LastKey : null;
                    bool Counts(object key) => inFlight is null || !ReferenceEquals(key, inFlight);
                    long notReached = 0;
                    foreach (var (key, reached) in s.Seen) if (!reached && Counts(key)) notReached++;
                    dropped = notReached;
                    var cutOff = inFlight is not null && s.Seen.TryGetValue(inFlight, out var taken) && !taken;
                    next = notReached > 0 ? "filtered" : i == cut || cutOff ? "stopped" : "passed";
                    foreach (var (row, key) in s.Samples)
                        if (key is not null && s.Seen.TryGetValue(key, out var r) && !r && Counts(key)) droppedIds.Add(row.Id);
                }

                stages.Add(new XrayStage
                {
                    Index = i,
                    Text = i < stageTexts.Count ? stageTexts[i] : "",
                    Captured = isCaptured,
                    Count = s.Count,
                    Types = s.Types.Select(t => new XrayTypeCount(t.Key, t.Value)).ToArray(),
                    Properties = s.Properties ?? [],
                    Samples = s.Samples.Select(x => x.Row).ToArray(),
                    SamplesTruncated = s.SamplesTruncated,
                    NextStage = next,
                    Dropped = dropped,
                    DroppedSampleIds = droppedIds,
                    StoppedBy = !cancelled && CutShort(i) && i < stopper ? stopper : null,
                });
            }

            foreach (var s in _stages) s.Release();
            return new XrayReport
            {
                Stages = stages,
                Limits = new XrayLimits(SamplesPerStage, BytesPerStage, IdentityPerStage),
            };
        }
    }

    /// <summary>
    /// The identity an object keeps as it passes from stage to stage: the .NET object behind it. A value type has
    /// none (a boxed 3 is not "the same" 3 downstream), so a pipeline of numbers or strings-as-values reports
    /// its relation as transformed only when the next stage really emits other objects.
    /// </summary>
    private static object? IdentityOf(PSObject? item)
    {
        if (item is null) return null;
        var baseObject = item.BaseObject;
        // A PSCustomObject's base is a shared placeholder; the PSObject itself is the object.
        if (baseObject is PSCustomObject) return item;
        return baseObject.GetType().IsValueType ? item : baseObject;
    }

    private static IReadOnlyList<string> PropertyNamesOf(PSObject item)
    {
        if (item.BaseObject is string || item.BaseObject.GetType().IsPrimitive) return [];
        var names = new List<string>();
        foreach (var p in item.Properties)
        {
            names.Add(p.Name);
            if (names.Count >= MaxProperties) break;
        }
        return names;
    }

    private ObjectData SampleOf(PSObject? item, string typeName)
    {
        ObjectData? row = null;
        if (item is not null && !FormatRecordRenderer.IsFormatRecord(item))
        {
            try { row = _convert(item); } catch { row = null; }
        }
        if (row is not null) return row;

        // A scalar (a string, a number) or a property-less object: one Value column.
        var text = item?.ToString() ?? "";
        if (text.Length > MaxSampleTextChars) text = text[..MaxSampleTextChars] + "…";
        return new ObjectData
        {
            Id = Guid.NewGuid().ToString(),
            TypeName = typeName,
            DisplayName = text,
            Kind = ObjectKind.Generic,
            Properties = new Dictionary<string, object?> { ["Value"] = text },
            Columns = [new ColumnDef { Name = "Value", Label = "Value" }],
            ColumnValues = [text],
        };
    }

    private sealed class Stage
    {
        public long Count;
        public long Foreign;
        public long Bytes;
        public bool SamplesTruncated;
        /// <summary>The tap after this stage reached its end: the stage emitted everything.</summary>
        public bool Completed;
        /// <summary>The next stage broke off while it was handed <see cref="LastKey"/>.</summary>
        public bool BrokenByNext;
        /// <summary>The identity of the last object it emitted (the one in flight if it was cut short).</summary>
        public object? LastKey;
        public IReadOnlyList<string>? Properties;
        public readonly Dictionary<string, long> Types = new(StringComparer.Ordinal);
        public readonly List<(ObjectData Row, object? Key)> Samples = new();
        public Dictionary<object, bool>? Seen = new(ReferenceEqualityComparer.Instance);

        public void Release()
        {
            Seen = null;
            LastKey = null;
            for (var i = 0; i < Samples.Count; i++) Samples[i] = (Samples[i].Row, null);
        }
    }
}
