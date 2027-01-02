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
opens shells again and resumes agents' conversations, auto-continue types "continue" into an agent, and the
transcripts give back what the console said. A build stays ended until the user runs it again, a shell
loses its jobs and variables, an editor loses its buffer. Herdr's `hc update` replaces its daemon with the terminals untouched. BeagleTerm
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
for terminals; there the host runs the pipes processes, which no descriptor of the daemon's could carry
on (§10.1), and terminals too with `BEAGLE_PTY_HOST=on`.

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
| `BEAGLE_PROCESS_TOKEN`, `PROGRAM_QUESTION_TOKEN` | the token strings, re-registered under the same process id (`ProcessTokens.Restore`), so a `bctl` already running in the terminal still proves who it is |
| tmux pane | number, window, title, cwd (`PaneRegistry.Restore`, which also moves the allocator past them) |
| Where the terminal is | what its shell last reported (`OSC 7` / `OSC 9;9`: `reportedCwd`, `reportedCwdHost`) — the only fact that follows a PowerShell's `Set-Location`; the adopter asks the foreground of an adopted master exactly as before (`PtyScreenOwners.For`), so the Claude a shell started elsewhere is still placed where it runs. Without them an adopted terminal fell back to its shell's own directory: the wrong project on the terminal list, the wrong start for a split beside it (`process.spawn {cwdOf}`), and the wrong directory for a restart to resume a conversation in |
| What the program said about itself | status line, progress, OSC 1337 user variables, badges, OSC 7501 status records (oldest first) and whether a real report muted the aliases (`HandedProgramState`; restored after the screen, since a reset in the snapshot clears records). The window title rides the screen snapshot (OSC 0) |
| Tags, report-to link, end-with-parent | as recorded (`ProcessRpcHandler` maps) |
| Ledger and operation fields | `runOnce`, `relaunchSpec`, `relaunchAttempt`, `priorOperationIds`, `endsWithParent`; the operation record is begun again under the same id |
| Job-control parent | `underJobParent` |
| An exit the old daemon already collected | its code |
| An agent terminal's fleet slot | the hold itself where tman has `tman hold transfer` and the adopter's `hello` says `slots: "transfer"`: the manifest's `agentSlot` names the booking (`tmanId`, `holdLabel`), the donor moves it to the successor's pid once it serves (`--from <donor> --to <successor>`), and the adopter claims it (`--to <self>`, a success if it is already there) once the donor has exited (or after 30 s) — the booking never leaves the queue, so no waiter takes the slot in between. Otherwise (an older tman or peer, a failed move) the donor releases it once the successor serves and the adopter books it again with `tman hold --running`; that rebook left a gap a waiter could take. Either way exactly one daemon books each terminal. A second upgrade before the claim hands the record on |
| Session managers that own a terminal | id, index key, connection kind/URI, cwd — the new daemon rebuilds each (a fresh runspace) under the **same id and index key**, so a reconnecting GUI's `sm.connect` reattaches it and `sm.stop` still finds its terminals |
| The agent's activity | `HandedActivity`: the lifecycle report its hooks sent (`ReportLifecycle`) with the number of writes since it — the input mark is a per-process counter, so it moves as a distance and is re-based on the adopter's counter; an RPC report; the background work it reported and the hold that put the verdict under; when output last came; and the questions waiting on the user (below). Also what the screen was last read as (a prompt or an idle footer holds through its repaints only against the reading before it), the steps of its task list, which background tasks its last report said run, and how long the user's unsent line is with their last key (never its text), so a typed message still waits for it; and a question an answer button answered that is still on the screen, so it is not offered again; and when a step of its was last refused, which the backlog may not have read yet |
| What an agent at rest uses | `HandedRest`: the last look at the CPU of its processes and at what it only waits for. Telling a quiet agent takes two looks, so without it each one that waits held its backlog slot again for a minute after the upgrade. The slot itself is in `backlog.db`, a backlog item's ([DESIGN](backlog/DESIGN.md) §5.2) as a chat thread's ([chat-threads](chat-threads.md) §3.8) |
| The agent's turns | `HandedTurn`, what the activity tick keeps (`ActivityPublisher.Describe` / `Restore`): the state and since when, when the current turn began (`turnStartedAt`), when it last needed input, and the ended turn nobody has read (the "To review" row). No output says any of it again. The new daemon used to make it up at its first tick, so every agent had "worked" since the upgrade, and an unread ended turn left every Inbox. It is restored before the terminal is indexed, with the tick held, and the events already raised are not raised again. A donor that does not say (an older build) leaves the time **unknown** (`turnStartedAt` and `stateSinceMs` null) until the turn ends, also on the daemon after that one; never the upgrade's time. The time totals by state are per daemon, and say so |
| A linked child's needs-input note | `HandedAttention`: whether this wait was told to its parent, so it is told once |
| Questions waiting on the user | each open `BeginUserWait` (a `surface.waitEvent` long-poll, a notice's answer thread) and the last lapsed one with its time. The long-poll itself was a connection to the donor and dies with it, so the adopter holds each handed question (`HandedUserWaitHold`, 3 min — `bctl`'s reconnect window) until it is settled, its caller polls again (the poll's own wait takes over), or the hold runs out. An unanswered question therefore reads `needs-input` across the upgrade (#134), never `working` |
| Surfaces | every surface a moving process has up, its review state, and the user's acts queued on it (`HandedSurfaceOwner`): a caller that polls again finds its question, and an answer given during the upgrade is waiting for it. The acts are also on disk (`unheard_answers`), and `answersOnDisk` in the manifest tells the adopter to trust the disk for which are still unheard |
| Status-bar items | every item a moving process pushed (`status.set`): text, tooltip, tone, click, rich parts, place in the bar and when the program last set it (`StatusItems`, `HandedStatusItem`), so an old item does not look fresh. They are in place before the terminals are adopted, so one that exits then takes its items along. An item of a process that does not move is dropped. The adopter makes the others itself: configured items when a window sends its commands, an add-on's mark from its supervisor. From a donor without the list: gone until the program sets it again |
| UI actions of a terminal | every action a moving process registered for itself (`UiActions`, `HandedUiAction`), by the same rules. Installed and bundled ones are the adopter's own to load, and win when an id is held by both |
| What each tile was started as | which process, the digest of its command line and how it ended (`Starts`, `HandedStart`): a window that asks the successor for a tile that was started before it is given that start, not a second one. From a donor without the list: the first terminal of the session a tile has to itself. To an adopter without it: the desktop row, which the window writes when its start is answered |

The environment, the cwd and the open files of a child are the child's own and never move.

What does **not** move, and why — each of these takes the existing fallback path (§6):

- **PowerShell runspaces** (`sm.*` consoles and the commands running in them, and the command
  terminals those commands open). A runspace is managed objects inside the old process; there is no
  handle to pass. The manager is rebuilt fresh and its console timeline is seeded from the
  transcript exactly as after a restart; a command that was running is an `Exec` ledger record.
- **A pipes process the daemon spawned itself** (`process.spawn {usePty: false}` — `/claude` —
  with no PTY host, or a host without the `stdio` feature). It is recorded in the ledger and
  restarts with `--resume`, as before. One the **PTY host** runs moves (below).
- **ACP agents.** An ACP agent's JSON-RPC session state lives in the handler. It is a ledger
  record and resumes as today. (The Copilot SDK chat is removed; the Copilot CLI is an ACP agent.) An ACP agent
  could ride the host's stdio sessions like a pipes process (§10.2); what it would take is in §8.
- **Read-only (fed) terminals** have no child; their feeder reconnects and feeds again.
- **Client connections.** Each client reconnects (§7). Protocol state per connection (pending
  requests, subscriptions) is cheaper to rebuild than to serialize.
- **In-flight activity heuristics** (the prompt match of a screen, CPU samples). They are
  re-derived from the screen and from new output within a tick. What no output re-derives — the
  agent's own reports and the questions it waits on — moves (above). Badges and program status records
  used to be listed here; nothing re-derives them — a program says each once — so an agent's dock
  task lines vanished on every deploy until it happened to repeat them. They move now (above).

### Pipes processes in the PTY host

A pipes process whose child the PTY host runs (§10.2, `spawn {stdio: true}`) moves like a host
terminal, in a list of its own (`HandoverManifest.Pipes`) so an older adopter never mistakes one
for a terminal with a screen. The donor sends it only to an adopter whose `hello` lists the
`pipes` feature; otherwise it stays a ledger record. Each entry names its host session and
`Offset` (`HostPtyConnection.Consumed`, final once frozen), and carries what the daemon had made
of the bytes before that offset (`HandedPipeState`):

| State | How it moves |
|---|---|
| The retained transcript ring | every chunk under its sequence number, with the counters behind it (dropped/announced bytes, a torn head). `process:attach` still replays it from the top, so a reattaching chat sees one conversation; the delivery watermark is per claim and starts again with the next claim, as after a reload |
| Its transcript file | not copied: the adopter binds the same file (kind `pipes`, keyed by process id) and appends, never `Begin` (which rewrites it) |
| Turn tracking (B11) | the turn count and its bookkeeping (`AgentTurnHandover`), whether a `turnStart` asked for tracking, whether the stream was at a line start, and the partial line the result reader holds — a result line split across the handover still ends its turn |
| The claude init reader | the line it was reading and the `session_id` it found, and the argv/cwd the resume record is built from: the adopter keeps the chat's `--resume` record as the spawn did |

The adopter attaches from `Offset`, so its first read is the next byte of the same stream: no line
lost or read twice. A `turnStart` written to the donor in the instant between the snapshot and the
release reaches the agent but is not in the carried count.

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
  (running PowerShell commands), `chats` (ACP) and `shells` (runspaces rebuilt) beside them;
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

### 5.1b An upgrade nobody would notice just happens

The product rule: an upgrade that impacts no agent and no task runs without asking, with a status on
the host's tag and no message; one that would cut something off is a question. "Impacts nothing" has
ONE owner, `LiveUpgradePolicy` (`BeagleTerm.Core`): a live preview (`liveUpgrade: true`) with no cut
terminal, no running PowerShell command, no agent chat, and nothing working or waiting for the user.
A runspace rebuilt for an idle PowerShell tab is not impact, and neither is a `/claude` chat the PTY
host runs: it is in the readiness's `Moving` with the terminals, so the preview counts it as moving. The daemon stamps the verdict on its
preview (`noImpact`, with `cuts` — what is cut off grouped by kind/agent, and `recommendLater`); the GUI
reads the stamp (`UpgradeImpact.FromPreview`) and applies the same rule to the counts only for a daemon
too old to stamp it.

The sequence is written once (`AutoLiveUpgrade.RunAsync`) and filled per transport:

- **Remote.** A connect that finds a serving daemon on another build no longer asks in the connect when
  the confirmer can ask the impact question (`IServerReplacementConfirmer.AutoUpgradesLive` — the GUI's
  `CredentialPromptService`); it attaches (`ServerReplacementAnswer.UpgradeLiveIfNoImpact`) and its
  manager (`RemoteConnectionManagerBase.StartAutoUpgrade`) asks the daemon for the live preview over the
  new bridge. No impact → a replace with `LiveUpgradeOnly`: the swap script's live-only mode
  (`StagedDeploy.SwapScript(liveOnly)`) puts the previous install back under a daemon that refuses the
  handover and leaves it serving (`BEAGLE_DEPLOY_FAILED=upgrade`, rollback `kept`) instead of falling
  back to stop-and-restart. A refusal then asks, naming what a restart would stop. An upgrade that takes the
  connection with it and leaves the old build on the host is not started again by the reconnect that follows:
  the tab says so and offers the replace. It runs by itself again once either build is another, or the app
  has started again. "Keep older server" on the host's own row (`connection:cancelReplace`) holds the same way, until the user asks for the upgrade
  ([kept-older-server](../states/kept-older-server.md)). Chosen while the host is reconnecting, it is told to
  the server on the next connection, which ends the plan that waits there; chosen just after the go-ahead, it
  stops the upgrade as long as nothing was replaced. The button on the shutdown alert is the same choice and
  goes the same way; for this computer's own daemon, and for a stop, it cancels the daemon's plan (`shutdown:cancel`).
- **Local.** `LocalSessionBridgeManager` compares the daemon's `server.capabilities` version with the
  server binary the app would start; a different build runs the same sequence, upgrading with
  `server.upgrade {program}` (no stop fallback exists there). A handover that fails and takes the connection
  with it is not tried again on that server, or on one that took over from it and still runs another build:
  each new connection would repeat it. The window ends the plan that is left, and the server stays until the
  app starts again or has a newer build.
- **The question** is `ServerReplacementQuestion.UpgradeImpact` on the existing replace dialog: one line
  per kind cut off ("2 /claude chats would restart with --resume (1 working)"), Upgrade now / Later,
  Later recommended when something cut off is busy. Upgrade now is the warned replace of §5.1a, live-only
  when the preview was live. Only a "Later" is remembered (10 min); an approval is never reused.
- **The UI.** `connection:liveUpgrade {connectionKey, phase, fromVersion, toVersion}` drives the host
  tag (`HostTag`, a chip on a local desktop): "upgrading", then "upgraded" for a few seconds, tooltip
  with the version change. No "Reconnected" toast is posted for a host the tag shows upgrading. The daemon
  posts nothing for an upgrade that cut nothing off: the DONOR reads its own live preview before it hands
  over (`SessionServer.UpgradeCutLines`) and, only when something was cut, posts the host notice
  `beagleterm.server.upgraded` (`HostNotices.UpgradedWithCuts`, an outcome naming each kind — no decision
  is left at the host: each pane that held one offers Restart). The successor posts nothing. A failure
  keeps its own error path (the older-server notice, the question).
- **Chats are sorted, not counted** (docs/design/agent-chat-improvements.md §6.2, D3). In a live preview the
  daemon classes every chat it would cut — ACP chats and `/claude` pipes processes that do not move — with
  one rule, `LiveUpgradePolicy.ClassifyChat`: *moves* (not cut), *defers* (working or waiting on the user),
  *resumes* (idle, with a resume identity: a `/claude` whose `session_id` is recorded, an ACP agent that
  advertised `loadSession`), *asks* (idle, would start a fresh conversation). It stamps `chatClasses`, and a
  `/claude` chat leaves `total` (a terminal that restarts) for `chats`. *Resumes* is no impact. When working
  chats are ALL that stands in the way the preview also stamps `defer`, and the upgrade waits instead of
  asking: `AutoLiveUpgrade` starts the daemon's until-idle live plan with `askAfterSeconds`
  (`LiveUpgradePolicy.DeferAskAfter`, 30 min), the tag reads "upgrade pending" with "Upgrade now"
  (`connection:replaceServer {when: now}`, which tells the waiting plan to proceed), and when it may go the
  preview is read again — something new that would be a question (a chat that would start over, a terminal
  that cannot move) makes it one. An until-idle plan waits out working ACP chats as well as terminals (a
  replace "when idle" used to cut them mid-turn), and says `overdue` once it has waited as long as its
  requester asked; the deferred upgrade then takes the plan back and asks. At the cut the ledger restates
  each chat as it is then (`ShutdownLedger.Restate`) — chats are never told to park, so a turn that ended
  during the wait is not "continued" — and an idle resumable chat's decision says `ready`: the window
  resumes it by itself with no continuation prompt (`shouldAutoResume`).
- **What cannot be saved delays an upgrade, and never ends it** ([upgrade-waits-for-save](../states/upgrade-waits-for-save.md)). The next
  daemon reads the chats' queues, the backlog and the leases from their files, so a daemon that cannot write one refuses (`stage: "save"`).
  So does one that cannot write down what the upgrade ends (`ShutdownLedger.HandOver`, [upgrade-needs-its-record](../states/upgrade-needs-its-record.md)):
  the next daemon brings that work back from this record. An upgrade that ends nothing needs none, and a stop goes on without it.
  A live preview says so as `notSaved`, in words for the user: what the daemon knows to be unsaved now, or, for a file it can only judge by
  trying, the last refusal, for a minute and then twice as long each time, up to half an hour. The window then asks nothing, because a
  restart would lose what is not saved. The tag reads "upgrade waiting" with the reason (`phase: waitingForSave`, said again every minute),
  the preview is read every minute, and once `notSaved` is gone the sequence starts over by itself, after hours or days. The plan this
  window announced is ended first, by its id and also when it already proceeds (`server.cancelShutdown {id, notComing: true}`), so the
  chats' queues go on. After a restart of the window, or a lost connection, the automatic upgrade's plan is found by its reason in
  `server.shutdownStatus`. A plan somebody else announced is left alone. A remote host is not offered as a restart meanwhile. An upgrade the user agreed to and the daemon refused for this goes on the same way.
  An older daemon says no `notSaved`, and its refusal is a question as before.
- **Escape hatch.** `BEAGLE_UPGRADE_ASK=always` restores the question for every upgrade (remote: the
  connect-time question as before; local: the impact question even when nothing is cut). A headless
  auto-approve (`BEAGLE_AUTO_REPLACE_SERVER`) keeps its historical replace-in-the-connect.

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
                 close the request gate and finish what is under way (§5.6)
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
donor            finishes what is being asked of a terminal (§5.6), forgets the terminals WITHOUT killing them, passes the waiting requests on,
                 replies to server.upgrade, waits (bounded) for those answers, exits through its normal shutdown
```

The donor's answer to `server.upgrade` is `{upgraded: true, pid, instanceId, moved, casualties}` or
`{upgraded: false, reason, stage}`. After a handover the donor stops whether or not the answer could be
written (a requester whose SSH session dropped is not there to read it), and its teardown is bounded
(`HandedOverDisposeBound`, 15 s) before the process ends regardless: the successor holds its own copy of
every master, so the donor's exit hangs nothing up, and a donor that stays is a second daemon still parent
of every shell and still holding its fleet holds.

### 5.3 Freezing a terminal

A terminal's read loop is cancelled and awaited (`ManagedProcess.FreezeAsync`). The handover
requires `IPtyConnection.SupportsCancellableRead` for every terminal — Porta.Pty's async I/O on
Linux, and the adopted connection's own (`AdoptedPtyConnection`), so a daemon that was itself
adopted can be upgraded again. A blocking read cannot be cancelled: it would go on to consume the
next chunk after the snapshot, and those bytes would vanish. A terminal whose read does not stop
within 2 s fails the preflight. While frozen, the child keeps running; its output waits in the
kernel's PTY buffer and the program blocks only if it fills that. Input still goes through the
donor's writer until the endpoint is released, so keys typed during the handover are not lost. A numbered key waits instead: the
manifest says which numbers the terminal has taken, and one written after that could be typed again by the adopter ([typed-once](../states/typed-once.md)).
Nothing is lost to the eye by it, as nothing the program prints is read until the adopter serves.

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

### 5.6 Requests during the hand-over

The donor keeps serving the connections it has until it exits, while the adopter works from the manifest and
from files it read once. Anything a client changed on the donor in between reached nobody, though the
client was told it was done. That is one fault, not one per store:

| Request in that window | What became of it before the gate |
|---|---|
| `msg.ack` | marked read in the donor: the message was offered again |
| `post.answer`, `post.dismiss` and other post, notice and surface writes | delivered by the donor, still open in the adopter, so a question could be answered twice |
| `msg.send`, `msg.recv` | refused as `upgrading`, for the sender to repeat |
| desktop writes; `process.rename`, `process.tag`, activity, waits | kept by the donor; the adopter had loaded or been sent the older state |
| `fleet.lease`, `fleet.renew`, `fleet.release` on the host that keeps the table | a lease the adopter never heard of (two holders), or a released one that came back |
| `secret.*` writes, leases and revocations; backup settings | unknown to the adopter's vault |
| check, status, project and backlog writes, review rules, `events.emit` | lost, or lost until the next reload, depending on what the adopter had read |
| what the user gives for a host that is away, or takes back; how such an item ended (`delivery.give`, `.settle`, ...) | refused as `upgrading` to the user; the Inbox notice about it written where nobody reads |
| `process.spawn` and other new work | a terminal that was not in the manifest and ended with the donor |
| none: the backlog's own loop, which starts items, pulls from their sources and renews leases | an item started by the donor after the adopter had read `backlog.db` was started again, and its new state overwritten |

`HandoverGate` stands in front of every request (`SessionServer.DispatchAsync`). It closes **before the freeze**:
requests under way are finished (at most 5 s, with every terminal still running; a change that takes longer calls the
upgrade off at stage `requests`), the ones that arrive wait, and only then is anything described. Then either the
adopter serves, and each waiting request is settled by its rule, or the hand-over failed and the donor serves it
itself. A request waits for about as long as the terminals do.

**The backlog acts without being asked**, so no gate holds it. The donor stops it right after the gate closes
(`FreezeBacklogAsync`): a start, a worktree cleanup or a lease being given back is finished first, within the same 5 s, and
everything it holds is put in `backlog.db`, also what an earlier write failed to. What does not end in time calls the upgrade off at
stage `requests`, tried again like any other; a file that does not take it calls it off at stage `save`, which is not tried again. An item that only waits for room leaves the line and it is not a failed try. The adopter's own loop waits until it has the terminals, then reads `backlog.db` again
(`BacklogService.ResumeAfterHandover`); a `backlog.*` request to it waits until then. The donor writes nothing there from `released` on
(`BacklogStore.HoldWrites`), and says `released` only once the file has every change: one it does not take calls the upgrade off at stage `save`
too, before the endpoint is given up where that shows in time, else by taking it back. An item that ends before that is recorded by the donor, one that ends later by the adopter; its worktree and its lease are dealt with by the daemon that serves. The order is a checked model,
[backlog-handover](../states/backlog-handover.md).

`HandoverPolicy` is the table of rules. A handler whose rules depend on more than the method states them itself
(`RpcHandlerBase.HandoverRuleOf`; the fleet requests wait only on the host that keeps the table). A registered method
with no rule fails `HandoverGateTests`:

| Rule | Requests | Once the adopter serves |
|---|---|---|
| `HereThenPassOn` | typing, resizing and answering a prompt; the lists and reads of terminals | served by the donor while it has the terminals, then sent to the adopter |
| `HereThenHangUp` | attach, detach, watch and the like; `sm.*` | served by the donor while it has the terminals, then no answer, as `HangUp` |
| `HereUntilDescribed` | a numbered key (`process.input {typed}`, the window's typing) | served by the donor until it freezes the terminals to describe them, then held and sent to the adopter; 3 s after the freeze refused as `upgrading`, and the window sends it again |
| `Here` | other reads, subscriptions, the courier's claims and the list of what waits (the outbox is a file read on every call; who watches it is known by connection), sessions and chats that are rebuilt anyway | never waits: the donor serves it throughout |
| `PassOn` | what changes handed-over state (the table above) | sent to the adopter; the client gets its answer |
| `PassOnUnwaited` | a `msg.send` that is typed or goes to another host, `leftover.reap`, `secret.backup.configure` | the same, but one under way does not delay the upgrade |
| `AskAgain` | `msg.recv`, `fleet.lease`, `fleet.reserve`, `secret.store`, `secret.setDelivery` and `secret.restore` on a host without a vault, `secret.store`, `secret.setDelivery`, `secret.restore`, `secret.backup.configure` and `secret.backup.hook.set` from a terminal, and anything with `force: "user"` | refused as `upgrading`, nothing done: the answer belongs to the client's own connection |
| `HangUp` | `surface.waitEvent`, `fleet.renew` | no answer: the connection ends and its clients ask the adopter |
| `StartThere` | new work (`RpcWork.NewWork`) | refused as a draining daemon does (with `upgrading: true`): the window starts it on the new server |

`bctl` repeats a request refused as `upgrading` on the new daemon by itself, for up to 30 s.
A passed-on request goes over the adopter's own socket, one connection each, as the caller it came from: the token in its
parameters, and the window declaration when the client is a window. Parameters are never logged. If the adopter
could not be reached the request was not done and is refused as `upgrading`; if it was sent and not answered in 10 s the
client gets no answer, because "not done" would be a guess.

**A terminal's requests never wait for the upgrade**, except a numbered key while the terminals are frozen (all of them together until 3 s after the freeze, and what the same client asks of that terminal after it), but the donor forgets the terminals a moment before it stops, and its
connections last until it does. A key typed then was refused as if the terminal had ended, and a list came back without it. Before it
forgets them the donor therefore finishes the requests under way for a terminal (`HandoverGate.LetGoAsync`, at most 1 s, with
the terminals already running in the adopter); what arrives from then on is settled as the table says. The order is a checked model,
[terminal-let-go](../states/terminal-let-go.md). Not covered: an input that waits longer than that second (an agent's Enter behind
the user's unfinished line), and `process.waitActivity`, are told that the terminal is not there.

**The adopter answers nothing before it has the terminals.** It binds the path first and registers them after that, which took half a
second for 60. A list asked for in between said that nothing ran, and a keeper that starts what is missing started a second copy. Every
request but `auth` and `health` waits (`SessionServer.WaitForAdoptionAsync`; checked model
[requests-before-adoption](../states/requests-before-adoption.md)), and one whose client leaves meanwhile is not done. Not covered: a
program's question, which has its own socket (`ProgramQuestionService`) and is told "Unknown token" in that half second.

**A terminal the user's window held stays the user's.** The adopter has it before the window has connected again, and a terminal
nobody holds is anyone's to type into or end. The manifest therefore says which ones a window held (`windowHeld`), and the adopter refuses
agents there as `user-held`, or asks the user, until a client attaches, for a minute at most. The session it runs in is kept the same way.
That goes for typing, ending it, a stop of its session, and an attach that carries a terminal's token; an attach without one is taken for the window's, which attaches before it declares itself, and that client counts as the window meanwhile
(`PtyOutputPump.KeepForWindow`; [hold-through-upgrade](../states/hold-through-upgrade.md)). A donor from before this says nothing.

**A change that takes longer than 5 s** calls the upgrade off, and the daemon tries again by itself when that request has
ended (`SessionServer.HandOverAsync`): three tries in all, waiting at most 30 s for such requests, with everything served
between two tries. It is the daemon's and not the requester's, so the window, a deploy, an installer and the command line
all have it, and it fits in the 120 s a deploy gives its swap. Then `stage: "requests"` goes to the requester, and the window's
automatic upgrade does what it does for every refusal (§5.1b): it asks the user, and "Later" keeps the older server marked on the
host's tag. An upgrade is never dropped without a word.

What can take that long, and why it is waited for or not:

| Request | How long | Rule |
|---|---|---|
| any with `force: "user"` (`process.kill`, `pane.kill`, `pane.join`, `operation.cancel`, `process.queue`, `msg.send`) | up to 10 minutes for the user's answer, before anything is done | `AskAgain` |
| `secret.restore`, `secret.store`, `secret.setDelivery` without a vault; `secret.store`, `secret.setDelivery`, `secret.restore`, `secret.backup.configure`, `secret.backup.hook.set` from a terminal | until the user answers | `AskAgain` |
| `secret.backup.configure` from the window | saves the folder, then runs a backup and the user's command after it | `PassOnUnwaited` |
| `msg.send` typed, or to another host; `leftover.reap` | until the terminal is idle, the other host answers, the processes end | `PassOnUnwaited` |
| `action.register`, `action.remove` by a terminal, of what is or becomes the user's own | up to 10 minutes for the user's answer, before anything is done | `AskAgain` |
| `process.kill`, `pane.kill`, `operation.cancel` | 2 s of grace, then a kill. Over 5 s only if the kernel does not let a program go (7 s, then given up), or several in one `pane.kill` do not stop when asked | `PassOn`: what follows the stop is handed over (the check marked cancelled, the chat's queue forgotten) |
| `desktop.shutdown` | as many stops as the desktop has, one after another; asked by a terminal or `bctl`, until the window has ended what is on other hosts | `PassOn`: its last step forgets the desktop, which the adopter would otherwise bring back |
| `secret.lease` | no wait: the window asked the user before it lends | `PassOn` |

The other `PassOn` requests write a file or memory, or have a shorter limit of their own (the git read of `process.place` 1.5 s,
the connect of `msg.registerInbox` 5 s).

The order of the calls is a checked model, [handover-requests-race](../states/handover-requests-race.md). `server.log` has
how long the terminals were paused and how many requests were held.

### Choices that are not on disk yet

What the user chooses (which projects are trusted, an agent's permission level, what a project does with messages that look like separate
work, the fleet's machines, a task's worktree) applies at once and is written to a small file (`ChoiceFile`). When that fails, because
another program holds the file or the disk is full, `UnsavedChoices` writes it again after 2 seconds, then after twice that each time, up
to a minute. From the second failure the window says which choice is not saved and why, until it is.

- An upgrade waits while a choice is not saved, but for ten minutes at most: a file that can never be written must not keep an old
  daemon on. After that the choice may be lost, and the next daemon says so.
- From the hand-over on, and once another daemon has its place, a daemon writes none of these files: a late try would put its old
  choices over newer ones. If the upgrade fails, it writes what is behind.
- A choice made on a daemon that another one has displaced is not saved at all, and the window says that at once.
- The ten minutes count from the first choice that failed, not from the last.
- A daemon killed within the first 2 seconds after a failed write loses the choice without a word.
- A remembered answer for reviews (`ReviewRuleStore`) is not kept this way: it is refused on the spot when it cannot be saved.

Model: [choices-saved-later](../states/choices-saved-later.md).

## 6. Failure: never lose a process silently

| Where it fails | What happens |
|---|---|
| Preflight (non-Linux, no pidfd, a terminal without cancellable reads, a `psremote` manager owning a terminal) | nothing has been touched; `{upgraded: false}`. The caller takes the ledger path |
| The adopter does not start, does not say `hello`, speaks no common format | the donor deletes the socket and carries on; nothing was frozen |
| A request under way does not finish within 5 s | nothing was frozen; the gate opens and the waiting requests are served here. Tried again when it has ended, three times in all (§5.6); then `stage: "requests"` |
| The system gives no pidfd for a program that runs (too many open files) | thaw: without one the adopter would report the program as ended. Only "no such process" means that it has (or EINVAL, an older kernel's word for it). Tried again after 2 s, three times in all, counted together with the tries of §5.6; then `stage: "handles"`, a refusal like any other (§5.1b) |
| A freeze times out | every frozen terminal is thawed (its read loop restarted); rollback |
| Sending the manifest or fds fails; the adopter dies or rejects before `ready` | thaw; the adopter's copies of the fds close with it — the donor still holds every master, so no terminal sees a hangup |
| The adopter dies after `released`, before `serving` | the donor re-binds its endpoint (`SessionServer.ReclaimEndpointAsync`), thaws every terminal and keeps serving. Bytes the adopter had read are lost (a program that redraws heals; this window is milliseconds) |
| Another session server took the path while the successor started (a window that connects then starts one) | the donor asks the server at the path whether it is the successor (`health` names the donor in `predecessorInstanceIds`). It is not: the donor keeps every terminal, for the windows connected to it, says so, and ends with the last of them. A server that is still starting says nothing: it counts as the successor only while the successor's process runs and has not given up. Before, a held path alone counted as the successor's, and the donor let go of terminals nobody had |
| The donor cannot bind its path again (a full disk, a directory it may no longer write) | it ends a successor that still runs, lets the terminals go on after the time it gives a successor to answer (30 seconds) at the latest, serves the clients it has, and tries again every few seconds (`SessionServer.CheckEndpointAsync`). Before, no new client reached it until it was restarted |
| The donor is stopped before `serving` (a signal, `server.shutdown`) | it records everything that runs, the moving terminals too. Before `released` the hand-over is called off at once. After it the donor waits up to 3 s for the outcome (`HandoverStopBound`) before it ends anything. Handed over: both sides drop the records of what moved. Still undecided: the donor ends the adopter first, so that it cannot take over terminals that are dying, and the records stay for the next daemon. An adopter that cannot be ended is left the terminals; it drops the records when it adopts them |
| The donor dies after `serving` | nothing: the adopter holds every master |
| The donor dies before `serving` (killed) | its masters close; the adopter, if it has `released`, holds its own copies and keeps them. Before `released` the adopter has not bound anything and exits; the terminals die with the donor — exactly today's kill, and the ledger, written at announce time when a plan exists, brings them back |

Until it has said `serving`, the adopter sends nothing by itself to what it was handed: the queues of `/claude` chats and the lines
that resume an agent go on only then (`SessionServer.GoOnWithWhatWasTakenOver`). A donor that takes the chats back sends their
queued prompts itself, and one the adopter had sent already would arrive twice
([chat-queue-handover](../states/chat-queue-handover.md)).

The adopter never kills a terminal it was handed: on any failure it only closes its copies. The
donor never forgets a terminal before `serving`. The non-movers of §4 are written to the ledger
before the endpoint is released, so they are never silently gone either.

A process that exits while frozen is still handed over: the adopter sees its pidfd readable at once,
drains the master, and reports the exit (with the code if the donor had collected it).

## 7. Clients reattach with no visible restart

The adopter binds the same socket path, so every client's reconnect lands on it: the GUI's
`LocalSessionBridge` / `WslConnection` / `WorkspaceConnection` reconnect loop, beagle-web through
the GUI, and `bctl` on its next call. The donor tells its clients `server.upgrading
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

- the reconnect's `health` (`EventBridge`) sends `connection:daemonUpgraded` for a successor (streams
  reattach; no note — §5.1b) and `connection:daemonRestarted` (the warning) only for a daemon
  that is not one;
