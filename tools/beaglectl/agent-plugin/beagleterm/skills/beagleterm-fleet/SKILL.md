---
name: beagleterm-fleet
description: Take turns on shared machines with other agents - beaglectl fleet lease waits for a named machine or the first free one of a kind (the Windows E2E boxes, a mac), holds it while your terminal lives and releases it when your command exits; fleet status shows who holds what and who is waiting; also the fleet_lease, fleet_renew, fleet_release and fleet_status MCP tools. Use when you are about to run E2E or anything else on a machine other agents also use, before touching basebox-win or basebox2-win, or when a shared box seems busy or broken by someone else's run.
---

# Fleet leases

Some machines are shared by every agent: two runs of the Windows E2E suite on one box break each
other. A lease is a turn. BeagleTerm keeps one table of them in the session server beside the
window; from a WSL or SSH terminal your request goes through the window, so every host sees the same
queue. The user sees the leases in the window's dock and can release one.

A lease belongs to YOUR terminal, proven by its token. It ends when you release it, when your
terminal exits, or when nobody renews it (2 minutes while waiting; `--hold` once held). Nobody else
can release it, and you cannot release anyone else's: ask the user if one looks abandoned.

Linux build runners are booked by `fleet-run`; do not lease them here.

## Run something holding a machine (preferred)

    beaglectl fleet lease e2e-windows --reason "e2e: fleet-leases branch" -- ssh basebox-win 'tman e2e'
    beaglectl fleet lease basebox2-win -- ./run-on.sh

Waits its turn (first come, first served; a kind takes the first free machine of that kind), runs
the command with `BEAGLE_FLEET_RESOURCE` (the machine it got) and `BEAGLE_FLEET_LEASE` set, renews
every 30 seconds, releases when the command exits, and exits with the command's status. Use
`$BEAGLE_FLEET_RESOURCE` in the command when you leased by kind. `--wait 10m` bounds the wait
(default 30m; exit 124 when it runs out, and your place is given up); `--wait 0` fails at once when
nothing is free.

## Hold one across several commands

    beaglectl fleet lease e2e-windows --hold 45m     # prints the machine's name
    beaglectl fleet renew                             # before the hold runs out
    beaglectl fleet release                           # as soon as you are done

Without `--`, the lease is printed and kept for `--hold` (default 30m). Renew it before then, and
release it the moment you finish: others are waiting.

## See who has what

    beaglectl fleet status
    beaglectl fleet status --json

## Machines

    beaglectl fleet resources list
    beaglectl fleet resources add basebox-win --kind e2e-windows
    beaglectl fleet resources remove basebox-win

Only add or remove machines when the user asks.

## MCP tools

`fleet_lease` (target, reason, wait_seconds up to 600, hold_minutes; returns the held lease, or the
queued one with its `lease_id` - call `fleet_lease` again with it within 2 minutes to keep your
place), `fleet_renew`, `fleet_release` and `fleet_status`. An MCP lease is held for hold_minutes;
renew it or release it.

## When it refuses

- *not a BeagleTerm terminal*: run it inside the terminal that will hold the lease.
- *no window is attached*: a WSL/SSH lease needs the BeagleTerm window open; there is no table
  without it.
- *No such lease*: it expired, or the window's session server restarted (leases are not kept across
  a restart). `fleet lease -- cmd` takes the machine again by name and says so.
