using BeagleTerm.Store;

namespace BeagleTerm.Layout;

/// <summary>
/// What a desktop shutdown NAMES to the session manager stop rule — facts about what the desktop
/// shows, never a verdict about what to end. The one copy of the rule: the daemon's
/// <c>desktop.shutdown</c> (<c>DesktopWorkStop</c>) and the GUI's <c>DesktopShutdown</c> both ask
/// it, and they used to keep their own.
///
/// <para>
/// A session manager can hold terminals other desktops and windows show (a tmux pane lives in its
/// leader's session, a docked or moved terminal keeps the one it was born in), so a manager stop
/// names what it ends and the daemon keeps the rest (<c>SessionManagerStopRule</c>). Named: the
/// daemon processes shown here (a desktop PTY's <c>DaemonProcessId</c>, an inline PTY's or
/// <c>/claude</c> chat's attachment id) and the shells this desktop owns, by the key the daemon
/// knows them under — a PowerShell tab is the view of the shell it connected under (its persisted
/// key), and a PTY tile owns the session keyed on its own id. A pane riding another tile's session
/// names only its process, so the leader's shell (and whatever else it runs) is kept. The same
/// rule as the frontend's <c>namedForEnd</c>.
/// </para>
/// </summary>
public static class DesktopStopNames
{
    /// <summary>Whether this process is the view of its own session manager's shell.</summary>
    public static bool OwnsItsShell(ProcessSnapshot p)
        => p.Type == "powershell" || (p.Type == "pty" && ShellKey(p) == p.Id);

    /// <summary>The session key the process's manager was connected under (restore reconnects with it).</summary>
    public static string ShellKey(ProcessSnapshot p) => p.SessionKey ?? p.Id;

    /// <summary>Attachments that are a daemon process (<c>process.*</c> id), stopped by that id.</summary>
    public static bool IsProcessAttachment(AttachmentSnapshot a)
        => a.Kind is DesktopAttachmentKinds.Pty or DesktopAttachmentKinds.Claude;

    /// <summary>Attachments that are an agent chat held in a journal (<c>acp.*</c> / <c>copilot.*</c>).</summary>
    public static bool IsJournalAttachment(AttachmentSnapshot a)
        => a.Kind is DesktopAttachmentKinds.Acp or DesktopAttachmentKinds.Copilot;

    /// <summary>Every id a stop of <paramref name="desktop"/>'s managers names.</summary>
    public static string[] Named(DesktopSnapshot desktop)
        => desktop.Processes.Select(p => p.DaemonProcessId)
            .Concat((desktop.Attachments ?? []).Where(IsProcessAttachment).Select(a => a.Id))
            .Concat(desktop.Processes.Where(OwnsItsShell).Select(ShellKey))
            .OfType<string>().Where(id => id.Length > 0).Distinct(StringComparer.Ordinal).ToArray();

    /// <summary>
    /// Work in <paramref name="current"/> that <paramref name="expected"/> did not have: a process
    /// (or one whose identity changed), or a session-kind attachment. Not a payload change on a
    /// binding — an editor's draft ticking over is not new work. <c>LayoutService.ShutdownDesktop</c>
    /// and the daemon's pre-stop check both ask this.
    /// </summary>
    public static bool GainedWork(DesktopSnapshot current, DesktopSnapshot expected)
    {
        var expectedAttachments = expected.Attachments ?? [];
        var newSessionWork = (current.Attachments ?? []).Any(a =>
            DesktopAttachmentKinds.IsSession(a.Kind) && !expectedAttachments.Any(e => e.Id == a.Id));
        return newSessionWork || current.Processes.Any(p => !expected.Processes.Any(e => e.Id == p.Id
            && e.Type == p.Type && e.Command == p.Command
            && e.SourceKind == p.SourceKind && e.SourceUri == p.SourceUri));
    }
}
