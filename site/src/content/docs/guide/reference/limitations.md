---
title: BeagleTerm limitations
description: BeagleTerm limitations today, from platforms and file transfer to persistence, the terminal emulator and updates. Read what it does not do before relying on it.
head:
  - tag: title
    content: "BeagleTerm limitations and known gaps: what it does not do"
---

BeagleTerm is in beta. Three limits matter most: [platform support](#platforms) excludes ARM64 remote hosts and leaves macOS as an unsigned preview, and [stopping a session server or updating on Windows](#persistence) ends running programs. Where `claude` is installed, [two background checks](#background-calls-and-telemetry) use its quota by default. A background **session server** owns your terminals, coding-agent chats, and command history, and the window only attaches and detaches.

## Platforms

Type `/wsl` for a WSL distribution or `/workspace user@host` for an SSH host in BeagleTerm's command bar to run a session server there so sessions survive a disconnect.

| Role | Platform | Status today |
| --- | --- | --- |
| Desktop client | Windows 11 x64 | Supported, with an installer (`Setup.exe`) and a portable zip that both self-update. The current release needs the [.NET 10 x64 runtime](https://dotnet.microsoft.com/download/dotnet/10.0); the next beta bundles it. |
| Desktop client | Linux x64 | Self-contained release archive (`BeagleTerm-linux-x64.tar.gz`). Requires WebKitGTK 4.1 and `libnotify4`, with no self-update. |
| Desktop client | macOS (Apple silicon and Intel) | Unsigned preview shipped as self-contained archives, with no DMG and no self-update. The one-line installer creates an `.app` bundle; unpacking by hand doesn't. |
| Remote host (`/wsl`, `/workspace`) | Linux x64 | Supported. Uses the host's .NET 10 runtime when present, or uploads a self-contained copy of the session server. |
| Remote host (`/wsl`, `/workspace`) | Linux ARM64 (`aarch64`), macOS, Windows | Not supported. ARM64 is refused because no session server ships for it; plain `/ssh` terminals still work there. |

On Windows, BeagleTerm installs per user without administrator rights. If .NET 10 is missing, `Setup.exe` downloads Microsoft's runtime installer, which installs machine-wide and asks Windows for administrator approval. Starting `Setup.exe` by hand prompts first; the one-line installer runs it silently. The portable zip brings no runtime, so install .NET 10 yourself first.

- **Raw `/ssh` and `/docker`:** these commands start an `ssh` or `docker exec` client on the current tab's host. Closing the window leaves that client running, and the terminal ends when the client exits or that host's session server stops. They deploy no session server at the destination, so agent chats, port forwarding, the file tree, and git panels aren't available through the raw connection. See [Remoting](../../features/remoting/).
- **SSH forwarding and `HostKeyAlias`:** for `/workspace` connections, BeagleTerm forces `ForwardAgent=no` and `ForwardX11=no` regardless of your SSH config, so SSH agent forwarding and X11 forwarding aren't supported. It also passes the resolved host name to the SSH library, so `HostKeyAlias` entries in your SSH config aren't applied. Raw `/ssh` runs the host's own `ssh` client and isn't affected by either restriction.

## Files and ports

- **No file share:** BeagleTerm doesn't mount a remote folder and doesn't include an SFTP browser.
- **Folder downloads:** `/sync down` downloads whole folders with no size or entry limit, stopping if less than 256 MB of free space would remain on this computer. Over SSH, it skips symbolic links and names Windows can't store, listing up to 1,000 skipped names as a sample. See [File transfer](../../features/file-transfer/).
- **Links in dropped folders:** when you drag and drop a folder, BeagleTerm skips symbolic links, Windows junctions, and other reparse points rather than following them.
- **File size caps:** `/edit` and whole-file reads and writes through the session server are each capped at 50 MiB per file. `/view` shows images, audio, video, and PDFs of any size because it reads them in parts, and shows the first 2 MiB of a text file. Uploads and downloads have no size limit.
- **Port forwarding scope:** port detection covers `/workspace` SSH connections only, so `/wsl` sessions aren't offered forwards. It detects only TCP listeners on loopback or wildcard addresses, skipping port 22 and listeners bound to a single external address. New ports offer **Forward**, **Always**, **Ignore**, or **Never**, and forward automatically only after you chose **Always** or clicked **Forward** before.
- **Port forwarding lifetime:** forwards end when the BeagleTerm window closes. The Ports drawer has no field to forward a port that isn't listening yet, though opening a remote localhost page in the window also forwards its port. See [Port forwarding](../../features/port-forwarding/).

## Persistence

Closing the window leaves your programs running in the session server. A **live upgrade** hands running terminals to the new session server on Linux and Windows, not macOS yet. On Windows, this is the local session server on your own PC. The in-app Windows update in v1.2.0-beta.3 doesn't use it and stops the local session server.

- **Scripts that shouldn't run twice:** let them finish before you stop a session server or restart after a downloaded Windows update, because the current release can start them again from the beginning.

| Event | Do running programs survive? | What BeagleTerm reopens |
| --- | --- | --- |
| Live upgrade of a session server | Terminals: yes. `/claude`: yes on Windows; stops and resumes on Linux (survives in the next beta with .NET 10). `/acp` and command-bar commands stop after asking. | Resumed `/claude` chats on Linux. |
| Session server crash | Terminals survive on Windows in a separate host process (Linux isn't verified); chats stop. | Chats reopen read-only with **Resume** or **Start over**. |
| Planned stop or replacement of the session server | No; old processes end. | Shells, resumable chats, and command restarts (see below). |
| Windows in-app update | Current release: no. Next beta: normally yes, unless the server runs from the install folder. | Same as a planned stop in the current release. |
| Host reboot | No; old processes end. | Resumable agent chats only, with nothing sent. |

- **Shells and chats after a stop:** after a planned stop, replacement, or current-release Windows update, plain shells reopen in the same folder and resumable chats reopen (a working agent is told to continue). Non-resumable chats reopen read-only with **Resume** or **Start over**. Command history, transcripts, and your desktop layout (which tabs and panes were open) survive. See [Persistence](../../features/persistence/).
- **Commands after a stop:** recovery starts new processes instead of keeping old ones alive. In the current release, builds, tests, and dev servers start again from the beginning when BeagleTerm knows their starting folder, except publish or push commands. In the next beta, they stay ended and offer **Run again**.
- **Turning recovery off:** to stop shells, resumable chats, and commands from starting again, [set `BEAGLE_AUTO_RESTART=off`](../environment/#setting-a-variable) in the server's environment. A running session server keeps its startup environment, so restart it after changing the variable. On SSH and WSL hosts, BeagleTerm starts the server in a non-interactive shell, so `~/.bashrc` may not apply and no method there has been tested.
- **Transcript size:** transcripts aren't deleted by age or size. Once a live transcript reaches 8 MB (`BEAGLE_TRANSCRIPT_FILE_BYTES`), its older half moves into a `.archive` file, which keeps growing, so the cap doesn't bound total disk use. See [Environment variables](../environment/).
- **Restored panels:** git status, bisect, conflicts, history, graph (with its count/all arguments), and blame when it names a file persist across a restart and re-fetch their data. Code summary, module map, checks, and HTTP panels also restore.

## Interface

- **Unrendered widget kinds:** BeagleTerm renders structured output as widgets, such as tables, charts, and panels. Several planned kinds have no built-in renderer yet: `sqlResult`, `noSqlResult`, `graphqlResult`, `apiEndpoint`, `dockerContainer`, `logStream`, `markdown`, and `metrics`. See [Live output](../../features/live-output/).
- **No built-in model:** BeagleTerm hosts coding-agent CLIs you install and authenticate yourself. Dedicated chat panels cover `/claude` and `/acp`. Codex has a chat panel through `/acp codex` (the `codex-acp` adapter). Codex CLI and Gemini CLI also run as terminal programs where BeagleTerm detects when they wait at a prompt. See [Coding agents](../../features/coding-agents/).
- **Agent detection on macOS:** on a macOS client's local sessions, BeagleTerm doesn't read the host process list to detect a coding agent running in a terminal. Instead, it relies on the agent reporting itself through an agent hook or `OSC 7501`, an escape sequence a program can send to say what it's doing.
- **Bash layer coverage:** PsBash, BeagleTerm's built-in bash layer for PowerShell, isn't a full bash implementation. It reads `~/.psbashrc` instead of `.bashrc`, and its `uname` reports a MINGW64 value on Windows like Git Bash. For scripts that need the host's real bash, run `/x bash` in the command bar to open it in a terminal of its own. See [Cross-platform bash](../../features/bash/) for what your build covers.

## Background calls and telemetry

Where a `claude` CLI is installed, two default checks use its account and quota: Claude Haiku titles quiet agent terminals and programs BeagleTerm can't read, and Claude Sonnet checks queued `/claude` messages for separate work. Both send terminal or chat text with no tools and remove stored secrets first (pattern matching can still miss some); see [Privacy](../../../privacy/#background-claude-checks) for what they send, their limits, and how to turn them off.

- **Update checks:** BeagleTerm checks the release list and signed update feed by itself to see whether a newer release exists. It downloads an update package only when you ask for it.
- **Usage statistics:** BeagleTerm sends no usage statistics. The code has an opt-in feature for them, but it's switched off in every released build, so it never asks, counts, or sends anything.
- **Hosted PowerShell SDK telemetry:** whether the hosted PowerShell SDK sends anything on its own is still an open question. It bundles ApplicationInsights 2.23.0, no code in BeagleTerm sets an opt-out for it, and nobody has captured its traffic yet.

## Terminal emulator

BeagleTerm runs two terminal emulators: `xterm.js` draws the window, and a second emulator (`XTerm.NET`) in the session server keeps the screen state so reattaching paints the current screen instead of replaying raw bytes.

- **Inline images (Sixel and iTerm2):** `DCS q` and `OSC 1337;File=...;inline=1` are supported and survive reattach while wholly on screen. Images that have scrolled into scrollback, images placed at a different cell size, or images present before a column resize aren't re-emitted on reattach. Payloads over 4 MiB display but aren't retained; retention is capped at 64 images or 8 MiB (oldest dropped first).
- **Other DCS sequences:** `DECRQSS`, `XTGETTCAP`, and tmux passthrough are skipped with no reply.
- **OSC 52 clipboard:** the window handles OSC 52 under a clipboard policy. By default, programs can write to the clipboard and reads ask first; you can set both to allow, ask, or deny in **Settings > Privacy**. The session server's emulator discards OSC 52.
- **OSC 133 shell integration:** prompt start `A` and exit status `D` stay recorded when you resize the terminal and text wraps again; `B` and `C` are ignored.
- **OSC 10/11/12 and OSC 4 color queries:** color queries return fixed replies (white/black/white) when the program didn't set a color itself, and `OSC 4` queries for unchanged palette entries get no reply.
- **Kitty keyboard protocol:** flags are tracked across reattach, but the frontend `xterm.js` renderer doesn't encode keys in the Kitty protocol, so programs still receive legacy key bytes.

## Distribution

- **No delta updates:** each Windows update downloads a full package of about 250 MB.
- **Downloaded updates install at the next start:** once you download an update, the current release installs it the next time you start BeagleTerm, even if you didn't press the restart button. That stops local programs and triggers [automatic recovery](#persistence). In the next beta, installation waits for your click.
- **No Authenticode signature yet:** the Windows installer isn't signed, so Windows SmartScreen can warn on first install. Every release publishes `SHA256SUMS`. See [Auto-update](../auto-update/) and [Troubleshooting](../../troubleshooting/).
- **No Apple Developer ID signature or notarization:** macOS preview builds aren't signed or notarized. Download the archive with `curl`, because Gatekeeper blocks a browser download until you clear its quarantine flag, or use the one-line installer, which clears the flag for you. See [macOS preview install](../../install/#macos-preview).
- **No self-update outside Windows:** the app tells you when a newer release exists. Upgrade Linux and macOS installs by running the one-line installer again or by replacing the unpacked directory. See [Install](../../install/).
- **Not on winget yet:** winget manifests are produced only for stable releases, and there's no stable release yet.

## Last reviewed

Last reviewed on **2026-12-31** against [v1.2.0-beta.3](https://github.com/standardbeagle/beagle-term-releases/releases/tag/v1.2.0-beta.3). If a limit here looks out of date, check the [releases page](https://github.com/standardbeagle/beagle-term-releases/releases) for a newer build. If you hit one that's missing, save a [problem report](../problem-report/) and attach it to an issue.
