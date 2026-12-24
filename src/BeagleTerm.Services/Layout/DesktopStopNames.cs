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
/// names only its process, so the leader's shell (and whatever else it runs) is kept.
/// </para>
///
/// <para>
/// Ending ONE process (the frontend's kill, dismiss, detach or restore release, through
/// <c>sm:disconnect</c>) is the same rule scoped to that process (<see cref="NamedForProcess"/>):
/// the page says which process it is ending and the GUI backend reads the names from the layout
/// record. The page used to keep its own copy (<c>namedForEnd</c>) and decide which shell and
/// which inline terminals it named.
/// </para>
/// </summary>
public static class DesktopStopNames
{
    /// <summary>Whether this process is the view of its own session manager's shell.</summary>
    public static bool OwnsItsShell(ProcessSnapshot p) => OwnsItsShell(p.Id, p.Type, p.SessionKey);

    /// <summary>
    /// The same rule over bare facts, for a process no record holds yet (a stub whose connect
    /// landed after it was removed): a PowerShell tab owns its shell, a PTY tile owns the session
    /// keyed on its own id.
    /// </summary>
    public static bool OwnsItsShell(string id, string type, string? sessionKey)
        => type == "powershell" || (type == "pty" && (sessionKey ?? id) == id);

    /// <summary>The session key the process's manager was connected under (restore reconnects with it).</summary>
    public static string ShellKey(ProcessSnapshot p) => p.SessionKey ?? p.Id;

    /// <summary>Attachments that are a daemon process (<c>process.*</c> id), stopped by that id.</summary>
    public static bool IsProcessAttachment(AttachmentSnapshot a)
        => a.Kind is DesktopAttachmentKinds.Pty or DesktopAttachmentKinds.Claude;

    /// <summary>Attachments that are an agent chat held in a journal (<c>acp.*</c>).</summary>
    public static bool IsJournalAttachment(AttachmentSnapshot a) => a.Kind is DesktopAttachmentKinds.Acp;

    /// <summary>Every id a stop of <paramref name="desktop"/>'s managers names.</summary>
    public static string[] Named(DesktopSnapshot desktop)
        => Processes(desktop)
            .Concat(desktop.Processes.Where(OwnsItsShell).Select(ShellKey).OfType<string>().Where(id => id.Length > 0))
            .Distinct(StringComparer.Ordinal).ToArray();

    /// <summary>The daemon processes of <paramref name="desktop"/>, without the shells: a shell's key can be any text.</summary>
    public static IEnumerable<string> Processes(DesktopSnapshot desktop)
        => desktop.Processes.Select(p => p.DaemonProcessId)
            .Concat((desktop.Attachments ?? []).Where(IsProcessAttachment).Select(a => a.Id))
            .OfType<string>().Where(id => id.Length > 0);

    /// <summary>
    /// Every id ending ONE process names: its daemon process, the inline terminals and
    /// <c>/claude</c> chats recorded as its own (process attachments whose owner it is — kept by
    /// <c>RemoveProcess</c>, so they are found after its row is gone), and its shell when it owns it.
    /// </summary>
    public static string[] NamedForProcess(string id, string type, string? sessionKey, string? daemonProcessId,
        IEnumerable<AttachmentSnapshot>? attachments)
    {
        var named = new List<string?> { daemonProcessId };
        named.AddRange((attachments ?? []).Where(a => IsProcessAttachment(a) && a.OwnerProcessId == id).Select(a => a.Id));
        if (OwnsItsShell(id, type, sessionKey)) named.Add(sessionKey ?? id);
        return named.OfType<string>().Where(n => n.Length > 0).Distinct(StringComparer.Ordinal).ToArray();
    }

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
            && e.Type == p.Type && (e.Command == p.Command || IsWindowView(p))
            && e.SourceKind == p.SourceKind && e.SourceUri == p.SourceUri));
    }

    /// <summary>
    /// Whether a terminal of <paramref name="current"/> was given another daemon process since <paramref name="stopped"/>: it
    /// was restarted while the stop ran, so what runs in it now is not what the stop ended. Asked at the forget only. Before a
    /// stop it is no reason to refuse: the caller saw that terminal, and the stop ends what it runs by then.
    /// </summary>
    public static bool Rebound(DesktopSnapshot current, DesktopSnapshot stopped)
        => current.Processes.Any(p => !string.IsNullOrEmpty(p.DaemonProcessId)
            && stopped.Processes.FirstOrDefault(s => s.Id == p.Id) is { } before && before.DaemonProcessId != p.DaemonProcessId);

    /// <summary>
    /// A tile that is a view in the window, never work: a browser tile (a page), a viewer tile (a
    /// file or folder shown beside the terminal) or a panel tile (a panel peeled out of its pane's tabs,
    /// whose command is the tab key it shows). Its row's command is what it shows — the address,
    /// the path — and follows every navigation, so one that moved on is not a process that changed
    /// identity, and nothing on any host runs for it.
    /// </summary>
    public static bool IsWindowView(ProcessSnapshot p) => p.Type is BrowserProcessType or ViewerProcessType or PanelProcessType;

    /// <summary>The process type of a browser tile (the frontend's <c>ProcessType</c> 'browser').</summary>
    public const string BrowserProcessType = "browser";

    /// <summary>The process type of a viewer tile (the frontend's <c>ProcessType</c> 'viewer').</summary>
    public const string ViewerProcessType = "viewer";

    /// <summary>The process type of a panel tile (the frontend's <c>PANEL_PROCESS_TYPE</c>, model pane-tabs).</summary>
    public const string PanelProcessType = "panel";
}
