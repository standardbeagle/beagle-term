# Program status (OSC 7501)

A program tells the terminal what it is doing — idle, working, waiting on the user, finished,
failed — by writing one escape sequence to its own tty. BeagleTerm implements the
[Program Status Protocol](https://www.superlogical.com/rex/docs/build/program-status), revision 0.4
(the current one on 2026-12-26), as the recommended way for a program, script or agent to drive its terminal's state, dock card and
Projects lines. Rex and other terminals implement the same protocol, so a program written for one
works in the others unmodified.

```
OSC 7501 ; state=blocked:kind=permission:app=terraform:msg=QXBwbHkgMyB0byBhZGQ/ ST
```

`bctl activity status` writes it for scripts:

```sh
bctl activity status working --app cargo --msg "Compiling 12 crates" --progress 40
bctl activity status blocked --kind question --msg "Which branch should I rebase onto?"
bctl activity status done --app cargo --msg "Built in 41s"
```

## Where it is implemented

The session server owns it. The rule is that the core decides and the window and CLI only pass
facts along:

| Piece | Where |
|---|---|
| Parser (grammar, keys, limits, discard rules) | `ProgramStatusProtocol` in `src/BeagleTerm.SessionServer/ProgramStatus.cs` |
| Record set (one per id, replace, clear, LRU, lifecycle) | `ProgramStatusSet`, held per terminal by `ManagedProcess` |
| Mapping to the activity vocabulary and its precedence | `ProgramStatusActivity` |
| Feature-detection reply | `ManagedProcess.ReplyToStatusQuery` |
| Push, list and event | `ActivityPublisher` (`process.activity`, `process.programStatus`), `ProcessRpcHandler` (`process.listActivity`) |
| Dock card, task lines | `DockCard.svelte`, `lib/terminal/program-status.ts` |
| Projects info lines | `lib/utils/program-status-run-lines.ts` (a run-line source) |
| Script helper | `bctl activity status` (`tools/bctl/program_status.go`) |

The daemon parses the sequence from the same byte stream that feeds its screen, so the records
are in the session server. They survive a GUI reload, a reattach and a second window, and every
window reads the same records.

## Conformance

All of revision 0.4 is implemented. `ProgramStatusTests` pins each rule.

- **Syntax.** `key=value` pairs are separated by `:`. Whitespace around keys and values is removed.
  A malformed pair (no `=`, an empty key, a key outside `[a-z]`, a byte outside the value set) is
  skipped. Unknown keys are ignored. A repeated key takes its last value.
- **Discard.** These discard the whole report, and none of it is applied:
  - a sequence over 4096 bytes;
  - a key over 16 bytes;
  - `app` over 32 bytes;
  - `title` over 256 bytes encoded or 192 decoded;
  - `msg` over 2732 bytes encoded or 2048 decoded (the encoded size is checked before decoding);
  - base64 that does not decode, including invalid UTF-8;
  - any control character (C0, DEL, C1) in the decoded text.

  Every pair is checked before any record is touched. An over-limit value discards the report even
  when a later repeat of the key would be fine.
- **`state`** is required. An unknown value means the report is ignored, so a state added in a later
  revision never turns into `idle` here.
- **`id`** is segments of `[A-Za-z0-9_.+-]{1,32}` joined by `/`, at most 8 deep and 128 bytes. A
  report with an invalid id is ignored. This includes an id with a byte outside the value set,
  which never falls back to the root record. No id addresses the root record.
- **`kind`** applies only with `blocked`. **`progress`** is an integer 0-100 and applies only with
  `working` or `blocked`; when it is absent, progress is indeterminate. **`app`** outside its
  character set is treated as absent. Any other value of these keys is treated as absent.
- **Records.** There is one record per id. Each report replaces its record completely. Child
  records coexist with the root record. A record without `app` takes it from its nearest ancestor
  that has one. `clear` removes the record and every record beneath it; with no id it removes
  every record.
- **Cap.** A terminal holds at most 256 records, the spec's suggested cap (the spec requires at
  least 64). A new record past the cap evicts the record that was updated least recently.
