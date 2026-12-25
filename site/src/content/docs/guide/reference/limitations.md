---
title: BeagleTerm limitations
description: BeagleTerm limitations today, from platforms and file transfer to persistence, the terminal emulator and updates. Read what it does not do before relying on it.
head:
  - tag: title
    content: "BeagleTerm limitations and known gaps: what it does not do"
---

BeagleTerm is in beta. This page lists BeagleTerm's limitations: what it does not do today. Read it before you depend on BeagleTerm for daily work.

## Platforms

| Role | Platform | Status today |
| --- | --- | --- |
| Desktop client | Windows 11 x64 | Supported. Installer (`Setup.exe`) and portable zip, both self-updating. |
| Desktop client | Linux x64 | Self-contained release archive (`BeagleTerm-linux-x64.tar.gz`). Requires WebKitGTK 4.1 and `libnotify4`. No self-update. |
| Desktop client | macOS (Apple silicon and Intel) | Unsigned preview, not yet tested on a Mac. Self-contained archives in the current beta; unpacked by hand there is no `.app` bundle (the one-line installer makes one), no DMG, and no self-update. |
| Remote host (`/wsl`, `/workspace`) | Linux x64 | Supported. Uses the host's .NET 10 runtime when present, or uploads a self-contained payload. |
| Remote host (`/wsl`, `/workspace`) | Linux ARM64 (`aarch64`), macOS, Windows | Not supported. ARM64 is detected during host probing, but no session-server payload ships for it. |

Additional connection limits:

- Raw `/ssh` and `/docker` commands start an `ssh` or `docker exec` client on the current tab's host. They survive window close but deploy no session server at the destination. Agent chats, automatic port forwarding, the file tree, and git panels are not available through the raw connection. See [Remoting](../../features/remoting/).
- SSH authentication is tested with keys, passwords, and passphrase-protected keys. Keyboard-interactive authentication has not been verified, and SSH agent forwarding is not supported.
- SSH config directives not implemented by the SSH library (`HostKeyAlias`, `ForwardAgent`) are ignored.

## Files and ports

- **No file share:** no mounted remote file share and no SFTP browser.
- **Folder download limits:** `/sync down` downloads whole folders with no size limit and no limit on the number of entries. BeagleTerm checks the free space on this computer before and during the download, and stops when less than 256 MB would stay free. Over SSH, symbolic links and names Windows cannot store are skipped and listed. See [File transfer](../../features/file-transfer/).
- **Links in dropped folders:** symbolic links and reparse points are skipped rather than followed.
- **File size caps:** `/upload local-path`, `/edit`, and whole-file reads and writes through the session server are each capped at 50 MiB per file. `/view` shows images, audio, video, and PDFs of any size because it reads them in parts, and shows the first 2 MiB of a text file. Files and folders that are dropped, chosen with the Upload buttons, chosen in the file dialog (`/upload` with no path), or sent with `/sync up` have no size limit.
- **Port forwarding scope:** automatic forwarding covers SSH workspaces (`/workspace`) only, TCP only, and listeners bound to loopback or wildcard addresses (port 22 is excluded). Listeners bound to a specific external address are not forwarded.
- **Port forwarding lifetime:** forwards end when the BeagleTerm window closes, and there is no field to forward a port that is not already listening. See [Port forwarding](../../features/port-forwarding/).

## Persistence

- **Restarts end processes:** on Windows, terminals survive a crash of the session server, and on Linux a live upgrade of the session server keeps terminals running. A normal stop, a host reboot, and the in-app Windows update restart still end running processes.
- **What a restart keeps:** command history, agent chat transcripts, and desktop layout. Agent chats reopen read-only with **Resume** where the provider supports it, otherwise **Start over**. See [Persistence](../../features/persistence/).
- **Transcript size:** transcripts are not deleted by age or size. Once a live transcript reaches 8 MB (`BEAGLE_TRANSCRIPT_FILE_BYTES`), its older half moves into a `.archive` file, which keeps growing, so the cap does not bound total disk use. See [Environment variables](../environment/).
- **Git panels:** git status, git bisect, git conflicts, git graph (with its count/all arguments), git blame (when it names a file), and rebase preview panels persist across a restart, and they re-fetch their data on restore. Code summary, module map, checks, and HTTP panels also restore.
- **Raw `/ssh` and `/docker`:** the current tab's session server keeps the client running when the window closes. The terminal ends when the client exits or that session server stops.

