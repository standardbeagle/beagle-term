---
name: bctl
description: The map of BeagleTerm for an agent running in one of its terminals - which window feature to reach for instead of printing text (questions, notices, panels, browser, editor, mailbox, secrets, panes), plus bctl basics to list, read, type into and wait on terminals and run commands that outlive you. Use when you are about to show the user something, report back, summarize results, ask whether to proceed, wait for something, open a page or file, hand work to another agent, or drive another terminal in BeagleTerm.
---

# bctl

You are running inside BeagleTerm: the window beside your terminal can show far more than text,
and the user often is not looking at your terminal. Before you print something for the user, pick
the surface that fits. Terminal prose scrolls away, cannot be answered in place, and never reaches
the Inbox or the user's phone.

| You are about to... | Use (MCP / CLI) | Skill |
|---|---|---|
| ask whether to proceed, or choose between options | `notice_post` with `question.options`, recommended first / `bctl notice post --option` | beagleterm-notices |
| ask about several decisions, or before writing a plan | `interview_ask`, one card per decision | beagleterm-interview |
| say you finished, are blocked, or need the user | `notice_post` (kind `update` or `action`) | beagleterm-notices |
| show a report or design page you wrote as HTML, with or without a question | `notice_post` with `html_file` / `bctl notice post --html-file` (never the viewer, a browser or your own server) | beagleterm-notices |
| summarize results, report back, show a plan or diff summary | `notice_post` body; `surface_ask` to get it approved | beagleterm-notices, beagleterm-surfaces |
| keep a short value in view (spend, quota, a watched build) | `status_set` / `bctl status set <key> <text>` | beagleterm-notices |
| give the user a one-click command in a folder's menu or the palette | `action_register` / `bctl action register <id> --title T --target folder -- <argv>` | beagleterm-actions |
| show a table, chart, test results or progress over time | `surface_post` / `surface_update`, `note_pin`, `widget_publish` | beagleterm-surfaces |
| show a dev server, a web page, a preview or an OAuth sign-in | `bctl open`, `ui {domain:"browser"}` | beagleterm-browser |
| see which Claude account is running out, or put up the card that switches it (the user presses, never you) | `bctl claude accounts`, `bctl claude card` | bctl claude --help |
| start a project's dev server | `serve_list` / `serve_run`, `bctl serve run dev` | beagleterm-browser |
| see a project's pull requests, their checks, its issues and its worktrack tasks, without polling gh | `project_work` / `bctl project work` | bctl project --help |
| see what waits for the user and what an agent should pick up, on the host or in one project | `project_attention` / `bctl project attention` | bctl project --help |
| see every project of a host at once: what is under way, how far each piece is, what is likely to merge next | `project_overview` / `bctl project overview` | bctl project --help |
| read the user's goals, or suggest which one your work serves (the user decides) | `project_goals`, `project_goal_suggest` / `bctl project goals`, `bctl project suggest-goal` | bctl project --help |
| see what each machine has free, what runs and waits there and when that ends | `machine_outlook` / `bctl machines` | bctl machines --help |
| see what each AI account has left and when it runs out or fills up | `account_outlook` / `bctl accounts` | bctl accounts --help |
| show the user a file, a diff or git state | `ui {domain:"editor"}`, `bctl edit --git HEAD f` | beagleterm-window |
| run a build, test or server that takes a while | `run_command`, then `events_watch` / `operation_wait` | beagleterm-operations |
| keep a long-running program on, through crashes and reboots | `service_add`, `service_list` / `bctl service add` | beagleterm-operations |
| ask or tell another agent something | `message_send`, `message_read` (never type into its prompt) | beagleterm-messaging |
| use an API key or token | `secret_list`, `run_command` with `secrets` | beagleterm-secrets |
| spawn a helper agent | `tmux split-window`, `terminal_split` with a template | beagleterm-agent-teams |
| fold, reorder, reword or drop commits, or move a branch to a new base | `history_draft`, `history_propose`, `history_apply` in place of `git rebase -i`: the user sees the result and allows it; `history_test` and `history_test_results` run the tests on each new commit before that | the tools' descriptions |
| queue work for later | `backlog_add` | beagleterm-backlog |
| catch up on an old branch, PR or worktree, or clean out stale ones | still needed? then drop or rebase, one `notice_post` question | beagleterm-catch-up |

When what you post is about another terminal than yours, name it (`terminal` / `--terminal`): "Go to
terminal" then goes there.

Keep normal terminal output for your own working notes. Anything the user must read, answer or act
on goes to the window too.

