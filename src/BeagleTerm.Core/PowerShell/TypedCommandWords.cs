using System.Management.Automation.Runspaces;
using System.Text;
using PsBash.Core.Parser;
using Sma = System.Management.Automation.Language;
using Command = PsBash.Core.Parser.Ast.Command;

namespace BeagleTerm.PowerShell;

/// <summary>The names a session gives to other commands: bash aliases (<c>gs='git status'</c>) and PowerShell aliases.</summary>
internal sealed record SessionCommandAliases(
    IReadOnlyDictionary<string, string> Bash, IReadOnlyDictionary<string, string> PowerShell)
{
    public static readonly SessionCommandAliases None = new(
        new Dictionary<string, string>(), new Dictionary<string, string>());

    /// <summary>Reads both tables from an idle runspace. The caller holds the runspace.</summary>
    internal static SessionCommandAliases Read(Runspace runspace)
    {
        var bash = BashAliasExpansion.ReadAliases(runspace) ?? new Dictionary<string, string>(StringComparer.Ordinal);
        var powerShell = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        // Asked from here, not by a script: a session in PowerShell's limited mode refuses the method call.
        foreach (var command in runspace.SessionStateProxy.InvokeCommand.GetCommands("*", System.Management.Automation.CommandTypes.Alias, nameIsPattern: true))
            if (command is System.Management.Automation.AliasInfo alias) powerShell[alias.Name] = alias.Definition;
        return new SessionCommandAliases(bash, powerShell);
    }
}

/// <summary>
/// A typed line read as ONE simple command with fixed words, quoting removed, or null when it is anything else.
///
/// <para>
/// Each shell's own parser reads it (ps-bash's for bash, PowerShell's for PowerShell), so <c>git "status"</c> is
/// <c>git status</c> and a line with a pipe, a redirection, a second command, a background job, a variable, a wildcard,
/// a substitution or a leading <c>NAME=value</c> is not a simple command and is left for the shell to run as typed.
/// </para>
/// </summary>
internal static class TypedCommandWords
{
    internal const int MaxLineChars = 4000;
    private const int MaxAliasDepth = 8;

    /// <param name="Typed">The words as typed.</param>
    /// <param name="Expanded">The words once the session's aliases are applied; the same list when none applies.</param>
    internal sealed record Reading(IReadOnlyList<string> Typed, IReadOnlyList<string> Expanded);

    internal static Reading? Read(string line, bool bashMode, SessionCommandAliases aliases)
    {
        if (string.IsNullOrWhiteSpace(line) || line.Length > MaxLineChars) return null;
        if ((bashMode ? BashWords(line) : PowerShellWords(line)) is not { Count: > 0 } typed) return null;
        // An alias that expands to more than one simple command leaves nothing a rule could match by its real name.
        return new Reading(typed, Expand(line, typed, bashMode, aliases) ?? []);
    }

    private static IReadOnlyList<string>? Expand(string line, IReadOnlyList<string> typed, bool bashMode, SessionCommandAliases aliases)
    {
        if (bashMode)
        {
            // On the text, before parsing: bash's own order, and its rules for quoted names and trailing blanks.
            return aliases.Bash.Count > 0 && BashAliasExpansion.ApplyAliases(line, aliases.Bash) is { } text ? BashWords(text) : typed;
        }

        // ps-bash also defines a function for each bash alias, so `gs` typed in PowerShell runs the same bash text.
        var words = typed;
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (var depth = 0; depth < MaxAliasDepth && seen.Add(words[0]); depth++)
        {
            if (aliases.PowerShell.TryGetValue(words[0], out var target)) words = [target, .. words.Skip(1)];
            else if (aliases.Bash.TryGetValue(words[0], out var body))
            {
                if (BashWords(BashAliasExpansion.ApplyAliases(body, aliases.Bash) ?? body) is not { Count: > 0 } head) return null;
                words = [.. head, .. words.Skip(1)];
            }
            else break;
        }
        return words;
    }

    internal static IReadOnlyList<string>? BashWords(string line)
    {
        Command? parsed;
        try { parsed = BashParser.Parse(line.Trim()); }
        catch (Exception) { return null; }
        if (parsed is not Command.Simple { Words.Length: > 0 } simple
            || !simple.Redirects.IsDefaultOrEmpty || !simple.EnvPairs.IsDefaultOrEmpty || !simple.HereDocs.IsDefaultOrEmpty)
            return null;
        var words = new List<string>(simple.Words.Length);
        foreach (var word in simple.Words)
        {
            if (BashAliasExpansion.Literal(word) is not { } text) return null;
            words.Add(text);
        }
        return words;
    }

    internal static IReadOnlyList<string>? PowerShellWords(string line)
    {
        var ast = Sma.Parser.ParseInput(line, out _, out var errors);
        if (errors.Length > 0 || ast.ParamBlock is not null || ast.BeginBlock is not null || ast.ProcessBlock is not null
            || ast.EndBlock is not { Statements: [Sma.PipelineAst { Background: false, PipelineElements: [Sma.CommandAst command] }] }
            || command.Redirections.Count > 0 || command.InvocationOperator != Sma.TokenKind.Unknown)
            return null;

        var words = new List<string>(command.CommandElements.Count);
        foreach (var element in command.CommandElements)
        {
            if (Word(element) is not { } text) return null;
            words.Add(text);
        }
        return words;
    }

    /// <summary>What a program is given for one PowerShell argument, when that is fixed by the text alone.</summary>
    private static string? Word(Sma.CommandElementAst element) => element switch
    {
        Sma.StringConstantExpressionAst s => s.Value,
        Sma.ConstantExpressionAst c => c.Extent.Text,
        Sma.CommandParameterAst { Argument: null } p => p.Extent.Text,
        // `-L 10,20`: an array of constants written without blanks reaches a program as it was typed.
        Sma.ArrayLiteralAst a when a.Elements.All(e => e is Sma.ConstantExpressionAst and not Sma.StringConstantExpressionAst { StringConstantType: not Sma.StringConstantType.BareWord })
            && !a.Extent.Text.Any(char.IsWhiteSpace) => a.Extent.Text,
        _ => null,
    };

    /// <summary><paramref name="word"/> written so the named shell reads back exactly that one word.</summary>
    internal static string Quote(string word, bool bashMode)
    {
        if (bashMode) return BashAliasExpansion.Quote(word);
        return word.Length > 0 && word.All(c => char.IsAsciiLetterOrDigit(c) || "-_./\\=+:".Contains(c)) ? word : QuotePowerShell(word);
    }

    /// <summary>A PowerShell single-quoted string. Every quote PowerShell reads as a single quote is doubled, the curly ones included.</summary>
    internal static string QuotePowerShell(string text)
    {
        var sb = new StringBuilder("'");
        foreach (var c in text)
        {
            sb.Append(c);
            if (c is '\'' or '\u2018' or '\u2019' or '\u201a' or '\u201b') sb.Append(c);
        }
        return sb.Append('\'').ToString();
    }
}
