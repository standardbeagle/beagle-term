using System.ComponentModel;
using BeagleTerm.Acp;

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
    /// shell / User+Machine PATH via <see cref="AgentExecutableResolver"/>.
    /// </summary>
    /// <remarks>
    /// Never refuses: a name found nowhere is passed through, so whatever the OS loader can find
    /// that this search cannot (on Windows: the application and system directories, app execution
    /// aliases) still starts. A start that then fails is translated by
    /// <see cref="TranslateStartFailure"/>.
    /// </remarks>
    public static string Resolve(string command, IReadOnlyDictionary<string, string>? childEnvironment,
        Action<string>? log = null)
    {
        if (!IsBareName(command)) return command;

        if (childEnvironment is not null
            && SearchPathOf(childEnvironment) is { } childPath
            && AgentExecutableResolver.FindOnPath(command, AgentExecutableResolver.SplitPath(childPath)) is { } onChildPath)
        {
            return onChildPath;
        }

        return AgentExecutableResolver.Resolve(command, log);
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
    /// A start that failed because a still-bare command was not found becomes an
    /// <see cref="ExecutableNotFoundException"/>; anything else is returned unchanged.
    /// </summary>
    public static Exception TranslateStartFailure(Exception ex, string executable) =>
        IsBareName(executable)
        && ex is Win32Exception { NativeErrorCode: 2 or 3 } // ERROR_FILE_NOT_FOUND / PATH_NOT_FOUND (ENOENT is 2 too)
            ? new ExecutableNotFoundException(executable, ex)
            : ex;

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

    private static bool IsBareName(string command) =>
        !string.IsNullOrWhiteSpace(command) && !command.Contains('/') && !command.Contains('\\');
}

/// <summary>
/// A spawn named a command the host cannot find. <see cref="Exception.Message"/> is fixed text
/// plus the command name the client itself sent (length-capped), so it is safe to return over
/// the wire (security rule 3) — and it says what to do, which "Internal error" never did.
/// </summary>
internal sealed class ExecutableNotFoundException : Exception
{
    public ExecutableNotFoundException(string command, Exception? inner = null)
        : base(BuildMessage(command), inner)
    {
        Command = command;
    }

    public string Command { get; }

    private static string BuildMessage(string command)
    {
        var name = command.Length > 64 ? command[..64] + "…" : command;
        return $"'{name}' was not found on the host's PATH. Install it there, or add its directory " +
            "to PATH in the shell profile the session server reads (e.g. ~/.bashrc), then try again. " +
            "A shell alias or function is not a program a terminal can start.";
    }
}