- `SessionTransportRegistry.Supersession` no longer RETIRES a manager recorded under a predecessor (it
  did, for every manager but the first to reconnect: `sm:retired` tombstoned their panes and refused
  their reattach, so their blocks went silent while the programs ran on). It asks the successor
  (`sm.reconcile`) instead: a manager it holds is kept and re-stamped with the successor's id, one it
  does not hold (a runspace-only tab, which did not move) is retired;
- `ForRecords` is unchanged on purpose: the successor lists every terminal it was handed (alive), and a
  record it does NOT list was not handed (a pipes process spawned outside the PTY host, an agent chat) — cut off as by a restart, so it
  stays `daemon-restarted` for the ledger to restart. Reading the lineage as "the same daemon" there
  would answer `exited` and forget the record.

The adopter holds every `sm.*` request until the managers it was handed are rebuilt
(`WaitForHandoverRebuildAsync`; the rebuild starts when the donor exits, which is also when the GUI's
link drops and reconnects): an `sm.connect` under a handed manager's key could otherwise build a
second manager beside it, and an `sm.reconcile` for the handed id answer `known: false`.
A manager stays pending until it is rebuilt, and a pending one is handed on as it was received: a second
upgrade inside the donor-exit wait used to find none of them built, hand on a manifest with no managers, and
drop the rebuild for good. A daemon that has handed its terminals on rebuilds nothing more. And a manager id
an adopted terminal names that the manifest did not carry (an older donor) is rebuilt without a session key
under that id, so `sm.reconcile` knows it and `sm.attach` can name it.
`InstanceId` itself is new: it names the daemon process whose in-memory state is
current, and the runspaces really were rebuilt; the transcript seeding rule ("seed when the file is
another daemon's") is exactly right for them.

A `bctl` already running inside a terminal (an agent's MCP server) keeps its token, which the
adopter resolves to the same process.

## 8. Limits, stated

- **Exit codes after adoption (Linux).** The adopter is not the parent of an adopted child, so it
  cannot `waitpid` it. From Linux 6.15 the pidfd it was handed also says how the child ended, to any
  holder, once the child's parent has collected it (`PIDFD_GET_INFO` with `PIDFD_INFO_EXIT`), so the code
  is the program's own, also for one that ends between the two daemons, and for one a signal ended
  (128 and the signal). Whether the system does is tried once as the server starts, on a short-lived
  child (`ExitTrial`), never read off the kernel's version. Where it does not, an operation has no exit
  code and its outcome says why ("this system can't report it after an update"); `process.exited` keeps
  its placeholder -1 beside `exitCodeKnown: false` for older windows. A donor that stays as a tiny
  reaper for its children and relays their statuses would cover those. States: `docs/states/exit-after-upgrade.md`.
- **Runspaces, ACP agents, and pipes processes outside the PTY host restart** (§4),
  through the ledger, as before. On Linux pipes processes go to the host by default, so a `/claude` chat
  moves there too. One started before the server had this default, or by the self-contained server (which
  brings no host), still restarts.
- **An ACP agent over the host's stdio session** is tractable but not done. The child and its bytes
  would move as a pipes process does; what does not move is `AcpRpcHandler`'s in-process state: the
  JSON-RPC client's request ids and their pending completions (a `session/prompt` in flight, a
  permission request awaiting the user), the `session/new` id, the capabilities from `initialize`
  and the journal entry's subscribers. Carrying it means a serializable ACP client state (pending
  ids, which method each was, the agent session id, capabilities), an adopter that rebuilds the
  client around an attached connection and re-registers each pending request so the agent's late
  answer completes on the successor, and a permission request re-posted to the window.
