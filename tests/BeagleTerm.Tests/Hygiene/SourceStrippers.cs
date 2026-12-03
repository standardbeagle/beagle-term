namespace BeagleTerm.Tests.Hygiene;

/// <summary>
/// A source file in three same-length views, for the source-scanning invariant tests. Newlines are
/// preserved everywhere, so an offset maps to the same line in all three.
/// </summary>
/// <param name="Code">Comments blanked; string literals kept (for allowlist keys and attribute arguments).</param>
/// <param name="Skeleton">Comments AND string/char literal contents blanked (for matching code: a `{` or a
/// name inside a string is not code).</param>
/// <param name="InString">True at every position that is the content of a string literal.</param>
internal sealed record StrippedSource(string Code, string Skeleton, bool[] InString);

/// <summary>
/// Comment and string-literal strippers for C#, TypeScript/JavaScript/JSON, Go and Svelte. Enough for
/// a lint, erring toward keeping code visible: an odd construct (a regex literal holding a quote, say)
/// may blank a little too much or too little of one line, never shift an offset.
/// </summary>
internal static class SourceStrippers
{
    public static StrippedSource For(string path, string src) => Path.GetExtension(path).ToLowerInvariant() switch
    {
        ".cs" => CSharp(src),
        ".go" => Go(src),
        ".svelte" => Svelte(src),
        _ => TypeScript(src),
    };

    private sealed class Buffers(string src)
    {
        public readonly string Src = src;
        public readonly char[] Code = src.ToCharArray();
        public readonly char[] Sk = src.ToCharArray();
        public readonly bool[] InString = new bool[src.Length];

        public void Comment(int from, int to)
        {
            for (var k = from; k < to && k < Src.Length; k++)
                if (Src[k] is not ('\n' or '\r')) { Code[k] = ' '; Sk[k] = ' '; }
        }

        public void StringContent(int from, int to)
        {
            for (var k = from; k < to && k < Src.Length; k++)
            {
                InString[k] = true;
                if (Src[k] is not ('\n' or '\r')) Sk[k] = ' ';
            }
        }

        public StrippedSource Result() => new(new string(Code), new string(Sk), InString);
    }

    // ------------------------------------------------------------------ C#

    /// <summary>
    /// Regular, verbatim, interpolated (holes skipped as part of the literal) and raw string literals,
    /// char literals, line and block comments.
    /// </summary>
    public static StrippedSource CSharp(string src)
    {
        var b = new Buffers(src);
        var i = 0;
        while (i < src.Length)
        {
            var c = src[i];
            if (c == '/' && i + 1 < src.Length && src[i + 1] == '/')
            {
                var end = src.IndexOf('\n', i);
                if (end < 0) end = src.Length;
                b.Comment(i, end);
                i = end;
            }
            else if (c == '/' && i + 1 < src.Length && src[i + 1] == '*')
            {
                var end = src.IndexOf("*/", i + 2, StringComparison.Ordinal);
                end = end < 0 ? src.Length : end + 2;
                b.Comment(i, end);
                i = end;
            }
            else if (CsStringStart(src, i, out var prefixLen))
            {
                var end = CsSkipString(src, i, prefixLen);
                b.StringContent(i + prefixLen, end - 1 > i + prefixLen ? end - 1 : end);
                i = end;
            }
            else if (c == '\'')
            {
                var j = i + 1;
                while (j < src.Length && src[j] != '\'' && src[j] != '\n')
                    j += src[j] == '\\' ? 2 : 1;
                var end = Math.Min(j + 1, src.Length);
                b.StringContent(i + 1, Math.Max(i + 1, end - 1));
                i = end;
            }
            else i++;
        }
        return b.Result();
    }

    /// <summary>True at the start of a string literal; prefixLen covers `$`/`@` prefixes (not the quote).</summary>
    private static bool CsStringStart(string s, int i, out int prefixLen)
    {
        prefixLen = 0;
        var j = i;
        while (j < s.Length && (s[j] == '$' || s[j] == '@')) j++;
        if (j < s.Length && s[j] == '"' && (j == i || !(i > 0 && (char.IsLetterOrDigit(s[i - 1]) || s[i - 1] == '_'))))
        {
            prefixLen = j - i;
            return true;
        }
        return false;
    }

