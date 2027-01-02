# Settings of the session server that change while it runs

A changed setting never needs a restart, an idle moment or a paused queue. What runs ends with the values it began with; what starts
afterwards has the new ones.

## The rule

- A setting the user may change lives in a file in the server's data folder (`~/.config/beagleterm`), one line each: `max-running "3"`.
  Values are in quotes. Names the server doesn't know are left alone; a newer build may know them.
- The file comes first, then the environment variable, then the default.
- The server looks at the file every 2 seconds. A text counts once two looks found the same, so one half written does not.
- A file counts as a whole. With one mistake in it nothing of it counts, the values from before stay, and the log says which line is wrong.
  `bctl backlog list` and the Projects view say it for `backlog.kdl`.
- `SettingsFile<T>` (`Settings/SettingsFile.cs`) is the one way to do this. Code asks for the value when it needs it and keeps none; what
  has to act on a change listens to `Changed`.
- What the product writes itself (`bctl backlog limit 3`) goes into the same file, with everything else in it kept. A file with a mistake
  is not written over.

## The settings

`backlog.kdl`:

| Name | Variable | Default | A change |
|---|---|---|---|
| `plans` | `BEAGLE_BACKLOG_PLANS` | `off` | On: what waits in line needs a plan first. Off: it is in line again, except what is held back. |
| `max-running` | `BEAGLE_BACKLOG_MAX_RUNNING` | none: the machine's room and the AI accounts decide | Fewer ends no agent; none starts until there is room. |
| `free-waits` | none | `at-once` | `when-quiet`: an agent that only waits keeps its slot until all behind it was quiet for a minute (backlog DESIGN.md §5.2). Counts from the next look. |
| `cpu-stop-at` | `BEAGLE_BACKLOG_CPU_STOP_AT` (only `off`) | 40 | The CPU pressure in per cent at which nothing starts by itself any more (backlog DESIGN.md §4.1); `off`: the processor holds nothing back. From the next look. |
| `cpu-go-on-under` | none | 25 | Starts go on under it. From the next look. |

`server.kdl`:

| Name | Variable | Default | A change |
|---|---|---|---|
| `max-clients` | `BEAGLE_MAX_CLIENTS` | 32 | Those connected stay. |
| `screen-scrollback` | `BEAGLE_SCREEN_SCROLLBACK` | 500 | For terminals started, or taken over by an update, afterwards. |
| `shutdown-grace-seconds` | `BEAGLE_SHUTDOWN_GRACE_SECONDS` | 30 | For the next stop. |
| `detached-shell-retention-hours` | `BEAGLE_DETACHED_SHELL_RETENTION_HOURS` | `off` | From the next sweep, also for shells detached already. |
| `backlog-source-poll-seconds` | `BEAGLE_BACKLOG_SOURCE_POLL_SECONDS` | 60 | The next pull is that long from the change. |
| `fleet-gate` | `BEAGLE_FLEET_GATE` | `on` | For the next agent that starts. |
| `fleet-wrap` | `BEAGLE_FLEET_WRAP` | `on` | For the next command. |
| `fleet-overuse` | `BEAGLE_FLEET_OVERUSE` | `on` | Off: no new incident; one that was begun goes on to its end, and a raised booking is taken back. |
| `min-free-disk-mb` | `BEAGLE_MIN_FREE_DISK_MB` | 256 | From the next look at the disk (at most 30 seconds). |
| `prompt-cache-warn-tokens` | `BEAGLE_PROMPT_CACHE_WARN_TOKENS` | 100000 | At the next look at the agents (5 seconds). Also in Settings > General. |
| `compress-output` | `BEAGLE_COMPRESS_OUTPUT` | `on` | From the next output. Off: every window gets plain output, also one that asks for compressed. |
| `host-psi-busy` | `BEAGLE_HOST_PSI_BUSY` | 40 | From the next reading, as the four below. |
| `disk-low-percent`, `disk-low-gb` | `BEAGLE_DISK_LOW_PERCENT`, `_LOW_GB` | 10, 20 | |
| `disk-critical-percent`, `disk-critical-gb` | `BEAGLE_DISK_CRITICAL_PERCENT`, `_CRITICAL_GB` | 3, 5 | |