- **A daemon crash still ends host-held pipes processes**, as it ends host terminals (§10.4): an
  adopter needs the crashed daemon's records (process id, manager, tokens) and its line-protocol
  state, which only a handover writes.
- **The gate (§5.6) is for requests.** What the donor does by itself while handing over (a lease that expires, a timer)
  is not held. A start or a wait that was let in and outlasts the 5 s is cut off with the donor, as before.
- **Over-use answers are not carried.** An open over-use incident and the agent's answer to it are only in memory
  (`FleetOveruse`), so any upgrade loses them, whenever the answer came.
- **A kernel older than 5.3** (no pidfd) refuses the handover.
- **A handed question is held 3 minutes** for its caller to poll again (§4). A caller that does
  not follow the daemon (a `bctl` older than this, or a script's own client) finds the
  question still asked when it next polls, but the terminal stops reading `needs-input` once the
  hold runs out. `bctl`'s `surface wait`, `surface_ask`, `surface_wait_event` and interviews
  follow a replace (`followingCaller`), as `op wait` does.

### 8.1 Every reason an upgrade is refused or cuts something off

The rule is the one of [live settings](live-settings.md): an update needs no drain and no idle moment.
What still breaks it is listed here, with what would remove it. How often each happens is counted from the
server's log (`live-upgrade: refused at ...`, `live-upgrade: cut off ...`). Before those lines existed a refusal
in the preflight left none, so the frequencies below say when a reason can apply, not how often it was seen.
On one busy Linux host, all 69 handovers that began in five days (2847 terminals) were completed.

A refusal keeps the old server and everything it runs, and the replace can be asked again.

| Refused because | When | What removes it |
|---|---|---|
| Terminals inside and outside the PTY host | Was: Linux with a host that could not be started for a while, or with remote terminals in a holder beside local ones | **Removed.** One manifest carries both; the state model is [upgrade-mixed-terminals](../states/upgrade-mixed-terminals.md). An adopter without the feature `mixed-terminals` is still refused, at `format` |
| A terminal outside the PTY host, not on Linux | macOS: always, with any terminal. Windows: only one started while the host could not be | macOS: its own handover (§3). Windows: starting the host again before the next terminal, and nothing for one already started |
| A terminal of a remote PowerShell session that no holder keeps | Any upgrade while one is open | A holder for it on this computer, as other remote terminals have |
| No pidfd (Linux before 5.3), a poller that cannot be bound, a terminal that cannot be read without blocking | An old kernel or a broken build | Nothing; it is a fact of the host |
| Too many open files, too little memory | A host in trouble | Nothing here; it is asked again |
| Terminals from before a crash are still being reconnected | Seconds after a crash | Nothing; it ends by itself |
| An upgrade is already in progress | Two replaces at once | Nothing; the first one does it |
| The successor did not start, connect or serve, or cannot read the format | A broken or much older build | Nothing; the old server going on is the point |
| A request did not finish in time, a terminal's read did not stop, a file could not be saved | A slow disk or a stuck request | Nothing in general; the gate (§5.6) already waits for the short ones |
| The server is stopping | A stop was asked for | Nothing |

A cut ends only what it names, and what the ledger can restart it does.

| Cut off | When | What removes it |
|---|---|---|
| `/claude` pipes processes on Linux | Was: every upgrade while a chat was open | **Removed** where the server has the PTY host beside it: they start there by default |
| A PowerShell session's variables and running command | Every upgrade while one is open and no runspace host keeps it | Runspace hosts on by default (§11) |
| ACP agents | Every upgrade while one is open | A serializable client state (above) |

Those that are worth removing and are not removed here are tasks of their own: the macOS handover, Windows
terminals outside the host, terminals of remote PowerShell sessions, runspace hosts by default, and ACP agents.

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
| PowerShell runspaces surviving an upgrade: one runspace host per session (§11) | phases A-B (stacked PRs) |
| The agent's activity (lifecycle report, input marks, background hold), questions waiting on the user and the surfaces behind them carried; `bctl` surface waits follow a replace | done |
| Pipes processes in the PTY host (`spawn {stdio: true}`, feature `stdio`) and handed over with their line-protocol state (manifest `pipes`, adopter feature `pipes`) | done |
| ACP agents over the host's stdio session (§8) | later |
| Adopting a crashed daemon's host sessions (today a fresh daemon ends them), pipes processes included | later |
| Windows `DuplicateHandle` handover | dropped (§3, revised) |

## 10. Windows: the PTY host

### 10.1 Shape

`BeagleTerm.PtyHost` is a separate, small executable (one dependency: Porta.Pty). It owns every
pseudoconsole and every child process of the daemon that uses it; the daemon talks to it over one
named pipe (`PipeOptions.CurrentUserOnly`), named per user, per instance and per protocol major:
`beagle-ptyhost-<user>-<instance>-v<N>`. The daemon's `HostPtyConnection` implements the same
`IPtyConnection` everything downstream already speaks, so `ManagedProcess`, `ManagedSession`, the
screen emulator, the ring and flow control are unchanged; `PortaPtySpawn.SpawnAsync` is the one
place that decides for a terminal, and `PipeProcessConnection.SpawnAsync` for a pipes process (`PtyHostRouting`).

- **On by default** for the real daemon on Windows. On Linux, by default, for pipes processes only
  (descriptor passing does the job for terminals), when the server has the host beside it; without one
  they are spawned directly and nobody is told. `BEAGLE_PTY_HOST=on` sends terminals there too,
  `BEAGLE_PTY_HOST=off` nothing. An isolated test daemon never
  routes on its own.
- **Never runs from the install directory.** The daemon copies `ptyhost/` to
  `<program copies>/ptyhost/<content hash>/` (`BeagleTermPaths.ProgramCopiesDirectoryFor`; its lock and log stay in `<data dir>/ptyhost`) and starts it from there, so an installer renaming the app
  directory never touches a running host, and a host binary that did not change between builds is
  reused (same hash, same running host). Nothing removes a copy while a host may run from it. Should the folder go all the same,
  a running host goes on, since it loads all it needs when it starts, and one that is still starting says in one line what is
  missing and exits with code 4. Only the runtime's own load of `BeagleTerm.PtyHost.dll`, before any code of the host runs, still
  ends in an abort: whoever starts a host lets it end before removing its folder. A Windows package's `ptyhost/` has the .NET runtime in it
  (`scripts/publish-windows.ps1`): the copy must run on a machine without .NET, and beyond the install it came from.
- **Single instance** per pipe, by a lock file beside the copies. It exits after an idle timeout
  with no sessions and no clients, and logs to a file only.
- **Fallback is always "spawn directly".** A host that cannot be started or reached, or refuses a
  spawn, gives a direct Porta spawn, exactly what the daemon did before. A terminal spawned directly
  cannot survive an upgrade and goes to the ledger when the daemon stops, as before.

### 10.2 Protocol, and how it is versioned

Frames are `u32 length | u8 kind | payload`: kind 1 is a JSON control message, kind 2 output
(`u32 session | u64 absolute offset | bytes`), kind 3 input. Control ops: `hello`/`welcome`,
`spawn`, `attach {session, from}`, `detach`, `resize`, `kill {tree, graceMs}`, `close`, `list`;
unsolicited `exited`, `taken`, `gap`. With the `stdio` feature, `spawn {stdio: true}` starts a
child over plain pipes instead of a pseudoconsole (a pipes process, `/claude`): its stdout is the
session's output with the same ring and offsets, input frames go to its stdin, `resize` does
nothing, and each stderr line goes to the holder as `{op: "stderr", line}` (the daemon logs it).
A daemon sends it only to a host that lists `stdio` — an older host would start a pseudoconsole
for the same request — and spawns the pipes child itself otherwise. Each session keeps a 1 MB output ring with absolute offsets,
so a client attaches FROM an offset and the host replays from there (or says how much it no longer
has). A client disconnect only detaches; only `close` or `kill` ends a session. One client holds a
session at a time: a new `attach` sends `taken` to the previous holder.

- **An older host keeps serving a newer daemon.** The daemon accepts any host protocol in
  `[MinVersion, Version]` and reads the host's optional features from `welcome` (`list`,
  `kill-tree`, `detach`, `stdio`), degrading when one is missing. Unknown JSON fields are ignored both ways.
  Adding an op or a field is a feature, not a version.