- **Lifetime.** On the attached process's exit, and on a new shell prompt (`OSC 133;A`), these
  records go:
  - `working` and `blocked` (MUST);
  - `idle` (the spec's MAY — the program is gone, or the prompt is now the thing at rest).

  `done` and `error` survive both. The exit drop runs after the read loop has drained, so a report
  written just before exiting is applied first. RIS removes every record. DECSTR and the
  alternate-screen switches (`?1049`, `?47`) do not: the emulator raises `Terminal.FullReset` for
  RIS only.
- **Stale-state guards (beyond the spec).** A service's terminal has one more rule: only its own reports count, and its screen is never
  read for a state ([services](services.md)). A record must not outlive the work it describes, and
  programs do not always say when work ends. Claude Code opens a child record per background shell
  and subagent and never closes one; such records held a terminal at "working" for days. The daemon
  therefore also drops records in these cases:
  - **The agent under a shell quits.** `working`, `blocked` and `idle` go, as on the terminal's own
    exit. A shell without shell integration has no prompt mark to drop them.
  - **An agent's task ends.** The Stop / SubagentStop hook relays Claude Code's `background_tasks`
    with their ids. A `working` or `blocked` child record of the agent's own app (`claude-code`) goes
    when its task is reported ended. A `working` one also goes when the report no longer lists it, if
    every running task has an id and the report shares the records' ids (nothing runs, or a running
    task's id is a record's id). A script's records, with an `app` of their own, are never touched
    (`ProgramStatusSet.CloseEndedTasks`).
  - **Age.** A `working` record nobody renewed for 12 hours expires, unless the agent's last hook
    report lists its id as running (`ProgramStatusSet.ExpireStaleWorking`). A program whose work runs
    longer reports again. `blocked` never expires: a question the user has not answered keeps asking.
