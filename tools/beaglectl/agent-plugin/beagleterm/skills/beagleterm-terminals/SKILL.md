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
    beaglectl term key <id> esc                  # enter esc tab space backspace up down left right
                                                 # home end pgup pgdn ctrl-<letter> (ctrl-c interrupts)
    beaglectl term wait <id> --until idle --timeout 120
    beaglectl term wait <id> --until needs-input --after-change
    beaglectl term kill <id>                     # ends it; cannot be undone

`term wait` exits 0 when the state is reached, 124 on timeout, 125 when there is no such terminal.

`term kill` is the deliberate way to end any terminal by id: it refuses one another window holds
unless you pass `--force <holder>`. `tmux kill-pane` is narrower — it ends only panes of your own
session (see the beagleterm-agent-teams skill).

To answer an interactive program: `send` or `key`, then `wait --after-change`, then `read`.
Never poll `read` in a tight loop; `wait` blocks on the daemon.

## Arrange it in the window

    beaglectl term rename <id> "build"   # the tab's label (needs the window open)
    beaglectl term split <id>            # show it beside the foreground terminal
    beaglectl term split --off           # close the split

## Other hosts

Every `term` verb takes `--host wsl://[Distro]` or `--host ssh://[user@]host[:port]`; `BEAGLE_HOST`
sets the default. Without one it talks to the daemon of the machine you are on.

## Ownership

A terminal another client holds refuses input, and the error names the holder. Tell the user
rather than retrying with `--force <clientId>`: that client is a person or another agent.

## As MCP tools

The `beagleterm` MCP server (`beaglectl mcp`) has the same verbs: `terminal_list`, `terminal_read`,
`terminal_send`, `terminal_key`, `terminal_wait` (`after_change`), `terminal_kill`,
`terminal_rename`, `terminal_split`. Each takes an optional `host`.