- **A host that must change incompatibly is a new major**, which is a new pipe name: the new daemon
  starts a fresh host beside the old one; the old host keeps the terminals it has until they end.
  Those cannot move to the new daemon, so that upgrade — the rare one — takes the ledger path.
  A host advertising a protocol the daemon cannot speak is refused once and not retried; terminals
  are then spawned directly.
- **One request starts one program.** The daemon starts a program itself only when the host refused it or was never
  asked. A host that was asked and did not answer (60 s, or the connection went) may have started it, so the spawn fails
  with `start-unsure` and nothing is started a second time; a backlog item then waits for the user. When the answer
  comes after all, the daemon has the host end that session, since nobody holds it. When the connection is gone, the
  session stays in the host until a daemon starts cold and its recovery ends it (§10.7).
  Model: `tests/Statewalk/models/checked/pty-host-spawn.kdl`.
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
terminals end as they did. A crashed daemon leaves its sessions unheld in the host, and the next
fresh daemon takes them over (§10.7).

### 10.5 The installer

`install-windows.ps1` used to stop every daemon with the OLD build's `--stop-local` before the
swap. It now leaves the daemons running, swaps the directory (the GUI and the add-ons are still
stopped first), and then runs the NEW build's `--stop-local --all-instances --live-first
--only-pids <the daemons it left>`. Each old daemon is asked to hand its terminals to the new
build. A daemon that cannot (an older build, terminals outside the host) is stopped gracefully by
the same command, with its cut-off work in the ledger. One from a server image that still runs
afterwards is **left running** and reported: it holds nothing the install replaces, and it holds the
user's terminals (the window attaches to it and offers "Replace now"). Only a daemon running out of
the retired directory is still killed, since it would pin it against every later install. A swap
refused because a daemon under the directory holds it stops those daemons, never the image ones.
`-NoLiveUpgrade` restores the old order outright. The PTY host is outside the install
directory, so the installer neither sees nor stops it.

**The socket, not the discovery file, says who serves it.** `--stop-local` (and the window) find a
daemon through `local-server.info`, which the daemon writes once at start. On the tablet
(2026-12-09) a live upgrade's successor ended up with no entry naming it, so the window took the
live daemon for "none" and started five daemons, one every ~13s, each refused the bind; the next
install's `--live-first` printed "No running local session daemon" and then, after 15s, killed the
daemon it had kept for the upgrade. Now: the daemon retries the write (on Windows a rename over a
file someone is reading fails) and logs a failure to `server.log`, and while it serves the socket it
checks the entry every 5s and rewrites one that names anyone else; every reader that finds no live
entry asks the socket itself (`health` carries the pid — `LocalServerDiscovery.AskSocket`); and the
window never starts a daemon into a socket something serves.

**The daemon runs from a server image, not from the install** (`ServerImage`). Windows refuses to
rename a directory while a process has a file in it mapped, and a daemon maps every assembly it has
loaded: run as `dotnet <appDir>\BeagleTerm.SessionServer.dll`, it pinned the install, the swap was
refused, and the installer fell back to stopping it — every time. The first real install test on a
Windows box found this; every unit and CI test runs the daemon from a build output nobody renames.
So on Windows the window starts an installed daemon from `%LOCALAPPDATA%\beagle-term\programs\server-images\<fingerprint>\`: a
copy of the daemon's part of the install (all of it except `session-server\`, the remote-host
payloads, and `wwwroot\`, about a fifth of the install), made once per build — staged, counted,
then renamed into place — and named by its files' paths, sizes and write times. A live upgrade's
successor runs from the NEW build's image the same way (`LiveUpgradeClient.OwnProgram`), so no
daemon ever runs from `<appDir>` or `<appDir>.old`.

- Each image names its install in `.image-source`. The installer and `push-windows-apply.ps1` find
  the install's daemons by it (`Get-ImageDaemons`), and terminals get the install's tools
  (`bctl`, the tmux shim, the agent plugin: `ServerImage.ToolDirectory`), which outlive the
  image.
- An image is removed only when a rename of the whole directory succeeds — refused while anything
  runs from it — so a sweep never deletes part of a running daemon. Sweeps run whenever an image is
  prepared.
- Windows also refuses the rename that puts a NEW image in place while another program has one of its
  files open, and a virus scanner opens what was just written. That refusal used to end the image:
  the daemon ran from the install after all, and the next update had to stop it. `ProgramCopy` makes
  the image now, and the PTY host's and the runspace host's copies too: the rename is tried again
  for 1.6 s, then the files are copied into the final folder, which needs no rename. Only a folder
  with `.copy-complete` in it, written last, counts as a copy; one without it, or with a file
  missing, is completed and never run (`docs/states/program-copy.md`).
- A daemon still under `<appDir>` (started by a build from before images) holds the directory, so
  the first install over such a build cannot upgrade live: the swap is refused, the daemon is
  stopped gracefully, and the ledger brings its work back. Every install after that can.
- `BEAGLE_SERVER_IMAGE=off` runs the daemon from the install as before. A dev tree or a test output
  (no `BeagleTerm.exe` beside the daemon) always runs in place.

### 10.6 PowerShell sessions

Designed and built in §11: each PowerShell session's runspace lives in a runspace host process of
its own, which an upgrade does not replace. The options that were rejected, and why, are in §11.1.

### 10.7 A daemon that crashed

A crash is the live upgrade nobody could run: the terminals are in the host, unheld, and what the
next daemon needs to serve them went with the one that crashed. So a daemon writes it down while
nothing is wrong (`SessionServer.CrashRecovery.cs`).

- **The note.** Beside each of its `process.*` terminals a daemon leaves a `CrashNote` in the PTY
  host (`note {session, note}`, host feature `note`): the handover's own `HandedProcess` and
  `HandedManager`, the screen, and the host offset that screen is exact for. The host keeps it in
  memory and never reads it, so it lives exactly as long as the terminal and reaches no disk (it
  carries the terminal's tokens). Only the holder can write it.
- **A terminal on another computer** has its note in the holder of its connection, a program that outlives
  the daemon as the PTY host does. The next daemon asks every holder that runs, once before it serves; one
  that does not answer is asked again while it serves, and until then counts as still running. That is said
  of remote terminals only (`remoteIds` and `unnamedRemote` in `stillRunning`), and nothing else waits for a
  holder: no request, no terminal of this computer, no live upgrade. The daemon after an upgrade says
  `unnamedRemote` from its start when a holder runs, until it has asked them all, 30 s later. An upgrade that
  hands on a remote terminal asks its holder first, and is refused before anything is frozen when that is
  silent. Once an upgrade has begun no terminal is adopted: it would end with the old daemon. The session
  waits for the user to sign in again. A daemon older than this asks no holder: those terminals run on
  until a newer one starts. Model: `tests/Statewalk/models/checked/remote-terminal-recovery.kdl`.
- **A terminal on another computer without a note** is known to nobody but the daemon that asked for it, and
  starting it may take minutes. Until its first note is written its holder ends it with that daemon, unless
  another daemon has taken it over. Model: `tests/Statewalk/models/checked/remote-terminal-unnoted.kdl`.
- **When it is written.** Once a second, for a terminal whose description changed. The screen is
  serialized again only after 256 KB of output: the host keeps 1 MB, so screen plus replay is
  the terminal. While the daemon holds secrets, any new output makes it due, because the replay is
  the raw output and the next daemon may not hold those values yet.
- **Taking over.** A fresh daemon binds the socket, then asks the host for unheld sessions, before
  it accepts a client (the socket first, so of two daemons started at once only the one that serves
  takes them). It attaches each noted session from its offset, replays onto the screen what the
  crashed daemon had already been sent (nobody is notified of it again), and adopts them through
  `AdoptHandover`. Clients see an upgrade: the same ids, and a lineage naming the daemon that went.
  The daemon waits for the host before it serves: up to 3 min while the host gives nothing up (the window says it is starting), and one more
  try when only some terminals did not answer. Serving without them showed empty terminals for programs that ran.
- **A host that has not noticed the crash yet** still says the dead daemon holds the terminal: it lets go when
  it reads the end of that daemon's pipe, which can be after it has answered the next one. So a fresh daemon
  asks again for up to 5 s while another client holds anything. What is still held then belongs to a daemon
  that lives, and is left to it.
- **What is still ended:** a session with no note this build can read (a host from before notes, a
  later note format).
- **A terminal that takes its daemon with it** cannot do so every second: after three daemons in a row
  went down inside a minute of taking it over (`CrashNote.Attempts`) it is taken over without its saved
  screen, which may be the cause. It is never ended for the count, which cannot tell it from a terminal
  whose daemons were killed for starting slowly.
- **A terminal whose host does not answer in time** runs on. The daemon serves without it, says
  `stillRunning` on every list and reconcile, tries again every five seconds and whenever a window asks
  (its Retry now), and the window says "Still running", never "lost". Once it holds them it says so
  (`process.recovered`), and the window attaches them by itself. `sm.connect` says `stillRunning` too: until it
  is empty the window retires none of the old daemon's session managers, and asks again every ten seconds.
- **A host that runs and does not answer at all** (it holds its lock file) is the same case for everything
  in it. Until it answers, a terminal the daemon does not know "may still be running", never "not found".
  No live upgrade starts while anything of this computer is left: a successor waits for nothing it was not handed.
- **The host answers however many terminals it has.** Each quiet one keeps a pool thread on Windows, and the
  pool starts with one per core: with more terminals than cores, requests went unanswered for 10 to 30 s.
  A host that was already running keeps its old limit until it ends.
- **Two daemons never share the terminals.** One that was stuck and wakes up finds the socket served and
  exits without touching the host. Finding the socket dead, removing it and binding are one step under
  `<socket>.bind`, and a probe nobody refuses counts as alive (`LocalSocketGuard`).
- **A socket file removed under a running daemon is bound again** (`SessionServer.CheckEndpointAsync`, every
  5 s). On a tablet the whole `%TEMP%\beagle-term-<user>` directory went under a running daemon: its
  listener stayed open on a path that no longer existed, the next window found "no socket" and started a
  second daemon, which bound the path. The first kept a Claude terminal nobody could reach; the two
  rewrote the discovery entry over each other every few seconds; and the next install's `--live-first`
  named the first (the entry) but reached the second (the socket), upgraded that one with `moved=0`, and
  reported the first as left running. Now: the daemon re-binds a missing socket; a window, and a starting
  daemon, wait for a recorded live daemon to do so before starting another; `FindAll` takes the socket's
  answer over the entry and reports the daemon the entry named as `Unreachable` (`--stop-local` prints
  `BEAGLE_UNREACHABLE pid=… servedBy=…` and exits 5 — it is never upgraded, stopped or killed in the
  serving daemon's name); a daemon that finds another answering on its path is **displaced**: it stops
  claiming the entry, deletes none of the other's files on exit, ends at once if it runs no terminal, and
  otherwise keeps them and says so. Stopped, it leaves them in the host with their notes, and the serving
  daemon takes them over: one that saw them held elsewhere watches for their release, and a live upgrade's
  successor (which never looked at the host at start) looks once 30 s after it serves.
  Note that .NET's `Socket.Dispose` deletes the file its Unix endpoint was bound to, whoever's it is by then:
  a listener abandoned on a path someone else now holds is closed through its handle and never disposed
  (`AbandonListener`), and a displaced daemon of an older build that is stopped gracefully deletes the
  serving daemon's socket on its way out (the serving daemon binds it again within 5 s).
- **The window never kills a starting daemon** (`LocalServerStart`). An attempt that stops waiting leaves
  it, and the next one waits for the same process. `LocalServerBar` shows how long it has been starting
  and after a minute offers the user another.
- **No PowerShell session is built on the way.** The managers are rebuilt in the background, as after an
  upgrade: a daemon that built one first answered so late on a busy machine that the window killed it.
- **A `/claude` chat is taken over too.** Its conversation is in its transcript, where every chunk is stored with the
  place in the host's stream it ends at (`PipeStreamMark`, in the same write). Its note holds only what the turn reader
  and the prompt queue knew at one place, and is written every second the chat has output, without waiting for the file.
  The next server reads on from where the file ends: what the file has beyond the note is given to the readers, what the
  note has beyond the file is read again for the file and kept from the readers (`chat-crash` model).
  - **Secrets.** The host's bytes are raw, and a new server holds no secret. The note names those that were being
    replaced; the chat is not read until each is held again. A secret the user denies or removed is not, and the chat
    waits on. The program waits once the host's buffer is full, for a minute; then the host gives up the oldest output,
    and the chat says that some is missing. After 20 s with a window attached an Inbox notice says why it stands still.
    When another host lends a secret, the notes are written before the lease is answered (which waits 2 s at most). A chat whose
    output does not pause for its note gets it with a later pass.
  - **A live upgrade before the file has caught up** hands on how far the readers are (`HandedPipeState.ReadThrough`).
  - **Output the file could not take** (full queue, full disk) is said in the file where it is missing, so a mark never
    vouches for what is not there. Where the note is older than that, the next server's readers are told of it too: a turn that may have
    ended there is in doubt, not running.
  - **After three servers in a row went down** the readers' state is left out, and so is what the file lacks, which is
    said in the chat. The conversation stays.
  - A chat the host does not answer for at first is reported as still running, never offered read-only with Resume: that
    would start a second agent on the conversation. An open chat attaches again when it is taken over later.
  - A file without marks (an older build's) is kept whole and continued from the note; its last moments may stand in it
    twice. With transcripts off (`BEAGLE_TRANSCRIPT_DIR=off`) there is nothing to continue, and the chat is ended as
    before.
- **What a crash still loses:** runspaces in the daemon and ACP agents.
  Their transcripts come back as before (§4), read-only, with Resume.
- `BEAGLE_CRASH_RECOVERY=off` ends a crashed daemon's terminals at the next start, as before.

## 11. PowerShell sessions: the runspace host

Status: phase A is built and off by default (`BEAGLE_PS_HOST=on` turns it on): the host, the
protocol, exec and streaming, every read, grids, forms, jobs, the bounds, and host death failing
executions with `sm.runspaceLost`. Phase B builds the warm pool (§11.5), the upgrade handover
(§11.6), the Restart interruption (§11.7) and turns it on by default; until then a daemon with
hosts on prewarms only the copy, so every `sm.connect` starts a host cold. `BEAGLE_PS_HOST=off` keeps
runspaces in the daemon.

### 11.1 The problem, and the options

A PowerShell tab's runspace is managed objects inside the daemon (`SessionManagerInstance` over
`PowerShellHost`). Before this section, an upgrade rebuilt it: the transcript and history came back
(§4), but variables, loaded modules, jobs and a running pipeline did not. For a runspace to survive,
it has to live in a process the upgrade does not replace.

1. **In the PTY host.** Rejected. The runspace carries the PowerShell SDK, PsBash and our object
   shaping, which change in every build. The PTY host would stop being the thing that is rarely
   upgraded.
2. **PowerShell's own remoting** (`RunspaceFactory.CreateOutOfProcessRunspace`, or
   `NamedPipeConnectionInfo` to a pwsh process). Rejected. The stdio transport dies with its parent,
   and a named-pipe connection makes a NEW runspace in the target process on each connect. Only
   WSMan can disconnect from a runspace and reconnect to the same one.
3. **One runspace host process per session (chosen).**

### 11.2 Shape

- **The binary is the session server itself**, in a mode of its own:
  `BeagleTerm.SessionServer --ps-host --pipe <name> …`. A separate project would have to carry
  everything the runspace needs: the SDK, PsBash, the converters and services, and the runspace
  logic in `SessionManagerInstance` (the exec gate, the exit-code capture, `syncCwd`, the forms
  cache, the X-ray, grid selection). Moving that out would mean two copies or a large move, and
  it all changes together anyway.
- **The host holds one in-process `SessionManagerInstance`.** It is the exact code that runs
  in-process today, so every runspace rule (`RunspaceBusyException` after 2 s, the 30 s wait of
  `ResolveCommandForPty`, `syncCwd` applied inside the command's turn, `$sel` applied at the next
  turn) is unchanged, because it is the same code.
- **The daemon's manager becomes a client.** It keeps everything that is the daemon's: identity,
  index key, the console timeline and transcript, `ExecQueue`, `SmExecutionRecord`, PTY children,
  notifications and redaction. Each runspace method forwards to the host
  (`SessionManagerInstance` with `HostedRunspace` set). The daemon still serializes its own
  `ExecuteAsync` calls with its exec gate, so `IsExecuting`, `HasLiveWork` and the abandonment
  sweep read the same facts as before.
- **It never runs from the install directory.** As with the PTY host (§10.1), the session server's
  files are copied to `<program copies>/pshost/<content hash>/` and the host starts from there. An
  installer renaming the app directory, or a WSL/SSH redeploy swapping it, never touches a running
  host. That matters more here than for the PTY host: a runspace loads assemblies lazily (a
  module's DLL on first use, days later), and loading them from a directory that now holds the
  next build is a version mismatch. The copy excludes what the daemon carries for other machines
  (`session-server/`, `linux-x64*/`), `ptyhost/`, `wwwroot/`, `agent-plugin/`, and `*.pdb`. The
  hash covers each file's relative path and size plus the full bytes of every `BeagleTerm*.dll`,
  `*.deps.json` and `*.runtimeconfig.json`, so a new build gets a new copy. A copy is removed at
  daemon start once no running host is using it: each host writes `<copy>/.inuse-<pid>` and
  removes it on exit, and a marker counts only while its pid is alive and started before the
  marker was written (a reused pid does not keep a copy).
- **Endpoint:** a named pipe, `PipeOptions.CurrentUserOnly` (a Unix domain socket under
  `$TMPDIR` on Linux), named `bpsh-v<major>-<10 hex of user+instance>-<12 hex host id>`. That is
  short enough for `sun_path`, unique per user, instance and host, and versioned like the PTY
  host's.
- **Opt-out:** `BEAGLE_PS_HOST=off` (or `0`/`false`) builds runspaces in the daemon, as before.
  `psremote://` sessions always stay in the daemon: their runspace is on another machine already,
  and WSMan reconnects it (§11.8). The per-client default manager that `ps.*` uses with no session
  also stays in the daemon.

