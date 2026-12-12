---
title: Quick start
description: BeagleTerm quick start. Run a command, open a WSL or SSH host, close the window and watch your process come back, then detach a tab and reattach it later.
head:
  - tag: title
    content: BeagleTerm quick start - reconnect to a running command
---

In this BeagleTerm quick start you [close the window and come back to a command that is still running](#close-the-window-and-come-back). The test works in your first local tab, so you need no WSL or SSH setup. Two optional steps come first: a pipeline that renders as a grid, and a remote host.

## Run a command

In the first tab, run:

```bash
ls -la | Select-Object -First 5
```

You should see the first five directory entries as an interactive grid, not as text. BeagleTerm runs `ls -la` as bash through PsBash and keeps the rows as objects because the pipeline ends in PowerShell's `Select-Object`.

<!-- VIDEO: first-session-object-grid.mp4 | 10-15 s, type `ls -la | Select-Object -First 5` in a local tab, grid renders, sort a column and filter rows inline, captions on -->

From a grid you can:

- Sort, filter, and group rows inline, and reuse your selection in the next command as `$sel`.
- Expand a directory row in place and navigate with the keyboard.

More to try:

- **Full-screen programs:** open `htop`, `vim` and similar programs in a raw PTY block with `/x htop` or `/x vim`. The block ends when the program exits.
- **Shortcuts:** press `F1` on an empty command line to list keyboard shortcuts. The `Ctrl+B` prefix key works as in tmux and controls panes and the dock even while a program holds focus.
- **Git:** inside a repository, `git status` opens a live git panel.

See [Cross-platform bash](../features/bash/) and [Live output](../features/live-output/).

## Open a remote host

This step is optional and needs a Linux x64 host you can already reach. Replace `Ubuntu-24.04` with your distro name, or `dev@build-box` with your user and host. Open a persistent remote session in a new tab:

```text
/wsl Ubuntu-24.04
```

or over SSH:

```text
/workspace dev@build-box
```

The first connect takes longer than later ones: BeagleTerm probes the host and uploads its session server to `~/.beagle-term`. A host with a .NET 10 runtime gets the smaller framework-dependent payload. Any other host gets the self-contained payload, so you install nothing there.

Omit the distro name in `/wsl` to open your default WSL distro. Use `/workspace` rather than `/ssh` when you want persistence, automatic port forwarding, the file tree, and git panels. `/ssh` opens a raw terminal with no session server. See [Remoting](../features/remoting/).

## Close the window and come back

1. In your remote tab (or a local tab), start a command that stays running:

   ```bash
   sleep 600
   ```

2. Close the BeagleTerm window completely.
3. Reopen BeagleTerm within ten minutes, before `sleep 600` ends.

Your desktop returns with the tab open. `sleep 600` prints nothing, so success is a prompt that has not come back yet. Press `Ctrl+C` to stop the command and get the prompt back. The window is only a client; the session server on each host owns the terminals, layout, and command history.

Reattaching paints the current screen from the session server's own terminal emulator. Two things do not survive:

- A session-server restart or host reboot ends running processes. History and chat transcripts stay on disk.
- Port forwards run in the window, so they stop while it is closed. Forwards you started come back when BeagleTerm reopens.

See [Persistence](../features/persistence/).

## Detach one tab and reattach it

You do not have to close the whole window to get a desktop out of the way.

1. Press `Ctrl+W` on an open desktop tab.
2. Look in the left sidebar under **Closed here**, the list of desktops detached from this window. Your desktop is there, and its work is still running.
3. Click the desktop (or its reattach button) to bring it back with every terminal, chat, and panel it held.

Closing a tab with `Ctrl+W` detaches the desktop; it does not kill anything running inside it. Shutting a desktop down is a separate action (the **Shut down** button beside the detached entry) that stops running work first and then clears the layout.

<!-- SCREENSHOT: sidebar-closed-here.png | Left sidebar expanded showing the "Closed here" detached desktops list with one detached desktop, its age, reattach icon, and shutdown icon, 1280x800 -->

## Next steps

- Start Claude Code, GitHub Copilot, or an ACP agent in a persistent session: [Your first agent](../first-agent/).
- Park long-running terminals in the right-hand dock and watch their state: [Background tasks and the dock](../features/background-and-dock/).
- Forward listening dev-server ports from an SSH workspace: [Port forwarding](../features/port-forwarding/).
- Drop files and folders onto a remote host: [File transfer](../features/file-transfer/).
