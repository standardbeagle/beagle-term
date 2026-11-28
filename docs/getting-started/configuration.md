---
id: configuration
title: Configuration
sidebar_position: 2
---

# Configuration

BeagleTerm has no configuration file. Settings are changed in the Settings screen, which has three categories: General, Appearance and Shell. The values are stored in the local `sessions.db` database, so they are per instance (see `BEAGLETERM_INSTANCE`).

## Settings

| Setting | Stored key | Notes |
|---------|------------|-------|
| Colour scheme | `settings.appearance.mode` | `system` follows the operating system; a theme id pins it. |
| UI font family and size | `settings.font.uiFamily`, `settings.font.uiSize` | |
| Monospace font family | `settings.font.monoFamily` | |
| Terminal font size and line height | `settings.font.terminalSize`, `settings.font.terminalLineHeight` | |
| Input position | `settings.inputPosition` | Where the command input sits. |
| Default `.psbashrc` source | `settings.psbashrc.mode`, `settings.psbashrc.path` | `none`, `home` (the GUI host's own `~/.psbashrc`), or `path` (a file on the GUI host). Applied only to hosts that have no `~/.psbashrc` of their own. |
| Agent resume rules | `settings.resume.rules` | JSON array layered over the built-in rules. |
| Agent silence diagnostics | `settings.debug.diagnostics` | Shows "No output from the agent for N s". Off by default. |

Per-port forwarding choices (Forward, Always, Never) are stored in the same database. They are made from the Ports drawer, not from Settings.

## Environment variables

| Variable | Description |
|----------|-------------|
| `BEAGLETERM_INSTANCE` | Runs an isolated instance with its own database, sockets and remote install directory. |
| `BEAGLE_UPDATE`, `BEAGLE_UPDATE_CHANNEL`, `BEAGLE_UPDATE_URL` | Update behaviour; see [Auto-update](../auto-update.md). |
| `BEAGLE_CONTROL_SOCKET` | Path to the app-level control socket (read by `beaglectl`; exported by the app into local terminals). |
| `BEAGLE_CONTROL_KEY` | Authentication key for the control socket. |
| `BEAGLE_DAEMON_SOCKET` | Path to the session-server daemon socket (read by `beaglectl op`). |
| `BEAGLE_DAEMON_KEY` | Authentication key for the daemon, if it needs one. |
| `BEAGLE_SOCKET`, `BEAGLE_KEY`, `BEAGLE_SESSION` | Set in each local PTY: that session's terminal socket, its key and its session id. `BEAGLE_TERMINAL_SOCKET` and `BEAGLE_TERMINAL_AUTH` carry the same socket and key under the names the SDKs read. |
| `BEAGLE_ACP_COMMAND` | Agent command for a bare `/acp`. |
| `BEAGLE_SCREEN_SCROLLBACK` | Server-side scrollback lines kept for reattach. Default 500. |
| `BEAGLE_TRANSCRIPT_DIR`, `BEAGLE_TRANSCRIPT_FILE_BYTES` | Where transcripts go (or `off`), and the live-file size (default 8 MB) past which older lines move to an archive beside it. Transcripts are never deleted by age or size, only when you close or end what they record. |

The complete list is in the documentation site under Reference, Environment variables.
