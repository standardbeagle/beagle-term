---
title: Services
description: Keep dev servers, feeds, and looping agents running across crashes, session server restarts, and reboots.
---

Services require BeagleTerm v1.2.0-beta.4 or later; `bctl` in older versions doesn't have these commands.

If a dev server, a feed, or a looping coding agent crashes overnight, nobody is around to start it again. In BeagleTerm, a **service** is a program meant to stay on by itself.

BeagleTerm's **session server** (the process that owns your terminals) watches each service on the host where you declare it—either your own machine or another connected host—and keeps it running under a restart rule you choose (`always` by default). Under that rule, the service comes back after a crash, a server restart, or a reboot, and before every start the server attaches to any copy still running instead of launching a second one.

![Dev server added as web with bctl and Allow clicked; after kill -9 it returns with a new process ID, then Stop keeps it stopped](film:services)

## Declare, check, and control a service

To register a program and start it right away on your current host, run `bctl service add`:

```bash
bctl service add web --cwd ~/src/shop -- npm run dev
```

When you run this from a terminal, BeagleTerm opens an **"Add a service?"** prompt in the window so you can review what will run, showing the terminal, service name, host, full command, and folder. Pick **Allow**, **Deny**, or **Later**; if you leave the prompt unanswered, BeagleTerm declines it after 10 minutes.

If the prompt warns `"Its command is not on this host now."`, check how you named the program. BeagleTerm looks for a command on `PATH`, a full path, a path under `~`, or a relative path inside the service's folder such as `./feed.sh`.

To confirm that `web` is up, list the services on this host:

```bash
bctl service list
```

The list prints five columns: `NAME`, `STATE`, `RESTART`, `PROCESS`, and `COMMAND`. The number in `PROCESS` is BeagleTerm's own number for the terminal a service runs in, not the system's process ID, so you can't pass it to `kill`; use the commands on this page to stop or restart a service. If no services are declared on the host, it tells you to declare one with `bctl service add`. States you may see in `STATE` include:

