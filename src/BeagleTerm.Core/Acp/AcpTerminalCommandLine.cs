using System.Globalization;
using System.Text;
using System.Text.Json;

namespace BeagleTerm.Acp;

/// <summary>How a <c>terminal/create</c>'s command is shown, and how it is started.</summary>
public static class AcpTerminalCommandLine
{
    /// <summary>
    /// The command as one line for a person (the permission prompt, the block's header, the log). What is
    /// shown is what runs: with arguments, anything a shell would read specially is quoted, so
    /// <c>echo 'x; y'</c> never reads as two commands; and no character can hide or rearrange the text.
    /// </summary>
    public static string Display(string command, IReadOnlyList<string> args)
        => args.Count == 0 ? Visible(command) : string.Join(' ', args.Prepend(command).Select(a => Visible(Quote(a))));

    private static string Quote(string arg)
        => arg.Length > 0 && arg.All(c => char.IsLetterOrDigit(c) || "_-./:=@%+,".Contains(c))
            ? arg
            : "'" + arg.Replace("'", "'\\''") + "'";

    /// <summary>A line break as ⏎, and every other control, bidirectional or zero-width character by its code.</summary>
    private static string Visible(string text)
    {
        var sb = new StringBuilder(text.Length);
        foreach (var rune in text.EnumerateRunes())
        {
            if (rune.Value == '\n') sb.Append('⏎');
            else if (Rune.GetUnicodeCategory(rune) is UnicodeCategory.Control or UnicodeCategory.Format
                     or UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator)
                sb.Append($"<U+{rune.Value:X4}>");
            else sb.Append(rune.ToString());
        }
        return sb.ToString();
    }

    /// <summary>
    /// What the user is asked about a terminal nobody approved. The prompt shows this text and nothing else,
    /// on the desktop and the phone alike, so it carries everything that differs from a plain command in the
    /// chat's folder: the folder when it is another, and every environment variable the agent sets. The only
    /// real line breaks in it are these, so no command can pose as a folder or a variable.
    /// </summary>
    public static string Question(AcpTerminalSpec spec, string chatCwd)
    {
        var sb = new StringBuilder("Run ").Append(Display(spec.Command, spec.Args));
        if (!AcpTerminalGrants.SameFolder(spec.Cwd, chatCwd)) sb.Append("\nFolder: ").Append(Visible(spec.Cwd));
        foreach (var (name, value) in spec.Env)
            sb.Append("\nSets ").Append(Visible(name)).Append('=').Append(Visible(Quote(value)));
        return sb.ToString();
    }

    /// <summary>
    /// The program and arguments to start. With arguments, the command is the program, as the spec
    /// has it. Without any, a command that is a whole command line — <c>npm test</c>, <c>ls | wc -l</c>,
    /// which agents send in <c>command</c> alone — runs through the host's shell (<c>/bin/sh -c</c>, or
    /// <c>cmd.exe /d /s /c</c> on Windows); a bare word is started as a program.
    /// </summary>
    public static (string Program, string[] Args) Launch(string command, IReadOnlyList<string> args, bool windows)
    {
        if (args.Count > 0 || !NeedsShell(command)) return (command, args.ToArray());
        return windows
            ? ("cmd.exe", ["/d", "/s", "/c", command])
            : ("/bin/sh", ["-c", command]);
    }

    /// <summary>Whether a command with no arguments is a command line rather than a program name.</summary>
    public static bool NeedsShell(string command)
        => command.Any(c => char.IsWhiteSpace(c) || c is '|' or '&' or ';' or '<' or '>' or '$' or '`' or '(' or ')' or '*' or '?' or '"' or '\'');

    /// <summary>The option a permission answer selected, or null for a cancel or an answer of another shape.</summary>
    public static string? SelectedOption(object? answer)
    {
        if (answer is null) return null;
        JsonElement el;
        try { el = answer is JsonElement j ? j : JsonSerializer.SerializeToElement(answer); }
        catch (NotSupportedException) { return null; }
        return el.ValueKind == JsonValueKind.Object && el.TryGetProperty("outcome", out var outcome)
            && outcome.ValueKind == JsonValueKind.Object
            && outcome.TryGetProperty("outcome", out var kind) && kind.ValueKind == JsonValueKind.String && kind.GetString() == "selected"
            && outcome.TryGetProperty("optionId", out var id) && id.ValueKind == JsonValueKind.String
                ? id.GetString()
                : null;
    }
}