`containers.kdl` (which containers may be stopped, [container-idle-stop](../features/container-idle-stop.md)): `project`, `container`, `keep`, `one-off`,
`owner-label` and `idle-minutes`, all from the next pass. It differs from the others in two ways: a name can be there several times, and one it
does not know is a mistake, since it may be a misspelt `keep`. The mode and the limit are beside it in `container-stop.json`, changed in the
Fleet panel or with `bctl containers setting`; `BEAGLE_CONTAINER_STOP` fixes the mode.

`cleanup.kdl` (what the disk clean-up goes through, and after how long, [disk-cleanup](../features/disk-cleanup.md)) is read the same way: a name can be
there several times, and one it does not know is a mistake. The mode and the limit are beside it in `disk-cleanup.json`, changed in the Fleet panel
or with `bctl cleanup setting`; `BEAGLE_DISK_CLEANUP` fixes the mode.

What goes once its work is merged ([merged-cleanup](../features/merged-cleanup.md)) has no file to write: its mode, its limit and the names of files that keep a folder are
in `merged-cleanup.json`, changed in the Fleet panel or with `bctl branches setting`; `BEAGLE_MERGED_CLEANUP` fixes the mode.

`command-policy.kdl` (which of Claude's Bash commands run without asking, [command-approval](../features/command-approval.md)): `approve "on"`, and a
`block` for each of the user's own entries, there as often as needed. Both count from the next command. A name it does not know is a mistake, since
it may be a misspelt `block`. Settings > General writes it, `bctl` does not: an agent must not widen what it may do.

`proof.kdl` (what finished work has to show, [proof](../features/proof.md)): a wish for each kind, `project` and `private` as often as needed, the limits, the
rule for old videos, and the models that write and review texts. It counts for the agents that start after the change, and the limits from the next file.

## What stays a variable, read once

| Variables | Why |
|---|---|
| Locations and names: `BEAGLETERM_INSTANCE`, `BEAGLE_DATA_DIR`, `BEAGLE_TRANSCRIPT_DIR`, `BEAGLE_SERVER_LOG`, `BEAGLE_HUB_GUARD_DIR`, `paths.conf` | The server's identity, or where its open files are. Another place is another server's, or a move of data. |
| `BEAGLE_PTY_HOST`, `BEAGLE_PTY_HOST_PIPE`, `BEAGLE_CRASH_RECOVERY`, `BEAGLE_PS_HOST*`, `BEAGLE_SPARE_HOST*`, `BEAGLE_JOB_CONTROL`, `BEAGLE_STOP_BOUND_MS` | Which program holds a terminal or PowerShell session. For fault finding; a live upgrade takes them up. |
| `BEAGLE_FLEET`, `BEAGLE_FLEET_SSH`, `BEAGLE_TMAN` and the fleet inventory's hub | Whether this server is the one that gathers the fleet. Changing that in place means handing over leases: a task of its own. |
| Buffers and stores: `BEAGLE_*_BUFFER_BYTES`, `BEAGLE_CONSOLE_HISTORY_*`, `BEAGLE_TRANSCRIPT_*_BYTES`, `BEAGLE_EVENT_LOG*` | Safety bounds nobody has had to change. The file can take one the day somebody does. |
| Switches to turn a part off: `BEAGLE_AUTO_CONTINUE`, `BEAGLE_AUTO_RESTART`, `BEAGLE_MAILBOX_PING`, `BEAGLE_STATE_SUMMARIZER*`, `BEAGLE_THREAD_JUDGE*`, `BEAGLE_LEFTOVERS`, `BEAGLE_CONTAINER_STOP`, `BEAGLE_DISK_CLEANUP`, `BEAGLE_MERGED_CLEANUP`, `BEAGLE_MEMORY_TRIM`, the sweepers | As above. |
| `BEAGLE_E2E_*`, `BEAGLE_HANDOVER_FAIL_AT`, `BEAGLE_XRAY`, `BEAGLE_XTERM_TRACE` | Tests and fault finding. |
| `BEAGLE_PROCESS_*`, `BEAGLE_ACTION_*`, `BEAGLE_BACKUP_*`, `BEAGLE_CHECK_*` and the like | Not settings: what the server tells the programs it starts. |
