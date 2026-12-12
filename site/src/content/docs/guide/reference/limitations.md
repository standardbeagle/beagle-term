---
title: Limitations
description: BeagleTerm limitations today, from platforms and file transfer to persistence, the terminal emulator and updates. Read what it does not do before relying on it.
head:
  - tag: title
    content: BeagleTerm limitations - what it does not do | BeagleTerm
---

BeagleTerm is in beta. These are its limitations today, grouped by platform, files and ports, persistence, interface, terminal emulator, and distribution. Read them before you depend on it for daily work.

## Platforms

| Role | Platform | Status today |
| --- | --- | --- |
| Desktop client | Windows 11 x64 | Supported. Installer (`Setup.exe`) and portable zip, both self-updating. |
| Desktop client | Linux x64 | Release archive (`BeagleTerm-linux-x64.tar.gz`). Requires .NET 10 runtime and WebKitGTK 4.1. No self-update. |
| Desktop client | macOS (Apple silicon and Intel) | Unsigned preview, not yet tested on a Mac. No archive in the current beta, no `.app` bundle or DMG, and no self-update. |
| Remote host (`/wsl`, `/workspace`) | Linux x64 | Supported. Uses the host's .NET 10 runtime when present, or uploads a self-contained payload. |
| Remote host (`/wsl`, `/workspace`) | Linux ARM64 (`aarch64`), macOS, Windows | Not supported. ARM64 is detected during host probing, but no session-server payload ships for it. |

Additional connection limits:

- Raw `/ssh` and `/docker` connections run without a session server. Persistence, automatic port forwarding, the file tree, and git panels do not apply to them. See [Remoting](../../features/remoting/).
- SSH authentication is tested with keys, passwords, and passphrase-protected keys. SSH agent forwarding and keyboard-interactive authentication have not been verified.
- SSH config directives not implemented by the SSH library (`HostKeyAlias`, `ForwardAgent`) are ignored.

## Files and ports

- No mounted remote file share and no SFTP browser.
- No directory download: `/sync down` is refused. Single-file `/download` works, and `/sync up` or drag-and-drop uploads files and folders. See [File transfer](../../features/file-transfer/).
- Symbolic links and reparse points inside dropped folders are skipped rather than followed.
- `/upload` is capped at 50 MiB per file. Session-server file operations (`/view`, `/edit`, and remote file reads and writes) are capped at 50 MB.
- Automatic port forwarding covers SSH workspaces (`/workspace`) only, TCP only, and listeners bound to loopback or wildcard addresses (port 22 is excluded). Listeners bound to a specific external address are not forwarded.
- Port forwarding ends when the BeagleTerm window closes, and there is no field to forward a port that is not already listening. See [Port forwarding](../../features/port-forwarding/).

## Persistence

- A running process does not survive a session-server restart or a host reboot. The in-app Windows update restart stops the local session server, which ends local sessions.
- What survives a session-server restart is the record: command history, agent chat transcripts, and desktop layout. Agent chats reopen read-only with **Resume** where the provider supports it, otherwise **Start over**. See [Persistence](../../features/persistence/).
- Transcripts are not deleted by age or size; once a live transcript reaches 8 MB (`BEAGLE_TRANSCRIPT_FILE_BYTES`), older lines move into a `.archive` file. See [Environment variables](../environment/).
- Only `gitStatus`, `gitBisect`, and `gitConflict` panels persist across a restart, and they re-fetch their data on restore. `gitDag` and `gitBlame` panels do not persist.
- Raw `ssh://` and `docker://` sessions have no session server and do not persist.

## Interface

- Object-grid row actions stay bound to the session that produced the grid and refuse to run if that session is gone. See [Live output](../../features/live-output/).
- Several widget kinds declared in the frontend type definitions (`sqlResult`, `noSqlResult`, `graphqlResult`, `apiEndpoint`, `dockerContainer`, `logStream`, `markdown`, and `metrics`) have no built-in renderer yet.
- BeagleTerm hosts coding-agent CLIs you install and authenticate yourself; it has no built-in model or agent. Dedicated chat panels cover `/claude`, `/pilot`, and `/acp`. Codex CLI and Gemini CLI run as terminal programs with prompt detection (Gemini can also run through `/acp`). See [Coding agents](../../features/coding-agents/).
- On a macOS client's local sessions, bare agent detection falls back to self-reports (hooks or OSC 7501) rather than reading the host process list.
- Terminal dock cards do not show the `stalled` state.
- **Bash layer coverage:** Cross-platform bash runs through PsBash, whose coverage depends on the build. `[[ ]]`, `shopt`, and functions in rc files are not supported, `~/.psbashrc` is read instead of `.bashrc`, and `uname` inside PsBash reports a Windows-like value on every host. Run `/x bash` when you need the host's real shell. See [Cross-platform bash](../../features/bash/).

## Terminal emulator

BeagleTerm runs a server-side terminal emulator (vendored `XTerm.NET`) so reattaching paints the current screen instead of replaying raw bytes, alongside `xterm.js` in the window. Known gaps:

- **Inline images (Sixel and iTerm2):** `DCS q` and `OSC 1337;File=...;inline=1` are supported and survive reattach while wholly on screen. Images that have scrolled into scrollback, images placed under a different cell size, or images present before a column resize are not re-emitted on reattach. Payloads over 4 MiB display but are not retained; retention is capped at 64 images or 8 MiB (oldest dropped first).
- **Other DCS sequences:** `DECRQSS`, `XTGETTCAP`, and tmux passthrough are skipped with no reply.
- **OSC 52 clipboard:** Clipboard writes are discarded, and clipboard queries always reply empty (deliberate, to prevent remote programs from reading your clipboard).
- **OSC 133 shell integration:** Prompt start (`A`) and exit status (`D`) are recorded and survive resize reflow; `B` and `C` are ignored.
- **OSC 10/11/12 and OSC 4 colour queries:** Colour queries return fixed replies (white/black/white) when the program did not set a colour itself. `OSC 4` queries for unchanged palette entries receive no reply.
- **Kitty keyboard protocol:** Flags are tracked across reattach, but the frontend `xterm.js` renderer does not encode keys in the Kitty protocol, so programs still receive legacy key bytes.
- **OSC 99 notifications:** Multi-chunk `d=0` payloads are not joined, so a body chunk replaces the title.

## Distribution

- **No delta updates:** Each Windows update downloads a full package of about 190 MB.
- **No Authenticode signature yet:** Windows SmartScreen warns on first install. The update feed itself is signed with ECDSA P-256 / SHA-256, and every release publishes `SHA256SUMS`. See [Auto-update](../auto-update/) and [Troubleshooting](../../troubleshooting/).
- **No Apple Developer ID signature or notarization:** Browser-downloaded macOS preview archives are quarantined by Gatekeeper until cleared.
- **No self-update outside Windows:** Linux and macOS installs upgrade by replacing the unpacked directory. See [Install](../../install/).
- **Not on winget yet:** Winget manifests are produced only for stable releases.

## Last reviewed

Last reviewed on **2026-12-12** against [v1.2.0-beta.1](https://github.com/standardbeagle/beagle-term-releases/releases/tag/v1.2.0-beta.1). If you hit a limit that is missing or out of date, check [Install](../../install/) or save a [Problem report](../problem-report/).
