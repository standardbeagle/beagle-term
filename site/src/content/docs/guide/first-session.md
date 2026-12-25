---
title: BeagleTerm quick start
description: "BeagleTerm quick start. Start a command, close the window and come back to it still running, detach a tab and reattach it, then try grids and a WSL or SSH host."
head:
  - tag: title
    content: BeagleTerm quick start - reconnect to a running command
---

In this BeagleTerm quick start you [close the window and come back to a command that is still running](#close-the-window-and-come-back). It works in your first local tab, so you need no WSL or SSH setup. After that, two optional sections show [a pipeline that renders as a grid](#optional-run-a-command-that-renders-as-a-grid) and [a persistent remote host](#optional-open-a-remote-host).

## Close the window and come back

1. In your first tab, start a command that runs for ten minutes:

   ```bash
   sleep 600
   ```

2. Close the BeagleTerm window completely.
3. Reopen BeagleTerm before the ten minutes are up.

Your desktop returns with the same tab open. `sleep 600` prints nothing, so look for the missing prompt: while the command is still running, no new prompt appears. Press `Ctrl+C` to stop it, and the prompt comes back.

The window is only a client. The session server on each host owns the terminals, the layout, and the command history, and it kept `sleep 600` running while the window was closed. When you reopen, BeagleTerm paints the current screen from the session server's own copy. Two limits apply:

- A session server restart or host reboot ends running processes. History and chat transcripts stay on disk.
- Port forwards run in the window, so they stop while it is closed. Forwards you started come back when BeagleTerm reopens.

See [what BeagleTerm keeps across closes, upgrades, and restarts](../features/persistence/).

## Detach one tab and reattach it

You do not have to close the whole window to get a desktop out of the way.

1. Press `Ctrl+W` on an open desktop tab.
2. Look in the left sidebar under **Closed here**, the list of desktops detached from this window. Your desktop is there, and its work is still running.
3. Click the desktop (or its reattach button) to bring it back with every terminal, chat, and panel it held.

Closing a tab with `Ctrl+W` detaches the desktop; it does not stop anything running inside it. Shutting a desktop down is a separate action (the **Shut down** button beside the detached entry) that stops running work first and then clears the layout.

<!-- SCREENSHOT: sidebar-closed-here.png | Left sidebar expanded showing the "Closed here" detached desktops list with one detached desktop, its age, reattach icon, and shutdown icon, 1280x800 -->

## Optional: run a command that renders as a grid

In any tab, run:

```bash
ls -la | Select-Object -First 5
```

You should see the first five directory entries as an interactive grid, not as text. BeagleTerm runs `ls -la` as bash through PsBash, its built-in bash layer, and keeps the rows as objects because the pipeline ends in PowerShell's `Select-Object`.

<!-- VIDEO: first-session-object-grid.mp4 | 10-15 s, type `ls -la | Select-Object -First 5` in a local tab, grid renders, sort a column and filter rows inline, captions on -->

From a grid you can:

- Sort, filter, and group rows inline, and reuse your selection in the next command as `$sel`.
- Expand a directory row in place and navigate with the keyboard.

More to try:

- **Full-screen programs:** open `htop`, `vim`, and similar programs in a raw PTY block with `/x htop` or `/x vim`. The block ends when the program exits.
- **Shortcuts:** press `F1` on an empty command line to list keyboard shortcuts. Press `Ctrl+'` and pause for a menu of every command; it works even while a program holds focus.
- **Git:** inside a repository, `git status` opens a live git panel.

See [how BeagleTerm runs bash on Windows](../features/bash/) and [how commands render as live output](../features/live-output/).

## Optional: open a remote host

This needs a Linux x64 host you can already reach. Replace `Ubuntu-24.04` with your distro name, or `dev@build-box` with your user and host. Open a persistent remote session in a new tab:

```text
/wsl Ubuntu-24.04
```

or over SSH:

```text
/workspace dev@build-box
```

The first connect takes longer than later ones: BeagleTerm probes the host and uploads its session server to `~/.beagle-term`. A host with a .NET 10 runtime gets the smaller framework-dependent payload. Any other host gets the self-contained payload, so you install nothing there.

Omit the distro name in `/wsl` to open your default WSL distro. Use `/workspace` rather than `/ssh` when you want remote persistence across disconnects, automatic port forwarding, the file tree, and git panels. `/ssh` starts an ordinary `ssh` client on the current tab's host. It survives window close but deploys no session server at the destination, so the terminal ends when the SSH connection closes or the session server running the client stops.

Try the close-and-reopen test again in this tab: the session server on the remote host keeps the command running in the same way. See [how BeagleTerm deploys to WSL and SSH hosts](../features/remoting/).

## Next steps

- Start Claude Code or an ACP agent (such as GitHub Copilot CLI) in a persistent session: [Your first agent](../first-agent/).
- Park long-running terminals in the right-hand dock and watch their state: [Background tasks and the dock](../features/background-and-dock/).
- Forward listening dev-server ports from an SSH workspace: [Port forwarding](../features/port-forwarding/).
- Drop files and folders onto a remote host: [File transfer](../features/file-transfer/).