- **Query.** `OSC 7501 ; ? ST` is answered on the terminal's input with
  `OSC 7501 ; ? : states=idle,working,done,blocked,error : kinds=permission,question,auth ST`. The
  reply is written off the read loop, under the input write lock (so it never lands inside a
  user's keystrokes), with at most 4 in flight. It contains nothing from any report. Nothing else
  is ever written back, and there is no way to read records through the terminal.
- **Security.**
  - All text is untrusted. It is decoded, refused if it contains control characters, and has
    text-direction overrides, embeddings, isolates and other invisible formatting removed (ZWJ and
    ZWNJ stay). Line and paragraph separators become spaces.
  - Text is rendered as text, never markup. The page sanitizes it again.
  - Everything shown names the terminal it came from: its dock card, or "· in <terminal>" on a
    Projects line.
  - Outward effects are rate-limited. Records are pushed and evented on the activity tick, so a
    program that changes state faster than the tick is seen at the tick's rate. Attention and OS
    notifications follow the activity state, which keeps its existing escalation rules.

## The record (public shape)

`process.activity`, `process.listActivity` and the `process.programStatus` event carry records in
one shape. The posts system's "Program Question" fallback, plugins and scripts should read this
shape and never re-parse the escape sequence:

```json
{
  "id": "eu-west",            // null for the root record
  "state": "blocked",         // idle | working | done | blocked | error
  "kind": "question",         // permission | question | auth, with blocked only
  "progress": null,           // 0-100 with working/blocked; null = indeterminate
  "app": "deploy",            // the record's own app, else inherited from the nearest ancestor
  "title": "EU West",         // decoded, control-free, disarmed; untrusted text
  "msg": "Which region?",     // ditto
  "at": 1764400000150,        // epoch ms of the report (daemon clock)
  "source": "osc7501"         // or the alias that made it: beagle-state | beagle-status | osc9-4 | notification | bell
}
```

In `process.activity` / `process.listActivity`, `programStatus` is an array of these, with the root
record first and then the others by id. It is absent when there are none.

### The `process.programStatus` event

The event is emitted from the activity tick for each record that is new or changed since the last
tick. A record that is gone gets an event with `state: "clear"` and its `id`. Each terminal emits at
most 16 such events per tick. The subject is the terminal, so `--select process:<id>` scopes it.
Text is bounded to the protocol's own limits. This event is the extension point for anything that
reacts to a program's own word.

For example, a `blocked` record with `kind: "question"` and a `msg` is the zero-effort fallback of
the Program Question Protocol (`docs/protocols/program-question.md`). The posts system consumes it
from this event: in the daemon with `EventBus.Watch` on `ActivityPublisher.ProgramStatusEventType`,
or out of process with:

```sh
bctl events watch --type process.programStatus --json
```

Such a record is report-only, and so is any post made from it. OSC 7501 carries no answer channel:
an answer would have to be typed into the program's input, and nothing here ever writes a record's
content back to the terminal. So a post made from it shows the `msg` with "waiting for your answer
in the terminal" and a Show terminal action, and it has **no reply box**. When the same terminal
has an open Program Question round, the OSC 7501 record describes that round and is folded into
it, not posted a second time. The record leaves the post when its `clear` event arrives, or when
the record is replaced by any other state (for example `working` once the program has its answer),
or when the next prompt drops it (each of these is a `process.programStatus` event), or when the
terminal exits (`process.exited`). This change only publishes the record and does not create the post; the posts side belongs
to the Program Question work.

## Activity mapping and precedence

When a record goes, and when the agent's turn reads as `background`, is in [program-status](../states/program-status.md),
generated from the model that tests it. [activity-quiet](../states/activity-quiet.md) and
[activity-hook-order](../states/activity-hook-order.md) are the same for silence and for hooks that arrive out of order.

Records map onto the one activity vocabulary (AGENTS.md, "Activity state is one vocabulary"):

| Record | Activity | Evidence (what the card and inbox say) |
|---|---|---|
| `blocked` (root or any child) | `needs-input`: raises attention like any needs-input | the question itself where the msg is one (`Apply 3 to add?`) or names the act asked for (`trust this folder` → `Trust this folder?`); else `Permission: …` / `Question: …` / `Sign-in: …` and the msg; without a msg `<app> needs your permission` etc. |
| `working` (root, else a child) | `working` | msg, else title, else app |
| `idle` | `idle` | msg |
| `done` / `error` | `idle`, with the result | msg; `Failed: …` for an error |

One function writes the precedence: `ProgramStatusActivity` (called from
`ManagedProcess.CurrentActivity`). The sources are checked in this order:

1. A question the daemon itself holds open on the terminal (a surface `ask`). This is `needs-input`.
2. The program's own word. The newest of its program-status records and an RPC report
   (`process.reportActivity`, `bctl activity report`) wins. `blocked` and `working` records
   hold until they are replaced, cleared or dropped by the lifecycle, even while the program prints.
   `idle`, `done` and `error` decide only while fresh, meaning there has been no output more than 1s
   after them. A `done` record survives the next prompt by design, and it must not call the next
   command idle.
3. The notification or bell of an agent CLI that has not reported its state: `needs-input`
   ([below](#notifications-and-the-bell-of-an-agent-that-does-not-report)).
4. The screen classifier (`ActivityClassifier`).

Among the records, any `blocked` outranks any `working`, and `working` outranks a fresh result. A
worker waiting on the user is the user's turn, even while the root record says `working`.

One exception keeps "busy" apart from "working in the background". When the agent's Stop hook has
ended its turn and reported background work still running, a `working` from its records is that
background work, not a new turn: Claude Code keeps its records at `working` while a subagent runs.
It reads as the turn at rest, and the background hold makes it `working` with `phase: background`
("waiting on 1 subagent"). A new turn reports itself (UserPromptSubmit, PreToolUse) and ends this.
A `blocked` record still outranks it.

## Aliases

The older sequences keep working. They produce records in the same set with the same shape and
precedence, so a window, the inbox and an event consumer see one model:

| Sequence | Record |
|---|---|
| `OSC 9;4;st;pct` | Root record. 0 clears it, 1 is `working` at pct, 2 is `error`, 3 is `working` indeterminate, 4 (paused) is `working` at pct. |
| `OSC 1337;BeagleState=needs-input\|working\|idle[;evidence]` | Root record: `blocked`, `working` or `idle`, with msg = evidence. It keeps that sequence's own contract: it goes when someone presses a key that can answer it (Enter, a character, Esc, Ctrl-C; not an arrow, Tab, Space or the mouse) or the program prints more than 1s after it. What it prints within 1s of an arrow is the choice being redrawn, and leaves it. |
| `OSC 1337;BeagleStatus=text` | The root record's `msg`. With no root record it creates an `idle` one. Empty clears the msg. |

An alias updates only the fields it carries and keeps the root record's others. For example,
`9;4` after `BeagleStatus` keeps the status line. The aliases never touch child records.

The spec says that a mapped OSC 9;4 would wipe the `kind` and `msg` of a real report, so a terminal
should stop mapping it once an OSC 7501 report arrives. BeagleTerm applies that rule to all three
aliases: after the first OSC 7501 report they stop mapping until the next RIS. The status line
(`status`, `progress`, `progressState`) that older windows read is still updated from them.

### Notifications and the bell of an agent that does not report

An agent CLI that never reports its state may still send a desktop notification (`OSC 9;text`, `OSC 777;notify;…`,
`OSC 99`) or ring the bell. It wants the user, so this is a `blocked` record with id `notification`, no kind, and the
notification's words. It is never `done`, whatever the words say: they are the agent's own, in any language, and a finished
turn is the user's move as well.

- **Only until the agent speaks for itself.** Its first own report (OSC 7501, a hook, `process.reportActivity`) removes the
  record, and from then on its notifications and bell make none, until another run of an agent starts in the terminal.
  A report with another program's `app` is not the agent's.
- **It ends like `BeagleState`**: a key that can answer it, or output more than 1s after it. A live upgrade keeps it.
- **A bell within 1s of a key** makes none: it says that the key does nothing there.
- Any other program's notification or bell is only a notification. `bctl notify` is one too.

What each agent sends, and how that was found out, is in [agent-states](agent-states.md).

## What the user sees

- **Dock card:**
  - The root record's title and msg (`Deploy — Pushing v2.4.1`) are the status line.
  - Its progress is the bar: determinate with a percentage, indeterminate without one, and none
    for `idle`/`done`/`error`.
  - Each child record is a task line. A line shows a state mark (● working, ! blocked, ✓ done,
    ✗ failed, ○ idle), its title or last id segment, a percentage, and its msg. Blocked lines come
    first. At most 4 lines are shown, plus "+N more".
- **State ring, tab, OS attention, inbox:** these follow the mapped activity. A blocked
  question, permission or sign-in lights the terminal as needs-input, and the evidence names the
  kind.
- **Projects lens:** a `done` or `error` record with an `app` (cargo, dotnet, tman, a deploy
  script) is a finished run under the project of the terminal's directory. It is passed for
  `done` and failed for `error`. Its line reads "<msg> · in <terminal>" and opens that terminal.

## Persistence

Records belong to the terminal and live in the session server's memory with it. They survive a GUI
reload, a reattach and a second window, and a reconnecting window is told them with the rest of
the activity.

A session-server restart that ends the terminals drops all their records, because there is nothing
to hang a record on. A live upgrade keeps the terminals and carries their program-status records
over to the new daemon. Keeping `done`/`error` across a restart that ends the terminals would need
a durable per-terminal store that outlives its terminal, which is not cheap. The terminal's own
transcript and interruption marker already report what was lost. Records are not written to disk.

## Examples

```sh
# One program
bctl activity status working --app brew --msg "Installing updates"
bctl activity status blocked --kind auth --app brew --msg "Password required to install updates"
bctl activity status done --app brew --msg "Upgraded 12 packages"

# Several records: a deploy with one child per region
bctl activity status working --app deploy --msg "Deploying v2.4.1"
bctl activity status working --id us-east --title "US East" --progress 40 --msg "Pushing image"
bctl activity status blocked --id eu-west --kind permission --title "EU West" --msg "Approve deploy to eu-west (production)?"
bctl activity status done --id us-east --title "US East" --msg "Healthy"
bctl activity status clear --id us-east
bctl activity status done --app deploy --msg "Deployed to 3 regions"

# No bctl: a shell function, as the spec gives it
status() {
  printf '\e]7501;state=%s:msg=%s\e\\' "$1" "$(printf '%s' "$2" | base64 | tr -d '\n')" > /dev/tty
}
status working "Syncing photos"
rsync -a ~/Photos backup:/photos && status done "Photos synced" || status error "rsync failed"
```

Feature detection works only for a program that can read its own tty:

```sh
bctl activity status --query --print   # writes OSC 7501 ; ? ST; the reply arrives on your input
```

Send `CSI c` right after it. If the device-attributes reply arrives first, the terminal does not
support the protocol.
