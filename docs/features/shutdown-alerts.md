# Shutdown alerts

Stopping a session server ends every terminal on that host, including agents mid-task. Replacing one keeps
terminals running where the host can upgrade live (Linux hosts, including WSL and SSH redeploys); only terminals
that cannot move restart. Before stopping or replacing, the daemon warns everything under it, and the user, and
waits up to a deadline.

**The daemon owns the decision.** `ShutdownPlanner` (`src/BeagleTerm.SessionServer/Shutdown/`) holds one plan per
daemon: an action (`stop`, or `replace` which only announces and is released to the replacer), a reason, a deadline,
and `whenIdle`. The window and the CLI only render it and pass facts.

## Wire

| RPC | Who | Does |
|---|---|---|
| `server.announceShutdown {action, reason, graceSeconds, whenIdle, untilIdle, immediately, replaceWith}` | window / operator | start a plan, or join the one in force (switch it to `whenIdle` or `untilIdle`, or `immediately` proceed). Reply: `{pending, proceeding, id, state, deadline, remainingMs, whenIdle, untilIdle, working, needsInput, terminals, plan}` |
| `server.shutdownPreview` | anyone authenticated | the dry run, asked BEFORE a replace: `{total, working, needsInput, idle, other, quiet, graceSeconds, terminals: [{processId, paneId, name, state, cwd}], items: [{kind, id, name, agent, state, cwd, project: {key, name}\|null}], itemsComplete, plan?}`. `items` is every piece of work that would end, with its folder and project: `kind` is `chat`, `command`, `agent` or `terminal`. With `liveUpgrade: true` it leaves out what moves. `itemsComplete: false`: the chats and commands could not be read. Announces nothing. With `saveScreens: true` (window / operator only) the server first saves what the shells it would end show, for at most ten seconds, and every `terminal` and `agent` item says `textSaved`: `false` means that what it shows would be lost, whatever the reason (saving is off, no key, no room, a slow disk, not a plain shell) |
| `server.cancelShutdown {id?, reason?, notComing?}` | window / operator | cancel a pending plan. With `id` and `notComing`, whoever announced a live upgrade says that it does not come after all, which also ends one that proceeds. `{cancelled, reason: none-pending \| other-plan \| proceeding}` |
| `server.replaceWithoutText {id, processIds}` | window / operator | the user's answer to a plan that asks (below): go on without the text of these terminals. `{accepted, plan}`; `accepted: false` when that plan no longer asks |
| `server.shutdownStatus` | anyone authenticated | `{pending, proceeding, plan\|null}`; `health.shutdown` carries the short flag |
| `server.shutdown {reason, immediately, graceSeconds, whenIdle}` | window / operator | the existing stop; now announces first when terminals are running, `immediately` keeps the old behaviour |

Events (and notifications to every client): `server.shutdownPending`, `server.shutdownCancelled`,
`server.shutdownProceeding`. Starting a plan also puts ONE mailbox note from `beagleterm` in every live terminal
(a terminal that appears later is told on the next tick, once). Readiness per terminal is the activity state:
`working`, `needs-input`, `idle`. A plan proceeds at the deadline, or, with `whenIdle`, when nothing is working.

**`untilIdle`** ("Replace when idle") has NO deadline: the plan proceeds only once no terminal is working OR waiting
for input (`ShutdownTerminal.IsBusy`), however long that takes — never under an unanswered prompt. Its note tells
agents to finish their task normally. Joining a grace plan with it lifts the deadline and re-mails the terminals.
The wire omits `deadline` / `remainingMs` for it.

A terminal's agent cannot announce or cancel: a request carrying a process token, or from a connection that ever
presented one, is refused (`terminal-refused`; AGENTS.md security 6).

## A shell whose text could not be saved

Before a replace proceeds, the server saves what its plain shells show. When the user asked for the replace
(`server.announceShutdown {askUnsaved: true}`) and the text of a shell could not be saved, the plan stays pending and asks: its
`unsaved` names those shells. It covers every way the wait can end, "Replace now" and "when idle" included.

- Going on (`server.replaceWithoutText`) holds for the shells named. If another one is not saved either, the plan asks again.
- Otherwise the server tries again every 15 seconds and proceeds without an answer once the text is saved.
- No deadline ends the question. While it is open nothing drains and no chat queue is held; after the answer a when-idle plan waits
  for idle again.
