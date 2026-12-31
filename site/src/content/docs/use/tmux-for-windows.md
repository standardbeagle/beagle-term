---
title: tmux for Windows
description: "Three ways to get tmux for Windows: tmux inside WSL, Zellij on Windows, or BeagleTerm's session server. See what survives, when to pick each, and the limits."
head:
  - tag: title
    content: tmux for Windows - what actually works today | BeagleTerm
---

tmux doesn't run natively on Windows, so you have three common ways to keep shells alive: run tmux inside WSL, run Zellij on Windows, or use a desktop terminal like BeagleTerm with a built-in session server. A session server holds your shells in the background so closing the window doesn't end them, which is the same client-server model tmux and Zellij use.

:::note[Choose tmux or Zellij instead if...]
- Your remote hosts run macOS or ARM64 Linux. BeagleTerm's remote session server supports Linux x64 only; Zellij has builds for both, and tmux comes with many systems' package managers.
- You already use tmux on Linux or WSL and want to keep your current Windows terminal.
- You want a terminal-only multiplexer you can attach to from any SSH client without switching desktop terminals.
- You want the same multiplexer running natively on Windows, Linux, and macOS: Zellij runs on all three.
:::

## Quick comparison

| Approach | Native Windows shells survive window close | WSL and Linux SSH hosts | You install it on each host | Agent alerts and Inbox |
| --- | --- | --- | --- | --- |
| **tmux inside WSL** | No. tmux keeps WSL shells running; native Windows shells stay outside it | Yes: run tmux inside WSL, or over SSH on a remote host | Yes, in each distro or host where you want persistent sessions | Window alerts for bell, activity, and silence; no agent states documented |
| **Zellij on Windows** | Yes: native on Windows x86_64; closing a window detaches by default | Yes, over SSH to hosts running Zellij, or over HTTPS to its web server | Yes, install Zellij on every host | Yes: an inbox of panes needing attention from Claude Code, Codex CLI, GitHub Copilot CLI, and others, plus mobile browser access |
| **BeagleTerm** | Yes: a local session server owns your terminals | Yes, via `/wsl` and `/workspace` (see [Limits](#limits)) | No: BeagleTerm deploys its session server on connect | Yes: five states in the [dock](../../guide/features/background-and-dock/) (a strip of cards at the right edge), the Inbox (beta) of waiting terminals, and an optional [phone client](../../guide/features/phone-access/) reached through Tailscale |

## tmux inside WSL

tmux is a long-established multiplexer on Linux and macOS. On Windows, open WSL in your terminal app and install tmux with your distro's package manager, such as `apt install tmux`, `dnf install tmux`, or `pacman -S tmux`. See the [tmux Installing wiki](https://github.com/tmux/tmux/wiki/Installing) for other distros.

To start a session inside WSL, run `tmux new -s work`, start your command, and press `Ctrl+B` then `D` to detach. Close the window, reopen WSL later, and run `tmux attach -t work` to return to the same shell.

- **Works well:** shells, builds, and coding agents inside WSL keep running when you close the terminal window or hit an accidental disconnect. You can reuse your `.tmux.conf` and key bindings on other hosts running compatible tmux versions. tmux includes built-in window alerts (`monitor-bell`, `monitor-activity`, and `monitor-silence`).
- **Falls short:** native Windows shells and builds (PowerShell, `cmd`) don't live inside WSL's tmux server, so closing the window still ends them. tmux's own [platform list](https://github.com/tmux/tmux/blob/3.8b/README) covers OpenBSD, FreeBSD, NetBSD, Linux, macOS, and Solaris, not Windows. A host can run several tmux servers, and ending one such as with `kill-server` destroys its sessions; tmux itself documents no restore. You also install and maintain tmux on every distro and SSH host, using separate tools like `ssh -L` for port forwarding and `scp` for file transfer.

## Zellij on Windows

Zellij is a terminal multiplexer that runs natively on Windows, Linux, and macOS, with current release 0.46.2 (2026-12-23); see [Sources](#sources). On Windows x86_64, install it from GitHub's zip or MSI release, with the community-maintained `winget install --id Zellij.Zellij`, or through `cargo install --locked zellij`. See [Zellij installation](https://zellij.dev/documentation/installation) for other platforms and methods.

To start a session named `work`, run `zellij attach -c work`, start your command, and close the window. Open another terminal later and run `zellij attach -c work` again to return to that session. By default (`on_force_close`), closing a window detaches and leaves the session running in the background. Session resurrection is separate: after a quit or crash, it rebuilds your layout and puts each pane's command behind a "Press ENTER to run" banner. That restarts commands rather than returning to a running process. Running sessions also survive Zellij upgrades while its client-server contract version stays unchanged.

- **Works well:** native Windows shells keep running after you detach, so you aren't limited to WSL. You can run Zellij inside your existing terminal or launch its desktop terminal, `zellij terminal`, on Windows, macOS, and GNU Linux builds (not Linux musl builds). Its [web client](https://zellij.dev/documentation/web-client.html) lets you attach over HTTPS from a mobile browser or `zellij terminal <URL>`, with read-only tokens. Its inbox shows which panes in which session need attention from Claude Code, Codex CLI, GitHub Copilot CLI, and other agents.
- **Falls short:** you still install and manage Zellij on every remote host. Official Windows builds are x86_64 only, whereas Linux and macOS ship x86_64 and aarch64. On Windows, panes use Windows's built-in pseudo-terminal layer (ConPTY), which doesn't pass through nested sessions, Sixel images, or color queries unless you add a newer `conpty.dll`. SSH port forwarding and drag-and-drop file upload aren't documented in the sources checked.

## A terminal with a session server (BeagleTerm)

BeagleTerm builds the tmux client-server model into a desktop terminal. Each host has its own background **session server**, which holds that host's terminals, coding-agent chats, desktop layouts, and command history; the window only attaches and detaches. Each sidebar tab is a **desktop** with a command bar for typing commands, including slash commands like `/wsl` and `/workspace`. A desktop also holds one or more terminals for programs like `htop`, `vim`, or anything started with `/x`, which runs a program in its own terminal.

To try it on Windows 11 x64, follow [Install BeagleTerm](../../guide/install/). Open BeagleTerm, run `ping -n 60 localhost`, close the window, and open BeagleTerm again within a minute: the ping is still running. Type `/wsl` in the command bar to do the same inside a WSL distribution. On Linux x64, install BeagleTerm and use `/workspace user@host` to connect to a remote host instead. In the current Windows release, `Setup.exe` isn't signed, so Windows SmartScreen may ask you to confirm. If Microsoft's [.NET 10](https://dotnet.microsoft.com/download/dotnet/10.0) runtime is missing, `Setup.exe` downloads its installer, which asks for administrator approval. The portable zip expects you to install .NET 10 first; the next beta bundles the runtime.

Raw `/ssh` and `/docker` commands work differently: they run an ordinary `ssh` or `docker exec` client in a terminal on the current tab's host without deploying a session server at the destination. That terminal survives closing the window, but it ends when the connection drops, the client exits, or its session server stops. Use `/workspace` when the remote work itself has to survive a disconnect.

- **Local Windows and Linux sessions:** close the window, or press `Ctrl+W` from the command bar to detach a tab (in a focused terminal, `Ctrl+W` goes to that program). Your work keeps running, and detached tabs return from the sidebar's **Closed here** list.
- **WSL and SSH hosts without installing anything yourself:** type `/wsl` or `/workspace user@host` in the command bar and BeagleTerm deploys its session server on first connect.
- **Screen repaint on reattach:** the server runs a terminal emulator per terminal, so programs like `htop` and `vim` come back with their current screen intact. Commands typed straight into the command bar (such as `sleep 600` rather than `/x`) return as live blocks redrawn from command history, and `Ctrl+C` still cancels them.
- **Ports and files on SSH workspaces:** on SSH workspace connections, the session server notices new listening TCP ports and offers to forward them in the Ports drawer. It forwards a port automatically only after you choose **Always** or have forwarded that port by hand before. Dropping files on the terminal uploads them over the same connection.
- **Agent states and the Inbox (beta):** each terminal reports its activity state to the right-hand [dock](../../guide/features/background-and-dock/), the Inbox, and the optional [phone client](../../guide/features/phone-access/). The five states are `disconnected`, `needs-input`, `stalled`, `working`, and `ready`. When `claude` is installed on the host, default background checks can send visible terminal text or `/claude` chat excerpts to your Claude account and use its quota; see [Privacy](../../privacy/#background-claude-checks) to turn them off.

See [Session persistence](../../guide/features/persistence/), [Remoting to WSL and SSH](../../guide/features/remoting/), and [Limits](#limits) for details.

## Using tmux inside BeagleTerm

- **Real tmux on a host:** `/ssh user@host` opens a raw SSH terminal where you attach to tmux as usual. Inside a BeagleTerm terminal, bare `tmux`, `tmux new-session` without `-d`, `tmux attach`, and `-L`/`-S` targeting another server pass through to a real `tmux` binary when installed.
- **tmux commands for agent teams:** an installed BeagleTerm puts a `tmux` shim first on `PATH` in its terminals. It isn't a full copy of tmux and refuses control mode, but it handles commands coding agents rely on: `split-window`, `new-window`, `send-keys`, `capture-pane`, `list-panes`, `select-layout`, `resize-pane`, and `kill-pane`. The [`bctl tmux` reference](../../guide/reference/bctl/#tmux) lists the rest.
- **Panes become tiles:** Claude Code agent teams and other tmux-driving tools open teammates as side-by-side **tiles**, which are split panes inside the desktop. Each desktop fits up to 12 tiled panes before extra ones become tabs in the desktop's taskbar. Set `BEAGLE_FAKE_TMUX=off` to opt out, and see [Coding agents](../../guide/features/coding-agents/) for agent setup.

## Which to choose

- **Pick tmux inside WSL** if your work already lives in WSL and Linux SSH hosts and you want your current terminal.
- **Pick Zellij** if you want one native multiplexer across Windows, Linux, and macOS with HTTPS access and don't mind installing it per host.
- **Pick BeagleTerm** if you want persistent Windows, WSL, and Linux x64 SSH sessions without installing anything on the host yourself, offered port forwarding, and resumable agent chats.

For a deeper comparison with tmux and Zellij, see [BeagleTerm vs tmux and Zellij](../../compare/tmux-zellij/). For mosh and other remote tools, see [Multiplexers and remote tools](../../compare/multiplexers/).

## Limits

- **Remote host architecture:** `/wsl` and `/workspace` require a Linux x64 host; ARM64 Linux and macOS hosts aren't supported, though plain `/ssh` still works there.
- **Port forwarding:** port forwarding applies to SSH workspace connections only, handles TCP only (excluding port 22), and ends when the window closes.
- **Reboots and plain stops:** a reboot or a plain session server stop ends running processes, leaving command history, transcripts, and desktop layouts on disk.
- **Live upgrades:** a live upgrade is what BeagleTerm offers when it connects to a host with an older session server, handing open terminals to the newer server on Linux and Windows. For running command-bar commands and Agent Client Protocol (`/acp`) agent chats, BeagleTerm asks first; if you go ahead, they stop. In the current release, `/claude` chats keep running on Windows and stop then resume on Linux; see [Session persistence](../../guide/features/persistence/) for details.
- **Windows in-app updates:** an in-app Windows update in the current release isn't a live upgrade, so applying it stops the local session server and ends local programs. The next beta normally keeps the local session server running.
- **Update downloads:** update checks run by themselves, and only the update package waits for your request. In the current release, a downloaded update installs on your next launch even without clicking restart; the next beta waits for your click.
- **Shells and chats after a stop:** after a planned stop, server replacement, or Windows update, plain shells reopen in the same folder and resumable agent chats reopen automatically. A working agent is told to continue, which can send a request to its provider; turn that off in Settings > Agent chats > **Continue after an upgrade**. After a reboot, only resumable chats reopen, with nothing sent.
- **Restarted builds (current release):** a planned stop or Windows update restarts builds, tests, and dev servers from the beginning when BeagleTerm knows their folder, except publish or push commands. Reboots don't restart them, and the next beta offers **Run again** instead; let any script that mustn't run twice finish first.
- **Turning automatic restarts off:** set `BEAGLE_AUTO_RESTART=off` locally with `setx BEAGLE_AUTO_RESTART off` on Windows, or export it in the shell that starts BeagleTerm on Linux. Then pick **Close all** in the `≡` menu (which stops local sessions) and start BeagleTerm again; after `setx`, start it from the Start menu or a new shell. On SSH or WSL hosts, BeagleTerm starts the server in a non-interactive shell, so `~/.bashrc` exports may not reach it.
- Read the full [BeagleTerm limitations](../../guide/reference/limitations/) page before depending on BeagleTerm.

## Sources

Upstream releases and documentation for tmux and Zellij were checked on 2026-12-31; both projects move quickly, so check their release notes before deciding:

- **tmux 3.8b** (released 2026-12-30): [release notes](https://github.com/tmux/tmux/releases/tag/3.8b), [README platform list](https://github.com/tmux/tmux/blob/3.8b/README), [manual](https://raw.githubusercontent.com/tmux/tmux/3.8b/tmux.1), and [Installing wiki](https://github.com/tmux/tmux/wiki/Installing), checked 2026-12-31.
- **Zellij 0.46.2** (released 2026-12-23): [release notes](https://github.com/zellij-org/zellij/releases/tag/v0.46.2), [installation guide](https://zellij.dev/documentation/installation), and [web client documentation](https://zellij.dev/documentation/web-client.html), checked 2026-12-31. Native Windows support arrived in [0.44.0](https://github.com/zellij-org/zellij/releases/tag/v0.44.0) on 2026-03-23, the browser client in [0.43.0](https://github.com/zellij-org/zellij/releases/tag/v0.43.0) on 2025-08-05, and the inbox and desktop terminal in [0.46.0](https://github.com/zellij-org/zellij/releases/tag/v0.46.0) on 2026-11-11.
- **Zellij detach, Windows differences, upgrades, and session resurrection:** the [Zellij FAQ](https://zellij.dev/documentation/faq), [documentation](https://zellij.dev/documentation/print.html), and [session resurrection](https://zellij.dev/documentation/session-resurrection.html) pages, which carry no date, checked 2026-12-31.
