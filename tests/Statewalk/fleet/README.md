# Model-based state tests for the fleet manager (statewalk)

Small models of two fleet lifecycles, checked and driven by statewalk (a private .NET tool for now). Each
model names the states a client can tell apart, the actions between them, the refusals and their codes.
statewalk proves the model sound (its own search, and TLC as a second opinion), generates a scenario per
transition, per pair of transitions and per reachable world with refusals to probe, and runs them against
the daemon's own fleet handlers built from this checkout, comparing state and data after every step.

```
tests/Statewalk/fleet/run.sh              # every model; output in .statewalk/fleet/<model>/ (run.txt, junit.xml, coverage.json)
tests/Statewalk/fleet/run.sh --tlc lease  # one model, with TLC (docker; the container is --rm, --network none, labelled)
```

Exit 0 pass, 1 a failure, 2 a model or scenario error, 3 a driver or tool fault, 4 not run (no statewalk,
no dotnet, or the driver did not build). Without statewalk it exits 4, so it is not part of `tman gate` or CI.

| model | what it holds the daemon to |
|---|---|
| `lease.kdl` | a lease on runner-a (kind e2e, capacity 1): held at once or queued behind the holder; renewed; ended by its holder (`released`), by the user from the window (`released-by-user`), by its holder's exit (`holder-exited`) or by nobody renewing it within the TTL (`expired`); the waiter gets runner-a when the holder's lease ends, however it ends; runner-a's held list always counts the held leases. Refused: `not-found` for an ended lease, `not-yours` for another terminal, `no-identity` for a window acting as a holder |
| `overuse.kdl` | an over-use incident: told the agent; its answers (finishing, fixed-future, restarting, killed, needs-user); the user asked only for needs-user, no reply in 5 minutes, killed but still over 5 minutes later, or severe (at once, with or without an agent); watched without asking when nobody can be told; the user's Kill / Let it finish; ended. Refused: `no-incident` for an id nothing issued, `no-question` for an answer with no open question |

## The driver

`Fleet.Statewalk.Driver` speaks statewalk's driver protocol v1 itself (no Statewalk.DriverKit, so the repo
needs nothing from outside nuget.org). It is a **test host**: it runs the daemon's own `FleetRpcHandler`,
`FleetLeaseTable` and `FleetOveruse` in its own process and sends them the JSON-RPC requests
`beaglectl fleet …` and the MCP tools send. That is what makes the clock movable: a lease's 2-minute TTL
and the over-use check's 60-second debounce and 5-minute escalation run on a `FakeTimeProvider`, and a
run's 800 scenarios take seconds. A daemon process has no test clock a client can move.

- Isolation: every reset is a fresh handler, table, clock and temp directory; the process sets
  `BEAGLETERM_INSTANCE=statewalk`, its own `BEAGLE_SERVER_LOG`, and a `BEAGLE_PATHS_FILE` that does not
  exist. It opens no socket, so it cannot reach a running daemon, the user's desktops or any machine.
- Identity: each terminal is a process id with a token minted by `ProcessTokens`, exactly as the daemon
  mints one per terminal; the window is a connection that declares `window: true`.
- The fleet's machines are a fake tman (`OveruseDriver.Snapshot`): runner-a with one run whose tree burns
  the cores and holds the memory the scenario sets, polled every 15 s of test time.
- Environment actions are the one place it reaches past the RPC surface: the clock, a terminal exiting
  (`FleetRpcHandler.OnProcessGone`), the fake tman's readings, and the user's answer to the over-use
  question (`FleetOveruse.TryAnswer`, the callback the surfaces' daemon-question registry routes a window's
  answer to).
- Observed: `fleet.status` and the `fleet.released` event's `why` for a lease; the run's `overuse` mark
  (`FleetOveruse.Annotate`, which is what marks `fleet.allocation`'s runs) and the `ended` event for an
  incident.

`FleetAllocations.UseOveruse` is the one product seam it needs: it wires an over-use check built on another
host so that `fleet.overuseReply` reaches it; `StartOveruseCheck` uses it too.

## Known disagreement (a product finding, not fixed here)

`overuse.kdl` follows the documented policy, and 18 of its scenarios fail on one point: **an answer to an
incident nobody was told about never reaches the user.** For a watched incident (no agent to tell),
`fleet.overuseReply` with `needs-user` is accepted, the stage turns `replied`, and the user is never asked;
`killed` followed by 5 minutes of the run still over is not escalated either. `FleetOveruse.EscalationOf`
returns before it reads the reply when the episode has no agent. Shortest paths:

```
reset → detectOrphan → replyNeedsUser          expected Asked (escalated needs-user), observed Replied
reset → detectOrphan → replyKilled → fiveMinutes   expected Asked (escalated not-killed), observed RepliedKilled
```

Either the reply should escalate as it does for a told agent, or an incident nobody was sent should refuse
replies (`no-incident`); accepting it and dropping it is neither. The failures stay until the product
decides, so the run exits 1.

## Not covered

`beaglectl`'s own argument handling and the window relay (a lease or reply forwarded from another host's
daemon); a kind target over several resources and capacity above 1; FIFO among more than one waiter (an
ordering rule over many leases, which stays a unit test); the `whileConnected` tie of a waiting lease;
leases restored after the owner's restart; reservations (`fleet reserve` is a tman hold; tman's own
statewalk pilot models holds); a raised booking (offered only where tman cannot measure the host's load),
a busy agent's mailbox and nudge, an agent on another host, nested runs and unattributed load.
