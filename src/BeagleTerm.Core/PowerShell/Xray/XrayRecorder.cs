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

    /// <summary>
    /// The stage as it ran; a bash line's as typed once <see cref="XrayTypedStages.NamedAsTyped"/> could name it.
    /// </summary>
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
    /// <c>Select-Object -First</c> — before the next stage had handed on everything it was given;
    /// <see cref="Dropped"/> is null when what it dropped and what was cut off cannot be told apart),
    /// <c>transformed</c> (it emitted objects of its own), <c>unknown</c> (it was not captured, or there were too many objects to follow), or <c>final</c> (this is the last stage).
    /// </summary>
    public required string NextStage { get; init; }

    /// <summary>How many of this stage's objects the next stage dropped; null when that is not known.</summary>
    public long? Dropped { get; init; }

    /// <summary>The ids of the <see cref="Samples"/> the next stage dropped.</summary>
    public IReadOnlyList<string> DroppedSampleIds { get; init; } = [];

    /// <summary>
    /// The index of the stage that stopped the pipeline early (<c>Select-Object -First</c>, or an error in it), on
    /// every earlier stage it cut short: its count is what it emitted before the stop. Null for a stage that ran to its
    /// end (everything ahead of a <c>Sort-Object</c>), and when no stage is known to have done it: after a cancel, or
    /// when the stop came through a stage nothing was recorded of.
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
/// <para>
/// The same object can be emitted more than once (<c>$a, $a</c>, or one string literal twice). Each time counts on its
/// own: a re-emission uses up the latest one not handed on yet. What identity cannot tell is a stage that drops the
/// object once and emits it twice another time: that reads as every one handed on. And in a pipeline cut short, one
/// time the last object was not handed on counts as the one in flight; any more of the same one count as dropped, unless
/// the next stage is known to hold objects back.
/// </para>
/// <para>
/// A stage that hands an object on after it was given others holds objects back. Cut short, what it had not handed on
/// may have been waiting in it, so no drop is claimed. One that handed each on as it came (<c>Where-Object</c>) gives no
/// sign of holding any back, so what it did not hand on counts as dropped, also where it was to come at the end
/// (<c>Select-Object -First 2 -Last 2</c>).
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
    private bool _cancelled;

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
    /// (<c>Select-Object -First</c>), failed, or a cancel (Ctrl+C) reached it.
    /// </summary>
    public void BrokenByNext(int index)
    {
        if ((uint)index >= (uint)_stages.Length) return;
        lock (_lock) _stages[index].BrokenByNext = true;
    }

    /// <summary>
    /// The pipeline was cancelled while it ran. Told by its own taps: a cancel that comes in a later statement
    /// reaches none of them, and says nothing of this pipeline.
    /// </summary>
    public void Cancelled()
    {
        lock (_lock) _cancelled = true;
    }

    private void RecordLocked(int index, PSObject? item, ObjectData? converted)
    {
        var stage = _stages[index];
        stage.Count++;

        var key = IdentityOf(item);
        stage.LastKey = key;
        stage.BrokenByNext = false; // it went on after all: a script stage can catch what a later one threw
        // The previous stage's object, re-emitted here: it was not dropped.
        if (index > 0)
        {
            var previous = _stages[index - 1];
            if (previous.Seen is { } seen && seen.TryGetValue(key, out var given))
            {
                // Handed on while a later one was already given: the stage in between holds objects back.
                if (previous.HandedOn(key, given)) previous.NextHoldsBack |= !ReferenceEquals(key, previous.LastKey);
                // A $null more than it was given is one it made itself ($_.Typo), not one it repeated.
                else if (ReferenceEquals(key, NullIdentity)) stage.Foreign++;
            }
            else
            {
                stage.Foreign++;
            }
        }

        if (stage.Seen is { } own)
        {
            if (own.TryGetValue(key, out var given)) given.Left++;
            else if (own.Count < IdentityPerStage) own.Add(key, new Given { Left = 1 });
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
        stage.Samples.Add(new Sample(row, key));
        if (stage.Seen?.TryGetValue(key, out var sampled) == true) sampled.SamplesLeft++;
    }

    /// <summary>Builds the report and lets go of every object reference the recorder held.</summary>
    public XrayReport Build(IReadOnlyList<string> stageTexts, IReadOnlyList<bool> captured)
    {
        lock (_lock)
        {
            var lastStage = _stages.Length - 1; // has no tap: the engine records it
            bool IsCaptured(int i) => i < captured.Count && captured[i];
            // A tapped stage whose tap never reached its end was cut short.
            bool CutShort(int i) => i < lastStage && IsCaptured(i) && !_stages[i].Completed;

            // Who cut a stage short is found from the stage itself: the break came to it through every tap it passed,
            // so the last tap of that run stands right before the stage it began in. Another stage further on may have
            // stopped the pipeline too, or never have run (after an error): neither is this one's stopper. Where the
            // run ends at a stage without a tap, it may have begun there or have come through it: nobody is named.
            // Nor is anybody after a cancel, which breaks off like any stage — unless the stage got its end all the
            // same: only -First, which stops what is before it and nothing else, leaves that.
            int? StopperOf(int i)
            {
                var j = i;
                while (CutShort(j) && _stages[j].BrokenByNext) j++;
                if (j == i || !(j == lastStage || IsCaptured(j))) return null;
                return !_cancelled || _stages[j].Completed ? j : null;
            }

            // The stage after i handed on everything it was going to. The last stage has no end of its own to tell by.
            bool NextFinished(int i) => i + 1 == lastStage ? _stages[i].Completed && !_cancelled : _stages[i + 1].Completed;

            var stages = new List<XrayStage>(_stages.Length);
            for (var i = 0; i < _stages.Length; i++)
            {
                var s = _stages[i];
                var isCaptured = IsCaptured(i);
                var last = i == lastStage;
                string next;
                long? dropped = null;
                var droppedIds = new List<string>();
                if (last) next = "final";
                else if (!isCaptured || !IsCaptured(i + 1) || s.Seen is null) next = "unknown";
                else if (_stages[i + 1].Foreign > 0) next = "transformed";
                else if (!NextFinished(i) && (s.Completed || _stages[i + 1].Count == 0))
                {
                    // The next stage was stopped while handing on what it had held until this one ended (Sort-Object),
                    // or before it had handed on anything: the missing objects may have been waiting in there, and
                    // nothing tells them apart from any it dropped. Claim no drop.
                    next = "stopped";
                }
                else
                {
                    // Stopped mid-stream, this stage was handing its last object on when the stop came: the next
                    // stage either took it (then it is reached) or stopped on it unused. Either way, not a drop.
                    var cutOff = s.BrokenByNext && s.LastKey is not null
                        && s.Seen.TryGetValue(s.LastKey, out var inFlight) && s.HandedOn(s.LastKey, inFlight);
                    long notReached = 0;
                    foreach (var given in s.Seen.Values) notReached += given.Left;
                    if (notReached > 0 && s.NextHoldsBack && !NextFinished(i))
                    {
                        // Select-Object -SkipLast 2: what it still held cannot be told from what it dropped either.
                        next = "stopped";
                    }
                    else
                    {
                        dropped = notReached;
                        next = notReached > 0 ? "filtered" : cutOff || (CutShort(i) && !CutShort(i + 1)) ? "stopped" : "passed";
                        foreach (var sample in s.Samples)
                            if (!sample.HandedOn) droppedIds.Add(sample.Row.Id);
                    }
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
                    StoppedBy = StopperOf(i),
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
    /// its relation as transformed only when the next stage really emits other objects. Every <c>$null</c> is the same one.
    /// </summary>
    private static object IdentityOf(PSObject? item)
    {
        if (item is null) return NullIdentity;
        var baseObject = item.BaseObject;
        // A PSCustomObject's base is a shared placeholder; the PSObject itself is the object.
        if (baseObject is PSCustomObject) return item;
        return baseObject.GetType().IsValueType ? item : baseObject;
    }

    private static readonly object NullIdentity = new();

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
        /// <summary>The next stage handed on an object it had been given before others: it can hold objects back.</summary>
        public bool NextHoldsBack;
        /// <summary>The identity of the last object it emitted (the one in flight if it was cut short).</summary>
        public object? LastKey;
        public IReadOnlyList<string>? Properties;
        public readonly Dictionary<string, long> Types = new(StringComparer.Ordinal);
        public readonly List<Sample> Samples = new();
        /// <summary>The objects it emitted, and how many times each is still to be handed on by the next stage.</summary>
        public Dictionary<object, Given>? Seen = new(ReferenceEqualityComparer.Instance);

        /// <summary>
        /// The next stage emitted <paramref name="key"/>: the latest time it was given counts as handed on. False when
        /// none is left (it emits the object more often than it was given it).
        /// </summary>
        public bool HandedOn(object key, Given given)
        {
            if (given.Left == 0) return false;
            // The samples are the first objects, so while one given later is left, it is that one.
            if (given.Left-- > given.SamplesLeft) return true;
            given.SamplesLeft--;
            for (var i = Samples.Count - 1; i >= 0; i--)
            {
                if (Samples[i].HandedOn || !ReferenceEquals(Samples[i].Key, key)) continue;
                Samples[i].HandedOn = true;
                break;
            }
            return true;
        }

        public void Release()
        {
            Seen = null;
            LastKey = null;
            Samples.Clear();
        }
    }

    /// <summary>An object a stage emitted, by how often it is left: emitted, and not handed on by the next stage.</summary>
    private sealed class Given
    {
        public long Left;
        /// <summary>How many of <see cref="Left"/> are among the stage's samples.</summary>
        public int SamplesLeft;
    }

    private sealed class Sample(ObjectData row, object key)
    {
        public ObjectData Row { get; } = row;
        public object Key { get; } = key;
        public bool HandedOn;
    }
}
