using BeagleTerm.Mosh;

namespace BeagleTerm.Tests.Mosh;

/// <summary>
/// A host's end that keeps to the protocol, for tests that need it to lose, repeat and reorder on demand. Its "screen" is all
/// output so far, and a change is what one state has beyond another: so what the client got must be the output exactly.
/// The stock server has its own tests (<c>MoshStockServerTests</c>).
/// </summary>
internal sealed class PretendMoshHost(byte[] key) : IDisposable
{
    private readonly MoshSealer _sealer = new(key, server: true);
    private readonly MoshAssembler _assembler = new();
    private readonly List<byte> _output = [];
    private readonly SortedDictionary<ulong, (int Length, (int, int) Size)> _states = new() { [0] = (0, (80, 24)) };
    private ulong _message, _last;
    private (int, int) _size = (80, 24);

    public List<byte> Typed { get; } = [];
    public List<(int Cols, int Rows)> Sizes { get; } = [];
    public List<MoshInstruction> Got { get; } = [];
    public ulong Held { get; private set; }
    public ulong Confirmed => _states.Keys.First();
    public bool ClientLeft { get; private set; }

    public void Print(ReadOnlySpan<byte> output) => _output.AddRange(output);

    public void Take(byte[] datagram)
    {
        if (_sealer.Open(datagram, out _) is not { } text || _assembler.Add(MoshPart.Read(text)) is not { } whole) return;
        var message = MoshInstruction.Unpack(whole);
        Got.Add(message);
        if (_states.ContainsKey(message.Ack))
            foreach (var old in _states.Keys.Where(k => k < message.Ack).ToList()) _states.Remove(old);
        if (message.To == MoshInstruction.Shutdown) { ClientLeft = true; return; }
        if (message.To <= Held) return;
        // It starts from what we confirmed, which may be older than what we hold: step over what we have.
        foreach (var input in MoshInput.Read(message.Diff).Skip(_entries - _entriesAt[message.From]))
        {
            _entries++;
            if (input.Keys is { } keys) Typed.AddRange(keys);
            else { _size = (input.Cols, input.Rows); Sizes.Add(_size); }
        }
        Held = message.To;
        _entriesAt[Held] = _entries;
    }

    private int _entries;
    private readonly Dictionary<ulong, int> _entriesAt = new() { [0] = 0 };

    /// <summary>The datagrams that bring the client from a state it may hold to the present screen.</summary>
    public List<byte[]> Send(ulong? from = null, ulong? to = null)
    {
        var start = from ?? Confirmed;
        var number = to ?? ++_last;
        _states[number] = (_output.Count, _size);
        var (had, size) = _states[start];
        var resized = size != _size;
        // Another size: the whole screen. Marked, so that a test sees that it was drawn anew.
        var diff = resized ? [0, .. _output] : _output.Skip(had).ToArray();
        return Seal(new MoshInstruction(start, number, Held, Confirmed, MoshHostChange.Write(diff, Held, resized ? _size : null)));
    }

    public List<byte[]> SayBye() => Seal(new MoshInstruction(Confirmed, MoshInstruction.Shutdown, Held, Confirmed, []));

    /// <summary>As a host does that keeps only so many states: all but the oldest and the newest are gone.</summary>
    public void ForgetMiddle() { foreach (var n in _states.Keys.Skip(1).SkipLast(1).ToList()) _states.Remove(n); }

    public List<byte[]> Seal(MoshInstruction message) =>
        MoshPart.Split(message.Pack(), ++_message, 1, MoshPart.NoClock).Select(p => _sealer.Seal(p.Write())).ToList();

    public byte[] SealRaw(byte[] text) => _sealer.Seal(text);

    public void Dispose() => _sealer.Dispose();
}
