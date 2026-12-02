using System.Text;

namespace BeagleTerm.SessionServer.Capabilities.Http;

/// <summary>
/// Splits a bash command line into words — but only one whose words are LITERAL: what a shell would
/// pass to the program without expanding anything. Quoting is POSIX (single quotes take everything
/// literally; double quotes honour <c>\$ \` \" \\</c> and a backslash-newline; outside quotes a
/// backslash escapes the next character and a backslash-newline continues the line).
///
/// <para>
/// Anything a shell would act on refuses the whole line, because the words would then not be what
/// the program receives: a <c>$</c> or a backquote (expansion, outside single quotes), an operator
/// (<c>| &amp; ; &lt; &gt; ( )</c>), a comment, a leading <c>~</c>, an unquoted glob or brace
/// (<c>* [ ] { }</c>), or a second line. A refused line is run by the real program exactly as before;
/// refusing is always the safe answer.
/// </para>
/// </summary>
internal static class ShellWords
{
    /// <summary>Longer lines are not considered at all.</summary>
    internal const int MaxLineChars = 256 * 1024;

    public static bool TrySplit(string line, out List<string> words, out string? refusal)
    {
        words = [];
        refusal = null;
        if (line.Length > MaxLineChars)
        {
            refusal = "command line too long";
            return false;
        }

        var word = new StringBuilder();
        var inWord = false;
        var i = 0;

        void EndWord(List<string> into)
        {
            if (inWord) into.Add(word.ToString());
            word.Clear();
            inWord = false;
        }

        while (i < line.Length)
        {
            var c = line[i];
            switch (c)
            {
                case ' ' or '\t':
                    EndWord(words);
                    i++;
                    continue;

                case '\r' or '\n':
                    // Trailing whitespace at the very end is not a second line.
                    if (line.AsSpan(i).Trim().IsEmpty) { i = line.Length; continue; }
                    refusal = "more than one line";
                    return false;

                case '\\':
                    if (i + 1 >= line.Length)
                    {
                        refusal = "trailing backslash";
                        return false;
                    }
                    if (line[i + 1] == '\n') { i += 2; continue; }
                    if (line[i + 1] == '\r' && i + 2 < line.Length && line[i + 2] == '\n') { i += 3; continue; }
                    word.Append(line[i + 1]);
                    inWord = true;
                    i += 2;
                    continue;

                case '\'':
                {
                    var close = line.IndexOf('\'', i + 1);
                    if (close < 0)
                    {
                        refusal = "unterminated quote";
                        return false;
                    }
                    word.Append(line, i + 1, close - i - 1);
                    inWord = true;
                    i = close + 1;
                    continue;
                }

                case '"':
                {
                    i++;
                    inWord = true;
                    var closed = false;
                    while (i < line.Length)
                    {
                        var d = line[i];
                        if (d == '"') { closed = true; i++; break; }
                        if (d is '$' or '`')
                        {
                            refusal = "needs shell expansion";
                            return false;
                        }
                        if (d == '\\' && i + 1 < line.Length)
                        {
                            var n = line[i + 1];
                            if (n is '$' or '`' or '"' or '\\') { word.Append(n); i += 2; continue; }
                            if (n == '\n') { i += 2; continue; }
                        }
                        word.Append(d);
                        i++;
                    }
                    if (!closed)
                    {
                        refusal = "unterminated quote";
                        return false;
                    }
                    continue;
                }

                case '$' or '`':
                    refusal = "needs shell expansion";
                    return false;

                case '|' or '&' or ';' or '<' or '>' or '(' or ')':
                    refusal = "shell operator";
                    return false;

                case '*' or '[' or ']' or '{' or '}':
                    refusal = "unquoted glob or brace";
                    return false;

                case '#' or '~' when !inWord:
                    refusal = c == '#' ? "comment" : "home expansion";
                    return false;

                default:
                    word.Append(c);
                    inWord = true;
                    i++;
                    continue;
            }
        }

        EndWord(words);
        return true;
    }

    /// <summary>
    /// A word as a single-quoted shell word that <see cref="TrySplit"/> reads back exactly; a word
    /// made only of safe characters is left bare.
    /// </summary>
    public static string Quote(string word)
    {
        if (word.Length > 0 && word.All(IsBareSafe)) return word;
        return "'" + word.Replace("'", "'\\''") + "'";
    }

    private static bool IsBareSafe(char c) =>
        char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.' or '/' or ':' or ',' or '+' or '=' or '@' or '%';
}
