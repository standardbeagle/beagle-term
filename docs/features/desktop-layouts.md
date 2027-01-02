# Desktop layouts: a desktop as a file

A desktop's arrangement can be saved to a readable file in the repository it works in, and opened from there by anybody who has
the repository: the terminals with their commands and folders, the browser and file panels, the panes and the dock.

```bash
bctl desktop save "Web shop" --name dev    # writes .beagleterm/dev.layout.kdl
bctl desktop layouts                       # the layouts of this repository
bctl desktop open dev                      # makes the desktop
```

In the window, a desktop's menu has **Save Layout…** and **Open Layout…**.

## The file

```kdl
version 1
layout "dev" {
    desktop "Web shop"
    column "side" type="compact"
    console "Console" folder="web"
    terminal "server" folder="web" front=true {
        command "npm" "run" "dev"
    }
    terminal "logs" host="ssh://dev@buildhost1" {
        command "tail" "-f" "shop.log" wait=false
        place "drawer" column="side" size=30 pinned=true
    }
    browser "docs" url="http://localhost:3000/"
    file "readme" path="README.md"
    panes {
        split "h" {
            pane "server" size=0.6
            pane "docs" size=0.4
        }
    }
}
```

| Entry | Meaning |
| --- | --- |
| `layout "<name>"` | The name it is opened by: letters, digits, `-`, `_` and `.`, at most 64. |
| `desktop "<title>"` | The desktop's name. Without it, the layout's name. |
| `console "<name>"` | The console. At most one. Without it, the desktop gets one at the repository's root. |
| `terminal "<name>"` | A terminal and its `command`, one word per string. Nothing goes through a shell. |
| `browser "<name>" url=` | A web page, `http` or `https`. |
| `file "<name>" path=` | A file of the repository. |
| `folder=` | Where it starts, from the repository's root. Without it, the root. |
| `host=` | The computer it runs on, when that is another one. It starts in that computer's own start folder, so `folder=` cannot go with it. |
| `wait=false` | On `command`: start it at once. Without it, the terminal waits for **Start**. |
| `front=true` | The one in front. |
| `place` | `dock` or `drawer` with `size`, `pinned` and `column`, for an entry that is not in a pane. |
| `column`, `panes` | The dock's columns, and how the panes are split. A `pane` names an entry. |

A layout has at most 32 entries, and a repository's layouts at most 96 in all: each one is listed in the trust question, and a
list nobody can read protects nobody. For the same reason a command is at most 500 characters on one line. Put a longer one in a
script.

## Trust

A layout names programs to run, so it is part of the repository's [project config](project-config.md) and under the same
question. Nothing opens from a file that is untrusted, or was declined. The question and `bctl project config` list every
command and every host a layout names, and say which commands start at once.

The answer is for all `.kdl` files of `.beagleterm/` as they are. **Saving a layout changes them, so the question is asked again,
also of the person who saved.** Until it is answered, the repository's recognizers and dock lines do not apply either.

## Waiting for Start

Every command waits unless the file says `wait=false`, also in a layout you saved yourself. A waiting terminal shows its command,
its folder and its computer, and a **Start** button. Nothing runs, and no connection is made for it, before that. It goes on
waiting after a restart of BeagleTerm. Only the window can press Start: `bctl` and agents cannot, as they cannot press Trust.
Start starts the command the tile shows, or nothing, also when a program changed the desktop meanwhile. This guards what a
repository brings, not against a program you run yourself: that one can open a terminal with any command as it is.

A terminal with `wait=false` starts when a window shows the desktop, like any other.

## What a save leaves out

It says each one, and why:

- chats, panels a program posted, and terminals that only show what a program feeds them;
- **a command that looks like it holds a password, token or key**, and a web address that does. The check looks at the names
  of options, at the shape of the value, and at the secrets BeagleTerm holds. It can miss one: read the file before you commit it;
- a file outside the repository, and a terminal on a computer the file cannot name for somebody else.

Environment values are never written. A host is written without a password. Folders, and words of a command that are paths in the
repository, become relative. A terminal whose folder is outside the repository opens at the root.

## Opening

The whole file is checked before anything is made: a wrong entry, or a folder that this checkout does not have, opens nothing, and
says the file, the line and what is wrong. The desktop is then written in one step.

Opening a layout that is open already goes to that desktop, and shows it again if it was closed. **Open another**, or
`--another`, makes a second one.

The daemon on the repository's computer saves and opens, and keeps the desktop. `bctl desktop save` refuses a desktop another
computer keeps, and names that computer.

Not covered: floating and stacked panes, and plugins.

## For developers

| Piece | File |
| --- | --- |
| The file's reader and writer | `Projects/DesktopLayoutFile.cs` |
| A desktop's rows to a layout and back, and the check for secrets | `Projects/DesktopLayoutRows.cs` |
| `desktop.layouts`, `saveLayout`, `openLayout`, `startWaiting` | `DesktopRpcHandler.Layouts.cs` |
| The row's `Waiting`, the desktop's `OpenedLayout`, the one write | `LayoutService.OpenDesktop`, `StartWaiting` |
| The window | `desktop-layouts.svelte.ts`, `DesktopLayoutDialog.svelte`, `WaitingTile.svelte` |

A waiting row has its command in `Waiting` and nothing in `Command` and `Args`, so a restore, or a window that does not know
the field, starts nothing. Its states are in [desktop-layout-open](../states/desktop-layout-open.md).
