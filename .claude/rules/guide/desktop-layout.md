---
paths:
  - "src/BeagleTerm.Services/Layout/**"
  - "src/BeagleTerm/App/Handlers/LayoutHandler.cs"
  - "src/BeagleTerm/App/Handlers/HostLinks.cs"
  - "src/BeagleTerm.SessionServer/Desktop*.cs"
  - "src/BeagleTerm.Frontend/src/lib/stores/desktop*.ts"
  - "src/BeagleTerm.Frontend/src/lib/stores/host-links.svelte.ts"
  - "src/BeagleTerm.Frontend/src/lib/utils/dock-columns.ts"
  - "src/BeagleTerm.Frontend/src/lib/components/Dock*.svelte"
---

# Desktops, attachments and docks

`EnsureAtLeastOneAttachedDesktop` tests **attached** desktops, not rows. Detaching the last tab
leaves rows behind by design, so a row-count test would hand the user an empty window with their
desktops sitting invisibly in the database. The active desktop is likewise never allowed to land on
a detached one, which would be active-but-not-visible.

**"The window always has a tab" is the WINDOW's promise, never a host's.** A daemon's
`LayoutService` holds only its own host's desktops, so it is built `keepsAWindowTab: false` and
makes nothing when its last one is closed or shut down (a replacement the window NAMES is still
made). It used to, and so did restore for this computer's daemon: closing "demo" or shutting down
"Desktop X" brought back a fresh "Desktop N" on that host, however many tabs other hosts had. Now
restore asks for a tab (`GetLayoutAsync(null, makeATabIfNone: true)`) only after seeing that no
host has an attached desktop, and the frontend replaces its own last tab when it goes, by its own
shutdown (`forgetDesktop`) or another client's (`remote.dropTab`).

**A reload restores the tabs other hosts own, from the hosts the backend is connected to.** The page's
boot sends `desktop:restore {}`: it cannot name the hosts that own its tabs before it has them. So the
backend adds every host it holds a live, subscribed bridge to (`IDesktopBackend.ConnectedHosts`, the
`_live` set in `DaemonDesktopBackend`, which drops a bridge on `Closed` or `Disconnected`). Before
that, a reload dropped the tab of an SSH host's desktop whenever no restored tab connected to that host.
Only live hosts are asked: listing a host that is down connects it, or waits out the list budget.

**Every desktop write is announced, and a window applies only what others did.** The daemon publishes
each write as `desktop.changed` (`DesktopChangeFeed`: a per-daemon revision minted inside the
`desktop:layout` chain, the op, the origin, the full resulting rows) to clients that sent
`desktop.subscribe`. `DaemonDesktopBackend` subscribes each bridge as a window and relays
`desktop:changed`; `desktop-sync.ts` applies it, skips its own echoes (the `originRequestId`
`sendLayoutCommand` mints), and re-lists a host on a revision gap or a new daemon instance. This is
what makes `bctl desktop` (any host, `tools/bctl/desktop.go`) show up in the window. An
edit of another host's desktop is forwarded through ONE window (`desktop.forward`), never daemon to
daemon; with no window it fails naming the owner.

**A window hears every host it is connected to, because it is connected and not because a tab is there.**
Each bridge manager raises `BridgeConnected` once a connection is usable; `DaemonDesktopBackend` follows it and
is the one subscriber. For the page, `HostLinks` publishes each such connection as a **host link**
(`host:linked` / `host:unlinked`, `host:links` for a page that loads later), and a store that mirrors a host
(posts, surfaces, reviews, checks, status items, projects, backlog, shutdown alerts, activity; and, of this computer,
what the user gave for hosts that are away) lists and subscribes on
`hostLinks.onLinked` (`host-links.svelte.ts`), never on `sm:connected`, and drops a host's rows on `onGone`.
A link's id, `host:<connection key>`, goes where a session manager's id goes in a request. It is not a session manager:
nothing is created on the host for it, it is in no list of them, and it resolves only to the connection that is up.
Following starts and reconnects nothing, and a request on a link that is gone is refused, never sent to
this computer. Whether a host is away is whether it has a link (`isAway` in `posts.svelte.ts`), not whether a session manager is on it.
These stores used to list on `sm:connected`, so a window whose tabs were all on other hosts never showed
a question asked on this computer, nor one of a connected host with no tab. Only a message about one session
(`sm:*`, jobs, ports) belongs to the session manager. Model: `window-subscription`.