### 11.3 Protocol

The PTY host's framing (`PtyHostFrames`: `u32 length | u8 kind | payload`). Only kind 1 (a JSON
control object with an `op`) is used. Field names are camelCase.

```
daemon → host  hello    {minProtocol, maxProtocol, client, pid, from?, accepts?: ["reply-parts"]}
host → daemon  welcome  {protocol, features[], pid, hostId, sessionId, state, nextSeq,
                         running?: {executionId, command}, info: {psVersion, cwd, hostName,
                         psBashLoaded, psBashError, psBashRcSource}}
daemon → host  call     {id, method, args}                 any read or write (table below)
host → daemon  reply    {id, result} | {id, error: {code, message, data?}}
host → daemon  replyPart {id, data, last}                  a reply over one frame, base64 slices in order
daemon → host  cancel   {id}                               cancel the call's token (completions)
host → daemon  event    {seq, executionId?, kind, data}    the execution stream (below)
host → daemon  gap      {from, to}                         events [from, to) aged out of the ring
host → daemon  taken    {}                                 another client said hello; this one is closed
```

**Every call is answered.** A reply larger than one frame (8 MB; a directory of a few thousand
entries is one) goes as `replyPart` slices, up to the daemon's own client frame bound (128 MB), to a
daemon that listed `reply-parts` in `hello {accepts}`; past that bound, or to a daemon that takes no
parts, the call is answered with the error `too-large`. A reply that could not be framed used to be
dropped, and the daemon waited out its deadline and reported the host as lost.

