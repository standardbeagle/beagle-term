---
title: Troubleshooting
description: "Fix common BeagleTerm problems: SmartScreen and Gatekeeper, dotnet not on PATH, agent CLIs not found, hosts that will not connect, and Replace now prompts."
head:
  - tag: title
    content: Troubleshooting BeagleTerm - install and connection fixes
---

Find the BeagleTerm message or symptom you see below. For a WSL or SSH connection problem, run `/doctor <host>` or choose **Diagnose…** from the sidebar host menu.

- Install warnings: [Windows SmartScreen](#windows-smartscreen-warning) or [macOS Gatekeeper](#macos-gatekeeper-quarantine)
- Local sessions fail on Linux or macOS: [`dotnet` is not on `PATH`](#dotnet-is-not-on-path-linux-and-macos)
- The window or phone web host does not start on Linux: [Linux launch errors](#window-or-phone-web-host-fails-to-start-linux)
- An agent will not start: [Agent CLI not found](#agent-cli-not-found)
- A host will not connect: [Diagnose a host](#diagnose-a-host-with-doctor) or [Another deploy is in progress](#another-deploy-is-in-progress)
- A dialog after updating: [Replace now after an update](#replace-now-after-an-update)

## Windows SmartScreen warning

Windows SmartScreen warns on first install because the Windows installers are not Authenticode-signed yet. The update feed is signed with ECDSA P-256 / SHA-256, and every release includes `SHA256SUMS`.

1. Download `SHA256SUMS` from the same release as your installer on [standardbeagle/beagle-term-releases](https://github.com/standardbeagle/beagle-term-releases/releases).
2. In PowerShell, in the download folder, run `Get-FileHash .\BeagleTerm-beta-win-Setup.exe -Algorithm SHA256`.
3. Compare the hash with that file's line in `SHA256SUMS` (case does not matter). If they differ, do not run the installer.
4. In SmartScreen, click **More info**, then **Run anyway**.

<!-- SCREENSHOT: smartscreen-more-info.png | Windows SmartScreen dialog with More info expanded and the Run anyway button visible, Windows 11 default size, after launching BeagleTerm-beta-win-Setup.exe -->

See [Install](../install/) and [Auto-update](../reference/auto-update/).

## macOS Gatekeeper quarantine

macOS preview builds are neither signed with an Apple Developer ID nor notarized. Browser downloads carry `com.apple.quarantine`, and macOS 15 and later remove the Control-click bypass.

- Download with `curl` instead of a browser (see [Install](../install/#macos-preview)), because `curl` does not quarantine files.
- If a browser downloaded the archive, clear quarantine once after unpacking:

```bash
xattr -dr com.apple.quarantine ~/.local/opt/BeagleTerm
```

v1.2.0-beta.2 introduced macOS archives for Apple silicon and Intel. The [one-line installer](../install/#install-with-one-line) clears the flag for you.

## `dotnet` is not on `PATH` (Linux and macOS)

This applies only to v1.2.0-beta.1 and to builds without the runtime. From v1.2.0-beta.2, the release archives carry the runtime, so the first fix is to upgrade. On builds that start the local session server with `dotnet`, if `dotnet` is absent from the `PATH` of the shell that starts BeagleTerm, local sessions fail with a message that begins:

- `The local session server didn't start — ...`
- `Local session server failed to start: ...`

Fix:

1. Install the .NET 10 runtime (`dotnet-runtime-10.0` or Microsoft's script):

   ```bash
   curl -fsSL https://dot.net/v1/dotnet-install.sh | bash -s -- --runtime dotnet --channel 10.0
   export DOTNET_ROOT="$HOME/.dotnet" PATH="$HOME/.dotnet:$PATH"
   ```

2. If you used Microsoft's script, add the `export` line to your shell profile.
3. In the shell that starts BeagleTerm, run `dotnet --list-runtimes` and check that the output includes `Microsoft.NETCore.App 10`.
4. Relaunch BeagleTerm.

## Window or phone web host fails to start (Linux)

- **Window fails to open:** install WebKitGTK 4.1 (`sudo apt install libwebkit2gtk-4.1-0 libnotify4` on Ubuntu 24.04/Debian 13; `sudo dnf install webkit2gtk4.1 libnotify` on Fedora).
- **Phone web host fails:** `The web host add-on needs the ASP.NET Core runtime (Microsoft.AspNetCore.App 10), which is not installed.` Try upgrading to v1.2.0-beta.2, which includes the ASP.NET Core runtime. On an older release, install the ASP.NET Core 10 runtime: `curl -fsSL https://dot.net/v1/dotnet-install.sh | bash -s -- --runtime aspnetcore --channel 10.0`.

## Agent CLI not found

Starting an agent chat or command fails with one of these messages:

- `'<name>' was not found on the host's PATH. Install it there, or add its directory to PATH in the shell profile the session server reads (e.g. ~/.bashrc), then try again. A shell alias or function is not a program a terminal can start.`
- `Could not start Claude: ...`
- `GitHub Copilot CLI ('copilot') was not found on the host that runs this session. Install it with ...` (a built-in `/acp` agent names itself and says how to install it)
- `Failed to start ACP agent: ...`
- `agent-not-found: <agent> is not installed on this host` (a queued backlog session)

Fix:

1. **Install on the session's host.** In `/wsl` or `/workspace` tabs, `/claude` and `/acp` run on that remote host, not on your desktop.
2. **Add the binary's directory to `PATH`, not an alias.** The session server starts non-interactively and supplements its `PATH` from your shell's `PATH` (Unix) or User/Machine `PATH` (Windows), but aliases and shell functions cannot be spawned. Verify with `command -v claude` (Linux/WSL) or `where.exe claude` (Windows), then add the directory to `PATH` in `~/.bashrc`, or to your user `PATH` in Windows environment variables.
3. **Name the ACP agent.** Pass `/acp copilot`, `/acp agy`, `/acp opencode`, `/acp codex`, or `/acp cursor`, or set `BEAGLE_ACP_COMMAND`. See [Coding agents](../features/coding-agents/).

## Diagnose a host with `/doctor`

Run `/doctor <host>` in a terminal or click **Diagnose…** in the sidebar host menu. `/doctor` is read-only until you click a fix.

| Message | Cause and fix |
| --- | --- |
| `SSH connection failed: ...` | Check reachability, credentials, `~/.ssh/config`, and `~/.ssh/known_hosts` (changed host keys are refused). |
| `Remote architecture '<arch>' is not supported. Supported architectures: x86_64 (linux-x64), aarch64 (linux-arm64).` | Shown when connecting, not by `/doctor`. Only Linux x64 hosts have a session-server payload today (`aarch64` is detected, but no payload ships for it). Use raw `/ssh`. |
| `WSL is not installed — install it with 'wsl --install' in an admin PowerShell, then restart Windows.` | Run `wsl --install` in an elevated PowerShell prompt and reboot. |
| `WSL isn't responding — wsl.exe didn't answer in 10s. Windows' WSL service may be hung; restart it (Restart-Service LxssManager, or WslService on newer Windows, in an admin PowerShell), or reboot.` | Restart `LxssManager` (or `WslService`) as administrator, or reboot Windows. |
| `Distro '<name>' not found — it is not in 'wsl --list'. Check the name, or install it with 'wsl --install -d <name>'.` | Check `wsl --list` and pass the exact name to `/wsl <distro>`. |
| `Stale socket found (daemon crashed); socket needs cleanup` | Click **Clean stale socket and restart daemon**. |
| `Daemon socket present but its pid file is missing; cannot tell whether a daemon owns it` | Click **Reconnect** (the doctor keeps unverified sockets so a live daemon is not orphaned). |
| `Server version mismatch (local differs from remote)` | Click **Redeploy server binaries** or use **Replace now**. |
| `Not connected: no bridge to this host is open (nothing was started to check)` | Normal before connecting. Click **Connect now**. |

See [Remoting](../features/remoting/).

## "Another deploy is in progress"

```text
Another deploy is in progress on <host> and no session server is running yet.
```

BeagleTerm holds a per-instance lock at `~/.beagle-term.deploy.lock` (or `~/.beagle-term-<instance>.deploy.lock` with `BEAGLETERM_INSTANCE`) while uploading the daemon.

- **Another window is deploying:** wait a few seconds and retry; BeagleTerm attaches once the session server is running.
- **A previous process crashed mid-deploy:** BeagleTerm clears a lock owned by a dead process on the same machine automatically. A lock left by another machine or an older build without an owner token expires after **300 seconds (5 minutes)**.
- **Inspect on the host:** `ls -la --time-style=+%s ~/.beagle-term.deploy.lock`. Remove it manually only if no deploy is running.

## "Replace now" after an update

After an update, connecting to a WSL or SSH host whose session server runs a different build can open **Replace the session server?**. Nothing on the host has stopped while the dialog is open; your choice decides what happens to the running work:

- **Drain, then replace:** holds new terminals for the new build while running ones finish, then switches once idle.
- **Replace now:** warns running terminals with a cancellable countdown, then replaces the server (live-upgradeable servers hand terminals over; others restart and stop running terminals and chats).
- **Keep older server:** stays on the older daemon. Unanswered dialogs do the same (`Unanswered questions keep the running server; its tab then offers Replace now.`).
- **Decide later** (`Esc`): closes the dialog without answering. The question stays in the Inbox as a card until its countdown ends, and then the older server is kept.

### "Upgrade the session server?"

When the session server can upgrade live and only some work would be cut off, you see **Upgrade the session server?** instead. It lists the work the upgrade would cut off.

- **Upgrade now** (or **Restart now**): upgrade after checking the list.
- **Later:** keep the running server.
- **No answer:** the running server is kept (`Unanswered questions keep the running server; its tag then offers the upgrade again.`). The tag is the host's status tag.

Do not set `BEAGLE_AUTO_REPLACE_SERVER=1` outside headless tests. See [Environment variables](../reference/environment/).

## Save a problem report

Choose **Report a problem…** from the **≡** menu at the top left of the rail (it is also in **Settings → General**), run `/report`, or run `bctl report` from a shell. Review the preview (**Hide my user name, home folder, host name, tokens, e-mail and IP addresses** is on by default), then click **Save**. BeagleTerm writes `report.md` and `state.json` locally (keeping the newest 20) and uploads nothing. Read the saved files before you attach them to a GitHub issue; redaction covers the items listed above, not everything a report can contain. See [Problem report](../reference/problem-report/).
