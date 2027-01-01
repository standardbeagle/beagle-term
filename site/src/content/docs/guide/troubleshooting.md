---
title: Troubleshooting
description: "Fix common BeagleTerm problems: SmartScreen and Gatekeeper, missing .NET 10 runtime, agent CLIs not found, hosts that won't connect, and Replace now prompts."
head:
  - tag: title
    content: Troubleshooting BeagleTerm - install and connection fixes
---

BeagleTerm errors come from the window or the **session server**, the background program that keeps your terminals and agent chats running when you close the window. On WSL or SSH hosts, BeagleTerm copies a session server there and starts it; messages below call that a "deploy". Search for the exact message, or jump to a symptom:

- Install warnings: [Windows SmartScreen](#windows-smartscreen-warning) or [macOS Gatekeeper](#macos-gatekeeper-quarantine)
- App or phone web host won't open on Windows: [BeagleTerm fails to start on Windows](#beagleterm-fails-to-start-on-windows)
- Local sessions can't find `dotnet`: [`dotnet` is not on `PATH`](#dotnet-is-not-on-path)
- Window or phone web host won't start on Linux: [Linux launch errors](#window-or-phone-web-host-fails-to-start-linux)
- Agent won't start: [Agent CLI not found](#agent-cli-not-found)
- Host won't connect: [Diagnose a host](#diagnose-a-host-with-doctor) or [Another deploy is in progress](#another-deploy-is-in-progress)
- Prompts or stopped programs after updating: [Replace now after an update](#replace-now-after-an-update) or [Local sessions after a BeagleTerm update on Windows](#local-sessions-after-a-beagleterm-update-on-windows)
- Still stuck: [Save a problem report](#save-a-problem-report)

## Windows SmartScreen warning

Windows shows a SmartScreen warning on your first install because the Windows installers aren't Authenticode-signed yet. Since Windows can't verify the publisher for you, check the installer's hash against `SHA256SUMS` before bypassing the dialog so you know the file matches what was published:

1. Download `SHA256SUMS` from the same release as your installer on [standardbeagle/beagle-term-releases](https://github.com/standardbeagle/beagle-term-releases/releases).
2. In PowerShell, inside your download folder, run `Get-FileHash .\BeagleTerm-beta-win-Setup.exe -Algorithm SHA256`.
3. Compare the output with that file's line in `SHA256SUMS` (case doesn't matter). If they differ, don't run the installer.
4. In SmartScreen, click **More info**, then **Run anyway**.

<!-- SCREENSHOT: smartscreen-more-info.png | Windows SmartScreen dialog with More info expanded and the Run anyway button visible, Windows 11 default size, after launching BeagleTerm-beta-win-Setup.exe -->

Later in-app updates check a signed update feed. See [Install](../install/) and [Auto-update](../reference/auto-update/).

## macOS Gatekeeper quarantine

macOS blocks the preview app from opening because macOS preview builds aren't signed with an Apple Developer ID or notarized. Browser downloads carry `com.apple.quarantine`, and unpacking by hand leaves that flag on.

- Download the archive with `curl` instead of a browser (see [Install](../install/#macos-preview)), because `curl` doesn't quarantine files.
- Use the [one-line installer](../install/#install-with-one-line), which clears the quarantine flag for you.
- If a browser already downloaded the archive, clear quarantine once after unpacking:

```bash
xattr -dr com.apple.quarantine ~/.local/opt/BeagleTerm
```

macOS archives for Apple silicon and Intel were introduced in `v1.2.0-beta.2`.

## BeagleTerm fails to start on Windows

The current Windows release needs the .NET 10 runtime (x64) and doesn't bundle it; the next beta carries the runtime. If Windows says .NET is missing when you launch BeagleTerm:

- **Portable zip:** The zip brings no runtime, so install the [.NET 10 runtime (x64)](https://dotnet.microsoft.com/download/dotnet/10.0) first, then relaunch BeagleTerm.
- **`Setup.exe` and the one-line installer:** If the runtime is missing, `Setup.exe` downloads and runs Microsoft's runtime installer, asking first when run by hand and silently in the one-line installer. Microsoft's installer is computer-wide and normally asks for admin approval; BeagleTerm itself installs per user without admin rights.
- **Phone web host on Windows:** The phone web host is the optional add-on that serves your terminals to a phone browser. If it shows `The web host add-on needs the ASP.NET Core runtime (Microsoft.AspNetCore.App 10), which is not installed.`, install the [ASP.NET Core 10 runtime](https://dotnet.microsoft.com/download/dotnet/10.0) separately.

## `dotnet` is not on `PATH`

Builds that start the local session server with `dotnet` fail when `dotnet` isn't on `PATH`, showing:

- `The local session server didn't start — ...`
- `Local session server failed to start: ...`

Linux and macOS archives since `v1.2.0-beta.2` carry the runtime, so this hits only three cases: the current release on Windows, the old `v1.2.0-beta.1` on any system, and builds made with `BEAGLE_SELF_CONTAINED=0`.

On Windows, run `where.exe dotnet` in PowerShell. If it finds nothing, install the runtime (see [BeagleTerm fails to start on Windows](#beagleterm-fails-to-start-on-windows)) or add an existing `dotnet` folder to your user `PATH`. If it finds `dotnet`, run `dotnet --list-runtimes` to see the installed versions; if `Microsoft.NETCore.App 10` is missing, install it, then relaunch BeagleTerm.

On Linux or macOS, upgrade to the current release archive if you can. On a framework-dependent build, install the runtime and expose `dotnet`:

1. Install the .NET 10 runtime from your package manager (`dotnet-runtime-10.0`) or with Microsoft's script:

   ```bash
   curl -fsSL https://dot.net/v1/dotnet-install.sh | bash -s -- --runtime dotnet --channel 10.0
   export DOTNET_ROOT="$HOME/.dotnet" PATH="$HOME/.dotnet:$PATH"
   ```

2. If you used Microsoft's script, add that `export` line to your shell profile.
3. In the shell that starts BeagleTerm, run `dotnet --list-runtimes` and confirm `Microsoft.NETCore.App 10` appears.
4. Relaunch BeagleTerm.

## Window or phone web host fails to start (Linux)

- **Window fails to open:** Install WebKitGTK 4.1 and libnotify. On Ubuntu 24.04 or Debian 13, run `sudo apt install libwebkit2gtk-4.1-0 libnotify4`; on Fedora, run `sudo dnf install webkit2gtk4.1 libnotify`.
- **Phone web host fails:** If you see `The web host add-on needs the ASP.NET Core runtime (Microsoft.AspNetCore.App 10), which is not installed.`, upgrade to the current Linux release, which has included that runtime since `v1.2.0-beta.2`. On an older release, install it:

  ```bash
  curl -fsSL https://dot.net/v1/dotnet-install.sh | bash -s -- --runtime aspnetcore --channel 10.0
  ```

  On Windows, see [BeagleTerm fails to start on Windows](#beagleterm-fails-to-start-on-windows).

## Agent CLI not found

BeagleTerm runs coding-agent CLIs from the session server on the session's host, so the CLI must be an executable on its `PATH`. When it's missing, you'll see one of these messages, though `Could not start Claude:` and `Failed to start ACP agent:` have other causes too:

- `'<name>' was not found on the host's PATH. Install it there, or add its directory to PATH in the shell profile the session server reads (e.g. ~/.bashrc), then try again. A shell alias or function is not a program a terminal can start.`
- `Could not start Claude: ...`
- `GitHub Copilot CLI ('copilot') was not found on the host that runs this session. Install it with ...`; each built-in `/acp` agent names itself and says how to install it.
- `Failed to start ACP agent: ...`
- `agent-not-found: <agent> is not installed on this host` (shown for a queued backlog session)

Check that host:

1. **Install the CLI on the session's host.** In `/wsl` or remote `/workspace` SSH tabs, `/claude` and `/acp` run on that remote host, not on your desktop.
2. **Make sure `PATH` resolves to an executable.** The session server spawns programs directly, not aliases or functions. On Unix it asks your login shell for its `PATH` once at startup; on Windows it reads User and Machine `PATH`. Run `command -v claude` on Linux or WSL, or `where.exe claude` on Windows (for your agent's name). If it prints an alias, function, or nothing, add the folder to `PATH` in your login profile or Windows user `PATH`. Then restart the local session server with **Close all**, which ends everything running in local terminals (see [below](#local-sessions-after-a-beagleterm-update-on-windows)). On SSH and WSL hosts, BeagleTerm starts the server in a plain non-interactive shell, so a `~/.bashrc` export may not reach it; no way there has been tested. If it's already on `PATH`, run the CLI once on that host and read its error.
3. **Name the `/acp` agent if you're using one.** Pass `/acp copilot`, `/acp agy`, `/acp opencode`, `/acp codex`, or `/acp cursor`, or set `BEAGLE_ACP_COMMAND`. See [Coding agents](../features/coding-agents/).

## Diagnose a host with `/doctor`

Type `/doctor <host>` in BeagleTerm's command bar or click **Diagnose…** in the sidebar host menu to see why a WSL or SSH host won't connect. Where a repair exists, `/doctor` shows it beside a **Fix** button; "daemon" here means the session server.

| Message | Cause and fix |
| --- | --- |
| `The login failed. See the diagnostic log for details.` (or the reason SSH itself returned) | The SSH login check failed. Read the reported reason, then check `debug-*.log` in `%APPDATA%\BeagleTerm` on Windows or `~/.local/share/beagle-term` on Linux. Check reachability, credentials, `~/.ssh/config`, and `~/.ssh/known_hosts`. If a host's key changed, confirm with its owner, then run `ssh-keygen -R <host>`. |
| `its processor (aarch64) cannot run the session server` | Shown for `aarch64` (ARM64) hosts. `/workspace` and `/wsl` need a 64-bit x86 Linux host, since no released build carries an ARM64 session server. Plain SSH still works with `/ssh user@host`. |
| `Remote architecture '<arch>' is not supported. Supported architectures: x86_64 (linux-x64), aarch64 (linux-arm64).` | Shown on processors other than `x86_64` or `aarch64`. It names `aarch64` by mistake; as above, ARM64 has no session server. |
| `WSL is not installed — install it with 'wsl --install' in an admin PowerShell, then restart Windows.` | Run `wsl --install` in an elevated PowerShell prompt, then restart Windows. |
| `WSL isn't responding — wsl.exe didn't answer in 10s. Windows' WSL service may be hung; restart it (Restart-Service LxssManager, or WslService on newer Windows, in an admin PowerShell), or reboot.` | Windows' WSL service didn't reply within 10 seconds. Restart `LxssManager` or `WslService` from an elevated PowerShell prompt, or reboot Windows. |
| `Distro '<name>' not found — it is not in 'wsl --list'. Check the name, or install it with 'wsl --install -d <name>'.` | Check `wsl --list` and pass the exact name to `/wsl <distro>`. |
| `Stale socket found (daemon crashed); socket needs cleanup` | A previous session server exited without removing its socket. Click **Fix** beside `Clean stale socket and restart daemon`. |
| `Daemon socket present but its pid file is missing; cannot tell whether a daemon owns it` | Because `/doctor` can't confirm the socket is dead, it keeps it so a live session server isn't orphaned. Click **Fix** beside `Reconnect (a live daemon will answer; nothing is removed)`. |
| `Server version mismatch (local differs from remote)` | The host is running a different session-server build than your desktop. Click **Fix** beside `Redeploy server binaries`, or choose **Replace now** when prompted. |
| `Not connected: no bridge to this host is open (nothing was started to check)` | Normal before connecting to the host. Click **Fix** beside `Connect now (deploys and starts the daemon if needed)`. |

See [Remoting](../features/remoting/).

## "Another deploy is in progress"

You'll see this when two windows upload the session server to one host at once, or an earlier deploy crashed holding its lock:

```text
Another deploy is in progress on <host> and no session server is running yet.
```

BeagleTerm holds `~/.beagle-term.deploy.lock` during an upload (or `~/.beagle-term-<instance>.deploy.lock` with `BEAGLETERM_INSTANCE`), waiting 30 seconds before showing this.

- **Another window is deploying:** Wait for it to finish and retry; once the session server is up, BeagleTerm attaches to it.
- **A previous process crashed mid-deploy:** A dead process's lock on the same machine clears automatically. A lock from another machine or an older build without an owner record expires after **300 seconds (5 minutes)**.
- **Inspect or remove the lock:** On the host, run `ls -la --time-style=+%s ~/.beagle-term.deploy.lock` to print its timestamp in seconds since 1970 (compare with `date +%s`), and run `rm ~/.beagle-term.deploy.lock` only when sure no deploy is running. For a named instance, use `~/.beagle-term-<instance>.deploy.lock` in both commands.

## "Replace now" after an update

Connecting to a WSL or SSH host whose session server runs a different build can open **Replace the session server?**. Nothing has stopped while it's open; your choice decides what happens to running work:

- **Drain, then replace:** Lets running terminals finish, holds new terminals for the new build, and switches over once the host is idle.
- **Replace now:** Starts a cancellable countdown to warn running terminals, then replaces the session server. If that server can upgrade live, your terminals carry over; otherwise it restarts and the old processes end.
- **Keep older server:** Leaves the older session server running.
- **Decide later** (`Esc`): Closes the dialog without answering. Leaving it unanswered keeps the running server (`Unanswered questions keep the running server; its tab then offers Replace now.`).

When a session server restarts, the old processes end (set `BEAGLE_AUTO_RESTART=off` to turn automatic restarts off):

- **Planned stop, replacement, or in-app update:** Plain shells reopen in the same folder, and resumable chats reopen (a working agent is told to continue unless you turn off **Settings > Agent chats > Continue after an upgrade**). Non-resumable chats open read-only with **Resume** or **Start over**. In the current release, builds, tests, and dev servers restart from the beginning, except publish or push commands; in the next beta, they stay ended with **Run again**.
- **Crash:** Chats reopen read-only with **Resume** or **Start over**.
- **Computer restart:** Only resumable agent chats reopen automatically, with nothing sent.

Don't set `BEAGLE_AUTO_REPLACE_SERVER=1` outside headless tests, because it skips this prompt and replaces the server automatically. See [Environment variables](../reference/environment/).

### "Upgrade the session server?"

When an upgrade would cut off some work, BeagleTerm opens **Upgrade the session server?** and lists what would stop.

- **Upgrade now** (or **Restart now**): Proceeds after you check the list. **Upgrade now** keeps terminals running and stops or resumes the rest of what the list names; **Restart now** means the host can't upgrade live and its programs will end.
- **Later:** Keeps the running session server.
- **No answer:** Keeps the running server (`Unanswered questions keep the running server; its tag then offers the upgrade again.`). The tag is the small label beside the host's name.

## Local sessions after a BeagleTerm update on Windows

In the current release, an in-app BeagleTerm update on Windows stops the local session server and ends local programs. After the restart, BeagleTerm starts eligible programs again when it knows their starting folder, so let scripts that mustn't run twice finish first.

BeagleTerm checks for updates automatically, but the update package isn't downloaded until you ask; once downloaded, it installs on your next start. In the next beta, it waits for your click and normally keeps the local session server running.

If you don't want programs to start again after an update, turn automatic restarts off. The session server reads the variable when it starts, so it has to be restarted once:

1. Run `setx BEAGLE_AUTO_RESTART off` on Windows, or export `BEAGLE_AUTO_RESTART=off` in the shell that starts BeagleTerm on Linux.
2. **Finish local work first:** choose **Close all** in the top-left **≡** menu. It asks first, then stops the local session server and ends every local session before exiting.
3. Start BeagleTerm again from the Start menu or a new shell.

See [Auto-update](../reference/auto-update/).

## Save a problem report

Save a local problem report to inspect and attach to a [GitHub issue](https://github.com/standardbeagle/beagle-term/issues).

1. Choose **Report a problem…** from the top-left **≡** menu or **Settings → General**, run `/report`, or run `bctl report` from a shell while a BeagleTerm window is open.
2. In the preview, choose what to include: **Version, operating system and instance**, **The last 200 lines of the diagnostic log**, and **Recent errors, interrupted sessions and the shape of the layout (no terminal contents)**. Leave **Hide my user name, home folder, host name, tokens, e-mail and IP addresses** (on by default) selected, then click **Save**.
3. Open `report.md` and `state.json` in `%LOCALAPPDATA%\beagle-term\reports` on Windows or `~/.local/share/beagle-term/reports` on Linux before sharing. BeagleTerm keeps the newest 20 locally and uploads nothing. Pattern-based hiding covers only those six items, so read both files first.

See [Problem report](../reference/problem-report/).
