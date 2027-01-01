using System.ComponentModel;
using BeagleTerm.Acp;
using BeagleTerm.Utilities;

namespace BeagleTerm.SessionServer;

/// <summary>
/// Turns the command a spawn names into the executable to start, the way the user's own shell
/// would find it — for every daemon spawn (<c>process.spawn</c> pipes and PTY, <c>session.create</c>).
///
/// <para>
/// The daemon is started non-interactively (a background job over WSL/SSH), so its PATH is the
/// one a non-interactive shell has — and CLI installers routinely put their bin directory on PATH
/// from <c>~/.bashrc</c> alone, which only an interactive shell reads. Process start (and a PTY's
/// exec) search the DAEMON's PATH, not the child's environment, so a bare <c>claude</c> installed
/// at <c>~/.local/bin/claude</c> failed with "No such file or directory" on a host where the
/// user runs it daily. <see cref="AgentExecutableResolver"/> already solved exactly this for
/// <c>/acp</c> (an interactive-shell PATH probe, cached, with a timeout backoff; the live
/// User/Machine PATH and PATHEXT on Windows); nothing in the session server used it.
/// </para>
/// </summary>
internal static class SpawnCommandResolver
{
    /// <summary>
    /// The executable for <paramref name="command"/>: an absolute path when one is found, else
    /// the command unchanged. Searched, in order: the child's own PATH (the session's environment,
    /// which carries the user's <c>$env:PATH</c> edits), then the daemon's PATH and the user's
    /// shell / User+Machine PATH via <see cref="AgentExecutableResolver"/>. An agent's shim counts only with its agent
    /// (<see cref="BehindShim"/>, which may add that one's folder to the child's PATH).
    /// </summary>
    /// <remarks>
    /// A name found nowhere is passed through, so whatever the OS loader can find that this search
    /// cannot (on Windows: the application and system directories, app execution aliases) still
    /// starts. A start that then fails is translated by <see cref="TranslateStartFailure"/>. The one
    /// refusal is E2E's: a real agent CLI (<see cref="AgentStandInMissingException"/>).
    /// </remarks>
    public static string Resolve(string command, Dictionary<string, string>? childEnvironment,
        Action<string>? log = null, string? cwd = null) =>
        Resolve(OperatingSystem.IsWindows() ? InFolder(command, cwd) : command, childEnvironment, log, AgentStandIns.Current);

    /// <summary>
    /// <paramref name="command"/> with a relative path (<c>.\build.cmd</c>) taken from <paramref name="cwd"/>, the folder
    /// the program starts in. Windows looks such a path up from the CALLER's folder, which is the daemon's; elsewhere the
    /// child has changed folder before it is found.
    /// </summary>
    internal static string InFolder(string command, string? cwd) =>
        string.IsNullOrWhiteSpace(command) || IsBareName(command) || Path.IsPathRooted(command) || cwd is null || !Path.IsPathFullyQualified(cwd)
            ? command
            : Path.GetFullPath(command, cwd);

    internal static string Resolve(string command, Dictionary<string, string>? childEnvironment,
        Action<string>? log, AgentStandIns standIns)
    {
        var executable = Find(command, childEnvironment, log);
        return standIns.Refuse(executable) is { } refusal
            ? throw new AgentStandInMissingException(command, refusal)
            : executable;
    }

    private static string Find(string command, Dictionary<string, string>? childEnvironment, Action<string>? log)
    {
        if (!IsBareName(command)) return command;

        if (childEnvironment is not null
            && SearchPathOf(childEnvironment) is { } childPath
            && AgentExecutableResolver.FindOnPath(command, AgentExecutableResolver.SplitPath(childPath)) is { } onChildPath)
        {
            return AgentPluginEnvironment.IsShim(onChildPath) ? BehindShim(command, onChildPath, childPath, childEnvironment, log) : onChildPath;
        }

        return AgentExecutableResolver.Resolve(command, log);
    }

    /// <summary>
    /// The shim, when the agent it stands for is there to be started. One found only on the user's shell PATH has its folder put
    /// last on the child's, where the shim looks; one found nowhere is the command unchanged, as any other program.
    /// </summary>
    private static string BehindShim(string command, string shim, string childPath, Dictionary<string, string> childEnvironment, Action<string>? log)
    {
        if (AgentExecutableResolver.FindOnPath(command, AgentExecutableResolver.SplitPath(AgentPluginEnvironment.WithoutShims(childPath))) is not null) return shim;
        var real = AgentExecutableResolver.Resolve(command, log);
        if (!Path.IsPathRooted(real) || AgentPluginEnvironment.IsShim(real)) return command;
        var key = childEnvironment.Keys.First(k => string.Equals(k, "PATH", OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal));
        childEnvironment[key] = childPath + Path.PathSeparator + Path.GetDirectoryName(real);
        return shim;
    }

