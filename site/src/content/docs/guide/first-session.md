---
title: Quick start
description: BeagleTerm quick start. Run a command, open a WSL or SSH host, close the window and watch your process come back, then detach a tab and reattach it later.
head:
  - tag: title
    content: BeagleTerm quick start - reconnect to a running command
---

In this quick start you open BeagleTerm, run one pipeline to see structured output, connect a WSL or SSH host, and close the window while a command is running. When you reopen BeagleTerm, your tab and process are still there. The close-and-reopen test also works in a local tab, so you can [skip straight to it](#close-the-window-and-come-back) without WSL or SSH.

## Run a command

In the first tab, run:

```bash
ls -la | Select-Object -First 5
```

BeagleTerm tries each line as bash first through PsBash and falls back to PowerShell. A pipeline into an object cmdlet (`*-Object`, `Format-*`, `ConvertTo-*`, `Export-*`, `Get-Member`) keeps its objects instead of being flattened to text, so this command renders as an interactive grid.

<!-- VIDEO: first-session-object-grid.mp4 | 10-15 s, type `ls -la | Select-Object -First 5` in a local tab, grid renders, sort a column and filter rows inline, captions on -->

From a grid you can:

- Sort, filter, and group rows inline, and reuse your selection in the next command as `$sel`.
- Expand a directory row in place and navigate with the keyboard.

Two more things to know:

- **Full-screen programs:** open `htop`, `vim` and similar programs in a raw PTY block with `/x htop` or `/x vim`. The block ends when the program exits.
- **Shortcuts:** press `F1` on an empty command line to list keyboard shortcuts. The `Ctrl+B` prefix key works as in tmux and controls panes and the dock even while a program holds focus.

Run `git status` inside a repository to open a live git panel beside the terminal. See [Cross-platform bash](../features/bash/) and [Live output](../features/live-output/).

## Open a remote host

Open a persistent remote session in a new tab with one slash command:

```text
/wsl Ubuntu-24.04
```

or over SSH:

```text
/workspace dev@build-box
```

The first connect to a Linux x64 host probes the machine and uploads BeagleTerm's session server to `~/.beagle-term`, so it takes longer than later connects. If the host has a .NET 10 runtime, BeagleTerm uploads the smaller framework-dependent payload; otherwise it uploads the self-contained payload and needs nothing installed on the host.

Omit the distro name in `/wsl` to open your default WSL distro. Use `/workspace` rather than `/ssh` when you want persistence, automatic port forwarding, the file tree, and git panels. `/ssh` opens a raw terminal with no session server. See [Remoting](../features/remoting/).

## Close the window and come back

1. In your remote tab (or a local tab), start a command that stays running:

   ```bash
   sleep 600
   ```

2. Close the BeagleTerm window completely.
3. Reopen BeagleTerm within ten minutes, before `sleep 600` ends.

Your desktop returns with the tab open and `sleep 600` still counting down. Press `Ctrl+C` to stop it. The window is only a client; the session server owns the terminals, layout, and command history on each host.

Reattaching paints the current screen from the session server's own terminal emulator. Two things do not survive:

- A session-server restart or host reboot ends running processes. History and chat transcripts stay on disk.
- Port forwards belong to the window and end when it closes.

See [Persistence](../features/persistence/).

## Detach one tab and reattach it

You do not have to close the whole window to get a desktop out of the way.

1. Press `Ctrl+W` on an open desktop tab.
2. Look in the left sidebar under **Closed here**. Your detached desktop appears there with what was running when you closed it.
3. Click the desktop (or its reattach button) to bring it back whole, with every terminal and attachment intact.

Closing a tab with `Ctrl+W` detaches the desktop; it does not kill anything running inside it. Shutting a desktop down is a separate action (the **Shut down** button beside the detached entry) that stops running work first and then clears the layout.

<!-- SCREENSHOT: sidebar-closed-here.png | Left sidebar expanded showing the "Closed here" detached desktops list with one detached desktop, its age, reattach icon, and shutdown icon, 1280x800 -->

## Next steps

- Start Claude Code, GitHub Copilot, or an ACP agent in a persistent session: [Your first agent](../first-agent/).
- Park long-running terminals in the right-hand dock and watch their state: [Background tasks and the dock](../features/background-and-dock/).
- Forward listening dev-server ports from an SSH workspace: [Port forwarding](../features/port-forwarding/).
- Drop files and folders onto a remote host: [File transfer](../features/file-transfer/).
