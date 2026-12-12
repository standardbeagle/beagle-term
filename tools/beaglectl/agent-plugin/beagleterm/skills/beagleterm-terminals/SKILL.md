---
name: beagleterm-terminals
description: List, read, watch, type into, wait on, rename, split and kill BeagleTerm terminals, and create read-only terminals that show a piped stream, with beaglectl term or the terminal_* MCP tools. Use when you need to see what another terminal or agent is doing, follow its screen as it changes, show a server's or log's output in its own pane, answer a prompt in it, wait until it needs input or goes idle, or show it beside yours, locally or on a WSL/SSH host.
---

# BeagleTerm terminals

Every terminal BeagleTerm opens belongs to its session server (daemon). The daemon keeps running
when the window closes, so these commands work with the window closed and from any host the daemon
can reach. Inside a BeagleTerm terminal `beaglectl` is already on PATH and `BEAGLE_PROCESS_ID`
names the terminal you are in.

To talk to another AGENT, send to its mailbox (beagleterm-messaging) rather than typing into it with
`term send`; typing is for programs that read only their screen. To show the user a server's output,
put it in its own read-only terminal (below) rather than pasting its log.

## Find one

    beaglectl term list                  # every live terminal: processId, command, state
    beaglectl term list --needs-input    # only the ones blocked on a person

State is one of `needs-input`, `working`, `idle`, `exited`. The id every other verb takes is the
`processId` this prints.

## Read and drive it

    beaglectl term read <id>                     # the visible screen as plain text (full-screen programs too)
    beaglectl term read <id> --json              # the daemon's full preview reply
    beaglectl term send <id> "text" --enter      # type text, then press Enter
    beaglectl term send <id> --enter -- ls --host  # after --, every word is text (flags too)
    beaglectl term key <id> esc                  # enter esc tab space backspace up down left right
                                                 # home end pgup pgdn ctrl-<letter> (ctrl-c interrupts)
    beaglectl term wait <id> --until idle --timeout 120
    beaglectl term wait <id> --until needs-input --after-change
    beaglectl term kill <id>                     # ends it; cannot be undone

`term wait` exits 0 when the state is reached, 124 on timeout, 125 when there is no such terminal.

`term kill` is the deliberate way to end any terminal by id: it refuses one another client holds
(see Ownership). `tmux kill-pane` is narrower — it ends only panes of your own session (see the
beagleterm-agent-teams skill).

A `send` that presses Enter waits while the user has an unfinished line in that terminal - until
they send or clear it, or a minute after their last key - so yours never submits theirs half-typed;
the reply then says `waitedForDraftMs`. Just let the call finish.

To answer an interactive program: `send` or `key`, then `wait --after-change`, then `read`.
Never poll `read` in a tight loop; `wait` blocks on the daemon.

## Follow it as it changes

    beaglectl term watch <id>                    # the screen, then each changed row, state change and the exit
    beaglectl term watch <id> --json             # the same as JSON lines, for a program to read
    beaglectl term watch <id> --json --styles    # rows also carry styled runs (colours, bold ...)
    beaglectl term watch <id> --count 5 --timeout 30

`term watch` is read-only: it never takes the terminal from whoever holds it, and the program never
waits for it. Every `--json` line has `type` and `seq`:

- `snapshot` - the whole screen: `cols`, `rows`, `lines` (one string per row), `cursor`
  (`row`, `col`, `visible`, 0-based), `alt` (alternate screen), `state`, `rev`, and `reason`:
  `start`, `resize`, or `gap` (you read too slowly; `lost` lines were dropped and this replaces them).
- `delta` - what changed since the line before: `changes` (`row`, `text`), plus `cursor` and `alt`
  only when they changed. Changes inside one 50 ms window arrive as one delta, latest text per row.
- `state` - the activity state moved: `from` -> `state` (`needs-input`, `working`, `idle`, `unknown`).
- `exit` - the terminal ended (`exitCode`). It is the last line; the command exits 0.

