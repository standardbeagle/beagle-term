---
title: Environment variables
description: Environment variables that BeagleTerm and beaglectl read.
---

| Variable | Used by | Effect |
| --- | --- | --- |
| `BEAGLE_UPDATE` | App | `off` disables update checks. |
| `BEAGLE_UPDATE_CHANNEL` | App | Update channel. `beta-win` selects pre-releases. |
| `BEAGLE_UPDATE_URL` | App | Overrides the update feed location. |
| `BEAGLETERM_INSTANCE` | App, daemon | Isolates database, sockets, and remote install directory per named instance. |
| `BEAGLE_CONTROL_SOCKET`, `BEAGLE_CONTROL_KEY` | `beaglectl` | Address and auth key of the app's control socket. The app exports them into terminals. |
| `BEAGLE_DAEMON_SOCKET`, `BEAGLE_DAEMON_KEY` | `beaglectl` | Address and key of the session server. |
| `BEAGLE_PROCESS_ID` | `beaglectl activity report` | Identifies the terminal reporting state. |
| `BEAGLE_HOST` | `beaglectl op` | Default `--host`, for example `wsl://Ubuntu`. |
| `BEAGLE_ACP_COMMAND` | App | Agent command for bare `/acp`. |
| `BEAGLE_PHOTINO_LOG_VERBOSITY` | App | `0`-`3`. Photino's own console logging, off (`0`) by default. It logs every message the window sends, on the UI thread, so set it only to debug Photino. |
| `BEAGLE_SCREEN_SCROLLBACK` | Daemon | Server-side scrollback lines. Default 500. |
| `BEAGLE_TRANSCRIPT_DIR` | Daemon | `off` or a directory for transcripts. |
| `BEAGLE_TRANSCRIPT_RETENTION_DAYS` | Daemon | Transcript retention. Default 7. |
| `BEAGLE_TRANSCRIPT_FILE_BYTES` | Daemon | Per-file cap. Default 8 MB. |
| `BEAGLE_SPARE_HOST` | Daemon | `off` disables the pre-built spare PowerShell host. |
| `BEAGLE_AUTO_REPLACE_SERVER` | Daemon connect | `1` auto-approves replacing an older remote server. For headless tests only; never set it for a real user. |
