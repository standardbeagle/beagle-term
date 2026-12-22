using System.Text;

namespace BeagleTerm.SessionServer.Enhanced;

/// <summary>
/// The left side of an enhanced-command rule: a command name and the arguments it must have.
///
/// <para>
/// Words are matched by position. <c>*</c> stands for one argument that is not a flag, and a trailing <c>...</c> for
/// any arguments, none included. A flag in the pattern must be present, wherever it was typed (before <c>--</c>).
/// Without <c>...</c> an argument the pattern does not name means no match, so an unforeseen flag always leaves the
/// line to the standard command. Quote a word to use <c>*</c>, <c>...</c> or a blank as text.
/// </para>
/// </summary>
internal sealed class CommandPattern
{
    internal const int MaxWords = 32;

    private readonly string _name;
    private readonly List<string> _flags = [];
    /// <summary>The other words in order; null is <c>*</c>.</summary>
    private readonly List<string?> _positions = [];
    private readonly bool _rest;

    private CommandPattern(string text, string name, bool rest)
    {
        Text = text;
        _name = name;
        _rest = rest;
    }

    public string Text { get; }

    /// <summary>The pattern takes arguments it does not spell out.</summary>
    public bool HasWildcard => _rest || _positions.Contains(null);

    /// <summary>How many words the pattern fixes: the rule that fixes more wins.</summary>
    public int Literals => 1 + _flags.Count + _positions.Count(p => p is not null);

    /// <summary>Between patterns that fix as many words: one that ends beats one that takes anything, then more <c>*</c> beats fewer.</summary>
    public int Tightness => (_rest ? 0 : 1000) + _positions.Count(p => p is null);

    /// <returns>The pattern, or null with the reason a user can act on.</returns>
    internal static CommandPattern? Parse(string text, out string? problem)
    {
        problem = null;
        if (Words(text) is not { } words) { problem = "has a quote that is not closed"; return null; }
        if (words.Count == 0) { problem = "is empty"; return null; }
        if (words.Count > MaxWords) { problem = $"has more than {MaxWords} words"; return null; }
        if (words[0] is { Quoted: false, Text: "*" or "..." }) { problem = "must start with a command name"; return null; }
        for (var i = 1; i < words.Count - 1; i++)
            if (words[i] is { Quoted: false, Text: "..." }) { problem = "has ... before the end; it can only come last"; return null; }

        var rest = words.Count > 1 && words[^1] is { Quoted: false, Text: "..." };
        var pattern = new CommandPattern(text.Trim(), words[0].Text, rest);
        foreach (var word in words.Skip(1).Take(words.Count - 1 - (rest ? 1 : 0)))
        {
            if (word is { Quoted: false, Text: "*" }) pattern._positions.Add(null);
            else if (IsFlag(word.Text)) pattern._flags.Add(word.Text);
            else pattern._positions.Add(word.Text);
        }
        return pattern;
    }

    /// <summary>The arguments the wildcards took, in order (empty when there are none), or null when the words do not match.</summary>
    internal IReadOnlyList<string>? Match(IReadOnlyList<string> words, bool ignoreNameCase)
    {
        if (words.Count == 0 || !SameName(words[0], _name, ignoreNameCase)) return null;
        var left = words.Skip(1).ToList();
        foreach (var flag in _flags)
        {
            var end = left.IndexOf("--");
            var at = left.IndexOf(flag, 0, end < 0 ? left.Count : end);
            if (at < 0) return null;
            left.RemoveAt(at);
        }

        var taken = new List<string>();
        if (left.Count < _positions.Count) return null;
        for (var i = 0; i < _positions.Count; i++)
        {
            if (_positions[i] is { } literal)
            {
                if (!string.Equals(literal, left[i], StringComparison.Ordinal)) return null;
            }
            else if (IsFlag(left[i])) return null;
            else taken.Add(left[i]);
        }
        if (left.Count > _positions.Count && !_rest) return null;
        taken.AddRange(left.Skip(_positions.Count));
        return taken;
    }

    /// <summary>A program's name, with or without <c>.exe</c>. A path names one particular file, so it is no program's name.</summary>
    internal static bool SameName(string typed, string name, bool ignoreCase)
    {
        var comparison = ignoreCase ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        return string.Equals(typed, name, comparison)
            || (typed.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) && string.Equals(typed[..^4], name, comparison));
    }

    internal static bool IsFlag(string word) => word.Length > 1 && word[0] == '-';

    /// <summary>Blank-separated words, '…' and "…" quoting; null when a quote is left open.</summary>
    internal static List<(string Text, bool Quoted)>? Words(string text)
    {
        var words = new List<(string, bool)>();
        var word = new StringBuilder();
        var started = false;
        var quoted = false;
        char? open = null;
        foreach (var c in text)
        {
            if (open is { } quote)
            {
                if (c == quote) open = null;
                else word.Append(c);
            }
            else if (c is '\'' or '"') { open = c; started = quoted = true; }
            else if (char.IsWhiteSpace(c)) End();
            else { word.Append(c); started = true; }
        }
        if (open is not null) return null;
        End();
        return words;

        void End()
        {
            if (started) words.Add((word.ToString(), quoted));
            word.Clear();
            started = quoted = false;
        }
    }
}