- The window takes neither time nor a lost connection for a go-ahead from a server that says `askUnsaved`.
- If the window that asked for the replace is gone, the plan ends and the older server stays. A when-idle plan on a
  remote host waits for the next connection instead (`resumes`).
- Asked about: exactly the shells whose text the server saves (`SavesTextOf`). Agents are not (their conversation is resumed), nor
  commands (they do not come back), nor a PowerShell session on another computer, whose text is never saved.
- Nothing is asked when saving is switched off, by the user or an administrator. Automatic upgrades and the CLI do not send
  `askUnsaved`.

The alert shows the question with **Replace and lose output**, **Keep trying** and **Keep older server**; the host's notice carries it
to a phone. Model: `replace-asks-unsaved`.

**Not covered:** a live upgrade asks only about shells that cannot move. If the host then falls back to a restart, the shells that were
to move get the short save of a stop.

## Stop paths through the announcement

- `--stop-local`, `tman stop-daemon`, the installer (`LocalServerDiscovery.Stop[All]`): `--immediately` / `--grace <s>`.
- The window's replace (`connection:replaceServer {when: idle|now, immediately?}`), always chosen in
  `ReplaceServerChoiceDialog` after the daemon's preview (`connection:replacePreview`): `now` is negotiated through
  `ShutdownNegotiation.WaitForGoAheadAsync` (grace); `idle` through `WaitUntilIdleAsync` (an `untilIdle` plan). The
  GUI backend's wait is resumed from the daemon's plan on the next connection (`ResumeUntilIdleAsync`); a broken
  bridge is never a go-ahead. `connection:cancelReplace` ends the wait and cancels the plan; `connection:replaceStarted`
  tells the window a waiting replace began. A host with no live terminal is replaced at once without asking.
- The connect-time question: its two replace answers (`when-idle`, `after-warning`) attach first and then run the
  replace above, so a connect never ends a serving daemon's work unannounced.
- `server.shutdown` itself.

Not covered: a plain `yes` to the connect-time question (headless `BEAGLE_AUTO_REPLACE_SERVER` uses it; the dialog
no longer sends it), and a daemon older than this feature for `now` (it has no `server.announceShutdown`; the
replacement goes ahead unwarned). A daemon without `server.shutdownPreview` is never sent an `untilIdle` announce (it
would read it as a 30 s replace): the preview and the when-idle wait are taken from its `process.listActivity` instead.

## Window

`shutdown-alerts.svelte.ts` keeps one alert per host (`sm:shutdown-pending|cancelled|proceeding`, all host-wide);
`ShutdownAlertBar.svelte` shows the terminals by state (name and cwd), a countdown — none for `untilIdle` — and
Replace now — stops N terminals / Drain, then replace / Keep older server (Cancel for a stop), or for a live
upgrade: Upgrade now — terminals keep running (or Upgrade now — restarts N terminals that cannot move) / Upgrade
when idle / Keep older server (`shutdown:announce`, `shutdown:cancel`, `shutdown:status` to the backend). It
raises no per-terminal attention.

