---
name: beagleterm-window
description: Open, read and close what the BeagleTerm window shows beside your terminal - editor overlays (open a file at a line, read or replace its buffer, save), file viewers, git widget panels, agent chat overlays, and the dock drawer - from any host's terminal with beaglectl editor|viewer|panel|chat|overlay|dock or the `ui` MCP tool. Use when you want the user to see a file, a diff or git state in the window, need to read or change what they have open in an editor, or want to tidy what is open over a desktop.
---

# Editors, viewers, panels, chats and the dock

These verbs drive the BeagleTerm window the way `tmux` drives panes. They go through THIS host's
session server to the window holding your terminal, so they work the same from a local, WSL or SSH
terminal. The window must be open; without one every verb fails with reason `no-window`.

What you open lands on the desktop holding your terminal (else the active one); add
`--desktop <id|name>` to choose. A file path names a file on the host you are running on, and a
relative path is taken against your working directory.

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

## Viewers

    beaglectl viewer open docs/diagram.png
    beaglectl viewer list
    beaglectl viewer close diagram.png

## Widget panels

Git views and other widget panels, bound to a repository on this host:

    beaglectl panel kinds                       # what can be opened, and which kinds need a repo
    beaglectl panel open gitStatus --repo .     # repo defaults to your terminal's working directory
    beaglectl panel list
    beaglectl panel read <id>                   # the data the panel shows, as JSON
    beaglectl panel refresh <id>
    beaglectl panel close <id>

## Agent chats, overlays and the dock

    beaglectl chat open claude                  # acp | copilot | claude
    beaglectl chat list
    beaglectl chat close <id>
    beaglectl overlay list                      # everything open over a desktop: editor, viewer, panel, chat, browser, dock
    beaglectl overlay focus <id>                # bring one forward
    beaglectl dock list                         # docked terminals and whether the drawer shows
    beaglectl dock show | hide

To move a terminal into or out of the dock use `beaglectl desktop dock|undock` (beagleterm-desktops).
Browser panels have their own verbs: `beaglectl browser …` (beagleterm-browser).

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

`domain` is editor, viewer, panel, chat, overlay, dock or browser; `cmd` is a verb above; `args`
are the flags above without `--`. Ask `help` instead of guessing: an unknown cmd is refused with
that domain's verb list. Optional `timeoutMs` and `host` sit beside `args`. Relative paths are taken
against the MCP server's working directory.
