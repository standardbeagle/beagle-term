---
name: beagleterm-fleet
description: Take turns on shared machines with other agents - bctl fleet lease waits for a machine (by name or kind), holds it while your terminal lives and releases it when your command exits; fleet status shows who holds what; fleet top shows what every machine's tman runs and fleet reserve books capacity before heavy work; fleet prio lets other work go first; fleet stats shows builds, tests and CI per host per day; also the fleet_lease, fleet_renew, fleet_release, fleet_status, fleet_allocation, fleet_stats, fleet_reserve, fleet_unreserve, fleet_cancel, fleet_prio and fleet_overuse_reply MCP tools; bctl provenance says who started any run. Use when you are about to run E2E, a build or anything heavy on a shared machine, when a shared box seems busy or broken by someone else's run, when your run waits on a false bottleneck or BeagleTerm asks you to scale back, or to answer its message that your run uses more than it booked.
---

# Fleet leases

Some machines are shared by every agent: two runs of the Windows E2E suite on one box break each
other. A lease is a turn. BeagleTerm keeps one table of them in one session server: the fleet's hub
(the machine `machines.kdl` marks `role "hub"`), else the one beside the window. On the hub your
request needs no window at all; from any other host it goes through the window, so every host sees
the same queue. The user sees the leases in the window's dock and can release one.

A lease belongs to YOUR terminal, proven by its token. It ends when you release it, when your
terminal exits, or when nobody renews it (2 minutes while waiting; `--hold` once held). Nobody else
can release it, and you cannot release anyone else's: ask the user if one looks abandoned.

## Run something holding a machine (preferred)

    bctl fleet lease e2e-windows --reason "e2e: fleet-leases branch" -- ssh e2e-win-1 'tman e2e'
    bctl fleet lease e2e-win-2 -- ./run-on.sh

Waits its turn (first come, first served; a kind takes the first free machine of that kind), runs
the command with `BEAGLE_FLEET_RESOURCE` (the machine it got) and `BEAGLE_FLEET_LEASE` set, renews
every 30 seconds, releases when the command exits, and exits with the command's status. Use
`$BEAGLE_FLEET_RESOURCE` in the command when you leased by kind. `--wait 10m` bounds the wait
(default 30m; exit 124 when it runs out, and your place is given up); `--wait 0` fails at once when
nothing is free.

## Hold one across several commands

    bctl fleet lease e2e-windows --hold 45m     # prints the machine, and the lease id on stderr
    bctl fleet renew <lease-id>                  # before the hold runs out
    bctl fleet release <lease-id>                # as soon as you are done

Without `--`, the lease is printed and kept for `--hold` (default 30m). Renew it before then, and
release it the moment you finish: others are waiting.

Release BY ID. Your terminal is shared: every subagent of your session runs in it under the same
token, so its leases may be other agents' too. A bare `bctl fleet release` ends the terminal's
lease only when it holds exactly one; with several it is refused, releases nothing, and lists them
(id, machine, reason) so you can name yours. `--all` ends every one of them - only when you know
they are all yours.

## See who has what

    bctl fleet status
    bctl fleet status --json

After the leases, `fleet status` lists every fleet machine with its free disk (the filesystem holding
its home: `675 MB free of 467.9 GB on / [error]`, `unknown` where it could not be read) and the
daemon's warnings (`error runner-a disk: / 675 MB free (0.1%)`). A machine under the floor (under
10% or 20 GB free is a warning, under 3% or 5 GB an error) is no place for a build: pick another or
free space first. `--json` is the lease table only; the disk figures are in `fleet top --json` /
`fleet_allocation` (`machines[].volumes`, `machines[].alerts`).

## Machines

    bctl fleet resources list
    bctl fleet resources add e2e-win-1 --kind e2e-windows
    bctl fleet resources remove e2e-win-1

Only add or remove machines when the user asks.

## MCP tools

`fleet_lease` (target, reason, wait_seconds up to 600, hold_minutes; returns the held lease, or the
queued one with its `lease_id` - call `fleet_lease` again with it within 2 minutes to keep your
place), `fleet_renew`, `fleet_release` and `fleet_status`. An MCP lease is held for hold_minutes;
renew it or release it. Pass `fleet_release` the `lease_id` you got: without one it ends the
terminal's only lease and is refused when there are several; `all: true` ends every one.

## What every machine is running: allocation

Each machine's `tman` books its cores, memory and slots. BeagleTerm reads every machine in the
fleet inventory and shows one picture: the machines and their queues, every run and hold, who owns
it, and the agents tree. Look before starting heavy work:

    bctl fleet top             # table; --watch to follow it, --json for the snapshot

Its DISK column is each machine's free disk with the daemon's level (`[warning]`, `[error]`), and
the daemon's alerts follow the machine table.

An agent terminal (claude, codex, ...) started in BeagleTerm by an agent or a command waits for a
slot in its host's `agents` queue before the program starts; the tile says it is waiting and the
user can cancel it. One the user starts from the window starts at once; its slot is still counted.
Commands started with `bctl op start` run under `tman run` where the host has tman.