## Interface

- **Grid row actions:** object-grid row actions stay bound to the session that produced the grid and refuse to run if that session is gone. See [Live output](../../features/live-output/).
- **Unrendered widget kinds:** several planned widget kinds (`sqlResult`, `noSqlResult`, `graphqlResult`, `apiEndpoint`, `dockerContainer`, `logStream`, `markdown`, and `metrics`) have no built-in renderer yet.
- **No built-in model:** BeagleTerm hosts coding-agent CLIs you install and authenticate yourself. Dedicated chat panels cover `/claude` and `/acp`. Codex has a chat panel through `/acp codex` (the `codex-acp` adapter); Codex CLI and Gemini CLI also run as terminal programs with prompt detection. See [Coding agents](../../features/coding-agents/).
- **Agent detection on macOS:** on a macOS client's local sessions, bare agent detection falls back to self-reports (hooks or OSC 7501) rather than reading the host process list.
- **Dock cards:** terminal dock cards do not show the `stalled` state.
- **Bash layer coverage:** cross-platform bash runs through PsBash, whose coverage depends on the build. The bundled PsBash (0.15.13) supports `[[ ]]`, `shopt`, and functions in `~/.psbashrc`. It reads `~/.psbashrc` instead of `.bashrc`. Its `uname` reports the host kernel on Linux and macOS, and a MINGW64 value on Windows, like Git Bash. Run `/x bash` when you need the host's real shell. See [Cross-platform bash](../../features/bash/).

## Terminal emulator

BeagleTerm runs two terminal emulators: `xterm.js` draws the window, and a server-side one (vendored `XTerm.NET`) keeps the screen state, so reattaching paints the current screen instead of replaying raw bytes. Known gaps:

- **Inline images (Sixel and iTerm2):** `DCS q` and `OSC 1337;File=...;inline=1` are supported and survive reattach while wholly on screen. Images that have scrolled into scrollback, images placed under a different cell size, or images present before a column resize are not re-emitted on reattach. Payloads over 4 MiB display but are not retained; retention is capped at 64 images or 8 MiB (oldest dropped first).
- **Other DCS sequences:** `DECRQSS`, `XTGETTCAP`, and tmux passthrough are skipped with no reply.
- **OSC 52 clipboard:** the window handles OSC 52 under a clipboard policy. By default, programs can write to the clipboard and reads ask first; you can set both to allow, ask, or deny in Settings > Privacy. Only the daemon-side emulator discards OSC 52.
- **OSC 133 shell integration:** prompt start (`A`) and exit status (`D`) are recorded and survive resize reflow; `B` and `C` are ignored.
- **OSC 10/11/12 and OSC 4 colour queries:** colour queries return fixed replies (white/black/white) when the program did not set a colour itself. `OSC 4` queries for unchanged palette entries receive no reply.
- **Kitty keyboard protocol:** flags are tracked across reattach, but the frontend `xterm.js` renderer does not encode keys in the Kitty protocol, so programs still receive legacy key bytes.
- **OSC 99 notifications:** multi-chunk `d=0` payloads are not joined, so a body chunk replaces the title.

## Distribution

- **No delta updates:** each Windows update downloads a full package of about 190 MB.
- **No Authenticode signature yet:** Windows SmartScreen warns on first install. The update feed itself is signed with ECDSA P-256 / SHA-256, and every release publishes `SHA256SUMS`. See [Auto-update](../auto-update/) and [Troubleshooting](../../troubleshooting/).
- **No Apple Developer ID signature or notarization:** macOS preview builds are unsigned and unnotarized. Download the archive with `curl`, because Gatekeeper blocks a browser download until you clear its quarantine flag, or use the one-line installer, which clears the flag for you. See [macOS preview install](../../install/#macos-preview).
- **No self-update outside Windows:** the app tells you when a newer release exists. Upgrade Linux and macOS installs by running the one-line installer again or by replacing the unpacked directory. See [Install](../../install/).
- **Not on winget yet:** winget manifests are produced only for stable releases, and there is no stable release yet.

## Last reviewed

Last reviewed on **2026-12-24** against [v1.2.0-beta.2](https://github.com/standardbeagle/beagle-term-releases/releases/tag/v1.2.0-beta.2). If a limit here looks out of date, check the [releases page](https://github.com/standardbeagle/beagle-term-releases/releases) for a newer build. If you hit one that is missing, save a [problem report](../problem-report/) and attach it to an issue.
