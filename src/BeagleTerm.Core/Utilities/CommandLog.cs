using System.ComponentModel;
using System.Text.RegularExpressions;

namespace BeagleTerm.Utilities;

/// <summary>
/// The one owner of how a log names a command: the program's file name and how many arguments it got
/// (<c>claude (3 args)</c>), never the arguments. A command line can hold a token, a prompt, a password or an
/// <c>API_KEY=…</c> in front of the program, and log files are kept for days and sent along with bug reports.
/// <para>
/// For logs and logged events only. What the user is meant to see (a terminal's title, history, transcripts, restart
/// records, an error on screen) keeps the command as it is. <c>LoggedCommandInvariantTests</c> fails on a log call that is
/// given a command, its arguments or a message payload directly.
/// </para>
/// </summary>
public static partial class CommandLog
{
    /// <summary>What a command is called when its program can't be told from its text for certain.</summary>
    public const string Unnamed = "a command";

    /// <summary><c>npm (2 args)</c>. <paramref name="command"/> may itself be a whole command line; the words after its program count too.</summary>
    public static string Name(string? command, IReadOnlyCollection<string>? args = null)
    {
        var program = Program(command);
        var count = Args(command, args);
        return $"{program} ({count} arg{(count == 1 ? "" : "s")})";
    }

    /// <summary>The program's file name alone, or <see cref="Unnamed"/>.</summary>
    public static string Program(string? command) => Split(command).Program;

    /// <summary>How many arguments <see cref="Name"/> says it has.</summary>
    public static int Args(string? command, IReadOnlyCollection<string>? args = null) => Split(command).Args + (args?.Count ?? 0);

    /// <summary>
    /// An exception as <c>Type: message</c>. A message that quotes the command for the user
    /// (<see cref="IQuotesCommand"/>) is replaced by its form for the log.
    /// </summary>
    public static string Fault(Exception ex) =>
        $"{ex.GetType().Name}: {(ex is IQuotesCommand quotes ? quotes.LogMessage : ex.Message)}";

    /// <summary>
    /// What to throw instead when starting a program failed, or null when <paramref name="ex"/> quotes nothing.
    /// Porta.Pty quotes the whole command line, or the argument it refused, and <c>Process.Start</c> the file name it
    /// was given (which can be a whole command line too); those messages end in a log. This one is of the same type,
    /// names the program and keeps the error code, with the system's own text for it.
    /// </summary>
    public static Exception? StartFault(string? command, IReadOnlyCollection<string>? args, Exception ex) => ex switch
    {
        InvalidOperationException { InnerException: Win32Exception why } =>
            new InvalidOperationException(NotStarted(command, args, why), new Win32Exception(why.NativeErrorCode)),
        Win32Exception raw => new Win32Exception(raw.NativeErrorCode, NotStarted(command, args, raw)),
        // Names the parameter only.
        ArgumentNullException => null,
        ArgumentOutOfRangeException range =>
            new ArgumentOutOfRangeException(range.ParamName, $"{Name(command, args)} could not be started: a value it was given is out of range"),
        ArgumentException refused =>
            new ArgumentException($"{Name(command, args)} could not be started: a value it was given is not allowed", refused.ParamName),
        _ => null,
    };

    private static string NotStarted(string? command, IReadOnlyCollection<string>? args, Win32Exception why) =>
        $"{Name(command, args)} could not be started: {new Win32Exception(why.NativeErrorCode).Message} (error {why.NativeErrorCode})";

    /// <summary>
    /// <c>ToString()</c> of an <see cref="IQuotesCommand"/> exception: a log written with <c>{ex}</c> gets the log's
    /// form of the message, the stack, and of an inner exception its type and code only.
    /// </summary>
    public static string Trace(Exception ex) =>
        Fault(ex) + (ex.InnerException is { } inner ? $" ---> {inner.GetType().Name} ({(inner is Win32Exception native ? native.NativeErrorCode : inner.HResult)})" : "") + (ex.StackTrace is { } stack ? "\n" + stack : "");

