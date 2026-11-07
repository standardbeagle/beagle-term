# Telling BeagleTerm what your CLI is doing

A docked terminal is hidden, so its card in the dock rail is the only place you see it. The card
shows a state ring, a status line, an optional progress bar and the last few lines of the screen.
A program can drive all of that itself, and can ask for a notification.

Everything travels **in-band**: the program writes an escape sequence to its own terminal. The
session server already reads every byte, so this works locally, in WSL and over SSH with nothing
installed on the host.

## The sequences

| Write to the tty | Effect |
|---|---|
| `OSC 9 ; text` | Notification (iTerm2/ConEmu style; Claude Code and Codex already emit it) |
| `OSC 9 ; 4 ; st ; pct` | Progress bar. `st`: 0 clear, 1 normal, 2 error, 3 indeterminate, 4 paused. `pct` 0-100 |
| `OSC 777 ; notify ; title ; body` | Notification (urxvt/kitty style) |
| `OSC 99 ; i=ID:p=title\|body ; text` | Notification in the kitty protocol. `p` defaults to `title`; `e=1` means the text is base64. A title and a body arrive as two sequences. Other parts (icons, buttons, queries) are ignored |
| `OSC 7501 ; state=S:app=NAME` | Agent self-report (herdr). `S` is `blocked` (needs you), `working`, `idle` or `done`. An unknown state is ignored |
| `OSC 1337 ; BeagleState=<needs-input\|working\|idle>[;evidence]` | Explicit state. Wins over screen-reading until the user types or the program prints fresh output |
| `OSC 1337 ; BeagleStatus=<text>` | One-line status on the card. Empty clears it |

Wrap with `ESC ]` ... `BEL`:

```sh
printf '\033]1337;BeagleState=needs-input;Approve the deploy?\007' > /dev/tty
printf '\033]1337;BeagleStatus=Running tests (3/12)\007'          > /dev/tty
printf '\033]9;4;1;40\007'                                         > /dev/tty
printf '\033]777;notify;Build;Finished\007'                        > /dev/tty
```

Write to `/dev/tty`, not stdout: hooks usually have their stdout captured by the CLI.

Limits: title 80 characters, everything else 200, control characters stripped. A flood of
notifications keeps only the newest 8 and delivers them once.

## Ready-made hooks

`beaglectl hooks print <claude|codex|gemini>` prints the config for that CLI.

`beaglectl hooks install <claude|codex|gemini>` merges it into that CLI's settings file (`~/.claude/settings.json`, `~/.gemini/settings.json`, `~/.codex/config.toml`). It keeps your existing settings and hooks, skips an event that already reports to BeagleTerm, and saves the previous file as `<name>.beagle-bak-<time>` before writing. `--dry-run` shows the result without writing, and `--project` targets the current directory's `.claude/settings.json` or `.gemini/settings.json`. It refuses a settings file that is not plain JSON, and a Codex config that already sets `notify`, and tells you to merge by hand with `hooks print`.

| CLI | Mapping |
|---|---|
| Claude Code | `UserPromptSubmit` -> working, `Notification` -> needs-input (with Claude's message), `Stop` -> idle |
| Codex | `notify` program: turn complete -> idle + a notification |
| Gemini CLI | notification hook -> needs-input, after-agent hook -> idle (event names vary by release; check your version) |

On native Windows there is no `/dev/tty`; use `beaglectl activity report --state working|needs-input|idle
[--status text] [--progress N] [--notify body] [--notify-title title]` instead. It reads `BEAGLE_PROCESS_ID` from the
terminal's environment.

## Where it shows up

- Dock card: ring, status line, progress bar, preview.
- `needs-input` keeps its durable tab/OS attention. A notification is one-shot, and is not raised for a
  desktop you are looking at.
- The preview is fetched only while a card is on screen, so undocked terminals cost nothing.