    /// <summary>
    /// The child's search path. On Windows the name is case-insensitive and the inherited entry
    /// is spelled <c>Path</c> (the child environment is built over the process's own, keeping its
    /// casing), so an exact <c>"PATH"</c> lookup missed it there and every session's
    /// <c>$env:PATH</c> edit was ignored by spawns.
    /// </summary>
    internal static string? SearchPathOf(IReadOnlyDictionary<string, string> environment)
    {
        if (environment.TryGetValue("PATH", out var path)) return path;
        if (!OperatingSystem.IsWindows()) return null;
        foreach (var (name, value) in environment)
            if (string.Equals(name, "PATH", StringComparison.OrdinalIgnoreCase)) return value;
        return null;
    }

    /// <summary>
    /// Folds a leading <c>env NAME=value… program args</c> into <paramref name="environment"/> and
    /// returns the program and its arguments — the same thing <c>env</c> does, done by the daemon.
    ///
    /// <para>
    /// A PTY execs one program with no shell, so the host writes a bash line's leading
    /// <c>NAME=value</c> words as an <c>env</c> prefix (<c>BashWordExpansion</c>), and a user can
    /// type one themselves. That leans on an <c>env</c> executable, which a Windows host does not
    /// have: <c>env CLAUDE_CODE_…=1 claude</c> failed there to start <c>env</c> at all. Folding it
    /// here makes the line mean the same on every host, and the child is the program the user
    /// named rather than an <c>env</c> process wrapped around it.
    /// </para>
    /// <para>
    /// Only the plain form is folded. An <c>env</c> option (<c>-i</c>, <c>-u NAME</c>, <c>--</c>,
    /// <c>-S</c>) or an <c>env</c> with no program (which prints the environment) is left as
    /// written, for a real <c>env</c> to run — refusing what it does not implement rather than
    /// approximating it.
    /// </para>
    /// </summary>
    public static (string Command, string[]? Args) ApplyEnvPrefix(
        string command, string[]? args, IDictionary<string, string> environment)
    {
        if (!string.Equals(command, "env", StringComparison.Ordinal) || args is null) return (command, args);

        var i = 0;
        while (i < args.Length && SplitAssignment(args[i]) is not null) i++;
        if (i >= args.Length || args[i].StartsWith('-')) return (command, args);

        for (var j = 0; j < i; j++)
        {
            var (name, value) = SplitAssignment(args[j])!.Value;
            SetVariable(environment, name, value);
        }
        return (args[i], args[(i + 1)..]);
    }

    /// <summary><c>NAME=value</c> with NAME a shell identifier; null for anything else.</summary>
    internal static (string Name, string Value)? SplitAssignment(string word)
    {
        var eq = word.IndexOf('=');
        if (eq <= 0) return null;
        if (!(char.IsAsciiLetter(word[0]) || word[0] == '_')) return null;
        for (var k = 1; k < eq; k++)
            if (!(char.IsAsciiLetterOrDigit(word[k]) || word[k] == '_')) return null;
        return (word[..eq], word[(eq + 1)..]);
    }

    /// <summary>
    /// Sets a variable the way the host's environment names it: on Windows names are
    /// case-insensitive and the inherited entry may be spelled differently (<c>Path</c>), and a
    /// second key differing only in case would put two definitions in the child's block.
    /// </summary>
    private static void SetVariable(IDictionary<string, string> environment, string name, string value)
    {
        if (OperatingSystem.IsWindows())
        {
            foreach (var existing in environment.Keys.ToList())
                if (string.Equals(existing, name, StringComparison.OrdinalIgnoreCase)) environment.Remove(existing);
        }
        environment[name] = value;
    }

    /// <summary>
    /// A start that failed because a still-bare command was not found becomes an
    /// <see cref="ExecutableNotFoundException"/>, and one that Windows blocked a <see cref="ProgramBlockedException"/>;
    /// anything else is returned unchanged.
    /// The OS error is looked for down the inner chain: the Windows PTY provider wraps it in an
    /// <see cref="InvalidOperationException"/> ("Could not start terminal process …"), and testing
    /// only the outer exception let every not-found PTY start on Windows reach the client as
    /// "Internal error".
    /// </summary>
    public static Exception TranslateStartFailure(Exception ex, string executable) =>
        ProgramBlockedException.From(executable, ex) is { } blocked ? blocked
        : IsBareName(executable) && IsNotFound(ex) ? new ExecutableNotFoundException(executable, ex)
        : ex;

    private static bool IsNotFound(Exception ex)
    {
        for (Exception? e = ex; e is not null; e = e.InnerException)
            if (e is Win32Exception { NativeErrorCode: 2 or 3 }) // ERROR_FILE_NOT_FOUND / PATH_NOT_FOUND (ENOENT is 2 too)
                return true;
        return false;
    }