    /// <summary>
    /// The program and the number of words after it. Everything uncertain is <see cref="Unnamed"/>: a value with a
    /// space, a <c>$(…)</c> or an open quote must never be mistaken for the program.
    /// </summary>
    private static (string Program, int Args) Split(string? command)
    {
        var rest = (command ?? "").Trim();
        if (rest.Length == 0) return (Unnamed, 0);

        // C:\Program Files and a user's folder may hold spaces without quotes; the rest of such a path may not.
        // C:\Users\tool.exe other\file.exe is a program and its argument, not a folder called "tool.exe other".
        if (SpacedWindowsProgram().Match(rest) is { Success: true } path && !ProgramThenMore().IsMatch(path.Value))
            return (FileName(path.Value), Words(rest[path.Length..])?.Count ?? 0);

        if (Words(rest) is not { } words) return (Unnamed, 0);
        var i = 0;
        while (i < words.Count && Assignment().IsMatch(words[i].Text))
            if (!PlainAssignment().IsMatch(words[i++].Raw)) return (Unnamed, words.Count - i);
        var called = i < words.Count && words[i].Raw is "&" or ".";
        if (called) i++;
        if (i >= words.Count) return (Unnamed, 0);
        // A quoted first word is a program only when it is called or is a path: 'some text' | clip starts with text.
        var word = words[i];
        if (word.Raw[0] is '"' or '\'' && !called && !Rooted(word.Text)) return (Unnamed, words.Count - i - 1);
        // An expansion or an assignment of another shell ($env:TOKEN='a/b'): what follows its last slash is a value.
        if (word.Text.AsSpan().IndexOfAny("=$`;|&<>{}*?!%") >= 0) return (Unnamed, words.Count - i - 1);
        // C:\my tools\x.exe without quotes: the first word is only a piece of the path.
        if (word.Raw[0] is not ('"' or '\'') && word.Text.Contains('\\') && !Path.HasExtension(word.Text)
            && i + 1 < words.Count && words[i + 1].Raw[0] is not ('-' or '/')) return (Unnamed, words.Count - i - 1);
        return (FileName(word.Text), words.Count - i - 1);
    }

    /// <summary>The file name of a program's path, with either system's separators; <see cref="Unnamed"/> for anything that isn't a plain name.</summary>
    private static string FileName(string path)
    {
        var name = path[(path.LastIndexOfAny(['/', '\\']) + 1)..];
        return PlainName().IsMatch(name) ? name : Unnamed;
    }

    private static bool Rooted(string path) => path.StartsWith('/') || path.StartsWith("~/", StringComparison.Ordinal)
        || path.StartsWith(@"\\", StringComparison.Ordinal) || (path.Length > 2 && char.IsAsciiLetter(path[0]) && path[1] == ':' && path[2] is '\\' or '/');

    /// <summary>The words of a line, quotes taken off (<c>Raw</c> keeps them); null when a quote stays open.</summary>
    private static List<(string Text, string Raw)>? Words(string line)
    {
        var words = new List<(string, string)>();
        var text = new System.Text.StringBuilder();
        var start = -1;
        char? quote = null;
        for (var i = 0; i <= line.Length; i++)
        {
            var end = i == line.Length;
            if (end && quote is not null) return null;
            if (end || (quote is null && char.IsWhiteSpace(line[i])))
            {
                if (start >= 0) words.Add((text.ToString(), line[start..i]));
                text.Clear();
                start = -1;
                continue;
            }
            if (start < 0) start = i;
            var c = line[i];
            if (quote is null && c is '"' or '\'') quote = c;
            else if (quote == c) quote = null;
            else text.Append(c);
        }
        return words;
    }

    /// <summary>A name with spaces only in the two folders that commonly have them, and none that looks like an option.</summary>
    [GeneratedRegex(@"^[A-Za-z]:\\(?:Program Files(?: \(x86\))?|Users\\[^\s\\/:""<>|?*]+(?: [^\s\\/:""<>|?*-][^\s\\/:""<>|?*]*)*)\\[^\s""=$`;|&<>{}*?!%]*\.(?:exe|cmd|bat|com|ps1)(?=\s|$)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex SpacedWindowsProgram();

    [GeneratedRegex(@"\.(?:exe|cmd|bat|com|ps1)\s", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ProgramThenMore();

    [GeneratedRegex(@"^[A-Za-z_][A-Za-z0-9_]*=")]
    private static partial Regex Assignment();

    /// <summary>An assignment that is certainly one word: no expansion, no escape, quotes only around the whole value.</summary>
    [GeneratedRegex(@"^[A-Za-z_][A-Za-z0-9_]*=(?:[^\s""'`$\\();&|<>]*|'[^']*'|""[^""`$\\]*"")$")]
    private static partial Regex PlainAssignment();

    [GeneratedRegex(@"^[A-Za-z0-9_][A-Za-z0-9_.+@-]{0,63}$")]
    private static partial Regex PlainName();
}

/// <summary>
/// An exception whose message quotes a command, or an agent's own words, for the user. The message stays as it is on
/// screen; <see cref="LogMessage"/> is what a log says instead (<see cref="CommandLog.Fault"/>; override
/// <c>ToString</c> with <see cref="CommandLog.Trace"/>).
/// </summary>
public interface IQuotesCommand
{
    string LogMessage { get; }
}
