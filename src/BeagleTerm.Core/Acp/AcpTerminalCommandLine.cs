using System.Text.Json;

namespace BeagleTerm.Acp;

/// <summary>How a <c>terminal/create</c>'s command is shown, and how it is started.</summary>
public static class AcpTerminalCommandLine
{
    /// <summary>The command as one line for a person (the permission prompt, the block's header, the log).</summary>
    public static string Display(string command, IReadOnlyList<string> args)
        => args.Count == 0 ? command : command + " " + string.Join(' ', args.Select(Quote));

    private static string Quote(string arg)
        => arg.Length > 0 && !arg.Any(c => char.IsWhiteSpace(c) || c is '"' or '\'' or '\\' or '$' or '`')
            ? arg
            : "'" + arg.Replace("'", "'\\''") + "'";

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
