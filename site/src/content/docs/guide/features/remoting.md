---
title: Remoting
description: Open WSL distros and SSH hosts as persistent sessions, with the session server deployed for you.
---

After this page you can open a WSL distro or SSH host, know what BeagleTerm installs there, and tell the session-server kinds apart from raw connections.

## Connect

| Command | What it opens |
| --- | --- |
| `/wsl [distro]` | A session served by a daemon inside the WSL distro (the default distro if omitted). |
| `/workspace user@host` | A session served by a daemon on an SSH host. |
| `/ssh user@host [cmd]` | A raw SSH terminal with no session server. |
| `/docker container [cmd]` | A raw terminal in a container with no session server. |
| `/doctor host` | Connection diagnostics. |

Only `/wsl` and `/workspace` give you persistence, the file tree, and git panels, and only `/workspace` adds automatic port forwarding (WSL already shares `localhost` with Windows). The raw kinds are plain terminals.

## What gets deployed

On connect, BeagleTerm probes the host in one exec call: architecture, .NET runtimes, and the state of any running daemon. It then picks one payload:

- With a .NET 10 runtime present, the smaller framework-dependent payload.
- Otherwise, the self-contained payload, which needs nothing installed.

A newer SDK or a .NET 11 runtime does not count as compatible. The payload is uploaded to `~/.beagle-term` and started as a daemon. When the app changes, the payload hash differs and BeagleTerm asks before replacing a running daemon (the Replace now button).

Remote hosts must be Linux x64. ARM64 is detected but has no payload.

## SSH details

- Host keys use trust on first use against `~/.ssh/known_hosts`. A changed key is refused.
- Key, password, and passphrase-protected key authentication are exercised by the project's test fixtures. SSH agent and keyboard-interactive support were not verified.
- `Include`, `ProxyJump`, and `IdentityFile` in `~/.ssh/config` are honoured. Directives the SSH library does not implement, such as `HostKeyAlias` and `ForwardAgent`, are not.
- Without an explicit port, BeagleTerm leaves the port to your ssh config and then to 22.

## Running a second copy

Set `BEAGLETERM_INSTANCE` to run an isolated instance with its own database, sockets, and remote install directory (`~/.beagle-term-<name>`). The installed app uses the default instance.
