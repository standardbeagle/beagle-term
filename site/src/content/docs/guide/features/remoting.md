---
title: Remoting
description: Use BeagleTerm's command bar, panels, and long-lived terminals on SSH servers and WSL distros, or open a Mosh terminal when your network changes or drops.
---

![Plain SSH on build-server, then BeagleTerm: files, uploaded picture, edited page, git, and a build surviving a closed window](film:ssh-host)

When you SSH into a server the usual way, you get a bare prompt—no file tree, no git panel, and no tables. An ordinary SSH session usually ends when its connection drops or your window closes, taking whatever you started with it. In BeagleTerm, that server gets the same command bar and panels as your own computer, and your work keeps running there after your window closes or the link drops.

A **session server** makes that possible: it's a small background program on the host that owns your shells, terminals, and coding agents while your window attaches and detaches.

## Connect to an SSH server

To connect to an SSH host, run this in the command bar:

```bash
/workspace demo@build-server
```

BeagleTerm connects in the background, so anything you type queues until it's ready. The **target button**—the control that picks which machine and shell run your next command—switches to **demo@bu…server · ps-bash ▾** with a turning arc; long machine names are shortened in the middle, and the tooltip shows the full name.

Before it installs anything, BeagleTerm opens **Choose how to connect to demo@build-server**:

- **Install helper and connect** puts the session server and `bctl` in `~/.beagle-term` under your account, with no root or host internet needed. Persistence depends on this helper, which stays running after you disconnect.
- **Use plain SSH** installs nothing and opens an ordinary SSH terminal. The shell ends with the connection, and usually whatever you started in it.

If BeagleTerm refuses the connection because it doesn't know the host's key, run `/doctor demo@build-server` (or `/doctor` alone to check the current target), compare the fingerprint in **Connection Doctor** with the one the host's owner gives you (on the host: `ssh-keygen -lf /etc/ssh/ssh_host_ed25519_key.pub`), click **Trust**, and connect again. Hosts named in `~/.ssh/config` are trusted the first time against `~/.ssh/known_hosts`; hand-typed hosts aren't. A changed key is always refused; confirm it with the host's owner, then remove the old line with `ssh-keygen -R build-server`.

Once the turning arc clears, run `ls`. It runs on `demo@build-server` and prints a file table above the command bar.

## What you have there, and what you don't

In BeagleTerm, each **desktop** is a workspace of panels, terminals, and a **console** (the command bar with its output) that you can switch between or detach as a unit. On a host with a session server, the command bar runs `ps-bash` (bash syntax, run by PowerShell) on the server itself, and you can pick PowerShell in the target button. You get tables, the file tree, the git panel, `bctl`, [port forwarding](../../features/port-forwarding/) (on SSH hosts), and [file transfer](../../features/file-transfer/) (`/upload`, `/download`, `/sync`). It uses the server's own `PATH`, exported variables, and shell aliases that don't hide one of BeagleTerm's own commands—not your laptop's. It also loads the server's `~/.psbashrc`; if the server doesn't have one, BeagleTerm sends the default from your **Settings**, only between machines of the same platform.

What doesn't cross over:

- Local dotfiles, `PATH`, environment variables, git config, and command history stay on your computer; the host keeps its own history instead of reading `~/.bash_history`.
- Shell functions, bash completion scripts, and `PS1` stay out of the command bar (and PowerShell's `$PROFILE` isn't loaded); run `/x` to open the server's own shell with its functions, completions, and prompt.
- Local SSH keys, `ssh-agent`, and X11 aren't forwarded.
- Coding agents (`/claude`, `/acp`) run on the host, so install and sign into them there.

## Several machines in one command bar

![npm test passes locally, fails on build-server; one command bar runs node --version on three machines, showing Node 12](film:several-machines)

One console can hold shells on several machines at once. Click the target button or press `Ctrl+Alt+H` to switch machines or shells, or press `Ctrl+Alt+1` through `Ctrl+Alt+9` to jump straight to one.

To run one command elsewhere without changing your target, prefix it with `@` and the target's label or number. Connecting with a `Host` name from `~/.ssh/config` (`/workspace build-server`) gives the target a short label, and numbers like `@2` work with any label:

```bash
@build-server npm test
@2 npm test
```

## When the connection drops

Closing your window or losing the network leaves shells, terminals, and coding agents running on the host. Reconnecting repaints each terminal's screen.

The status bar stays quiet while hosts are healthy. When a link drops, BeagleTerm reconnects on its own and shows where things stand:

- **Reconnecting to build-server · try 3 of 30** — it's trying on its own, so there's nothing you need to do.
- **build-server is away · last seen …** — it now checks less often.
- **build-server unreachable · sessions kept** — the host isn't answering; losing the connection doesn't end your sessions, though if the host itself restarted, they're gone.
- **no session server running** — the host is up, but its session server isn't, so what ran in it has ended; **Reconnect now** starts a new one.

