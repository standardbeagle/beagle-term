---
id: configuration
title: Configuration
sidebar_position: 2
---

# Configuration

Change settings in the Settings screen, which covers General, Appearance, Privacy, Secrets, Claude accounts, Remote access, Shell, Object styles, Add-ons and Commands & widgets (plus sections contributed by settings, such as Terminal). The values are stored in the local `sessions.db` database, so they are per instance (see `BEAGLETERM_INSTANCE`).

The one configuration file is `paths.conf`. It moves the folders BeagleTerm keeps its files in; see [File locations](#file-locations).

## Settings

| Setting | Stored key | Notes |
|---------|------------|-------|
| Colour scheme | `settings.appearance.mode` | `system` follows the operating system; a theme id pins it. |
| UI font family and size | `settings.font.uiFamily`, `settings.font.uiSize` | |
| Monospace font family | `settings.font.monoFamily` | |
| Terminal font size and line height | `settings.font.terminalSize`, `settings.font.terminalLineHeight` | |
| Input position | `settings.inputPosition` | Where the command input sits. |
| Tile titles | `settings.tileTitle.terminal`, `settings.tileTitle.shell` | Title templates for a terminal's header and a console pane's header. See [Tile titles](#tile-titles). |
| Default `.psbashrc` source | `settings.psbashrc.mode`, `settings.psbashrc.path` | `none`, `home` (the GUI host's own `~/.psbashrc`), or `path` (a file on the GUI host). Applied only to hosts that have no `~/.psbashrc` of their own. |
| Agent resume rules | `settings.resume.rules` | JSON array layered over the built-in rules. |
| Agent silence diagnostics | `settings.debug.diagnostics` | Shows "No output from the agent for N s". Off by default. |

### Tile titles

Settings › Appearance › Tile titles sets what each header row says, with a live preview. There are two headers, each with its own template:

| Header | Default | Renders as |
|--------|---------|------------|
| Terminal (an xterm block such as `claude` or `htop`, or a terminal tile) | `{project} {title} {agent} {branch} {host}` | **beagle-term** Fix the login flow Claude Code ⎇ fix/inbox-reconnect devbox |
| Console pane (the shell) | `{name} {host}` | **pwsh** devbox |

The console pane's default leaves out the directory and branch because its prompt line already shows them.

| Placeholder | Shows |
|-------------|-------|
| `{project}` | The project (repository). Outside a repository it shows the folder instead. |
| `{branch}` | The git branch, shortened in the middle when long. The full name is in the tooltip. |
| `{host}` | The machine. It is plain text on the desktop's own machine and a bordered chip on any other. |
| `{cwd}` | The directory, shortened (`~/work/…/src`). |
| `{dir}` | The last folder of the directory. |
| `{name}` | The terminal's name. |
| `{title}` | What the terminal is on: the title its agent gave itself, or the name you gave the terminal. Empty for a plain command. The full text is in the tooltip. |
| `{agent}` | The agent it runs, such as `Claude Code`. Empty for any other program. |
| `{process}` | The program it runs. |
| `{state}` | The state word (`needs you`, `failed · exit 1`), shown only when there is one. Without this placeholder the word follows the title. |

- **Main text.** The first placeholder that has something to show is the title's main text: strongest, and the last to be cut short. To make a different piece the main text, mark it with `*`, as in `{*branch}`.
- **Empty pieces.** A placeholder with nothing to show is left out, and so is the separator next to it, so `{project} · {branch} · {host}` with no branch shows `beagle-term · devbox`. Text before the first placeholder or after the last is shown whenever anything is.
- **Repeats and blanks.** A name-like piece (`{project}`, `{dir}`, `{name}`, `{title}`, `{agent}`, `{process}`) that repeats an earlier one is dropped, and so is `{agent}` after `{process}`. A title with nothing to show falls back to the name.
- **Typos.** An unknown placeholder such as `{porject}` is shown as typed, so the preview shows the typo.
- **Place card.** The directory piece opens it. If the title has no directory piece, the project or folder piece does.
- **Screen readers.** The header's accessible name reads the whole title, then the state, then the name and directory if the title left them out.

Per-port forwarding choices (Forward, Always, Never) are stored in the same database. They are made from the Ports drawer, not from Settings.

## Environment variables

| Variable | Description |
|----------|-------------|
| `BEAGLETERM_INSTANCE` | Runs an isolated instance with its own database, sockets and remote install directory. |
| `BEAGLE_UPDATE`, `BEAGLE_UPDATE_CHANNEL`, `BEAGLE_UPDATE_URL` | Update behaviour; see [Auto-update](../auto-update.md). |
| `BEAGLE_CONTROL_SOCKET` | Path to the app-level control socket (read by `bctl`). |
| `BEAGLE_CONTROL_KEY` | Authentication key for the control socket. |
| `BEAGLE_DAEMON_SOCKET` | Path to the session-server daemon socket (read by `bctl op`). |
| `BEAGLE_DAEMON_KEY` | Authentication key for the daemon, if it needs one. |
| `BEAGLE_ACP_COMMAND` | Agent command for a bare `/acp`. |
| `BEAGLE_SCREEN_SCROLLBACK` | Server-side scrollback lines kept for reattach. Default 500. Better set in `server.kdl`, see below. |
| `BEAGLE_PATHS_FILE` and the location variables | See [File locations](#file-locations). |
| `BEAGLE_TRANSCRIPT_DIR`, `BEAGLE_TRANSCRIPT_FILE_BYTES` | Where transcripts go (or `off`), and the live-file size (default 8 MB) past which older lines move to an archive beside it. Transcripts are never deleted by age or size, only when you close or end what they record. |

The complete list is in the documentation site under Reference, Environment variables.

## Session server settings

The session server on each host reads `server.kdl` and `backlog.kdl` in its data folder (`~/.config/beagleterm`). A change counts within a few seconds, without a restart, and ends nothing that runs:

```
// server.kdl
screen-scrollback "2000"
shutdown-grace-seconds "60"
```

If the file has a mistake, the values from before stay and the server's log says what is wrong. The file wins over the environment variables. All names are in [Settings that change while the server runs](../design/live-settings.md).

## File locations

Every folder BeagleTerm uses can be moved. This helps on machines where a default location doesn't work, for example:

- TEMP or the user profile is so deep that a local socket path doesn't fit. A socket path is limited to 100 bytes, and when it doesn't fit the app can't start.
- The profile is on a network share. The databases can be damaged there; on Windows BeagleTerm says so in a notice, with the folder to use instead.
- A disk is full.

To move a folder, either set an environment variable or add a line to `paths.conf`. A variable takes precedence over the file, and the file takes precedence over the default.

`paths.conf` is in `~/.config/beagleterm/` (on Windows, `%USERPROFILE%\.config\beagleterm\paths.conf`). To use a different file, set `BEAGLE_PATHS_FILE`.

```ini
# One "key = value" per line. Lines that start with # are comments.
runtime = C:\bt
data    = D:\BeagleTerm\data
logs    = ~/beagle-logs
```

| Key | Variable | What it holds | Default |
|-----|----------|---------------|---------|
| `runtime` | `BEAGLE_RUNTIME_DIR` | The session server's socket, pid and key files. Keep this path short. | `$XDG_RUNTIME_DIR/beagle-term`, else `<TEMP>/beagle-term-<user>` |
| `data` | `BEAGLE_DATA_DIR` | `sessions.db` and other per-instance data. On Windows also the copies of BeagleTerm that run in the background, which are otherwise in `%LOCALAPPDATA%\beagle-term\programs`. | `~/.config/beagleterm` |
| `state` | `BEAGLE_STATE_DIR` | `control.json`, the control socket's discovery file | `$XDG_STATE_HOME/beagle-term`, else `~/.local/state/beagle-term` (a named instance: `<root>/instances/<name>`) |
| `logs` | `BEAGLE_LOG_DIR` | The window's debug logs, and the session server's `server.log` | Windows: both in `%LOCALAPPDATA%\beagle-term\logs`. Elsewhere `~/.local/share/beagle-term`, and the server log in `~/.beagle-term/` |
| `crash` | `BEAGLE_CRASH_DIR` | Crash reports | `%LOCALAPPDATA%\beagle-term` |
| `transcripts` | `BEAGLE_TRANSCRIPT_DIR` | Session transcripts kept across restarts. Set to `off` to turn them off. | `<data>/transcripts` |
| `history` | `BEAGLE_HISTORY_FILE` | The command history file (a file, not a folder) | PSReadLine's own history file |
| `plugins` | `BEAGLE_PLUGINS_DIR` | Plugins, with `plugins.kdl` inside this folder | `~/.beagleterm/plugins` (with `plugins.kdl` next to it) |
| `screens` | `BEAGLE_SCREENS_DIR` | The encrypted last lines of each terminal ([below](#the-last-lines-of-each-terminal)), in a `screens` folder | `%LOCALAPPDATA%\beagle-term` |

The session server keeps at most 10 log files of 10 MB each (`BEAGLE_SERVER_LOG_FILES`, 2 to 100). It removes an older
file 21 days after its last line (`BEAGLE_SERVER_LOG_DAYS`, 1 to 365), and starts a new file every 6 days, so no line
stays longer than four weeks. A file from an older version that doesn't say when it began ends at the first check.

The window's debug logs (`debug-*.log`) go 21 days after their last line too. Of the newer ones it keeps the 10 newest,
and others for 7 days up to 64 MB. A window left open starts a new file every 6 days.

The program that keeps terminals running across updates writes `ptyhost/ptyhost.log` in the instance's `data` folder. The
session server's limits and settings apply to it too. It also holds what programs without a terminal, such as a `/claude`
chat, write as error text. That text can contain anything. At most 1,000 characters of a line and 256 KB per program and day
are kept.

All of them look for old files when they start and every 6 hours while they run. The logs of an instance you never start
again stay until you delete them.

Rules for values:

- A value must be an absolute path. `~` or `~/` at the start means your home folder.
- A value can be wrapped in double quotes.
- If a key appears more than once, the last line wins.
- An empty value (`data =`) goes back to the default.
- A line the app can't use is skipped rather than stopping the app. `--paths` lists the lines it skipped.

A [named instance](#environment-variables) gets its own folder inside each folder you configure: `<root>/instances/<name>` in general, and `<runtime>/<name>` for `runtime`, which is kept short because it holds sockets. Two exceptions predate this file. When `BEAGLE_TRANSCRIPT_DIR` or `BEAGLE_HISTORY_FILE` is set as an environment variable, it is used exactly as given, even for a named instance.

If a socket path doesn't fit, BeagleTerm tries these in order:

1. A shorter name for the socket.
2. For a named instance, a shorter instance folder.
3. A short folder, `bt-<8 hex digits>`, in the same parent folder.

If none of these fit, the app stops with a message that tells you to set `runtime`. A `runtime` you configured is used exactly as given: BeagleTerm doesn't fall back from it to another folder.

To see where everything is and which setting decided it, run `BeagleTerm.SessionServer --paths` (in the install folder) or `bctl paths`.

**WSL and SSH hosts.** The session server on a host reads that host's own `~/.config/beagleterm/paths.conf` and environment. The connection scripts read the `runtime` key from that same file, so they find the server's socket. The install folder on the host (`~/.beagle-term`) can't be moved. On a host, `logs` moves `server.log`, but the app's diagnostics still look for it in the install folder.

### The last lines of each terminal

On Windows and Linux, BeagleTerm saves the last 500 lines of each terminal about once a minute, and once more when an update
or a stop ends the terminal. It shows them above the shell it opens again, in the same folder. Under them it names the last
command, if it can tell which one that was. It never runs that command.

- **On Windows** the lines are encrypted with a key that Windows protects for your user account. They also survive a restart of
  the computer.
- **On Linux** the key is only in memory, in `$XDG_RUNTIME_DIR/beagle-term-keys`. The lines survive an update of BeagleTerm, but
  can't be read after the computer restarts or your last session there ends. One exception: Linux can move memory to its swap
  space, so use encrypted swap if that matters to you. Where that folder isn't in memory, nothing is saved.
- **WSL and SSH hosts** save their own terminals' lines on the host, by the rule for Linux. The switch below covers them too:
  BeagleTerm tells each connected host what you chose, and one that isn't connected at its next connection. Settings names a
  host that hasn't confirmed it yet. A host that was never told saves, as the default is.
- **On macOS** nothing is saved. The switch in Settings is for the hosts you connect to.

Some lines are never saved: one that holds a password or a key BeagleTerm can recognize, and what you cleared from the screen.
After you clear a terminal, its saved copy follows within about a minute.

What to know about these files:

- To turn it off, go to **Settings > Privacy > Save the last lines of each terminal**. That deletes everything saved.
- The lines of one terminal are deleted when you close it. After you type `exit` they can stay for a few minutes: at first,
  a terminal that ends by itself looks the same as one that ends because the computer is going down.
- Before you go back to a BeagleTerm version without this feature, turn it off. That version neither deletes these lines nor
  knows the setting.
- An administrator can turn it off for everyone: a DWORD value `SaveTerminalScreens` = `0` in
  `Software\Policies\BeagleTerm`, under `HKEY_LOCAL_MACHINE` or `HKEY_CURRENT_USER`. It always wins, and what was saved is
  deleted. No value turns saving on. If the value can't be read, nothing is saved. Connected hosts are told to turn it off
  too, within about a minute, and stay off after the value is removed, until you set the switch again.
- If you use the same host from two computers, the host keeps the newest choice.
- Uninstalling BeagleTerm keeps these files, still encrypted. To remove them, delete `%LOCALAPPDATA%\beagle-term\screens`
  (for a named instance, `%LOCALAPPDATA%\beagle-term\instances\<name>\screens`). If you moved the `data` folder, the
  folder's name starts with `screens-`.

Temporary scratch files still go to TEMP. Only socket paths are length-limited, so they are the only thing that falls back.


## PowerShell and your organization's script policy

On Windows, PowerShell sessions follow the computer's script policy (AppLocker or App Control), as `pwsh` does. Under such a
policy a session runs in PowerShell's Constrained Language Mode and says so with its first command:

- Programs and ordinary PowerShell commands work.
- .NET calls and `Add-Type` are refused by PowerShell.
- BeagleTerm's bash commands and its own PowerShell functions are off, because they need PowerShell's full language. The
  switch beside the input changes it from bash to PS.
- If Windows doesn't say which policy applies, the session is limited too, and the message names the reason.

PowerShell reads the policy once per process. After you change it, restart BeagleTerm and its session server so that
sessions follow the new one.
