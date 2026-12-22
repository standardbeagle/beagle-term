using System.Text;
using System.Text.RegularExpressions;
using PsBash.Core.Parser;
using PsBash.Core.Parser.Ast;
using Command = PsBash.Core.Parser.Ast.Command;

namespace BeagleTerm.PowerShell;

/// <summary>
/// Where a command line's words are expanded: the variables of the session it was typed in, the
/// home directory <c>~</c> means, and the directory a glob is matched against (where the program
/// will start).
/// </summary>
public sealed record LaunchContext(Func<string, string?> GetEnv, string Cwd, string? Home);

/// <summary>
/// Turns one simple command line into the argv a terminal starts — bash's word expansion, done on
/// the host the program runs on, because a PTY execs its program directly and there is no shell in
/// between to do it.
///
/// <para>
/// Before this, <c>vim ~/notes.md</c> opened a file literally named <c>~/notes.md</c>,
/// <c>less $LOGFILE</c> opened <c>$LOGFILE</c>, and <c>vim *.md</c> opened <c>*.md</c>: the line was
/// split into words in the browser and nothing expanded them. The words come from ps-bash's parser,
/// so quoting means what bash says it means: <c>'~'</c> and <c>"*"</c> stay literal, <c>"$X"</c> is
/// one argument, an unquoted <c>$X</c> splits on whitespace, and a glob with no match is passed
/// through unchanged (bash without <c>nullglob</c>).
/// </para>
///
/// <para>
/// Anything that needs a shell to run — command, arithmetic and process substitution, brace
/// expansion, <c>${X:-default}</c> and its kin, positional parameters — makes the whole line
/// unexpandable (null). The caller then has nothing better than the line's literal words, which is
/// what every PTY spawn had before.
/// </para>
/// </summary>
public static class BashWordExpansion
{
    /// <summary>A glob that matches more than this is not something a terminal should be handed.</summary>
    private const int MaxGlobMatches = 4096;

    private static readonly Regex Identifier = new("^[A-Za-z_][A-Za-z0-9_]*$", RegexOptions.CultureInvariant);

    /// <summary>
    /// The argv <paramref name="line"/> runs: leading <c>NAME=value</c> assignments become an
    /// <c>env NAME=value</c> prefix (a PTY has no shell to apply them), then the program and its
    /// expanded arguments. Null when the line is not exactly one simple command, or a word needs a shell.
    /// </summary>
    public static IReadOnlyList<string>? ExpandLine(string line, LaunchContext ctx)
    {
        if (string.IsNullOrWhiteSpace(line)) return null;
        Command? parsed;
        try { parsed = BashParser.Parse(line.Trim()); }
        catch (Exception) { return null; }

        if (parsed is not Command.Simple { Words.Length: > 0 } simple
            || !simple.Redirects.IsDefaultOrEmpty || !simple.HereDocs.IsDefaultOrEmpty)
            return null;

        var argv = new List<string>();
        if (!simple.EnvPairs.IsDefaultOrEmpty && simple.EnvPairs.Length > 0)
        {
            argv.Add("env");
            foreach (var pair in simple.EnvPairs)
            {
                if (ExpandAssignmentValue(pair.Value, ctx) is not { } value) return null;
                argv.Add($"{pair.Name}={value}");
            }
        }
        var envWords = argv.Count;

        foreach (var word in simple.Words)
        {
            if (ExpandWord(word, ctx) is not { } fields) return null;
            argv.AddRange(fields);
        }
        // `$EMPTY` alone expands to no words at all: there is no program to start.
        return argv.Count > envWords ? argv : null;
    }

    /// <summary>
    /// The value of a <c>NAME=value</c> assignment: tilde, variables and quotes, but no word
    /// splitting and no globbing — what bash does on the right of an assignment.
    /// </summary>
    public static string? ExpandAssignmentValue(CompoundWord? value, LaunchContext ctx)
    {
        if (value is null) return "";
        if (ExpandParts(value.Parts, ctx, assignment: true) is not { } fields) return null;
        return string.Join(' ', fields.Select(f => f.Text.ToString()));
    }

    /// <summary>The fields one word expands to, globbed against <see cref="LaunchContext.Cwd"/>; null when it needs a shell.</summary>
    public static IReadOnlyList<string>? ExpandWord(CompoundWord word, LaunchContext ctx)
    {
        if (ExpandParts(word.Parts, ctx, assignment: false) is not { } fields) return null;

        var result = new List<string>();
        foreach (var field in fields)
        {
            var text = field.Text.ToString();
            if (text.Length == 0 && !field.Quoted) continue; // an unquoted empty expansion is no word
            if (field.HasGlob && Glob(field.Pattern.ToString(), ctx.Cwd) is { Count: > 0 } matches)
                result.AddRange(matches);
            else
                result.Add(text);
        }
        return result;
    }

    private sealed class Field
    {
        public StringBuilder Text { get; } = new();
        /// <summary>The same characters, with every literal one escaped, so only real glob characters match.</summary>
        public StringBuilder Pattern { get; } = new();
        public bool HasGlob { get; set; }
        /// <summary>Some of it was quoted, so it is a word even when empty (<c>''</c>).</summary>
        public bool Quoted { get; set; }

