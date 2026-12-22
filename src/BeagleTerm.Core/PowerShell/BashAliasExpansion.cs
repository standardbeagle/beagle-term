using System.Collections;
using System.Management.Automation.Runspaces;
using PsBash.Core.Parser;
using PsBash.Core.Parser.Ast;
using Command = PsBash.Core.Parser.Ast.Command;

namespace BeagleTerm.PowerShell;

/// <summary>
/// What a typed line really runs once the shell's own aliases are applied.
///
/// <para>
/// ps-bash keeps a user's aliases as bash text in <c>$global:BashUserAliases</c>; the PowerShell
/// function it registers for each is a generic trampoline (<c>alias body + args → transpile →
/// Invoke-Expression</c>) that never names the target program. Reading the function's body to find
/// out what it launches therefore cannot work for any alias. The bash text is the source of truth,
/// and bash's own rules say how to read it: expand the first word, strip leading
/// <c>NAME=value</c> assignments, take the first word of what is left. That is done with
/// ps-bash's parser, so it is correct for every alias and every program, with no list of names.
/// </para>
/// </summary>
internal static class BashAliasExpansion
{
    /// <summary>One simple command, fully expanded: leading assignments, then the program and its argv.</summary>
    internal readonly record struct SimpleInvocation(IReadOnlyList<(string Name, string Value)> Env, IReadOnlyList<string> Argv);

    private const int MaxAliasDepth = 8;

    /// <summary>
    /// Expands <paramref name="line"/>'s command word through the session's bash aliases and returns
    /// the single simple command it becomes. Null when <paramref name="line"/> names no alias, or
    /// expands to anything other than one simple command with literal words (a pipeline, a
    /// substitution, a redirection) — those are for the shell to run, not for a terminal to exec.
    /// </summary>
    /// <param name="ctx">
    /// When given, the expanded words go through bash word expansion (<see cref="BashWordExpansion"/>):
    /// <c>cdsp ~/x</c> becomes <c>claude … /home/me/x</c>. Without it only literal words are accepted,
    /// which is all a routing decision needs.
    /// </param>
    internal static SimpleInvocation? TryExpand(string line, Runspace runspace, LaunchContext? ctx = null)
    {
        var aliases = ReadAliases(runspace);
        if (aliases is null || aliases.Count == 0) return null;

        if (ApplyAliases(line, aliases) is not { } current) return null;

        Command? parsed;
        try { parsed = BashParser.Parse(current); }
        catch (Exception) { return null; }

        if (parsed is not Command.Simple { Words.Length: > 0 } simple || !simple.Redirects.IsDefaultOrEmpty)
            return null;

        var env = new List<(string, string)>();
        foreach (var pair in simple.EnvPairs)
        {
            if (pair.Value is null) { env.Add((pair.Name, "")); continue; }
            var v = ctx is null ? Literal(pair.Value) : BashWordExpansion.ExpandAssignmentValue(pair.Value, ctx);
            if (v is null) return null;
            env.Add((pair.Name, v));
        }

        var argv = new List<string>();
        foreach (var word in simple.Words)
        {
            if (ctx is null)
            {
                if (Literal(word) is not { } w) return null;
                argv.Add(w);
            }
            else
            {
                if (BashWordExpansion.ExpandWord(word, ctx) is not { } fields) return null;
                argv.AddRange(fields);
            }
        }
        return argv.Count == 0 ? null : new SimpleInvocation(env, argv);
    }

