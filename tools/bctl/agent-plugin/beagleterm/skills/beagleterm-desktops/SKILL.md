---
name: beagleterm-desktops
description: Make, rename, close, reopen and shut down BeagleTerm desktops (the window's tabs), move terminals between them, dock a terminal in the drawer, save a desktop's layout to the repository and open one from it, and bring a desktop or terminal forward, with bctl desktop or the desktop_* MCP tools, from any host's terminal. Use when organising work into tabs, giving a team of agents its own desktop, parking a terminal out of the way, or showing the user a desktop.
---

# BeagleTerm desktops

A desktop is one of the window's tabs. Each belongs to the session server (daemon) of the host it
was made on: this computer, a WSL distro, an SSH host. `bctl desktop` talks to the daemon of
the host you run it on (or `--host wsl://distro` / `--host ssh://user@host`), so it works from any
BeagleTerm terminal, and every open window shows the change at once.

## See them

    bctl desktop list               # this host's desktops and their terminals (JSON)

`desktops` are this host's. `elsewhere` lists other hosts' desktops with their `owner`, as a window
last reported them, keeping that list after the last window closes. It is empty when no window has
reported since the session server started, or other hosts have no desktops.
Changing one of those desktops needs an open window.

## Make and change them

    bctl desktop new fleet                 # a new desktop on this host; a tab appears
    bctl desktop rename fleet "Fleet 2"
    bctl desktop close fleet               # the tab goes; its terminals keep running
    bctl desktop attach fleet              # bring a closed desktop back as a tab
    bctl desktop shutdown fleet            # end it and everything in it (cannot be undone)

A `<desktop>` is its id, its name (any case) or an id prefix of four or more characters. Two matches
are an error: use the id.

`shutdown` is decided by the host's session server, not by the CLI. It ends the desktop's terminals,
shells and agent chats on this host, then forgets the desktop. The answer says what happened:
`stopped` (ended), `keptForOtherDesktops` (a terminal the stop rule kept because another desktop's
tab still uses its session; that is correct and does not block the shutdown) and `stoppedElsewhere`.
Work on another host (such as a WSL tab on a Windows desktop) is ended through the open BeagleTerm
window, which reaches every host; the answer then says `forwarded`. If anything could not be ended,
the desktop is kept and the error lists each record and why: a failed stop, a host that cannot be
reached, or no window open. Only the user can forget work on a host that cannot be reached, in the
window: tell them which host it is.

## Arrange terminals

    bctl desktop move <process> fleet      # move a terminal to another desktop
    bctl desktop dock <process>            # into the desktop's dock (--size N, 1-100)
    bctl desktop dock <process> --column compact   # into a dock column: id, 1-based position, or type
    bctl desktop undock <process>          # back as a pane, in its own place in the desktop's list
    bctl desktop pin <process>             # keep its size fixed (--off to stop)
    bctl desktop split <process> --beside <other> [--down]   # show it beside another (--off closes)
    bctl desktop focus fleet               # or a process: bring it forward

A `<process>` is the `processId` from `bctl term list`, the desktop's own process id, a name or
a prefix. `$BEAGLE_PROCESS_ID` is the terminal you are in.

The dock is one or more columns, each with a type, so the user can sort terminals by how closely
they watch them: a `preview` column shows each terminal's live screen, a `compact` column a small
icon with its state ring and badges. `bctl desktop list` shows each desktop's `dockColumns` and
each process's `placement.column`. A desktop starts with one preview column; a terminal docked with
no `--column` goes to the first column. Put work that needs watching in a preview column and work
that can wait in a compact one; columns themselves are the user's to add, remove and retype.

In the window, a click on a docked terminal's card undocks it: it comes to the front and keeps
its place in the desktop's list. Bringing a docked terminal forward any other way undocks it too.

## Save a layout, and open one

A repository can ship desktop layouts as files (`.beagleterm/<name>.layout.kdl`), so a teammate gets the
same desktop:

    bctl desktop save fleet --name dev     # the desktop's panels, places, folders, hosts and commands
    bctl desktop layouts                   # this repository's layouts, and what each would start
    bctl desktop open dev                  # a desktop from one (--another for a second copy)

`save` leaves out chats, environment values and any command that looks like it holds a secret; `notes` says
what. An existing file is kept unless you pass `--replace`. `open` makes nothing until the user trusts
the repository's config in the window (the question is in their Inbox; saving a layout asks it again), and
then its commands wait for the user's Start unless the file says `wait=false`. You cannot press Start: tell
the user the desktop is ready. A layout that is open already is shown, not doubled (`opened` is false).

## Other hosts' desktops

An edit of a desktop another host owns (a desktop on the Windows machine, from a terminal on an SSH
host) goes through the open BeagleTerm window, which reaches every host. With no window open it
fails and names the owner: run it there, or open the window. `shutdown` of a
desktop another host owns is never passed on.

`focus` and `split` need the window. `focus` switches tab only if the window already has the
keyboard; otherwise the tab is marked for attention, so a script never steals focus from the user.

## MCP tools

`desktop_list`, `desktop_new`, `desktop_rename`, `desktop_close`, `desktop_attach`,
`desktop_shutdown`, `desktop_move`, `desktop_dock` (undock=true for a pane, column for a dock column), `desktop_pin`,
`desktop_layouts`, `desktop_save_layout` and `desktop_open_layout` are the layout verbs.
`desktop_focus` and `desktop_split` take the same references and an optional `host`.

Exit status: 0 done, 125 nothing matched, 1 refused (the message says why).
