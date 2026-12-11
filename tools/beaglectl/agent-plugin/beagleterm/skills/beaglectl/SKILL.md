---
name: beaglectl
description: Drive BeagleTerm terminals from the command line - list what every terminal is doing, read a screen, type into one, wait for a state, run a command that outlives you. Use when you need to start, watch or answer another terminal or agent in BeagleTerm.
---

# beaglectl

beaglectl talks to the BeagleTerm session server, so it works with the window closed and on any host
you can reach. Every command takes `--host wsl://[Distro]` or `--host ssh://[user@]host[:port]` (or BEAGLE_HOST).
Output is JSON unless a command says otherwise; the exit status carries the outcome.

## What works here

    beaglectl capabilities --json   # versions, verbs, features; whether the session server and window are reachable

Prints `{"version", "verbs", "mcpTools", "daemon": {"reachable", "version", "instanceId", "instance", "pid",
"methods", "features", "error"}, "window": {"reachable"}, "features": {"term.watch": true, "msg.send.whenReady": true,
"open.panel.json": true, "browser.navigate": true, "term.readonly": true, "events.watch": true}}`. The session server answers from its own
dispatch table, so a feature is true only where it works; exit 0 even when `daemon.reachable` is false. MCP:
`beagleterm_capabilities`.

## Find a terminal

    beaglectl term list                 # every live terminal and its state
    beaglectl term list --needs-input   # only the ones waiting on a person

State is one of needs-input, working, idle, exited. Ids are the processId values this prints.

## Drive it

    beaglectl term read <id>                     # the visible screen as text
    beaglectl term send <id> "text" --enter      # type, then press Enter
    beaglectl term key <id> esc                  # keys: enter esc tab up down ctrl-c ...
    beaglectl term wait <id> --until idle --timeout 120
    beaglectl term kill <id>
    beaglectl term rename <id> "build"          # the tab's label; needs the window running
    beaglectl term split <id>                   # show it beside the foreground terminal (--off closes)
    beaglectl desktop new fleet                 # a new tab, from any host (desktop list|move|dock|focus ...)

To answer an interactive program: send or key, then `term wait --after-change`, then read. If a call is
refused because another client holds the terminal, say so rather than forcing it.

wait exits 0 when the state is reached, 124 on timeout, 125 when there is no such terminal.

## Run something that outlives you

    beaglectl op start --cwd <dir> --wait -- <cmd> [args]   # mirrors the command's exit code
    beaglectl op start --end-with-parent -- <cmd> [args]    # opt-in: ends when your terminal ends
    beaglectl op list --running
    beaglectl op get <id>
    beaglectl op wait <id> --timeout 300
    beaglectl op cancel <id>

## Message another process

    beaglectl msg list                        # every process you can message, with its state
    beaglectl msg send %2 "text"              # into its mailbox; --typed types it into its terminal
    beaglectl msg recv --wait 300             # read your mailbox, waiting for a message

Prefer the mailbox for an agent: typing interrupts it. See the beagleterm-messaging skill.

Who started a process or tman run, here or on another machine (its terminal, agent, project, pane),
traced through ssh hops too:

    beaglectl provenance buildhost3 8fa04d6258edba86   # host, then a pid or a tman run id

## Wait for what happens next

    beaglectl events watch --select pane:%2 --type process.exited --count 1 --timeout 600
    beaglectl events query --since 1h --type operation.finished

Terminals starting, changing state, ending a turn or exiting; messages, operations, desktops and
panes; and custom events (`beaglectl events emit`). See the beagleterm-operations skill.

## Tell the user what must not scroll away

    beaglectl notice post --key build --title "Build: green" --body "All tests passed."
    beaglectl notice post --kind action --title "Sign in to the registry" --action done=Done
    beaglectl notice post --title "Which database?" --option pg=Postgres --option sqlite=SQLite --recommend pg