**A listing asks for partial rows.** A file's whole row is about 2 KB, and more than half of that is
members that repeat another or that no listing view shows: every timestamp's UTC twin, the path five
more times (ResolvedTarget, Target, Parent, Directory, DirectoryName) and stat bookkeeping (UnixStat,
UnixFileMode, VersionInfo). On Windows they are also most of the time a row takes, as several of them
open the file. `exec` and `children` with `rows: "listing"` leave them out of FileInfo / DirectoryInfo
rows before they are read (`ListingRows`), and mark the row `partial`. Every member the listing views
read, a row action names, or someone added to the object itself stays. `sm.exec` passes `rows` on for
the window, `sm.getChildren` for the viewer's file tree; a caller that does not ask (`ps.execute`,
`bctl`, an older window) gets whole rows. `SessionManagerInstance.GetChildren` also trims, so an older
host's answer is the same; an older host's `exec` sends whole rows, which are not `partial`.
The info panel shows every member, so for a `partial` row it asks when it opens: `sm.grid.details`,
`grid.details` here. The host reads the live object, or the file at the row's path when it has let go
of the object.

*Not done yet: the metadata a listing repeats.* About 700 bytes of each row are the same on every row
of a kind: its `columns` (~240) and its `actions` (~450-500). Sending them once per answer, or once
per kind on the stream, would cut a listing by another third. That is an `ObjectData` wire change the
frontend reads, so it has to be compatible: rows keep their own copies until every reader takes the
shared one.