    /// <summary>
    /// <paramref name="line"/> with bash's alias substitution applied; null when no word was an alias.
    ///
    /// <para>
    /// Bash's rules, in its words: the first word of a simple command is checked for an alias; the
    /// first word of the replacement text is checked in turn, but a word identical to an alias being
    /// expanded is not expanded a second time (that is what stops <c>alias ls='ls -l'</c> recursing);
    /// and <b>if the last character of the alias value is a blank, the next command word following
    /// the alias is also checked</b>. That last rule is what <c>alias sudo='sudo '</c> exists for:
    /// <c>sudo ll</c> runs <c>sudo ls -l</c>. Trimming the body lost it, and <c>ll</c> went to sudo
    /// as a program name.
    /// </para>
    /// </summary>
    internal static string? ApplyAliases(string line, IReadOnlyDictionary<string, string> aliases)
    {
        var text = line.Trim();
        var expandedAny = false;
        var seen = new HashSet<string>(StringComparer.Ordinal);
        // Where the word after each blank-ended replacement starts, nearest first: each is checked
        // once the word before it turns out not to be an alias.
        var pending = new Stack<int>();
        var pos = 0;
        var expansions = 0;
        while (true)
        {
            while (pos < text.Length && text[pos] is ' ' or '\t') pos++;
            var end = pos >= text.Length ? -1 : text.IndexOfAny([' ', '\t'], pos);
            if (end < 0) end = text.Length;
            var word = text[pos..end];

            if (word.Length > 0 && expansions < MaxAliasDepth
                && aliases.TryGetValue(word, out var body) && seen.Add(word))
            {
                text = text[..pos] + body + text[end..];
                var delta = body.Length - word.Length;
                // Offsets past the replaced word moved with it.
                if (pending.Count > 0)
                {
                    var shifted = pending.Reverse().Select(p => p >= end ? p + delta : p).ToList();
                    pending.Clear();
                    foreach (var p in shifted) pending.Push(p);
                }
                if (body.Length > 0 && body[^1] is ' ' or '\t') pending.Push(pos + body.Length);
                expandedAny = true;
                expansions++;
                continue; // the replacement's first word is checked next
            }

            // Not an alias: the next word to check, if any, follows a blank-ended replacement.
            if (pending.Count == 0) break;
            pos = pending.Pop();
        }
        return expandedAny ? text : null;
    }

    /// <summary>The argv a terminal starts for <paramref name="inv"/>: <c>env K=V</c> first when the alias pins any.</summary>
    internal static IReadOnlyList<string> ToArgv(SimpleInvocation inv)
    {
        var argv = new List<string>();
        if (inv.Env.Count > 0)
        {
            argv.Add("env");
            foreach (var (k, v) in inv.Env) argv.Add($"{k}={v}");
        }
        argv.AddRange(inv.Argv);
        return argv;
    }

    /// <summary>The command line to hand a terminal: <c>env K=V program args…</c>, quoted where a word needs it.</summary>
    internal static string ToCommandLine(SimpleInvocation inv)
    {
        var parts = new List<string>();
        if (inv.Env.Count > 0)
        {
            parts.Add("env");
            foreach (var (k, v) in inv.Env) parts.Add($"{k}={Quote(v)}");
        }
        foreach (var a in inv.Argv) parts.Add(Quote(a));
        return string.Join(' ', parts);
    }

    /// <summary>
    /// <paramref name="s"/> as one bash word that means exactly <paramref name="s"/>: bare when every
    /// character is inert, else single-quoted (inside which nothing is special) with each <c>'</c>
    /// written as <c>'\''</c>. The frontend's fallback tokenizer (<c>parseCommandLine</c>) reads it
    /// back with bash's rules; <c>command-line-roundtrip.json</c> pins both directions.
    /// </summary>
    internal static string Quote(string s)
        => s.Length > 0 && s.All(IsInert)
            ? s
            : BeagleTerm.Pty.Transport.PosixShell.Quote(s);

    /// <summary>A character bash gives no meaning to in an unquoted word (ASCII only: a letter in another script is left quoted).</summary>
    internal static bool IsInert(char c) => char.IsAsciiLetterOrDigit(c) || "-_./=:@%+,".Contains(c);

    /// <summary>A word's text when it is fixed at parse time (no expansion of any kind), else null.</summary>
    internal static string? Literal(CompoundWord word)
    {
        var sb = new System.Text.StringBuilder();
        foreach (var part in word.Parts)
        {
            switch (part)
            {
                case WordPart.Literal l: sb.Append(l.Value); break;
                case WordPart.EscapedLiteral e: sb.Append(e.Value); break;
                case WordPart.SingleQuoted q: sb.Append(q.Value); break;
                case WordPart.DoubleQuoted { Parts: var inner }:
                    foreach (var p in inner)
                    {
                        if (p is WordPart.Literal il) sb.Append(il.Value);
                        else if (p is WordPart.EscapedLiteral ie) sb.Append(ie.Value);
                        else return null;
                    }
                    break;
                default: return null;
            }
        }
        return sb.ToString();
    }

    internal static Dictionary<string, string>? ReadAliases(Runspace runspace)
    {
        try
        {
            using var ps = System.Management.Automation.PowerShell.Create();
            ps.Runspace = runspace;
            ps.AddScript("$global:BashUserAliases");
            var raw = ps.Invoke();
            if (raw.Count == 0 || raw[0]?.BaseObject is not IDictionary dict) return null;
            var map = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (DictionaryEntry e in dict)
                if (e.Key is string k && e.Value is { } v) map[k] = v.ToString() ?? "";
            return map;
        }
        catch (Exception) { return null; }
    }
}
