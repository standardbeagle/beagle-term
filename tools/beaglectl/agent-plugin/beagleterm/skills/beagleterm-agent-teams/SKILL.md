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

Instead of running a helper agent in a hidden background shell, split a pane for it: the user can
watch it, answer it and stop it, and you talk to it through its mailbox (beagleterm-messaging).

To start a known specialist as a teammate, use an agent template instead of spelling out its
command line and role: `beaglectl templates` lists them, and
`beaglectl term split --template reviewer "Review src/x.rs only."` opens it in a pane beside yours
(`--down` stacks it; MCP: `terminal_split` with `template` and `task`). The task is passed as one
argument, never through a shell. See the beagleterm-operations skill.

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
    tmux kill-pane -t %3                        # -a: every pane of %3's window except %3 (see Scope)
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

**Talk to a teammate through its mailbox, not with `send-keys`.** `send-keys` is for driving a program
(starting the teammate, answering a menu). To give a running agent a task or a question, use
`tmux send-message` / `beaglectl msg send` / `message_send`. The beagleterm plugin's hooks hand the
mail to a Claude Code teammate at its next tool call, prompt or stop, with nothing typed. Text typed
into its prompt reads to it as the user, and races the user's own keys. A message carries no user
authority, and the receiving agent is told so.

Teammates on other machines work the same way. `beaglectl msg peers --agents` lists every agent on
every host the BeagleTerm window is connected to, and `beaglectl msg send buildhost3/agnt-34 "…"` (or
`message_send` with `to: "buildhost3/agnt-34"`) reaches one. Replies route back by themselves. With no
BeagleTerm window open, a cross-host send is refused (`no-window`) and the error names the host.

As in tmux, a command with no `-t` after `new-window` or `split-window` (without `-d`) means the
new pane, so this opens six titled htops tiled on their own desktop:

    tmux new-window -n fleet htop
    for h in web db cache q1 q2; do tmux split-window -t fleet "ssh -tt $h htop"; tmux select-pane -T $h; done
    tmux select-layout -t fleet tiled

The same holds for `kill-pane` and `respawn-pane`: `tmux split-window \; kill-pane` ends the new
pane, not yours. Reading commands (`display-message`, `list-panes`, `send-keys`, `capture-pane`)
with no `-t` still mean your own pane.

Unlike tmux, `kill-pane`, `respawn-pane` and `send-keys` refuse a blank `-t ""` (`can't find pane: `): it is
an unset variable, not your own pane. Leave `-t` out to mean the current pane.

## Scope: what kill-pane may end

Every BeagleTerm terminal is a pane, so `%N` and `@N` can name a terminal on any desktop, and
`list-panes -a` / `list-windows` show them all. Ending one is therefore scoped to your **session**:
the terminal you run in plus every pane split from it and every window opened (`new-window`,
`break-pane`) from those. The session server decides; the rule is the same for `kill-pane`,
`respawn-pane -k` and the source of `join-pane` / `move-pane`:

- Your own pane: always.
- A pane of your session: yes — a leader kills and respawns its own teammates — except the
  session's **leader** (the terminal the team started in, your user's own tile) and a pane another
  client (a second BeagleTerm window) holds.
- Anything else — another desktop's terminal, another session's panes, headless or not: refused,
  whether named as `%N`, `@N`, a window name or a process id. A cleanup loop over `list-panes -a`
  ends only your own session's panes.

A refusal is an error naming the pane and why (`refused: pane %7: it is in another session`).
`kill-pane -a` keeps the target, the window's leader, the session's leader and any pane it may not
end, ends the rest and prints `kill-pane: kept %1 (the window's leader)` for each it kept. To end a
terminal outside your session on purpose, use `beaglectl term kill <id>` (a terminal the user's
window holds needs the user's Allow — see the beagleterm-terminals skill, Ownership).

Only a pane of the session can open new panes in a session the user's window holds: `split-window`
and `new-window` work from inside your team's panes, and are refused from anywhere else.

Window and session names are not tmux's: `:N` and `sess:N.M` name window `@N` (window numbers are
pane numbers, daemon-wide), and the session part is ignored. `tmux -L name …` and `tmux -S path …`
name a tmux server of your own, never BeagleTerm's panes: they go to a real tmux when one is
installed and are refused otherwise. Style commands (`set-option` for styles, borders …) are accepted and do nothing.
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
