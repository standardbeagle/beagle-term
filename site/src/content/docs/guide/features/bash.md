---
title: Cross-platform bash
description: Every command line is tried as bash first, through PsBash, and falls back to PowerShell.
---

After this page you can use bash syntax on Windows, WSL, and SSH hosts and know where it stops.

## One prompt, two languages

There is no mode switch. Each line is transpiled by PsBash. If the result is bash that PsBash implements, it runs as that. If the line is not valid bash, or uses something PowerShell-specific such as a script block, it runs as PowerShell.

```bash
ps aux | grep node
ls -la | Select-Object -First 5
```

Pipelines into object cmdlets (`*-Object`, `Format-*`, `ConvertTo-*`, `Export-*`, `Get-Member`) keep their objects, so the second line above still renders a rich file table. Text readers such as `Select-String` and `Out-File` receive plain text.

The transpiler runs inside the daemon, so the same line works on a Windows local session and a Linux SSH host.

## Startup file

BeagleTerm reads `~/.psbashrc` when a session starts, not `.bashrc`. Failures in it are non-fatal. For a remote session, the host's own file is read. A default can be pushed to hosts that have none (`settings.psbashrc.mode`).

## Real bash

When you need the host's actual shell, run it in a terminal tile with `/x bash`. Full-screen programs such as `htop` and `vim` run there as well.

## Limits

- Syntax coverage depends on the PsBash version in the build. The project does not publish an exhaustive list, so test a script before relying on it.
- `[[ ]]`, `shopt`, and functions in rc files are not supported.
- `uname` inside PsBash reports a Windows-like value on every host, so do not use it to tell which machine ran a command.
