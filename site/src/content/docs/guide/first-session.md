---
title: BeagleTerm quick start
description: "Start a command in BeagleTerm, close the window and come back to it still running, detach a tab and reattach it, then try interactive grids and a WSL or SSH host."
head:
  - tag: title
    content: BeagleTerm quick start - reconnect to a running command
---

BeagleTerm keeps commands running after you close its window. Once you've [installed BeagleTerm](../install/), you can [close the window and come back to a running command](#close-the-window-and-come-back) in your first local tab, with no WSL or SSH setup. Optional sections cover [an interactive grid](#optional-run-a-command-that-renders-as-a-grid) and [a remote host](#optional-open-a-remote-host).

## Close the window and come back

BeagleTerm opens on a **desktop**, a sidebar tab with its own **console** (the command bar where you type commands), plus any terminals or chats you open. The window is only a client: a background **session server** owns your desktops, terminals, and command history, so closing the window leaves your work running.

1. In the command bar, run a ten-minute command:

   ```bash
   sleep 600
   ```

2. Close the BeagleTerm window.
3. Reopen BeagleTerm within ten minutes. Your desktop returns with `sleep 600` still running, and the command bar shows `Running... (type to queue, Ctrl+C to cancel)` (or `Running...` in a narrow window).
4. Press `Ctrl+C` to cancel it. The bar returns to `Enter command...`.

If `sleep 600` finished, run it again and reopen sooner. If BeagleTerm can't verify the session, it keeps it and offers **Retry**.

On reopen, console commands like `sleep 600` redraw from command history and reconnect live. Full-screen terminal programs like `htop` or `vim` repaint from the session server's copy of their screen.

Two limits apply:

- **Reboots, stops, and updates:** A reboot or stopping the session server ends running processes. In the current beta on Windows, an in-app update asks (`Restart now? Local sessions end`) and stops the local session server. Replacing a session server in place on Linux or newer Windows builds keeps terminal programs running, though console commands like `sleep 600` and some coding-agent chats don't carry over, and BeagleTerm asks first. Command history and chat transcripts stay on disk.
- **Port forwards:** Port forwards run in the window, so they stop when it closes; ones you left running return when BeagleTerm reopens and detects the listening port.

See [what BeagleTerm keeps across closes, upgrades, and restarts](../features/persistence/).

## Detach one tab and reattach it

You don't need to close the window to set a desktop tab aside; you can detach it and leave its commands running.

1. Run `sleep 600` again so you can see it stay running.
2. Click the command bar and press `Ctrl+W` (if a terminal program has focus, it gets `Ctrl+W` instead). Because the desktop has running processes, including the console itself, BeagleTerm asks you to confirm and reminds you that closing detaches it without stopping its work.
3. Confirm to detach it. It moves under **Closed here** in the left sidebar with its age (`closed just now`) and working status; if it was your only desktop, a fresh one opens.
4. Select the reattach icon (`⟳`) on that row. Your desktop returns with `sleep 600` still running, plus any terminals, chats, and panels. Press `Ctrl+C` to stop it.

To end everything running on a detached desktop, select its power icon (`⏻`) to shut it down. BeagleTerm stops its processes first and keeps the desktop listed if a stop isn't confirmed.

<!-- SCREENSHOT: sidebar-closed-here.png | Left sidebar expanded showing the "Closed here" detached desktops list with one detached desktop, its age, reattach icon, and shutdown icon, 1280x800 -->

## Optional: run a command that renders as a grid

BeagleTerm tries each line as bash first through PsBash (its built-in bash layer, so bash commands work on Windows too), then falls back to PowerShell. Piping into a PowerShell `*-Object` command like `Select-Object` keeps rows structured instead of plain text.

```bash
ls -la | Select-Object -First 5
```

This shows up to five entries as a file table (`name`, `size`, `modified`, `mode`, `owner`). Click `name`, `size`, or `modified` to sort, or use row actions to view, edit, copy, or `cd` into a folder.

For an interactive grid, pipe `ps aux` into `Select-Object`:

```bash
ps aux | Select-Object -First 5
```

Up to five processes render as a grid where you can:

- Click a column heading to sort.
- Narrow rows in **Filter** (text or `Column:text`) or group them with **Group**.
- Tick rows to reuse them in your next command as `$sel`.

See [how BeagleTerm runs bash on Windows](../features/bash/) and [how commands render as live output](../features/live-output/).

## Optional: open a remote host

You can run the same session server on any Linux x64 WSL distro or SSH host you can reach. `/wsl` and `/workspace` add that host to your current desktop's console and switch to it; press `Ctrl+T` first for a separate desktop.

Replace `Ubuntu-24.04` with your distro, or omit it for your default:

```text
/wsl Ubuntu-24.04
```

Or connect over SSH:

```text
/workspace dev@build-box
```

The first connection takes longer because BeagleTerm probes the host and uploads its session server automatically (`~/.beagle-term` by default), so you don't install it by hand.

If `/workspace` can't connect, check that plain `ssh dev@build-box` works and the host is Linux x64.

Use `/workspace` over `/ssh` to keep commands running across disconnects: `/workspace` runs a session server on the remote host. `/ssh` runs an ordinary `ssh` client on your current host with no remote session server, so it survives closing the window, but ends if SSH drops or the session server on your current host stops.

With the remote host selected, run `sleep 600` and repeat the close-and-reopen test; its session server keeps it running the same way. See [how BeagleTerm deploys to WSL and SSH hosts](../features/remoting/).

## Next steps

- Start Claude Code (`/claude`) or another coding agent such as GitHub Copilot CLI (`/acp`) in a persistent session: [Your first agent](../first-agent/).
- Park long-running terminals in the right-hand dock with `Ctrl+Shift+D` and watch their state: [Background tasks and the dock](../features/background-and-dock/).
- Forward listening dev-server ports from an SSH workspace: [Port forwarding](../features/port-forwarding/).
- Drop files and folders onto a remote host: [File transfer](../features/file-transfer/).
