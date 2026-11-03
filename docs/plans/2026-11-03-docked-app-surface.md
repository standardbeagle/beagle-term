# Docked app surface — preview, status, notifications, AI-CLI hooks

Decided 2026-11-03. A docked PTY tile is hidden; today its card shows a ring and, for a recognised
agent waiting on a prompt, one line of evidence. This adds four things, all owned by the daemon so
they hold with the GUI closed and on remote hosts.

## What already exists (do not rebuild)

- `ActivityClassifier` + `ActivityPublisher`: screen-reading verdict (`needs-input|working|idle`) pushed as
  `process.activity` → `process:activity` → `processActivity` store → `DockCard` ring + `attentionStore`.
- `process.reportActivity` RPC + `BEAGLE_PROCESS_ID` env + `bterm activity report`: an explicit statement that wins
  over the classifier until the user types or the program prints fresh output.

Gap: reporting needs a client that can reach the daemon socket, i.e. `bterm` installed on the host the
CLI runs on. Over SSH/WSL that is not a given. And there is no way to say "notify", "status text" or "progress".

## Design

### 1. One in-band channel: OSC, parsed by the daemon

A program (or its hook) writes an escape sequence to its own terminal — `printf ... > /dev/tty` works on
every transport with nothing installed. The daemon's `PtyScreen` already sees every byte.

| Sequence | Meaning |
|---|---|
| `OSC 9 ; text ST` | notification (iTerm2/ConEmu; Claude Code, Codex emit it) — body = text |
| `OSC 9 ; 4 ; st ; pct ST` | progress (ConEmu/Windows Terminal): `st` 0 clear, 1 normal, 2 error, 3 indeterminate |
| `OSC 777 ; notify ; title ; body ST` | notification (urxvt/kitty) |
| `OSC 1337 ; BeagleState=<needs-input\|working\|idle>[;evidence] ST` | explicit state (same semantics as `process.reportActivity`) |
| `OSC 1337 ; BeagleStatus=<text> ST` | one-line status shown on the card (empty clears) |

Standard sequences first, so apps that already speak them work unmodified. Only `BeagleState` /
`BeagleStatus` are ours. Everything is bounded (title 80, body/evidence/status 200 chars), control
characters stripped, and signals are rate-limited per process (a flood coalesces; it never blocks the PTY
read loop — the screen's handler only enqueues).

`process.reportActivity` gains optional `status`, `progress`, `notify {title, body}` so the RPC and `bterm`
reach the same state as the OSC path. Both land in `ManagedProcess` (one owner).

### 2. Daemon → GUI

`process.activity` carries `status`, `progress`, `progressState` and `preview`. New one-shot
`process.notify {processId, title, body}` (never replayed: a notification is news once). The publisher is the
only sender; a first-time empty state still produces no traffic for a plain shell.

### 3. Mini terminal

`preview` = last 4 non-blank screen lines, 120 columns, plain text (`PtyScreen.TryTailText`, already used for
operation records). No xterm in the card. Sent only when it changed (output timestamp moved), at the
publisher's 1 s tick. `DockCard` shows it monospace under the name, with the status line and a progress bar.
Collapsed rail: unchanged (ring only).

### 4. GUI behaviour

- `process-activity` store keeps `status/progress/preview`. `process:notify` → `attentionStore.request(...,
  {durable:false})` on the owning desktop (tab flash + OS notification when not looking) — the same rules
  as every other attention source, so nothing flashes a tab the user is watching.
- `needs-input` keeps its durable behaviour; `notify` is one-shot.

### 5. Standard hooks for AI CLIs

`docs/guides/ai-cli-hooks.md` + `bterm hooks print <claude|codex|gemini>` print a ready config. Hooks emit OSC
to `/dev/tty` (no install needed) and `bterm activity report` is the alternative where bterm exists.

| CLI | Event → state |
|---|---|
| Claude Code (`settings.json` hooks) | `UserPromptSubmit`→working, `Notification`→needs-input (+message), `Stop`→idle |
| Codex (`notify` in config.toml) | agent-turn-complete → idle + notify |
| Gemini CLI | its notification/after-agent hooks → needs-input / idle |

Config is printed, never written: it lives in the user's own CLI settings.

## Non-goals

No live xterm preview in the card, no replay of notifications after a GUI reconnect, no auto-edit of CLI
config files.

## Acceptance

Unit: OSC parser (each sequence, malformed, oversize, flood), publisher (preview only on change, notify once),
`process.reportActivity` new fields. Vitest: store + DockCard. E2E: a docked `/x pwsh` prints an OSC line →
card shows status/preview; notify raises the tab. `tman gate`, `tman vitest`, `tman check`.
