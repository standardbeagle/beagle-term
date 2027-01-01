---
title: BeagleTerm and other terminals
description: "Compare BeagleTerm with Windows Terminal, WezTerm, Ghostty, kitty, Alacritty, Warp, Wave, Tabby, Hyper, iTerm2, Rex and Termius: what each keeps when the window closes."
head:
  - tag: title
    content: "BeagleTerm vs other terminals: Windows Terminal, Warp, Rex"
---

Close BeagleTerm during a build or coding-agent chat and it keeps going, because a background **session server** owns your terminals, commands from its command bar, and chats. Among other terminals, Rex, WezTerm's multiplexer, and Wave's durable SSH sessions can keep processes running; others end them, restore screens, or relaunch programs.

Details come from each project's docs, releases, or code, checked on 2026-12-31. "Not documented" means those sources didn't say whether programs survive closing the window.

| Terminal | Latest release | When the window closes | Notes and limits |
| --- | --- | --- | --- |
| **BeagleTerm** | [`v1.2.0-beta.3`](https://github.com/standardbeagle/beagle-term-releases/releases/tag/v1.2.0-beta.3), 2026-12-25 | Terminals, command-bar commands, and chats keep running. | It runs on Windows and Linux, with an unsigned macOS preview. |
| Windows Terminal | [1.25.3551.0](https://github.com/microsoft/terminal/releases/tag/v1.25.3551.0), 2026-12-22 | Running programs end. `firstWindowPreference: persistedLayoutAndContent` restores layout and screen contents; see [schema](https://raw.githubusercontent.com/microsoft/terminal/v1.25.3551.0/doc/cascadia/profiles.schema.json) and [1.21 notes](https://github.com/microsoft/terminal/releases/tag/v1.21.2361.0). | It's the default Windows terminal. |
| WezTerm | [20240203-110809-5046fc22](https://github.com/wezterm/wezterm/releases/tag/20240203-110809-5046fc22), 2024-02-03; [nightlies](https://raw.githubusercontent.com/wezterm/wezterm/main/docs/changelog.md) continue | Built-in [multiplexer domains](https://raw.githubusercontent.com/wezterm/wezterm/main/docs/multiplexing.md) (background servers) keep sessions alive over Unix, SSH, or TLS. | It runs on Windows, Linux, and macOS. SSH domains need a compatible `wezterm` remotely. |
| Ghostty | [1.4.0](https://ghostty.org/docs/install/release-notes/1-4-0), 2026-10-27 | On macOS, [`window-save-state`](https://ghostty.org/docs/config/reference) restores window state without processes. Linux isn't documented. | It's native on [macOS and Linux](https://ghostty.org/docs/about), with no official Windows GUI. |
| kitty | [0.51.1](https://github.com/kovidgoyal/kitty/releases/tag/v0.51.1), 2026-11-23 | [Session files](https://raw.githubusercontent.com/kovidgoyal/kitty/v0.51.1/docs/sessions.rst) (`save_as_session`) recreate windows and relaunch programs. Its [FAQ](https://raw.githubusercontent.com/kovidgoyal/kitty/v0.51.1/docs/faq.rst) says it lacks remote persistence. | [`kitten ssh`](https://raw.githubusercontent.com/kovidgoyal/kitty/v0.51.1/docs/kittens/ssh.rst) supports `-L`/`-R` without port detection. It adds `transfer` and [tab status](https://github.com/kovidgoyal/kitty/blob/master/docs/changelog.rst) via the OSC 7501 escape sequence. |
| Alacritty | [0.17.0](https://github.com/alacritty/alacritty/releases/tag/v0.17.0), 2026-04-06 | Not documented. | Its [README](https://raw.githubusercontent.com/alacritty/alacritty/master/README.md) leaves tabs and splits to a window manager or [multiplexer](../multiplexers/). |
| Warp | [v0.2026.12.16.08.18](https://docs.warp.dev/changelog/2026/), 2026-12-17 | [Quitting](https://docs.warp.dev/terminal/more-features/quit-warning/) ends processes. [Session restoration](https://docs.warp.dev/terminal/sessions/session-restoration/), on by default, brings back windows, tabs, panes, and recent output, not processes. | It's [AGPL-3.0](https://raw.githubusercontent.com/warpdotdev/warp/master/README.md) (MIT UI crates) and works [without an account](https://www.warp.dev/blog/lifting-login-requirement) except some AI and collaboration features. [SSH Warpify](https://docs.warp.dev/terminal/warpify/ssh) is Linux and macOS only; tabs show [agent status](https://docs.warp.dev/agents/capabilities/agent-notifications/). |
| Wave Terminal | [0.14.6](https://docs.waveterm.dev/releasenotes), 2026-12-04 | [Durable sessions](https://raw.githubusercontent.com/wavetermdev/waveterm/main/docs/docs/durable-sessions.mdx) (`term:durable`) are SSH-only and off by default. They survive restarts, updates, and crashes; closing a block ends them. | It's [Apache-2.0](https://raw.githubusercontent.com/wavetermdev/waveterm/main/README.md) with no account on Windows, macOS, and Linux. It adds `wsh file` transfers and `wsh badge` tab status. |
| Tabby | [1.0.238](https://github.com/Eugeny/tabby/releases/tag/v1.0.238), 2026-10-07 | It [remembers tabs](https://raw.githubusercontent.com/Eugeny/tabby/master/README.md). Process survival isn't documented. | Built-in SSH includes an [SFTP panel](https://raw.githubusercontent.com/Eugeny/tabby/master/tabby-ssh/src/components/sshTab.component.pug), port forwarding, and Zmodem. It runs on Windows, macOS, and Linux. |
| Hyper | [3.4.1](https://github.com/vercel/hyper/releases/tag/v3.4.1), 2023-01-08 | Not documented. | It was archived on 2026-11-04; see [hyper.is](https://hyper.is). |
| iTerm2 | [3.7.11](https://iterm2.com/downloads.html), 2026-12-26 | [Session restoration](https://iterm2.com/documentation-restoration.html) keeps jobs alive across crashes and upgrades; `Cmd-Q` (by default) and reboots end them. Single-window close isn't documented. | It's macOS only and shows [tab status](https://github.com/gnachman/iTerm2/blob/master/docs/notes-3.7.txt). [Shell integration](https://iterm2.com/documentation-shell-integration.html) adds drag-and-drop `scp`. |
| Rex | [Mac 1.0.2](https://www.superlogical.com/rex/changelog), 2026-12-24 | The [Rex](https://www.superlogical.com/rex) server holds sessions when the window closes. Supported programs relaunch after a restart. | It's [free with no account](https://www.superlogical.com/updates/rex-available-to-everyone) under a [proprietary license](https://www.superlogical.com/terms). It runs on Mac, iPhone, iPad, and Windows alpha, not Linux; see [BeagleTerm vs Rex](../rex/). |
| Termius | [10.4.1](https://docs.termius.com/changelog), 2026-11-09 | Not documented. | The [Starter tier](https://termius.com/pricing) includes SFTP and port forwarding; sync is paid. It has mobile apps. |

## What is different about BeagleTerm

- Local shells, WSL, and SSH workspaces persist by default without `tmux` or extra setup.
- `/wsl` and `/workspace user@host` run a session server on WSL or SSH as a **workspace**, adding the file tree, git panels, and agents. Workspaces require 64-bit x86 Linux and refuse ARM64.
- On hosts like ARM64, `/ssh user@host` and `/docker` run a client in your current session server; they survive window closes, not stops or reboots. See [Remoting](../../guide/features/remoting/).
- SSH workspaces detect listening TCP ports (except 22) and offer to forward them. Forwarded ports end with the window; a port you forwarded by hand or marked **Always** is forwarded again when BeagleTerm detects it again. See [Port forwarding](../../guide/features/port-forwarding/).

By default, where `claude` is installed, BeagleTerm sends text from quiet agent terminals and from waiting `/claude` messages to Claude on your account, using some of its quota. See [Privacy](../../privacy/#background-claude-checks).

### What ends or starts again

- **Closing the window:** everything keeps running.
- **Live upgrade:** when BeagleTerm connects to a host whose session server is older, it can hand running terminals to the new one (Linux and Windows).
- **BeagleTerm's in-app update on Windows:** in the current release it stops the local session server, so local programs end. In the next beta the server normally keeps running.
- **Planned stop:** in both releases, shells reopen in their folders and chats that can resume open again. In the current release, builds, tests, and dev servers start again from the beginning. In the next beta, those (not shells or chats) stay ended and offer **Run again**.
- **Reboot:** only chats that can resume open again, and nothing is sent to them.

See [Persistence](../../guide/features/persistence/) for everything else.

## What the others do better

- WezTerm, Ghostty, Wave, Tabby, iTerm2, and Rex ship finished macOS apps. Rex has iPhone and iPad apps, Termius has mobile apps, and Tabby has a web app.
- [VS Code Remote-SSH](https://code.visualstudio.com/docs/remote/ssh) in VS Code [1.151.1](https://github.com/microsoft/vscode/releases/tag/1.151.1) (2026-12-19) supports Linux ARM, macOS, and Windows remotes.

Next: [Install BeagleTerm](../../guide/install/), or read [Limitations](../../guide/reference/limitations/).
