# Services

A service is a program that is meant to stay on: an agent that loops, a dev server, a feed. BeagleTerm's session server
keeps it running by a rule you choose, on the host it is declared on. It comes back after a crash, a server restart, a live
upgrade and a reboot, and never runs twice.

[Add-ons](addons.md) are kept running the same way, by the same supervisor (`Addons/AddonSupervisor`). An add-on is part of
your BeagleTerm setup; a service is your own work. The lists are apart: `addons.kdl` and `services.kdl`.

```sh
bctl service add lane-docs --restart on-failure --cwd ~/work/docs -- lane run docs
bctl service list
bctl service stop lane-docs      # stays stopped until: bctl service start lane-docs
```

`bctl service --help` has every flag. `bctl op start --service --restart on-failure --name lane-docs -- lane run docs`
declares the same service; without `--restart`, `op start --service` still starts a plain operation that nothing brings back.
It is listed with the services while it runs, as run by nobody, and ends as any terminal does. When it fails, one
notice says so. An agent started that way keeps an entry of its own.
Agents have the MCP tools `service_list`, `service_add` and `service_control`.

A change is made on the service's own host. From another one only `bctl service list --host` works. `--replace` changes a
service, and a copy that runs goes on as it was until `bctl service restart`.

## In the window

All services of the hosts the window is connected to are one grey line at the bottom of the dock: `Background · 14 running`.
While there is no dock on screen, the line is in the status bar.
There is no ring, motion or clock while they are well. The line opens the list: what each says it is doing (or its state),
when it last started, **Show** for its terminal, **Restart** and **Stop**, or **Start** for one you stopped. A service that an outside supervisor
restarts has only **Show**, because that supervisor starts and stops it. A program started with `op start --service` and
never declared has **Show** and **Stop**, which asks first: nothing starts it again. A phone only lists that one.

A paired phone has the same line under its terminals. Start, Stop and Restart there need "Start agents" or "Full terminal".

A service that keeps crashing, reports an error or waits for you is an entry under **Needs you** in the Inbox, like
anything else that needs you.

## The file

`services.kdl` is in the session server's data directory (`~/.config/beagleterm/` for the installed app), one per instance.
A change by hand is taken within a few seconds. An entry with a mistake is left as it was, and `service.list` names the line.

```kdl
service "lane-docs" {
    command "~/.local/bin/lane"
    args "run" "docs"
    cwd "~/work/docs"          // a full path or one under ~; left out: your home
    restart "on-failure"       // always (the default), on-failure or never
    booking cores=0.5 mem=512  // what tman books for it; #false starts it without a booking
    recycle after="24h" mem="1g"  // ended and started anew, where tman can
    secrets "OPENAI_API_KEY"   // names from Settings > Secrets, never values
    host "local"               // or a machine's name, when the file is shared
}

service "lane-review" {
    command "lane"
    args "run" "review"
    supervised-by "outside"    // something else restarts it: BeagleTerm only shows it
}
```

A `command` is a program on the host's PATH, a full path, one under `~`, or a path in the service's folder (`./feed.sh`).

A host has at most 64 services. A name is 1 to 40 letters, digits, `.`, `_` or `-`.

## The restart rule

| Rule | It ended with code 0 | It failed, or nobody saw how it ended | The server or the computer went away |
|---|---|---|---|
| `always` | started again | started again | started again |
| `on-failure` | ended | started again | started again |
| `never` | ended | ended, with one notice | ended, with one notice |

- The wait before a restart grows from 5 seconds to at most 5 minutes. A run of 10 minutes starts the waits over.
- Three crashes in ten minutes stop it, with one notice that carries its last output. It stays stopped until you start it or
  change its entry.
- `never` means one run each time you start it, so a program that must not run twice is safe under it.
- Before every start the server looks for a copy that still runs and takes that one back.
- When the server is about to stop or to be replaced, it asks its services to leave and gives them 12 seconds, inside the
  grace that terminals have. The next server starts them. A live upgrade leaves them running. An update that waits until every
  terminal is idle does not wait for a service, whatever the service reports. A stop that waits for nothing gives them one second,
  and so does a signal to the server itself. On Windows a service is ended without being asked.
- A service whose rule is `never`, and one that something else restarts, do not come back after a stop. The server treats them as
  any other terminal: an update that waits for idle waits for them too.
- One that reported a command to be continued with (OSC 7577) is started with that command once, after it failed or was cut
  off, or when you restart it. When that fails, it is started as declared. A clean exit, your stop or a changed entry forgets the
  command. Report it while you run: what is said after the signal to leave may come too late.
  This holds where the session server restarts the service. A service in a tman run is started as declared, also on a host whose
  tman is too old to restart it.
- Your stop stays a stop. It is written in the file (`enabled #false`), and no restart of anything undoes it.

The states are drawn in [states/addon-lifecycle](../states/addon-lifecycle.md), and those of a server that is about to stop in
[states/service-shutdown](../states/service-shutdown.md).

## Where tman restarts it

On a host whose tman can restart a program (`tman list --json` names the features
`restart` and `stop-grace`), tman does it, and the session server decides only when a run is started and when it is stopped:

- The rule above goes to `tman run --service --restart`. tman waits, starts the program again and stops after a crash loop.
  `service.list` shows what tman's record says.
- A run may live on when the session server goes away. The next server finds it and shows it, without a terminal of its own.
  A run that went with the server is started again.
- Before each start tman is asked for a live run. When it does not answer, nothing is started, because a copy may be running.
  The service reads `waiting` and says why. If tman is gone from the host, start the service yourself when no copy runs.
- When you change an entry, the program that runs goes on until you restart it. If tman is waiting to start the old program
  again, that run is stopped and the changed one is started.
