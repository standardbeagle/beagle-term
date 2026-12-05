---
name: beagleterm-messaging
description: Send messages between processes and agents running in BeagleTerm terminals, read and acknowledge your mailbox, broadcast to a team, and synchronise on wait-for channels, with beaglectl msg, tmux send-message/read-messages/wait-for, or the process_list, message_send, message_read and message_ack MCP tools. Use when coordinating with a teammate or sub-agent in another BeagleTerm terminal or pane, handing off work, or asking another agent a question without typing into its prompt.
---

# Process messaging

Every BeagleTerm terminal is a process the session server knows by its `processId` (and, when it is
a tmux pane, by its `%N` pane id), and you are one of them (`BEAGLE_PROCESS_ID`, `TMUX_PANE`).
Processes can leave each other messages through the daemon. A message waits in the recipient's
mailbox until it is read, so it survives the recipient being busy, the window closing and the GUI
reconnecting. It does not survive a restart of the session server: mailboxes live in its memory.

## Mailbox or typed

- **Mailbox** (the default) never interrupts. Use it for anything that can run `beaglectl msg recv`
  or `message_read` — another agent with these tools, a script, you.
- **Typed** (`--typed`, `mode: "typed"`) types one line `[from %3 lead | m12] text` into the
  recipient's terminal and presses Enter. Use it only for a program that reads nothing but its own
  screen (an idle agent is already told it has mail: see the idle ping below). It is refused unless
  the target is at its prompt — idle, waiting on input, or working only in the background (its turn
  is over and only subagents, shells or monitors it started are still running: the prompt takes a
  line then) — (`--interrupt` overrides; `--when-ready` waits for it, see below), and for pipes
  processes that have no terminal.
- **Its Enter is sent on its own and confirmed**, for every typed message: an agent's input box reads
  a line and its Enter arriving together as a paste, and the Enter becomes a newline in the box. So
  the line goes in, Enter follows once the box shows it, and while the box still holds the line Enter
  is pressed again (up to 3 more times). The result says `enterPresses` and `submitted` (absent when
  there was no input box to read, e.g. a shell). `submitted: false` (reason `not-submitted`) is still
  `delivered`: the text IS in the box. Do not resend it; ask the user to press Enter.
- **Typed waits for the user's draft.** If the user is halfway through typing in that terminal,
  the send is held (even with `--interrupt`) until they press Enter or clear the line, or until a
  minute has passed since their last key. Then it goes in after their unsent text. `msg send`
  prints `[held 4.2s for the user's unfinished line]`; the result says `waitedForDraftMs` (and
  `draftExpired` when the minute ran out). It is not an error and not a hang: just wait for the
  call. `term send --enter` and `tmux send-keys … Enter` from an agent wait the same way.

## Typed when ready: `--when-ready`

`--typed` alone is refused (`busy`) while the target is working. Add `--when-ready` (MCP:
`when_ready: true`) and the session server holds the line instead, then types it when the target is
next idle or waiting on input and the user has no unsent line there:

    beaglectl msg send %2 "rebase onto main when you're done" --typed --when-ready
    beaglectl msg send %2 "status?" --when-ready --timeout 10m   # --when-ready implies --typed

- If the target is ready now it is typed now, and the result is the usual delivered one. Otherwise
  the answer is immediate: `queued` (`"queued": true`, `"reason": "queued"`). You do not have to stay
  connected; the server types it later.
- Its Enter is confirmed as above.
- Every typed rule is checked again at the moment it is typed: who holds the terminal, the user's
  Allow, the user's own unsent line. **The user's Allow question appears only then, when the target
  is ready — not when you send.** A queued result for a terminal the user's window holds says so
  (`"asksUser": true`); tell the user to expect the question later, not now.
- It is bounded: `--timeout` (default 30m, at most 24h; MCP `timeout_seconds`), 16 waiting per target
  (`queue-full`). Messages to one target are typed in the order you sent them.
