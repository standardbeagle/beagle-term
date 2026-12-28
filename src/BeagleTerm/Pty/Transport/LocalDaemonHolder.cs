using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;

namespace BeagleTerm.Pty.Transport;

/// <summary>
/// The process that holds this instance's local session-server socket, as far as THIS process can see it.
///
/// <para>
/// <b>Why it exists.</b> An install over ssh once started the web host add-on in session 0 and elevated, and the
/// add-on started the local daemon itself, there and elevated too. The window then started in the user's session and
/// could neither use that daemon nor replace it: its own daemon refused to bind (the socket is live — a connect from
/// session 1 to the elevated listener succeeds) and discovery reported nobody, because
/// <c>LocalServerDiscovery.ReadLive</c> asked the recorded pid <c>HasExited</c>, which opens the process, and an
/// elevated process's DACL refuses a non-elevated one. "Access is denied" read as "dead". The window looped on
/// "Lost the spawn race" every ~13s and never told anyone. Discovery now treats access-denied as alive-but-unprovable,
/// and this record is what the window says about the holder instead of attaching to it.
/// </para>
/// </summary>
/// <param name="Pid">The holder's pid, or null when the socket is held and discovery names no process.</param>
/// <param name="SessionId">Its Windows session (readable without opening the process), or null.</param>
/// <param name="Elevated">True/false when its token could be read; null when it could not (elevated, or another user).</param>
/// <param name="SocketPath">The socket it holds — what a graceful stop (<c>server.shutdown</c>) is sent to.</param>
internal sealed record LocalDaemonHolder(int? Pid, int? SessionId, bool? Elevated, string SocketPath)
{
    /// <summary>A stable key for "the same holder": a log line and a banner are raised once per key.</summary>
    public string Key => $"{Pid?.ToString() ?? "?"}@{SessionId?.ToString() ?? "?"}:{SocketPath}";

    /// <summary>One line for the log: pid, session and elevation, each said even when unknown.</summary>
    public string Describe() =>
        $"pid {Pid?.ToString() ?? "unknown"}, session {SessionId?.ToString() ?? "unknown"}, elevated: " +
        (Elevated switch { true => "yes", false => "no", null => "unknown (its token cannot be read from here — elevated or another user)" });
}

/// <summary>What this process may do with a holder (<see cref="LocalDaemonHolderPolicy.Classify"/>).</summary>
internal enum LocalDaemonHolderVerdict
{
    /// <summary>Attach to it: same integrity, or one this process can read.</summary>
    Usable,
    /// <summary>Usable, but in another Windows session (attached, and said once in the log).</summary>
    OtherSession,
    /// <summary>It runs elevated and this process does not: every terminal in it would be elevated. Refuse, say so.</summary>
    Elevated,
    /// <summary>Its token cannot be read from here (elevated or another user), or no process could be named. Refuse, say so.</summary>
    Unverifiable,
}

/// <summary>This process, in the same terms as a holder.</summary>
internal readonly record struct LocalProcessIdentity(int? SessionId, bool Elevated)
{
    public static LocalProcessIdentity Current()
    {
        if (!OperatingSystem.IsWindows()) return new(null, false);
        int? session;
        try { using var me = Process.GetCurrentProcess(); session = me.SessionId; }
        catch (Exception ex) when (ex is InvalidOperationException or Win32Exception or PlatformNotSupportedException) { session = null; }
        return new(session, WindowsProcessToken.IsElevated(Environment.ProcessId) ?? false);
    }
}

internal static class LocalDaemonHolderPolicy
{
    /// <summary>
    /// The one rule for whether a window (or the web host) may use a local daemon it found. Pure, so the incident's
    /// shape — a non-elevated window in session 1 meeting an elevated daemon in session 0 — is a unit test.
    /// <list type="bullet">
    /// <item>No process named (socket live, discovery empty): <see cref="LocalDaemonHolderVerdict.Unverifiable"/>.</item>
    /// <item>Holder elevated, we are not: <see cref="LocalDaemonHolderVerdict.Elevated"/> — attaching would run every
    /// terminal of this window elevated, in whatever session that daemon lives in.</item>
    /// <item>Holder's token unreadable and we are not elevated: <see cref="LocalDaemonHolderVerdict.Unverifiable"/>
    /// (a same-user, same-integrity process is always readable, so this is elevated or another user).</item>
    /// <item>Another session, otherwise readable: <see cref="LocalDaemonHolderVerdict.OtherSession"/> — usable.</item>
    /// <item>Otherwise <see cref="LocalDaemonHolderVerdict.Usable"/>. Off Windows always usable: no sessions, no UAC.</item>
    /// </list>
    /// </summary>
    public static LocalDaemonHolderVerdict Classify(LocalDaemonHolder holder, LocalProcessIdentity self, bool windows)
    {
        if (!windows) return LocalDaemonHolderVerdict.Usable;
        if (holder.Pid is null) return LocalDaemonHolderVerdict.Unverifiable;
        if (!self.Elevated)
        {
            if (holder.Elevated == true) return LocalDaemonHolderVerdict.Elevated;
            if (holder.Elevated is null) return LocalDaemonHolderVerdict.Unverifiable;
        }
        if (holder.SessionId is { } theirs && self.SessionId is { } ours && theirs != ours)
            return LocalDaemonHolderVerdict.OtherSession;
        return LocalDaemonHolderVerdict.Usable;
    }