**An alert is one daemon's plan, live, and goes when the plan ends — whichever way.** Plans live only in their daemon's
memory (nothing persists them), so a different daemon answering for the host proves the plan is over:
`connection:daemonRestarted`, `sm:retired`, an `sm:connected` stamped with another `daemonInstanceId` than the plan's
`instanceId`, and the daemon's own `shutdown:status` asked on every connect — "no plan" ends an alert held before the
question. Frames apply monotonically per plan id: proceeding never goes back to pending, an ended plan is never revived
by a late frame (the daemon also sends a plan's notices in order now: `OrderedNotifier`). Phase and buttons come from one
value (`alertPhase`): `choose` offers the three choices; `going` — proceeding, or an until-idle plan with nothing left to
wait for — shows progress only. A choice is sent through a live manager on the host; the backend refuses one addressed
by a retired or unknown manager instead of falling through to the local daemon (`ShutdownRelay`). While a host's daemon
holds a replace plan, this alert is its only banner: `ReplaceServersBar` says nothing about that host until it ends.

## Drain, replace, continue

An `untilIdle` replace is one flow in three phases, with the plan id carried through all of them.

- **Drain.** While the plan is pending the daemon refuses NEW work and nothing else. Each RPC method declares what it
  is where it is registered (`Register(method, RpcWork, handler)` — the flag is required, so there is no central list
  of methods or families, and a handler that later moves to a plugin declares its own); `DrainPolicyTests` pins the
  methods that create work and fails a registration named like it spawns, creates or starts something that is declared
  plumbing without a stated reason. New work today is `process.spawn`, `process.run`, `session.create`,
  `pane.split|newWindow|respawn`, `acp|ai.create`, and an `sm.connect` that would make a new manager
  (`RpcWork.NewSessionManager`; a reattach to an indexed one is plumbing). The refusal is JSON-RPC error
  `-32050` with `data {reason:"draining", planId, action, working, needsInput, daemonInstanceId}`; its message tells an
  in-terminal caller (tmux, bctl, MCP) to retry after the update — those are refused, never held, because holding
  them would keep their own terminal working and the drain would wait on itself. A request carrying
  `drainOverride: <planId>` (exactly the pending plan's) is started anyway. Running terminals continue untouched.
- **Replace.** The old daemon stops and the new one starts (`RemoteConnectionManagerBase`). Replace now during a drain
  proceeds the same plan (`server.announceShutdown {immediately:true}`).
- **Continue.** The backend starts each held spawn itself on the new daemon: it waits (90 s at most) for the session
  the spawn was typed in to be connected again there under the same session key, sends the same request through the
  normal spawn path, answers the block that asked (`process:spawned`), records the terminal on its desktop
  (`desktop_attachments`, kind `pty`), and tells every page `process:drainContinued` — a page that reloaded while it was
  held renders it in place the way restore renders a terminal it did not spawn. The page sends the block's place with
  every inline spawn (`placement {desktopId, ownerProcessId, executionId}`) for this. If the session never comes back,
  the block's own recovery (`session-manager-gone`, rebind and resend) is what is left. Terminals the replace stopped
  come back by the rule under "What comes back by itself": shells and agents' conversations do, a command stays ended
  with **Run again**. A held terminal carries
  the note "Started after the server update". One in a stopped terminal's place says how it came back: "Conversation
  continued after the server restarted", or "Started again from the beginning after the server restarted" for a shell or a
  command its starter asked to have run again.

**Where held work lives: the GUI backend** (`ReplaceFlows.Default`, process-wide beside the connection managers). Not
the page, which a reload ends; not the old daemon, which is the thing being replaced. Bounds: 32 per host, 128 in all,
4 h each (`drain-full` / `drain-expired` refusals), retried every 15 s while draining. A cancelled replace releases each
hold to start on the old daemon. A flow still draining or replacing when a DIFFERENT daemon instance answers for its host
(`ReplaceFlows.DaemonSeen`, fed by every place that learns the instance through `DaemonInstanceLedger`) continues: its
plan died with the old daemon however that went (this flow, the installer, `tman stop-daemon`, a crash), and the page's
"will be replaced once its terminals are idle" ends with the flow. A daemon older than the drain is held on the plan the GUI scheduled (`legacy`). A GUI
process restart loses held requests (their pages are gone too); the daemon's plan survives it and the wait resumes.

Wire to the window: `connection:replaceFlow` (a host's phase and counts), `process:drainHeld` / `process:drainReleased`
(one spawn, by correlation id), `connection:replaceFlows` (everything, read on load), `connection:drainStartNow
{heldId|heldCorrelationId}` ("Start now on the current server", one request). `replace-flows.svelte.ts` mirrors them;
`DrainHoldStrip.svelte` shows a held block ("Waiting for the server update on <host> — starts when N working terminals
finish", Start now on the current server / Replace now); the host row says "draining: N held, M working" and the
Inbox row names the phase.

## What comes back by itself

**A command never runs again by itself.** That holds after a server stop, a crash, an update and a restart of the
computer. Running a command twice can publish, delete or send something twice, and only its user knows whether it would.
The daemon decides (`Shutdown/ComesBack.cs`, the one owner of the rule); the window only carries it out:

| What the stop cut off | `back` | What happens |
|---|---|---|
| A terminal that only opened a shell (`bash -l`, `pwsh -NoLogo`) | `shell` | A new shell opens in the same folder. An agent that ran in it is resumed there |
| An agent whose conversation is known | `conversation` | That conversation is resumed. The recorded command line is not run again: it can hold the first prompt |
| An operation started with `--rerun` | `asked` | It runs again from the start, unless `--once` or the list of commands that never repeat forbids it |
| Any other command: a build, a test run, a lint, a script | `none` | It stays ended and shows **Run again**. It runs only when the user presses that |
| An agent whose conversation is not known | `none` | It stays ended. `why` is `conversation-unknown` |

A script that starts an agent (`./review.sh`) is a command, also while the agent runs in it: it does not come back.

**After the first update from a version before this rule**, plain shells recorded by the older server show **Run again**
once instead of opening by themselves. The older record does not say that the command was only a shell. The next update
opens them as described above.

How it works (`Shutdown/ShutdownLedger.cs`):

- **Recorded at the announcement.** The daemon that is going records every live terminal with its activity state AT THE
  ANNOUNCEMENT - before the note makes an agent park - in `<data dir>/shutdown-ledger.json` (per instance; bounded, 512
  records, 24h; temp + rename; deleted once the last record is taken). A terminal that appears while the plan is pending
  is recorded when first seen. When the plan proceeds, a recorded terminal that is no longer live is dropped: it ended
  during the wait, and a stopped thing never comes back. A cancelled plan drops its records and tells each agent that was
  working to carry on. A stop with no plan (`server.shutdown {immediately}`) records at its final step.
- **What ended by itself is no lost work.** The same replies carry `ended: { <old id>: { exitCode } }` for what the event
  log saw end on its own, under this daemon or one before it. The window takes that as an exit: code 0 goes, a failure
  says how it ended until it has been seen. What the log does not know stays as it was.
- **Decided by the next daemon.** Restore's `sm.reconcile` / `sm.listProcesses` (with `resumeFor`) answers
  `continuable: { <old id>: { restart, continue, why, cut, action, ready, cwd, back } }` beside `resumable`, for records
  stamped with another daemon's instance id. `restart`: on (`BEAGLE_AUTO_RESTART`, default on) and something that comes
  back (`back` is not `none`). When it is false, `why` says which: `not-run-again` (a command), `conversation-unknown`,
  `run-once`, `not-rerunnable`, `ends-with-parent` or `auto-restart-off`. A decision without `back` comes from an older
  server; the window then does nothing by itself and offers the button. `continue`: an agent that was
  not idle at the announcement - working, waiting on the user, or unknown (a stray "continue" at an idle prompt costs
  little; a stranded agent is what this exists to end).
- **Back where the work was.** Each record keeps the directory its work was in at the cut (`WorkCwd`, decided by
  the daemon): a terminal spawned as an agent (`claude -c`) where it started; a shell with an agent inside where that
  agent runs; anything else where it is now (its shell's OSC 7, else its foreground program's directory, else its own).
  A spawn naming `continueOf` starts there whatever `cwd` the window sends - the window only knows where the terminal
  was first STARTED, and `claude --continue` / `agy --continue` pick the newest conversation of the directory they start
  in. A directory that no longer exists falls back to the window's `cwd`. `cwd` on `continuable` spares the user the
  "Restart in..." question when the window recorded no start directory.
- **A re-run is asked for, never assumed.** `process.spawn {rerun: true}` (`bctl op start --rerun`, run_command `rerun`)
  asks. `bctl serve run` and `serve_run` ask for servers only (a serve-like entry or the static server), not for the
  other scripts on the same list. `once: true` (`--once`) wins over it, and so do command lines matching `RerunPolicy`
  (`git push`, `gh pr merge`, `kubectl apply`, `terraform apply`, `docker push` and the like, any word that starts with
  `deploy` or `publish`, plus `BEAGLE_NO_RERUN`, `;`-separated). **This reads the command line only.** A script with another
  name that publishes something is not recognised, so ask for a re-run only of what is safe to run twice.
- **Both still hold after Run again.** The record keeps `--once`, `--end-with-parent`, `--rerun` and `--report-to` for the
  run the user starts.
- **Only a window, the server itself, or the same command takes a record.** Any other spawn that names `continueOf` starts
  as a new terminal, and the record stays.
- **Never beside itself.** A server that dies after it wrote its records can leave the terminals running in the terminal
  host. The next server drops the records of the ones it takes over. While one has not answered, its operation is `pending`:
  nothing is started and nothing is said to be cut off.
- **Carried out by the window.** A `daemon-restarted` casualty whose record says `restart` is brought back through the
  reporter's own restart / resume (the same path as the tombstone's button), with `continueOf: <old id>` on the spawn.
  The daemon takes the record (once - a second spawn naming it finds nothing) and, for `continue`, arms auto-continue
  (`AutoContinue.cs`): it types "BeagleTerm's session server was replaced by a newer build and is back. Continue what
  you were doing." once the agent is idle at its prompt, never over the user's draft, and stands down on anyone's input
  (`BEAGLE_AUTO_CONTINUE=off` switches the typing off). A restart that is refused keeps the tombstone, which then says an
  automatic restart was tried.
- **Every desktop, not the one on screen.** A restart's spawn is sent by the store the moment its block is made
  (`spawnInlineNow`), at a provisional size the terminal corrects when it is first shown: it used to wait for the block
  to have a box to measure, so a terminal on a desktop nobody looked at came back only when that desktop was opened, and
  one never opened never came back. A **detached** desktop is not a tab, so restore never verified its terminals; when a
  tab brings its host up on a daemon other than the one its records name, `detached-restart.ts` connects the owner's
  session under its own key, asks the same `continuable`, restarts what it says, and moves the desktop's record to the
  new process (a reattach then attaches to it). A host no tab connects to is not woken; its records wait for a reattach.
- **Ready means the live state.** The cut leaves a resumed conversation's last turn open by definition, so readiness is
  read from the terminal. First the agent's own word: Claude Code's `SessionStart` hook (source `resume`) reports idle
  through `bctl activity hook session-start`, and held for `AutoContinue.Settle` that is ready, however its footer
  repaints (`AgentLifecycle`: a lifecycle report holds until the next hook). Without one: settled idle at its prompt. Its busy marker before it was ever at its prompt is the agent
  coming up (a resumed Claude draws "esc to interrupt" while it loads and runs its start-up hooks) and is waited
  through; only busy AFTER it was at its prompt is a turn of its own, which stands it down. Bounded: after
  `AutoContinue.ArmWait` (5 min) it gives up and logs what the screen last said.
- **Logged.** `shutdownLedger:` lines say what was recorded, dropped and taken; `autoContinue:` lines say what was armed,
  typed or skipped, and why. Ten minutes after start the daemon logs every record nothing has taken, with why
  (`ReportUntaken`), and a record that expires unclaimed is logged the same way.

Beyond terminals, the same ledger and the same rule cover the rest of what a replace cuts off. The departing daemon
records it beside the terminals (`IShutdownHost.OtherWork`); the next daemon decides; each item is taken once and
logged with its reason. `BEAGLE_AUTO_RESTART=off` stops all of it.

- **Operations** (`bctl op start`, `run_command`) stay ended. The next daemon answers for the old id with the end state
  `cut-off`: `exitCode` null, an outcome of `unknown` with cause `cut-off-not-run-again`, `cutOff {action, why, at}` and a
  `note` that says how to start it again. It is neither a failed result nor an infrastructure alert. `operation.finished`
  is sent for it. `bctl op wait` and `op start --wait` print what happened and exit 122. A `--report-to` parent gets
  `[op <id> cut off]` in its mailbox; if the stop cut the parent off too, the message waits until it is back. It is kept
  in memory, so another stop before that loses it.
- **Operations that are not settled** (about to run again, or in a terminal that has not answered) answer with the state
  `pending`, `done: false` and a `note`. A wait goes on with the run that follows. After ten minutes
  nobody waits for nothing: one left to a window that has not opened becomes `cut-off` (`why: no-window`; the window can
  still start it later), and so does one whose tile was closed (`not-run-again`), or that may be in a terminal nobody could
  look at (`not-reached`: it may still run). None of them is started by a later server. One known to run is waited for.
- **Operations started with `rerun`** that no desktop shows are run again by the daemon itself
  (`Shutdown/OperationRelaunch.cs`): the spawn as it was asked (command, args, template, cwd, env without the parent's
  report-to, secret NAMES - resolved again), through its own `process.spawn` with `continueOf`, so every spawn check
  applies again. Not re-run: `--once`, the `RerunPolicy` patterns, one that ended with its (gone) parent, or one a
  desktop records (that window runs it again - never both; desktops that cannot be read re-run nothing). The new run's
  record says `attempt` / `restartedFrom` / `note: "restarted after server replace (attempt N)"` on `op get`,
  `op wait` and `operation_get`, and the ids of every earlier run redirect to it (`OperationStore.Redirect`), so a waiter
  on the old id gets the new run's result.
- **Waits follow the daemon.** `bctl op wait` / `op start --wait` / `operation_wait` reconnect across the replace (bounded,
  3 min) and ask again under the same id (`op_wait.go`). The answer is `cut-off`, or the new run's result.
- **PowerShell tab commands** (`sm.exec`) still running at the stop never run again by themselves. The block says it was
  cut off, and its own **Rerun** button is the user's to press.
- **Agent chats.** `/acp` chats are recorded with their turn state and conversation id. A recovered chat
  whose verdict says `continue` (it was mid-turn or waiting on the user) resumes by itself through the chat's Resume,
  and the create that resumes the conversation takes the record and sends the continuation as its first prompt
  (`ChatContinuation`, `*.created {continued}`). A chat that was done stays recovered until the user acts. `/claude`
  (a pipes process) gets the same: the restart names the old process (`continueOf`) and `process:spawned` carries
  `continue.text`, which the chat sends once.
- **Only a proven resume is continued.** The continuation goes only to a conversation the agent took back: ACP after
  `session/load` answered (`AcpService.ContextRestoredOf`; `acp.created {contextRestored}` says which — `false` is a
  fresh session in place of the one asked for, and the chat says so above its first message), `/claude` once the CLI
  resumed with `--resume` is up (it answered `initialize`, or sent its init; a CLI that refuses the id exits first and the chat starts
  fresh with the same notice). A fresh conversation told to "continue what you were doing" has nothing to continue
  and invents something. The record is taken either way. The user's setting (Settings > Shell > Agent chats >
  "Continue after an upgrade", `settings.agents.autoContinue`) is a fact on the restart, `autoContinue: false` on
  `acp.create` / `process.spawn`: the record is still taken and the chat still resumed (a claude in a shell is still
  typed back), but nothing is sent or typed to continue it.
- **Claude inside a shell tile.** A Claude the user started at a bash prompt has no resume record of its own. At the
  announcement the daemon finds it under the shell and its conversation - the one its hook reported (Linux
  only), else the id in its argv, else the newest conversation of the directory it runs in, unless another Claude runs
  there (`Shutdown/ShellAgentResume.cs`) - and records `claude … --resume <id>`. The
  next daemon types that into the restarted shell once it is at its prompt, then continues it as any agent. It types
  only on proof that the shell itself is at its prompt (`ShellPromptProbe`): never into a question its start-up files ask (a
  key's passphrase, a `[Y/n]`), and not where it can't tell. On Linux the kernel says whether the shell itself is in
  front and edits a command line, and the line it drew must be a prompt of a common shape or carry the shell's own mark
  (`OSC 133;A`). On Windows and macOS there is no such answer from the kernel: only the prompt's shape (or that mark) is
  judged, so a question that looks just like a common prompt is not told apart there. A themed prompt without the
  `OSC 133;A` mark always needs the **Resume now** press, on every system. Until the prompt is proven the daemon holds the
  line, and after 10 seconds a note on the terminal says that Claude was not resumed, why, and the command, with
  **Resume now** to type it at once. A held line goes on to the next daemon; a shell that ends first leaves the note with
  the command. The logs name the agent and the conversation id, never the command: it can hold the user's own words.
  Nothing found: the shell comes back as a shell, and the log says why (`no-claude-process`, `no-conversation-found`, `another-claude-here`, ...).

## CLI / MCP

`bctl shutdown status|announce|cancel`; MCP `shutdown_status`, `shutdown_announce`, `shutdown_cancel`.
Agent guidance is in the beagleterm-operations skill.
