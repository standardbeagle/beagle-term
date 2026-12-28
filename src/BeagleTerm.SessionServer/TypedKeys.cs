namespace BeagleTerm.SessionServer;

/// <summary>What a numbered key may do now (<see cref="TypedKeys"/>).</summary>
internal enum TypedVerdict
{
    /// <summary>It is the next one: write it.</summary>
    Write,
    /// <summary>It was taken before. Not written again.</summary>
    Taken,
    /// <summary>One before it is missing. Written now, it would overtake that one.</summary>
    Gap,
    /// <summary>Its window has given this run of keys up and begun another.</summary>
    Closed,
    /// <summary>This daemon can't know whether it was written: it was sent before, to a daemon that left no record.</summary>
    Unknown,
}

/// <summary>A key's number: the terminal block that typed it, the run of keys it belongs to, and its place in that run (from 1).</summary>
internal readonly record struct TypedName(string Typist, long Run, long Seq, bool Again);

/// <summary>
/// Which numbered keys one terminal has taken, so that a window that heard nothing about a key can send it again: it is
/// written once, and never ahead of one typed before it. A window that gives up on keys whose fate it doesn't know begins a
/// new run, and what is still on its way of the old one is refused. Only numbers are kept, never a key.
/// </summary>
internal sealed class TypedKeys
{
    /// <summary>Terminal blocks remembered for one terminal. The one that typed longest ago goes first.</summary>
    internal const int MaxTypists = 32;

    private sealed class Line
    {
        public readonly SemaphoreSlim Turn = new(1, 1);
        public long Run, Through, UsedAt;
        public bool LastUncertain;
        public int InUse;
    }

    private readonly Dictionary<string, Line> _lines = new(StringComparer.Ordinal);
    private long _uses;
    private bool _complete = true;

    /// <summary>One key's turn: nothing else of its typist is decided until it is disposed.</summary>
    internal sealed class Turn : IDisposable
    {
        private readonly TypedKeys _keys;
        private readonly Line _line;
        private readonly TypedName _name;

        internal Turn(TypedKeys keys, object line, TypedName name, TypedVerdict verdict)
        {
            (_keys, _line, _name, Verdict) = (keys, (Line)line, name, verdict);
            (Through, Uncertain) = (_line.Run == name.Run ? _line.Through : 0, _line.LastUncertain && _line.Through == name.Seq);
        }

        public TypedVerdict Verdict { get; }
        /// <summary>The last key of this run that was taken, when the turn began.</summary>
        public long Through { get; }
        /// <summary>The key was taken before, and part of it may not have reached the program.</summary>
        public bool Uncertain { get; }

        /// <summary>The key is spent, whatever comes of the request. <paramref name="uncertain"/>: its write failed part-way.</summary>
        public void Take(bool uncertain = false)
        {
            lock (_keys._lines) (_line.Run, _line.Through, _line.LastUncertain) = (_name.Run, _name.Seq, uncertain);
        }

        public void Dispose()
        {
            _line.Turn.Release();
            lock (_keys._lines) _line.InUse--;
        }
    }

    /// <summary>Waits for the typist's earlier key, which another connection may still be writing, then judges this one.</summary>
    public async Task<Turn> BeginAsync(TypedName name, CancellationToken ct)
    {
        Line line;
        lock (_lines)
        {
            if (!_lines.TryGetValue(name.Typist, out line!))
            {
                DropOldest();
                _lines[name.Typist] = line = new Line();
            }
            line.InUse++;
            line.UsedAt = ++_uses;
        }
        try { await line.Turn.WaitAsync(ct).ConfigureAwait(false); }
        catch
        {
            lock (_lines) line.InUse--;
            throw;
        }
        lock (_lines) return new Turn(this, line, name, Judge(line, name));
    }

    private TypedVerdict Judge(Line line, TypedName name)
    {
        if (name.Run < line.Run) return TypedVerdict.Closed;
        // Nothing is known of this run. The first key of one begins it, unless it was sent before and the record is not whole.
        if (name.Run > line.Run)
            return _complete || name is { Seq: 1, Again: false } ? name.Seq == 1 ? TypedVerdict.Write : TypedVerdict.Gap : TypedVerdict.Unknown;
        if (name.Seq <= line.Through) return TypedVerdict.Taken;
        return name.Seq == line.Through + 1 ? TypedVerdict.Write : TypedVerdict.Gap;
    }

    private void DropOldest()
    {
        if (_lines.Count < MaxTypists) return;
        var oldest = _lines.Where(l => l.Value.InUse == 0).OrderBy(l => l.Value.UsedAt).Select(l => l.Key).FirstOrDefault();
        if (oldest is null) return;
        _lines.Remove(oldest);
        _complete = false;
    }

    /// <summary>
    /// The record for the next daemon. A typist whose key is being written now is left out, and the record says that it is not
    /// whole: a key sent again there is refused as unknown, not typed twice.
    /// </summary>
    internal LiveUpgrade.HandedTypedKeys ForHandover()
    {
        lock (_lines)
            return new(_complete && _lines.Values.All(l => l.InUse == 0), _lines.Where(l => l.Value is { Run: > 0, InUse: 0 }).OrderBy(l => l.Value.UsedAt)
                .Select(l => new LiveUpgrade.HandedTypist(l.Key, l.Value.Run, l.Value.Through, l.Value.LastUncertain)).ToList());
    }

    /// <summary>The donor's record, before the first key here. None (an older donor, a crash): what was sent before is unknown.</summary>
    internal void Restore(LiveUpgrade.HandedTypedKeys? handed)
    {
        lock (_lines)
        {
            _complete = handed?.Complete ?? false;
            foreach (var t in handed?.Typists ?? [])
                _lines[t.Typist] = new Line { Run = t.Run, Through = t.Through, LastUncertain = t.Uncertain, UsedAt = ++_uses };
        }
    }
}