**One client at a time.** A `hello` from a second connection takes the session: the first gets
`taken` and its pipe is closed. This is how an adopter takes over from a donor, and how a donor
whose handover failed takes back (§11.6). A client that goes away only detaches. A host with no
client for `--orphan-seconds` (600 by default) ends its session and exits. That is the case of a
crashed daemon, whose hosts nothing can reach.

**The execution stream is sequenced.** Every event has a `seq` that only goes up. The host keeps the
recent events in a ring of at most 8 MB of serialized JSON (`RunspaceEventRing`). `hello {from}`
replays everything from `from` on, so a client that resumes from the last `seq` it applied loses
nothing and sees nothing twice. That is the PTY host's offset rule applied to events. Events older
than the ring are reported as one `gap`, which the daemon writes into the timeline as a System
entry. A client's writer sends from the ring by cursor, so a slow client costs the ring and never
an unbounded queue.

| `kind` | `data` |
|---|---|
| `output` | `OutputBlock` |
| `object` | `ObjectData` |
| `error` | the error text |
| `xray` | `XrayReport` (only for an `exec` with `xray: true`) |
| `complete` | `{exitCode, cwd, fault?: {kind, message, path?, reason?}}`: `kind` is `cwd-sync`, `cancelled`, `stopping`, `abandoned`, `user` (a PowerShell error, whose text is the user's own) or `internal` (logged in the host; the daemon answers its allowlisted text) |
| `job` | `{event: created\|stateChanged\|removed\|outputAvailable, job: JobSnapshot}` |

**Calls** are `SessionManagerInstance`'s runspace methods, one each. `exec` answers at once with
`{accepted: true}`; its results arrive as events. The others answer with their result:

| method | what it is |
|---|---|
| `exec {executionId, command, syncCwd?, xray?, rows?}` / `exec.cancel {executionId}` / `cancel` | `ExecuteAsync`; stop one execution; `Cancel()` |
| `internal {script, waitMs}` | `RunInternalAsync`: outputs and errors collected into the reply |
| `completions`, `children`, `help`, `explain` | the command bar's reads |
| `form.read`, `form.forLine`, `form.build` | parameter forms; the schema cache stays in the host, beside the runspace that read it |
| `var.get`, `screen.objects` | `bt var` and widgets |
| `pty.resolve`, `launch.resolve`, `transpile`, `cwd.sync` | routing, transpile, cwd |
| `env.snapshot`, `env.overlay`, `env.set`, `env.delete`, `env.get` | the session environment. It lives in the host, beside the `Env:` drive that writes it, and the daemon asks for the overlay when it spawns one of the session's PTYs |
| `grid.select`, `grid.editable`, `grid.render`, `grid.plan`, `grid.details` | X-ray grids, Strata, and every member of one row for its info panel. The live objects never leave the host |
| `jobs.list`, `jobs.output`, `jobs.stop`, `jobs.remove` | background jobs (`BeagleJobManager` lives in the host) |
| `stop` | end the session: the reply comes before the host exits |

**Versioning: the PTY host's rules (§10.2).** A host speaks `protocol`. A daemon accepts any host in
`[MinVersion, Version]` and uses an optional method or field only when the host lists the feature in
`welcome`. A call the host does not know is answered `{error: {code: "unknown-method"}}`, and the
daemon degrades: a read answers "busy", which every caller already handles, and anything else fails
that one request. Both sides ignore fields they do not know. An incompatible change is a new major,
which is a new pipe-name prefix. A daemon that finds a handed-over host whose protocol it cannot
speak does not adopt it: it asks it to `stop` and rebuilds that session as before (§4). A runspace
host is upgraded only when its session restarts, the way a pwsh window is. So a daemon must keep
speaking every protocol a live host may speak, and `MinVersion` only rises after a release in which
no host could still be on it.

### 11.4 Object fidelity: shaped DTOs, never PSObjects

The shaping already happens in the runspace's process: `PowerShellExecutionEngine` turns each
pipeline object into `ObjectData` through the converters, and the X-ray turns samples into
`ObjectData` too. The host sends those DTOs, serialized with the daemon's client options
(`JsonRpcProtocol`: camelCase, nulls omitted, enums by name). That is byte for byte what a client
receives today, so nothing a client sees changes.

**CliXml was rejected.** It is PowerShell's own serialization, but what it reproduces is a
*deserialized* property bag (`Deserialized.System.IO.FileInfo`) without methods or live references.
The converters do not recognize those type names, so the daemon would have to shape a lesser copy
of every object. The features that need the live object (grid selection into `$sel`, cell edits,
Strata selectors over script properties) would stop working. So the live objects stay in the host,
in its `ResultObjectIndex`, and every operation on them is a call that runs there by row id.

`ObjectData.Properties` is `Dictionary<string, object?>`. The daemon reads each value back as plain
.NET values (string, long, double, bool, null, `Dictionary<string, object?>`, `List<object?>`), not
as `JsonElement`. That re-serializes identically, and `SecretText.Redact` walks dictionaries and
lists, so redaction reaches nested values exactly as it does in-process.

**Redaction stays in the daemon.** It holds the secret leases and the live process tokens, and every
host event passes `SecretText` where it enters the timeline, exactly as today. Job events cross as
structured `JobSnapshot`s, and the daemon builds the notifications (redacting the command). Strata
HTML, the one result already rendered to text, is redacted with `SecretText.RedactHtml`, which also
matches each held value in its HTML-encoded form. No secret crosses to the host. One difference
from the in-process render, stated: there, a stylesheet's selectors were matched against redacted
cell text; in a host they see the text unredacted, so a user's own selector could style a cell by
part of a secret's value. The value itself never reaches the HTML.

### 11.5 Warm-up: a pool of host processes

Session construction is the daemon's slowest operation. Most of its cost is per process, not per
runspace (AGENTS.md: ~6.5 s for the first `PowerShellHost` in a process, then ~1.7 s, and a few ms
from the in-process spare). One process per session therefore pays the per-process cost every time,
and the warm-up has to move with it:

- **The spare is a process.** `SpareHostPool<SpareRunspaceHost>` (the same generic pool and the
  same rules: built only when no connect is getting a host, at most one, handed only to an equal
  `SpareHostSpec` with an unchanged `~/.psbashrc` fingerprint, claimed and waited for when it is
  still building) holds a started host that has already built its runspace and warmed completions.
  Adopting it is one `hello` on a pipe.
- **The daemon's boot prewarm** (`Program.WarmPowerShellInBackground`) installs the content-hash copy
  and starts the first spare, instead of building a throwaway in-process host. The first `sm.connect`
  after boot adopts it.
- **Every connect after the first** adopts the spare that the previous connect's demand started.
- **A restore burst** (several tabs reconnecting at once) builds hosts in parallel, one process
  each, instead of one after another behind `PowerShellWarmup`'s gate. Within one process the gate
  is still what it was. Across processes there is nothing to serialize: each pays its own per-process
  cost, and the cores pay it together.
- **Inputs a spare must match:** `SpareHostSpec` as before, plus the user-shell snapshot. The daemon
  waits for its shell probe (`UserShellEnvironment.WaitFor`, the same 10 s bound a session uses)
  before it starts a host, and passes the result in the host's environment. So a host never runs the
  probe itself, and every host sees the PATH and `~/.bashrc` aliases its daemon has.

Measured numbers for cold and warm `sm.connect` are in §11.10.

### 11.6 The upgrade

The manifest gains one entry per hosted manager (format 2's `managers`, field `runspace`, added
within the format. An adopter that does not know it rebuilds the manager as before, and the old host
ends at its orphan timeout):

```
runspace: {pipe, hostPid, sessionId, nextSeq, running?: {executionId, command, cwd?, bashMode}}
```

- **Every hosted manager moves**, not only those that own a terminal. A manager with nothing else
  but a runspace is now worth moving.
- **Freeze** (donor): stop applying host events and record `nextSeq`, the first event the timeline
  does not yet hold. The running pipeline keeps running. Its output waits in the host's ring.
- **Adopt** (successor): once the donor has exited (its transcripts flushed), the successor says
  `hello {from: nextSeq}` to each host and rebuilds the manager around it, under the same id and
  index key, without building a runspace. The console is seeded from the donor's transcript, but
  an execution that the host reports as still running is NOT closed as interrupted (the cut a
  restart writes). It gets a fresh `SmExecutionRecord` under its old `executionId`, so `sm.cancel`
  finds it. Its remaining events, replayed from `nextSeq`, go to the timeline and to whichever client
  binds, as `sm.output` / `sm.object` / `sm.error` / `sm.xray` / `sm.complete` under the same id.
  No event is lost or doubled, because the donor's timeline ends exactly at `nextSeq`.
- **Rollback.** The donor never stopped a host. When the handover fails, its client finds itself
  `taken` (or not) and says `hello {from: nextSeq}` again. Events the adopter may have applied in
  between go nowhere: the adopter's timeline dies with it, and the donor's resumes from where it
  froze.
- **What still does not move:** a command that has a program on a *command terminal* at that moment
  (`SessionHostTerminal`, Linux), whose terminal is the daemon's, refuses the preflight like a
  terminal without cancellable reads. Commands still *queued* behind the running one are carried in
  the manifest (`queued`) and enqueued again by the successor under their ids.

### 11.7 Bounds, and host death

- **How many:** at most `BEAGLE_PS_HOST_MAX` hosts per daemon (default 32). Past that, a connect
  builds its runspace in the daemon, logs why, and says so in the reply
  (`runspaceHost: "in-daemon"`, `runspaceHostReason`).
- **How much memory:** each host starts with `DOTNET_GCHeapHardLimit` set from
  `BEAGLE_PS_HOST_MEMORY_MB` (default 2048). A session that exceeds it fails with
  `OutOfMemoryException` in its own process, and the daemon and the other sessions are untouched.
  Measured footprints are in §11.10.
- **Never hang.** Every call has a deadline: `ReadWait` plus 5 s for reads, 35 s for
  `pty.resolve`, 30 s for `stop`. A host that misses one is treated as dead.
  `exec` has no deadline (a command may run for days), but it ends when the pipe does.
- **Host death** (the pipe closes and the process has exited, or a deadline passes):
  - the running execution, if any, is settled with an error that names the host's end (its exit
    code, or "stopped answering");
  - queued commands fail the same way, and a System entry `runspace-lost` marks the cut in the
    timeline;
  - the client is told with `sm.runspaceLost {sessionId, reason}`. The tab draws it as an
    interruption (`disconnected`) whose **Restart** starts a fresh host for the same manager (same
    id, index key, timeline and cwd) through `sm.restartRunspace`. The next command does the same
    on its own, so typing again also works.
  - No state is deleted: the manager, its timeline and its PTY children stay.