        public void AppendLiteral(string s)
        {
            Text.Append(s);
            foreach (var c in s)
            {
                if (c is '*' or '?' or '[' or ']' or '\\') Pattern.Append('\\');
                Pattern.Append(c);
            }
        }
    }

    private static List<Field>? ExpandParts(IEnumerable<WordPart> parts, LaunchContext ctx, bool assignment)
    {
        var fields = new List<Field> { new() };
        var first = true;
        var afterTilde = false;
        foreach (var part in parts)
        {
            var current = fields[^1];
            // The parser consumes the slash that ends a tilde prefix (`~/x` is TildeSub, Literal "x"),
            // so anything after the tilde was after a slash.
            if (afterTilde) { current.AppendLiteral("/"); afterTilde = false; }
            switch (part)
            {
                case WordPart.Literal l:
                    current.AppendLiteral(l.Value);
                    break;
                case WordPart.EscapedLiteral e:
                    current.AppendLiteral(e.Value);
                    current.Quoted = true;
                    break;
                case WordPart.SingleQuoted q:
                    current.AppendLiteral(q.Value);
                    current.Quoted = true;
                    break;
                case WordPart.AnsiCQuoted a:
                    if (DecodeAnsiC(a.Value) is not { } decoded) return null;
                    current.AppendLiteral(decoded);
                    current.Quoted = true;
                    break;
                case WordPart.DoubleQuoted d:
                    current.Quoted = true;
                    foreach (var inner in d.Parts)
                    {
                        switch (inner)
                        {
                            case WordPart.Literal il: current.AppendLiteral(il.Value); break;
                            case WordPart.EscapedLiteral ie: current.AppendLiteral(ie.Value); break;
                            default:
                                if (VariableValue(inner, ctx) is not { } v) return null;
                                current.AppendLiteral(v);
                                break;
                        }
                    }
                    break;
                case WordPart.TildeSub t:
                    // Only a word's leading tilde is special. The parser has already replaced the `~name` of an
                    // account it found with that home; one that is still here has none and stays as typed.
                    // The parser leaves User null, not empty, for a bare `~`, and puts a quoted
                    // "user" (`~"x"`, which bash leaves unexpanded) in it verbatim.
                    if (!first || (t.User is { } user && user.IndexOfAny(['"', '\'', '\\', '$']) >= 0)) return null;
                    current.AppendLiteral(string.IsNullOrEmpty(t.User) && ctx.Home is { Length: > 0 } home ? home : "~" + t.User);
                    afterTilde = true;
                    break;
                case WordPart.GlobPart g:
                    if (assignment) { current.AppendLiteral(g.Pattern); break; }
                    current.Text.Append(g.Pattern);
                    current.Pattern.Append(g.Pattern);
                    current.HasGlob = true;
                    break;
                case WordPart.SimpleVarSub or WordPart.BracedVarSub:
                {
                    if (VariableValue(part, ctx) is not { } value) return null;
                    if (assignment) { current.AppendLiteral(value); break; }
                    // Unquoted: split on whitespace (the default IFS) into separate words.
                    var pieces = value.Split([' ', '\t', '\n'], StringSplitOptions.RemoveEmptyEntries);
                    if (pieces.Length == 0) break;
                    if (char.IsWhiteSpace(value[0]) && (current.Text.Length > 0 || current.Quoted))
                        fields.Add(current = new Field());
                    for (var i = 0; i < pieces.Length; i++)
                    {
                        if (i > 0) fields.Add(current = new Field());
                        current.AppendLiteral(pieces[i]);
                    }
                    if (char.IsWhiteSpace(value[^1])) fields.Add(new Field());
                    break;
                }
                default:
                    // Command/arithmetic/process substitution, brace expansion: a shell's job.
                    return null;
            }
            first = false;
        }
        return fields;
    }

    /// <summary>A plain <c>$NAME</c> / <c>${NAME}</c>; null for anything with an operator, or a positional/special parameter.</summary>
    private static string? VariableValue(WordPart part, LaunchContext ctx)
    {
        var name = part switch
        {
            WordPart.SimpleVarSub s => s.Name,
            WordPart.BracedVarSub { Suffix: null or "", ArgWord: null } b => b.Name,
            _ => null,
        };
        if (name is null || !Identifier.IsMatch(name)) return null;
        return ctx.GetEnv(name) ?? "";
    }

    private static string? DecodeAnsiC(string raw)
    {
        var sb = new StringBuilder();
        for (var i = 0; i < raw.Length; i++)
        {
            if (raw[i] != '\\' || i + 1 == raw.Length) { sb.Append(raw[i]); continue; }
            switch (raw[++i])
            {
                case 'n': sb.Append('\n'); break;
                case 't': sb.Append('\t'); break;
                case 'r': sb.Append('\r'); break;
                case 'e' or 'E': sb.Append('\x1b'); break;
                case 'a': sb.Append('\a'); break;
                case 'b': sb.Append('\b'); break;
                case '\\': sb.Append('\\'); break;
                case '\'': sb.Append('\''); break;
                case '"': sb.Append('"'); break;
                default: return null; // octal, hex, unicode, control chars: not worth guessing
            }
        }
        return sb.ToString();
    }