    public static bool Refuses(LocalDaemonHolderVerdict verdict) =>
        verdict is LocalDaemonHolderVerdict.Elevated or LocalDaemonHolderVerdict.Unverifiable;

    /// <summary>Reads what can be read about <paramref name="pid"/> from here. Never throws.</summary>
    public static LocalDaemonHolder Describe(int? pid, string socketPath)
    {
        if (pid is not { } id || !OperatingSystem.IsWindows()) return new(pid, null, pid is null ? null : false, socketPath);
        int? session = null;
        try
        {
            using var p = Process.GetProcessById(id);
            session = p.SessionId; // ProcessIdToSessionId: needs no handle, so it works across integrity levels
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or Win32Exception) { }
        return new(id, session, WindowsProcessToken.IsElevated(id), socketPath);
    }
}

/// <summary>
/// Thrown when the local socket is held by a daemon this process must not (or cannot) use. Its message is composed
/// here, for the user (<c>ErrorSanitizer</c> allowlists the type): a pid and a session number, nothing else.
/// </summary>
internal sealed class LocalDaemonHeldElsewhereException(LocalDaemonHolder holder, LocalDaemonHolderVerdict verdict)
    : InvalidOperationException(Compose(holder, verdict))
{
    public LocalDaemonHolder Holder { get; } = holder;
    public LocalDaemonHolderVerdict Verdict { get; } = verdict;

    private static string Compose(LocalDaemonHolder h, LocalDaemonHolderVerdict v)
    {
        var who = h.Pid is { } pid
            ? $"Another BeagleTerm session server (pid {pid}{(h.SessionId is { } s ? $", session {s}" : "")})"
            : "Another BeagleTerm session server";
        var why = v switch
        {
            LocalDaemonHolderVerdict.Elevated => "runs elevated (as administrator), so this window will not use it",
            _ when h.Pid is null => "holds this computer's session socket and cannot be identified from here",
            _ => "runs elevated or as another user, so this window cannot use it",
        };
        return $"{who} {why}. Stop it and start fresh to continue.";
    }
}

/// <summary>
/// The web host found no local session server and does not start one where it runs (<c>LocalDaemonPlacement</c>):
/// it waits for BeagleTerm's. A fixed sentence, allowlisted for the client.
/// </summary>
internal sealed class LocalDaemonNotRunningException()
    : InvalidOperationException("BeagleTerm is not running on this computer yet. This connects as soon as it starts.");

/// <summary>The recorded local daemon is alive and did not answer: not dead, so nothing is started beside it.</summary>
internal sealed class LocalDaemonNotAnsweringException(int pid, Exception inner)
    : InvalidOperationException($"Local session daemon (pid {pid}) is alive but did not respond in time.", inner)
{
    public int Pid { get; } = pid;
}

/// <summary>
/// Where a backend may START the local daemon. A daemon belongs in the user's own desktop session at the user's own
/// integrity: one started in session 0 (an ssh login, a service, a scheduled task with no interactive logon) or
/// elevated is a daemon the window cannot use and the user cannot stop — the incident above. The window always may
/// (it is that session, by definition); the web host may only when it is there too, and otherwise attaches only,
/// waiting for the window's daemon.
/// </summary>
internal static class LocalDaemonPlacement
{
    /// <summary>Null when this process may start the daemon; otherwise the reason it may not.</summary>
    public static string? WhyNotHere(bool windows, int? sessionId, bool elevated)
    {
        if (!windows) return null;
        if (sessionId is 0) return "it runs in session 0 (no desktop), where a session server would be out of the window's reach";
        if (elevated) return "it runs elevated, and a session server it started would be too";
        return null;
    }

    public static string? WhyNotHere()
    {
        var self = LocalProcessIdentity.Current();
        return WhyNotHere(OperatingSystem.IsWindows(), self.SessionId, self.Elevated);
    }
}

/// <summary>TokenElevation of another process, where it can be read.</summary>
internal static class WindowsProcessToken
{
    private const uint ProcessQueryLimitedInformation = 0x1000;
    private const uint TokenQuery = 0x0008;
    private const int TokenElevationClass = 20;

