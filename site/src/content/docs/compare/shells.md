---
title: BeagleTerm and shells
description: "BeagleTerm is a terminal, not a shell. It hosts PowerShell with a bash layer and runs any other shell in a tile. See how that compares with Nushell and fish."
head:
  - tag: title
    content: "BeagleTerm vs PowerShell, Nushell and fish: shells compared"
---

BeagleTerm is a terminal, not a replacement for your shell. Its command bar is the default prompt: it tries each line as bash first through PsBash and falls back to PowerShell.

Type `/x <program>` there to run another shell in a **terminal tile**, a separate pane for an interactive program. Install that shell on the machine you're working on, because BeagleTerm doesn't bundle other shells. A background **session server** owns the default prompt and every tile, so your shells keep running when you close the window; [Persistence](../../guide/features/persistence/) covers restarts and updates.

| Shell | Strengths and trade-offs | In BeagleTerm |
| --- | --- | --- |
| PowerShell [7.7.1](https://github.com/PowerShell/PowerShell/releases/tag/v7.7.1) | It passes objects through pipelines and supports [SSH remoting](https://learn.microsoft.com/powershell/scripting/security/remoting/ssh-remoting-in-powershell) when configured as an SSH subsystem on the target. | The default prompt hosts 7.6.11 with PsBash. Run `/x pwsh` for the host's installed version. |
| Nushell [0.118.0](https://github.com/nushell/nushell/releases/tag/0.118.0) | It pipes structured data and uses its own language. Its [docs](https://www.nushell.sh/book/coming_from_bash.html) note it isn't bash compatible and rejects `&&`, `\|\|`, and `2>&1`. | Open it with `/x nu`. |
| fish [4.10.0](https://github.com/fish-shell/fish-shell/releases/tag/4.10.0) | It's built for interactive use. Its [docs](https://fishshell.com/docs/current/fish_for_bash_users.html) state it's intentionally not POSIX-compatible. | Open it with `/x fish`. |
| bash [5.3](https://ftp.gnu.org/gnu/bash/), [patch 20](https://ftp.gnu.org/gnu/bash/bash-5.3-patches/) | It runs bash scripts directly without PsBash translation. | Open it with `/x bash` when a script needs real bash. On Windows, use `/wsl` or install bash first. |

Versions and source links were checked on 2026-12-31.

## What BeagleTerm adds

- PowerShell objects at the default prompt, such as `Get-Process`, render as grids and other widgets; see [Live output](../../guide/features/live-output/).
- The same default prompt works on Windows and Linux. `/wsl` opens WSL and `/workspace user@host` opens an SSH workspace, running a session server on that host; external commands must be installed there.

## What it does not do

- PsBash doesn't run arbitrary bash scripts with full fidelity; see [Cross-platform bash](../../guide/features/bash/).
- BeagleTerm doesn't read `.bashrc` directly, though on Linux it imports aliases from your interactive shell (including `~/.bashrc`). Put other startup commands for the default prompt in `~/.psbashrc`.
- Terminal tiles show the program's own output, without the default prompt's object widgets; use `/x` to keep your shell if you don't need them.
- `/wsl` and `/workspace` need 64-bit x86 Linux. ARM64 hosts are refused with `its processor (aarch64) cannot run the session server`, though `/ssh user@host` still opens a plain SSH terminal.

To try the default prompt or your own shell, follow [Install](../../guide/install/).
