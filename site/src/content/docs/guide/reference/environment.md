---
title: Environment variables
description: Environment variables that BeagleTerm and bctl read.
---

| Variable | Used by | Effect |
| --- | --- | --- |
| `BEAGLE_UPDATE` | App | `off` disables update checks. |
| `BEAGLE_UPDATE_CHANNEL` | App | Update channel. `beta-win` selects pre-releases. |
| `BEAGLE_UPDATE_URL` | App | Overrides the update feed location. |
| `BEAGLETERM_INSTANCE` | App, daemon | Isolates database, sockets, and remote install directory per named instance. |
| `BEAGLE_CONTROL_SOCKET`, `BEAGLE_CONTROL_KEY` | `bctl` | Address and auth key of the app's control socket. The app exports them into terminals. |
| `BEAGLE_DAEMON_SOCKET`, `BEAGLE_DAEMON_KEY` | `bctl` | Address and key of the session server. |
| `BEAGLE_PROCESS_ID` | `bctl activity report` | Identifies the terminal reporting state. |
| `BEAGLE_LOCALE`, `BEAGLE_TIME_ZONE`, `BEAGLE_HOUR_CYCLE` | Your programs | How you read dates and times (`en-GB`, `Europe/Paris`, `h23` or `h12`), as it was when the terminal opened. A program that keeps running asks `bctl formats --json`. BeagleTerm does not change `TZ`, `LANG` or `LC_*`. |
| `BEAGLE_HOST` | `bctl`, `bctl mcp` | Default host for commands that accept `--host`, including `op`, `check`, `events`, `action`, `http`, `term`, `serve`, and `status list`, and for MCP tools that accept a host. Example: `wsl://Ubuntu`. |
| `BEAGLE_ACP_COMMAND` | App | Agent command for bare `/acp`. |
| `BEAGLE_PHOTINO_LOG_VERBOSITY` | App | `0`-`3`. Photino's own console logging, off (`0`) by default. It logs every message the window sends, on the UI thread, so set it only to debug Photino. |
| `BEAGLE_SCREEN_SCROLLBACK` | Daemon | Server-side scrollback lines. Default 500. |
| `BEAGLE_TRANSCRIPT_DIR` | Daemon | `off` or a directory for transcripts. |
| `BEAGLE_TRANSCRIPT_FILE_BYTES` | Daemon | Live transcript size past which older lines move to an archive file (nothing is deleted). Default 8 MB. |
| `BEAGLE_SPARE_HOST` | Daemon | `off` disables the pre-built spare PowerShell host. |
| `BEAGLE_AUTO_REPLACE_SERVER` | Daemon connect | With `1`, BeagleTerm installs its session server on an SSH host, or replaces an older version, without asking. For headless automated tests only. Never set it for a real user. |
