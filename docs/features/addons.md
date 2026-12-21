# Add-ons: programs that start with the session server

An add-on is a program a host's session server starts when it starts and keeps running: a status-bar feed that runs
`bctl status set` every few seconds, a watcher, a small local service. Status items and the other things a program
puts in the window belong to the process that made them and go when it ends, so a feed has to be a long-lived process
under the session server. Before add-ons it was started by hand (`bctl op start -- …`) and started by hand again after
every restart.

Add-ons are optional. Nothing ships declared, nothing is installed for them, and a host with no `addons.kdl` behaves
exactly as before.

## Declaring one

```sh
bctl addon add usage -- ~/.local/bin/ai-usage --status   # starts now, and with every server from now on
bctl addon list                                          # on/off, state, process, last error
bctl addon disable usage | enable usage | restart usage
bctl addon remove usage
```

Every command takes `--host wsl://… | ssh://…`, and Settings › Add-ons shows each connected host's list with a switch,
its state, its last error and, after a crash, its last output lines. The list lives in the host's data directory
(`addons.kdl` beside `sessions.db`; `bctl paths` and `BeagleTerm.SessionServer --paths` print where), one file per
instance, so a development or E2E build never starts the installed app's add-ons. It can be edited by hand:

```kdl
addon "usage" {
    command "~/.local/bin/ai-usage"
    args "--status"
    // host "build-box"        the machine it runs on when one file is shared; default: this host
    // enabled #false          declared, not started
    // service cores=0.1 mem=256   the service booking's floor where tman runs work (default 0.05 cores, 128 MB)
    // service #false          start it as is, never under tman
}
```

The server notices an edit within a few seconds. A file it cannot read is reported in `addon list` and Settings and is
never rewritten by `bctl addon` until it is fixed.

## What the server does

The session server owns each add-on (`Addons/AddonSupervisor.cs`); Settings and `bctl addon` only ask it.

- **Once.** Each enabled add-on is started once, tagged `addon:<name>`. When the server starts — after a restart, a
  crash or a live upgrade — it first looks for a live process with that tag and takes it back; it starts one only when
  there is none, and ends any extra copy it finds. The supervisor starts after a live upgrade's terminals are taken, so a
  copy the old server handed over is found rather than doubled.
- **As a service booking.** An add-on is spawned as a long-lived launch (`launch: "addon"`), and the daemon's one
  booking decision for everything long-lived (`LaunchBooking`, the same one `bctl serve run` and `op start --service`
  use) decides how it runs: where the host runs launched work under tman, as
  `tman run --service --cores 0.05 --mem 128 --name beagleterm-<instance>-addon-<name> --replace -- <command>`, so it
  never waits in a queue behind other work, and `--replace` ends a copy an earlier server left under tman. Elsewhere,
  or with `service #false`, the command runs as is.
- **Restarted after a crash.** An add-on that exits on its own is started again after 5 s, then 10 s, 20 s … up to 5 min.
  Ten minutes of running resets the wait. One that ends while the server is stopping or being replaced did not crash.
- **Stopped after a crash loop.** Three crashes within ten minutes stop it (`crash-loop`) and raise an Inbox notice naming
  it with its last output lines. It stays stopped until Restart, Enable, or a change to its entry.
- **Missing command.** A command that is not on the host is reported in Settings and once in the Inbox, and not tried
  again until its entry changes (or Restart). A restarted server does not report it a second time.

States as `addon list` shows them: `pending`, `running`, `backoff` (with the time of the next start), `crash-loop`,
`missing`, `waiting` (the server is draining for a stop and starts nothing new), `disabled`, `other-host` (declared for
another machine). The last error, its time and the notices already raised are kept in `addons-state.json` beside the
file, so a restart keeps them.

The lifecycle is modelled in `tests/Statewalk/models/addon-lifecycle.kdl` ([docs/states/addon-lifecycle.md](../states/addon-lifecycle.md)):
never two copies, whichever way the server went.

## Wire

`addon.list` → `{addons: [...], problems: [...], path, host}`; `addon.add {name, command, args?, host?, enabled?,
service?, cores?, mem?, replace?}`, `addon.enable|disable|restart {name}` → `{addon}`; `addon.remove {name}`. A refusal
carries `data.reason`: `bad-name`, `bad-command`, `bad-args`, `exists`, `too-many`, `not-found`, `disabled`, `unreadable`, `unsupported`. The window
relays them as `addon:*`. An add-on added from a terminal raises an Inbox notice, so the user sees what now starts with
their server.