- `running`: the service is up.
- `waiting to restart (at <time>)`: after a crash, with the time it will try again.
- `stopped`: you stopped it.
- `ended`: it exited and its restart rule doesn't start it again.
- `crash-loop`: it crashed three times in 10 minutes, so BeagleTerm stopped trying.
- `missing`: its command isn't on this host.
- `waiting`: the service can't start yet, and the line under the list says why. For example, the host doesn't have a secret the service needs until the BeagleTerm window connects, or `tman` can't be reached on a host where it restarts programs (see [hosts with tman](#upgrades-stops-and-hosts-with-tman)).
- `stopping`: only on a host where `tman` restarts programs, while a stop is still finishing (see [hosts with tman](#upgrades-stops-and-hosts-with-tman)).

When you want a service to stay down, stop it:

```bash
bctl service stop web
```

Stopping writes `enabled #false` to `services.kdl`, so neither a server restart nor a reboot starts it again. When you're ready to bring it back, start it manually:

```bash
bctl service start web
```

To give a running service a fresh start—or to pick up an updated entry—restart it:

```bash
bctl service restart web
```

When you no longer want BeagleTerm to track a service, remove it:

```bash
bctl service remove web
```

Like `add`, running `stop`, `start`, or `remove` from a terminal asks in the window before it acts. Make these changes on the service's own host, because from another host only `bctl service list --host` works. To change an existing entry's command or flags, pass `--replace` to `bctl service add`; the running copy keeps going as it was until you run `bctl service restart`.

## Restart rules and crash loops

You can choose a different restart rule with `--restart` when you declare a service:

```bash
bctl service add worker --restart on-failure --cwd ~/src/shop -- npm run worker
```

Use `always` for a server or feed that should never stay down, `on-failure` for a job that should stay stopped once it exits cleanly, and `never` for a program that should run once each time you start it.

| Rule | Exited with code 0 | Failed, or nobody saw how it ended | Server or computer went away |
| --- | --- | --- | --- |
| `always` | Starts again | Starts again | Starts again |
| `on-failure` | Stays stopped | Starts again | Starts again |
| `never` | Stays stopped | Stays stopped, with one notice | Stays stopped, with one notice |

Under `never`, the restart rule gives you one run each time you start the service, so a crash or server restart won't run it a second time—though recycling rules can still start it again (see below).

When a service whose rule starts it again crashes, the wait before the next restart grows from 5 seconds up to 5 minutes (`5 s`, `10 s`, `20 s`, and so on), and a 10-minute run resets that wait. If it crashes three times in 10 minutes, BeagleTerm stops trying and posts one notice with its last output under **Needs you** in the **Inbox** (beta). The service stays stopped until you start it again or edit its entry.

## Watching and controlling services in the window

All services across your connected hosts are summarized on one grey line at the bottom of the dock—for example, `Background · 14 running` or `Background · none running`. When the dock isn't on screen, that line moves to the status bar. While your services are healthy, the line has no ring, motion, or clock.

Click the line to see each service's reported status (or state), when it last started, and buttons to **Show** its terminal, **Restart** it, and **Stop** or **Start** it; **Start** and **Stop** on a declared service act right away without asking. If another supervisor restarts the program, BeagleTerm offers only **Show** because that supervisor owns starting and stopping it. A paired phone shows the same line under its terminals, where **Start**, **Stop**, and **Restart** require `"Start agents"` or `"Full terminal"`.

BeagleTerm never reads a service's screen to guess what it's doing, so a quiet service simply reads `running`. If you want a service to report what it's doing, have it emit [program status](../../../docs/features/program-status/) (`OSC 7501`). Ordinary `idle`, `working`, and `done` reports appear in the list without raising a notice, while `blocked` and `error` reports go under **Needs you** in the **Inbox** (beta).

## Upgrades, stops, and hosts with tman

A live upgrade leaves your services running. Outside a live upgrade, when a session server is about to stop or be replaced, it asks services to exit and gives them 12 seconds, or 1 second on a forced stop or when the server itself gets a signal. On Windows, the server ends the service without asking it first. When the next server comes up, it restarts `always` and `on-failure` services except those you stopped and those in a crash loop; `never` services and ones restarted by an outside supervisor don't return on their own.

`tman` is a separate program that supervises processes; without it, the session server does the restarting itself, and nothing else on this page changes except recycling. `tman list --json` names `restart` and `recycle` if that `tman` can do them. Where `tman` has `restart`, it handles restarts and crash loops while the session server only decides when a run starts or stops, so a service under `tman` can stay alive across a session server restart and be picked up by the next server without a terminal of its own. If `tman` doesn't answer before a start, the server holds off because a copy may be running and shows `waiting` with the reason; if `tman` is gone from that host, confirm no copy is running and start the service yourself. While a stop hasn't finished yet, the service reads `stopping` and BeagleTerm retries every 30 seconds until `tman` reports no live run.

## Recycling a service before it fails

To stop and restart a leaking or stuck service cleanly before it crashes, add recycling rules when you declare it:

```bash
bctl service add feed --recycle-mem 1g --recycle-after 24h --recycle-window 02:00-05:00 -- feed --watch
```

Recycling needs a `tman` with `recycle` and a service running under `tman`. A service never runs under `tman` if its entry tells `tman` not to reserve cores and memory for it (`booking #false`), if its command books its own work (`fleet-run` or `tman`), or if it's a coding agent such as `claude`. When `tman` is missing, lacks `recycle`, or doesn't run the service, BeagleTerm keeps your rules in `services.kdl` without recycling it; the window's list notes `not recycled: needs tman`, and `bctl service list` says the same in a longer sentence.

You can trigger a recycle on any combination of these conditions:

- **Age** (`--recycle-after`, at least `1m`): recycles after the service has run that long.
- **Memory** (`--recycle-mem` or `--recycle-growth`): recycles when the service holds more memory than the limit, or when the least memory it holds grows by that percentage and by at least 32 MB.
- **Inactivity** (`--recycle-stall`): recycles after the service produces no output and does no work for that long.
- **Health command** (`--health`): runs a shell command as you in the service's folder every 30 seconds and recycles after 3 failures in a row. Declaring a health command from a terminal opens the same approval prompt in the window as the service's main command.

Use `--recycle-window` to limit age and growth recycles to specific hours; age and growth rules also wait for a quiet minute (up to an hour), while memory-limit, stall, and health recycles act right away. A recycle isn't a crash on its own, though a memory, stall, or health recycle in the first 10 minutes counts as one, and three of those—or three starts in a row whose health command never passes—stop the service as a crash loop, even under `never`.

After three memory recycles in a day, BeagleTerm posts one notice that the service seems to leak. Both `bctl service list` and the window's list show when a service was last recycled and why, and changes to recycling rules (or an update to `tman`) don't affect a running copy until you restart it.

Recycling still applies to a service with the `never` restart rule: when a rule triggers, `tman` ends the service and starts it again, so don't add recycling rules to a program that must not run twice.

## The services.kdl file

Services are stored in `services.kdl` inside the session server's data directory (`~/.config/beagleterm/` for the installed app), with one file per instance:

```kdl
service "web" {
    command "npm"
    args "run" "dev"
    cwd "~/src/shop"
    restart "always"
    recycle after="24h" mem="1g"
    secrets "OPENAI_API_KEY"   // names from Settings > Secrets, never values
}
```

Manual edits apply within a few seconds. If an entry has a mistake, BeagleTerm leaves that entry as it was and `bctl service list` names the line. Until you fix it, `bctl service add`, `stop`, `start`, and `remove` refuse to act because BeagleTerm won't rewrite a file with a mistake in it. When another program writes an entry directly into `services.kdl` without asking the server, the **Inbox** (beta) posts one notice because the server will now run its command; entries with `supervised-by "outside"` don't trigger that notice unless the server ran them before or runs them now.

A host holds at most 64 services, with names of 1 to 40 letters, digits, `.`, `_`, or `-`. Set `supervised-by "outside"` when another supervisor restarts the program so BeagleTerm never starts, stops, or takes it over and only shows the terminal attached with `bctl service attach`.

## One-off services

If you want a one-off background operation to appear in the service list without saving it to `services.kdl`, start it with `bctl op start --service -- <command>`. While it runs, the window list offers **Show** and **Stop**, and clicking **Stop** asks first because nothing will bring it back; when it exits, it ends like any other terminal, with one notice if it fails. Passing `--restart` and `--name` as well (for example, `bctl op start --service --restart on-failure --name web -- npm run dev`) declares the same persistent service as `bctl service add`.

## Coding agents

Coding agents can list, add, and control services through three MCP tools: `service_list`, `service_add`, and `service_control`.

`bctl service --help` lists every flag. See [Services reference](../../../docs/features/services/) for every `services.kdl` option and `tman` detail, or [Background tasks and the dock](../../features/background-and-dock/) for one-off work.