    /// <summary>
    /// Refuses a PTY spawn of a bare name nothing could find — on Unix, where nothing else would.
    /// <para>
    /// A PTY's child is forked before it execs, so there a program that does not exist does not
    /// fail the start: the fork succeeds, the exec fails, and the child exits 2 having written
    /// nothing. The terminal just ends, blank. That is what a Restart of <c>cdsp</c> (a bash alias,
    /// replayed as a program name) looked like. <see cref="Resolve"/> has already searched the
    /// child's PATH, the daemon's own (all the child's exec can search) and the user's shell PATH,
    /// so a name still bare here is one the exec cannot find either. Windows is left alone: its
    /// loader finds things this search does not, and ConPTY reports a failed start itself.
    /// </para>
    /// </summary>
    public static void ThrowIfUnresolvedForPty(string executable)
    {
        if (!OperatingSystem.IsWindows() && IsBareName(executable))
            throw new ExecutableNotFoundException(executable);
    }

    /// <summary>
    /// Refuses a start in a folder that is gone (a deleted checkout, a temp folder a program cleaned up), which a
    /// shell can still be standing in. The host's own failure says only that a directory name is invalid, and reached
    /// the user as "Internal error". A location the caller left to the host (empty or relative) is not judged.
    /// </summary>
    public static void ThrowIfFolderIsGone(string command, string? cwd)
    {
        if (cwd is { Length: > 0 } && Path.IsPathRooted(cwd) && !Directory.Exists(cwd))
            throw new WorkingFolderMissingException(command, cwd);
    }

    private static bool IsBareName(string command) =>
        !string.IsNullOrWhiteSpace(command) && !command.Contains('/') && !command.Contains('\\');
}

/// <summary>
/// A spawn named a command the host cannot find. <see cref="Exception.Message"/> is fixed text
/// plus the command name the client itself sent (length-capped), so it is safe to return over
/// the wire (security rule 3) — and it says what to do, which "Internal error" never did.
/// </summary>
internal class ExecutableNotFoundException : Exception, IQuotesCommand
{
    public ExecutableNotFoundException(string command, Exception? inner = null)
        : base(BuildMessage(command), inner)
    {
        Command = command;
    }

    /// <summary>A program that cannot be started for another reason: the word for it and its own fixed text.</summary>
    protected ExecutableNotFoundException(string command, string reason, string message) : base(message)
    {
        Command = command;
        Reason = reason;
    }

    public string Command { get; }

    public string LogMessage => $"{CommandLog.Program(Command)} cannot be started here ({Reason})";
    public override string ToString() => CommandLog.Trace(this);

    /// <summary>The refusal's <c>data.reason</c>.</summary>
    public string Reason { get; } = "not-found";

    private static string BuildMessage(string command)
    {
        var name = command.Length > 64 ? command[..64] + "…" : command;
        return $"'{name}' was not found on the host's PATH. Install it there, or add its directory " +
            "to PATH in the shell profile the session server reads (e.g. ~/.bashrc), then try again. " +
            "A shell alias or function is not a program a terminal can start.";
    }
}

/// <summary>
/// E2E only: the spawn named an agent CLI the run has no stand-in for (<see cref="AgentStandIns"/>). The
/// message is the guard's fixed text, so it is safe to return over the wire.
/// </summary>
internal sealed class AgentStandInMissingException(string command, string message)
    : ExecutableNotFoundException(command, "no-stand-in", message);

/// <summary>
/// Windows blocked the program (AppLocker, App Control, antivirus). It is said to the user wherever a missing program is,
/// and it is never started another way or from another place: the rule is the answer.
/// </summary>
internal sealed partial class ProgramBlockedException : ExecutableNotFoundException
{
    public const string BlockedReason = "blocked";

    private ProgramBlockedException(string command, int code)
        : base(command, BlockedReason, Policy.WindowsBlock.Say(CommandLog.Program(command), code)) => Code = code;

    /// <summary>Windows' error number.</summary>
    public int Code { get; }

    /// <summary>
    /// The block in a failed start, or null when it failed for another reason. The PTY host answers with text only, and a
    /// running host is not replaced by an upgrade, so its number is read from the end of <see cref="CommandLog.StartFault"/>'s message.
    /// </summary>
    public static ProgramBlockedException? From(string command, Exception ex)
    {
        if (ex is ProgramBlockedException already) return already;
        if (Policy.WindowsBlock.CodeOf(ex) is { } code) return new(command, code);
        return ex is PtyHost.PtyHostRequestException && ErrorNumber().Match(ex.Message) is { Success: true } said
            && int.Parse(said.Groups[1].Value) is var number && Policy.WindowsBlock.IsBlock(number)
            ? new(command, number)
            : null;
    }

    [System.Text.RegularExpressions.GeneratedRegex(@"\(error (\d{1,8})\)$")]
    private static partial System.Text.RegularExpressions.Regex ErrorNumber();
}

/// <summary>
/// A spawn would start in a folder that no longer exists. The message names only the folder the terminal's own
/// session is in, which the client already shows, and says what to do.
/// </summary>
internal sealed class WorkingFolderMissingException(string command, string folder)
    : ExecutableNotFoundException(command, "no-folder",
        $"The folder {folder} no longer exists, so nothing can be started in it. Change to another folder (cd), then try again.");
