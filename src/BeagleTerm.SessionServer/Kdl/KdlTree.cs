using System.Globalization;
using System.Text;

namespace BeagleTerm.SessionServer.Kdl;

// A KDL subset, shared by the daemon's KDL files (the fleet inventory, project config): node names,
// string / number / boolean / null arguments, key=value properties, child blocks, // and /* */
// comments, and line continuations. Every node knows the line it starts on, so a reader can name
// "file:line" in an error. FormatException (with "on line N") for anything it cannot read.

internal sealed class KdlNode(string name)
{
    public string Name { get; } = name;
    /// <summary>The 1-based line the node's name is on.</summary>
    public int Line { get; init; }
    public List<object?> Args { get; } = [];
    public Dictionary<string, object?> Props { get; } = new(StringComparer.Ordinal);
    public List<KdlNode> Children { get; } = [];

    /// <summary>A key's value: a property, else the first argument of a child node of that name.</summary>
    public object? Value(string key) =>
        Props.TryGetValue(key, out var v) ? v : Children.FirstOrDefault(c => c.Name == key) is { } c ? c.Args.FirstOrDefault() ?? (c.Children.Count > 0 ? null : true) : null;

    public KdlNode? Child(string key) => Children.FirstOrDefault(c => c.Name == key);
}

internal sealed class KdlTreeReader(string text)
{
    private int _pos;
    private int _depth;
    // Lines are counted forward from the last position asked about: positions only grow, so the whole
    // file is scanned once however many nodes it has.
    private int _countedTo;
    private int _line = 1;

    private int LineAt(int pos)
    {
        pos = Math.Min(pos, text.Length);
        if (pos < _countedTo) return 1 + text.AsSpan(0, pos).Count('\n');
        _line += text.AsSpan(_countedTo, pos - _countedTo).Count('\n');
        _countedTo = pos;
        return _line;
    }

    public List<KdlNode> ReadDocument()
    {
        var nodes = ReadNodes(topLevel: true);
        SkipSpaceAndNewlines();
        if (_pos < text.Length) throw Fail("unexpected '}'");
        return nodes;
    }

    private FormatException Fail(string what)
    {
        return new FormatException($"{what} on line {LineAt(_pos)}");
    }

    private List<KdlNode> ReadNodes(bool topLevel)
    {
        var nodes = new List<KdlNode>();
        while (true)
        {
            SkipSpaceAndNewlines();
            if (_pos >= text.Length) { if (!topLevel) throw Fail("unclosed '{'"); return nodes; }
            if (text[_pos] == '}') return nodes;
            if (text[_pos] == ';') { _pos++; continue; }
            nodes.Add(ReadNode());
            if (nodes.Count > 4096) throw Fail("too many nodes");
        }
    }

    private KdlNode ReadNode()
    {
        var line = LineAt(_pos);
        var name = ReadValue() as string ?? throw Fail("a node name");
        var node = new KdlNode(name) { Line = line };
        while (true)
        {
            SkipSpace();
            if (_pos >= text.Length) return node;
            var c = text[_pos];
            if (c is '\n' or '\r' or ';') { _pos++; return node; }
            if (c == '}') return node;
            if (c == '{')
            {
                _pos++;
                if (++_depth > 8) throw Fail("nesting too deep");
                node.Children.AddRange(ReadNodes(topLevel: false));
                if (_pos >= text.Length || text[_pos] != '}') throw Fail("unclosed '{'");
                _pos++;
                _depth--;
                return node;
            }
            var start = _pos;
            var value = ReadValue();
            if (_pos < text.Length && text[_pos] == '=' && value is string key && text[start] != '"')
            {
                _pos++;
                node.Props[key] = ReadValue();
            }
            else node.Args.Add(value);
        }
    }

    private object? ReadValue()
    {
        if (_pos >= text.Length) throw Fail("unexpected end");
        var c = text[_pos];
        if (c == '"') return ReadString();
        var start = _pos;
        while (_pos < text.Length && !char.IsWhiteSpace(text[_pos]) && text[_pos] is not ('{' or '}' or ';' or '=' or '"'))
            _pos++;
        var word = text[start.._pos];
        if (word.Length == 0) throw Fail($"unexpected '{c}'");
        return word switch
        {
            "#true" or "true" => true,
            "#false" or "false" => false,
            "#null" or "null" => null,
            _ when (char.IsAsciiDigit(word[0]) || word[0] is '-' or '+' or '.') && double.TryParse(word, NumberStyles.Float, CultureInfo.InvariantCulture, out var d) => d,
            _ => word,
        };
    }

    private string ReadString()
    {
        _pos++; // opening quote
        var sb = new StringBuilder();
        while (_pos < text.Length)
        {
            var c = text[_pos++];
            if (c == '"') return sb.ToString();
            if (c == '\\' && _pos < text.Length)
            {
                var e = text[_pos++];
                sb.Append(e switch { 'n' => '\n', 't' => '\t', 'r' => '\r', _ => e });
                continue;
            }
            if (c == '\n') throw Fail("unterminated string");
            sb.Append(c);
            if (sb.Length > 4096) throw Fail("string too long");
        }
        throw Fail("unterminated string");
    }

    private void SkipSpace()
    {
        while (_pos < text.Length)
        {
            var c = text[_pos];
            if (c is ' ' or '\t') { _pos++; continue; }
            if (c == '\\' && _pos + 1 < text.Length && text[_pos + 1] is '\n' or '\r')
            {
                _pos++;
                while (_pos < text.Length && text[_pos] is '\n' or '\r') _pos++;
                continue;
            }
            if (c == '/' && _pos + 1 < text.Length && text[_pos + 1] == '/')
            {
                while (_pos < text.Length && text[_pos] != '\n') _pos++;
                continue;
            }
            if (c == '/' && _pos + 1 < text.Length && text[_pos + 1] == '*')
            {
                var end = text.IndexOf("*/", _pos + 2, StringComparison.Ordinal);
                _pos = end < 0 ? text.Length : end + 2;
                continue;
            }
            return;
        }
    }

    private void SkipSpaceAndNewlines()
    {
        while (true)
        {
            SkipSpace();
            if (_pos < text.Length && text[_pos] is '\n' or '\r') { _pos++; continue; }
            return;
        }
    }
}