- A stop asks the program to leave, gives it 10 seconds, and then ends it. The service reads `stopped` when tman names no
  live run any more. A stop that did not work is asked again every 30 seconds, and the service reads `stopping` until then.
  When tman does not answer, the terminal is closed instead, and the program has 2 seconds to leave.

A service with `booking #false`, one whose command books its own work (`fleet-run`, `tman`), and one that is an agent (`claude`)
do not run under tman, so the session server restarts them. So it does for every service on a host with an older tman or none. The states are drawn in
[states/service-under-tman](../states/service-under-tman.md).

## Recycling: a fresh start before it does harm

A service that leaks or gets stuck can be ended and started anew while it still runs. tman does this, with the grace of any stop.
On a host whose tman does not name the feature `recycle`, and for a service that does not run under tman, the
rules are kept and nothing recycles the service. The list then says "not recycled: needs tman".

```sh
bctl service add feed --recycle-mem 1g --recycle-after 24h --recycle-window 02:00-05:00 -- feed --watch
```

| In `recycle` | Flag | It is recycled when |
|---|---|---|
| `after="24h"` | `--recycle-after` | it has run that long, at least `1m` |
| `growth="50%"` | `--recycle-growth` | the least memory it holds has grown by that much, and by 32 MB or more |
| `mem="1g"` | `--recycle-mem` | it holds more memory than that |
| `stall="10m"` | `--recycle-stall` | it had no output and did no work for that long |
| `health="curl -fs localhost:8080/up"` | `--health` | this shell line failed 3 times in a row (`health-fails=3`), asked every 30 seconds (`health-every="30s"`) |

- Age and growth wait for a quiet minute, at most an hour (`wait="1h"`), and for the hours in `window="02:00-05:00"`. The
  others act at once.
- A recycling is no crash. One for memory, stall or health in the first 10 minutes counts as one, and three of those are a crash
  loop as above. So are three starts in a row whose health command never passed. Both stop the service also under `never`.
- `service.list` and the list in the window say when it was last recycled, and why. After three recyclings for its memory in a day, one
  notice says that it seems to leak. It is taken back when tman no longer says so, and when the service ends or is restarted.
- The health command runs as you, in the service's folder. A terminal that declares one has you asked about it, as about the program.
- When you change the rules, or tman is updated, the copy that runs goes on without the new rules until you restart it.

## One that something else restarts

With `supervised-by "outside"` the server never starts, stops or takes over the program. It shows the terminal that the
outside supervisor names with `bctl service attach`, and the newest one when there are several. A terminal may name itself or one
it started. Stop and restart are refused here, because the outside supervisor would undo them.

An entry that a program writes into `services.kdl` without asking the server is said once in the Inbox, because the server now
runs its command. One supervised outside is not, unless the server ran that service until then, or runs it from then on.

## What a service says of itself

BeagleTerm never reads a service's screen to guess what it does. A service that says nothing is `running`, and that is all
that is shown. It can say more with [program status](program-status.md) (OSC 7501); `service.list` then carries the record as
`says {state, kind, title, msg, at}`.

| It reports | What you see |
|---|---|
| nothing, `idle`, `working` or `done` | its state and its words in the list; never a notice, a ring or a sound |
| `blocked` | it waits for you: it is under Needs you, with its message |
| `error` | one notice with its newest message, taken back when it has reported something else for a minute |

When parts of a program report (`id=`), one that is `blocked` counts first, then one in `error`, then the program as a whole. A
`working` that is not repeated is dropped after 12 hours. What a program said goes when it is restarted.

## For program authors

- **Report your state with OSC 7501.** Put what you wait for in `msg`: `state=idle` with "waits for a review of PR 12". A
  script uses `bctl activity status idle --msg "..."`. Say `blocked` only when a person must act.
- **Report a resume command (OSC 7577) if you can be continued.** The report must come from the program the service names: one
  from a program it started is not used, because that would be started in place of the service. If something else restarts you
  (`supervised-by "outside"`), report none.
- **On SIGTERM or SIGHUP, save and leave, and do not send `clear`.** `clear` says that the user is done with you. Ended by a
  signal, you are meant to come back.
- **Take `OSC7577_TOKEN` out of the environment of the programs you start.** One of them could report itself, and would
  then be started in your place.

## Requests

| Request | Does |
|---|---|
| `service.list` | every service with its state, terminal, last error and next try |
| `service.add {name, command, args?, cwd?, restart?, supervisedBy?, booking?, cores?, mem?, recycle?, secrets?, about?, host?, enabled?, replace?}` | declares one and starts it |
| `service.stop {name}`, `service.start {name}` | your stop, and the end of it |
| `service.restart {name}` | ends the running copy and starts it again, also after a crash loop |
| `service.remove {name}` | ends it and forgets it |
| `service.attach {name, terminal?}` | names the terminal an outside supervisor runs it in |

The window on your computer changes services directly. When a terminal adds, replaces, removes, stops or starts one, you are
asked first and shown every word that would run. Restarting one that is already on asks nothing, and neither does declaring
one that is supervised outside, because nothing runs by it here.

`recycle` is an object with the words of the table above, `health-every` and `health-fails` as `healthEvery` and `healthFails`. Each service in an answer has
`recycling {state, count, last, leak}`, or null when there is nothing to say. Its `state` is `on` (also while none runs: the next start gets the rules), `next-start` (the copy that runs was started without the
rules), `needs-tman`, or null when it has no rules.

States: `pending`, `running`, `backoff` (waiting to restart, see `retryAt`), `waiting` (for a secret, or a server that is
about to be replaced), `crash-loop`, `missing` (its command is not on this host), `unsure` (it may be running; restart it to
settle that), `ended`, `stopping`, `stopped` (by you) and `other-host`.