    /// <summary>Returns the index just past the literal starting at <paramref name="i"/>.</summary>
    private static int CsSkipString(string s, int i, int prefixLen)
    {
        var prefix = s.Substring(i, prefixLen);
        var interpolated = prefix.Contains('$');
        var verbatim = prefix.Contains('@');
        var q = i + prefixLen;

        // Raw string: three or more quotes, ends at the same run of quotes.
        var run = 0;
        while (q + run < s.Length && s[q + run] == '"') run++;
        if (run >= 3)
        {
            var closer = new string('"', run);
            var end = s.IndexOf(closer, q + run, StringComparison.Ordinal);
            return end < 0 ? s.Length : end + run;
        }

        var k = q + 1;
        while (k < s.Length)
        {
            var ch = s[k];
            if (!verbatim && ch == '\\') { k += 2; continue; }
            if (ch == '"')
            {
                if (verbatim && k + 1 < s.Length && s[k + 1] == '"') { k += 2; continue; }
                return k + 1;
            }
            if (!verbatim && ch == '\n') return k; // unterminated; don't swallow the file
            if (interpolated && ch == '{')
            {
                if (k + 1 < s.Length && s[k + 1] == '{') { k += 2; continue; }
                k = CsSkipHole(s, k + 1);
                continue;
            }
            k++;
        }
        return s.Length;
    }

    private static int CsSkipHole(string s, int k)
    {
        var depth = 1;
        while (k < s.Length)
        {
            if (CsStringStart(s, k, out var p)) { k = CsSkipString(s, k, p); continue; }
            if (s[k] == '\'')
            {
                k++;
                while (k < s.Length && s[k] != '\'') k += s[k] == '\\' ? 2 : 1;
                k++;
                continue;
            }
            if (s[k] == '{') depth++;
            else if (s[k] == '}' && --depth == 0) return k + 1;
            k++;
        }
        return s.Length;
    }

    // ------------------------------------------------------------------ TypeScript / JavaScript / JSON

    /// <summary>
    /// Line and block comments, '…' and "…" strings, and `…` templates whose <c>${…}</c> holes stay code
    /// (with their own strings stripped).
    /// </summary>
    public static StrippedSource TypeScript(string src)
    {
        var b = new Buffers(src);
        TsScan(b, 0, src.Length, stopAtBrace: false);
        return b.Result();
    }

    /// <summary>
    /// Scans code from <paramref name="i"/> to <paramref name="to"/>; with <paramref name="stopAtBrace"/>,
    /// stops after the `}` that closes the hole or expression it started in. Returns where it stopped.
    /// </summary>
    private static int TsScan(Buffers b, int i, int to, bool stopAtBrace)
    {
        var s = b.Src;
        var depth = 0;
        while (i < to)
        {
            var c = s[i];
            if (c == '/' && i + 1 < to && s[i + 1] == '/')
            {
                var end = s.IndexOf('\n', i);
                if (end < 0 || end > to) end = to;
                b.Comment(i, end);
                i = end;
            }
            else if (c == '/' && i + 1 < to && s[i + 1] == '*')
            {
                var end = s.IndexOf("*/", i + 2, StringComparison.Ordinal);
                end = end < 0 || end + 2 > to ? to : end + 2;
                b.Comment(i, end);
                i = end;
            }
            else if (c is '\'' or '"')
            {
                var j = i + 1;
                while (j < to && s[j] != c && s[j] != '\n')
                    j += s[j] == '\\' ? 2 : 1;
                var end = Math.Min(j + 1, to);
                b.StringContent(i + 1, Math.Max(i + 1, Math.Min(j, to)));
                i = end;
            }
            else if (c == '`')
            {
                i = TsTemplate(b, i + 1, to);
            }
            else if (c == '{')
            {
                depth++;
                i++;
            }
            else if (c == '}')
            {
                i++;
                if (stopAtBrace && depth-- == 0) return i;
            }
            else i++;
        }
        return i;
    }

    /// <summary>Template literal content from just after the opening backtick; returns past the closing one.</summary>
    private static int TsTemplate(Buffers b, int k, int to)
    {
        var s = b.Src;
        var start = k;
        while (k < to)
        {
            var ch = s[k];
            if (ch == '\\') { k += 2; continue; }
            if (ch == '`')
            {
                b.StringContent(start, k);
                return k + 1;
            }
            if (ch == '$' && k + 1 < to && s[k + 1] == '{')
            {
                b.StringContent(start, k);
                k = TsScan(b, k + 2, to, stopAtBrace: true);
                start = k;
                continue;
            }
            k++;
        }
        b.StringContent(start, to);
        return to;
    }

    // ------------------------------------------------------------------ Go

