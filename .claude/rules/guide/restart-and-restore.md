---
paths:
  - "src/BeagleTerm/App/Handlers/SessionReconciler.cs"
  - "src/BeagleTerm.SessionServer/TileStarts.cs"
  - "src/BeagleTerm.SessionServer/ClaudeResumeArgv.cs"
  - "src/BeagleTerm.SessionServer/LiveUpgrade/HandoverManifest.cs"
  - "src/BeagleTerm.SessionServer/Capabilities/ClaudeSessionDirectory.cs"
  - "src/BeagleTerm.Frontend/src/lib/stores/restore*.ts"
  - "src/BeagleTerm.Frontend/src/lib/stores/restart-cwd.ts"
  - "src/BeagleTerm.Frontend/src/lib/stores/resume-records.ts"
  - "src/BeagleTerm.Frontend/src/lib/stores/interruptions*.ts"
  - "src/BeagleTerm.Frontend/src/lib/stores/desktop-restore*.ts"
---

# Restart, restore and resume

**A restart is not an exit, and the difference has to be provable.** The daemon holds every live
thing in memory (`_sessions`, `_sessionManagers`, `_reattachIndex`); what survives is the SQLite
record of which desktop held which session (`desktops.db` in the daemon's data directory, owned by
that daemon's `LayoutService` through `DesktopRpcHandler` — desktops belong to the host that runs
them; the GUI relays to each host's daemon through `DaemonDesktopBackend` and no longer keeps them
in its own `sessions.db`). Restore therefore reads records with nothing behind them, and a recorded session
missing from the live list means one of two opposite things: it exited while the GUI was away
(forget it, or dead tiles accumulate), or the daemon that owned it is gone (keep it, and say so).
`SessionServer.InstanceId` — a fresh GUID per daemon process, returned by `health` and `sm.connect`
— is what separates them; it is stamped onto each `desktop_attachments` row as
`daemon_instance_id`. Unknown on either side proves neither: the verdict is `unverified`, and the
record is kept and reported (an `unverified` interruption, whose Dismiss is what retires it).
The rule has ONE owner, `SessionReconciler.ForRecords` in the GUI backend: restore sends the
records it is verifying with its list request (`verify`) and switches on the typed verdict each
reply carries (`verdicts`; `restore-verdict.ts`). The frontend used to keep its own copy
(`daemonRestartedSince`), which resolved "unknown" the opposite way — it forgot the record.

**A new instance id is not always a new daemon's work.** A live upgrade's successor has its own
`InstanceId` and runs every terminal its donor had; it names its lineage in `predecessorInstanceIds`
(`health`, `sm.connect`, the reconcile lists). Never compare two instance ids directly: ask
`SessionReconciler.ChangeSince` (`Same` / `Upgraded` / `Restarted` / `Unknown`, over `DaemonLineage`).
Reading every new id as a restart tombstoned every pane after an upgrade, silenced their blocks
(`sm:retired` refuses the reattach) and raised the restart toast while the programs ran on. The
unlisted half of `ForRecords` deliberately still says `daemon-restarted` under a successor: what it
does not list did not move (pipes, agents), and the ledger restarts it (docs/design/live-upgrade.md §7).

Before this, restore resolved every casualty by DELETING the linkage row, so each daemon restart
silently erased the desktop's contents and they eroded to nothing — the observable symptom being
panels that return with the right labels and no live pipes. Casualties now land in the frontend
`interruptions` store, which raises a warning toast and renders a tombstone execution where the
terminal was. **Never make a failed reattach delete state**; the timeout path already had this
right ("could not VERIFY is not the same as dead") and the restart path now matches it.