    /// <summary>True/false when <paramref name="pid"/>'s token could be read; null when it could not.</summary>
    public static bool? IsElevated(int pid)
    {
        if (!OperatingSystem.IsWindows()) return false;
        var process = IntPtr.Zero;
        var token = IntPtr.Zero;
        try
        {
            process = OpenProcess(ProcessQueryLimitedInformation, false, pid);
            if (process == IntPtr.Zero) return null;
            if (!OpenProcessToken(process, TokenQuery, out token)) return null;
            if (!GetTokenInformation(token, TokenElevationClass, out var elevation, sizeof(int), out _)) return null;
            return elevation != 0;
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
        {
            return null;
        }
        finally
        {
            if (token != IntPtr.Zero) CloseHandle(token);
            if (process != IntPtr.Zero) CloseHandle(process);
        }
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr OpenProcess(uint access, bool inherit, int pid);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool OpenProcessToken(IntPtr process, uint access, out IntPtr token);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool GetTokenInformation(IntPtr token, int infoClass, out int info, int length, out int returned);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr handle);
}

/// <summary>
/// This computer's session server could not be started or reached, said for the user. The message is chosen by
/// <see cref="From"/> from fixed sentences — only a process id and an exit code, both integers, are interpolated —
/// or is the server's own sentence for this user (<see cref="Because"/>), so <c>ErrorSanitizer</c> allowlists the type. What actually went wrong (paths, the spawn's output) is logged by
/// whoever caught it. Before this a local session failed with "The request failed on the backend
/// (InvalidOperationException)", which said neither which component nor what to do.
/// </summary>
internal sealed class LocalServerUnavailableException : InvalidOperationException
{
    private const string Prefix = "The local session server didn't start — ";

    private LocalServerUnavailableException(string message, Exception? inner) : base(message, inner) { }

    /// <summary>The server's files are not next to the app: a broken or partial install.</summary>
    public static LocalServerUnavailableException BinaryMissing() => new(
        Prefix + "BeagleTerm.SessionServer is missing from the app's folder. Reinstall BeagleTerm.", null);

    /// <summary>
    /// It has been started and has not said it serves yet. It is left running (<see cref="LocalServerStart"/>): the user is
    /// not told to end it, because it may already hold their terminals.
    /// </summary>
    public static LocalServerUnavailableException StillStarting(Exception? inner = null) => new(
        "BeagleTerm's background process is still starting. It is left running, and this window connects as soon as it answers.", inner);

    /// <summary>
    /// It starts, and then stops, again and again: no other is started until the user asks. Terminals are not said to
    /// be lost, because on Windows they are not (they run in a process of their own, live-upgrade.md §10).
    /// </summary>
    public static LocalServerUnavailableException KeepsStopping(int times, TimeSpan within) => new(
        $"BeagleTerm's background process stopped {times} times in {within.TotalMinutes:0} minutes, so it was not started again. " +
        "Security software that ends it, or a damaged install, are the usual causes; the diagnostic log has details.", null);

    /// <summary>
    /// The server said what stops it (<see cref="BeagleTerm.Store.StoreUnavailableException"/>): a sentence written for the user of
    /// this computer, with the file or folder it is about, which they need to act on it.
    /// </summary>
    public static LocalServerUnavailableException Because(string said) => new(said, null);

    /// <summary>Reads a start failure into one of the sentences; anything unrecognised gets the general one.</summary>
    public static LocalServerUnavailableException From(Exception? ex)
    {
        if (ex is LocalServerUnavailableException already) return already;
        var text = ex?.Message ?? "";

        var pid = System.Text.RegularExpressions.Regex.Match(text, @"\(pid (\d{1,10})\)");
        if (text.Contains("alive but did not respond", StringComparison.OrdinalIgnoreCase) && pid.Success)
            return new(Prefix + $"a session server is already running (pid {pid.Groups[1].Value}) but is not answering. " +
                       "Press Restart it at the top of the window.", ex);

        var exit = System.Text.RegularExpressions.Regex.Match(text, @"exited with code (-?\d{1,11})");
        if (exit.Success)
            return new(Prefix + $"it exited during startup (code {exit.Groups[1].Value}). " +
                       "The diagnostic log has its output; reinstalling BeagleTerm fixes a damaged install.", ex);

        if (text.Contains("did not report a socket path", StringComparison.OrdinalIgnoreCase))
            return new(Prefix + "it started but never opened its socket. Check that %TEMP% and your profile folder " +
                       "are writable, then restart BeagleTerm.", ex);

        if (text.Contains("health check failed", StringComparison.OrdinalIgnoreCase))
            return new(Prefix + "it started but failed its health check. Restart BeagleTerm; the diagnostic log has details.", ex);

        if (ex is OperationCanceledException or TimeoutException)
            return StillStarting(ex);

        if (Policy.WindowsBlock.CodeOf(ex) is { } blocked)
            return new(Prefix + Policy.WindowsBlock.Say("BeagleTerm.SessionServer", blocked), ex);

        if (ex is System.ComponentModel.Win32Exception)
            return new(Prefix + "Windows refused to start it (blocked by security software, or a damaged install). " +
                       "Reinstall BeagleTerm or allow BeagleTerm.SessionServer in your security software.", ex);

        return new(Prefix + "see the diagnostic log for the reason, then restart BeagleTerm.", ex);
    }
}
