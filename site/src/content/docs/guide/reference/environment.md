---
title: Environment variables
description: Environment variables for BeagleTerm, its session server, its install scripts, and bctl, plus the values BeagleTerm exports into terminals.
---

You don't need any environment variables for day-to-day work in BeagleTerm. They're switches for turning off background checks, changing paths or timeouts, or steering the install scripts and `bctl` (BeagleTerm's command-line tool). Only the variables worth setting appear here; the rest are for BeagleTerm's own development and tests.

For each setting, the desktop app, the **session server**, `bctl`, or an install script reads it; the last table lists values for your own programs. The session server is the background process that owns your terminals and coding-agent chats on your computer or a remote host.

## Setting a variable

A variable only takes effect in the process that reads it. Changing one inside a BeagleTerm terminal affects commands run from that shell, such as `bctl` or an install script, not the already-running app or session server.

The session server keeps the environment it started with, and closing the window doesn't stop it. **Close all** (in the `≡` menu at the top left) asks first, ends what runs in local terminals, stops the local session server, and exits. In the current release, builds, tests, and dev servers start again from the beginning when BeagleTerm knows their starting folder, except commands that publish or push. Let scripts that shouldn't run twice finish first; in the next beta, commands you ran stay ended and offer **Run again**.

- **Windows:** Run `setx NAME value` in a terminal, such as `setx BEAGLE_UPDATE off`. Choose **Close all**, then start BeagleTerm again from a new shell or the Start menu.
- **Linux:** Choose **Close all**. Export the variable in a shell outside BeagleTerm, such as `export BEAGLE_UPDATE=off`, and start BeagleTerm in that same shell.

On a host reached by SSH or WSL, BeagleTerm starts the session server in a non-interactive shell, so an export in `~/.bashrc` may not reach it; no way to set variables there has been tested yet.

## Background calls to Claude

If the `claude` CLI is installed on a host, the session server runs two small background checks with it by default; without `claude`, neither runs. Both run with no tools on that host, using its `claude` login and some of its quota. The session server reads all four settings; see [Setting a variable](#setting-a-variable) to change them, and [Privacy](../../../privacy/) for everything else BeagleTerm sends.

| Variable | Effect |
| --- | --- |
| `BEAGLE_STATE_SUMMARIZER` | Set to `off` to stop terminal state summaries. Default: `on`. |
| `BEAGLE_STATE_SUMMARIZER_MODEL` | Model name for terminal state summaries. Default: Claude Haiku. |
| `BEAGLE_THREAD_JUDGE` | Set to `off` to stop the separate-work check in `/claude` on this host. Default: `on`. |
| `BEAGLE_THREAD_JUDGE_MODEL` | Model name for the separate-work check. Default: Claude Sonnet. |

**Terminal state summaries (`BEAGLE_STATE_SUMMARIZER`).** This runs only for a terminal running a coding-agent CLI, or a program BeagleTerm can't read, that hasn't reported its state for 10 minutes or ever. After the screen changes and stays still for 5 seconds, BeagleTerm sends up to the bottom 60 rows, capped at 6,000 characters, to Claude Haiku and shows a short title marked "inferred". Stored secrets and common key, token, or password shapes are removed first, though that can't promise to catch everything. It runs at most once per terminal every 2 minutes and 30 times an hour per host.

**Separate work in `/claude` (`BEAGLE_THREAD_JUDGE`).** When a message waits behind a running turn, BeagleTerm sends it to Claude Sonnet and asks whether to run it in its own thread (default **Ask me**). Each call sends the queued message (up to 8,000 characters), 200 characters of each of your last four messages, and the last 400 characters of Claude's latest reply. Stored secrets are removed first. You can also turn it off with **Separate work** in the chat's header, or for all other projects in **Settings > Shell > Separate work in /claude**. A separate typing hint (**Settings > Shell > Hint while you type in /claude**) is off by default.

## Session lifetime, restarts, and remote connections

| Variable | Read by | Effect |
| --- | --- | --- |
| `BEAGLE_LOCAL_IDLE_SHUTDOWN_SECONDS` | App | Seconds before an idle local session server exits. Default: unset (it stays running). |
| `BEAGLE_AUTO_RESTART` | Session server | Set to `off` so nothing reopens by itself after a session server stops. Default: `on`. |
| `BEAGLE_NO_RERUN` | Session server | Extra commands never started again after a stop, separated by `;` and matched as words, such as `make deploy;./publish.sh`. Default: unset. |
| `BEAGLE_AUTO_CONTINUE` | Session server | Set to `off` so BeagleTerm stops typing "continue" to an agent cut off by a restart (same as **Settings > Agent chats > Continue after an upgrade**). Default: `on`. |
| `BEAGLE_RESUME_ALLOW_ELEVATED` | Session server | Set to `1` so a root or elevated session server also records how to resume agents. Default: unset (no record is kept). |
| `BEAGLE_CRASH_RECOVERY` | Session server | Set to `off` so terminals that outlived a session server crash are ended at the next start instead of taken back. Default: `on`. |
| `BEAGLE_LIVE_UPGRADE` | App | Set to `off` to restart the session server instead of upgrading it live on redeploy. Default: `on`. The current release's Windows in-app updater doesn't use live upgrades. |
| `BEAGLE_CONNECT_TIMEOUT_SECONDS` | App | Seconds the app waits to connect to a remote host, from `0` to `600`. Defaults: `180` for WSL, `120` for SSH. |
| `BEAGLE_SSH_TCP_CONNECT_TIMEOUT_SECONDS` | App | Seconds the app waits for the TCP connection to an SSH host, at most `15`. Default: `5`. |
| `BEAGLE_AUTO_REPLACE_SERVER` | App (SSH connect) | Set to `1` or `true` to install or replace the session server on an SSH host without asking. Default: unset. For headless automated tests only. Never set it for a real user. |

When the session server stops for a planned restart or update, old processes end, resumable agent chats reopen (an agent that was working is told to continue), and plain shells reopen in the same folder. After a reboot, only resumable chats reopen with nothing sent, and crashed or non-resumable chats reopen read-only with **Resume** or **Start over**. All of this reopening happens only while `BEAGLE_AUTO_RESTART` isn't `off`; see [Persistence](../../features/persistence/).

## Updates and installation

Update checks read the release list and signed feed by themselves; the update package downloads only after you ask. Development builds never update. On Windows in the current release, a downloaded update installs at the next start even if you didn't click restart, stopping the local session server and ending local programs. In the next beta, it waits for your click and normally keeps the local session server running. See [Auto-update](../auto-update/) and [Install](../../install/).

| Variable | Read by | Effect |
| --- | --- | --- |
| `BEAGLE_UPDATE` | App | Set to `off` to stop automatic update checks. Default: `on`. |
| `BEAGLE_UPDATE_CHANNEL` | Windows app | Update channel for the Windows updater: `win` or `beta-win` (for pre-releases). Default: unset. |
| `BEAGLE_UPDATE_URL` | Windows app | Custom `https` update feed URL for the Windows updater; the feed is still signature-checked. Default: unset. |
| `BEAGLE_UPDATE_API_URL` | Linux app, macOS preview | Custom URL for the release list (replacing GitHub's API) checked for newer releases. It only reports a release and downloads nothing. Default: unset. |
| `BEAGLETERM_VERSION` | Install scripts | Release tag to install instead of the newest release, such as `v1.2.0-beta.3`. Default: unset. |
| `BEAGLETERM_NO_LAUNCH` | Install scripts | Set when running `install.ps1` or `install.sh` to skip starting BeagleTerm after install. Default: unset. |
| `BEAGLETERM_NO_PATH` | Install scripts | Set to skip changing `PATH`. Default: unset. |
| `BEAGLETERM_DRY_RUN` | Install scripts | Set to print install steps without changing anything. Default: unset. |
| `BEAGLETERM_BASE_URL` | Install scripts | Custom download base URL for `install.ps1` and `install.sh`. Default: unset. |
| `BEAGLETERM_API_URL` | Install scripts | Custom release API URL for `install.ps1` and `install.sh`. Default: unset. |

## Terminals, shells, and coding agents

| Variable | Read by | Effect |
| --- | --- | --- |
| `BEAGLE_ACP_COMMAND` | App, session server | Agent command started when you type `/acp` (Agent Client Protocol) without naming an agent. Default: unset. |
| `BEAGLE_CLAUDE_TUI` | Session server | Sets Claude Code's display to `fullscreen`, `classic`, or `off`, the same choice as **Settings > Shell**. Default: unset. |
| `BEAGLE_AGENT_PLUGIN` | Session server | Set to `off` so the session server gives no agent BeagleTerm's plugin or tools. Default: `on`. |
| `BEAGLE_FAKE_TMUX` | Session server | Set to `off` so BeagleTerm doesn't put its `tmux` compatibility shim in terminals. Default: `on`. |
| `BEAGLE_SPARE_HOST` | Session server | Set to `off` to stop keeping a pre-built spare PowerShell host waiting. Default: `on`. |
| `BEAGLE_PTY_HOST` | Session server | Set to `on` or `off` to choose whether terminals run in separate host processes. Default: all terminals on Windows; piped processes only on Linux. |
| `BEAGLE_PS_HOST` | Session server | Set to `on` to run PowerShell in separate host processes, or `off` to run it inside the session server. Default: `off`. |
| `BEAGLE_PS_HOST_MAX` | Session server | Maximum number of separate PowerShell host processes. Default: `32`. |
| `BEAGLE_PS_HOST_MEMORY_MB` | Session server | Memory cap in MiB for separate PowerShell host processes. Default: `2048`. |
| `BEAGLE_CONSOLE_PROMPT_TIMEOUT` | Session server | Seconds the session server waits when a console command asks for input at a prompt. Default: `600`. |
| `BEAGLE_MAILBOX_PING` | Session server | Set to `off` so BeagleTerm doesn't type a line into an idle agent's prompt to say it has a message (messages still wait in its mailbox). Default: `on`. |
| `BEAGLE_QUESTION_NUDGE` | `bctl` | Set to `off` so the bundled hook stops reminding an agent that ended its turn with a plain-text question to put it on a card. Default: `on`. |
| `BEAGLE_WORKTREE_ROOT` | `bctl` | Directory where `bctl` creates git worktrees for coding agents. Default: `<repo>-wt`. |
| `BEAGLE_TRANSCRIBE` | `bctl` | Command line that prints the transcript of spoken interview answers, with `{audio}` where the file goes, or `off` to turn it off. Default: a `whisper` program found on `PATH`. |
| `BEAGLE_TRANSCRIBE_TIMEOUT` | `bctl` | Timeout in seconds for transcribing a spoken answer, at most `1800`. Default: `300`. |
| `BEAGLE_WHISPER_MODEL`, `BEAGLE_WHISPER_LANGUAGE` | `bctl` | Path of the model file (for `whisper.cpp`) and language code passed to the transcription program. Default: unset. |

## Scrollback, transcripts, and buffers

The session server reads all of these. Variables ending in `_BYTES` take a plain number of bytes, such as `8388608` for 8 MiB.

| Variable | Effect |
| --- | --- |
| `BEAGLE_SCREEN_SCROLLBACK` | Server-side scrollback lines kept for repainting terminals on reattach. Default: `500`. |
| `BEAGLE_TRANSCRIPT_DIR` | Directory where transcripts are stored, or `off` to stop writing them. Default: `<data>/transcripts`. |
| `BEAGLE_TRANSCRIPT_FILE_BYTES` | Live transcript size past which older lines move to an archive file (nothing is deleted). Default: `8 MiB`. |
| `BEAGLE_CONSOLE_HISTORY_BYTES` | Maximum size kept for command-bar console history. Default: `8 MiB`. |
| `BEAGLE_CONSOLE_HISTORY_ROWS` | Maximum rows kept for command-bar console history. Default: `2000`. |
| `BEAGLE_AGENT_TRANSCRIPT_BYTES` | Maximum buffer size for a coding-agent chat transcript. Default: `4 MiB`. |
| `BEAGLE_TRANSCRIPT_QUEUE_BYTES` | Maximum buffer size for queued transcript output. Default: `32 MiB`. |
| `BEAGLE_DETACH_BUFFER_BYTES` | Maximum terminal output buffered while no window is attached. Default: `2 MiB`. |
| `BEAGLE_PROCESS_BUFFER_BYTES` | Maximum output buffered per running process. Default: `256 KiB`. |

## Session server limits and housekeeping

The session server reads these settings. In the next beta, you can also put them in `server.kdl` in BeagleTerm's data folder.

| Variable | Effect |
| --- | --- |
| `BEAGLE_MAX_CLIENTS` | Maximum number of clients allowed to connect to the session server at once. Default: `16`. |
| `BEAGLE_SHUTDOWN_GRACE_SECONDS` | Grace period in seconds during session server shutdown. Default: `30`. |
| `BEAGLE_DETACHED_SHELL_RETENTION_HOURS` | Hours an idle shell is kept after its window goes away. Default: unset (kept until you shut it down). |
| `BEAGLE_BACKLOG_SOURCE_POLL_SECONDS` | Seconds between polls of a backlog (beta) source, from `15` to `3600`. Default: `60`. |
| `BEAGLE_MIN_FREE_DISK_MB` | Minimum free disk space in MiB. Default: `256`; set to `0` to turn the check off. |
| `BEAGLE_DISK_LOW_PERCENT`, `BEAGLE_DISK_LOW_GB` | Free disk space thresholds, in percent and GB; space counts as low below either value. Defaults: `10` percent and `20` GB. |
| `BEAGLE_DISK_CRITICAL_PERCENT`, `BEAGLE_DISK_CRITICAL_GB` | Free disk space thresholds, in percent and GB; space counts as critical below either value. Defaults: `3` percent and `5` GB. |
| `BEAGLE_COMPRESS_OUTPUT` | Set to `on` or `off` to control output compression in the session server (in the next beta). Default: `on`. |
| `BEAGLE_PROMPT_CACHE_WARN_TOKENS` | Token threshold for prompt-cache warnings (in the next beta). Default: `100000`. |

## Instances, paths, logs, and phone web host

| Variable | Read by | Effect |
| --- | --- | --- |
| `BEAGLETERM_INSTANCE` | App, session server | Isolates the database, sockets, and remote install directory per named instance. Default: `default`. |
| `BEAGLE_PATHS_FILE` | App, session server, `bctl` | Path of `paths.conf`, a file that sets the folders below, one per line (`data = D:\BeagleTerm\data`). A variable wins over the file. Default: `~/.config/beagleterm/paths.conf`. |
| `BEAGLE_DATA_DIR` | App, session server, `bctl` | Data folder (holds `transcripts` by default). Default: `~/.config/beagleterm`. |
| `BEAGLE_STATE_DIR` | App, session server, `bctl` | State files folder. Default: `~/.local/state/beagle-term`. |
| `BEAGLE_RUNTIME_DIR` | App, session server, `bctl` | Sockets folder (keep the path short). Default: `$XDG_RUNTIME_DIR/beagle-term` or `<TEMP>/beagle-term-<user>`. |
| `BEAGLE_LOG_DIR` | App, session server, `bctl` | Diagnostic logs folder. Default: `%APPDATA%\BeagleTerm` on Windows, `~/.local/share/beagle-term` on Linux. |
| `BEAGLE_CRASH_DIR` | App, session server, `bctl` | Crash data folder. Default: `%LOCALAPPDATA%\beagle-term`. |
| `BEAGLE_HISTORY_FILE` | App, session server, `bctl` | PSReadLine command history file path. Default: platform location. |
| `BEAGLE_PLUGINS_DIR` | App, session server, `bctl` | Plugins folder. Default: `~/.beagleterm/plugins`. |
| `BEAGLE_SERVER_LOG` | Session server | Overrides the session server's own log. Default path: `~/.beagle-term/server.log`. |
| `BEAGLE_SERVER_LOG_DAYS` | Session server | Days to keep rotated session server logs, `1`-`365`. Default: `21`. |
| `BEAGLE_SERVER_LOG_FILES` | Session server | Session server log files kept, `2`-`100` (10 MiB each). Default: `10`. |
| `BEAGLE_DEBUG_LOG_DIR` | App | Folder for diagnostic `debug-*.log` files. Default: unset. |
| `BEAGLE_EVENT_LOG` | Session server | Set to `off` to stop writing the event log. Default: `on`. |
| `BEAGLE_EVENT_LOG_DAYS`, `BEAGLE_EVENT_LOG_BYTES` | Session server | Retention caps for the event log, in days and bytes. Defaults: `7` days and `64 MiB`. |
| `BEAGLE_PHOTINO_LOG_VERBOSITY` | App | `0`-`3`. Photino's own console logging for the desktop window, off (`0`) by default. It logs every message the window sends, on the UI thread, so set it only to debug Photino. |
| `BEAGLE_WEB` | Session server, `bctl` | Path of the phone web host program (`beagle-web`) for [Phone access](../../features/phone-access/). Default: unset. |
| `BEAGLE_WEB_PORT` | Session server, `bctl` | Port the phone web host listens on, bound to `127.0.0.1`. Default: `5290`. |
| `BEAGLE_TAILSCALE` | Session server, `bctl` | Path of the `tailscale` program for phone access. Default: unset. |

## bctl and values in terminals

| Variable | Read by | Effect |
| --- | --- | --- |
| `BEAGLE_HOST` | `bctl`, `bctl mcp` | Default host for commands that accept `--host`, including `op`, `check`, `events`, `action`, `http`, `term`, `serve`, and `status list`, and for MCP tools that accept a host. Example: `wsl://Ubuntu`. Default: unset. |
| `BEAGLE_CONTROL_SOCKET`, `BEAGLE_CONTROL_KEY` | `bctl` | Address and auth key of the window's control socket. Exported into local terminals automatically. |
| `BEAGLE_DAEMON_SOCKET`, `BEAGLE_DAEMON_KEY` | `bctl` | Address and auth key of the session server (the names keep the older word `DAEMON`). Default: unset. |
| `BEAGLE_PROCESS_ID` | `bctl activity report` | Identifies the terminal reporting state. |
| `BEAGLE_LOCALE`, `BEAGLE_TIME_ZONE`, `BEAGLE_HOUR_CYCLE` | Your programs | Your date and time preferences when the terminal opened, such as `en-GB`, `Europe/Paris`, `h23`, or `h12`. If a running program needs your current preferences, call `bctl formats --json`. BeagleTerm doesn't change `TZ`, `LANG`, or `LC_*`. |
