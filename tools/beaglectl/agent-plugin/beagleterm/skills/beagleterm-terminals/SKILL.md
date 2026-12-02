---
name: beagleterm-terminals
description: List, read, type into, wait on, rename, split and kill BeagleTerm terminals with beaglectl term or the terminal_* MCP tools. Use when you need to see what another terminal or agent is doing, answer a prompt in it, wait until it needs input or goes idle, or show it beside yours, locally or on a WSL/SSH host.
---

# BeagleTerm terminals

Every terminal BeagleTerm opens belongs to its session server (daemon). The daemon keeps running
when the window closes, so these commands work with the window closed and from any host the daemon
can reach. Inside a BeagleTerm terminal `beaglectl` is already on PATH and `BEAGLE_PROCESS_ID`
names the terminal you are in.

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

## Arrange it in the window

    beaglectl term rename <id> "build"   # the tab's label (needs the window open)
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
