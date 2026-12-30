# Telling BeagleTerm what your CLI is doing

A docked terminal is hidden, so its card in the dock rail is the only place you see it. The card
shows a state ring, a status line, an optional progress bar and the last few lines of the screen.
A program can drive all of that itself, and can ask for a notification.

Everything travels **in-band**: the program writes an escape sequence to its own terminal. The
session server already reads every byte, so this works locally, in WSL and over SSH with nothing
installed on the host.

## Recommended: the Program Status Protocol (OSC 7501)

To say what your program is doing, write
[OSC 7501](https://www.superlogical.com/rex/docs/build/program-status) reports. The same reports work
in Rex and any other terminal that implements the protocol, and terminals that don't ignore them.
Each report carries a state (`idle`, `working`, `done`, `blocked`, `error`, or `clear`). It can also
carry a `kind` (what a `blocked` program needs: `permission`, `question` or `auth`), a `progress`
percentage, a stable `app` name, and a base64 one-line `title` and `msg`. With an `id`, a report
becomes a separate task record, such as `build/test`.

```sh
bctl activity status working --app cargo --msg "Compiling 12 crates" --progress 40
bctl activity status blocked --kind permission --app terraform --msg "Apply 3 to add?"
bctl activity status blocked --kind question --msg "Which branch should I rebase onto?"
bctl activity status done  --app cargo --msg "Built in 41s"
bctl activity status error --app cargo --msg "2 errors in src/main.rs"

# Without bctl:
printf '\033]7501;state=working:app=cargo:progress=40:msg=%s\033\\' \
  "$(printf %s 'Compiling 12 crates' | base64 | tr -d '\n')" > /dev/tty
```

Here is how each state shows in BeagleTerm:

- `blocked` is needs-input. The kind is named, and it gets the same tab and OS attention as any
  needs-input.
- `working` is working, with the progress bar.
- `idle` is idle.
- `done` and `error` are idle, with the result as the status line. A `done` or `error` record with
  an `app` is also listed as a run on the Projects lens.
- Records with an id are task lines on the dock card.

`working`, `blocked` and `idle` go when the program exits or the shell shows its next prompt.
`done` and `error` stay. Each report replaces its record, so repeat `app` and `title` every time.
For the full rules, the record shape, the `process.programStatus` event and the precedence against
screen-reading, see [docs/features/program-status.md](../features/program-status.md).

## The sequences

| Write to the tty | Effect |
|---|---|
| `OSC 9 ; text` | Notification (iTerm2/ConEmu style; Claude Code and Codex already emit it) |
| `OSC 9 ; 4 ; st ; pct` | Progress bar. `st`: 0 clear, 1 normal, 2 error, 3 indeterminate, 4 paused. `pct` 0-100. An alias of an OSC 7501 root record (0 clears it, 1 and 4 are `working` at pct, 2 is `error`, 3 is `working` with no percentage) |
| `OSC 777 ; notify ; title ; body` | Notification (urxvt/kitty style) |
| `OSC 99 ; i=ID:p=title\|body ; text` | Notification in the kitty protocol. `p` defaults to `title`; `e=1` means the text is base64. A title and a body arrive as two sequences. Other parts (icons, buttons, queries) are ignored |
| `OSC 7501 ; pairs` | **Program Status Protocol, recommended** (see above). herdr's `state=blocked:app=claude` is a report in it. `OSC 7501 ; ?` is answered with the states and kinds supported |
| `OSC 1337 ; BeagleState=<needs-input\|working\|idle>[;evidence]` | Explicit state, as an alias of an OSC 7501 root record (`blocked`, `working` or `idle`, with msg = evidence). Wins over screen-reading until someone answers (Enter, a character, Esc or Ctrl-C; an arrow, Tab, Space or the mouse does not) or the program prints fresh output |
| `OSC 1337 ; BeagleStatus=<text>` | One-line status on the card: the root record's msg. Empty clears it |
| `OSC 7577 ; pid=P:time=T:argv=B64,B64…[:cwd=B64]:mac=HEX` | [Program resume](https://www.superlogical.com/rex/docs/build/program-resume): how to start this program again. `mac` is `sha256(<body before :mac=> + ":" + $OSC7577_TOKEN)` in lowercase hex; `…:clear=1:mac=…` withdraws it. See below |

Wrap with `ESC ]` ... `BEL`:

```sh
printf '\033]1337;BeagleState=needs-input;Approve the deploy?\007' > /dev/tty
printf '\033]1337;BeagleStatus=Running tests (3/12)\007'          > /dev/tty
printf '\033]9;4;1;40\007'                                         > /dev/tty
printf '\033]777;notify;Build;Finished\007'                        > /dev/tty
```

Write to `/dev/tty`, not stdout: hooks usually have their stdout captured by the CLI.

The aliases stop mapping onto the records once the program sends an OSC 7501 report, until the
next full reset (RIS). Otherwise a progress update would wipe the `kind` and `msg` of a real report.

Limits: title 80 characters, everything else 200, control characters stripped (OSC 7501 has its own
limits; see above). A flood of
notifications keeps only the newest 8 and delivers them once.

### Program resume (OSC 7577)

A terminal started by a session server on Linux (WSL, SSH hosts, a Linux desktop) has a fresh
random `OSC7577_TOKEN` in its environment. A program that reports with it tells BeagleTerm how
to bring it back after the session server restarts. This is revision 0.6 (2026-12-01); what 0.6 adds,
paths on Windows, does not apply, because no Windows host offers the token. The daemon judges each report:

- The MAC must match the token, checked in constant time. The report's `time` must be within 60s
  of the host clock.
- The whole sequence, opener and terminator included, must fit in 8192 bytes. It may be split
  across reads.
- `pid` must be a live process of the same user, descended from the terminal's first process.
- Fields are strict: no duplicates, canonical base64, absolute `cwd`, at most 64 arguments. A
  `need` that names an unknown key rejects the report.

A report that authenticates but is invalid removes that program's record. The record is also
dropped when the program sends `clear=1`, when it exits (after 2s), and when the terminal ends
or you close it. It survives the daemon restarting: it is kept in the daemon's transcript store
(`transcripts/resume/`) on the host that ran it.

After a restart, the lost terminal's marker offers **Resume** instead of **Restart**. Resume runs
that argv in that directory as a new terminal in the same place. A directory that no
longer exists refuses the start, and a start that failed is not tried again. Nothing is relaunched
automatically. Without a record, the marker offers Restart, which runs the recorded command line.
The token is a secret: it never appears in logs, events or RPC replies, and `bctl` never
prints it. A daemon that runs as root, or on a host where owners cannot be checked (macOS,
Windows), sets no token.

#### Reporting from a script: `bctl resume`

```sh
bctl resume set --cwd "$PWD" -- nvim -S "$HOME/.local/state/nvim/session.vim"
bctl resume clear
```

`set` writes the report to `/dev/tty` with the MAC computed from `$OSC7577_TOKEN`. Each word after
`--` is one argument, never shell text. The program must be a bare command name or an absolute
path: a relative path is refused, because it would mean something else wherever the resume runs.
`--cwd` must be absolute, and no environment variables are ever sent. The owner is the caller's
parent process (the shell or program that ran `bctl`); name another with `--pid N`. Outside
a terminal that offers resume (no token) both verbs do nothing and succeed, unless `--strict`.

#### Claude Code: the SessionStart hook

`bctl resume claude-hook` is a Claude Code `SessionStart` hook. It reads the hook's JSON on
stdin and reports `claude <the flags your claude had> --resume <session_id>`, in the session's
directory. The flags are your own: `--dangerously-skip-permissions` comes back only if the claude
you started had it, `--model` and `--add-dir` keep their values, and the options that pick a
conversation (`--continue`, `--resume`, `--session-id`, `--fork-session`) are replaced. Your
first prompt is not sent again. The record's owner is the claude process itself, found by walking
up from the hook through its shell, so the record clears when claude exits. A new session after
`/clear` reports again, so the record always names the conversation on screen. The hook never
writes to stdout (that becomes Claude's context) and always succeeds.

The beagleterm agent plugin installs it, and so does `bctl hooks install claude`.

#### Agent chats use the same records

A `/claude` chat's record is synthesised by the daemon from the CLI's init message:
`claude … --resume <id>` with the chat's own flags. ACP chats get a record of kind `acp` naming
the agent's conversation id (old kind `copilot` records, from the retired Copilot SDK chat, are
ignored). Restore and the Resume button read only
these records. A chat or terminal offers **Resume** when a record exists, and **Start over** when
none does.

A record is cleared when its program exits on its own, after a 2s grace. It is kept across app
and daemon restarts, and discarded when you close the chat or terminal or shut the desktop down. A
daemon running as root or elevated keeps no records unless `BEAGLE_RESUME_ALLOW_ELEVATED=1`.

## Ready-made hooks

`bctl hooks print <claude|codex|gemini>` prints the config for that CLI.

`bctl hooks install <claude|codex|gemini>` merges it into that CLI's settings file (`~/.claude/settings.json`, `~/.gemini/settings.json`, `~/.codex/config.toml`). It keeps your existing settings and hooks, skips an event that already reports to BeagleTerm, and saves the previous file as `<name>.beagle-bak-<time>` before writing. `--dry-run` shows the result without writing, and `--project` targets the current directory's `.claude/settings.json` or `.gemini/settings.json`. It refuses a settings file that is not plain JSON, and a Codex config that already sets `notify`, and tells you to merge by hand with `hooks print`.

| CLI | Mapping |
|---|---|
| Claude Code | `UserPromptSubmit` -> working, `Notification` -> needs-input (with Claude's message), `Stop` -> idle, `SessionStart` -> resume record (`bctl resume claude-hook`) |
| Codex | `notify` program: turn complete -> idle + a notification |
| Gemini CLI | notification hook -> needs-input, after-agent hook -> idle (event names vary by release; check your version) |

On native Windows there is no `/dev/tty`. For Claude Code, install the BeagleTerm agent plugin, whose hooks run `bctl activity hook <event>`.
Don't call `bctl activity report --state needs-input` from its hooks: that is an agent's own word that you must type at its prompt, and it
keeps a finished backlog item's terminal open until you have. For another program use `bctl activity report --state working|needs-input|idle
[--status text] [--progress N] [--notify body] [--notify-title title]` instead. It reads `BEAGLE_PROCESS_ID` from the
terminal's environment.

## Where it shows up

- Dock card: ring, status line, progress bar, preview.
- `needs-input` keeps its durable tab/OS attention. A notification is one-shot, and is not raised for a
  desktop you are looking at.
- The preview is fetched only while a card is on screen, so undocked terminals cost nothing.