    /// <summary>
    /// Paths matching <paramref name="pattern"/> (glob syntax, <c>\</c> escapes a literal), relative
    /// to <paramref name="cwd"/> unless the pattern is absolute, sorted. A leading dot is matched
    /// only by a pattern segment that starts with one.
    /// </summary>
    internal static List<string>? Glob(string pattern, string cwd)
    {
        string root;
        string rest;
        if (pattern.StartsWith('/')) { root = "/"; rest = pattern[1..]; }
        else if (OperatingSystem.IsWindows() && pattern.Length >= 3 && char.IsAsciiLetter(pattern[0]) && pattern[1] == ':' && pattern[2] == '/')
        { root = pattern[..3]; rest = pattern[3..]; }
        else { root = ""; rest = pattern; }

        var segments = SplitSegments(rest);
        var candidates = new List<string> { root };
        try
        {
            for (var s = 0; s < segments.Count; s++)
            {
                var segment = segments[s];
                if (segment.Length == 0) continue;
                var last = s == segments.Count - 1;
                var next = new List<string>();
                if (!HasGlobMeta(segment))
                {
                    var name = Unescape(segment);
                    foreach (var c in candidates) next.Add(Join(c, name));
                }
                else
                {
                    var regex = SegmentRegex(segment);
                    var dotOk = Unescape(segment).StartsWith('.');
                    foreach (var c in candidates)
                    {
                        var dir = Physical(c, cwd);
                        if (!Directory.Exists(dir)) continue;
                        foreach (var entry in Directory.EnumerateFileSystemEntries(dir))
                        {
                            var name = Path.GetFileName(entry);
                            if (name.StartsWith('.') && !dotOk) continue;
                            if (!regex.IsMatch(name)) continue;
                            if (!last && !Directory.Exists(entry)) continue;
                            next.Add(Join(c, name));
                            if (next.Count > MaxGlobMatches) return null;
                        }
                    }
                }
                candidates = next;
                if (candidates.Count == 0) return [];
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            return null;
        }

        var matches = candidates
            .Where(c => c.Length > 0 && (File.Exists(Physical(c, cwd)) || Directory.Exists(Physical(c, cwd))))
            .ToList();
        matches.Sort(StringComparer.Ordinal);
        return matches;
    }

    private static string Join(string prefix, string name)
        => prefix.Length == 0 ? name : prefix.EndsWith('/') ? prefix + name : prefix + "/" + name;

    private static string Physical(string path, string cwd)
        => path.Length == 0 ? cwd : Path.IsPathRooted(path) ? path : Path.Combine(cwd, path);

    private static List<string> SplitSegments(string pattern)
    {
        var segments = new List<string>();
        var sb = new StringBuilder();
        for (var i = 0; i < pattern.Length; i++)
        {
            if (pattern[i] == '\\' && i + 1 < pattern.Length) { sb.Append(pattern[i]).Append(pattern[++i]); continue; }
            if (pattern[i] == '/') { segments.Add(sb.ToString()); sb.Clear(); continue; }
            sb.Append(pattern[i]);
        }
        segments.Add(sb.ToString());
        return segments;
    }

    private static bool HasGlobMeta(string segment)
    {
        for (var i = 0; i < segment.Length; i++)
        {
            if (segment[i] == '\\') { i++; continue; }
            if (segment[i] is '*' or '?' or '[') return true;
        }
        return false;
    }

    private static string Unescape(string segment)
    {
        var sb = new StringBuilder();
        for (var i = 0; i < segment.Length; i++)
        {
            if (segment[i] == '\\' && i + 1 < segment.Length) i++;
            sb.Append(segment[i]);
        }
        return sb.ToString();
    }

    private static Regex SegmentRegex(string segment)
    {
        var sb = new StringBuilder("^");
        for (var i = 0; i < segment.Length; i++)
        {
            var c = segment[i];
            if (c == '\\' && i + 1 < segment.Length) { sb.Append(Regex.Escape(segment[++i].ToString())); continue; }
            if (c == '*') { sb.Append(".*"); continue; }
            if (c == '?') { sb.Append('.'); continue; }
            if (c == '[')
            {
                var close = segment.IndexOf(']', i + 2 < segment.Length ? i + 2 : i + 1);
                if (close > i)
                {
                    var body = segment[(i + 1)..close];
                    var negate = body.StartsWith('!') || body.StartsWith('^');
                    if (negate) body = body[1..];
                    sb.Append('[');
                    if (negate) sb.Append('^');
                    foreach (var bc in body)
                        sb.Append(bc is '\\' or ']' or '[' or '^' ? "\\" + bc : bc.ToString());
                    sb.Append(']');
                    i = close;
                    continue;
                }
            }
            sb.Append(Regex.Escape(c.ToString()));
        }
        sb.Append('$');
        var options = RegexOptions.CultureInvariant | (OperatingSystem.IsWindows() ? RegexOptions.IgnoreCase : RegexOptions.None);
        return new Regex(sb.ToString(), options);
    }
}
