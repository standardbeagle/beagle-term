# Read-only terminals fed from a stream

`beaglectl term create --readonly --from-stdin` makes a terminal that runs nothing and shows what is
piped into it. It exists so a tool that already owns some processes (agnt's dev servers) can give each
one its own BeagleTerm pane without a shell and a monitor process per pane.

    npm run dev 2>&1 | beaglectl term create --readonly --from-stdin --title web --desktop Dev

The command prints one JSON line (the `process.createReadonly` reply, below), then streams stdin into the
terminal until EOF.

## What it is

A daemon-owned process entry with a screen and no child: a `ManagedProcess` over a `FeedConnection`
instead of a PTY. The fed bytes go through the same `PtyOutputPump` as any program's output, so:

- `term list` / `process.listActivity` lists it (`readonly: true`, and `ended: true` once its feed ended);
  `process.list` and `process.unplaced` carry `readonly` too.
- `term read`, `term watch`, the activity classifier and the dock work unchanged.
- A window that shows it attaches like any terminal, and attach and reattach paint the CURRENT screen
  (`PtyScreen`), not a replay. Bytes fed before anyone attached are on that screen.
- Process tokens and leased secrets in the stream are masked where output enters the daemon
  (`SecretRedactor`, `ProcessTokens.Redaction.cs`), before the ring, the screen and every observer.

Nothing can write to it. `TerminalInputWriter` refuses every input with `read-only` before any policy
check — the user's window, `term send`, `msg send --typed`, tmux `send-keys`, the mailbox ping — and the
connection's input stream refuses as a backstop. Window keystrokes are notifications, so they are dropped
silently; a `process.input` request is answered `read-only`.

## Wire

Both methods are on the session-server socket (JSON-RPC, one object per line), like `process.spawn`.

`process.createReadonly {sessionManagerId, title?, cols?, rows?, onEnd?, desktop?, tags?}`

- `sessionManagerId`: any session manager on the daemon; `beaglectl` uses `sm.connect {connectionKind:
  "local", sessionKey: "beaglectl-cli"}`, the same one `op start` uses.
- `cols` / `rows`: the screen's size, default 120x40. A window that shows it may resize it.
- `onEnd`: `"keep"` (default) or `"close"` — see Ending.
- `desktop`: a desktop reference (name, id or id prefix). The windows are asked to show the terminal there
  (`desktop.placeRequested`, resolved by the GUI like `desktop focus`); without it the terminal waits in
  the dock's Unplaced list, from which the user can show it.
- Reply: `{processId, sessionManagerId, command, title, readonly: true, onEnd, paneId, placeRequested?}`;
  `placeRequested` is how many windows were asked (0: none open).
- Refusals (`data.reason`): `too-many` (256 live read-only terminals per daemon), `bad-on-end`,
  `bad-tags`, `stopping`, and `sm.*`'s session-manager-not-found.

`process.feed {processId, data?, eof?}`

- `data`: base64, at most 32 KiB decoded (`FeedConnection.MaxChunkBytes`). `eof: true` ends the feed after
  this chunk (data may be omitted).
- Reply: `{processId, accepted, ended}`, sent once the chunk is taken. Send the next chunk after the reply.
- Refusals (`data.reason`): `not-found`, `not-readonly` (a real terminal: use `process.input`),
  `not-feeder`, `too-large`, `bad-input` (not base64), `ended`.

## Flow control and bounds

A chunk is taken only while fewer than 256 KiB (`FeedConnection.PauseBytes`) are waiting for the
terminal's read loop; otherwise the reply waits (the RPC heartbeat keeps the caller's deadline alive). The
read loop waits in turn for a window that stops acknowledging output, so a feeder that floods is slowed to
the speed the terminal is drawn and the daemon holds at most `PauseBytes + MaxChunkBytes` per terminal,
plus the ring every terminal has. Feeds for one terminal run on their own dispatch chain (`feed:<id>`), so
a throttled feed never holds that terminal's attach or kill, and pipelined feeds are bounded by the
dispatcher's per-key queue.

## Who may feed

Only the creator: the connection that called `process.createReadonly`, or a caller whose
`BEAGLE_PROCESS_TOKEN` proves it is the terminal that created it (security requirement 6 — a claimed id
counts for nothing). Anyone else is `not-feeder`.

There is no separate "feed this terminal by id" verb in `beaglectl`: a feed belongs to its creating
connection's lifetime (see Ending), so a second command could only feed while the first still runs. A tool
that wants several feeds keeps one connection and feeds them all over it, as agnt's daemon would.

## Ending

When the creating connection goes away, or a feed carries `eof`, the feed ends:

- `onEnd: "keep"` (default; `beaglectl`'s `--keep`): the terminal stays, live, with its final screen. It
  reads `idle` with evidence `feed ended`, is never reaped, and goes when someone closes it (`term kill
  <id>` / `process.kill`, or closing its tile; the usual ownership rules apply).
- `onEnd: "close"` (`--close-on-eof`): it exits with code 0 once every byte it was sent is on its screen,
  and is then an exited terminal like any other (reported, kept for the retention window, reaped).

`process.kill` ends it at once (exit 143).

## Limits

- It lives in the daemon's memory. A daemon restart loses it, and a desktop that showed it gets the usual
  restart tombstone; its Restart button would try to run the recorded command (`readonly` or the title),
  which is not a program.
- The window does not mark the tile read-only; typing into it simply does nothing.
- No MCP tool: an agent has no byte stream to pipe through a tool call. It can run the CLI from its shell.