Status updates, finished reports, direct answers, questions and anything the user must act on go to
the project's notice queue in the window (MCP: notice_post, notice_wait, notice_list). When an update
needs a decision, post the decision as the question: `--option` for one (recommended first), an
interview (`beaglectl interview ask`, one card per decision) for several - never a "Decide" list in a
body. The same
`--key` updates a notice in place; `--html report.html` posts a full page; `--option` makes it a
question the user answers in place, read back with `beaglectl notice wait <id>`. See the
beagleterm-notices skill.

## Queue work for another agent

    beaglectl backlog add -- Fix the flaky login test in tests/auth.spec.ts
    beaglectl backlog list

Queues an agent session (claude or agy) for the project instead of starting it now; the session
server starts it in its own terminal when there is room, highest priority first, unless the user
paused the backlog (MCP: backlog_add, backlog_list). See the beagleterm-backlog skill.

## Say what you are doing

Inside a terminal BeagleTerm started, an agent hook can report its state so the dock and the status
bar show it: `beaglectl activity report --state needs-input|working|idle` (uses BEAGLE_PROCESS_ID).
`beaglectl hooks install claude` wires that up for you.

## Come back after a restart

A program can tell its terminal how to start it again when the session server restarts (OSC 7577):
`beaglectl resume set [--cwd DIR] -- PROGRAM ARGS...` (each word is one argument; the program is a
bare name or an absolute path) and `beaglectl resume clear`. After a restart the terminal's marker
offers Resume with exactly that command. Claude Code needs nothing: the plugin's SessionStart hook
(`beaglectl resume claude-hook`) records `claude <its flags> --resume <session id>`. Both do nothing
outside a terminal that offers resume.

## As MCP tools

    claude mcp add beagleterm -- beaglectl mcp

exposes the same verbs as tools (terminal_list, terminal_read, terminal_send, terminal_key,
terminal_wait, terminal_kill, run_command, operation_*, process_list, message_send,
message_read, message_ack, events_watch, events_emit, notice_post, notice_wait, notice_list, backlog_add, backlog_list, shutdown_status, provenance_of, beagleterm_capabilities) plus PowerShell objects as JSON, and one `ui` tool for the window's
editors, viewers, panels, chats, dock and browser panels (`ui {domain: "help"}` lists its verbs).

## More

Inside BeagleTerm, also:

- `beaglectl open <url>` opens a page from any host (a remote localhost is forwarded) where the
  user's "Open web pages in" setting says: their system browser by default, or a BeagleTerm browser
  panel. `--system` / `--panel` pick one explicitly; `--panel` prints the panel's id and the URL it
  really loaded as JSON; `beaglectl browser …` drives a panel.
- `beaglectl editor open <file> --line N` opens a file of this host in an editor in the window, from
  any host; `editor read|write|save`, `viewer`, `panel` (git views), `chat`, `overlay` and `dock`
  drive the rest of what the window shows beside you.
- `tmux` in a BeagleTerm terminal is BeagleTerm: `TMUX` is set and new panes open as tiles, so
  agent teams spawn teammates into visible panes.
- `beaglectl exec '<PowerShell>'` returns the window session's objects as JSON.
- `beaglectl secret run OPENAI_API_KEY -- <cmd>` runs a command with a key the user stored in
  Settings > Secrets; `beaglectl secret list` says what this host holds. Never ask for a key.
- `beaglectl fleet lease e2e-windows -- <cmd>` waits for a shared machine, holds it while the command runs
  and releases it after; `beaglectl fleet status` shows who has which.
- `beaglectl agents setup --agent claude|codex|opencode|gemini|copilot` registers all of this
  (skills and the MCP server) with an agent CLI; `beaglectl plugin install` does it for Claude Code.

The beagleterm plugin splits this into focused skills: beagleterm-terminals,
beagleterm-desktops, beagleterm-agent-teams, beagleterm-messaging, beagleterm-notices, beagleterm-backlog, beagleterm-browser, beagleterm-operations, beagleterm-secrets, beagleterm-fleet,
beagleterm-widgets and beagleterm-window.
