---
name: beagleterm-window
description: Show the user a file, a diff or git state in the BeagleTerm window instead of cat-ing it into the terminal - open a file at a line in an editor overlay, read or replace its buffer, have the user edit a file and wait (EDITOR=beaglectl edit --wait), offer a diff, open an image or document in a viewer, git status/log panels, agent chat overlays, the dock, and a screenshot of the window - from any host's terminal with beaglectl editor|viewer|edit|panel|chat|overlay|dock|screenshot or the `ui` MCP tool. Use when you want the user to look at or review a file, a change you made, a diff or git state, need to read or change what they have open in an editor, want the user to write or edit a file, want to tidy what is open over a desktop, or need to SEE the window to diagnose a UI problem.
---

# Editors, viewers, panels, chats and the dock

These verbs drive the BeagleTerm window the way `tmux` drives panes. They go through THIS host's
session server to the window holding your terminal, so they work the same from a local, WSL or SSH
terminal. The window must be open; without one every verb fails with reason `no-window`.

What you open lands on the desktop holding your terminal (else the active one); add
`--desktop <id|name>` to choose. A file path names a file on the host you are running on, and a
relative path is taken against your working directory.

## Instead of printing

| Instead of... | Do |
|---|---|
| `cat src/app.ts` or pasting 80 lines for the user to read | `ui {domain: "editor", cmd: "open", args: {path: "src/app.ts", line: 40}}` |
| pasting a diff of what you changed | `beaglectl edit --git HEAD src/app.ts` (the user opens the diff from the offer) |
| "please edit PLAN.md and tell me when done" | `beaglectl edit --wait PLAN.md` |
| describing a screenshot or diagram file | `ui {domain: "viewer", cmd: "open", args: {path: "out/diagram.png"}}` |
| pasting `git status` / `git log` | `ui {domain: "panel", cmd: "open", args: {kind: "gitStatus"}}` |

## Editors

    beaglectl editor open src/main.go --line 40 --column 3   # opens beside you, or focuses it if open
    beaglectl editor list                                    # id, path, desktop, host, dirty
    beaglectl editor read main.go                            # the buffer, unsaved edits included
    beaglectl editor write main.go --text "new contents"     # replaces the buffer, leaves it UNSAVED
    git show HEAD:main.go | beaglectl editor write main.go   # the text can come on stdin
    beaglectl editor save main.go
    beaglectl editor close main.go

An id-or-path argument that looks like a path (`./x`, `src/x`, an existing file) is sent as a path;
anything else is an id, and the window also matches it against the end of an open path. `write`
leaves the change unsaved on purpose: the user sees it and decides. `close` refuses an editor with
unsaved changes (reason `dirty`) and never discards them for you: save it, or ask the user to
close it in the window.

### Have the user edit a file and wait for it

    beaglectl edit --wait PLAN.md          # offers it; returns when the user closes the editor
    EDITOR="beaglectl edit --wait" git commit   # git, crontab, an agent's external editor

This is the open Program Open/Edit Protocol (docs/protocols/program-edit.md): the editor is never
opened for the user - they open it from the offer on your terminal, edit, save, close. Exit 0 when
they saved or closed it, 1 when the file changed underneath or the request ended. Where the protocol
is not available it runs `$PROGRAM_EDIT_EDITOR`, else `vi`, in the terminal. Without `--wait`,
`beaglectl edit FILE` only offers the file to look at.

If the file changes on disk while the user edits it, saving shows them the conflict and they choose:
overwrite it with theirs, reload it, or cancel the edit and keep their draft in the editor. A cancel
is the `conflict` outcome (exit 1 from `--wait`): read the file again before you use it. An open
editor stays bound to its round across a window reload.

### Show the user a diff

    beaglectl edit --git HEAD src/app.ts            # the file at a revision -> the file now
    beaglectl edit --against plan.old.md plan.md    # another file -> the file

An offer, like `beaglectl edit FILE`: it returns at once, and the user opens the diff from the offer
on your terminal. Both sides are read on this host only when they open it. `--git` takes one
revision name (`HEAD~2`, `main`, a hash) and needs `git` on this host.

## Viewers

    beaglectl viewer open docs/diagram.png
    beaglectl viewer open out/clips --panel     # beside your terminal, not over it
    beaglectl viewer list
    beaglectl viewer close diagram.png

