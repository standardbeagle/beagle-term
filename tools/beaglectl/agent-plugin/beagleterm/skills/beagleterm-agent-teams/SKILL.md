---
name: beagleterm-agent-teams
description: BeagleTerm terminals are tmux panes - TMUX and TMUX_PANE are set and a built-in tmux answers split-window, new-window, send-keys, capture-pane, list-panes, select-layout, resize-pane and kill-pane, opening each new pane as a tile in the BeagleTerm window and each new window as a desktop. Use when spawning teammates or sub-agents into panes (Claude Code agent teams, tmux-driving tools), when tmux behaves unexpectedly inside BeagleTerm, or when a tmux command is unsupported.
---

# Agent teams and the built-in tmux

Inside a BeagleTerm terminal you are in a tmux pane as far as any program can tell:

- `TMUX` and `TMUX_PANE` (`%N`) are set, and a `tmux-shim/` directory is first on PATH.
- `tmux` there is beaglectl answering as tmux (also reachable as `beaglectl tmux …`).
- A new pane opens as a tile in the desktop's pane layout, split from the pane it targets the way
  tmux would (`-h` side by side, `-v` stacked, `-p`/`-l` size, `-b` before). Up to 12 panes tile
  a desktop; past that a pane becomes a taskbar tab, still running and drivable.
- A tmux window is a BeagleTerm desktop: `new-window` (and `new-session -d`) opens one, named by
  `-n`, and `-t <name>` targets it afterwards. It becomes the active tab only when the BeagleTerm
  window has focus and `-d` was not given; otherwise its tab lights up.

So Claude Code agent teams and other tmux-aware tools spawn their teammates into visible BeagleTerm
panes with no setup. Use ordinary tmux commands.

## Supported

    tmux split-window [-h|-v] [-b] [-d] [-p 30 | -l 40|40%] [-t %3] [-c dir] [-P -F '#{pane_id}'] [cmd...]
    tmux new-window -n fleet [-d] [cmd...]      # a new desktop; new-session -d -s name does the same
    tmux select-layout -t fleet tiled           # even-horizontal even-vertical main-vertical main-horizontal tiled
    tmux select-pane -t %3 | -L|-R|-U|-D        # move the keyboard to a pane
    tmux resize-pane -t %3 -x 40% | -y 12 | -R 5 | -Z   # size, nudge, or zoom (toggle)
    tmux swap-pane -s %3 -t %4                  # or -D / -U with the next / previous pane
    tmux break-pane -s %3 [-n name] [-d]        # the pane moves to a desktop of its own
    tmux join-pane -s %3 -t %4 [-h] [-l 30%]    # and back (move-pane is the same)
    tmux rename-window -t fleet web
    tmux list-windows                           # every window (desktop) with live panes
    tmux respawn-pane -k -t %3 [cmd...]
    tmux send-keys -t %3 'make test' Enter      # named keys, -l literal, -H hex, -N repeat
    tmux capture-pane -p -t %3                  # the pane's screen as text
    tmux list-panes -F '#{pane_id} #{pane_current_command}'
    tmux kill-pane -t %3                        # -a: every pane but this one
    tmux display-message -p '#{pane_id}'
    tmux select-pane -T 'reviewer' -t %3        # sets the pane title, shown in its header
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

As in tmux, a command with no `-t` after `new-window` or `split-window` (without `-d`) means the
new pane, so this opens six titled htops tiled on their own desktop:

    tmux new-window -n fleet htop
    for h in web db cache q1 q2; do tmux split-window -t fleet "ssh -tt $h htop"; tmux select-pane -T $h; done
    tmux select-layout -t fleet tiled

Reading commands (`display-message`, `list-panes`, `send-keys`, `capture-pane`) with no `-t` still
mean your own pane. Style commands (`set-option` for styles, borders …) are accepted and do nothing.
Flags BeagleTerm cannot honour are refused with a tmux-style error rather than ignored: custom layout
strings, `select-pane -m/-M/-e/-d`, `resize-pane -M/-T`, `split-window -I`, and the marked pane
(`join-pane` needs `-s`).

## Not tmux

- Bare `tmux`, an attached `tmux new-session` and `tmux attach` pass through to a real tmux when
  one is installed. A session started that way is a real tmux and its panes are not BeagleTerm tiles.
- A pane is a BeagleTerm terminal: `beaglectl term list` shows it, and `beaglectl term read|send|wait`
  work on it too (see the beagleterm-terminals skill). Prefer `term wait --until idle|needs-input`
  over polling `capture-pane` to know when a teammate is done or blocked.
- Opt out for one terminal or program with `BEAGLE_FAKE_TMUX=off`.
- Development builds do not ship the shim in their WSL/SSH payloads; packaged builds do. If `TMUX`
  is unset in a remote terminal, that is why.