### 11.8 What stays in the daemon

- `psremote://` sessions. The runspace is on the far machine, and `PsRemoteChannel` already
  reconnects it across link drops. Across an upgrade they take the ledger path as before.
- The per-client default manager (`ps.*` with no session id).
- With `BEAGLE_PS_HOST=off`, everything, as before this section.
- Read-Host and credential prompts. The daemon's runspace has no host UI today, and neither does a
  host's. When one is added, it will be a host→daemon request on the same pipe.

### 11.9 Linux, WSL and SSH

The same code on every OS. A WSL or SSH host's daemon starts its runspace hosts on that machine,
from `<data dir>/pshost/` in the instance's own data directory, so a redeploy's live upgrade
(§5.1) moves them the same way. `setsid` puts each host in its own session (as for the PTY host),
so a signal to the daemon's process group does not reach it.

### 11.10 Measured

Phase A, Linux (buildhost3, 8 cores, Debug), `tests/BeagleTerm.Tests/Perf/RunspaceHostProbe.cs`, each
fact in a process of its own:

| | |
|---|---|
| in-daemon `sm.connect`, first in the process / later (no spare) | 944 ms / 105-145 ms |
| hosted `sm.connect`, a cold host each time (no pool yet) | 800-1090 ms |
| hosted, first command after connect (`Get-Location`, `sm.exec` to `sm.complete`) | 180-260 ms |
| installing the copy (118 MB, page cache warm) / finding it installed | 49 ms / 11 ms |
| host completion warm-up, before the host is ready (part of the cold connect) | 146-401 ms |
| idle host: RSS / anonymous | 151 MB / 40 MB |
| host after `Get-ChildItem -Recurse` of `src/` (7760 rows): RSS / anonymous | 201 MB / 84 MB |

So a cold host is inside the ~2 s budget on Linux, and costs about 0.8 s more than a warm in-daemon
connect; the spare pool of phase B is what takes that back. The host warms completions before it says
`welcome`, as the daemon warms a host before any session is given it: on the Windows CI box the warm-up
took 4.2-5.6 s, and when it ran after `welcome`, on the session's runspace, a Tab in that window was
answered "busy" (`Stop` cannot interrupt the module analysis it is doing). Windows numbers (where the in-daemon first
host is ~6.5 s) come with phase B.