Book capacity for this terminal before something heavy that tman does not run for you:

    bctl fleet reserve --kind build --cores 4 --mem 4G --wait --timeout 10m
    bctl fleet unreserve        # all of this terminal's reservations, or one by id

A reservation ends on `bctl fleet unreserve`, when this terminal exits, or when the user
cancels it from the window. `bctl fleet cancel <id>` ends an allocation this terminal (or its
agent session) owns; another agent's is refused - only the user may cancel anyone's.

MCP tools: `fleet_allocation` (the snapshot), `fleet_reserve` (kind, machine, cores, mem_mb, slots,
wait_seconds), `fleet_unreserve`, `fleet_cancel` and `fleet_overuse_reply` (incident, action, note).

Subagents: with `BEAGLE_FLEET_SUBAGENTS=1` set, the beagleterm plugin's hooks take a subagent slot
before each Agent/Task call and give it back when the subagent stops. Off by default.

## The queue: false bottlenecks, start now, priority

tman 0.24 measures the room each machine really has. A waiter that fits that room but still waits on
bookings is a **false bottleneck**: `fleet_allocation` marks it `bottleneck: "false"` (with
`measuredSince`), `bottleneck: "shortage"` when the room is really not there; each waiter also has its
`priority` (-9..9), `estimatedStartAt` and `predictedWallSeconds`, and a machine its `trustMode` (tman's
"trust real use" switch: `on`, `observe`, `off` - the user's to change). The window shows the same in the
Fleet panel's Queue, by project.

    bctl fleet prio <run-id> -3             # let others go before one waiting run of yours (each step = 5 min in line)
    bctl fleet prio --project my-repo -2    # yield your own project: its waiting runs, and its future runs

Starting a waiting run past the line is the user's alone (Start now in the Fleet panel). If yours waits on a
false bottleneck and matters now, tell them in one line which run and why; it keeps its place meanwhile. tman
still checks the real free memory and cores, and `waitingOn` says what a started run waits on. You may only LOWER one of your own runs or your
OWN project (the one your terminal, or a run of yours, is in): never above what the project or any of its
waiting runs has now, so 0 is refused (`not-lower`) for a project the user set to -5, and 3 for a run at 0. When that cannot be read
the answer is `priority-unknown` and nothing changes. Raising a run or a project, another project
(`not-your-project`) or another agent's run is the user's (tell them; the Fleet panel has the buttons). When a review job some fleets run posts that a machine is short (`state-review-shortage-<host>`),
scale back: lower your project (`bctl fleet prio --project <repo> -3`), cancel what can wait, or move it to
another host (`fleet-run --host`). MCP: `fleet_prio`
(allocation_id or project, priority).

## When BeagleTerm says your run uses more than it booked

Using more than you booked is recorded and shown in the Fleet panel; it is not by itself a reason to
message you. The fleet's over-use check messages the agent that started a run (found by its labels, or traced
by provenance even across `ssh`) when the excess harms something: other work has been kept waiting by it for 5
minutes, the machine has been slowed for 2 minutes, or it is about to run out of memory. The message says
which, with the numbers, an incident id (`ov-…`), booked against used, and the options. Decide, act, and answer —
the user is asked only if you do not answer in 5 minutes, ask for them, or the machine is still running out of
memory a minute later:

```
bctl fleet overuse reply ov-0123456789ab --action finishing --note "2 min left, next run uses fleet-run --cores 8"
```

| action | means | the user is asked? |
|---|---|---|
| `killed` | you ended it (`tman kill <id>` on the machine, or `bctl fleet cancel <id> --machine m`) | only if it is still running 5 min later |
| `finishing` | it is nearly done; let it end | no (unless severe) |
| `fixed-future` | future runs book what they need / cap their tools | no (unless severe) |
| `restarting` | you killed it and re-run it fixed | no (unless severe) |
| `needs-user` | the user should decide | yes, now |

Restarting pays when most of the run is still ahead; a run near its end is cheaper to let finish and fix
for next time. MCP: `fleet_overuse_reply {incident, action, note}`.

**"Your lease on … looks stuck"** (incident `sl-…`): the command holding your lease has used no CPU and read or written nothing for
half an hour or more, and no run of yours is active. Look at it: if it hangs, stop it (the lease ends with it) and run it again
with a time limit (`timeout 2h …`, `ssh -o ServerAliveInterval=15`). If it is fine, answer with `--action finishing --note "why"`.
Nothing is stopped for you; the user is asked only when somebody has waited 15 minutes for the machine without an answer from you.

## Whose run is this: provenance

