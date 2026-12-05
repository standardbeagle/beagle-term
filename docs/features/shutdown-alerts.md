# Shutdown alerts

Stopping or replacing a session server ends every terminal on that host, including agents mid-task. Before it
does, the daemon warns everything under it, and the user, and waits up to a deadline.

**The daemon owns the decision.** `ShutdownPlanner` (`src/BeagleTerm.SessionServer/Shutdown/`) holds one plan per
daemon: an action (`stop`, or `replace` which only announces and is released to the replacer), a reason, a deadline,
and `whenIdle`. The window and the CLI only render it and pass facts.

## Wire

| RPC | Who | Does |
|---|---|---|
| `server.announceShutdown {action, reason, graceSeconds, whenIdle, immediately, replaceWith}` | window / operator | start a plan, or join the one in force (switch it to `whenIdle`, or `immediately` proceed). Reply: `{pending, proceeding, id, state, deadline, remainingMs, whenIdle, working, terminals, plan}` |
| `server.cancelShutdown {id?, reason?}` | window / operator | cancel a pending plan. `{cancelled, reason: none-pending \| other-plan \| proceeding}` |
| `server.shutdownStatus` | anyone authenticated | `{pending, proceeding, plan\|null}`; `health.shutdown` carries the short flag |
| `server.shutdown {reason, immediately, graceSeconds, whenIdle}` | window / operator | the existing stop; now announces first when terminals are running, `immediately` keeps the old behaviour |

Events (and notifications to every client): `server.shutdownPending`, `server.shutdownCancelled`,
`server.shutdownProceeding`. Starting a plan also puts ONE mailbox note from `beagleterm` in every live terminal
(a terminal that appears later is told on the next tick, once). Readiness per terminal is the activity state:
`working`, `needs-input`, `idle`. A plan proceeds at the deadline, or, with `whenIdle`, when nothing is working.

A terminal's agent cannot announce or cancel: a request carrying a process token, or from a connection that ever
presented one, is refused (`terminal-refused`; AGENTS.md security 6).

## Stop paths through the announcement

- `--stop-local`, `tman stop-daemon`, the installer (`LocalServerDiscovery.Stop[All]`): `--immediately` / `--grace <s>`.
- The window's "Replace now" (`connection:replaceServer {immediately}`): negotiated through `ShutdownNegotiation`.
- `server.shutdown` itself.

Not covered: a version-mismatch replacement at connect time (no attached bridge to ask), and a daemon older than this
feature (it has no `server.announceShutdown`; the replacement goes ahead unwarned).

## Window

`shutdown-alerts.svelte.ts` keeps one alert per host (`sm:shutdown-pending|cancelled|proceeding`, all host-wide);
`ShutdownAlertBar.svelte` shows the terminals by state, a countdown and Replace now / Replace when all idle / Cancel
(`shutdown:announce`, `shutdown:cancel`, `shutdown:status` to the backend). It raises no per-terminal attention.

## CLI / MCP

`beaglectl shutdown status|announce|cancel`; MCP `shutdown_status`, `shutdown_announce`, `shutdown_cancel`.
Agent guidance is in the beagleterm-operations skill.