**A typed desktop or terminal reference is resolved in ONE place: the daemon's `desktop.resolve`**
(`DesktopReference` in `BeagleTerm.Services/Layout`: exact id, then a process's daemon id, then a
case-insensitive name, then an id prefix of 4+). It looks at the daemon's own desktops AND the
directory windows report for other hosts together, so a name on two hosts answers `ambiguous` with
every candidate and its owner, never "this host's first". `bctl desktop` and the MCP tools
pass the raw ref, act on the resolved id (here, or forwarded naming it) and print the daemon's
answer; the window's relayed requests go through the same resolver. The directory
(`desktop.directory`) is PER WINDOW, merged by id and dropped when its window leaves (the last
window's list stays, to name an owner), the daemon filters its own ids out of it, and
`DaemonDesktopBackend` forgets rows a full listing no longer has (`ForgetUnlisted`). Each of those
was half of a duplicate desktop in `bctl desktop list`: a desktop shut down while a backend
was not subscribed stayed in its rows, and so in the directory it republished, forever.

Dock placement is the daemon's too
(`desktop.setPlacement`, `placement_json`); `dock.docked` is migrated once and kept.

**What a dock draws is the window's, and never changes where a terminal is** (`DockView`, `drawnColumns` in
`dock-columns.ts`). Columns and who sits in them are the desktop's, on its daemon. Over them a window has one view for
every desktop — minis and icons, minis only, icons only; the last two draw every docked terminal in one column — and, per
desktop, the columns closed with their ×. A closed column takes no room; the status bar counts what it holds, says when
one needs the user, and shows it all again. Choosing a view shows everything too, so a view never leaves a terminal out.
The bar over the columns is the dock's own (view, strip, hide); a column's head speaks only for that column, and with
one column on screen the bar speaks for both. The Background column takes no room while it is empty. It appears and
leaves only once its work has been there, or gone, for `BACKGROUND_SETTLE_MS`: a terminal between full screen and the
CLI flow is background work for a moment, and a column that followed every such moment reflowed the desktop. Hidden, it
is counted with the rest.

**A desktop attachment is anything a desktop displays that is not one of its processes** — an
inline PTY, an agent chat, a widget panel, an open editor or viewer overlay (the editor row also
carries the unsaved draft in its payload, so a reload hands back unsaved edits instead of
discarding them). One table (`desktop_attachments`), one model
(`DesktopAttachment`), one service pair (`LayoutService.RecordAttachment`/`ForgetAttachment`), one
message pair (`desktop:recordAttachment`/`desktop:forgetAttachment`), one wire array
(`attachments`), discriminated by `kind`. Restore partitions it once, at the top of
`restoreDesktops`; the renderer never sees a kind.

**A session attachment lives on its owner process's desktop.** Moving a process
(`LayoutService.MoveProcess`, or `AddProcess` onto another desktop — the frontend's move, tmux
`break-pane` / `join-pane`, `bctl desktop move`) carries the session kinds it owns (`pty`,
`acp`, `claude`, and a legacy `copilot`) in the same transaction; a re-record naming the old desktop follows the
owner instead; and `Load` repairs (and logs) a session row whose owner is recorded on another
desktop. A cross-host move does the same in two writes, new owner first
(`DaemonDesktopBackend.LeaveHostAsync`). Bindings (widget, editor, viewer, task, browser, panes)
are the desktop's and stay. Before this, moving a PowerShell tab that ran claude inline left the
claude row behind, and shutting down the old desktop stopped it while it was on screen elsewhere —
the layout, not `DesktopShutdown`, is what decides which desktop's work a row is.

This replaced a per-kind split — `PtySessions` + `AgentSessions`, two snapshot types, two wire
arrays, four messages of which two were already aliases of one handler — that was justified on the
grounds that restore paths differ. They do, but that is one `switch (kind)`, not a reason to
duplicate the whole pipeline per kind. The third kind is what made the arithmetic obvious.

**Not every attachment is a session.** A widget panel has no session id, no command, and no daemon
that owns it. `DesktopAttachmentKinds.IsSession` is the split: session kinds must be verified
against the daemon before restore, a widget panel has nothing to verify — it is a binding, and
re-establishing it cannot fail in a way that means "gone". That is why `command` is nullable, why
`attachment_id` replaced `session_id`, and why kind-specific state goes in `payload_json` rather
than as a column that is null for every other kind (which is how `command` and `daemon_instance_id`
got there).
