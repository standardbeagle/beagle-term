---
name: beagleterm-agent-teams
description: BeagleTerm terminals are tmux panes - TMUX and TMUX_PANE are set and a built-in tmux answers split-window, send-keys, capture-pane, list-panes and kill-pane, opening each new pane as a tile in the BeagleTerm window. Use when spawning teammates or sub-agents into panes (Claude Code agent teams, tmux-driving tools), when tmux behaves unexpectedly inside BeagleTerm, or when a tmux command is unsupported.
---

# Agent teams and the built-in tmux

Inside a BeagleTerm terminal you are in a tmux pane as far as any program can tell:

- `TMUX` and `TMUX_PANE` (`%N`) are set, and a `tmux-shim/` directory is first on PATH.
- `tmux` there is beaglectl answering as tmux (also reachable as `beaglectl tmux …`).
- A new pane opens as a tile split beside the leader on the same desktop, and focus stays on the
  leader. Splitting is two-way only, so further panes become taskbar tabs; they still run and can
  be driven.

So Claude Code agent teams and other tmux-aware tools spawn their teammates into visible BeagleTerm
panes with no setup. Use ordinary tmux commands.

## Supported

    tmux split-window [-h|-v] [-c dir] [-P -F '#{pane_id}'] [cmd...]   # new pane; -P prints its id
    tmux respawn-pane -k -t %3 [cmd...]
    tmux send-keys -t %3 'make test' Enter      # named keys, -l literal, -H hex, -N repeat
    tmux capture-pane -p -t %3                  # the pane's screen as text
    tmux list-panes -F '#{pane_id} #{pane_current_command}'
    tmux kill-pane -t %3                        # -a: every pane but this one
    tmux display-message -p '#{pane_id}'
    tmux select-pane -T 'reviewer' -t %3        # sets the pane (tab) title
    tmux show-options -v default-shell
    tmux has-session

`display-message -p` formats: `#{pane_id} #{window_id} #{pane_index} #{pane_pid}
#{pane_current_command} #{pane_current_path} #{pane_width} #{pane_height} #{pane_title}
#{pane_active} #{session_name}`, and the conditional `#{?cond,a,b}`.

BeagleTerm extensions (tmux has no such commands, so nothing a real tmux user expects changes):

    tmux list-panes -a -F '#{pane_id} #{beagle_state} #{beagle_unread}'   # every window, plus beagle_* vars
    tmux send-message -t @1 'tests pass'        # to the team's mailboxes; -T types it, -r <id> replies
    tmux read-messages -w 60                    # this pane's mailbox; -p peeks
    tmux wait-for done / wait-for -S done       # real tmux channels (-L / -U lock and unlock)

`#{beagle_process_id} #{beagle_address} #{beagle_state} #{beagle_kind} #{beagle_accepts_typed}
#{beagle_unread} #{beagle_desktop}` work in any `list-panes -F`. See the beagleterm-messaging skill.

Layout and style commands (`select-layout`, `resize-pane`, `set-option` for styles …) are accepted
and do nothing.

## Not tmux

- Bare `tmux`, `tmux new-session` and `tmux attach` pass through to a real tmux when one is
  installed. A session started that way is a real tmux and its panes are not BeagleTerm tiles.
- A pane is a BeagleTerm terminal: `beaglectl term list` shows it, and `beaglectl term read|send|wait`
  work on it too (see the beagleterm-terminals skill). Prefer `term wait --until idle|needs-input`
  over polling `capture-pane` to know when a teammate is done or blocked.
- Opt out for one terminal or program with `BEAGLE_FAKE_TMUX=off`.
- Development builds do not ship the shim in their WSL/SSH payloads; packaged builds do. If `TMUX`
  is unset in a remote terminal, that is why.
