namespace XTerm.Input;

/// <summary>
/// The kitty keyboard protocol's progressive-enhancement flags for one screen
/// (<c>CSI &gt; flags u</c> push, <c>CSI &lt; n u</c> pop, <c>CSI = flags ; mode u</c> set,
/// <c>CSI ? u</c> query; https://sw.kovidgoyal.net/kitty/keyboard-protocol/).
/// </summary>
/// <remarks>
/// <para>
/// Tracked as screen state only: this emulator encodes no keys. It exists so a reattach can tell
/// the renderer which flags the program asked for, and so the sequences are never executed as
/// something else (before the CSI identifiers were keyed exactly, all four ran as restore-cursor).
/// </para>
/// <para>
/// Bounded: the stack holds at most <see cref="MaxDepth"/> entries and a push past that evicts the
/// oldest, which is what the specification asks for. A program that pushes in a loop costs nothing.
/// </para>
/// </remarks>
public sealed class KittyKeyboardState
{
    /// <summary>The flags the specification defines (disambiguate, event types, alternate keys, all keys, text).</summary>
    public const int FlagMask = 0x1F;

    /// <summary>Most entries the stack holds.</summary>
    public const int MaxDepth = 16;

    private readonly int[] _stack = new int[MaxDepth];
    private int _start;
    private int _count;
    private int _base;

    /// <summary>The flags in effect: the top of the stack, or the base value when it is empty.</summary>
    public int Flags => _count > 0 ? _stack[(_start + _count - 1) % MaxDepth] : _base;

    /// <summary>Entries on the stack (for tests).</summary>
    public int Depth => _count;

    /// <summary><c>CSI &gt; flags u</c>.</summary>
    public void Push(int flags)
    {
        flags &= FlagMask;
        if (_count == MaxDepth)
        {
            _start = (_start + 1) % MaxDepth; // evict the oldest
            _count--;
        }
        _stack[(_start + _count) % MaxDepth] = flags;
        _count++;
    }

    /// <summary><c>CSI &lt; n u</c>: pops <paramref name="n"/> entries (at least one). Popping past the bottom empties it.</summary>
    public void Pop(int n)
    {
        n = Math.Max(n, 1);
        if (n >= _count)
        {
            _count = 0;
            _start = 0;
            // Everything pushed is gone: the flags return to their initial value.
            _base = 0;
            return;
        }
        _count -= n;
    }

    /// <summary><c>CSI = flags ; mode u</c>: mode 1 replaces, 2 sets the given bits, 3 clears them.</summary>
    public void Set(int flags, int mode)
    {
        flags &= FlagMask;
        var current = Flags;
        var next = mode switch
        {
            2 => current | flags,
            3 => current & ~flags,
            1 => flags,
            _ => current, // unknown mode: change nothing
        };
        if (_count > 0)
            _stack[(_start + _count - 1) % MaxDepth] = next;
        else
            _base = next;
    }

    /// <summary>Back to the initial state (RIS, or a fresh alternate screen).</summary>
    public void Reset()
    {
        _start = 0;
        _count = 0;
        _base = 0;
    }
}