    /// <summary>Line and block comments, "…" strings, `…` raw strings, '…' runes.</summary>
    public static StrippedSource Go(string src)
    {
        var b = new Buffers(src);
        var i = 0;
        while (i < src.Length)
        {
            var c = src[i];
            if (c == '/' && i + 1 < src.Length && src[i + 1] == '/')
            {
                var end = src.IndexOf('\n', i);
                if (end < 0) end = src.Length;
                b.Comment(i, end);
                i = end;
            }
            else if (c == '/' && i + 1 < src.Length && src[i + 1] == '*')
            {
                var end = src.IndexOf("*/", i + 2, StringComparison.Ordinal);
                end = end < 0 ? src.Length : end + 2;
                b.Comment(i, end);
                i = end;
            }
            else if (c == '`')
            {
                var end = src.IndexOf('`', i + 1);
                if (end < 0) end = src.Length;
                b.StringContent(i + 1, end);
                i = Math.Min(end + 1, src.Length);
            }
            else if (c is '"' or '\'')
            {
                var j = i + 1;
                while (j < src.Length && src[j] != c && src[j] != '\n')
                    j += src[j] == '\\' ? 2 : 1;
                b.StringContent(i + 1, Math.Min(j, src.Length));
                i = Math.Min(j + 1, src.Length);
            }
            else i++;
        }
        return b.Result();
    }

    // ------------------------------------------------------------------ Svelte

    /// <summary>
    /// <c>&lt;script&gt;</c> as TypeScript, <c>&lt;style&gt;</c> with its block comments stripped, and the
    /// markup with <c>&lt;!-- --&gt;</c> comments stripped, quoted attribute values as strings, and every
    /// <c>{…}</c> expression as TypeScript. Text between tags stays visible: in a component it is UI.
    /// </summary>
    public static StrippedSource Svelte(string src)
    {
        var b = new Buffers(src);
        var i = 0;
        while (i < src.Length)
        {
            if (StartsWithTag(src, i, "script") is { } scriptOpen)
            {
                var close = src.IndexOf("</script", scriptOpen, StringComparison.OrdinalIgnoreCase);
                if (close < 0) close = src.Length;
                TsScan(b, scriptOpen, close, stopAtBrace: false);
                i = close;
                continue;
            }
            if (StartsWithTag(src, i, "style") is { } styleOpen)
            {
                var close = src.IndexOf("</style", styleOpen, StringComparison.OrdinalIgnoreCase);
                if (close < 0) close = src.Length;
                for (var k = styleOpen; k < close;)
                {
                    if (src[k] == '/' && k + 1 < close && src[k + 1] == '*')
                    {
                        var end = src.IndexOf("*/", k + 2, StringComparison.Ordinal);
                        end = end < 0 || end + 2 > close ? close : end + 2;
                        b.Comment(k, end);
                        k = end;
                    }
                    else k++;
                }
                i = close;
                continue;
            }
            var c = src[i];
            if (c == '<' && string.CompareOrdinal(src, i, "<!--", 0, 4) == 0)
            {
                var end = src.IndexOf("-->", i + 4, StringComparison.Ordinal);
                end = end < 0 ? src.Length : end + 3;
                b.Comment(i, end);
                i = end;
            }
            else if (c == '<' && i + 1 < src.Length && (char.IsLetter(src[i + 1]) || src[i + 1] == '/'))
            {
                i = SvelteTag(b, i + 1);
            }
            else if (c == '{')
            {
                i = TsScan(b, i + 1, src.Length, stopAtBrace: true);
            }
            else i++;
        }
        return b.Result();
    }

    /// <summary>Index just past the `&gt;` of an opening <paramref name="name"/> tag at <paramref name="i"/>, else null.</summary>
    private static int? StartsWithTag(string s, int i, string name)
    {
        if (s[i] != '<' || i + 1 + name.Length > s.Length) return null;
        if (string.Compare(s, i + 1, name, 0, name.Length, StringComparison.OrdinalIgnoreCase) != 0) return null;
        var after = i + 1 + name.Length;
        if (after < s.Length && !(char.IsWhiteSpace(s[after]) || s[after] == '>')) return null;
        var gt = s.IndexOf('>', after);
        return gt < 0 ? s.Length : gt + 1;
    }

    /// <summary>Inside a markup tag: quoted values are strings, braces are expressions. Returns past `&gt;`.</summary>
    private static int SvelteTag(Buffers b, int k)
    {
        var s = b.Src;
        while (k < s.Length)
        {
            var ch = s[k];
            if (ch == '>') return k + 1;
            if (ch is '"' or '\'')
            {
                var end = s.IndexOf(ch, k + 1);
                if (end < 0) end = s.Length;
                b.StringContent(k + 1, end);
                k = Math.Min(end + 1, s.Length);
            }
            else if (ch == '{') k = TsScan(b, k + 1, s.Length, stopAtBrace: true);
            else k++;
        }
        return k;
    }
}
