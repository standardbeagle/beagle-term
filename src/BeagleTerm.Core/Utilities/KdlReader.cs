namespace BeagleTerm.Utilities;

/// <summary>
/// Minimal streaming reader for a KDL subset.
/// Supports: node names, quoted string arguments, and brace-delimited blocks.
/// </summary>
internal ref struct KdlReader
{
    private readonly ReadOnlySpan<char> _content;
    private int _pos;

    public KdlReader(ReadOnlySpan<char> content)
    {
        _content = content;
        _pos = 0;
    }

    /// <summary>
    /// Advance past whitespace and comments (// line comments, /* block comments */).
    /// </summary>
    private void SkipWhitespaceAndComments()
    {
        while (_pos < _content.Length)
        {
            var ch = _content[_pos];
            if (char.IsWhiteSpace(ch))
            {
                _pos++;
                continue;
            }

            if (ch == '/' && _pos + 1 < _content.Length)
            {
                if (_content[_pos + 1] == '/')
                {
                    // Line comment - skip to end of line
                    _pos += 2;
                    while (_pos < _content.Length && _content[_pos] != '\n')
                        _pos++;
                    continue;
                }

                if (_content[_pos + 1] == '*')
                {
                    // Block comment - find closing */
                    _pos += 2;
                    int nestCount = 1;
                    while (_pos + 1 < _content.Length && nestCount > 0)
                    {
                        if (_content[_pos] == '/' && _content[_pos + 1] == '*')
                        {
                            nestCount++;
                            _pos += 2;
                        }
                        else if (_content[_pos] == '*' && _content[_pos + 1] == '/')
                        {
                            nestCount--;
                            _pos += 2;
                        }
                        else
                        {
                            _pos++;
                        }
                    }
                    continue;
                }
            }

            break;
        }
    }

    /// <summary>
    /// Try to find and enter a named top-level block: <c>name { ... }</c>.
    /// </summary>
    public bool TryEnterBlock(string blockName)
    {
        SkipWhitespaceAndComments();

        var saved = _pos;
        if (TryReadIdentifier(out var id) && id == blockName)
        {
            SkipWhitespaceAndComments();
            if (_pos < _content.Length && _content[_pos] == '{')
            {
                _pos++;
                return true;
            }
        }

        _pos = saved;
        return false;
    }

    /// <summary>
    /// Enter the block body of the node that was just read by TryReadNode.
    /// Call immediately after TryReadNode when the node has a { ... } body.
    /// </summary>
    public bool TryEnterCurrentBlock()
    {
        SkipWhitespaceAndComments();
        if (_pos < _content.Length && _content[_pos] == '{')
        {
            _pos++;
            return true;
        }
        return false;
    }

    /// <summary>
    /// Try to read the next node at the current depth. Returns false when
    /// a closing brace is reached (ending the current block).
    /// </summary>
    public bool TryReadNode(out string nodeName, out string? nodeValue)
    {
        nodeName = "";
        nodeValue = null;

        SkipWhitespaceAndComments();

        if (_pos >= _content.Length)
            return false;

        // Closing brace ends the current block
        if (_content[_pos] == '}')
        {
            _pos++;
            return false;
        }

        if (!TryReadIdentifier(out nodeName))
            return false;

        // Check for a string argument
        SkipWhitespaceAndComments();
        if (_pos < _content.Length && _content[_pos] == '"')
        {
            nodeValue = ReadQuotedString();
        }

        return true;
    }

    /// <summary>
    /// Reads the further quoted string arguments of the node just read by <see cref="TryReadNode"/>
    /// (<c>command "claude" "--flag" "{task}"</c>) into <paramref name="into"/>, stopping at the end
    /// of the node's line, a <c>;</c>, a block, or anything that is not a quoted string. Only spaces
    /// and tabs separate arguments: a newline ends the node, as in KDL. Returns the count read.
    /// </summary>
    public int ReadMoreArguments(List<string> into)
    {
        var count = 0;
        while (true)
        {
            while (_pos < _content.Length && (_content[_pos] == ' ' || _content[_pos] == '\t'))
                _pos++;
            if (_pos >= _content.Length || _content[_pos] != '"')
                return count;
            into.Add(ReadQuotedString());
            count++;
        }
    }

    /// <summary>
    /// True when only whitespace and comments remain. A top-level read loop ends on anything it
    /// cannot read as a node, so a caller that must not silently ignore the rest of a file asks this.
    /// </summary>
    public bool IsAtEnd()
    {
        SkipWhitespaceAndComments();
        return _pos >= _content.Length;
    }

    /// <summary>
    /// Skip over a block body (if one follows). Safe to call even when
    /// there is no block (node terminates with newline or semicolon).
    /// </summary>
    public void SkipBlock()
    {
        SkipWhitespaceAndComments();
        if (_pos < _content.Length && _content[_pos] == '{')
        {
            _pos++;
            int nested = 1;
            while (_pos < _content.Length && nested > 0)
            {
                var ch = _content[_pos];
                if (ch == '"')
                {
                    ReadQuotedString(); // skip string contents
                    continue;
                }
                if (ch == '{') nested++;
                if (ch == '}') nested--;
                _pos++;
            }
        }
    }

    private bool TryReadIdentifier(out string identifier)
    {
        identifier = "";
        SkipWhitespaceAndComments();

        if (_pos >= _content.Length)
            return false;

        var start = _pos;
        while (_pos < _content.Length && IsIdentifierChar(_content[_pos]))
            _pos++;

        if (_pos == start)
            return false;

        identifier = _content[start.._pos].ToString();
        return true;
    }

    private string ReadQuotedString()
    {
        if (_pos >= _content.Length || _content[_pos] != '"')
            throw new FormatException($"Expected '\"' at position {_pos}");

        _pos++; // skip opening quote
        var result = new System.Text.StringBuilder();

        while (_pos < _content.Length)
        {
            var ch = _content[_pos];
            if (ch == '\\' && _pos + 1 < _content.Length)
            {
                var escaped = _content[_pos + 1];
                result.Append(escaped switch
                {
                    'n' => '\n',
                    't' => '\t',
                    '\\' => '\\',
                    '"' => '"',
                    _ => escaped
                });
                _pos += 2;
                continue;
            }
            if (ch == '"')
            {
                _pos++; // skip closing quote
                return result.ToString();
            }
            result.Append(ch);
            _pos++;
        }

        throw new FormatException("Unterminated string literal");
    }

    private static bool IsIdentifierChar(char c)
    {
        return char.IsLetterOrDigit(c) || c == '-' || c == '_';
    }
}
