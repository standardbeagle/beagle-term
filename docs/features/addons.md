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

Every command takes `--host wsl://… | ssh://…`, and Settings › Add-ons shows the same ([below](#one-page-for-everything-hooked-up)). The list lives in the host's data directory
(`addons.kdl` beside `sessions.db`; `bctl paths` and `BeagleTerm.SessionServer --paths` print where), one file per
instance, so a development or E2E build never starts the installed app's add-ons. It can be edited by hand:

```kdl
addon "usage" {
    command "~/.local/bin/ai-usage"
    args "--status"
    // host "build-box"        the machine it runs on when one file is shared; default: this host
    // enabled #false          declared, not started
    // service cores=0.1 mem=256   the service booking's floor where tman runs work (default 0.05 cores, 128 MB;
    //                             0.01-4 cores, 16-4096 MB — a value outside is reported and the default used)
    // service #false          start it as is, never under tman
    // secrets "OPENAI_API_KEY"   BeagleTerm secrets it is given as variables, by name; it waits for one the host lacks
    // about "What it does"    shown on the page
}
```

The server notices an edit within a few seconds. A file it cannot use — a syntax error, larger than 256 KB, unreadable —
changes nothing: every add-on keeps running as last read, the problem is reported in `addon list`, Settings and one
Inbox notice, and `bctl addon` / Settings refuse to rewrite it until it is fixed. An entry with a problem (its `command`
line missing while you edit it) holds that add-on as it was rather than removing it. An edit that would end a running
add-on is taken once the file reads the same a few seconds later, so an editor caught between truncating and writing the
file ends nothing.

## What the server does

The session server owns each add-on (`Addons/AddonSupervisor.cs`); Settings and `bctl addon` only ask it.

- **Once.** Each enabled add-on is started once, tagged `addon:<name>`. The tag is the daemon's: `process.tag` and every
  client's spawn refuse an `addon:` tag, so no client can make a terminal look like an add-on (to be ended or adopted) or
  an add-on look gone (to be started twice). When the server starts — after a restart, a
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
- **Restart.** Restart ends the running copy and starts it again. A copy still alive when the stop's wait (10 s) runs out
  is never taken back as the add-on; the new one starts once it has gone.
- **Off and removed mean ended.** Every live copy of an add-on that is off, removed or declared for another machine is
  ended, one that outlived an earlier server included. One that has not ended yet is shown as `stopping` and asked again
  every 30 s; it never reads as off while it runs.
- **Found once.** A command is a path, or a name on the server's PATH. A relative path is relative to your home directory,
  where the add-on is started. Names are the same add-on whatever their case.
- **Secrets are not shown.** The value of a flag that names a secret (`--api-key X`, `--token=X`) and anything with the
  shape of a credential read `[redacted]` in Settings, `addon list`, notices, the server's log and the kept last output.
  The file itself holds what you wrote.
- **Stopped after a crash loop.** Three crashes within ten minutes stop it (`crash-loop`) and raise an Inbox notice naming
  it with its last output lines. It stays stopped until Restart, Enable, or a change to its entry.
- **Marked on the status bar.** One that crashed, was stopped for crashing or is not installed is marked on every
  window's status bar until it runs again, is turned off or is removed; a click opens the page at it. The Inbox names a
  stopped or missing one once. That notice stays when it is read, until you put it away, and is taken back when the add-on
  is started again, changed, turned off or removed, also when that happened in the file while no server ran
  ([its states](../states/addon-fault-notice.md)).
- **Missing command.** A command that is not on the host is reported in Settings and once in the Inbox, and not tried
  again until its entry changes (or Restart). A restarted server does not report it a second time.
- **May be running.** When the process that runs terminals does not say whether it started an add-on, it is not started
  again by itself, which could make it two (`unsure`). Settings and one Inbox notice say so; Restart, Enable, or a change
  to its entry starts it.

States as `addon list` shows them: `pending`, `running`, `backoff` (with the time of the next start), `crash-loop`,
`missing`, `unsure`, `waiting` (the server is draining for a stop and starts nothing new, or the add-on waits for a secret
this host does not hold yet, retried every 30 s), `stopping`, `disabled`, `other-host` (declared for another machine). The last error, its time and the notices already raised are kept in `addons-state.json` beside the
file, so a restart keeps them.

The lifecycle is modelled in `tests/Statewalk/models/checked/addon-lifecycle.kdl` ([docs/states/addon-lifecycle.md](../states/addon-lifecycle.md)):
never two copies, whichever way the server went, and never one running under an add-on that reads as off or gone. Two
windows and a host whose connection goes are in `addon-page` ([docs/states/addon-page.md](../states/addon-page.md)).

## Who may change what starts with your server

An add-on runs as you, with every server from now on, so the list is yours to change.

| Who | May |
|---|---|
| The BeagleTerm window on your computer | everything |
| A terminal, or an agent in one (`bctl addon add/remove/enable/disable`) | ask: a dialog in the window, wherever you are in it, and a card on that terminal show every word that would run (and, for a replacement, what runs now). Allow does it. Deny or dismissing the card refuses with `user-declined`, 10 minutes of silence with `user-no-answer`; with no window open it is refused at once with `user-no-window`, and with `user-not-asked` when too many questions are open (4 on one terminal, 16 in all). A command that ends takes its question back. The command says on stderr that it waits. It may restart what is on without asking: that runs what you already chose |
| A paired phone | turn on and off, and restart, what is already there, with its "Start agents" or "Full terminal" permission; never add, change or remove, or edit an agent's own settings |
| A client that proves no terminal | list (`no-identity` for the rest) |

- A terminal's command line that holds a credential is refused (`literal-secret`): the card could not show it to you
  whole. Store the key in Settings › Secrets and name it with `--secret`.
- An entry that changed while you were reading the card is not replaced (`changed`).
- `addons.kdl` is a file of yours, so any program of yours can write it. An entry that appears or changes there without
  the daemon being asked is said once in the Inbox, naming the command.

## One page for everything hooked up

Settings › Add-ons lists everything connected to BeagleTerm, on every connected host. It is a view: each kind stays with
the store that owns it (`Addons/HookedItems.cs` for the host's, `stores/hooked.svelte.ts` for the window's).

| Kind | From | On/off | Restart | Remove |
|---|---|---|---|---|
| Program kept running | `addons.kdl` | yes | yes | yes |
| Status-bar command | the window's settings; run by the host | yes, kept by the host | Run again | yes |
| Status-bar item of a terminal | `bctl status set` | no: it goes with its terminal | no | no |
| Action in the menus and palette | [`bctl action register`](ui-actions.md); BeagleTerm's own | yes | no | an installed one: yes |
| Agent given BeagleTerm's tools | each start, or the agent's own settings ([below](#agents)) | yes | no | no |
| MCP server for agent chats | the window's settings | yes | no | yours: yes |
| Window plugin | the plugins folder; *Rescan plugins* looks there again | yes | no | no |
| The [`tbl`](tbl.md) command in PowerShell terminals | BeagleTerm's own | yes | no | no |

Each row says how it is doing, what it does and where it shows up. Details adds the command, who added it, its secrets by
name and its last output; for a plugin, its version and the widgets it brings. What needs you comes first, with the reason and the last output in sight. A host that is not
connected keeps its rows as last seen, with nothing to press.

**Adding one** is a short form: a program, a status-bar command or an MCP server. *Browse programs* lists what the chosen
host has: the add-ons BeagleTerm knows (`ai-usage`; off until you choose it, and said so when it is not installed), what a
program's installer described, and the programs in `~/.local/bin` and `~/bin`. Nothing listed is ever run by looking.
An installer describes its program with a file in `<plugins>/addon-offers/`:

```json
{ "name": "queue", "command": "queue", "args": ["--status"], "about": "What waits, on the status bar" }
```

**Keep it running…** is offered on an item a program started by hand put on the status bar (`bctl op start -- ai-usage
--status`): it becomes an add-on with the same command, and the terminal it ran in ends once the add-on runs.

**On the phone**, the menu's Add-ons lists the same, with the switch and Restart.

`bctl addon list --all` prints the page's list; `bctl agents status` the agents' half.

## Agents

An agent started in a BeagleTerm terminal is given BeagleTerm's tools (`bctl mcp`) for that start alone, where its program
allows that, and nothing is written to its settings. The session server of the terminal's host does it, so it is the same on
WSL and SSH hosts.

| Agent | How it gets the tools | Written to its settings | What it has | What it lacks |
|---|---|---|---|---|
| Claude Code | `CLAUDE_CODE_PLUGIN_DIRS` | nothing | tools, skills, reports what it is doing | |
| Codex (`codex`) | shim: `-c mcp_servers.beagleterm…` | nothing | tools | skills, until `bctl agents setup` |
| opencode | `OPENCODE_CONFIG_CONTENT`, merged with the user's settings | nothing | tools | skills, until `bctl agents setup` |
| Copilot CLI (`copilot`) | shim: `--additional-mcp-config` | nothing | tools | skills, until `bctl agents setup` |
| Qwen Code (`qwen`) | `QWEN_CODE_SYSTEM_DEFAULTS_PATH`, its lowest settings layer | nothing | tools | not where the computer has system defaults of its own |
| goose | shim: `--with-extension` for `goose session` and `goose run` | nothing | tools | a bare `goose` takes no extension |
| Pi (`pi`) | shim: `--skill` | nothing | skills, which use the `bctl` command | tools: it has no MCP |
| Gemini CLI, Crush, Factory Droid (`droid`), Cursor CLI (`cursor-agent`) | their own settings, after a yes | the `beagleterm` entry, and the skills in `~/.agents/skills` | tools | anything until the user says yes |

An agent can do with the tools what its terminal's token allows, and no more, whichever way it got them. A variable the user
set themselves is left alone. An `/acp` chat gets none of this: [the chat offers it the server](acp-mcp-servers.md).

**The shim** (`tools/bctl/cmd/agentshim`) is a small program with the agent's name, in a folder of its own that stands first on
the terminal's `PATH`. It finds the real program further along, adds the arguments and becomes it. Without the
terminal's token, with `BEAGLE_AGENT_PLUGIN=off` or without `bctl` beside it, it adds nothing.

An agent has a terminal of its own when its line starts just that program, the first line typed in a new window included. Inside a
longer line in the command bar (`cd shop && codex`) it runs in the shell session, which has no token to give, and gets no tools, Claude
Code neither. In a terminal that runs a shell, every line gets them.

**The card.** An agent that reads the tools only from its own settings is asked about once, when it first runs in a terminal of
the host (`Addons/AgentSetupOffer.cs`). The card names the file and shows the text that goes into it. *Yes* writes it, and is
taken only from the window on the user's computer: a phone may answer *Not now* or *Never*, and a terminal nothing. After
*Not now*, or a card closed unanswered, the agent is asked about again a week later at the soonest. The answer is kept per host and
agent, in `agent-setup.json` of the data directory. The same card comes for Codex and Copilot CLI when the shell's profile puts the
real program before the shim, so that it runs without the tools. States: [agent-setup-offer](../states/agent-setup-offer.md).

**Taking it back** is the agent's switch on this page, one step for either way: new terminals no longer give the agent the tools,
and an entry in its own settings is removed. Nobody is asked about that agent again.

## Wire

`addon.list` → `{addons: [...], problems: [...], path, host}`; `addon.add {name, command, args?, host?, enabled?,
service?, cores?, mem?, secrets?, about?, replace?, takeOver?}`, `addon.enable|disable|restart {name}` → `{addon}`;
`addon.remove {name}`; `addon.hooked` → `{items, problems, path, host}`, the page's list; `addon.switch {id, on | restart}`
for anything on it; `addon.offers` → `{offers, secrets}`. A refusal
carries `data.reason`: `bad-name`, `bad-command`, `bad-args`, `bad-booking`, `exists`, `too-many`, `too-large`, `not-found`, `disabled`, `unreadable`, `unsupported`,
`user-declined`, `user-no-answer`, `user-no-window`, `user-not-asked`, `no-identity`, `not-here` (a phone), `literal-secret`, `bad-secrets`, `changed`. The window relays them as
`addon:*`.