Every run and hold in `fleet top` and the Fleet panel says who started it ("started by <project> ·
<agent> %N"). To ask about one run or process:

    bctl provenance buildhost3 8fa04d6258edba86     # a tman run id (or a unique 6+ prefix)
    bctl provenance buildhost3 41234 --json         # a pid on that machine
    bctl provenance . 41234                     # a pid on this machine

It answers the terminal (host, process id, pane, agent, project, desktop), the host key to message it
by (`bctl msg send <hostKey>/<processId> ...`), how it was found and the chain of steps:

- `label` - the run's own labels. Every BeagleTerm terminal sets `TMAN_LABELS=origin=<host>/<processId>`
  (and `BEAGLE_ORIGIN`), so a `tman run` or `fleet-run` from a terminal is labelled with no effort;
- `ancestry` - the process's inherited environment on its host (`BEAGLE_ORIGIN`, `BEAGLE_PROCESS_ID`);
- `ssh-socket` - it arrived over ssh (`ssh buildhost3 'tman run ...'`, which carries no environment): its
  `SSH_CLIENT` names the client's address and port, and the BeagleTerm host owning that connection
  finds its ssh client and that client's terminal. ssh inside ssh is followed hop by hop;
- `unknown` - none of these, with the chain read so far.

MCP: `provenance_of` (host, pid or run_id). Still prefer `fleet-run`: it books the run; provenance
only says whose it was.

## Builds, tests and CI: now and over time

`bctl fleet top` (and the dock's FLEET section) shows each host's builds, tests and CI right now:
what is running by group (build, test, CI, other), what is waiting and for how long. A run that has
waited longer than the threshold (15 minutes by default) is marked `stalled` - the machine is full; pick
another one (`fleet-run --host`) rather than queue behind it.

BeagleTerm also keeps the history: every machine's finished tman runs, rolled up per hour and kept for
400 days. Ask it whether the fleet is taking on work faster:

    bctl fleet stats                 # last 14 days: per day and per host
    bctl fleet stats --days 30 --json

Per day: runs by kind, failures, cpu-hours, booked core-hours, median and p90 queue wait, and
utilisation (the cpu tman's runs used, of the host's cores; today's holds those under way). Above them,
`Busy now` is each whole machine, Windows and WSL together: that, not utilisation, says whether there is room. The trend line compares the recent complete
days with the ones before: more work done without clearly longer waits is more efficient. MCP:
`fleet_stats` (days).

## Use only what you book

A booking is a limit, not a ticket: `fleet-run --cores N`, a reservation (`fleet_reserve`,
`bctl fleet reserve`) and a lease all promise the machine's other users that you will stay
inside them. Most tools take every core they see unless told otherwise. `fleet-run` exports
`FLEET_RUN_CORES`; cap the tool to it: `dotnet build -m:$FLEET_RUN_CORES` (and
`DOTNET_PROCESSOR_COUNT`; each C# compiler still runs past that, so give it a share through
`CscEnvironment` as BeagleTerm's `scripts/fleet-cores.props` does), xunit `maxParallelThreads`, `vitest --maxWorkers=$FLEET_RUN_CORES`,
`jest -w $FLEET_RUN_CORES` (a `maxWorkers` in the project's jest or vitest config, such as `'100%'`,
overrides the environment: change it there or pass the flag),
`cargo -j`, `go -p`, `make -j`. `fleet-caps <checkout>` lists every setting in a project that
sizes its workers by the machine instead (file:line, why, the fix) and `--fix` caps the mechanical
ones; an over-use note lists what it found in your run's project.

BeagleTerm measures every tman run; a `tman run` nested in yours (the tman shims make one for each
`go`/`dotnet`) counts as part of your booking, never as a run of its own. When one keeps well over its booking (more than 1.5x the booked cores and at least two more, or 1.25x its
memory) AND that harms other work (above), the terminal that started it gets a
message from "BeagleTerm fleet": typed into your prompt when you are idle, otherwise in your mailbox
(`bctl msg recv`) with a one-line nudge when your turn ends. It names the machine, the run, the
booked and measured cores. When you get it:

1. Stop the run (`bctl fleet cancel <run-id> --machine <machine>`, or end the command).
2. Start it again capped to `$FLEET_RUN_CORES`, or re-run it with a larger `fleet-run --cores`.
3. Do not start more heavy runs until it is fixed.

If the run stays over, the user is asked whether to cancel it, and their answer is final.

## When it refuses

- *force-required* / *not yours*: the allocation belongs to another terminal or agent (or you tried to
  raise a project); leave it, or ask the user.
- *not waiting*: the run started or ended before your prio landed.
- *no-tman*: that machine has no tman, so there is nothing to reserve there.

- *not a BeagleTerm terminal*: run it inside the terminal that will hold the lease.
- *no window is attached* / *did not answer in time*: you are on a host that is not the lease table's
  home, and it reaches the table through the BeagleTerm window. A waiting `fleet lease` and its final
  release ride out a short gap by themselves (until `--wait`); if the command still fails, the window
  is gone: tell the user, do not loop on it. On the hub this does not happen.
- *No such lease*: it expired (nobody renewed it), or the table's session server lost it. Leases are
  kept across that server's restart, so this is rare. `fleet lease -- cmd` takes the machine again by
  name and says so.
- Killing a waiting `fleet lease` gives its place in line up within about half a minute.