**Restart is the reporter's act, offered by the marker.** A `daemon-restarted` interruption carries
`restart(sessionId)` from the reporter that knows the command, its owner process and its host —
the pane marker only renders the button. For an inline PTY it spawns the recorded command line
(`/x pwsh -NoLogo` → `pwsh`, `['-NoLogo']`) as a fresh block under the same owner, then dismisses
the tombstone. It runs in the record's `cwd`; a record without one (older rows) is never run in a
guessed directory: a claude argv that names its conversation (`--resume`/`-r`/`--session-id`/`attach
<uuid>`) is placed by the host from that conversation's own file (`procinfo.claudeSessionCwd`,
`ClaudeSessionDirectory` — UUID-only, contained in `~/.claude/projects`), and anything else
(`--continue`, a bare `claude`) makes the button "Restart in…", an editable path prefilled with the
owner shell's cwd (`restart-cwd.ts`). An automated restart passes no choice, so it still refuses. A recovered agent chat offers its restart through the shared shell's notice
(`recoveredNotice.onRestart`), and the overlay stack performs it (close, `tick`, open) because only
it can. A legacy Copilot transcript's notice offers **Start an ACP chat** instead: it opens a new
`/acp copilot` chat beside the transcript under the same owner and leaves the transcript open.

**Every resume is a resume record, and there is one path that consumes them.** A record is the
daemon's answer to "how is this brought back" (`ProgramResumeStore`, `transcripts/resume/`, keyed by
the attachment's id): an OSC 7577 report from the program itself (claude's SessionStart hook,
`bctl resume set`, nvim), or one the daemon synthesised — a `/claude` chat's
`claude … --resume <id>` built from the CLI's init line (`ClaudeInitScanner`, `ClaudeResumeArgv`, the
rule shared with bctl by `tests/fixtures/claude-resume-vectors.json`), a terminal whose argv named
its conversation, or an ACP agent's `session/new` id (kind `acp`; old kind `copilot` records from the
retired Copilot SDK chat are ignored). A program's own report beats a synthesised one. The frontend
reads them from `resumeFor` (terminals, `/claude` chats), `process:transcript`/`process:interrupted`
(`/claude`) and `acp.attached`'s `resume`, and runs them through `stores/resume-records.ts`
(`resumeFromRecord` / `resumeRecords` / `chatRestart`) — never a per-agent rule. The button says
**Resume** when a record fits and **Start over** when none does. Lifecycle, per the spec: the owner
exiting on its own clears it after `ExitGrace` (2s), unless the daemon is stopping by then
(`TranscriptStore.DaemonStopping`, set by `SaveState`/dispose — a daemon taking its children down is
the terminal ending); a daemon restart or replacement keeps it (the replacement reads the same store);
the user's close/kill and `desktop.shutdown` discard it. A daemon running elevated keeps none without
`BEAGLE_RESUME_ALLOW_ELEVATED=1`. Every resume still falls through to a fresh session when the provider
refuses (`--resume` refused → fresh CLI; `session/load` unsupported → `session/new`) — the replayed
transcript is the fallback continuity, and refusing the chat would take even that.

**A tile's command is started once, and the daemon decides it** (`TileStarts`). A tile is on its desktop before its command
starts, so a window opened in between finds it unstarted and asks too; every open window also restarts what a server update
cut off. So a spawn names what it starts: `startOf` (the tile) with `replaces` (the process the tile had when the window
decided), or `continueOf` (the terminal cut off). The daemon starts it only while that is still the tile's process; a second
request waits for the first and is given its process (`existing`; the window attaches), or how it ended (`ended`), and never
a second run. A start that failed leaves the tile unstarted, so Retry works, but a request that waited is refused rather than
tried again by itself. Never decide "nobody started this" in a window. The start is written to
`posts.db` (`tile_starts`, additive) before its process exists, under the id the process will have, and refused (`not-saved`)
when it cannot be; it is taken back when nothing started. It goes along on a live upgrade (`HandoverManifest.Starts`),
so a restarted daemon never takes a command that ran, or may have, for one that did not: it answers `ended.lostWith`, and the window brings
the tile back as any restart casualty (Restart is the user's). A spawn that names no tile (an older window) and a terminal
handed over without the list are known by the session a tile has to itself (`TileStarts.Unnamed`). Model: `tests/Statewalk/models/tile-start-race.kdl`.
