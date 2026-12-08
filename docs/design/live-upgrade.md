# Live upgrade: replace the session server without interrupting a terminal

Status: accepted (the user approved the goal). Phase 1 — the Linux handover, `server.upgrade`,
`--upgrade-daemon`, and the GUI's redeploy of WSL/SSH hosts upgrading live — is built; Windows
follows. §9 lists what is built and what is not.

## 1. The problem

Every way a newer session server takes over today ends every terminal:

- a newer GUI connecting to an older daemon on a WSL/SSH host (`RemoteConnectionManagerBase.StartReplace`
  → `StagedDeploy`'s swap stops the daemon by its pid file);
- `server.shutdown` / `server.announceShutdown {action: "replace"}`;
- `tman stop-daemon` followed by a fresh start;
- the Windows installer replacing the local daemon.

What comes back afterwards is a reconstruction: the shutdown ledger (`Shutdown/ShutdownLedger.cs`)
restarts what it can, auto-continue types "continue" into an agent, and the transcripts give back
what the console said. A build is started over, a shell loses its jobs and variables, an editor
loses its buffer. Herdr's `hc update` replaces its daemon with the terminals untouched. BeagleTerm
must do at least that: the programs keep running through an upgrade, with the same process ids,
the same screen and scrollback, the same `BEAGLE_PROCESS_TOKEN`, and the same desktop records. The
ledger becomes the fallback for what cannot move (a reboot, a crash, a host whose kernel cannot do
the handover).

## 2. What keeps a terminal alive, per OS

**Linux and macOS.** Porta.Pty spawns each terminal with `forkpty`, so the child is the leader of
its own session and process group, with the PTY slave as its controlling terminal. The daemon's
death does not signal it: no `PR_SET_PDEATHSIG` is set (checked in `porta_pty.c`), the child is not
in the daemon's process group, and the daemon is not its session leader. What kills a terminal when
the daemon goes is the **master fd closing**: the last close of the master hangs the line up, and
the kernel sends `SIGHUP` to the session's foreground group and its controlling process. So a
terminal survives its daemon exactly when another process holds its master open.

**Windows.** A ConPTY session is a `conhost.exe --headless` process the daemon started with
`CreatePseudoConsole`, plus the two pipes the daemon reads and writes, plus a job object Porta.Pty
created with `JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE`. When the daemon exits, the job handle closes
and the job kills every terminal; were that flag not set, conhost would still see its signal pipe
break and close its clients. So on Windows the job handle, the pipe ends, the conhost signal pipe
and the conhost reference handle all have to be held by a successor before the old daemon exits.

## 3. The two candidate mechanisms

**(a) Handover.** The old daemon hands the live handles and its state to the new daemon, which
adopts them; only then does the old one exit, without killing anything.

**(b) A long-lived PTY host.** A small process owns the PTYs and is almost never upgraded (VS
Code's ptyHost). Daemons connect to it; an upgrade restarts only the daemon.

### Decision: (a) on every OS, no PTY host

(b) puts a second process and a second IPC hop under every byte of every terminal, forever, to
make a rare event cheap, and it does not remove the problem: the PTY host itself must one day be
upgraded, and its own upgrade is (a) again. It also splits ownership — the screen emulator, flow
control and the ring live in the daemon (§"Server-side terminal emulator" in AGENTS.md) while the
fd lives elsewhere — which every read path would then have to cross. (a) needs code only on the
upgrade path, keeps "the session server is the source of truth" literally true, and is testable as
one function: hand over, then assert nothing changed.

Within (a), Linux had two variants:

- **Fd passing (chosen).** The old daemon passes each PTY master, and a pidfd for each child, to a
  freshly started new daemon over a Unix socket with `SCM_RIGHTS`. The old daemon keeps its own
  copies until the new one confirms it is serving, so every failure before that point is a
  rollback, not a loss (§6).
- **Exec in place (rejected for now).** The old daemon `execve`s the new binary with the masters
  inherited. Children stay its children (exit codes keep working) and the listening socket
  survives. But after `execve` there is nothing to roll back to: a new build that fails to start
  (the FD/SC `deps.json` failure in AGENTS.md is exactly that) closes every master and kills every
  terminal. Making it safe needs a lifeboat process holding duplicate masters — which is fd passing
  again. Fd passing first; exec-in-place is a possible later refinement for exit codes (§8).

**macOS** uses the same design (it has `SCM_RIGHTS`; exit watching is `kqueue EVFILT_PROC
NOTE_EXIT` instead of a pidfd). Phase 1 refuses the handover there (§6, "preflight"), so a macOS
upgrade takes the ledger path until it is built.

**Windows (phase 3)** uses `DuplicateHandle` from the old daemon into the new one, which it starts
itself and so holds `PROCESS_DUP_HANDLE` on: the job object (first — it is the handle whose close
kills everything), the input-write and output-read pipe ends, the child's process handle, and the
three handles inside the `HPCON`. The `HPCON` is not officially transferable, but Porta.Pty loads
the bundled `conpty.dll` from microsoft/terminal (`ConPtyImportResolver`), whose `HPCON` is a
pointer to `struct PseudoConsole { HANDLE hSignal; HANDLE hPtyReference; HANDLE hConPtyProcess; }`
(`src/winconpty/winconpty.h`). The new daemon rebuilds that struct around the duplicated handles
and passes its address to `ResizePseudoConsole` / `ClosePseudoConsole`. The handover is refused
unless the bundled `conpty.dll` is the one loaded (the in-box kernel32 one keeps the layout private).
conhost watches the signal pipe, not its creator, so it survives the old daemon once the new one
holds a write end; this is the first thing phase 3 must prove on the tablet, and if it does not
hold, Windows alone falls back to (b) with the local daemon's ConPTYs owned by a small host. Exit
codes are not a problem on Windows: any process with a handle can read one.

**Revised for Windows: (b) after all** (§10). Handle duplication into the `HPCON` struct depends on
the private layout of one bundled `conpty.dll`, and every Windows terminal's survival would hang on
that layout. The PTY host trades it for a process boundary we own and a protocol we version, and
the objections above shrink on Windows specifically: the host is ~1 kLoC with one dependency, so
"its own upgrade" is rare; the screen, ring and flow control stay in the daemon (the host only keeps
a byte ring to resume from); and the extra hop is one local pipe write per chunk. Linux keeps (a);
the host also runs there (`BEAGLE_PTY_HOST=on`), which is how the gate exercises it.

## 4. What moves, and what does not

The handover moves **terminals**: `process.*` PTY processes (`ManagedProcess` with a screen) and
`session.*` PTY sessions (`ManagedSession`). For each:

| State | How it moves |
|---|---|
| The PTY master | `SCM_RIGHTS`, by index into the message's fd array |
| The child (pid, process group) | unchanged — the child never notices; a pidfd opened by the old daemon (its parent, so the pid cannot have been reused) is passed too |
| Screen and scrollback | `PtyScreen.TrySerialize()` — the same snapshot an attach paints — fed into the new daemon's fresh screen. The ring is not moved: it is a hand-off buffer behind the screen |
| Geometry, cell size | `cols`/`rows`, `cellWidth`/`cellHeight` |
| Identity | process id, session-manager id, command, args, name, start time, launch cwd |
| `BEAGLE_PROCESS_TOKEN`, `PROGRAM_QUESTION_TOKEN` | the token strings, re-registered under the same process id (`ProcessTokens.Restore`), so a `beaglectl` already running in the terminal still proves who it is |
| tmux pane | number, window, title, cwd (`PaneRegistry.Restore`, which also moves the allocator past them) |
| Tags, report-to link, end-with-parent | as recorded (`ProcessRpcHandler` maps) |
| Ledger and operation fields | `runOnce`, `relaunchSpec`, `relaunchAttempt`, `priorOperationIds`, `endsWithParent`; the operation record is begun again under the same id |
| Job-control parent | `underJobParent` |
| An exit the old daemon already collected | its code |
| Session managers that own a terminal | id, index key, connection kind/URI, cwd — the new daemon rebuilds each (a fresh runspace) under the **same id and index key**, so a reconnecting GUI's `sm.connect` reattaches it and `sm.stop` still finds its terminals |

The environment, the cwd and the open files of a child are the child's own and never move.

What does **not** move, and why — each of these takes the existing fallback path (§6):

- **PowerShell runspaces** (`sm.*` consoles and the commands running in them, and the command
  terminals those commands open). A runspace is managed objects inside the old process; there is no
  handle to pass. The manager is rebuilt fresh and its console timeline is seeded from the
  transcript exactly as after a restart; a command that was running is an `Exec` ledger record.
- **Pipes processes** (`process.spawn {usePty: false}` — `/claude`). Their stdin/stdout are pipes
  and could be passed the same way; phase 1 does not, because their line-protocol state (turn
  tracking, the claude init reader, the retained transcript ring) needs its own snapshot. They are
  recorded in the ledger and restart with `--resume`.
- **ACP and Copilot agents.** The Copilot SDK client is in-process; an ACP agent's JSON-RPC
  session state lives in the handler. Both are ledger records and resume as today.
- **Read-only (fed) terminals** have no child; their feeder reconnects and feeds again.
- **Client connections.** Each client reconnects (§7). Protocol state per connection (pending
  requests, subscriptions) is cheaper to rebuild than to serialize.
- **In-flight activity heuristics** (prompt classification caches, draft tracking, badges, program
  status records). They are re-derived from the screen and from new output within a tick.

## 5. The handover protocol

### 5.1 Who starts it

`server.upgrade {command?: [path, ...args]} | {program?: [path, ...]}` on the old daemon — refused to
terminals exactly as `server.announceShutdown` is (`ShutdownRpcHandler.WhyRefused`): it is the
window's or the operator's act. `command` is the whole successor command line; `program` is a new
binary run with the daemon's OWN arguments (its mode, `--port`, `--idle-shutdown`); with neither,
the daemon re-runs its own binary path (which, after a deploy swapped the directory, holds the new
build). Every replace path ends in this one call:

- `BeagleTerm.SessionServer --upgrade-daemon [--local] [--to <cmd...>]` — a client mode of the NEW
  build: it reaches this instance's daemon (the remote-mode socket and its key file, or with
  `--local` the persistent local daemon) and asks it to become this binary (`program`). It prints
  one line a script reads: `BEAGLE_UPGRADE=OK pid=<n> moved=<n>`, `BEAGLE_UPGRADE_FAILED=<stage>
  <reason>` (an older daemon answers "method not found" here), or `BEAGLE_UPGRADE_NONE=`.
  `tman upgrade-daemon` runs it for the dev tree's local daemon.
- The GUI's redeploy of a WSL/SSH host (`StagedDeploy.SwapScript(liveUpgrade:)`): after the payload
  is staged and verified, the swap no longer stops a daemon that is serving. It renames the install
  aside and the staging tree into place UNDER the running daemon (Linux keeps every open file of a
  renamed directory, and the donor loads nothing new before it exits), then runs the new build's
  `--upgrade-daemon` from the install directory. `BEAGLE_DEPLOY=UPGRADED` means the terminals moved
  and nothing is started; anything else stops the daemon by its pid file and the existing start
  (and the shutdown ledger's restart-and-continue) takes over — the behaviour before this design.
  A swap that rolls back leaves the old daemon serving instead of stopped. On WSL the orphan kill,
  which pattern-matches the instance's daemons, runs only after a swap that did not upgrade.
  `BEAGLE_LIVE_UPGRADE=off` on the GUI restores the stop-and-restart swap.
- `BeagleTerm.SessionServer --stop-local --live-first` — for a stop that is really a replace (the
  new build stopping the old daemon before it takes over). For each daemon found it tries
  `server.upgrade {program: <this build>}` first, and stops only the ones that refuse. Plain
  `--stop-local` (`tman stop-daemon`) still stops: it is also how a daemon is ended on purpose.
- The Windows installer (`install-windows.ps1`, and `push-windows-apply.ps1` through it) is NOT
  wired yet, for three reasons that phase 3 removes together: Windows has no handover (the daemon
  answers `stage: preflight`), the installer stops daemons with the OLD build before the swap, so a
  live upgrade at that point would hand over to the same old binary, and a successor started from
  the directory about to be renamed would run from `appDir.old`. Phase 3 swaps first and then runs
  the NEW build's `--stop-local --live-first`. Until then the installer's graceful stop is covered by
  the ledger (below).
- **Every graceful stop writes the ledger.** `server.shutdown` (what `--stop-local` sends) records
  the shutdown ledger before it answers, whether or not a shutdown was announced, and a daemon that
  ends any other way records it at dispose. So the fallback for every path above that does not
  upgrade is restart-and-continue, never a plain loss. A handover that succeeded records nothing:
  the terminals moved, and the successor owns the ledger.
- `server.announceShutdown {action: "replace", replaceWith: [...]}` (later): when the plan
  proceeds, a `replaceWith` command is tried as a live upgrade first.

### 5.1a What the replace asks first, and what it waits for

Before any of the above, the window's replace asks the daemon what a replace would end and waits
for what it would cut short (`ShutdownNegotiation`, `server.shutdownPreview` /
`server.announceShutdown`). Both carry `liveUpgrade: true` when the deploy will try a live upgrade
(`RemoteConnectionBase.LiveUpgradeEnabled`, i.e. not `BEAGLE_LIVE_UPGRADE=off`) — a FACT from the
requester. Whether it CAN, and which terminals move, is the daemon's answer and only the daemon's:
`SessionServer.ReadinessForLiveUpgrade` runs the handover preflight over the terminals it would hand
over (`LiveUpgradeReadiness`: available, the reason when not, the moving process ids). When both hold:

- the preview's `total` / `working` / `needsInput` / `terminals` are what is CUT OFF (pipes
  processes such as `/claude`, a command's terminal), with `moving` keeping running and `commands`
  (running PowerShell commands), `chats` (ACP, Copilot) and `shells` (runspaces rebuilt) beside them;
- the plan (`ShutdownPlanView.Live`) waits only for what is cut off, does not drain — a new
  terminal moves with the others, so nothing is held — and proceeds at once when nothing is cut;
- each terminal that moves is mailed `LiveNoteText` ("keeps running ... carry on"), never the
  park-and-save note;
- the window words it as "Upgrade now — terminals keep running" and lists only what restarts
  (`replaceChoiceWords`, `hostWords`, `labelsFor(..., live)`); it never re-decides which terminals move.

Without the daemon's yes — an older daemon that does not know the question, `BEAGLE_LIVE_UPGRADE=off`,
a Windows terminal outside the PTY host, a remote PowerShell session's terminal — every word and wait
is the full stop's, and the preview carries `liveUpgradeUnavailable` saying why. A live plan whose
daemon can no longer move (something it cannot hand over started since) waits for every terminal
again, because the deploy will fall back to a stop.

### 5.2 The exchange

The old daemon (the **donor**) listens on a fresh `SOCK_SEQPACKET` Unix socket in its private
runtime directory (mode 0600, named `upgrade-<random>.sock`), then starts the new daemon (the
**adopter**) with its own command line plus `--adopt <socket>` and its own environment (so
`BEAGLETERM_INSTANCE`, the paths settings and `HOME` are the same). Every message is one JSON
document; a document larger than one datagram is sent in parts. Fds ride a separate `fds` message
whose ancillary data carries up to 200 descriptors.

```
adopter → donor  hello     {format: [1], build}                     (within 60s of the spawn)
donor  → adopter offer     {format: 1, manifest-parts...}           the chosen format
                 freeze every terminal (stop reading; see 5.3), snapshot it
donor  → adopter manifest  {format: 1, donor, processes, sessions, managers}  + fds messages
adopter → donor  ready     {}            every fd received and wrapped; nothing read yet
                 ── point of no return for the endpoint (not for the terminals) ──
donor            closes its listener and program-question endpoint, removes socket/pid/key
                 files, records the casualties (§4's non-movers) in the ledger, flushes
                 transcripts and SaveState()
donor  → adopter released  {}
adopter          constructs its SessionServer, binds the socket, adopts the terminals,
                 starts reading, rebuilds session managers in the background
adopter → donor  serving   {pid, instanceId}
donor            forgets the terminals WITHOUT killing them, replies to server.upgrade,
                 exits through its normal shutdown
```

The donor's answer to `server.upgrade` is `{upgraded: true, pid, instanceId, moved, casualties}` or
`{upgraded: false, reason, stage}`.

### 5.3 Freezing a terminal

A terminal's read loop is cancelled and awaited (`ManagedProcess.FreezeAsync`). The handover
requires `IPtyConnection.SupportsCancellableRead` for every terminal — Porta.Pty's async I/O on
Linux, and the adopted connection's own (`AdoptedPtyConnection`), so a daemon that was itself
adopted can be upgraded again. A blocking read cannot be cancelled: it would go on to consume the
next chunk after the snapshot, and those bytes would vanish. A terminal whose read does not stop
within 2 s fails the preflight. While frozen, the child keeps running; its output waits in the
kernel's PTY buffer and the program blocks only if it fills that. Input still goes through the
donor's writer until the endpoint is released, so keys typed during the handover are not lost.

### 5.4 Versioning

The manifest carries `format` (an integer; this document defines 1). The adopter's `hello` lists
every format it can read; the donor picks the highest one it can write, and refuses — rollback
with `stage: "format"` — when there is none. Within a format, fields are added, never repurposed;
a reader ignores what it does not know. An old daemon therefore hands over to every newer daemon
that still reads its format, which is the direction upgrades go. A new field that an adopter MUST
understand to keep a terminal correct is a new format, and the donor keeps writing the old one
until no supported adopter needs it.

### 5.5 Security

The handover socket is created in the daemon's private socket directory (0700, owner-only) with
mode 0600, and the adopter is the donor's own child: the donor accepts exactly one connection and
checks its peer credentials (`SO_PEERCRED`: same uid, pid = the child it started). Tokens cross
only this socket. Nothing in the manifest is logged.

## 6. Failure: never lose a process silently

| Where it fails | What happens |
|---|---|
| Preflight (non-Linux, no pidfd, a terminal without cancellable reads, a `psremote` manager owning a terminal) | nothing has been touched; `{upgraded: false}`. The caller takes the ledger path |
| The adopter does not start, does not say `hello`, speaks no common format | the donor deletes the socket and carries on; nothing was frozen |
| A freeze times out | every frozen terminal is thawed (its read loop restarted); rollback |
| Sending the manifest or fds fails; the adopter dies or rejects before `ready` | thaw; the adopter's copies of the fds close with it — the donor still holds every master, so no terminal sees a hangup |
| The adopter dies after `released`, before `serving` | the donor re-binds its endpoint (`SessionServer.ReclaimEndpointAsync`), thaws every terminal and keeps serving. Bytes the adopter had read are lost (a program that redraws heals; this window is milliseconds) |
| The donor dies after `serving` | nothing: the adopter holds every master |
| The donor dies before `serving` (killed) | its masters close; the adopter, if it has `released`, holds its own copies and keeps them. Before `released` the adopter has not bound anything and exits; the terminals die with the donor — exactly today's kill, and the ledger, written at announce time when a plan exists, brings them back |

The adopter never kills a terminal it was handed: on any failure it only closes its copies. The
donor never forgets a terminal before `serving`. The non-movers of §4 are written to the ledger
before the endpoint is released, so they are never silently gone either.

A process that exits while frozen is still handed over: the adopter sees its pidfd readable at once,
drains the master, and reports the exit (with the code if the donor had collected it).

## 7. Clients reattach with no visible restart

The adopter binds the same socket path, so every client's reconnect lands on it: the GUI's
`LocalSessionBridge` / `WslConnection` / `WorkspaceConnection` reconnect loop, beagle-web through
the GUI, and `beaglectl` on its next call. The donor tells its clients `server.upgrading
{instanceId, successorPid}` before it releases the endpoint, so a GUI knows the drop is an upgrade
and reconnects at once instead of backing off.

What the client then sees is identical to a reload: `sm.connect` with its session key reattaches
the rebuilt manager (same id), `process.attach` / `session.attach` find the same ids and paint the
current screen, and restore's verification finds every recorded terminal live in `sm.list-processes`
— so `SessionReconciler` reports no casualties and no tombstone is drawn. `health`, `sm.connect`,
`sm.reconcile`, `sm.listProcesses` and `session.list` report `predecessorInstanceIds` — the daemon's
lineage, newest first (the donor, then the donor's own lineage, carried in the manifest's
`donorLineage`), bounded at 16 — and `health` still names the donor alone in `predecessorInstanceId`.
The GUI backend keeps them in `DaemonLineage` and every place that compared two instance ids asks
`SessionReconciler.ChangeSince` instead, which answers `Same` / `Upgraded` / `Restarted` / `Unknown`:

- the reconnect's `health` (`EventBridge`) sends `connection:daemonUpgraded` for a successor — a quiet
  "Session server upgraded" note — and `connection:daemonRestarted` (the warning) only for a daemon
  that is not one;
- `SessionTransportRegistry.Supersession` no longer RETIRES a manager recorded under a predecessor (it
  did, for every manager but the first to reconnect: `sm:retired` tombstoned their panes and refused
  their reattach, so their blocks went silent while the programs ran on). It asks the successor
  (`sm.reconcile`) instead: a manager it holds is kept and re-stamped with the successor's id, one it
  does not hold (a runspace-only tab, which did not move) is retired;
- `ForRecords` is unchanged on purpose: the successor lists every terminal it was handed (alive), and a
  record it does NOT list was not handed (a pipes process, an agent) — cut off as by a restart, so it
  stays `daemon-restarted` for the ledger to restart. Reading the lineage as "the same daemon" there
  would answer `exited` and forget the record.

The adopter holds every `sm.*` request until the managers it was handed are rebuilt
(`WaitForHandoverRebuildAsync`; the rebuild starts when the donor exits, which is also when the GUI's
link drops and reconnects): an `sm.connect` under a handed manager's key could otherwise build a
second manager beside it, and an `sm.reconcile` for the handed id answer `known: false`.
`InstanceId` itself is new: it names the daemon process whose in-memory state is
current, and the runspaces really were rebuilt; the transcript seeding rule ("seed when the file is
another daemon's") is exactly right for them.

A `beaglectl` already running inside a terminal (an agent's MCP server) keeps its token, which the
adopter resolves to the same process.

## 8. Limits, stated

- **Exit codes after adoption (Linux).** The adopter is not the parent of an adopted child, so it
  cannot `waitpid` it: when the child exits, its pidfd says so but not how. The exit is reported
  with code -1 and `exitCodeKnown: false`. A later refinement keeps the donor alive as a tiny
  reaper for its children (it is still their parent) and relays their statuses, or moves to
  exec-in-place with a lifeboat (§3).
- **Pipes processes, agents and runspaces restart** (§4), through the ledger, as before.
- **A kernel older than 5.3** (no pidfd) refuses the handover.
- **An agent's lifecycle report is not carried** (`ManagedProcess.ReportLifecycle`, the hook-held
  activity state). An adopted terminal's activity is read from its screen until the agent's next
  hook reports again (every turn boundary does). Carrying it needs the input marks the report is
  compared against, which are per-process counters; manifest format 2 can add both.

## 9. Status

| | |
|---|---|
| Design (this document) | done |
| Linux handover: fd passing, adopted PTY connection, freeze/thaw, manifest v1, token/pane/tag/link/operation restore, session-manager rebuild | phase 1 |
| `server.upgrade`, `--adopt`, `--upgrade-daemon`, `tman upgrade-daemon` | phase 1 |
| GUI redeploy of WSL/SSH hosts upgrades live, stop-and-restart as fallback | phase 1 |
| Integration test (handover keeps pid, screen, output and token), failure injection at three steps, swap-script shell tests | phase 1 |
| `replaceWith` in `server.announceShutdown` | later |
| The GUI tells an upgrade from a restart (`predecessorInstanceIds`, `DaemonLineage`): no tombstones, no restart toast, streams reattached | done |
| `server.upgrading` handled by the GUI as a fast reconnect (today: the bridge's ordinary reconnect) | later |
| macOS (kqueue exit watch, `SOCK_STREAM` framing) | later |
| `--stop-local --live-first`; every graceful `server.shutdown` records the ledger | phase 1 |
| Windows: PTY host (§10), versioned host protocol, host-mode handover over a named pipe (manifest format 2), `server.upgrade` enabled off Linux | phase 3 (stacked PR) |
| Installer swaps first, then runs the NEW build's `--stop-local --live-first` (§10.5) | phase 3 |
| PowerShell runspaces surviving an upgrade (§10.6) | designed, not built |
| Adopting a crashed daemon's host sessions (today a fresh daemon ends them) | later |
| Windows `DuplicateHandle` handover | dropped (§3, revised) |

## 10. Windows: the PTY host

### 10.1 Shape

`BeagleTerm.PtyHost` is a separate, small executable (one dependency: Porta.Pty). It owns every
pseudoconsole and every child process of the daemon that uses it; the daemon talks to it over one
named pipe (`PipeOptions.CurrentUserOnly`), named per user, per instance and per protocol major:
`beagle-ptyhost-<user>-<instance>-v<N>`. The daemon's `HostPtyConnection` implements the same
`IPtyConnection` everything downstream already speaks, so `ManagedProcess`, `ManagedSession`, the
screen emulator, the ring and flow control are unchanged; `PortaPtySpawn.SpawnAsync` is the one
place that decides (`PtyHostRouting`).

- **On by default** for the real daemon on Windows; off elsewhere (descriptor passing does the job)
  unless `BEAGLE_PTY_HOST=on`; `BEAGLE_PTY_HOST=off` turns it off. An isolated test daemon never
  routes on its own.
- **Never runs from the install directory.** The daemon copies `ptyhost/` to
  `<data dir>/ptyhost/<content hash>/` and starts it from there, so an installer renaming the app
  directory never touches a running host, and a host binary that did not change between builds is
  reused (same hash, same running host).
- **Single instance** per pipe, by a lock file beside the copies. It exits after an idle timeout
  with no sessions and no clients, and logs to a file only.
- **Fallback is always "spawn directly".** A host that cannot be started or reached, or refuses a
  spawn, gives a direct Porta spawn, exactly what the daemon did before. A terminal spawned directly
  cannot survive an upgrade and goes to the ledger when the daemon stops, as before.

### 10.2 Protocol, and how it is versioned

Frames are `u32 length | u8 kind | payload`: kind 1 is a JSON control message, kind 2 output
(`u32 session | u64 absolute offset | bytes`), kind 3 input. Control ops: `hello`/`welcome`,
`spawn`, `attach {session, from}`, `detach`, `resize`, `kill {tree, graceMs}`, `close`, `list`;
unsolicited `exited`, `taken`, `gap`. Each session keeps a 1 MB output ring with absolute offsets,
so a client attaches FROM an offset and the host replays from there (or says how much it no longer
has). A client disconnect only detaches; only `close` or `kill` ends a session. One client holds a
session at a time: a new `attach` sends `taken` to the previous holder.

- **An older host keeps serving a newer daemon.** The daemon accepts any host protocol in
  `[MinVersion, Version]` and reads the host's optional features from `welcome` (`list`,
  `kill-tree`, `detach`), degrading when one is missing. Unknown JSON fields are ignored both ways.
  Adding an op or a field is a feature, not a version.
- **A host that must change incompatibly is a new major**, which is a new pipe name: the new daemon
  starts a fresh host beside the old one; the old host keeps the terminals it has until they end.
  Those cannot move to the new daemon, so that upgrade — the rare one — takes the ledger path.
  A host advertising a protocol the daemon cannot speak is refused once and not retried; terminals
  are then spawned directly.
- Test-only host arguments (`--advertise-protocol`, `--advertise-features`) make the real binary
  act as an older or newer build, which is how the compatibility promise is tested.

### 10.3 The handover over the host

When every terminal to move lives in a host (always true on Windows with routing on), no handle
crosses. The donor listens on a one-time named pipe and starts the successor with
`--adopt pipe:<name>`; on Windows it checks that the client is the successor
(`GetNamedPipeClientProcessId`). The exchange is §5.2's, with **manifest format 2**: each terminal
names its host pipe, its host session and `Offset`, the absolute offset of the first output byte
its donor's screen does not include (`HostPtyConnection.Consumed`, final once frozen). The adopter
attaches each session from exactly there, so its seeded screen plus the replay is the stream with
no byte lost or doubled. Format 1 (descriptors) is unchanged and still what Linux writes by default;
a mixed set (some terminals in a host, some not) is refused at preflight.

Failure is §6's table, with one difference that makes rollback simpler: the donor never closes
anything, so a failed adopter just goes (its attaches are released, the host detaches it when its
pipe closes), and the donor's next read finds its session `taken` and attaches again from what it
had consumed.

### 10.4 What a daemon stop does now

A stop without a handover disposes its connections, which `close`s their host sessions: the
terminals end as they did. A crashed daemon leaves its sessions unheld in the host; the next fresh
daemon (not an adopter) ends them at start (`SweepOrphansAsync`), because nothing could show or
stop them. Adopting them after a crash instead is possible (the host has the bytes) but needs the
crashed daemon's records, which only a ledger would have: later.

### 10.5 The installer

`install-windows.ps1` used to stop every daemon with the OLD build's `--stop-local` before the
swap. It now leaves the daemons running, swaps the directory (the GUI and the add-ons are still
stopped first), and then runs the NEW build's `--stop-local --all-instances --live-first
--only-pids <the daemons it left>`. Each old daemon is asked to hand its terminals to the new
build. A daemon that cannot (an older build, terminals outside the host) is stopped gracefully by
the same command, with its cut-off work in the ledger; whichever of them still runs afterwards is
killed. `-NoLiveUpgrade` restores the old order outright. The PTY host is outside the install
directory, so the installer neither sees nor stops it.

**The daemon runs from a server image, not from the install** (`ServerImage`). Windows refuses to
rename a directory while a process has a file in it mapped, and a daemon maps every assembly it has
loaded: run as `dotnet <appDir>\BeagleTerm.SessionServer.dll`, it pinned the install, the swap was
refused, and the installer fell back to stopping it — every time. The first real install test on a
Windows box found this; every unit and CI test runs the daemon from a build output nobody renames.
So on Windows the window starts an installed daemon from `<data>\server-images\<fingerprint>\`: a
copy of the daemon's part of the install (all of it except `session-server\`, the remote-host
payloads, and `wwwroot\`, about a fifth of the install), made once per build — staged, counted,
then renamed into place — and named by its files' paths, sizes and write times. A live upgrade's
successor runs from the NEW build's image the same way (`LiveUpgradeClient.OwnProgram`), so no
daemon ever runs from `<appDir>` or `<appDir>.old`.

- Each image names its install in `.image-source`. The installer and `push-windows-apply.ps1` find
  the install's daemons by it (`Get-ImageDaemons`), and terminals get the install's tools
  (`beaglectl`, the tmux shim, the agent plugin: `ServerImage.ToolDirectory`), which outlive the
  image.
- An image is removed only when a rename of the whole directory succeeds — refused while anything
  runs from it — so a sweep never deletes part of a running daemon. Sweeps run whenever an image is
  prepared.
- A daemon still under `<appDir>` (started by a build from before images) holds the directory, so
  the first install over such a build cannot upgrade live: the swap is refused, the daemon is
  stopped gracefully, and the ledger brings its work back. Every install after that can.
- `BEAGLE_SERVER_IMAGE=off` runs the daemon from the install as before. A dev tree or a test output
  (no `BeagleTerm.exe` beside the daemon) always runs in place.

### 10.6 PowerShell sessions: design and size, not built

A PowerShell tab's runspace lives in the daemon (`SessionManagerInstance` over `PowerShellHost`), so
an upgrade rebuilds it: the transcript and history come back (§4), variables, loaded modules, jobs
and a running pipeline do not. For a runspace to survive, it must live in a process the upgrade
does not replace. The options:

1. **In the PTY host.** Rejected: the runspace carries the PowerShell SDK, PsBash and our object
   shaping, which change every build. The host would stop being the rarely upgraded thing.
2. **PowerShell's own remoting** (`RunspaceFactory.CreateOutOfProcessRunspace`, or
   `NamedPipeConnectionInfo` to a pwsh process). Rejected: the stdio transport dies with its parent,
   and a named-pipe connection makes a NEW runspace in the target process on each connect (only
   WSMan supports disconnect/reconnect of the same runspace).
3. **A per-session runspace host (chosen design).** A small `BeagleTerm.RunspaceHost` process per
   PowerShell session owns the runspace and keeps `PowerShellHost`; the daemon's
   `SessionManagerInstance` becomes a client of it over a named pipe, using the same frame format
   and versioning rules as the PTY host. On upgrade the successor attaches to each runspace host
   like it attaches to PTY sessions (manifest entry: pipe + session generation + last delivered
   execution seq). A runspace host is upgraded only when its session is restarted, as a pwsh window
   is; the daemon must keep speaking every protocol version a live runspace host may speak.

What moving the runspace out of process touches, which is why it is not in this PR:

- `sm.exec` and its streams (output, object, error, progress, complete): object shaping must move
  into the runspace host and stream the same DTOs.
- Every `WithRunspace` read (completions, cwd, `Env:`, `Get-ChildItem` for the file tree,
  `ResolveCommandForPty`, `powershell_var`), and cancellation (`sm.completions` cancel, `sm.stop`).
- The host UI: `Read-Host`, credential prompts and confirmation become round trips to the daemon,
  which owns the clients.
- Command terminals (a PTY a running command opens) and PsBash transpilation.
- Start-up cost: today one process pays the ~6.5 s cold PowerShell start once and later hosts take
  ~1.7 s, or a few ms from the spare-host pool. Per-session processes pay a process start each, so
  the spare pool must become a pool of warm runspace-host processes. Memory goes from ~20-40 MB per
  runspace to ~80-150 MB per session process.

Estimate: 3-5 kLoC across the daemon, a new host project and tests, plus a protocol test matrix
like the PTY host's. Several weeks of work, best as its own PR on top of this one. Until then a
PowerShell tab survives an upgrade the way it survives a restart: its timeline and history come back,
its live state does not.
