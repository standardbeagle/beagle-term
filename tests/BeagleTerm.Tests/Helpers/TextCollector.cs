using System.Text;

namespace BeagleTerm.Tests.Helpers;

/// <summary>
/// Text that one thread appends to while another reads it: a terminal's output, added by the bridge's notification handler or a
/// read loop, while the test looks for a prompt or a marker in it. A bare <see cref="StringBuilder"/> does not allow that:
/// <c>ToString()</c> during an <c>Append</c> throws ArgumentOutOfRangeException ('chunkLength') or returns torn text.
/// </summary>
internal sealed class TextCollector
{
    private readonly Lock _lock = new();
    private readonly StringBuilder _text = new();

    public void Append(string? text)
    {
        lock (_lock) _text.Append(text);
    }

    public int Length
    {
        get { lock (_lock) return _text.Length; }
    }

    /// <summary>Everything appended so far.</summary>
    public override string ToString()
    {
        lock (_lock) return _text.ToString();
    }
}