Rebuild the screen from the last `snapshot` plus the deltas after it. A jump in `seq` is always
followed by a `snapshot` with `reason` `gap`. Exits 124 on `--timeout`, 125 when there is no such
live terminal. A terminal cannot watch itself (`reason: self`): each line it printed would redraw
the screen it watches. A pipes process (a `/claude` chat's stream) has no screen to watch.

## Show a stream in a read-only terminal

    some-server 2>&1 | beaglectl term create --readonly --from-stdin --title web
    tail -f build.log | beaglectl term create --readonly --from-stdin --title build --desktop Dev
    ./job.sh | beaglectl term create --readonly --from-stdin --close-on-eof

`term create --readonly --from-stdin` makes a terminal that runs nothing: it shows the bytes piped in
(colours, cursor moves and full-screen redraws included) and prints its id as a JSON line
(`processId`, `readonly: true`). It is a terminal to everyone who reads it - `term list` (with
`readonly: true`), `term read`, `term watch`, the dock, a tile that repaints its screen on reattach -
but nothing can type into it: input from anyone, the window included, is refused with `read-only`.

- `--desktop D` asks the window to show it on that desktop; without it, it waits in the dock's
  Unplaced list. `--title` names its tab. `--cols` / `--rows` size its screen (default 120x40).
- When stdin ends, or this command dies, the feed ends. The terminal keeps its last screen and reads
  `idle` with evidence `feed ended` until someone closes it (`term kill <id>`, or closing its tile).
  With `--close-on-eof` it exits instead, once everything piped in is on its screen.
- Only the command that created it can feed it. A fast producer is slowed to the speed the terminal
  draws, never buffered without bound. A process token in the stream is masked like any terminal's.
- It carries the tag `beagle:readonly`, which only the daemon sets (`beaglectl tag` cannot add or remove
  it). A daemon restart ends the feed; the window then shows "feed ended with the daemon restart" with
  Dismiss only - nothing re-runs it, so stream again to get a new terminal.
- Programs that hold a connection to the daemon can do the same over JSON-RPC:
  `process.createReadonly`, then `process.feed {processId, data: <base64>, eof?}` - send each chunk
  after the previous reply (docs/features/readonly-terminals.md).

## Arrange it in the window

    beaglectl term rename <id> "build"   # its name on every surface (kept by its daemon)
    beaglectl term split <id>            # show it beside the foreground terminal
    beaglectl term split --off           # close the split
    beaglectl term split --template reviewer "<task>"   # START an agent template in a pane beside yours

## Other hosts

Every `term` verb takes `--host wsl://[Distro]` or `--host ssh://[user@]host[:port]`; `BEAGLE_HOST`
sets the default. Without one it talks to the daemon of the machine you are on.

## Ownership

A terminal another client holds refuses input, `kill` and the rest. Who holds it decides what
happens next:

- **The user's window** (the error says the user's window holds it, and names no id): only the user
  can allow it. Ask the user. If they agree, repeat the command with `--force user` (MCP:
  `force: "user"`); that only shows them an Allow / Deny question in the window, and the command
  goes ahead on Allow. Deny, dismissing it or a minute of silence refuses it — do not ask again
  unless they tell you to.
- **Another agent's client** (the error names its client id): tell the user before retrying with
  `--force <clientId>`; that client is another agent's work.

You never need `--force` to type into a pane of your own tmux session or into the terminal you
report to (`op start --report-to`): the daemon knows those are yours.

A command you start with `op start --report-to self` mails you when it needs input or exits. Start
it with `--end-with-parent` and it ends when your terminal does. `term split` spawns nothing; it
only shows an existing terminal beside yours.

BeagleTerm knows which terminal you are from a secret in your environment (`BEAGLE_PROCESS_TOKEN`),
not from any id you name. Never print, log or pass it on.

## As MCP tools

The `beagleterm` MCP server (`beaglectl mcp`) has the same verbs: `terminal_list`, `terminal_read`,
`terminal_send`, `terminal_key`, `terminal_wait` (`after_change`), `terminal_kill`,
`terminal_rename`, `terminal_split`. Each takes an optional `host`.

`terminal_watch` is `term watch` as a long-poll: call it with no `since` to get the screen at once,
then pass back the `since` it returned; the next call waits up to `wait_seconds` for the screen or
state to change (or the exit) and returns the whole screen with `changedRows`, `cursor`, `state`
and `exited`. It returns screens, not deltas: a tool call has no stream to carry them.
