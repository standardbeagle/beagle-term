# Watching a terminal's screen (`term watch`)

`bctl term watch <id> --json` streams one terminal's screen as it changes: a snapshot, then
deltas of the rows that changed, the cursor, the size and the alternate screen, then changes of
activity state, then the exit. It lets a tool follow an agent's terminal (its activity monitor,
alert scanner, output tap) without owning that agent's PTY.

## Where the stream comes from

The daemon already keeps an emulator per terminal (`PtyScreen`, fed under the output lock from the
same chunks as the ring) and an activity classifier. A watch reads those. It is not a second reader
of the PTY's bytes:

- The read loop only signals. After each feed (and each resize) `PtyOutputPump` bumps
  `ScreenRevision` and calls `ManagedProcess.WatchSignal`, which sets a flag and arms a timer
  (`ScreenWatchHub.MarkDirty`). Nothing is read, serialized or queued on the read loop.
- At most once per 50 ms per terminal (`ScreenWatchHub.DefaultInterval`), a tick reads the visible
  screen once under the output lock, exactly as `process.preview` does, diffs it against the
  previous frame and offers each watcher the changed rows. Everything inside one interval is one
  delta, latest text per row.
- The activity state is the one `process.listActivity` hands out (`ManagedProcess.HandedState`);
  a change of it also signals the hub.

## A watcher cannot slow the terminal

A watcher holds no claim on the process, never reads the ring a holder drains, and never acks or
withholds output, so flow control does not know it exists. Each watcher has its own bounded queue
(`ScreenWatcher.QueueCapacity`, 64 lines) and its own writer task. When a line does not fit, the
queue is emptied (everything in it described frames the client no longer needs) and a snapshot of
the current frame is queued instead, with `reason: "gap"` and how many lines were `lost`. The
numbers of the dropped lines are not reused, so a jump in `seq` is visible, and the line after a
jump is always that snapshot.

## Who may watch

The read rule is `process.preview`'s (`term read`, `terminal_read`): any authenticated client may
watch any live terminal. Refusals, each with `data.reason`:

| reason      | when |
|-------------|------|
| `not-found` | no live terminal by that id (unknown, or already exited) |
| `no-screen` | a pipes process (`process.spawn` with `usePty: false`, e.g. `/claude`) |
| `self`      | the caller's token (`BEAGLE_PROCESS_TOKEN`) proves it IS that terminal: each line it printed would redraw the screen it watches, forever |
| `limit`     | 16 watches per connection (64 for a window connection), 256 per daemon |
| `bad-params`| no `processId` |

A screen can show a process token (a program that prints its environment). Every live token is
replaced with `[beagle-process-token]` by the daemon's one token redaction
(`ProcessTokens.Redaction.cs`): where output enters the daemon, as for leased secrets, and again
where `PtyScreen` reads rows out, which catches a token drawn in pieces or wrapped across rows. On
the screen the placeholder is padded to the token's width, and a row that held one loses its styles,
since a token can span runs. `term read` (`process.preview`) and an operation's tail read the same
rows.

## Wire

Request `process.watch {processId, styles?: bool}` → `{watchId, processId, daemonInstanceId,
intervalMs}`; the lines then arrive as notifications `process.watchEvent {watchId, event}`.
`process.unwatch {watchId}` → `{unwatched}` stops one; closing the connection stops them all. The
stream ends after `exit`.

## Line format (`--json`)

One JSON object per line. Every line has `type`, `seq` (per watch, from 1) and `at` (unix ms).

```json
{"type":"snapshot","seq":1,"at":1764400000000,"processId":"p1","reason":"start","rev":412,"cols":120,"rows":40,"alt":false,"cursor":{"row":12,"col":2,"visible":true},"lines":["$ make", "..."],"state":"working"}
{"type":"delta","seq":2,"at":1764400000050,"rev":415,"changes":[{"row":13,"text":"ok  ./pkg 0.4s"}],"cursor":{"row":14,"col":0,"visible":true}}
{"type":"state","seq":3,"at":1764400001000,"state":"idle","from":"working"}
{"type":"exit","seq":4,"at":1764400002000,"exitCode":0}
```

- `snapshot`: the whole visible screen. `lines` has exactly `rows` strings (right-trimmed, so a
  blank row is `""`). `cursor` is 0-based within the visible rows. `reason` is `start` (the first
  line), `resize` (the geometry changed — rows no longer line up), or `gap` (with `lost`). `state`
  is absent until the classifier has said anything. `runs` (with `--styles`): per row, styled runs
  `{t, fg?, bg?, a?, href?}` as `process.preview` sends them; `href` is the run's OSC 8 hyperlink,
  sent only for an http(s) address with no live process token in it. `wrapped`: the rows that
  continue the row above (the emulator soft-wrapped a long line there), absent when none do — what
  lets a narrow reader (the phone) rejoin a line and wrap it at its own width. `input`: the
  program's input modes, `{mouse, encoding, appCursor}` — `mouse` is the tracking it enabled
  (`none`, `x10` ?9, `vt200` ?1000, `button` ?1002, `any` ?1003), `encoding` how reports are spelt
  (`default`, `utf8` ?1005, `sgr` ?1006, `urxvt` ?1015, `sgr-pixels` ?1016), `appCursor` DECCKM
  (?1). A reader that turns gestures into input needs them: the phone turns a drag into wheel
  reports when `mouse` is on, else into arrows in the `appCursor` spelling.
- `delta`: `changes` lists `{row, text, wrapped?}` (and `runs` with `--styles`) for rows whose text,
  soft-wrap flag (or, with `--styles`, styling) changed; `wrapped: true` marks a row that continues
  the one above; `cursor`, `alt` and `input` appear only when they changed. `rev` is the
  daemon's screen revision for the terminal (monotonic per daemon).
- `state`: the activity state moved `from` → `state`: `needs-input`, `working`, `idle`, `unknown`, or
  `suspended` while Ctrl+Z has the program stopped (`process.resume` continues it).
- `exit`: the last line. `exitCode` is absent when the process left without one (it was torn down
  with its session manager). The final frame's delta precedes it.

## MCP

`terminal_watch {id, since?, wait_seconds?}` is the same subscription as a long-poll, because a tool
call has no stream to carry deltas and an agent reads screens, not patches. With no `since` it
returns the screen at once; given the `since` it returned, it waits for the screen or state to
change (or the exit) and returns `{since, screen, cols, rows, alt, cursor, state, changedRows,
full?, stateFrom?, exited?, timedOut?}`. `since` is `<daemonInstanceId>:<rev>`, so a restarted
daemon is a full screen, never a wrong diff.