- The outcome is never silent. Every held message ends in one `message.typed` event (watch it with
  `beaglectl events watch --type message.typed`): `outcome` is `typed` once the text went in — never a
  refusal after that — with `submit` `submitted`, `not-submitted` or `unconfirmed`. Unless it was typed
  and submitted you get a note in your own mailbox from `beagleterm` saying what happened: typed but
  not submitted (do not resend it), or not typed because `timed-out`, `exited` (the target ended
  first), `draft-present` (the user's unsent line was there the whole time), `held`, `user-held`,
  `user-declined`, `user-no-answer`, `no-terminal`.
- It lives in the session server's memory, like a mailbox: a restart of the server drops it.

## The idle ping: "[beagleterm] N unread messages"

When you are an agent sitting idle at your prompt and mail is waiting for you, BeagleTerm types one
line into your terminal and presses Enter:

    [beagleterm] 2 unread messages from %9 claude, %4 lead (m7, m8): read them with message_read (or beaglectl msg recv)

It is not a message and not the user: it means **call `message_read` (or `beaglectl msg recv`) now**
and act on what you find. Nothing to answer to the line itself.

- It comes once per batch. If you do not read, you are not pinged again until new mail arrives;
  reading or acking re-arms it for whatever you left unread.
- It is typed only when your terminal is idle — never while you are working, never at a question
  (needs-input), never over a line the user has not sent, and never into a plain shell. Only agents
  whose questions BeagleTerm can recognise (Claude Code, Codex, Gemini) are pinged; others (opencode,
  aider, …) are not — poll `message_read` yourself, or ask senders to use `--typed`.
- A sender who does not want the recipient woken passes `--no-ping` (`message_send` `no_ping: true`).
  The user can switch it off for a whole session server with `BEAGLE_MAILBOX_PING=off`.

So you do not need `--typed "check your mailbox"` to wake an idle agent: a mailbox message does it.

## Commands

    beaglectl msg list                      # who you can message: address, window, state, typed?, unread
    beaglectl msg send %2 "review src/x.go" # to a pane; @1 = every pane in window @1 but you; * = everyone
    beaglectl msg send %2 "check your mailbox" --typed   # --interrupt, --force <clientId|user>
    beaglectl msg send %2 "next task: ..." --typed --when-ready   # type it when %2 is next ready
    beaglectl msg send %2 "fyi, no rush" --no-ping       # mailbox, without the idle ping
    beaglectl msg recv --wait 300           # read and remove; waits for the first message (124 on timeout)
    beaglectl msg peek                      # read without removing, then:
    beaglectl msg ack m12 m13               # remove what you handled (or --all)
    beaglectl msg reply m12 "done, see PR"  # to the sender, in the same thread
    beaglectl msg channel signal build-done # tmux wait-for channels: signal | wait | lock | unlock

Addresses are a `%N` pane id, a `processId`, `@N` (a window: the whole team), `*`, or a unique name
(the pane title). Every command takes `--json`; `beaglectl msg --help` lists the flags.

Inside a terminal you are always that terminal: the daemon knows it from a secret in your
environment (`BEAGLE_PROCESS_TOKEN` — never print or pass it on), and a `--from`/`--as` naming
another terminal is refused. Outside a BeagleTerm terminal you are no terminal at all: you can send
(as a plain client) but have no mailbox to read.

`msg list` marks your own row `(you)` (`"you": true` in `--json` and `process_list`).

A typed message into a pane of your own tmux session or the terminal you report to is delivered
whoever holds it. Anything else that another client holds is refused, never retried for you:
- `held` names another agent's client id. Tell the user before repeating with
  `--force <clientId>` (MCP: `force`), or use the mailbox.
- `user-held` means the user's window holds it. Use the mailbox, or resend with `--force user`
  (MCP: `force: "user"`), which only shows them an Allow / Deny question in the window (60s to
  answer). Every typed result carries a `note` saying this, in words.

## In tmux

`tmux` inside BeagleTerm is BeagleTerm, so a team spawned with tmux can also use:
`tmux list-panes -a -F '#{pane_id} #{beagle_state} #{beagle_unread}'`,
`tmux send-message -t @1 "text"` (`-T` typed, `-r <id>` reply), `tmux read-messages -w 60`, and
`tmux wait-for` with its real meaning.

## As MCP tools

    process_list     # processes you can message, with their activity state
    message_send     # mailbox by default; mode "typed" to type into a terminal; when_ready to hold it until ready
    message_read     # your mailbox; wait_seconds to wait, peek to keep
    message_ack      # mark peeked messages handled

## Working with a team

- Find teammates with `process_list`; tmux pane ids from the built-in tmux are the same `%N`
  addresses (see the beagleterm-agent-teams skill).
- Read with peek, act, then ack: a crash before the ack leaves the message for the next read.
- Pair a message with `beaglectl term wait <id> --until idle|needs-input` when you need to know
  that the recipient has finished, rather than polling its mailbox or screen.