Most bctl commands talk to the BeagleTerm session server, so they work with the window closed and
on any host you can reach; they take `--host wsl://[Distro]` or `--host ssh://[user@]host[:port]`
(or BEAGLE_HOST). `exec`, `var`, `list`, `status` alone, `widget <id>`, `send`, `report` and
`term split` go to the window: it must be running, and they take no `--host`. A few more commands
take no `--host` (a command's `--help` lists its flags). Output is JSON unless a command says
otherwise; the exit status carries the outcome.

## What works here

    bctl capabilities --json   # versions, verbs, features; whether the session server and window are reachable

It says whether the session server and the window are reachable and which features work there
(exit 0 even when the daemon is not reachable). MCP: `beagleterm_capabilities`.

## Find a terminal

    bctl term list                 # every live terminal and its state
    bctl term list --needs-input   # only the ones waiting on a person

State is one of needs-input, working, idle, exited. Ids are the processId values this prints.

## Drive it

    bctl term read <id>                     # the visible screen as text
    bctl term send <id> "text" --enter      # type, then press Enter
    bctl term key <id> esc                  # keys: enter esc tab up down ctrl-c ...
    bctl term wait <id> --until idle --timeout 120
    bctl term kill <id>
    bctl term rename <id> "build"          # its name everywhere; kept by its daemon
    bctl term split <id>                   # show it beside the foreground terminal (--off closes)
    bctl desktop new fleet                 # a new tab, from any host (desktop list|move|dock|focus ...)

To answer an interactive program: send or key, then `term wait --after-change`, then read. If a call is
refused because another client holds the terminal, say so rather than forcing it.

wait exits 0 when the state is reached, 124 on timeout, 125 when there is no such terminal.

## Run something that outlives you

    bctl op start --cwd <dir> --wait -- <cmd> [args]   # mirrors the command's exit code
    bctl op start --end-with-parent -- <cmd> [args]    # opt-in: ends when your terminal ends
    bctl op list --running
    bctl op get <id>
    bctl op wait <id> --timeout 300
    bctl op cancel <id>

If the session server stops while it runs, it stays ended (state `cut-off`, `op wait` exits 122) and never runs again
by itself. `--rerun` asks for that, for something meant to keep running or safe to run twice. See the
beagleterm-operations skill.

## Message another process

    bctl msg list                        # every process you can message, with its state
    bctl msg send %2 "text"              # into its mailbox; --typed types it into its terminal
    bctl msg recv --wait 300             # read your mailbox, waiting for a message

Prefer the mailbox for an agent: typing interrupts it. See the beagleterm-messaging skill.

Who started a process or tman run, here or on another machine (its terminal, agent, project, pane),
traced through ssh hops too:

    bctl provenance buildhost3 8fa04d6258edba86   # host, then a pid or a tman run id

## Write a time the user reads

    bctl formats            # their locale, time zone, clock and first day of the week; --json for a program

This host may be in another zone than the person reading. Write local times with their zone, never
`Z` or UTC, in anything a person reads. In a notice or a surface write a `time:` link
instead (`[19:55 UTC](time:2026-12-23T19:55:00Z)`): each window shows it as its reader's own time. `BEAGLE_TIME_ZONE`, `BEAGLE_LOCALE` and `BEAGLE_HOUR_CYCLE`
hold the same values as they were when the terminal opened.

## Pages close by themselves

A page or panel you post closes itself once the user has answered it, and its answer stays in the history. One nobody
answered stays. Keep an answered one only for a reason you state: `bctl surface post ... --keep "<why>"`.

## Wait for what happens next

    bctl events watch --select pane:%2 --type process.exited --count 1 --timeout 600
    bctl events query --since 1h --type operation.finished

Terminals starting, changing state, ending a turn or exiting; messages, operations, desktops and
panes; and custom events (`bctl events emit`). See the beagleterm-operations skill.

## Tell the user what must not scroll away

    bctl notice post --key build --title "Build: green" --body "All tests passed."
    bctl notice post --title "Which database?" --option pg=Postgres --option sqlite=SQLite --recommend pg

The same `--key` updates a notice in place; `bctl notice wait <id>` reads the answer. Several
decisions go to `bctl interview ask`, one card each - never a "Decide" list in a body. See
beagleterm-notices and beagleterm-interview.

## Queue work for another agent

    bctl backlog add -- Fix the flaky login test in tests/auth.spec.ts
    bctl backlog list

Queues an agent session (claude or agy) for the project instead of starting it now; the session
server starts it in its own terminal when there is room, highest priority first, unless the user
paused the backlog (MCP: backlog_add, backlog_list). See the beagleterm-backlog skill.

## Say what you are doing

Inside a terminal BeagleTerm started, an agent hook can report its state so the dock and the status
bar show it: `bctl activity report --state needs-input|working|idle` (uses BEAGLE_PROCESS_ID).
`bctl hooks install claude` wires that up for you.
When your turn ends and you need the user to type something at your own prompt (a slash command, a
login), report `needs-input` yourself with `--evidence "type /login here"`, before your closing
message. It stands until the user has typed there, and keeps a backlog item's terminal from closing.

## Come back after a restart

`bctl resume set [--cwd DIR] -- PROGRAM ARGS...` tells your terminal how to start you again
after a session server restart (`bctl resume clear` forgets it). Claude Code needs nothing: the
plugin's SessionStart hook records its own `--resume`.

## As MCP tools

    claude mcp add beagleterm -- bctl mcp

exposes the same verbs as tools (terminal_*, run_command, operation_*, message_*, events_*,
notice_*, interview_*, surface_*, backlog_*, ...) plus one `ui` tool for the window's editors,
viewers, panels, chats, dock and browser panels (`ui {domain: "help"}` lists its verbs).

## More

- `bctl exec '<PowerShell>'` returns the window session's objects as JSON (beagleterm-widgets).
- `bctl fleet lease e2e-windows -- <cmd>` takes turns on a shared machine (beagleterm-fleet).
- `bctl agents setup --agent claude|codex|opencode|gemini|copilot` registers the skills and the
  MCP server with an agent CLI; `bctl plugin install` does it for Claude Code.
