---
title: BeagleTerm and multiplexers and remote tools
description: "Compare BeagleTerm persistence and remoting with tmux, Zellij, mosh, Eternal Terminal, VS Code Remote-SSH and Termius, from each project's own documentation."
head:
  - tag: title
    content: "BeagleTerm vs tmux, Zellij, mosh, VS Code Remote-SSH and remote tools"
---

BeagleTerm is a desktop terminal for Windows and Linux (with an unsigned macOS preview) where closing the window doesn't stop your work. A separate **session server** owns your terminals, coding-agent chats, layout, and command history, so the window only attaches and detaches. Other tools' facts were checked against their own docs on 2026-12-31, and "Not documented" means those sources didn't say.

| Tool | Latest release | What survives | Platforms, ports, files, and features |
| --- | --- | --- | --- |
| BeagleTerm | [v1.2.0-beta.3](../../guide/install/) (2026-12-25) | Terminals, commands, and agent chats keep running when a window closes. Live upgrades keep terminals running; server stops end processes and keep history and transcripts. | It runs on Windows and Linux, with Linux x64 session servers over SSH or WSL. SSH workspaces detect listening TCP ports to forward and accept dropped files. |
| tmux | [3.8b](https://github.com/tmux/tmux/releases/tag/3.8b) (2026-12-30) | Sessions survive SSH disconnects from any terminal ([man page](https://raw.githubusercontent.com/tmux/tmux/3.8b/tmux.1)). Stopping the server destroys them, and tmux documents no restore. | It runs on Linux, macOS, BSDs, and Solaris, not Windows ([README](https://raw.githubusercontent.com/tmux/tmux/3.8b/README)). It adds bell, activity, and silence alerts, with no port forwarding or file transfer documented. |
| Zellij | [0.46.2](https://github.com/zellij-org/zellij/releases/tag/v0.46.2) (2026-12-23) | Detaching or closing a window keeps processes running ([docs](https://zellij.dev/documentation/print.html)), and [upgrades](https://zellij.dev/documentation/faq) keep sessions while the compatibility version matches. After a quit or crash, [session resurrection](https://zellij.dev/documentation/session-resurrection.html) restores the layout and reruns panes on Enter. | It has [native builds](https://zellij.dev/documentation/installation) for Windows, Linux, and macOS, plus a desktop terminal on Windows, macOS, and Linux GNU. Its [web client](https://zellij.dev/documentation/web-client.html) attaches over HTTPS on mobile, and its [Inbox](https://zellij.dev/news/terminal-inbox-session-previews/) tracks coding agents. |
| mosh | [1.4.0](https://github.com/mobile-shell/mosh/releases/tag/mosh-1.4.0) (2022-10-27) | It survives roaming, IP changes, and sleep with local typing prediction ([mosh.org](https://mosh.org/)). It syncs only the visible screen, not full scrollback ([README](https://raw.githubusercontent.com/mobile-shell/mosh/master/README.md)). | It has no port forwarding, and lists only Cygwin and Chrome on Windows. |
| Eternal Terminal | [7.1.1](https://github.com/MisterTea/EternalTerminal/releases/tag/et-v7.1.1) (2026-10-29) | It reconnects across drops without losing the session ([README](https://raw.githubusercontent.com/MisterTea/EternalTerminal/master/README.md)). On macOS and Linux, `et --attach` returns to a running shell after a client crash or reboot. | It ships `htm` for multiplexing and supports `-L` and `--tunnel` port forwarding, X11, agent forwarding, and jumphosts. Port forwards aren't restored on attach. |
| VS Code Remote-SSH | [VS Code 1.151.1](https://github.com/microsoft/vscode/releases/tag/1.151.1) (2026-12-19) | Terminals reconnect on window reload and restore content with a relaunched shell on restart ([terminal docs](https://code.visualstudio.com/docs/terminal/advanced)). | It edits files on remotes including Linux ARM, macOS, and Windows ([Remote-SSH docs](https://code.visualstudio.com/docs/remote/ssh)). It auto-forwards detected ports via [`remote.autoForwardPorts`](https://raw.githubusercontent.com/microsoft/vscode/main/src/vs/workbench/contrib/remote/common/remote.contribution.ts), reading terminal output on Windows and macOS, and imports files dropped in the [Explorer](https://raw.githubusercontent.com/microsoft/vscode/main/src/vs/workbench/contrib/files/browser/views/explorerViewer.ts). |
| Termius | Desktop [10.4.1](https://docs.termius.com/changelog) (2026-11-09) | Not documented. | It's an SSH client with mobile apps. Its free Starter plan includes SFTP and port forwarding, and Pro adds cross-device sync ([pricing](https://termius.com/pricing)). |

## When to use something else

- **Macs or ARM64 remotes:** On a Mac, or for macOS or ARM64 remotes, use tmux or Zellij.
- **Attaching over SSH:** You can't attach to a BeagleTerm session from another terminal over SSH; only a BeagleTerm window or its phone client shows it.
- **Windows remotes or a full editor:** Use VS Code Remote-SSH.
- **Roaming or sleeping laptops:** Use mosh.
- **SFTP browsing or native mobile apps:** Use Termius.

BeagleTerm also runs beside tmux or Zellij. `/ssh user@host` and `/docker` run a plain client on your current host's session server, surviving window closes but not a server stop. Plain `/ssh` also drops with the network, though you can run `tmux attach` in it.

## How BeagleTerm differs

- **Closing the window:** Terminals, command-bar commands, and coding-agent chats keep running.
- **Live upgrade:** When BeagleTerm connects to a host whose session server is older, it can hand open terminals to the new one while they run (Linux and Windows).
- **BeagleTerm's in-app update on Windows:** In the current release, it stops the local session server, so local programs end. In the next beta, the server normally keeps running.
- **Planned session server stop:** Processes end, so anything that reopens is a new process. In both releases, shells reopen in their folders and chats that can resume open again. In the current release, builds, tests, and dev servers start again from the beginning. In the next beta, those (not shells or chats) stay ended and offer **Run again**.
- **Computer restart:** Only chats that can resume open again, and nothing is sent to them. See [Persistence](../../guide/features/persistence/) for crash recovery and other restart details.
- **Setup:** You install BeagleTerm only on your own machine; it uploads its session server when you run `/workspace user@host` over SSH or `/wsl` to open a WSL distribution. An ARM64 host returns `"its processor (aarch64) cannot run the session server"` and `"Plain SSH terminals still work there"`; see [Remoting](../../guide/features/remoting/).
- **Network roaming:** In `/workspace user@host`, remote work runs while you're offline and BeagleTerm reconnects after drops. It isn't mosh: it doesn't predict typing locally or keep a UDP session across IP changes.
- **Ports and files:** Forwarded ports end with the window. A port you forwarded by hand or marked **Always** is forwarded again when BeagleTerm detects it again; see [Port forwarding](../../guide/features/port-forwarding/). You can also upload files by dropping them over the same connection.
- **Phone access:** BeagleTerm's [Phone access](../../guide/features/phone-access/) client (`beagle-web`) serves from `127.0.0.1` over `tailscale serve`, and the project runs no relay server.
- **Background Claude checks:** By default, where `claude` is installed, BeagleTerm sends text from quiet agent terminals and from waiting `/claude` messages to Claude on your account, using some of its quota; see [Privacy](../../privacy/#background-claude-checks).

To try BeagleTerm, start with [Install](../../guide/install/), or read [Limitations](../../guide/reference/limitations/) first.
