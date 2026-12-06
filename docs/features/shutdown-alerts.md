# Shutdown alerts

Stopping or replacing a session server ends every terminal on that host, including agents mid-task. Before it
does, the daemon warns everything under it, and the user, and waits up to a deadline.

**The daemon owns the decision.** `ShutdownPlanner` (`src/BeagleTerm.SessionServer/Shutdown/`) holds one plan per
daemon: an action (`stop`, or `replace` which only announces and is released to the replacer), a reason, a deadline,
and `whenIdle`. The window and the CLI only render it and pass facts.

## Wire

| RPC | Who | Does |
|---|---|---|
| `server.announceShutdown {action, reason, graceSeconds, whenIdle, untilIdle, immediately, replaceWith}` | window / operator | start a plan, or join the one in force (switch it to `whenIdle` or `untilIdle`, or `immediately` proceed). Reply: `{pending, proceeding, id, state, deadline, remainingMs, whenIdle, untilIdle, working, needsInput, terminals, plan}` |
| `server.shutdownPreview` | anyone authenticated | the dry run, asked BEFORE a replace: `{total, working, needsInput, idle, other, quiet, graceSeconds, terminals: [{processId, paneId, name, state, cwd}], plan?}`. Announces nothing |
| `server.cancelShutdown {id?, reason?}` | window / operator | cancel a pending plan. `{cancelled, reason: none-pending \| other-plan \| proceeding}` |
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
Replace now — stops N terminals / Replace when idle / Keep older server (Cancel for a stop)
(`shutdown:announce`, `shutdown:cancel`, `shutdown:status` to the backend). It raises no per-terminal attention.

## CLI / MCP

`beaglectl shutdown status|announce|cancel`; MCP `shutdown_status`, `shutdown_announce`, `shutdown_cancel`.
Agent guidance is in the beagleterm-operations skill.