A viewer opens over the desktop. With `--panel` it is a pane beside your terminal instead, so the
user can keep typing to you while a video plays. Use it for anything the user will watch or read
while they answer you: videos, recordings, screenshots, a folder of results. A folder panel lists
the folder; the user clicks a file in it to open that file in a pane beside it.

## Widget panels

Git views and other widget panels, bound to a repository on this host:

    beaglectl panel kinds                       # what can be opened, and which kinds need a repo
    beaglectl panel open gitStatus --repo .     # repo defaults to your terminal's working directory
    beaglectl panel list
    beaglectl panel read <id>                   # the data the panel shows, as JSON
    beaglectl panel refresh <id>
    beaglectl panel close <id>

## Agent chats, overlays and the dock

    beaglectl chat open claude                  # acp | claude
    beaglectl chat open acp --agent copilot     # ACP agent: copilot, agy, opencode (default), codex, cursor or any ACP command
    beaglectl chat open acp --agent agy --permission accept-edits   # ask | accept-edits | allow-all
                                                # allow-all asks the user in the window first (Allow/Deny);
                                                # declined, the call fails with reason refused
    beaglectl chat open claude --cwd ../api     # start the agent in another directory (acp, claude)
    beaglectl chat list
    beaglectl chat close <id>
    beaglectl overlay list                      # everything open over a desktop: editor, viewer, panel, chat, browser, dock
    beaglectl overlay focus <id>                # bring one forward
    beaglectl dock list                         # docked terminals, their columns, and whether the dock shows
    beaglectl dock move <process> compact       # into a dock column: id, 1-based position, or type
    beaglectl dock show | hide

The dock sits beside the desktop's tiles as columns. A `preview` column shows each terminal's live
screen, scaled to the column; a `compact` column shows a small icon with the terminal's state ring,
status mark and badges (questions, messages, CPU/memory, `activity_report` badges). Move what needs
watching to a preview column and what can wait to a compact one. The user adds, removes and retypes
columns. To move a terminal into or out of the dock use `beaglectl desktop dock|undock`
(beagleterm-desktops); `desktop dock --column` and `dock move` both pick its column.
Browser panels have their own verbs: `beaglectl browser …` (beagleterm-browser).

## Screenshot of the window

To see what the user sees — a layout bug, a dialog, a widget that renders wrong:

    beaglectl screenshot                              # ./beagleterm-<time>.png, at most 1600 px wide
    beaglectl screenshot --out ui.png --max-width 1200
    beaglectl screenshot --desktop work               # shows that desktop for the capture, then switches back

It prints the file's path, size in pixels and bytes (`beaglectl window screenshot` is the same verb).
Only the BeagleTerm window is captured, never the rest of the screen; the user sees a toast saying
who took it, and the capture is logged. `--desktop` needs the window to have focus (it will not
switch tabs behind the user's back) and fails otherwise; omit it to capture what is showing. The
window must not be minimized. Only a Windows GUI can capture today; elsewhere the reason is
`unsupported`.

## Errors

A refusal prints the daemon's message and its reason, and exits nonzero (125 for `not-found`):
`no-window` (no BeagleTerm window is open), `timeout` (the window did not answer; `--timeout <s>`
waits longer, up to 120), `not-found`, `ambiguous` (use an id from `list`), `dirty`, `refused`,
`unsupported`, `invalid`. Never retry a `dirty` or `refused` close by other means.

## As MCP tools

The `beagleterm` MCP server has ONE tool for all of this and for browser panels, `ui`:

    ui {domain: "help"}                                    # every domain's cmds and args
    ui {domain: "editor", cmd: "open", args: {path: "src/main.go", line: 40}}
    ui {domain: "editor", cmd: "write", args: {id: "<id>", text: "..."}}
    ui {domain: "panel", cmd: "read", args: {id: "<id>"}}
    ui {domain: "dock", cmd: "hide"}
    ui {domain: "window", cmd: "screenshot", args: {maxWidth: 1200}}   # answered as an image you can see

`domain` is editor, viewer, panel, chat, overlay, dock, window or browser; `cmd` is a verb above; `args`
are the flags above without `--`. Ask `help` instead of guessing: an unknown cmd is refused with
that domain's verb list. Optional `timeoutMs` and `host` sit beside `args`. Relative paths are taken
against the MCP server's working directory.
