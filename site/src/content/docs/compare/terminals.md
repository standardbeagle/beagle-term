---
title: BeagleTerm and other terminals
description: "Compare BeagleTerm with Windows Terminal, WezTerm, Ghostty, kitty, Alacritty, Warp, Wave, Rex, Tabby and Hyper: what each keeps when the window closes."
head:
  - tag: title
    content: "BeagleTerm vs other terminals: Windows Terminal, Warp, Rex"
---

Terminal emulators mostly own the window and the rendering. BeagleTerm adds a server that owns the sessions. This page lists what each alternative documents, as of 2026-11-06 (Rex as of 2026-12-12).

| Terminal | Notes from its own sources |
| --- | --- |
| Windows Terminal (1.25) | The default Windows terminal. Tabs and panes with the host shell. Sessions end with the window. |
| WezTerm | Has unix, SSH, and TLS multiplexer domains that keep sessions alive. The last tagged release is 20240203. |
| Ghostty | Fast, native on macOS and Linux. No official Windows app. |
| kitty (0.50) | `kitten ssh` and a `transfer` kitten for files. No general port forwarding documented. |
| Alacritty | Deliberately has no tabs or splits; pair it with a multiplexer. |
| Warp | Client is AGPL-3.0 with MIT UI crates. SSH Warpify installs a companion on Linux and macOS hosts only. Account requirements were not clear from the sources. |
| Wave Terminal (0.14) | Apache-2.0, no account. Durable sessions are SSH-only and off by default (`term:durable`). Has `wsh file` for file access. |
| Tabby (1.0) | A built-in SSH client. Desktop SFTP is available only through a third-party plugin. |
| Hyper | Archived on 2026-11-04; last release 3.4.1 (January 2023). |
| iTerm2 | Persistence only through `tmux -CC` integration. macOS only. |
| Rex (Mac 1.0.1-preview.2, 2026-12-08) | From Superlogical, the Ghostty team, and built on libghostty. The Rex server holds sessions when the window closes; a server restart relaunches programs rather than keeping them. Windows client in alpha, released iPhone and iPad app, no Linux client yet. License not stated. Checked 2026-12-12; see [BeagleTerm vs Rex](../rex/). |

## What is different about BeagleTerm

- Persistence is built into the window. No tmux or multiplexer domain to configure, on local, WSL, and SSH workspaces.
- Remote hosts get the same behaviour through an automatically deployed daemon, so the file tree, git panels, and agents work there too.
- Forwarding for SSH workspaces is automatic and offered per port. In the sources checked, VS Code documents manual forwarding, and kitty documents no general port forwarding.

## What the others do better

- Rendering speed, theming, and plugin ecosystems are more mature in WezTerm, kitty, and Ghostty.
- Wave, WezTerm, and kitty already run on macOS, where BeagleTerm is an untested preview.
- Wave provides `wsh file`, and kitty provides the `transfer` kitten. BeagleTerm supports file and folder uploads and downloads through its session hosts.