**Reconnect now** tries right away, **Stop trying** ends the retries, and **Diagnose…** checks what's wrong. Rebooting the host or stopping its session server ends running processes; see [Persistence](../../features/persistence/).

## When BeagleTerm updates

When BeagleTerm updates, the session server upgrades quietly if nothing would be cut off. When a coding agent's turn is the only thing in the way, the update waits for it up to a limit and then asks you. If anything else would be cut off, BeagleTerm asks at once with **Upgrade the session server?**, offering **Upgrade now** (or **Restart now**) and **Later**. Set `BEAGLE_UPGRADE_ASK=always` to confirm every upgrade; see [Environment variables](../../reference/environment/).

## Other ways in

On Windows, run `/wsl` for your default WSL distro or `/wsl Ubuntu` for a named one. BeagleTerm installs the session server there without asking and needs no SSH or .NET—only the Linux requirements below. You get the same command bar, panels, and persistence, without port forwarding because Windows already shares `localhost`.

When you don't want a remote session server—or the host isn't Linux x64—two commands open a plain terminal instead, both running on the machine the command bar points at:

- **`/ssh [options] user@host [cmd]`** runs the ordinary `ssh` client.
- **`/docker [options] container [cmd]`** runs `docker exec`, starting `bash` (or `sh` if `bash` isn't there).

Neither gives you panels, port forwarding, or persistence at the destination. Closing your window doesn't end them, because the session server on that machine owns the client—your own computer runs a session server too. Stopping that session server or exiting the client ends them. An SSH terminal also ends if its link drops.

## Terminals over Mosh

![BeagleTerm Mosh terminal on build-server continuing to run after the network drops and comes back](film:mosh)

Mosh gives you a terminal that follows you across sleep, network switches, and packet loss. Choose it over `/workspace` on a flaky or changing network, or when you can't install a session server on the host. It signs in over SSH and then uses UDP, and it needs the host's own `mosh-server`—BeagleTerm installs nothing there, and you install nothing locally.

There's no `/mosh` command. Click **+ New**, enter `mosh://demo@build-server` in **Connect to a host**, and click **Connect**. You can also save one under **+ New** → **Manage Connections...** → **+ Add** → **Mosh** (jump hosts come from `~/.ssh/config`).

The host needs SSH sign-in, `mosh-server` (the `mosh` package), a UTF-8 locale, and UDP ports 60000 to 61000 open directly to it—jump hosts carry only SSH. If `mosh-server` or a UTF-8 locale is missing, or UDP doesn't get through, BeagleTerm shows the fix and offers **Connect over SSH**. After ten seconds of silence, it says when the server was last heard from and keeps up to 1 MiB of typing until it answers. When echo is slow, letters you type can appear underlined before the host confirms them, except where the program hides them, as at a password prompt.

Mosh's limits:

- **Terminal only:** there's no command bar, file tree, git panel, port forwarding, or coding agents.
- **Scrollback gaps:** `mosh-server` syncs only the current screen, so long output can have gaps. For complete output, use a file, `less`, or `/workspace`.
- **Local lifetime:** it survives closing your window, but its key stays in your local session server's memory. Restarting this computer ends it, and updating the local session server does too—there's no live upgrade for Mosh, so BeagleTerm asks first.

## What a host needs

A remote session server needs:

- **64-bit x86 Linux (`x86_64`)** with glibc 2.28 or newer. ARM64 Linux (no payload), musl distros, and Windows SSH hosts are refused, pointing you to plain SSH.
- `tar`, `gzip`, coreutils, `libstdc++`, `libgcc_s`, and `libssl`. If anything's missing, BeagleTerm names it, and usually gives the install command.
- Writable, executable home and socket directories.

No .NET install is required. BeagleTerm sends a smaller payload if a .NET 10 runtime is installed (newer SDKs and .NET 11 don't count), and a self-contained one otherwise.

## SSH details

- **Authentication.** For `/workspace`, BeagleTerm uses its own SSH client rather than the system `ssh` binary (`/ssh` runs the ordinary `ssh`). Key files, passphrase-protected keys, and passwords are what we test. Checking **Remember this password** saves it in **Settings > Secrets** only if login succeeds. An `ssh-agent` should work, though we haven't tested it against a real agent, and we haven't tested sign-in with a one-time code.
- **`~/.ssh/config`.** `Host`, `HostName`, `User`, `Port`, `IdentityFile`, `ProxyJump`, `Include`, and `Match` are honored. `ForwardAgent` and `ForwardX11` are forced off on purpose; directives such as `HostKeyAlias` and `ProxyCommand` aren't applied, and in a `Host *` block they can make the connection fail.
- **Ports.** An explicit port (`/workspace demo@build-server:2222`) wins, then `~/.ssh/config`, then 22.

## Running a second copy

To run an isolated copy of BeagleTerm alongside the default one, set `BEAGLETERM_INSTANCE` or pass `--instance <name>`. It gets its own database, sockets, and remote directory (`~/.beagle-term-<name>`).
