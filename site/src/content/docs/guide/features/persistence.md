---
title: Persistence
description: What keeps running when you close BeagleTerm, what survives a session server upgrade, and what returns after a restart or reboot.
---

You can close a BeagleTerm tab or window while a build, server, or coding-agent chat runs. A background **session server** owns your work and the window only displays it, so you can pick back up later.

## What survives what

Each sidebar tab is a **desktop** with one **console** at the command bar, where PowerShell and built-in bash commands like `sleep 600` or `ls` run. A **terminal** is a block or pane running a program that draws its own screen or prints terminal output, such as `htop`, `vim`, `npm run dev`, or anything started with `/x`.

| Work | Window closed | Live upgrade (Linux, Windows) | Server stopped or host rebooted |
| --- | --- | --- | --- |
| **Terminal** | Keeps running | Keeps running | Stops |
| **Console command** | Keeps running | Stops by default (asks first) | Stops; command history saved |
| **Coding-agent chat** (`/claude` for Claude; `/acp` for other agents) | Keeps running | `/claude` keeps running or resumes; `/acp` stops (asks first) | Stops; transcript saved |

## Closing and reattaching

Because closing a tab leaves its work running, detaching a desktop is separate from shutting it down. Press `Ctrl+W` from the command bar to detach a desktop; when a terminal has focus, `Ctrl+W` goes to that program instead. If anything is running (the console counts), BeagleTerm asks you to confirm and notes that its processes keep running and the desktop stays in the sidebar. Closing the last open desktop opens a fresh one.

Detached desktops move to **Closed here** in the sidebar, showing their age beside two icon buttons:

- `⟳` reattaches the desktop's terminals, chats, and layout.
- `⏻` shuts it down, stopping every process and removing its layout and saved transcripts. If any stop isn't confirmed, the desktop stays listed.

In this film, killing BeagleTerm's process doesn't stop a 1,500-step demo build or an `htop` tab: the window disappears at step 116, the count keeps going while it's gone (at 127, then 162), and after the app reopens, the label shows 197 with the same `htop` still running. Closing the build tab detaches it under **Closed here**, where clicking `⟳` brings it back further along, though a reboot or stopping the session server still ends what's running.

![BeagleTerm keeping a build (steps 116 to 197) and htop running after killing the app and reattaching a tab](film:close-the-window)

Closing the window with its X leaves the local session server running. To stop everything including the local session server, open the top-left sidebar menu (`≡`) and pick **Close all** (next to **Reload** and **Exit**); BeagleTerm asks first. Idle exit is opt-in under [Environment variables](../../reference/environment/).

## How the screen comes back

A running console command returns as a live block redrawn from command history, and `Ctrl+C` still cancels it.

For terminals like `/x vim`, `/x htop`, or a `/x` shell, the session server emulates the terminal and paints the current screen (colors and alternate screens included) instead of replaying every byte. In BeagleTerm's tests, reattaching sends under 100 bytes after 50 full-screen redraws and about 31 KB after 2,000 lines. Scrollback after reattach defaults to 500 lines (`BEAGLE_SCREEN_SCROLLBACK`). Sixel and iTerm2 images survive on screen, though not after scrolling off, reflowing, or opening at a different cell size.

Unsaved editor drafts stay with their editor and return on reload, and built-in git panels return with the desktop.

## Upgrades, restarts, and reboots

On Linux and Windows, a live upgrade hands open terminals to a newer session server with their processes running; macOS has no live upgrade. Running console commands (`sleep 600` in the console, not under `/x`) and `/acp` chats aren't carried by default; BeagleTerm asks first. `/claude` chats keep running by default on Windows and on Linux with .NET 10+, and otherwise restart with `--resume`.

Below, a live upgrade replaces the session server while `htop` and a build run in two terminals, and `htop`'s process ID stays the same.

![BeagleTerm session server replaced while a build runs and htop keeps its process ID](film:server-upgraded)

An in-app update of the Windows app is separate from a live upgrade. **In the current release, applying one stops the local session server and ends your local programs.** Finish that work before clicking **Restart now? Local sessions end**. Newer, unreleased builds usually upgrade it live, stopping it only when it runs from the install folder. Linux and macOS builds don't self-update; they notify you of a newer release, and running the install command upgrades them.

A plain stop, restart, or reboot ends every running process, leaving what's saved on the owning host:

- Console history, `/claude` output, and chat transcripts stay on disk. Saved chats reopen read-only with **Resume**, or **Start over** if the agent has nothing to resume from; older Copilot (`/pilot`) chats offer **Start an ACP chat**.
- If BeagleTerm can't tell whether a session survived a restart, it keeps it in its desktop with **Retry** and **Dismiss** instead of deleting it. Sessions a restart ended offer **Restart** and **Dismiss**.
- Transcripts aren't deleted by age or size. Past 8 MB, older lines move to a sibling archive file; BeagleTerm reads up to the newest 32 MB of that archive, and older lines stay on disk. See [Environment variables](../../reference/environment/).

## Port forwards and remote hosts

Port forwards belong to the window, not the session server, so they stop when you close the window or reboot. When BeagleTerm reopens and detects the port again, it restores forwards started by hand (unless stopped) or marked **Always**. See [Port forwarding](../../features/port-forwarding/).

`/ssh user@host` and `/docker` run a client in a terminal on your current host's session server, so they survive closing the window but not a stop or reboot of your machine. To keep work running on a remote Linux x64 host, use `/workspace user@host` (or `/wsl` for WSL), which runs a session server there. BeagleTerm doesn't connect raw `ssh://` or `docker://` URIs. See [Remoting](../../features/remoting/).
