---
name: beaglectl
description: The map of BeagleTerm for an agent running in one of its terminals - which window feature to reach for instead of printing text (questions, notices, panels, browser, editor, mailbox, secrets, panes), plus beaglectl basics to list, read, type into and wait on terminals and run commands that outlive you. Use when you are about to show the user something, report back, summarize results, ask whether to proceed, wait for something, open a page or file, hand work to another agent, or drive another terminal in BeagleTerm.
---

# beaglectl

You are running inside BeagleTerm: the window beside your terminal can show far more than text,
and the user often is not looking at your terminal. Before you print something for the user, pick
the surface that fits. Terminal prose scrolls away, cannot be answered in place, and never reaches
the Inbox or the user's phone.

| You are about to... | Use (MCP / CLI) | Skill |
|---|---|---|
| ask whether to proceed, or choose between options | `notice_post` with `question.options`, recommended first / `beaglectl notice post --option` | beagleterm-notices |
| ask about several decisions, or before writing a plan | `interview_ask`, one card per decision | beagleterm-interview |
| say you finished, are blocked, or need the user | `notice_post` (kind `update` or `action`) | beagleterm-notices |
| summarize results, report back, show a plan or diff summary | `notice_post` body or `html`; `surface_ask` to get it approved | beagleterm-notices, beagleterm-surfaces |
| keep a short value in view (spend, quota, a watched build) | `status_set` / `beaglectl status set <key> <text>` | beagleterm-notices |
| show a table, chart, test results or progress over time | `surface_post` / `surface_update`, `note_pin`, `widget_publish` | beagleterm-surfaces |
| show a dev server, a web page, a preview or an OAuth sign-in | `beaglectl open`, `ui {domain:"browser"}` | beagleterm-browser |
| start a project's dev server or a static server for a page | `serve_list` / `serve_run`, `beaglectl serve run dev` | beagleterm-browser |
| show the user a file, a diff or git state | `ui {domain:"editor"}`, `beaglectl edit --git HEAD f` | beagleterm-window |
| run a build, test or server that takes a while | `run_command`, then `events_watch` / `operation_wait` | beagleterm-operations |
| ask or tell another agent something | `message_send`, `message_read` (never type into its prompt) | beagleterm-messaging |
| use an API key or token | `secret_list`, `run_command` with `secrets` | beagleterm-secrets |
| spawn a helper agent | `tmux split-window`, `terminal_split` with a template | beagleterm-agent-teams |
| queue work for later | `backlog_add` | beagleterm-backlog |
| catch up on an old branch, PR or worktree, or clean out stale ones | still needed? then drop or rebase, one `notice_post` question | beagleterm-catch-up |

Keep normal terminal output for your own working notes. Anything the user must read, answer or act
on goes to the window too.

beaglectl talks to the BeagleTerm session server, so it works with the window closed and on any host
you can reach. Every command takes `--host wsl://[Distro]` or `--host ssh://[user@]host[:port]` (or BEAGLE_HOST).
Output is JSON unless a command says otherwise; the exit status carries the outcome.

## What works here

    beaglectl capabilities --json   # versions, verbs, features; whether the session server and window are reachable

It says whether the session server and the window are reachable and which features work there
(exit 0 even when the daemon is not reachable). MCP: `beagleterm_capabilities`.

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
    beaglectl term rename <id> "build"          # its name everywhere; kept by its daemon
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
    beaglectl notice post --title "Which database?" --option pg=Postgres --option sqlite=SQLite --recommend pg

The same `--key` updates a notice in place; `beaglectl notice wait <id>` reads the answer. Several
decisions go to `beaglectl interview ask`, one card each - never a "Decide" list in a body. See
beagleterm-notices and beagleterm-interview.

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

`beaglectl resume set [--cwd DIR] -- PROGRAM ARGS...` tells your terminal how to start you again
after a session server restart (`beaglectl resume clear` forgets it). Claude Code needs nothing: the
plugin's SessionStart hook records its own `--resume`.

## As MCP tools

    claude mcp add beagleterm -- beaglectl mcp

exposes the same verbs as tools (terminal_*, run_command, operation_*, message_*, events_*,
notice_*, interview_*, surface_*, backlog_*, ...) plus one `ui` tool for the window's editors,
viewers, panels, chats, dock and browser panels (`ui {domain: "help"}` lists its verbs).

## More

- `beaglectl exec '<PowerShell>'` returns the window session's objects as JSON (beagleterm-widgets).
- `beaglectl fleet lease e2e-windows -- <cmd>` takes turns on a shared machine (beagleterm-fleet).
- `beaglectl agents setup --agent claude|codex|opencode|gemini|copilot` registers the skills and the
  MCP server with an agent CLI; `beaglectl plugin install` does it for Claude Code.
